using System;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;
using Unity.Profiling;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// Dedicated-server frame breakdown for the [Links] report. A server frame over about 100 ms falls behind real time,
    /// and every client then sees its clock corrected, so each slow frame is split into networking (with FGN's sending
    /// inside it), zone generation, object creation and everything else, alongside the garbage collections that ran.
    /// </summary>
    [HarmonyPatch]
    internal static class ServerFrameProfile
    {
        private const float SlowFrameMs = 100f;
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        internal struct SubsystemTicks
        {
            public long Networking;
            public long Sending;
            public long Zones;
            public long Objects;
            public int Collections;

            public SubsystemTicks Since(SubsystemTicks earlier) => new SubsystemTicks
            {
                Networking = Networking - earlier.Networking,
                Sending = Sending - earlier.Sending,
                Zones = Zones - earlier.Zones,
                Objects = Objects - earlier.Objects,
                Collections = Collections - earlier.Collections,
            };
        }

        private static long s_netTicksEver, s_sendTicksEver, s_zoneTicksEver, s_sceneTicksEver;

        private static int s_frame = -1;
        private static int s_gcAtFrameStart;
        private static long s_netStart, s_sendStart, s_zoneStart, s_sceneStart, s_scanStart;
        private static long s_netTicks, s_sendTicks, s_zoneTicks, s_sceneTicks, s_scanTicks;

        private static int s_frames;
        private static int s_slowFrames;
        private static int s_collections;
        private static int s_scans;
        private static long s_sendTicksTotal;
        private static long s_scanTicksTotal;
        private static double s_windowStart = -1.0;
        private static float s_longestMs;
        private static string s_longestBreakdown = "";

        internal static void NetBegin() { NextFrame(); s_netStart = Stopwatch.GetTimestamp(); }

        internal static void NetEnd()
        {
            long elapsed = Stopwatch.GetTimestamp() - s_netStart;
            s_netTicks += elapsed;
            s_netTicksEver += elapsed;
        }

        internal static void SendBegin() { NextFrame(); s_sendStart = Stopwatch.GetTimestamp(); }

        internal static void SendEnd()
        {
            long elapsed = Stopwatch.GetTimestamp() - s_sendStart;
            s_sendTicks += elapsed;
            s_sendTicksEver += elapsed;
        }

        internal static void ScanBegin() => s_scanStart = Stopwatch.GetTimestamp();

        internal static void ScanEnd()
        {
            s_scanTicks += Stopwatch.GetTimestamp() - s_scanStart;
            s_scans++;
        }

        internal static void ZoneBegin() { NextFrame(); s_zoneStart = Stopwatch.GetTimestamp(); }

        internal static void ZoneEnd()
        {
            long elapsed = Stopwatch.GetTimestamp() - s_zoneStart;
            s_zoneTicks += elapsed;
            s_zoneTicksEver += elapsed;
        }

        private static ProfilerMarker s_pm_SceneBegin; private static bool s_pm_SceneBegin_ok;
        [HarmonyPatch(typeof(ZNetScene), "Update"), HarmonyPrefix, HarmonyPriority(Priority.First)]
        static void SceneBegin() { using (FgnPm.Auto(ref s_pm_SceneBegin, ref s_pm_SceneBegin_ok, "FGN ServerFrameProfile.SceneBegin")) { NextFrame(); s_sceneStart = Stopwatch.GetTimestamp(); } }

        private static ProfilerMarker s_pm_SceneEnd; private static bool s_pm_SceneEnd_ok;
        [HarmonyPatch(typeof(ZNetScene), "Update"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
        static void SceneEnd()
        {
            using (FgnPm.Auto(ref s_pm_SceneEnd, ref s_pm_SceneEnd_ok, "FGN ServerFrameProfile.SceneEnd"))
            {
                long elapsed = Stopwatch.GetTimestamp() - s_sceneStart;
                s_sceneTicks += elapsed;
                s_sceneTicksEver += elapsed;
            }
        }

        /// <summary>Running totals since the server started, for the time spent in each subsystem between two points in time.</summary>
        internal static SubsystemTicks SubsystemTicksSoFar() => new SubsystemTicks
        {
            Networking = s_netTicksEver,
            Sending = s_sendTicksEver,
            Zones = s_zoneTicksEver,
            Objects = s_sceneTicksEver,
            Collections = GC.CollectionCount(0),
        };

        /// <summary>The frame breakdown since the last caller took it, or null when nothing has been measured since.
        /// Both the periodic links report and the report flushed at logout ask, so a session too short for the periodic
        /// one still says what the frames cost; whichever asks first gets it and the other prints nothing.</summary>
        internal static string Report()
        {
            if (s_frames == 0) return null;
            double now = Time.realtimeSinceStartupAsDouble;
            double seconds = s_windowStart >= 0.0 ? Math.Max(0.001, now - s_windowStart) : 0.0;
            long sectors = SectorChangeTracker.SectorsScanned + SectorChangeTracker.SectorsSkipped;
            string report = $"server frames: longest {s_longestMs:F0} ms{s_longestBreakdown}, {s_slowFrames} over {SlowFrameMs:F0} ms, "
                + $"{s_collections} garbage collections; ZDO sending averaged "
                + $"{(s_frames > 0 ? s_sendTicksTotal * MsPerTick / s_frames : 0.0):F2} ms per frame over {s_frames} frames, of which "
                + $"rescanning the objects around players {(s_frames > 0 ? s_scanTicksTotal * MsPerTick / s_frames : 0.0):F2} ms "
                + $"({(seconds > 0.0 ? s_scans / seconds : 0.0):F1} rescans a second, "
                + $"{(sectors > 0 ? 100.0 * SectorChangeTracker.SectorsSkipped / sectors : 0.0):F0}% of sectors skipped as unchanged; "
                + $"{SectorChangeTracker.FullRescans:N0} full rescans walked {SectorChangeTracker.ObjectsWalkedInFullRescans:N0} objects, "
                + $"{SectorChangeTracker.JournalWalks:N0} changed sectors walked {SectorChangeTracker.ObjectsWalkedInJournals:N0} "
                + $"changed objects, {SectorChangeTracker.LongWalks:N0} needed the long walk for "
                + $"{SectorChangeTracker.ObjectsWalked - SectorChangeTracker.ObjectsWalkedInFullRescans - SectorChangeTracker.ObjectsWalkedInJournals:N0} "
                + $"({SectorChangeTracker.LongWalksNoState:N0} had nothing recorded, {SectorChangeTracker.JournalMisses:N0} out of journal reach); "
                + $"rechecks confirmed {SectorChangeTracker.SkipsChecked:N0} skipped sectors, {SectorChangeTracker.SkipsWrong:N0} wrongly "
                + $"({SectorChangeTracker.SkipsWrongObjects:N0} objects))";
            SectorChangeTracker.SectorsScanned = SectorChangeTracker.SectorsSkipped = 0;
            SectorChangeTracker.FullRescans = SectorChangeTracker.ObjectsWalked = SectorChangeTracker.ObjectsWalkedInFullRescans = 0;
            SectorChangeTracker.JournalWalks = SectorChangeTracker.ObjectsWalkedInJournals = SectorChangeTracker.JournalMisses = 0;
            SectorChangeTracker.LongWalks = SectorChangeTracker.LongWalksNoState = 0;
            SectorChangeTracker.SkipsChecked = SectorChangeTracker.SkipsWrong = SectorChangeTracker.SkipsWrongObjects = 0;
            s_frames = s_slowFrames = s_collections = s_scans = 0;
            s_sendTicksTotal = s_scanTicksTotal = 0L;
            s_longestMs = 0f;
            s_longestBreakdown = "";
            s_windowStart = now;
            return report;
        }

        private static void NextFrame()
        {
            int frame = Time.frameCount;
            if (frame == s_frame) return;

            int collections = GC.CollectionCount(0);
            WorldClock.AddBackTimeLostToSlowServerFrame(ZNet.instance);
            if (s_frame >= 0)
            {
                float frameMs = Time.unscaledDeltaTime * 1000f;
                int collectedLastFrame = collections - s_gcAtFrameStart;
                double net = s_netTicks * MsPerTick;
                double zones = s_zoneTicks * MsPerTick;
                double scene = s_sceneTicks * MsPerTick;
                string handler = DownloadBreakdown.SlowestHandler(s_frame);
                ServerHealth.CountFrame(frameMs, net, zones, scene, handler);
                s_frames++;
                s_collections += collectedLastFrame;
                s_sendTicksTotal += s_sendTicks;
                s_scanTicksTotal += s_scanTicks;
                if (frameMs > SlowFrameMs) s_slowFrames++;
                if (frameMs > s_longestMs)
                {
                    double send = s_sendTicks * MsPerTick;
                    double scan = s_scanTicks * MsPerTick;
                    s_longestMs = frameMs;
                    s_longestBreakdown = $" (networking {net:F0} ms, of which ZDO sending {send:F0} ms and rescans {scan:F0} ms"
                        + (handler != null ? $", slowest RPC handler {handler}; " : "; ")
                        + $"zone generation {zones:F0} ms; object creation {scene:F0} ms; "
                        + $"everything else {Math.Max(0.0, frameMs - net - zones - scene):F0} ms; "
                        + $"{collectedLastFrame} garbage collection{(collectedLastFrame == 1 ? "" : "s")})";
                }
            }
            if (s_windowStart < 0.0) s_windowStart = Time.realtimeSinceStartupAsDouble;
            s_frame = frame;
            s_gcAtFrameStart = collections;
            s_netTicks = s_sendTicks = s_zoneTicks = s_sceneTicks = s_scanTicks = 0L;
        }
    }
}
