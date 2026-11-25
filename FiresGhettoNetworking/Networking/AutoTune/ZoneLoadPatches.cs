using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using Unity.Profiling;

namespace FiresGhettoNetworkMod.AutoTune
{
    /// <summary>
    /// Client-side instantiation pacing for ZNetScene.CreateObjects: a time-budget prefix creates vanilla's near
    /// objects in vanilla's order, then its distant objects, one at a time until the frame's budget or cap is
    /// spent, with the older batch-cap transpiler as the fallback when time-slicing is switched off.
    /// </summary>
    [HarmonyPatch]
    public static class ZoneLoadPatches
    {
        // ----- Cap-bump transpiler tuning -----

        // Sanity range for "per-frame creation cap" constants. Vanilla uses
        // 10 and 100; this range is wide enough to absorb minor Valheim tweaks but
        // tight enough that we won't accidentally rewrite e.g. a 4 (loop limit) or
        // 1000 (a count buffer) elsewhere in the method.
        private const int CapMin = 5;
        private const int CapMax = 200;

        // ----- Time-budget tuning -----

        // When SafetyFallbackEnabled and pending list exceeds the threshold,
        // multiply the per-frame budget by this factor — but never beyond 16 ms
        // (one full frame at 60 fps). Keeps a teleport-into-megabase from
        // bleeding visibly across many seconds, while still capping the worst
        // single-frame hitch.
        private const int SafetyBudgetMultiplier = 3;
        private const int SafetyBudgetMaxMs = 16;

        // Vanilla's private CreateObject, ZDOCompare and InLoadingScreen, called through delegates so other mods'
        // patches on them still apply. Resolved on first use; if this game version lacks one, or the pass ever
        // throws, time-slicing turns itself off and vanilla instantiates for the rest of the session.
        private static Func<ZNetScene, ZDO, GameObject> s_createObject;
        private static Comparison<ZDO> s_vanillaOrder;
        private static Func<ZNetScene, bool> s_inLoadingScreen;
        private static bool s_helpersResolved;
        private static bool s_timeSliceDisabled;
        private static bool s_pathLogged;   // 1.6.5: one Debug line naming the path taken (client joined / local host)

        private static readonly List<ZDO> s_pendingNear = new List<ZDO>();

        private static bool TryResolveVanillaHelpers()
        {
            if (s_helpersResolved) return !s_timeSliceDisabled;
            s_helpersResolved = true;

            try
            {
                s_createObject = AccessTools.MethodDelegate<Func<ZNetScene, ZDO, GameObject>>(
                    AccessTools.Method(typeof(ZNetScene), "CreateObject", new[] { typeof(ZDO) }));
                s_vanillaOrder = AccessTools.MethodDelegate<Comparison<ZDO>>(
                    AccessTools.Method(typeof(ZNetScene), "ZDOCompare", new[] { typeof(ZDO), typeof(ZDO) }));
                s_inLoadingScreen = AccessTools.MethodDelegate<Func<ZNetScene, bool>>(
                    AccessTools.Method(typeof(ZNetScene), "InLoadingScreen", Type.EmptyTypes));
            }
            catch (Exception ex)
            {
                s_timeSliceDisabled = true;
                LoggerOptions.LogWarning($"[AutoTune] Time-slice instantiation is unavailable on this game version; vanilla instantiation stays. {ex.Message}");
            }

            return !s_timeSliceDisabled;
        }

        // ====================================================================
        //                    PRIMARY: TIME-BUDGET PREFIX
        // ====================================================================
        private static ProfilerMarker s_pm_ZlpCreateObjects; private static bool s_pm_ZlpCreateObjects_ok;
        [HarmonyPatch(typeof(ZNetScene), "CreateObjects")]
        [HarmonyPrefix]
        public static bool CreateObjects_TimeBudgetPrefix(
            ZNetScene __instance,
            List<ZDO> currentNearObjects,
            List<ZDO> currentDistantObjects)
        {
            using (FgnPm.Auto(ref s_pm_ZlpCreateObjects, ref s_pm_ZlpCreateObjects_ok, "FGN ZoneLoadPatches.CreateObjects_TimeBudgetPrefix"))
            {
                // Server: the dedicated server's CreateDestroyObjects path lives in ServerAuthorityPatches and calls
                // __instance.CreateObjects; it gets its own budget (ServerCreate), not the client's.
                // 1.6.5 (Fire 10-28): a game hosted from the client (local world / host-and-play) is a server but not dedicated;
                // it used to fall to ServerCreate, which stands aside unless dedicated, so hosts never got the time slice.
                // Now only a DEDICATED server takes ServerCreate; a local host takes the client time slice (its CreateObjects
                // lists are built around its own player, like a joined client's).
                bool dedicated;
                try
                {
                    bool server = ZNet.instance != null && ZNet.instance.IsServer();
                    dedicated = server && ZNet.instance.IsDedicated();
                
                }
                catch
                {
                    // ZNet.instance access failed — very early in startup. Defer to vanilla.
                    return true;
                }
                if (dedicated)
                    return ServerCreate(__instance, currentNearObjects, currentDistantObjects);
                // 1.6.83 ([fgn], Fire 11-09 single-player split): client and local-host create pacing is EasyBakeMeshes' now; without EBM these run vanilla's pass
                return true;
            }
        }

