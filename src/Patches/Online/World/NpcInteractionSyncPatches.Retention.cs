using System;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class NpcInteractionSyncPatches
    {
        private static readonly RetainedNpcObservationRuntime
            retainedNpcObservations = new RetainedNpcObservationRuntime();
        private static RetainedNpcObservationRecord activeRetainedNpcObservation;
        private static bool retainedNpcPromotionInProgress;
        private static RetainedNpcObservationRecord pendingRetainedNpcTerminalRecord;
        private static object pendingRetainedNpcTerminalIdentity;
        private static string pendingRetainedNpcTerminalReason;
        private static bool pendingRetainedNpcTerminalRestoreControls;
        private static readonly RetainedNpcObservationHubStore
            retainedNpcPeerRecords = new RetainedNpcObservationHubStore(
                retainedNpcObservations);

        private static bool RetainRemoteNpcObservation(
            CSteamID authenticatedSender,
            CSteamID interactionOwner,
            CharacterActorContext actor,
            string tag,
            string objectId,
            Vector3 npcPosition,
            string originZoneId,
            bool hasScope,
            bool isDonkey)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            PeerSessionKey ownerKey = default;
            object worldNamespace = null;
            ulong worldGeneration = 0UL;
            if (actor == null || transport == null ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    actor,
                    out ownerKey) ||
                ownerKey.SteamId != interactionOwner.m_SteamID ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out worldNamespace,
                    out worldGeneration) ||
                MainGame.me?.save == null)
            {
                return false;
            }

            float now = Time.realtimeSinceStartup;
            WorldGameObject target = ResolveNpc(tag, objectId, npcPosition);
            var candidate = new RetainedNpcObservationRecord(
                ownerKey,
                actor,
                authenticatedSender.m_SteamID,
                worldNamespace,
                worldGeneration,
                MainGame.me.save,
                target,
                tag ?? "",
                objectId ?? "",
                npcPosition.x,
                npcPosition.y,
                npcPosition.z,
                originZoneId ?? "",
                hasScope,
                isDonkey,
                now);

            bool retained = retainedNpcObservations.TryReceive(
                candidate,
                now,
                PendingNpcInteractionTimeout,
                IsCurrentRetainedNpcObservation,
                out bool duplicate);
            if (!retained)
            {
                CoopMod.Logger.LogWarning(
                    "[NpcInteractionSync] Did not retain remote NPC " +
                    $"observation for owner {ownerKey}: invalid, stale or at capacity");
                return false;
            }

            if (!duplicate)
            {
                CoopMod.Logger.LogInfo(
                    "[NpcInteractionSync] Retained non-selected NPC " +
                    $"observation for owner {ownerKey} ('{objectId}')");
            }

            TickRetainedNpcObservations();
            return true;
        }

        internal static bool IsRemoteNpcInteractionDeferred(
            CSteamID senderID)
        {
            return (pendingRemoteNpcInteraction != null &&
                    pendingRemoteNpcInteraction.SenderID == senderID) ||
                (senderID != CSteamID.Nil &&
                 retainedNpcObservations.FindOwner(
                     senderID.m_SteamID,
                     IsCurrentRetainedNpcObservation) != null);
        }

        /// <summary>
        /// True when a speech line from an NPC must be refused: a current owned
        /// interaction on this machine names the NPC and none of those belongs to
        /// <paramref name="senderSteamId"/>. False for an NPC that the sender owns,
        /// and for an ambient NPC that no owned interaction names; those lines
        /// stay cosmetic.
        /// </summary>
        internal static bool IsNpcSpeakerOwnedByAnother(
            WorldGameObject speaker,
            string objId,
            ulong senderSteamId)
        {
            return speaker != null &&
                retainedNpcObservations.IsNamedNpcOwnedByAnother(
                    speaker,
                    objId,
                    senderSteamId,
                    IsCurrentRetainedNpcObservation);
        }

        private static bool IsCurrentRetainedNpcObservation(
            RetainedNpcObservationRecord record)
        {
            if (!RetainedNpcObservationRecord.IsValid(record) ||
                !PeerSessionKeyActorExtensions.TryFromActor(
                    record.ActorContext as CharacterActorContext,
                    out PeerSessionKey currentOwner) ||
                currentOwner != record.Owner ||
                !object.ReferenceEquals(
                    MainGame.me?.save,
                    record.SaveIdentity))
            {
                return false;
            }

            CharacterActorContext actor =
                record.ActorContext as CharacterActorContext;
            if (!RetainedNpcActorAdmission.IsCurrent(
                    actor,
                    record.Owner.SteamId,
                    ResolveCurrentNpcActor))
            {
                return false;
            }

            SteamP2PManager transport = SteamP2PManager.Instance;
            object worldNamespace = null;
            ulong worldGeneration = 0UL;
            if (transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out worldNamespace,
                    out worldGeneration) ||
                !object.ReferenceEquals(
                    worldNamespace,
                    record.WorldNamespace) ||
                worldGeneration != record.WorldGeneration)
            {
                return false;
            }

            var online = OnlineCoopManager.Instance;
            var authenticatedSender =
                new CSteamID(record.AuthenticatedSenderSteamId);
            var owner = new CSteamID(record.Owner.SteamId);
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(owner) ||
                !online.IsRemotePlayer(authenticatedSender) ||
                (authenticatedSender != owner &&
                 !IsCurrentLobbyHost(authenticatedSender)))
            {
                return false;
            }

            if (record.TargetIdentity != null)
            {
                WorldGameObject capturedTarget =
                    record.TargetIdentity as WorldGameObject;
                WGORegistry registry = WGORegistry.Instance;
                if (capturedTarget == null || registry == null ||
                    !registry.IsCurrentRegistration(
                        capturedTarget,
                        capturedTarget.unique_id) ||
                    !object.ReferenceEquals(
                        capturedTarget,
                        ResolveNpc(
                            record.Tag,
                            record.ObjectId,
                            new Vector3(record.X, record.Y, record.Z))))
                {
                    return false;
                }
            }

            return true;
        }

        private static CharacterActorContext ResolveCurrentNpcActor(
            ulong steamId)
        {
            if (steamId == 0UL ||
                !SteamIdCharacterResolver.TryResolve(
                    steamId,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                handle == null || handle.SteamId != steamId ||
                !SteamIdCharacterResolver.TryCaptureActorContext(
                    handle,
                    out CharacterActorContext actor,
                    out CharacterHandleFailure _))
            {
                return null;
            }

            return actor;
        }

        private static bool TryResolveRetainedNpcTarget(
            RetainedNpcObservationRecord record,
            out WorldGameObject target)
        {
            target = null;
            if (!IsCurrentRetainedNpcObservation(record))
                return false;

            WorldGameObject resolved = ResolveNpc(
                record.Tag,
                record.ObjectId,
                new Vector3(record.X, record.Y, record.Z));
            if (resolved == null ||
                (record.TargetIdentity != null &&
                 !object.ReferenceEquals(record.TargetIdentity, resolved)) ||
                !record.TryPinTarget(resolved) ||
                !IsCurrentRetainedNpcObservation(record))
            {
                return false;
            }

            target = resolved;
            return true;
        }

        private static bool HasProtectedLocalNpcPriority()
        {
            return isLocalNpcInteractionActive ||
                CutsceneSyncPatches.HasActiveMirroredLocalCutscene() ||
                CutsceneSyncPatches.HasActiveLocalCutscenePresentation() ||
                HasActiveDialogueUI();
        }

        private static bool CanPromoteRetainedNpcInAmbientScope(
            RetainedNpcObservationRecord record)
        {
            if (record?.ActorContext is not CharacterActorContext actor)
                return false;

            if (!CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle ambient,
                    out CharacterHandleFailure failure))
            {
                return failure == CharacterHandleFailure.MissingActorContext;
            }

            if (ambient == null || ambient.SteamId != record.Owner.SteamId ||
                !actor.TryEnter(
                    out CharacterActorScope nested,
                    out CharacterHandleFailure _))
            {
                return false;
            }

            nested.Dispose();
            return true;
        }

        private static void TickRetainedNpcObservations()
        {
            float now = Time.realtimeSinceStartup;
            RetainedNpcObservationRecord terminalRecord =
                pendingRetainedNpcTerminalRecord;
            if (terminalRecord != null)
            {
                if (object.ReferenceEquals(
                        activeRetainedNpcObservation,
                        terminalRecord))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        terminalRecord,
                        pendingRetainedNpcTerminalIdentity,
                        pendingRetainedNpcTerminalReason ??
                            "retrying owner-exact retained NPC terminal cleanup",
                        pendingRetainedNpcTerminalRestoreControls);
                }
                else
                {
                    ClearPendingRetainedNpcTerminal(terminalRecord);
                }
            }

            RetainedNpcObservationRecord selectedOwner =
                activeRetainedNpcObservation;
            if (selectedOwner != null &&
                !IsCurrentRetainedNpcObservation(selectedOwner))
            {
                object identity = observedNpcPresentationIdentity;
                if (identity != null &&
                    observedNpcInteractionSender.m_SteamID ==
                        selectedOwner.Owner.SteamId &&
                    object.ReferenceEquals(
                        observedNpcInteractionActor,
                        selectedOwner.ActorContext))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        selectedOwner,
                        identity,
                        "selected retained NPC owner left its captured world or admission",
                        restoreControls: true);
                }
            }

            retainedNpcObservations.Prune(
                now,
                PendingNpcInteractionTimeout,
                IsCurrentRetainedNpcObservation);

            if (clientDonkeyRequestPending ||
                observedNpcInteractionSender != CSteamID.Nil ||
                pendingRemoteNpcInteraction != null ||
                HasLocalNpcVisualAuthority() ||
                HasProtectedLocalNpcPriority())
            {
                return;
            }

            WorldGameObject localPlayer = MainGame.me?.player;
            if (localPlayer == null || localPlayer.transform == null)
                return;

            Vector3 localPosition = localPlayer.transform.position;
            retainedNpcObservations.TryPromote(
                now,
                PendingNpcInteractionTimeout,
                localPosition.x,
                localPosition.y,
                IsCurrentRetainedNpcObservation,
                record =>
                {
                    if (!CanPromoteRetainedNpcInAmbientScope(record) ||
                        !TryResolveRetainedNpcTarget(record, out _))
                        return false;
                    Vector3 activationPosition = record.HasJoinPosition
                        ? new Vector3(
                            record.JoinX,
                            record.JoinY,
                            record.JoinZ)
                        : new Vector3(record.X, record.Y, record.Z);
                    return !HasProtectedLocalNpcPriority() &&
                        observedNpcInteractionSender == CSteamID.Nil &&
                        ShouldActivatePendingNpcInteraction(
                            activationPosition,
                            record.OriginZoneId,
                            record.HasJoinPosition || record.HasScope,
                            out _);
                },
                PromoteRetainedNpcObservation,
                out RetainedNpcObservationRecord _);
        }

        private static void PromoteRetainedNpcObservation(
            RetainedNpcObservationRecord record)
        {
            if (record == null)
                return;

            CSteamID owner = new CSteamID(record.Owner.SteamId);
            CharacterActorContext actor =
                record.ActorContext as CharacterActorContext;
            if (actor == null ||
                HasProtectedLocalNpcPriority() ||
                observedNpcInteractionSender != CSteamID.Nil ||
                isLocalNpcInteractionActive ||
                !CanPromoteRetainedNpcInAmbientScope(record) ||
                !IsCurrentRetainedNpcObservation(record) ||
                !TryResolveRetainedNpcTarget(record, out WorldGameObject target) ||
                !ShouldActivatePendingNpcInteraction(
                    record.HasJoinPosition
                        ? new Vector3(record.JoinX, record.JoinY, record.JoinZ)
                        : new Vector3(record.X, record.Y, record.Z),
                    record.OriginZoneId,
                    record.HasJoinPosition || record.HasScope,
                    out _))
            {
                return;
            }

            if (!TryBeginObservedNpcAnimationWindow(
                    owner,
                    actor,
                    record.Tag,
                    record.ObjectId))
            {
                return;
            }

            object presentationIdentity = observedNpcPresentationIdentity;
            if (!IsCurrentSelectedNpcIdentity(
                    record,
                    presentationIdentity))
            {
                CleanupSelectedRetainedNpcInteraction(
                    record,
                    presentationIdentity,
                    "retained NPC owner changed during selection",
                    restoreControls: false);
                return;
            }

            activeRetainedNpcObservation = record;
            retainedNpcPromotionInProgress = true;
            try
            {
                if (!IsCurrentRetainedNpcObservation(record) ||
                    !IsCurrentSelectedNpcObservation(
                        record,
                        presentationIdentity) ||
                    !object.ReferenceEquals(
                        target,
                        ResolveNpc(
                            record.Tag,
                            record.ObjectId,
                            new Vector3(record.X, record.Y, record.Z))))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        record,
                        presentationIdentity,
                        "retained NPC target or owner changed before activation",
                        restoreControls: false);
                    return;
                }

                if (!ReplayRemoteNpcInteraction(
                        owner,
                        record.Tag,
                        record.ObjectId,
                        new Vector3(record.X, record.Y, record.Z),
                        record.IsDonkey,
                        target))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        record,
                        presentationIdentity,
                        "retained NPC presentation could not start",
                        restoreControls: false);
                    return;
                }

                if (!IsCurrentSelectedNpcObservation(
                        record,
                        presentationIdentity) ||
                    !IsCurrentRetainedNpcObservation(record) ||
                    !object.ReferenceEquals(
                        target,
                        ResolveNpc(
                            record.Tag,
                            record.ObjectId,
                            new Vector3(record.X, record.Y, record.Z))))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        record,
                        presentationIdentity,
                        "retained NPC presentation changed during activation",
                        restoreControls: false);
                    return;
                }

                if (record.HasJoinPosition)
                {
                    var pending = new PendingRemoteNpcInteraction
                    {
                        SenderID = owner,
                        Actor = actor,
                        Tag = record.Tag,
                        ObjId = record.ObjectId,
                        NpcWorldPos = new Vector3(
                            record.X,
                            record.Y,
                            record.Z),
                        JoinWorldPos = new Vector3(
                            record.JoinX,
                            record.JoinY,
                            record.JoinZ),
                        HasJoinWorldPos = true,
                        OriginZoneId = record.OriginZoneId,
                        HasScope = true,
                        Facing = record.Facing,
                        ReceivedAt = record.ReceivedAt,
                        ObserveLiveDialogue = true,
                        PresentationIdentity = presentationIdentity
                    };
                    if (!IsCurrentSelectedNpcObservation(
                            record,
                            presentationIdentity))
                    {
                        CleanupSelectedRetainedNpcInteraction(
                            record,
                            presentationIdentity,
                            "retained NPC walk owner changed before activation",
                            restoreControls: false);
                        return;
                    }

                    pendingRemoteNpcInteraction = pending;
                    retainedNpcPromotionInProgress = false;
                    ActivatePendingRemoteNpcInteraction(
                        "retained NPC owner joined the selected interaction");
                    return;
                }

                if (!TryBeginImmediateObservedParticipation(
                        owner,
                        actor,
                        cinematic: false,
                        out CharacterHandleFailure failure))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        record,
                        presentationIdentity,
                        $"retained NPC participation lost its actor ({failure})",
                        restoreControls: true);
                }
            }
            catch (Exception ex)
            {
                CleanupSelectedRetainedNpcInteraction(
                    record,
                    presentationIdentity,
                    "retained NPC promotion threw",
                    restoreControls: true);
                CoopMod.Logger.LogError(
                    $"[NpcInteractionSync] Retained NPC promotion failed: {ex}");
            }
            finally
            {
                retainedNpcPromotionInProgress = false;
            }
        }

        private static bool IsCurrentSelectedNpcObservation(
            RetainedNpcObservationRecord record,
            object presentationIdentity)
        {
            return IsCurrentSelectedNpcIdentity(record, presentationIdentity) &&
                object.ReferenceEquals(activeRetainedNpcObservation, record) &&
                IsCurrentRetainedNpcObservation(record);
        }

        private static bool IsCurrentSelectedNpcIdentity(
            RetainedNpcObservationRecord record,
            object presentationIdentity)
        {
            return record != null && presentationIdentity != null &&
                observedNpcInteractionSender.m_SteamID == record.Owner.SteamId &&
                object.ReferenceEquals(observedNpcInteractionActor,
                    record.ActorContext) &&
                object.ReferenceEquals(observedNpcPresentationIdentity,
                    presentationIdentity);
        }

        private static bool IsCurrentActiveRetainedNpcObservation()
        {
            RetainedNpcObservationRecord record =
                activeRetainedNpcObservation;
            return record == null ||
                (IsCurrentSelectedNpcIdentity(
                    record,
                    observedNpcPresentationIdentity) &&
                 IsCurrentRetainedNpcObservation(record));
        }

        private static bool TryEnterObservedNpcInteractionActor(
            out CharacterActorScope scope,
            out CharacterHandleFailure failure)
        {
            scope = null;
            if (observedNpcInteractionSender == CSteamID.Nil ||
                observedNpcInteractionActor == null ||
                observedNpcInteractionActor.SteamId !=
                    observedNpcInteractionSender.m_SteamID)
            {
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            if (activeRetainedNpcObservation != null &&
                !IsCurrentActiveRetainedNpcObservation())
            {
                failure = CharacterHandleFailure.AdmissionChanged;
                return false;
            }

            if (CharacterActorScope.TryGetCurrent(
                    out SteamIdCharacterHandle ambient,
                    out CharacterHandleFailure ambientFailure))
            {
                if (ambient != null &&
                    ambient.SteamId != observedNpcInteractionSender.m_SteamID)
                {
                    failure = CharacterHandleFailure.ActorContextMismatch;
                    return false;
                }
            }
            else if (ambientFailure !=
                CharacterHandleFailure.MissingActorContext)
            {
                failure = ambientFailure;
                return false;
            }

            if (!observedNpcInteractionActor.TryEnter(out scope, out failure))
                return false;
            if (scope.Handle == null ||
                scope.Handle.SteamId !=
                    observedNpcInteractionSender.m_SteamID)
            {
                scope.Dispose();
                scope = null;
                failure = CharacterHandleFailure.ActorContextMismatch;
                return false;
            }

            return true;
        }

        internal static bool IsNpcNetworkPuppetWindowActive()
        {
            if (observedNpcInteractionSender == CSteamID.Nil)
                return false;

            RetainedNpcObservationRecord retainedOwner =
                activeRetainedNpcObservation;
            if (retainedOwner != null)
            {
                if (!IsCurrentRetainedNpcObservation(retainedOwner))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        retainedOwner,
                        observedNpcPresentationIdentity,
                        "selected retained NPC owner left its captured world or admission",
                        restoreControls: true);
                    return false;
                }

                // Authority queries are passive. A foreign ambient scope may
                // not make a healthy selected owner disappear (and thereby
                // grant the host fallback lane) or schedule terminal cleanup.
                return Time.realtimeSinceStartup -
                           observedNpcInteractionStartedAt <=
                       NpcAnimationWindowTimeout &&
                       !observedNpcInteractionMirrorsLocalExecution;
            }

            if (!TryEnterObservedNpcInteractionActor(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                CSteamID staleActor = observedNpcInteractionSender;
                CleanupRemoteNpcInteraction(
                    staleActor,
                    $"active actor admission became stale ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return false;
            }
            using (actorScope)
            {
                if (Time.realtimeSinceStartup -
                        observedNpcInteractionStartedAt <=
                    NpcAnimationWindowTimeout)
                {
                    return !observedNpcInteractionMirrorsLocalExecution;
                }

                CoopMod.Logger.LogWarning(
                    "[NpcInteractionSync] Observed NPC animation window timed out");
                CSteamID timedOutActor = observedNpcInteractionSender;
                CleanupRemoteNpcInteraction(
                    timedOutActor,
                    "observed NPC animation window timed out",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return false;
            }
        }

        internal static bool HasRemoteNpcVisualAuthority()
        {
            return observedNpcInteractionSender != CSteamID.Nil &&
                   IsNpcNetworkPuppetWindowActive();
        }

        internal static bool IsRemoteNpcVisualAuthority(CSteamID senderID)
        {
            return HasRemoteNpcVisualAuthority() &&
                   observedNpcInteractionSender == senderID;
        }

        private static void TickObservedRemoteNpcInteraction()
        {
            if (observedNpcInteractionSender == CSteamID.Nil)
                return;

            RetainedNpcObservationRecord retainedOwner =
                activeRetainedNpcObservation;
            if (retainedOwner != null)
            {
                if (!IsCurrentRetainedNpcObservation(retainedOwner))
                {
                    CleanupSelectedRetainedNpcInteraction(
                        retainedOwner,
                        observedNpcPresentationIdentity,
                        "selected retained NPC owner left its captured world or admission",
                        restoreControls: true);
                    return;
                }

                if (Time.realtimeSinceStartup -
                    observedNpcInteractionStartedAt >
                    NpcAnimationWindowTimeout)
                {
                    CleanupSelectedRetainedNpcInteraction(
                        retainedOwner,
                        observedNpcPresentationIdentity,
                        "active NPC interaction timed out",
                        restoreControls: true);
                }
                // A temporary foreign ambient actor is not a terminal event.
                // Actual mutation remains in exact-owner cleanup/activation.
                return;
            }

            CSteamID actor = observedNpcInteractionSender;
            if (!TryEnterObservedNpcInteractionActor(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                CleanupRemoteNpcInteraction(
                    actor,
                    $"active actor admission became stale ({actorFailure})",
                    restoreControls: true,
                    preserveOtherCutscene: false);
                return;
            }
            using (actorScope)
            {
                if (Time.realtimeSinceStartup -
                    observedNpcInteractionStartedAt >
                    NpcAnimationWindowTimeout)
                {
                    CleanupRemoteNpcInteraction(
                        actor,
                        "active NPC interaction timed out",
                        restoreControls: true,
                        preserveOtherCutscene: false);
                }
            }
        }

        private static void NotifyRetainedNpcInteractionEnded(CSteamID senderID)
        {
            if (senderID != CSteamID.Nil)
            {
                retainedNpcObservations.RetireDialogueEnd(
                    senderID.m_SteamID,
                    IsCurrentRetainedNpcObservation);
            }
        }

        internal static bool RetainDeferredNpcWalk(
            CSteamID senderID,
            Vector3 joinWorldPos,
            byte facing)
        {
            if (senderID == CSteamID.Nil)
                return false;

            RetainedNpcObservationRecord active =
                activeRetainedNpcObservation;
            if (active != null &&
                active.Owner.SteamId == senderID.m_SteamID)
            {
                return retainedNpcObservations.RetainWalk(
                    active,
                    selectedOwner: true,
                    promotionInProgress: retainedNpcPromotionInProgress,
                    joinWorldPos.x,
                    joinWorldPos.y,
                    joinWorldPos.z,
                    facing,
                    IsCurrentRetainedNpcObservation) ==
                    RetainedNpcWalkDisposition.RetainedForPromotion;
            }

            RetainedNpcObservationRecord queued =
                retainedNpcObservations.FindOwner(
                    senderID.m_SteamID,
                    IsCurrentRetainedNpcObservation);
            if (queued == null)
                return false;

            // Once this owner is recognized as queued, never route its walk
            // through the selected physical lane. Invalid XYZ is consumed and
            // dropped without mutating the retained observation.
            retainedNpcObservations.RetainWalk(
                    queued,
                    selectedOwner: false,
                    promotionInProgress: false,
                    joinWorldPos.x,
                    joinWorldPos.y,
                    joinWorldPos.z,
                    facing,
                    IsCurrentRetainedNpcObservation);
            return true;
        }

        internal static bool RetireRetainedNpcCompletedTarget(
            CSteamID senderID,
            string tag,
            string objectId)
        {
            return senderID != CSteamID.Nil &&
                retainedNpcObservations.RetireCompletedTarget(
                    senderID.m_SteamID,
                    tag ?? "",
                    objectId ?? "",
                    activeRetainedNpcObservation,
                    IsCurrentRetainedNpcObservation);
        }

        internal static void NotifyRetainedNpcInteractionEndedForDialogue(
            CSteamID senderID)
        {
            NotifyRetainedNpcInteractionEnded(senderID);
        }

        internal static bool TryGetNpcVisualPresentationIdentity(
            CSteamID senderID,
            out object presentationIdentity)
        {
            presentationIdentity = null;
            if (senderID == CSteamID.Nil ||
                observedNpcInteractionSender != senderID ||
                observedNpcPresentationIdentity == null)
            {
                return false;
            }

            RetainedNpcObservationRecord retained =
                activeRetainedNpcObservation;
            if (retained != null &&
                !IsCurrentRetainedNpcObservation(retained))
            {
                return false;
            }

            object capturedIdentity = observedNpcPresentationIdentity;
            bool active = retained == null
                ? IsNpcNetworkPuppetWindowActive()
                : Time.realtimeSinceStartup - observedNpcInteractionStartedAt <=
                    NpcAnimationWindowTimeout &&
                  !observedNpcInteractionMirrorsLocalExecution;
            if (!active ||
                observedNpcInteractionSender != senderID ||
                !object.ReferenceEquals(activeRetainedNpcObservation, retained) ||
                !object.ReferenceEquals(
                    observedNpcPresentationIdentity,
                    capturedIdentity) ||
                (retained != null &&
                 !IsCurrentRetainedNpcObservation(retained)))
            {
                return false;
            }

            presentationIdentity = capturedIdentity;
            return true;
        }

        private static void RetireRetainedNpcObservationsForPeer(CSteamID peer)
        {
            if (peer != CSteamID.Nil)
            {
                retainedNpcObservations.RetireDepartedPeer(
                    peer.m_SteamID,
                    IsCurrentRetainedNpcObservation);
            }
        }

        /// <summary>
        /// Puts the retained NPC records in the shared peer release hub, so a
        /// departed peer, a stale admission and a session boundary release them
        /// with the other peer-owned stores. Session scope: a scene load does
        /// not release them, as before.
        /// </summary>
        internal static bool RegisterRetainedNpcPeerRecords()
        {
            return PeerSessionReleaseHub.Shared.Register(retainedNpcPeerRecords);
        }

        internal static bool UnregisterRetainedNpcPeerRecords()
        {
            return PeerSessionReleaseHub.Shared.Unregister(retainedNpcPeerRecords);
        }

        private static void ResetRetainedNpcObservations()
        {
            retainedNpcObservations.Clear();
            activeRetainedNpcObservation = null;
            retainedNpcPromotionInProgress = false;
            pendingRetainedNpcTerminalRecord = null;
            pendingRetainedNpcTerminalIdentity = null;
            pendingRetainedNpcTerminalReason = null;
            pendingRetainedNpcTerminalRestoreControls = false;
        }

        private static void ClearPendingRetainedNpcTerminal(
            RetainedNpcObservationRecord expected)
        {
            if (!object.ReferenceEquals(
                    pendingRetainedNpcTerminalRecord,
                    expected))
            {
                return;
            }

            pendingRetainedNpcTerminalRecord = null;
            pendingRetainedNpcTerminalIdentity = null;
            pendingRetainedNpcTerminalReason = null;
            pendingRetainedNpcTerminalRestoreControls = false;
        }
    }
}
