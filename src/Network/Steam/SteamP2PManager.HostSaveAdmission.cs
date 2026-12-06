using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // This is shared with the running-join protocol, but lives beside the
        // host-save admission closure so checkpoint serving can link the real
        // authority without linking the running-join message implementation.
        private sealed class AcceptedRunningGameJoin
        {
            internal ActorOperationSessionBinding Session;
            internal CSteamID Peer;
            internal ulong RequestId;
            internal WorldEntryLoadAttempt Attempt;
            // Late-join authority is pinned to the campaign that was active
            // when the pair attempt was minted, not merely to its lobby epoch.
            internal MainGame HostGame;
            internal GameSave HostSave;
            internal SaveSlotData HostSlot;
            internal string HostSlotFilename;
            internal float ExpiresAt;
            internal bool ReadyReceived;
            // One owner covers every proof, queue callback, postqueue check, and
            // state publication for this accepted handoff. Host ticks and duplicate
            // Ready frames may observe the row during those callbacks.
            internal bool HandoffInProgress;
            internal bool HostReadyQueued;
            internal bool HostReadyQueueInProgress;
            internal int HostReadyQueueAttempts;
            internal float NextHostReadyQueueAt;
            internal bool PrepareQueueInProgress;
            internal int PrepareQueueAttempts;
            internal float NextPrepareQueueAt;
            internal bool PrepareSent;
            internal bool ReleaseSent;
            internal bool ReleaseInProgress;
            // The first installed-checkpoint receipt the host judged and accepted from
            // this joiner. A later Prepared that reports something else is refused.
            internal WorldEntryInstalledReceipt InstalledReceipt;
        }

        private readonly Dictionary<ulong, AcceptedRunningGameJoin>
            acceptedRunningGameJoins =
                new Dictionary<ulong, AcceptedRunningGameJoin>();

        internal bool IsAcceptedRunningGameJoinPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil || !acceptedRunningGameJoins.TryGetValue(
                    peer.m_SteamID, out AcceptedRunningGameJoin accepted))
                return false;
            return IsAcceptedRunningGameJoinCurrent(accepted);
        }

        internal bool CanPeerRequestActiveHostSave(CSteamID peer)
        {
            return peer != CSteamID.Nil &&
                (IsPeerInFrozenInitialWorldEntry(peer) ||
                 IsAcceptedRunningGameJoinPeer(peer));
        }

        internal bool IsPeerInFrozenInitialWorldEntry(CSteamID peer)
        {
            WorldEntryLoadAttempt attempt = activeWorldEntryAttempt;
            return peer != CSteamID.Nil && attempt != null &&
                attempt.Contains(peer.m_SteamID) && IsCurrentWorldEntryAttempt(attempt);
        }

        internal bool IsHostSaveRequestAllowedFor(CSteamID peer)
        {
            return TryCaptureHostSaveRequestAdmission(peer, out _);
        }

        internal bool TryCaptureHostSaveRequestAdmission(CSteamID peer, out object proof)
        {
            proof = null;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ActorOperationSessionBinding session = worldEntrySession;
            if (peer == CSteamID.Nil || lobby?.IsHost != true ||
                session?.Role != ActorOperationSessionRole.Host ||
                !lobby.IsPeerCompatibilityValidated(peer) ||
                !lobby.HasCompletedHostPeerAdmission(peer) ||
                !IsCurrentRunningJoinRequestSender(peer, session))
                return false;

            if (acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin accepted))
            {
                if (!IsAcceptedRunningGameJoinCurrent(accepted) ||
                    !ReferenceEquals(accepted.Session, session))
                    return false;
                proof = accepted;
                return true;
            }

            WorldEntryLoadAttempt initial = activeWorldEntryAttempt;
            if (initial == null || !initial.Contains(peer.m_SteamID) ||
                !IsCurrentWorldEntryAttempt(initial) ||
                !ReferenceEquals(activeWorldEntryAttempt, initial))
                return false;
            proof = initial;
            return true;
        }

        internal bool IsCurrentHostSaveRequestAdmission(CSteamID peer, object proof)
        {
            if (proof is AcceptedRunningGameJoin acceptedProof &&
                acceptedProof.Peer.m_SteamID == peer.m_SteamID)
                return IsAcceptedRunningGameJoinCurrent(acceptedProof);
            if (proof == null || !TryCaptureHostSaveRequestAdmission(peer, out object current) ||
                !ReferenceEquals(current, proof))
                return false;
            return true;
        }

        /// <summary>
        /// Host side: whether <paramref name="attempt"/> is exactly the load
        /// identity under which this host serves a checkpoint to <paramref name="peer"/>.
        /// It uses the same admission rule as the checkpoint transfer: a running
        /// joiner is admitted only under its accepted pair attempt, and an
        /// initial-entry member only under the host's reserved initial attempt
        /// while that roster is current. The host's initial attempt never admits
        /// a running joiner, and a joiner's pair never admits another peer.
        /// </summary>
        internal bool IsHostCheckpointInvocationCurrent(CSteamID peer,
            WorldEntryLoadAttempt attempt)
        {
            if (peer == CSteamID.Nil || attempt == null ||
                !TryCaptureHostSaveRequestAdmission(peer, out object proof))
                return false;
            AcceptedRunningGameJoin accepted = proof as AcceptedRunningGameJoin;
            WorldEntryLoadAttempt admitted = accepted != null
                ? accepted.Attempt
                : proof as WorldEntryLoadAttempt;
            if (admitted == null || !ReferenceEquals(admitted, attempt))
                return false;

            // The admission capture above queries lobby, session and schema
            // state and can run foreign callbacks. Finish with identity-only
            // reads so a replaced or removed admission cannot authorize this
            // attempt.
            if (!ReferenceEquals(this, SteamP2PManager.Instance)) return false;
            if (accepted != null)
                return acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                        out AcceptedRunningGameJoin current) &&
                    ReferenceEquals(current, accepted) &&
                    ReferenceEquals(worldEntrySession, accepted.Session) &&
                    Time.realtimeSinceStartup < accepted.ExpiresAt;
            // An accepted-join entry, even a lapsed one, takes precedence over
            // the initial roster for that peer in the capture above.
            return !acceptedRunningGameJoins.ContainsKey(peer.m_SteamID) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                attempt.Contains(peer.m_SteamID);
        }

        private bool IsAcceptedRunningGameJoinCurrent(
            AcceptedRunningGameJoin accepted)
        {
            if (accepted == null ||
                Time.realtimeSinceStartup >= accepted.ExpiresAt ||
                !acceptedRunningGameJoins.TryGetValue(accepted.Peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, accepted) ||
                !ReferenceEquals(worldEntrySession, accepted.Session) ||
                !IsAcceptedRunningJoinHostSaveCurrent(accepted) ||
                !IsRunningGameJoinPairCurrent(accepted.Attempt, accepted.Session) ||
                !IsCurrentRunningJoinRequestSender(accepted.Peer, accepted.Session))
                return false;

            // Owner/member/session queries above are callback-capable. Finish
            // with identity-only checks, including the cached schema verdict,
            // so replacement/refusal cannot authorize the captured record.
            return WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(worldEntrySession, accepted.Session) &&
                acceptedRunningGameJoins.TryGetValue(accepted.Peer.m_SteamID,
                    out current) && ReferenceEquals(current, accepted) &&
                IsAcceptedRunningJoinHostSaveCurrent(accepted) &&
                Time.realtimeSinceStartup < accepted.ExpiresAt;
        }

        private bool IsCurrentRunningJoinRequestSender(
            CSteamID sender, ActorOperationSessionBinding session)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            return ReferenceEquals(this, SteamP2PManager.Instance) &&
                session != null && session.Role == ActorOperationSessionRole.Host &&
                sender != CSteamID.Nil && sender.m_SteamID != session.LocalActorSteamId &&
                lobby?.IsHost == true && lobby.IsInLobby &&
                lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                lobby.HasCompletedHostPeerAdmission(sender) &&
                lobby.IsPeerCompatibilityValidated(sender) &&
                IsCurrentLobbyMember(sender) && IsCurrentWorldEntrySession(session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                lobby.HasCompletedHostPeerAdmission(sender) &&
                lobby.HasCachedPeerCompatibility(sender.m_SteamID) &&
                !IsPeerReleased(sender);
        }

        private bool IsRunningGameJoinPairCurrent(
            WorldEntryLoadAttempt attempt, ActorOperationSessionBinding session)
        {
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                attempt == null || attempt.Roster.Count != 2 ||
                attempt.IsNewGame || !attempt.MatchesSession(session) ||
                !attempt.Contains(session.HostSteamId) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                session.Role != ActorOperationSessionRole.Host &&
                session.Role != ActorOperationSessionRole.Client)
                return false;

            ulong newcomer = 0UL;
            for (int i = 0; i < attempt.Roster.Count; i++)
                if (attempt.Roster[i] != session.HostSteamId)
                    newcomer = attempt.Roster[i];
            if (newcomer == 0UL || newcomer == session.HostSteamId)
                return false;

            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (lobby?.IsInLobby != true || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsCurrentWorldEntrySession(session))
                return false;

            int count = lobby.GetLobbyMemberCount();
            if (count < 2 || count > WorldEntryLoadAttempt.MaxRosterCount)
                return false;
            bool hasHost = false;
            bool hasNewcomer = false;
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(
                    new CSteamID(session.LobbyId), i);
                if (member == CSteamID.Nil) return false;
                hasHost |= member.m_SteamID == session.HostSteamId;
                hasNewcomer |= member.m_SteamID == newcomer;
            }
            if (!hasHost || !hasNewcomer || lobby.GetLobbyMemberCount() != count)
                return false;

            ulong remoteActor = session.LocalActorSteamId == session.HostSteamId
                ? newcomer
                : session.HostSteamId;
            bool compatible = lobby.IsPeerCompatibilityValidated(
                new CSteamID(remoteActor));
            bool current = compatible && WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                IsCurrentWorldEntrySession(session);
            return current && WorldEntryLoadAttempt.EnsureRecordTypeCoverage() &&
                ReferenceEquals(this, SteamP2PManager.Instance) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                lobby.IsInLobby && lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
                ReferenceEquals(worldEntrySession, session) &&
                attempt.Contains(session.HostSteamId) && attempt.Contains(newcomer);
        }

        private bool IsActiveHostSaveAvailable() =>
            TryCaptureActiveHostSave(out _, out _, out _, out _);

        private static bool TryCaptureActiveHostSave(
            out MainGame game,
            out GameSave save,
            out SaveSlotData slot,
            out string filename)
        {
            game = MainGame.me;
            save = game?.save;
            slot = game?.save_slot;
            filename = slot?.filename_no_extension;
            return MainGame.game_started && game != null && save != null &&
                slot != null && !string.IsNullOrWhiteSpace(filename) &&
                ReferenceEquals(MainGame.me, game) && MainGame.game_started &&
                ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.save_slot, slot) &&
                string.Equals(filename, slot.filename_no_extension,
                    StringComparison.Ordinal);
        }

        private static bool IsAcceptedRunningJoinHostSaveCurrent(
            AcceptedRunningGameJoin accepted)
        {
            return accepted != null && MainGame.game_started &&
                ReferenceEquals(MainGame.me, accepted.HostGame) &&
                accepted.HostGame != null &&
                ReferenceEquals(accepted.HostGame.save, accepted.HostSave) &&
                ReferenceEquals(accepted.HostGame.save_slot, accepted.HostSlot) &&
                accepted.HostSave != null && accepted.HostSlot != null &&
                string.Equals(accepted.HostSlotFilename,
                    accepted.HostSlot.filename_no_extension,
                    StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(accepted.HostSlotFilename);
        }
    }
}
