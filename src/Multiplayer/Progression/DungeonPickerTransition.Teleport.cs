using System;
using DarkTonic.MasterAudio;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class DungeonPickerTransition
    {
        private sealed partial class Entry
        {
            // Source-equivalent native engine used by the picker and the bound
            // custom/ordinary-script/next-floor callers, not a global MainGame interception.
            private void Teleport()
            {
                RequireCurrent();
                DungeonPreset preset = Resources.Load<DungeonPreset>(
                    "Dungeon/DungeonPresets/" + Level.ToString());
                RequireCurrent();
                if (preset == null)
                {
                    Debug.LogError("Dungeon preset, level = " + Level.ToString() + " not found.");
                    RequireCurrent();
                    Player.Say("No more levels in alpha.", null, null,
                        SpeechBubbleGUI.SpeechBubbleType.InfoBox, SmartSpeechEngine.VoiceID.None, false, null);
                    RequireCurrent();
                    Complete(); // Native Flow paths still advance after the missing-preset message.
                    return;
                }

                Stats.DesignEvent("Dungeon:" + preset.dungeon_level.ToString() + ":Load");
                RequireCurrent();
                if (InitiallyLoaded)
                {
                    // Retain native scaled timing, first-frame suppression and
                    // the timer's own RNG consumption. Its callback is one-shot.
                    GJTimer.AddTimer(0.01f, Once(() =>
                    {
                        RequireCurrent();
                        if (!DungeonOccupancyLedger.Shared.MayUnloadFloor(floorLevel, admittedSteamId)) throw new ExpiredTransition();
                        DungeonEntryRelay.NoteLeft(floorLevel, admittedSteamId, DungeonEntryLeaveReason.Exit);
                        bool saved = Floor.TrySaveDungeon();
                        RequireCurrent();
                        if (saved)
                        {
                            Debug.Log("Successfully saved dungeon.");
                            RequireCurrent();
                        }
                        // Vanilla continues even when saving returns false.
                        Floor.DestroyTiles();
                        // Pin our expected native post-state before another
                        // callback-capable authority read. DrawAndPlace then
                        // checks the rebound floor as well as fresh authority.
                        RequireWorld();
                        if (Floor.dungeon_is_loaded_now || Floor.cur_dungeon_preset != null ||
                            Floor.cur_saved_dungeon != null) throw new ExpiredTransition();
                        RebindFloor();
                        DrawAndPlace(preset);
                    }));
                    RequireCurrent();
                    return;
                }

                if (scripted == null) // Custom Flow calls the native is_without_sound=true variant.
                {
                    MasterAudio.PlaySound("dungeon_enter", 1f, null, 0f, null, null, false, false);
                    RequireCurrent();
                    MasterAudio.TriggerPlaylistClip("ambient", "dungeon_loop");
                    RequireCurrent();
                    SmartAudioEngine music = SmartAudioEngine.me;
                    RequireCurrent();
                    music.PlayOvrMusic("dungeon");
                    RequireCurrent();
                }
                EnvironmentEngine environment = EnvironmentEngine.me;
                RequireCurrent();
                environment.SetEngineGlobalState(EnvironmentEngine.State.Inside);
                RequireCurrent();
                if (preset.environment_preset != null)
                {
                    environment = EnvironmentEngine.me;
                    RequireCurrent();
                    environment.ApplyEnvironmentPreset(preset.environment_preset);
                    RequireCurrent();
                }
                DrawAndPlace(preset);
            }

            private void DrawAndPlace(DungeonPreset preset)
            {
                RequireCurrent();
                if (preset == null) throw new ExpiredTransition();
                // DrawTexture performs its own native DestroyTiles, generation,
                // delayed GDPoint import and dirty hints through existing patches.
                Floor.DrawTexture(preset);
                RequireWorld();
                if (!Floor.dungeon_is_loaded_now || !ReferenceEquals(Floor.cur_dungeon_preset, preset) ||
                    Floor.cur_saved_dungeon == null || Floor.cur_dungeon == null ||
                    Floor.enter_to_dunge == null) throw new ExpiredTransition();
                RebindFloor();
                RequireCurrent();

                Transform playerTransform = Player.transform;
                RequireCurrent();
                Transform entrance = Floor.enter_to_dunge.transform;
                RequireCurrent();
                Vector3 destination = entrance.position;
                RequireCurrent();
                playerTransform.position = destination;
                RequireCurrent();
                Vector3 placedPosition = playerTransform.position;
                RequireCurrent();
                CameraTools.MoveToPos(placedPosition);
                RequireCurrent();
                DungeonEntryRelay.NoteEntered(floorLevel, admittedSteamId);
                // For a loaded floor, do not start UnFade/control restoration
                // before the delayed save/destroy/draw/placement has completed.
                Complete();
            }
        }
    }
}
