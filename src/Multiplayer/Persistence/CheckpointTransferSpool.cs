using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One locally named, bounded byte stream owned by a received reservation.
    /// It contains no peer-derived path. A previously admitted reservation owns
    /// the conservative growth promise; each append checks only its exact offset,
    /// bounds, and owned spool file before returning the completed write offset.
    /// </summary>
    internal sealed class CheckpointTransferSpool
    {
        internal const int MaximumAppendBytes = 65536;

        private readonly CheckpointTransferAttempt attempt;
        private readonly CheckpointTransferMapping mapping;
        private readonly string managedRoot;
        private readonly string path;
        private readonly ICheckpointPublicationFiles files;
        private CheckpointTransferReservation reservation;

        private CheckpointTransferSpool(CheckpointTransferAttempt ownedAttempt,
            CheckpointTransferMapping ownedMapping, string ownedManagedRoot,
            string ownedPath, ICheckpointPublicationFiles ownedFiles)
        {
            attempt = ownedAttempt;
            mapping = ownedMapping;
            managedRoot = ownedManagedRoot;
            path = ownedPath;
            files = ownedFiles;
        }

        internal Guid ReservationId => mapping.ReservationId;
        internal long ContainerLength => mapping.ContainerLength;
        internal string ManagedRoot => managedRoot;
        internal ICheckpointPublicationFiles Files => files;
        internal ReceivedCheckpointIdentitySupport AttemptSupport => attempt.Support;

        internal static bool TryCreate(CheckpointTransferAttempt attempt,
            CheckpointTransferMapping mapping, string managedRoot, string path,
            ICheckpointPublicationFiles files, out CheckpointTransferSpool spool)
        {
            spool = null;
            if (attempt == null || mapping == null || files == null ||
                !CheckpointTransferReservationStore.IsAttemptCurrent(attempt) ||
                mapping.ReservationId == Guid.Empty || mapping.StoreId == Guid.Empty ||
                string.IsNullOrEmpty(managedRoot) || string.IsNullOrEmpty(path) ||
                !mapping.Matches(attempt.Support)) return false;

            try
            {
                if (files.FileExists(path) || files.DirectoryExists(path)) return false;
                using (Stream created = files.CreateNew(path))
                {
                    if (created == null || !created.CanWrite) return false;
                    created.Flush();
                    files.FlushToDisk(created);
                }
                if (!IsSafeSpoolFile(path, files, out long length) || length != 0)
                    return false;
                spool = new CheckpointTransferSpool(attempt, mapping,
                    managedRoot, path, files);
                return true;
            }
            catch (Exception)
            {
                spool = null;
                return false;
            }
        }

        internal void AttachReservation(CheckpointTransferReservation ownedReservation)
        {
            if (ownedReservation == null || !ReferenceEquals(ownedReservation.Attempt, attempt) ||
                ownedReservation.ReservationId != mapping.ReservationId ||
                !ReferenceEquals(ownedReservation.Spool, this))
                throw new InvalidOperationException("Spool reservation ownership mismatch.");
            reservation = ownedReservation;
        }

        internal bool TryAppend(long offset, byte[] bytes, out long completedThrough)
        {
            completedThrough = 0;
            CheckpointTransferReservation ownedReservation = reservation;
            if (ownedReservation == null || bytes == null || bytes.Length == 0 ||
                bytes.Length > MaximumAppendBytes || !ReferenceEquals(ownedReservation.Spool, this))
                return false;
            byte[] frozen = (byte[])bytes.Clone();
            return CheckpointTransferReservationStore.TryAppend(ownedReservation,
                this, offset, frozen, out completedThrough);
        }

        internal bool TryOpenVerifiedContainer(ReceivedCheckpointIdentitySupport support,
            out CheckpointStagedCandidate candidate, out CheckpointStagingFailure failure)
        {
            candidate = null;
            failure = CheckpointStagingFailure.InvalidReference;
            if (support == null || !ReferenceEquals(attempt.Support, support) ||
                !mapping.Matches(support) || !CheckpointTransferReservationStore.IsOwnedSpool(this))
                return false;
            if (!IsSafeSpoolFile(path, files, out long length) ||
                length != support.ContainerLength)
            {
                failure = CheckpointStagingFailure.InvalidContainer;
                return false;
            }
            if (!CheckpointStagingStore.TryOpenVerifiedContainer(path,
                    mapping.ReservationId, new StagingFiles(files), support.Reference,
                    out candidate, out failure)) return false;
            if (candidate == null || candidate.StageId != mapping.ReservationId ||
                candidate.Reference == null || !candidate.Reference.Equals(support.Reference) ||
                !candidate.HasExactContainerLength(support.ContainerLength) ||
                !ReceivedCheckpointIdentitySupport.TryComputeContainerDigest(candidate,
                    out byte[] digest) ||
                !CheckpointTransferReservationStore.BytesEqual(digest,
                    support.GetContainerDigest()))
            {
                try { candidate?.Dispose(); } catch (Exception) { }
                candidate = null;
                failure = CheckpointStagingFailure.ContentMismatch;
                return false;
            }
            failure = CheckpointStagingFailure.None;
            return true;
        }

        internal bool TryWriteAppend(long offset, byte[] bytes, out long completedThrough)
        {
            completedThrough = 0;
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaximumAppendBytes ||
                offset < 0 || offset > mapping.ContainerLength - bytes.Length ||
                !CheckpointTransferReservationStore.IsAttemptCurrent(attempt)) return false;
            try
            {
                if (!IsSafeSpoolFile(path, files, out long length) || length != offset)
                    return false;
                using (Stream stream = new FileStream(path, FileMode.Open, FileAccess.Write,
                           FileShare.Read))
                {
                    if (!stream.CanWrite || !stream.CanSeek || stream.Length != offset ||
                        stream.Seek(offset, SeekOrigin.Begin) != offset) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    long expected = checked(offset + bytes.Length);
                    if (stream.Length != expected) return false;
                }
                if (!IsSafeSpoolFile(path, files, out long reopenedLength) ||
                    reopenedLength != checked(offset + bytes.Length)) return false;
                completedThrough = reopenedLength;
                return true;
            }
            catch (Exception)
            {
                completedThrough = 0;
                return false;
            }
        }

        internal bool IsExactPath(string expectedPath)
        {
            try
            {
                return !string.IsNullOrEmpty(expectedPath) &&
                    string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedPath),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        internal bool TryGetLength(out long length)
            => IsSafeSpoolFile(path, files, out length);

        private static bool IsSafeSpoolFile(string path,
            ICheckpointPublicationFiles files, out long length)
        {
            length = 0;
            try
            {
                if (files == null || string.IsNullOrEmpty(path) ||
                    !files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                length = new FileInfo(path).Length;
                if (length < 0 || length > CheckpointTransferReservationStore.MaximumContainerBytes)
                    return false;
                using (Stream stream = files.OpenRead(path))
                    return stream != null && stream.CanRead && stream.CanSeek &&
                        !stream.CanWrite && stream.Length == length;
            }
            catch (Exception) { length = 0; return false; }
        }

        private sealed class StagingFiles : ICheckpointStagingFiles
        {
            private readonly ICheckpointPublicationFiles files;
            internal StagingFiles(ICheckpointPublicationFiles ownedFiles)
                => files = ownedFiles ?? throw new ArgumentNullException(nameof(ownedFiles));
            public Stream CreateNew(string path) => files.CreateNew(path);
            public Stream OpenRead(string path) => files.OpenRead(path);
            public void FlushToDisk(Stream stream) => files.FlushToDisk(stream);
            public void MoveNoReplace(string source, string destination) => files.Move(source, destination);
        }
    }
}
