using System;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private const float RunningJoinCheckpointProgressIdleSeconds = 180f;

        /// <summary>
        /// Called immediately after the checkpoint runtime authenticates a strictly
        /// advancing receiver Credit or commits a successful host Chunk send. Those
        /// call sites already closed the exact transfer, source, session, lobby and
        /// nonce; this method only closes the accepted-row identity and deadlines.
        /// </summary>
        private void NoteRunningJoinCheckpointDataProgress(
            HostCheckpointTransfer transfer, float previousTransferProgressAt)
        {
            if (!TryGetCurrentRunningJoinForProgress(transfer,
                    out AcceptedRunningGameJoin accepted)) return;
            if (!transfer.OfferSent || transfer.Source == null ||
                transfer.Cursor == null || transfer.EndSent ||
                transfer.SelectionAgreementWaiting) return;

            float now = Time.realtimeSinceStartup;
            if (now >= accepted.ExpiresAt || now >=
                    previousTransferProgressAt + HostTransferIdleSeconds) return;

            float nextExpiry = Math.Min(
                now + RunningJoinCheckpointProgressIdleSeconds,
                transfer.LastProgressAt + HostTransferIdleSeconds);
            // The host transfer's own idle deadline is the nearer bound while it
            // owns byte delivery. Assigning the cap also prevents the original
            // admission lease from outliving an idle transfer.
            if (nextExpiry > now) accepted.ExpiresAt = nextExpiry;
        }

        /// <summary>
        /// A successful End commits the exact byte-transfer stage, including the
        /// cached exact-replica route. Bound the accepted row to the transfer's own
        /// idle deadline until PassiveReplicaInstalled opens selection.
        /// </summary>
        private void NoteRunningJoinCheckpointEndSent(
            HostCheckpointTransfer transfer, float previousTransferProgressAt)
        {
            if (!TryGetCurrentRunningJoinForProgress(transfer,
                    out AcceptedRunningGameJoin accepted) ||
                transfer.SelectionAgreementWaiting) return;
            float now = Time.realtimeSinceStartup;
            if (now >= accepted.ExpiresAt || now >=
                    previousTransferProgressAt + HostTransferIdleSeconds) return;
            float nextExpiry = Math.Min(
                now + RunningJoinCheckpointProgressIdleSeconds,
                transfer.LastProgressAt + HostTransferIdleSeconds);
            if (nextExpiry > now) accepted.ExpiresAt = nextExpiry;
        }

        /// <summary>
        /// Extends the exact accepted row through the already bounded selection
        /// phase. The caller invokes this only after the first PassiveInstalled
        /// transition and its callback-currentness fence.
        /// </summary>
        private void NoteRunningJoinCheckpointSelectionPhase(
            HostCheckpointTransfer transfer)
        {
            if (!TryGetCurrentRunningJoinForProgress(transfer,
                    out AcceptedRunningGameJoin accepted)) return;
            float now = Time.realtimeSinceStartup;
            float deadline = transfer.SelectionAgreementDeadlineAt;
            if (!transfer.SelectionAgreementWaiting || deadline <= now ||
                now >= accepted.ExpiresAt) return;
            accepted.ExpiresAt = deadline;
        }

        /// <summary>
        /// A matching SelectedHeadAccepted is positive proof that selection ended.
        /// Give native load/Ready the existing 180-second phase budget. The caller
        /// closes current transfer/source/nonce identities again after callbacks.
        /// </summary>
        private void NoteRunningJoinCheckpointReadyPhase(
            HostCheckpointTransfer transfer)
        {
            if (!TryGetCurrentRunningJoinForProgress(transfer,
                    out AcceptedRunningGameJoin accepted)) return;
            float now = Time.realtimeSinceStartup;
            if (!transfer.SelectionAgreementWaiting ||
                now >= transfer.SelectionAgreementDeadlineAt ||
                now >= accepted.ExpiresAt) return;
            accepted.ExpiresAt = now + HostSelectionAgreementWaitSeconds;
        }

        private bool TryGetCurrentRunningJoinForProgress(
            HostCheckpointTransfer transfer,
            out AcceptedRunningGameJoin accepted)
        {
            accepted = null;
            AcceptedCheckpointTransferRequest request = transfer?.Request;
            AcceptedRunningGameJoin candidate = request?.Admission as
                AcceptedRunningGameJoin;
            ActorOperationSessionBinding session = request?.Session;
            WorldEntryLoadAttempt attempt = request?.Attempt;
            CSteamID peer = request?.Peer ?? CSteamID.Nil;
            if (transfer == null || transfer.Retired || request == null ||
                !request.IsRunningJoin || candidate == null || session == null ||
                attempt == null || peer == CSteamID.Nil ||
                !ReferenceEquals(transfer.Request, request) ||
                !ReferenceEquals(request.Owner, this) ||
                !ReferenceEquals(candidate.Session, session) ||
                !ReferenceEquals(candidate.Attempt, attempt) ||
                candidate.Peer != peer || !attempt.Contains(peer.m_SteamID) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(SteamP2PManager.Instance, this) ||
                !IsRegisteredHostCheckpointTransfer(transfer) ||
                !acceptedRunningGameJoins.TryGetValue(peer.m_SteamID,
                    out AcceptedRunningGameJoin current) ||
                !ReferenceEquals(current, candidate)) return false;

            accepted = candidate;
            return true;
        }
    }
}
