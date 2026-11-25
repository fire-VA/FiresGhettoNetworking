using System.Collections.Generic;
using BepInEx.Configuration;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.85 ([fgn], lead 11-10, test plan row 38). An idle creature (standing in a pen, a herd at rest) still writes its transform into its
    /// ZDO every OwnerSync tick whenever the physics jitters it by a fraction of a millimetre, and every write is a data revision that is sent to
    /// every player in range. With this on, a creature the local game owns whose body is nearly still, and which has moved under 2 cm and turned
    /// under 1 degree since its last written transform, skips that tick's write. Any real movement writes at once, as vanilla.
    /// Only non-player Characters: players, ships, carts and items are never touched. Called from TransformWriteRate.OwnerSync_Prefix (FGN keeps
    /// one hook on OwnerSync; ZSyncHookGate attaches it while this key is on). Debug every 30 s: writes skipped / allowed, creatures tracked.
    /// Player-visible cost: an idle creature can sit up to 2 cm / 1 degree differently on other screens until it moves.
    /// </summary>
    internal static class IdleCreatureDeadband
    {
        internal static ConfigEntry<bool> ConfigOn;
        private const float MoveSqr = 0.02f * 0.02f, TurnDeg = 1f, StillSpeedSqr = 0.1f * 0.1f, StillSpinSqr = 0.05f * 0.05f;
        private const int MaxTracked = 8192;

        private sealed class Entry { public bool Checked, Eligible, Has; public Vector3 Pos; public Quaternion Rot; }
        private static readonly Dictionary<ZSyncTransform, Entry> s_entries = new Dictionary<ZSyncTransform, Entry>();
        private static int s_skipped, s_allowed;
        private static float s_nextLog;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigOn = config.Bind("04 - Networking", "Idle Creature Deadband", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("A creature standing still stops sending tiny position jitters (under 2 cm / 1 degree) to other players; any real movement is sent at once. Players, ships, carts and items are not affected. Less traffic near pens and herds."));
            ConfigOn.SettingChanged += (s, e) => ZSyncHookGate.Refresh("Idle Creature Deadband changed");
        }

        internal static bool On => ConfigOn != null && ConfigOn.Value;

        /// <summary>True when this tick's write is a sub-deadband jitter of an idle creature and can be skipped.</summary>
        internal static bool Skip(ZSyncTransform sync, Rigidbody body, ZNetView nview, bool wasOwner)
        {
            if (!On || (object)sync == null || nview == null || !nview.IsValid() || !nview.IsOwner()) return false;
            // [ghost] review 11-10: the first owned tick runs vanilla (m_wasOwner bookkeeping, ownership-gain snap, gravity restore)
            if (!wasOwner) return false;
            // [ghost] review 11-10: non-owners extrapolate with the last WRITTEN velocity for up to 2 s; skip only once that is also still
            if (nview.GetZDO().GetVec3(ZDOVars.s_velHash, Vector3.zero).sqrMagnitude >= StillSpeedSqr) return false;
            if (!s_entries.TryGetValue(sync, out Entry e))
            {
                if (s_entries.Count >= MaxTracked) Prune();
                e = new Entry(); s_entries[sync] = e;
            }
            if (!e.Checked)
            {
                e.Checked = true;
                Character c = sync.GetComponent<Character>();
                e.Eligible = c != null && !c.IsPlayer() && sync.GetComponent<Ship>() == null && sync.GetComponent<ItemDrop>() == null && sync.GetComponent<Vagon>() == null;
            }
            if (!e.Eligible) return false;
            Transform t = sync.transform;
            Vector3 pos = t.position; Quaternion rot = t.rotation;
            bool still = body == null || (body.velocity.sqrMagnitude < StillSpeedSqr && body.angularVelocity.sqrMagnitude < StillSpinSqr);
            if (still && e.Has && (pos - e.Pos).sqrMagnitude < MoveSqr && Quaternion.Angle(rot, e.Rot) < TurnDeg) { s_skipped++; Report(); return true; }
            e.Has = true; e.Pos = pos; e.Rot = rot; s_allowed++; Report();
            return false;
        }

        private static readonly List<ZSyncTransform> s_gone = new List<ZSyncTransform>();
        private static void Prune()
        {
            s_gone.Clear();
            foreach (var kv in s_entries) if (kv.Key == null) s_gone.Add(kv.Key);
            foreach (var k in s_gone) s_entries.Remove(k);
            if (s_entries.Count >= MaxTracked) s_entries.Clear();   // bounded: entries are only a cache
        }

        private static void Report()
        {
            float now = Time.realtimeSinceStartup;
            if (now < s_nextLog) return;
            s_nextLog = now + 30f;
            Prune();
            if (s_skipped + s_allowed > 0 && LoggerOptions.DebugEnabled)
                LoggerOptions.LogDebug($"[Deadband] last 30 s: {s_skipped} idle creature transform write(s) skipped (under 2 cm / 1 deg), {s_allowed} written; {s_entries.Count} object(s) tracked");
            s_skipped = s_allowed = 0;
        }

        internal static void OnShutdown() => s_entries.Clear();
    }
}
