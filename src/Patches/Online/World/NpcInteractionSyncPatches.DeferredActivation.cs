using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class NpcInteractionSyncPatches
    {
        private static bool TryEnterPendingRemoteInteractionActor(
            PendingRemoteNpcInteraction pending,
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (pending == null || pending.SenderID == CSteamID.Nil ||
                pending.Actor == null ||
                pending.Actor.SteamId != pending.SenderID.m_SteamID)
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }
            if (!pending.Actor.TryEnter(out scope, out failure))
                return false;
            if (scope.Handle == null ||
                scope.Handle.SteamId != pending.SenderID.m_SteamID)
            {
                scope.Dispose();
                scope = null;
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            return true;
        }

        private static void ActivatePendingRemoteNpcInteraction(
            string activationReason)
        {
            PendingRemoteNpcInteraction pending =
                pendingRemoteNpcInteraction;
            if (pending == null)
                return;

            object presentationIdentity = pending.PresentationIdentity;
            if (!TryEnterPendingRemoteInteractionActor(
                    pending,
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                // Actor admission can re-enter while resolving the captured
                // handle. Teardown is therefore keyed by both captured owner
                // objects, never by SteamID alone.
                CleanupRemoteNpcInteraction(
                    pending,
                    presentationIdentity,
                    $"character admission became stale ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return;
            }

            if (observedNpcInteractionSender != pending.SenderID ||
                !object.ReferenceEquals(
                    observedNpcInteractionActor,
                    pending.Actor))
            {
                using (actorScope)
                {
                    CleanupRemoteNpcInteraction(
                        pending,
                        presentationIdentity,
                        "pending/active actor binding diverged before activation",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                }
                return;
            }

            using (actorScope)
            {
                if (presentationIdentity == null ||
                    !object.ReferenceEquals(
                        observedNpcPresentationIdentity,
                        presentationIdentity) ||
                    !IsCurrentPendingRemoteNpcActivation(
                        pending,
                        presentationIdentity))
                {
                    CleanupRemoteNpcInteraction(
                        pending,
                        presentationIdentity,
                        "deferred NPC presentation owner changed before activation",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                    return;
                }

                try
                {
                    if (object.ReferenceEquals(
                            pendingRemoteNpcInteraction,
                            pending))
                    {
                        pendingRemoteNpcInteraction = null;
                    }

                    var bufferedOps = new List<DeferredDialogueOp>(
                        pending.BufferedDialogueOps);
                    string label = GetPendingNpcLabel(pending);
                    CoopMod.Logger.LogInfo(
                        $"[NpcInteractionSync] Activating deferred NPC interaction '{label}' ({activationReason}), bufferedOps={bufferedOps.Count}");

                    bool cinematic = pending.HasJoinWorldPos;
                    CutsceneSyncPatches.ObservedControlLease controlLease =
                        cinematic
                            ? CutsceneSyncPatches.LockLocalPlayerForCutscene()
                            : null;
                    if (cinematic && controlLease == null)
                    {
                        CleanupRemoteNpcInteraction(
                            pending,
                            presentationIdentity,
                            "deferred NPC activation could not acquire its " +
                            "control lease",
                            restoreControls: true,
                            preserveOtherCutscene: false);
                        return;
                    }
                    if (!object.ReferenceEquals(
                            observedNpcPresentationIdentity,
                            presentationIdentity) ||
                        !IsCurrentPendingRemoteNpcActivation(
                            pending,
                            presentationIdentity))
                    {
                        CutsceneSyncPatches.ReleaseObservedControlLease(
                            controlLease);
                        CleanupStaleRetainedNpcActivation(
                            pending,
                            presentationIdentity,
                            "retained NPC owner changed while acquiring controls");
                        return;
                    }

                    observedNpcInteractionControlLease = controlLease;
                    observedNpcInteractionParticipating = true;
                    observedNpcInteractionMirrorsLocalExecution = false;
                    bool optionsStageCurrent =
                        RunPendingRemoteNpcActivationStage(
                            () => IsCurrentPendingRemoteNpcActivation(
                                pending,
                                presentationIdentity),
                            () => DialogueSync.Instance?.ShowPendingRemoteDialogueOptions(
                                pending.SenderID),
                            ex =>
                            {
                                CleanupRemoteNpcInteraction(
                                    pending,
                                    presentationIdentity,
                                    "deferred NPC options activation threw",
                                    restoreControls: true,
                                    preserveOtherCutscene: false);
                                CoopMod.Logger.LogError(
                                    "[NpcInteractionSync] Deferred NPC " +
                                    $"options activation failed: {ex}");
                            });
                    if (!optionsStageCurrent)
                    {
                        CleanupStaleRetainedNpcActivation(
                            pending,
                            presentationIdentity,
                            "retained NPC owner changed during dialogue option presentation");
                        return;
                    }

                    if (pending.HasJoinWorldPos)
                    {
                        OnlineCoopManager online =
                            OnlineCoopManager.Instance;
                        ObservedMovementPresentation movementPresentation =
                            online?.StartDeferredCutsceneWalk(
                                pending.SenderID,
                                pending.JoinWorldPos,
                                pending.Facing,
                                pending.Actor);
                        if (IsCurrentPendingRemoteNpcActivation(
                                pending,
                                presentationIdentity) &&
                            object.ReferenceEquals(
                                observedNpcPresentationIdentity,
                                presentationIdentity) &&
                            TryCaptureObservedNpcMovementPresentation(
                                pending.SenderID,
                                movementPresentation))
                        {
                            // The capture helper pins the exact NPC
                            // presentation and manager token before publishing.
                        }
                        else
                        {
                            EndDetachedObservedNpcMovementPresentation(
                                movementPresentation,
                                "deferred NPC presentation was replaced during walk start");
                            CleanupStaleRetainedNpcActivation(
                                pending,
                                presentationIdentity,
                                "retained NPC owner changed during walk activation");
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    CleanupRemoteNpcInteraction(
                        pending,
                        presentationIdentity,
                        "deferred NPC activation threw",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                    CoopMod.Logger.LogError(
                        $"[NpcInteractionSync] Deferred NPC activation failed: {ex}");
                    return;
                }
            }

            // Buffered dialogue ops are not fast-forwarded: this is a live
            // join, not a second FlowScript execution, so there is no local UI.
        }

        private static void ResetObservedNpcInteractionFields()
        {
            CutsceneSyncPatches.ObservedControlLease orphanedLease =
                observedNpcInteractionControlLease;
            observedNpcInteractionControlLease = null;
            if (orphanedLease != null)
            {
                CutsceneSyncPatches.ReleaseObservedControlLease(
                    orphanedLease);
            }
            observedNpcInteractionSender = CSteamID.Nil;
            observedNpcInteractionActor = null;
            observedNpcInteractionStartedAt = 0f;
            observedNpcInteractionTag = "";
            observedNpcInteractionObjId = "";
            observedNpcInteractionParticipating = false;
            observedNpcInteractionMirrorsLocalExecution = false;
            observedNpcPresentationIdentity = null;
            observedNpcMovementPresentation = null;
            observedNpcMovementPresentationIdentity = null;
            observedNpcDialogueEnded = false;
        }

        private static void CleanupRemoteNpcInteraction(
            PendingRemoteNpcInteraction expectedPending,
            object expectedPresentationIdentity,
            string reason,
            bool restoreControls,
            bool preserveOtherCutscene = true)
        {
            if (expectedPending == null)
                return;

            bool hasMatchingOwner = TryMatchPendingRemoteNpcActivationCleanup(
                expectedPending,
                expectedPresentationIdentity,
                pendingRemoteNpcInteraction,
                observedNpcPresentationIdentity,
                observedNpcInteractionSender == expectedPending.SenderID &&
                    object.ReferenceEquals(
                        observedNpcInteractionActor,
                        expectedPending.Actor),
                out bool pendingMatches,
                out bool activeMatches);
            if (!hasMatchingOwner)
                return;

            CSteamID actor = activeMatches
                ? observedNpcInteractionSender
                : expectedPending.SenderID;
            CleanupRemoteNpcInteractionCore(
                actor,
                reason,
                activeMatches,
                pendingMatches,
                clearDialogue: activeMatches);
        }

        private static bool IsCurrentPendingRemoteNpcActivation(
            PendingRemoteNpcInteraction pending,
            object presentationIdentity)
        {
            if (pending == null ||
                !TryMatchPendingRemoteNpcActivationCleanup(
                    pending,
                    presentationIdentity,
                    pendingRemoteNpcInteraction,
                    observedNpcPresentationIdentity,
                    observedNpcInteractionSender == pending.SenderID &&
                        object.ReferenceEquals(
                            observedNpcInteractionActor,
                            pending.Actor),
                    out _,
                    out bool activeMatches) || !activeMatches)
            {
                return false;
            }

            RetainedNpcObservationRecord retained =
                activeRetainedNpcObservation;
            if (retained == null ||
                !object.ReferenceEquals(retained.ActorContext, pending.Actor))
            {
                return true;
            }

            return IsCurrentSelectedNpcObservation(
                    retained,
                    presentationIdentity) &&
                IsNpcIdentityMatch(
                    pending.Tag,
                    pending.ObjId,
                    retained.Tag,
                    retained.ObjectId) &&
                (!pending.HasJoinWorldPos ||
                 (retained.HasJoinPosition &&
                  retained.JoinX == pending.JoinWorldPos.x &&
                  retained.JoinY == pending.JoinWorldPos.y &&
                  retained.JoinZ == pending.JoinWorldPos.z &&
                  retained.Facing == pending.Facing)) &&
                TryResolveRetainedNpcTarget(retained, out _);
        }

        private static void CleanupStaleRetainedNpcActivation(
            PendingRemoteNpcInteraction pending,
            object presentationIdentity,
            string reason)
        {
            RetainedNpcObservationRecord retained =
                activeRetainedNpcObservation;
            if (retained != null && pending != null &&
                object.ReferenceEquals(retained.ActorContext, pending.Actor) &&
                IsCurrentSelectedNpcIdentity(retained, presentationIdentity))
            {
                CleanupSelectedRetainedNpcInteraction(
                    retained,
                    presentationIdentity,
                    reason,
                    restoreControls: true);
            }
        }

        private static void CleanupRemoteNpcInteractionCore(
            CSteamID actor,
            string reason,
            bool activeMatches,
            bool pendingMatches,
            bool clearDialogue)
        {
            if (!activeMatches && !pendingMatches)
                return;

            CutsceneSyncPatches.ObservedControlLease controlLease =
                activeMatches
                    ? observedNpcInteractionControlLease
                    : null;
            ObservedMovementPresentation movementPresentation =
                activeMatches
                    ? DetachObservedNpcMovementPresentation()
                    : null;
            object detachedVisualCache = activeMatches
                ? NpcVisualSync.Instance?.DetachNpcVisualCache(
                    actor.m_SteamID,
                    observedNpcPresentationIdentity)
                : null;

            if (pendingMatches)
                pendingRemoteNpcInteraction = null;
            if (activeMatches)
            {
                RetainedNpcObservationRecord retained =
                    activeRetainedNpcObservation;
                if (retained != null &&
                    retained.Owner.SteamId == actor.m_SteamID &&
                    object.ReferenceEquals(
                        retained.ActorContext,
                        observedNpcInteractionActor))
                {
                    activeRetainedNpcObservation = null;
                }
                observedNpcInteractionControlLease = null;
                ResetObservedNpcInteractionFields();
            }

            if (clearDialogue)
            {
                try
                {
                    DialogueSync.Instance?.ClearPendingRemoteOptions(actor);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to clear remote dialogue " +
                        $"options during teardown: {ex.Message}");
                }
                try
                {
                    OnlineDialoguePatches.CloseRemoteAnswerPresentation(
                        actor,
                        -1);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to close remote answer " +
                        $"presentation during teardown: {ex.Message}");
                }
            }

            if (movementPresentation != null)
            {
                try
                {
                    EndDetachedObservedNpcMovementPresentation(
                        movementPresentation,
                        reason);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to end observed NPC " +
                        $"follow during teardown: {ex.Message}");
                }
            }

            if (controlLease != null)
            {
                try
                {
                    CutsceneSyncPatches.ReleaseObservedControlLease(
                        controlLease);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to release remote " +
                        $"NPC control ownership: {ex.Message}");
                }
            }

            if (detachedVisualCache != null)
            {
                try
                {
                    NpcVisualSync.Instance?.CompleteNpcVisualCacheRetirement(
                        detachedVisualCache,
                        reason);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[NpcInteractionSync] Failed to restore depth for " +
                        $"detached NPC visual cache: {ex.Message}");
                }
            }

            CoopMod.Logger.LogInfo(
                $"[NpcInteractionSync] Closed remote NPC interaction: {reason}");
        }

        private static void CleanupSelectedRetainedNpcInteraction(
            RetainedNpcObservationRecord record,
            object expectedPresentationIdentity,
            string reason,
            bool restoreControls)
        {
            if (record == null || expectedPresentationIdentity == null)
                return;

            CSteamID expectedActor = new CSteamID(record.Owner.SteamId);
            CharacterActorContext expectedContext =
                record.ActorContext as CharacterActorContext;
            if (!IsCurrentSelectedNpcIdentity(
                    record,
                    expectedPresentationIdentity) ||
                !object.ReferenceEquals(
                    activeRetainedNpcObservation,
                    record))
            {
                return;
            }

            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle ambient,
                    out CharacterHandleFailure ambientFailure) &&
                ambient != null && ambient.SteamId != expectedActor.m_SteamID)
            {
                // Persist the exact terminal request. The regular update tick
                // retries after the foreign nested scope unwinds.
                pendingRetainedNpcTerminalRecord = record;
                pendingRetainedNpcTerminalIdentity = expectedPresentationIdentity;
                pendingRetainedNpcTerminalReason = reason;
                pendingRetainedNpcTerminalRestoreControls = restoreControls;
                return;
            }
            if (ambientFailure != CharacterHandleFailure.None &&
                ambientFailure != CharacterHandleFailure.MissingActorContext)
            {
                pendingRetainedNpcTerminalRecord = record;
                pendingRetainedNpcTerminalIdentity = expectedPresentationIdentity;
                pendingRetainedNpcTerminalReason = reason;
                pendingRetainedNpcTerminalRestoreControls = restoreControls;
                return;
            }

            CharacterActorScope actorScope = null;
            bool entered = expectedContext != null &&
                expectedContext.TryEnter(
                    out actorScope,
                    out CharacterHandleFailure _);
            activeRetainedNpcObservation = null;
            ClearPendingRetainedNpcTerminal(record);
            if (entered)
            {
                using (actorScope)
                {
                    CleanupRemoteNpcInteractionCore(
                        expectedActor,
                        reason,
                        activeMatches: true,
                        pendingMatches: false,
                        clearDialogue: true);
                }
            }
            else
            {
                CleanupRemoteNpcInteractionCore(
                    expectedActor,
                    reason + " (exact owner admission ended)",
                    activeMatches: true,
                    pendingMatches: false,
                    clearDialogue: true);
            }
        }
    }
}
