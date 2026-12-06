using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private const float RunningJoinRequestTimeoutSeconds = 35f;
        private const float RunningJoinAttemptTimeoutSeconds = 180f;
        private const float RunningJoinBarrierQueueRetrySeconds = 0.5f;
        private const int MaxRememberedRunningJoinRequestsPerPeer = 8;
        private const int MaxPendingRunningGameJoinCancels = 8;

        private sealed class RunningGameJoinCancelObligation
        {
            internal ActorOperationSessionBinding Session;
            internal SteamLobbyManager Lobby;
            internal ReliableTransport Reliable;
            internal CSteamID Host;
            internal ulong RequestId;
            internal byte[] Message;
            internal long OriginGeneration;
            internal PendingRunningGameJoinRequest OriginPending;
            internal WorldEntryLoadAttempt OriginAttempt;
        }

        private sealed class PendingRunningGameJoinRequest
        {
            internal ActorOperationSessionBinding Session;
            internal CSteamID Host;
            internal ulong RequestId;
            internal float ExpiresAt;
        }

        private sealed class PendingWorldParticipantRoster
        {
            internal ActorOperationSessionBinding Session;
            internal WorldParticipantRoster Roster;
            internal float ExpiresAt;
        }

        private const float PendingWorldParticipantRosterSeconds = 35f;

        private PendingRunningGameJoinRequest pendingRunningGameJoinRequest;
        private readonly Queue<RunningGameJoinCancelObligation> pendingRunningGameJoinCancels =
            new Queue<RunningGameJoinCancelObligation>();
        private bool runningGameJoinCancelFlushActive;
        private PendingWorldParticipantRoster pendingWorldParticipantRoster;
        private WorldEntryLoadAttempt currentRunningGameJoinAttempt;
        private ulong currentRunningGameJoinRequestId;
        private readonly Dictionary<ulong, Queue<ulong>> seenRunningGameJoinRequests =
            new Dictionary<ulong, Queue<ulong>>();
        private readonly HashSet<ulong> initialCohortAwaitingStateReceiverReady =
            new HashSet<ulong>();
        internal event Action<RunningGameJoinResponse> OnRunningGameJoinResolved;

        private PendingRunningGameJoinRequest ResetRunningGameJoinsForNewBinding()
        {
            PendingRunningGameJoinRequest pending = pendingRunningGameJoinRequest;
            pendingRunningGameJoinRequest = null;
            pendingWorldParticipantRoster = null;
            currentRunningGameJoinAttempt = null;
            currentRunningGameJoinRequestId = 0UL;
            acceptedRunningGameJoins.Clear();
            seenRunningGameJoinRequests.Clear();
            initialCohortAwaitingStateReceiverReady.Clear();
            worldPresentationMembership.Reset();
            return pending;
        }

        private void NotifyRunningJoinReset(
            PendingRunningGameJoinRequest pending)
        {
            if (pending != null)
                RaiseRunningGameJoinResolved(pending.Session, pending.RequestId,
                    RunningGameJoinResponseStatus.LobbyChanged, null);
        }

        internal RunningWorldJoinHostAdmissionState GetNewHostPeerLobbyAdmissionState()
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (session?.Role != ActorOperationSessionRole.Host ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(worldEntrySession, session))
                return RunningWorldJoinHostAdmissionState.Unavailable;

            bool waitingLobbyOpen = CanAdmitNewHostPeerBeforeWorldEntry;
            bool initialCohortReady = initialCohortAwaitingStateReceiverReady.Count == 0;
            bool hostLoadSettled =
                Multiplayer.GameLoadSync.Instance?.IsWaitingForSync != true;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            string advertisedStatus = lobby?.GetLobbyData("status");
            // Metadata/owner queries can invoke callbacks. Repeat exact session
            // validation and the passive local proof afterwards, then classify.
            if (!ReferenceEquals(worldEntrySession, session) ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return RunningWorldJoinHostAdmissionState.Unavailable;

            bool openAfterQueries = IsWorldEntryAdmissionOpenFor(session);
            bool runningAfterQueries = MainGame.game_started &&
                MainGame.me?.save != null && MainGame.me?.save_slot != null &&
                !string.IsNullOrWhiteSpace(MainGame.me.save_slot.filename_no_extension) &&
                hostLoadSettled &&
                Multiplayer.GameLoadSync.Instance?.IsWaitingForSync != true &&
                worldPresentationMembership.HasEnteredWorld(session,
                    MainGame.game_started);
            return RunningWorldJoinAdmission.HostAdmissionState(
                waitingLobbyOpen && openAfterQueries && !MainGame.game_started,
                runningAfterQueries,
                initialCohortReady,
                advertisedStatus);
        }

        internal bool CanPeerParticipateInActiveWorld(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return false;
            if (IsPeerInFrozenInitialWorldEntry(peer) ||
                IsAcceptedRunningGameJoinPeer(peer) ||
                IsWorldPresentationPeerCurrent(peer))
                return true;
            WorldEntryLoadAttempt localJoin = currentRunningGameJoinAttempt;
            return localJoin != null && localJoin.Contains(peer.m_SteamID) &&
                IsRunningGameJoinAttempt(localJoin);
        }

        /// <summary>
        /// Whether <paramref name="peer"/> stands in the world this machine is in, for
        /// the staged Red Eye line-up. It is not "has finished loading" and no other
        /// caller may read it that way. Two bases, never mixed:
        /// <list type="bullet">
        /// <item>Before this machine has entered the world (no completed presentation
        /// membership), the frozen initial cohort: every member of it is true from the
        /// moment the cohort is frozen, including a member that has not yet finished
        /// loading, while that cohort is current. Only the Red Eye start waiting for the
        /// all-players-loaded gate makes that safe: the line-up is not asked before every
        /// member is in.</item>
        /// <item>Once this machine has entered, the world-presentation membership alone:
        /// the cohort as promoted at entry, a released newcomer, and whatever the host's
        /// roster has added or removed since. A cohort member that one machine declared
        /// lost, or the host dropped, is therefore dropped here too once the roster says
        /// so, instead of being kept by an old frozen attempt.</item>
        /// </list>
        /// Deliberately narrower than <see cref="CanPeerParticipateInActiveWorld"/>, which
        /// also counts an accepted running joiner that is still loading and the local side
        /// of a pending join. A peer with no standing, a stale attempt or a replaced
        /// session is false. The answer is read-only and asked fresh each time; a caller
        /// that asks for several peers uses <see cref="TryBuildLoadedPartyRoster"/>, which
        /// settles the basis once.
        /// </summary>
        internal bool IsLoadedWorldParticipant(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return false;
            WorldEntryLoadAttempt cohort;
            LoadedWorldBasis basis = ResolveLoadedWorldBasis(out cohort);
            return IsLoadedUnderBasis(peer, basis, cohort);
        }

        /// <summary>
        /// The staged party for this machine: <paramref name="local"/> plus every other
        /// member of <paramref name="lobbyMembers"/> that
        /// <see cref="IsLoadedWorldParticipant"/> accepts, ascending
        /// (<see cref="PartyFormationLayout.TryOrderLoadedRoster"/>). The basis (frozen
        /// cohort or world membership) and the cohort's currency are settled once for the
        /// whole call, not once per member, so a refresh costs one attempt check however
        /// many members are asked about. False, with an empty list, when the roster cannot
        /// be built.
        /// </summary>
        internal bool TryBuildLoadedPartyRoster(
            IEnumerable<ulong> lobbyMembers, ulong local, List<ulong> ordered)
        {
            WorldEntryLoadAttempt cohort;
            LoadedWorldBasis basis = ResolveLoadedWorldBasis(out cohort);
            return PartyFormationLayout.TryOrderLoadedRoster(lobbyMembers,
                peer => IsLoadedUnderBasis(new CSteamID(peer), basis, cohort),
                local, ordered);
        }

        private enum LoadedWorldBasis
        {
            None = 0,
            FrozenCohort = 1,
            PresentationMembership = 2
        }

        private LoadedWorldBasis ResolveLoadedWorldBasis(out WorldEntryLoadAttempt cohort)
        {
            cohort = null;
            ActorOperationSessionBinding session = worldEntrySession;
            if (session != null && IsWorldPresentationSessionEntered(session))
                return LoadedWorldBasis.PresentationMembership;
            WorldEntryLoadAttempt attempt = activeWorldEntryAttempt;
            if (attempt == null || !IsCurrentWorldEntryAttempt(attempt))
                return LoadedWorldBasis.None;
            cohort = attempt;
            return LoadedWorldBasis.FrozenCohort;
        }

        private bool IsLoadedUnderBasis(CSteamID peer, LoadedWorldBasis basis,
            WorldEntryLoadAttempt cohort)
        {
            if (peer == CSteamID.Nil)
                return false;
            switch (basis)
            {
                case LoadedWorldBasis.PresentationMembership:
                    return IsWorldPresentationPeerCurrent(peer);
                case LoadedWorldBasis.FrozenCohort:
                    return cohort != null && cohort.Contains(peer.m_SteamID) &&
                        ReferenceEquals(activeWorldEntryAttempt, cohort);
                default:
                    return false;
            }
        }

        private bool IsWorldPresentationPeerCurrent(CSteamID peer)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (peer == CSteamID.Nil || !MainGame.game_started ||
                !worldPresentationMembership.Contains(session, peer,
                    MainGame.game_started) ||
                lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID.m_SteamID != session?.LobbyId ||
                !IsCurrentLobbyMember(peer) ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                !IsCurrentWorldEntrySession(session))
                return false;

            bool roleProof = session.Role == ActorOperationSessionRole.Host
                ? lobby.IsHost && lobby.HasCompletedHostPeerAdmission(peer)
                : session.Role == ActorOperationSessionRole.Client &&
                  IsWorldPresentationSessionEntered(session);
            return roleProof && ReferenceEquals(worldEntrySession, session) &&
                worldPresentationMembership.Contains(session, peer,
                    MainGame.game_started);
        }

        /// <summary>
        /// Host side: the two host-held inputs of the active-party census for
        /// <paramref name="session"/>. <paramref name="worldActors"/> is the
        /// roster the host built from the players it has let into its world,
        /// the host included; <paramref name="acceptedJoiners"/> are the running
        /// joins it accepts right now, ascending. Both are detached copies.
        ///
        /// Nothing here reads the lobby or a checkpoint: a player who is only
        /// connected is in neither list. A join whose time ran out, whose pair
        /// is missing or whose host save was replaced is left out, although the
        /// periodic prune may not have removed it yet. The capture changes no
        /// state. It is false before the host has entered its world, for a
        /// client, and for a session that is not the bound one.
        /// </summary>
        internal bool TryCaptureActivePartyCensus(ActorOperationSessionBinding session,
            out ulong rosterRevision, out ulong[] worldActors, out ulong[] acceptedJoiners)
        {
            rosterRevision = 0UL;
            worldActors = null;
            acceptedJoiners = null;
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !worldPresentationMembership.TryBuildHostRoster(session,
                    MainGame.game_started, out ulong revision, out ulong[] actors))
                return false;

            // The roster build proves its record schema first, which is the only
            // step here that can run foreign code. Everything below reads
            // identities and the clock, so the two lists describe one instant.
            float now = Time.realtimeSinceStartup;
            var joiners = new List<ulong>(acceptedRunningGameJoins.Count);
            foreach (KeyValuePair<ulong, AcceptedRunningGameJoin> entry in acceptedRunningGameJoins)
            {
                AcceptedRunningGameJoin accepted = entry.Value;
                if (entry.Key == 0UL || entry.Key == session.HostSteamId ||
                    accepted == null || accepted.Peer.m_SteamID != entry.Key ||
                    !ReferenceEquals(accepted.Session, session) ||
                    accepted.Attempt == null || !accepted.Attempt.Contains(entry.Key) ||
                    now >= accepted.ExpiresAt ||
                    !IsAcceptedRunningJoinHostSaveCurrent(accepted))
                    continue;
                joiners.Add(entry.Key);
            }
            joiners.Sort();
            if (!ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, session))
                return false;
            rosterRevision = revision;
            worldActors = actors;
            acceptedJoiners = joiners.ToArray();
            return true;
        }

        internal void HandleWorldParticipantRoster(
            CSteamID sender, ref MsgReader reader)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            PendingWorldParticipantRoster expectedPending = pendingWorldParticipantRoster;
            if (!WorldParticipantRosterCodec.EnsureCoverage() || session?.Role != ActorOperationSessionRole.Client ||
                sender == CSteamID.Nil || sender.m_SteamID != session.HostSteamId ||
                !WorldParticipantRosterCodec.TryRead(ref reader,
                    out WorldParticipantRoster roster) ||
                roster.LobbyId != session.LobbyId ||
                roster.HostSteamId != session.HostSteamId ||
                roster.SessionEpoch != session.Epoch ||
                !ContainsSortedActor(roster.Actors, session.LocalActorSteamId) ||
                !IsCurrentWorldEntrySession(session))
                return;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return;
            bool allRemoteMembersReady = true;
            for (int i = 0; i < roster.Actors.Length; i++)
            {
                ulong actor = roster.Actors[i];
                if (actor == session.LocalActorSteamId)
                    continue;
                CSteamID member = new CSteamID(actor);
                bool currentMember = IsCurrentLobbyMember(member);
                bool compatible = currentMember &&
                    lobby.IsPeerCompatibilityValidated(member);
                allRemoteMembersReady &= currentMember && compatible;
            }

            // Native owner/member/compatibility reads above may invoke callbacks.
            // Pin this exact client binding and sender before mutating the roster.
            if (!ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(pendingWorldParticipantRoster, expectedPending) ||
                !IsWorldRosterClientProofCurrent(session, lobby))
                return;

            if (!allRemoteMembersReady)
            {
                DeferWorldParticipantRoster(session, roster);
                return;
            }
            ApplyWorldParticipantRoster(session, roster);
        }

        private void DeferWorldParticipantRoster(
            ActorOperationSessionBinding session, WorldParticipantRoster roster)
        {
            PendingWorldParticipantRoster existing = pendingWorldParticipantRoster;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (existing != null && ReferenceEquals(existing.Session, session))
            {
                if (roster.Revision < existing.Roster.Revision ||
                    roster.Revision == existing.Roster.Revision &&
                    !SameRoster(roster.Actors, existing.Roster.Actors))
                    return;
                if (roster.Revision == existing.Roster.Revision)
                    return;
            }

            if (!ReferenceEquals(worldEntrySession, session) ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(pendingWorldParticipantRoster, existing) ||
                !IsWorldRosterClientProofCurrent(session, lobby))
                return;
            pendingWorldParticipantRoster = new PendingWorldParticipantRoster
            {
                Session = session,
                Roster = roster,
                ExpiresAt = Time.realtimeSinceStartup +
                    PendingWorldParticipantRosterSeconds
            };
        }

        private void ApplyWorldParticipantRoster(
            ActorOperationSessionBinding session, WorldParticipantRoster roster)
        {
            PendingWorldParticipantRoster pending = pendingWorldParticipantRoster;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (!ReferenceEquals(worldEntrySession, session) ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(pendingWorldParticipantRoster, pending) ||
                !IsWorldRosterClientProofCurrent(session, lobby) ||
                !AreWorldRosterPeersCurrent(session, lobby, roster.Actors) ||
                pending != null && ReferenceEquals(pending.Session, session) &&
                    (pending.Roster.Revision > roster.Revision || pending.Roster.Revision == roster.Revision &&
                     !SameRoster(pending.Roster.Actors, roster.Actors)))
                return;
            bool applied = worldPresentationMembership.ApplyHostRoster(
                session, roster.Revision, roster.Actors);
            if (applied && pending != null &&
                ReferenceEquals(pending.Session, session) &&
                pending.Roster.Revision <= roster.Revision &&
                ReferenceEquals(pendingWorldParticipantRoster, pending))
                pendingWorldParticipantRoster = null;
        }

        private void RetryPendingWorldParticipantRoster()
        {
            PendingWorldParticipantRoster pending = pendingWorldParticipantRoster;
            if (pending == null) return;
            if (Time.realtimeSinceStartup >= pending.ExpiresAt ||
                !ReferenceEquals(worldEntrySession, pending.Session))
            {
                if (ReferenceEquals(pendingWorldParticipantRoster, pending))
                    pendingWorldParticipantRoster = null;
                return;
            }

            ActorOperationSessionBinding session = pending.Session;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (!WorldParticipantRosterCodec.EnsureCoverage()) return;
            bool allRemoteMembersReady = lobby?.IsInLobby == true &&
                lobby.CurrentLobbyID.m_SteamID == session.LobbyId;
            for (int i = 0; allRemoteMembersReady &&
                 i < pending.Roster.Actors.Length; i++)
            {
                ulong actor = pending.Roster.Actors[i];
                if (actor == session.LocalActorSteamId) continue;
                CSteamID member = new CSteamID(actor);
                allRemoteMembersReady = IsCurrentLobbyMember(member) &&
                    lobby.IsPeerCompatibilityValidated(member);
            }
            if (!allRemoteMembersReady ||
                !ReferenceEquals(pendingWorldParticipantRoster, pending) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(pendingWorldParticipantRoster, pending) ||
                !IsWorldRosterClientProofCurrent(session, lobby))
                return;
            ApplyWorldParticipantRoster(session, pending.Roster);
        }

        private bool IsWorldRosterClientProofCurrent(ActorOperationSessionBinding session, SteamLobbyManager lobby) =>
            WorldParticipantRosterCodec.EnsureCoverage() && IsRunningJoinResponseSessionProofCurrent(session, lobby) &&
            session.Role == ActorOperationSessionRole.Client && !lobby.IsHost &&
            !IsPeerReleased(new CSteamID(session.HostSteamId)) && lobby.HasCachedPeerCompatibility(session.HostSteamId);

        private bool AreWorldRosterPeersCurrent(ActorOperationSessionBinding session, SteamLobbyManager lobby, ulong[] actors)
        {
            foreach (ulong actor in actors)
                if (actor != session.LocalActorSteamId &&
                    (IsPeerReleased(new CSteamID(actor)) || !lobby.HasCachedPeerCompatibility(actor))) return false;
            return true;
        }

        private static bool ContainsSortedActor(ulong[] actors, ulong actor)
        {
            if (actors == null || actor == 0UL)
                return false;
            int low = 0, high = actors.Length - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                if (actors[mid] == actor) return true;
                if (actors[mid] < actor) low = mid + 1;
                else high = mid - 1;
            }
            return false;
        }

        private void BroadcastWorldParticipantRoster()
        {
            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            if (!WorldParticipantRosterCodec.EnsureCoverage() || reliable == null || session?.Role != ActorOperationSessionRole.Host ||
                !worldPresentationMembership.TryBuildHostRoster(
                    session, MainGame.game_started, out ulong revision,
                    out ulong[] actors))
                return;
            byte[] message = WorldParticipantRosterCodec.Write(
                session, revision, actors);
            if (message == null || !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby))
                return;

            var recipients = new List<CSteamID>(actors.Length - 1);
            for (int i = 0; i < actors.Length; i++)
                if (actors[i] != session.LocalActorSteamId)
                    recipients.Add(new CSteamID(actors[i]));

            for (int i = 0; i < recipients.Count; i++)
            {
                CSteamID recipient = recipients[i];
                if (!IsCurrentLobbyMember(recipient) ||
                    !lobby.IsPeerCompatibilityValidated(recipient) ||
                    !IsCurrentWorldEntrySession(session) ||
                    !ReferenceEquals(worldEntrySession, session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !worldPresentationMembership.TryBuildHostRoster(
                        session, MainGame.game_started, out ulong currentRevision,
                        out ulong[] currentActors) || currentRevision != revision ||
                    !SameRoster(actors, currentActors))
                    return;
                if (!reliable.TryQueueGuardedBatch(new[] { recipient }, message, 0,
                    () => IsWorldRosterSendProofCurrent(session, lobby, reliable, recipient, revision, actors))) return;
                if (!ReferenceEquals(worldEntrySession, session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby))
                    return;
            }
        }

        private bool IsWorldRosterSendProofCurrent(ActorOperationSessionBinding session, SteamLobbyManager lobby,
            ReliableTransport reliable, CSteamID recipient, ulong revision, ulong[] actors) =>
            WorldParticipantRosterCodec.EnsureCoverage() && IsRunningJoinResponseSessionProofCurrent(session, lobby) &&
            session.Role == ActorOperationSessionRole.Host && lobby.IsHost && ReferenceEquals(Reliable, reliable) &&
            !IsPeerReleased(recipient) && lobby.HasCachedPeerCompatibility(recipient.m_SteamID) &&
            lobby.HasCompletedHostPeerAdmission(recipient) &&
            worldPresentationMembership.TryBuildHostRoster(session, MainGame.game_started,
                out ulong currentRevision, out ulong[] currentActors) && currentRevision == revision && SameRoster(actors, currentActors);

        private static bool SameRoster(ulong[] left, ulong[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        internal bool IsRunningGameJoinAttempt(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            return attempt != null && ReferenceEquals(currentRunningGameJoinAttempt, attempt) &&
                session?.Role == ActorOperationSessionRole.Client &&
                IsRunningGameJoinPairCurrent(attempt, session) &&
                ReferenceEquals(currentRunningGameJoinAttempt, attempt) &&
                ReferenceEquals(worldEntrySession, session);
        }

        /// <summary>
        /// Schema-independent exact target check for failure cleanup only. It
        /// preserves the admitted actor/session/attempt identity needed to
        /// retire a failed join without authorizing descriptor use or loading.
        /// </summary>
        internal bool IsRunningGameJoinCleanupTarget(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            long generation = worldEntryAttemptGeneration;
            if (attempt == null || session?.Role != ActorOperationSessionRole.Client ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !ReferenceEquals(currentRunningGameJoinAttempt, attempt) ||
                !attempt.MatchesSession(session) || !attempt.Contains(session.HostSteamId) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !IsCurrentWorldEntrySession(session))
                return false;

            ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                session.HostSteamId, out ActorOperationSessionBinding current, out _);
            return current != null && SameWorldEntrySession(session, current) &&
                generation == worldEntryAttemptGeneration &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(currentRunningGameJoinAttempt, attempt);
        }

        internal void BeginTrackingInitialWorldEntryRoster(WorldEntryLoadAttempt attempt)
        {
            initialCohortAwaitingStateReceiverReady.Clear();
            if (attempt == null || worldEntrySession?.Role != ActorOperationSessionRole.Host)
                return;
            foreach (ulong member in attempt.Roster)
                if (member != attempt.HostSteamId)
                    initialCohortAwaitingStateReceiverReady.Add(member);
        }

        internal void OnInitialWorldEntryPeerStateReceiverReady(
            CSteamID sender, StateReceiverReady record)
        {
            WorldEntryLoadAttempt initial = activeWorldEntryAttempt;
            ActorOperationSessionBinding session = worldEntrySession;
            if (sender == CSteamID.Nil || session?.Role != ActorOperationSessionRole.Host ||
                record == null || !record.MatchesSession(session) ||
                record.ActorSteamId != sender.m_SteamID || initial == null ||
                !initial.Contains(sender.m_SteamID) ||
                !initialCohortAwaitingStateReceiverReady.Remove(sender.m_SteamID))
                return;

            if (initialCohortAwaitingStateReceiverReady.Count == 0)
                SteamLobbyManager.Instance?.ResumeDeferredRunningPeerAdmissions();
        }

        internal void OnRunningJoinPeerLeft(CSteamID peer)
        {
            if (peer == CSteamID.Nil) return;
            ActorOperationSessionBinding session = worldEntrySession;
            initialCohortAwaitingStateReceiverReady.Remove(peer.m_SteamID);
            acceptedRunningGameJoins.Remove(peer.m_SteamID);
            seenRunningGameJoinRequests.Remove(peer.m_SteamID);
            bool presentationChanged = worldPresentationMembership.Remove(peer);
            if (presentationChanged && session?.Role == ActorOperationSessionRole.Host &&
                ReferenceEquals(worldEntrySession, session))
                BroadcastWorldParticipantRoster();
            // Deferred admissions are not resumed here. A departure runs this before the
            // peer's admission is revoked and, on a silent loss, before the lobby drops the
            // peer's own deferred entry, so a resume here could admit the departing peer
            // again in the middle of its departure. The lobby's per-frame retry resumes them
            // once the departure has finished.
        }

        internal bool RequestRunningGameJoin()
        {
            if (runningGameJoinCancelFlushActive ||
                !TryFlushPendingRunningGameJoinCancels())
                return false;
            long requestGeneration = worldEntryAttemptGeneration;
            if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                pendingRunningGameJoinRequest != null ||
                !LobbyReadySystem.IsLocalPlayerReady())
                return false;

            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID host = session == null ? CSteamID.Nil :
                new CSteamID(session.HostSteamId);
            if (session?.Role != ActorOperationSessionRole.Client ||
                !IsRunningGameJoinRequestClientNativeProofCurrent(session, lobby) ||
                MainGame.game_started || activeWorldEntryAttempt != null ||
                pendingRunningGameJoinRequest != null ||
                !LobbyReadySystem.IsPlayerReady(new CSteamID(session.LocalActorSteamId)) ||
                !RunningWorldJoinAdmission.IsRunningStatus(lobby.GetLobbyData("status")) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                !IsRunningGameJoinRequestClientNativeProofCurrent(session, lobby))
                return false;

            ulong requestId = CreateNonzeroRandomId();
            if (requestId == 0UL) return false;
            byte[] message = RunningGameJoinCodec.WriteRequest(session, requestId);
            ReliableTransport reliable = Reliable;
            if (message == null || reliable == null ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                !IsRunningGameJoinRequestClientNativeProofCurrent(session, lobby) ||
                !IsRunningGameJoinRequestClientQueueProofCurrent(
                    session, lobby, reliable, requestGeneration, null))
                return false;

            var pending = new PendingRunningGameJoinRequest
            {
                Session = session,
                Host = host,
                RequestId = requestId,
                ExpiresAt = Time.realtimeSinceStartup + RunningJoinRequestTimeoutSeconds
            };
            bool admitting = true;
            bool queued;
            try
            {
                queued = reliable.TryQueueGuardedBatch(new[] { host }, message,
                    Multiplayer.LobbyReadySystem.READY_CHANNEL, () => admitting
                        ? IsRunningGameJoinRequestClientQueueProofCurrent(
                            session, lobby, reliable, requestGeneration, null)
                        : IsRunningGameJoinRequestClientQueueProofCurrent(
                            session, lobby, reliable, requestGeneration, pending));
            }
            finally
            {
                admitting = false;
            }
            if (!queued)
                return false;

            // The admission-time guard proved the slot vacant. Recheck that
            // vacancy after queue return before publishing this exact request;
            // any admitted queue copy remains closed until that publication.
            if (!IsRunningGameJoinRequestClientQueueProofCurrent(
                    session, lobby, reliable, requestGeneration, null))
                return false;
            pending.ExpiresAt = Time.realtimeSinceStartup + RunningJoinRequestTimeoutSeconds;
            pendingRunningGameJoinRequest = pending;
            return ReferenceEquals(pendingRunningGameJoinRequest, pending);
        }

        private bool IsRunningGameJoinRequestClientNativeProofCurrent(
            ActorOperationSessionBinding session, SteamLobbyManager lobby)
        {
            if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                session?.Role != ActorOperationSessionRole.Client || lobby == null ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) || !lobby.IsInLobby ||
                lobby.IsHost || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                MainGame.game_started || activeWorldEntryAttempt != null ||
                pendingRunningGameJoinRequest != null)
                return false;

            CSteamID host = new CSteamID(session.HostSteamId);
            bool member = IsCurrentLobbyMember(host);
            bool compatible = member && lobby.IsPeerCompatibilityValidated(host);
            CSteamID local = SteamUser.GetSteamID();
            CSteamID owner = lobby.GetLobbyOwner();
            if (!member || !compatible || local.m_SteamID != session.LocalActorSteamId ||
                owner.m_SteamID != session.HostSteamId ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId, local.m_SteamID,
                    owner.m_SteamID, out ActorOperationSessionBinding current, out _) ||
                !SameWorldEntrySession(session, current) ||
                !IsCurrentWorldEntrySession(session))
                return false;

            return RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(worldEntrySession, session) &&
                ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out current, out _) && SameWorldEntrySession(session, current) &&
                pendingRunningGameJoinRequest == null &&
                activeWorldEntryAttempt == null && !MainGame.game_started;
        }

        // This proof runs as the reliable transport's final guard after all
        // route and membership queries. It must stay passive: native actor,
        // owner, and compatibility reads are performed before queue preparation.
        private bool IsRunningGameJoinRequestClientQueueProofCurrent(
            ActorOperationSessionBinding session, SteamLobbyManager lobby,
            ReliableTransport reliable, long expectedGeneration,
            PendingRunningGameJoinRequest expectedPending)
        {
            CSteamID host = session == null ? CSteamID.Nil :
                new CSteamID(session.HostSteamId);
            if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                session?.Role != ActorOperationSessionRole.Client || lobby == null ||
                reliable == null || !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !ReferenceEquals(Reliable, reliable) || !lobby.IsInLobby || lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                activeWorldEntryAttempt != null || MainGame.game_started ||
                !IsRunningGameJoinRequestPendingProofCurrent(
                    session, expectedGeneration, expectedPending))
                return false;

            if (!LobbyReadySystem.IsPlayerReady(new CSteamID(session.LocalActorSteamId)) ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding current, out _) ||
                !SameWorldEntrySession(session, current) ||
                IsPeerReleased(new CSteamID(session.HostSteamId)))
                return false;

            bool compatible = lobby.HasCachedPeerCompatibility(host.m_SteamID);
            return compatible &&
                RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(Reliable, reliable) &&
                IsRunningGameJoinRequestPendingProofCurrent(
                    session, expectedGeneration, expectedPending);
        }

        private bool IsRunningGameJoinRequestPendingProofCurrent(
            ActorOperationSessionBinding session, long expectedGeneration,
            PendingRunningGameJoinRequest expectedPending)
        {
            if (expectedGeneration != worldEntryAttemptGeneration)
                return false;
            if (expectedPending == null)
                return pendingRunningGameJoinRequest == null;
            return ReferenceEquals(pendingRunningGameJoinRequest, expectedPending) &&
                ReferenceEquals(expectedPending.Session, session) &&
                expectedPending.Host.m_SteamID == session?.HostSteamId &&
                expectedPending.RequestId != 0UL &&
                Time.realtimeSinceStartup < expectedPending.ExpiresAt;
        }

        internal void CancelPendingRunningGameJoin()
        {
            AdvanceWorldEntryAttemptGeneration();
            long cancellingGeneration = worldEntryAttemptGeneration;
            PendingRunningGameJoinRequest pending = pendingRunningGameJoinRequest;
            WorldEntryLoadAttempt attempt = currentRunningGameJoinAttempt;
            ActorOperationSessionBinding session = worldEntrySession;
            ulong requestId = currentRunningGameJoinRequestId;
            if (pending != null && ReferenceEquals(worldEntrySession, pending.Session) &&
                ReferenceEquals(pendingRunningGameJoinRequest, pending))
            {
                SendRunningGameJoinCancel(pending.Session, pending.RequestId,
                    attempt: null, originPending: pending);
                if (worldEntryAttemptGeneration == cancellingGeneration &&
                    ReferenceEquals(worldEntrySession, session) &&
                    ReferenceEquals(pendingRunningGameJoinRequest, pending))
                    pendingRunningGameJoinRequest = null;
            }

            if (attempt != null && session?.Role == ActorOperationSessionRole.Client &&
                requestId != 0UL && ReferenceEquals(worldEntrySession, session))
            {
                // Retain only this accepted attempt's session/generation/request
                // identity for local cleanup reporting. Network egress keeps its
                // own immutable exact cancellation obligation.
                retiredRunningGameJoinAttempt = attempt;
                retiredRunningGameJoinSession = session;
                retiredRunningGameJoinGeneration = cancellingGeneration;
                retiredRunningGameJoinRequestId = requestId;
                SendRunningGameJoinCancel(session, requestId, attempt, originPending: null);

                if (ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                    worldEntryAttemptGeneration == cancellingGeneration &&
                    ReferenceEquals(currentRunningGameJoinAttempt, attempt) &&
                    ReferenceEquals(worldEntrySession, session))
                {
                    activeWorldEntryAttempt = null;
                    worldEntryStartDispatched = false;
                    currentRunningGameJoinAttempt = null;
                    currentRunningGameJoinRequestId = 0UL;
                }
            }

            if (pending != null && worldEntryAttemptGeneration == cancellingGeneration &&
                ReferenceEquals(worldEntrySession, session) && pendingRunningGameJoinRequest == null)
                RaiseRunningGameJoinResolved(pending.Session,
                    pending.RequestId, RunningGameJoinResponseStatus.LobbyChanged, null);
        }

        internal bool CancelPendingRunningGameJoin(
            WorldEntryLoadAttempt expectedAttempt)
        {
            if (expectedAttempt == null ||
                !IsRunningGameJoinCleanupTarget(expectedAttempt))
                return false;

            ActorOperationSessionBinding expectedSession = worldEntrySession;
            long generationBeforeCancel = worldEntryAttemptGeneration;
            ulong expectedRequestId = currentRunningGameJoinRequestId;
            retiredRunningGameJoinAttempt = null;
            retiredRunningGameJoinSession = null;
            retiredRunningGameJoinGeneration = 0;
            retiredRunningGameJoinRequestId = 0UL;
            CancelPendingRunningGameJoin();
            long expectedRetirementGeneration = generationBeforeCancel == long.MaxValue
                ? 1
                : generationBeforeCancel + 1;
            if (!ReferenceEquals(worldEntrySession, expectedSession) ||
                worldEntryAttemptGeneration != expectedRetirementGeneration ||
                activeWorldEntryAttempt != null ||
                currentRunningGameJoinAttempt != null || expectedRequestId == 0UL ||
                !ReferenceEquals(retiredRunningGameJoinAttempt, expectedAttempt) ||
                !ReferenceEquals(retiredRunningGameJoinSession, expectedSession) ||
                retiredRunningGameJoinGeneration != expectedRetirementGeneration ||
                retiredRunningGameJoinRequestId != expectedRequestId)
                return false;
            return true;
        }

        internal void HandleRunningGameJoinRequest(CSteamID sender, ref MsgReader reader)
        {
            if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                !RunningGameJoinCodec.TryReadRequest(ref reader,
                    out ulong lobbyId, out ulong hostId, out ulong epoch,
                    out ulong requestId, out ulong actorId))
                return;

            ActorOperationSessionBinding session = worldEntrySession;
            if (session?.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                actorId != sender.m_SteamID || sender == CSteamID.Nil ||
                lobbyId != session.LobbyId || hostId != session.HostSteamId ||
                epoch != session.Epoch ||
                !IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage())
                return;

            if (acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin existing))
            {
                if (Time.realtimeSinceStartup >= existing.ExpiresAt)
                {
                    if (acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                            out AcceptedRunningGameJoin current) &&
                        ReferenceEquals(existing, current))
                    {
                        acceptedRunningGameJoins.Remove(sender.m_SteamID);
                        RetireRunningJoinAttemptRecords(existing.Attempt);
                    }
                }
                else
                {
                    if (existing.RequestId == requestId &&
                        IsAcceptedRunningGameJoinCurrent(existing))
                    {
                        bool currentSender = IsCurrentRunningJoinRequestSender(sender, session);
                        bool requestSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
                        bool exactAcceptedSlot = acceptedRunningGameJoins.TryGetValue(
                            sender.m_SteamID, out AcceptedRunningGameJoin afterCallback) &&
                            ReferenceEquals(afterCallback, existing);
                        if (currentSender && requestSchema && exactAcceptedSlot)
                            SendRunningGameJoinResponse(existing, RunningGameJoinResponseStatus.Accepted);
                        return;
                    }
                    bool busySenderCurrent = IsCurrentRunningJoinRequestSender(sender, session);
                    bool busyRequestSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
                    bool exactBusySlot = acceptedRunningGameJoins.TryGetValue(
                        sender.m_SteamID, out AcceptedRunningGameJoin afterBusyCallback) &&
                        ReferenceEquals(afterBusyCallback, existing);
                    if (busySenderCurrent && busyRequestSchema && exactBusySlot &&
                        RememberRunningGameJoinRequest(sender.m_SteamID, requestId))
                        SendRunningGameJoinResponse(session, sender, requestId,
                            RunningGameJoinResponseStatus.Busy, null);
                    return;
                }
            }

            RunningWorldJoinHostAdmissionState admission =
                GetNewHostPeerLobbyAdmissionState();
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage())
                return;
            if (admission != RunningWorldJoinHostAdmissionState.RunningWorld)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.HostLoading, null);
                return;
            }
            bool ready = LobbyReadySystem.IsPlayerReady(sender);
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage())
                return;
            if (!ready)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.NotReady, null);
                return;
            }
            bool saveAvailable = IsActiveHostSaveAvailable();
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage())
                return;
            if (!saveAvailable)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.SlotUnavailable, null);
                return;
            }

            admission = GetNewHostPeerLobbyAdmissionState();
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()) return;
            if (admission != RunningWorldJoinHostAdmissionState.RunningWorld)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.HostLoading, null);
                return;
            }
            ready = LobbyReadySystem.IsPlayerReady(sender);
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()) return;
            if (!ready)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.NotReady, null);
                return;
            }
            saveAvailable = IsActiveHostSaveAvailable();
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage()) return;
            if (!saveAvailable)
            {
                if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                    !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                    !RememberRunningGameJoinRequest(sender.m_SteamID, requestId)) return;
                SendRunningGameJoinResponse(session, sender, requestId,
                    RunningGameJoinResponseStatus.SlotUnavailable, null);
                return;
            }

            bool capturedHostSave = TryCaptureActiveHostSave(out MainGame hostGame,
                out GameSave hostSave, out SaveSlotData hostSlot,
                out string slot);
            bool currentAfterSaveCapture = IsCurrentRunningJoinRequestSender(sender, session);
            bool schemaAfterSaveCapture = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            if (!currentAfterSaveCapture || !schemaAfterSaveCapture)
                return;
            if (!capturedHostSave)
            {
                if (RememberRunningGameJoinRequest(sender.m_SteamID, requestId))
                    SendRunningGameJoinResponse(session, sender, requestId,
                        RunningGameJoinResponseStatus.SlotUnavailable, null);
                return;
            }
            ulong loadId = CreateNonzeroRandomId();
            WorldEntryLoadAttempt attempt = null;
            ulong activeWorldGeneration = ActiveWorldGenerationId;
            bool attemptCreated = loadId != 0UL && activeWorldGeneration != 0UL &&
                WorldEntryLoadAttempt.TryCreate(
                    session, activeWorldGeneration, loadId, isNewGame: false, slot,
                    new[] { session.HostSteamId, sender.m_SteamID },
                    out attempt);
            bool pairCurrent = attemptCreated && IsRunningGameJoinPairCurrent(attempt, session);
            bool currentAfterPairProof = IsCurrentRunningJoinRequestSender(sender, session);
            bool schemaAfterPairProof = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            if (!currentAfterPairProof || !schemaAfterPairProof)
                return;
            if (!pairCurrent)
            {
                if (RememberRunningGameJoinRequest(sender.m_SteamID, requestId))
                    SendRunningGameJoinResponse(session, sender, requestId,
                        RunningGameJoinResponseStatus.LobbyChanged, null);
                return;
            }

            var accepted = new AcceptedRunningGameJoin
            {
                Session = session,
                Peer = sender,
                RequestId = requestId,
                Attempt = attempt,
                HostGame = hostGame,
                HostSave = hostSave,
                HostSlot = hostSlot,
                HostSlotFilename = slot,
                ExpiresAt = Time.realtimeSinceStartup + RunningJoinAttemptTimeoutSeconds
            };
            if (!RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted))
                return;
            // A campaign slot reaches a running joiner only from the host's
            // typed world for this session, or from the released world of a
            // session that started a new game. Without either the join could
            // only wait out the source-admission window and fail, so it is
            // refused now, with its reason. The pair and the host save are
            // proven first, so a transient state keeps its own answer.
            bool campaignServable = true;
            CheckRunningJoinCampaignSlot(session, attempt.WorldGenerationId, slot,
                ref campaignServable);
            if (!IsCurrentRunningJoinRequestSender(sender, session) ||
                !RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage() ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted))
                return;
            if (!campaignServable)
            {
                if (RememberRunningGameJoinRequest(sender.m_SteamID, requestId))
                    SendRunningGameJoinResponse(session, sender, requestId,
                        RunningGameJoinResponseStatus.CampaignUnavailable, null);
                return;
            }
            bool authorityBeforeAcceptance = IsCurrentRunningJoinRequestSender(sender, session);
            bool schemaBeforeAcceptance = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            if (!authorityBeforeAcceptance || !schemaBeforeAcceptance ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted) ||
                acceptedRunningGameJoins.ContainsKey(sender.m_SteamID) ||
                !RememberRunningGameJoinRequest(sender.m_SteamID, requestId) ||
                !seenRunningGameJoinRequests.TryGetValue(sender.m_SteamID,
                    out Queue<ulong> acceptedNonceLedger) ||
                !acceptedNonceLedger.Contains(requestId)) return;
            acceptedRunningGameJoins[sender.m_SteamID] = accepted;

            // Publish the exact accepted pair before enabling/spawning the
            // host-side peer avatar. Admission callbacks may synchronously
            // enumerate the lobby and must see this request's authority.
            OnlineCoopManager online = OnlineCoopManager.Instance;
            bool enabled = online?.IsOnlineCoopEnabled == true;
            bool ExactAcceptedActivationCurrent() =>
                acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin currentActivation) &&
                ReferenceEquals(currentActivation, accepted) &&
                IsAcceptedRunningGameJoinCurrent(accepted);
            bool PrepareCampaignRecords() =>
                CampaignRecordsRuntime.PrepareForRunningGameJoin(this, session, accepted.Attempt,
                    ExactAcceptedActivationCurrent);
            bool enabledForJoin = !enabled
                ? online?.EnableAsHostForRunningGameJoin(sender, PrepareCampaignRecords) == true
                : PrepareCampaignRecords() && NotifyRunningPeerEnteredWorld(online, sender);
            bool acceptedStillOwned = acceptedRunningGameJoins.TryGetValue(
                sender.m_SteamID, out AcceptedRunningGameJoin afterAvatar) &&
                ReferenceEquals(afterAvatar, accepted);
            bool schemaCurrent = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            bool authorityCurrent = IsCurrentRunningJoinRequestSender(sender, session);
            schemaCurrent &= RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            bool readyAfterAvatar = false;
            if (authorityCurrent && schemaCurrent)
            {
                readyAfterAvatar = LobbyReadySystem.IsPlayerReady(sender);
                authorityCurrent &= IsCurrentRunningJoinRequestSender(sender, session);
                schemaCurrent &= RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            }
            RunningWorldJoinHostAdmissionState admissionAfterAvatar =
                RunningWorldJoinHostAdmissionState.Unavailable;
            bool admissionChecked = authorityCurrent && schemaCurrent && readyAfterAvatar;
            if (admissionChecked)
            {
                admissionAfterAvatar = GetNewHostPeerLobbyAdmissionState();
                authorityCurrent &= IsCurrentRunningJoinRequestSender(sender, session);
                schemaCurrent &= RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            }
            acceptedStillOwned &= acceptedRunningGameJoins.TryGetValue(
                sender.m_SteamID, out afterAvatar) && ReferenceEquals(afterAvatar, accepted);
            if (!enabledForJoin || !acceptedStillOwned || !schemaCurrent ||
                !authorityCurrent || !readyAfterAvatar ||
                admissionAfterAvatar != RunningWorldJoinHostAdmissionState.RunningWorld ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted))
            {
                bool schemaRefused = !schemaCurrent;
                bool removedOwnAcceptance = false;
                if (authorityCurrent && acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                        out AcceptedRunningGameJoin current) && ReferenceEquals(current, accepted))
                {
                    acceptedRunningGameJoins.Remove(sender.m_SteamID);
                    removedOwnAcceptance = true;
                    bool cleanupAuthority = IsCurrentRunningJoinRequestSender(sender, session);
                    bool cleanupSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
                    schemaRefused |= !cleanupSchema;
                    bool noSuccessor = !acceptedRunningGameJoins.ContainsKey(sender.m_SteamID);
                    bool exactLedger = seenRunningGameJoinRequests.TryGetValue(
                        sender.m_SteamID, out Queue<ulong> currentNonceLedger) &&
                        ReferenceEquals(currentNonceLedger, acceptedNonceLedger) &&
                        currentNonceLedger.Contains(requestId);
                    if (cleanupAuthority && noSuccessor &&
                        exactLedger && ReferenceEquals(OnlineCoopManager.Instance, online))
                        online?.HandlePeerLeftLobby(sender, "running join canceled");

                    // Cleanup callbacks can rebind the actor/session or replace
                    // its request ledger. Roll back only this exact admitted
                    // nonce after fresh authority and exact-ledger proof.
                    authorityCurrent = IsCurrentRunningJoinRequestSender(sender, session);
                    bool postCleanupSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
                    schemaRefused |= !postCleanupSchema;
                    bool exactSessionManager = ReferenceEquals(this, SteamP2PManager.Instance) &&
                        ReferenceEquals(worldEntrySession, session) &&
                        ReferenceEquals(OnlineCoopManager.Instance, online);
                    bool exactPostCleanupLedger = seenRunningGameJoinRequests.TryGetValue(
                        sender.m_SteamID, out currentNonceLedger) &&
                        ReferenceEquals(currentNonceLedger, acceptedNonceLedger) &&
                        currentNonceLedger.Contains(requestId);
                    if (schemaRefused && authorityCurrent && exactSessionManager &&
                        exactPostCleanupLedger && !acceptedRunningGameJoins.ContainsKey(sender.m_SteamID))
                        ForgetRunningGameJoinRequest(session, sender.m_SteamID,
                            requestId, acceptedNonceLedger);
                }
                bool responseAuthority = removedOwnAcceptance && authorityCurrent &&
                    IsCurrentRunningJoinRequestSender(sender, session);
                bool responseSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
                bool noAcceptedSuccessor = !acceptedRunningGameJoins.ContainsKey(sender.m_SteamID);
                if (removedOwnAcceptance && responseAuthority && responseSchema &&
                    noAcceptedSuccessor &&
                    ReferenceEquals(SteamP2PManager.Instance, this) &&
                    ReferenceEquals(worldEntrySession, session) &&
                    ReferenceEquals(OnlineCoopManager.Instance, online))
                    SendRunningGameJoinResponse(session, sender, requestId,
                        RunningGameJoinResponseStatus.HostLoading, null);
                return;
            }
            bool finalAuthority = IsCurrentRunningJoinRequestSender(sender, session);
            bool finalSchema = RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage();
            bool finalAcceptedOwnsSlot = acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                out AcceptedRunningGameJoin currentAccepted) && ReferenceEquals(currentAccepted, accepted);
            if (finalAuthority && finalSchema && finalAcceptedOwnsSlot &&
                IsAcceptedRunningJoinHostSaveCurrent(accepted) &&
                RunningGameJoinRequestWireProtocolVocabulary.EnsureCoverage())
                SendRunningGameJoinResponse(accepted, RunningGameJoinResponseStatus.Accepted);
        }

        private static bool NotifyRunningPeerEnteredWorld(
            OnlineCoopManager online, CSteamID peer)
        {
            if (online == null || peer == CSteamID.Nil) return false;
            online.HandlePeerEnteredLobby(peer);
            return true;
        }

        internal void HandleRunningGameJoinResponse(CSteamID sender, ref MsgReader reader)
        {
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !RunningGameJoinCodec.TryReadResponse(ref reader,
                    out RunningGameJoinResponse response))
                return;

            PendingRunningGameJoinRequest pending = pendingRunningGameJoinRequest;
            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (pending == null || session?.Role != ActorOperationSessionRole.Client ||
                sender.m_SteamID != session.HostSteamId || sender != pending.Host ||
                response.LobbyId != session.LobbyId ||
                response.HostSteamId != session.HostSteamId ||
                response.SessionEpoch != session.Epoch ||
                response.RequestId != pending.RequestId ||
                response.ActorSteamId != session.LocalActorSteamId ||
                !ReferenceEquals(pending.Session, session) ||
                Time.realtimeSinceStartup > pending.ExpiresAt ||
                !IsCurrentWorldEntrySession(session))
                return;
            bool accepted = response.Status == RunningGameJoinResponseStatus.Accepted &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                response.Attempt != null && !MainGame.game_started &&
                activeWorldEntryAttempt == null &&
                IsRunningGameJoinPairCurrent(response.Attempt, session);
            // Pair/session validation performs native owner/member queries.
            // Do not consume the pending request or adopt a descriptor if one
            // of those callbacks installed a replacement request or binding.
            if (!IsRunningJoinResponseClientProofCurrent(session, lobby, pending) ||
                !ReferenceEquals(pendingRunningGameJoinRequest, pending) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(pending.Session, session) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                accepted && (MainGame.game_started || activeWorldEntryAttempt != null))
                return;

            pendingRunningGameJoinRequest = null;
            if (!accepted)
            {
                RaiseRunningGameJoinResolved(session, response.RequestId,
                    response.Status == RunningGameJoinResponseStatus.Accepted
                        ? RunningGameJoinResponseStatus.LobbyChanged
                        : response.Status,
                    null);
                return;
            }

            // The accepted response is this session's, for this pending request
            // and this account (all proven above), so its serial mark is
            // admitted for exactly that session. The world this response loads
            // acquires its drop lifetime afterwards and continues from it.
            AdmitDropSerialHighWater(session, response.ActorSteamId, response.DropSerialHighWater);

            // The typed response is the only authority to adopt this pair. The
            // initial GAME_START path remains disabled for a running-lobby client.
            activeWorldEntryAttempt = response.Attempt;
            AdvanceWorldEntryAttemptGeneration();
            if (!StageWorldGeneration(response.Attempt, session, runningJoin: true))
            {
                activeWorldEntryAttempt = null;
                AdvanceWorldEntryAttemptGeneration();
                RaiseRunningGameJoinResolved(session, response.RequestId,
                    RunningGameJoinResponseStatus.LobbyChanged, null);
                return;
            }
            worldEntryStartDispatched = true;
            currentRunningGameJoinAttempt = response.Attempt;
            currentRunningGameJoinRequestId = response.RequestId;
            long resolutionGeneration = worldEntryAttemptGeneration;
            RaiseRunningGameJoinResolved(session, response.RequestId,
                RunningGameJoinResponseStatus.Accepted, response.Attempt);
            if (IsRunningJoinResponseSessionProofCurrent(session, lobby) &&
                worldEntryAttemptGeneration == resolutionGeneration &&
                RunningGameJoinCodec.EnsureResponseFieldCoverage() &&
                ReferenceEquals(currentRunningGameJoinAttempt, response.Attempt) &&
                currentRunningGameJoinRequestId == response.RequestId)
                DispatchGameStartReceived(sender, response.Attempt);
        }

        private bool IsRunningJoinResponseSessionProofCurrent(
            ActorOperationSessionBinding session, SteamLobbyManager lobby)
        {
            return session != null && ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby?.IsInLobby == true &&
                lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                    session.HostSteamId, out ActorOperationSessionBinding current, out _) &&
                ReferenceEquals(current, session) && SameWorldEntrySession(session, current) &&
                ActorOperationSession.TryGetLocalBinding(session.LobbyId, session.LocalActorSteamId,
                    out ActorOperationSessionBinding local) && ReferenceEquals(local, session);
        }

        private bool IsRunningJoinResponseClientProofCurrent(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, PendingRunningGameJoinRequest pending) =>
            RunningGameJoinCodec.EnsureResponseFieldCoverage() &&
            session?.Role == ActorOperationSessionRole.Client && lobby?.IsHost == false &&
            IsRunningJoinResponseSessionProofCurrent(session, lobby) && pending != null &&
            ReferenceEquals(pendingRunningGameJoinRequest, pending) && ReferenceEquals(pending.Session, session) &&
            pending.Host.m_SteamID == session.HostSteamId && Time.realtimeSinceStartup < pending.ExpiresAt &&
            !IsPeerReleased(pending.Host) && lobby.HasCachedPeerCompatibility(session.HostSteamId);

        internal void HandleRunningGameJoinCancel(CSteamID sender, ref MsgReader reader)
        {
            if (!RunningGameJoinCodec.TryReadCancel(ref reader,
                    out ulong lobbyId, out ulong hostId, out ulong epoch,
                    out ulong requestId, out ulong actorId, out ulong loadId))
                return;
            ActorOperationSessionBinding session = worldEntrySession;
            if (session?.Role != ActorOperationSessionRole.Host ||
                sender == CSteamID.Nil || actorId != sender.m_SteamID ||
                lobbyId != session.LobbyId || hostId != session.HostSteamId ||
                epoch != session.Epoch ||
                !acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin accepted) ||
                accepted.RequestId != requestId ||
                (loadId != 0UL && accepted.Attempt.LoadId != loadId) ||
                !ReferenceEquals(accepted.Session, session) ||
                !IsAcceptedRunningGameJoinCurrent(accepted))
                return;
            if (!RunningGameJoinCancelVocabulary.EnsureCoverage() ||
                !IsRunningJoinResponseSessionProofCurrent(session, SteamLobbyManager.Instance) ||
                IsPeerReleased(sender) || !IsAcceptedRunningJoinHostSaveCurrent(accepted)) return;
            if (acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin current) &&
                ReferenceEquals(current, accepted))
            {
                acceptedRunningGameJoins.Remove(sender.m_SteamID);
                RetireRunningJoinAttemptRecords(accepted.Attempt);
            }
        }

        private void SendRunningGameJoinCancel(ActorOperationSessionBinding session,
            ulong requestId, WorldEntryLoadAttempt attempt,
            PendingRunningGameJoinRequest originPending)
        {
            if (!TryCaptureRunningGameJoinCancelObligation(session, requestId,
                    attempt, originPending, out RunningGameJoinCancelObligation obligation))
                return;

            // Older unsent cancels must enter the reliable lane first. A failed
            // admission is retained only while its exact originating operation
            // and session are still current.
            if (pendingRunningGameJoinCancels.Count == 0 &&
                !runningGameJoinCancelFlushActive)
            {
                ReliableTransport reliable = obligation.Reliable;
                if (!IsRunningGameJoinCancelQueueEligible(obligation) ||
                    !IsRunningGameJoinCancelOriginCurrent(obligation))
                    return;
                bool published = false;
                bool queued = reliable.TryQueueGuardedBatch(
                    new[] { obligation.Host }, obligation.Message,
                    Multiplayer.LobbyReadySystem.READY_CHANNEL,
                    () => published
                        ? IsRunningJoinCancelSendProofCurrent(obligation)
                        : IsRunningGameJoinCancelOriginCurrent(obligation));
                if (queued)
                {
                    if (IsRunningGameJoinCancelOriginCurrent(obligation))
                    {
                        // The queue owns its immutable copy now. Later local
                        // attempts cannot revoke this exact session-bound send.
                        published = true;
                        return;
                    }
                    return;
                }
            }

            if (!IsRunningGameJoinCancelOriginCurrent(obligation) ||
                !IsRunningGameJoinCancelQueueEligible(obligation) ||
                pendingRunningGameJoinCancels.Count >= MaxPendingRunningGameJoinCancels ||
                !IsRunningGameJoinCancelOriginCurrent(obligation))
                return;
            pendingRunningGameJoinCancels.Enqueue(obligation);
        }

        private bool TryCaptureRunningGameJoinCancelObligation(
            ActorOperationSessionBinding session, ulong requestId,
            WorldEntryLoadAttempt attempt,
            PendingRunningGameJoinRequest originPending,
            out RunningGameJoinCancelObligation obligation)
        {
            obligation = null;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            if (!RunningGameJoinCancelVocabulary.EnsureCoverage() ||
                session?.Role != ActorOperationSessionRole.Client || requestId == 0UL ||
                lobby == null || reliable == null ||
                (attempt == null) == (originPending == null))
                return false;

            var candidate = new RunningGameJoinCancelObligation
            {
                Session = session,
                Lobby = lobby,
                Reliable = reliable,
                Host = new CSteamID(session.HostSteamId),
                RequestId = requestId,
                OriginGeneration = worldEntryAttemptGeneration,
                OriginAttempt = attempt,
                OriginPending = originPending
            };
            if (!IsRunningGameJoinCancelOriginCurrent(candidate)) return false;
            candidate.Message = RunningGameJoinCodec.WriteCancel(
                session, requestId, attempt);
            if (candidate.Message == null ||
                !IsRunningGameJoinCancelQueueEligible(candidate) ||
                !IsRunningGameJoinCancelOriginCurrent(candidate))
                return false;
            obligation = candidate;
            return true;
        }

        private bool TryQueuePendingRunningGameJoinCancel(
            RunningGameJoinCancelObligation obligation)
        {
            if (!IsRunningGameJoinCancelQueueEligible(obligation)) return false;
            bool queued = obligation.Reliable.TryQueueGuardedBatch(
                new[] { obligation.Host }, obligation.Message,
                Multiplayer.LobbyReadySystem.READY_CHANNEL,
                () => IsRunningJoinCancelSendProofCurrent(obligation));
            return queued && IsRunningJoinCancelSendProofCurrent(obligation);
        }

        private bool TryFlushPendingRunningGameJoinCancels()
        {
            if (pendingRunningGameJoinCancels.Count == 0) return true;
            if (runningGameJoinCancelFlushActive) return false;
            runningGameJoinCancelFlushActive = true;
            try
            {
                while (pendingRunningGameJoinCancels.Count > 0)
                {
                    RunningGameJoinCancelObligation obligation =
                        pendingRunningGameJoinCancels.Peek();
                    if (!IsRunningGameJoinCancelScopeCurrent(obligation))
                    {
                        if (pendingRunningGameJoinCancels.Count > 0 &&
                            ReferenceEquals(pendingRunningGameJoinCancels.Peek(), obligation))
                            pendingRunningGameJoinCancels.Dequeue();
                        continue;
                    }
                    if (!IsRunningGameJoinCancelQueueEligible(obligation))
                    {
                        if (!IsRunningGameJoinCancelScopeCurrent(obligation))
                        {
                            if (pendingRunningGameJoinCancels.Count > 0 &&
                                ReferenceEquals(pendingRunningGameJoinCancels.Peek(), obligation))
                                pendingRunningGameJoinCancels.Dequeue();
                            continue;
                        }
                        return false;
                    }
                    bool queued = TryQueuePendingRunningGameJoinCancel(obligation);
                    if (!queued)
                    {
                        if (!IsRunningGameJoinCancelScopeCurrent(obligation))
                        {
                            if (pendingRunningGameJoinCancels.Count > 0 &&
                                ReferenceEquals(pendingRunningGameJoinCancels.Peek(), obligation))
                                pendingRunningGameJoinCancels.Dequeue();
                            continue;
                        }
                        return false;
                    }
                    if (pendingRunningGameJoinCancels.Count > 0 &&
                        ReferenceEquals(pendingRunningGameJoinCancels.Peek(), obligation))
                        pendingRunningGameJoinCancels.Dequeue();
                }
                return true;
            }
            finally
            {
                runningGameJoinCancelFlushActive = false;
            }
        }

        // The stored obligation is immutable and actor/session/transport scoped.
        // This callback-free guard remains valid across later local generations,
        // but a replacement actor, owner/session, lobby, or endpoint cannot use it.
        private bool IsRunningJoinCancelSendProofCurrent(
            RunningGameJoinCancelObligation obligation) =>
            IsRunningGameJoinCancelScopeCurrent(obligation);

        private bool IsRunningGameJoinCancelOriginCurrent(
            RunningGameJoinCancelObligation obligation)
        {
            if (!IsRunningGameJoinCancelScopeCurrent(obligation) ||
                worldEntryAttemptGeneration != obligation.OriginGeneration)
                return false;
            if (obligation.OriginAttempt != null)
                return ReferenceEquals(activeWorldEntryAttempt, obligation.OriginAttempt) &&
                    ReferenceEquals(currentRunningGameJoinAttempt, obligation.OriginAttempt) &&
                    currentRunningGameJoinRequestId == obligation.RequestId &&
                    obligation.OriginAttempt.MatchesSession(obligation.Session);
            PendingRunningGameJoinRequest pending = obligation.OriginPending;
            return pending != null && ReferenceEquals(pendingRunningGameJoinRequest, pending) &&
                ReferenceEquals(pending.Session, obligation.Session) &&
                pending.Host.m_SteamID == obligation.Session.HostSteamId &&
                pending.RequestId == obligation.RequestId &&
                activeWorldEntryAttempt == null && currentRunningGameJoinAttempt == null &&
                currentRunningGameJoinRequestId == 0UL;
        }

        private bool IsRunningGameJoinCancelScopeCurrent(
            RunningGameJoinCancelObligation obligation)
        {
            if (!RunningGameJoinCancelVocabulary.EnsureCoverage() ||
                obligation == null || obligation.Session?.Role != ActorOperationSessionRole.Client ||
                obligation.RequestId == 0UL || obligation.Host.m_SteamID == 0UL ||
                obligation.Host.m_SteamID != obligation.Session.HostSteamId ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, obligation.Session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, obligation.Lobby) ||
                !ReferenceEquals(Reliable, obligation.Reliable) ||
                obligation.Lobby == null || obligation.Reliable == null ||
                obligation.Lobby.IsHost ||
                obligation.Lobby.CurrentLobbyID.m_SteamID != obligation.Session.LobbyId ||
                IsPeerReleased(obligation.Host))
                return false;
            return ActorOperationSession.TryGetCurrent(obligation.Session.LobbyId,
                    obligation.Session.LocalActorSteamId, obligation.Session.HostSteamId,
                    out ActorOperationSessionBinding current, out _) &&
                ReferenceEquals(current, obligation.Session) &&
                SameWorldEntrySession(obligation.Session, current) &&
                ActorOperationSession.TryGetLocalBinding(obligation.Session.LobbyId,
                    obligation.Session.LocalActorSteamId,
                    out ActorOperationSessionBinding local) &&
                ReferenceEquals(local, obligation.Session) &&
                obligation.Lobby.HasCachedPeerCompatibility(
                    obligation.Session.HostSteamId);
        }

        private bool IsRunningGameJoinCancelQueueEligible(
            RunningGameJoinCancelObligation obligation)
        {
            if (!IsRunningGameJoinCancelScopeCurrent(obligation) ||
                !IsCurrentLobbyMember(obligation.Host) ||
                !IsRunningGameJoinCancelScopeCurrent(obligation) ||
                !obligation.Lobby.IsPeerCompatibilityValidated(obligation.Host) ||
                !IsRunningGameJoinCancelScopeCurrent(obligation) ||
                !IsCurrentWorldEntrySession(obligation.Session))
                return false;
            return IsRunningGameJoinCancelScopeCurrent(obligation);
        }

        internal bool TryHandleRunningGameJoinReady(
            CSteamID sender, ref MsgReader reader)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (session?.Role != ActorOperationSessionRole.Host ||
                !acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin accepted))
                return false;

            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadCodec.TryReadReady(ref reader, accepted.Attempt) ||
                accepted.Peer != sender || !accepted.Attempt.Contains(sender.m_SteamID) ||
                !ReferenceEquals(accepted.Session, session))
                return true;

            // Duplicate authenticated Ready frames can arrive from inside a queue
            // proof callback. Consume them without starting another preflight while
            // this exact accepted row already has a handoff owner.
            if (accepted.HandoffInProgress) return true;

            accepted.HandoffInProgress = true;
            try
            {
                if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    !IsAcceptedRunningGameJoinCurrent(accepted) ||
                    !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage())
                    return true;

                // A duplicate Ready is an idempotent acknowledgement. Only its first
                // authenticated receipt renews this phase; transport retries never do.
                if (!accepted.ReadyReceived)
                {
                    accepted.ReadyReceived = true;
                    accepted.ExpiresAt = Time.realtimeSinceStartup +
                        RunningJoinAttemptTimeoutSeconds;
                    TryQueueAcceptedRunningGameJoinHandoffReserved(accepted);
                }
                return true;
            }
            finally
            {
                accepted.HandoffInProgress = false;
            }
        }

        private void TryQueueAcceptedRunningGameJoinHandoff(
            AcceptedRunningGameJoin accepted)
        {
            if (accepted == null || accepted.HandoffInProgress) return;
            accepted.HandoffInProgress = true;
            try
            {
                TryQueueAcceptedRunningGameJoinHandoffReserved(accepted);
            }
            finally
            {
                accepted.HandoffInProgress = false;
            }
        }

        private void TryQueueAcceptedRunningGameJoinHandoffReserved(
            AcceptedRunningGameJoin accepted)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                accepted == null || !accepted.ReadyReceived) return;
            if (!IsAcceptedRunningGameJoinCurrent(accepted))
            {
                RetireStaleAcceptedRunningGameJoin(accepted);
                return;
            }

            if (!accepted.HostReadyQueued &&
                !SendRunningGameJoinHostReady(accepted)) return;
            if (!accepted.HostReadyQueued || accepted.PrepareSent ||
                !IsAcceptedRunningGameJoinCurrent(accepted)) return;

            byte[] prepare = WorldEntryLoadCodec.WriteBarrier(
                accepted.Attempt, WorldEntryBarrierPhase.Prepare);
            if (prepare == null ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()) return;
            SendRunningGameJoinBarrier(accepted, WorldEntryBarrierPhase.Prepare);
        }

        private void RetireStaleAcceptedRunningGameJoin(
            AcceptedRunningGameJoin accepted)
        {
            if (accepted == null || accepted.Peer == CSteamID.Nil ||
                Time.realtimeSinceStartup >= accepted.ExpiresAt ||
                !acceptedRunningGameJoins.TryGetValue(accepted.Peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, accepted)) return;
            acceptedRunningGameJoins.Remove(accepted.Peer.m_SteamID);
            RetireRunningJoinAttemptRecords(accepted.Attempt);
        }

        private bool SendRunningGameJoinHostReady(
            AcceptedRunningGameJoin accepted)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                accepted == null || !accepted.ReadyReceived ||
                accepted.HostReadyQueued || accepted.HostReadyQueueInProgress ||
                Time.realtimeSinceStartup < accepted.NextHostReadyQueueAt ||
                !IsAcceptedRunningGameJoinCurrent(accepted)) return false;

            ActorOperationSessionBinding session = accepted.Session;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            CSteamID peer = accepted.Peer;
            byte[] message = WorldEntryLoadCodec.WriteReady(accepted.Attempt);
            if (message == null || session?.Role != ActorOperationSessionRole.Host ||
                lobby == null || reliable == null || peer == CSteamID.Nil ||
                !IsAcceptedRunningGameJoinReadyHandoffProofCurrent(
                    accepted, session, lobby, reliable, peer, message,
                    isHostReady: true)) return false;

            accepted.HostReadyQueueInProgress = true;
            accepted.HostReadyQueueAttempts++;
            accepted.NextHostReadyQueueAt = Time.realtimeSinceStartup +
                RunningJoinBarrierQueueRetrySeconds;
            bool queued = false;
            try
            {
                queued = reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>
                    IsAcceptedRunningGameJoinReadyHandoffProofCurrent(
                        accepted, session, lobby, reliable, peer, message,
                        isHostReady: true));
            }
            finally
            {
                accepted.HostReadyQueueInProgress = false;
            }

            // Queue callbacks can replace the accepted peer, session, transport,
            // lobby membership, or pinned live campaign. A stale handoff can never
            // authorize its following Prepare.
            if (!queued ||
                !IsAcceptedRunningGameJoinReadyHandoffProofCurrent(
                    accepted, session, lobby, reliable, peer, message,
                    isHostReady: true)) return false;

            accepted.HostReadyQueued = true;
            accepted.NextPrepareQueueAt = Time.realtimeSinceStartup;
            return true;
        }

        internal bool TryHandleRunningGameJoinBarrier(
            CSteamID sender, ref MsgReader reader)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                session?.Role != ActorOperationSessionRole.Host ||
                !acceptedRunningGameJoins.TryGetValue(sender.m_SteamID,
                    out AcceptedRunningGameJoin accepted))
                return false;

            // The newcomer's Prepared is the report frame (it carries its installed-
            // checkpoint receipt); the old 43-byte Prepared is refused by its length.
            // The pair never compares the receipt with the live head, which has moved
            // on with the running world. It judges it against the checkpoint the host
            // served this exact joiner under this exact pair attempt (see below).
            if (!WorldEntryLoadCodec.TryReadPrepared(ref reader, accepted.Attempt,
                    out WorldEntryInstalledReceipt installed) || !accepted.ReadyReceived ||
                !accepted.PrepareSent || !ReferenceEquals(accepted.Session, session) ||
                accepted.Peer != sender ||
                !IsAcceptedRunningGameJoinCurrent(accepted) ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage())
                return true;

            // The report is judged before anything acts on it: before the newcomer
            // notice is confirmed and before Release. A report that is not judged, or
            // that does not match what the host served, drops exactly this accepted
            // join; the joiner then waits out its release timeout.
            WorldEntryInstalledReceipt held = accepted.InstalledReceipt;
            if (held != null && !held.Equals(installed))
            {
                RefuseRunningJoinReceipt(accepted, session, sender.m_SteamID,
                    "it reported a different installed checkpoint than the one the host accepted from it");
                return true;
            }
            if (held == null || !accepted.ReleaseSent)
            {
                string refusal = null;
                bool judged = false;
                JudgeRunningJoinInstalledReceipt(accepted.Attempt, sender.m_SteamID, installed,
                    ref refusal, ref judged);
                if (!IsExactAcceptedRunningGameJoin(accepted, session)) return true;
                if (!judged || !string.IsNullOrEmpty(refusal))
                {
                    RefuseRunningJoinReceipt(accepted, session, sender.m_SteamID,
                        string.IsNullOrEmpty(refusal)
                            ? "the host could not check what it installed"
                            : refusal);
                    return true;
                }
                accepted.InstalledReceipt = installed;
            }
            if (!IsAcceptedRunningGameJoinCurrent(accepted) ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage())
                return true;

            // The installed receipt confirms a newcomer's publication notice: from
            // here the host stops resending it. Anything else changes nothing.
            ConfirmRunningJoinNewcomerPublication(sender.m_SteamID, installed);

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            byte[] release = WorldEntryLoadCodec.WriteBarrier(
                accepted.Attempt, WorldEntryBarrierPhase.Release);
            if (accepted.ReleaseInProgress || lobby == null || reliable == null || release == null ||
                !IsAcceptedRunningGameJoinBarrierEgressPrepared(
                    accepted, session, lobby, reliable, sender, release, accepted.ReleaseSent) ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, sender,
                    WorldEntryBarrierPhase.Release, release, accepted.ReleaseSent))
                return true;

            // This is an in-flight reentrancy guard only. ReleaseSent means the
            // host has attempted the frame, not that unreliable delivery is
            // certain; duplicate Prepared frames deliberately retry the batch.
            accepted.ReleaseInProgress = true;
            accepted.ReleaseSent = true;
            accepted.ExpiresAt = Time.realtimeSinceStartup + RunningJoinAttemptTimeoutSeconds;
            bool releaseSent = SendRunningGameJoinBarrier(accepted,
                WorldEntryBarrierPhase.Release, reliableFallback: true);
            accepted.ReleaseInProgress = false;
            if (releaseSent && IsAcceptedRunningGameJoinCurrent(accepted) &&
                WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, sender,
                    WorldEntryBarrierPhase.Release, release, requireReleaseSent: true))
                CompleteAcceptedRunningGameJoinReleaseIfCurrent(
                    accepted, session, lobby, reliable, sender, release);
            return true;
        }

        // Identity only, no queries: this accepted join is still the one held for its
        // peer, in the session it was accepted under. A judge or a report callback may
        // have replaced or removed it.
        private bool IsExactAcceptedRunningGameJoin(AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session) =>
            accepted != null && session != null &&
            ReferenceEquals(this, SteamP2PManager.Instance) &&
            ReferenceEquals(worldEntrySession, session) &&
            ReferenceEquals(accepted.Session, session) &&
            acceptedRunningGameJoins.TryGetValue(accepted.Peer.m_SteamID,
                out AcceptedRunningGameJoin current) &&
            ReferenceEquals(current, accepted);

        /// <summary>
        /// Drops exactly <paramref name="accepted"/>, the join whose installed receipt was
        /// refused, and nothing else: no Release, no presentation membership, no newcomer
        /// confirmation. The joiner is told nothing new; it leaves the loading screen after
        /// its release wait. The join is removed first, and the log and the host's chat line
        /// follow, because they run callbacks.
        /// </summary>
        private void RefuseRunningJoinReceipt(AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session, ulong joiner, string reason)
        {
            if (!IsExactAcceptedRunningGameJoin(accepted, session) ||
                accepted.Peer.m_SteamID != joiner)
                return;
            WorldEntryLoadAttempt attempt = accepted.Attempt;
            acceptedRunningGameJoins.Remove(joiner);
            CoopMod.Logger.LogWarning("[RunningJoin] Dropped the running join of " + joiner +
                ": " + reason);
            RetireRunningJoinAttemptRecords(attempt);
            AnnounceRunningJoinReceiptRefused(joiner);
        }

        private void CompleteAcceptedRunningGameJoinReleaseIfCurrent(
            AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            CSteamID peer,
            byte[] message)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !IsAcceptedRunningGameJoinCurrent(accepted) ||
                !IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, peer,
                    WorldEntryBarrierPhase.Release, message, requireReleaseSent: true)) return;
            if (worldPresentationMembership.AddAcceptedWorldPeer(
                    accepted.Session, accepted.Peer, MainGame.game_started))
            {
                if (!IsAcceptedRunningGameJoinCurrent(accepted) ||
                    !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !IsAcceptedRunningGameJoinBarrierProofCurrent(
                        accepted, session, lobby, reliable, peer,
                        WorldEntryBarrierPhase.Release, message, requireReleaseSent: true)) return;
                BroadcastWorldParticipantRoster();
            }
        }

        /// <summary>
        /// Implemented with the typed checkpoint route: clears
        /// <paramref name="servable"/> when <paramref name="slot"/> is a campaign
        /// slot that no running joiner of this session can be served. Without
        /// it every slot keeps its route as before.
        /// </summary>
        partial void CheckRunningJoinCampaignSlot(ActorOperationSessionBinding session,
            ulong generationId, string slot, ref bool servable);

        private bool RememberRunningGameJoinRequest(ulong peer, ulong requestId)
        {
            if (peer == 0UL || requestId == 0UL) return false;
            if (!seenRunningGameJoinRequests.TryGetValue(peer,
                    out Queue<ulong> seen))
            {
                seen = new Queue<ulong>();
                seenRunningGameJoinRequests.Add(peer, seen);
            }
            if (seen.Contains(requestId)) return false;
            while (seen.Count >= MaxRememberedRunningJoinRequestsPerPeer)
                seen.Dequeue();
            seen.Enqueue(requestId);
            return true;
        }

        private bool ForgetRunningGameJoinRequest(
            ActorOperationSessionBinding expectedSession,
            ulong peer,
            ulong requestId,
            Queue<ulong> expectedLedger)
        {
            if (expectedSession == null || peer == 0UL || requestId == 0UL ||
                expectedLedger == null ||
                !ReferenceEquals(this, SteamP2PManager.Instance) ||
                !ReferenceEquals(worldEntrySession, expectedSession) ||
                !seenRunningGameJoinRequests.TryGetValue(peer, out Queue<ulong> seen) ||
                !ReferenceEquals(seen, expectedLedger) || !seen.Contains(requestId))
                return false;

            var retained = new Queue<ulong>();
            foreach (ulong current in seen)
                if (current != requestId) retained.Enqueue(current);
            if (retained.Count == seen.Count) return false;
            if (retained.Count == 0)
                seenRunningGameJoinRequests.Remove(peer);
            else
                seenRunningGameJoinRequests[peer] = retained;
            return true;
        }

        private void SendRunningGameJoinResponse(
            AcceptedRunningGameJoin accepted,
            RunningGameJoinResponseStatus status)
        {
            if (!RunningGameJoinCodec.EnsureResponseFieldCoverage() || !IsAcceptedRunningGameJoinCurrent(accepted))
                return;
            WorldEntryLoadAttempt attempt =
                status == RunningGameJoinResponseStatus.Accepted ? accepted.Attempt : null;
            // An accepted joiner continues its drop serial past every id of its
            // account this host knows. The ledger only grows, so a repeated
            // response for the same request carries the same mark or a higher one.
            uint dropSerialHighWater = 0U;
            if (attempt != null)
                ReadDropSerialHighWater(accepted.Session, accepted.Peer.m_SteamID,
                    ref dropSerialHighWater);
            // The read reaches the gameplay ledger, which can run callbacks.
            if (!IsAcceptedRunningGameJoinCurrent(accepted))
                return;
            byte[] message = RunningGameJoinCodec.WriteResponse(
                accepted.Session, accepted.RequestId, accepted.Peer.m_SteamID,
                status, attempt, dropSerialHighWater);
            QueueRunningGameJoinResponse(accepted.Session, accepted.Peer, message, accepted);
        }

        private void SendRunningGameJoinResponse(
            ActorOperationSessionBinding session,
            CSteamID peer,
            ulong requestId,
            RunningGameJoinResponseStatus status,
            WorldEntryLoadAttempt attempt)
        {
            if (!RunningGameJoinCodec.EnsureResponseFieldCoverage() ||
                status == RunningGameJoinResponseStatus.Accepted ||
                session?.Role != ActorOperationSessionRole.Host || peer == CSteamID.Nil ||
                !IsCurrentWorldEntrySession(session))
                return;
            byte[] message = RunningGameJoinCodec.WriteResponse(
                session, requestId, peer.m_SteamID, status, attempt);
            QueueRunningGameJoinResponse(session, peer, message, null);
        }

        private void QueueRunningGameJoinResponse(ActorOperationSessionBinding session, CSteamID peer,
            byte[] message, AcceptedRunningGameJoin accepted)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            acceptedRunningGameJoins.TryGetValue(peer.m_SteamID, out AcceptedRunningGameJoin slot);
            if (message == null || reliable == null || !IsCurrentRunningJoinRequestSender(peer, session) ||
                accepted != null && !IsAcceptedRunningGameJoinCurrent(accepted) ||
                !IsRunningJoinResponseHostProofCurrent(session, lobby, reliable, peer, accepted)) return;
            reliable.TryQueueGuardedBatch(new[] { peer }, message, Multiplayer.LobbyReadySystem.READY_CHANNEL,
                () => IsRunningJoinResponseHostProofCurrent(session, lobby, reliable, peer, accepted) &&
                    (acceptedRunningGameJoins.TryGetValue(peer.m_SteamID, out AcceptedRunningGameJoin current)
                        ? ReferenceEquals(current, slot) : slot == null));
        }

        private bool IsRunningJoinResponseHostProofCurrent(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, ReliableTransport reliable, CSteamID peer, AcceptedRunningGameJoin accepted)
        {
            if (!RunningGameJoinCodec.EnsureResponseFieldCoverage() ||
                !IsRunningJoinResponseSessionProofCurrent(session, lobby) ||
                session.Role != ActorOperationSessionRole.Host || !lobby.IsHost ||
                !ReferenceEquals(Reliable, reliable) || peer == CSteamID.Nil || peer.m_SteamID == session.HostSteamId ||
                IsPeerReleased(peer) || !lobby.HasCompletedHostPeerAdmission(peer) ||
                !lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
            return accepted == null ||
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage() && ReferenceEquals(accepted.Session, session) &&
                accepted.Peer == peer && Time.realtimeSinceStartup < accepted.ExpiresAt &&
                acceptedRunningGameJoins.TryGetValue(peer.m_SteamID, out AcceptedRunningGameJoin current) &&
                ReferenceEquals(current, accepted) && IsAcceptedRunningJoinHostSaveCurrent(accepted);
        }

        private bool SendRunningGameJoinBarrier(
            AcceptedRunningGameJoin accepted,
            WorldEntryBarrierPhase phase,
            bool reliableFallback = false)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                accepted == null || !ReferenceEquals(worldEntrySession, accepted.Session))
                return false;
            if (phase == WorldEntryBarrierPhase.Prepare &&
                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()) return false;
            if (phase == WorldEntryBarrierPhase.Prepare &&
                !IsAcceptedRunningGameJoinCurrent(accepted)) return false;
            if (phase != WorldEntryBarrierPhase.Prepare &&
                phase != WorldEntryBarrierPhase.Release) return false;
            byte[] message = WorldEntryLoadCodec.WriteBarrier(accepted.Attempt, phase);
            if (message == null || !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()) return false;
            if (phase == WorldEntryBarrierPhase.Prepare)
                return SendRunningGameJoinPrepare(accepted, message);

            ActorOperationSessionBinding session = accepted.Session;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            CSteamID peer = accepted.Peer;
            if (!IsAcceptedRunningGameJoinBarrierProofCurrent(
                accepted, session, lobby, reliable, peer, phase, message,
                requireReleaseSent: true)) return false;

            bool sent = false;
            for (int i = 0; i < 3; i++)
            {
                if (lobby == null || !IsCurrentLobbyMember(peer) ||
                    !lobby.IsPeerCompatibilityValidated(peer) ||
                    !IsAcceptedRunningGameJoinCurrent(accepted) ||
                    !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, peer, phase, message,
                    requireReleaseSent: true))
                    return sent;
                sent |= SendBinaryImmediate(peer, (byte[])message.Clone(),
                    EP2PSend.k_EP2PSendUnreliable, 0);
                if (!IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, peer, phase, message,
                    requireReleaseSent: true)) return sent;
            }
            if (reliableFallback && lobby != null && IsCurrentLobbyMember(peer) &&
                lobby.IsPeerCompatibilityValidated(peer) &&
                IsAcceptedRunningGameJoinCurrent(accepted) &&
                WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                IsAcceptedRunningGameJoinBarrierProofCurrent(
                    accepted, session, lobby, reliable, peer, phase, message,
                    requireReleaseSent: true))
                sent |= reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>
                    IsAcceptedRunningGameJoinBarrierProofCurrent(
                        accepted, session, lobby, reliable, peer, phase, message,
                        requireReleaseSent: true));
            return sent;
        }

        private bool IsAcceptedRunningGameJoinBarrierEgressPrepared(
            AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            CSteamID peer,
            byte[] message,
            bool requireReleaseSent)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                accepted == null || session?.Role != ActorOperationSessionRole.Host ||
                lobby == null || reliable == null || peer == CSteamID.Nil ||
                !ReferenceEquals(accepted.Session, session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !IsExactRunningJoinBarrierMessage(message, accepted.Attempt,
                    WorldEntryBarrierPhase.Release) ||
                !IsCurrentLobbyMember(peer) || !lobby.IsPeerCompatibilityValidated(peer) ||
                IsPeerReleased(peer) || !lobby.HasCompletedHostPeerAdmission(peer) ||
                !lobby.HasCachedPeerCompatibility(peer.m_SteamID) ||
                !IsAcceptedRunningGameJoinCurrent(accepted) ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()) return false;
            return IsAcceptedRunningGameJoinBarrierProofCurrent(
                accepted, session, lobby, reliable, peer,
                WorldEntryBarrierPhase.Release, message, requireReleaseSent);
        }

        private bool IsAcceptedRunningGameJoinBarrierProofCurrent(
            AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            CSteamID peer,
            WorldEntryBarrierPhase phase,
            byte[] message,
            bool requireReleaseSent)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !SteamManager.Initialized || !ReferenceEquals(this, SteamP2PManager.Instance) ||
                accepted == null || phase != WorldEntryBarrierPhase.Release ||
                !ReferenceEquals(accepted.Session, session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                session?.Role != ActorOperationSessionRole.Host ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding currentSession, out _) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId, out ActorOperationSessionBinding localSession) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(localSession, session) ||
                !SameWorldEntrySession(session, currentSession) ||
                accepted.Peer != peer || peer == CSteamID.Nil ||
                !accepted.ReadyReceived || !accepted.PrepareSent ||
                accepted.ReleaseSent != requireReleaseSent ||
                Time.realtimeSinceStartup >= accepted.ExpiresAt ||
                !acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, accepted) || accepted.Attempt == null ||
                !accepted.Attempt.MatchesSession(session) ||
                accepted.Attempt.Roster.Count != 2 ||
                !accepted.Attempt.Contains(session.HostSteamId) ||
                !accepted.Attempt.Contains(peer.m_SteamID) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true || !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !ReferenceEquals(Reliable, reliable) || IsPeerReleased(peer) ||
                !lobby.HasCompletedHostPeerAdmission(peer) ||
                !lobby.HasCachedPeerCompatibility(peer.m_SteamID) ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted) ||
                !IsExactRunningJoinBarrierMessage(message, accepted.Attempt, phase))
                return false;

            return WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(worldEntrySession, session) &&
                acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out current) && ReferenceEquals(current, accepted);
        }

        private static bool IsExactRunningJoinBarrierMessage(
            byte[] message, WorldEntryLoadAttempt attempt, WorldEntryBarrierPhase phase)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                message == null) return false;
            try
            {
                var reader = new MsgReader(message, message.Length);
                return WorldEntryLoadCodec.TryReadBarrier(ref reader, attempt,
                    out WorldEntryBarrierPhase actualPhase) && actualPhase == phase &&
                    WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage();
            }
            catch (ArgumentException) { return false; }
        }

        private bool SendRunningGameJoinPrepare(
            AcceptedRunningGameJoin accepted, byte[] message)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                accepted == null || !accepted.HostReadyQueued ||
                accepted.PrepareSent || accepted.PrepareQueueInProgress ||
                Time.realtimeSinceStartup < accepted.NextPrepareQueueAt ||
                !IsAcceptedRunningGameJoinCurrent(accepted))
                return false;

            ActorOperationSessionBinding session = accepted.Session;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            CSteamID peer = accepted.Peer;
            if (session?.Role != ActorOperationSessionRole.Host ||
                peer == CSteamID.Nil || lobby == null || reliable == null ||
                !IsAcceptedRunningGameJoinPrepareProofCurrent(
                    accepted, session, lobby, reliable, peer, message))
                return false;

            accepted.PrepareQueueInProgress = true;
            accepted.PrepareQueueAttempts++;
            accepted.NextPrepareQueueAt = Time.realtimeSinceStartup +
                RunningJoinBarrierQueueRetrySeconds;
            bool queued = false;
            try
            {
                queued = reliable.TryQueueGuardedBatch(new[] { peer }, message, 0, () =>
                    IsAcceptedRunningGameJoinPrepareProofCurrent(
                        accepted, session, lobby, reliable, peer, message));
            }
            finally
            {
                accepted.PrepareQueueInProgress = false;
            }

            // The callback-capable reliable admission can replace any part of this
            // scope. Only a still-current accepted row records the queued Prepare.
            if (!queued || !IsAcceptedRunningGameJoinPrepareProofCurrent(
                    accepted, session, lobby, reliable, peer, message)) return false;
            accepted.PrepareSent = true;
            return true;
        }

        private bool IsAcceptedRunningGameJoinPrepareProofCurrent(
            AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            CSteamID peer,
            byte[] message)
        {
            return IsAcceptedRunningGameJoinReadyHandoffProofCurrent(
                accepted, session, lobby, reliable, peer, message,
                isHostReady: false);
        }

        private bool IsAcceptedRunningGameJoinReadyHandoffProofCurrent(
            AcceptedRunningGameJoin accepted,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            CSteamID peer,
            byte[] message,
            bool isHostReady)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !SteamManager.Initialized || !ReferenceEquals(this, SteamP2PManager.Instance) ||
                accepted == null || session == null || lobby == null || reliable == null ||
                peer == CSteamID.Nil || session.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(accepted.Session, session) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding currentSession, out _) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId,
                    out ActorOperationSessionBinding localSession) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(localSession, session) ||
                !SameWorldEntrySession(session, currentSession) ||
                accepted.Peer != peer || peer == CSteamID.Nil ||
                !accepted.ReadyReceived ||
                Time.realtimeSinceStartup >= accepted.ExpiresAt ||
                !acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, accepted) ||
                accepted.Attempt == null || !accepted.Attempt.MatchesSession(session) ||
                accepted.Attempt.Roster.Count != 2 ||
                !accepted.Attempt.Contains(session.HostSteamId) ||
                !accepted.Attempt.Contains(peer.m_SteamID) ||
                (isHostReady
                    ? !IsExactRunningJoinReadyMessage(message, accepted.Attempt)
                    : !accepted.HostReadyQueued ||
                      !IsExactRunningJoinBarrierMessage(message, accepted.Attempt,
                          WorldEntryBarrierPhase.Prepare)) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true ||
                !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !ReferenceEquals(Reliable, reliable) ||
                IsPeerReleased(peer) ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted) ||
                !lobby.HasCompletedHostPeerAdmission(peer) ||
                !lobby.HasCachedPeerCompatibility(peer.m_SteamID) ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                !IsCurrentLobbyMember(peer))
                return false;

            // Membership and compatibility queries can invoke callbacks. Finish
            // with the exact captured pair, session, transport and host campaign.
            return WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                IsAcceptedRunningGameJoinCurrent(accepted) &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out currentSession, out _) &&
                ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId, out localSession) &&
                ReferenceEquals(currentSession, session) &&
                ReferenceEquals(localSession, session) &&
                SameWorldEntrySession(session, currentSession) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(accepted.Session, session) &&
                acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out current) &&
                ReferenceEquals(current, accepted) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.IsHost &&
                lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                ReferenceEquals(Reliable, reliable) &&
                !IsPeerReleased(peer) &&
                lobby.HasCompletedHostPeerAdmission(peer) &&
                lobby.HasCachedPeerCompatibility(peer.m_SteamID) &&
                IsAcceptedRunningJoinHostSaveCurrent(accepted) &&
                Time.realtimeSinceStartup < accepted.ExpiresAt;
        }

        private static bool IsExactRunningJoinReadyMessage(
            byte[] message, WorldEntryLoadAttempt attempt)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                message == null || attempt == null) return false;
            byte[] expected = WorldEntryLoadCodec.WriteReady(attempt);
            if (expected == null || message.Length != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (expected[i] != message[i]) return false;
            return WorldEntryReadyWireProtocolVocabulary.EnsureCoverage();
        }

        private void RaiseRunningGameJoinResolved(
            ActorOperationSessionBinding session,
            ulong requestId,
            RunningGameJoinResponseStatus status,
            WorldEntryLoadAttempt attempt)
        {
            if (session == null || requestId == 0UL || !RunningGameJoinCodec.EnsureResponseFieldCoverage()) return;
            var handlers = OnRunningGameJoinResolved;
            if (handlers == null) return;
            long generation = worldEntryAttemptGeneration;
            var pending = pendingRunningGameJoinRequest;
            var currentSession = worldEntrySession;
            var lobby = SteamLobbyManager.Instance;
            foreach (Action<RunningGameJoinResponse> handler in handlers.GetInvocationList())
            {
                // Terminal reset notifications intentionally name the retired session.
                // Never let a callback from that operation run into a successor.
                if (!RunningGameJoinCodec.EnsureResponseFieldCoverage() ||
                    !ReferenceEquals(this, SteamP2PManager.Instance) ||
                    !ReferenceEquals(worldEntrySession, currentSession) ||
                    !ReferenceEquals(pendingRunningGameJoinRequest, pending) ||
                    worldEntryAttemptGeneration != generation) return;
                if (status == RunningGameJoinResponseStatus.Accepted &&
                    (!IsRunningJoinResponseSessionProofCurrent(session, lobby) ||
                     !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                     !ReferenceEquals(currentRunningGameJoinAttempt, attempt) ||
                     currentRunningGameJoinRequestId != requestId)) return;
                handler(new RunningGameJoinResponse
                {
                LobbyId = session.LobbyId,
                HostSteamId = session.HostSteamId,
                SessionEpoch = session.Epoch,
                ActorSteamId = session.LocalActorSteamId,
                RequestId = requestId,
                Status = status,
                Attempt = attempt
                });
            }
        }

        private void TickRunningGameJoins()
        {
            TryFlushPendingRunningGameJoinCancels();
            RetryPendingWorldParticipantRoster();
            float now = Time.realtimeSinceStartup;
            PendingRunningGameJoinRequest pending = pendingRunningGameJoinRequest;
            if (pending != null &&
                (now >= pending.ExpiresAt ||
                 !ReferenceEquals(worldEntrySession, pending.Session) ||
                 !IsCurrentWorldEntrySession(pending.Session)))
            {
                if (ReferenceEquals(pendingRunningGameJoinRequest, pending) &&
                    ReferenceEquals(worldEntrySession, pending.Session))
                {
                    SendRunningGameJoinCancel(pending.Session, pending.RequestId,
                        attempt: null, originPending: pending);
                    if (ReferenceEquals(pendingRunningGameJoinRequest, pending) &&
                        ReferenceEquals(worldEntrySession, pending.Session))
                        pendingRunningGameJoinRequest = null;
                }
                RaiseRunningGameJoinResolved(pending.Session, pending.RequestId,
                    RunningGameJoinResponseStatus.HostLoading, null);
            }

            if (acceptedRunningGameJoins.Count == 0) return;
            var expired = new List<ulong>();
            var snapshot = new List<KeyValuePair<ulong, AcceptedRunningGameJoin>>(
                acceptedRunningGameJoins);
            foreach (KeyValuePair<ulong, AcceptedRunningGameJoin> pair in snapshot)
            {
                AcceptedRunningGameJoin accepted = pair.Value;
                if (now >= accepted.ExpiresAt)
                {
                    expired.Add(pair.Key);
                    continue;
                }

                // A queue callback may reenter this tick. Expiry stays terminal,
                // while an active owner retains exclusive rights to run currentness
                // proofs and publish the result of its queue operation.
                if (accepted.HandoffInProgress) continue;

                // Rows awaiting the ordered Ready/Prepare handoff are validated only
                // after TryQueueAcceptedRunningGameJoinHandoff takes its reservation.
                if ((!accepted.ReadyReceived || accepted.PrepareSent) &&
                    !IsAcceptedRunningGameJoinCurrent(accepted))
                    expired.Add(pair.Key);
            }
            for (int i = 0; i < expired.Count; i++)
            {
                if (acceptedRunningGameJoins.TryGetValue(expired[i],
                        out AcceptedRunningGameJoin current))
                {
                    AcceptedRunningGameJoin captured = null;
                    for (int j = 0; j < snapshot.Count; j++)
                        if (snapshot[j].Key == expired[i])
                        {
                            captured = snapshot[j].Value;
                            break;
                        }
                    if (captured != null && ReferenceEquals(current, captured))
                    {
                        acceptedRunningGameJoins.Remove(expired[i]);
                        RetireRunningJoinAttemptRecords(captured.Attempt);
                    }
                }
            }

            // Reliable queue refusal is transient. Retry each stage at its own pace
            // until the original accepted-row deadline; retries never renew it.
            for (int i = 0; i < snapshot.Count; i++)
            {
                AcceptedRunningGameJoin accepted = snapshot[i].Value;
                if (accepted.ReadyReceived && !accepted.PrepareSent &&
                    Time.realtimeSinceStartup < accepted.ExpiresAt)
                    TryQueueAcceptedRunningGameJoinHandoff(accepted);
            }
        }

        private static ulong CreateNonzeroRandomId()
        {
            try
            {
                using (var random = RandomNumberGenerator.Create())
                {
                    byte[] bytes = new byte[8];
                    for (int i = 0; i < 8; i++)
                    {
                        random.GetBytes(bytes);
                        ulong value = BitConverter.ToUInt64(bytes, 0);
                        if (value != 0UL) return value;
                    }
                }
            }
            catch (CryptographicException) { }
            return 0UL;
        }
    }
}
