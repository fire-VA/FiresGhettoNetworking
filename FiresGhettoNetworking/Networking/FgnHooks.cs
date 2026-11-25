using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using FiresGhettoNetworkMod.AutoTune;
using HarmonyLib;
using UnityEngine;
using Unity.Profiling;

namespace FiresGhettoNetworkMod
{
    /// <summary>
    /// FGN's one Harmony hook per game method and patch kind. Each feature keeps its handler; the hook calls the handlers of
    /// the features Ascend attached, in the order their separate hooks ran: priority first, then attach order.
    /// </summary>
    internal static class FgnHooks
    {
        private static readonly HashSet<Type> s_attached = new HashSet<Type>();

        private static bool s_compression, s_rates, s_dedicated, s_liveRefPos, s_heartbeat, s_pieceAudit,
            s_disconnects, s_bulk, s_wireWriter, s_zdoDelta, s_disarmTest, s_compressionTest, s_stressTests, s_headroom,
            s_links, s_scheduler, s_echo, s_creatures, s_helm, s_keepalive, s_roundTrip, s_floodTest, s_playerSync,
            s_cleanup, s_autoTune, s_profile, s_sectors, s_router, s_stations, s_shipFixes,
            s_shipSim, s_serverAuthority, s_ownershipV3, s_ownershipV2, s_fight;

        internal static void NoteAttached(Type feature) => s_attached.Add(feature);

        private static bool On(Type feature) => s_attached.Contains(feature);

        // Builds without ZSteamSocket (Xbox / Game Pass): KeepaliveFirst's fields name ZSteamSocket; this NoInlining step keeps
        // ReadAttachedFeatures' JIT from setting it up. Called only when SteamSide.Present.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool KeepaliveReady() => KeepaliveFirst.Ready;

        internal static Type[] ReadAttachedFeatures()
        {
            s_compression = On(typeof(CompressionGroup));
            s_rates = On(typeof(NetworkingRatesGroup));
            s_dedicated = On(typeof(DedicatedServerGroup));
            s_liveRefPos = On(typeof(SyncListRefPosPatches));
            s_heartbeat = On(typeof(SendZDOsHeartbeatDiagnostic));
            
            s_disconnects = On(typeof(ServerDisconnectDiagnostics));
            s_bulk = On(typeof(BulkTransferGatePatches));
            s_wireWriter = On(typeof(ZdoWireWriter));
            s_zdoDelta = On(typeof(ZDODeltaPatches));
            s_disarmTest = On(typeof(DisarmOverloadTest));
            s_compressionTest = On(typeof(CompressionRoundTripTest));
            s_stressTests = On(typeof(SocketStressTests));
            s_headroom = On(typeof(SendQueueHeadroomMonitor));
            s_links = On(typeof(LinkController));
            s_scheduler = On(typeof(SendScheduler));
            s_echo = On(typeof(ConnectionEcho));
            s_creatures = On(typeof(CreatureOwnership));
            s_helm = On(typeof(HelmOwnership));
            s_keepalive = SteamSide.Present && On(typeof(KeepaliveFirst)) && KeepaliveReady();   // KeepaliveFirst is Steam-only
            s_roundTrip = On(typeof(RoundTripTrace));
            s_floodTest = On(typeof(ZdoFloodTest));
            s_playerSync = On(typeof(PlayerPositionSyncPatches));
            
            s_autoTune = On(typeof(AutoTuneProbeHooks));
            s_profile = On(typeof(ServerFrameProfile));
            s_sectors = On(typeof(SectorChangeTracker));
            s_router = On(typeof(RpcRouterPatches));
            s_stations = On(typeof(StationRouter));
            s_shipFixes = On(typeof(ShipFixesGroup));
            s_shipSim = On(typeof(ServerShipSimulationPatches));
            s_serverAuthority = On(typeof(ServerAuthorityPatches));
            s_ownershipV3 = On(typeof(ServerOwnershipPatchesV3));
            s_ownershipV2 = On(typeof(ServerOwnershipPatches));
            s_fight = On(typeof(FightNet));   // 1.6.98: always attached (was only with a key on at start); FightNet.OnDeserialize / OnShutdown return at once with nothing tracked
            Type[] hooks = typeof(FgnHooks).GetNestedTypes(BindingFlags.NonPublic);
            if (SteamSide.Present) return hooks;
            // Without ZSteamSocket (Xbox / Game Pass builds) reading the ZSteamSocket hooks' attributes throws there, so they are
            // not handed to Harmony at all.
            return Array.FindAll(hooks, hook => hook != typeof(ZSteamSocketSend) && hook != typeof(ZSteamSocketRecv));
        }

