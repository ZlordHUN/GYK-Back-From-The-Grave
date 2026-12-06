using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private ActorOperationSessionBinding worldEntrySession;
        private WorldEntryLoadAttempt activeWorldEntryAttempt;
        // A peer departure can revoke an admitted initial load while the local
        // native read is still pending. Retain one narrowly scoped tombstone so
        // that exact pre-handoff read may unwind; every later generation change
        // invalidates it.
        private WorldEntryLoadAttempt peerRevokedWorldEntryAttempt;
        private ActorOperationSessionBinding peerRevokedWorldEntrySession;
        private long peerRevokedWorldEntryGeneration;
        private WorldEntryLoadAttempt retiredRunningGameJoinAttempt;
        private ActorOperationSessionBinding retiredRunningGameJoinSession;
        private long retiredRunningGameJoinGeneration;
        private ulong retiredRunningGameJoinRequestId;
        private long worldEntryAttemptGeneration;
        private bool worldEntryStartDispatched;
        private bool worldEntryAdmissionAllowsStart;
        // Unlike compatibility metadata, this records that the full lobby
        // admission callback completed for the current membership. It is used
        // only to tolerate delayed duplicate callbacks from an existing peer;
        // a fresh membership must pass the world-entry gate again.
        private readonly CompletedLobbyPeerAdmissions admittedLobbyPeers =
            new CompletedLobbyPeerAdmissions();
        // Process-lifetime tombstones, allocated only by actual admitted lobby
        // starts (never arbitrary incoming IDs). Teardown/transport restart must
        // not make an already-consumed owner epoch eligible for another start.
        private readonly HashSet<string> claimedWorldEntrySessions = new HashSet<string>();

        // B2a: pre-GAME_START roster rebuilds used under each claim. The count lives
        // on the claim key, never on an attempt, so a rebuilt attempt cannot reset it.
        public const int MaxUnstartedRosterRebuilds = 2;
        private readonly Dictionary<string, int> claimedWorldEntryRebuilds =
            new Dictionary<string, int>();

        // Raised synchronously, with no effect of its own, when a required member of an
        // unstarted host start leaves. The subscriber schedules the rebuild later.
        internal event Action<WorldEntryLoadAttempt> UnstartedRosterDeparture;

        // This proof is local to the host and remains closed from reservation
        // through teardown, including the window before game_started flips.
        // It is intentionally independent of lobby status metadata.
        internal bool CanAdmitNewHostPeerBeforeWorldEntry
        {
            get
            {
                var session = worldEntrySession;
                if (session?.Role != ActorOperationSessionRole.Host ||
                    !IsCurrentWorldEntrySession(session))
                {
                    return false;
                }

                // Owner/session queries above can invoke native callbacks. Do
                // not use a pre-query game_started snapshot as authority.
                return !MainGame.game_started && worldEntryAdmissionAllowsStart &&
                    activeWorldEntryAttempt == null &&
                    !worldEntryStartDispatched &&
                    !claimedWorldEntrySessions.Contains(
                        WorldEntrySessionKey(session));
            }
        }

        private static string WorldEntrySessionKey(ActorOperationSessionBinding session) =>
            session.LobbyId.ToString("X16") + ":" + session.EncodedPublisherSteamId + ":" +
            session.EncodedEpoch + ":" + session.LocalActorSteamId.ToString("X16");

        internal ActorOperationSessionBinding WorldEntryAdmissionSession =>
            worldEntrySession;

        // Passive identity read for callers that must finish their external
        // actor/UI checks after callback-capable transport validation.
        internal WorldEntryLoadAttempt ActiveWorldEntryAttempt =>
            activeWorldEntryAttempt;

        internal bool IsCurrentWorldEntryAdmissionSession(
            ActorOperationSessionBinding session) =>
            IsCurrentWorldEntrySession(session);

        /// <summary>
        /// Allows recovery, but never load installation, for the exact initial
        /// attempt revoked because one of its required peers departed. A new
        /// session or any later attempt-generation change invalidates this
        /// permission.
        /// </summary>
        internal bool IsPeerRevokedWorldEntryRecoveryOwner(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (attempt == null || session == null ||
                !ReferenceEquals(peerRevokedWorldEntryAttempt, attempt) ||
                !ReferenceEquals(peerRevokedWorldEntrySession, session) ||
                peerRevokedWorldEntryGeneration != worldEntryAttemptGeneration ||
                activeWorldEntryAttempt != null || !attempt.MatchesSession(session) ||
                !IsCurrentWorldEntrySession(session))
                return false;

            // Native owner queries above may reenter transport/session state.
            return ReferenceEquals(peerRevokedWorldEntryAttempt, attempt) &&
                ReferenceEquals(peerRevokedWorldEntrySession, session) &&
                peerRevokedWorldEntryGeneration == worldEntryAttemptGeneration &&
                activeWorldEntryAttempt == null &&
                ReferenceEquals(worldEntrySession, session);
        }

        /// <summary>
        /// Recovery-only authority for a native read whose exact admitted
        /// attempt/session still exists but whose live roster query failed, or
        /// whose attempt was revoked for a departed required peer. This does
        /// not replace IsCurrentWorldEntryAttempt and never permits installation.
        /// </summary>
        internal bool IsWorldEntryNativeReadRecoveryOwner(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (attempt == null || session == null || !attempt.MatchesSession(session) ||
                !ReferenceEquals(worldEntrySession, session))
                return false;

            bool exactActiveAttempt = ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                IsCurrentWorldEntrySession(session);
            bool exactPeerRevocation = IsPeerRevokedWorldEntryRecoveryOwner(attempt, session);
            if (!exactActiveAttempt && !exactPeerRevocation)
                return false;

            return ReferenceEquals(worldEntrySession, session) &&
                (ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                 IsPeerRevokedWorldEntryRecoveryOwner(attempt, session));
        }

        internal bool IsWorldEntryAdmissionOpenFor(
            ActorOperationSessionBinding session) =>
            session != null && ReferenceEquals(worldEntrySession, session) &&
            session.Role == ActorOperationSessionRole.Host &&
            !MainGame.game_started && worldEntryAdmissionAllowsStart &&
            activeWorldEntryAttempt == null && !worldEntryStartDispatched &&
            !claimedWorldEntrySessions.Contains(WorldEntrySessionKey(session));

        internal void MarkLobbyPeerAdmissionCompleted(CSteamID peer)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (peer != CSteamID.Nil && session != null &&
                peer.m_SteamID != session.LocalActorSteamId)
            {
                // A repeated callback for a peer that is already admitted changes nothing, and so
                // must not end a multiplayer save that is running.
                bool added = !admittedLobbyPeers.Contains(peer.m_SteamID);
                admittedLobbyPeers.MarkCompleted(peer.m_SteamID);
                if (added) OnMultiplayerSaveRosterChanged();
            }
        }

        internal bool HasCompletedLobbyPeerAdmission(CSteamID peer)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            return peer != CSteamID.Nil && session != null &&
                peer.m_SteamID != session.LocalActorSteamId &&
                admittedLobbyPeers.Contains(peer.m_SteamID);
        }

        // How many remote peers have completed their lobby admission for the current
        // membership. Passive: no Steam or native query, because the host checkpoint
        // census reads it inside publication fences.
        internal int CompletedLobbyPeerAdmissionCount => admittedLobbyPeers.Count;

        // Implemented beside the running-join queue in production. Linked source
        // harnesses without that protocol compile this lifecycle hook away.
        partial void RetirePendingRunningGameJoinCancels();

        private bool BeginWorldEntrySession(ActorOperationSessionBinding session)
        {
            if (SameWorldEntrySession(worldEntrySession, session))
                return IsCurrentWorldEntrySession(worldEntrySession);
            // Exact application-session retirement is independent of
            // same-world load-cycle resets and never adopts the successor.
            RetireCheckpointTransfersForSession(worldEntrySession);
            RetireNativeBootstrapEnrollmentForSession(worldEntrySession);
            RetireReceivedSavePreHandoffForSession(worldEntrySession);
            RetireMultiplayerSaveForSession();
            RetirePendingRunningGameJoinCancels();
            ActiveCampaignEnrollmentCoordinator.RetireForSession(
                this, worldEntrySession);
            // A new application binding starts a new peer membership. A
            // same-binding transport reset above deliberately retains completed
            // peers so it cannot turn a reconnect into a fresh admission.
            admittedLobbyPeers.Clear();
            RetireWorldGenerationForSessionChange(session);
            PendingRunningGameJoinRequest pending =
                ResetRunningGameJoinsForNewBinding();
            activeWorldEntryAttempt = null;
            AdvanceWorldEntryAttemptGeneration();
            worldEntrySession = null;
            worldEntryStartDispatched = false;
            worldEntryAdmissionAllowsStart = false;
            worldEntrySession = session;
            AdvanceWorldEntryAttemptGeneration();
            // Capture the join route once, before the host marks a newly-started
            // lobby running. Reading status on GAME_START would race that update.
            bool allowsStart = session != null &&
                (session.Role == ActorOperationSessionRole.Host ||
                 !SteamLobbyManager.IsRunningGameStatus(
                     SteamLobbyManager.Instance?.GetLobbyData("status")));
            if (!IsCurrentWorldEntrySession(session))
            {
                NotifyRunningJoinReset(pending);
                return false;
            }
            worldEntryAdmissionAllowsStart = allowsStart;
            NotifyRunningJoinReset(pending);
            return true;
        }

        // Implemented by the opcode-127 enrollment partial. Suites that link
        // this file without it compile these hooks away.
        partial void HandleNativeBootstrapEnrollmentMessage(CSteamID sender,
            byte[] data, int length);
        /// <summary>
        /// Implemented with the newcomer enrollment route: the accepted running joiner's
        /// own installed receipt confirms a held publication notice. Without it nothing
        /// is confirmed.
        /// </summary>
        partial void ConfirmRunningJoinNewcomerPublication(ulong newcomer,
            WorldEntryInstalledReceipt installed);
        /// <summary>
        /// Implemented with the typed checkpoint route (the served-receipt ledger): judges the
        /// installed receipt an accepted running joiner reported against what the host served
        /// that exact joiner under that exact pair attempt. The implementation sets
        /// <paramref name="judged"/> when it reached a verdict and sets
        /// <paramref name="refusal"/> to refuse; the caller releases only a judged receipt
        /// with no refusal, so a build that links no implementation refuses every join.
        /// </summary>
        partial void JudgeRunningJoinInstalledReceipt(WorldEntryLoadAttempt attempt,
            ulong joiner, WorldEntryInstalledReceipt installed, ref string refusal,
            ref bool judged);
        /// <summary>
        /// Implemented with the typed checkpoint route: the accepted running join of
        /// <paramref name="attempt"/> ended (refused, cancelled or expired), so the host's served
        /// receipts of that exact attempt are retired.
        /// </summary>
        partial void RetireRunningJoinAttemptRecords(WorldEntryLoadAttempt attempt);
        /// <summary>
        /// Implemented with the typed checkpoint route: tells the host, in its chat, that
        /// <paramref name="joiner"/>'s running join was dropped because what it installed does
        /// not match what the host served it.
        /// </summary>
        partial void AnnounceRunningJoinReceiptRefused(ulong joiner);
        /// <summary>
        /// Implemented with the drop identity ledger: reads into
        /// <paramref name="highWaterSerial"/> the highest drop serial the host
        /// knows for <paramref name="joinerSteamId"/>, 0 when it knows none. A
        /// build that links no implementation sends no mark.
        /// </summary>
        partial void ReadDropSerialHighWater(ActorOperationSessionBinding session,
            ulong joinerSteamId, ref uint highWaterSerial);
        /// <summary>
        /// Implemented with the drop identity ledger: holds an accepted
        /// response's serial mark for exactly this session and actor, so the
        /// drop lifetime that session acquires continues the serial from it. A
        /// build that links no implementation drops the mark.
        /// </summary>
        partial void AdmitDropSerialHighWater(ActorOperationSessionBinding session,
            ulong actorSteamId, uint highWaterSerial);
        partial void PumpNativeBootstrapEnrollment();
        partial void RetireNativeBootstrapEnrollmentForSession(
            ActorOperationSessionBinding session);
        // Implemented beside the received-save pre-handoff owner; suites that
        // link this file without it compile the hook away.
        partial void RetireReceivedSavePreHandoffForSession(
            ActorOperationSessionBinding session);
        // Implemented beside the multiplayer save lane (opcode 132); suites that link this file
        // without it compile the hooks away.
        partial void OnMultiplayerSaveRosterChanged();
        partial void RetireMultiplayerSaveForSession();

        private void ClearWorldEntrySession()
        {
            RetireCheckpointTransfersForSession(worldEntrySession);
            RetireNativeBootstrapEnrollmentForSession(worldEntrySession);
            RetireReceivedSavePreHandoffForSession(worldEntrySession);
            RetireMultiplayerSaveForSession();
            RetirePendingRunningGameJoinCancels();
            ActiveCampaignEnrollmentCoordinator.RetireForSession(
                this, worldEntrySession);
            RetireWorldGenerationForSessionChange(null);
            PendingRunningGameJoinRequest pending =
                ResetRunningGameJoinsForNewBinding();
            activeWorldEntryAttempt = null;
            AdvanceWorldEntryAttemptGeneration();
            worldEntrySession = null;
            worldEntryStartDispatched = false;
            worldEntryAdmissionAllowsStart = false;
            NotifyRunningJoinReset(pending);
        }

        private static bool SameWorldEntrySession(
            ActorOperationSessionBinding a, ActorOperationSessionBinding b) =>
            a != null && b != null && a.LobbyId == b.LobbyId &&
            a.HostSteamId == b.HostSteamId && a.Epoch == b.Epoch &&
            a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;

        private bool IsCurrentWorldEntrySession(ActorOperationSessionBinding expected)
        {
            if (expected == null || !ReferenceEquals(worldEntrySession, expected) ||
                !SteamManager.Initialized) return false;
            var lobby = SteamLobbyManager.Instance;
            if (lobby?.IsInLobby != true || lobby.CurrentLobbyID.m_SteamID != expected.LobbyId)
                return false;
            CSteamID owner = lobby.GetLobbyOwner();
            CSteamID local = SteamUser.GetSteamID();
            if (lobby.GetLobbyOwner() != owner) return false;
            // Recheck application state after callback-capable native queries.
            return SteamManager.Initialized && ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == expected.LobbyId &&
                owner.m_SteamID == expected.HostSteamId && local.m_SteamID == expected.LocalActorSteamId &&
                ActorOperationSession.TryGetCurrent(expected.LobbyId, local.m_SteamID, owner.m_SteamID,
                    out var current, out _) && SameWorldEntrySession(expected, current) &&
                ReferenceEquals(worldEntrySession, expected);
        }

        private bool TryReadWorldEntryRoster(
            ActorOperationSessionBinding session, out List<ulong> members)
        {
            members = null;
            if (!IsCurrentWorldEntrySession(session)) return false;
            var lobby = SteamLobbyManager.Instance;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > 4) return false;
            var roster = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                var peer = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(session.LobbyId), i);
                if (peer == CSteamID.Nil || !roster.Add(peer.m_SteamID) ||
                    (peer.m_SteamID != session.LocalActorSteamId && !lobby.IsPeerCompatibilityValidated(peer)))
                    return false;
            }
            if (!roster.Contains(session.HostSteamId) || !roster.Contains(session.LocalActorSteamId) ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) || lobby.GetLobbyMemberCount() != count ||
                !IsCurrentWorldEntrySession(session)) return false;
            members = new List<ulong>(roster);
            members.Sort();
            return true;
        }

        private bool IsWorldEntryAttemptRosterCurrent(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                attempt == null || !attempt.MatchesSession(session) ||
                !IsCurrentWorldEntrySession(session))
                return false;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            int count = lobby?.GetLobbyMemberCount() ?? 0;
            if (lobby?.IsInLobby != true || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                count < attempt.Roster.Count || count < 1 ||
                count > WorldEntryLoadAttempt.MaxRosterCount)
                return false;
            var current = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(
                    new CSteamID(session.LobbyId), i);
                if (member == CSteamID.Nil || !current.Add(member.m_SteamID))
                    return false;
            }

            // The immutable descriptor's exact required actors remain mandatory
            // and authenticated. New raw Steam members are ignored until their
            // own admission completes; they can neither shrink nor replace the
            // original frozen cohort.
            for (int i = 0; i < attempt.Roster.Count; i++)
            {
                ulong required = attempt.Roster[i];
                if (!current.Contains(required)) return false;
                if (required != session.LocalActorSteamId &&
                    !lobby.IsPeerCompatibilityValidated(new CSteamID(required)))
                    return false;
            }
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt))
                return false;
            if (attempt.Roster.Count == 2 && !attempt.IsNewGame &&
                currentRunningGameJoinAttempt == attempt &&
                !IsRunningGameJoinPairCurrent(attempt, session))
                return false;
            bool valid = IsCurrentWorldEntrySession(session);
            int finalCount = lobby.GetLobbyMemberCount();
            ActorOperationSessionBinding currentSession = null;
            ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId,
                session.HostSteamId, out currentSession, out _);
            return WorldEntryLoadAttempt.EnsureRecordTypeCoverage() && valid &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(this, Instance) && ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                finalCount == count && ReferenceEquals(worldEntrySession, session) &&
                currentSession != null && SameWorldEntrySession(session, currentSession);
        }

        private bool IsWorldEntryAttemptRosterExactAtAdmission(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                attempt == null || !attempt.MatchesSession(session) ||
                !TryReadWorldEntryRoster(session, out List<ulong> members) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) || members.Count != attempt.Roster.Count)
                return false;
            for (int i = 0; i < members.Count; i++)
                if (members[i] != attempt.Roster[i]) return false;
            return IsCurrentWorldEntrySession(session);
        }

        public bool IsCurrentWorldEntryAttempt(WorldEntryLoadAttempt attempt)
        {
            var session = worldEntrySession;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() || attempt == null ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !IsWorldEntryAttemptRosterCurrent(attempt, session))
                return false;
            return WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(worldEntrySession, session);
        }

        internal bool IsRetiredRunningGameJoinAttempt(WorldEntryLoadAttempt attempt) =>
            attempt != null && ReferenceEquals(retiredRunningGameJoinAttempt, attempt) &&
            ReferenceEquals(worldEntrySession, retiredRunningGameJoinSession) &&
            worldEntryAttemptGeneration == retiredRunningGameJoinGeneration &&
            retiredRunningGameJoinRequestId != 0UL &&
            activeWorldEntryAttempt == null && currentRunningGameJoinAttempt == null;

        private void AdvanceWorldEntryAttemptGeneration()
        {
            worldEntryAttemptGeneration = worldEntryAttemptGeneration == long.MaxValue
                ? 1
                : worldEntryAttemptGeneration + 1;
            peerRevokedWorldEntryAttempt = null;
            peerRevokedWorldEntrySession = null;
            peerRevokedWorldEntryGeneration = 0;
            retiredRunningGameJoinAttempt = null;
            retiredRunningGameJoinSession = null;
            retiredRunningGameJoinGeneration = 0;
            retiredRunningGameJoinRequestId = 0UL;
            preparedReceiptAttempt = null;
            preparedReceiptSlots = null;
        }

        /// <summary>
        /// Revokes an active initial attempt on peer departure and retains only
        /// recovery authority for that exact attempt/session/generation. Called
        /// by OnPeerLeftLobby before its other peer cleanup callbacks.
        /// </summary>
        internal bool RevokeWorldEntryAttemptForPeer(CSteamID peer)
        {
            WorldEntryLoadAttempt revokedAttempt = activeWorldEntryAttempt;
            if (peer == CSteamID.Nil ||
                revokedAttempt?.Contains(peer.m_SteamID) != true)
                return false;

            activeWorldEntryAttempt = null;
            AdvanceWorldEntryAttemptGeneration();
            peerRevokedWorldEntryAttempt = revokedAttempt;
            peerRevokedWorldEntrySession = worldEntrySession;
            peerRevokedWorldEntryGeneration = worldEntryAttemptGeneration;
            if (IsUnstartedRosterRebuildWindow(revokedAttempt, worldEntrySession))
                UnstartedRosterDeparture?.Invoke(revokedAttempt);
            return true;
        }

        // B2a window: a host's own start that has not dispatched GAME_START, has no
        // newcomer enrollment running, and still owns its claim with rebuilds left.
        private bool IsUnstartedRosterRebuildWindow(WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session)
        {
            if (attempt == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                session.HostSteamId != session.LocalActorSteamId ||
                !attempt.MatchesSession(session) || attempt.IsNewGame ||
                MainGame.game_started || worldEntryStartDispatched)
                return false;
            return claimedWorldEntrySessions.Contains(WorldEntrySessionKey(session));
        }

        internal int UnstartedRebuildsUsed(ActorOperationSessionBinding session)
        {
            if (session == null) return 0;
            int used;
            return claimedWorldEntryRebuilds.TryGetValue(WorldEntrySessionKey(session), out used) ? used : 0;
        }

        /// <summary>
        /// B2a: re-freezes an unstarted host start on the members of the departed
        /// attempt that are still in the lobby and validated. Retires the unstarted
        /// attempt, keeps the claim, and counts the rebuild on the claim. Sends nothing.
        /// </summary>
        /// <summary>
        /// True while <paramref name="attempt"/> is the attempt a departure revoked in the
        /// current session and generation, and nothing has become active since.
        /// </summary>
        internal bool IsWorldEntryAttemptRevokedByDeparture(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            return attempt != null && session != null && activeWorldEntryAttempt == null &&
                ReferenceEquals(peerRevokedWorldEntryAttempt, attempt) &&
                ReferenceEquals(peerRevokedWorldEntrySession, session) &&
                peerRevokedWorldEntryGeneration == worldEntryAttemptGeneration;
        }

        internal bool TryPrepareUnstartedRebuild(WorldEntryLoadAttempt departed,
            out WorldEntryLoadAttempt rebuilt, out bool exhausted) =>
            TryPrepareUnstartedRebuild(departed, null, out rebuilt, out exhausted);

        /// <summary>
        /// Decision 31: <paramref name="refusedNewcomers"/> are never admitted into the
        /// re-formed roster, even when they are still in the lobby. Null means none.
        /// </summary>
        internal bool TryPrepareUnstartedRebuild(WorldEntryLoadAttempt departed,
            IEnumerable<ulong> refusedNewcomers, out WorldEntryLoadAttempt rebuilt, out bool exhausted)
        {
            rebuilt = null;
            exhausted = false;
            ActorOperationSessionBinding session = worldEntrySession;
            if (departed == null || session == null ||
                !ReferenceEquals(peerRevokedWorldEntryAttempt, departed) ||
                !ReferenceEquals(peerRevokedWorldEntrySession, session) ||
                peerRevokedWorldEntryGeneration != worldEntryAttemptGeneration ||
                activeWorldEntryAttempt != null ||
                !IsUnstartedRosterRebuildWindow(departed, session))
                return false;
            if (UnstartedRebuildsUsed(session) >= MaxUnstartedRosterRebuilds)
            {
                // The third trigger: the caller runs today's failure path.
                exhausted = true;
                return false;
            }
            // The departed attempt must still be the only staged generation.
            bool blocked = false;
            CheckUnstartedGenerationPending(departed, ref blocked);
            if (blocked) return false;

            ulong[] roster = ReadRebuiltWorldEntryRoster(departed, session, refusedNewcomers);
            if (roster == null) return false;
            ulong worldGenerationId = CreateNonzeroRandomId();
            ulong loadId = CreateNonzeroRandomId();
            if (worldGenerationId == 0UL || loadId == 0UL || loadId == departed.LoadId ||
                !WorldEntryLoadAttempt.TryCreate(session, worldGenerationId, loadId,
                    departed.IsNewGame, departed.SaveSlotName, roster, out WorldEntryLoadAttempt candidate) ||
                candidate == null || candidate.Roster.Count != roster.Length)
                return false;

            // Retire every trace of the unstarted attempt before the new one is active
            // (this also retires its served checkpoint receipts).
            RetireRunningJoinAttemptRecords(departed);
            RetirePendingUnstartedGeneration(departed);
            AdvanceWorldEntryAttemptGeneration();
            activeWorldEntryAttempt = candidate;
            AdvanceWorldEntryAttemptGeneration();
            bool staged = false;
            StageUnstartedRebuildCore(candidate, session, ref staged);
            if (!staged)
            {
                // Refused before the rebuild is counted: the claim's budget is not spent.
                activeWorldEntryAttempt = null;
                AdvanceWorldEntryAttemptGeneration();
                return false;
            }
            claimedWorldEntryRebuilds[WorldEntrySessionKey(session)] = UnstartedRebuildsUsed(session) + 1;
            BeginTrackingInitialWorldEntryRoster(candidate);
            rebuilt = candidate;
            return true;
        }

        // Optional hooks: the generation staging lives in SteamP2PManager.WorldGeneration.cs,
        // which some suites do not compile. Without an implementation a hook is a no-op.
        partial void CheckUnstartedGenerationPending(WorldEntryLoadAttempt departed, ref bool blocked);
        partial void RetirePendingUnstartedGeneration(WorldEntryLoadAttempt departed);
        partial void StageUnstartedRebuildCore(WorldEntryLoadAttempt candidate,
            ActorOperationSessionBinding session, ref bool staged);

        // R' = the departed attempt's members that are still in the live lobby and
        // compatibility-validated (the local host always). Sorted, as TryReadWorldEntryRoster
        // sorts. Null when nobody left, when the lobby cannot be read, or when a member is
        // not frozen. A raw member that was never in the roster is never added.
        private ulong[] ReadRebuiltWorldEntryRoster(WorldEntryLoadAttempt departed,
            ActorOperationSessionBinding session, IEnumerable<ulong> refusedNewcomers)
        {
            HashSet<ulong> refused = refusedNewcomers == null
                ? new HashSet<ulong>() : new HashSet<ulong>(refusedNewcomers);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return null;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > WorldEntryLoadAttempt.MaxRosterCount) return null;
            var current = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(session.LobbyId), i);
                if (member == CSteamID.Nil || !current.Add(member.m_SteamID)) return null;
            }
            var roster = new List<ulong>();
            foreach (ulong member in departed.Roster)
            {
                if (member == session.LocalActorSteamId)
                {
                    roster.Add(member);
                    continue;
                }
                if (refused.Contains(member)) continue;
                if (current.Contains(member) &&
                    lobby.IsPeerCompatibilityValidated(new CSteamID(member)))
                    roster.Add(member);
            }
            if (roster.Count == 0 || roster.Count >= departed.Roster.Count ||
                !roster.Contains(session.HostSteamId) || lobby.GetLobbyMemberCount() != count)
                return null;
            roster.Sort();
            return roster.ToArray();
        }

        public bool TryReserveWorldEntryLoad(
            bool isNewGame, string saveSlotName, out WorldEntryLoadAttempt attempt)
        {
            attempt = null;
            var session = worldEntrySession;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                MainGame.game_started || !worldEntryAdmissionAllowsStart ||
                session?.Role != ActorOperationSessionRole.Host || activeWorldEntryAttempt != null ||
                claimedWorldEntrySessions.Contains(WorldEntrySessionKey(session)) ||
                !TryReadWorldEntryRoster(session, out var roster))
                return false;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) || !worldEntryAdmissionAllowsStart ||
                MainGame.game_started || activeWorldEntryAttempt != null)
                return false;
            ulong worldGenerationId = CreateNonzeroRandomId();
            ulong loadId = CreateNonzeroRandomId();
            if (worldGenerationId == 0UL || loadId == 0UL ||
                !WorldEntryLoadAttempt.TryCreate(session, worldGenerationId, loadId,
                    isNewGame, saveSlotName, roster,
                    out var candidate) || !IsWorldEntryAttemptRosterExactAtAdmission(candidate, session) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) || MainGame.game_started || activeWorldEntryAttempt != null ||
                !claimedWorldEntrySessions.Add(WorldEntrySessionKey(session)))
                return false;
            // Reservation survives a failed send or local loading reset. Retrying
            // requires a new owner epoch; a new random load ID is not permission.
            activeWorldEntryAttempt = candidate;
            AdvanceWorldEntryAttemptGeneration();
            if (!StageWorldGeneration(candidate, session, runningJoin: false))
                return false;
            BeginTrackingInitialWorldEntryRoster(candidate);
            attempt = candidate;
            return true;
        }

        // Sends the queued reliable traffic now. Implemented beside the transport
        // tick in SteamP2PManager.cs; builds without that part leave it out.
        partial void FlushReliableAfterGameStart();

        public bool BroadcastGameStart(WorldEntryLoadAttempt attempt)
        {
            var session = worldEntrySession;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) || MainGame.game_started ||
                session?.Role != ActorOperationSessionRole.Host || worldEntryStartDispatched)
                return false;
            byte[] message = WorldEntryLoadCodec.WriteStart(attempt);
            if (message == null || !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) || !ReferenceEquals(worldEntrySession, session) ||
                MainGame.game_started || worldEntryStartDispatched)
                return false;
            var recipients = new List<CSteamID>();
            foreach (ulong member in attempt.Roster)
                if (member != attempt.HostSteamId) recipients.Add(new CSteamID(member));
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) || !ReferenceEquals(worldEntrySession, session) ||
                MainGame.game_started || worldEntryStartDispatched)
                return false;
            // Claim before queueing: reentrant callbacks cannot dispatch twice.
            worldEntryStartDispatched = true;
            bool accepted = recipients.Count == 0 ||
                (Reliable != null && Reliable.TryQueueAtomicBatch(recipients, message, lane: 0));
            // The host starts building the world in this same frame and its next
            // frames are long, so send the start now rather than at the next
            // transport tick: joiners show their loading screen when it arrives.
            if (accepted && recipients.Count > 0)
                FlushReliableAfterGameStart();
            return accepted && WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(worldEntrySession, session) && IsCurrentWorldEntryAttempt(attempt);
        }

        private void HandleGameStartMessage(CSteamID senderID, ref MsgReader reader)
        {
            var session = worldEntrySession;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                MainGame.game_started || !worldEntryAdmissionAllowsStart ||
                session?.Role != ActorOperationSessionRole.Client || senderID.m_SteamID != session.HostSteamId ||
                activeWorldEntryAttempt != null ||
                claimedWorldEntrySessions.Contains(WorldEntrySessionKey(session)) ||
                !WorldEntryLoadCodec.TryReadStart(ref reader, out var attempt) ||
                !IsWorldEntryAttemptRosterExactAtAdmission(attempt, session) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) || MainGame.game_started ||
                activeWorldEntryAttempt != null ||
                !claimedWorldEntrySessions.Add(WorldEntrySessionKey(session)))
                return;
            // Consume the exact validated descriptor before *any* subscriber.
            activeWorldEntryAttempt = attempt;
            AdvanceWorldEntryAttemptGeneration();
            if (!StageWorldGeneration(attempt, session, runningJoin: false))
            {
                activeWorldEntryAttempt = null;
                AdvanceWorldEntryAttemptGeneration();
                return;
            }
            worldEntryStartDispatched = true;
            DispatchGameStartReceived(senderID, attempt);
        }

        private void DispatchGameStartReceived(
            CSteamID hostID, WorldEntryLoadAttempt attempt)
        {
            var handlers = OnGameStartReceived;
            if (handlers == null) return;
            foreach (Action<CSteamID, WorldEntryLoadAttempt> handler in handlers.GetInvocationList())
            {
                if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    !IsCurrentWorldEntryAttempt(attempt)) return;
                handler(hostID, attempt);
            }
        }

        private void HandleWorldEntryReady(CSteamID senderID, ref MsgReader reader)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()) return;
            if (worldEntrySession?.Role == ActorOperationSessionRole.Host &&
                TryHandleRunningGameJoinReady(senderID, ref reader))
                return;
            var attempt = activeWorldEntryAttempt;
            if (!worldEntryStartDispatched || !WorldEntryLoadCodec.TryReadReady(ref reader, attempt) ||
                !IsWorldEntryPeerCurrent(senderID, attempt) ||
                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return;
            var handlers = OnPlayerReadyToPlay;
            if (handlers == null) return;
            foreach (Action<CSteamID, WorldEntryLoadAttempt> handler in handlers.GetInvocationList())
            {
                if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                    !IsWorldEntryPeerCurrent(senderID, attempt) ||
                    !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return;
                handler(senderID, attempt);
            }
        }

        private void HandleWorldEntryBarrierMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage()) return;
            if (worldEntrySession?.Role == ActorOperationSessionRole.Host &&
                TryHandleRunningGameJoinBarrier(senderID, ref reader))
                return;
            var attempt = activeWorldEntryAttempt;
            // The Prepared report is the one longer barrier frame; Prepare and
            // Release keep the 43-byte frame. A 43-byte Prepared is the old schema
            // (no installed-checkpoint receipt) and is never delivered.
            WorldEntryInstalledReceipt receipt = null;
            WorldEntryBarrierPhase phase = WorldEntryBarrierPhase.Prepared;
            bool preparedReport = reader.Length == WorldEntryLoadCodec.PreparedBytes;
            if (!worldEntryStartDispatched ||
                !(preparedReport
                    ? WorldEntryLoadCodec.TryReadPrepared(ref reader, attempt, out receipt)
                    : WorldEntryLoadCodec.TryReadBarrier(ref reader, attempt, out phase) &&
                      phase != WorldEntryBarrierPhase.Prepared) ||
                !IsWorldEntryPeerCurrent(senderID, attempt) ||
                !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return;
            bool localHost = worldEntrySession.Role == ActorOperationSessionRole.Host;
            if (phase == WorldEntryBarrierPhase.Prepared
                ? !localHost || senderID.m_SteamID == attempt.HostSteamId
                : localHost || senderID.m_SteamID != attempt.HostSteamId)
                return;
            // Retain the authenticated report before any subscriber runs; the host
            // gate reads it for exactly this sender and attempt.
            if (phase == WorldEntryBarrierPhase.Prepared)
                RecordWorldEntryPreparedReceipt(attempt, senderID.m_SteamID, receipt);
            var handlers = OnWorldEntryBarrier;
            if (handlers == null) return;
            foreach (Action<CSteamID, WorldEntryLoadAttempt, WorldEntryBarrierPhase> handler in handlers.GetInvocationList())
            {
                if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !IsWorldEntryPeerCurrent(senderID, attempt) ||
                    !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return;
                handler(senderID, attempt, phase);
            }
        }

        // The Prepared reports this host accepted for the current attempt, one slot
        // per frozen-roster member in roster order (no per-peer table: the roster
        // position is the identity). The receive handler records an authenticated
        // report here before raising OnWorldEntryBarrier(Prepared); the subscriber
        // reads it for the same sender and attempt. Every attempt-generation change
        // (reset, revocation, session change) drops it.
        private WorldEntryLoadAttempt preparedReceiptAttempt;
        private WorldEntryInstalledReceipt[] preparedReceiptSlots;

        private void RecordWorldEntryPreparedReceipt(
            WorldEntryLoadAttempt attempt, ulong from, WorldEntryInstalledReceipt receipt)
        {
            int slot = WorldEntryReceiptSlots.IndexOf(attempt, from);
            if (slot < 0 || receipt == null) return;
            if (!ReferenceEquals(preparedReceiptAttempt, attempt) || preparedReceiptSlots == null ||
                preparedReceiptSlots.Length != attempt.Roster.Count)
            {
                preparedReceiptAttempt = attempt;
                preparedReceiptSlots = new WorldEntryInstalledReceipt[attempt.Roster.Count];
            }
            preparedReceiptSlots[slot] = receipt;
        }

        /// <summary>
        /// The latest Prepared report accepted from <paramref name="from"/> for
        /// exactly <paramref name="attempt"/>; false when none was, or when the
        /// attempt is not the one the report was recorded under.
        /// </summary>
        internal bool TryGetWorldEntryPreparedReceipt(CSteamID from, WorldEntryLoadAttempt attempt,
            out WorldEntryInstalledReceipt receipt)
        {
            receipt = null;
            if (attempt == null || !ReferenceEquals(preparedReceiptAttempt, attempt) ||
                preparedReceiptSlots == null) return false;
            int slot = WorldEntryReceiptSlots.IndexOf(attempt, from.m_SteamID);
            if (slot < 0 || slot >= preparedReceiptSlots.Length) return false;
            receipt = preparedReceiptSlots[slot];
            return receipt != null;
        }

        private bool IsWorldEntryPeerCurrent(CSteamID peer, WorldEntryLoadAttempt attempt) =>
            IsCurrentWorldEntryAttempt(attempt) && peer.m_SteamID != worldEntrySession.LocalActorSteamId &&
            attempt.Contains(peer.m_SteamID);

        public void BroadcastReadyToPlay(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !worldEntryStartDispatched || !IsCurrentWorldEntryAttempt(attempt) ||
                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !ReferenceEquals(worldEntrySession, session)) return;
            byte[] message = WorldEntryLoadCodec.WriteReady(attempt);
            if (message == null || !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !ReferenceEquals(worldEntrySession, session)) return;
            SendWorldEntryToRoster(attempt, message, EP2PSend.k_EP2PSendReliable,
                requireReadyFrame: true);
        }

        public void BroadcastWorldEntryBarrier(
            WorldEntryLoadAttempt attempt, WorldEntryBarrierPhase phase, bool reliableFallback = false)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                worldEntrySession.Role != ActorOperationSessionRole.Host ||
                (phase != WorldEntryBarrierPhase.Prepare && phase != WorldEntryBarrierPhase.Release)) return;
            byte[] message = WorldEntryLoadCodec.WriteBarrier(attempt, phase);
            if (message == null || !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt)) return;
            for (int i = 0; i < 3; i++)
            {
                if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !IsCurrentWorldEntryAttempt(attempt)) return;
                SendWorldEntryToRoster(attempt, message, EP2PSend.k_EP2PSendUnreliable,
                    barrierPhase: phase);
            }
            if (reliableFallback)
                SendWorldEntryToRoster(attempt, message, EP2PSend.k_EP2PSendReliable,
                    barrierPhase: phase);
        }

        private void SendWorldEntryToRoster(
            WorldEntryLoadAttempt attempt, byte[] message, EP2PSend sendType,
            bool requireReadyFrame = false,
            WorldEntryBarrierPhase? barrierPhase = null)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (!worldEntryStartDispatched || !IsCurrentWorldEntryAttempt(attempt)) return;
            if (requireReadyFrame && (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !ReferenceEquals(worldEntrySession, session))) return;
            if (session == null) return;
            ulong local = session.LocalActorSteamId;

            if (requireReadyFrame)
            {
                if (sendType != EP2PSend.k_EP2PSendReliable ||
                    (session.Role != ActorOperationSessionRole.Host &&
                     session.Role != ActorOperationSessionRole.Client) ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                    !WorldEntryReadyWireProtocolVocabulary.EnsureCoverage()) return;

                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                ReliableTransport reliable = Reliable;
                if (lobby == null || reliable == null ||
                    !IsCurrentWorldEntryAttempt(attempt) ||
                    !ReferenceEquals(worldEntrySession, session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(Reliable, reliable)) return;

                var recipients = new List<CSteamID>(attempt.Roster.Count - 1);
                for (int i = 0; i < attempt.Roster.Count; i++)
                {
                    ulong member = attempt.Roster[i];
                    if (member == local) continue;
                    recipients.Add(new CSteamID(member));
                }

                // Route preparation inside the reliable transport may invoke
                // membership callbacks. Its final guard is therefore only a
                // passive proof over this exact captured session/attempt and
                // frozen destination cohort.
                reliable.TryQueueGuardedBatch(recipients, message, 0, () =>
                    IsWorldEntryReadyQueueProofCurrent(
                        attempt, session, lobby, reliable, recipients));
                return;
            }

            if (barrierPhase.HasValue)
            {
                WorldEntryBarrierPhase phase = barrierPhase.Value;
                if (!IsValidWorldEntryBarrierEgress(session, phase) ||
                    sendType != EP2PSend.k_EP2PSendUnreliable &&
                    sendType != EP2PSend.k_EP2PSendReliable ||
                    !WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                    !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return;

                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                ReliableTransport reliable = Reliable;
                if (lobby == null || reliable == null ||
                    !ReferenceEquals(worldEntrySession, session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                    !ReferenceEquals(Reliable, reliable)) return;

                var recipients = new List<CSteamID>(attempt.Roster.Count - 1);
                for (int i = 0; i < attempt.Roster.Count; i++)
                {
                    ulong member = attempt.Roster[i];
                    if (member != session.LocalActorSteamId)
                        recipients.Add(new CSteamID(member));
                }
                if (!IsWorldEntryBarrierRosterPrepared(recipients, session, lobby, phase) ||
                    !IsWorldEntryBarrierQueueProofCurrent(
                        attempt, session, lobby, reliable, recipients, phase, message)) return;

                if (sendType == EP2PSend.k_EP2PSendReliable)
                {
                    reliable.TryQueueGuardedBatch(recipients, message, 0, () =>
                        IsWorldEntryBarrierQueueProofCurrent(
                            attempt, session, lobby, reliable, recipients, phase, message));
                    return;
                }

                for (int i = 0; i < recipients.Count; i++)
                {
                    CSteamID peer = recipients[i];
                    if (!IsWorldEntryBarrierImmediateSendPrepared(
                        attempt, session, lobby, reliable, recipients, peer, phase, message)) return;
                    SendBinaryImmediate(peer, (byte[])message.Clone(), sendType, 0);
                    if (!IsWorldEntryBarrierQueueProofCurrent(
                        attempt, session, lobby, reliable, recipients, phase, message)) return;
                }
                return;
            }

            foreach (ulong member in attempt.Roster)
            {
                if (member == local) continue;
                if (!IsCurrentWorldEntryAttempt(attempt)) return;
                SendBinary(new CSteamID(member), message, sendType);
            }
        }

        private static bool IsValidWorldEntryBarrierEgress(
            ActorOperationSessionBinding session, WorldEntryBarrierPhase phase) =>
            session != null &&
            ((session.Role == ActorOperationSessionRole.Host &&
              (phase == WorldEntryBarrierPhase.Prepare || phase == WorldEntryBarrierPhase.Release)) ||
             (session.Role == ActorOperationSessionRole.Client &&
              phase == WorldEntryBarrierPhase.Prepared));

        private bool IsWorldEntryBarrierRosterPrepared(
            IList<CSteamID> recipients,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            WorldEntryBarrierPhase phase)
        {
            if (recipients == null || recipients.Count == 0 ||
                session?.Role != ActorOperationSessionRole.Host ||
                (phase != WorldEntryBarrierPhase.Prepare &&
                 phase != WorldEntryBarrierPhase.Release)) return false;
            for (int i = 0; i < recipients.Count; i++)
                if (!IsWorldEntryBarrierPeerPrepared(recipients[i], session, lobby, phase))
                    return false;
            return WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage();
        }

        private bool IsWorldEntryBarrierPeerPrepared(
            CSteamID peer,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            WorldEntryBarrierPhase phase)
        {
            bool hostEgress = session?.Role == ActorOperationSessionRole.Host &&
                (phase == WorldEntryBarrierPhase.Prepare || phase == WorldEntryBarrierPhase.Release);
            bool clientPrepared = session?.Role == ActorOperationSessionRole.Client &&
                phase == WorldEntryBarrierPhase.Prepared && peer.m_SteamID == session.HostSteamId;
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !SteamManager.Initialized || peer == CSteamID.Nil ||
                (!hostEgress && !clientPrepared) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true ||
                ((session.Role == ActorOperationSessionRole.Host) != lobby.IsHost) ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentLobbyMember(peer) || !lobby.IsPeerCompatibilityValidated(peer) ||
                IsPeerReleased(peer) || !lobby.HasCachedPeerCompatibility(peer.m_SteamID) ||
                (hostEgress && !lobby.HasCompletedHostPeerAdmission(peer))) return false;
            return WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(this, Instance);
        }

        private bool IsWorldEntryBarrierQueueProofCurrent(
            WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            IList<CSteamID> recipients,
            WorldEntryBarrierPhase phase,
            byte[] message)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !SteamManager.Initialized || !ReferenceEquals(this, Instance) ||
                session == null || !IsValidWorldEntryBarrierEgress(session, phase) ||
                !ReferenceEquals(worldEntrySession, session) || attempt == null ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !worldEntryStartDispatched || !attempt.MatchesSession(session) ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding currentSession, out _) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId, out ActorOperationSessionBinding localSession) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(localSession, session) ||
                !SameWorldEntrySession(session, currentSession) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                ((session.Role == ActorOperationSessionRole.Host) != lobby.IsHost) ||
                !ReferenceEquals(Reliable, reliable) || recipients == null ||
                recipients.Count == 0 || recipients.Count > 3 ||
                !IsExactWorldEntryBarrierMessage(message, attempt, phase)) return false;

            if (session.Role == ActorOperationSessionRole.Host)
            {
                if (recipients.Count != attempt.Roster.Count - 1) return false;
                int destination = 0;
                for (int i = 0; i < attempt.Roster.Count; i++)
                {
                    ulong member = attempt.Roster[i];
                    if (member == session.LocalActorSteamId) continue;
                    CSteamID peer = new CSteamID(member);
                    if (destination >= recipients.Count || recipients[destination] != peer ||
                        IsPeerReleased(peer) || !lobby.HasCachedPeerCompatibility(member) ||
                        !lobby.HasCompletedHostPeerAdmission(peer)) return false;
                    destination++;
                }
                if (destination != recipients.Count) return false;
            }
            else if (phase != WorldEntryBarrierPhase.Prepared || recipients.Count != 1 ||
                recipients[0].m_SteamID != session.HostSteamId ||
                !attempt.Contains(session.LocalActorSteamId) ||
                IsPeerReleased(recipients[0]) ||
                !lobby.HasCachedPeerCompatibility(session.HostSteamId)) return false;

            return WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage();
        }

        private bool IsWorldEntryBarrierImmediateSendPrepared(
            WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            IList<CSteamID> recipients,
            CSteamID peer,
            WorldEntryBarrierPhase phase,
            byte[] message)
        {
            // Authenticate the native local actor before callback-capable
            // target checks, authenticate again after those checks, then use
            // only the passive captured-session proof at the native sink.
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !IsWorldEntryBarrierPeerPrepared(peer, session, lobby, phase) ||
                !IsCurrentWorldEntryAttempt(attempt)) return false;
            return IsWorldEntryBarrierQueueProofCurrent(
                attempt, session, lobby, reliable, recipients, phase, message);
        }

        private static bool IsExactWorldEntryBarrierMessage(
            byte[] message, WorldEntryLoadAttempt attempt, WorldEntryBarrierPhase phase)
        {
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                message == null) return false;
            try
            {
                var reader = new MsgReader(message, message.Length);
                // A Prepared report is judged by the report codec: the bare phase
                // frame is the old schema and is never an exact Prepared message.
                if (phase == WorldEntryBarrierPhase.Prepared)
                    return WorldEntryLoadCodec.TryReadPrepared(ref reader, attempt, out _) &&
                        WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage();
                return WorldEntryLoadCodec.TryReadBarrier(ref reader, attempt,
                    out WorldEntryBarrierPhase actualPhase) && actualPhase == phase &&
                    WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage();
            }
            catch (ArgumentException) { return false; }
        }

        private bool IsWorldEntryReadyQueueProofCurrent(
            WorldEntryLoadAttempt attempt,
            ActorOperationSessionBinding session,
            SteamLobbyManager lobby,
            ReliableTransport reliable,
            IList<CSteamID> recipients)
        {
            if (!WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !SteamManager.Initialized || !ReferenceEquals(this, Instance) ||
                session == null ||
                (session.Role != ActorOperationSessionRole.Host &&
                 session.Role != ActorOperationSessionRole.Client) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !worldEntryStartDispatched || attempt == null ||
                !attempt.MatchesSession(session) ||
                !ActorOperationSession.TryGetCurrent(session.LobbyId,
                    session.LocalActorSteamId, session.HostSteamId,
                    out ActorOperationSessionBinding currentSession, out _) ||
                !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                    session.LocalActorSteamId,
                    out ActorOperationSessionBinding localSession) ||
                !ReferenceEquals(currentSession, session) ||
                !ReferenceEquals(localSession, session) ||
                !SameWorldEntrySession(session, currentSession) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                lobby?.IsInLobby != true ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                ((session.Role == ActorOperationSessionRole.Host) != lobby.IsHost) ||
                !ReferenceEquals(Reliable, reliable) || recipients == null ||
                recipients.Count != attempt.Roster.Count - 1)
                return false;

            int destination = 0;
            for (int i = 0; i < attempt.Roster.Count; i++)
            {
                ulong member = attempt.Roster[i];
                if (member == session.LocalActorSteamId) continue;
                if (destination >= recipients.Count ||
                    recipients[destination] != new CSteamID(member) ||
                    IsPeerReleased(new CSteamID(member)) ||
                    !lobby.HasCachedPeerCompatibility(member) ||
                    (session.Role == ActorOperationSessionRole.Host &&
                     !lobby.HasCompletedHostPeerAdmission(new CSteamID(member)))) return false;
                destination++;
            }

            return destination == recipients.Count &&
                WorldEntryReadyWireProtocolVocabulary.EnsureCoverage() &&
                WorldEntryLoadAttempt.EnsureRecordTypeCoverage();
        }

        public void SendWorldEntryPreparedToHost(WorldEntryLoadAttempt attempt, WorldEntryInstalledReceipt receipt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (!WorldEntryBarrierWireProtocolVocabulary.EnsureCoverage() ||
                !worldEntryStartDispatched || !IsCurrentWorldEntryAttempt(attempt) ||
                worldEntrySession.Role != ActorOperationSessionRole.Client ||
                receipt == null) return;
            // The report carries what this client installed: its checkpoint
            // revision and the digest of its own record in it.
            byte[] message = WorldEntryLoadCodec.WritePrepared(attempt, receipt);
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ReliableTransport reliable = Reliable;
            var recipients = new List<CSteamID> { new CSteamID(session.HostSteamId) };
            if (message == null || lobby == null || reliable == null ||
                !IsWorldEntryBarrierPeerPrepared(recipients[0], session, lobby,
                    WorldEntryBarrierPhase.Prepared) ||
                !IsWorldEntryBarrierQueueProofCurrent(attempt, session, lobby, reliable,
                    recipients, WorldEntryBarrierPhase.Prepared, message)) return;
            for (int i = 0; i < 3; i++)
            {
                if (!IsWorldEntryBarrierImmediateSendPrepared(
                    attempt, session, lobby, reliable, recipients, recipients[0],
                    WorldEntryBarrierPhase.Prepared, message)) return;
                SendBinaryImmediate(recipients[0], (byte[])message.Clone(),
                    EP2PSend.k_EP2PSendUnreliable, 0);
                if (!IsWorldEntryBarrierQueueProofCurrent(attempt, session, lobby, reliable,
                    recipients, WorldEntryBarrierPhase.Prepared, message)) return;
            }
        }
    }
}
