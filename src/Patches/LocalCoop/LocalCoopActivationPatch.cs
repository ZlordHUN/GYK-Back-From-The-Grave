using HarmonyLib;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches to enable local co-op and online co-op when player spawns in game
    /// </summary>
    [HarmonyPatch]
    public class LocalCoopActivationPatch
    {
        private static bool hasActivated = false;

        /// <summary>
        /// After PlayerComponent.SpawnPlayer is called, activate appropriate co-op mode
        /// </summary>
        [HarmonyPatch(typeof(PlayerComponent), "SpawnPlayer")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)] // Run after other postfixes
        public static void ActivateCoopOnSpawn_Postfix(bool is_local_player, PlayerComponent __result)
        {
            CoopMod.Logger.LogInfo($"[CoopActivation] ActivateCoopOnSpawn_Postfix called, is_local={is_local_player}");

            // SpawnPlayer can synchronously create remote peers while the
            // original local startup frame is still active. Those callbacks
            // are not candidates for the exact local received-startup activation receipt.
            // Keep this no-op ahead of receipt lookup so a remote result can
            // never retire the local player's pending activation.
            if (!is_local_player)
            {
                CoopMod.Logger.LogInfo("[CoopActivation] Non-local player spawned, ignoring");
                return;
            }

            JoinerProfileManager startupOwner = null;
            object startupReceipt = null;
            object receivedActivationToken = null;
            object typedHostActivationToken = null;
            bool receivedActivationRequired = false;
            bool receivedActivationCompleted = false;
            bool typedHostActivationRequired = false;
            bool typedHostActivationCompleted = false;
            if (NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                        out startupOwner, out startupReceipt, out _))
                    return;
                receivedActivationRequired =
                    startupOwner.RequiresNativeReceivedClientActivation(startupReceipt);
                typedHostActivationRequired =
                    startupOwner.RequiresNativeTypedHostActivation(startupReceipt);
                if (receivedActivationRequired &&
                    !startupOwner.IsNativeReceivedClientActivationCurrent(
                        startupReceipt, __result, OnlineCoopManager.Instance))
                {
                    startupOwner.RetireNativeStartupReceipt(startupReceipt);
                    return;
                }
                if (typedHostActivationRequired &&
                    !startupOwner.IsNativeTypedHostActivationCurrent(
                        startupReceipt, __result, OnlineCoopManager.Instance))
                {
                    startupOwner.RetireNativeStartupReceipt(startupReceipt);
                    return;
                }
            }

            // Only activate once per game session
            if (hasActivated && !receivedActivationRequired &&
                !typedHostActivationRequired)
            {
                CoopMod.Logger.LogInfo("[CoopActivation] Already activated, skipping");
                return;
            }

            CoopMod.Logger.LogInfo("[CoopActivation] Local player spawned!");

            // Check if we're in an online multiplayer session
            if (SteamLobbyManager.Instance?.IsInLobby == true)
            {
                CoopMod.Logger.LogInfo("[CoopActivation] In online lobby - spawning remote player immediately (like local coop)");
                
                // Spawn remote player immediately, just like local coop does
                // This ensures both players are visible during the intro cutscene
                var onlineManager = OnlineCoopManager.Instance;
                if (onlineManager != null)
                {
                    var lobbyManager = SteamLobbyManager.Instance;
                    int memberCount = lobbyManager.GetLobbyMemberCount();

                    if (typedHostActivationRequired)
                    {
                        if (startupOwner.IsSoloNativeTypedHostInstall(
                                startupReceipt))
                        {
                            // The solo host owns this world alone: its
                            // roster-bound own-character install already
                            // completed at spawn promotion, and there is no
                            // nonlocal peer to enable online co-op for. This
                            // must not be reinterpreted as a host enable
                            // request with a zero peer.
                            typedHostActivationCompleted = true;
                            hasActivated = true;
                            return;
                        }
                        ulong peerSteamId = 0UL;
                        if (memberCount < 2 ||
                            !startupOwner.TryBeginNativeTypedHostActivation(
                                startupReceipt, __result, onlineManager,
                                out typedHostActivationToken,
                                out peerSteamId))
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            return;
                        }

                        bool hostActivated;
                        try
                        {
                            hostActivated = onlineManager.EnableAsHostForNativeStartup(
                                new CSteamID(peerSteamId), __result,
                                typedHostActivationToken,
                                () => startupOwner.IsNativeTypedHostActivationCurrent(
                                    startupReceipt, __result, onlineManager),
                                () => startupOwner
                                    .TryEnterNativeTypedHostActivationInProgress(
                                        typedHostActivationToken));
                        }
                        catch
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            throw;
                        }

                        if (!hostActivated)
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            return;
                        }
                        bool hostActivationCompleted;
                        try
                        {
                            hostActivationCompleted =
                                startupOwner.TryCompleteNativeTypedHostActivation(
                                    typedHostActivationToken);
                        }
                        catch
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            throw;
                        }
                        if (!hostActivationCompleted)
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            return;
                        }
                        typedHostActivationCompleted = true;
                        hasActivated = true;
                        return;
                    }
                    
                    if (memberCount > 1)
                    {
                        if (receivedActivationRequired &&
                            !startupOwner.IsNativeReceivedClientActivationCurrent(
                                startupReceipt, __result, onlineManager))
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            return;
                        }

                        CSteamID myID = SteamUser.GetSteamID();
                        if (receivedActivationRequired &&
                            !startupOwner.IsNativeReceivedClientActivationCurrent(
                                startupReceipt, __result, onlineManager))
                        {
                            startupOwner.RetireNativeStartupReceipt(startupReceipt);
                            return;
                        }
                        bool isHost = lobbyManager.IsHost;
                        bool onlineActivated = false;
                        
                        if (isHost)
                        {
                            // Find the client
                            for (int i = 0; i < memberCount; i++)
                            {
                                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyManager.CurrentLobbyID, i);
                                if (memberID != myID)
                                {
                                    if (receivedActivationRequired &&
                                        !startupOwner.IsNativeReceivedClientActivationCurrent(
                                            startupReceipt, __result, onlineManager))
                                    {
                                        startupOwner.RetireNativeStartupReceipt(startupReceipt);
                                        return;
                                    }
                                    CoopMod.Logger.LogInfo($"[CoopActivation] Host enabling online coop with client {memberID}");
                                    if (onlineManager.EnableAsHost(memberID))
                                    {
                                        onlineActivated = true;
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            // Get the host's ID
                            CSteamID hostID = SteamMatchmaking.GetLobbyOwner(lobbyManager.CurrentLobbyID);
                            CoopMod.Logger.LogInfo($"[CoopActivation] Client enabling online coop with host {hostID}");
                            if (receivedActivationRequired &&
                                !startupOwner.TryBeginNativeReceivedClientActivation(
                                    startupReceipt, __result, onlineManager,
                                    hostID.m_SteamID, out receivedActivationToken))
                            {
                                startupOwner.RetireNativeStartupReceipt(startupReceipt);
                                return;
                            }

                            try
                            {
                                onlineActivated = onlineManager.EnableAsClient(hostID);
                            }
                            catch
                            {
                                if (receivedActivationToken != null)
                                    startupOwner.RetireNativeStartupReceipt(startupReceipt);
                                throw;
                            }

                            if (receivedActivationToken != null &&
                                (!onlineActivated ||
                                 !startupOwner.TryCompleteNativeReceivedClientActivation(
                                     receivedActivationToken)))
                            {
                                startupOwner.RetireNativeStartupReceipt(startupReceipt);
                                return;
                            }
                            if (receivedActivationToken != null)
                                receivedActivationCompleted = true;
                        }
                        
                        // Position sync is blocked until MainGame.game_started is true
                        // This keeps P2 next to P1 during the intro cutscene
                        if (onlineActivated)
                            hasActivated = true;
                    }
                }

                if (receivedActivationRequired && !receivedActivationCompleted)
                {
                    startupOwner.RetireNativeStartupReceipt(startupReceipt);
                    return;
                }

                if (typedHostActivationRequired &&
                    !typedHostActivationCompleted)
                {
                    startupOwner.RetireNativeStartupReceipt(startupReceipt);
                    return;
                }

                return;
            }

            if (typedHostActivationRequired)
            {
                // A typed host receipt is authorized only for its exact
                // authenticated lobby-host activation. If that lobby
                // disappears after receipt validation, never reinterpret the
                // same startup as an offline local-coop spawn.
                startupOwner.RetireNativeStartupReceipt(startupReceipt);
                return;
            }

            if (receivedActivationRequired)
            {
                startupOwner.RetireNativeStartupReceipt(startupReceipt);
                return;
            }

            // Check if local co-op is enabled in config
            if (!ModConfig.EnableLocalCoop.Value)
            {
                CoopMod.Logger.LogInfo("[CoopActivation] Local co-op disabled in config");
                return;
            }

            CoopMod.Logger.LogInfo("[CoopActivation] Player 1 spawned - enabling local co-op...");

            // Find or create the LocalCoopManager
            var manager = LocalCoopManager.Instance;
            if (manager == null)
            {
                // Create it on demand if it doesn't exist
                CoopMod.Logger.LogInfo("[CoopActivation] Creating LocalCoopManager on demand...");
                var localCoopObj = new UnityEngine.GameObject("LocalCoopManager");
                UnityEngine.Object.DontDestroyOnLoad(localCoopObj);
                manager = localCoopObj.AddComponent<LocalCoopManager>();
            }

            // Enable local co-op (spawns Player 2)
            manager.EnableLocalCoop();
            hasActivated = true;

            CoopMod.Logger.LogInfo("[CoopActivation] Local co-op activated!");
        }

        /// <summary>
        /// Reset activation flag when returning to main menu
        /// </summary>
        [HarmonyPatch(typeof(MainMenuGUI), "Open")]
        [HarmonyPostfix]
        public static void MainMenuOpen_Postfix()
        {
            hasActivated = false;
            CoopMod.Logger.LogInfo("[CoopActivation] Reset activation flag (returned to main menu)");
            
            // Also reset GameLoadSync
            if (GameLoadSync.Instance != null)
            {
                GameLoadSync.Instance.ResetSyncState();
            }
        }

    }
}