        [HarmonyPatch]
        private static class ZNetStart
        {
            static bool Prepare() => s_compression || s_rates || s_dedicated || s_bulk || s_wireWriter || s_disarmTest
                || s_compressionTest || s_stressTests || s_headroom || s_links || s_scheduler || s_floodTest || s_autoTune || s_sectors
                || s_echo;

            [HarmonyPatch(typeof(ZNet), "Start"), HarmonyPostfix]
            // 1.5.79 ([classes-ui]'s load/save audit M16): each handler runs on its own, so one throw (the rates reflection, a
            // duplicate Register, ...) no longer leaves every later feature off for the session; it logs one error naming the handler.
            static void Postfix(ZNet __instance)
            {
                if (s_compression) Guarded("CompressionGroup.OnZNetStart", CompressionGroup.OnZNetStart);
                if (s_echo) Guarded("FgnVersionGate.OnZNetStart", FgnVersionGate.OnZNetStart);
                if (s_rates) Guarded("NetworkingRatesGroup.EnsureRatesOnStart", NetworkingRatesGroup.EnsureRatesOnStart);
                if (s_dedicated) Guarded("DedicatedServerGroup.LogBackendAtZNetStart", DedicatedServerGroup.LogBackendAtZNetStart);
                if (s_bulk) Guarded("BulkTransferGatePatches.ApplyOnZNetStart", BulkTransferGatePatches.ApplyOnZNetStart);
                if (s_wireWriter) Guarded("ZdoWireWriter.ZNet_Start_DetectForeignSerializer", ZdoWireWriter.ZNet_Start_DetectForeignSerializer);
                if (s_disarmTest) Guarded("DisarmOverloadTest.OnZNetStart", DisarmOverloadTest.OnZNetStart);
                if (s_compressionTest) Guarded("CompressionRoundTripTest.OnZNetStart", CompressionRoundTripTest.OnZNetStart);
                if (s_stressTests) Guarded("SocketStressTests.OnZNetStart", SocketStressTests.OnZNetStart);
                if (s_headroom) Guarded("SendQueueHeadroomMonitor.OnZNetStart", SendQueueHeadroomMonitor.OnZNetStart);
                if (s_links) Guarded("LinkController.OnZNetStart", LinkController.OnZNetStart);
                if (s_scheduler) Guarded("SendScheduler.OnZNetStart", SendScheduler.OnZNetStart);
                if (s_floodTest) Guarded("ZdoFloodTest.OnZNetStart", ZdoFloodTest.OnZNetStart);
                if (s_autoTune) Guarded("AutoTuneProbeHooks.ZNet_Start_Postfix", AutoTuneProbeHooks.ZNet_Start_Postfix);
                if (s_sectors) Guarded("SectorChangeTracker.OnStart", () => SectorChangeTracker.OnStart(__instance));
            }

            private static void Guarded(string name, Action run)
            {
                try { run(); }
                catch (Exception ex) { LoggerOptions.LogError($"[FGN] ZNet.Start handler {name} failed (the other start handlers still ran): {ex}"); }
            }
        }

        [HarmonyPatch]
        private static class ZNetOnNewConnection
        {
            static bool Prepare() => s_compression || s_disconnects || s_echo || s_creatures || s_autoTune;

            [HarmonyPatch(typeof(ZNet), "OnNewConnection"), HarmonyPostfix]
            static void Postfix(ZNet __instance, ZNetPeer peer)
            {
                if (s_compression) CompressionGroup.OnNewConnection(peer);
                if (s_disconnects) ServerDisconnectDiagnostics.OnNewConnection_StampConnectTime(peer);
                if (s_echo) ConnectionEcho.OnNewConnection(__instance, peer);
                if (s_creatures) CreatureOwnership.OnNewConnection(__instance, peer);
                if (s_autoTune) AutoTuneProbeHooks.ZNet_OnNewConnection_Postfix(peer);
            }
        }

        [HarmonyPatch]
        private static class ZNetDisconnect
        {
            static bool Prepare() => s_disconnects || s_compression || s_echo || s_autoTune;

