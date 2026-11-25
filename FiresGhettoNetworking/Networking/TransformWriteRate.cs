using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// Caps how often a listed object writes its transform into its ZDO. ZSyncTransform writes position, velocity and
    /// rotation from LateUpdate, so an owner writes once per rendered frame, while ZDOMan drains its outgoing set about
    /// thirty times a second and that set is a HashSet keyed by object. Every write past the send rate is therefore
    /// collapsed before it reaches the wire, but it has already bumped the object's revision and stamped its sector,
    /// which is what the server pays for when it works out what each player still needs.
    ///
    /// Fish are the case that matters: they are pushed by wave force every physics step and never come to rest, and one
    /// client uploaded 110,000 fish records in five minutes. Holding their writes to the send rate leaves the bytes on
    /// the wire alone - those are set by the send loop, not by this - and takes the wasted revisions with it.
    /// </summary>
    [HarmonyPatch]
    internal static class TransformWriteRate
    {
        public static ConfigEntry<bool> ConfigEnabled;
        public static ConfigEntry<string> ConfigPrefabs;
        public static ConfigEntry<float> ConfigWritesPerSecond;

        private const int MaxTracked = 4096;

        private sealed class Tracked
        {
            public bool InScope;
            public bool Decided;
            public ZNetView View;
            public float LastWrite;
        }

        // 1.6.89 N27b ([fgn] review): floaters are registered when their Floating is enabled (and dropped when it is disabled), in their own small
        // table, so non-floaters never get an entry and OwnerSync does no lookup at all while no loot floats. s_tracked stays fish-only.
        private sealed class FloatState
        {
            public Floating Floater;
            public bool Settled, HasWritten;
            public Vector3 WrittenPos;
            public Quaternion WrittenRot;
            public float WrittenAt;
        }
        private const int MaxFloaters = 2048;
        private static readonly Dictionary<ZSyncTransform, FloatState> s_floaters = new Dictionary<ZSyncTransform, FloatState>();

        [HarmonyPatch]
        internal static class FloaterRegistry
        {
            [HarmonyPatch(typeof(Floating), "OnEnable"), HarmonyPostfix]
            private static void Enabled(Floating __instance)
            {
                if (__instance == null || !FloatOn) return;
                // loot only: an ItemDrop with Floating; never fish (their own rate cap), ships, carts or creatures
                if (__instance.GetComponent<ItemDrop>() == null || __instance.GetComponent<Fish>() != null || __instance.GetComponent<Ship>() != null
                    || __instance.GetComponent<Vagon>() != null || __instance.GetComponent<Character>() != null) return;
                ZSyncTransform sync = __instance.GetComponent<ZSyncTransform>();
                if (sync == null || s_floaters.ContainsKey(sync)) return;
                if (s_floaters.Count >= MaxFloaters) SweepFloaters();
                if (s_floaters.Count >= MaxFloaters) return;   // bounded: past the cap a new floater simply writes as vanilla
                s_floaters[sync] = new FloatState { Floater = __instance };
            }

            [HarmonyPatch(typeof(Floating), "OnDisable"), HarmonyPostfix]
            private static void Disabled(Floating __instance)
            {
                if (__instance == null || s_floaters.Count == 0) return;
                ZSyncTransform sync = __instance.GetComponent<ZSyncTransform>();
                if (sync != null) s_floaters.Remove(sync);
            }
        }

        private static void SweepFloaters()
        {
            var gone = new List<ZSyncTransform>();
            foreach (var pair in s_floaters) if (pair.Key == null || pair.Value.Floater == null) gone.Add(pair.Key);
            for (int i = 0; i < gone.Count; i++) s_floaters.Remove(gone[i]);
        }

        // ---- 1.6.89 ([generator], round-2 N27b, lead + [fgn] 11-11): floating item deadband ----
        // A dropped item floating on water (ItemDrop + Floating) is pushed by the waves every physics step (Floating.cs:134-160) and never rests, so
        // vanilla OwnerSync writes its position / velocity every frame, a data revision for every player in range (the fish case, for loot).
        // While it floats, its write is skipped until it has moved FloatMoveMeters or turned FloatTurnDeg since the last written transform, or
        // FloatHeartbeatSeconds passed (so the resting state always converges). The moment it stops floating (picked up, beached: Floating.HaveLiquidLevel
        // false) vanilla writes at once. Non-owners extrapolate with the last WRITTEN velocity for up to 2 s (ZSyncTransform.cs:486-492), so the first
        // skipped tick writes velocity zero once ("settle"): other screens then hold the item still instead of drifting it.
        // Player-visible cost: on other players' screens a floating item moves in smoothed steps of up to 10 cm / 2 s instead of every wave.
        public static ConfigEntry<bool> ConfigFloatDeadband, ConfigVerifyFloat;
        private const float FloatMoveMeters = 0.10f, FloatTurnDeg = 5f, FloatHeartbeatSeconds = 2f;
        private static int c_floatSkipped, c_floatWritten, c_floatSettles, c_floatLanded, c_floatVerifyBad;
        private static float s_nextFloatCensus;
        internal static bool FloatOn => ConfigFloatDeadband != null && ConfigFloatDeadband.Value;

        private static readonly Dictionary<ZSyncTransform, Tracked> s_tracked = new Dictionary<ZSyncTransform, Tracked>();
        private static readonly HashSet<int> s_prefabs = new HashSet<int>();
        private static string s_parsedFrom;

        internal static long WritesAllowed;
        internal static long WritesHeldBack;

        public static void InitConfig(ConfigFile config)
        {
            ConfigEnabled = config.Bind("04 - Networking", "Limit Transform Write Rate", true,
                Cfg.Adv("Fish and other listed objects send their position less often, saving server work."));

            ConfigPrefabs = config.Bind("04 - Networking", "Transform Write Rate Objects",
                "Fish1,Fish2,Fish3,Fish4_cave,Fish5,Fish6,Fish7,Fish8,Fish9,Fish10,Fish11,Fish12",
                Cfg.Adv("Prefab names (comma list) the write rate limit applies to."));

            ConfigWritesPerSecond = config.Bind("04 - Networking", "Transform Writes Per Second", 10f,
                Cfg.Adv("Position updates per second for listed objects.",
                    new AcceptableValueRange<float>(2f, 120f)));

            ConfigFloatDeadband = config.Bind("04 - Networking", "Floating Item Deadband", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("Items floating on water stop sending every wave: their position goes out when they have drifted 10 cm or turned 5 degrees, at least every 2 s, and at once when they wash ashore or are picked up. Other players see floating loot move in small smoothed steps; less network and server work."));
            ConfigFloatDeadband.SettingChanged += (s, e) => ZSyncHookGate.Refresh("Floating Item Deadband changed");
            ConfigVerifyFloat = config.Bind("04 - Networking", "Verify Floating Item Deadband", false,
                Cfg.Adv("Testing aid: on every skipped write checks that the item's saved position is still within 10 cm of where it floats; misses are counted in the Debug census."));
        }

        /// <summary>1.6.89 N27b: true when this owned floating item's write is skipped this tick (see the note at the fields).</summary>
        internal static bool FloaterSkip(ZSyncTransform sync, ZNetView nview, bool wasOwner)
        {
            // cheapest first ([fgn] review): no floaters = no work; otherwise one hash test, and only floaters have entries
            if (!FloatOn || s_floaters.Count == 0 || (object)sync == null || !s_floaters.TryGetValue(sync, out FloatState t)) return false;
            if (nview == null || !nview.IsValid() || !nview.IsOwner() || !wasOwner) return false;   // first owned tick: vanilla
            if (t.Floater == null || !t.Floater.HaveLiquidLevel() || IsHooked(nview))
            {
                if (t.Settled) c_floatLanded++;   // ashore / picked up after skipping: write at once
                t.Settled = false; t.HasWritten = false;
                return false;
            }
            Transform tr = sync.transform;
            Vector3 pos = tr.position; Quaternion rot = tr.rotation;
            float now = Time.unscaledTime;
            bool near = t.HasWritten && (pos - t.WrittenPos).sqrMagnitude < FloatMoveMeters * FloatMoveMeters
                && Quaternion.Angle(rot, t.WrittenRot) < FloatTurnDeg && now - t.WrittenAt < FloatHeartbeatSeconds;
            if (!near)
            {
                t.HasWritten = true; t.WrittenPos = pos; t.WrittenRot = rot; t.WrittenAt = now; t.Settled = false;
                c_floatWritten++;
                FloatCensus(now);
                return false;   // vanilla writes position, rotation and the real velocity
            }
            if (!t.Settled)
            {
                // the first skipped tick: observers extrapolate with the last written velocity, so it goes out as zero once
                ZDO zdo = nview.GetZDO();
                if (zdo.GetVec3(ZDOVars.s_velHash, Vector3.zero).sqrMagnitude > 0f) zdo.Set(ZDOVars.s_velHash, Vector3.zero);
                t.Settled = true;
                c_floatSettles++;
            }
            c_floatSkipped++;
            if (ConfigVerifyFloat != null && ConfigVerifyFloat.Value && (nview.GetZDO().GetPosition() - pos).sqrMagnitude > FloatMoveMeters * FloatMoveMeters * 1.21f) c_floatVerifyBad++;
            FloatCensus(now);
            return true;
        }

        private static Tracked Entry(ZSyncTransform sync)
        {
            if (!s_tracked.TryGetValue(sync, out var tracked))
            {
                if (s_tracked.Count >= MaxTracked) Sweep();
                tracked = new Tracked { View = sync.GetComponent<ZNetView>(), LastWrite = float.NegativeInfinity };
                s_tracked[sync] = tracked;
            }
            return tracked;
        }

        private static void FloatCensus(float now)
        {
            if (now < s_nextFloatCensus) return;
            s_nextFloatCensus = now + 30f;
            if (c_floatSkipped + c_floatWritten == 0) return;
            LoggerOptions.LogDebug($"[FloatDeadband] last 30 s: {c_floatSkipped} floating item write(s) skipped, {c_floatWritten} written (moved 10 cm / turned 5 deg / 2 s heartbeat), {c_floatSettles} settle(s) to zero velocity, {c_floatLanded} written at once on leaving the water"
                + (ConfigVerifyFloat != null && ConfigVerifyFloat.Value ? $", verify misses {c_floatVerifyBad}" : "") + $"; {s_floaters.Count} floating item(s) registered");
            c_floatSkipped = c_floatWritten = c_floatSettles = c_floatLanded = c_floatVerifyBad = 0;
        }

        /// <summary>
        /// FGN's only hook on OwnerSync. It lives here rather than in ServerAuthorityPatches because that class is
        /// registered only on a dedicated server running server-side simulation, and the objects this limits are owned
        /// by clients.
        /// </summary>
        // Attached / detached by ZSyncHookGate (only while one of its three features can act), not by PatchAll.
        private static Unity.Profiling.ProfilerMarker s_pm_OwnerSyncPre; private static bool s_pm_OwnerSyncPre_ok;   // [fgn] 11-22 ([lead]): C1 row in non-deep captures
        public static bool OwnerSync_Prefix(ZSyncTransform __instance, Rigidbody ___m_body, ZNetView ___m_nview, bool ___m_wasOwner)
        {
            using (FgnPm.Auto(ref s_pm_OwnerSyncPre, ref s_pm_OwnerSyncPre_ok, "FGN TransformWriteRate.OwnerSync_Prefix"))
            {
                if (ServerAuthorityPatches.TryRescueBelowKillPlane(__instance, ___m_body)) return false;
                if (HoldBack(__instance)) return false;
                if (IdleCreatureDeadband.Skip(__instance, ___m_body, ___m_nview, ___m_wasOwner)) return false;   // 1.6.85 (row 38): idle creature jitter under 2 cm / 1 deg
                if (FloaterSkip(__instance, ___m_nview, ___m_wasOwner)) return false;   // 1.6.89 N27b: floating loot under 10 cm / 5 deg, 2 s heartbeat
                // Vanilla's write goes ahead: a moved player position is stamped for other players' Remote Motion.
                RemoteMotion.Stamp(__instance, ___m_nview, ___m_body);
                return true;
            }
        }

        /// <summary>True when this object has already written within its allowance and vanilla's write should be skipped.</summary>
        internal static bool HoldBack(ZSyncTransform sync)
        {
            if (ConfigEnabled == null || !ConfigEnabled.Value || (object)sync == null) return false;

            Tracked tracked = Entry(sync);
            // An object whose view is not ready yet has no prefab to match, and answering "not ours" then would stick
            // for its whole life, so the question is left open until there is something to answer it with.
            if (!tracked.Decided)
            {
                if (tracked.View == null) tracked.View = sync.GetComponent<ZNetView>();
                if (tracked.View == null || !tracked.View.IsValid()) return false;
                tracked.InScope = InScope(tracked.View);
                tracked.Decided = true;
            }
            if (!tracked.InScope) return false;

            float rate = ConfigWritesPerSecond.Value;
            if (rate <= 0f) return false;

            // Hooking a fish claims ownership of it, so the player fishing already drives it from their own physics
            // rather than from the network. Letting a hooked one write freely keeps that true for everyone watching.
            if (IsHooked(tracked.View)) return false;

            float now = Time.unscaledTime;
            if (now - tracked.LastWrite < 1f / rate)
            {
                WritesHeldBack++;
                return true;
            }
            tracked.LastWrite = now;
            WritesAllowed++;
            return false;
        }

        private static bool InScope(ZNetView nview)
        {
            ParsePrefabs();
            if (s_prefabs.Count == 0) return false;
            var zdo = nview == null || !nview.IsValid() ? null : nview.GetZDO();
            return zdo != null && s_prefabs.Contains(zdo.GetPrefab());
        }

        private static bool IsHooked(ZNetView nview)
        {
            if (nview == null || !nview.IsValid()) return false;
            var zdo = nview.GetZDO();
            return zdo != null && zdo.GetInt(ZDOVars.s_hooked, 0) != 0;
        }

        private static void ParsePrefabs()
        {
            string raw = ConfigPrefabs?.Value ?? "";
            if (s_parsedFrom == raw) return;
            s_parsedFrom = raw;
            s_prefabs.Clear();
            foreach (string name in raw.Split(','))
            {
                string trimmed = name.Trim();
                if (trimmed.Length > 0) s_prefabs.Add(trimmed.GetStableHashCode());
            }
            // A changed list has to re-decide every object it may have already judged against the old one.
            s_tracked.Clear();
        }

        private static void Sweep()
        {
            var gone = new List<ZSyncTransform>();
            foreach (var pair in s_tracked)
                if (pair.Key == null) gone.Add(pair.Key);
            for (int i = 0; i < gone.Count; i++) s_tracked.Remove(gone[i]);
            if (s_tracked.Count >= MaxTracked) s_tracked.Clear();
        }

        internal static string TakeReportLine()
        {
            if (WritesAllowed == 0 && WritesHeldBack == 0) return null;
            long total = WritesAllowed + WritesHeldBack;
            string line = $"[Upload] Transform writes: {WritesAllowed:N0} written, {WritesHeldBack:N0} held back "
                + $"({(total > 0 ? WritesHeldBack * 100 / total : 0)}%).";
            WritesAllowed = 0;
            WritesHeldBack = 0;
            return line;
        }
    }
}
