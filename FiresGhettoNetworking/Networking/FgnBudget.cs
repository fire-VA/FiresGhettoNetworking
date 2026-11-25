using BepInEx.Configuration;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.85 ([fgn], lead 11-10 row 22, [ghost]'s FrameHeadroom_INTEGRATION.md FGN section): FGN's side of the shared per-frame budget. Slot 2, floor 0.5 ms.
    /// The class is FGN's own copy (Networking\FrameHeadroom.cs, verbatim but for the namespace and the StatOf rename); nothing here calls EBM or FiresFixes.
    /// Wired: the send scheduler (its key is a FLOOR: the pool can only give it more), the server ownership sweep (deferrable; its deadline path exempt),
    /// the server create slice (essential). A dedicated server measures by deltaTime against a 20 ms tick (the class does that itself).
    /// </summary>
    internal static class FgnBudget
    {
        internal static ConfigEntry<bool> ConfigBudgetPool, ConfigBudgetParity, ConfigBudgetBusy;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigBudgetPool = config.Bind("02 - Client Performance", "Budget Pool", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                "FGN's time-sliced work (sending to players, the server ownership sweep, server creates) shares one per-frame time pool sized from the measured frame headroom, so it never stacks into one frame with other mods' work. Each setting stays that work's maximum; sending never gets less than its own budget.");
            ConfigBudgetParity = config.Bind("02 - Client Performance", "Budget Parity", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                "On a tight frame, FGN's deferrable work (the server ownership sweep) runs only every third frame (its slot).");
            ConfigBudgetBusy = config.Bind("02 - Client Performance", "Budget Busy Window Measure", /* 1.6.91: OFF until a gate passes (Fire 11-11: no "on to test"; was on to test) */ false,
                "Measure the frame as the main thread's busy span instead of the frame time, so a vsync or fps cap does not hide the headroom. A/B key.");
            FrameHeadroom.Configure("FGN", 2, 0.5f, () => ConfigBudgetPool.Value, () => ConfigBudgetParity.Value, () => ConfigBudgetBusy.Value, LoggerOptions.LogDebug, LoggerOptions.LogInfo);
        }
    }
}