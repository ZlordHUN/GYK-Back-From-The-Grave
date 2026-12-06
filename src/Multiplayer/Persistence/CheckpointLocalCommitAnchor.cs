using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal static class CheckpointLocalCommitAnchorCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'A' };
        private static readonly byte[] Domain = Encoding.ASCII.GetBytes(
            "GraveyardKeeperCoop.LocalCheckpointCommitAnchor.v1\0");
        private const byte Version = 1;
        private const byte EnrollmentVersion = 2;
        private const int DigestBytes = 32;
        internal const int EncodedSize = 4 + 1 + 16 + CampaignLineageCodec.ReferenceSize + DigestBytes;
        internal const int EnrollmentEncodedSize = EncodedSize + 16 + DigestBytes;
        internal const int MaximumEncodedSize = EnrollmentEncodedSize;

        internal static bool TryEncode(Guid storeId, CampaignRevisionReference reference,
            out byte[] bytes, out byte[] digest)
            => TryEncode(storeId, reference, Guid.Empty, null, out bytes, out digest);

        internal static bool TryEncode(Guid storeId, CampaignRevisionReference reference,
            Guid enrollmentSeedId, byte[] enrollmentSeedDigest,
            out byte[] bytes, out byte[] digest)
        {
            bytes = null;
            digest = null;
            bool enrolled = enrollmentSeedId != Guid.Empty;
            if (storeId == Guid.Empty || reference == null ||
                enrolled != (enrollmentSeedDigest != null) ||
                enrollmentSeedDigest != null && enrollmentSeedDigest.Length != DigestBytes ||
                !CampaignLineageCodec.TryEncodeReference(reference, out byte[] encodedReference, out _))
                return false;

            var frame = new byte[enrolled ? EnrollmentEncodedSize : EncodedSize];
            Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
            frame[4] = enrolled ? EnrollmentVersion : Version;
            int offset = 5;
            WriteGuid(frame, ref offset, storeId);
            Buffer.BlockCopy(encodedReference, 0, frame, offset, encodedReference.Length);
            offset += encodedReference.Length;
            if (enrolled)
            {
                WriteGuid(frame, ref offset, enrollmentSeedId);
                Buffer.BlockCopy(enrollmentSeedDigest, 0, frame, offset, DigestBytes);
                offset += DigestBytes;
            }
            digest = DomainDigest(frame, offset);
            Buffer.BlockCopy(digest, 0, frame, offset, digest.Length);
            bytes = frame;
            return true;
        }

        internal static bool TryDecode(byte[] bytes, out Guid storeId,
            out CampaignRevisionReference reference, out byte[] digest)
            => TryDecode(bytes, out storeId, out reference, out digest, out _, out _);

        internal static bool TryDecode(byte[] bytes, out Guid storeId,
            out CampaignRevisionReference reference, out byte[] digest,
            out Guid enrollmentSeedId, out byte[] enrollmentSeedDigest)
        {
            storeId = Guid.Empty;
            reference = null;
            digest = null;
            enrollmentSeedId = Guid.Empty;
            enrollmentSeedDigest = null;
            if (bytes == null || bytes.Length != EncodedSize && bytes.Length != EnrollmentEncodedSize) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                for (int i = 0; i < Magic.Length; i++)
                    if (frozen[i] != Magic[i]) return false;
                bool enrolled = frozen[4] == EnrollmentVersion;
                if ((!enrolled && frozen[4] != Version) ||
                    frozen.Length != (enrolled ? EnrollmentEncodedSize : EncodedSize)) return false;
                int offset = 5;
                Guid decodedStore = ReadGuid(frozen, ref offset);
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference decodedReference, out _) ||
                    decodedStore == Guid.Empty) return false;
                Guid decodedSeedId = Guid.Empty;
                byte[] decodedSeedDigest = null;
                if (enrolled)
                {
                    decodedSeedId = ReadGuid(frozen, ref offset);
                    decodedSeedDigest = new byte[DigestBytes];
                    Buffer.BlockCopy(frozen, offset, decodedSeedDigest, 0, DigestBytes);
                    offset += DigestBytes;
                    if (decodedSeedId == Guid.Empty) return false;
                }
                byte[] expectedDigest = DomainDigest(frozen, offset);
                if (!BytesEqualAt(frozen, offset, expectedDigest) ||
                    !TryEncode(decodedStore, decodedReference, decodedSeedId,
                        decodedSeedDigest, out byte[] canonical, out byte[] canonicalDigest) ||
                    !BytesEqual(frozen, canonical)) return false;
                storeId = decodedStore;
                reference = decodedReference;
                digest = canonicalDigest;
                enrollmentSeedId = decodedSeedId;
                enrollmentSeedDigest = decodedSeedDigest;
                return true;
            }
            catch (Exception)
            {
                storeId = Guid.Empty;
                reference = null;
                digest = null;
                enrollmentSeedId = Guid.Empty;
                enrollmentSeedDigest = null;
                return false;
            }
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private static byte[] DomainDigest(byte[] bytes, int bodyLength)
        {
            var preimage = new byte[Domain.Length + bodyLength];
            Buffer.BlockCopy(Domain, 0, preimage, 0, Domain.Length);
            Buffer.BlockCopy(bytes, 0, preimage, Domain.Length, bodyLength);
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(preimage);
        }

        private static bool BytesEqualAt(byte[] source, int offset, byte[] expected)
        {
            if (offset < 0 || source.Length - offset != expected.Length) return false;
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= source[offset + i] ^ expected[i];
            return different == 0;
        }

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] encoded = value.ToByteArray();
            Buffer.BlockCopy(encoded, 0, bytes, offset, encoded.Length);
            offset += encoded.Length;
        }

        private static Guid ReadGuid(byte[] bytes, ref int offset)
        {
            var encoded = new byte[16];
            Buffer.BlockCopy(bytes, offset, encoded, 0, encoded.Length);
            offset += encoded.Length;
            return new Guid(encoded);
        }
    }

    /// <summary>
    /// Reopened, immutable evidence that a local managed StoreId contains the
    /// exact committed revision named by the anchor. This is storage evidence
    /// only; it is not an actor, session, admission, or acknowledgement token.
    /// </summary>
    internal static class CheckpointLocalCommitAnchorStore
    {
        internal sealed class ReopenedAnchor
        {
            private readonly byte[] digest;

            private readonly byte[] enrollmentSeedDigest;

            internal ReopenedAnchor(Guid storeId, CampaignRevisionReference reference,
                byte[] ownedDigest, Guid ownedEnrollmentSeedId = default(Guid),
                byte[] ownedEnrollmentSeedDigest = null)
            {
                StoreId = storeId;
                Reference = reference;
                digest = (byte[])ownedDigest.Clone();
                EnrollmentSeedId = ownedEnrollmentSeedId;
                enrollmentSeedDigest = ownedEnrollmentSeedDigest == null ? null :
                    (byte[])ownedEnrollmentSeedDigest.Clone();
            }

            internal Guid StoreId { get; }
            internal CampaignRevisionReference Reference { get; }
            internal Guid EnrollmentSeedId { get; }
            internal byte[] GetEnrollmentSeedDigest() => enrollmentSeedDigest == null ? null :
                (byte[])enrollmentSeedDigest.Clone();
            internal byte[] GetDigest() => (byte[])digest.Clone();
        }

        private const int MaximumAnchorBytes = CheckpointLocalCommitAnchorCodec.MaximumEncodedSize;

        /// <summary>
        /// Reopens a local genesis or Fork anchor from its managed StoreId. The
        /// catalog lock is acquired before the store lock, matching publication
        /// and selection order. Continue does not mint a new anchor.
        /// </summary>
        internal static bool TryReopen(string root, Guid storeId,
            CampaignRevisionReference anchorReference, ICheckpointPublicationFiles files,
            out ReopenedAnchor anchor)
        {
            anchor = null;
            if (storeId == Guid.Empty || anchorReference == null || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string managedRoot)) return false;
            if (!CheckpointPublicationLease.TryAcquire(managedRoot,
                    out CheckpointPublicationLease catalogLease, out _)) return false;
            using (catalogLease)
            {
                if (!ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                        managedRoot, anchorReference.CampaignId, files) ||
                    ActiveCampaignSelectionStore.HasActiveSelectionJournal(managedRoot,
                        anchorReference.CampaignId, files)) return false;
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(managedRoot, storeId);
                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out CheckpointPublicationLease storeLease, out _)) return false;
                using (storeLease)
                    return TryReopenUnderLease(storeId, storeRoot, anchorReference,
                        files, out anchor);
            }
        }

        /// <summary>
        /// Called only by publication/recovery while the store lease is held,
        /// after the durable head names the candidate and its exact publication
        /// journal is still present. Only a revision-one NewCampaign or Fork can
        /// establish this per-reference record.
        /// </summary>
        internal static bool TryPersistCommittedGenesisOrForkUnderLease(Guid storeId,
            string storeRoot, CampaignRevisionReference committedReference,
            ICheckpointPublicationFiles files, out ReopenedAnchor anchor)
        {
            anchor = null;
            if (!IsManagedStore(storeId, storeRoot) || committedReference == null || files == null)
                return false;
            string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                committedReference.CampaignId);
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                headPath, files, out bool headPresent);
            string journalPath = CheckpointPublicationStore.JournalPath(storeRoot,
                committedReference.CampaignId);
            if (!headPresent || head == null || !head.Equals(committedReference) ||
                !TryReadPublicationJournal(files, journalPath, committedReference,
                    out byte[] journalBytes, out CheckpointPublicationJournal journal) ||
                !TryOpenCommittedContainerUnderLease(storeRoot, committedReference,
                    files, out CheckpointStagedCandidate candidate)) return false;

            byte[] canonicalBytes = null;
            byte[] canonicalDigest = null;
            ActorOperationIntervalEnrollmentSeed enrollmentSeed = null;
            byte[] enrollmentSeedDigest = null;
            bool committedContainerValid = false;
            try
            {
                committedContainerValid = candidate.Reference.Equals(committedReference) &&
                    MatchesGenesisOrForkJournal(journal, candidate.Manifest);
                if (committedContainerValid)
                {
                    if (!ActorOperationIntervalEnrollmentSeed.TryCreate(storeId,
                            committedReference, ActiveCampaignSelectionAnchorKind.LocalCommit,
                            ActorOperationIntervalEnrollmentSourceKind.LocalCommit,
                            journal.OperationId, journal.StageId, journalBytes,
                            out enrollmentSeed) ||
                        !ActorOperationIntervalLifecycleStore.TryPersistOwnedSeed(files,
                            storeRoot, enrollmentSeed, out enrollmentSeedDigest))
                        committedContainerValid = false;
                }
                if (committedContainerValid)
                    committedContainerValid = CheckpointLocalCommitAnchorCodec.TryEncode(storeId,
                        committedReference, enrollmentSeed?.SeedId ?? Guid.Empty,
                        enrollmentSeedDigest, out canonicalBytes, out canonicalDigest);
            }
            catch (Exception) { committedContainerValid = false; }
            finally
            {
                try { candidate.Dispose(); }
                catch (Exception) { committedContainerValid = false; }
            }
            if (!committedContainerValid) return false;

            string anchorPath = AnchorPath(storeRoot, committedReference);
            if (files.DirectoryExists(anchorPath)) return false;
            if (files.FileExists(anchorPath))
            {
                if (!TryReadAnchor(files, anchorPath, out byte[] existingBytes,
                        out Guid existingStoreId, out CampaignRevisionReference existingReference,
                        out byte[] existingDigest) || existingStoreId != storeId ||
                    !existingReference.Equals(committedReference) ||
                    !CheckpointLocalCommitAnchorCodec.BytesEqual(existingBytes, canonicalBytes) ||
                    !CheckpointLocalCommitAnchorCodec.BytesEqual(existingDigest, canonicalDigest))
                    return false;
            }
            else if (!WriteNew(files, anchorPath, canonicalBytes)) return false;

            if (!TryReopenUnderLease(storeId, storeRoot, committedReference,
                    files, out ReopenedAnchor reopened) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(reopened.GetDigest(), canonicalDigest) ||
                !TryReadPublicationJournal(files, journalPath, committedReference,
                    out byte[] finalJournalBytes, out _) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(journalBytes, finalJournalBytes))
                return false;
            CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                headPath, files, out bool finalPresent);
            if (!finalPresent || finalHead == null || !finalHead.Equals(committedReference)) return false;
            anchor = reopened;
            return true;
        }

        /// <summary>Reopens exact stored evidence while the selected store is locked.</summary>
        internal static bool TryReopenUnderLease(Guid storeId, string storeRoot,
            CampaignRevisionReference anchorReference, ICheckpointPublicationFiles files,
            out ReopenedAnchor anchor)
        {
            anchor = null;
            if (!IsManagedStore(storeId, storeRoot) || anchorReference == null || files == null)
                return false;
            string path = AnchorPath(storeRoot, anchorReference);
            if (!TryReadAnchor(files, path, out byte[] bytes, out Guid recordedStoreId,
                    out CampaignRevisionReference recordedReference, out byte[] digest,
                    out Guid enrollmentSeedId, out byte[] enrollmentSeedDigest) ||
                recordedStoreId != storeId || !recordedReference.Equals(anchorReference) ||
                !IsPermittedAnchorReference(anchorReference) ||
                enrollmentSeedId != Guid.Empty &&
                    !ActorOperationIntervalLifecycleStore.TryReadSeed(files, storeRoot,
                        anchorReference.CampaignId, enrollmentSeedId, enrollmentSeedDigest,
                        out ActorOperationIntervalEnrollmentSeed _) ||
                !TryVerifyCommittedContainerUnderLease(storeRoot, anchorReference, files))
                return false;

            // Container close is callback-capable. Reopen the anchor after that
            // close, then verify the container again because anchor durability
            // callbacks may change the committed payload. Close that second
            // container handle before the final exact anchor closure below.
            if (!CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                    path, bytes, MaximumAnchorBytes) ||
                !TryVerifyCommittedContainerUnderLease(storeRoot, anchorReference, files) ||
                !TryReadAnchor(files, path, out byte[] reopenedBytes,
                    out Guid reopenedStoreId, out CampaignRevisionReference reopenedReference,
                    out byte[] reopenedDigest) || reopenedStoreId != storeId ||
                !reopenedReference.Equals(anchorReference) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(bytes, reopenedBytes) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(digest, reopenedDigest))
                return false;

            anchor = new ReopenedAnchor(storeId, anchorReference, reopenedDigest,
                enrollmentSeedId, enrollmentSeedDigest);
            return true;
        }

        /// <summary>
        /// Reopens the local anchor captured by the same concrete, durably
        /// admitted selection lease. This currentness path is read-only: it
        /// verifies the exact anchor bytes, genesis/fork container, existing
        /// revision index and witness, then repeats the container and anchor
        /// checks around callback-capable disposal without reaffirming files.
        /// </summary>
        internal static bool TryReopenReadOnlyForInitializedIntervalUnderLease(
            ActiveCampaignSelectionMutationLease selectionLease,
            out ReopenedAnchor anchor)
        {
            anchor = null;
            if (selectionLease == null ||
                selectionLease.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                selectionLease.SelectionAnchor == null ||
                !selectionLease.TryGetCapturedSelectionRecordBytes(out byte[] selectionBytes) ||
                !ActiveCampaignSelectionCodec.TryDecode(selectionBytes,
                    out ActiveCampaignSelectionRecord selection) ||
                selection.CampaignId != selectionLease.CampaignId ||
                selection.StoreId != selectionLease.StoreId ||
                selection.Generation != selectionLease.SelectionGeneration ||
                selection.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                !selection.AnchorReference.Equals(selectionLease.SelectionAnchor) ||
                !IsPermittedAnchorReference(selectionLease.SelectionAnchor) ||
                !selectionLease.IsLeaseCustodyCurrent()) return false;

            Guid storeId = selectionLease.StoreId;
            string storeRoot = selectionLease.StoreRoot;
            CampaignRevisionReference reference = selectionLease.SelectionAnchor;
            ICheckpointPublicationFiles files = selectionLease.Files;
            string path = AnchorPath(storeRoot, reference);
            if (!TryReadAnchor(files, path, out byte[] originalBytes,
                    out Guid originalStoreId, out CampaignRevisionReference originalReference,
                    out byte[] originalDigest, out Guid originalSeedId,
                    out byte[] originalSeedDigest) || originalStoreId != storeId ||
                originalSeedId == Guid.Empty || selection.InitializationLifecycleId != originalSeedId ||
                !CheckpointLocalCommitAnchorCodec.TryEncode(storeId, reference,
                    originalSeedId, originalSeedDigest,
                    out byte[] expectedBytes, out byte[] expectedDigest) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedDigest,
                    selection.GetEvidenceDigest()) ||
                !reference.Equals(originalReference) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedBytes, originalBytes) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedDigest, originalDigest) ||
                !TryVerifyCommittedContainerForInitializedInterval(storeRoot,
                    reference, files) ||
                !TryReadAnchor(files, path, out byte[] afterFirstContainerBytes,
                    out Guid afterFirstStoreId, out CampaignRevisionReference afterFirstReference,
                    out byte[] afterFirstDigest) || afterFirstStoreId != storeId ||
                !reference.Equals(afterFirstReference) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedBytes,
                    afterFirstContainerBytes) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedDigest,
                    afterFirstDigest) ||
                !TryVerifyCommittedContainerForInitializedInterval(storeRoot,
                    reference, files) ||
                !TryReadAnchor(files, path, out byte[] finalBytes,
                    out Guid finalStoreId, out CampaignRevisionReference finalReference,
                    out byte[] finalDigest) || finalStoreId != storeId ||
                !reference.Equals(finalReference) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedBytes, finalBytes) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(expectedDigest, finalDigest) ||
                !selectionLease.IsLeaseCustodyCurrent()) return false;

            anchor = new ReopenedAnchor(storeId, reference, expectedDigest,
                originalSeedId, originalSeedDigest);
            return true;
        }

        internal static string AnchorPath(string storeRoot,
            CampaignRevisionReference reference)
        {
            if (string.IsNullOrEmpty(storeRoot) || reference == null) return null;
            return CheckpointPublicationStore.CommittedPath(storeRoot, reference) + ".local-anchor";
        }

        private static bool IsManagedStore(Guid storeId, string storeRoot)
            => storeId != Guid.Empty &&
                CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out _, out Guid actualStoreId) && actualStoreId == storeId;

        private static bool TryVerifyCommittedContainerUnderLease(string storeRoot,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files)
        {
            if (!TryOpenCommittedContainerUnderLease(storeRoot, reference, files,
                    out CheckpointStagedCandidate candidate)) return false;
            bool valid = false;
            try
            {
                valid = candidate.Reference.Equals(reference) &&
                    IsPermittedAnchorReference(candidate.Reference, candidate.Manifest);
            }
            catch (Exception) { valid = false; }
            try
            {
                candidate.Dispose();
            }
            catch (Exception) { valid = false; }
            return valid;
        }

        private static bool TryVerifyCommittedContainerForInitializedInterval(
            string storeRoot, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files)
        {
            if (reference == null || files == null || !IsPermittedAnchorReference(reference) ||
                !TryOpenCommittedContainerUnderLease(storeRoot, reference, files,
                    out CheckpointStagedCandidate candidate)) return false;
            bool valid = false;
            try
            {
                valid = candidate != null && candidate.Reference.Equals(reference) &&
                    IsPermittedAnchorReference(candidate.Reference, candidate.Manifest) &&
                    CheckpointRevisionIndexStore.TryOpenExactVerifiedUnderLease(
                        storeRoot, candidate, files, out _) &&
                    CheckpointTransitionWitnessStore.TryOpenExactUnderLease(
                        storeRoot, candidate.Manifest, reference, files, out _);
            }
            catch (Exception) { valid = false; }
            try { candidate?.Dispose(); }
            catch (Exception) { valid = false; }
            return valid;
        }

        private static bool TryOpenCommittedContainerUnderLease(string storeRoot,
            CampaignRevisionReference reference, ICheckpointPublicationFiles files,
            out CheckpointStagedCandidate candidate)
        {
            candidate = null;
            if (string.IsNullOrEmpty(storeRoot) || reference == null || files == null) return false;
            string path = CheckpointPublicationStore.CommittedPath(storeRoot, reference);
            if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
            return CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                new PublicationStagingFiles(files), reference, out candidate, out _) &&
                candidate != null;
        }

        private static bool IsPermittedAnchorReference(CampaignRevisionReference reference,
            CheckpointManifest manifest = null)
        {
            if (reference == null || reference.Revision != 1) return false;
            if (manifest == null) return true;
            CampaignLineage lineage = manifest.Lineage;
            if (lineage == null || lineage.CampaignId != reference.CampaignId) return false;
            if (lineage.Kind == CampaignLineageKind.NewCampaign)
                return lineage.Parent == null;
            return lineage.Kind == CampaignLineageKind.Fork && lineage.Parent != null &&
                lineage.Parent.CampaignId != reference.CampaignId;
        }

        private static bool MatchesGenesisOrForkJournal(CheckpointPublicationJournal journal,
            CheckpointManifest manifest)
        {
            if (journal == null || manifest == null || !IsPermittedAnchorReference(
                    journal.Candidate, manifest)) return false;
            if (journal.IsFork)
                return journal.ExpectedParent != null &&
                    manifest.Lineage.Kind == CampaignLineageKind.Fork &&
                    journal.ExpectedParent.Equals(manifest.Lineage.Parent);
            return journal.ExpectedParent == null &&
                manifest.Lineage.Kind == CampaignLineageKind.NewCampaign;
        }

        private static bool TryReadPublicationJournal(ICheckpointPublicationFiles files,
            string path, CampaignRevisionReference expected,
            out byte[] bytes, out CheckpointPublicationJournal journal)
        {
            bytes = null;
            journal = null;
            if (files.DirectoryExists(path) || !files.FileExists(path) ||
                !TryReadBounded(files, path, CheckpointPublicationJournal.MaxEncodedSize,
                    out bytes) || !CheckpointPublicationJournal.TryDecode(bytes, out journal, out _) ||
                journal == null || journal.Candidate == null || !journal.Candidate.Equals(expected) ||
                !CheckpointPublicationJournal.TryEncode(journal, out byte[] canonical, out _) ||
                !CheckpointLocalCommitAnchorCodec.BytesEqual(bytes, canonical))
            {
                bytes = null;
                journal = null;
                return false;
            }
            return true;
        }

        private static bool TryReadAnchor(ICheckpointPublicationFiles files, string path,
            out byte[] bytes, out Guid storeId,
            out CampaignRevisionReference reference, out byte[] digest)
            => TryReadAnchor(files, path, out bytes, out storeId, out reference,
                out digest, out _, out _);

        private static bool TryReadAnchor(ICheckpointPublicationFiles files, string path,
            out byte[] bytes, out Guid storeId,
            out CampaignRevisionReference reference, out byte[] digest,
            out Guid enrollmentSeedId, out byte[] enrollmentSeedDigest)
        {
            bytes = null;
            storeId = Guid.Empty;
            reference = null;
            digest = null;
            enrollmentSeedId = Guid.Empty;
            enrollmentSeedDigest = null;
            return TryReadBounded(files, path, MaximumAnchorBytes, out bytes) &&
                CheckpointLocalCommitAnchorCodec.TryDecode(bytes, out storeId,
                    out reference, out digest, out enrollmentSeedId,
                    out enrollmentSeedDigest);
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files == null || string.IsNullOrEmpty(path) || maximum <= 0 ||
                    files.DirectoryExists(path) || !files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var data = new byte[maximum];
                    int offset = 0;
                    while (offset < data.Length)
                    {
                        int read = stream.Read(data, offset, data.Length - offset);
                        if (read <= 0 || read > data.Length - offset) break;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    if (offset != data.Length) Array.Resize(ref data, offset);
                    bytes = data;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool WriteNew(ICheckpointPublicationFiles files,
            string path, byte[] bytes)
        {
            if (files.FileExists(path) || files.DirectoryExists(path)) return false;
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadBounded(files, temporary, bytes.Length, out byte[] staged) ||
                    !CheckpointLocalCommitAnchorCodec.BytesEqual(bytes, staged) ||
                    files.FileExists(path) || files.DirectoryExists(path)) return false;
                files.Move(temporary, path);
                return TryReadBounded(files, path, bytes.Length, out byte[] installed) &&
                    CheckpointLocalCommitAnchorCodec.BytesEqual(bytes, installed);
            }
            catch (Exception) { return false; }
        }

        private sealed class PublicationStagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal PublicationStagingFiles(ICheckpointPublicationFiles ownedFiles)
                => files = ownedFiles;
            public Stream CreateNew(string path) => files.CreateNew(path);
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream) => files.FlushToDisk(stream);
            public void MoveNoReplace(string source, string destination)
                => files.Move(source, destination);
        }
    }
}
