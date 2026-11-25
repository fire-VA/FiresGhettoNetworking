using System;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// 1.6.88 ([generator], round-2 N10, lead + [fgn] 11-11). Our own design from the 1.0.21 decompile, no transpiler.
    /// VANILLA: Humanoid.BlockAttack (Humanoid.cs:1825-1855) gives the perfect-block (parry) bonus when m_timedBlockBonus > 1 and the block was raised less
    /// than 0.25 s before the hit is applied (m_blockTimer != -1 && m_blockTimer &lt; 0.25f, an inlined literal). A hit from an attacker run by ANOTHER game
    /// (a player, or a monster another player or the server owns) is decided on that game when the swing meets where it last saw you, then travels to
    /// your game: it is applied up to about one round trip after the moment the swing connects on your screen, so a parry timed to what you see fails.
    /// OURS: a Prefix + Finalizer on Humanoid.BlockAttack. For the LOCAL player only, and only when the attacker is not run by this game, m_blockTimer is
    /// lowered by the path delay for that one call (never below 0; untouched while not blocking, -1) and put back in the Finalizer, also when the method
    /// throws. Vanilla's own test, bonus, stamina, effects and status-effect hooks then decide exactly as written; only "how long ago you raised it" moves.
    /// PATH DELAY: min(2 × ping, 150 ms), from LagFairDodge's ping cache (no second poll).
    /// RULE: the SERVER decides ([10 - Server Authority] "Lag-Fair Parry", default off), sent in LagFairDodge's rules packet as bit 2; a client that never got
    /// the packet treats it as off; a listen host reads its own key. A mixed server never gives one side an edge it did not choose.
    /// PROOF: Debug line per parry the shift alone made; Debug census every 30 s; "Verify Lag-Fair Parry" (off) checks the timer is back to its exact value
    /// after every shifted call and logs each granted parry with what BlockAttack returned.
    /// </summary>
    [HarmonyPatch]
    internal static class LagFairParry
    {
        internal static ConfigEntry<bool> ConfigEnabled, ConfigVerify;
        private const float MaxShiftSeconds = 0.15f;
        private const float VanillaWindowSeconds = 0.25f;   // vanilla's literal in BlockAttack, mirrored for the census only
        private const float CensusSeconds = 30f;

        private static readonly AccessTools.FieldRef<Humanoid, float> s_blockTimer = AccessTools.FieldRefAccess<Humanoid, float>("m_blockTimer");
        private static readonly AccessTools.FieldRef<Character, ZNetView> s_view = AccessTools.FieldRefAccess<Character, ZNetView>("m_nview");

        private struct Shift { public bool On; public float Original, Shifted, Delay; public bool Granted; }

        private static int c_seen, c_vanillaPerfect, c_granted, c_localAttacker, c_notBlocking, c_verifyBad;
        private static float s_nextCensus;
        private static bool s_said;

        internal static void InitConfig(ConfigFile config)
        {
            ConfigEnabled = config.Bind("10 - Server Authority", "Lag-Fair Parry", false,
                Cfg.Basic("A hit from a monster or player run by another game counts your block as raised a little earlier (2 × ping, at most 150 ms) for the perfect-block (parry) timing, so a parry timed to what you see works with lag. Set on the server; off = the game's timing."));
            ConfigVerify = config.Bind("10 - Server Authority", "Verify Lag-Fair Parry", false,
                Cfg.Adv("Testing aid: checks after every adjusted block that the block timer is back to its exact value, and logs each parry the adjustment made."));
        }

        [HarmonyPatch(typeof(Humanoid), "BlockAttack"), HarmonyPrefix]
        private static void Prefix(Humanoid __instance, Character attacker, out Shift __state)
        {
            __state = default;
            if (!LagFairDodge.ParryOn || __instance == null || !ReferenceEquals(__instance, Player.m_localPlayer)) return;
            if (attacker == null || ReferenceEquals(attacker, __instance)) return;
            ZNetView view = s_view(attacker);
            if (view == null || !view.IsValid()) return;
            c_seen++;
            if (view.IsOwner()) { c_localAttacker++; Census(); return; }   // run by this game: no path delay to make up
            float timer = s_blockTimer(__instance);
            if (timer < 0f) { c_notBlocking++; Census(); return; }         // -1 = not blocking (vanilla's own marker)
            float delay = Mathf.Min(2f * LagFairDodge.PingSeconds, MaxShiftSeconds);
            if (!(delay > 0f)) { Census(); return; }
            float shifted = Mathf.Max(0f, timer - delay);
            bool vanilla = timer < VanillaWindowSeconds, ours = shifted < VanillaWindowSeconds;
            if (vanilla) c_vanillaPerfect++;
            __state = new Shift { On = true, Original = timer, Shifted = shifted, Delay = delay, Granted = ours && !vanilla };
            s_blockTimer(__instance) = shifted;
            if (__state.Granted)
            {
                c_granted++;
                if (!s_said) { s_said = true; LoggerOptions.LogInfo("[LagFairParry] Lag-Fair Parry is on: a parry that lag would have missed counted (first one this session)"); }
                LoggerOptions.LogDebug($"[LagFairParry] parry by {attacker.m_name}'s hit counted: block raised {timer * 1000f:F0} ms before it arrived, {delay * 1000f:F0} ms path delay taken off (game window {VanillaWindowSeconds * 1000f:F0} ms)");
            }
            Census();
        }

        [HarmonyPatch(typeof(Humanoid), "BlockAttack"), HarmonyFinalizer]
        private static Exception Finalizer(Humanoid __instance, Shift __state, bool __result, Exception __exception)
        {
            if (!__state.On || __instance == null) return __exception;
            s_blockTimer(__instance) = __state.Original;   // always back, also when BlockAttack threw
            if (ConfigVerify != null && ConfigVerify.Value)
            {
                float now = s_blockTimer(__instance);
                if (now != __state.Original) { c_verifyBad++; LoggerOptions.LogWarning($"[LagFairParry] verify: block timer {now} after the call, expected {__state.Original}"); }
                if (__state.Granted) LoggerOptions.LogDebug($"[LagFairParry] verify: granted parry, BlockAttack returned {__result}{(__exception != null ? ", threw " + __exception.GetType().Name : "")}, timer restored to {__state.Original * 1000f:F0} ms");
            }
            return __exception;
        }

        private static void Census()
        {
            float now = Time.realtimeSinceStartup;
            if (now < s_nextCensus) return;
            s_nextCensus = now + CensusSeconds;
            if (c_seen == 0) return;
            LoggerOptions.LogDebug($"[LagFairParry] last 30 s: {c_seen} block(s) against an attacker, {c_localAttacker} from one this game runs (no change), {c_notBlocking} not blocking, "
                + $"{c_vanillaPerfect} perfect by the game's own timing, {c_granted} perfect only through the path delay (ping {LagFairDodge.PingSeconds * 1000f:F0} ms)"
                + (ConfigVerify != null && ConfigVerify.Value ? $", verify failures {c_verifyBad}" : ""));
            c_seen = c_vanillaPerfect = c_granted = c_localAttacker = c_notBlocking = c_verifyBad = 0;
        }
    }
}
