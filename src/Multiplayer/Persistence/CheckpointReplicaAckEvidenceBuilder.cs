using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Receiver side of the replica ACK: builds the one piece of evidence a client
    /// may report for a checkpoint it installed. Every value comes from the
    /// installed replica, never from a claim:
    /// <list type="number">
    /// <item>the catalog lease is taken first, then the replica store's, and the
    /// store reopens its passive-install receipt read-only, which re-verifies the
    /// installed container and rehashes the container file, the transition witness
    /// and the durable revision index against the record;</item>
    /// <item>the receipt must be for this store and the offered reference;</item>
    /// <item>the offered package digest must equal the container digest just
    /// rehashed, and the offered transfer identity digest must equal the one derived
    /// from that same installed package.</item>
    /// </list>
    /// A missing, corrupt, edited or different install produces no evidence. The
    /// local Steam ID and the offered session GUID are the only values taken on
    /// trust, because no installed byte can prove them; the host binds both again
    /// from its authenticated peer and its frozen roster.
    /// <para>
    /// This type observes no transport, sends nothing and moves no head. It does
    /// not prove the playable save is valid, only that the installed replica is
    /// intact and is the offered one.
    /// </para>
    /// </summary>
    internal static class CheckpointReplicaAckEvidenceBuilder
    {
#if CHECKPOINT_DURABILITY_TEST_SEAM
        internal static Action<string> StageCallbackForTest;
        private static void StageForTest(string stage) => StageCallbackForTest?.Invoke(stage);
#else
        private static void StageForTest(string stage) { }
#endif

        internal static bool TryBuild(string catalogRoot, Guid replicaStoreId,
            ulong localSteamId, CheckpointReplicaAckOfferContext offer,
            ICheckpointPublicationFiles files, out CheckpointReplicaAckEvidence evidence,
            out CheckpointReplicaAckFailure failure)
        {
            evidence = null;
            failure = CheckpointReplicaAckFailure.InvalidInput;
            if (files == null || replicaStoreId == Guid.Empty || localSteamId == 0UL ||
                offer == null || offer.Reference == null) return false;

            failure = CheckpointReplicaAckFailure.StorageFailure;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string rootPath)) return false;

            CheckpointReplicaInstallReceipt receipt;
            if (!CheckpointPublicationLease.TryAcquireExisting(rootPath,
                    out CheckpointPublicationLease catalogLease, out _)) return false;
            using (catalogLease)
            {
                StageForTest("evidence catalog lease held");
                failure = CheckpointReplicaAckFailure.ReceiptUnavailable;
                if (!CheckpointReplicaInstallStore.TryReadInstalledReceiptReadOnly(rootPath,
                        replicaStoreId, offer.Reference, files, out receipt, out _) ||
                    receipt == null) return false;
            }

            failure = CheckpointReplicaAckFailure.ReceiptMismatch;
            if (receipt.StoreId != replicaStoreId || receipt.Record == null ||
                receipt.Record.StoreId != replicaStoreId ||
                !receipt.Reference.Equals(offer.Reference)) return false;

            byte[] installedContainer = receipt.Record.GetContainerDigest();
            byte[] revisionIndex = receipt.Record.GetIndexDigest();
            failure = CheckpointReplicaAckFailure.MismatchedPackage;
            if (!CheckpointReplicaAckIdentity.DigestsEqual(installedContainer,
                    offer.GetPackageDigest())) return false;
            failure = CheckpointReplicaAckFailure.MismatchedTransfer;
            if (!CheckpointReplicaAckIdentity.TryDeriveTransferDigest(receipt.Reference,
                    receipt.Record.ContainerLength, installedContainer,
                    out byte[] installedTransfer) ||
                !CheckpointReplicaAckIdentity.DigestsEqual(installedTransfer,
                    offer.GetTransferDigest())) return false;

            failure = CheckpointReplicaAckFailure.InvalidEvidence;
            return CheckpointReplicaAckEvidence.TryCreate(localSteamId, receipt.Reference,
                offer.GetPackageDigest(), offer.GetTransferDigest(), offer.SessionId,
                installedContainer, revisionIndex, out evidence, out failure);
        }
    }
}
