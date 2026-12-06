using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointCampaignIdentitySupportFailure
    {
        None,
        InvalidReference,
        InvalidIds,
        Malformed,
        NonCanonical,
        NotCurrent,
        IncompleteIdentity,
        Ambiguous,
        StorageFailure
    }

    /// <summary>
    /// Canonical content for the campaign IDs known at one exact checkpoint.
    /// Decoding this frame proves only its bounded contents; it is not evidence
    /// that the source ever asserted completeness.
    /// </summary>
    internal static class CheckpointCampaignIdentitySupportCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'I', (byte)'S' };
        private const byte Version = 1;
        private const int ChecksumBytes = 32;
        internal const int MaximumCampaignIds = 256;
        internal const int MaximumEncodedBytes = 4 + 1 + CampaignLineageCodec.ReferenceSize +
            2 + MaximumCampaignIds * 16 + ChecksumBytes;

        internal static bool TryEncode(CampaignRevisionReference reference,
            Guid[] campaignIds, out byte[] bytes)
        {
            bytes = null;
            if (reference == null || campaignIds == null || campaignIds.Length < 1 ||
                campaignIds.Length > MaximumCampaignIds ||
                !CampaignLineageCodec.TryEncodeReference(reference,
                    out byte[] encodedReference, out _)) return false;

            try
            {
                Guid[] frozenIds = (Guid[])campaignIds.Clone();
                Array.Sort(frozenIds, CompareGuidOrdinal);
                bool containsTarget = false;
                for (int index = 0; index < frozenIds.Length; index++)
                {
                    if (frozenIds[index] == Guid.Empty || index > 0 &&
                        CompareGuidOrdinal(frozenIds[index - 1], frozenIds[index]) >= 0)
                        return false;
                    if (frozenIds[index] == reference.CampaignId) containsTarget = true;
                }
                if (!containsTarget) return false;

                int bodyLength = 4 + 1 + encodedReference.Length + 2 + frozenIds.Length * 16;
                var frame = new byte[bodyLength + ChecksumBytes];
                Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
                frame[4] = Version;
                int offset = 5;
                Buffer.BlockCopy(encodedReference, 0, frame, offset, encodedReference.Length);
                offset += encodedReference.Length;
                WriteUInt16(frame, ref offset, (ushort)frozenIds.Length);
                for (int index = 0; index < frozenIds.Length; index++)
                    WriteCanonicalGuid(frame, ref offset, frozenIds[index]);
                if (offset != bodyLength) return false;
                Hash(frame, 0, bodyLength, out byte[] digest);
                Buffer.BlockCopy(digest, 0, frame, bodyLength, digest.Length);
                bytes = frame;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        internal static bool TryDecode(byte[] bytes,
            out CampaignRevisionReference reference, out Guid[] campaignIds,
            out CheckpointCampaignIdentitySupportFailure failure)
        {
            reference = null;
            campaignIds = null;
            failure = CheckpointCampaignIdentitySupportFailure.Malformed;
            if (bytes == null || bytes.Length < 4 + 1 + CampaignLineageCodec.ReferenceSize +
                    2 + 16 + ChecksumBytes || bytes.Length > MaximumEncodedBytes) return false;

            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CheckpointCampaignIdentitySupportFailure.Malformed;
                return false;
            }
            try
            {
                for (int index = 0; index < Magic.Length; index++)
                    if (frozen[index] != Magic[index]) return false;
                if (frozen[4] != Version) return false;

                int checksumOffset = frozen.Length - ChecksumBytes;
                Hash(frozen, 0, checksumOffset, out byte[] checksum);
                if (!EqualAt(frozen, checksumOffset, checksum)) return false;

                int offset = 5;
                var encodedReference = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, encodedReference, 0,
                    encodedReference.Length);
                offset += encodedReference.Length;
                if (!CampaignLineageCodec.TryDecodeReference(encodedReference,
                        out CampaignRevisionReference decodedReference, out _)) return false;
                ushort count = ReadUInt16(frozen, ref offset);
                if (count < 1 || count > MaximumCampaignIds ||
                    (long)offset + (long)count * 16 != checksumOffset) return false;

                var ids = new Guid[count];
                for (int index = 0; index < ids.Length; index++)
                {
                    ids[index] = ReadCanonicalGuid(frozen, ref offset);
                    if (ids[index] == Guid.Empty || index > 0 &&
                        CompareGuidOrdinal(ids[index - 1], ids[index]) >= 0) return false;
                }
                if (offset != checksumOffset ||
                    Array.BinarySearch(ids, decodedReference.CampaignId,
                        ComparerGuidOrdinal.Instance) < 0) return false;
                if (!TryEncode(decodedReference, ids, out byte[] canonical) ||
                    !Equal(frozen, canonical))
                {
                    failure = CheckpointCampaignIdentitySupportFailure.NonCanonical;
                    return false;
                }
                reference = decodedReference;
                campaignIds = ids;
                failure = CheckpointCampaignIdentitySupportFailure.None;
                return true;
            }
            catch (Exception)
            {
                reference = null;
                campaignIds = null;
                failure = CheckpointCampaignIdentitySupportFailure.Malformed;
                return false;
            }
        }

        internal static bool BytesEqual(byte[] left, byte[] right) => Equal(left, right);

        internal static byte[] HashBytes(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private static void WriteCanonicalGuid(byte[] bytes, ref int offset, Guid value)
        {
            string hex = value.ToString("N");
            for (int index = 0; index < 32; index += 2)
                bytes[offset++] = (byte)((HexValue(hex[index]) << 4) | HexValue(hex[index + 1]));
        }

        private static Guid ReadCanonicalGuid(byte[] bytes, ref int offset)
        {
            var hex = new StringBuilder(32);
            for (int index = 0; index < 16; index++)
            {
                int value = bytes[offset++];
                hex.Append(ToHex(value >> 4));
                hex.Append(ToHex(value & 0x0f));
            }
            string canonical = hex.ToString();
            if (!Guid.TryParseExact(canonical, "N", out Guid parsed) ||
                !string.Equals(parsed.ToString("N"), canonical, StringComparison.Ordinal))
                throw new InvalidDataException();
            return parsed;
        }

        private static char ToHex(int value) => (char)(value < 10 ? '0' + value : 'a' + value - 10);

        private static int HexValue(char value)
        {
            if (value >= '0' && value <= '9') return value - '0';
            if (value >= 'a' && value <= 'f') return value - 'a' + 10;
            throw new InvalidDataException();
        }

        private static int CompareGuidOrdinal(Guid left, Guid right)
            => string.CompareOrdinal(left.ToString("N"), right.ToString("N"));

        private sealed class ComparerGuidOrdinal : System.Collections.Generic.IComparer<Guid>
        {
            internal static readonly ComparerGuidOrdinal Instance = new ComparerGuidOrdinal();
            public int Compare(Guid left, Guid right) => CompareGuidOrdinal(left, right);
        }

        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] bytes, ref int offset)
        {
            int low = bytes[offset++];
            return (ushort)(low | bytes[offset++] << 8);
        }

        private static void Hash(byte[] bytes, int offset, int count, out byte[] digest)
        {
            using (SHA256 sha = SHA256.Create()) digest = sha.ComputeHash(bytes, offset, count);
        }

        private static bool EqualAt(byte[] source, int offset, byte[] expected)
        {
            if (source == null || expected == null || offset < 0 ||
                source.Length - offset != expected.Length) return false;
            int different = 0;
            for (int index = 0; index < expected.Length; index++)
                different |= source[offset + index] ^ expected[index];
            return different == 0;
        }

        private static bool Equal(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int index = 0; index < left.Length; index++) different |= left[index] ^ right[index];
            return different == 0;
        }
    }

    /// <summary>
    /// Opaque evidence that a bounded identity frame was exported from the exact
    /// committed current head of a local canonical store. Decoding the same bytes
    /// does not construct this type.
    /// </summary>
    internal static class CheckpointCampaignIdentitySupportStore
    {
        internal sealed class ExportedSupport
        {
            private readonly byte[] encoded;
            private readonly byte[] digest;

            private ExportedSupport(CampaignRevisionReference reference, byte[] ownedEncoded)
            {
                Reference = reference;
                encoded = (byte[])ownedEncoded.Clone();
                digest = CheckpointCampaignIdentitySupportCodec.HashBytes(encoded);
            }

            internal CampaignRevisionReference Reference { get; }
            internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();
            internal byte[] GetDigest() => (byte[])digest.Clone();

            internal static bool TryCreateFromCurrentStore(string root,
                CampaignRevisionReference exactCurrentReference,
                ICheckpointPublicationFiles files, out ExportedSupport support,
                out CheckpointCampaignIdentitySupportFailure failure)
            {
                support = null;
                failure = CheckpointCampaignIdentitySupportFailure.InvalidReference;
                if (string.IsNullOrEmpty(root) || exactCurrentReference == null || files == null)
                    return false;
                if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                        out string rootPath)) return false;

                bool managedStore = CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    rootPath, out string catalogRoot, out Guid storeId);
                if (!managedStore && IsUnderManagedStores(rootPath))
                {
                    failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                    return false;
                }
                CheckpointPublicationLease catalogLease = null;
                if (managedStore && !CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out catalogLease, out _))
                {
                    failure = CheckpointCampaignIdentitySupportFailure.StorageFailure;
                    return false;
                }
                using (catalogLease)
                {
                    if (managedStore &&
                        !ActiveCampaignSelectionStore.TryReestablishRetiredDispositionUnderLease(
                            catalogRoot, exactCurrentReference.CampaignId, files))
                    {
                        failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                        return false;
                    }
                    if (!CheckpointPublicationLease.TryAcquire(rootPath,
                            out CheckpointPublicationLease storeLease, out _))
                    {
                        failure = CheckpointCampaignIdentitySupportFailure.StorageFailure;
                        return false;
                    }
                    using (storeLease)
                    {
                        if (!TryExportUnderLease(rootPath, managedStore, storeId,
                                exactCurrentReference, files, out byte[] encoded, out failure))
                            return false;
                        support = new ExportedSupport(exactCurrentReference, encoded);
                        failure = CheckpointCampaignIdentitySupportFailure.None;
                        return true;
                    }
                }
            }

            internal static bool TryCreateUnderHeldSelectionLease(
                ActiveCampaignSelectionMutationLease lease,
                CampaignRevisionReference exactCurrentReference,
                out ExportedSupport support,
                out CheckpointCampaignIdentitySupportFailure failure)
            {
                support = null;
                failure = CheckpointCampaignIdentitySupportFailure.InvalidReference;
                if (lease == null || exactCurrentReference == null ||
                    lease.CampaignId != exactCurrentReference.CampaignId ||
                    lease.CurrentHead == null ||
                    !lease.CurrentHead.Equals(exactCurrentReference)) return false;

                ICheckpointPublicationFiles files = lease.Files;
                if (files == null || !lease.IsLeaseCustodyCurrent() ||
                    !lease.IsCurrent() || !lease.IsLeaseCustodyCurrent())
                {
                    failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                    return false;
                }

                if (!TryExportUnderLease(lease.StoreRoot, true,
                        lease.StoreId, exactCurrentReference, files,
                        out byte[] encoded, out failure)) return false;

                // Export performs storage reads while the concrete catalog and
                // store leases remain held. Reclose the exact selected tuple.
                if (!lease.IsCurrent() || !lease.IsLeaseCustodyCurrent())
                {
                    failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                    return false;
                }

                support = new ExportedSupport(exactCurrentReference, encoded);
                failure = CheckpointCampaignIdentitySupportFailure.None;
                return true;
            }
        }

        // Only this validated exporter creates an ExportedSupport capability.
        internal static bool TryExportCurrent(string root,
            CampaignRevisionReference exactCurrentReference,
            ICheckpointPublicationFiles files,
            out ExportedSupport support,
            out CheckpointCampaignIdentitySupportFailure failure)
            => ExportedSupport.TryCreateFromCurrentStore(root, exactCurrentReference,
                files, out support, out failure);

        internal static bool TryExportUnderHeldSelectionLease(
            ActiveCampaignSelectionMutationLease lease,
            CampaignRevisionReference exactCurrentReference,
            out ExportedSupport support,
            out CheckpointCampaignIdentitySupportFailure failure)
            => ExportedSupport.TryCreateUnderHeldSelectionLease(lease,
                exactCurrentReference, out support, out failure);

        private static bool TryExportUnderLease(string rootPath, bool managedStore,
            Guid storeId, CampaignRevisionReference exactCurrentReference,
            ICheckpointPublicationFiles files, out byte[] supportBytes,
            out CheckpointCampaignIdentitySupportFailure failure)
        {
            supportBytes = null;
            failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
            Guid campaignId = exactCurrentReference.CampaignId;
            string replicaRetired = CheckpointReplicaInstallStore.RetiredJournalPath(rootPath);
            string publicationJournal = CheckpointPublicationStore.JournalPath(rootPath, campaignId);
            if (CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                !managedStore && (files.FileExists(replicaRetired) ||
                    files.DirectoryExists(replicaRetired)) ||
                managedStore && !CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                    storeId, rootPath, files) ||
                ActiveCampaignSelectionStore.HasActiveSelectionJournalForStoreRoot(
                    rootPath, campaignId, files) || files.FileExists(publicationJournal) ||
                files.DirectoryExists(publicationJournal)) return false;

            string headPath = CheckpointPublicationStore.HeadPath(rootPath, campaignId);
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(headPath,
                files, out bool headPresent);
            if (!headPresent || head == null || !head.Equals(exactCurrentReference))
            {
                failure = CheckpointCampaignIdentitySupportFailure.NotCurrent;
                return false;
            }
            if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(rootPath,
                    exactCurrentReference, files,
                    out CheckpointCommittedSnapshot snapshot, out _) || snapshot == null)
            {
                failure = CheckpointCampaignIdentitySupportFailure.NotCurrent;
                return false;
            }

            Guid[] knownIds;
            byte[] encodedSupport;
            CheckpointManifest verifiedManifest;
            using (snapshot)
            {
                verifiedManifest = snapshot.Manifest;
                if (!CheckpointPublicationReservationStore.TryReadCompleteIdentityForExportUnderLease(
                        rootPath, exactCurrentReference, verifiedManifest, files,
                        out knownIds, out failure)) return false;
                if (!CheckpointCampaignIdentitySupportCodec.TryEncode(exactCurrentReference,
                        knownIds, out encodedSupport))
                {
                    failure = CheckpointCampaignIdentitySupportFailure.IncompleteIdentity;
                    return false;
                }
            }

            CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(headPath,
                files, out bool finalPresent);
            if (!finalPresent || finalHead == null || !finalHead.Equals(exactCurrentReference) ||
                files.FileExists(publicationJournal) || files.DirectoryExists(publicationJournal) ||
                CheckpointReplicaInstallStore.HasActiveInstallJournal(rootPath, files) ||
                managedStore && !CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                    storeId, rootPath, files) ||
                !CheckpointPublicationReservationStore.TryReadCompleteIdentityForExportUnderLease(
                    rootPath, exactCurrentReference, verifiedManifest, files,
                    out Guid[] finalKnownIds, out failure) ||
                !SameIds(knownIds, finalKnownIds))
            {
                if (failure == CheckpointCampaignIdentitySupportFailure.None)
                    failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                return false;
            }
            supportBytes = (byte[])encodedSupport.Clone();
            failure = CheckpointCampaignIdentitySupportFailure.None;
            return true;
        }

        private static bool SameIds(Guid[] left, Guid[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool IsUnderManagedStores(string path)
        {
            try
            {
                var directory = new DirectoryInfo(Path.GetFullPath(path));
                return directory.Parent != null && string.Equals(directory.Parent.Name,
                    CheckpointReplicaInstallStore.ManagedDirectoryName,
                    StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }
}