        // Vanilla's InLoadingScreen() is true whenever there is no local player, so a dedicated server always takes the
        // 100-a-frame loading-screen cap with no time limit (long frame stalls while building a city around a player), and
        // sorts by its own reference position rather than the players'. Under SSS the server creates within 'Server Instantiation Budget Ms' (0 = vanilla), nearest to ANY player first, in vanilla's
        // terrain -> buildings -> rest order and only once each zone is ready for that type. At least one object a frame.
        private const int ServerMaxPerFrame = 100;
        private static readonly List<Vector3> s_peerPositions = new List<Vector3>();
        // Checking the budget only BETWEEN creates lets one heavy piece blow far past it, so each prefab's last measured
        // cost (ticks, smoothed) decides whether the next create still fits; the frame stops in
        // order (it never skips ahead past a building to the items resting on it), and always creates at least one.
        private static readonly Dictionary<int, long> s_prefabCostTicks = new Dictionary<int, long>();
        private const int CostSmoothingOld = 3, CostSmoothingNew = 1;   // new = (3*old + 1*sample) / 4

        private static bool FitsBudget(ZDO zdo, int created, long elapsed, long budgetTicks)
        {
            if (created == 0) return true;
            return !s_prefabCostTicks.TryGetValue(zdo.GetPrefab(), out long cost) || elapsed + cost <= budgetTicks;
        }

        /// <summary>1.6.57: the server create queue (ServerStream) creates through the same timed path, prefab costs and frame split.</summary>
        internal static bool ServerHelpersReady() => TryResolveVanillaHelpers();
        internal static GameObject ServerTimedCreate(ZNetScene scene, ZDO zdo, Stopwatch sw) => TimedCreate(scene, zdo, sw);
        internal static bool ServerFits(ZDO zdo, int created, long elapsed, long budgetTicks) => FitsBudget(zdo, created, elapsed, budgetTicks);

        private static GameObject TimedCreate(ZNetScene scene, ZDO zdo, Stopwatch sw)
        {
            long before = sw.ElapsedTicks;
            GameObject go = s_createObject(scene, zdo);
            long sample = sw.ElapsedTicks - before;
            int prefab = zdo.GetPrefab();
            s_prefabCostTicks[prefab] = s_prefabCostTicks.TryGetValue(prefab, out long old)
                ? (old * CostSmoothingOld + sample * CostSmoothingNew) / (CostSmoothingOld + CostSmoothingNew)
                : sample;
            ServerFrameSplit.CreatedOne(prefab, sample);
            return go;
        }

