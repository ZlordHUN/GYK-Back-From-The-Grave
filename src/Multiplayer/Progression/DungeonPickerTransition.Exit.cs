using System;
using System.Threading;
using DarkTonic.MasterAudio;
using FlowCanvas;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class DungeonPickerTransition
    {
        internal static bool RunExit(DungeonExitSource.Registration registration, Flow flow)
        {
            if (dispatchDepth != 0) return false;
            if (active == null && OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
            int thread = Thread.CurrentThread.ManagedThreadId;
            int expected = Interlocked.CompareExchange(ref threadId, thread, 0);
            if (expected != 0 && expected != thread) return false;
            dispatchDepth++;
            try
            {
                if (active != null)
                {
                    if (active.RetainsAdmission()) return false;
                    active = null;
                }
                if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return true;
                if (SyncBehaviour.GlobalRemoteApplyActive || PlayingTransition?.FieldType != typeof(bool) ||
                    registration == null || !registration.TryCapture(flow, out var source)) return false;
                var entry = new Entry(0, null, null, source);
                if (!entry.TryAdmit()) return false;
                active = entry;
                entry.RunStep(entry.StartExit);
                return false;
            }
            finally { dispatchDepth--; }
        }

        private sealed partial class Entry
        {
            private WorldGameObject exitDestination;
            private Transform exitDestinationTransform, exitDestinationParent;
            private object exitDestinationData, exitQuests;
            private ChunkedGameObject exitChunk;
            private SmartAudioEngine exitMusic;
            private EnvironmentEngine exitEnvironment;
            private Vector2 exitPosition;
            private bool exitDestinationBound, exitPresentationBound, exitPresentation, exitHandoff, exitSucceeded;
            private bool exitUpdateOwned;
            internal bool dontUpdatePermit, dontUpdateLost;

            private void CaptureExitServices()
            {
                exitQuests = save?.quests;
                exitMusic = SmartAudioEngine.me;
                exitEnvironment = EnvironmentEngine.me;
                exitChunk = Player == null ? null : Player.GetComponent<ChunkedGameObject>();
            }

            private void RequireExitWorld()
            {
                if (dontUpdateLost || !Player.is_player || exitQuests == null ||
                    !ReferenceEquals(save.quests, exitQuests) ||
                    (!exitHandoff && (!exit.IsCurrent() || !ReferenceEquals(exit.OwnerFloor, Floor))))
                    throw new ExpiredTransition();
                if (exitPresentationBound && (!ReferenceEquals(GUIElements.me, gui) ||
                    (!ReferenceEquals(gui, null) && gui == null) ||
                    !ReferenceEquals(CameraTools.pro_cam, camera) || !ReferenceEquals(CameraTools.transitions_fx, fadeFx) ||
                    !ReferenceEquals(SmartAudioEngine.me, exitMusic) || !ReferenceEquals(EnvironmentEngine.me, exitEnvironment)))
                    throw new ExpiredTransition();
                if (exitPresentation && (camera == null || fadeFx == null || exitMusic == null || exitEnvironment == null))
                    throw new ExpiredTransition();
                if (exitDestinationBound && !exitHandoff)
                {
                    if (exitDestination == null || exitDestinationTransform == null || exitDestinationParent == null ||
                        !ReferenceEquals(exitDestination.transform, exitDestinationTransform) ||
                        !ReferenceEquals(exitDestinationTransform.parent, exitDestinationParent) ||
                        exitDestinationData == null || !ReferenceEquals(exitDestination.data, exitDestinationData) ||
                        exitDestination.GetComponentInParent<TextureDrawer>() != null ||
                        exitChunk == null || !ReferenceEquals(Player.GetComponent<ChunkedGameObject>(), exitChunk))
                        throw new ExpiredTransition();
                }
            }

            internal void StartExit()
            {
                // Occupancy and host approval remain separate work. Only a
                // live explicitly owned local floor may use this adapter.
                if (!InitiallyLoaded) throw new ExpiredTransition();
                // Pin even intentionally absent presentation services before
                // input/log callbacks; a refusal cannot borrow their replacements.
                exitPresentationBound = true;
                RequireCurrent();
                exitDestination = exit.ReadDestination();
                RequireCurrent();
                if (exitDestination == null)
                {
                    Debug.LogError("Destination WGO is null!!!");
                    RequireCurrent();
                    FinishExit(false); // An intact online caller may retry.
                    return;
                }
                exitDestinationTransform = exitDestination.transform;
                exitDestinationParent = exitDestinationTransform == null ? null : exitDestinationTransform.parent;
                exitDestinationData = exitDestination.data;
                exitDestinationBound = true;
                RequireCurrent();
                // Preserve the actual native grid getter (including its cache),
                // not an independently calculated transform coordinate.
                exitPosition = exitDestination.grid_pos;
                RequireCurrent();
                if (!Finite(exitPosition.x) || !Finite(exitPosition.y) ||
                    !Finite(exitPosition.x * 96f) || !Finite(exitPosition.y * 96f))
                {
                    RefuseExitPresentation();
                    return;
                }
                if (gui == null || camera == null || fadeFx == null || Player.dont_update ||
                    exitMusic == null || exitEnvironment == null || (bool)PlayingTransition.GetValue(null))
                {
                    RefuseExitPresentation();
                    return;
                }
                exitPresentation = true;
                RequireCurrent();
                hidden = true;
                GUIElements.ChangeBubblesVisibility(false);
                RequireCurrent();
                GJTimer.AddTimer(0.01f, Once(BeginExitTeleport));
                RequireCurrent();
            }

            private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

            private void BeginExitTeleport()
            {
                RequireCurrent();
                if (Player.dont_update || (bool)PlayingTransition.GetValue(null))
                {
                    RefuseExitPresentation();
                    return;
                }
                save.quests.CheckKeyQuests("teleport");
                RequireCurrent();
                exitUpdateOwned = true;
                SetDontUpdate(true);
                RequireCurrent();
                if (!Player.dont_update) throw new ExpiredTransition();
                GUIElements.ChangeBubblesVisibility(false);
                RequireCurrent();
                BeginFade(); // Native TeleportWithFade uses the default duration.
            }

            private void SetDontUpdate(bool value)
            {
                dontUpdatePermit = true;
                try { Player.dont_update = value; }
                finally { dontUpdatePermit = false; }
            }

            private void ExitTeleport()
            {
                RequireCurrent();
                // Occupancy gate: refuse before moving the keeper if another
                // occupant still needs this floor. The native save/unload is
                // not reached in that case.
                if (!DungeonOccupancyLedger.Shared.MayUnloadFloor(floorLevel, admittedSteamId)) throw new ExpiredTransition();
                playerTransform.position = exitPosition * 96f;
                RequireCurrent();
                exitChunk.RecalculateChunk();
                RequireCurrent();
                CameraTools.MoveToPos(playerTransform.position);
                RequireCurrent();
                DungeonEntryRelay.NoteLeft(floorLevel, admittedSteamId, DungeonEntryLeaveReason.Exit);
                bool saved = Floor.TrySaveDungeon();
                RequireCurrent();
                if (saved)
                {
                    Debug.Log("Successfully saved dungeon.");
                    RequireCurrent();
                }
                // Keep the native save/destroy hooks and their dirty snapshots.
                Floor.DestroyTiles();
                RequireWorld();
                if (Floor.dungeon_is_loaded_now || Floor.cur_dungeon_preset != null ||
                    Floor.cur_saved_dungeon != null) throw new ExpiredTransition();
                RebindFloor();
                RequireCurrent();
                ApplyExitEnvironment();
                FinishExit(true);
            }

            private void RequireExitServices()
            {
                RequireCurrent();
                if (exitMusic == null || exitEnvironment == null ||
                    !ReferenceEquals(SmartAudioEngine.me, exitMusic) ||
                    !ReferenceEquals(EnvironmentEngine.me, exitEnvironment)) throw new ExpiredTransition();
            }

            // Native MainGame.OnExitDungeon, with checks between its callback-
            // capable audio/resource/environment effects instead of late globals.
            private void ApplyExitEnvironment()
            {
                RequireExitServices();
                MasterAudio.PlaySound("door", 1f, null, 0f, null, null, false, false);
                RequireExitServices();
                MasterAudio.StopPlaylist("ambient");
                RequireExitServices();
                exitMusic.StopOvrMusic("dungeon", true);
                RequireExitServices();
                exitEnvironment.SetEngineGlobalState(EnvironmentEngine.State.Inside);
                RequireExitServices();
                Debug.Log("ApplyCurrentEnvironmentPreset, id = mortuary");
                RequireExitServices();
                EnvironmentPreset environmentPreset = EnvironmentPreset.Load("mortuary");
                RequireExitServices();
                exitEnvironment.ApplyEnvironmentPreset(environmentPreset);
                RequireExitServices();
            }

            private void RefuseExitPresentation()
            {
                Debug.LogWarning("Dungeon exit is unavailable; staying on the current floor. Please retry.");
                RequireCurrent();
                FinishExit(false);
            }

            private void FinishExit(bool succeeded)
            {
                RequireCurrent();
                // Both native door scripts end their graph at Out, and the
                // old floor destroys the door at frame end. Do not wait for
                // UnFade before handing back their existing control ownership.
                exitHandoff = true;
                exitSucceeded = succeeded;
                exit.Continue();
                Cancel();
            }

            private bool ExitCompletionCurrent() => IdentityCurrent() &&
                // Once this floor releases its save alias, DungeonSync may
                // legitimately publish a waiting canonical registry during
                // UnFade. The exit receipt reads no rows from that registry.
                ReferenceEquals(save.quests, exitQuests) &&
                Floor != null && ReferenceEquals(Game.dungeon_root, Floor) &&
                floorTransform != null && ReferenceEquals(Floor.transform, floorTransform) &&
                DungeonFloorCallbacks.IsFloorLifetimeCurrent(Floor, floorToken) &&
                Floor.dungeon_is_loaded_now == loaded && ReferenceEquals(Floor.cur_dungeon_preset, preset) &&
                ReferenceEquals(Floor.cur_saved_dungeon, savedFloor) && ReferenceEquals(Floor.cur_dungeon, dungeon);

            private void RestoreExit()
            {
                // Releasing our own update lease is independent of camera or
                // graph lifetime. Never release another writer's same-value lock.
                if (exitUpdateOwned && !dontUpdateLost)
                {
                    exitUpdateOwned = false;
                    SetDontUpdate(false);
                    if (!IdentityCurrent() || dontUpdateLost || Player.dont_update) return;
                }
                if (hidden && !controlLost && !cameraLost && !dontUpdateLost && IdentityCurrent() &&
                    gui != null && ReferenceEquals(GUIElements.me, gui) &&
                    ReferenceEquals(CameraTools.pro_cam, camera) && ReferenceEquals(CameraTools.transitions_fx, fadeFx))
                    GUIElements.ChangeBubblesVisibility(Character.control_enabled && BaseGUI.all_guis_closed);
                // A receipt for this completed exit, not whichever floor is
                // current when a delayed native UnFade eventually fires.
                if (exitSucceeded && !dontUpdateLost && ExitCompletionCurrent())
                {
                    exitSucceeded = false;
                    save.quests.CheckKeyQuests("dungeon_exit");
                }
            }
        }
    }
}
