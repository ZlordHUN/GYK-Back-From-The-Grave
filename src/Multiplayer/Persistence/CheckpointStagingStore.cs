using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointStagingFailure
    {
        None, InvalidRoot, InvalidStageId, InvalidManifest, InvalidReference,
        PathRejected, StageAlreadyExists, StorageFailure, SourceFailure,
        ContentMismatch, InvalidContainer, ReferenceMismatch
    }

    // Trusted local I/O seam for fault tests, never a peer-supplied capability.
    internal interface ICheckpointStagingFiles
    {
        Stream CreateNew(string path);
        Stream OpenRead(string path);
        void FlushToDisk(Stream stream);
        void MoveNoReplace(string source, string destination);
    }

    /// <summary>
    /// Stages complete checkpoint bytes without changing any campaign head,
    /// save slot or existing artifact. Failed stages are retained for explicit
    /// recovery/quarantine, never automatically selected as committed saves.
    /// The caller supplies an existing trusted local directory and unique attempt
    /// ID, not a peer path. The bytes are flushed and complete containers are
    /// reverified in a unique sibling before the exact stage name is installed
    /// with the platform's durable no-replace rename. A stage remains uncommitted.
    /// </summary>
    public static class CheckpointStagingStore
    {
        public const byte Version = 1;
        public const int HeaderBytes = 7;
        private static readonly ICheckpointStagingFiles Files = new LocalFiles();

        public static bool TryStage(string root, Guid stageId, CheckpointManifest manifest,
            Func<CheckpointComponentReference, Stream> openComponent,
            out CheckpointStagedCandidate candidate, out CheckpointStagingFailure failure)
            => TryStage(root, stageId, manifest, openComponent, Files, out candidate, out failure);

        internal static bool TryStage(string root, Guid stageId, CheckpointManifest manifest,
            Func<CheckpointComponentReference, Stream> openComponent, ICheckpointStagingFiles files,
            out CheckpointStagedCandidate candidate, out CheckpointStagingFailure failure)
        {
            candidate = null;
            if (!TryResolve(root, stageId, out string path, out failure)) return false;
            if (!CheckpointManifestCodec.TryEncode(manifest, out byte[] manifestBytes, out _) ||
                !CheckpointManifestCodec.TryGetReference(manifest, out var expected, out _))
            {
                failure = CheckpointStagingFailure.InvalidManifest;
                return false;
            }
            if (openComponent == null)
            {
                failure = CheckpointStagingFailure.SourceFailure;
                return false;
            }

            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            if (File.Exists(path) || Directory.Exists(path))
            {
                failure = CheckpointStagingFailure.StageAlreadyExists;
                return false;
            }
            bool written = TryWriteTemporary(files, temporary, manifest, manifestBytes,
                openComponent, out bool created, out failure);
            if (!created) return false;
            if (!written)
            {
                PreserveStageArtifact(files, temporary, path, ref failure);
                return false;
            }

            // Reopen the temporary complete container before its stage identity is
            // durably published. Source hashes alone never establish custody.
            if (!TryOpenVerifiedContainer(temporary, stageId, files, expected,
                    out CheckpointStagedCandidate verified, out failure))
            {
                PreserveStageArtifact(files, temporary, path, ref failure);
                candidate = null;
                return false;
            }
            try { verified.Dispose(); }
            catch (Exception)
            {
                failure = CheckpointStagingFailure.StorageFailure;
                PreserveStageArtifact(files, temporary, path, ref failure);
                return false;
            }

            if (!PreserveStageArtifact(files, temporary, path, ref failure))
            {
                candidate = null;
                return false;
            }
            // The final name is now durable; reopen that exact name and retain only
            // the handle whose contents were checked at the published stage path.
            return TryRecover(root, stageId, expected, files, out candidate, out failure);
        }

        private static bool TryWriteTemporary(ICheckpointStagingFiles files, string path,
            CheckpointManifest manifest, byte[] manifestBytes,
            Func<CheckpointComponentReference, Stream> openComponent,
            out bool created, out CheckpointStagingFailure failure)
        {
            created = false;
            bool written = false;
            Stream writer = null;
            failure = CheckpointStagingFailure.StorageFailure;
            try
            {
                writer = files.CreateNew(path);
                created = writer != null;
                if (writer == null || !writer.CanWrite) return false;
                byte[] header = { (byte)'G', (byte)'K', (byte)'C', (byte)'S', Version,
                    (byte)manifestBytes.Length, (byte)(manifestBytes.Length >> 8) };
                writer.Write(header, 0, header.Length);
                writer.Write(manifestBytes, 0, manifestBytes.Length);
                for (int i = 0; i < manifest.ComponentCount; i++)
                    if (!TryCopy(manifest.GetComponent(i), openComponent, writer, out failure))
                        return false;
                failure = CheckpointStagingFailure.StorageFailure;
                writer.Flush();
                files.FlushToDisk(writer);
                written = true;
            }
            catch (Exception)
            {
                failure = CheckpointStagingFailure.StorageFailure;
                written = false;
            }
            finally
            {
                if (writer != null)
                    try { writer.Dispose(); }
                    catch (Exception)
                    {
                        written = false;
                        failure = CheckpointStagingFailure.StorageFailure;
                    }
            }
            return written;
        }

        private static bool PreserveStageArtifact(ICheckpointStagingFiles files,
            string temporary, string canonicalPath, ref CheckpointStagingFailure failure)
        {
            try
            {
                files.MoveNoReplace(temporary, canonicalPath);
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointStagingFailure.StorageFailure;
                return false;
            }
        }

        public static bool TryRecover(string root, Guid stageId, CampaignRevisionReference expected,
            out CheckpointStagedCandidate candidate, out CheckpointStagingFailure failure)
            => TryRecover(root, stageId, expected, Files, out candidate, out failure);

        internal static bool TryRecover(string root, Guid stageId, CampaignRevisionReference expected,
            ICheckpointStagingFiles files, out CheckpointStagedCandidate candidate,
            out CheckpointStagingFailure failure)
        {
            candidate = null;
            if (!TryResolve(root, stageId, out string path, out failure)) return false;
            if (expected == null)
            {
                failure = CheckpointStagingFailure.InvalidReference;
                return false;
            }
            return TryOpenVerifiedContainer(path, stageId, files, expected, out candidate, out failure);
        }

        /// <summary>
        /// Reads only the bounded GKCS/v1 frame and canonical manifest at an exact
        /// caller-supplied path. It proves the manifest reference and outer container
        /// length, but does not read or hash component payloads and never returns
        /// custody of a staged candidate. Callers that admit a selected source must
        /// still use the complete container verifier.
        /// </summary>
        internal static bool TryReadVerifiedManifest(string path,
            ICheckpointStagingFiles files, CampaignRevisionReference expected,
            out CheckpointManifest manifest, out CheckpointStagingFailure failure)
        {
            manifest = null;
            failure = CheckpointStagingFailure.InvalidReference;
            if (string.IsNullOrEmpty(path) || files == null || expected == null) return false;

            Stream reader = null;
            bool read = false;
            try
            {
                if (!HasSafeFileAttributes(path))
                {
                    failure = CheckpointStagingFailure.PathRejected;
                    return false;
                }
                long fileLength = new FileInfo(path).Length;
                long maximumLength = HeaderBytes + CheckpointManifestCodec.MaxPayloadBytes +
                    (long)CheckpointManifest.MaxTotalContentBytes;
                if (fileLength < HeaderBytes || fileLength > maximumLength)
                {
                    failure = CheckpointStagingFailure.InvalidContainer;
                    return false;
                }
                reader = files.OpenRead(path);
                if (reader == null || !reader.CanRead || !reader.CanSeek || reader.CanWrite)
                {
                    failure = CheckpointStagingFailure.InvalidContainer;
                    return false;
                }
                read = TryReadManifestFrame(reader, expected, out manifest, out _,
                    out long expectedLength, out failure) && fileLength == expectedLength;
                if (!read && failure == CheckpointStagingFailure.None)
                {
                    manifest = null;
                    failure = CheckpointStagingFailure.InvalidContainer;
                }
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointStagingFailure.StorageFailure;
                read = false;
            }
            finally
            {
                if (reader != null)
                {
                    try { reader.Dispose(); }
                    catch (Exception)
                    {
                        manifest = null;
                        failure = CheckpointStagingFailure.StorageFailure;
                        read = false;
                    }
                }
            }
            if (!read) manifest = null;
            return read;
        }

        /// <summary>
        /// Reverifies an existing container at an exact caller-supplied path:
        /// framing, manifest decode, expected reference, total length and every
        /// component hash. The path is never derived from a peer value. Only
        /// stored, rehashed bytes become a candidate; a surviving container proves
        /// nothing about commitment and advances no campaign or character revision.
        /// </summary>
        /// <summary>
        /// Set by the mod at startup (PersistenceHotPathCache.VerifiedFileGate);
        /// unset in the harnesses, where every container is hashed.
        /// </summary>
        internal static Func<string, string, bool, Func<bool>, bool> VerifiedFileGate { get; set; }

        internal static bool TryOpenVerifiedContainer(string path, Guid containerId,
            ICheckpointStagingFiles files, CampaignRevisionReference expected,
            out CheckpointStagedCandidate candidate, out CheckpointStagingFailure failure)
        {
            candidate = null;
            if (string.IsNullOrEmpty(path) || files == null || expected == null)
            {
                failure = CheckpointStagingFailure.InvalidReference;
                return false;
            }
            Stream reader = null;
            CheckpointStagedCandidate pending = null;
            failure = CheckpointStagingFailure.StorageFailure;
            try
            {
                if (!HasSafeFileAttributes(path))
                {
                    failure = CheckpointStagingFailure.PathRejected;
                    return false;
                }
                // Bound the existing artifact before opening it. Besides avoiding
                // oversized candidates, zero-length special entries such as Unix
                // FIFOs/devices must not reach a potentially blocking file open.
                long fileLength = new FileInfo(path).Length;
                if (fileLength < HeaderBytes || fileLength > HeaderBytes +
                    CheckpointManifestCodec.MaxPayloadBytes + (long)CheckpointManifest.MaxTotalContentBytes)
                {
                    failure = CheckpointStagingFailure.InvalidContainer;
                    return false;
                }
                reader = files.OpenRead(path);
                if (reader == null || !reader.CanRead || !reader.CanSeek || reader.CanWrite)
                    return false;
                if (!TryReadManifestFrame(reader, expected, out var manifest,
                        out long contentOffset, out long expectedLength, out failure) ||
                    fileLength != expectedLength)
                {
                    if (failure == CheckpointStagingFailure.None)
                        failure = CheckpointStagingFailure.InvalidContainer;
                    return false;
                }
                if (!CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference actual, out _))
                {
                    failure = CheckpointStagingFailure.InvalidContainer;
                    return false;
                }
                pending = new CheckpointStagedCandidate(containerId, manifest, actual, reader,
                    contentOffset);
                reader = null; // Ownership moves only once, before any component view exists.
                CheckpointStagedCandidate verifying = pending;
                bool ContentVerified() =>
                    CheckpointContentVerifier.TryVerify(manifest, verifying.OpenComponentRead,
                        out var verified, out _) && expected.Equals(verified);
                // A committed container (containerId empty) never changes under
                // its name, and the host reopens its head container for every
                // currentness check. Its content is hashed once while the file is
                // unchanged (see the gate). Stage files are always hashed.
                Func<string, string, bool, Func<bool>, bool> gate = VerifiedFileGate;
                bool contentVerified = gate != null && containerId == Guid.Empty &&
                        expected.Equals(actual)
                    ? gate(path, "container|" + expected.CampaignIdText + "|" +
                        expected.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        "|" + expected.ManifestHashText + "|" +
                        expectedLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        false, ContentVerified)
                    : ContentVerified();
                if (!contentVerified || !pending.HasExactContainerLength(expectedLength))
                {
                    failure = CheckpointStagingFailure.ContentMismatch;
                    return false;
                }
                candidate = pending;
                pending = null;
                failure = CheckpointStagingFailure.None;
                return true;
            }
            catch (Exception)
            {
                candidate = null;
                failure = CheckpointStagingFailure.StorageFailure;
                return false;
            }
            finally
            {
                // Successful custody is retained by candidate. Failed handles are
                // closed without replacing, deleting or promoting the stage file.
                try { if (pending != null) pending.Dispose(); }
                catch (Exception) { failure = CheckpointStagingFailure.StorageFailure; }
                try { if (reader != null) reader.Dispose(); }
                catch (Exception) { failure = CheckpointStagingFailure.StorageFailure; }
            }
        }

        private static bool TryReadManifestFrame(Stream reader,
            CampaignRevisionReference expected, out CheckpointManifest manifest,
            out long contentOffset, out long expectedLength,
            out CheckpointStagingFailure failure)
        {
            manifest = null;
            contentOffset = 0;
            expectedLength = 0;
            failure = CheckpointStagingFailure.InvalidContainer;
            if (reader == null || !reader.CanRead || !reader.CanSeek || reader.CanWrite ||
                expected == null || reader.Seek(0, SeekOrigin.Begin) != 0) return false;
            byte[] header = new byte[HeaderBytes];
            if (!ReadExactly(reader, header) || header[0] != 'G' || header[1] != 'K' ||
                header[2] != 'C' || header[3] != 'S' || header[4] != Version) return false;
            int manifestLength = header[5] | (header[6] << 8);
            if (manifestLength == 0 || manifestLength > CheckpointManifestCodec.MaxPayloadBytes)
                return false;
            byte[] manifestBytes = new byte[manifestLength];
            if (!ReadExactly(reader, manifestBytes) ||
                !CheckpointManifestCodec.TryDecode(manifestBytes, out manifest, out _) ||
                !CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference actual, out _))
            {
                manifest = null;
                return false;
            }
            if (!expected.Equals(actual))
            {
                manifest = null;
                failure = CheckpointStagingFailure.ReferenceMismatch;
                return false;
            }
            try
            {
                contentOffset = HeaderBytes + manifestLength;
                expectedLength = checked(contentOffset + (long)manifest.TotalContentBytes);
                if (reader.Length != expectedLength ||
                    reader.Seek(expectedLength, SeekOrigin.Begin) != expectedLength ||
                    reader.ReadByte() != -1)
                {
                    manifest = null;
                    return false;
                }
                failure = CheckpointStagingFailure.None;
                return true;
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointStagingFailure.InvalidContainer;
                return false;
            }
        }

        private static bool TryCopy(CheckpointComponentReference component,
            Func<CheckpointComponentReference, Stream> openComponent, Stream writer,
            out CheckpointStagingFailure failure)
        {
            Stream source = null;
            bool copied = false;
            failure = CheckpointStagingFailure.SourceFailure;
            try
            {
                source = openComponent(component);
                copied = CheckpointComponentCopy.TryCopy(source, writer, component.Blob, out var detail);
                if (detail == CheckpointManifestFailure.ContentLengthMismatch ||
                    detail == CheckpointManifestFailure.ContentHashMismatch)
                    failure = CheckpointStagingFailure.ContentMismatch;
                else if (detail == CheckpointManifestFailure.ContentWriteFailed)
                    failure = CheckpointStagingFailure.StorageFailure;
            }
            catch (Exception) { copied = false; }
            finally
            {
                if (source != null)
                    try { source.Dispose(); }
                    catch (Exception)
                    {
                        copied = false;
                        failure = CheckpointStagingFailure.SourceFailure;
                    }
            }
            if (copied) failure = CheckpointStagingFailure.None;
            return copied;
        }

        /// <summary>The exclusive container path one staging attempt owns.</summary>
        internal static string StagePath(string rootPath, Guid stageId)
            => Path.Combine(rootPath, stageId.ToString("N") + ".gkstage");

        private static bool TryResolve(string root, Guid stageId, out string path,
            out CheckpointStagingFailure failure)
        {
            path = null;
            failure = CheckpointStagingFailure.InvalidStageId;
            if (stageId == Guid.Empty) return false;
            failure = CheckpointStagingFailure.InvalidRoot;
            try
            {
                if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) return false;
                var directory = new DirectoryInfo(Path.GetFullPath(root));
                if (directory.Parent == null) return false;
                // Reject known symlink/reparse roots and ancestors. This is a
                // defensive check, not a race-proof sandbox against local writers.
                for (var ancestor = directory; ancestor != null; ancestor = ancestor.Parent)
                {
                    var attributes = File.GetAttributes(ancestor.FullName);
                    if ((attributes & FileAttributes.Directory) == 0 ||
                        (attributes & FileAttributes.ReparsePoint) != 0) return false;
                }
                path = StagePath(directory.FullName, stageId);
                if (File.Exists(path) && !HasSafeFileAttributes(path))
                {
                    path = null;
                    failure = CheckpointStagingFailure.PathRejected;
                    return false;
                }
                failure = CheckpointStagingFailure.None;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool HasSafeFileAttributes(string path)
        {
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                FileAttributes.Device)) == 0;
        }

        private static bool ReadExactly(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int requested = buffer.Length - offset;
                int read = stream.Read(buffer, offset, requested);
                if (read <= 0 || read > requested) return false;
                offset += read;
            }
            return true;
        }

        private sealed class LocalFiles : ICheckpointStagingFiles
        {
            public Stream CreateNew(string path)
                => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            public Stream OpenRead(string path)
                => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            public void FlushToDisk(Stream stream) => CheckpointPublicationDurability.FlushFile(stream);
            public void MoveNoReplace(string source, string destination)
                => CheckpointPublicationDurability.MoveNoReplace(source, destination);
        }
    }
}
