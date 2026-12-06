using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Connects the durable replica-ACK roster to two persistence boundaries:
    /// freezing the required peer set at an exact committed head, and recording
    /// one peer's acknowledgement from its verified passive-install receipt.
    /// <para>
    /// These helpers accept caller-supplied package/transfer identities and the
    /// accepted session. They do not authenticate a peer, observe transport,
    /// freeze a live lobby roster, prove a playable install, or move the campaign
    /// head. The transfer/install caller remains responsible for those checks
    /// before it supplies the exact inputs.
    /// </para>
    /// </summary>
    internal static class CheckpointReplicaAckCompletion
    {
        /// <summary>
        /// Freezes one replica set only when <paramref name="committedReference"/>
        /// is the campaign's current stored head. The roster then persists with
        /// every required peer pending.
        /// </summary>
        internal static bool TryFreezeAtCommit(string root, Guid campaignId,
            CampaignRevisionReference committedReference, byte[] packageDigest,
            byte[] transferDigest, Guid acceptedSessionId,
            IReadOnlyList<ulong> requiredPeers, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidInput;
            if (files == null || campaignId == Guid.Empty ||
                committedReference == null ||
                committedReference.CampaignId != campaignId) return false;

            failure = CheckpointReplicaAckFailure.StorageFailure;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath)) return false;
            if (!CheckpointPublicationLease.TryAcquireExisting(rootPath,
                    out CheckpointPublicationLease rootLease, out _)) return false;
            using (rootLease)
            {
                bool present;
                CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                    CheckpointPublicationStore.HeadPath(rootPath, campaignId), files,
                    out present);
                if (!present || head == null || head.CampaignId != campaignId ||
                    !head.Equals(committedReference))
                {
                    failure = CheckpointReplicaAckFailure.HeadMismatch;
                    return false;
                }

                bool empty = requiredPeers != null && requiredPeers.Count == 0;
                if (empty
                        ? !CheckpointReplicaAckRoster.TryCreateEmpty(committedReference,
                            packageDigest, transferDigest, acceptedSessionId,
                            out roster, out failure)
                        : !CheckpointReplicaAckRoster.TryCreate(committedReference,
                            packageDigest, transferDigest, acceptedSessionId, requiredPeers,
                            out roster, out failure)) return false;
                return CheckpointReplicaAckStore.TryCreateRoster(rootPath, roster, files,
                    out failure);
            }
        }

        /// <summary>
        /// Records one peer's acknowledgement from the exact passive-install
        /// receipt in that replica's store. The receipt must prove the same store
        /// and reference, and the frozen roster must name the peer and accepted
        /// session. The evidence binds the receipt's reopened container digest and
        /// durable revision-index digest; a missing or mismatched receipt writes
        /// nothing.
        /// </summary>
        internal static bool TryAcknowledgeInstalledReplica(string root,
            Guid replicaStoreId, CampaignRevisionReference reference,
            ulong peerSteamId, Guid acceptedSessionId,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidInput;
            if (files == null || replicaStoreId == Guid.Empty || reference == null ||
                peerSteamId == 0UL || acceptedSessionId == Guid.Empty) return false;

            failure = CheckpointReplicaAckFailure.StorageFailure;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath) ||
                !CheckpointPublicationLease.TryAcquireExisting(rootPath,
                    out CheckpointPublicationLease rootLease, out _)) return false;
            using (rootLease)
            {
                if (!CheckpointReplicaAckStore.TryRead(rootPath, reference, files,
                        out CheckpointReplicaAckRoster current, out failure)) return false;
                failure = CheckpointReplicaAckFailure.NotRequiredPeer;
                if (!current.TryGetEntry(peerSteamId, out _)) return false;
                failure = CheckpointReplicaAckFailure.MismatchedSession;
                if (current.SessionId != acceptedSessionId) return false;

                failure = CheckpointReplicaAckFailure.ReceiptUnavailable;
                if (!CheckpointReplicaInstallStore.TryReadInstalledReceiptReadOnly(rootPath,
                        replicaStoreId, reference, files,
                        out CheckpointReplicaInstallReceipt receipt, out _) ||
                    receipt == null) return false;
                failure = CheckpointReplicaAckFailure.ReceiptMismatch;
                if (receipt.StoreId != replicaStoreId ||
                    !receipt.Reference.Equals(reference)) return false;

                failure = CheckpointReplicaAckFailure.InvalidEvidence;
                if (!CheckpointReplicaAckEvidence.TryCreate(peerSteamId, reference,
                        current.GetPackageDigest(), current.GetTransferDigest(),
                        acceptedSessionId, receipt.Record.GetContainerDigest(),
                        receipt.Record.GetIndexDigest(),
                        out CheckpointReplicaAckEvidence evidence, out failure))
                    return false;
                return CheckpointReplicaAckStore.TryAcknowledge(rootPath, evidence, files,
                    out roster, out failure);
            }
        }
    }
}
