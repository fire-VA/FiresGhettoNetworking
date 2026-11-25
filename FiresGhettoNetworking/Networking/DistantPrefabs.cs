using System;
using System.Collections.Generic;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.64 ([lead] audit M6 + M18). A mod registers prefabs through FgnApi.RegisterDistantPrefab. Vanilla only syncs a ZDO beyond the active area when it was created Distant, so
    /// a server (dedicated or host) sets every registered prefab's ZDOs Distant and force-sends them, every 10 s and at once after a registration change.
    /// 1.6.83 ([fgn], Fire 11-09 single-player split): the client half (in-range cache + FindSectorObjects injection) moved to EasyBakeMeshes; registrations are forwarded to EbmApi
    /// on a client or host. The server half is networking and stays. Nothing runs until something registers.
    /// </summary>
    internal static class DistantPrefabs
    {
        private const float ServerScanSeconds = 10f;
        private static readonly Type[] s_registerTypes = { typeof(string), typeof(float) }, s_nameTypes = { typeof(string) };

        private static readonly Dictionary<string, float> s_distance = new Dictionary<string, float>(StringComparer.Ordinal);
        private static readonly List<ZDO> s_serverScan = new List<ZDO>();
        private static GameObject s_driver;

        internal static int Count => s_distance.Count;

        private static bool OnDedicated => ZNet.instance != null && ZNet.instance.IsDedicated();

        internal static bool Register(string prefab, float maxMeters)
        {
            if (string.IsNullOrEmpty(prefab)) { LoggerOptions.LogWarning("[DistantPrefabs] RegisterDistantPrefab refused: empty prefab name"); return false; }
            if (maxMeters <= 0f) return Unregister(prefab);
            bool isNew = !s_distance.ContainsKey(prefab);
            s_distance[prefab] = maxMeters;
            EnsureDriver();
            if (!OnDedicated) EbmBridge.Call("RegisterDistantPrefab", s_registerTypes, new object[] { prefab, maxMeters });
            if (isNew) LoggerOptions.LogDebug($"[DistantPrefabs] '{prefab}' registered to {maxMeters:0} m ({s_distance.Count} prefab(s))");
            return true;
        }

        internal static bool Unregister(string prefab)
        {
            if (string.IsNullOrEmpty(prefab) || !s_distance.Remove(prefab)) return false;
            if (!OnDedicated) EbmBridge.Call("UnregisterDistantPrefab", s_nameTypes, new object[] { prefab });
            return true;
        }

        /// <summary>After a batch of registrations: mark + send on the server now, and let EBM rebuild its client cache.</summary>
        internal static void Refresh()
        {
            s_restart = true;   // 1.6.94: the Driver starts a fresh spread scan on its next frame
            if (!OnDedicated) EbmBridge.Call("RefreshDistantPrefabs", Type.EmptyTypes, new object[0]);
        }

        /// <summary>From EbmBridge once all plugins are loaded: registrations made before EBM was found are handed over.</summary>
        internal static void ForwardAll()
        {
            if (OnDedicated) return;
            foreach (var kv in s_distance) EbmBridge.Call("RegisterDistantPrefab", s_registerTypes, new object[] { kv.Key, kv.Value });
        }

        private static void EnsureDriver()
        {
            if (s_driver != null) return;
            s_driver = new GameObject("FGN DistantPrefabs");
            UnityEngine.Object.DontDestroyOnLoad(s_driver);
            s_driver.hideFlags = HideFlags.HideAndDontSave;
            s_driver.AddComponent<Driver>();
            LoggerOptions.LogInfo("[DistantPrefabs] first registration: distant prefab streaming on");
        }

        // 1.6.94 ([fgn], lead 11-12, parked dedi item): the scan is spread over frames. Each step is one vanilla
        // GetAllZDOsWithPrefabIterative call (its own 400-sector unit, ZDOMan.cs:1523-1576); steps run until StepBudgetMs is
        // spent, then the scan resumes next frame. Before 1.6.94 every prefab's whole sector walk ran in one frame every 10 s.
        private const double StepBudgetMs = 0.5;
        private static bool s_restart, s_scanning;
        private static readonly List<string> s_scanPrefabs = new List<string>();
        private static int s_prefabIdx, s_sectorIdx, s_matched, s_frames, s_steps;
        private static long s_scanTicks, s_worstFrameTicks;

        private static bool ServerReady => ZNet.instance != null && ZNet.instance.IsServer() && ZDOMan.instance != null && s_distance.Count > 0;

        private static void StartScan()
        {
            s_scanPrefabs.Clear();
            s_scanPrefabs.AddRange(s_distance.Keys);
            s_prefabIdx = 0; s_sectorIdx = 0; s_matched = 0; s_frames = 0; s_steps = 0; s_scanTicks = 0; s_worstFrameTicks = 0;
            s_serverScan.Clear();
            s_scanning = true;
        }

        /// <summary>Runs scan steps for up to StepBudgetMs; true when the whole scan finished this frame.</summary>
        private static bool StepScan(int peers)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long budget = (long)(StepBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            bool done = false;
            try
            {
                while (true)
                {
                    if (s_prefabIdx >= s_scanPrefabs.Count) { done = true; break; }
                    s_steps++;
                    if (ZDOMan.instance.GetAllZDOsWithPrefabIterative(s_scanPrefabs[s_prefabIdx], s_serverScan, ref s_sectorIdx))
                    {
                        foreach (var zdo in s_serverScan)
                        {
                            if (zdo == null || !zdo.IsValid()) continue;
                            s_matched++;
                            if (!zdo.Distant) zdo.SetDistant(true);
                            ZDOMan.instance.ForceSendZDO(zdo.m_uid);
                        }
                        s_serverScan.Clear();
                        s_prefabIdx++; s_sectorIdx = 0;
                    }
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - t0 >= budget) break;
                }
            }
            catch (Exception e) { LoggerOptions.LogDebug($"[DistantPrefabs] server scan threw: {e.Message}"); done = true; }
            long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            s_scanTicks += dt; if (dt > s_worstFrameTicks) s_worstFrameTicks = dt; s_frames++;
            if (done)
            {
                s_scanning = false; s_serverScan.Clear();
                double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                LoggerOptions.LogDebug($"[DistantPrefabs] server scan: {s_scanPrefabs.Count} prefab(s), {s_matched} ZDO(s) matched, {peers} peer(s), {s_scanTicks * f:0.0} ms over {s_frames} frame(s) ({s_steps} step(s)), worst frame {s_worstFrameTicks * f:0.00} ms");
            }
            return done;
        }

        private sealed class Driver : MonoBehaviour
        {
            private float _timer;
            private bool _first = true;

            private void Update()
            {
                if (!ServerReady) { s_scanning = false; return; }
                int peers = ZNet.instance.GetPeers().Count;
                if (peers == 0) { _first = true; s_scanning = false; return; }   // 1.6.92: SP host = no-op; first peer's join scans on the next frame
                if (s_restart || _first) { s_restart = false; _first = false; StartScan(); }
                if (s_scanning) { if (StepScan(peers)) _timer = 0f; return; }
                _timer += Time.deltaTime;
                if (_timer < ServerScanSeconds) return;
                _timer = 0f;
                StartScan();   // 10 s after the last scan finished
            }
        }
    }
}
