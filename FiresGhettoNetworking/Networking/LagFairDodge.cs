using System;
using BepInEx.Configuration;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// PvP lag-fair dodge. A player-to-player hit that reaches the victim just after
    /// their dodge's invincibility ended counts as dodged when the dodge covered any moment in the last min(2 × ping + 100 ms,
    /// 200 ms): the time in which the attacker could still have been looking at the dodge. The victim's own game applies damage in
    /// vanilla, so it decides here, and needs FGN; the SERVER turns it on (config, default off) and tells each FGN client that
    /// asks; a listen-server host reads its own setting. Only dodgeable hits from another player change; everything else, and every hit on a server without it, is vanilla.
    /// No hooks of its own: CreatureOwnership's Character.RPC_Damage prefix asks Forgive, PlayerPositionSyncPatches'
    /// Player.LateUpdate postfix calls Sample for the local player, and LinkController's ZNet.Start postfix calls RegisterRpcs.
    /// </summary>
    public static class LagFairDodge
    {
        public static ConfigEntry<bool> ConfigEnabled;

        private const string RulesRequestRpc = "FGN_RulesRequest";
        private const string RulesRpc = "FGN_Rules";
        private const int RuleLagFairDodge = 1;
        private const float MaxWindowSeconds = 0.2f;
        private const float RenderDelaySeconds = 0.1f;
        private const float PingRefreshSeconds = 1f;
        private const float DefaultPingSeconds = 0.05f;
        private const float MsPerSecond = 1000f;
        private const float FullStaggerMultiplier = 100f;

        private static bool s_serverOn;
        private static bool s_parryOn;   // 1.6.88 N10: bit RuleLagFairParry of the same rules packet; off until this server says so
        private static bool s_asked;

        // 1.6.88 N10 ([generator]): Lag-Fair Parry rides on this server rule (bit 2) and on this ping cache, so there is one rules packet and one GetNetStats poll.
        private const int RuleLagFairParry = 2;
        /// <summary>True when this session's server has Lag-Fair Parry on (a host: its own key). False until the server's rules packet arrives.</summary>
        internal static bool ParryOn => s_parryOn;
        /// <summary>The one-way-ish ping cache this class keeps (seconds), refreshed once a second while either rule is on.</summary>
        internal static float PingSeconds => s_pingSeconds;
        private static float s_lastInvincible = float.MinValue;
        private static float s_pingSeconds = DefaultPingSeconds;
        private static float s_pingReadAt = float.MinValue;
        private static int s_forgiven;

        public static void InitConfig(ConfigFile config)
        {
            ConfigEnabled = config.Bind("10 - Server Authority", "PvP Lag-Fair Dodge", false,
                Cfg.Basic("PvP: a hit landing just after your dodge (lag) still counts as dodged. Set on the server."));
        }

        /// <summary>Per session: the rules RPCs, and nothing known about this server until it answers.</summary>
        public static void RegisterRpcs()
        {
            s_serverOn = false;
            s_parryOn = false;
            s_asked = false;
            s_forgiven = 0;
            s_lastInvincible = float.MinValue;
            if (ZRoutedRpc.instance == null) return;
            ZRoutedRpc.instance.Register(RulesRequestRpc, new Action<long>(RPC_RulesRequest));
            ZRoutedRpc.instance.Register<int>(RulesRpc, RPC_Rules);
        }

        private static void RPC_RulesRequest(long sender)
        {
            if (ZNet.instance == null || !ZNet.instance.IsServer() || ZRoutedRpc.instance == null) return;
            int rules = ConfigEnabled != null && ConfigEnabled.Value ? RuleLagFairDodge : 0;
            if (LagFairParry.ConfigEnabled != null && LagFairParry.ConfigEnabled.Value) rules |= RuleLagFairParry;   // 1.6.88 N10: older clients ignore the bit
            ZRoutedRpc.instance.InvokeRoutedRPC(sender, RulesRpc, rules);
        }

        /// <summary>
        /// 1.6.98: "PvP Lag-Fair Dodge" or "Lag-Fair Parry" flipped live. A dedicated server sends its rules again to everybody on the same
        /// RPC that answers RulesRequest; RPC_Rules on a client takes it any time, only from its server peer. A listen host reads its own
        /// keys every frame in Sample, so nothing is sent there.
        /// </summary>
        internal static void BroadcastRulesLive(string key, bool on)
        {
            if (ZNet.instance == null || ZRoutedRpc.instance == null || !ZNet.instance.IsServer())
            {
                LoggerOptions.LogLive(key, on, ZNet.instance != null && !ZNet.instance.IsServer() ? "nothing here: the server's setting is the rule" : "the rules go to players when they join");
                return;
            }
            if (!ZNet.instance.IsDedicated())
            {
                LoggerOptions.LogLive(key, on, "this host's own rule, read every frame");
                return;
            }
            int rules = ConfigEnabled != null && ConfigEnabled.Value ? RuleLagFairDodge : 0;   // same rule bits as RPC_RulesRequest
            if (LagFairParry.ConfigEnabled != null && LagFairParry.ConfigEnabled.Value) rules |= RuleLagFairParry;
            ZRoutedRpc.instance.InvokeRoutedRPC(ZRoutedRpc.Everybody, RulesRpc, rules);
            LoggerOptions.LogLive(key, on, $"rules {rules} sent to every connected player");
        }

        private static void RPC_Rules(long sender, int rules)
        {
            if (ZNet.instance == null || ZNet.instance.IsServer()) return;
            ZNetPeer server = ZNet.instance.GetServerPeer();
            if (server == null || sender != server.m_uid) return;
            bool on = (rules & RuleLagFairDodge) != 0;
            if (on) LoggerOptions.LogDebug("[LagFairDodge] this server has PvP Lag-Fair Dodge on: a player's hit that arrives within 2 × ping + 100 ms "
                + "(at most 200 ms) of your dodge ending counts as dodged.");
            s_serverOn = on;
            bool parry = (rules & RuleLagFairParry) != 0;
            if (parry) LoggerOptions.LogDebug("[LagFairParry] this server has Lag-Fair Parry on: a hit from a monster or player run by another game counts your block as raised up to 2 × ping (at most 150 ms) earlier for the perfect-block test.");
            s_parryOn = parry;
        }

        /// <summary>Every frame for the local player: when it was last dodge-invincible, the ping, and (once per session) asking the
        /// server for its rules.</summary>
        public static void Sample(Player me)
        {
            if (me == null) return;
            float now = Time.time;
            if (me.IsDodgeInvincible()) s_lastInvincible = now;
            if (ZNet.instance == null || ZRoutedRpc.instance == null) return;
            if (ZNet.instance.IsServer())
            {
                // A listen-server host is the server: there is nobody to ask, its own setting is the rule (read live).
                if (ZNet.instance.IsDedicated()) return;
                s_serverOn = ConfigEnabled != null && ConfigEnabled.Value;
                s_parryOn = LagFairParry.ConfigEnabled != null && LagFairParry.ConfigEnabled.Value;   // 1.6.88 N10: a host's own key
            }
            else if (!s_asked && ZNet.instance.GetServerPeer() != null)
            {
                s_asked = true;
                ZRoutedRpc.instance.InvokeRoutedRPC(RulesRequestRpc);
            }
            // On a host this is the average ping of its connected players (vanilla GetNetStats on a server).
            if ((s_serverOn || s_parryOn) && now - s_pingReadAt >= PingRefreshSeconds)
            {
                s_pingReadAt = now;
                ZNet.instance.GetNetStats(out _, out _, out int ping, out _, out _);
                if (ping > 0) s_pingSeconds = ping / MsPerSecond;
            }
        }

        /// <summary>
        /// True when this hit on the local player counts as dodged here; the caller then skips vanilla's RPC_Damage. What vanilla
        /// does with a hit it counts as dodged is kept: the stagger (it comes before vanilla's dodge check), nothing else.
        /// </summary>
        public static bool Forgive(Character victim, HitData hit)
        {
            if (!s_serverOn || hit == null || !hit.m_dodgeable) return false;
            if (!(victim is Player me) || me != Player.m_localPlayer) return false;
            if (!(hit.GetAttacker() is Player attacker) || attacker == me) return false;
            if (me.IsDebugFlying() || me.IsDodgeInvincible() || me.IsDead()) return false;   // vanilla's own answer
            float window = Mathf.Min(2f * s_pingSeconds + RenderDelaySeconds, MaxWindowSeconds);
            float since = Time.time - s_lastInvincible;
            if (since < 0f || since > window) return false;
            if (!me.InCutscene() && !me.IsTeleporting() && hit.m_staggerMultiplier >= FullStaggerMultiplier) me.Stagger(hit.m_dir);
            s_forgiven++;
            LoggerOptions.LogDebug($"[LagFairDodge] {attacker.GetPlayerName()}'s hit arrived {since * MsPerSecond:F0} ms after your dodge ended "
                + $"(window {window * MsPerSecond:F0} ms): dodged ({s_forgiven} this session).");
            return true;
        }
    }
}
