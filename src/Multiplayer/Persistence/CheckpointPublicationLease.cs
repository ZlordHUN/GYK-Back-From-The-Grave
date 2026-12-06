using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Cooperative root-wide serialization for publication mutations. The stable
    /// sentinel is never removed: deleting it could let two processes lock different
    /// inodes for the same logical root. This protects cooperating store operations,
    /// not a hostile same-user process that changes paths behind an open handle.
    /// </summary>
    internal sealed class CheckpointPublicationLease : IDisposable
    {
        internal const string LockFileName = ".checkpoint-publication.lock";
        private const long LockOffset = 0;
        private const long LockLength = 1;
        private const int DarwinLockExclusive = 2;
        private const int DarwinLockNonBlocking = 4;
        private const int DarwinLockUnlock = 8;
        private const int DarwinWouldBlock = 35;

        private static readonly object GateLock = new object();
        private static readonly bool IsDarwin = DetectDarwin();
        private static readonly StringComparer RootComparer =
            IsDarwin || Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;
        private static readonly HashSet<string> ActiveRoots = new HashSet<string>(RootComparer);

        [ThreadStatic]
        private static Func<bool> nativeBootstrapFence;

        private readonly string rootKey;
        private readonly bool usesDarwinFlock;
        private FileStream stream;

        private CheckpointPublicationLease(string rootKey, FileStream stream,
            bool usesDarwinFlock)
        {
            this.rootKey = rootKey;
            this.stream = stream;
            this.usesDarwinFlock = usesDarwinFlock;
        }

        /// <summary>
        /// Attaches a synchronous native-bootstrap owner fence to every lease
        /// acquisition made on this thread. H1 storage has a separate operation-
        /// owned file adapter; this covers the lease sentinel and lock boundary
        /// that intentionally sit below that adapter.
        /// </summary>
        internal static IDisposable EnterNativeBootstrapFence(Func<bool> ownerFence)
        {
            if (ownerFence == null || nativeBootstrapFence != null)
                throw new InvalidOperationException(
                    "A native bootstrap publication fence is already active or missing.");
            nativeBootstrapFence = ownerFence;
            return new NativeBootstrapFenceScope(ownerFence,
                Thread.CurrentThread.ManagedThreadId);
        }

        private sealed class NativeBootstrapFenceScope : IDisposable
        {
            private readonly Func<bool> ownerFence;
            private readonly int threadId;
            private bool disposed;

            internal NativeBootstrapFenceScope(Func<bool> ownedOwnerFence, int ownedThreadId)
            {
                ownerFence = ownedOwnerFence;
                threadId = ownedThreadId;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (threadId == Thread.CurrentThread.ManagedThreadId &&
                    ReferenceEquals(nativeBootstrapFence, ownerFence))
                    nativeBootstrapFence = null;
            }
        }

        private static bool NativeBootstrapOwnerCurrent()
        {
            Func<bool> fence = nativeBootstrapFence;
            if (fence == null) return true;
            try { return fence(); }
            catch (Exception) { return false; }
        }

        internal static bool TryAcquire(string rootPath,
            out CheckpointPublicationLease lease,
            out CheckpointPublicationFailure failure)
            => TryAcquireCore(rootPath, allowCreate: true, out lease, out failure);

        /// <summary>
        /// Acquires an existing publication sentinel without creating one. Inventory
        /// uses this to prove that a discovered StoreId sentinel is not owned by an
        /// active cooperating operation.
        /// </summary>
        internal static bool TryAcquireExisting(string rootPath,
            out CheckpointPublicationLease lease,
            out CheckpointPublicationFailure failure)
            => TryAcquireCore(rootPath, allowCreate: false, out lease, out failure);

        private static bool TryAcquireCore(string rootPath, bool allowCreate,
            out CheckpointPublicationLease lease,
            out CheckpointPublicationFailure failure)
        {
            lease = null;
            failure = CheckpointPublicationFailure.PublicationLockUnavailable;
            if (!NativeBootstrapOwnerCurrent() ||
                !TryNormalizeRoot(rootPath, out string normalizedRoot) ||
                !NativeBootstrapOwnerCurrent()) return false;

            // Monitor is used only to guard this short set operation. The set, not
            // Monitor's reentrant ownership, denies a nested same-thread acquisition.
            lock (GateLock)
            {
                if (!ActiveRoots.Add(normalizedRoot))
                {
                    failure = CheckpointPublicationFailure.PublicationBusy;
                    return false;
                }
            }

            FileStream lockStream = null;
            bool locked = false;
            try
            {
                string lockPath = Path.Combine(normalizedRoot, LockFileName);
                if (!TryOpenStableFile(lockPath, allowCreate,
                        out lockStream, out failure) || !NativeBootstrapOwnerCurrent())
                    return false;

                if (IsDarwin)
                {
                    if (!TryAcquireDarwinFlock(lockStream.SafeFileHandle, out failure))
                        return false;
                    locked = true;
                }
                else
                {
                    try
                    {
                        // FileStream.Lock is a nonblocking byte-range lock on the
                        // existing Windows and Linux paths. Any refusal is fail-closed.
#pragma warning disable CA1416 // Unsupported runtimes throw and are caught as fail-closed below.
                        lockStream.Lock(LockOffset, LockLength);
#pragma warning restore CA1416
                        locked = true;
                    }
                    catch (IOException)
                    {
                        failure = CheckpointPublicationFailure.PublicationBusy;
                        return false;
                    }
                    catch (Exception ex) when (IsLockUnavailableException(ex))
                    {
                        failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                        return false;
                    }
                    catch (Exception)
                    {
                        failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                        return false;
                    }
                }

                if (!NativeBootstrapOwnerCurrent())
                {
                    failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                    return false;
                }

                lease = new CheckpointPublicationLease(normalizedRoot, lockStream, IsDarwin);
                lockStream = null;
                failure = CheckpointPublicationFailure.None;
                NotifyLeaseAcquired();
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                return false;
            }
            finally
            {
                if (lockStream != null)
                {
                    if (locked)
                    {
                        if (IsDarwin)
                        {
                            TryReleaseDarwinFlock(lockStream.SafeFileHandle);
                        }
                        else
                        {
#pragma warning disable CA1416 // Closing the handle also releases the lock if this is unsupported.
                            try { lockStream.Unlock(LockOffset, LockLength); }
#pragma warning restore CA1416
                            catch (Exception) { }
                        }
                    }
                    try { lockStream.Dispose(); }
                    catch (Exception) { }
                }

                if (lease == null)
                    ReleaseProcessGate(normalizedRoot);
            }
        }

        /// <summary>
        /// Called after each lease is taken. The mod counts leases per frame to
        /// find code that checks storage inside a loop (PersistenceHotPathCache);
        /// unset in the harnesses.
        /// </summary>
        internal static Action LeaseAcquiredObserver { get; set; }

        private static void NotifyLeaseAcquired()
        {
            Action observer = LeaseAcquiredObserver;
            if (observer == null) return;
            try { observer(); }
            catch (Exception) { }
        }

        internal bool IsHeldFor(string rootPath)
        {
            if (Interlocked.CompareExchange(ref stream, null, null) == null ||
                !TryNormalizeRoot(rootPath, out string normalizedRoot)) return false;
            return RootComparer.Equals(rootKey, normalizedRoot);
        }

        internal bool TryGetLength(out long length)
        {
            length = 0;
            FileStream owned = Interlocked.CompareExchange(ref stream, null, null);
            if (owned == null) return false;
            try
            {
                if (!owned.CanSeek) return false;
                long found = owned.Length;
                if (found < 0) return false;
                length = found;
                return true;
            }
            catch (Exception) { return false; }
        }

        public void Dispose()
        {
            FileStream owned = Interlocked.Exchange(ref stream, null);
            if (owned == null) return;

            try
            {
                if (usesDarwinFlock)
                {
                    TryReleaseDarwinFlock(owned.SafeFileHandle);
                }
                else
                {
#pragma warning disable CA1416 // Unsupported runtimes throw; handle disposal still releases it.
                    try { owned.Unlock(LockOffset, LockLength); }
#pragma warning restore CA1416
                    catch (Exception)
                    {
                        // Closing the handle below is still required to release the OS
                        // lock if explicit unlock reports an error.
                    }
                }
            }
            finally
            {
                try { owned.Dispose(); }
                catch (Exception)
                {
                    // The root gate must be released even when handle cleanup fails.
                }
                finally { ReleaseProcessGate(rootKey); }
            }
        }

        private static bool TryOpenStableFile(string path, bool allowCreate,
            out FileStream stream,
            out CheckpointPublicationFailure failure)
        {
            stream = null;
            failure = CheckpointPublicationFailure.PublicationLockUnavailable;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        failure = CheckpointPublicationFailure.PathRejected;
                        return false;
                    }

                    if (File.Exists(path))
                    {
                        if (!IsSafeExistingFile(path))
                        {
                            failure = CheckpointPublicationFailure.PathRejected;
                            return false;
                        }
                        stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                            FileShare.ReadWrite);
                    }
                    else
                    {
                        // Keep the no-create decision adjacent to the only CreateNew
                        // call. An existing sentinel can disappear after the earlier
                        // File.Exists check; that race must never recreate it.
                        if (!allowCreate)
                        {
                            failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                            return false;
                        }
                        try
                        {
                            stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
                                FileShare.ReadWrite);
                        }
                        catch (IOException)
                        {
                            // A cooperating process may have created the sentinel after
                            // our existence check. Reopen only after checking its type.
                            if (attempt == 0 && (File.Exists(path) || Directory.Exists(path)))
                                continue;
                            throw;
                        }
                    }

                    // Recheck after open to reject a path replaced by a link or special
                    // file between the preflight and the handle acquisition.
                    if (!IsSafeExistingFile(path) || !stream.CanSeek)
                    {
                        stream.Dispose();
                        stream = null;
                        failure = CheckpointPublicationFailure.PathRejected;
                        return false;
                    }
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }
                catch (Exception ex) when (IsLockUnavailableException(ex))
                {
                    if (stream != null)
                    {
                        try { stream.Dispose(); }
                        catch (Exception) { }
                        stream = null;
                    }
                    failure = IsDarwinOpenContention(ex)
                        ? CheckpointPublicationFailure.PublicationBusy
                        : CheckpointPublicationFailure.PublicationLockUnavailable;
                    return false;
                }
                catch (Exception)
                {
                    if (stream != null)
                    {
                        try { stream.Dispose(); }
                        catch (Exception) { }
                        stream = null;
                    }
                    failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                    return false;
                }
            }

            failure = CheckpointPublicationFailure.PublicationLockUnavailable;
            return false;
        }

        private static bool IsSafeExistingFile(string path)
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                FileAttributes.Device)) == 0;
        }

        private static bool TryNormalizeRoot(string path, out string normalized)
        {
            normalized = null;
            try
            {
                if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return false;
                string fullPath = Path.GetFullPath(path);
                string volumeRoot = Path.GetPathRoot(fullPath);
                if (string.IsNullOrEmpty(volumeRoot)) return false;
                while (fullPath.Length > volumeRoot.Length &&
                    (fullPath[fullPath.Length - 1] == Path.DirectorySeparatorChar ||
                     fullPath[fullPath.Length - 1] == Path.AltDirectorySeparatorChar))
                {
                    fullPath = fullPath.Substring(0, fullPath.Length - 1);
                }
                normalized = fullPath;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsLockUnavailableException(Exception exception)
        {
            return exception is PlatformNotSupportedException ||
                exception is NotSupportedException ||
                exception is UnauthorizedAccessException ||
                exception is ArgumentException ||
                exception is IOException ||
                exception is System.Security.SecurityException;
        }

        private static bool DetectDarwin()
        {
            PlatformID platform = Environment.OSVersion.Platform;
            if (platform == PlatformID.MacOSX) return true;
            if (platform != PlatformID.Unix) return false;

            // net46/Unity Mono does not consistently expose RuntimeInformation and
            // may report macOS as Unix, so identify Darwin with the portable uname
            // entry point. The output buffer is deliberately larger than utsname.
            try
            {
                var name = new byte[8192];
                if (Uname(name) != 0) return false;
                int length = Array.IndexOf(name, (byte)0);
                if (length < 0) return false;
                return string.Equals(Encoding.ASCII.GetString(name, 0, length),
                    "Darwin", StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryAcquireDarwinFlock(SafeFileHandle handle,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.PublicationLockUnavailable;
            try
            {
                // FileStream(FileShare.ReadWrite) may already hold a shared flock
                // on Darwin. Flock explicitly permits upgrading that same descriptor
                // to an exclusive nonblocking lock and interoperates with lockf/fcntl.
                if (DarwinFlock(handle,
                        DarwinLockExclusive | DarwinLockNonBlocking) == 0)
                {
                    failure = CheckpointPublicationFailure.None;
                    return true;
                }

                int error = Marshal.GetLastWin32Error();
                failure = IsDarwinContentionError(error)
                    ? CheckpointPublicationFailure.PublicationBusy
                    : CheckpointPublicationFailure.PublicationLockUnavailable;
                return false;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.PublicationLockUnavailable;
                return false;
            }
        }

        private static void TryReleaseDarwinFlock(SafeFileHandle handle)
        {
            try { DarwinFlock(handle, DarwinLockUnlock); }
            catch (Exception) { }
        }

        private static bool IsDarwinContentionError(int error)
        {
            return error == DarwinWouldBlock;
        }

        private static bool IsDarwinOpenContention(Exception exception)
        {
            // .NET reports an implicit FileStream shared-flock refusal as an
            // IOException whose HResult is the raw Darwin EWOULDBLOCK value.
            return IsDarwin && exception is IOException &&
                exception.HResult == DarwinWouldBlock;
        }

        [DllImport("libc", EntryPoint = "uname", SetLastError = true)]
        private static extern int Uname([Out] byte[] name);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int DarwinFlock(SafeFileHandle handle, int operation);

        private static void ReleaseProcessGate(string rootKey)
        {
            lock (GateLock) ActiveRoots.Remove(rootKey);
        }
    }
}
