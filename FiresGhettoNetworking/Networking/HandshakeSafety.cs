using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.88 ([generator], round-2 N31, lead + [fgn] 11-11). Our own design from the 1.0.21 decompile. Key [04 - Networking] "Handshake Safety" (on).
    ///  1. A repeated PeerInfo is dropped. Vanilla ZNet.RPC_PeerInfo (ZNet.cs:1030-1247) has no "already accepted" test: a second PeerInfo from a client it
    ///     has accepted runs the checks again and then overwrites peer.m_uid / m_playerName / m_refPos and adds the peer to ZDOMan and ZRoutedRpc a second
    ///     time (:1198-1238). m_uid is the session id ownership is keyed on, so that is an identity swap. On a client, a second PeerInfo from the server
    ///     would make a new World and run WorldGenerator.Initialize again (:1190-1197). Accepted = the peer's m_uid is set (vanilla ZNetPeer.IsReady), which
    ///     is also what the FIRST PeerInfo on each side finds unset, so the first one always runs as vanilla.
    ///  2. FGN's own per-connection RPCs (registered in OnNewConnection, so they reach us before the peer is accepted) answer only an accepted peer:
    ///     AutoTune bandwidth / uplink requests (the bandwidth reply is a payload the asker chooses: an unauthenticated amplification path), PortalAhead,
    ///     HelmOwnership. Callers start with PeerGate.Accepted(rpc, name).
    ///  3. ConnectionEcho stays open before join (it measures latency for the join itself and answers with the same size), but each connection may echo
    ///     at most EchoPerSecond times a second; the rest are dropped. Callers start with HandshakeSafety.EchoAllowed(rpc, name).
    /// Vanilla's own data RPCs need nothing: ZDOMan.RPC_ZDOData ignores an unknown peer (ZDOMan.cs:1147-1152) and routed RPCs are registered only at AddPeer.
    /// LOGS: Warning once per connection for a repeated PeerInfo (it means a modified or broken client); Info once per session when anything was dropped;
    /// Debug census every 30 s with counts by RPC name.
    /// </summary>
    [HarmonyPatch]
    internal static class HandshakeSafety
    {
        internal static ConfigEntry<bool> ConfigOn;
        private const int EchoPerSecond = 4;
        private const int MaxTracked = 512;
        private const float CensusSeconds = 30f;

        private struct Window { public float Start; public int Count; }
        private static readonly Dictionary<ZRpc, Window> s_echo = new Dictionary<ZRpc, Window>();
        private static readonly HashSet<ZRpc> s_warnedRepeat = new HashSet<ZRpc>();
        private static readonly Dictionary<string, int> s_dropped = new Dictionary<string, int>();
        private static int s_repeats, s_early, s_echoCapped;
        private static float s_nextCensus;
        private static bool s_saidSession;

        internal static bool On => ConfigOn == null || ConfigOn.Value;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigOn = config.Bind("04 - Networking", "Handshake Safety", /* 1.6.93: OFF, its join proof leg did not run before publish (Fire 11-11: no "on to test") */ false,
                Cfg.Adv("Refuses a second join message from a player who already joined (it could swap their identity), and answers FGN's own network messages only after a player has joined. Latency echoes stay open but are capped per connection. Security; no visible effect."));
        }

        // ---- 1. repeated PeerInfo, both sides ----
        [HarmonyPatch(typeof(ZNet), "RPC_PeerInfo"), HarmonyPrefix, HarmonyPriority(Priority.First)]
        private static bool PeerInfoPrefix(ZNet __instance, ZRpc rpc)
        {
            if (!On || __instance == null || rpc == null) return true;
            ZNetPeer peer = Find(__instance, rpc);
            if (peer == null || !peer.IsReady()) return true;   // the first PeerInfo on this connection (client: the server's first answer too): vanilla
            s_repeats++;
            Count("PeerInfo (repeat)");
            if (s_warnedRepeat.Count < MaxTracked && s_warnedRepeat.Add(rpc))
                LoggerOptions.LogWarning($"[Handshake] a second join message from {(__instance.IsServer() ? "player" : "the server")} {Describe(peer)} was refused: it would have replaced the connection's identity (uid {peer.m_uid}). Vanilla accepts it.");
            Census();
            return false;
        }

        // ---- 2. FGN's per-connection RPCs: accepted peers only ----
        internal static class PeerGate
        {
            /// <summary>True when the connection's peer has been accepted (its uid is set) or the key is off. A false is counted under the RPC's name.</summary>
            internal static bool Accepted(ZRpc rpc, string name)
            {
                if (!On) return true;
                ZNet net = ZNet.instance;
                ZNetPeer peer = net != null && rpc != null ? Find(net, rpc) : null;
                if (peer != null && peer.IsReady()) return true;
                s_early++;
                Count(name);
                Census();
                return false;
            }
        }

        // ---- 3. latency echoes: open before join, capped per connection ----
        internal static bool EchoAllowed(ZRpc rpc, string name)
        {
            if (!On || rpc == null) return true;
            float now = Time.realtimeSinceStartup;
            if (!s_echo.TryGetValue(rpc, out Window w) || now - w.Start >= 1f) w = new Window { Start = now, Count = 0 };
            w.Count++;
            if (s_echo.Count >= MaxTracked && !s_echo.ContainsKey(rpc)) s_echo.Clear();   // bounded: a flood of new connections only resets the windows
            s_echo[rpc] = w;
            if (w.Count <= EchoPerSecond) return true;
            s_echoCapped++;
            Count(name + " (over " + EchoPerSecond + "/s)");
            Census();
            return false;
        }

        private static ZNetPeer Find(ZNet net, ZRpc rpc)
        {
            List<ZNetPeer> peers = net.GetPeers();   // the field itself, no copy
            for (int i = 0; i < peers.Count; i++) if (peers[i] != null && peers[i].m_rpc == rpc) return peers[i];
            return null;
        }

        private static string Describe(ZNetPeer peer)
        {
            string name = string.IsNullOrEmpty(peer.m_playerName) ? "(no name)" : peer.m_playerName;
            string where = "";
            try { where = peer.m_socket != null ? peer.m_socket.GetEndPointString() : ""; } catch { }
            return where.Length > 0 ? $"{name} ({where})" : name;
        }

        private static void Count(string name)
        {
            if (s_dropped.Count >= 64 && !s_dropped.ContainsKey(name)) name = "other";
            s_dropped.TryGetValue(name, out int n);
            s_dropped[name] = n + 1;
            if (s_saidSession) return;
            s_saidSession = true;
            LoggerOptions.LogInfo($"[Handshake] Handshake Safety dropped a message this session (first: {name}); counts every 30 s at Debug");
        }

        private static void Census()
        {
            float now = Time.realtimeSinceStartup;
            if (now < s_nextCensus) return;
            s_nextCensus = now + CensusSeconds;
            if (s_dropped.Count == 0) return;
            var sb = new System.Text.StringBuilder("[Handshake] last 30 s: ");
            sb.Append(s_repeats).Append(" repeated join message(s), ").Append(s_early).Append(" FGN message(s) before join, ").Append(s_echoCapped).Append(" echo(es) over the cap; by name:");
            foreach (var kv in s_dropped) sb.Append(' ').Append(kv.Key).Append(' ').Append(kv.Value).Append(',');
            sb.Length--;
            LoggerOptions.LogDebug(sb.ToString());
            s_dropped.Clear(); s_repeats = s_early = s_echoCapped = 0;
        }

        /// <summary>A world session ends: forget per-connection state (ZRpc objects are per connection).</summary>
        [HarmonyPatch(typeof(ZNet), "OnDestroy"), HarmonyPostfix]
        private static void OnWorldEnd() { s_echo.Clear(); s_warnedRepeat.Clear(); s_saidSession = false; }
    }
}
