using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod.AutoTune
{
    /// <summary>
    /// Client-side performance probe. Runs on first login to a server (or every login when
    /// configured to retune), measures hardware + latency + jitter + frame time + (optionally)
    /// downlink bandwidth, picks a LOW/MED/HIGH tier, applies it, and reports it back to
    /// the server for the admin's aggregate-suggestion view.
    ///
    /// Hard rule: the probe must NEVER kick a fragile client off. Every stage has a timeout
    /// that defaults to LOW tier rather than throwing. The bandwidth stage is gated behind
    /// a passing latency stage so clients with bad routes don't get hit with extra traffic.
    /// </summary>
    public static class AutoTuneProbe
    {
        public const string RpcPing        = "FiresGhetto.AutoTune.Ping";
        public const string RpcPong        = "FiresGhetto.AutoTune.Pong";
        public const string RpcBandwidthRequest      = "FiresGhetto.AutoTune.BwReq";
        public const string RpcBandwidthResponse     = "FiresGhetto.AutoTune.BwResp";
        public const string RpcUplinkRequest         = "FiresGhetto.AutoTune.UpReq";
        public const string RpcUplinkAck             = "FiresGhetto.AutoTune.UpAck";
        public const string RpcTierReport = "FiresGhetto.AutoTune.TierReport";
        public const string RpcProbeSlotRequest = "FiresGhetto.AutoTune.SlotReq";
        public const string RpcProbeSlotGrant   = "FiresGhetto.AutoTune.SlotGo";

        private const float FixedSettleFallbackSeconds = 10f;

        private const int BwPayloadMinBytes = 1024;
        // Below the config's 512 KB on purpose: a sample goes out as one RPC, one Steam message, and Steam refuses messages
        // over 512 KB (send limit, and the receiver's default RecvMaxMessageSize), so 512 KB plus the RPC header would never
        // arrive. The client measures the bytes it actually got, so a capped sample still reads true.
        private const int BwPayloadMaxBytes = 256 * 1024;
        private const int DefaultBwPayloadBytes = 128 * 1024;

        private const int UplinkPayloadBytes = 64 * 1024;
        private const float UplinkMinTransferMs = 15f;
        private const float UplinkSaturatedFraction = 0.8f;
        private const int PayloadPatternMultiplier = 1103515245;
        private const int PayloadPatternIncrement = 12345;
        private const int PayloadPatternShift = 8;

        private const float DefaultPlayerArrivalTimeoutSeconds = 180f;
        private const float DefaultPingTimeoutSeconds = 5f;

        // Retries for a latency probe that aborted because the client was still
        // loading rather than because the link is bad. Spaced far enough apart to
        // clear a heavy zone-population burst.
        private const int LatencyProbeMaxRetries = 3;
        private const float LatencyProbeRetryDelaySeconds = 45f;
        private const float FrameSampleSeconds = 5f;
        private const int BandwidthSampleCount = 3;
        private const float BandwidthTimeoutFactor = 1.5f;
        private const float MinBandwidthTimeoutSeconds = 2f;

        private const int HighTierCores = 8;
        private const int HighTierRamMb = 16 * 1024;
        private const int MediumTierCores = 4;
        private const int MediumTierRamMb = 8 * 1024;

        private const int HighTierMedianPingMs = 60;
        private const int HighTierP95PingMs = 100;
        private const int HighTierJitterMs = 20;
        private const int MediumTierMedianPingMs = 120;
        private const int MediumTierP95PingMs = 200;
        private const int MediumTierJitterMs = 50;

        private const float HighTierMedianFrameMs = 16.7f;
        private const float HighTierP95FrameMs = 33.4f;
        private const int FrameOutlierTrimPercent = 2;
        private const float MediumTierMedianFrameMs = 33.4f;
        private const float MediumTierP95FrameMs = 50f;

        private const float HighTierKbPerSec = 500f;
        private const float MediumTierKbPerSec = 200f;

        private const int PromotionObservations = 2;
        private const int DemotionObservations = 3;

        private const int FrameSampleCapacity = 300;
        private const float BandwidthSampleGapSeconds = 0.5f;
        private const float LatencyWarmupSettleSeconds = 0.3f;
        private const float LatencyPingGapSeconds = 0.2f;
        private const int LatencyAbortBadSamples = 2;   // pings at/over the abort threshold before the probe gives up
        private const int LatencyTrimMinSamples = 5;    // fewest samples before the worst one is dropped

        private const string RoundTripCommand = "fgn_rtt";
        private const int ManualTracePingCount = 20;
        private const int ManualTraceMaxPings = 100;
        private static bool _roundTripCommandRegistered;
        private static bool _manualTraceRunning;

        // Outstanding probe RPCs the client is waiting for. Keyed by seq id.
        private static readonly Dictionary<int, Stopwatch> _pingInflight = new Dictionary<int, Stopwatch>();
        private static readonly Dictionary<int, Stopwatch> _bwInflight   = new Dictionary<int, Stopwatch>();
        private static readonly Dictionary<int, int>       _bwRequested  = new Dictionary<int, int>();

        private static readonly Dictionary<int, long> _pingResultsMs = new Dictionary<int, long>();
        private static readonly Dictionary<int, BwResult> _bwResults = new Dictionary<int, BwResult>();
        private static readonly Dictionary<int, Stopwatch> _upInflight = new Dictionary<int, Stopwatch>();
        private static readonly Dictionary<int, BwResult>  _upResults  = new Dictionary<int, BwResult>();

        private struct BwResult
        {
            public int  Bytes;
            public long Ms;
        }

        private static int _nextSeq = 1;
        private static bool _probeRunning;
        private static bool _probeCompletedThisSession;

        // 1.6.64 ([lead] audit FLIP): other mods waited on this PRIVATE field by reflection. FgnApi.IsAutoTuneSettled /
        // FgnApi.AutoTuneSettled now publish it; every "completed" write goes through here so the event fires once per session.
        internal static bool ProbeCompletedThisSession => _probeCompletedThisSession;
        internal static event Action Completed;
        private static void SetProbeCompleted()
        {
            if (_probeCompletedThisSession) return;
            _probeCompletedThisSession = true;
            var handlers = Completed;
            if (handlers == null) return;
            foreach (Action h in handlers.GetInvocationList())
            {
                try { h(); }
                catch (Exception e) { LoggerOptions.LogWarning($"[AutoTune] an AutoTuneSettled handler threw: {e.GetType().Name}: {e.Message}"); }
            }
        }
        private static bool _sampleWasUnsettled;
        private static bool _probeSlotGranted;

        // Set true when Game.m_playerInitialSpawn fires — the canonical "player has
        // arrived in the world for the first time this session" event raised from
        // Game.UpdateRespawn right after SpawnPlayer returns and the "$text_player_arrived"
        // chat message broadcasts. Reset on peer disconnect. The probe coroutine waits
        // on this so a slow-loading modpack (where pre-spawn world download, chunk
        // preload, and dungeon spawn add up to 60s+) doesn't run the probe against a
        // player who isn't actually in the world yet.
        private static bool _playerArrivedInWorld;

        // Latency-probe result fields, written by DoLatencyProbe so multiple callers
        // (initial probe + rolling re-probes) can share the same coroutine.
        private static Tier        _latencyTier;
        private static int         _latencyMedianMs;
        private static int         _latencyP95Ms;
        private static int         _latencyJitterMs;
        private static List<long>  _latencyRawSamplesMs = new List<long>();
        private static bool        _latencyProbeAborted;

        // Cached at initial probe so rolling monitor doesn't have to re-sample fps/cpu.
        // Hardware doesn't change mid-session and FPS is stable enough on the same scene.
        private static Tier _sessionMachineTier = Tier.Medium;
        private static string _sessionServerKey = string.Empty;
        private static string _sessionHwHash = string.Empty;

        // Rolling monitor state — last N tier observations
        private static readonly Queue<Tier> _rollingTiers = new Queue<Tier>();
        private static bool _rollingMonitorActive;

        // Pending tier change awaiting its consecutive-observation streak.
        private static Tier _pendingRollingTier;
        private static int  _pendingRollingObservations;

        // Live coroutine handles so OnPeerDisconnected can hard-stop in-flight work
        // (prior probe still running, rolling monitor mid-cycle) and a fresh re-join
        // gets a fully clean slate instead of racing against a zombie coroutine that
        // mutates shared state.
        private static Coroutine _probeCoroutineHandle;
        private static Coroutine _rollingMonitorHandle;

        // Abort flag for in-flight coroutines. Set when ZNet.Shutdown / OnDestroy /
        // Disconnect fires. StopCoroutine should already kill the coroutine on its
        // next yield, but Unity's MonoBehaviour-to-coroutine binding is sometimes
        // flaky after a scene transition (e.g. host MonoBehaviour gets temporarily
        // disabled mid-yield), so we ALSO check this flag inside ping loops to break
        // out cleanly if StopCoroutine missed. Reset on every fresh probe kickoff.
        private static bool _probeAborted;

        /// <summary>
        /// Called from a ZNet.OnNewConnection postfix once per peer. Registers the probe
        /// RPCs on this peer in BOTH directions:
        ///   - server-side: it can answer Ping and BwReq from the client.
        ///   - client-side: it can receive Pong and BwResp from the server, and TierReport from a client.
        /// On the client this also kicks off the probe coroutine the first time we connect
        /// to a server peer (and the probe hasn't already run this session).
        /// </summary>
        public static void OnPeerConnected(ZNetPeer peer)
        {
            if (peer == null || peer.m_rpc == null) return;

            try
            {
                // Server-side handlers (no harm registering on client too — they just won't fire there
                // for inbound Ping/BwReq because clients only see their server peer reply).
                peer.m_rpc.Register<int>(RpcPing, OnRpcPing);
                peer.m_rpc.Register<int, int>(RpcBandwidthRequest, OnRpcBwReq);
                peer.m_rpc.Register<int, ZPackage>(RpcUplinkRequest, OnRpcUpReq);

                // Client-side handlers
                peer.m_rpc.Register<int>(RpcPong, OnRpcPong);
                peer.m_rpc.Register<int, ZPackage>(RpcBandwidthResponse, OnRpcBwResp);
                peer.m_rpc.Register<int, int>(RpcUplinkAck, OnRpcUpAck);

                // Server-side: receive client tier reports (handled by ServerAutoTune)
                peer.m_rpc.Register<int, int>(RpcTierReport, ServerAutoTune.OnTierReport);

                // Server-side: hand out probe slots so two clients never measure each other.
                peer.m_rpc.Register(RpcProbeSlotRequest, ServerAutoTune.OnProbeSlotRequest);

                // Client-side: the server's go-ahead for this client's probe.
                peer.m_rpc.Register(RpcProbeSlotGrant, OnRpcProbeSlotGrant);

                peer.m_rpc.Register<ZPackage>(RoundTripTrace.RpcProbeStages, RoundTripTrace.OnProbeStages);
            }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] Failed to register probe RPCs on peer: {ex.Message}");
                return;
            }

            // Server doesn't probe outwards. Only the client kicks off the probe when it sees
            // its server peer come up.
            if (ZNet.instance != null && ZNet.instance.IsServer()) return;

            if (_probeCompletedThisSession || _probeRunning) return;

            if (FiresGhettoNetworkMod.Instance == null) return;
            if (AutoTuneConfig.EnableClientAutoTune == null || !AutoTuneConfig.EnableClientAutoTune.Value) return;

            // Subscribe to the "player has arrived" event before kicking off the probe so
            // the coroutine can wait on the real spawn-complete moment instead of guessing
            // with a timer. Reflection-resolved (see SubscribePlayerArrival) because the
            // build references both assembly_valheim and Assembly-CSharp_publicized, and
            // direct `Game.m_playerInitialSpawn` produces a CS0229 ambiguity against the
            // duplicate `Game` types defined in both.
            _playerArrivedInWorld = false;
            SubscribePlayerArrival();

            // Clear the abort flag — a fresh server connect means a fresh session.
            // Disconnect handlers set this to true; we need it false so coroutine
            // self-checks don't immediately bail.
            _probeAborted = false;

            _probeCoroutineHandle = FiresGhettoNetworkMod.Instance.StartCoroutine(RunClientProbe(peer));
        }

        // ── Game.m_playerInitialSpawn reflection plumbing ───────────────────────────
        //
        // `Game` is defined in multiple referenced Valheim assemblies (vanilla +
        // publicized), so taking a direct compile-time reference to its static event
        // triggers a duplicate-symbol ambiguity. Reflection sidesteps that — we resolve
        // the event by name at runtime, against whichever loaded assembly happens to
        // define it. Cost is a one-time AppDomain scan; the subscribe/unsubscribe path
        // is cached after that.
        private static EventInfo _playerInitialSpawnEvent;
        private static Action _playerInitialSpawnHandler;
        private static bool _playerInitialSpawnEventResolved;

        private static EventInfo ResolvePlayerInitialSpawnEvent()
        {
            if (_playerInitialSpawnEventResolved) return _playerInitialSpawnEvent;
            _playerInitialSpawnEventResolved = true;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType("Game", throwOnError: false); }
                catch { continue; }
                if (t == null) continue;

                var evt = t.GetEvent("m_playerInitialSpawn", BindingFlags.Public | BindingFlags.Static);
                if (evt != null) { _playerInitialSpawnEvent = evt; return evt; }
            }

            LoggerOptions.LogWarning("[AutoTune] Could not resolve Game.m_playerInitialSpawn via reflection — arrival wait will fall back to its safety timeout.");
            return null;
        }

        private static void SubscribePlayerArrival()
        {
            var evt = ResolvePlayerInitialSpawnEvent();
            if (evt == null) return;
            if (_playerInitialSpawnHandler == null) _playerInitialSpawnHandler = OnPlayerInitialSpawn;

            try
            {
                // Remove-then-add keeps it idempotent across any OnPeerConnected re-entries.
                evt.RemoveEventHandler(null, _playerInitialSpawnHandler);
                evt.AddEventHandler(null, _playerInitialSpawnHandler);
            }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] Failed to subscribe to Game.m_playerInitialSpawn: {ex.Message}");
            }
        }

        private static void UnsubscribePlayerArrival()
        {
            var evt = _playerInitialSpawnEvent;
            if (evt == null || _playerInitialSpawnHandler == null) return;
            try { evt.RemoveEventHandler(null, _playerInitialSpawnHandler); }
            catch { /* best-effort */ }
        }

        /// <summary>
        /// Handler for <c>Game.m_playerInitialSpawn</c>. Fires once per world entry;
        /// flips the gate flag so the probe coroutine can advance past its arrival-wait
        /// loop. Unsubscribes itself so we don't accumulate references across reconnects.
        /// </summary>
        private static void OnPlayerInitialSpawn()
        {
            _playerArrivedInWorld = true;
            UnsubscribePlayerArrival();
            LoggerOptions.LogDebug("[AutoTune] Game.m_playerInitialSpawn fired — player is in the world.");
        }

        /// <summary>
        /// Reset the per-session flag when we disconnect so the probe can run again
        /// next time we join a different server.
        /// </summary>
        public static void OnPeerDisconnected()
        {
            // Trip the abort flag FIRST — any in-flight coroutine that yields between
            // here and the StopCoroutine call below will see this on its next yield
            // and bail itself out. Belt-and-suspenders against Unity occasionally
            // failing to terminate a coroutine cleanly across a scene transition.
            _probeAborted = true;

            // Hard-stop any probe / rolling-monitor coroutine still in flight from
            // the prior session. Without this they continue running on the global
            // FiresGhettoNetworkMod MonoBehaviour (which survives the disconnect)
            // and race against the next session's fresh probe — both writing to
            // the same shared state (_probeRunning, _probeCompletedThisSession,
            // _rollingTiers, etc.). The zombie usually loses the race but can
            // briefly poison the new probe's results.
            var host = FiresGhettoNetworkMod.Instance;
            if (host != null)
            {
                if (_probeCoroutineHandle != null)
                {
                    try { host.StopCoroutine(_probeCoroutineHandle); } catch { /* best-effort */ }
                    _probeCoroutineHandle = null;
                }
                if (_rollingMonitorHandle != null)
                {
                    try { host.StopCoroutine(_rollingMonitorHandle); } catch { /* best-effort */ }
                    _rollingMonitorHandle = null;
                }
            }

            _probeRunning = false;
            _probeCompletedThisSession = false;
            _rollingMonitorActive = false;
            _rollingTiers.Clear();
            _pendingRollingTier = Tier.Low;
            _pendingRollingObservations = 0;
            _pingInflight.Clear();
            _bwInflight.Clear();
            _bwRequested.Clear();
            _pingResultsMs.Clear();
            _bwResults.Clear();
            RoundTripTrace.ClearProbes();

            // Drop the arrival flag + handler so the next world entry starts from a clean
            // slate. Game.m_playerInitialSpawn is one-shot per Game instance, so a fresh
            // connection always needs a fresh subscription.
            _playerArrivedInWorld = false;
            UnsubscribePlayerArrival();
        }

        // ============================================================
        //  Server-side RPC handlers (echo work)
        // ============================================================

        private static void OnRpcPing(ZRpc rpc, int seq)
        {
            RoundTripTrace.AnswerLeg leg = RoundTripTrace.BeginAnswerLeg(rpc);
            try { rpc.Invoke(RpcPong, seq); }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] Ping echo failed: {ex.Message}");
                return;
            }
            RoundTripTrace.SendAnswerLeg(rpc, RoundTripTrace.RpcProbeStages, seq, leg);
        }

        private const float BwReplyIntervalSeconds = 1f;
        private const int MaxTrackedBwPeers = 256;
        private static readonly Dictionary<ZRpc, float> s_nextBwReply = new Dictionary<ZRpc, float>();

        private static void OnRpcBwReq(ZRpc rpc, int seq, int requestedBytes)
        {
            if (!HandshakeSafety.PeerGate.Accepted(rpc, "AutoTune bandwidth request")) return;   // 1.6.88 N31: the reply size is the asker's choice: joined players only
            float now = Time.realtimeSinceStartup;
            if (rpc == null || (s_nextBwReply.TryGetValue(rpc, out float next) && now < next)) return;
            s_nextBwReply[rpc] = now + BwReplyIntervalSeconds;
            if (s_nextBwReply.Count > MaxTrackedBwPeers) s_nextBwReply.Clear();
            // Anti-abuse: never allocate more than the cap, whatever the client asked for.
            int safeBytes = Mathf.Clamp(requestedBytes, BwPayloadMinBytes, BwPayloadMaxBytes);

            try
            {
                ZPackage pkg = new ZPackage();
                // Varied pattern, so the compression layer cannot squash the sample and flatter the link.
                byte[] payload = new byte[safeBytes];
                for (int i = 0; i < safeBytes; i++)
                {
                    payload[i] = (byte)((i * PayloadPatternMultiplier + PayloadPatternIncrement) >> PayloadPatternShift);
                }
                pkg.Write(payload);

                rpc.Invoke(RpcBandwidthResponse, seq, pkg);
            }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] Bandwidth echo failed: {ex.Message}");
            }
        }

        // ============================================================
        //  Client-side RPC handlers (record measurements)
        // ============================================================

        private static void OnRpcPong(ZRpc rpc, int seq)
        {
            RoundTripTrace.NotePongReceived(rpc, seq);
            Stopwatch sw;
            if (_pingInflight.TryGetValue(seq, out sw))
            {
                sw.Stop();
                _pingResultsMs[seq] = sw.ElapsedMilliseconds;
                _pingInflight.Remove(seq);
            }
        }

        private static void OnRpcProbeSlotGrant(ZRpc rpc)
        {
            _probeSlotGranted = true;
        }

        /// <summary>
        /// Asks the server to hand this client the probe slot and waits for the go-ahead, so two
        /// clients settling at the same moment cannot measure each other's probe traffic. A server
        /// without this mod never answers; the client proceeds once the timeout elapses and treats
        /// the sample as unsettled.
        /// </summary>
        private static void OnRpcUpReq(ZRpc rpc, int seq, ZPackage pkg)
        {
            if (!HandshakeSafety.PeerGate.Accepted(rpc, "AutoTune uplink request")) return;   // 1.6.88 N31
            int received = 0;
            try { received = pkg?.GetArray()?.Length ?? 0; } catch { }
            try { rpc.Invoke(RpcUplinkAck, seq, received); }
            catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] Uplink ack failed: {ex.Message}"); }
        }

        // CLIENT: the server confirmed receipt.
        private static void OnRpcUpAck(ZRpc rpc, int seq, int receivedBytes)
        {
            if (!_upInflight.TryGetValue(seq, out Stopwatch sw)) return;
            sw.Stop();
            _upResults[seq] = new BwResult { Bytes = receivedBytes, Ms = sw.ElapsedMilliseconds };
            _upInflight.Remove(seq);
        }

        private static IEnumerator WaitForProbeSlot(ZNetPeer serverPeer)
        {
            _probeSlotGranted = false;
            if (!TryInvoke(serverPeer, RpcProbeSlotRequest))
            {
                _sampleWasUnsettled = true;
                yield break;
            }

            float grantTimeout = AutoTuneConfig.ProbeSlotGrantTimeoutSeconds?.Value ?? AutoTuneConfig.DefaultProbeSlotGrantTimeoutSeconds;
            float waitedForGrant = 0f;
            while (!_probeSlotGranted && waitedForGrant < grantTimeout)
            {
                if (_probeAborted || ZNet.instance == null) yield break;
                if (serverPeer == null || serverPeer.m_rpc == null) yield break;
                yield return null;
                waitedForGrant += Time.unscaledDeltaTime;
            }

            if (_probeSlotGranted)
            {
                LoggerOptions.LogDebug($"[AutoTune] Server granted the probe slot after {waitedForGrant:0.0}s.");
                yield break;
            }

            LoggerOptions.LogDebug(
                $"[AutoTune] No probe slot granted within {grantTimeout:0}s — the server may not run this mod. "
                + "Probing anyway; this sample may not lower the applied tier.");
            _sampleWasUnsettled = true;
        }

        private static void OnRpcBwResp(ZRpc rpc, int seq, ZPackage pkg)
        {
            Stopwatch sw;
            if (_bwInflight.TryGetValue(seq, out sw))
            {
                sw.Stop();
                int requested;
                _bwRequested.TryGetValue(seq, out requested);
                int actualBytes = 0;
                try
                {
                    byte[] arr = pkg?.GetArray();
                    actualBytes = arr?.Length ?? requested;
                }
                catch { actualBytes = requested; }

                CapeCrashDiagnostics.Log($"AutoTune bandwidth response {seq}: {actualBytes} bytes after {sw.ElapsedMilliseconds} ms");
                _bwResults[seq] = new BwResult { Bytes = actualBytes, Ms = sw.ElapsedMilliseconds };
                _bwInflight.Remove(seq);
                _bwRequested.Remove(seq);
            }
        }

        // ============================================================
        //  The probe coroutine
        // ============================================================

        private static IEnumerator RunClientProbe(ZNetPeer serverPeer)
        {
            _probeRunning = true;

            // ---- 1. Wait for the player to actually arrive in the world ----
            // Heavy modpacks push the real spawn a minute or more past connect, and probing before it
            // measures world-init traffic rather than the link. The timeout is only a safety valve.
            float arrivalTimeout = AutoTuneConfig.PlayerArrivalTimeoutSeconds?.Value ?? DefaultPlayerArrivalTimeoutSeconds;
            float arrivalWait = 0f;
            while (!_playerArrivedInWorld && arrivalWait < arrivalTimeout)
            {
                // _probeAborted + ZNet.instance == null catch the main-menu logout case
                // that the per-peer check below misses: ZNetPeer.Dispose disposes m_rpc
                // but doesn't null serverPeer.m_rpc, so spinning here would otherwise
                // hold the coroutine alive until arrivalTimeout fires and then crash on
                // the cache lookup at main menu.
                if (_probeAborted || ZNet.instance == null) { ProbeAbort("aborted (disconnect/shutdown) while waiting for player arrival"); yield break; }
                if (serverPeer == null || serverPeer.m_rpc == null) { ProbeAbort("peer dropped while waiting for player arrival"); yield break; }
                yield return null;
                arrivalWait += Time.unscaledDeltaTime;
            }

            if (!_playerArrivedInWorld)
            {
                LoggerOptions.LogWarning($"[AutoTune] Game.m_playerInitialSpawn never fired within {arrivalTimeout:0}s — proceeding with probe anyway, results may be unreliable.");
            }
            else
            {
                LoggerOptions.LogDebug($"[AutoTune] Player arrived after {arrivalWait:0.0}s — settling before probe.");
            }

            // ---- 2. Post-arrival settle ----
            _sampleWasUnsettled = false;

            if (AutoTuneConfig.EnableSettleDetection?.Value ?? true)
            {
                yield return ProbeSettleDetector.WaitForQuietLink(serverPeer);
                if (_probeAborted || ZNet.instance == null) { ProbeAbort("aborted (disconnect/shutdown) while the link settled"); yield break; }
                if (ProbeSettleDetector.LastOutcome == SettleOutcome.LinkLost) { ProbeAbort("peer dropped while the link settled"); yield break; }
                if (ProbeSettleDetector.LastOutcome == SettleOutcome.ForcedAtCeiling) _sampleWasUnsettled = true;
            }
            else
            {
                float fixedSettleSeconds = AutoTuneConfig.ProbeStartDelaySeconds?.Value ?? FixedSettleFallbackSeconds;
                float settleWaited = 0f;
                while (settleWaited < fixedSettleSeconds)
                {
                    if (_probeAborted || ZNet.instance == null) { ProbeAbort("aborted (disconnect/shutdown) during post-arrival settle"); yield break; }
                    if (serverPeer == null || serverPeer.m_rpc == null) { ProbeAbort("peer dropped during post-arrival settle"); yield break; }
                    yield return null;
                    settleWaited += Time.unscaledDeltaTime;
                }
            }

            if (AutoTuneConfig.EnableProbeSlotHandshake?.Value ?? true)
            {
                yield return WaitForProbeSlot(serverPeer);
                if (_probeAborted || ZNet.instance == null) { ProbeAbort("aborted (disconnect/shutdown) while waiting for a probe slot"); yield break; }
                if (serverPeer == null || serverPeer.m_rpc == null) { ProbeAbort("peer dropped while waiting for a probe slot"); yield break; }
            }

            // ---- 2. Hardware fingerprint ----
            int cores  = Mathf.Max(1, SystemInfo.processorCount);
            int ramMb  = Mathf.Max(0, SystemInfo.systemMemorySize);
            string gpu = SystemInfo.graphicsDeviceName ?? "unknown";
            string hwHash = MakeHwHash(cores, ramMb, gpu);
            Tier cpuTier = ScoreCpuTier(cores, ramMb);

            // ---- 3. Cache lookup ----
            string serverKey = MakeServerKey(serverPeer);
            bool retuneEveryLogin = AutoTuneConfig.RetuneOnEveryLogin?.Value ?? false;
            if (!retuneEveryLogin)
            {
                // Wrap the cache lookup in defensive try/catch: AutoTuneCache uses
                // Newtonsoft.Json (typically brought in by Jotunn or other mods). If a
                // user's modset profile is missing Newtonsoft.Json the JIT throws
                // FileNotFoundException when AutoTuneCache.TryGet is first called —
                // and the catch INSIDE TryGet can't catch its own JIT failure, the
                // exception surfaces at the call site. Catching here means "treat as
                // no cache, run full probe" instead of crashing the coroutine and
                // leaving the tier stuck at the default.
                AutoTuneCache.CacheEntry cached = null;
                try
                {
                    cached = AutoTuneCache.TryGet(serverKey, hwHash);
                }
                catch (FileNotFoundException ex)
                {
                    LoggerOptions.LogWarning($"[AutoTune] Cache dep missing ({ex.FileName ?? "Newtonsoft.Json"}); running full probe instead of cached fast-path.");
                }
                catch (TypeLoadException ex)
                {
                    LoggerOptions.LogWarning($"[AutoTune] Cache type load failed ({ex.Message}); running full probe.");
                }
                catch (Exception ex)
                {
                    LoggerOptions.LogWarning($"[AutoTune] Cache lookup threw {ex.GetType().Name}: {ex.Message}; running full probe.");
                }
                if (cached != null)
                {
                    LoggerOptions.LogDebug($"[AutoTune] Using cached tier for {serverKey}: {cached.Tier} (probed {(int)(DateTime.UtcNow - cached.TimestampUtc).TotalDays}d ago)");
                    AutoTuneState.SetClientUplink(cached.UplinkBytes, cached.UplinkIsLimit);
                    AutoTuneState.SetClient(cached.Tier, cached.PingMedianMs);
                    CapeCrashDiagnostics.Log($"AutoTune using cached tier {cached.Tier}");
                    ApplyClientTier(cached.Tier);
                    SendTierReport(serverPeer, cached.Tier, cached.PingMedianMs);
                    SetProbeCompleted();   // 1.6.64: raises FgnApi.AutoTuneSettled
                    _probeRunning = false;
                    VAGhettoLoadSummary.EmitAutoTune("cached", cached.Tier.ToString());

                    // Rolling monitor still kicks in on cached hits — the cached tier
                    // could be stale (network conditions changed since last session)
                    // and the monitor will revalidate on its first re-probe interval.
                    // Use cpuTier as a conservative machine ceiling; we skip the fps
                    // sample on cache hit to keep the path quick.
                    _sessionServerKey   = serverKey;
                    _sessionHwHash      = hwHash;
                    _sessionMachineTier = cpuTier;
                    if (FiresGhettoNetworkMod.Instance != null)
                        _rollingMonitorHandle = FiresGhettoNetworkMod.Instance.StartCoroutine(RunRollingMonitor(serverPeer));

                    yield break;
                }
            }

            LoggerOptions.LogDebug($"[AutoTune] Starting probe — cores={cores}, RAM={ramMb}MB, GPU={gpu}");
            CapeCrashDiagnostics.Log("AutoTune probe starting");

            // Stash session-scoped state so the rolling monitor can reuse it
            // without re-detecting hardware or re-resolving the cache key.
            _sessionServerKey = serverKey;
            _sessionHwHash    = hwHash;

            // ---- 4. Latency probe ----
            // A stalling main thread cannot process a ping echo, so the samples
            // measure the stall rather than the link — a 54 ms connection has been
            // seen reporting [392,112,308,214,983,621,1615,2864,4384]. Treating
            // that first abort as the answer pinned a good client to LOW for the
            // whole session. An abort now means "ask again later", and only a
            // client that cannot answer across several attempts is really LOW.
            int latencyAttempt = 0;
            while (true)
            {
                yield return DoLatencyProbe(serverPeer, "probe");
                if (!_latencyProbeAborted) break;

                latencyAttempt++;
                if (latencyAttempt > LatencyProbeMaxRetries)
                {
                    LoggerOptions.LogDebug($"[AutoTune] Latency probe aborted on all {latencyAttempt} attempt(s) (raw=[{string.Join(",", _latencyRawSamplesMs)}]) — defaulting to LOW tier, skipping bandwidth probe.");
                    Finalize(serverKey, hwHash, Tier.Low, _latencyMedianMs, serverPeer);
                    yield break;
                }

                LoggerOptions.LogDebug($"[AutoTune] Latency probe attempt {latencyAttempt} aborted (raw=[{string.Join(",", _latencyRawSamplesMs)}]) — " +
                                      $"the main thread is still busy loading; retrying in {LatencyProbeRetryDelaySeconds:0}s.");
                yield return new WaitForSeconds(LatencyProbeRetryDelaySeconds);

                if (_probeAborted || ZNet.instance == null) yield break;
                if (serverPeer == null || serverPeer.m_rpc == null) yield break;
            }

            int  pingMedian = _latencyMedianMs;
            Tier netTier    = _latencyTier;

            LoggerOptions.LogDebug(
                $"[AutoTune] Latency: raw=[{string.Join(",", _latencyRawSamplesMs)}] trimmed→ median={pingMedian}ms "
                + $"p95={_latencyP95Ms}ms iqrJitter={_latencyJitterMs}ms → {netTier} "
                + $"(transport ping {DescribeTransportPing(serverPeer)})");

            // ---- 5. Frame-time sample (5s passive) ----
            Tier fpsTier = Tier.Medium;
            {
                List<float> frameMs = new List<float>(FrameSampleCapacity);
                float collected = 0f;
                while (collected < FrameSampleSeconds)
                {
                    yield return null;
                    float dt = Time.unscaledDeltaTime;
                    if (dt > 0f && dt < 1f) frameMs.Add(dt * 1000f);
                    collected += dt;
                }

                if (frameMs.Count > 0)
                {
                    int droppedFrames = frameMs.Count * FrameOutlierTrimPercent / 100;
                    List<float> trimmedFrameMs = TrimWorstFloat(frameMs, droppedFrames);
                    float rawP95    = P95Float(frameMs);
                    float fpsMedian = MedianFloat(trimmedFrameMs);
                    float fpsP95    = P95Float(trimmedFrameMs);
                    fpsTier         = ScoreFpsTier(fpsMedian, fpsP95);
                    LoggerOptions.LogDebug(
                        $"[AutoTune] Frame time: median={fpsMedian:0.0}ms p95={fpsP95:0.0}ms "
                        + $"(raw p95={rawP95:0.0}ms, dropped {droppedFrames}/{frameMs.Count} worst) → {fpsTier}");
                }
            }

            // ---- 6. Bandwidth probe ----
            // Runs whatever the latency tier is. Gating it behind a MED/HIGH latency meant a LOW reading
            // suppressed the one measurement able to contradict it, and a LOW reading is exactly the case
            // worth a second opinion: a round trip inflated by frame scheduling looks identical to a bad
            // path until throughput says otherwise.
            float bwKbPerSec = -1f;
            bool bwProbeCompleted = false;

            {
                // Peak of several samples: one alone can land while the server is busy with another peer.
                int payloadBytes = AutoTuneConfig.ProbeBandwidthPayloadBytes?.Value ?? DefaultBwPayloadBytes;
                float bwTimeout = Mathf.Max(MinBandwidthTimeoutSeconds, (AutoTuneConfig.ProbePingTimeoutSeconds?.Value ?? DefaultPingTimeoutSeconds) * BandwidthTimeoutFactor);
                int sampleCount = BandwidthSampleCount;
                List<float> bwSamples = new List<float>(sampleCount);
                int timeouts = 0;

                for (int s = 0; s < sampleCount; s++)
                {
                    if (serverPeer == null || serverPeer.m_rpc == null) break;

                    int seq = NextSeq();
                    Stopwatch sw = Stopwatch.StartNew();
                    _bwInflight[seq] = sw;
                    _bwRequested[seq] = payloadBytes;

                    CapeCrashDiagnostics.Log($"AutoTune bandwidth sample {s + 1}/{sampleCount}: requesting {payloadBytes} bytes");
                    bool sent = TryInvoke(serverPeer, RpcBandwidthRequest, seq, payloadBytes);
                    if (!sent)
                    {
                        _bwInflight.Remove(seq);
                        _bwRequested.Remove(seq);
                        break;
                    }

                    float waitSec = 0f;
                    while (_bwInflight.ContainsKey(seq) && waitSec < bwTimeout)
                    {
                        yield return null;
                        waitSec += Time.unscaledDeltaTime;
                    }

                    if (_bwInflight.ContainsKey(seq))
                    {
                        _bwInflight.Remove(seq);
                        _bwRequested.Remove(seq);
                        timeouts++;
                    }
                    else if (_bwResults.TryGetValue(seq, out BwResult bwRes))
                    {
                        _bwResults.Remove(seq);
                        if (bwRes.Ms > 0)
                        {
                            float kbps = (bwRes.Bytes / 1024f) / (bwRes.Ms / 1000f);
                            bwSamples.Add(kbps);
                        }
                    }

                    // Brief gap between samples — let any queued traffic clear before we
                    // hit the server again. Without this the second/third sample can show
                    // back-pressure from our own previous sample.
                    if (s < sampleCount - 1) yield return new WaitForSeconds(BandwidthSampleGapSeconds);
                }

                if (bwSamples.Count > 0)
                {
                    // Peak (max) wins — this is the LEAST contended sample we got, and
                    // therefore the closest estimate of the link's actual capacity.
                    float peak = bwSamples[0];
                    foreach (var v in bwSamples) if (v > peak) peak = v;
                    bwKbPerSec = peak;
                    bwProbeCompleted = true;
                    LoggerOptions.LogDebug($"[AutoTune] Bandwidth: samples=[{string.Join(",", bwSamples.ConvertAll(v => v.ToString("0")))}] KB/s, peak={bwKbPerSec:0} KB/s, timeouts={timeouts}");
                }
                else if (timeouts > 0)
                {
                    LoggerOptions.LogDebug($"[AutoTune] Bandwidth probe: all {timeouts} samples timed out — treated as bandwidth-bad signal.");
                    bwKbPerSec = 0f;
                    bwProbeCompleted = true;
                }
            }

            // ---- 6b. Uplink probe: the client sends, the server acks, the measured RTT is subtracted ----
            {
                int capBytes = EffectiveConfig.SteamSendRateMax();   // what Steam allowed us to send
                float upTimeout = Mathf.Max(MinBandwidthTimeoutSeconds,
                    (AutoTuneConfig.ProbePingTimeoutSeconds?.Value ?? DefaultPingTimeoutSeconds) * BandwidthTimeoutFactor);

                // Varied pattern so the compression layer cannot squash the sample and flatter the line.
                byte[] upPayload = new byte[UplinkPayloadBytes];
                for (int i = 0; i < upPayload.Length; i++)
                    upPayload[i] = (byte)((i * PayloadPatternMultiplier + PayloadPatternIncrement) >> PayloadPatternShift);

                float upPeak = -1f;
                int upAnswered = 0, upTimeouts = 0, upInstant = 0;

                for (int s = 0; s < BandwidthSampleCount; s++)
                {
                    if (serverPeer == null || serverPeer.m_rpc == null) break;

                    int seq = NextSeq();
                    var pkg = new ZPackage();
                    pkg.Write(upPayload);
                    _upInflight[seq] = Stopwatch.StartNew();
                    if (!TryInvoke(serverPeer, RpcUplinkRequest, seq, pkg)) { _upInflight.Remove(seq); break; }

                    float waited = 0f;
                    while (_upInflight.ContainsKey(seq) && waited < upTimeout)
                    {
                        yield return null;
                        waited += Time.unscaledDeltaTime;
                    }

                    if (_upInflight.ContainsKey(seq)) { _upInflight.Remove(seq); upTimeouts++; }
                    else if (_upResults.TryGetValue(seq, out BwResult up))
                    {
                        _upResults.Remove(seq);
                        upAnswered++;
                        float transferMs = up.Ms - Mathf.Max(0, pingMedian);
                        if (transferMs < UplinkMinTransferMs) upInstant++;          // RTT-dominated: fast
                        else
                        {
                            float bytesPerSec = up.Bytes / (transferMs / 1000f);
                            if (bytesPerSec > upPeak) upPeak = bytesPerSec;       // least-contended sample
                        }
                    }

                    if (s < BandwidthSampleCount - 1) yield return new WaitForSeconds(BandwidthSampleGapSeconds);
                }

                if (upAnswered == 0)
                {
                    // Silence means UNKNOWN, never thin: an older FGN server has no handler for this RPC.
                    AutoTuneState.SetClientUplink(-1, false);
                    LoggerOptions.LogDebug($"[AutoTune] Upload: no answer ({upTimeouts} timeout(s)) - server may predate the "
                        + "upload probe. Treating upload as unknown; tier values stand.");
                }
                else if (upPeak < 0f || upInstant == upAnswered)
                {
                    AutoTuneState.SetClientUplink(-1, false);
                    LoggerOptions.LogDebug("[AutoTune] Upload: payload cleared within one round trip - not the limit.");
                }
                else if (upPeak >= capBytes * UplinkSaturatedFraction)
                {
                    AutoTuneState.SetClientUplink((int)upPeak, false);
                    LoggerOptions.LogDebug($"[AutoTune] Upload: at least {upPeak / 1024f:0} KB/s (reached the "
                        + $"{capBytes / 1024} KB/s send cap) - not the limit.");
                }
                else
                {
                    AutoTuneState.SetClientUplink((int)upPeak, true);
                    LoggerOptions.LogDebug($"[AutoTune] Upload: {upPeak / 1024f:0} KB/s against a {capBytes / 1024} KB/s "
                        + "send cap - the line is the limit.");
                }
            }

            // ---- 7. Final tier — two-axis combine ----
            Tier machineTier = MinTier(cpuTier, fpsTier);
            Tier latencyTier = netTier;     // already pure-latency, before any BW adjustment
            Tier finalTier   = ComputeFinalTier(machineTier, latencyTier, bwKbPerSec, bwProbeCompleted);

            // Stash for the rolling monitor — machine tier is fixed for the session.
            _sessionMachineTier = machineTier;

            LoggerOptions.LogDebug($"[AutoTune] Final tier: machine={machineTier} (cpu={cpuTier} fps={fpsTier}) latency={latencyTier} bw={(bwProbeCompleted ? bwKbPerSec.ToString("0") + "KB/s" : "n/a")} → {finalTier}");

            Finalize(serverKey, hwHash, finalTier, pingMedian, serverPeer);

            // Hand off to rolling monitor for the rest of the session
            if (FiresGhettoNetworkMod.Instance != null)
                _rollingMonitorHandle = FiresGhettoNetworkMod.Instance.StartCoroutine(RunRollingMonitor(serverPeer));
        }

        /// <summary>
        /// Capability-ceiling tier combine. The machine tier (min of cpu + fps) is
        /// the CEILING — a good connection can never push the client above what its
        /// hardware can actually deliver. Only a genuinely BAD link pulls the tier
        /// DOWN, and only by 'Link Downgrade Cap' steps (default 1), floored at Low.
        /// A strong PC on a 170ms link lands MED, not LOW; okay/medium ping costs
        /// nothing. Bandwidth is a confirming signal only: it can push the link tier
        /// down one step, never touch the machine tier. Replaces the old
        /// min(machine, latency) collapse that floored capable clients on a bad ping.
        /// </summary>
        private static Tier ComputeFinalTier(Tier machineTier, Tier latencyTier, float bwKbPerSec, bool bwProbeCompleted)
        {
            Tier linkTier = latencyTier;

            // Bandwidth confirms a constrained link by pushing the link tier down one
            // step (never up, never onto the machine tier). It takes BOTH mediocre ping
            // AND poor throughput to flag a link as bad — a clean-ping link with a fuzzy
            // bandwidth sample is not penalized.
            if (bwProbeCompleted)
            {
                Tier bwTier = ScoreBwTier(bwKbPerSec);
                if ((int)bwTier < (int)linkTier)
                {
                    linkTier = StepTowardLow(linkTier, 1);
                }
                else if (linkTier == Tier.Low && bwTier == Tier.High)
                {
                    // A link that just sustained a high-throughput transfer is not a bad path, whatever the
                    // round trip said: on a fast link the RPC round trip is dominated by frame scheduling
                    // and send queueing. Medium is enough to stop the downgrade without claiming the link
                    // is pristine — a genuinely bad path cannot produce this throughput to begin with.
                    linkTier = Tier.Medium;
                    LoggerOptions.LogDebug(
                        $"[AutoTune] Latency scored Low but the link sustained {bwKbPerSec:0} KB/s — treating the link as Medium. "
                        + "A round trip inflated by scheduling is not a bad connection.");
                }
            }

            // Only a bad (Low) link triggers a downgrade. MED/HIGH link → machine tier stands.
            if (linkTier != Tier.Low)
                return machineTier;

            int cap = AutoTuneConfig.LinkDowngradeCap?.Value ?? 1;
            return StepTowardLow(machineTier, cap);
        }

        // Clamped decrement through the enum values rather than assuming the int layout.
        private static Tier StepTowardLow(Tier tier, int steps)
        {
            int target = (int)tier - System.Math.Max(0, steps);
            int floor = (int)Tier.Low;
            return (Tier)System.Math.Max(floor, target);
        }

        /// <summary>
        /// The transport's own round-trip figure, for comparison against the RPC round trip measured
        /// above. A large gap between them means the delay is in frame scheduling and send queueing
        /// rather than the path. ZSteamSocket reports Steam's real ping; a crossplay link inherits
        /// ZNetStats, which always reports zero, so there is nothing to compare there.
        /// </summary>
        private static string DescribeTransportPing(ZNetPeer serverPeer)
        {
            if (serverPeer == null) return "n/a";
            if (NetworkingRatesGroup.IsCrossplay(serverPeer)) return "n/a, crossplay reports none";
            try
            {
                ISocket socket = NetworkingRatesGroup.UnwrapSocket(serverPeer.m_socket);
                if (socket == null) return "n/a";
                float localQuality, remoteQuality, outBytesPerSecond, inBytesPerSecond;
                int transportPingMs;
                socket.GetConnectionQuality(out localQuality, out remoteQuality, out transportPingMs, out outBytesPerSecond, out inBytesPerSecond);
                return transportPingMs + "ms";
            }
            catch { return "n/a"; }
        }

        private static Tier ScoreBwTier(float kbPerSec)
        {
            if (kbPerSec >= HighTierKbPerSec) return Tier.High;
            if (kbPerSec >= MediumTierKbPerSec) return Tier.Medium;
            return Tier.Low;
        }

        // ============================================================
        //  Latency probe (reusable for initial + rolling re-probes)
        // ============================================================

        /// <summary>
        /// Warmup ping plus N timed pings into the _latency* fields, shared by the initial probe and the
        /// rolling monitor. The probe shares Valheim's socket, so samples stuck behind a real payload skew
        /// jitter and p95 even on a fast link: the warmup clears slow-start and drains the outbound queue,
        /// the worst sample is trimmed, jitter is the IQR rather than the range, and a LOW abort needs two
        /// bad pings instead of one straggler.
        /// </summary>
        private static IEnumerator DoLatencyProbe(ZNetPeer serverPeer, string traceLabel)
        {
            int   pingCount      = AutoTuneConfig.ProbePingCount?.Value ?? 10;
            float pingTimeoutSec = AutoTuneConfig.ProbePingTimeoutSeconds?.Value ?? 5f;
            int   pingAbortMs    = AutoTuneConfig.ProbePingAbortMs?.Value ?? 2000;

            _latencyProbeAborted = false;
            _latencyRawSamplesMs   = new List<long>(pingCount);

            // Warmup ping — discarded result, just primes the path.
            if (serverPeer != null && serverPeer.m_rpc != null)
            {
                int warmSeq = NextSeq();
                _pingInflight[warmSeq] = Stopwatch.StartNew();
                if (TryInvoke(serverPeer, RpcPing, warmSeq))
                {
                    float warmWait = 0f;
                    while (_pingInflight.ContainsKey(warmSeq) && warmWait < pingTimeoutSec)
                    {
                        yield return null;
                        warmWait += Time.unscaledDeltaTime;
                    }
                }
                _pingInflight.Remove(warmSeq);
                _pingResultsMs.Remove(warmSeq);
                yield return new WaitForSeconds(LatencyWarmupSettleSeconds);
            }

            var tracedSeqs = new List<int>(pingCount);
            int badSamples = 0;
            for (int i = 0; i < pingCount; i++)
            {
                if (serverPeer == null || serverPeer.m_rpc == null) break;

                // Bail mid-probe if a disconnect/shutdown tripped the abort flag.
                // Without this check the probe runs all 10 pings against a dead
                // peer (each timing out at 5s) before yielding back to the rolling
                // loop's outer ZNet.instance check, spamming "Rolling re-probe
                // aborted (raw=[2000,2000,...])" lines after the user has already
                // logged out to main menu.
                if (_probeAborted || ZNet.instance == null) break;

                int seq = NextSeq();
                RoundTripTrace.NotePingSent(seq, serverPeer);
                Stopwatch sw = Stopwatch.StartNew();
                _pingInflight[seq] = sw;

                if (!TryInvoke(serverPeer, RpcPing, seq))
                {
                    _pingInflight.Remove(seq);
                    break;
                }
                tracedSeqs.Add(seq);

                float waitedSec = 0f;
                while (_pingInflight.ContainsKey(seq) && waitedSec < pingTimeoutSec)
                {
                    yield return null;
                    waitedSec += Time.unscaledDeltaTime;
                }

                long sample;
                if (_pingInflight.ContainsKey(seq))
                {
                    _pingInflight.Remove(seq);
                    sample = pingAbortMs;
                }
                else if (_pingResultsMs.TryGetValue(seq, out long rtt))
                {
                    _pingResultsMs.Remove(seq);
                    sample = rtt;
                }
                else
                {
                    continue;
                }
                _latencyRawSamplesMs.Add(sample);

                if (sample >= pingAbortMs) badSamples++;

                if (badSamples >= LatencyAbortBadSamples)
                {
                    _latencyProbeAborted = true;
                    _latencyTier    = Tier.Low;
                    _latencyMedianMs = (int)ComputeMedian(_latencyRawSamplesMs);
                    _latencyP95Ms    = pingAbortMs;
                    _latencyJitterMs = pingAbortMs;
                    RoundTripTrace.Report(tracedSeqs, traceLabel);
                    yield break;
                }

                yield return new WaitForSeconds(LatencyPingGapSeconds);
            }
            RoundTripTrace.Report(tracedSeqs, traceLabel);

            if (_latencyRawSamplesMs.Count == 0)
            {
                _latencyProbeAborted  = true;
                _latencyTier     = Tier.Low;
                _latencyMedianMs = 0;
                _latencyP95Ms    = 0;
                _latencyJitterMs = 0;
                yield break;
            }

            // Outlier trimming — drop worst sample (10% @ 10 pings).
            List<long> trimmed = TrimWorst(_latencyRawSamplesMs, dropCount: _latencyRawSamplesMs.Count >= LatencyTrimMinSamples ? 1 : 0);

            _latencyMedianMs = (int)ComputeMedian(trimmed);
            _latencyP95Ms    = (int)ComputeP95(trimmed);
            _latencyJitterMs = ComputeIqrJitter(trimmed);
            _latencyTier     = ScoreNetTier(_latencyMedianMs, _latencyP95Ms, _latencyJitterMs);
        }

        internal static void RegisterRoundTripCommand()
        {
            if (_roundTripCommandRegistered) return;
            _roundTripCommandRegistered = true;
            new Terminal.ConsoleCommand(RoundTripCommand,
                $"[count] FGN diagnostic: time round trips to the server (default {ManualTracePingCount}) and split each into its "
                + "stages: this client's send queue, the server's wait for its next frame, the reply's queue on the server and this "
                + "client's wait for its own frame. Results go to this console and LogOutput.log.",
                new Terminal.ConsoleEvent(OnRoundTripCommand), isCheat: true);
        }

        private static void OnRoundTripCommand(Terminal.ConsoleEventArgs args)
        {
            ZNetPeer serverPeer = ZNet.instance != null && !ZNet.instance.IsServer() ? ZNet.instance.GetServerPeer() : null;
            if (serverPeer?.m_rpc == null || FiresGhettoNetworkMod.Instance == null)
            {
                args.Context?.AddString($"{RoundTripCommand}: run this on a client connected to a server.");
                return;
            }
            if (_manualTraceRunning)
            {
                args.Context?.AddString($"{RoundTripCommand}: already timing round trips; the results follow when it finishes.");
                return;
            }

            int pingCount = args.TryParameterInt(1, out int requested) ? Mathf.Clamp(requested, 1, ManualTraceMaxPings) : ManualTracePingCount;
            args.Context?.AddString($"{RoundTripCommand}: timing {pingCount} round trips to the server...");
            FiresGhettoNetworkMod.Instance.StartCoroutine(RunManualTrace(serverPeer, pingCount, args.Context));
        }

        private static IEnumerator RunManualTrace(ZNetPeer serverPeer, int pingCount, Terminal console)
        {
            _manualTraceRunning = true;
            float pingTimeoutSec = AutoTuneConfig.ProbePingTimeoutSeconds?.Value ?? DefaultPingTimeoutSeconds;
            var tracedSeqs = new List<int>(pingCount);
            for (int i = 0; i < pingCount; i++)
            {
                if (_probeAborted || ZNet.instance == null || serverPeer.m_rpc == null) break;

                int seq = NextSeq();
                RoundTripTrace.NotePingSent(seq, serverPeer);
                _pingInflight[seq] = Stopwatch.StartNew();
                if (!TryInvoke(serverPeer, RpcPing, seq))
                {
                    _pingInflight.Remove(seq);
                    break;
                }
                tracedSeqs.Add(seq);

                float waitedSec = 0f;
                while (_pingInflight.ContainsKey(seq) && waitedSec < pingTimeoutSec)
                {
                    yield return null;
                    waitedSec += Time.unscaledDeltaTime;
                }
                _pingInflight.Remove(seq);
                _pingResultsMs.Remove(seq);
                yield return new WaitForSeconds(LatencyPingGapSeconds);
            }

            foreach (string line in RoundTripTrace.Report(tracedSeqs, RoundTripCommand))
                if (console != null) console.AddString(line);
            _manualTraceRunning = false;
        }

        // ============================================================
        //  Rolling monitor (continuous re-probe over the session)
        // ============================================================

        /// <summary>
        /// Re-probes latency on an interval once the initial probe settles, taking the mode of a rolling
        /// buffer and only applying it after PromotionObservations (or DemotionObservations) consecutive
        /// agreeing cycles. Mode alone oscillates when latency sits on a tier threshold; demotion is stricter
        /// because losing performance to one bad probe costs more than briefly punching above weight.
        /// Latency only, since FPS is captured once and a re-run bandwidth stage hits the same bottleneck.
        /// </summary>
        private static IEnumerator RunRollingMonitor(ZNetPeer serverPeer)
        {
            if (!(AutoTuneConfig.EnableRollingMonitor?.Value ?? true)) yield break;
            if (_rollingMonitorActive) yield break;
            _rollingMonitorActive = true;

            float intervalMin = AutoTuneConfig.RollingMonitorIntervalMinutes?.Value ?? 5f;
            int   windowSize  = AutoTuneConfig.RollingMonitorWindow?.Value ?? 5;
            float intervalSec = intervalMin * 60f;

            // Seed buffer with the initial tier so the first re-probe doesn't immediately
            // shift the consensus on a single observation.
            _rollingTiers.Clear();
            _rollingTiers.Enqueue(AutoTuneState.ClientTier);

            // Reset the consecutive-observation streak — fresh rolling session starts
            // aligned with the currently-applied tier (no pending change in flight).
            _pendingRollingTier = AutoTuneState.ClientTier;
            _pendingRollingObservations = 0;

            LoggerOptions.LogDebug($"[AutoTune] Rolling monitor started — re-probe every {intervalMin:0}min, window={windowSize}");

            while (_probeCompletedThisSession)
            {
                // Top-of-loop fast bail: if a disconnect/shutdown happened during the
                // last DoLatencyProbe and the abort flag was tripped, terminate the
                // rolling monitor now instead of running another sleep+probe cycle.
                if (_probeAborted || ZNet.instance == null) { _rollingMonitorActive = false; yield break; }

                // Sleep the interval, abort if peer drops or session ends.
                // ZNet.instance check covers main-menu logout: ZNet.Shutdown clears the
                // singleton even when the per-peer Disconnect hook misses (StopAll
                // calls ZNetPeer.Dispose which doesn't null serverPeer.m_rpc, so the
                // direct peer check below isn't enough on its own).
                float waited = 0f;
                while (waited < intervalSec)
                {
                    yield return new WaitForSeconds(1f);
                    waited += 1f;
                    // 1.6.98: the interval, window and on/off are re-read every second, so a live change takes effect now (was read once at start).
                    if (!(AutoTuneConfig.EnableRollingMonitor?.Value ?? true))
                    {
                        LoggerOptions.LogLive("Enable Rolling Monitor", false, "rolling re-probe stopped for this session");
                        _rollingMonitorActive = false; yield break;
                    }
                    intervalSec = (AutoTuneConfig.RollingMonitorIntervalMinutes?.Value ?? intervalMin) * 60f;
                    windowSize  = AutoTuneConfig.RollingMonitorWindow?.Value ?? windowSize;
                    if (_probeAborted)                                  { _rollingMonitorActive = false; yield break; }
                    if (ZNet.instance == null)                          { _rollingMonitorActive = false; yield break; }
                    if (serverPeer == null || serverPeer.m_rpc == null) { _rollingMonitorActive = false; yield break; }
                    if (!_probeCompletedThisSession)                    { _rollingMonitorActive = false; yield break; }
                }

                // One more check after the long sleep before kicking off the probe.
                if (_probeAborted || ZNet.instance == null) { _rollingMonitorActive = false; yield break; }
                if (!(AutoTuneConfig.EnableRollingMonitor?.Value ?? true)) { _rollingMonitorActive = false; yield break; }   // 1.6.98: turned off live

                yield return DoLatencyProbe(serverPeer, "re-probe");

                // Post-probe check: if abort was set DURING DoLatencyProbe, bail before
                // we read _latencyProbeAborted (which is set to true on legitimate aborts too).
                if (_probeAborted || ZNet.instance == null) { _rollingMonitorActive = false; yield break; }

                if (_latencyProbeAborted)
                {
                    LoggerOptions.LogDebug($"[AutoTune] Rolling re-probe aborted (raw=[{string.Join(",", _latencyRawSamplesMs)}]); leaving tier at {AutoTuneState.ClientTier}.");
                    continue;
                }

                // Combine fresh latency tier with stable machine tier using existing rule
                Tier observedFinal = ComputeFinalTier(_sessionMachineTier, _latencyTier, /*bw*/ -1f, /*bwProbeCompleted*/ false);

                _rollingTiers.Enqueue(observedFinal);
                while (_rollingTiers.Count > windowSize) _rollingTiers.Dequeue();

                Tier consensus = ComputeMode(_rollingTiers);
                Tier currentApplied = AutoTuneState.ClientTier;

                if (consensus != currentApplied)
                {
                    // Demotion needs more consecutive observations than promotion: giving up performance
                    // to one bad probe costs more than briefly punching above weight.
                    if (_pendingRollingTier == consensus)
                    {
                        _pendingRollingObservations++;
                    }
                    else
                    {
                        _pendingRollingTier = consensus;
                        _pendingRollingObservations = 1;
                    }

                    int required = (int)consensus > (int)currentApplied ? PromotionObservations : DemotionObservations;

                    if (_pendingRollingObservations >= required)
                    {
                        LoggerOptions.LogDebug($"[AutoTune] Rolling tier change: {currentApplied} → {consensus} ({_pendingRollingObservations} consecutive obs; this probe: latency={_latencyTier} median={_latencyMedianMs}ms; window=[{string.Join(",", _rollingTiers)}])");
                        AutoTuneState.SetClient(consensus, _latencyMedianMs);
                        ApplyClientTier(consensus);
                        try { AutoTuneCache.Save(_sessionServerKey, consensus, _latencyMedianMs, _sessionHwHash, AutoTuneState.ClientUplinkBytes, AutoTuneState.ClientUplinkIsLimit); }
                        catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] Cache save skipped ({ex.GetType().Name}: {ex.Message})."); }
                        SendTierReport(serverPeer, consensus, _latencyMedianMs);
                        // Reset streak — applied, no longer pending.
                        _pendingRollingObservations = 0;
                    }
                    else
                    {
                        LoggerOptions.LogDebug($"[AutoTune] Rolling tier change pending: {currentApplied} → {consensus} (obs {_pendingRollingObservations}/{required}; this probe: latency={_latencyTier} median={_latencyMedianMs}ms; window=[{string.Join(",", _rollingTiers)}])");
                    }
                }
                else
                {
                    // Consensus matches applied — any pending change in flight is invalidated
                    // (the boundary jitter swung back our way). Reset streak to currentApplied.
                    _pendingRollingTier = currentApplied;
                    _pendingRollingObservations = 0;
                    LoggerOptions.LogDebug($"[AutoTune] Rolling re-probe stable at {consensus} (this probe: latency={_latencyTier} median={_latencyMedianMs}ms iqrJitter={_latencyJitterMs}ms; window=[{string.Join(",", _rollingTiers)}])");
                }
            }

            _rollingMonitorActive = false;
        }

        /// <summary>
        /// Mode (most-common element) of a small queue of tiers. Ties are broken by
        /// preferring the CURRENT applied tier — keeps the system stable rather than
        /// oscillating between two equally-supported observations. If the current tier
        /// isn't part of the tie, falls back to preferring the lower (safer) tier.
        /// </summary>
        private static Tier ComputeMode(IEnumerable<Tier> tiers)
        {
            int low = 0, med = 0, high = 0;
            foreach (var t in tiers)
            {
                if (t == Tier.Low) low++;
                else if (t == Tier.Medium) med++;
                else if (t == Tier.High) high++;
            }
            int max = Math.Max(low, Math.Max(med, high));

            bool lowMax  = low  == max;
            bool medMax  = med  == max;
            bool highMax = high == max;

            // Single max — that's the mode.
            if (lowMax  && !medMax && !highMax) return Tier.Low;
            if (medMax  && !lowMax && !highMax) return Tier.Medium;
            if (highMax && !lowMax && !medMax)  return Tier.High;

            // Tie — keep the current applied tier when it's among the tied set,
            // otherwise pick the lower (safer) tied tier.
            Tier current = AutoTuneState.HasClientResult ? AutoTuneState.ClientTier : Tier.Medium;
            if (current == Tier.Low    && lowMax)  return Tier.Low;
            if (current == Tier.Medium && medMax)  return Tier.Medium;
            if (current == Tier.High   && highMax) return Tier.High;

            if (lowMax)  return Tier.Low;
            if (medMax)  return Tier.Medium;
            return Tier.High;
        }

        private static void Finalize(string serverKey, string hwHash, Tier tier, int pingMedianMs, ZNetPeer serverPeer)
        {
            Tier appliedTier = HoldTierWhenSampleWasUnsettled(tier);

            AutoTuneState.SetClient(appliedTier, pingMedianMs);
            if (_sampleWasUnsettled)
            {
                LoggerOptions.LogDebug("[AutoTune] Unsettled sample not cached — the next login probes again rather than inheriting this reading.");
            }
            else
            {
                try { AutoTuneCache.Save(serverKey, appliedTier, pingMedianMs, hwHash, AutoTuneState.ClientUplinkBytes, AutoTuneState.ClientUplinkIsLimit); }
                catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] Cache save skipped ({ex.GetType().Name}: {ex.Message}); tier still applied in-memory."); }
            }
            ApplyClientTier(appliedTier);
            SendTierReport(serverPeer, appliedTier, pingMedianMs);
            SetProbeCompleted();   // 1.6.64: raises FgnApi.AutoTuneSettled
            _probeRunning = false;
            VAGhettoLoadSummary.EmitAutoTune("probed", tier.ToString());
        }

        private static void ProbeAbort(string reason)
        {
            LoggerOptions.LogWarning($"[AutoTune] Probe aborted: {reason} — defaulting to LOW tier.");
            AutoTuneState.SetClient(Tier.Low, 0);
            ApplyClientTier(Tier.Low);
            SetProbeCompleted();   // 1.6.64: raises FgnApi.AutoTuneSettled
            _probeRunning = false;
        }

        private static void ApplyClientTier(Tier tier)
        {
            // Steam send rates — re-apply through the existing path so the Steamworks side
            // picks up the new values. NetworkRatesGroup.ApplySendRates() reads through
            // EffectiveConfig now, so this is automatic.
            CapeCrashDiagnostics.Log($"AutoTune applying client tier {tier}: send rates");
            try { NetworkingRatesGroup.ApplySendRates(); }
            catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] ApplySendRates failed: {ex.Message}"); }

            // Steam send buffer (per-connection outbound) — main lever for k_EResultLimitExceeded
            CapeCrashDiagnostics.Log($"AutoTune applying client tier {tier}: send buffer");
            try { NetworkingRatesGroup.ApplySendBufferSize(); }
            catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] ApplySendBufferSize failed: {ex.Message}"); }

            // Steam recv buffer — set via the same reflection helper (no-op on Valheim's older Steamworks build)
            CapeCrashDiagnostics.Log($"AutoTune applying client tier {tier}: recv buffer {EffectiveConfig.SteamRecvBufferBytes()} bytes");
            try { NetworkingRatesGroup.ApplyRecvBufferSize(); }
            catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] ApplyRecvBufferSize failed: {ex.Message}"); }

            // Steam per-message ceiling — must rise alongside the recv buffer or
            // large reliable messages still hit Steam's 512 KB default cap and get
            // rejected with "Reliable message size too large".
            CapeCrashDiagnostics.Log($"AutoTune applying client tier {tier}: recv max message {EffectiveConfig.SteamRecvMaxMessageBytes()} bytes");
            try { NetworkingRatesGroup.ApplyRecvMaxMessageSize(); }
            catch (Exception ex) { LoggerOptions.LogWarning($"[AutoTune] ApplyRecvMaxMessageSize failed: {ex.Message}"); }

            CapeCrashDiagnostics.Log($"AutoTune client tier {tier} applied");
            LoggerOptions.LogDebug($"[AutoTune] Applied client tier {tier}");
        }

        private static void SendTierReport(ZNetPeer serverPeer, Tier tier, int pingMedianMs)
        {
            if (serverPeer == null || serverPeer.m_rpc == null) return;
            try
            {
                serverPeer.m_rpc.Invoke(RpcTierReport, (int)tier, pingMedianMs);
            }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] TierReport invoke failed: {ex.Message}");
            }
        }

        // ============================================================
        //  Scoring functions
        // ============================================================

        private static Tier ScoreCpuTier(int cores, int ramMb)
        {
            if (cores >= HighTierCores && ramMb >= HighTierRamMb) return Tier.High;
            if (cores >= MediumTierCores && ramMb >= MediumTierRamMb) return Tier.Medium;
            return Tier.Low;
        }

        private static Tier ScoreNetTier(int medianMs, int p95Ms, int jitterMs)
        {
            if (medianMs <= HighTierMedianPingMs && p95Ms <= HighTierP95PingMs && jitterMs <= HighTierJitterMs) return Tier.High;
            if (medianMs <= MediumTierMedianPingMs && p95Ms <= MediumTierP95PingMs && jitterMs <= MediumTierJitterMs) return Tier.Medium;
            return Tier.Low;
        }

        private static Tier ScoreFpsTier(float medianMs, float p95Ms)
        {
            if (medianMs <= HighTierMedianFrameMs && p95Ms <= HighTierP95FrameMs) return Tier.High;
            if (medianMs <= MediumTierMedianFrameMs && p95Ms <= MediumTierP95FrameMs) return Tier.Medium;
            return Tier.Low;
        }

        /// <summary>
        /// A sample taken while the link was still busy may raise the tier but never lower it: the
        /// reading describes whatever the modpack was transferring, not the connection. Without a
        /// tier applied yet the machine score stands in, since the hardware measurement is unaffected
        /// by link traffic.
        /// </summary>
        private static Tier HoldTierWhenSampleWasUnsettled(Tier probedTier)
        {
            if (!_sampleWasUnsettled) return probedTier;

            Tier heldTier = AutoTuneState.HasClientResult ? AutoTuneState.ClientTier : _sessionMachineTier;
            if (probedTier >= heldTier) return probedTier;

            LoggerOptions.LogDebug(
                $"[AutoTune] Sample scored {probedTier} but was taken on a busy link — holding {heldTier}. "
                + "A reading taken while the link is saturated may not lower the tier.");
            return heldTier;
        }

        private static Tier MinTier(Tier a, Tier b)
        {
            return (Tier)Mathf.Min((int)a, (int)b);
        }

        // ============================================================
        //  Math helpers
        // ============================================================

        private static double ComputeMedian(List<long> xs)
        {
            if (xs.Count == 0) return 0;
            var copy = new List<long>(xs);
            copy.Sort();
            int mid = copy.Count / 2;
            return (copy.Count % 2 == 0)
                ? (copy[mid - 1] + copy[mid]) * 0.5
                : copy[mid];
        }

        private static double ComputeP95(List<long> xs)
        {
            if (xs.Count == 0) return 0;
            var copy = new List<long>(xs);
            copy.Sort();
            int idx = Mathf.Clamp((int)Math.Ceiling(copy.Count * 0.95) - 1, 0, copy.Count - 1);
            return copy[idx];
        }

        private static int ComputeJitter(List<long> xs)
        {
            if (xs.Count < 2) return 0;
            long minV = xs[0], maxV = xs[0];
            foreach (var v in xs)
            {
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
            return (int)(maxV - minV);
        }

        /// <summary>
        /// IQR-based jitter (q75 − q25). Robust against outliers — a single bad
        /// sample sitting in the top 25% can't drag this number up the way max-min
        /// jitter could. Falls back to max-min when sample count is too low for
        /// quartiles to mean anything (≤3 samples).
        /// </summary>
        private static int ComputeIqrJitter(List<long> xs)
        {
            if (xs.Count < 4) return ComputeJitter(xs);
            var sorted = new List<long>(xs);
            sorted.Sort();
            int q1Idx = sorted.Count / 4;
            int q3Idx = (sorted.Count * 3) / 4;
            if (q3Idx >= sorted.Count) q3Idx = sorted.Count - 1;
            return (int)(sorted[q3Idx] - sorted[q1Idx]);
        }

        /// <summary>
        /// Returns a copy of xs with the worst <paramref name="dropCount"/> samples
        /// removed (highest values). Used for outlier rejection before computing
        /// latency stats — transient queue contention generates high outliers, not
        /// low ones, so we only trim from the top.
        /// </summary>
        /// <summary>
        /// Drops the slowest frames before scoring. A five-second sample holds hundreds of frames, so
        /// unlike the ten-sample latency stage it only needs a small proportional trim: enough to lose
        /// a GC spike or a chunk load, not enough to reshape the distribution.
        /// </summary>
        private static List<float> TrimWorstFloat(List<float> xs, int dropCount)
        {
            if (dropCount <= 0 || xs.Count <= dropCount) return new List<float>(xs);
            var sorted = new List<float>(xs);
            sorted.Sort();
            return sorted.GetRange(0, sorted.Count - dropCount);
        }

        private static List<long> TrimWorst(List<long> xs, int dropCount)
        {
            if (dropCount <= 0 || xs.Count <= dropCount) return new List<long>(xs);
            var sorted = new List<long>(xs);
            sorted.Sort();
            return sorted.GetRange(0, sorted.Count - dropCount);
        }

        private static float MedianFloat(List<float> xs)
        {
            if (xs.Count == 0) return 0;
            var copy = new List<float>(xs);
            copy.Sort();
            int mid = copy.Count / 2;
            return (copy.Count % 2 == 0)
                ? (copy[mid - 1] + copy[mid]) * 0.5f
                : copy[mid];
        }

        private static float P95Float(List<float> xs)
        {
            if (xs.Count == 0) return 0;
            var copy = new List<float>(xs);
            copy.Sort();
            int idx = Mathf.Clamp((int)Math.Ceiling(copy.Count * 0.95) - 1, 0, copy.Count - 1);
            return copy[idx];
        }

        // ============================================================
        //  Misc helpers
        // ============================================================

        private static bool TryInvoke(ZNetPeer peer, string name, params object[] args)
        {
            try
            {
                peer.m_rpc.Invoke(name, args);
                return true;
            }
            catch (Exception ex)
            {
                LoggerOptions.LogWarning($"[AutoTune] RPC '{name}' invoke failed: {ex.Message}");
                return false;
            }
        }

        private static int NextSeq()
        {
            int current = _nextSeq;
            _nextSeq = unchecked(_nextSeq + 1);
            if (_nextSeq <= 0) _nextSeq = 1;
            return current;
        }

        private static string MakeHwHash(int cores, int ramMb, string gpu)
        {
            // Cheap stable hash — we only care about "did the box change", not crypto strength.
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + cores;
                hash = hash * 31 + ramMb;
                hash = hash * 31 + (gpu ?? "").GetHashCode();
                return hash.ToString("X8");
            }
        }

        /// <summary>
        /// Keyed on the address the player joined, not the socket's endpoint: a dedicated server's endpoint is the
        /// anonymous Steam ID it gets on every boot, so an endpoint key never matched the next session.
        /// </summary>
        private static string MakeServerKey(ZNetPeer serverPeer)
        {
            if (ZNet.HasServerHost()) return ZNet.GetServerString();

            try
            {
                if (serverPeer != null && serverPeer.m_socket != null)
                {
                    string ep = serverPeer.m_socket.GetEndPointString();
                    if (!string.IsNullOrEmpty(ep)) return ep;
                }
            }
            catch { /* fallthrough to fallback */ }

            // Fallback so something always saves — should rarely hit this branch.
            return "unknown-server";
        }
    }

    /// <summary>
    /// Harmony-bound hooks that wire AutoTuneProbe lifecycle into ZNet.
    /// Kept in a small dedicated class so the conditional Harmony.PatchAll target list
    /// in Ascend.cs stays readable.
    /// </summary>
    [HarmonyPatch]
    public static class AutoTuneProbeHooks
    {
        public static void ZNet_Start_Postfix()
        {
            AutoTuneProbe.RegisterRoundTripCommand();
        }

        public static void ZNet_OnNewConnection_Postfix(ZNetPeer peer)
        {
            AutoTuneProbe.OnPeerConnected(peer);
        }

        public static void ZNet_Disconnect_Postfix(ZNetPeer peer)
        {
            // Client-side: clear local probe state regardless of which peer disconnected
            // (on a client there's only ever the one server peer).
            AutoTuneProbe.OnPeerDisconnected();

            // Server-side: drop per-peer tier-report tracking so a reconnecting peer
            // is treated as fresh (its new session needs a new tier report before
            // dependent pushes fire).
            try { ServerAutoTune.ClearPeerReportedTier(peer?.m_uid ?? 0L); }
            catch { /* server-side bookkeeping is best-effort */ }
        }

        // Main-menu logout / world teardown path. ZNet.Shutdown() iterates m_peers and
        // calls ZNetPeer.Dispose() on each, but does NOT route through ZNet.Disconnect(peer)
        // — so the Disconnect postfix above never fires on a normal logout. Without this
        // additional hook the rolling monitor coroutine keeps running on the surviving
        // FiresGhettoNetworkMod MonoBehaviour, sending pings via a disposed ZRpc, and we
        // get a steady stream of "Rolling re-probe aborted (raw=[2000,2000]); leaving
        // tier at Low" log spam from the character-select screen onward.
        //
        // ZNetPeer.Dispose disposes the socket + rpc but does NOT null serverPeer.m_rpc,
        // so the coroutine's own "serverPeer.m_rpc == null" self-check doesn't catch this
        // either — has to be torn down externally.
        public static void ZNet_Shutdown_Postfix()
        {
            AutoTuneProbe.OnPeerDisconnected();
        }

        // OnDestroy is the absolute backstop — fires when the ZNet GameObject is destroyed
        // (scene transition out of the world, mod reload, application quit). Some logout
        // paths (e.g. error-driven disconnects, certain modded shutdowns) may skip
        // Shutdown but every path must eventually destroy ZNet. Idempotent with the
        // Shutdown hook above (OnPeerDisconnected just re-sets already-set flags).
        public static void ZNet_OnDestroy_Postfix()
        {
            AutoTuneProbe.OnPeerDisconnected();
        }
    }
}
