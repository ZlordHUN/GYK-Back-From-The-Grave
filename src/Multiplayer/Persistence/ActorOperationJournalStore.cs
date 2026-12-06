using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal interface IActorOperationJournalFileOperations
    {
        void FlushFile(Stream stream);
        void MoveNoReplace(string source, string destination);
        void Replace(string source, string destination);
    }

    public enum ActorOperationJournalStoreFailure
    {
        None,
        InvalidPath,
        PathRejected,
        CorruptJournal,
        CapacityExceeded,
        InvalidOperation,
        ConflictingState,
        StorageFailure,
        WriterBusy
    }

    /// <summary>
    /// Durable snapshot store for an operation journal. Each read-modify-write
    /// transaction owns an exclusive stable sibling lock across instances and
    /// processes. Every successful write flushes a same-directory temporary
    /// file before atomic installation. A possibly installed Started snapshot
    /// blocks retry after restart.
    /// </summary>
    public sealed class ActorOperationJournalStore
    {
        public const string ManagedDirectoryName = ".actor-operation-journals";
        // GK OJ v1 empty journal: magic, version, zero count and SHA-256 body digest.
        private const int MinimumJournalBytes = 4 + 1 + 2 + DurableOperationCodec.DigestBytes;
        private readonly string path;
        private readonly IActorOperationJournalFileOperations fileOperations;
        private readonly object sync = new object();
        private WriterSession activeWriterSession;

        private ActorOperationJournalStore(string ownedPath,
            IActorOperationJournalFileOperations ownedFileOperations)
        {
            path = ownedPath;
            fileOperations = ownedFileOperations;
        }

        public static bool TryOpen(string filePath, out ActorOperationJournalStore store,
            out ActorOperationJournalStoreFailure failure)
            => TryOpenCore(filePath, DefaultFileOperations.Instance, out store, out failure);

        internal static bool TryOpenForTesting(string filePath,
            IActorOperationJournalFileOperations operations,
            out ActorOperationJournalStore store, out ActorOperationJournalStoreFailure failure)
            => TryOpenCore(filePath, operations, out store, out failure);

        private static bool TryOpenCore(string filePath, IActorOperationJournalFileOperations operations,
            out ActorOperationJournalStore store, out ActorOperationJournalStoreFailure failure)
        {
            store = null;
            failure = ActorOperationJournalStoreFailure.InvalidPath;
            try
            {
                if (string.IsNullOrWhiteSpace(filePath) || !Path.IsPathRooted(filePath) || operations == null)
                    return false;
                string normalized = Path.GetFullPath(filePath);
                string parent = Path.GetDirectoryName(normalized);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    failure = ActorOperationJournalStoreFailure.PathRejected;
                    return false;
                }
                if (!IsSafeDirectory(parent) || (PathExists(normalized) && !IsSafeRegularFile(normalized)) ||
                    Directory.Exists(normalized))
                {
                    failure = ActorOperationJournalStoreFailure.PathRejected;
                    return false;
                }
                store = new ActorOperationJournalStore(normalized, operations);
                failure = ActorOperationJournalStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActorOperationJournalStoreFailure.InvalidPath;
                return false;
            }
        }

        public bool TryLoad(out ActorOperationJournal journal,
            out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (activeWriterSession != null)
                {
                    journal = null;
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                if (!WriterLease.TryAcquire(path, out WriterLease lease, out failure))
                {
                    journal = null;
                    return false;
                }
                using (lease) return TryLoadUnderLock(out journal, out failure);
            }
        }

        /// <summary>Durably records Prepared before any external operation begins.</summary>
        public bool TryAddPrepared(ActorOperationIntent intent,
            out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (activeWriterSession != null)
                {
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                if (!WriterLease.TryAcquire(path, out WriterLease lease, out failure)) return false;
                using (lease)
                {
                    return TryAddPreparedUnderLock(intent, out failure);
                }
            }
        }

        /// <summary>Persists Started before native entry; a failed result blocks entry.</summary>
        public bool TryTransition(ActorOperationKey key, ActorOperationProgressState expected,
            ActorOperationProgressState nextState, out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (activeWriterSession != null)
                {
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                if (!WriterLease.TryAcquire(path, out WriterLease lease, out failure)) return false;
                using (lease)
                {
                    return TryTransitionUnderLock(key, expected, nextState, out failure);
                }
            }
        }

        /// <summary>
        /// Holds exclusive per-journal writer custody across a live operation
        /// interval. Use its methods for the whole interval, including the gap
        /// between durable Started and native completion. This lease is scoped
        /// only to this journal file; it does not lock checkpoint publication
        /// and does not grant mutation authority.
        /// </summary>
        public bool TryAcquireWriterSession(out WriterSession session,
            out ActorOperationJournalStoreFailure failure)
        {
            session = null;
            lock (sync)
            {
                if (activeWriterSession != null)
                {
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                if (!WriterLease.TryAcquire(path, out WriterLease lease, out failure)) return false;
                try
                {
                    session = new WriterSession(this, lease);
                    activeWriterSession = session;
                    failure = ActorOperationJournalStoreFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    lease.Dispose();
                    failure = ActorOperationJournalStoreFailure.StorageFailure;
                    return false;
                }
            }
        }

        private bool TryAddPreparedUnderLock(ActorOperationIntent intent,
            out ActorOperationJournalStoreFailure failure)
        {
            if (!TryLoadUnderLock(out ActorOperationJournal current, out failure)) return false;
            if (!current.TryAddPrepared(intent, out ActorOperationJournal next,
                    out DurableOperationFailure journalFailure))
            {
                failure = MapFailure(journalFailure);
                return false;
            }
            return TryPersistUnderLock(next, out failure);
        }

        private bool TryTransitionUnderLock(ActorOperationKey key,
            ActorOperationProgressState expected, ActorOperationProgressState nextState,
            out ActorOperationJournalStoreFailure failure)
        {
            if (!TryLoadUnderLock(out ActorOperationJournal current, out failure)) return false;
            if (!current.TryTransition(key, expected, nextState,
                    out ActorOperationJournal next, out DurableOperationFailure journalFailure))
            {
                failure = MapFailure(journalFailure);
                return false;
            }
            return TryPersistUnderLock(next, out failure);
        }

        private bool TryLoadInSession(WriterSession session, out ActorOperationJournal journal,
            out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (!IsCurrentSession(session))
                {
                    journal = null;
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                return TryLoadUnderLock(out journal, out failure);
            }
        }

        private bool TryAddPreparedInSession(WriterSession session, ActorOperationIntent intent,
            out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (!IsCurrentSession(session))
                {
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                return TryAddPreparedUnderLock(intent, out failure);
            }
        }

        private bool TryTransitionInSession(WriterSession session, ActorOperationKey key,
            ActorOperationProgressState expected, ActorOperationProgressState nextState,
            out ActorOperationJournalStoreFailure failure)
        {
            lock (sync)
            {
                if (!IsCurrentSession(session))
                {
                    failure = ActorOperationJournalStoreFailure.WriterBusy;
                    return false;
                }
                return TryTransitionUnderLock(key, expected, nextState, out failure);
            }
        }

        private bool IsCurrentSession(WriterSession session) =>
            session != null && ReferenceEquals(activeWriterSession, session) && session.IsOpen;

        private void ReleaseWriterSession(WriterSession session)
        {
            lock (sync)
            {
                if (!ReferenceEquals(activeWriterSession, session))
                {
                    session?.ReleaseLease();
                    return;
                }
                activeWriterSession = null;
                session.ReleaseLease();
            }
        }

        private bool TryLoadUnderLock(out ActorOperationJournal journal,
            out ActorOperationJournalStoreFailure failure)
        {
            journal = null;
            failure = ActorOperationJournalStoreFailure.StorageFailure;
            if (!IsSafeDirectory(Path.GetDirectoryName(path)) || Directory.Exists(path))
            {
                failure = ActorOperationJournalStoreFailure.PathRejected;
                return false;
            }
            if (!PathExists(path))
            {
                journal = ActorOperationJournal.CreateEmpty();
                failure = ActorOperationJournalStoreFailure.None;
                return true;
            }
            if (!IsSafeRegularFile(path))
            {
                failure = ActorOperationJournalStoreFailure.PathRejected;
                return false;
            }
            try
            {
                var info = new FileInfo(path);
                if (info.Length < MinimumJournalBytes ||
                    info.Length > DurableOperationCodec.MaximumJournalBytes)
                {
                    failure = ActorOperationJournalStoreFailure.CorruptJournal;
                    return false;
                }
                byte[] bytes = ReadExact(path, (int)info.Length);
                if (bytes == null || !DurableOperationCodec.TryDecodeJournal(bytes,
                        out journal, out _))
                {
                    journal = null;
                    failure = ActorOperationJournalStoreFailure.CorruptJournal;
                    return false;
                }
                failure = ActorOperationJournalStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                journal = null;
                failure = ActorOperationJournalStoreFailure.StorageFailure;
                return false;
            }
        }

        private bool TryPersistUnderLock(ActorOperationJournal journal,
            out ActorOperationJournalStoreFailure failure)
        {
            failure = ActorOperationJournalStoreFailure.StorageFailure;
            if (journal == null || !IsSafeDirectory(Path.GetDirectoryName(path)) || Directory.Exists(path))
            {
                failure = ActorOperationJournalStoreFailure.PathRejected;
                return false;
            }
            if (!DurableOperationCodec.TryEncodeJournal(journal, out byte[] bytes, out DurableOperationFailure encodeFailure))
            {
                failure = encodeFailure == DurableOperationFailure.TooManyRecords ||
                    encodeFailure == DurableOperationFailure.TooManyBytes
                    ? ActorOperationJournalStoreFailure.CapacityExceeded
                    : ActorOperationJournalStoreFailure.CorruptJournal;
                return false;
            }

            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    fileOperations.FlushFile(stream);
                }
                if (PathExists(path))
                {
                    if (!IsSafeRegularFile(path))
                    {
                        failure = ActorOperationJournalStoreFailure.PathRejected;
                        return false;
                    }
                    fileOperations.Replace(temporary, path);
                }
                else
                {
                    fileOperations.MoveNoReplace(temporary, path);
                }
                if (!IsSafeRegularFile(path))
                {
                    failure = ActorOperationJournalStoreFailure.PathRejected;
                    return false;
                }
                byte[] installed = ReadExact(path, bytes.Length);
                if (installed == null || !DurableOperationEncoding.BytesEqual(bytes, installed))
                {
                    failure = ActorOperationJournalStoreFailure.ConflictingState;
                    return false;
                }
                failure = ActorOperationJournalStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                // A rename may have completed before a directory-sync failure.
                // Report failure so callers stop; a later load decides which
                // exact immutable state survived.
                failure = ActorOperationJournalStoreFailure.StorageFailure;
                return false;
            }
            finally
            {
                try
                {
                    if (PathExists(temporary) && IsSafeRegularFile(temporary)) File.Delete(temporary);
                }
                catch (Exception) { }
            }
        }

        private static byte[] ReadExact(string filePath, int expectedLength)
        {
            if (expectedLength < MinimumJournalBytes || !IsSafeRegularFile(filePath)) return null;
            var info = new FileInfo(filePath);
            if (info.Length != expectedLength) return null;
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length != expectedLength) return null;
                var bytes = new byte[expectedLength];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read <= 0) return null;
                    offset += read;
                }
                return stream.ReadByte() == -1 ? bytes : null;
            }
        }

        private static bool IsSafeDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return false;
            try
            {
                return (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool PathExists(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (Exception) { return true; }
        }

        private static bool IsSafeRegularFile(string file)
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(file);
                return (attributes & FileAttributes.Directory) == 0 &&
                    (attributes & FileAttributes.ReparsePoint) == 0;
            }
            catch (Exception) { return false; }
        }

        private static ActorOperationJournalStoreFailure MapFailure(DurableOperationFailure failure)
        {
            switch (failure)
            {
                case DurableOperationFailure.TooManyRecords:
                case DurableOperationFailure.TooManyBytes:
                    return ActorOperationJournalStoreFailure.CapacityExceeded;
                case DurableOperationFailure.DuplicateKey:
                case DurableOperationFailure.ConflictingState:
                    return ActorOperationJournalStoreFailure.ConflictingState;
                default:
                    return ActorOperationJournalStoreFailure.InvalidOperation;
            }
        }

        private sealed class DefaultFileOperations : IActorOperationJournalFileOperations
        {
            internal static readonly DefaultFileOperations Instance = new DefaultFileOperations();
            private DefaultFileOperations() { }
            public void FlushFile(Stream stream) => CheckpointPublicationDurability.FlushFile(stream);
            public void MoveNoReplace(string source, string destination) =>
                CheckpointPublicationDurability.MoveNoReplace(source, destination);
            public void Replace(string source, string destination) =>
                CheckpointPublicationDurability.Replace(source, destination);
        }

        public sealed class WriterSession : IDisposable
        {
            private readonly ActorOperationJournalStore store;
            private WriterLease lease;

            internal WriterSession(ActorOperationJournalStore ownedStore, WriterLease ownedLease)
            {
                store = ownedStore;
                lease = ownedLease;
            }

            internal bool IsOpen => lease != null;

            public bool TryLoad(out ActorOperationJournal journal,
                out ActorOperationJournalStoreFailure failure) =>
                store.TryLoadInSession(this, out journal, out failure);

            public bool TryAddPrepared(ActorOperationIntent intent,
                out ActorOperationJournalStoreFailure failure) =>
                store.TryAddPreparedInSession(this, intent, out failure);

            public bool TryTransition(ActorOperationKey key,
                ActorOperationProgressState expected, ActorOperationProgressState nextState,
                out ActorOperationJournalStoreFailure failure) =>
                store.TryTransitionInSession(this, key, expected, nextState, out failure);

            public void Dispose() => store.ReleaseWriterSession(this);

            internal void ReleaseLease()
            {
                WriterLease owned = Interlocked.Exchange(ref lease, null);
                if (owned != null) owned.Dispose();
            }
        }

        /// <summary>
        /// Stable per-journal writer lock. The sentinel is never removed because
        /// unlinking it can split cooperating processes across different inodes.
        /// </summary>
        internal sealed class WriterLease : IDisposable
        {
            private const long LockOffset = 0;
            private const long LockLength = 1;
            private const int LockExclusive = 2;
            private const int LockNonBlocking = 4;
            private const int LockUnlock = 8;
            private const int DarwinWouldBlock = 35;
            private const int LinuxWouldBlock = 11;
            private static readonly bool IsUnixPlatform = DetectUnixPlatform();
            private static readonly string UnixKernelName = DetectUnixKernelName();
            private static readonly bool UsesFlock = IsUnixPlatform &&
                (string.Equals(UnixKernelName, "Darwin", StringComparison.Ordinal) ||
                 string.Equals(UnixKernelName, "Linux", StringComparison.Ordinal));
            private static readonly bool IsDarwin =
                string.Equals(UnixKernelName, "Darwin", StringComparison.Ordinal);
            private static readonly StringComparer PathComparer =
                IsDarwin || Path.DirectorySeparatorChar == '\\'
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            private static readonly object Gate = new object();
            private static readonly HashSet<string> ActivePaths = new HashSet<string>(PathComparer);
            private static int lastLockError;
            private readonly string pathKey;
            private readonly bool usesFlock;
            private FileStream stream;

            private WriterLease(string ownedPathKey, FileStream ownedStream, bool useFlock)
            {
                pathKey = ownedPathKey;
                stream = ownedStream;
                usesFlock = useFlock;
            }

            internal static bool TryAcquire(string journalPath, out WriterLease lease,
                out ActorOperationJournalStoreFailure failure)
            {
                lease = null;
                Interlocked.Exchange(ref lastLockError, 0);
                failure = ActorOperationJournalStoreFailure.StorageFailure;
                string parent = Path.GetDirectoryName(journalPath);
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                {
                    failure = ActorOperationJournalStoreFailure.PathRejected;
                    return false;
                }
                string lockPath = journalPath + ".writer-lock";
                string key;
                try { key = Path.GetFullPath(lockPath); }
                catch (Exception)
                {
                    failure = ActorOperationJournalStoreFailure.InvalidPath;
                    return false;
                }
                if (!IsSafeDirectory(parent) || Directory.Exists(key) ||
                    IsExistingUnsafePath(key))
                {
                    failure = ActorOperationJournalStoreFailure.PathRejected;
                    return false;
                }
                if (IsUnixPlatform && !UsesFlock) return false;
                lock (Gate)
                {
                    if (!ActivePaths.Add(key))
                    {
                        failure = ActorOperationJournalStoreFailure.WriterBusy;
                        return false;
                    }
                }

                FileStream lockStream = null;
                bool osLocked = false;
                try
                {
                    lockStream = new FileStream(key, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        FileShare.ReadWrite);
                    if (!IsSafeRegularFile(key))
                    {
                        failure = ActorOperationJournalStoreFailure.PathRejected;
                        return false;
                    }
                    if (lockStream.Length == 0)
                    {
                        lockStream.WriteByte(0);
                        lockStream.Flush();
                    }
                    if (UsesFlock)
                    {
                        if (flock(lockStream.SafeFileHandle, LockExclusive | LockNonBlocking) != 0)
                        {
                            int error = Marshal.GetLastWin32Error();
                            Interlocked.Exchange(ref lastLockError, error);
                            failure = IsFlockContentionError(error)
                                ? ActorOperationJournalStoreFailure.WriterBusy
                                : ActorOperationJournalStoreFailure.StorageFailure;
                            return false;
                        }
                        osLocked = true;
                    }
                    else
                    {
                        try
                        {
#pragma warning disable CA1416
                            lockStream.Lock(LockOffset, LockLength);
#pragma warning restore CA1416
                            osLocked = true;
                        }
                        catch (IOException)
                        {
                            Interlocked.Exchange(ref lastLockError, Marshal.GetLastWin32Error());
                            failure = ActorOperationJournalStoreFailure.WriterBusy;
                            return false;
                        }
                    }
                    lease = new WriterLease(key, lockStream, UsesFlock);
                    lockStream = null;
                    failure = ActorOperationJournalStoreFailure.None;
                    return true;
                }
                catch (IOException ex)
                {
                    Interlocked.Exchange(ref lastLockError, ex.HResult);
                    failure = UsesFlock && IsFlockContentionError(ex.HResult)
                        ? ActorOperationJournalStoreFailure.WriterBusy
                        : ActorOperationJournalStoreFailure.StorageFailure;
                    return false;
                }
                catch (Exception)
                {
                    failure = ActorOperationJournalStoreFailure.StorageFailure;
                    return false;
                }
                finally
                {
                    if (lockStream != null)
                    {
                        if (osLocked)
                        {
                            if (UsesFlock) flock(lockStream.SafeFileHandle, LockUnlock);
                            else
                            {
#pragma warning disable CA1416
                                try { lockStream.Unlock(LockOffset, LockLength); }
#pragma warning restore CA1416
                                catch (Exception) { }
                            }
                        }
                        try { lockStream.Dispose(); }
                        catch (Exception) { }
                    }
                    if (lease == null) ReleasePath(key);
                }
            }

            public void Dispose()
            {
                FileStream owned = Interlocked.Exchange(ref stream, null);
                if (owned == null) return;
                try
                {
                    if (usesFlock) flock(owned.SafeFileHandle, LockUnlock);
                    else
                    {
#pragma warning disable CA1416
                        try { owned.Unlock(LockOffset, LockLength); }
#pragma warning restore CA1416
                        catch (Exception) { }
                    }
                }
                finally
                {
                    try { owned.Dispose(); }
                    catch (Exception) { }
                    ReleasePath(pathKey);
                }
            }

            private static bool IsSafeRegularFile(string file)
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(file);
                    return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
                }
                catch (Exception) { return false; }
            }

            private static bool IsFlockContentionError(int error) =>
                error == DarwinWouldBlock || error == LinuxWouldBlock;

            private static bool IsExistingUnsafePath(string file)
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(file);
                    return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0;
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch (Exception) { return true; }
            }

            private static bool DetectUnixPlatform()
            {
                PlatformID platform = Environment.OSVersion.Platform;
                return platform == PlatformID.MacOSX || platform == PlatformID.Unix;
            }

            private static string DetectUnixKernelName()
            {
                if (!DetectUnixPlatform()) return string.Empty;
                try
                {
                    // net46/Unity Mono may report macOS as Unix and does not
                    // consistently expose RuntimeInformation. uname identifies
                    // the kernels whose descriptor-owned flock semantics are
                    // explicitly supported by this store.
                    var name = new byte[8192];
                    if (Uname(name) != 0) return string.Empty;
                    int length = Array.IndexOf(name, (byte)0);
                    if (length < 0) return string.Empty;
                    return Encoding.ASCII.GetString(name, 0, length);
                }
                catch (Exception) { return string.Empty; }
            }

            private static void ReleasePath(string key)
            {
                lock (Gate) ActivePaths.Remove(key);
            }

            internal static int LastLockError => Interlocked.CompareExchange(
                ref lastLockError, 0, 0);

            [DllImport("libc", EntryPoint = "uname", SetLastError = true)]
            private static extern int Uname([Out] byte[] name);

            [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
            private static extern int flock(SafeFileHandle descriptor, int operation);
        }
    }
}
