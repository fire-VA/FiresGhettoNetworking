using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.85 ([fgn], lead 11-10, test plan row 39 "stale-owner revision guard"). Our own design from the 1.0.21 decompile.
    /// Vanilla ZDOMan.RPC_ZDOData (ZDOMan.cs:1145-1213) applies an incoming object in two ways:
    ///   - data NOT newer (:1183): the owner changes only if the incoming owner revision is higher (:1185-1189). Correct.
    ///   - data newer (:1199-1201): OwnerRevision and the owner are overwritten UNCONDITIONALLY, even when the incoming owner revision is
    ///     OLDER than the one this machine already holds. A late packet from a peer that has since lost ownership (it wrote data just before the
    ///     hand-off) therefore rolls ownership back to it.
    /// This keeps the local owner and owner revision in that one case; the newer data, position and fields are still applied exactly as vanilla.
    /// Only those two calls are replaced (the second OwnerRevision set and the second SetOwnerInternal in the method, counted); any other build
    /// shape keeps vanilla's code. Debug every 30 s: rollbacks refused.
    /// </summary>
    [HarmonyPatch]
    internal static class StaleOwnerGuard
    {
        internal static ConfigEntry<bool> ConfigOn;
        private static bool s_refused;
        private static int s_refusedCount, s_checked;
        private static float s_nextLog;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigOn = config.Bind("10 - Server Authority", "Stale Owner Guard", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                Cfg.Adv("A late update from a player who has already lost ownership of an object can no longer hand ownership back to them. The update's data is still applied; only its older owner is ignored. Correctness, not speed."));
        }

        private static MethodBase TargetMethod() => AccessTools.Method(typeof(ZDOMan), "RPC_ZDOData");

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo setRev = AccessTools.PropertySetter(typeof(ZDO), nameof(ZDO.OwnerRevision));
            MethodInfo setOwner = AccessTools.Method(typeof(ZDO), "SetOwnerInternal", new[] { typeof(long) });
            var list = new List<CodeInstruction>(instructions);
            int revSeen = 0, ownerSeen = 0, revAt = -1, ownerAt = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (setRev != null && list[i].Calls(setRev)) { revSeen++; if (revSeen == 2) revAt = i; }
                else if (setOwner != null && list[i].Calls(setOwner)) { ownerSeen++; if (ownerSeen == 2) ownerAt = i; }
            }
            if (revSeen != 2 || ownerSeen != 2 || revAt < 0 || ownerAt < revAt)
            {
                LoggerOptions.LogWarning($"[StaleOwner] RPC_ZDOData does not look as expected ({revSeen} OwnerRevision set(s), {ownerSeen} SetOwnerInternal call(s), 2 each expected); vanilla's code stays");
                return list;
            }
            list[revAt] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(StaleOwnerGuard), nameof(SetRevision))).WithLabels(list[revAt].ExtractLabels());
            list[ownerAt] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(StaleOwnerGuard), nameof(SetOwner))).WithLabels(list[ownerAt].ExtractLabels());
            LoggerOptions.LogDebug("[StaleOwner] guard attached to RPC_ZDOData's newer-data branch");
            return list;
        }

        // [ghost] review 11-10: after a refusal vanilla (:1203) records OUR higher owner revision as the sender's, so ShouldSend never tells the
        // sender who the real owner is. Each refused object is force-sent back to that sender once the packet is done.
        private static readonly List<ZDOID> s_refusedIds = new List<ZDOID>();
        private static readonly MethodInfo s_findPeer = AccessTools.Method(typeof(ZDOMan), "FindPeer", new[] { typeof(ZRpc) });
        private static MethodInfo s_peerForceSend;
        private static int s_resent;

        private static void Prefix() => s_refusedIds.Clear();

        private static void Postfix(ZDOMan __instance, ZRpc rpc)
        {
            if (s_refusedIds.Count == 0) return;
            try
            {
                // ZDOMan.ZDOPeer is a private nested class: reached by reflection (two lookups, cached)
                object peer = s_findPeer?.Invoke(__instance, new object[] { rpc });
                if (peer != null)
                {
                    if (s_peerForceSend == null) s_peerForceSend = AccessTools.Method(peer.GetType(), "ForceSendZDO", new[] { typeof(ZDOID) });
                    if (s_peerForceSend != null) foreach (ZDOID id in s_refusedIds) { s_peerForceSend.Invoke(peer, new object[] { id }); s_resent++; }
                }
            }
            catch (System.Exception ex) { LoggerOptions.LogWarning($"[StaleOwner] could not re-send the real owner to the sender: {ex.Message}"); }
            s_refusedIds.Clear();
        }

        // replaces zdo.OwnerRevision = rev (the newer-data branch, ZDOMan.cs:1199); a just-created ZDO has revision 0, so it always takes the incoming one
        private static void SetRevision(ZDO zdo, ushort rev)
        {
            s_refused = false;
            if (ConfigOn != null && ConfigOn.Value && rev < zdo.OwnerRevision) { s_refused = true; s_refusedCount++; s_refusedIds.Add(zdo.m_uid); Report(); return; }
            s_checked++;
            zdo.OwnerRevision = rev;
        }

        // replaces zdo.SetOwnerInternal(owner) two lines later (:1201): skipped when the revision above was refused
        private static void SetOwner(ZDO zdo, long owner)
        {
            if (s_refused) { s_refused = false; return; }
            zdo.SetOwnerInternal(owner);
        }

        private static void Report()
        {
            float now = Time.realtimeSinceStartup;
            if (now < s_nextLog) return;
            s_nextLog = now + 30f;
            LoggerOptions.LogDebug($"[StaleOwner] last 30 s: {s_refusedCount} ownership rollback(s) from older owner revisions refused, {s_resent} real owner(s) re-sent to the sender ({s_checked} newer-data update(s) took their owner normally)");
            s_refusedCount = 0; s_checked = 0; s_resent = 0;
        }
    }
}
