using System;
using System.Threading;
using DarkTonic.MasterAudio;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class PlayerDeathTransition
    {
        private sealed partial class Entry
        {
            private EnvironmentEngine.State respawnEnvironmentState;
            private string dialogText;
            private bool destinationPositioned, positionCacheRefreshed, respawnEnvironmentApplied;

            internal void Start()
            {
                Effect(() => Debug.Log("OnPlayerDied"));
                respawnEnvironmentState = environment.data.state;
                RequireCurrent();
                GDPoint point = WorldMap.GetGDPointByGDTag("gd_player_respawn", true, true);
                RequireCurrent();
                if (point == null)
                {
                    Effect(() => Debug.LogError("Can't find GD point: gd_player_respawn"));
                    target = player.gameObject;
                }
                else { target = point.gameObject; respawnEnvironmentState = EnvironmentEngine.State.Inside; }
                targetTransform = target == null ? null : target.transform;
                targetParent = targetTransform == null ? null : targetTransform.parent;
                targetBound = true;
                RequireCurrent();
                // One immutable destination for placement and subsequent camera
                // restoration; moving a point during the dialog cannot split them.
                destination = targetTransform.position;
                RequireCurrent();
                if (!Finite(destination.x) || !Finite(destination.y) || !Finite(destination.z)) throw new Expired();
                deathStarted = expectedDead = true;
                player.is_dead = true;
                Effect(() => gui.overhead.Deactivate<OverheadGUI>());
                Effect(() => CameraTools.RemoveFromCameraTargets(playerTransform, 0f));
                SetPlayerEnabled(false);
                Effect(() => EffectBubblesManager.RemoveAllBubbles(true));
                Effect(() => character.SetAnimationState(CharAnimState.Idle, ItemDefinition.ItemType.None));
                Effect(() => character.LookAt(Direction.Down));
                // Record this actor's leave once before waiting. In particular, two deaths on one floor can each
                // leave before either one resumes; the dying actor is never left in its own emptiness test.
                if (loaded && !deathLeaveAttempted)
                {
                    deathLeaveAttempted = true;
                    DungeonEntryRelay.NoteLeft(deathFloorLevel, admittedSteamId, DungeonEntryLeaveReason.Death);
                    RequireCurrent();
                }
                if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                ContinueAfterDeathLeave();
            }

            private void ContinueAfterDeathLeave()
            {
                RequireCurrent();
                if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                if (!destinationPositioned)
                {
                    if (!RunFloorEffect(() => playerTransform.position = destination, FloorWaitContinuation.ContinueStart)) return;
                    destinationPositioned = true;
                }
                if (!positionCacheRefreshed)
                {
                    if (!RunFloorEffect(player.RefreshPositionCache, FloorWaitContinuation.ContinueStart)) return;
                    positionCacheRefreshed = true;
                }
                if (!respawnEnvironmentApplied)
                {
                    if (!RunFloorEffect(() => environment.SetEngineGlobalState(respawnEnvironmentState),
                        FloorWaitContinuation.ContinueStart)) return;
                    respawnEnvironmentApplied = true;
                }
                if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                if (!ApplyPenaltyAndBuildMessage()) return;
                if (loaded && !releasedFloor)
                {
                    if (music == null) throw new Expired();
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                    if (!floorSaveAttempted)
                    {
                        // The host ledger or current-host mirror is checked again immediately before the save.
                        RequireCurrent();
                        if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                        floorSaveAttempted = true;
                        floorSaveSucceeded = floor.TrySaveDungeon();
                        RequireCurrent();
                    }
                    if (floorSaveSucceeded && !floorSaveLogged)
                    {
                        floorSaveLogged = true;
                        Effect(() => Debug.Log("Successfully saved dungeon."));
                    }
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                    floor.DestroyTiles();
                    if (!ReferenceEquals(active, this) || !IdentityCurrent() || floor.dungeon_is_loaded_now ||
                        floor.cur_dungeon_preset != null || floor.cur_saved_dungeon != null) throw new Expired();
                    RebindFloor();
                    releasedFloor = true;
                    RequireCurrent();
                    Effect(() => MasterAudio.StopPlaylist("ambient"));
                    Effect(() => music.StopOvrMusic("dungeon", true));
                    Effect(() => environment.SetEngineGlobalState(EnvironmentEngine.State.Inside));
                }
                if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return;
                ShowDialog(dialogText);
                // From here a lost owner is eligible for the existing bounded recovery. That recovery still passes the
                // same floor-empty proof before it resumes any post-fade respawn effect.
                startDone = true;
            }

            private bool ApplyPenaltyAndBuildMessage()
            {
                if (penaltyApplied) return true;
                if (!deathTextRead)
                {
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return false;
                    string text = GJL.L("player_died");
                    RequireCurrent();
                    dialogText = text;
                    deathTextRead = true;
                    if (!DeathFloorIsEmpty())
                    {
                        RetainForFloor(FloorWaitContinuation.ContinueStart);
                        return false;
                    }
                }

                string[] keys = { "_r", "_g", "_b" };
                for (int index = 0; index < keys.Length; index++)
                {
                    if (penaltyAmountRead[index]) continue;
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return false;
                    float value = player.GetParam(keys[index], 0f);
                    RequireCurrent();
                    if (!Finite(value)) throw new Expired();
                    penaltyAmounts[index] = Mathf.RoundToInt(value * 0.1f);
                    penaltyAmountRead[index] = true;
                    if (!DeathFloorIsEmpty())
                    {
                        RetainForFloor(FloorWaitContinuation.ContinueStart);
                        return false;
                    }
                }

                if (!deathCounterRead)
                {
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return false;
                    deathCounter = player.GetParamInt("deaths_count");
                    RequireCurrent();
                    deathCounterRead = true;
                    if (!DeathFloorIsEmpty())
                    {
                        RetainForFloor(FloorWaitContinuation.ContinueStart);
                        return false;
                    }
                }

                if (!receiptSubmitted)
                {
                    if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return false;
                    // Mark immediately before the callback-capable send. A reentrant wait after Submit must not
                    // produce a second receipt when this same death resumes.
                    receiptSubmitted = true;
                    PlayerDeathReceiptNative.Submit(admittedSteamId, deathCounter + 1,
                        penaltyAmounts[0], penaltyAmounts[1], penaltyAmounts[2], save.max_hp, host);
                    RequireCurrent();
                    if (!DeathFloorIsEmpty())
                    {
                        RetainForFloor(FloorWaitContinuation.ContinueStart);
                        return false;
                    }
                }

                for (int index = 0; index < keys.Length; index++)
                {
                    int amount = penaltyAmounts[index];
                    if (amount == 0 || penaltyDebited[index]) continue;
                    int debitIndex = index;
                    if (!RunPenaltyEffect(() =>
                    {
                        penaltyDebited[debitIndex] = true;
                        player.SubParam(keys[debitIndex], (float)amount);
                    })) return false;
                }

                if (penaltyLosses == null)
                {
                    string losses = "";
                    for (int index = 0; index < keys.Length; index++)
                    {
                        int amount = penaltyAmounts[index];
                        if (amount == 0) continue;
                        if (losses.Length > 0) losses += " ";
                        losses += "(" + keys[index] + ")" + amount.ToString();
                    }
                    penaltyLosses = losses;
                }
                if (penaltyLosses.Length > 0)
                {
                    if (!lossTextRead)
                    {
                        if (!WaitForFloor(FloorWaitContinuation.ContinueStart)) return false;
                        localizedLosses = GJL.L("you_lost");
                        RequireCurrent();
                        lossTextRead = true;
                        if (!DeathFloorIsEmpty())
                        {
                            RetainForFloor(FloorWaitContinuation.ContinueStart);
                            return false;
                        }
                    }
                    if (!penaltyMessageBuilt)
                    {
                        dialogText += "\n" + localizedLosses + " " + penaltyLosses.Replace("_", "");
                        penaltyMessageBuilt = true;
                    }
                }
                penaltyApplied = true;
                return true;
            }

            private bool RunPenaltyEffect(Action action)
            {
                RequireCurrent();
                if (!DeathFloorIsEmpty())
                {
                    RetainForFloor(FloorWaitContinuation.ContinueStart);
                    return false;
                }
                action();
                RequireCurrent();
                if (!DeathFloorIsEmpty())
                {
                    RetainForFloor(FloorWaitContinuation.ContinueStart);
                    return false;
                }
                return true;
            }

            private bool SetPlayerEnabled(bool enabled)
            {
                RequireCurrent();
                if (enabled && !DeathFloorIsEmpty())
                {
                    RetainForFloor(FloorWaitContinuation.FinishRespawn);
                    return false;
                }
                controlAcquired = true; expectedControl = enabled;
                controlPermit = playerEnableActive = playerEnablePermit = true;
                Entry previousOwner = playerEnableOwner;
                playerEnableOwner = this;
                try { GS.SetPlayerEnable(enabled, true); }
                finally
                {
                    playerEnableOwner = previousOwner;
                    controlPermit = playerEnableActive = playerEnablePermit = false;
                }
                RequireCurrent();
                return true;
            }

            private void BeginFade()
            {
                phase = Phase.Fade;
                PlayFade(true, Phase.Fade, AfterFade, 1.5f);
            }

            private void AfterFade()
            {
                // Fail closed at the start of the continuation: the death effects below
                // must not run for a replaced context. Effect() repeats this check per action.
                RequireCurrent();
                if (!WaitForFloor(FloorWaitContinuation.Respawn)) return;
                phase = Phase.Delay;
                // A finished interrupted death heals only a character still at or below zero.
                if (!healthRestored && (!resumed || !(player.hp > 0f)))
                {
                    if (!RunFloorEffect(() => player.hp = (float)save.max_hp, FloorWaitContinuation.Respawn)) return;
                    healthRestored = true;
                }
                else healthRestored = true;
                // Each step below marks itself inside its effect: after Effect's own check (which may read the session and
                // run callbacks) and right before the native call. A step whose check loses the owner is therefore not
                // marked, and the finish of an interrupted death (FinishInterrupted) runs it; one that ran is never rerun.
                if (!deathCounted)
                    RunFloorEffect(() =>
                    {
                        deathCounted = true;
                        player.AddToParams("deaths_count", 1f);
                    }, FloorWaitContinuation.Respawn);
                if (waitingForFloor) return;
                if (!deadKeyFired)
                    if (!RunFloorEffect(() =>
                    {
                        deadKeyFired = true;
                        save.quests.CheckKeyQuests("player_dead");
                    }, FloorWaitContinuation.Respawn)) return;
                int deaths = player.GetParamInt("deaths_count");
                RequireCurrent();
                if (!deadKeyNumberedFired)
                    if (!RunFloorEffect(() =>
                    {
                        deadKeyNumberedFired = true;
                        save.quests.CheckKeyQuests("player_dead_" + deaths.ToString());
                    }, FloorWaitContinuation.Respawn)) return;
                if (!cameraMoved)
                    if (!RunFloorEffect(() =>
                    {
                        cameraMoved = true;
                        CameraTools.MoveToPos(destination);
                    }, FloorWaitContinuation.Respawn)) return;
                if (!cameraFollowing)
                    if (!RunFloorEffect(() =>
                    {
                        cameraFollowing = true;
                        CameraTools.AddToCameraTargets(playerTransform, true, 0.7f);
                    }, FloorWaitContinuation.Respawn)) return;
                // The finish of an interrupted death continues straight into Finish; there is no half-second wait.
                if (resumed) return;
                bool called = false;
                GJTimer.AddTimer(0.5f, () =>
                {
                    if (called) return;
                    called = true;
                    RunStep(() =>
                    {
                        if (phase != Phase.Delay) throw new Expired();
                        phase = Phase.UnFade;
                        PlayFade(false, Phase.UnFade, Finish, 0.8f);
                    });
                });
                // An inline timer/fade boundary may have completed this entry.
                if (!finished) RequireCurrent();
            }

            private void PlayFade(bool fade, Phase expected, System.Action continuation, float duration)
            {
                RequireCurrent();
                bool called = false;
                GJCommons.VoidDelegate callback = () =>
                {
                    if (called) return;
                    called = true;
                    // The screen is black once a fade this death started completes, even if its owner is gone by then.
                    if (fade && fadeBegun) fadeDone = true;
                    RunStep(() =>
                    {
                        if (phase != expected) throw new Expired();
                        continuation();
                    });
                };
                if (fadeFx == null)
                {
                    // Native drops completion when FX is absent. Keep an intact
                    // actor's death playable without inventing a fade owner.
                    Effect(() => Debug.LogWarning("[PlayerDeath] Transition FX unavailable; continuing respawn without a fade."));
                    callback();
                    return;
                }
                bool wasPlaying = (bool)PlayingTransition.GetValue(null);
                if (!fade) unfadeBegun = true;
                fadePermit = true;
                try
                {
                    // Preserve native busy-fade synchronous completion and the
                    // nullable duration API. Its effects remain engine-owned.
                    if (fade) CameraTools.Fade(callback, duration, null);
                    else CameraTools.UnFade(callback, duration, null);
                }
                finally { fadePermit = false; }
                // A genuinely new transition: the one the fade-done mark above refers to.
                if (fade && !wasPlaying && (bool)PlayingTransition.GetValue(null)) fadeBegun = true;
                if (!finished) RequireCurrent();
                // A skipped native call must not hold the death/watchdog lease
                // forever. A genuine newly started transition retains its wait;
                // busy/no-start refusals continue only in this same live context.
                if (!called && (wasPlaying || !(bool)PlayingTransition.GetValue(null))) callback();
            }

            private void Finish()
            {
                RequireCurrent();
                if (!DeathFloorIsEmpty())
                {
                    RetainForFloor(FloorWaitContinuation.FinishRespawn);
                    return;
                }
                if (!deathCleared)
                {
                    expectedDead = false;
                    player.is_dead = false;
                    deathCleared = true;
                }
                RequireCurrent();
                if (!controlRestored)
                {
                    if (!SetPlayerEnabled(true)) return;
                    // Marked after the native enable returned: a call cut short is run again whole by the finish.
                    controlRestored = true;
                }
                if (!respawnKeyFired)
                    Effect(() =>
                    {
                        respawnKeyFired = true;
                        save.quests.CheckKeyQuests("player_respawn");
                    });
                int deaths = player.GetParamInt("deaths_count");
                RequireCurrent();
                if (!respawnKeyNumberedFired)
                    Effect(() =>
                    {
                        respawnKeyNumberedFired = true;
                        save.quests.CheckKeyQuests("player_respawn_" + deaths.ToString());
                    });
                completed = true;
                Retire();
            }

            // The watchdog's finish of an interrupted death: the missing steps of the native sequence, in its order, once.
            // The penalty and the death receipt belong to Start and are never repeated here.
            internal void TryFinishInterrupted(float now)
            {
                if (now < interruptedAt || now - interruptedAt < InterruptedBoundSeconds) return;
                // The wrong thread or an in-flight remote application only delays; everything else decides below.
                if (thread != Thread.CurrentThread.ManagedThreadId || SyncBehaviour.GlobalRemoteApplyActive) return;
                // One attempt: whatever happens next, this death is not offered to the watchdog again.
                interrupted = null;
                resumeAttempted = true;
                if (!ResumeCurrent())
                {
                    Debug.LogWarning("[PlayerDeath] An interrupted death is left alone: its world, session or actor changed.");
                    return;
                }
                // A watchdog recovery may not resume a retained respawn on an occupied or unproven floor.
                if (!DeathFloorIsEmpty())
                {
                    interrupted = this;
                    resumeAttempted = false;
                    return;
                }
                // From here the ordinary guards apply again: RunStep proves the context once more, including a fresh
                // authenticated session read whose callbacks may replace it, and takes the actor scope.
                finished = false; ownershipLost = false; resumed = true;
                // Another owner may have changed control while the character stayed dead; take the present value.
                expectedControl = character.control_enabled;
                active = this;
                Debug.Log("[PlayerDeath] Finishing a death whose sequence was interrupted.");
                RunStep(FinishInterrupted);
                if (!completed) Debug.LogWarning("[PlayerDeath] An interrupted death could not be finished: its context changed.");
            }

            private void FinishInterrupted()
            {
                CloseDialogNatively(closeNative);
                RequireCurrent();
                AfterFade();
                if (waitingForFloor) return;
                RestoreFade();
                Finish();
            }

            // The native UnFade of the sequence, only when this death's own fade completed, no unfade was started and
            // nobody else touched the screen.
            private void RestoreFade()
            {
                if (!fadeDone || unfadeBegun || fadeForeign || fadeFx == null) return;
                RequireCurrent();
                unfadeBegun = true;
                fadePermit = true;
                try { CameraTools.UnFade(null, 0.8f, null); }
                finally { fadePermit = false; }
                RequireCurrent();
            }
        }
    }
}