            [HarmonyPatch(typeof(ZNet), nameof(ZNet.Disconnect)), HarmonyPrefix]
            static void Prefix(ZNetPeer peer)
            {
                if (s_disconnects) ServerDisconnectDiagnostics.Disconnect_LogPeer(peer);
            }

            [HarmonyPatch(typeof(ZNet), nameof(ZNet.Disconnect)), HarmonyPostfix]
            static void Postfix(ZNetPeer peer)
            {
                if (s_compression) CompressionGroup.OnDisconnect(peer);
                if (s_echo) ConnectionEcho.OnDisconnect(peer);
                if (s_echo) FgnVersionGate.OnDisconnect(peer);
                if (s_autoTune) AutoTuneProbeHooks.ZNet_Disconnect_Postfix(peer);
            }
        }

        [HarmonyPatch]
        private static class ZNetShutdown
        {
            static bool Prepare() => s_compression || s_links || s_scheduler || s_echo || s_creatures || s_helm || s_autoTune
                || s_sectors || s_stations || s_fight;

            [HarmonyPatch(typeof(ZNet), nameof(ZNet.Shutdown)), HarmonyPostfix]
            static void Postfix()
            {
                if (s_fight) FightNet.OnShutdown();
                if (s_compression) CompressionGroup.OnZNetShutdown();
                if (s_links) LinkController.OnZNetShutdown();
                if (s_scheduler) SendScheduler.OnZNetShutdown();
                if (s_echo) ConnectionEcho.OnShutdown();
                if (s_echo) FgnVersionGate.OnShutdown();
                if (s_creatures) CreatureOwnership.OnShutdown();
                ResourceOwnership.OnShutdown();   // 1.6.69
                PeerStalls.OnShutdown();   // 1.6.69
                PortalAhead.OnShutdown();   // 1.6.72 ([fgn] merge: per-session portal state)
                ArrivalGate.OnShutdown();   // [wishbone] arrival
                ServerSweep.OnShutdown();   // [wishbone] server N39/N43 (clears lists only)
                if (s_helm) HelmOwnership.OnShutdown();
                if (s_autoTune) AutoTuneProbeHooks.ZNet_Shutdown_Postfix();
                if (s_sectors) SectorChangeTracker.OnShutdown();
                if (s_stations) StationRouter.OnZNetShutdown();
            }
        }

        [HarmonyPatch]
        private static class ZNetOnDestroy
        {
            private static readonly System.Reflection.EventInfo s_graphicsChanged =
                typeof(GraphicsSettingsManager).GetEvent("GraphicsSettingsChanged", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            /// <summary>
            /// Fixes a vanilla error at quit. Vanilla's OnDestroy disposes m_blockCheckHandler,
            /// which only ZNet.Start creates. A game that quits while the main menu is still loading destroys that scene's ZNet after its
            /// Awake but before its Start, and the Dispose throws ("NullReferenceException at
            /// ZNet.DMD&lt;ZNet::OnDestroy&gt;"). For such a ZNet this does vanilla's work without the Dispose: log, clear the instance,
            /// and undo Awake's graphics-settings subscription.
            /// </summary>
            [HarmonyPatch(typeof(ZNet), "OnDestroy"), HarmonyPrefix]
            static bool Prefix(ZNet __instance)
            {
                if (__instance == null || __instance.m_blockCheckHandler != null) return true;
                ZLog.Log("ZNet OnDestroy");
                if (ZNet.m_instance == __instance) ZNet.m_instance = null;
                try
                {
                    Delegate handshake = Delegate.CreateDelegate(typeof(Action), __instance, "SimulationDistanceServerHandshake");
                    s_graphicsChanged?.RemoveEventHandler(null, handshake);
                }
                catch (Exception) { }   // quitting anyway: a missing handler must not bring back the error this replaces
                return false;
            }

            [HarmonyPatch(typeof(ZNet), "OnDestroy"), HarmonyPostfix]
            static void Postfix()
            {
                if (s_links) LinkController.OnZNetDestroy();
                if (s_autoTune) AutoTuneProbeHooks.ZNet_OnDestroy_Postfix();
            }
        }

        [HarmonyPatch]
        private static class ZNetUpdate
        {
            static bool Prepare() => s_profile || s_sectors || s_links || s_echo || s_dedicated;

