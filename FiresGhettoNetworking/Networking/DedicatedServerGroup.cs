using BepInEx.Configuration;
using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace FiresGhettoNetworkMod
{
    [HarmonyPatch]
    public static class DedicatedServerGroup
    {
        private static bool isDedicatedDetected = false;

        public static void Init(ConfigFile config)
        {
            // Configs already bound in main class
            LoggerOptions.LogDebug("Dedicated server features initialized.");

            // Detection is now done in Ascend.Awake() before this is called
            // Just read the cached result
            isDedicatedDetected = ServerClientUtils.IsDedicatedServerDetected;

            if (isDedicatedDetected)
                LoggerOptions.LogDebug("Running as dedicated server (ServerClientUtils).");
            else
                LoggerOptions.LogDebug("Running as client/listen-server (ServerClientUtils).");
        }

        // ====================== FORCE CROSSPLAY ======================
        // Vanilla starts the public IP lookup at the end of ParseServerArguments, only when -crossplay already chose PlayFab.
        // Forcing PlayFab after that has to start it too: without the IP the lobby never gets an address, so joining the
        // server by address finds no crossplay lobby and falls back to Steam.
        [HarmonyPatch(typeof(FejdStartup), "ParseServerArguments")]
        [HarmonyPostfix]
        static void ApplyForceCrossplay()
        {
            LoggerOptions.LogDebug($"[Crossplay] ParseServerArguments postfix: dedi={isDedicatedDetected}, "
                + $"config={FiresGhettoNetworkMod.ConfigForceCrossplay.Value}, backend-before={ZNet.m_onlineBackend}.");
            if (!isDedicatedDetected) return;
            switch (FiresGhettoNetworkMod.ConfigForceCrossplay.Value)
            {
                case ForceCrossplayOptions.playfab:
                    ZNet.m_onlineBackend = OnlineBackendType.PlayFab;
                    ZPlayFabMatchmaking.LookupPublicIP();
                    LoggerOptions.LogMessage("[Crossplay] Forcing crossplay ENABLED (PlayFab backend), public IP lookup started.");
                    break;
                case ForceCrossplayOptions.steamworks:
                    ZNet.m_onlineBackend = OnlineBackendType.Steamworks;
                    LoggerOptions.LogMessage("[Crossplay] Forcing crossplay DISABLED (Steamworks backend).");
                    break;
                default:
                    LoggerOptions.LogDebug("[Crossplay] mode: vanilla (respecting command line).");
                    break;
            }
            LoggerOptions.LogDebug($"[Crossplay] backend-after={ZNet.m_onlineBackend}.");
        }

        // Diagnostic: log the FINAL backend when ZNet actually starts. If it differs from what
        // ApplyForceCrossplay set, something reset it after ParseServerArguments (and we'll know to
        // re-assert it on a later hook).
        internal static void LogBackendAtZNetStart()
        {
            LoggerOptions.LogDebug($"[Crossplay] ZNet.Start — online backend is now {ZNet.m_onlineBackend} (dedi={isDedicatedDetected}).");
            if (isDedicatedDetected) LoggerOptions.LogDebug($"Player limit: {DescribePlayerLimit()}.");
        }

        // ====================== CLIENT-SIDE FORCE ======================
        // ApplyForceCrossplay above only covers the dedi (ParseServerArguments). The CLIENT picks its
        // backend when hosting (FejdStartup.GetOnlineBackend) and when joining (ZNet.SetServerHost), so
        // honor "Force Crossplay" there too — otherwise a steamworks config still rides PlayFab client-side.
        private static OnlineBackendType? ForcedBackend()
        {
            switch (FiresGhettoNetworkMod.ConfigForceCrossplay.Value)
            {
                case ForceCrossplayOptions.steamworks: return OnlineBackendType.Steamworks;
                case ForceCrossplayOptions.playfab:    return OnlineBackendType.PlayFab;
                default:                               return (OnlineBackendType?) null; // vanilla — leave Valheim's choice
            }
        }

        // Hosting / start-game backend selection.
        [HarmonyPatch(typeof(FejdStartup), "GetOnlineBackend")]
        [HarmonyPostfix]
        static void ForceClientBackendOnSelect(ref OnlineBackendType __result)
        {
            OnlineBackendType? forced = ForcedBackend();
            if (!forced.HasValue || __result == forced.Value) return;
            LoggerOptions.LogDebug($"[Crossplay] client GetOnlineBackend {__result} -> forced {forced.Value} (config={FiresGhettoNetworkMod.ConfigForceCrossplay.Value}).");
            __result = forced.Value;
        }

        // Joining by address. Vanilla reaches this overload only after finding no crossplay server at the address, so there is
        // no crossplay session a join could be forced onto: forcing PlayFab here leaves the client connecting to nothing.
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SetServerHost), new System.Type[] { typeof(string), typeof(int), typeof(OnlineBackendType) })]
        [HarmonyPostfix]
        static void ForceClientBackendOnJoinByAddress()
        {
            OnlineBackendType? forced = ForcedBackend();
            if (!forced.HasValue || ZNet.m_onlineBackend == forced.Value) return;
            if (forced.Value == OnlineBackendType.PlayFab)
            {
                LoggerOptions.LogWarning("[Crossplay] Force Crossplay=playfab is ignored when joining a server by address: Valheim joins an "
                    + $"address over crossplay only when it finds a crossplay server there, so this join stays on {ZNet.m_onlineBackend}. "
                    + "Join a crossplay server with its join code.");
                return;
            }
            LoggerOptions.LogDebug($"[Crossplay] client SetServerHost(addr) {ZNet.m_onlineBackend} -> forced {forced.Value} (config={FiresGhettoNetworkMod.ConfigForceCrossplay.Value}).");
            ZNet.m_onlineBackend = forced.Value;
        }

        // Joining by a PlayFab/crossplay player id — there's NO Steam address here, so it can't be
        // forced to Steamworks. Make that loud instead of silently riding PlayFab against the config.
        [HarmonyPatch(typeof(ZNet), nameof(ZNet.SetServerHost), new System.Type[] { typeof(string) })]
        [HarmonyPostfix]
        static void WarnCrossplayJoinUnderSteamworks()
        {
            if (FiresGhettoNetworkMod.ConfigForceCrossplay.Value == ForceCrossplayOptions.steamworks)
                LoggerOptions.LogWarning("[Crossplay] Joining a crossplay/PlayFab server entry while Force Crossplay=steamworks — a PlayFab join has no Steam address to force, so this connection stays PlayFab. Join by IP (or a Steam server-list entry) for a Steam connection.");
        }

        // ====================== PLAYER LIMIT OVERRIDE ======================
        // FGN only touches the player cap when its own Player Limit has been changed from vanilla's 10, and never while
        // Azumatt's MaxPlayerCount is loaded: that mod feeds the same constant into its own formula and prefixes the same
        // Steam call, so both acting at once either lowers its cap or adds the two together.
        private const int VanillaPlayerLimit = 10;
        private const string MaxPlayerCountGuid = "Azumatt.MaxPlayerCount";

        private static bool MaxPlayerCountLoaded() => BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(MaxPlayerCountGuid);

        private static int ConfiguredPlayerLimit()
        {
            int limit = FiresGhettoNetworkMod.ConfigPlayerLimit.Value;
            return limit == VanillaPlayerLimit || MaxPlayerCountLoaded() ? 0 : limit;
        }

        internal static string DescribePlayerLimit()
        {
            if (MaxPlayerCountLoaded()) return "left to MaxPlayerCount, which is installed (FGN's Player Limit is ignored)";
            int limit = ConfiguredPlayerLimit();
            return limit > 0 ? $"{limit} (FGN Player Limit)" : "vanilla 10 (FGN's Player Limit is at its default)";
        }

        // 1.6.98: the cap is read per join, so "Player Limit" works live. The transpiler keeps vanilla's constant load and adds a call
        // after it that returns the current Player Limit, or the vanilla constant while the key is at 10 (or MaxPlayerCount is loaded).
        private static bool s_playerLimitLive;

        /// <summary>Called by the patched RPC_PeerInfo right after vanilla loads its constant (10): the cap for this join.</summary>
        public static int LivePlayerLimit(int vanillaLimit)
        {
            int limit = ConfiguredPlayerLimit();
            return limit > 0 ? limit : vanillaLimit;
        }

        /// <summary>From Ascend's SettingChanged on Player Limit.</summary>
        internal static void NotePlayerLimitLive()
        {
            int value = FiresGhettoNetworkMod.ConfigPlayerLimit.Value;
            LoggerOptions.LogInfo($"[FGN] Player Limit now {value}, applied live: "
                + (s_playerLimitLive ? $"the next join is checked against {DescribePlayerLimit()} (the advertised cap changes at restart)"
                : isDedicatedDetected ? "nothing: the join check was not patched (MaxPlayerCount loaded or the constant was not found)"
                : "nothing: only a dedicated server applies it"));
        }

        [HarmonyPatch(typeof(ZNet), "RPC_PeerInfo")]
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> OverridePlayerLimit(IEnumerable<CodeInstruction> instructions)
        {
            int newLimit = ConfiguredPlayerLimit();
            if (!isDedicatedDetected || MaxPlayerCountLoaded()) return instructions;   // 1.6.98: was `|| newLimit <= 0` (a limit at vanilla's 10 left the method alone; now the call returns vanilla's constant then)
            if (newLimit < 0) return OverridePlayerLimitBakedConstant(instructions, newLimit);   // never true (ConfiguredPlayerLimit is 0 or the key); keeps the 1.6.97 path reachable

            var codeList = new List<CodeInstruction>(instructions);
            var liveLimit = AccessTools.Method(typeof(DedicatedServerGroup), nameof(LivePlayerLimit));
            for (int i = 0; i < codeList.Count; i++)
            {
                if (!(codeList[i].opcode == OpCodes.Call && codeList[i].operand is MethodInfo method && method.Name == "GetNrOfPlayers")) continue;
                for (int j = i + 1; j < codeList.Count && j <= i + 2; j++)
                {
                    if (!IsIntConstantLoad(codeList[j])) continue;
                    codeList.Insert(j + 1, new CodeInstruction(OpCodes.Call, liveLimit));   // vanilla's constant stays on the stack as the argument
                    s_playerLimitLive = true;
                    LoggerOptions.LogDebug($"Player limit: ZNet.RPC_PeerInfo reads FGN's Player Limit per join (now {DescribePlayerLimit()}).");
                    return codeList;
                }
            }
            LoggerOptions.LogWarning("Player limit constant not found in ZNet.RPC_PeerInfo. Patch skipped – possible game update or conflicting mod.");
            return codeList;
        }

        /// <summary>The 1.6.97 transpiler body: bakes the Player Limit read at start into the constant (restart to change).</summary>
        static IEnumerable<CodeInstruction> OverridePlayerLimitBakedConstant(IEnumerable<CodeInstruction> instructions, int newLimit)
        {
            var codeList = new List<CodeInstruction>(instructions);
            for (int i = 0; i < codeList.Count; i++)
            {
                if (!(codeList[i].opcode == OpCodes.Call && codeList[i].operand is MethodInfo method && method.Name == "GetNrOfPlayers")) continue;
                for (int j = i + 1; j < codeList.Count && j <= i + 2; j++)
                {
                    if (!IsIntConstantLoad(codeList[j])) continue;
                    codeList[j].opcode = OpCodes.Ldc_I4;
                    codeList[j].operand = newLimit;
                    LoggerOptions.LogDebug($"Player limit: ZNet.RPC_PeerInfo now turns players away at {newLimit}.");
                    return codeList;
                }
            }
            LoggerOptions.LogWarning("Player limit constant not found in ZNet.RPC_PeerInfo. Patch skipped – possible game update or conflicting mod.");
            return codeList;
        }

        // ====================== ADVERTISED MAX OVERRIDE ======================
        // ConfigAdvertisedPlayerLimit when set, otherwise a changed ConfigPlayerLimit; 0 leaves every listing alone. Steam
        // entry points are prefixed below; the PlayFab stores are rewritten further down.
        private static int ResolveAdvertisedLimit()
        {
            if (MaxPlayerCountLoaded()) return 0;
            int advertised = FiresGhettoNetworkMod.ConfigAdvertisedPlayerLimit?.Value ?? 0;
            return advertised > 0 ? advertised : ConfiguredPlayerLimit();
        }

        private static bool IsIntConstantLoad(CodeInstruction ins)
        {
            var op = ins.opcode;
            return op == OpCodes.Ldc_I4
                || op == OpCodes.Ldc_I4_S
                || op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1
                || op == OpCodes.Ldc_I4_2 || op == OpCodes.Ldc_I4_3
                || op == OpCodes.Ldc_I4_4 || op == OpCodes.Ldc_I4_5
                || op == OpCodes.Ldc_I4_6 || op == OpCodes.Ldc_I4_7
                || op == OpCodes.Ldc_I4_8;
        }

        // A transpiler on ZSteamMatchmaking.RegisterServer broke the CreateLobby callback chain, so the Steam SDK
        // entry points are prefixed instead. The dedicated build lists itself through SetMaxPlayerCount (10 in RegisterServer,
        // 64 in SteamManager.Awake); CreateLobby is the client build's path.
        // The Xbox build has no ZSteamSocket: these two live in SteamPatches, attached by Ascend only when
        // SteamSide.Present, so reading DedicatedServerGroup's attributes never resolves a Steamworks type.
        [HarmonyPatch]
        internal static class SteamPatches
        {
            static bool Prepare() => SteamSide.Present;

            [HarmonyPatch(typeof(Steamworks.SteamMatchmaking), nameof(Steamworks.SteamMatchmaking.CreateLobby))]
            [HarmonyPrefix]
            static void OverrideSteamLobbyMaxMembers(Steamworks.ELobbyType eLobbyType, ref int cMaxMembers)
            {
                if (!isDedicatedDetected) return;
                int target = ResolveAdvertisedLimit();
                if (target <= 0 || cMaxMembers == target) return;
                LoggerOptions.LogDebug($"Overriding SteamMatchmaking.CreateLobby cMaxMembers: {cMaxMembers} → {target}");
                cMaxMembers = target;
            }

            [HarmonyPatch(typeof(Steamworks.SteamGameServer), nameof(Steamworks.SteamGameServer.SetMaxPlayerCount))]
            [HarmonyPrefix]
            static void OverrideSteamGameServerMaxPlayers(ref int cPlayersMax)
            {
                if (!isDedicatedDetected) return;
                int target = ResolveAdvertisedLimit();
                if (target <= 0 || cPlayersMax == target) return;
                LoggerOptions.LogDebug($"Overriding SteamGameServer.SetMaxPlayerCount cPlayersMax: {cPlayersMax} → {target}");
                cPlayersMax = target;
            }
        }

        private const int VanillaDedicatedLobbySeats = 11;
        private const int VanillaSessionMaxPlayers = 10;
        private const int MinAdvertisedPlayers = 2;
        private const int MaxAdvertisedPlayers = 64;

        /// <summary>Lobby capacity carries a seat for the dedicated server itself, which vanilla's browser subtracts back off.</summary>
        public static int PlayFabLobbyCapacity()
        {
            int advertised = ResolveAdvertisedLimit();
            if (advertised <= 0) return VanillaDedicatedLobbySeats;
            if (ZNet.instance != null && ZNet.instance.IsDedicated()) advertised += 1;
            return Mathf.Clamp(advertised, MinAdvertisedPlayers, MaxAdvertisedPlayers);
        }

        public static int PlayFabSessionMaxPlayers()
        {
            int advertised = ResolveAdvertisedLimit();
            if (advertised <= 0) return VanillaSessionMaxPlayers;
            return Mathf.Clamp(advertised, MinAdvertisedPlayers, MaxAdvertisedPlayers);
        }

        /// <summary>The crossplay browser reads these two writes; the Steam SDK prefixes above cannot reach them.</summary>
        [HarmonyPatch(typeof(ZPlayFabMatchmaking), "CreateLobby")]
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> OverridePlayFabLobbyCapacity(IEnumerable<CodeInstruction> instructions)
        {
            return RewriteMaxPlayersStore(instructions, "ZPlayFabMatchmaking.CreateLobby",
                "CreateLobbyRequest::MaxPlayers", nameof(PlayFabLobbyCapacity));
        }

        [HarmonyPatch(typeof(ZPlayFabMatchmaking), "SetPlatformMatchmakingData")]
        [HarmonyTranspiler]
        static IEnumerable<CodeInstruction> OverridePlayFabSessionMax(IEnumerable<CodeInstruction> instructions)
        {
            return RewriteMaxPlayersStore(instructions, "ZPlayFabMatchmaking.SetPlatformMatchmakingData",
                "MultiplayerSessionData::m_maxPlayers", nameof(PlayFabSessionMaxPlayers));
        }

        /// <summary>Anchors on the field store rather than the literal: the client build writes 10 there, the dedicated build 11.</summary>
        private static IEnumerable<CodeInstruction> RewriteMaxPlayersStore(
            IEnumerable<CodeInstruction> instructions, string patchedMethod, string fieldId, string capacityGetter)
        {
            if (!isDedicatedDetected || ResolveAdvertisedLimit() <= 0) return instructions;

            var code = new List<CodeInstruction>(instructions);
            var capacity = AccessTools.Method(typeof(DedicatedServerGroup), capacityGetter);
            int rewritten = 0;

            for (int i = 1; i < code.Count; i++)
            {
                if (code[i].opcode != OpCodes.Stfld) continue;

                var field = code[i].operand as FieldInfo;
                if (field == null || field.DeclaringType == null) continue;
                if (field.DeclaringType.Name + "::" + field.Name != fieldId) continue;
                if (!IsIntConstantLoad(code[i - 1])) continue;

                code[i - 1] = new CodeInstruction(OpCodes.Call, capacity);
                rewritten++;
            }

            if (rewritten == 0)
                LoggerOptions.LogWarning(
                    $"Advertised player limit: {patchedMethod} has no constant store into {fieldId}; the crossplay browser keeps vanilla's max.");
            else
                LoggerOptions.LogDebug($"Advertised player limit: rewrote {rewritten} store(s) into {fieldId} in {patchedMethod}.");

            return code;
        }
    }
}