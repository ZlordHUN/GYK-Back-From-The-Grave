using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CutsceneSyncPatches
    {
        internal enum RemoteCutsceneCompletionAttempt : byte
        {
            Completed = 0,
            Deferred = 1,
            Stale = 2
        }

        private static RetainedCutsceneSessionRuntime retainedRemoteCutscenes;
        private static RetainedRemoteCutsceneHubStore retainedRemoteCutsceneHubStore;
        private static RetainedCutsceneSessionReceiver retainedRemoteCutsceneReceiver;
        private static readonly RetainedCutsceneCompletionQueue
            pendingRemoteCutsceneCompletions =
                new RetainedCutsceneCompletionQueue();

        /// <summary>
        /// The retained remote cutscene store as the shared release hub sees it.
        /// A departure, the epoch change, the lobby exit and a Single-mode scene
        /// load reach the holdings through here. When a release discards the
        /// record that drives the active presentation, the presentation pointer
        /// is cleared and that exact presentation ends, whatever the reason, so
        /// the rejoiner's first presentation starts clean. Only a departure or a
        /// changed admission may then promote the next retained cutscene. The
        /// local player's own lobby exit does not wait for this release: it ends
        /// the presentation first, from <c>LeaveLobby</c>, while the local actor
        /// is still bound (see <c>EndObservedPresentationForLobbyExit</c>).
        /// </summary>
        private sealed class RetainedRemoteCutsceneHubStore : IPeerSessionRecords
        {
            private readonly RetainedCutsceneSessionRuntime runtime;

            internal RetainedRemoteCutsceneHubStore(RetainedCutsceneSessionRuntime runtime)
            {
                this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
            }

            public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
            {
                int released = ClearReleasedPresentation(runtime.ReleasePeer(steamId, reason), reason);
                // The camera records of the same peer go with it. Only a departure
                // also ends that peer's native camera lease.
                observerCameraLeaseOwner?.ReleaseSteamPeerRecords(
                    steamId,
                    reason == PeerRecordReleaseReason.PeerLeft,
                    reason.ToString());
                return released;
            }

            public int ReleaseAll(PeerRecordReleaseReason reason)
            {
                int released = ClearReleasedPresentation(runtime.ReleaseAll(reason), reason);
                observerCameraLeaseOwner?.ReleaseAllPeerRecords(reason.ToString());
                return released;
            }

            public int ReleaseStale(
                Func<PeerSessionKey, bool> isCurrent,
                PeerRecordReleaseReason reason)
            {
                int released = ClearReleasedPresentation(runtime.ReleaseStale(isCurrent, reason), reason);
                // A camera record whose actor admission cannot be read as the
                // current one is released too (fail closed).
                observerCameraLeaseOwner?.ReleaseStalePeerRecords(
                    admission => admission is CharacterActorContext context &&
                                 PeerSessionKeyActorExtensions.TryFromActor(
                                     context,
                                     out PeerSessionKey key) &&
                                 isCurrent(key),
                    reason == PeerRecordReleaseReason.PeerLeft,
                    reason.ToString());
                return released;
            }

            private static int ClearReleasedPresentation(
                int released,
                PeerRecordReleaseReason reason)
            {
                RemoteCutsceneSession active = remoteCutsceneSession;
                if (active?.Holding != null && active.Holding.IsReleased)
                {
                    remoteCutsceneSession = null;
                    // Every terminal reason ends the presentation the released
                    // record drove. A departure releases only the departed owner's
                    // records; a session boundary (the lobby exit, the epoch change,
                    // a Single-mode scene load) releases all of them. Either way the
                    // observer's camera, movement and control must not stay with a
                    // presentation whose record is gone.
                    EndObservedPresentationOfReleasedRecord(active, reason);
                }
                return released;
            }

            /// <summary>
            /// Ends the observer's presentation of a cutscene whose record was
            /// released. It takes the same exact termination a timed-out or
            /// cancelled presentation takes: the mirrored engines and movement end,
            /// the camera and control leases return to the observer. It does not
            /// finalize the cutscene, so the observer's own story state, completion
            /// records and completion broadcasts are untouched. Only a departure or
            /// a changed admission leaves other owners' records standing, so only
            /// those may promote the next retained cutscene; a session boundary
            /// releases everything, and no new presentation starts while it ends.
            /// </summary>
            private static void EndObservedPresentationOfReleasedRecord(
                RemoteCutsceneSession session,
                PeerRecordReleaseReason reason)
            {
                TerminateExactPresentationSafely(
                    session,
                    reason == PeerRecordReleaseReason.PeerLeft
                        ? "remote cutscene owner left"
                        : "remote cutscene released (" + reason + ")",
                    restoreControls: true,
                    CreateRemoteCutscenePresentationHooks(),
                    promoteNext:
                        reason == PeerRecordReleaseReason.PeerLeft ||
                        reason == PeerRecordReleaseReason.AdmissionChanged);
            }
        }

        /// <summary>
        /// A cleanup callback may install a successor presentation while the
        /// presentation being ended is torn down. The lobby exit ends such a
        /// successor too, up to this many in a row; anything past the bound is
        /// left to the hub release that follows, which detaches it.
        /// </summary>
        private const int MaxLobbyExitTerminations = 8;

        /// <summary>
        /// The local player is leaving the lobby while watching another player's
        /// cutscene: end that exact presentation. The camera, the movement and the
        /// control return to this player, and no completion or story effect is
        /// produced. No other retained cutscene starts.
        ///
        /// This must run before the lobby session is cleared. Clearing the session
        /// ends the local actor before the hub releases the retained records, and
        /// the control restore is bound to that actor, so a hub release that came
        /// first would find nothing to restore the control with. This entry is
        /// therefore the only place the control returns on a lobby exit: whatever
        /// is still held after it (nothing, unless a cleanup callback keeps
        /// installing successors past the bound) is only detached by the hub
        /// release that follows.
        ///
        /// A presentation that a cleanup callback installs while the first one
        /// ends is ended here too, with the same reason and without promotion, so
        /// no presentation outlives the call holding the camera or the control.
        /// The hub release that follows, and <c>Disable</c>, find the pointer
        /// already cleared and end nothing a second time.
        ///
        /// It never throws: a failing restore is reported and the teardown goes on.
        /// </summary>
        internal static bool EndObservedPresentationForLobbyExit(string reason)
        {
            RemoteCutsceneSession active = remoteCutsceneSession;
            if (active == null)
                return false;

            RemoteCutscenePresentationHooks hooks = null;
            bool ended = false;
            try
            {
                hooks = CreateRemoteCutscenePresentationHooks();
                string why = "lobby exit (" +
                    (string.IsNullOrEmpty(reason) ? "unspecified" : reason) + ")";
                for (int i = 0; i < MaxLobbyExitTerminations && active != null; i++)
                {
                    TerminateExactPresentationSafely(
                        active,
                        why,
                        restoreControls: true,
                        hooks,
                        promoteNext: false);
                    ended = true;
                    RemoteCutsceneSession next = remoteCutsceneSession;
                    active = ReferenceEquals(next, active) ? null : next;
                }
            }
            catch (Exception ex)
            {
                ReportPresentationFailure(hooks, ex);
            }

            return ended;
        }

        private static RetainedCutsceneSessionRuntime EnsureRetainedRemoteCutscenes()
        {
            if (retainedRemoteCutscenes != null)
                return retainedRemoteCutscenes;

            retainedRemoteCutscenes = new RetainedCutsceneSessionRuntime(
                actor => actor is CharacterActorContext context &&
                         PeerSessionKeyActorExtensions.TryFromActor(
                             context,
                             out PeerSessionKey owner)
                    ? owner
                    : default(PeerSessionKey),
                IsRemoteCutsceneActorCurrent,
                (left, right) => left is CharacterActorContext leftContext &&
                                 right is CharacterActorContext rightContext &&
                                 leftContext.IsSameCurrentAdmissionAs(rightContext),
                IsRemoteCutsceneWorldCurrent,
                AreSameRemoteCutsceneOrigin);
            retainedRemoteCutsceneHubStore =
                new RetainedRemoteCutsceneHubStore(retainedRemoteCutscenes);
            // Holdings refer to the world they were received in, so a
            // Single-mode scene load releases them with the world root.
            PeerSessionReleaseHub.Shared.Register(
                retainedRemoteCutsceneHubStore,
                PeerRecordScope.WorldRoot);
            return retainedRemoteCutscenes;
        }

        private static RetainedCutsceneSessionReceiver EnsureRemoteCutsceneReceiver()
        {
            if (retainedRemoteCutsceneReceiver != null)
                return retainedRemoteCutsceneReceiver;

            RetainedCutsceneSessionRuntime runtime = EnsureRetainedRemoteCutscenes();
            retainedRemoteCutsceneReceiver = new RetainedCutsceneSessionReceiver(
                runtime,
                steamId => TryCaptureRemoteActor(
                        new CSteamID(steamId),
                        "retained remote cutscene receiver",
                        out CharacterActorContext actor)
                    ? actor
                    : null,
                () => TryCaptureRemoteCutsceneWorld(
                        out object worldNamespace,
                        out ulong worldGeneration)
                    ? new RetainedCutsceneWorldIdentity(
                        worldNamespace,
                        worldGeneration)
                    : null,
                (scriptName, origin, zone) =>
                    origin is Vector3 position &&
                    IsRemoteCutsceneTargetAllowed(
                        scriptName,
                        position,
                        zone),
                StoryCatalogRuntime.RequiresLobbyHostExecution,
                steamId => IsLobbyHostSender(new CSteamID(steamId)),
                (steamId, scriptName, origin, zone, runId, actor) =>
                    actor is CharacterActorContext context &&
                    origin is Vector3 position &&
                    WasDeferredCutsceneCompleted(
                        new CSteamID(steamId),
                        context,
                        scriptName,
                        position,
                        zone,
                        runId),
                (steamId, scriptName) =>
                    GraveyardKeeperCoop.Multiplayer.SceneStartApprovalGate.IsApprovedSceneRunner(
                        steamId,
                        StoryCatalogRuntime.CopyKeyOf(scriptName)),
                (steamId, scriptName, admitted) =>
                    GraveyardKeeperCoop.Multiplayer.SceneStartApprovalGate.NoteGuestAnnounce(
                        steamId,
                        StoryCatalogRuntime.CopyKeyOf(scriptName),
                        admitted,
                        OnlineCoopManager.Instance?.IsHost == true,
                        line => CoopMod.Logger.LogInfo(line)),
                StoryCatalogRuntime.IsOpenStartScene);
            return retainedRemoteCutsceneReceiver;
        }

        internal static RemoteCutsceneSession CurrentRetainedRemoteCutsceneSession =>
            remoteCutsceneSession;

        internal static int RetainedRemoteCutsceneCount =>
            retainedRemoteCutscenes?.Count ?? 0;

        internal static RetainedCutsceneReceiveOutcome ReceiveRemoteCutsceneSession(
            CSteamID senderID,
            string scriptName,
            Vector3 originWorldPos,
            byte facing,
            string originZoneId,
            uint runId,
            bool lateJoin,
            bool requireProximity,
            float startedAt,
            out RemoteCutsceneSession session,
            out RetainedCutsceneSessionRecord record,
            out RetainedCutsceneSessionRecord replaced)
        {
            session = null;
            record = null;
            replaced = null;
            if (senderID == CSteamID.Nil || string.IsNullOrWhiteSpace(scriptName) ||
                runId == 0U)
                return RetainedCutsceneReceiveOutcome.Refused;

            var incoming = new RemoteCutsceneSession
            {
                SenderID = senderID,
                ScriptName = scriptName,
                OriginWorldPos = originWorldPos,
                Facing = facing,
                OriginZoneId = originZoneId ?? string.Empty,
                RunId = runId,
                LateJoin = lateJoin,
                StartedAt = startedAt,
                RequireProximity = requireProximity
            };
            RetainedCutsceneReceiveOutcome outcome = RetainRemoteCutsceneSession(
                senderID,
                incoming,
                out record,
                out replaced);
            if (outcome == RetainedCutsceneReceiveOutcome.Accepted)
            {
                session = incoming;
            }
            else if (outcome == RetainedCutsceneReceiveOutcome.Duplicate &&
                     record?.Payload is RemoteCutsceneSession existing)
            {
                existing.Facing = facing;
                session = existing;
            }

            return outcome;
        }

        internal static IReadOnlyList<RetainedCutsceneSessionRecord>
            ExpireRemoteCutsceneSessions(
                float now,
                float timeoutSeconds,
                Action<RetainedCutsceneSessionRecord> cleanupExact)
        {
            return EnsureRemoteCutsceneReceiver().ExpireAndCleanup(
                now,
                timeoutSeconds,
                cleanupExact);
        }

        internal static bool ReleaseRemoteCutsceneSession(
            RemoteCutsceneSession session)
        {
            return session?.Holding != null &&
                   EnsureRemoteCutsceneReceiver().Release(session.Holding);
        }

        private static bool IsRemoteCutsceneActorCurrent(object value)
        {
            return value is CharacterActorContext actor &&
                   RetainedCutsceneActorAdmission.IsCurrent(
                       actor,
                       steamId => TryCaptureRemoteActor(
                               new CSteamID(steamId),
                               "retained remote cutscene liveness",
                               out CharacterActorContext currentActor)
                           ? currentActor
                           : null);
        }

        private static bool TryCaptureRemoteCutsceneWorld(
            out object worldNamespace,
            out ulong worldGeneration)
        {
            worldNamespace = null;
            worldGeneration = 0UL;
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null &&
                   transport.TryGetActiveWorldGenerationNamespace(
                       out worldNamespace,
                       out worldGeneration) &&
                   worldNamespace != null && worldGeneration != 0UL;
        }

        private static bool IsRemoteCutsceneWorldCurrent(
            object worldNamespace,
            ulong worldGeneration)
        {
            return worldNamespace != null && worldGeneration != 0UL &&
                   TryCaptureRemoteCutsceneWorld(
                       out object currentWorld,
                       out ulong currentGeneration) &&
                   ReferenceEquals(currentWorld, worldNamespace) &&
                   currentGeneration == worldGeneration;
        }

        private static bool AreSameRemoteCutsceneOrigin(
            object left,
            object right)
        {
            if (!(left is Vector3 leftPosition) ||
                !(right is Vector3 rightPosition))
            {
                return false;
            }

            if (leftPosition == Vector3.zero || rightPosition == Vector3.zero)
                return leftPosition == Vector3.zero && rightPosition == Vector3.zero;

            return Distance2D(leftPosition, rightPosition) <=
                   CUTSCENE_ORIGIN_MATCH_TOLERANCE;
        }

        private static bool IsRemoteCutsceneTargetAllowed(
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId)
        {
            return !string.IsNullOrWhiteSpace(scriptName) &&
                   scriptName.Length <= 256 &&
                   !float.IsNaN(originWorldPos.x) &&
                   !float.IsNaN(originWorldPos.y) &&
                   !float.IsNaN(originWorldPos.z) &&
                   !float.IsInfinity(originWorldPos.x) &&
                   !float.IsInfinity(originWorldPos.y) &&
                   !float.IsInfinity(originWorldPos.z) &&
                   (originZoneId == null || originZoneId.Length <= 128);
        }

        private static bool TryCaptureRemoteCutsceneWorld(
            out RetainedCutsceneWorldIdentity world)
        {
            if (TryCaptureRemoteCutsceneWorld(
                    out object worldNamespace,
                    out ulong worldGeneration))
            {
                world = new RetainedCutsceneWorldIdentity(
                    worldNamespace,
                    worldGeneration);
                return true;
            }

            world = null;
            return false;
        }

        private static RetainedCutsceneReceiveOutcome RetainRemoteCutsceneSession(
            CSteamID senderID,
            RemoteCutsceneSession session,
            out RetainedCutsceneSessionRecord record,
            out RetainedCutsceneSessionRecord replaced)
        {
            record = null;
            replaced = null;
            if (session == null)
            {
                return RetainedCutsceneReceiveOutcome.Refused;
            }

            RetainedCutsceneReceiveOutcome outcome =
                EnsureRemoteCutsceneReceiver().Receive(
                    senderID.m_SteamID,
                    session.ScriptName,
                    session.OriginWorldPos,
                    session.OriginZoneId,
                    session.RunId,
                    session,
                    session.StartedAt,
                    out object resolvedActor,
                    out record,
                    out replaced);
            session.Actor = resolvedActor as CharacterActorContext;
            if (session.Actor == null)
                return RetainedCutsceneReceiveOutcome.Refused;
            if (outcome == RetainedCutsceneReceiveOutcome.Accepted)
                session.Holding = record;
            if (outcome == RetainedCutsceneReceiveOutcome.Accepted)
            {
                session.WorldNamespace = record.WorldNamespace;
                session.WorldGeneration = record.WorldGeneration;
            }
            return outcome;
        }

        private static bool IsRetainedRemoteCutsceneCurrent(
            RemoteCutsceneSession session)
        {
            return session != null && session.Holding != null &&
                   EnsureRemoteCutsceneReceiver().IsCurrent(session.Holding) &&
                   ReferenceEquals(session.Holding.Payload, session);
        }

        private static bool IsSelectedRemoteCutsceneCurrent(
            RemoteCutsceneSession session)
        {
            return IsRetainedRemoteCutsceneCurrent(session) &&
                   EnsureRemoteCutsceneReceiver().IsSelected(session.Holding);
        }

        internal static bool TryBeginRemoteCutsceneCompletion(
            CSteamID senderID,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            out CharacterActorContext actor,
            out RetainedCutsceneSessionRecord completed)
        {
            actor = null;
            bool completedExact = EnsureRemoteCutsceneReceiver()
                .TryBeginCompletion(
                    senderID.m_SteamID,
                    scriptName,
                    originWorldPos,
                    originZoneId,
                    runId,
                    out object resolvedActor,
                    out completed);
            actor = resolvedActor as CharacterActorContext;
            return completedExact && actor != null;
        }

        internal static bool TryCaptureRemoteCutsceneCompletion(
            CSteamID senderID,
            string scriptName,
            Vector3 originWorldPos,
            string originZoneId,
            uint runId,
            out RemoteCutsceneSession session,
            out RetainedCutsceneCompletionTicket ticket)
        {
            session = null;
            ticket = null;
            if (!EnsureRemoteCutsceneReceiver().TryCaptureCompletion(
                    senderID.m_SteamID,
                    scriptName,
                    originWorldPos,
                    originZoneId,
                    runId,
                    out object actor,
                    out RetainedCutsceneSessionRecord record) ||
                !(record?.Payload is RemoteCutsceneSession captured) ||
                captured.SenderID != senderID)
            {
                return false;
            }

            session = captured;
            ticket = new RetainedCutsceneCompletionTicket(
                record,
                senderID.m_SteamID,
                scriptName,
                originWorldPos,
                originZoneId,
                runId,
                actor,
                Time.realtimeSinceStartup);
            return true;
        }

        internal static bool TryBeginRemoteCutsceneCompletion(
            RetainedCutsceneCompletionTicket ticket,
            out CharacterActorContext actor,
            out RetainedCutsceneSessionRecord completed)
        {
            actor = null;
            completed = null;
            if (ticket == null || ticket.ExactRecord == null ||
                !EnsureRemoteCutsceneReceiver().TryCaptureCompletion(
                    ticket.AuthenticatedSenderSteamId,
                    ticket.Target,
                    ticket.Origin,
                    ticket.OriginZone,
                    ticket.RunId,
                    out object capturedActor,
                    out RetainedCutsceneSessionRecord current) ||
                !ReferenceEquals(current, ticket.ExactRecord) ||
                !(capturedActor is CharacterActorContext capturedContext) ||
                !capturedContext.IsSameCurrentAdmissionAs(
                    ticket.Actor as CharacterActorContext) ||
                !EnsureRemoteCutsceneReceiver().TryBeginCompletionExact(
                    ticket.ExactRecord,
                    ticket.AuthenticatedSenderSteamId,
                    ticket.Target,
                    ticket.Origin,
                    ticket.OriginZone,
                    ticket.RunId,
                    out object resolvedActor,
                    out completed))
            {
                return false;
            }

            actor = resolvedActor as CharacterActorContext;
            return actor != null;
        }

        internal static RemoteCutsceneCompletionAttempt
            DispatchRemoteCutsceneCompletion(
                RetainedCutsceneCompletionTicket ticket,
                Action<RemoteCutsceneSession, RetainedCutsceneSessionRecord>
                    afterExactDetach,
                out RemoteCutsceneSession session,
                out RetainedCutsceneSessionRecord completed)
        {
            session = null;
            completed = null;
            if (ticket?.ExactRecord == null ||
                !(ticket.ExactRecord.Payload is RemoteCutsceneSession captured) ||
                captured.SenderID.m_SteamID !=
                    ticket.AuthenticatedSenderSteamId ||
                !RetainedCutsceneActorAdmission.IsCurrent(
                    captured.Actor,
                    steamId => TryCaptureRemoteActor(
                            new CSteamID(steamId),
                            "retained remote cutscene completion",
                            out CharacterActorContext currentActor)
                        ? currentActor
                        : null))
            {
                return RemoteCutsceneCompletionAttempt.Stale;
            }

            session = captured;
            var online = OnlineCoopManager.Instance;
            var sender = new CSteamID(ticket.AuthenticatedSenderSteamId);
            if (online == null || !online.IsOnlineCoopEnabled ||
                !online.IsRemotePlayer(sender))
            {
                return RemoteCutsceneCompletionAttempt.Stale;
            }

            if (!captured.Actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure actorFailure))
            {
                return actorFailure == CharacterHandleFailure.ActorContextMismatch &&
                       RetainedCutsceneActorAdmission.IsCurrent(
                           captured.Actor,
                           steamId => TryCaptureRemoteActor(
                                   new CSteamID(steamId),
                                   "deferred remote cutscene completion",
                                   out CharacterActorContext currentActor)
                               ? currentActor
                               : null)
                    ? RemoteCutsceneCompletionAttempt.Deferred
                    : RemoteCutsceneCompletionAttempt.Stale;
            }

            using (actorScope)
            {
                bool selectedAtExactDetach =
                    ReferenceEquals(remoteCutsceneSession, captured) &&
                    !captured.NeedsActivation &&
                    captured.HasScope &&
                    EnsureRemoteCutsceneReceiver().IsSelected(
                        ticket.ExactRecord);
                if (!TryBeginRemoteCutsceneCompletion(
                        ticket,
                        out CharacterActorContext authenticatedActor,
                        out completed) ||
                    !ReferenceEquals(completed, ticket.ExactRecord) ||
                    authenticatedActor == null ||
                    !authenticatedActor.IsSameCurrentAdmissionAs(captured.Actor))
                {
                    captured.CompletionWasSelected = false;
                    completed = null;
                    return RemoteCutsceneCompletionAttempt.Stale;
                }

                captured.CompletionWasSelected = selectedAtExactDetach;

                // Retire only this exact selected presentation before game
                // callbacks can re-enter receive and install a successor.
                if (ReferenceEquals(remoteCutsceneSession, captured))
                    remoteCutsceneSession = null;

                // The exact record is detached before the callback can reach
                // native/game code that may synchronously admit a successor.
                afterExactDetach?.Invoke(captured, completed);
            }

            return RemoteCutsceneCompletionAttempt.Completed;
        }

        internal static int DrainDeferredRemoteCutsceneCompletions(
            Action<RetainedCutsceneCompletionTicket,
                RemoteCutsceneSession,
                RetainedCutsceneSessionRecord> afterExactDetach,
            Action<RetainedCutsceneCompletionTicket,
                RemoteCutsceneSession,
                RetainedCutsceneSessionRecord> afterActorScope)
        {
            int completedCount = 0;
            while (TryGetDeferredRemoteCutsceneCompletion(
                       out RetainedCutsceneCompletionTicket ticket))
            {
                RemoteCutsceneCompletionAttempt outcome =
                    DispatchRemoteCutsceneCompletion(
                        ticket,
                        (session, record) =>
                            afterExactDetach?.Invoke(ticket, session, record),
                        out RemoteCutsceneSession session,
                        out RetainedCutsceneSessionRecord completed);
                if (outcome == RemoteCutsceneCompletionAttempt.Deferred)
                    break;

                RemoveDeferredRemoteCutsceneCompletion(ticket);
                if (outcome != RemoteCutsceneCompletionAttempt.Completed)
                    continue;

                completedCount++;
                afterActorScope?.Invoke(ticket, session, completed);
            }

            return completedCount;
        }

        internal static bool DeferRemoteCutsceneCompletion(
            RetainedCutsceneCompletionTicket ticket)
        {
            return ticket != null &&
                   pendingRemoteCutsceneCompletions.TryEnqueue(
                       ticket.ExactRecord,
                       ticket.AuthenticatedSenderSteamId,
                       ticket.Target,
                       ticket.Origin,
                       ticket.OriginZone,
                       ticket.RunId,
                       ticket.Actor,
                       ticket.ReceivedAt);
        }

        internal static bool TryGetDeferredRemoteCutsceneCompletion(
            out RetainedCutsceneCompletionTicket ticket)
        {
            pendingRemoteCutsceneCompletions.Prune(
                Time.realtimeSinceStartup,
                DEFERRED_CUTSCENE_TIMEOUT,
                record => retainedRemoteCutsceneReceiver?.IsCurrent(record) == true);
            return pendingRemoteCutsceneCompletions.TryPeek(out ticket);
        }

        internal static bool RemoveDeferredRemoteCutsceneCompletion(
            RetainedCutsceneCompletionTicket exactTicket)
        {
            return pendingRemoteCutsceneCompletions.Remove(exactTicket);
        }

        internal static void ClearDeferredRemoteCutsceneCompletions() =>
            pendingRemoteCutsceneCompletions.Clear();

        private static void ReleaseRetainedRemoteCutscene(
            RemoteCutsceneSession session)
        {
            if (session?.Holding == null)
                return;
            EnsureRemoteCutsceneReceiver().Release(session.Holding);
        }

        private static RetainedCutsceneCompletionMemory retainedCompletedDeferredCutscenes;

        /// <summary>
        /// The completed deferred cutscenes of every remote owner, one record per exact
        /// admission and cutscene. The memory is a hub store: a departure, a stale
        /// admission and the epoch change release its records, and a Single-mode scene
        /// load releases them with the world root. Session end clears them through
        /// <see cref="ResetCompletedDeferredCutscenes"/>.
        /// </summary>
        private static RetainedCutsceneCompletionMemory CompletedDeferredMemory()
        {
            if (retainedCompletedDeferredCutscenes != null)
                return retainedCompletedDeferredCutscenes;

            retainedCompletedDeferredCutscenes = new RetainedCutsceneCompletionMemory(
                COMPLETED_DEFERRED_CUTSCENE_TTL,
                MAX_COMPLETED_DEFERRED_CUTSCENES,
                () => TryCaptureRemoteCutsceneWorld(
                        out object worldNamespace,
                        out ulong worldGeneration)
                    ? new RetainedCutsceneWorldIdentity(
                        worldNamespace,
                        worldGeneration)
                    : null,
                IsRemoteCutsceneActorCurrent,
                (left, right) => left is CharacterActorContext leftContext &&
                                 right is CharacterActorContext rightContext &&
                                 leftContext.IsSameCurrentAdmissionAs(rightContext),
                actor => actor is CharacterActorContext context &&
                         PeerSessionKeyActorExtensions.TryFromActor(
                             context,
                             out PeerSessionKey owner)
                    ? owner
                    : default(PeerSessionKey));
            PeerSessionReleaseHub.Shared.Register(
                retainedCompletedDeferredCutscenes,
                PeerRecordScope.WorldRoot);
            return retainedCompletedDeferredCutscenes;
        }

        /// <summary>
        /// Session end for the completed deferred cutscenes: every record goes and the
        /// memory leaves the shared hub. The next record starts a fresh memory.
        /// </summary>
        private static void ResetCompletedDeferredCutscenes()
        {
            RetainedCutsceneCompletionMemory memory = retainedCompletedDeferredCutscenes;
            retainedCompletedDeferredCutscenes = null;
            if (memory == null)
                return;
            memory.Reset();
            PeerSessionReleaseHub.Shared.Unregister(memory);
        }

        private static void ResetRetainedRemoteCutscenes()
        {
            ClearDeferredRemoteCutsceneCompletions();
            retainedRemoteCutsceneReceiver?.Reset();
            if (retainedRemoteCutsceneReceiver == null)
                retainedRemoteCutscenes?.Reset();
            if (retainedRemoteCutsceneHubStore != null)
                PeerSessionReleaseHub.Shared.Unregister(retainedRemoteCutsceneHubStore);
            retainedRemoteCutsceneHubStore = null;
            retainedRemoteCutsceneReceiver = null;
            retainedRemoteCutscenes = null;
        }

        internal static bool TryPromoteRetainedRemoteCutscene(
            bool protectedLocalPresentation)
        {
            return TryPromoteRetainedRemoteCutscene(
                protectedLocalPresentation,
                null);
        }

        internal static bool TryPromoteRetainedRemoteCutscene(
            bool protectedLocalPresentation,
            Func<RemoteCutsceneSession, bool> candidateAllowed)
        {
            if (remoteCutsceneSession != null)
                return false;

            if (!EnsureRemoteCutsceneReceiver().TrySelectIfVacant(
                    protectedLocalPresentation,
                    record => record?.Payload is RemoteCutsceneSession candidate &&
                              (candidateAllowed == null ||
                               candidateAllowed(candidate)),
                    out RetainedCutsceneSessionRecord next))
            {
                return false;
            }
            if (!(next?.Payload is RemoteCutsceneSession session))
                return false;

            remoteCutsceneSession = session;
            session.NeedsActivation = true;
            return true;
        }

        internal static bool TryGetRetainedRemoteCutscene(
            CSteamID senderID,
            out RemoteCutsceneSession session)
        {
            session = null;
            if (senderID == CSteamID.Nil)
                return false;

            RetainedCutsceneSessionRecord record =
                EnsureRemoteCutsceneReceiver().Runtime.FindBySteamId(
                    senderID.m_SteamID);
            if (!(record?.Payload is RemoteCutsceneSession captured) ||
                captured.SenderID != senderID ||
                !IsRetainedRemoteCutsceneCurrent(captured))
            {
                return false;
            }

            session = captured;
            return true;
        }

        private static bool HasProtectedLocalPresentationForRemoteCutscene()
        {
            return OnlineDialoguePatches.HasVisibleLocalDialoguePresentation() ||
                   NpcInteractionSyncPatches.HasLocalNpcVisualAuthority() ||
                   HasProtectedLocalCutscenePresentationFor(null);
        }
    }
}
