using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using Unity.Profiling;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.93 ([fgn], lead 11-12, Tools\DESIGN_fgn_network_legs_20261112.md legs 1 and 7): two Debug-only censuses for the FGN network test legs.
    /// Both OFF by default and Prepare()-gated: with a key off its class is not patched at all (zero cost). Read at start.
    ///   [NetTraffic] (key "Net Traffic Census"): every 10 s, per connected peer: out / in KB/s (the socket's own counters, sampled once a second,
    ///     averaged), send queue bytes (avg / max), ping (avg / max) and ZDO packages sent to that peer (ZDOMan.SendZDOs calls that sent).
    ///   [RemoteMotion] (key "Remote Motion Census"): every 10 s, for each other player drawn on this client: drawn-vs-network position error
    ///     (transform vs its ZDO position, avg / max cm) and shake (frame-to-frame second difference of the drawn position, avg / max cm),
    ///     so Remote Motion ON vs OFF can be compared with a number. Clients and hosts only (GameCamera.LateUpdate, which a dedicated server lacks).
    /// </summary>
    internal static class NetLegCensus
    {
        public static ConfigEntry<bool> ConfigTraffic, ConfigMotion;

        public static void InitConfig(ConfigFile config)
        {
            ConfigTraffic = config.Bind("14 - Diagnostics", "Net Traffic Census", false,
                Cfg.Adv("Debug log every 10 s: per connected player (or the server), KB/s out and in, send queue, ping and world-update packages sent. Test aid; needs FGN Log Level Debug. Restart to change."));
            ConfigMotion = config.Bind("14 - Diagnostics", "Remote Motion Census", false,
                Cfg.Adv("Debug log every 10 s: for other players on your screen, how far the drawn body is from its network position and how much it shakes frame to frame (cm). Test aid; needs FGN Log Level Debug. Restart to change."));
        }

        internal static bool TrafficOn => ConfigTraffic != null && ConfigTraffic.Value;
        internal static bool MotionOn => ConfigMotion != null && ConfigMotion.Value;

        // ---------------- [NetTraffic] ----------------
        [HarmonyPatch]
        internal static class Traffic
        {
            private sealed class Row { public string Name; public float Out, In, Ping, PingMax; public long Queue; public int QueueMax, Samples, Packages; }
            private static readonly Dictionary<long, Row> s_rows = new Dictionary<long, Row>();
            private static float s_nextSample, s_nextReport;

            private static bool Prepare() => TrafficOn;

            private static ProfilerMarker s_pm_AfterSendZdos; private static bool s_pm_AfterSendZdos_ok;
            [HarmonyPatch(typeof(ZDOMan), "SendZDOs"), HarmonyPostfix]
            private static void AfterSendZdos(ZDOMan.ZDOPeer peer, bool __result)
            {
                using (FgnPm.Auto(ref s_pm_AfterSendZdos, ref s_pm_AfterSendZdos_ok, "FGN NetLegCensus.AfterSendZdos"))
                {
                    if (!TrafficOn) return;   // 1.6.98: can be attached live; key off again = idle
                    if (!__result || peer?.m_peer == null) return;
                    Get(peer.m_peer).Packages++;
                }
            }

            private static ProfilerMarker s_pm_AfterNetUpdate; private static bool s_pm_AfterNetUpdate_ok;
            [HarmonyPatch(typeof(ZNet), "Update"), HarmonyPostfix]
            private static void AfterNetUpdate(ZNet __instance)
            {
                using (FgnPm.Auto(ref s_pm_AfterNetUpdate, ref s_pm_AfterNetUpdate_ok, "FGN NetLegCensus.AfterNetUpdate"))
                {
                    if (!TrafficOn) { s_rows.Clear(); s_nextReport = 0f; return; }   // 1.6.98: can be attached live; key off again = idle, next on starts a fresh window
                    float now = Time.realtimeSinceStartup;
                    if (now < s_nextSample) return;
                    s_nextSample = now + 1f;
                    try
                    {
                        foreach (ZNetPeer p in __instance.GetConnectedPeers())
                        {
                            ISocket s = p?.m_socket; if (s == null) continue;
                            s.GetConnectionQuality(out _, out _, out int ping, out float o, out float i);
                            int q = s.GetSendQueueSize();
                            Row r = Get(p);
                            r.Out += o / 1024f; r.In += i / 1024f; r.Ping += ping; if (ping > r.PingMax) r.PingMax = ping;
                            r.Queue += q; if (q > r.QueueMax) r.QueueMax = q; r.Samples++;
                        }
                    }
                    catch (System.Exception e) { LoggerOptions.LogDebug($"[NetTraffic] sample threw {e.GetType().Name}: {e.Message}"); }
                    if (now < s_nextReport) return;
                    if (s_nextReport > 0f && s_rows.Count > 0)
                    {
                        var sb = new StringBuilder("[NetTraffic] last 10 s per peer:");
                        foreach (var kv in s_rows)
                        {
                            Row r = kv.Value; int n = Mathf.Max(1, r.Samples);
                            sb.Append(' ').Append(r.Name).Append(": out ").Append((r.Out / n).ToString("0.0")).Append(" KB/s, in ").Append((r.In / n).ToString("0.0"))
                              .Append(" KB/s, queue avg ").Append(r.Queue / n).Append(" B max ").Append(r.QueueMax).Append(" B, ping avg ").Append((r.Ping / n).ToString("0"))
                              .Append(" ms max ").Append(r.PingMax.ToString("0")).Append(" ms, ZDO packages ").Append(r.Packages).Append(';');
                        }
                        LoggerOptions.LogDebug(sb.ToString());
                    }
                    s_rows.Clear();
                    s_nextReport = now + 10f;
                }
            }

            private static Row Get(ZNetPeer p)
            {
                if (!s_rows.TryGetValue(p.m_uid, out Row r))
                    s_rows[p.m_uid] = r = new Row { Name = string.IsNullOrEmpty(p.m_playerName) ? p.m_uid.ToString() : p.m_playerName };
                return r;
            }
        }

        // ---------------- [RemoteMotion] ----------------
        [HarmonyPatch]
        internal static class Motion
        {
            private sealed class Track { public Vector3 P1, P2; public int Have; }
            private static readonly Dictionary<Player, Track> s_tracks = new Dictionary<Player, Track>();
            private static readonly List<Player> s_gone = new List<Player>();
            private static double s_errSum, s_shakeSum; private static float s_errMax, s_shakeMax; private static int s_n, s_players;
            private static float s_nextReport;

            private static bool Prepare() => MotionOn;

            [HarmonyPatch(typeof(GameCamera), "LateUpdate"), HarmonyPostfix]
            private static void AfterCameraLate()
            {
                if (!MotionOn) return;   // 1.6.98: can be attached live; key off again = idle
                try
                {
                    Player local = Player.m_localPlayer;
                    int seen = 0;
                    foreach (Player pl in Player.GetAllPlayers())
                    {
                        if (pl == null || pl == local) continue;
                        ZNetView nv = pl.m_nview; ZDO zdo = nv != null ? nv.GetZDO() : null;
                        if (zdo == null || nv.IsOwner()) continue;
                        seen++;
                        Vector3 p = pl.transform.position;
                        float err = Vector3.Distance(p, zdo.GetPosition()) * 100f;
                        s_errSum += err; if (err > s_errMax) s_errMax = err;
                        if (!s_tracks.TryGetValue(pl, out Track t)) s_tracks[pl] = t = new Track();
                        if (t.Have >= 2)
                        {
                            float shake = (p - 2f * t.P1 + t.P2).magnitude * 100f;
                            s_shakeSum += shake; if (shake > s_shakeMax) s_shakeMax = shake;
                        }
                        t.P2 = t.P1; t.P1 = p; if (t.Have < 2) t.Have++;
                        s_n++;
                    }
                    if (seen > s_players) s_players = seen;
                    float now = Time.realtimeSinceStartup;
                    if (now < s_nextReport) return;
                    if (s_nextReport > 0f && s_n > 0)
                        LoggerOptions.LogDebug($"[RemoteMotion] last 10 s: {s_players} remote player(s), {s_n} samples; position error avg {s_errSum / s_n:0.0} cm max {s_errMax:0.0} cm; shake avg {s_shakeSum / s_n:0.00} cm max {s_shakeMax:0.00} cm; Remote Motion {(RemoteMotion.ConfigEnabled != null && RemoteMotion.ConfigEnabled.Value ? "on" : "off")}");
                    s_errSum = s_shakeSum = 0; s_errMax = s_shakeMax = 0f; s_n = 0; s_players = 0;
                    s_gone.Clear(); foreach (var k in s_tracks.Keys) if (k == null) s_gone.Add(k);
                    foreach (var k in s_gone) s_tracks.Remove(k);
                    s_nextReport = now + 10f;
                }
                catch (System.Exception e) { LoggerOptions.LogDebug($"[RemoteMotion] census threw {e.GetType().Name}: {e.Message}"); }
            }
        }
    }
}
