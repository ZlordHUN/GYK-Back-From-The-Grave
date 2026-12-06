using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal interface ICheckpointHistoryStoreFileOperations
    {
        void FlushFile(Stream stream);
        void MoveNoReplace(string source, string destination);
        void Replace(string source, string destination);
    }

    internal interface ICheckpointHistoryStoreFileOperationsProvider
    {
        ICheckpointHistoryStoreFileOperations HistoryStoreFileOperations { get; }
    }

    public enum CheckpointHistoryStoreFailure
    {
        None,
        InvalidRoot,
        InvalidKey,
        TooManyNodes,
        InvalidNode,
        ConflictingNode,
        PathRejected,
        StorageFailure,
        InvalidSegmentStart,
        ConflictingSegmentStart
    }

    /// <summary>
    /// Durable, append-only custody for Merkle subtree hashes. Interval locators
    /// are keyed by campaign, history segment, start leaf index, and height; node
    /// bodies are stored by height and hash. Call write methods only while holding
    /// the existing CheckpointPublicationLease for this root. Reads authenticate
    /// locator bytes against their content-addressed node file but do not make the
    /// node authoritative until a history proof folds to a committed manifest.
    /// </summary>
    public sealed class CheckpointHistoryStore : ICheckpointHistoryNodeStore
    {
        public const int MaximumRecordsPerWrite =
            CheckpointHistoryConsistencyProof.MaximumSuffixNodeCount *
            (CheckpointHistoryNode.MaximumHeight + 1);
        public const string ManagedDirectoryName = ".checkpoint-history";
        private const byte StoreVersion = 1;
        private const int StoredNodeBytes = 38;
        private const int StoredSegmentStartBytes = 4 + 1 + CampaignLineageCodec.ReferenceSize;
        private static readonly byte[] NodeMagic = { (byte)'G', (byte)'K', (byte)'C', (byte)'N' };
        private static readonly byte[] LocatorMagic = { (byte)'G', (byte)'K', (byte)'C', (byte)'I' };
        private static readonly byte[] SegmentStartMagic = { (byte)'G', (byte)'K', (byte)'C', (byte)'S' };

        private readonly string rootPath;
        private readonly ICheckpointHistoryStoreFileOperations fileOperations;

        private CheckpointHistoryStore(string ownedRootPath,
            ICheckpointHistoryStoreFileOperations fileOperations)
        {
            rootPath = ownedRootPath;
            this.fileOperations = fileOperations;
        }

        public static bool TryOpen(string rootPath, out CheckpointHistoryStore store,
            out CheckpointHistoryStoreFailure failure)
            => TryOpenCore(rootPath, DefaultFileOperations.Instance, out store, out failure);

        internal static bool TryOpenForTesting(string rootPath,
            ICheckpointHistoryStoreFileOperations fileOperations,
            out CheckpointHistoryStore store, out CheckpointHistoryStoreFailure failure)
            => TryOpenCore(rootPath, fileOperations, out store, out failure);

        private static bool TryOpenCore(string rootPath,
            ICheckpointHistoryStoreFileOperations fileOperations,
            out CheckpointHistoryStore store, out CheckpointHistoryStoreFailure failure)
        {
            store = null;
            failure = CheckpointHistoryStoreFailure.InvalidRoot;
            try
            {
                if (fileOperations == null || string.IsNullOrWhiteSpace(rootPath)) return false;
                if (!Path.IsPathRooted(rootPath)) return false;
                string normalized = Path.GetFullPath(rootPath);
                if (!IsSafeDirectoryPath(normalized))
                {
                    failure = CheckpointHistoryStoreFailure.PathRejected;
                    return false;
                }
                store = new CheckpointHistoryStore(normalized, fileOperations);
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.InvalidRoot;
                return false;
            }
        }

        /// <summary>Persists generated append or catch-up nodes under the root lease.</summary>
        public bool TryPersistAppendedNodesUnderLease(Guid campaignId,
            ulong historyStartRevision, IList<CheckpointHistoryNodeRecord> records,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.InvalidKey;
            if (campaignId == Guid.Empty || historyStartRevision == 0 || records == null) return false;
            try
            {
                int count = records.Count;
                if (count > MaximumRecordsPerWrite)
                {
                    failure = CheckpointHistoryStoreFailure.TooManyNodes;
                    return false;
                }
                var frozen = new CheckpointHistoryNodeRecord[count];
                for (int i = 0; i < count; i++)
                {
                    frozen[i] = records[i];
                    if (!IsValidRecord(frozen[i]))
                    {
                        failure = CheckpointHistoryStoreFailure.InvalidNode;
                        return false;
                    }
                }
                if (records.Count != count)
                {
                    failure = CheckpointHistoryStoreFailure.InvalidNode;
                    return false;
                }

                var seen = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                for (int i = 0; i < frozen.Length; i++)
                {
                    CheckpointHistoryNodeRecord record = frozen[i];
                    string location = LocationKey(record.StartLeafIndex, record.Node.Height);
                    byte[] hash = record.Node.GetHash();
                    if (seen.TryGetValue(location, out byte[] prior) && !BytesEqual(prior, hash))
                    {
                        failure = CheckpointHistoryStoreFailure.ConflictingNode;
                        return false;
                    }
                    seen[location] = hash;
                }

                if (!TryGetSegmentDirectory(campaignId, historyStartRevision, true,
                        out string segmentDirectory, out failure)) return false;
                for (int i = 0; i < frozen.Length; i++)
                {
                    CheckpointHistoryNodeRecord record = frozen[i];
                    byte[] nodeBytes = Encode(NodeMagic, record.Node);
                    string nodePath = NodePath(segmentDirectory, record.Node);
                    if (!TryPersistImmutableFile(nodePath, nodeBytes, out failure)) return false;

                    byte[] locatorBytes = Encode(LocatorMagic, record.Node);
                    string locatorPath = LocatorPath(segmentDirectory,
                        record.StartLeafIndex, record.Node.Height);
                    if (!TryPersistImmutableFile(locatorPath, locatorBytes, out failure)) return false;
                }
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Seeds opaque committed peaks from an accepted v2 manifest. Their
        /// children need not be present; membership proofs can use a peak as an
        /// authenticated sibling after the manifest itself has been accepted.
        /// </summary>
        public bool TryPersistFrontierPeaksUnderLease(CheckpointManifest manifest,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.InvalidNode;
            if (manifest == null || !manifest.HasHistory || manifest.HistoryFrontier == null ||
                manifest.Lineage == null) return false;
            var records = new CheckpointHistoryNodeRecord[manifest.HistoryFrontier.PeakCount];
            for (int i = 0; i < records.Length; i++)
                records[i] = new CheckpointHistoryNodeRecord(
                    manifest.HistoryFrontier.GetPeakStartLeafIndex(i),
                    manifest.HistoryFrontier.GetPeak(i));
            return TryPersistAppendedNodesUnderLease(manifest.Lineage.CampaignId,
                manifest.HistoryStartRevision, records, out failure);
        }

        /// <summary>
        /// Persists the exact manifest reference that begins a v2 history segment.
        /// This immutable locator is useful only when later consumers also verify
        /// the referenced container and prove the start reference against a current
        /// manifest frontier. Call under the existing publication lease.
        /// </summary>
        public bool TryPersistSegmentStartReferenceUnderLease(Guid campaignId,
            ulong historyStartRevision, CampaignRevisionReference reference,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.InvalidSegmentStart;
            if (campaignId == Guid.Empty || historyStartRevision == 0 || reference == null ||
                reference.CampaignId != campaignId || reference.Revision != historyStartRevision ||
                !CampaignLineageCodec.TryEncodeReference(reference, out byte[] encodedReference, out _))
                return false;
            try
            {
                if (!TryGetSegmentDirectory(campaignId, historyStartRevision, true,
                        out string segmentDirectory, out failure)) return false;
                var bytes = new byte[StoredSegmentStartBytes];
                Buffer.BlockCopy(SegmentStartMagic, 0, bytes, 0, SegmentStartMagic.Length);
                bytes[4] = StoreVersion;
                Buffer.BlockCopy(encodedReference, 0, bytes, SegmentStartMagic.Length + 1,
                    encodedReference.Length);
                if (!TryPersistImmutableFile(SegmentStartReferencePath(segmentDirectory), bytes,
                        out failure))
                {
                    if (failure == CheckpointHistoryStoreFailure.ConflictingNode)
                        failure = CheckpointHistoryStoreFailure.ConflictingSegmentStart;
                    return false;
                }
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Reads one exact segment-start reference. The returned bytes are only a
        /// locator; callers must reopen the named manifest and verify its membership
        /// in the accepted current frontier before treating it as ancestry evidence.
        /// </summary>
        public bool TryReadSegmentStartReference(Guid campaignId,
            ulong historyStartRevision, out CampaignRevisionReference reference)
        {
            reference = null;
            if (campaignId == Guid.Empty || historyStartRevision == 0) return false;
            try
            {
                if (!TryGetSegmentDirectory(campaignId, historyStartRevision, false,
                        out string segmentDirectory, out _) ||
                    !TryReadExact(SegmentStartReferencePath(segmentDirectory),
                        StoredSegmentStartBytes, out byte[] bytes)) return false;
                for (int i = 0; i < SegmentStartMagic.Length; i++)
                    if (bytes[i] != SegmentStartMagic[i]) return false;
                if (bytes[4] != StoreVersion) return false;
                var encodedReference = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(bytes, SegmentStartMagic.Length + 1, encodedReference, 0,
                    encodedReference.Length);
                if (!CampaignLineageCodec.TryDecodeReference(encodedReference,
                        out CampaignRevisionReference decoded, out _) ||
                    decoded.CampaignId != campaignId || decoded.Revision != historyStartRevision)
                    return false;
                reference = decoded;
                return true;
            }
            catch (Exception)
            {
                reference = null;
                return false;
            }
        }

        /// <summary>
        /// Resolves at most one interval locator and its content-addressed body.
        /// The result becomes trusted only after the caller verifies a bounded
        /// membership or consistency proof against an accepted manifest.
        /// </summary>
        public bool TryReadNode(Guid campaignId, ulong historyStartRevision,
            ulong subtreeStartLeafIndex, byte height, out byte[] hash)
        {
            hash = null;
            if (campaignId == Guid.Empty || historyStartRevision == 0 ||
                height > CheckpointHistoryNode.MaximumHeight) return false;
            ulong block = 1UL << height;
            if (subtreeStartLeafIndex % block != 0 ||
                subtreeStartLeafIndex > ulong.MaxValue - block) return false;
            try
            {
                if (!TryGetSegmentDirectory(campaignId, historyStartRevision, false,
                        out string segmentDirectory, out _)) return false;
                string locatorPath = LocatorPath(segmentDirectory, subtreeStartLeafIndex, height);
                if (!TryReadExact(locatorPath, StoredNodeBytes, out byte[] locator) ||
                    !TryDecode(locator, LocatorMagic, height, out byte[] locatedHash)) return false;
                if (!CheckpointHistoryNode.TryCreate(height, locatedHash,
                        out CheckpointHistoryNode node, out _)) return false;
                string nodePath = NodePath(segmentDirectory, node);
                if (!TryReadExact(nodePath, StoredNodeBytes, out byte[] content) ||
                    !TryDecode(content, NodeMagic, height, out byte[] contentHash) ||
                    !BytesEqual(locatedHash, contentHash)) return false;
                hash = locatedHash;
                return true;
            }
            catch (Exception)
            {
                hash = null;
                return false;
            }
        }

        private bool TryGetSegmentDirectory(Guid campaignId, ulong startRevision,
            bool create, out string segmentDirectory, out CheckpointHistoryStoreFailure failure)
        {
            segmentDirectory = null;
            failure = CheckpointHistoryStoreFailure.InvalidKey;
            if (campaignId == Guid.Empty || startRevision == 0) return false;
            try
            {
                // The store can outlive this path: a root or one of its ancestors
                // may have been replaced since TryOpen. Revalidate the complete
                // chain before resolving any managed child path.
                if (!IsSafeDirectoryPath(rootPath))
                {
                    failure = CheckpointHistoryStoreFailure.PathRejected;
                    return false;
                }
                string historyDirectory = Path.Combine(rootPath, ManagedDirectoryName);
                string campaignDirectory = Path.Combine(historyDirectory, campaignId.ToString("N"));
                string candidate = Path.Combine(campaignDirectory,
                    startRevision.ToString("D20", CultureInfo.InvariantCulture));
                if (create)
                {
                    if (!EnsureDirectory(historyDirectory) || !EnsureDirectory(campaignDirectory) ||
                        !EnsureDirectory(candidate))
                    {
                        failure = CheckpointHistoryStoreFailure.PathRejected;
                        return false;
                    }
                }
                else if (!IsSafeDirectory(historyDirectory) || !IsSafeDirectory(campaignDirectory) ||
                    !IsSafeDirectory(candidate))
                {
                    failure = CheckpointHistoryStoreFailure.PathRejected;
                    return false;
                }
                segmentDirectory = candidate;
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.StorageFailure;
                return false;
            }
        }

        private bool EnsureDirectory(string path)
        {
            if (Directory.Exists(path))
                return IsSafeDirectory(path) && CheckpointPublicationDurability.ValidateExistingDirectory(path);
            if (File.Exists(path)) return false;
            string parent = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(parent) || !IsSafeDirectory(parent)) return false;
            CheckpointPublicationDurability.CreateDirectory(path);
            return IsSafeDirectory(path) && CheckpointPublicationDurability.ValidateExistingDirectory(path);
        }

        private bool TryPersistImmutableFile(string canonicalPath, byte[] bytes,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.StorageFailure;
            if (Directory.Exists(canonicalPath))
            {
                failure = CheckpointHistoryStoreFailure.PathRejected;
                return false;
            }
            if (File.Exists(canonicalPath))
            {
                if (!IsSafeRegularFile(canonicalPath))
                {
                    failure = CheckpointHistoryStoreFailure.PathRejected;
                    return false;
                }
                if (!TryReadExact(canonicalPath, bytes.Length, out byte[] existing))
                {
                    failure = CheckpointHistoryStoreFailure.ConflictingNode;
                    return false;
                }
                if (!BytesEqual(existing, bytes))
                {
                    failure = CheckpointHistoryStoreFailure.ConflictingNode;
                    return false;
                }
                return TryReaffirmImmutableFile(canonicalPath, bytes, out failure);
            }

            string temporaryPath = canonicalPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    fileOperations.FlushFile(stream);
                }
                // A failure can mean the rename happened but its directory sync
                // did not. Readable bytes do not prove durable installation; keep
                // the evidence and fail so a later retry can durably reaffirm it.
                fileOperations.MoveNoReplace(temporaryPath, canonicalPath);
                if (!IsSafeRegularFile(canonicalPath) ||
                    !TryReadExact(canonicalPath, bytes.Length, out byte[] installed) ||
                    !BytesEqual(installed, bytes))
                {
                    failure = CheckpointHistoryStoreFailure.ConflictingNode;
                    return false;
                }
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.StorageFailure;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath) && IsSafeRegularFile(temporaryPath)) File.Delete(temporaryPath);
                }
                catch (Exception) { }
            }
        }

        private bool TryReaffirmImmutableFile(string canonicalPath, byte[] bytes,
            out CheckpointHistoryStoreFailure failure)
        {
            failure = CheckpointHistoryStoreFailure.StorageFailure;
            string temporaryPath = canonicalPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    fileOperations.FlushFile(stream);
                }
                if (!TryReadExact(temporaryPath, bytes.Length, out byte[] temporaryBytes) ||
                    !BytesEqual(temporaryBytes, bytes)) return false;

                // Recheck the old immutable value immediately before replacement.
                // This prevents a retry from replacing conflicting evidence.
                if (!IsSafeRegularFile(canonicalPath) ||
                    !TryReadExact(canonicalPath, bytes.Length, out byte[] current) ||
                    !BytesEqual(current, bytes))
                {
                    failure = CheckpointHistoryStoreFailure.ConflictingNode;
                    return false;
                }

                fileOperations.Replace(temporaryPath, canonicalPath);
                if (!IsSafeRegularFile(canonicalPath) ||
                    !TryReadExact(canonicalPath, bytes.Length, out byte[] reaffirmed) ||
                    !BytesEqual(reaffirmed, bytes))
                {
                    failure = CheckpointHistoryStoreFailure.ConflictingNode;
                    return false;
                }
                failure = CheckpointHistoryStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryStoreFailure.StorageFailure;
                return false;
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath) && IsSafeRegularFile(temporaryPath)) File.Delete(temporaryPath);
                }
                catch (Exception) { }
            }
        }

        private sealed class DefaultFileOperations : ICheckpointHistoryStoreFileOperations
        {
            internal static readonly DefaultFileOperations Instance = new DefaultFileOperations();

            private DefaultFileOperations() { }

            public void FlushFile(Stream stream) => CheckpointPublicationDurability.FlushFile(stream);
            public void MoveNoReplace(string source, string destination)
                => CheckpointPublicationDurability.MoveNoReplace(source, destination);
            public void Replace(string source, string destination)
                => CheckpointPublicationDurability.Replace(source, destination);
        }

        private static bool TryReadExact(string path, int expectedLength, out byte[] bytes)
        {
            bytes = null;
            if (!IsSafeRegularFile(path)) return false;
            try
            {
                // A FIFO can pass the portable file/attribute checks while its
                // reported length is zero. Check the bounded expected size before
                // opening so an untrusted pipe cannot block the caller (and the
                // publication root lease) waiting for a writer.
                if (new FileInfo(path).Length != expectedLength) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length != expectedLength) return false;
                    var candidate = new byte[expectedLength];
                    int offset = 0;
                    while (offset < candidate.Length)
                    {
                        int read = stream.Read(candidate, offset, candidate.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static byte[] Encode(byte[] magic, CheckpointHistoryNode node)
        {
            var bytes = new byte[StoredNodeBytes];
            Buffer.BlockCopy(magic, 0, bytes, 0, magic.Length);
            bytes[4] = StoreVersion;
            bytes[5] = node.Height;
            byte[] hash = node.GetHash();
            Buffer.BlockCopy(hash, 0, bytes, 6, hash.Length);
            return bytes;
        }

        private static bool TryDecode(byte[] bytes, byte[] magic, byte expectedHeight,
            out byte[] hash)
        {
            hash = null;
            if (bytes == null || bytes.Length != StoredNodeBytes || bytes[4] != StoreVersion ||
                bytes[5] != expectedHeight) return false;
            for (int i = 0; i < magic.Length; i++) if (bytes[i] != magic[i]) return false;
            hash = new byte[32];
            Buffer.BlockCopy(bytes, 6, hash, 0, hash.Length);
            return true;
        }

        private static bool IsValidRecord(CheckpointHistoryNodeRecord record)
        {
            if (record == null || record.Node == null ||
                record.Node.Height > CheckpointHistoryNode.MaximumHeight) return false;
            ulong block = 1UL << record.Node.Height;
            return record.StartLeafIndex % block == 0 &&
                record.StartLeafIndex <= ulong.MaxValue - block;
        }

        private static string NodePath(string segmentDirectory, CheckpointHistoryNode node)
            => Path.Combine(segmentDirectory, "n" + node.Height.ToString("D2", CultureInfo.InvariantCulture) +
                "-" + Hex(node.GetHash()) + ".node");

        private static string LocatorPath(string segmentDirectory, ulong startLeafIndex, byte height)
            => Path.Combine(segmentDirectory, "i" + startLeafIndex.ToString(CultureInfo.InvariantCulture) +
                "-" + height.ToString("D2", CultureInfo.InvariantCulture) + ".ref");

        private static string SegmentStartReferencePath(string segmentDirectory)
            => Path.Combine(segmentDirectory, "segment.start");

        private static string LocationKey(ulong startLeafIndex, byte height)
            => startLeafIndex.ToString(CultureInfo.InvariantCulture) + ":" + height;

        private static bool IsSafeDirectory(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & FileAttributes.ReparsePoint) == 0 &&
                    (attributes & FileAttributes.Device) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool IsSafeDirectoryPath(string fullPath)
        {
            try
            {
                string volumeRoot = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(volumeRoot) || !IsSafeDirectory(volumeRoot)) return false;
                string relative = fullPath.Substring(volumeRoot.Length);
                string[] segments = relative.Split(new[]
                    { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                string current = volumeRoot;
                for (int i = 0; i < segments.Length; i++)
                {
                    current = Path.Combine(current, segments[i]);
                    if (!IsSafeDirectory(current)) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsSafeRegularFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || Directory.Exists(path) || !File.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) == 0 &&
                    (attributes & FileAttributes.ReparsePoint) == 0 &&
                    (attributes & FileAttributes.Device) == 0;
            }
            catch (Exception) { return false; }
        }

        private static string Hex(byte[] bytes)
        {
            const string digits = "0123456789abcdef";
            var chars = new char[bytes.Length * 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = digits[bytes[i] >> 4];
                chars[i * 2 + 1] = digits[bytes[i] & 15];
            }
            return new string(chars);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }
}