            private static ProfilerMarker s_pm_ZNetUpdatePre; private static bool s_pm_ZNetUpdatePre_ok;
            [HarmonyPatch(typeof(ZNet), "Update"), HarmonyPrefix, HarmonyPriority(Priority.First)]
            static void Prefix()
            {
                using (FgnPm.Auto(ref s_pm_ZNetUpdatePre, ref s_pm_ZNetUpdatePre_ok, "FGN FgnHooks.ZNetUpdate.Prefix"))
                {
                    if (s_profile) ServerFrameProfile.NetBegin();
                    if (s_sectors) SectorChangeTracker.NextFrame();
                }
            }

            private static ProfilerMarker s_pm_ZNetUpdatePost; private static bool s_pm_ZNetUpdatePost_ok;
            [HarmonyPatch(typeof(ZNet), "Update"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
            static void Postfix(ZNet __instance)
            {
                using (FgnPm.Auto(ref s_pm_ZNetUpdatePost, ref s_pm_ZNetUpdatePost_ok, "FGN FgnHooks.ZNetUpdate.Postfix"))
                {
                    if (s_dedicated) RefPosAudit.Tick(__instance);
                    if (s_links) LinkController.ReportPeriodically(__instance);
                    if (s_echo) ConnectionEcho.SendEchoes(__instance);
                    if (s_echo) FgnVersionGate.Tick(__instance);
                    if (s_profile) ServerFrameProfile.NetEnd();
                    FgnPerf.Tick();
                }
            }
        }

        [HarmonyPatch]
        private static class ZDOManUpdate
        {
            static bool Prepare() => s_profile || s_zdoDelta || s_creatures || s_stations;

            private static ProfilerMarker s_pm_ZdoManUpdatePre; private static bool s_pm_ZdoManUpdatePre_ok;
            [HarmonyPatch(typeof(ZDOMan), nameof(ZDOMan.Update)), HarmonyPrefix, HarmonyPriority(Priority.First)]
            static void Prefix()
            {
                using (FgnPm.Auto(ref s_pm_ZdoManUpdatePre, ref s_pm_ZdoManUpdatePre_ok, "FGN FgnHooks.ZDOManUpdate.Prefix"))
                {
                    if (s_profile) ServerFrameProfile.SendBegin();
                }
            }

            private static ProfilerMarker s_pm_ZdoManUpdatePost; private static bool s_pm_ZdoManUpdatePost_ok;
            [HarmonyPatch(typeof(ZDOMan), nameof(ZDOMan.Update)), HarmonyPostfix, HarmonyPriority(Priority.Last)]
            static void Postfix(ZDOMan __instance)
            {
                using (FgnPm.Auto(ref s_pm_ZdoManUpdatePost, ref s_pm_ZdoManUpdatePost_ok, "FGN FgnHooks.ZDOManUpdate.Postfix"))
                {
                    if (s_zdoDelta) ZDODeltaPatches.ZDOMan_Update_ForgetExpiredSnapshots(__instance);
                    if (s_creatures)
                    {
                        long perf = FgnPerf.Begin();
                        CreatureOwnership.Balance(__instance);
                        FgnPerf.End(FgnPerf.Point.CreatureBalance, perf);
                    }
                    ResourceOwnership.Tick(__instance);   // 1.6.69 (returns at once with nothing pending)
                    if (s_stations) StationRouter.ReleaseHeld();
                    if (s_profile) ServerFrameProfile.SendEnd();
                }
            }
        }

        [HarmonyPatch]
        private static class ZDOManCreateSyncList
        {
            static bool Prepare() => s_profile || s_sectors || s_liveRefPos;

            [HarmonyPatch(typeof(ZDOMan), "CreateSyncList"), HarmonyPrefix, HarmonyPriority(Priority.First)]
            static void Prefix(ZDOMan.ZDOPeer peer)
            {
                s_syncListPerf = FgnPerf.Begin();
                if (s_profile) ServerFrameProfile.ScanBegin();
                if (s_sectors) SectorChangeTracker.ScanBegin(peer);
            }

            [HarmonyPatch(typeof(ZDOMan), "CreateSyncList"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
            static void Postfix()
            {
                if (s_profile) ServerFrameProfile.ScanEnd();
            }

            [HarmonyPatch(typeof(ZDOMan), "CreateSyncList"), HarmonyFinalizer]
            static void Finalizer()
            {
                if (s_sectors) SectorChangeTracker.ScanEnd();
                FgnPerf.End(FgnPerf.Point.SyncList, s_syncListPerf);
                s_syncListPerf = 0L;
            }

            private static long s_syncListPerf;

            [HarmonyPatch(typeof(ZDOMan), "CreateSyncList"), HarmonyTranspiler]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => s_liveRefPos ? SyncListRefPosPatches.CreateSyncList_LiveRefPosTranspiler(instructions) : instructions;
        }

        [HarmonyPatch]
        private static class ZDOManSendZDOToPeers2
        {
            static bool Prepare() => s_rates || s_scheduler;

            private static ProfilerMarker s_pm_SendToPeers2Pre; private static bool s_pm_SendToPeers2Pre_ok;
            [HarmonyPatch(typeof(ZDOMan), "SendZDOToPeers2"), HarmonyPrefix]
            static bool Prefix(ZDOMan __instance, ref float dt)
            {
                using (FgnPm.Auto(ref s_pm_SendToPeers2Pre, ref s_pm_SendToPeers2Pre_ok, "FGN FgnHooks.ZDOManSendZDOToPeers2.Prefix"))
                {
                    if (s_rates) NetworkingRatesGroup.AdjustUpdateInterval(ref dt);
                    return !s_scheduler || SendScheduler.SendZDOToPeers2_Prefix(__instance);
                }
            }
        }

        [HarmonyPatch]
        private static class ZDOManSendZDOs
        {
            static bool Prepare() => s_zdoDelta || s_heartbeat || s_rates;

            private static ProfilerMarker s_pm_SendZdosPre; private static bool s_pm_SendZdosPre_ok;
            [HarmonyPatch(typeof(ZDOMan), "SendZDOs"), HarmonyPrefix, HarmonyPriority(Priority.Last)]
            static void Prefix(ZDOMan.ZDOPeer peer, bool flush)
            {
                using (FgnPm.Auto(ref s_pm_SendZdosPre, ref s_pm_SendZdosPre_ok, "FGN FgnHooks.ZDOManSendZDOs.Prefix"))
                {
                    if (s_zdoDelta) ZDODeltaPatches.SendZDOs_Prefix(peer, flush);
                    if (s_heartbeat) SendZDOsHeartbeatDiagnostic.SendZDOs_Heartbeat_Prefix(peer, flush);
                }
            }

            private static ProfilerMarker s_pm_SendZdosPost; private static bool s_pm_SendZdosPost_ok;
            [HarmonyPatch(typeof(ZDOMan), "SendZDOs"), HarmonyPostfix]
            static void Postfix(ZDOMan.ZDOPeer peer, bool flush)
            {
                using (FgnPm.Auto(ref s_pm_SendZdosPost, ref s_pm_SendZdosPost_ok, "FGN FgnHooks.ZDOManSendZDOs.Postfix"))
                {
                    if (s_zdoDelta) ZDODeltaPatches.SendZDOs_Postfix(peer, flush);
                }
            }

            [HarmonyPatch(typeof(ZDOMan), "SendZDOs"), HarmonyTranspiler]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => s_rates ? NetworkingRatesGroup.SendZDOs_WindowTranspiler(instructions) : instructions;
        }

        [HarmonyPatch]
        private static class ZDOManReleaseNearbyZDOS
        {
            static bool Prepare() => s_ownershipV3 || s_ownershipV2;

            private static ProfilerMarker s_pm_ReleaseNearbyPre; private static bool s_pm_ReleaseNearbyPre_ok;
            [HarmonyPatch(typeof(ZDOMan), "ReleaseNearbyZDOS"), HarmonyPrefix]
            static bool Prefix(ZDOMan __instance, Vector3 refPosition, long uid)
            {
                using (FgnPm.Auto(ref s_pm_ReleaseNearbyPre, ref s_pm_ReleaseNearbyPre_ok, "FGN FgnHooks.ZDOManReleaseNearbyZDOS.Prefix"))
                {
                    long perf = FgnPerf.Begin();
                    bool runOriginal = true;
                    if (s_ownershipV3) runOriginal &= ServerOwnershipPatchesV3.ReleaseNearbyZDOS_Prefix(__instance, refPosition, uid);
                    if (s_ownershipV2) runOriginal &= ServerOwnershipPatches.ReleaseNearbyZDOS_Prefix(__instance, refPosition, uid);
                    FgnPerf.End(FgnPerf.Point.ReleaseNearby, perf);
                    return runOriginal;
                }
            }
        }

        [HarmonyPatch]
        private static class ZDOManRemovePeer
        {
            static bool Prepare() => s_heartbeat || s_zdoDelta || s_links || s_scheduler || s_sectors || s_serverAuthority;

            [HarmonyPatch(typeof(ZDOMan), "RemovePeer"), HarmonyPostfix]
            static void Postfix(ZNetPeer netPeer)
            {
                if (s_heartbeat) SendZDOsHeartbeatDiagnostic.RemovePeer_ClearStats_Postfix(netPeer);
                if (s_zdoDelta) ZDODeltaPatches.RemovePeer_Postfix(netPeer);
                if (s_links) LinkController.OnRemovePeer(netPeer);
                if (s_scheduler) SendScheduler.OnRemovePeer(netPeer);
                if (s_sectors) SectorChangeTracker.OnRemovePeer(netPeer);
                if (s_serverAuthority) ServerAuthorityPatches.RemovePeer_ClearMotion_Postfix(netPeer);
            }
        }

        [HarmonyPatch]
        private static class ZDODeserialize
        {
            static bool Prepare() => s_playerSync || s_sectors || s_fight;

            [HarmonyPatch(typeof(ZDO), nameof(ZDO.Deserialize)), HarmonyPostfix]
            static void Postfix(ZDO __instance)
            {
                long perf = FgnPerf.Begin();
                if (s_playerSync) PlayerPositionSyncPatches.ZDO_Deserialize_Postfix(__instance);
                if (s_sectors) SectorChangeTracker.OnDeserialize(__instance);
                if (s_fight) FightNet.OnDeserialize(__instance);   // stagger census: attacker sees the pushed target move
                FgnPerf.End(FgnPerf.Point.ZdoDeserialize, perf);
            }
        }

        [HarmonyPatch]
        private static class ZNetSceneAwake
        {
            static bool Prepare() => s_pieceAudit || s_ownershipV3 || s_ownershipV2;

            [HarmonyPatch(typeof(ZNetScene), "Awake"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
            static void Postfix(ZNetScene __instance)
            {
                
                if (s_ownershipV3) ServerOwnershipPatchesV3.ZNetScene_Awake_BuildSet(__instance);
                if (s_ownershipV2) ServerOwnershipPatches.ZNetScene_Awake_BuildExclusionSets(__instance);
            }
        }

        [HarmonyPatch]
        private static class ZNetSceneShutdown
        {
            static bool Prepare() => true;   // 1.6.83: VehicleOwnershipEdge.Clear must always run at shutdown (ClientCleanupThrottle, which did it, moved out)

            [HarmonyPatch(typeof(ZNetScene), "Shutdown"), HarmonyPostfix]
            static void Postfix()
            {
                VehicleOwnershipEdge.Clear();   // 1.6.83: was inside the removed ClientCleanupThrottle shutdown
                if (s_shipSim) ServerShipSimulationPatches.ZNetScene_Shutdown_ClearParked();
                if (s_ownershipV3) ServerOwnershipPatchesV3.ZNetScene_Shutdown_DropSet();
            }
        }

        [HarmonyPatch]
        private static class TombStoneAwake
        {
            static bool Prepare() => s_serverAuthority;

            [HarmonyPatch(typeof(TombStone), "Awake"), HarmonyPostfix]
            static void Postfix(TombStone __instance)
            {
                if (s_serverAuthority) ServerAuthorityPatches.TombStone_Awake_DediKinematic_Postfix(__instance);
            }
        }

        [HarmonyPatch]
        private static class ZRoutedRpcRouteRPC
        {
            static bool Prepare() => s_router;

            // Last, so other mods' RouteRPC prefixes (EWP: Say cancel, teleport tracking) see a broadcast and can veto it
            // before the router sends it to its filtered list instead of vanilla's everyone.
            [HarmonyPatch(typeof(ZRoutedRpc), "RouteRPC"), HarmonyPrefix, HarmonyPriority(Priority.Last)]
            static bool Prefix(ZRoutedRpc __instance, ZRoutedRpc.RoutedRPCData rpcData, bool __runOriginal)
            {
                bool runOriginal = !s_router || RpcRouterPatches.RouteRPC_Prefix(__instance, rpcData, __runOriginal);
                return runOriginal;
            }
        }

        [HarmonyPatch]
        private static class ZoneSystemUpdate
        {
            static bool Prepare() => s_profile || s_serverAuthority;

            private static ProfilerMarker s_pm_ZsUpdatePre; private static bool s_pm_ZsUpdatePre_ok;
            [HarmonyPatch(typeof(ZoneSystem), "Update"), HarmonyPrefix, HarmonyPriority(Priority.First)]
            static void Prefix()
            {
                using (FgnPm.Auto(ref s_pm_ZsUpdatePre, ref s_pm_ZsUpdatePre_ok, "FGN FgnHooks.ZoneSystemUpdate.Prefix"))
                {
                    if (s_profile) ServerFrameProfile.ZoneBegin();
                }
            }

            private static ProfilerMarker s_pm_ZsUpdatePost; private static bool s_pm_ZsUpdatePost_ok;
            [HarmonyPatch(typeof(ZoneSystem), "Update"), HarmonyPostfix, HarmonyPriority(Priority.Last)]
            static void Postfix(ZoneSystem __instance)
            {
                using (FgnPm.Auto(ref s_pm_ZsUpdatePost, ref s_pm_ZsUpdatePost_ok, "FGN FgnHooks.ZoneSystemUpdate.Postfix"))
                {
                    if (s_serverAuthority) ServerAuthorityPatches.ZoneSystem_Update_Postfix(__instance);
                    if (s_profile) ServerFrameProfile.ZoneEnd();
                }
            }
        }

                [HarmonyPatch]
        private static class ZSteamSocketSend
        {
            static bool Prepare() => SteamSide.Present && (s_keepalive || s_compression);

            [HarmonyPatch(typeof(ZSteamSocket), nameof(ZSteamSocket.Send), new[] { typeof(ZPackage) }), HarmonyPrefix, HarmonyPriority(Priority.First)]
            static bool Prefix(ZSteamSocket __instance, ZPackage pkg) => !s_keepalive || KeepaliveFirst.JumpQueue(__instance, pkg);

            [HarmonyPatch(typeof(ZSteamSocket), nameof(ZSteamSocket.Send), new[] { typeof(ZPackage) }), HarmonyTranspiler]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => s_compression ? CompressionGroup.Steam_CompressOnEnqueue(instructions) : instructions;
        }

        [HarmonyPatch]
        private static class ZSteamSocketRecv
        {
            static bool Prepare() => SteamSide.Present && (s_compression || s_roundTrip);

            [HarmonyPatch(typeof(ZSteamSocket), nameof(ZSteamSocket.Recv)), HarmonyPostfix]
            static void Postfix(ref ZPackage __result, ZSteamSocket __instance)
            {
                if (s_compression) CompressionGroup.Steam_RecvCompressed(ref __result, __instance);
            }

            [HarmonyPatch(typeof(ZSteamSocket), nameof(ZSteamSocket.Recv)), HarmonyTranspiler]
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
                => s_roundTrip ? RoundTripTrace.NoteEachSteamArrival(instructions) : instructions;
        }

        [HarmonyPatch]
        private static class ShipCustomFixedUpdate
        {
            static bool Prepare() => s_shipSim || s_shipFixes || s_helm;

            [HarmonyPatch(typeof(Ship), nameof(Ship.CustomFixedUpdate)), HarmonyPrefix]
            static bool Prefix(Ship __instance, ZNetView ___m_nview, Rigidbody ___m_body)
            {
                long perf = FgnPerf.Begin();
                if (s_helm) HelmOwnership.HoldSlamOnTakeover(__instance, ___m_nview);
                bool runOriginal = !s_shipSim
                    || ServerShipSimulationPatches.Ship_CustomFixedUpdate_ParkUntilEnvironmentReady(__instance, ___m_nview, ___m_body);
                FgnPerf.End(FgnPerf.Point.ShipFixed, perf);
                return runOriginal;
            }

            [HarmonyPatch(typeof(Ship), nameof(Ship.CustomFixedUpdate)), HarmonyPostfix]
            static void Postfix(Ship __instance)
            {
                if (s_shipFixes)
                {
                    long perf = FgnPerf.Begin();
                    ShipFixesGroup.CustomFixedUpdate_Postfix(__instance);
                    FgnPerf.End(FgnPerf.Point.ShipFixed, perf);
                }
            }
        }
    }
}
