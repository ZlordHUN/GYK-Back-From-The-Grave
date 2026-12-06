using System;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointTransitionWitnessStoreFailure
    {
        None,
        InvalidRoot,
        InvalidChild,
        ParentUnavailable,
        InvalidWitness,
        Conflict,
        StorageFailure
    }

    /// <summary>
    /// Immutable per-reference witness files. All writes and opens are performed
    /// under the caller's campaign publication lease. Missing legacy support is
    /// derived only from the exact verified immediate parent container.
    /// </summary>
    internal static class CheckpointTransitionWitnessStore
    {
        internal const string ManagedDirectoryName = ".checkpoint-transition";

        internal static bool TryPersistVerifiedUnderLease(string rootPath,
            CheckpointManifest child, CheckpointManifest parent,
            ICheckpointPublicationFiles files,
            out CheckpointTransitionWitness witness,
            out CheckpointTransitionWitnessStoreFailure failure)
        {
            witness = null;
            failure = CheckpointTransitionWitnessStoreFailure.InvalidChild;
            if (string.IsNullOrWhiteSpace(rootPath) || child == null || files == null ||
                !CheckpointManifestCodec.TryGetReference(child,
                    out CampaignRevisionReference childReference, out _) ||
                !CheckpointTransitionWitness.TryCreate(child, parent, out witness, out _))
                return false;
            if (!CheckpointTransitionWitnessCodec.TryEncode(witness, out byte[] payload, out _))
            {
                witness = null;
                failure = CheckpointTransitionWitnessStoreFailure.InvalidWitness;
                return false;
            }
            string path = WitnessPath(rootPath, childReference);
            if (!EnsureDirectory(files, Path.GetDirectoryName(path)))
            {
                witness = null;
                failure = CheckpointTransitionWitnessStoreFailure.StorageFailure;
                return false;
            }
            if (!InstallOrMatch(files, path, payload))
            {
                witness = null;
                failure = files.FileExists(path)
                    ? CheckpointTransitionWitnessStoreFailure.Conflict
                    : CheckpointTransitionWitnessStoreFailure.StorageFailure;
                return false;
            }
            if (!TryReadExact(files, path, CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                    out byte[] installed) ||
                !CheckpointTransitionWitnessCodec.TryDecode(installed,
                    out CheckpointTransitionWitness decoded, out _) ||
                !decoded.ChildReference.Equals(childReference) || !decoded.MatchesChild(child) ||
                !BytesEqual(payload, installed))
            {
                witness = null;
                failure = CheckpointTransitionWitnessStoreFailure.Conflict;
                return false;
            }
            witness = decoded;
            failure = CheckpointTransitionWitnessStoreFailure.None;
            return true;
        }

        internal static bool TryOpenOrMigrateUnderLease(string rootPath,
            CheckpointManifest child, CampaignRevisionReference expectedChild,
            ICheckpointPublicationFiles files,
            out CheckpointTransitionWitness witness,
            out CheckpointTransitionWitnessStoreFailure failure)
        {
            witness = null;
            failure = CheckpointTransitionWitnessStoreFailure.InvalidChild;
            if (string.IsNullOrWhiteSpace(rootPath) || child == null || expectedChild == null ||
                files == null || !CheckpointManifestCodec.TryGetReference(child,
                    out CampaignRevisionReference actual, out _) || !actual.Equals(expectedChild))
                return false;
            string path = WitnessPath(rootPath, expectedChild);
            if (files.DirectoryExists(path))
            {
                failure = CheckpointTransitionWitnessStoreFailure.Conflict;
                return false;
            }
            if (files.FileExists(path))
            {
                if (!TryReadExact(files, path, CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                        out byte[] payload) ||
                    !CheckpointTransitionWitnessCodec.TryDecode(payload,
                        out CheckpointTransitionWitness decoded, out _) ||
                    !decoded.ChildReference.Equals(expectedChild) || !decoded.MatchesChild(child) ||
                    !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files, path,
                        payload, CheckpointTransitionWitnessCodec.MaximumEncodedBytes))
                {
                    failure = CheckpointTransitionWitnessStoreFailure.Conflict;
                    return false;
                }
                witness = decoded;
                failure = CheckpointTransitionWitnessStoreFailure.None;
                return true;
            }

            CheckpointManifest parent = null;
            CampaignLineage lineage = child.Lineage;
            if (lineage == null)
            {
                failure = CheckpointTransitionWitnessStoreFailure.InvalidChild;
                return false;
            }
            if (lineage.Kind != CampaignLineageKind.NewCampaign)
            {
                CampaignRevisionReference expectedParent = lineage.Parent;
                if (expectedParent == null || !TryReadExactVerifiedParent(rootPath,
                        expectedParent, files, out parent))
                {
                    failure = CheckpointTransitionWitnessStoreFailure.ParentUnavailable;
                    return false;
                }
            }
            // A missing support file in an older store is repaired only from the
            // verified exact immediate parent; the manifest alone is never enough.
            return TryPersistVerifiedUnderLease(rootPath, child, parent, files,
                out witness, out failure);
        }

        /// <summary>
        /// Opens existing exact witness bytes without migration, reaffirmation or
        /// any other write. Currentness checks use this while immutable snapshots
        /// may keep the corresponding committed container open.
        /// </summary>
        internal static bool TryOpenExactUnderLease(string rootPath,
            CheckpointManifest child, CampaignRevisionReference expectedChild,
            ICheckpointPublicationFiles files,
            out CheckpointTransitionWitness witness)
        {
            witness = null;
            if (string.IsNullOrWhiteSpace(rootPath) || child == null ||
                expectedChild == null || files == null ||
                !CheckpointManifestCodec.TryGetReference(child,
                    out CampaignRevisionReference actual, out _) || !actual.Equals(expectedChild))
                return false;
            string path = WitnessPath(rootPath, expectedChild);
            if (files.DirectoryExists(path) ||
                !TryReadExact(files, path, CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                    out byte[] bytes) ||
                !CheckpointTransitionWitnessCodec.TryDecode(bytes,
                    out CheckpointTransitionWitness decoded, out _) || decoded == null ||
                !decoded.ChildReference.Equals(expectedChild) || !decoded.MatchesChild(child) ||
                !CheckpointTransitionWitnessCodec.TryEncode(decoded,
                    out byte[] canonical, out _) || !BytesEqual(bytes, canonical)) return false;
            witness = decoded;
            return true;
        }

        internal static string WitnessPath(string rootPath,
            CampaignRevisionReference reference)
        {
            string directory = Path.Combine(Path.Combine(rootPath, ManagedDirectoryName),
                reference.CampaignId.ToString("N"));
            string file = reference.Revision.ToString("D20", CultureInfo.InvariantCulture) + "-" +
                reference.ManifestHashText + ".witness";
            return Path.Combine(directory, file);
        }

        internal static bool TryReadExact(ICheckpointPublicationFiles files,
            string path, int maximumBytes, out byte[] payload)
        {
            payload = null;
            if (files == null || string.IsNullOrEmpty(path) || maximumBytes <= 0) return false;
            try
            {
                if (!files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var bytes = new byte[maximumBytes];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read < 0 || read > bytes.Length - offset) return false;
                        if (read == 0) break;
                        offset += read;
                    }
                    if (offset == 0 || offset == bytes.Length && stream.ReadByte() != -1) return false;
                    if (offset < bytes.Length)
                    {
                        if (stream.ReadByte() != -1) return false;
                        Array.Resize(ref bytes, offset);
                    }
                    payload = bytes;
                    return true;
                }
            }
            catch (Exception)
            {
                payload = null;
                return false;
            }
        }

        private static bool TryReadExactVerifiedParent(string rootPath,
            CampaignRevisionReference expectedParent, ICheckpointPublicationFiles files,
            out CheckpointManifest parent)
        {
            parent = null;
            try
            {
                string path = CheckpointPublicationStore.CommittedPath(rootPath, expectedParent);
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                var stagingFiles = new StagingFiles(files);
                if (!CheckpointStagingStore.TryOpenVerifiedContainer(path, Guid.Empty,
                        stagingFiles, expectedParent, out CheckpointStagedCandidate verified, out _) ||
                    verified == null) return false;
                using (verified)
                {
                    parent = verified.Manifest;
                    return parent != null && CheckpointManifestCodec.TryGetReference(parent,
                        out CampaignRevisionReference actual, out _) && actual.Equals(expectedParent);
                }
            }
            catch (Exception)
            {
                parent = null;
                return false;
            }
        }

        private static bool EnsureDirectory(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (!files.DirectoryExists(path))
                {
                    if (files.FileExists(path)) return false;
                    string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (string.IsNullOrEmpty(parent) || !files.DirectoryExists(parent) &&
                        !EnsureDirectory(files, parent)) return false;
                    files.CreateDirectory(path);
                }
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool InstallOrMatch(ICheckpointPublicationFiles files,
            string path, byte[] expected)
        {
            if (files.DirectoryExists(path)) return false;
            if (files.FileExists(path))
            {
                return TryReadExact(files, path, CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                        out byte[] existing) && BytesEqual(expected, existing) &&
                    CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files, path,
                        expected, CheckpointTransitionWitnessCodec.MaximumEncodedBytes);
            }
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadExact(files, temporary, CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                        out byte[] staged) || !BytesEqual(expected, staged)) return false;
                try { files.Move(temporary, path); }
                catch (Exception) { return false; }
                return TryReadExact(files, path,
                    CheckpointTransitionWitnessCodec.MaximumEncodedBytes,
                    out byte[] installed) && BytesEqual(expected, installed);
            }
            catch (Exception) { return false; }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private sealed class StagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal StagingFiles(ICheckpointPublicationFiles files) => this.files = files;
            public Stream CreateNew(string path) => files.CreateNew(path);
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream) => files.FlushToDisk(stream);
            public void MoveNoReplace(string source, string destination) => files.Move(source, destination);
        }
    }
}