        private static bool ServerCreate(ZNetScene scene, List<ZDO> near, List<ZDO> distant)
        {
            int budgetMs = FiresGhettoNetworkMod.ConfigServerInstantiationBudgetMs?.Value ?? 0;
            if (budgetMs <= 0 || !ZNet.instance.IsDedicated()) return true;
            if (ValheimCommunityPatchCompat.SchedulesObjectCreation) return true;
            if (!TryResolveVanillaHelpers()) return true;

            int nearCount = near != null ? near.Count : 0;
            int distantCount = distant != null ? distant.Count : 0;
            if (nearCount == 0 && distantCount == 0) return false;

            s_peerPositions.Clear();
            foreach (ZNetPeer peer in ZNet.instance.GetConnectedPeers()) s_peerPositions.Add(peer.m_refPos);
            // 1.6.85 (row 22): essential work under the shared pool; the key stays the maximum
            long budgetTicks = (long)(UnityEngine.Mathf.Max(budgetMs, global::FiresGhettoNetworkMod.FrameHeadroom.Take("servercreates", budgetMs)) * Stopwatch.Frequency / 1000.0);
            int created = 0;
            try
            {
                // The backlog of uncreated near ZDOs can be ~129k in a city; fully sorting it every frame would spend the whole
                // budget before the first create. So only the nearest ServerMaxPerFrame creatable ZDOs are kept (a bounded heap in vanilla's ZDOCompare order,
                // O(n log k) instead of a full sort), and the budget clock covers the creates only, the first one always made.
                if (nearCount > 0 && ZoneSystem.instance.IsActiveAreaLoaded())
                {
                    s_pendingNear.Clear();
                    foreach (ZDO zdo in near)
                    {
                        if (zdo.Created) continue;
                        if (!ZoneSystem.instance.IsZoneReadyForType(zdo.GetSector(), zdo.Type)) continue;
                        zdo.m_tempSortValue = NearestPeerSqr(zdo.GetPosition());
                        KeepNearest(zdo, ServerMaxPerFrame);
                    }
                    s_pendingNear.Sort(s_vanillaOrder);
                }
                var sw = Stopwatch.StartNew();
                foreach (ZDO zdo in s_pendingNear)
                {
                    if (created >= ServerMaxPerFrame || (created > 0 && sw.ElapsedTicks >= budgetTicks)) break;
                    if (!FitsBudget(zdo, created, sw.ElapsedTicks, budgetTicks)) break;
                    if (TimedCreate(scene, zdo, sw) != null) created++;
                }
                s_pendingNear.Clear();
                if (distantCount > 0)
                {
                    foreach (ZDO zdo in distant)
                    {
                        if (created >= ServerMaxPerFrame || (created > 0 && sw.ElapsedTicks >= budgetTicks)) break;
                        if (zdo.Created) continue;
                        if (!FitsBudget(zdo, created, sw.ElapsedTicks, budgetTicks)) break;
                        if (TimedCreate(scene, zdo, sw) != null) created++;
                    }
                }
                global::FiresGhettoNetworkMod.FrameHeadroom.Used("servercreates", sw.ElapsedTicks);   // 1.6.85 (row 22)
            }
            catch (Exception ex)
            {
                // Objects created before the throw are marked Created, so vanilla picks up exactly where this stopped.
                s_pendingNear.Clear();
                s_timeSliceDisabled = true;
                LoggerOptions.LogWarning($"[SSS] Server instantiation budget threw and is off for the rest of this session; vanilla instantiation takes over. {ex}");
                return true;
            }
            return false;
        }

        // A max-heap of at most k ZDOs in s_pendingNear (root = the one that sorts last in vanilla's order): keeps the k that
        // sort first without sorting the whole backlog.
        private static void KeepNearest(ZDO zdo, int k)
        {
            List<ZDO> heap = s_pendingNear;
            if (heap.Count < k)
            {
                heap.Add(zdo);
                int i = heap.Count - 1;
                while (i > 0)
                {
                    int parent = (i - 1) / 2;
                    if (s_vanillaOrder(heap[i], heap[parent]) <= 0) break;
                    (heap[i], heap[parent]) = (heap[parent], heap[i]);
                    i = parent;
                }
                return;
            }
            if (s_vanillaOrder(zdo, heap[0]) >= 0) return;
            heap[0] = zdo;
            int at = 0, n = heap.Count;
            while (true)
            {
                int left = 2 * at + 1, right = left + 1, largest = at;
                if (left < n && s_vanillaOrder(heap[left], heap[largest]) > 0) largest = left;
                if (right < n && s_vanillaOrder(heap[right], heap[largest]) > 0) largest = right;
                if (largest == at) break;
                (heap[at], heap[largest]) = (heap[largest], heap[at]);
                at = largest;
            }
        }

        private static float NearestPeerSqr(Vector3 position)
        {
            float best = float.MaxValue;
            foreach (Vector3 at in s_peerPositions)
            {
                float d = Utils.DistanceSqr(at, position);
                if (d < best) best = d;
            }
            return best;
        }

        // ====================================================================
        //                  FALLBACK: CAP-BUMP TRANSPILER
        // ====================================================================
        // Only matters when the prefix above returns true (time-slicing disabled
        // or server). At that point vanilla's body runs and the transpiled cap
        // gives users the previous-generation behaviour rather than raw vanilla
        // 10/100. Wires <see cref="EffectiveConfig.ZoneLoadBatchSize"/> in via
        // a runtime helper so config / tier changes take effect immediately.

        private static readonly Dictionary<int, int> s_loggedBatchCaps = new Dictionary<int, int>();
        private static int s_transpilerRuns;
        // Upper bound on how far Zone Load Batch Size may multiply a vanilla cap.
        private const int MaxBatchCapMultiplier = 8;

        public static int ScaleBatchCap(int vanillaCap)
        {
            int cap = ScaledBatchCap(vanillaCap);
            if (CapeCrashDiagnostics.Enabled && (!s_loggedBatchCaps.TryGetValue(vanillaCap, out int logged) || logged != cap))
            {
                s_loggedBatchCaps[vanillaCap] = cap;
                CapeCrashDiagnostics.Log($"Per-frame creation cap {vanillaCap} is now {cap} (Zone Load Batch Size {EffectiveConfig.ZoneLoadBatchSize()})");
            }
            return cap;
        }

