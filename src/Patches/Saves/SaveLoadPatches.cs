using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches to fix save/load position issues
    /// </summary>
    [HarmonyPatch(typeof(WorldGameObject))]
    public partial class SaveLoadPatches
    {
        private static bool skipNextRespawnTeleport = false;
        private static bool immediateSceneClearForNextLoad = false;
        private static bool synchronousSceneClearInProgress = false;
        private static int neutralizedUnregisteredIdentities = 0;
        internal static bool IsImmediateSceneClearPending => immediateSceneClearForNextLoad;
        internal static bool IsSynchronousSceneClearInProgress => synchronousSceneClearInProgress;

        // An unregistered world-root row still carries the -1 sentinel. Native
        // WorldMap.OnDestroyWGO would allocate a fresh unique ID for it while
        // the scene is being destroyed, which advances the campaign ID iterator
        // and invalidates the admitted restore plan. The row is about to cease
        // to exist, so the clear pins it outside the admitted ID domain instead.
        internal static void NoteNeutralizedUnregisteredIdentity() =>
            neutralizedUnregisteredIdentities++;

        // Implemented in SaveLoadPatches.NeverActiveClear.cs, which the
        // source-linked harnesses do not compile (their WorldGameObject
        // stand-in has no OnDestroy); there the clear keeps its old behaviour.
        static partial void UnregisterNeverActiveWgos(
            SerializableGameMap map, WorldGameObject[] wgos);

        public static void MarkInGameLoadStarting()
        {
            immediateSceneClearForNextLoad = true;
            CoopMod.Logger.LogInfo("[SaveLoadPatch] Marked next scene restore for immediate in-game clear");
        }

        /// <summary>
        /// A lobby or main-menu load can replace a scene that is still alive
        /// after returning from a previous session. The native clear only
        /// destroys it at end of frame, which lets saved IDs overlap objects
        /// that are still registered, so the restore needs the same immediate
        /// clear an in-game load uses.
        /// </summary>
        internal static void MarkCurrentRestoreNeedsImmediateSceneClear()
        {
            immediateSceneClearForNextLoad = true;
            CoopMod.Logger.LogInfo(
                "[SaveLoadPatch] A live scene is still registered; clearing it immediately before restore");
        }

        internal static void CancelPendingImmediateSceneClear()
        {
            immediateSceneClearForNextLoad = false;
        }

        /// <summary>
        /// Intercept TeleportToGDPoint to prevent respawn teleport after loading a save
        /// </summary>
        [HarmonyPatch("TeleportToGDPoint")]
        [HarmonyPrefix]
        public static bool TeleportToGDPoint_Prefix(WorldGameObject __instance, string gd_point_tag, bool dont_move_camera_while_tp)
        {
            // Only intercept teleports to respawn points for the player
            if (__instance.is_player && gd_point_tag != null && gd_point_tag.StartsWith("gd_player_respawn"))
            {
                // Check if we should skip this teleport (after loading a save)
                if (skipNextRespawnTeleport)
                {
                    CoopMod.Logger.LogInfo($"[SaveLoadPatch] Blocked respawn teleport to '{gd_point_tag}' - using saved position instead");
                    skipNextRespawnTeleport = false;
                    return false; // Skip the teleport
                }
            }

            // Allow normal teleports
            return true;
        }

        /// <summary>
        /// After a save is loaded, set flag to skip the next respawn teleport
        /// </summary>
        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "OnLoadSlot")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        public static void OnLoadSlot_Prefix(SaveSlotData slot, bool __runOriginal)
        {
            // Harmony may still run lower-priority prefixes after the admission
            // prefix skipped the native method. A refused delayed load must not
            // arm scene restore or mark a hosted lobby as running.
            if (!__runOriginal)
                return;

            if (GraveyardKeeperCoop.Multiplayer.LegacyConversionProduction
                    .IsConversionOnlyLocalHostOnLoadSlot())
                return;

            // SaveSystemPatches blocks every in-session online load at High priority.
            // Harmony may still run lower-priority prefixes after another prefix has
            // skipped the original, so this guard must independently remain side-effect
            // free for both host and clients.
            if (SaveSystemPatches.HasActiveOnlineCampaign() ||
                !CampaignSaveManifestPatches.CanUseNativeSaveType())
                return;

            if (slot != null)
            {
                CoopMod.Logger.LogInfo($"[SaveLoadPatch] Loading save slot: {slot.real_time}");
                // Set flag to skip the respawn teleport that happens after loading
                skipNextRespawnTeleport = true;
                MarkHostedLobbyAsRunning();

            }
        }

        private static void MarkHostedLobbyAsRunning()
        {
            try
            {
                var lobby = Network.SteamLobbyManager.Instance;
                if (lobby != null && lobby.IsInLobby && lobby.IsHost)
                {
                    lobby.MarkGameRunning();
                }
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[SaveLoadPatch] Failed to mark lobby as running: {ex.Message}");
            }
        }

        /// <summary>
        /// The base game was not designed for loading over a scene that is still
        /// alive. Its ClearSceneMap uses Destroy(), then RestoreScene immediately
        /// instantiates the save contents in the same frame. In an already-running
        /// world, or a main-menu load that still holds the previous session's map,
        /// that leaves the old WGOs alive until frame end. Clear synchronously instead.
        /// </summary>
        [HarmonyPatch(typeof(SerializableGameMap), "ClearSceneMap")]
        [HarmonyPrefix]
        public static bool ClearSceneMap_Prefix(SerializableGameMap __instance)
        {
            if (!immediateSceneClearForNextLoad)
                return true;

            immediateSceneClearForNextLoad = false;

            CoopMod.Logger.LogInfo(
                "[SaveLoadPatch] Clearing the current scene immediately before restore");

            // The regular native-clear guard runs after other prefixes. This
            // replacement mutates earlier, so recheck after its logging callback.
            CampaignMapManifestPatches.RequireAdmittedRestore(__instance);
            SaveSlotsMenuGUI.PrepareScene();
            CampaignMapManifestPatches.RequireFirstClearMutation(__instance);

            if (MainGame.me?.world_root != null)
            {
                // Destroying an unregistered row must not allocate a campaign
                // unique ID; see SceneClearIdentityPatches. The flag covers the
                // whole synchronous destruction window, including child WGOs.
                neutralizedUnregisteredIdentities = 0;
                synchronousSceneClearInProgress = true;
                try
                {
                    WorldGameObject[] wgos = MainGame.me.world_root.GetComponentsInChildren<WorldGameObject>(true);
                    UnregisterNeverActiveWgos(__instance, wgos);
                    for (int i = 0; i < wgos.Length; i++)
                    {
                        WorldGameObject wgo = wgos[i];
                        if (wgo == null || wgo.GetComponent<PlayerComponent>() != null)
                            continue;

                        if (wgo.name.Contains("Player"))
                        {
                            CoopMod.Logger.LogError("Deleting player-like WGO during immediate clear: " + wgo.name);
                        }

                        CampaignMapManifestPatches.RequireCurrentRestore(__instance);
                        CampaignMapManifestPatches.RequireFirstClearMutation(__instance);
                        Object.DestroyImmediate(wgo.gameObject);
                        CampaignMapManifestPatches.MarkFirstClearMutationStarted(__instance);
                    }

                    SimplifiedWGO[] simplified = MainGame.me.world_root.GetComponentsInChildren<SimplifiedWGO>(true);
                    for (int i = 0; i < simplified.Length; i++)
                    {
                        if (simplified[i] != null)
                        {
                            CampaignMapManifestPatches.RequireCurrentRestore(__instance);
                            CampaignMapManifestPatches.RequireFirstClearMutation(__instance);
                            Object.DestroyImmediate(simplified[i].gameObject);
                            CampaignMapManifestPatches.MarkFirstClearMutationStarted(__instance);
                        }
                    }

                    CampaignMapManifestPatches.RequireCurrentRestore(__instance);
                    CampaignMapManifestPatches.RequireFirstClearMutation(__instance);
                    ChunkManager.ClearChunksList();
                    CampaignMapManifestPatches.MarkFirstClearMutationStarted(__instance);

                    ChunkedGameObject[] chunked = MainGame.me.world_root.GetComponentsInChildren<ChunkedGameObject>(true);
                    for (int i = 0; i < chunked.Length; i++)
                    {
                        if (chunked[i] != null)
                        {
                            CampaignMapManifestPatches.RequireCurrentRestore(__instance);
                            CampaignMapManifestPatches.RequireFirstClearMutation(__instance);
                            chunked[i].ResetAtTheBeginning();
                            CampaignMapManifestPatches.MarkFirstClearMutationStarted(__instance);
                        }
                    }
                }
                finally
                {
                    synchronousSceneClearInProgress = false;
                    if (neutralizedUnregisteredIdentities > 0)
                    {
                        CoopMod.Logger.LogInfo(
                            "[SaveLoadPatch] Immediate clear kept the campaign ID iterator stable by neutralizing " +
                            neutralizedUnregisteredIdentities + " unregistered WGO identity row(s)");
                    }
                    neutralizedUnregisteredIdentities = 0;
                }
            }

            CampaignMapManifestPatches.MarkSynchronousSceneClearComplete(__instance);
            CampaignMapManifestPatches.RequireAdmittedRestore(__instance);

            return false;
        }
    }
}
