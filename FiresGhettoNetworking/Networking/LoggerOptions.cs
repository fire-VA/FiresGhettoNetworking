using BepInEx.Logging;

namespace FiresGhettoNetworkMod
{
    public static class LoggerOptions
    {
        private static ManualLogSource logger;

        public static void Init(ManualLogSource source)
        {
            logger = source;
        }

        // Guard every call on the logger being set — these can fire before Init() during early config
        // binding, and logging must never NRE its caller.
        public static void LogError(object data)
        {
            if (logger != null) logger.LogError(data);
        }

        public static void LogWarning(object data)
        {
            if (logger != null) logger.LogWarning(data);
        }

        public static void LogMessage(object data)
        {
            if (logger != null && FiresGhettoNetworkMod.ConfigLogLevel != null && FiresGhettoNetworkMod.ConfigLogLevel.Value >= LogLevel.Message)
                logger.LogMessage(data);
        }

        // 1.6.98: one Info line per key flipped live mid-session (the TD leg quotes it).
        public static void LogLive(string key, bool on, string what)
        {
            LogInfo("[FGN] " + key + " now " + (on ? "ON" : "OFF") + ", applied live: " + what);
        }

        public static bool VerboseEnabled =>
            FiresGhettoNetworkMod.ConfigLogLevel != null && FiresGhettoNetworkMod.ConfigLogLevel.Value >= LogLevel.Info;

        public static void LogInfo(object data)
        {
            if (logger != null && FiresGhettoNetworkMod.ConfigLogLevel != null && FiresGhettoNetworkMod.ConfigLogLevel.Value >= LogLevel.Message)
                logger.LogInfo(data);
        }

        // Periodic diagnostics are debug logs, not info. Passes only at FGN's Log Level Debug, the
        // value added after Info in FGN's own LogLevel enum (Ascend.cs). Written through LogInfo because the
        // BepInEx.cfg disk/console LogLevels hide Debug. Guard a line built every tick with DebugEnabled so it costs nothing off.
        public static bool DebugEnabled =>
            FiresGhettoNetworkMod.ConfigLogLevel != null && FiresGhettoNetworkMod.ConfigLogLevel.Value >= LogLevel.Debug;

        // 1.5.97 (team rule, Fire 10-27: proof/periodic lines are Debug, never Info): written at BepInEx Debug now. The rig records
        // Debug on every peer ([Logging.Disk] LogLevels = All), so nothing is lost there; players at the default level never see them.
        public static void LogDebug(object data)
        {
            if (logger != null && DebugEnabled)
                logger.LogDebug(data);
        }
    }
}