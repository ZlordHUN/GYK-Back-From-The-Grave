using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Patches;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class OnlineCoopManager
    {
        private const float WALK_FACING_HOLD_SEC = 4f;
        // A walk ends at its side spot: it stops within this distance of it.
        // The side spot keeps a small gap beside the other player, so a wide
        // arrival radius could stop the walker against (or inside) that player.
        private const float WALK_ARRIVAL_DIST = 8f;
        // A player already this close to the side spot only turns to face.
        private const float WALK_ALREADY_THERE_DIST = 16f;
        private const float WALK_TIMEOUT_SEC = 15f;
        private const float WALK_SIDE_OFFSET = 48f;
        private const float CUTSCENE_WALK_SPEED = 1.2f;
        private float walkStartDistance;
        private bool walkSpeedReassertLogged;
        private const float OBSERVED_FOLLOW_DISTANCE = 0.7f * 96f;
        private const float OBSERVED_FOLLOW_START_DISTANCE = 0.95f * 96f;
        private const float OBSERVED_FOLLOW_CATCH_UP_START_DISTANCE = 1.25f * 96f;
        private const float OBSERVED_FOLLOW_CATCH_UP_END_DISTANCE = 1.0f * 96f;
        private const float OBSERVED_FOLLOW_CHECK_INTERVAL = 0.1f;
        private const float OBSERVED_FOLLOW_CRUISE_SPEED = 1.4f;
        private const float OBSERVED_FOLLOW_CATCH_UP_SPEED = 1.8f;

        private ObservedMovementPresentation observedMovementPresentation;
        private ObservedMovementPresentation observedMovementCompatibilityRecord;

        // A walk-up the same sender's next presentation replaced mid-walk (an NPC conversation whose scene starts
        // while the observer is still walking over). Ending the record drops its walk tracking, but the game keeps
        // walking the route, so the observer is turned once that walk ends: toward the conversation's NPC, or the
        // walk's carried facing. The ended record is kept only for its sender and facing.
        private ObservedMovementPresentation carriedWalkUpRecord;
        private byte carriedWalkUpFacing;
        private float carriedWalkUpDeadline;
        private float carriedWalkUpHoldUntil;

        private sealed class ObservedMovementCompatibilityScope : IDisposable
        {
            private readonly OnlineCoopManager owner;
            private readonly ObservedMovementPresentation previous;
            private bool disposed;

            internal ObservedMovementCompatibilityScope(
                OnlineCoopManager owner,
                ObservedMovementPresentation record)
            {
                this.owner = owner;
                previous = owner.observedMovementCompatibilityRecord;
                owner.observedMovementCompatibilityRecord = record;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                owner.observedMovementCompatibilityRecord = previous;
            }
        }

        private ObservedMovementPresentation ObservedMovementState =>
            observedMovementCompatibilityRecord ?? observedMovementPresentation;

        private ObservedMovementCompatibilityScope EnterObservedMovementScope(
            ObservedMovementPresentation record) =>
            new ObservedMovementCompatibilityScope(this, record);

        // Legacy movement code below projects through the captured record scope.
        // Re-entrant callbacks therefore keep writing to their original owner,
        // never whichever presentation happened to become selected meanwhile.
        private bool walkInProgress
        {
            get => ObservedMovementState?.WalkInProgress ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkInProgress = value; }
        }
        private bool bypassNextCutsceneWalkScopeCheck
        {
            get => ObservedMovementState?.BypassNextCutsceneWalkScopeCheck ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.BypassNextCutsceneWalkScopeCheck = value; }
        }
        private Vector3 walkTargetPos
        {
            get => ObservedMovementState?.WalkTargetPos ?? Vector3.zero;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkTargetPos = value; }
        }
        private byte walkTargetFacing
        {
            get => ObservedMovementState?.WalkTargetFacing ?? 0;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkTargetFacing = value; }
        }
        private float walkStartTime
        {
            get => ObservedMovementState?.WalkStartTime ?? 0f;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkStartTime = value; }
        }
        private float walkFacingHoldUntil
        {
            get => ObservedMovementState?.WalkFacingHoldUntil ?? 0f;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkFacingHoldUntil = value; }
        }
        private bool walkSpeedStored
        {
            get => ObservedMovementState?.WalkSpeedStored ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkSpeedStored = value; }
        }
        private float walkOriginalSpeed
        {
            get => ObservedMovementState?.WalkOriginalSpeed ?? 0f;
            set { if (ObservedMovementState != null) ObservedMovementState.WalkOriginalSpeed = value; }
        }
        private bool observedCutsceneFollowActive
        {
            get => ObservedMovementState?.FollowActive ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowActive = value; }
        }
        private ObservedCutsceneMovement observedCutsceneMovement
        {
            get => ObservedMovementState?.NativeLease;
            set { if (ObservedMovementState != null) ObservedMovementState.NativeLease = value; }
        }
        private CSteamID observedCutsceneFollowSenderID
        {
            get => ObservedMovementState?.SenderID ?? CSteamID.Nil;
            set { }
        }
        private bool observedFollowMoving
        {
            get => ObservedMovementState?.FollowMoving ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowMoving = value; }
        }
        private bool observedFollowMovementIssued
        {
            get => ObservedMovementState?.FollowMovementIssued ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowMovementIssued = value; }
        }
        private float observedFollowNextCheckTime
        {
            get => ObservedMovementState?.FollowNextCheckTime ?? 0f;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowNextCheckTime = value; }
        }
        private bool observedFollowSpeedStored
        {
            get => ObservedMovementState?.FollowSpeedStored ?? false;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowSpeedStored = value; }
        }
        private float observedFollowOriginalSpeed
        {
            get => ObservedMovementState?.FollowOriginalSpeed ?? 0f;
            set { if (ObservedMovementState != null) ObservedMovementState.FollowOriginalSpeed = value; }
        }

        internal bool IsObservedMovementPresentationSelected(
            ObservedMovementPresentation record) =>
            record != null && record.Active &&
            object.ReferenceEquals(observedMovementPresentation, record) &&
            IsOnlineCoopEnabled && IsRemotePlayer(record.SenderID);

        internal bool IsObservedMovementPresentationCurrent(
            ObservedMovementPresentation record) =>
            IsObservedMovementPresentationSelected(record) &&
            record.NativeLease != null && record.NativeLease.IsCurrent &&
            (record.Actor == null ||
             record.Actor.IsSameCurrentAdmissionAs(record.NativeLease.RemoteActor));

        private bool IsObservedMovementLocalTargetCurrent(
            ObservedMovementPresentation record,
            WorldGameObject player,
            MovementComponent movement) =>
            IsObservedMovementPresentationCurrent(record) &&
            record.NativeLease.IsLocalTargetCurrent(player, movement);

        internal ObservedMovementPresentation BeginObservedMovementPresentation(
            CSteamID senderID,
            CharacterActorContext expectedActor,
            bool follow)
        {
            // Refuse stale/foreign requests before retiring a valid current
            // presentation. Context objects are independently captured by the
            // resolver, so compare their exact canonical admission rather than
            // requiring managed-wrapper reference identity.
            ObservedMovementPresentation previous = observedMovementPresentation;
            if (!IsOnlineCoopEnabled || senderID == CSteamID.Nil ||
                !ObservedCutsceneMovement.CanCreate(senderID, expectedActor) ||
                !object.ReferenceEquals(observedMovementPresentation, previous))
            {
                return null;
            }

            bool carryWalkUp = previous != null && previous.WalkInProgress &&
                previous.SenderID == senderID;
            byte carriedFacing = previous?.WalkTargetFacing ?? 0;
            if (previous != null)
                EndObservedMovementPresentation(previous, "new observed presentation");
            if (carryWalkUp)
            {
                carriedWalkUpRecord = previous;
                carriedWalkUpFacing = carriedFacing;
                carriedWalkUpDeadline = Time.time + WALK_TIMEOUT_SEC;
                carriedWalkUpHoldUntil = 0f;
            }

            // Native cleanup can synchronously start another observer. Do not
            // overwrite that successor with this older Begin continuation.
            if (observedMovementPresentation != null)
                return null;

            SettleLockedLocalMovement();
            // The native stop may run a completion callback that starts
            // another observer; that one wins.
            if (observedMovementPresentation != null)
                return null;

            var record = new ObservedMovementPresentation(senderID, expectedActor);
            observedMovementPresentation = record;
            using (EnterObservedMovementScope(record))
            {
                record.FollowActive = follow;
                try
                {
                    ObservedCutsceneMovement lease =
                        ObservedCutsceneMovement.TryCreate(
                            senderID,
                            () => IsObservedMovementPresentationSelected(record),
                            expectedActor,
                            record);
                    if (!object.ReferenceEquals(observedMovementPresentation, record) ||
                        !record.Active)
                    {
                        lease?.Release();
                        return null;
                    }

                    if (lease == null ||
                        (expectedActor != null &&
                         !expectedActor.IsSameCurrentAdmissionAs(lease.RemoteActor)))
                    {
                        record.Active = false;
                        observedMovementPresentation = null;
                        lease?.Release();
                        return null;
                    }

                    record.Actor = lease.RemoteActor;
                    record.NativeLease = lease;
                    if (!IsObservedMovementPresentationCurrent(record))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer admission changed during begin");
                        return null;
                    }

                    if (follow)
                        record.FollowNextCheckTime = Time.time + 0.1f;
                    return record;
                }
                catch
                {
                    if (object.ReferenceEquals(observedMovementPresentation, record))
                    {
                        observedMovementPresentation = null;
                        record.Active = false;
                    }
                    record.NativeLease?.Release();
                    throw;
                }
            }
        }

        // Implemented in OnlineCoopManager.LockedMovementSettle.cs, which the
        // source-linked harnesses do not compile: stops a walk left over from
        // before the scene lock, so the game's own stop of it does not end the
        // walk-up or the follow.
        static partial void SettleLockedLocalMovement();

        // Implemented in OnlineCoopManager.LoweredSpeedRestore.cs, which the
        // source-linked harnesses do not compile: notes the speed the local
        // player had before a join walk or follow lowered it, so a walk or
        // follow that ends without its own restore still gives it back.
        partial void NoteLocalSpeedLowered(WorldGameObject player, float speedBefore);

        internal bool EndObservedMovementPresentation(
            ObservedMovementPresentation record,
            string reason)
        {
            if (record == null ||
                !object.ReferenceEquals(observedMovementPresentation, record))
            {
                return false;
            }

            // Detach before any native callback. A replacement gets a new record
            // and old scope projections remain pinned to this one.
            observedMovementPresentation = null;
            record.Active = false;
            using (EnterObservedMovementScope(record))
            {
                ObservedCutsceneMovement lease = record.NativeLease;
                WorldGameObject local = lease?.LocalPlayer;
                bool restoreOwnedMovement = lease == null;
                try
                {
                    restoreOwnedMovement = lease == null ||
                        lease.Release(retainCommandOwnership: true);
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneFollow] Observed movement lease release failed: {ex.Message}");
                }

                try
                {
                    bool canRestoreSpeeds = local != null && restoreOwnedMovement &&
                        observedMovementPresentation == null &&
                        object.ReferenceEquals(MainGame.me?.player, local) &&
                        (lease == null || lease.IsReleaseAuthorizationCurrent);
                    if (canRestoreSpeeds)
                    {
                        // Each PlayerData sink is independently callback-capable. A
                        // failed walk-speed restore must not skip an unrelated
                        // follow-speed cleanup; revalidate exact detached ownership
                        // before each later write.
                        try
                        {
                            RestoreCutsceneWalkSpeed(local);
                        }
                        catch (System.Exception ex)
                        {
                            CoopMod.Logger.LogWarning(
                                $"[CutsceneFollow] Walk-speed restoration failed: {ex.Message}");
                        }

                        if (observedMovementPresentation == null &&
                            object.ReferenceEquals(MainGame.me?.player, local) &&
                            (lease == null || lease.IsReleaseAuthorizationCurrent))
                        {
                            try
                            {
                                RestoreObservedFollowSpeed(local);
                            }
                            catch (System.Exception ex)
                            {
                                CoopMod.Logger.LogWarning(
                                    $"[CutsceneFollow] Follow-speed restoration failed: {ex.Message}");
                            }
                        }
                    }
                    else
                    {
                        record.WalkSpeedStored = false;
                        record.FollowSpeedStored = false;
                    }
                }
                finally
                {
                    lease?.CompleteRelease();
                }

                record.NativeLease = null;
                record.WalkInProgress = false;
                record.WalkFacingHoldUntil = 0f;
                record.WalkSpeedStored = false;
                record.FollowActive = false;
                record.FollowMoving = false;
                record.FollowMovementIssued = false;
                record.FollowNextCheckTime = 0f;
                record.FollowSpeedStored = false;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneFollow] Stopped observed movement ({reason})");
            }
            return true;
        }

        internal void EndAllObservedMovementPresentations(string reason)
        {
            ObservedMovementPresentation record = observedMovementPresentation;
            if (record != null)
                EndObservedMovementPresentation(record, reason);
        }

        internal ObservedMovementPresentation BeginObservedCutsceneFollow(
            CSteamID senderID,
            CharacterActorContext actor = null)
        {
            ObservedMovementPresentation record =
                BeginObservedMovementPresentation(senderID, actor, true);
            if (record != null)
            {
                CoopMod.Logger.LogInfo(
                    $"[CutsceneFollow] Local player will follow " +
                    $"{SteamFriends.GetFriendPersonaName(senderID)} for the observed cutscene");
            }
            return record;
        }

        internal bool EndObservedCutsceneFollow(
            ObservedMovementPresentation presentation,
            string reason) =>
            EndObservedMovementPresentation(presentation, reason);

        public void EndObservedCutsceneFollow(string reason) =>
            EndAllObservedMovementPresentations(reason);
        public void StartDeferredCutsceneWalk(CSteamID senderID, Vector3 diggerPos, byte facingByte)
        {
            ObservedMovementPresentation record =
                BeginObservedMovementPresentation(senderID, null, false);
            if (record != null)
                StartCutsceneWalkIgnoringInitialScope(record, diggerPos, facingByte);
        }

        internal ObservedMovementPresentation StartDeferredCutsceneWalk(
            CSteamID senderID,
            Vector3 diggerPos,
            byte facingByte,
            CharacterActorContext expectedActor)
        {
            ObservedMovementPresentation record =
                BeginObservedMovementPresentation(senderID, expectedActor, false);
            if (record == null ||
                !StartCutsceneWalkIgnoringInitialScope(record, diggerPos, facingByte))
            {
                if (record != null)
                    EndObservedMovementPresentation(record, "deferred cutscene walk could not start");
                return null;
            }
            return record;
        }

        public void StartLiveCutsceneJoinWalk(CSteamID senderID, Vector3 initiatorPos, byte facingByte)
        {
            ObservedMovementPresentation record = observedMovementPresentation;
            if (record == null || record.SenderID != senderID ||
                !IsObservedMovementPresentationCurrent(record))
                record = BeginObservedMovementPresentation(senderID, null, false);
            if (record != null)
                StartCutsceneWalkIgnoringInitialScope(record, initiatorPos, facingByte);
        }

        internal bool StartLiveCutsceneJoinWalk(
            ObservedMovementPresentation record,
            CSteamID senderID,
            Vector3 initiatorPos,
            byte facingByte)
        {
            return record != null && record.SenderID == senderID &&
                StartCutsceneWalkIgnoringInitialScope(record, initiatorPos, facingByte);
        }

        private bool StartCutsceneWalkIgnoringInitialScope(
            ObservedMovementPresentation record,
            Vector3 targetPos,
            byte facingByte)
        {
            if (record == null ||
                !object.ReferenceEquals(observedMovementPresentation, record) ||
                !IsObservedMovementPresentationCurrent(record))
                return false;

            using (EnterObservedMovementScope(record))
            {
                record.BypassNextCutsceneWalkScopeCheck = true;
                try
                {
                    OnCutsceneWalkToReceived(
                        record,
                        record.SenderID,
                        targetPos,
                        facingByte,
                        bypassScopeCheck: true);
                }
                finally
                {
                    if (object.ReferenceEquals(observedMovementPresentation, record))
                        record.BypassNextCutsceneWalkScopeCheck = false;
                }
            }
            return IsObservedMovementPresentationCurrent(record);
        }

        // Senders whose CutsceneWalkTo was refused in this session, so the refusal is logged once each.
        private readonly System.Collections.Generic.HashSet<ulong> refusedCutsceneWalkSenders =
            new System.Collections.Generic.HashSet<ulong>();

        // A walk may move the local character only for a sender that owns a cutscene session (selected,
        // pending or retained), its current observed presentation record, or an active observed NPC
        // interaction. Each of these is set only by that sender's own admitted frames.
        private bool CutsceneWalkSenderOwnsAuthority(CSteamID senderID, Vector3 diggerPos)
        {
            ObservedMovementPresentation current = observedMovementPresentation;
            if (current != null && current.SenderID == senderID &&
                IsObservedMovementPresentationCurrent(current))
                return true;
            if (NpcInteractionSyncPatches.RequiresObservedNpcMovementOwner(senderID))
                return true;
            if (CutsceneSyncPatches.HasRemoteCutsceneWalkOwner(senderID))
                return true;
            // The sender's own deferred cutscene has already completed at this origin (decision 37).
            return CutsceneSyncPatches.HasCompletedCutsceneWalkOwner(senderID, diggerPos);
        }

        private void OnCutsceneWalkToReceived(CSteamID senderID, Vector3 diggerPos, byte facingByte)
        {
            if (!IsOnlineCoopEnabled)
            {
                CoopMod.Logger.LogInfo("[CutsceneWalk] Ignoring CutsceneWalkTo \u2014 online coop not enabled");
                return;
            }

            if (!IsRemotePlayer(senderID))
            {
                CoopMod.Logger.LogInfo($"[CutsceneWalk] Ignoring CutsceneWalkTo from unknown sender {senderID}");
                return;
            }

            // The walk moves this peer's own character, so the sender must own the cutscene authority
            // that allows it. This is checked before any lease, deferral or movement, and a refusal moves
            // nothing.
            if (!CutsceneWalkSenderOwnsAuthority(senderID, diggerPos))
            {
                if (refusedCutsceneWalkSenders.Add(senderID.m_SteamID))
                    CoopMod.Logger.LogInfo($"[CutsceneWalk] Refused CutsceneWalkTo from {senderID}: " +
                        "no cutscene session, observed record or NPC interaction owned by this sender; nothing moved");
                return;
            }

            ObservedMovementPresentation record = observedMovementPresentation;
            bool hasCurrentRecord = record != null && record.SenderID == senderID &&
                IsObservedMovementPresentationCurrent(record);
            bool bypassScopeCheck = hasCurrentRecord &&
                record.BypassNextCutsceneWalkScopeCheck;
            if (!hasCurrentRecord && !ObservedCutsceneMovement.CanCreate(senderID, null))
                return;

            if (!bypassScopeCheck)
            {
                bool deferred = NpcInteractionSyncPatches.TryDeferCutsceneWalk(
                    senderID,
                    diggerPos,
                    facingByte);
                if (deferred ||
                    (hasCurrentRecord
                        ? !IsObservedMovementPresentationCurrent(record)
                        : !ObservedCutsceneMovement.CanCreate(senderID, null)))
                    return;

                bypassScopeCheck = NpcInteractionSyncPatches
                    .ShouldBypassCutsceneWalkScopeCheck();
                if (hasCurrentRecord
                        ? !IsObservedMovementPresentationCurrent(record)
                        : !ObservedCutsceneMovement.CanCreate(senderID, null))
                    return;

                if (!bypassScopeCheck &&
                    CutsceneSyncPatches.ShouldDeferCutsceneWalk(
                        senderID,
                        diggerPos,
                        facingByte))
                    return;
                if (hasCurrentRecord
                        ? !IsObservedMovementPresentationCurrent(record)
                        : !ObservedCutsceneMovement.CanCreate(senderID, null))
                    return;
            }

            if (!hasCurrentRecord)
                record = BeginObservedMovementPresentation(senderID, null, false);
            if (record == null)
                return;

            // An active NPC observer must retain the exact route token before
            // the native GoTo can invoke callbacks or the interaction can end.
            if (NpcInteractionSyncPatches.RequiresObservedNpcMovementOwner(senderID) &&
                !NpcInteractionSyncPatches.TryCaptureObservedNpcMovementPresentation(
                    senderID,
                    record))
            {
                // Refuse to issue an unowned route. If this callback just
                // created the manager record, release only that record; an
                // already-selected record belongs to its existing caller.
                if (!hasCurrentRecord)
                    EndObservedMovementPresentation(
                        record,
                        "active NPC presentation could not capture the exact walk token");
                return;
            }

            OnCutsceneWalkToReceived(
                record,
                senderID,
                diggerPos,
                facingByte,
                bypassScopeCheck);
        }

        private void OnCutsceneWalkToReceived(
            ObservedMovementPresentation record,
            CSteamID senderID,
            Vector3 diggerPos,
            byte facingByte,
            bool bypassScopeCheck)
        {
            if (record == null || record.SenderID != senderID ||
                !object.ReferenceEquals(observedMovementPresentation, record) ||
                !IsObservedMovementPresentationCurrent(record))
                return;

            using (EnterObservedMovementScope(record))
            {
                OnCutsceneWalkToReceivedCore(
                    record,
                    senderID,
                    diggerPos,
                    facingByte,
                    bypassScopeCheck);
            }
        }

        private void OnCutsceneWalkToReceivedCore(
            ObservedMovementPresentation record,
            CSteamID senderID,
            Vector3 diggerPos,
            byte facingByte,
            bool bypassScopeCheck)
        {
            if (!IsObservedMovementPresentationCurrent(record))
                return;

            var lp = record.NativeLease?.LocalPlayer;
            if (lp == null ||
                !IsObservedMovementLocalTargetCurrent(
                    record,
                    lp,
                    lp.components?.character))
            {
                CoopMod.Logger.LogWarning("[CutsceneWalk] No local player \u2014 cannot walk to cutscene");
                return;
            }

            if (bypassScopeCheck)
            {
                CoopMod.Logger.LogInfo("[CutsceneWalk] Bypassing initial scope check for active NPC replay/live cutscene join");
            }

            if (observedCutsceneFollowActive &&
                observedCutsceneMovement?.CanIssueRoute(new Vector2(diggerPos.x, diggerPos.y)) != true) return;
            if (!IsObservedMovementPresentationCurrent(record)) return;

            // Side offset: pick the side opposite the digger's facing so we don't stand in front of them
            // staring at the back of their head. For Up/Down facing, stand to the right.
            // For Left facing, stand to the right of digger; for Right facing, stand to the left.
            Direction facingDir = (Direction)facingByte;
            Vector3 sideOffset;
            switch (facingDir)
            {
                case Direction.Left:  sideOffset = new Vector3( WALK_SIDE_OFFSET, 0f, 0f); break;
                case Direction.Right: sideOffset = new Vector3(-WALK_SIDE_OFFSET, 0f, 0f); break;
                default:              sideOffset = new Vector3( WALK_SIDE_OFFSET, 0f, 0f); break;
            }

            walkTargetPos = diggerPos + sideOffset;
            walkTargetFacing = facingByte;
            walkStartTime = Time.time;
            walkStartDistance = Vector3.Distance(lp.transform.position, walkTargetPos);
            walkSpeedReassertLogged = false;

            float distanceToDigger = Vector3.Distance(lp.transform.position, diggerPos);
            float distanceToTarget = Vector3.Distance(lp.transform.position, walkTargetPos);
            CoopMod.Logger.LogInfo($"[CutsceneWalk] Received walk request from {SteamFriends.GetFriendPersonaName(senderID)}. " +
                                   $"diggerPos={diggerPos}, facing={facingDir}, target={walkTargetPos}, distToDigger={distanceToDigger:F1}, distToTarget={distanceToTarget:F1}");

            // FAST PATH: already standing at the spot beside the scene's player --
            // no need to walk, just face the right way. Anyone farther away walks
            // up beside that player, even from nearby (a live join starts within
            // CutsceneSyncPatches.LIVE_JOIN_DISTANCE, so a "near the digger" skip
            // left the joiner standing where they were).
            if (distanceToTarget <= WALK_ALREADY_THERE_DIST)
            {
                try
                {
                    CoopMod.Logger.LogInfo($"[CutsceneWalk] Local player already beside the scene's player ({distanceToTarget:F1} <= {WALK_ALREADY_THERE_DIST:F1} from the spot) -- skipping walk");
                // Even though we aren't driving a network walk, the cutscene's local FlowScript
                // may still move this player (e.g. walking alongside Gerry). control_enabled=false
                // during cutscenes makes the game force the Rigidbody2D to Static, which blocks that
                // scripted movement too. Apply the same Static->Kinematic workaround as the walk path
                // so the local script can actually move the player.
                MovementComponent nearMovement = lp.components?.character;
                if (observedCutsceneMovement?.BeginOwnedSetup() != true ||
                    !IsObservedMovementLocalTargetCurrent(record, lp, nearMovement))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed before near-path body setup");
                    return;
                }
                var skipBody = lp.GetComponent<Rigidbody2D>();
                if (!IsObservedMovementLocalTargetCurrent(record, lp, nearMovement))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during near-path body lookup");
                    return;
                }
                if (skipBody != null && skipBody.bodyType == RigidbodyType2D.Static)
                {
                    skipBody.bodyType = RigidbodyType2D.Kinematic;
                    CoopMod.Logger.LogInfo("[CutsceneWalk] Switched Rigidbody2D from Static to Kinematic (skip path) so the cutscene script can still move the local player");
                    if (!IsObservedMovementPresentationCurrent(record))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer ownership changed during near-path body setup");
                        return;
                    }
                }
                walkInProgress = false;
                ApplyWalkEndFacing(record, walkTargetFacing);
                if (!IsObservedMovementPresentationCurrent(record)) return;
                walkFacingHoldUntil = Time.time + WALK_FACING_HOLD_SEC;
                return;
                }
                catch (System.Exception ex)
                {
                    CoopMod.Logger.LogError($"[CutsceneWalk] Failed to prepare near-path presentation: {ex}");
                    EndObservedMovementPresentation(
                        record,
                        "near-path setup failed after partial mutation");
                    return;
                }
            }

            walkInProgress = true;
            try
            {
                var movement = lp.components?.character;
                if (movement == null)
                {
                    CoopMod.Logger.LogWarning("[CutsceneWalk] Local player has no MovementComponent \u2014 snapping instead of walking");
                    if (!IsObservedMovementLocalTargetCurrent(record, lp, null)) return;
                    lp.transform.position = walkTargetPos;
                    ApplyWalkEndFacing(record, walkTargetFacing);
                    if (!IsObservedMovementPresentationCurrent(record)) return;
                    walkInProgress = false;
                    return;
                }

                if (!IsObservedMovementLocalTargetCurrent(record, lp, movement)) return;
                if (observedCutsceneMovement?.BeginOwnedSetup() != true)
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed before walk setup");
                    return;
                }

                // CRITICAL: During cutscenes, control_enabled is false for the local player.
                // The game's UpdateBodyPhysics sets Rigidbody2D to Static when control_enabled=false
                // and movement_state=None, which BLOCKS any movement we try to drive. We need to
                // force the body to Kinematic so MovementComponent.GoTo can actually move us.
                // (Same workaround used in LocalCoopCutsceneFollower for split-screen cutscenes.)
                var body = lp.GetComponent<Rigidbody2D>();
                if (body != null && body.bodyType == RigidbodyType2D.Static)
                {
                    body.bodyType = RigidbodyType2D.Kinematic;
                    CoopMod.Logger.LogInfo("[CutsceneWalk] Switched Rigidbody2D from Static to Kinematic so the cutscene-disabled player can walk");
                    if (!IsObservedMovementPresentationCurrent(record))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer ownership changed during body setup");
                        return;
                    }
                }

                // Slow the player to cinematic walk speed so they walk (not run) over.
                // We DO NOT use with_cinematic=true on GoTo because that calls CameraTools.PlayCinematics
                // which would yank the camera off the digger and ruin the cutscene framing.
                if (lp.data != null && !walkSpeedStored)
                {
                    float currentSpeed = lp.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
                    if (!IsObservedMovementLocalTargetCurrent(record, lp, movement)) return;
                    walkOriginalSpeed = Mathf.Max(currentSpeed, LazyConsts.PLAYER_SPEED);
                    walkSpeedStored = true;
                    NoteLocalSpeedLowered(lp, currentSpeed);
                    lp.data.SetParam("speed", CUTSCENE_WALK_SPEED);
                    if (!IsObservedMovementLocalTargetCurrent(record, lp, movement))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer ownership changed during walk speed setup");
                        return;
                    }
                    CoopMod.Logger.LogInfo($"[CutsceneWalk] Stored speed={walkOriginalSpeed}, set walk speed to {CUTSCENE_WALK_SPEED}");
                }

                // Use A* pathfinding so the player respects collisions / nav mesh.
                // from_script=true so the cutscene's control_enabled=false doesn't reject the command.
                ObservedCutsceneMovement lease = observedCutsceneMovement;
                if (lease == null || !lease.TryBeginCommand(
                        ObservedNativeMovementCommandKind.GoTo,
                        out ObservedNativeMovementCommandScope commandScope))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer native GoTo command was not authorized");
                    return;
                }
                if (!lease.BeginRouteDispatch())
                {
                    commandScope.Dispose();
                    EndObservedMovementPresentation(
                        record,
                        "observer GoTo dispatch lost its exact owner");
                    return;
                }

                using (commandScope)
                {
                    movement.GoTo(new Vector2(walkTargetPos.x, walkTargetPos.y), false, null, null,
                                  false, MovementComponent.GoToMethod.AStar, "", null, true, null);
                }
                if (!commandScope.IsCurrent || !lease.RecordRoute(commandScope) ||
                    !IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during native GoTo");
                    return;
                }
                CoopMod.Logger.LogInfo($"[CutsceneWalk] MovementComponent.GoTo dispatched to {walkTargetPos}");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogError($"[CutsceneWalk] Failed to start walk: {ex}");
                EndObservedMovementPresentation(
                    record,
                    "native GoTo setup failed after partial mutation");
            }
        }

        /// <summary>
        /// Polled from LateUpdate -- snaps facing once the player arrives or times out.
        /// The cutscene script runs in parallel and may take over movement at any point;
        /// that's fine, we just stop driving the walk when arrival/timeout fires.
        /// </summary>
        private void TickCutsceneWalk()
        {
            TickCarriedWalkUpFacing();
            ObservedMovementPresentation record = observedMovementPresentation;
            if (record == null)
                return;
            if (!IsObservedMovementPresentationCurrent(record))
            {
                EndObservedMovementPresentation(record, "observer actor/session/world changed");
                return;
            }

            using (EnterObservedMovementScope(record))
            {
                if (!IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(record, "observer changed before walk tick");
                    return;
                }
                TickCutsceneWalk(record);
            }
        }

        private void TickCutsceneWalk(ObservedMovementPresentation record)
        {
            if (!IsObservedMovementPresentationCurrent(record))
            {
                EndObservedMovementPresentation(record, "observer changed during walk tick");
                return;
            }
            if (observedCutsceneMovement?.RecoveryPending == true) return;
            if (observedCutsceneMovement != null && !observedCutsceneMovement.OwnsRoute &&
                MainGame.me?.player?.components?.character?.movement_state != MovementComponent.MovementState.None)
            {
                if (!IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(record, "observer changed during route check");
                    return;
                }
                walkFacingHoldUntil = 0f;
            }
            // Keep stamping facing for a short window after arrival — even if walk already ended —
            // so the dialogue cutscene's DialogueActor can't pull us into a different direction.
            if (!walkInProgress && walkFacingHoldUntil > 0f && Time.time < walkFacingHoldUntil)
            {
                ApplyWalkEndFacing(record, walkTargetFacing);
                if (!IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(record, "observer changed during facing hold");
                    return;
                }
            }
            else if (!walkInProgress && walkFacingHoldUntil > 0f)
            {
                walkFacingHoldUntil = 0f;
            }

            if (!walkInProgress) return;

            var lp = MainGame.me?.player;
            if (lp == null ||
                !IsObservedMovementLocalTargetCurrent(record, lp, lp.components?.character))
            {
                EndObservedMovementPresentation(record, "local player changed before walk tick");
                return;
            }

            float elapsed = Time.time - walkStartTime;
            float dist = Vector3.Distance(lp.transform.position, walkTargetPos);

            // Detect "walk actually finished" via MovementComponent state, not just distance.
            // Pathfinder may route around obstacles and stop far from our target point; when
            // that happens the distance check never fires and the walker sits there (still facing
            // whatever direction MovementComponent last set) until WALK_TIMEOUT_SEC elapses —
            // which is exactly the "waits numerous seconds before facing" symptom.
            // A brief grace period lets the walk actually start before we start listening for
            // movement_state == None (otherwise we'd immediately think we're done on frame 1).
            var character = lp.components?.character;
            bool movementStopped = false;
            if (character != null && elapsed > 0.25f)
            {
                try
                {
                    var ms = character.movement_state;
                    movementStopped = (ms == MovementComponent.MovementState.None);
                }
                catch { }
            }

            bool arrived = dist <= WALK_ARRIVAL_DIST;
            bool timedOut = elapsed >= WALK_TIMEOUT_SEC;

            if (observedCutsceneMovement != null && !observedCutsceneMovement.OwnsRoute &&
                character != null && character.movement_state != MovementComponent.MovementState.None)
            {
                // Another local native script replaced our callback. It owns
                // movement, speed and facing now, even within the same cutscene.
                walkInProgress = false;
                walkFacingHoldUntil = 0f;
                walkSpeedStored = false;
                return;
            }
            if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
            {
                EndObservedMovementPresentation(record, "local target changed during walk tick");
                return;
            }

            // The join walk is a cutscene walk: it keeps the walking speed for
            // its whole length, even if something resets the player's speed.
            if (walkSpeedStored && lp.data != null && !arrived && !timedOut && !movementStopped)
            {
                float walkSpeedNow = lp.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
                if (Mathf.Abs(walkSpeedNow - CUTSCENE_WALK_SPEED) > 0.01f)
                {
                    lp.data.SetParam("speed", CUTSCENE_WALK_SPEED);
                    if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
                    {
                        EndObservedMovementPresentation(record, "observer changed during walk speed hold");
                        return;
                    }
                    if (!walkSpeedReassertLogged)
                    {
                        walkSpeedReassertLogged = true;
                        CoopMod.Logger.LogWarning(
                            $"[CutsceneWalk] Walk speed changed to {walkSpeedNow:F2} during the join walk; set back to {CUTSCENE_WALK_SPEED:F2}");
                    }
                }
            }

            if (arrived || timedOut || movementStopped)
            {
                float averageUnits = elapsed > 0.01f
                    ? (walkStartDistance - dist) / elapsed / 96f
                    : 0f;
                float speedAtEnd = lp.data != null
                    ? lp.data.GetParam("speed", LazyConsts.PLAYER_SPEED)
                    : 0f;
                CoopMod.Logger.LogInfo($"[CutsceneWalk] Walk finished (arrived={arrived}, stopped={movementStopped}, timedOut={timedOut}, dist={dist:F1}, elapsed={elapsed:F1}, average={averageUnits:F2} units/s, speed={speedAtEnd:F2}). Snapping facing.");
                ObservedCutsceneMovement lease = observedCutsceneMovement;
                if (lease != null && lease.OwnsRoute)
                {
                    if (!lease.TryBeginCommand(
                            ObservedNativeMovementCommandKind.StopMovement,
                            out ObservedNativeMovementCommandScope stopScope))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer StopMovement cleanup was not authorized");
                        return;
                    }

                    bool stopThrew = false;
                    try
                    {
                        using (stopScope)
                            character.StopMovement();
                    }
                    catch (System.Exception ex)
                    {
                        stopThrew = true;
                        CoopMod.Logger.LogWarning(
                            $"[CutsceneWalk] Native StopMovement threw: {ex.Message}");
                    }
                    if (!stopScope.IsCurrent ||
                        stopThrew &&
                            (character.movement_state != MovementComponent.MovementState.None ||
                             lease.OwnsRoute) ||
                        !lease.RecordCommandScope(
                            stopScope,
                            ObservedNativeMovementCommandKind.StopMovement))
                    {
                        EndObservedMovementPresentation(
                            record,
                            "observer ownership changed during StopMovement");
                        return;
                    }
                }

                if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
                {
                    EndObservedMovementPresentation(record, "observer changed during StopMovement");
                    return;
                }

                if (!RestoreCutsceneWalkSpeed(lp) ||
                    !IsObservedMovementLocalTargetCurrent(record, lp, character) ||
                    lease != null && !lease.IsCurrent)
                {
                    EndObservedMovementPresentation(record, "observer changed during speed restore");
                    return;
                }

                ApplyWalkEndFacing(record, walkTargetFacing);
                if (!IsObservedMovementLocalTargetCurrent(record, lp, character) ||
                    lease != null && !lease.IsCurrent)
                {
                    EndObservedMovementPresentation(record, "observer changed during walk facing");
                    return;
                }
                walkFacingHoldUntil = Time.time + WALK_FACING_HOLD_SEC;
                walkInProgress = false;
            }
        }

        private void TickObservedCutsceneFollow()
        {
            ObservedMovementPresentation record = observedMovementPresentation;
            if (record == null)
                return;
            if (!IsObservedMovementPresentationCurrent(record))
            {
                EndObservedMovementPresentation(record, "remote actor/session/world changed before follow tick");
                return;
            }

            using (EnterObservedMovementScope(record))
            {
                if (!IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(record, "observer changed before follow tick");
                    return;
                }
                TickObservedCutsceneFollow(record);
            }
        }

        private void TickObservedCutsceneFollow(ObservedMovementPresentation record)
        {
            if (!observedCutsceneFollowActive || walkInProgress || Time.time < observedFollowNextCheckTime)
            {
                return;
            }

            observedFollowNextCheckTime = Time.time + OBSERVED_FOLLOW_CHECK_INTERVAL;

            if (!IsObservedMovementPresentationCurrent(record) ||
                observedCutsceneMovement?.RemotePlayer == null)
            {
                EndObservedMovementPresentation(record, "remote player changed");
                return;
            }

            var lp = record.NativeLease?.LocalPlayer;
            var remote = record.NativeLease?.RemotePlayer;
            if (lp == null || remote == null)
            {
                return;
            }

            Vector3 localPos = lp.transform.position;
            Vector3 remotePos = remote.transform.position;
            float distance = Vector2.Distance(localPos, remotePos);

            var character = lp.components?.character;
            if (character == null ||
                !IsObservedMovementLocalTargetCurrent(record, lp, character))
            {
                EndObservedMovementPresentation(record, "local movement target changed during follow tick");
                return;
            }

            if (observedFollowMoving && character.movement_state == MovementComponent.MovementState.None)
            {
                observedFollowMoving = false;
            }
            if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
            {
                EndObservedMovementPresentation(record, "local target changed during follow state read");
                return;
            }

            if (observedFollowMoving && !observedCutsceneMovement.OwnsRoute)
            {
                observedFollowMoving = false;
                observedFollowSpeedStored = false;
                return;
            }

            if (observedFollowMoving)
            {
                ApplyObservedFollowSpeed(lp, distance);
                if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
                    EndObservedMovementPresentation(record, "observer changed during follow speed update");
                return;
            }

            if (distance > OBSERVED_FOLLOW_START_DISTANCE &&
                observedCutsceneMovement.CanIssueRoute(new Vector2(remotePos.x, remotePos.y)))
            {
                MoveLocalPlayerForObservedCutscene(record, remote, distance);
                return;
            }

            MirrorObservedPlayerFacing(record, lp, remote);
        }

        // Same file: standing beside the scene's player, the follower turns
        // the way that player faces.
        partial void MirrorObservedPlayerFacing(
            ObservedMovementPresentation record, WorldGameObject lp, WorldGameObject remote);

        private void MoveLocalPlayerForObservedCutscene(
            ObservedMovementPresentation record,
            WorldGameObject remote,
            float distanceToRemote)
        {
            var lp = record?.NativeLease?.LocalPlayer;
            var character = lp?.components?.character;
            if (lp == null || character == null || remote == null ||
                !IsObservedMovementLocalTargetCurrent(record, lp, character) ||
                !object.ReferenceEquals(record.NativeLease.RemotePlayer, remote))
            {
                return;
            }

            ObservedCutsceneMovement lease = record.NativeLease;
            try
            {
            if (!lease.BeginOwnedSetup())
            {
                EndObservedMovementPresentation(
                    record,
                    "observer ownership changed before follow setup");
                return;
            }

            var body = lp.GetComponent<Rigidbody2D>();
            if (body != null && body.bodyType == RigidbodyType2D.Static)
            {
                body.bodyType = RigidbodyType2D.Kinematic;
                if (!IsObservedMovementPresentationCurrent(record))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during follow body setup");
                    return;
                }
            }

            if (lp.data != null && !observedFollowSpeedStored)
            {
                observedFollowOriginalSpeed = lp.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
                if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during follow speed read");
                    return;
                }
                observedFollowSpeedStored = true;
                NoteLocalSpeedLowered(lp, observedFollowOriginalSpeed);
            }
            ApplyObservedFollowSpeed(lp, distanceToRemote);
            if (!IsObservedMovementLocalTargetCurrent(record, lp, character))
            {
                EndObservedMovementPresentation(
                    record,
                    "observer ownership changed during follow speed setup");
                return;
            }

            // Following movement owns facing now; stop the initial walk's facing hold from
            // forcing a cardinal direction while the player is moving down the road.
            walkFacingHoldUntil = 0f;

                if (!lease.TryBeginCommand(
                        ObservedNativeMovementCommandKind.FollowTarget,
                        out ObservedNativeMovementCommandScope commandScope))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer native FollowTarget command was not authorized");
                    return;
                }
                if (!lease.BeginRouteDispatch())
                {
                    commandScope.Dispose();
                    EndObservedMovementPresentation(
                        record,
                        "observer FollowTarget dispatch lost its exact owner");
                    return;
                }

                using (commandScope)
                {
                    character.FollowTarget(
                        remote.transform,
                        OBSERVED_FOLLOW_DISTANCE / 96f,
                        () => OnObservedFollowMoveComplete(record),
                        false,
                        "");
                }
                if (!commandScope.IsCurrent || !lease.RecordRoute(commandScope) ||
                    !IsObservedMovementLocalTargetCurrent(record, lp, character) ||
                    !object.ReferenceEquals(record.NativeLease.RemotePlayer, remote))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during native FollowTarget");
                    return;
                }

                // FollowTarget does not set this flag (unlike GoTo(..., from_script: true)).
                // Without it, BaseCharacterComponent.UpdatePlayer processes local input while
                // the player is cutscene-locked; ProcessWork then cancels every Following state
                // because the Work key is not held.
                if (!commandScope.IsCurrent ||
                    !IsObservedMovementLocalTargetCurrent(record, lp, character))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed before follow flag setup");
                    return;
                }
                character.player_controlled_by_script = true;
                if (!commandScope.IsCurrent ||
                    !IsObservedMovementLocalTargetCurrent(record, lp, character))
                {
                    EndObservedMovementPresentation(
                        record,
                        "observer ownership changed during follow flag setup");
                    return;
                }
                observedFollowMoving = true;
                observedFollowMovementIssued = true;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneFollow] Following live remote target " +
                    $"(distance={distanceToRemote / 96f:F1} units, desired={OBSERVED_FOLLOW_DISTANCE / 96f:F1})");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneFollow] Failed to dispatch follow movement: {ex.Message}");
                EndObservedMovementPresentation(
                    record,
                    "native FollowTarget setup failed after partial mutation");
            }
        }

        private void OnObservedFollowMoveComplete(ObservedMovementPresentation record)
        {
            if (!IsObservedMovementPresentationCurrent(record))
                return;
            using (EnterObservedMovementScope(record))
                observedFollowMoving = false;
        }

        private void ApplyObservedFollowSpeed(WorldGameObject player, float distanceToRemote)
        {
            if (player?.data == null)
            {
                return;
            }

            float currentSpeed = player.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
            bool alreadyCatchingUp = Mathf.Abs(currentSpeed - OBSERVED_FOLLOW_CATCH_UP_SPEED) <= 0.01f;
            float desiredSpeed = alreadyCatchingUp
                ? (distanceToRemote > OBSERVED_FOLLOW_CATCH_UP_END_DISTANCE
                    ? OBSERVED_FOLLOW_CATCH_UP_SPEED
                    : OBSERVED_FOLLOW_CRUISE_SPEED)
                : (distanceToRemote > OBSERVED_FOLLOW_CATCH_UP_START_DISTANCE
                    ? OBSERVED_FOLLOW_CATCH_UP_SPEED
                    : OBSERVED_FOLLOW_CRUISE_SPEED);
            if (Mathf.Abs(currentSpeed - desiredSpeed) > 0.01f)
            {
                ObservedMovementPresentation record = ObservedMovementState;
                MovementComponent movement = player.components?.character;
                if (record == null ||
                    !IsObservedMovementLocalTargetCurrent(record, player, movement))
                    return;
                player.data.SetParam("speed", desiredSpeed);
                if (!IsObservedMovementLocalTargetCurrent(record, player, movement))
                    return;
                CoopMod.Logger.LogInfo(
                    $"[CutsceneFollow] Follow speed {currentSpeed:F1} -> {desiredSpeed:F1} " +
                    $"at {distanceToRemote / 96f:F1} units");
            }
        }

        private bool IsObservedMovementSpeedWriteTargetCurrent(
            ObservedMovementPresentation record,
            WorldGameObject player,
            MovementComponent movement) =>
            record != null && player != null && movement != null &&
            object.ReferenceEquals(MainGame.me?.player, player) &&
            (IsObservedMovementLocalTargetCurrent(record, player, movement) ||
             record.NativeLease?.IsReleaseTargetCurrent(player, movement) == true);

        private bool RestoreObservedFollowSpeed(WorldGameObject player)
        {
            if (!observedFollowSpeedStored)
            {
                return true;
            }

            WorldGameObject targetPlayer = player ?? MainGame.me?.player;
            ObservedMovementPresentation record = ObservedMovementState;
            MovementComponent movement = targetPlayer?.components?.character;
            if (targetPlayer?.data == null ||
                !IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
            {
                return false;
            }

            float currentSpeed = targetPlayer.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
            if (!IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
                return false;
            if (Mathf.Abs(currentSpeed - OBSERVED_FOLLOW_CRUISE_SPEED) <= 0.01f ||
                Mathf.Abs(currentSpeed - OBSERVED_FOLLOW_CATCH_UP_SPEED) <= 0.01f)
            {
                targetPlayer.data.SetParam("speed", observedFollowOriginalSpeed);
                if (!IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
                    return false;
            }

            observedFollowSpeedStored = false;
            return true;
        }

        private bool RestoreCutsceneWalkSpeed(WorldGameObject player)
        {
            if (!walkSpeedStored)
                return true;

            WorldGameObject targetPlayer = player ?? MainGame.me?.player;
            ObservedMovementPresentation record = ObservedMovementState;
            MovementComponent movement = targetPlayer?.components?.character;
            if (targetPlayer?.data == null ||
                !IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
            {
                return false;
            }

            float currentSpeed = targetPlayer.data.GetParam("speed", LazyConsts.PLAYER_SPEED);
            if (!IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
                return false;
            if (Mathf.Abs(currentSpeed - CUTSCENE_WALK_SPEED) <= 0.01f)
            {
                float restoredSpeed = walkOriginalSpeed > CUTSCENE_WALK_SPEED + 0.05f
                    ? walkOriginalSpeed
                    : LazyConsts.PLAYER_SPEED;
                targetPlayer.data.SetParam("speed", restoredSpeed);
                if (!IsObservedMovementSpeedWriteTargetCurrent(record, targetPlayer, movement))
                    return false;
                CoopMod.Logger.LogInfo($"[CutsceneWalk] Restored original speed={restoredSpeed}");
            }

            walkSpeedStored = false;
            return true;
        }

        // A participant in a remote NPC conversation faces that NPC from where it stands; any other
        // observer takes the facing the walk request carried (the runner's facing when it started).
        private static void ApplyWalkEndFacing(ObservedMovementPresentation record, byte facingByte)
        {
            bool faced = false;
            FaceObservedConversationNpc(record, ref faced);
            if (!faced) ApplyFacingToLocalPlayer(facingByte);
        }

        // OnlineCoopManager.WalkEndFacing.cs. A build that does not link the NPC interaction lane leaves it out,
        // and the walk takes the facing it carried.
        static partial void FaceObservedConversationNpc(ObservedMovementPresentation record, ref bool faced);

        /// <summary>A turn sent by the running scene replaces the walk's facing hold.</summary>
        internal void EndObservedWalkFacingHold()
        {
            walkFacingHoldUntil = 0f;
            carriedWalkUpRecord = null;
        }

        // Turns the observer once the game finishes a walk-up whose tracking a replacing presentation ended, then
        // holds that facing like a tracked walk-up does. A new walk-up of the current presentation, a scene turn
        // (EndObservedWalkFacingHold), regained control or the walk timeout drops it.
        private void TickCarriedWalkUpFacing()
        {
            ObservedMovementPresentation carried = carriedWalkUpRecord;
            if (carried == null)
                return;

            ObservedMovementPresentation current = observedMovementPresentation;
            WorldGameObject local = MainGame.me?.player;
            BaseCharacterComponent character = local?.components?.character;
            if (!IsOnlineCoopEnabled || !IsRemotePlayer(carried.SenderID) || character == null ||
                MainGame.me?.player_char?.control_enabled != false ||
                (current != null && current.Active && current.WalkInProgress) ||
                (carriedWalkUpHoldUntil <= 0f && Time.time > carriedWalkUpDeadline) ||
                (carriedWalkUpHoldUntil > 0f && Time.time > carriedWalkUpHoldUntil))
            {
                carriedWalkUpRecord = null;
                return;
            }

            if (carriedWalkUpHoldUntil <= 0f)
            {
                // The game is still walking the replaced route.
                if (character.movement_state != MovementComponent.MovementState.None)
                    return;
                carriedWalkUpHoldUntil = Time.time + WALK_FACING_HOLD_SEC;
                CoopMod.Logger.LogInfo(
                    "[CutsceneWalk] Walk-up finished after the scene's start replaced its tracking; facing the scene");
            }

            ApplyWalkEndFacing(carried, carriedWalkUpFacing);
        }

        private static void ApplyFacingToLocalPlayer(byte facingByte)
        {
            try
            {
                var character = MainGame.me?.player_char;
                if (character == null) return;

                Direction dir = (Direction)facingByte;
                if (dir == Direction.None || dir == Direction.IgnoreDirection || dir == Direction.ToPlayer)
                {
                    CoopMod.Logger.LogInfo($"[CutsceneWalk] Skipping facing -- non-cardinal direction {dir}");
                    return;
                }

                // LookAt drives ProcessDirection -> SetDirectionVectorForAnimator,
                // which updates the animator floats AND _anim_direction together. This is
                // much more durable than stamping the private field via reflection (the
                // animator would otherwise revert on its next blend update).
                character.LookAt(dir);
                CoopMod.Logger.LogDebug($"[CutsceneWalk] LookAt({dir}) applied to local player");
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning($"[CutsceneWalk] Failed to set facing: {ex.Message}");
            }
        }
    }
}