        private static int ScaledBatchCap(int vanillaCap)
        {
            try
            {
                if (ZNet.instance != null && ZNet.instance.IsServer()) return vanillaCap;
                int batch = EffectiveConfig.ZoneLoadBatchSize();
                if (batch <= 1) return vanillaCap;
                int scaled = vanillaCap * batch;
                if (scaled > vanillaCap * MaxBatchCapMultiplier) scaled = vanillaCap * MaxBatchCapMultiplier;
                return scaled;
            }
            catch
            {
                return vanillaCap;
            }
        }

        [HarmonyPatch(typeof(ZNetScene), nameof(ZNetScene.CreateObjects))]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> CreateObjects_BatchCapTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var helper = AccessTools.Method(typeof(ZoneLoadPatches), nameof(ScaleBatchCap));
            if (helper == null) return code;

            int patched = 0;

            for (int i = 0; i < code.Count - 1; i++)
            {
                if (!IsSmallIntLoad(code[i], out int constant)) continue;
                if (constant < CapMin || constant > CapMax) continue;
                if (!IsStLocZero(code[i + 1])) continue;

                code[i].opcode  = OpCodes.Ldc_I4;
                code[i].operand = constant;
                code.Insert(i + 1, new CodeInstruction(OpCodes.Call, helper));
                i++; // skip the inserted call
                patched++;
            }

            if (patched == 0)
            {
                LoggerOptions.LogWarning("[AutoTune] ZoneLoadBatch: no per-frame cap constant found in ZNetScene.CreateObjects — game IL may have changed; ZoneLoadBatchSize will be a no-op until a follow-up patch addresses the new IL shape.");
            }
            else if (++s_transpilerRuns == 1)
            {
                LoggerOptions.LogDebug($"[AutoTune] ZoneLoadBatch: patched {patched} per-frame cap constant(s) (in-game cap + loading-screen cap) via runtime helper.");
            }
            else
            {
                // Harmony re-runs every transpiler of a method when ANY mod patches/unpatches it, so a re-run's stack names the
                // mod that touched CreateObjects.
                LoggerOptions.LogDebug($"[AutoTune] ZoneLoadBatch: transpiler re-run #{s_transpilerRuns} (another mod patched/unpatched ZNetScene.CreateObjects; caller: {PatchCaller()})");   // 1.6.95: one line, no stack dump (exception sweeps)
            }

            return code;
        }

        // 1.6.95: the first stack frame outside Harmony / MonoMod / this mod / the runtime / the game = the mod whose patch call re-ran our transpiler
        private static string PatchCaller()
        {
            try
            {
                var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
                if (frames == null) return "unknown";
                var self = typeof(ZoneLoadPatches).Assembly;
                foreach (var fr in frames)
                {
                    var m = fr.GetMethod(); var t = m?.DeclaringType; if (t == null) continue;
                    var a = t.Assembly; if (a == self) continue;
                    string n = a.GetName().Name;
                    if (n.StartsWith("0Harmony") || n.StartsWith("MonoMod") || n.StartsWith("HarmonyX") || n == "mscorlib" || n.StartsWith("System") || n.StartsWith("Unity") || n.StartsWith("assembly_") || n.StartsWith("BepInEx")) continue;
                    return $"{n}: {t.Name}.{m.Name}";
                }
                return "BepInEx / Harmony only";
            }
            catch { return "unknown"; }
        }
        private static bool IsStLocZero(CodeInstruction inst)
        {
            if (inst.opcode == OpCodes.Stloc_0) return true;
            if (inst.opcode == OpCodes.Stloc_S || inst.opcode == OpCodes.Stloc)
            {
                if (inst.operand is byte b) return b == 0;
                if (inst.operand is int  i) return i == 0;
                var lb = inst.operand as System.Reflection.Emit.LocalBuilder;
                if (lb != null) return lb.LocalIndex == 0;
                var lvi = inst.operand as System.Reflection.LocalVariableInfo;
                if (lvi != null) return lvi.LocalIndex == 0;
            }
            return false;
        }

        private static bool IsSmallIntLoad(CodeInstruction inst, out int value)
        {
            if (inst.opcode == OpCodes.Ldc_I4_0) { value = 0; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_1) { value = 1; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_2) { value = 2; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_3) { value = 3; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_4) { value = 4; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_5) { value = 5; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_6) { value = 6; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_7) { value = 7; return true; }
            if (inst.opcode == OpCodes.Ldc_I4_8) { value = 8; return true; }

            if (inst.opcode == OpCodes.Ldc_I4 || inst.opcode == OpCodes.Ldc_I4_S)
            {
                if (inst.operand is int   i)  { value = i;  return true; }
                if (inst.operand is sbyte sb) { value = sb; return true; }
                if (inst.operand is byte  b)  { value = b;  return true; }
                if (inst.operand is short sh) { value = sh; return true; }
            }

            value = 0;
            return false;
        }
    }
}
