// FrameHeadroom.cs — SHARED TEXT (study F19, Tools\DESIGN_frame_budget_coordination_20261109.md §2). Version 2, [ghost] 11-10 (v1 11-09).
// v2 ([ghost] 11-10, review of FGN 1.6.85): the BusyWindow measure now works on a dedicated server too. v1 used Time.unscaledDeltaTime there,
// which includes the server's frame-cap wait, so a capped server read every frame as "tight" (pool at its floor, sweeps every 3rd frame).
// A server has no render step, so its busy span ends at a LateUpdate that runs last (BusyEndHost, execution order 32000) instead of
// WaitForEndOfFrame, which a batch-mode server without graphics cannot be relied on to resume. Also v1 11-10: the method Stat was renamed StatOf (CS0102).
// Each of EBM / FiresFixes / FGN copies this file VERBATIM and changes ONLY the namespace line. No mod references another: the only
// shared facts are Unity's clock, Time.frameCount, and BepInEx's plugin list (read, never called). Same text → same numbers → the three
// `[Budget]` lines line up. If this text changes, all three copies change in the same release note and Version goes up.
//
// What it does, per frame, for ONE mod:
//   TargetMs  = vsync / targetFrameRate / refresh (StreamPacer.TargetFrameMs), or 20 ms on a dedicated server (the tick)
//   FrameMs   = Time.unscaledDeltaTime (default) or the main thread's busy span (BusyWindow key: first FixedUpdate/Update → WaitForEndOfFrame;
//               on a dedicated server → the last LateUpdate, v2)
//   OtherMs   = EMA 0.2 of max(0, FrameMs − this mod's own sliced ms last frame)      (StreamPacer.MeasureFrame)
//   Spike     = FrameMs > max(8 ms, 2 × FrameAvg) → 3 frames of backoff (headroom 0)
//   Headroom  = max(0, TargetMs − OtherMs);  Tight = Headroom < max(2 ms, 0.25 × TargetMs)
//   Pool      = clamp(Headroom × 0.9 / N, FloorMs, 0.5 × TargetMs), N = how many of the three mods BepInEx lists
//   Take(worker, keyMs, essential) = min(keyMs, pool left this frame)   (deferrable workers may take at most half of what is left)
//   Used(worker, ticks)            = the worker reports what it spent (feeds OwnMs and the pool)
//   MayRun(worker)                 = false on a tight frame when Time.frameCount % 3 != this mod's slot (EBM 0, FiresFixes 1, FGN 2)
// With the pool key OFF: Take returns keyMs, MayRun returns true, nothing changes except the measurement and the 30 s line.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace FiresGhettoNetworkMod   // the only line a mod changes (FGN: one namespace for SendScheduler, ServerSweep and AutoTune.ZoneLoadPatches)
{
    internal static class FrameHeadroom
    {
        public const int Version = 2;
        private const float SpikeMinMs = 8f, ShareTotal = 0.9f, CapShare = 0.5f, ServerTickMs = 20f, ReportSeconds = 30f, DeferrableShare = 0.5f;
        private const int BackoffFrames = 3, Slots = 3;
        private static readonly string[] Guids = { "com.Fire.FiresEasyBakeMeshes", "com.Fire.FiresFixes", "com.Fire.FiresGhettoNetworkMod" };

        // ---- configured once by the mod ----
        private static string s_mod = "?"; private static int s_slot; private static float s_floorMs = 0.5f;
        private static Func<bool> s_poolOn = () => false, s_parityOn = () => false, s_busyOn = () => false;
        private static Action<string> s_debug = _ => { }, s_info = _ => { };

        // ---- per-frame state ----
        private static int s_frame = -1, s_siblings, s_backoff;
        private static float s_target = 16.7f, s_otherAvg = -1f, s_frameAvg = -1f, s_headroom, s_pool = float.MaxValue, s_poolLeft = float.MaxValue;
        private static long s_ownTicks; private static bool s_tight, s_server;

        // ---- busy window (optional reader) ----
        private static long s_busyStart, s_busyEnd; private static int s_busyFrame = -1, s_busyDoneFrame = -1; private static BusyHost s_host;
        private static bool s_saidBusy, s_saidTight;

        // ---- 30 s stats ----
        private sealed class Stat { public long Ticks, FrameTicks; public double WorstMs; public int Cuts, Skipped; }
        private static readonly Dictionary<string, Stat> s_stats = new Dictionary<string, Stat>();
        private static int r_frames, r_tight, r_skipped, r_spikes, r_worstFrame; private static double r_other, r_headroom, r_headroomMin = double.MaxValue, r_pool, r_used, r_worstMs;
        private static string r_worstSplit = ""; private static float r_next;

        /// <summary>Call once from the mod's Awake. floorMs: EBM 1.0, FiresFixes 0.5, FGN 0.5. slot: EBM 0, FiresFixes 1, FGN 2.</summary>
        public static void Configure(string mod, int slot, float floorMs, Func<bool> poolOn, Func<bool> parityOn, Func<bool> busyOn, Action<string> debug, Action<string> info)
        {
            s_mod = mod; s_slot = Mathf.Clamp(slot, 0, Slots - 1); s_floorMs = Mathf.Max(0.1f, floorMs);
            s_poolOn = poolOn ?? s_poolOn; s_parityOn = parityOn ?? s_parityOn; s_busyOn = busyOn ?? s_busyOn; s_debug = debug ?? s_debug; s_info = info ?? s_info;
        }

        public static float TargetMs()
        {
            if (s_server) return ServerTickMs;
            if (QualitySettings.vSyncCount > 0) { int hz = Screen.currentResolution.refreshRate; if (hz > 0) return 1000f * QualitySettings.vSyncCount / hz; }
            int cap = Application.targetFrameRate;
            if (cap > 0) return 1000f / cap;
            int r = Screen.currentResolution.refreshRate;
            return r > 0 ? 1000f / Mathf.Max(30, r) : 16.7f;
        }

        public static bool Tight { get { Roll(); return s_tight; } }
        public static float HeadroomMs { get { Roll(); return s_headroom; } }
        public static float PoolLeftMs { get { Roll(); return s_poolOn() ? Mathf.Max(0f, s_poolLeft) : float.MaxValue; } }

        /// <summary>Milliseconds this worker may spend this frame: its own key, capped by the pool left (deferrable: half of what is left).</summary>
        public static float Take(string worker, float keyMs, bool essential = true)
        {
            Roll();
            if (!s_poolOn()) return keyMs;
            float left = Mathf.Max(0f, s_poolLeft); if (!essential) left *= DeferrableShare;
            float allowed = Mathf.Min(keyMs, left);
            if (allowed < keyMs) StatOf(worker).Cuts++;
            return allowed;
        }

        /// <summary>The worker spent this many Stopwatch ticks this frame.</summary>
        public static void Used(string worker, long ticks)
        {
            Roll();
            if (ticks <= 0) return;
            s_ownTicks += ticks; float ms = (float)(ticks * 1000.0 / Stopwatch.Frequency); s_poolLeft -= ms;
            Stat st = StatOf(worker); st.Ticks += ticks; st.FrameTicks += ticks; if (ms > st.WorstMs) st.WorstMs = ms;
        }

        /// <summary>Deferrable work only: false on a tight frame that is not this mod's parity slot.</summary>
        public static bool MayRun(string worker)
        {
            Roll();
            if (!s_parityOn() || !s_tight || Time.frameCount % Slots == s_slot) return true;
            StatOf(worker).Skipped++; r_skipped++;
            return false;
        }

        private static Stat StatOf(string worker) { if (!s_stats.TryGetValue(worker, out Stat st)) s_stats[worker] = st = new Stat(); return st; }

        // once per frame, on the first call of the frame: close last frame's books, measure, set this frame's pool
        private static void Roll()
        {
            int f = Time.frameCount; if (f == s_frame) return;
            if (s_frame >= 0) CloseFrame();
            s_frame = f;
            if (s_siblings == 0) { foreach (string g in Guids) if (BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(g)) s_siblings++; if (s_siblings == 0) s_siblings = 1; s_server = ZNet.instance != null && ZNet.instance.IsDedicated(); }
            s_target = TargetMs();
            float frameMs = Time.unscaledDeltaTime * 1000f, ownMs = (float)(s_ownTicks * 1000.0 / Stopwatch.Frequency); s_ownTicks = 0;
            if (s_busyOn())
            {
                if (s_host == null) { var go = new GameObject("FrameHeadroom_" + s_mod) { hideFlags = HideFlags.HideAndDontSave }; UnityEngine.Object.DontDestroyOnLoad(go); s_host = go.AddComponent<BusyHost>(); if (s_server) go.AddComponent<BusyEndHost>(); }
                if (s_busyDoneFrame == f - 1 && s_busyEnd > s_busyStart)
                {
                    frameMs = (float)((s_busyEnd - s_busyStart) * 1000.0 / Stopwatch.Frequency);   // the main thread's busy span; the present / vsync wait is not in it
                    if (!s_saidBusy) { s_saidBusy = true; s_info($"[Budget] {s_mod}: frame measure = BusyWindow (main-thread span; vsync / frame-cap wait excluded{(s_server ? ", server: ends at the last LateUpdate" : "")}); target {s_target:0.0} ms"); }
                }
            }
            float other = Mathf.Max(0f, frameMs - ownMs);
            if (s_frameAvg > 0f && frameMs > SpikeMinMs && frameMs > 2f * s_frameAvg) { r_spikes++; s_backoff = BackoffFrames; }
            s_otherAvg = s_otherAvg < 0f ? other : s_otherAvg + 0.2f * (other - s_otherAvg);
            s_frameAvg = s_frameAvg < 0f ? frameMs : s_frameAvg + 0.1f * (Mathf.Min(frameMs, 4f * s_frameAvg) - s_frameAvg);
            if (s_backoff > 0) s_backoff--;
            s_headroom = s_backoff > 0 ? 0f : Mathf.Max(0f, s_target - s_otherAvg);
            s_tight = s_headroom < Mathf.Max(2f, 0.25f * s_target);
            s_pool = s_poolOn() ? Mathf.Clamp(s_headroom * ShareTotal / s_siblings, s_floorMs, CapShare * s_target) : float.MaxValue;
            s_poolLeft = s_pool;
            if (s_tight && !s_saidTight) { s_saidTight = true; s_info($"[Budget] {s_mod}: first tight frame (headroom {s_headroom:0.0} ms under target {s_target:0.0} ms; other work {s_otherAvg:0.0} ms); parity slot {s_slot} {(s_parityOn() ? "on" : "off")}, pool {(s_poolOn() ? s_pool.ToString("0.0") + " ms" : "off")}"); }
            r_frames++; r_other += s_otherAvg; r_headroom += s_headroom; if (s_headroom < r_headroomMin) r_headroomMin = s_headroom; if (s_poolOn()) r_pool += s_pool; if (s_tight) r_tight++;
            float now = Time.realtimeSinceStartup; if (r_next == 0f) r_next = now + ReportSeconds; else if (now >= r_next) Report(now);
        }

        private static void CloseFrame()
        {
            double used = s_ownTicks * 1000.0 / Stopwatch.Frequency; r_used += used;
            if (used > r_worstMs)
            {
                r_worstMs = used; r_worstFrame = s_frame; var sb = new System.Text.StringBuilder();
                foreach (var kv in s_stats) if (kv.Value.FrameTicks > 0) sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append((kv.Value.FrameTicks * 1000.0 / Stopwatch.Frequency).ToString("0.00"));
                r_worstSplit = sb.ToString();
            }
            foreach (var kv in s_stats) kv.Value.FrameTicks = 0;
        }

        private static void Report(float now)
        {
            r_next = now + ReportSeconds;
            if (r_frames == 0) return;
            var sb = new System.Text.StringBuilder();
            foreach (var kv in s_stats) if (kv.Value.Ticks > 0 || kv.Value.Cuts > 0 || kv.Value.Skipped > 0)
                sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key).Append(' ').Append((kv.Value.Ticks * 1000.0 / Stopwatch.Frequency / r_frames).ToString("0.00")).Append(" avg / ").Append(kv.Value.WorstMs.ToString("0.0")).Append(" worst")
                  .Append(kv.Value.Cuts > 0 ? $" ({kv.Value.Cuts} cut)" : "").Append(kv.Value.Skipped > 0 ? $" ({kv.Value.Skipped} parity-skipped)" : "");
            s_debug($"[Budget] {s_mod} last {ReportSeconds:0} s: frames {r_frames}, target {s_target:0.0} ms, other avg {r_other / r_frames:0.0} ms, headroom avg {r_headroom / r_frames:0.0} ms (min {r_headroomMin:0.0}), "
                  + $"pool {(s_poolOn() ? (r_pool / r_frames).ToString("0.0") + " ms avg" : "off")}, used avg {r_used / r_frames:0.00} ms / worst {r_worstMs:0.0} ms at frame {r_worstFrame} ({r_worstSplit}); "
                  + $"tight frames {r_tight} (parity skipped {r_skipped}), spikes {r_spikes}, measure {(s_busyOn() ? "BusyWindow" : "DeltaTime")}, share 1/{s_siblings}, slot {s_slot}; workers: {sb}");
            r_frames = r_tight = r_skipped = r_spikes = 0; r_other = r_headroom = r_pool = r_used = r_worstMs = 0; r_headroomMin = double.MaxValue; r_worstSplit = "";
            foreach (var kv in s_stats) { kv.Value.Ticks = 0; kv.Value.WorstMs = 0; kv.Value.Cuts = kv.Value.Skipped = 0; }
        }

        // The busy window: the earliest script callback of the frame (FixedUpdate runs before Update; the first of either stamps the start) to the end of the
        // frame (after rendering is submitted, before the present wait). DefaultExecutionOrder(int.MinValue) asks Unity to run this first among scripts; if the
        // order is not honoured for a runtime-loaded assembly the start lands a little later and the span undercounts — the [Budget] line names the measure.
        [DefaultExecutionOrder(int.MinValue)]
        private sealed class BusyHost : MonoBehaviour
        {
            private void OnEnable() { if (!s_server) StartCoroutine(EndOfFrame()); }   // v2: a server's end stamp comes from BusyEndHost
            private void FixedUpdate() => Stamp();
            private void Update() => Stamp();
            private void Stamp() { int f = Time.frameCount; if (f != s_busyFrame) { s_busyFrame = f; s_busyStart = Stopwatch.GetTimestamp(); } }
            private IEnumerator EndOfFrame() { var w = new WaitForEndOfFrame(); while (true) { yield return w; s_busyEnd = Stopwatch.GetTimestamp(); s_busyDoneFrame = Time.frameCount; } }
        }

        // v2: dedicated server only. Runs after every other LateUpdate (no rendering follows on a server), so start → here is the frame's work without the cap wait.
        [DefaultExecutionOrder(32000)]
        private sealed class BusyEndHost : MonoBehaviour
        {
            private void LateUpdate() { s_busyEnd = Stopwatch.GetTimestamp(); s_busyDoneFrame = Time.frameCount; }
        }
    }
}
