using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Utils;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches PlayerComponent to sync player state across network
    /// </summary>
    [HarmonyPatch(typeof(PlayerComponent))]
    public partial class PlayerPatches
    {
        private static bool hasShownSessionMessage = false;

        // Note: FixedUpdate patch removed - PlayerComponent doesn't have a FixedUpdate method
        // Position synchronization will be handled differently

        /// <summary>
        /// Log when player spawns and add session start message
        /// </summary>
        [HarmonyPatch("SpawnPlayer")]
        [HarmonyPostfix]
        public static void SpawnPlayer_Postfix(bool is_local_player, PlayerComponent __result)
        {
            if (__result != null)
            {
                CoopMod.Logger.LogInfo($"Player spawned: is_local={is_local_player}, position={__result.transform.position}");

                // Only process for local player
                if (is_local_player && !hasShownSessionMessage)
                {
                    hasShownSessionMessage = true;

                    // Detect multiplayer BEFORE clearing messages
                    bool isInLobby = SteamLobbyManager.Instance?.IsInLobby ?? false;
                    bool isOnlineCoopRunning = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
                    bool isMultiplayerSession = LobbyGUI.IsMultiplayerSessionActive; // Check if started from multiplayer menu
                    bool isMultiplayer = isInLobby || isOnlineCoopRunning || isMultiplayerSession;

                    CoopMod.Logger.LogInfo($"[PlayerPatch] Session start - isInLobby: {isInLobby}, isOnlineCoopRunning: {isOnlineCoopRunning}, isMultiplayerSession: {isMultiplayerSession}, isMultiplayer: {isMultiplayer}");

                    // Only clear and add session message if NOT in multiplayer
                    // (multiplayer messages are handled by LobbyGUI when it opens)
                    if (!isMultiplayer)
                    {
                        // Clear any previous session messages
                        ChatManager.ClearMessages();
                        CoopMod.Logger.LogInfo("[PlayerPatch] Cleared previous session messages");

                        // Singleplayer - show simple message
                        ChatManager.AddMessage("[System] Singleplayer Session Started");
                        CoopMod.Logger.LogInfo("[PlayerPatch] Added singleplayer session message");
                    }
                    else
                    {
                        CoopMod.Logger.LogInfo("[PlayerPatch] Multiplayer session detected - messages already set by LobbyGUI");
                    }

                }
            }
        }

        /// <summary>
        /// Reset the flag when returning to main menu
        /// </summary>
        public static void ResetSessionFlag()
        {
            hasShownSessionMessage = false;
            CoopMod.Logger.LogInfo("[PlayerPatch] Session flag reset");
        }
    }

    /// <summary>
    /// Vanilla's overhead-item setter also evaluates local campaign quest keys and
    /// may auto-use an item against MainGame.me.player. Online remote/session
    /// actors are visual projections, so their setter calls are routed through the
    /// manager's reduced side-effect-free projection path.
    /// </summary>
    [HarmonyPatch(typeof(BaseCharacterComponent), "SetOverheadItem")]
    public static class OnlineSessionActorOverheadPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(BaseCharacterComponent __instance, Item item)
        {
            OnlineCoopManager manager = OnlineCoopManager.Instance;
            return manager == null ||
                   !manager.TryHandleSessionActorOverheadSetter(
                       __instance,
                       item);
        }
    }

    /// <summary>
    /// Vanilla's zero-tool path reads its logical overhead Item and calls the
    /// side-effectful setter. Online session actors keep that logical field empty,
    /// so the manager restores only its separately held visual projection.
    /// </summary>
    [HarmonyPatch(typeof(BaseCharacterComponent), "SetToolGraphics")]
    public static class OnlineSessionActorToolGraphicsPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(
            BaseCharacterComponent __instance,
            int tool_n)
        {
            OnlineCoopManager manager = OnlineCoopManager.Instance;
            return manager == null ||
                   !manager.TryHandleSessionActorToolGraphics(
                       __instance,
                       tool_n);
        }
    }
}
