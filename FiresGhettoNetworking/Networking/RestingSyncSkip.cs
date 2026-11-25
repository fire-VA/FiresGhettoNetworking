using System;
using System.Collections.Generic;
using System.Diagnostics;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// [wishbone] TESTPLAN Tier 0 rows 0e / 0f (11-10). NOT COMPILED when written.
    ///
    /// Vanilla ZSyncTransform.ClientSync runs every FixedUpdate on every peer that is NOT the object's owner. For an object at rest it
    /// reads the ZDO (position, the "vel" extra-data vector, rotation), compares, finds nothing to do, sets body.useGravity = false and
    /// checks the body is asleep. This skips that call ONLY when the previous vanilla call provably did nothing and nothing it reads or
    /// writes has changed since, so the skipped call would have done nothing too:
    ///   - same ZDO object, same ZDO.DataRevision (every position / rotation / extra-data change bumps it locally, and received data is only
    ///     applied with a higher revision, ZDOMan.RPC_ZDOData), same ZDO.OwnerRevision, same HasOwner();
    ///   - vanilla's own m_posRevision == that DataRevision, and m_targetPosTimer already capped at 2 s when the ZDO has an owner (so the
    ///     extrapolated target position is fixed);
    ///   - transform position, rotation (and localScale when m_syncScale) EXACTLY (Equals, not Unity's approximate ==) what the last vanilla
    ///     call left, and that call changed none of them;
    ///   - the body (if any) still asleep, not kinematic, useGravity still false; no character-parent sync; not a kinematic-path object.
    /// Anything else runs vanilla, which resumes syncing at once: any revision change, owner change, the item moving, a physics wake,
    /// a transform write by anyone (parenting included, since the world position or rotation then differs), a new ZDO.
    ///
    /// Two keys share one ClientSync prefix + postfix (own Harmony id, attached only while either key is on; both off = not patched):
    ///   0f "Skip Resting Item Sync"        : ItemDrop objects, on whichever peer is not the owner (server, host or client).
    ///   0e "Skip Static Piece Sync On Server": Piece objects with no dynamic body (not ItemDrop / Ship / Vagon), only when this process is
    ///                                        the server (ZNet.IsServer); does nothing on a client.
    /// Owner side (OwnerSync, LateUpdate) is not touched: for a static piece vanilla already writes nothing there (cached position equal,
    /// rotation only when transform.hasChanged), so there is no exact saving to take.
    /// Census (Debug, every 30 s): calls seen / skipped / ran-while-eligible per kind and the measured ms of the vanilla calls that ran;
    /// for 0e also the server's live static-piece population (owner vs not, kinematic) from ZSyncTransform.Instances.
    /// </summary>
    internal static class RestingSyncSkip
    {
        internal static ConfigEntry<bool> ConfigItems, ConfigPieces, ConfigCreatures;
        private const string HarmonyId = "com.Fire.FiresGhettoNetworkMod.restingsync";
        private const int MaxTracked = 16384;
        private const float CensusInterval = 30f;
        private static Harmony s_harmony;
        private static bool s_attached;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigItems = config.Bind("04 - Networking", "Skip Resting Item Sync", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("A dropped item lying still that another player (or the server) owns stops re-checking its position every physics tick " +
                        "until its network data, owner, position or physics state changes; then it syncs exactly as vanilla. Same positions on " +
                        "every screen. Two-peer check: drop an item, let it rest, then pick it up / knock it from the other peer; it must move " +
                        "and vanish on both at once. on to test"));
            ConfigPieces = config.Bind("04 - Networking", "Skip Static Piece Sync On Server", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("Server only (no effect on a client): a built piece without a moving body that the server does not own stops re-checking " +
                        "its position every physics tick until its network data, owner or position changes; then it syncs exactly as vanilla. " +
                        "Two-peer check: a static piece sits at the same spot on both clients and moves on both if it is moved. on to test"));
            // 1.6.90 ([fgn], round-2 N29, lead 11-11): the same proof for creatures another game owns (not players): a creature standing still
            // with no new data is not re-synced every physics tick; any data / owner / transform / body change runs vanilla at once.
            ConfigCreatures = config.Bind("04 - Networking", "Skip Idle Remote Creature Sync", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("A creature another player (or the server) controls that stands still with no new network data stops re-checking its position every physics tick; the moment its data, owner, position or physics changes it syncs exactly as vanilla. Same positions on every screen."));
            ConfigCreatures.SettingChanged += (_, __) => Refresh("Skip Idle Remote Creature Sync changed");
            ConfigItems.SettingChanged += (_, __) => Refresh("Skip Resting Item Sync changed");
            ConfigPieces.SettingChanged += (_, __) => Refresh("Skip Static Piece Sync On Server changed");
            Refresh("startup");
        }

        private static bool s_itemsOn, s_piecesOn, s_creaturesOn;

        internal static void Refresh(string why)
        {
            try
            {
                s_itemsOn = ConfigItems != null && ConfigItems.Value;
                s_piecesOn = ConfigPieces != null && ConfigPieces.Value;
                s_creaturesOn = ConfigCreatures != null && ConfigCreatures.Value;
                bool want = s_itemsOn || s_piecesOn || s_creaturesOn;
                if (want == s_attached) return;
                if (s_harmony == null) s_harmony = new Harmony(HarmonyId);
                var target = AccessTools.Method(typeof(ZSyncTransform), "ClientSync");
                if (want)
                    s_harmony.Patch(target,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(RestingSyncSkip), nameof(Prefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(RestingSyncSkip), nameof(Postfix))));
                else
                {
                    s_harmony.Unpatch(target, HarmonyPatchType.Prefix, HarmonyId);
                    s_harmony.Unpatch(target, HarmonyPatchType.Postfix, HarmonyId);
                    s_entries.Clear();
                }
                s_attached = want;
                LoggerOptions.LogDebug($"[RestingSync] ClientSync hook {(want ? "attached" : "detached")} ({why}; items {(s_itemsOn ? "on" : "off")}, static pieces on server {(s_piecesOn ? "on" : "off")})");
            }
            catch (Exception ex) { LoggerOptions.LogWarning($"[RestingSync] hook gate failed ({why}): {ex.GetType().Name}: {ex.Message}; vanilla ClientSync stays"); }
        }

        // ---------------- per-object cache (one class per live ZSyncTransform, created once; bounded) ----------------
        internal enum Kind : byte { Other, Item, StaticPiece, Creature }
        private sealed class Entry
        {
            public Kind Kind; public bool Server;
            public bool Settled, HadOwner, HadBody;
            public ZDO Zdo; public uint DataRev; public ushort OwnerRev;
            public Vector3 Pos, Scale; public Quaternion Rot;
        }
        private static readonly Dictionary<ZSyncTransform, Entry> s_entries = new Dictionary<ZSyncTransform, Entry>(1024);

        private static Entry Lookup(ZSyncTransform sync, Rigidbody body)
        {
            if (s_entries.TryGetValue(sync, out Entry e)) return e;
            if (s_entries.Count >= MaxTracked) Prune();
            e = new Entry();
            bool item = sync.GetComponent<ItemDrop>() != null;
            if (item) e.Kind = Kind.Item;
            else if (sync.GetComponent<Character>() != null && sync.GetComponent<Player>() == null) e.Kind = Kind.Creature;   // 1.6.90 N29
            else if (sync.GetComponent<Piece>() != null && sync.GetComponent<Ship>() == null && sync.GetComponent<Vagon>() == null
                     && (body == null || body.isKinematic))
                e.Kind = Kind.StaticPiece;
            e.Server = ZNet.instance != null && ZNet.instance.IsServer();
            s_entries[sync] = e;
            return e;
        }

        private static readonly List<ZSyncTransform> s_gone = new List<ZSyncTransform>();
        private static void Prune()
        {
            s_gone.Clear();
            foreach (var kv in s_entries) if (kv.Key == null) s_gone.Add(kv.Key);
            for (int i = 0; i < s_gone.Count; i++) s_entries.Remove(s_gone[i]);
            s_gone.Clear();
            if (s_entries.Count >= MaxTracked) s_entries.Clear();   // only a cache: worst case every object re-settles once
        }

        private static readonly AccessTools.FieldRef<ZNetView, ZDO> s_zdoRef = AccessTools.FieldRefAccess<ZNetView, ZDO>("m_zdo");

        internal struct State { public bool Candidate; public Kind Kind; public long T0; }

        // ---------------- census counters ----------------
        private static int s_itemCalls, s_itemSkipped, s_itemWouldSkip, s_pieceCalls, s_pieceSkipped, s_pieceWouldSkip;
        private static long s_itemRanTicks, s_pieceRanTicks;
        private static int s_itemRan, s_pieceRan;
        private static int s_crCalls, s_crSkipped, s_crWouldSkip, s_crRan; private static long s_crRanTicks;   // 1.6.90 N29
        private static float s_nextLog;
        private static int s_lastFrame;

        // Harmony: runs before vanilla ClientSync. False = skip it (only when provably a no-op, see header).
        private static bool Prefix(ZSyncTransform __instance, ZNetView ___m_nview, Rigidbody ___m_body, bool ___m_isKinematicBody,
            bool ___m_characterParentSync, int ___m_lastUpdateFrame, float ___m_targetPosTimer, uint ___m_posRevision, out State __state)
        {
            __state = default;
            if (!s_itemsOn && !s_piecesOn && !s_creaturesOn) return true;
            // [ghost] review: the census clock is read once per frame (first call of the frame), not per object
            int frame = Time.frameCount;
            if (frame != s_censusFrame) { s_censusFrame = frame; float now = Time.realtimeSinceStartup; if (now >= s_nextLog) Report(now); }
            // [ghost] review: the prefix's own cost, sampled 1 call in 64, so the 30 s line shows the net saving
            long selfT0 = (++s_selfTick & 63) == 0 ? Stopwatch.GetTimestamp() : 0;
            try { return Decide(__instance, ___m_nview, ___m_body, ___m_isKinematicBody, ___m_characterParentSync, ___m_lastUpdateFrame, ___m_targetPosTimer, ___m_posRevision, ref __state); }
            finally { if (selfT0 != 0) { s_selfTicks += Stopwatch.GetTimestamp() - selfT0; s_selfSamples++; } }
        }

        private static int s_censusFrame = -1, s_selfTick, s_selfSamples;
        private static long s_selfTicks;

        private static bool Decide(ZSyncTransform __instance, ZNetView ___m_nview, Rigidbody ___m_body, bool ___m_isKinematicBody,
            bool ___m_characterParentSync, int ___m_lastUpdateFrame, float ___m_targetPosTimer, uint ___m_posRevision, ref State __state)
        {

            ZDO zdo = (object)___m_nview != null ? s_zdoRef(___m_nview) : null;
            if (zdo == null || !zdo.IsValid() || zdo.IsOwner()) return true;                  // vanilla returns at once for an owner
            if (___m_lastUpdateFrame == Time.frameCount) return true;                        // vanilla's own once-a-frame guard returns
            if (___m_isKinematicBody || ___m_characterParentSync) return true;               // kinematic / parent paths never skipped

            Rigidbody body = ___m_body != null ? ___m_body : null;                            // Unity null: a destroyed body = vanilla's no-body path
            Entry e = Lookup(__instance, body);
            if (e.Kind == Kind.Other) return true;
            if (e.Kind == Kind.StaticPiece && !e.Server) return true;                         // 0e: server only
            if (body != null && body.isKinematic) return true;                               // a body frozen since Awake: never skipped

            bool keyOn = e.Kind == Kind.Item ? s_itemsOn : e.Kind == Kind.Creature ? s_creaturesOn : s_piecesOn;
            if (e.Kind == Kind.Item) s_itemCalls++; else if (e.Kind == Kind.Creature) s_crCalls++; else s_pieceCalls++;

            if (e.Settled && ReferenceEquals(e.Zdo, zdo)
                && zdo.DataRevision == e.DataRev && ___m_posRevision == e.DataRev
                && zdo.OwnerRevision == e.OwnerRev && zdo.HasOwner() == e.HadOwner
                && (!e.HadOwner || ___m_targetPosTimer >= 2f)
                && (body != null) == e.HadBody
                && (body == null || (body.IsSleeping() && !body.useGravity)))
            {
                Transform t = __instance.transform;
                if (t.position.Equals(e.Pos) && t.rotation.Equals(e.Rot) && (!__instance.m_syncScale || t.localScale.Equals(e.Scale)))
                {
                    if (keyOn)
                    {
                        if (e.Kind == Kind.Item) s_itemSkipped++; else if (e.Kind == Kind.Creature) s_crSkipped++; else s_pieceSkipped++;
                        return false;
                    }
                    if (e.Kind == Kind.Item) s_itemWouldSkip++; else if (e.Kind == Kind.Creature) s_crWouldSkip++; else s_pieceWouldSkip++;
                }
            }
            e.Settled = false;
            __state.Candidate = true; __state.Kind = e.Kind; __state.T0 = Stopwatch.GetTimestamp();
            // pre-call transform, kept in the entry (no allocation): compared after vanilla ran
            Transform tr = __instance.transform;
            e.Pos = tr.position; e.Rot = tr.rotation; e.Scale = __instance.m_syncScale ? tr.localScale : Vector3.zero;
            return true;
        }

        // Harmony: runs after vanilla ClientSync (also after a skip, where __state.Candidate is false and it returns at once).
        private static void Postfix(ZSyncTransform __instance, ZNetView ___m_nview, Rigidbody ___m_body, int ___m_lastUpdateFrame,
            float ___m_targetPosTimer, uint ___m_posRevision, State __state)
        {
            if (!__state.Candidate) return;
            long ticks = Stopwatch.GetTimestamp() - __state.T0;
            if (__state.Kind == Kind.Item) { s_itemRan++; s_itemRanTicks += ticks; } else if (__state.Kind == Kind.Creature) { s_crRan++; s_crRanTicks += ticks; } else { s_pieceRan++; s_pieceRanTicks += ticks; }
            if (!s_entries.TryGetValue(__instance, out Entry e)) return;
            ZDO zdo = (object)___m_nview != null ? s_zdoRef(___m_nview) : null;
            if (zdo == null || !zdo.IsValid() || zdo.IsOwner()) return;
            if (___m_lastUpdateFrame != Time.frameCount) return;                              // vanilla did not run its full body
            Rigidbody body = ___m_body != null ? ___m_body : null;
            Transform t = __instance.transform;
            bool noWrite = t.position.Equals(e.Pos) && t.rotation.Equals(e.Rot) && (!__instance.m_syncScale || t.localScale.Equals(e.Scale));
            bool timerFixed = !zdo.HasOwner() || ___m_targetPosTimer >= 2f;
            bool bodyAtRest = body == null || (!body.isKinematic && body.IsSleeping() && !body.useGravity);
            if (noWrite && timerFixed && bodyAtRest && ___m_posRevision == zdo.DataRevision)
            {
                e.Settled = true; e.Zdo = zdo; e.DataRev = zdo.DataRevision; e.OwnerRev = zdo.OwnerRevision;
                e.HadOwner = zdo.HasOwner(); e.HadBody = body != null;
            }
        }

        private static void Report(float now)
        {
            bool first = s_nextLog <= 0f;
            s_nextLog = now + CensusInterval;
            int frames = Time.frameCount - s_lastFrame; s_lastFrame = Time.frameCount;
            Prune();
            if (!first && LoggerOptions.DebugEnabled)
            {
                double tickMs = 1000.0 / Stopwatch.Frequency;
                LoggerOptions.LogDebug($"[RestingSync] 0f items (key {(s_itemsOn ? "on" : "off")}), last 30 s: {s_itemCalls / CensusInterval:0} remote item ClientSync/s, " +
                    $"{s_itemSkipped / CensusInterval:0}/s skipped, {s_itemWouldSkip / CensusInterval:0}/s would skip (key off), {s_itemRan / CensusInterval:0}/s ran vanilla " +
                    $"costing {s_itemRanTicks * tickMs / CensusInterval:0.000} ms/s; {s_entries.Count} object(s) cached");
                LoggerOptions.LogDebug($"[RestingSync] N29 idle remote creatures (key {(s_creaturesOn ? "on" : "off")}), last 30 s: {s_crCalls / CensusInterval:0} ClientSync/s, " +
                    $"{s_crSkipped / CensusInterval:0}/s skipped, {s_crWouldSkip / CensusInterval:0}/s would skip (key off), {s_crRan / CensusInterval:0}/s ran vanilla costing {s_crRanTicks * tickMs / CensusInterval:0.000} ms/s");
                if (ZNet.instance != null && ZNet.instance.IsServer())
                {
                    CountStaticPieces(out int total, out int owned, out int notOwned, out int kinematic);
                    float fps = frames / CensusInterval;
                    LoggerOptions.LogDebug($"[RestingSync] 0e static pieces on server (key {(s_piecesOn ? "on" : "off")}): {total} live with an enabled ZSyncTransform " +
                        $"({owned} server-owned -> ~{owned * fps:0} OwnerSync/s at {fps:0.0} fps, estimate; {notOwned} not owned; {kinematic} kinematic, never skipped); " +
                        $"last 30 s: {s_pieceCalls / CensusInterval:0} ClientSync/s on them, {s_pieceSkipped / CensusInterval:0}/s skipped, " +
                        $"{s_pieceWouldSkip / CensusInterval:0}/s would skip (key off), {s_pieceRan / CensusInterval:0}/s ran vanilla costing {s_pieceRanTicks * tickMs / CensusInterval:0.000} ms/s");
                }
            }
            if (!first && LoggerOptions.DebugEnabled && s_selfSamples > 0)
            {
                double perCallMs = s_selfTicks * 1000.0 / Stopwatch.Frequency / s_selfSamples;
                LoggerOptions.LogDebug($"[RestingSync] prefix own cost, last 30 s: {perCallMs * 1000.0:0.00} us per call (sampled 1 in 64), {s_selfTick / CensusInterval:0} calls/s -> ~{perCallMs * s_selfTick / CensusInterval:0.000} ms/s; net = vanilla ms/s saved minus this");
            }
            s_selfTicks = 0; s_selfSamples = 0; s_selfTick = 0;
            s_itemCalls = s_itemSkipped = s_itemWouldSkip = s_itemRan = 0; s_itemRanTicks = 0;
            s_pieceCalls = s_pieceSkipped = s_pieceWouldSkip = s_pieceRan = 0; s_pieceRanTicks = 0;
            s_crCalls = s_crSkipped = s_crWouldSkip = s_crRan = 0; s_crRanTicks = 0;
        }

        private static readonly AccessTools.FieldRef<ZSyncTransform, Rigidbody> s_bodyRef = AccessTools.FieldRefAccess<ZSyncTransform, Rigidbody>("m_body");
        private static readonly AccessTools.FieldRef<ZSyncTransform, ZNetView> s_nviewRef = AccessTools.FieldRefAccess<ZSyncTransform, ZNetView>("m_nview");

        /// <summary>Every 30 s on the server: walk the live ZSyncTransform list (enabled ones only; vanilla adds in OnEnable, removes in OnDisable).</summary>
        private static void CountStaticPieces(out int total, out int owned, out int notOwned, out int kinematic)
        {
            total = owned = notOwned = kinematic = 0;
            List<IMonoUpdater> list = ZSyncTransform.Instances;
            for (int i = 0; i < list.Count; i++)
            {
                var sync = list[i] as ZSyncTransform;
                if (sync == null) continue;
                Rigidbody body = s_bodyRef(sync); if (body == null) body = null;
                Entry e = Lookup(sync, body);
                if (e.Kind != Kind.StaticPiece) continue;
                total++;
                if (body != null && body.isKinematic) kinematic++;
                ZNetView nview = s_nviewRef(sync);
                ZDO zdo = (object)nview != null ? s_zdoRef(nview) : null;
                if (zdo != null && zdo.IsOwner()) owned++; else notOwned++;
            }
        }
    }
}
