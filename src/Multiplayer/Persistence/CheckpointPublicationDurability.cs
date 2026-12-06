using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Platform primitives for ordered publication of checkpoint bytes and names.
    /// A failed rename/sync is uncertain: callers must keep the publication journal.
    /// </summary>
    internal static class CheckpointPublicationDurability
    {
        private enum PlatformKind { Unsupported, Windows, Darwin, Linux }

        private const int MoveFileReplaceExisting = 0x1;
        private const int MoveFileWriteThrough = 0x8;
        private const uint RenameNoReplace = 0x1;
        private const uint DarwinRenameExclusive = 0x4;
        private const int AtCurrentWorkingDirectory = -100;
        private const int DarwinFullSync = 51;
        private const int InterruptedSystemCall = 4;
        private const int ReadOnlyOpen = 0;
        private const int FileReadAttributes = 0x80;
        private const int FileShareAll = 0x7;
        private const int OpenExisting = 3;
        private const int FileFlagBackupSemantics = 0x02000000;
        private const string DirectoryMarkerNamespacePrefix = ".checkpoint-durable-";
        internal const byte DirectoryMarkerVersion = 1;
        private const string DirectoryMarkerVersionSuffix = ".v1";
        private static readonly byte[] DirectoryMarkerMagic = { (byte)'G', (byte)'K', (byte)'D', (byte)'M' };

        private static readonly PlatformKind Platform = DetectPlatform();

        /// <summary>
        /// Content evidence captured for one existing managed directory. This
        /// is not lease, freshness, or admission authority. The caller binds it
        /// to its own original path/lease and rechecks it after callback work.
        /// </summary>
        internal sealed class ExistingDirectoryReadOnlyEvidence
        {
            private readonly string path;
            private readonly bool hasWindowsIdentity;
            private readonly uint volumeSerialNumber;
            private readonly uint fileIndexHigh;
            private readonly uint fileIndexLow;
            private readonly byte[] expectedMarkerBytes;

            internal ExistingDirectoryReadOnlyEvidence(string ownedPath,
                bool ownedHasWindowsIdentity, uint ownedVolumeSerialNumber,
                uint ownedFileIndexHigh, uint ownedFileIndexLow,
                byte[] ownedExpectedMarkerBytes)
            {
                path = ownedPath;
                hasWindowsIdentity = ownedHasWindowsIdentity;
                volumeSerialNumber = ownedVolumeSerialNumber;
                fileIndexHigh = ownedFileIndexHigh;
                fileIndexLow = ownedFileIndexLow;
                expectedMarkerBytes = ownedExpectedMarkerBytes == null
                    ? null : (byte[])ownedExpectedMarkerBytes.Clone();
            }

            internal string Path => path;
            internal bool HasWindowsIdentity => hasWindowsIdentity;
            internal uint VolumeSerialNumber => volumeSerialNumber;
            internal uint FileIndexHigh => fileIndexHigh;
            internal uint FileIndexLow => fileIndexLow;
            internal byte[] CopyExpectedMarkerBytes()
                => expectedMarkerBytes == null ? null : (byte[])expectedMarkerBytes.Clone();
        }

#if CHECKPOINT_DURABILITY_TEST_SEAM
        // Compiled only by the portable test harness. Production builds have no
        // callback path inside the durable rename sequence.
        internal static Action<string> OperationObserverForTesting;
        // Models the Windows directory marker contract in portable source
        // fixtures. The test callback receives (directory, exact marker path,
        // createIfMissing); production always uses the filesystem identity API.
        internal static Func<string, string, bool, bool> DirectoryMarkerForTesting;
#endif

        /// <summary>
        /// Pushes managed writer buffers, then requests the strongest supported file
        /// synchronization primitive for the current platform. Unknown platforms and
        /// failed native calls are refused; there is no Flush(true)-only fallback.
        /// </summary>
        internal static void FlushFile(Stream stream)
        {
            FileStream file = stream as FileStream;
            if (file == null || !file.CanWrite)
                throw new IOException("Durable publication requires a writable FileStream.");

            file.Flush();
            switch (Platform)
            {
                case PlatformKind.Windows:
                    if (!FlushFileBuffers(file.SafeFileHandle))
                        throw NativeFailure("FlushFileBuffers failed for a publication file.");
                    break;
                case PlatformKind.Darwin:
                    RetryFsync(file.SafeFileHandle);
                    RetryDarwinFullSync(file.SafeFileHandle);
                    break;
                case PlatformKind.Linux:
                    RetryFsync(file.SafeFileHandle);
                    break;
                default:
                    throw new PlatformNotSupportedException(
                        "Checkpoint publication durability is unsupported on this platform.");
            }
        }

        /// <summary>
        /// Atomically installs a new name without replacing any existing artifact.
        /// Same-volume is required; there is no copy/delete fallback. POSIX paths
        /// sync both changed parent directories after the rename.
        /// </summary>
        internal static void MoveNoReplace(string source, string destination)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(destination))
                throw new ArgumentException("Durable rename paths are required.");
            NotifyWrite(source, destination);
            try { MoveNoReplaceCore(source, destination); }
            finally { NotifyWrite(source, destination); }
        }

        /// <summary>
        /// Called with both paths before and after every durable rename or
        /// replacement, so the mod can forget cached checks of those files
        /// (PersistenceHotPathCache). Unset in the harnesses.
        /// </summary>
        internal static Action<string> WriteObserver { get; set; }

        private static void NotifyWrite(string source, string destination)
        {
            Action<string> observer = WriteObserver;
            if (observer == null) return;
            try { observer(source); }
            catch (Exception) { }
            try { observer(destination); }
            catch (Exception) { }
        }

        private static void MoveNoReplaceCore(string source, string destination)
        {
            switch (Platform)
            {
                case PlatformKind.Windows:
                    MoveOnWindows(source, destination, 0);
                    NotifyOperationForTesting("name-change-complete");
                    return;
                case PlatformKind.Darwin:
                    CheckNativeResult(DarwinRenameExclusiveCall(source, destination,
                        DarwinRenameExclusive), "renamex_np(RENAME_EXCL) failed.");
                    NotifyOperationForTesting("name-change-complete");
                    FlushChangedDirectories(source, destination);
                    return;
                case PlatformKind.Linux:
                    CheckNativeResult(LinuxRenameNoReplace(source, destination),
                        "renameat2(RENAME_NOREPLACE) failed.");
                    NotifyOperationForTesting("name-change-complete");
                    FlushChangedDirectories(source, destination);
                    return;
                default:
                    throw new PlatformNotSupportedException(
                        "Durable rename is unsupported on this platform.");
            }
        }

        /// <summary>
        /// Atomically replaces an existing file name without removing the target
        /// first. This preserves readers' old open handles and keeps the canonical
        /// name continuously present. The source must be a same-volume sibling.
        /// </summary>
        internal static void Replace(string source, string destination)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(destination))
                throw new ArgumentException("Durable replacement paths are required.");
            NotifyWrite(source, destination);
            try { ReplaceCore(source, destination); }
            finally { NotifyWrite(source, destination); }
        }

        private static void ReplaceCore(string source, string destination)
        {
            switch (Platform)
            {
                case PlatformKind.Windows:
                    MoveOnWindows(source, destination, MoveFileReplaceExisting);
                    NotifyOperationForTesting("name-change-complete");
                    return;
                case PlatformKind.Darwin:
                case PlatformKind.Linux:
                    CheckNativeResult(PosixRename(source, destination),
                        "Atomic POSIX rename replacement failed.");
                    NotifyOperationForTesting("name-change-complete");
                    FlushChangedDirectories(source, destination);
                    return;
                default:
                    throw new PlatformNotSupportedException(
                        "Durable replacement is unsupported on this platform.");
            }
        }

        /// <summary>
        /// Creates only the requested directory, whose parent must already exist.
        /// POSIX persists the entry by syncing its parent. Windows installs an empty
        /// sibling directory with a write-through rename rather than claiming a
        /// directory FlushFileBuffers call is a directory sync.
        /// </summary>
        internal static void CreateDirectory(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("A managed publication directory is required.");
            string parent = Path.GetDirectoryName(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                throw new DirectoryNotFoundException(
                    "Checkpoint publication will not create arbitrary parent directories.");

            if (Directory.Exists(path))
            {
#if CHECKPOINT_DURABILITY_TEST_SEAM
                if (DirectoryMarkerForTesting != null)
                {
                    if (!DirectoryMarkerForTesting(path, WindowsDirectoryMarkerPath(path), false))
                        throw new IOException("The test Windows directory marker did not verify.");
                    return;
                }
#endif
                if (Platform == PlatformKind.Darwin || Platform == PlatformKind.Linux)
                    FlushDirectory(parent);
                else if (Platform == PlatformKind.Windows)
                {
                    if (!HasMatchingWindowsDirectoryMarker(path))
                        throw new IOException("The existing checkpoint directory has no matching durable initialization marker.");
                }
                else
                    throw new PlatformNotSupportedException(
                        "Durable directory creation is unsupported on this platform.");
                return;
            }

            if (Platform == PlatformKind.Windows)
            {
                string temporary = path + ".directory-" + Guid.NewGuid().ToString("N");
                if (!CreateDirectoryW(temporary, IntPtr.Zero))
                    throw NativeFailure("Could not exclusively create a checkpoint directory sibling.");
                if (!TryGetWindowsDirectoryIdentity(temporary, out WindowsDirectoryIdentity temporaryIdentity))
                    throw new IOException("Could not identify the exclusively created checkpoint directory.");
                if (PathEntryExists(WindowsDirectoryMarkerPath(path)))
                {
                    TryDeleteTemporaryDirectory(temporary, temporaryIdentity);
                    throw new IOException("A checkpoint directory initialization marker already exists; refusing to replace it.");
                }
                try
                {
                    MoveNoReplace(temporary, path);
                    WriteWindowsDirectoryMarker(path);
                }
                catch
                {
                    TryDeleteTemporaryDirectory(temporary, temporaryIdentity);
                    throw;
                }
                return;
            }

            if (Platform != PlatformKind.Darwin && Platform != PlatformKind.Linux)
                throw new PlatformNotSupportedException(
                    "Durable directory creation is unsupported on this platform.");

            Directory.CreateDirectory(path);
            FlushDirectory(path);
            FlushDirectory(parent);
#if CHECKPOINT_DURABILITY_TEST_SEAM
            if (DirectoryMarkerForTesting != null &&
                !DirectoryMarkerForTesting(path, WindowsDirectoryMarkerPath(path), true))
                throw new IOException("The test Windows directory marker could not be installed.");
#endif
        }

        /// <summary>
        /// Validates the durability evidence for a managed directory that already
        /// exists. On Windows this requires the identity-bound marker written only
        /// after a successful write-through directory rename. POSIX persists the
        /// existing name by syncing its parent.
        /// </summary>
        internal static bool ValidateExistingDirectory(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
            if (Platform == PlatformKind.Windows)
                return HasMatchingWindowsDirectoryMarker(path);
#if CHECKPOINT_DURABILITY_TEST_SEAM
            if (DirectoryMarkerForTesting != null)
                return DirectoryMarkerForTesting(path, WindowsDirectoryMarkerPath(path), false);
#endif
            if (Platform == PlatformKind.Darwin || Platform == PlatformKind.Linux)
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(parent)) return false;
                FlushDirectory(parent);
                return true;
            }
            throw new PlatformNotSupportedException(
                "Durable directory validation is unsupported on this platform.");
        }

        /// <summary>
        /// Checks content and path type for a directory without syncing its
        /// parent. Callers must bind this result to their own already-admitted
        /// lease and repeat their custody fence after any test seam callback.
        /// Windows still requires its identity-bound marker.
        /// </summary>
        internal static bool ValidateExistingDirectoryReadOnly(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                if (Platform == PlatformKind.Windows)
                    return HasMatchingWindowsDirectoryMarker(path);
#if CHECKPOINT_DURABILITY_TEST_SEAM
                if (DirectoryMarkerForTesting != null)
                    return DirectoryMarkerForTesting(path, WindowsDirectoryMarkerPath(path), false);
#endif
                return Platform == PlatformKind.Darwin || Platform == PlatformKind.Linux;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Captures callback-free content facts for a known existing managed
        /// directory. It never creates, repairs, syncs, or grants admission.
        /// Windows evidence retains the original directory identity and exact
        /// marker bytes so a later callback-free check can reject replacement.
        /// POSIX exposes only the supported-platform and directory-type facts;
        /// portable marker behavior remains modeled by the caller's earlier
        /// callback-capable seam.
        /// </summary>
        internal static bool TryCaptureExistingDirectoryReadOnlyEvidence(
            string path, out ExistingDirectoryReadOnlyEvidence evidence)
        {
            evidence = null;
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                string fullPath = Path.GetFullPath(path);
                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                if (Platform == PlatformKind.Windows)
                {
                    if (!TryGetWindowsDirectoryIdentity(fullPath,
                            out WindowsDirectoryIdentity identity)) return false;
                    byte[] expectedMarkerBytes = EncodeDirectoryMarker(fullPath, identity);
                    if (!HasMatchingWindowsDirectoryMarker(fullPath, identity,
                            expectedMarkerBytes)) return false;
                    evidence = new ExistingDirectoryReadOnlyEvidence(fullPath,
                        true, identity.VolumeSerialNumber, identity.FileIndexHigh,
                        identity.FileIndexLow, expectedMarkerBytes);
                    return true;
                }
                if (Platform != PlatformKind.Darwin && Platform != PlatformKind.Linux)
                    return false;
                evidence = new ExistingDirectoryReadOnlyEvidence(fullPath,
                    false, 0, 0, 0, null);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Revalidates captured directory facts with direct filesystem calls
        /// only. This method does not invoke DirectoryMarkerForTesting or any
        /// caller delegate and does not perform durability work.
        /// </summary>
        internal static bool VerifyExistingDirectoryReadOnlyEvidence(
            ExistingDirectoryReadOnlyEvidence evidence)
        {
            if (evidence == null) return false;
            try
            {
                string fullPath = Path.GetFullPath(evidence.Path);
                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                if (evidence.HasWindowsIdentity)
                {
                    var expectedIdentity = new WindowsDirectoryIdentity(
                        evidence.VolumeSerialNumber, evidence.FileIndexHigh,
                        evidence.FileIndexLow);
                    byte[] expectedMarkerBytes = evidence.CopyExpectedMarkerBytes();
                    return Platform == PlatformKind.Windows &&
                        TryGetWindowsDirectoryIdentity(fullPath,
                            out WindowsDirectoryIdentity currentIdentity) &&
                        currentIdentity.Equals(expectedIdentity) &&
                        HasMatchingWindowsDirectoryMarker(fullPath,
                            expectedIdentity, expectedMarkerBytes);
                }
                return !evidence.HasWindowsIdentity &&
                    (Platform == PlatformKind.Darwin || Platform == PlatformKind.Linux);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Reserves the full local directory-initialization marker namespace from
        /// APIs that move root-level artifacts. Prefix matching also protects
        /// unknown, malformed, and future marker versions without parsing them.
        /// </summary>
        internal static bool IsReservedDirectoryMarkerFileName(string fileName)
            => !string.IsNullOrEmpty(fileName) &&
                fileName.StartsWith(DirectoryMarkerNamespacePrefix,
                    StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Accepts only the exact sibling marker for this directory, after the
        /// marker has been checked against that directory's current filesystem
        /// identity. Unknown marker names remain ambiguous.
        /// </summary>
        internal static bool IsExpectedDirectoryMarkerEntry(string directoryPath,
            string markerPath)
        {
            if (string.IsNullOrEmpty(directoryPath) || string.IsNullOrEmpty(markerPath))
                return false;
            try
            {
                string expected = WindowsDirectoryMarkerPath(directoryPath);
                StringComparison comparison = Platform == PlatformKind.Windows
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(Path.GetFullPath(markerPath), Path.GetFullPath(expected),
                        comparison) || !File.Exists(markerPath) || Directory.Exists(markerPath))
                    return false;
                FileAttributes attributes = File.GetAttributes(markerPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                if (Platform != PlatformKind.Windows)
                {
#if CHECKPOINT_DURABILITY_TEST_SEAM
                    if (DirectoryMarkerForTesting == null) return false;
#else
                    return false;
#endif
                }
                return ValidateExistingDirectory(directoryPath);
            }
            catch (Exception) { return false; }
        }

        private static void MoveOnWindows(string source, string destination, int flags)
        {
            // MOVEFILE_COPY_ALLOWED is deliberately absent. Temporary files are
            // siblings, so a cross-volume copy/delete is never an acceptable rename.
            int effectiveFlags = flags | MoveFileWriteThrough;
            if (!MoveFileExW(source, destination, effectiveFlags))
                throw NativeFailure("MoveFileExW write-through rename failed.");
        }

        private static void FlushChangedDirectories(string source, string destination)
        {
            string sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(source));
            string destinationDirectory = Path.GetDirectoryName(Path.GetFullPath(destination));
            if (string.IsNullOrEmpty(sourceDirectory) || string.IsNullOrEmpty(destinationDirectory))
                throw new IOException("A rename parent directory could not be resolved.");

            FlushDirectory(destinationDirectory);
            if (!string.Equals(sourceDirectory, destinationDirectory, StringComparison.Ordinal))
                FlushDirectory(sourceDirectory);
        }

        private static void FlushDirectory(string path)
        {
            if (Platform != PlatformKind.Darwin && Platform != PlatformKind.Linux)
                throw new PlatformNotSupportedException(
                    "POSIX directory fsync is unavailable on this platform.");

            int descriptor = OpenDirectory(Utf8Path(Path.GetFullPath(path)), ReadOnlyOpen);
            if (descriptor < 0)
                throw NativeFailure("Could not open a parent directory for fsync.");
            try
            {
                RetryFsync(descriptor);
                NotifyOperationForTesting("directory-fsync-complete");
                if (Platform == PlatformKind.Darwin)
                {
                    NotifyOperationForTesting("directory-fullfsync-start");
                    RetryDarwinFullSync(descriptor);
                    NotifyOperationForTesting("directory-fullfsync-complete");
                }
            }
            finally
            {
                CloseDescriptor(descriptor);
            }
        }

        private static void RetryFsync(SafeFileHandle handle)
        {
            if (handle == null || handle.IsInvalid || handle.IsClosed)
                throw new IOException("A valid file handle is required for fsync.");
            while (true)
            {
                if (FsyncHandle(handle) == 0) return;
                int error = Marshal.GetLastWin32Error();
                if (error == InterruptedSystemCall) continue;
                throw NativeFailure("fsync failed for a publication file.", error);
            }
        }

        private static void RetryFsync(int descriptor)
        {
            while (true)
            {
                if (FsyncDescriptor(descriptor) == 0) return;
                int error = Marshal.GetLastWin32Error();
                if (error == InterruptedSystemCall) continue;
                throw NativeFailure("fsync failed for a publication directory.", error);
            }
        }

        private static void RetryDarwinFullSync(SafeFileHandle handle)
        {
            while (true)
            {
                if (DarwinFcntl(handle, DarwinFullSync, IntPtr.Zero) == 0) return;
                int error = Marshal.GetLastWin32Error();
                if (error == InterruptedSystemCall) continue;
                throw NativeFailure("Darwin F_FULLFSYNC failed for a publication file.", error);
            }
        }

        private static void RetryDarwinFullSync(int descriptor)
        {
            while (true)
            {
                if (DarwinFcntlDescriptor(descriptor, DarwinFullSync, IntPtr.Zero) == 0) return;
                int error = Marshal.GetLastWin32Error();
                if (error == InterruptedSystemCall) continue;
                throw NativeFailure("Darwin F_FULLFSYNC failed for a publication directory.", error);
            }
        }

        private static int LinuxRenameNoReplace(string source, string destination)
            => RenameAt2(AtCurrentWorkingDirectory, Utf8Path(source),
                AtCurrentWorkingDirectory, Utf8Path(destination), RenameNoReplace);

        private static int DarwinRenameExclusiveCall(string source, string destination, uint flags)
            => RenameX(Utf8Path(source), Utf8Path(destination), flags);

        private static int PosixRename(string source, string destination)
            => Rename(Utf8Path(source), Utf8Path(destination));

        private static byte[] Utf8Path(string path)
        {
            if (path.IndexOf('\0') >= 0)
                throw new ArgumentException("A filesystem path cannot contain NUL.");
            return Encoding.UTF8.GetBytes(path + "\0");
        }

        private static PlatformKind DetectPlatform()
        {
            PlatformID platform = Environment.OSVersion.Platform;
            if (platform == PlatformID.Win32NT) return PlatformKind.Windows;
            if (platform != PlatformID.Unix && platform != PlatformID.MacOSX)
                return PlatformKind.Unsupported;

            try
            {
                var name = new byte[8192];
                if (Uname(name) != 0) return PlatformKind.Unsupported;
                int length = Array.IndexOf(name, (byte)0);
                if (length < 0) return PlatformKind.Unsupported;
                string system = Encoding.ASCII.GetString(name, 0, length);
                if (string.Equals(system, "Darwin", StringComparison.Ordinal))
                    return PlatformKind.Darwin;
                if (string.Equals(system, "Linux", StringComparison.Ordinal))
                    return PlatformKind.Linux;
            }
            catch (Exception)
            {
                return PlatformKind.Unsupported;
            }
            return PlatformKind.Unsupported;
        }

        private static void TryDeleteTemporaryDirectory(string path,
            WindowsDirectoryIdentity expectedIdentity)
        {
            try
            {
                if (Directory.Exists(path) &&
                    TryGetWindowsDirectoryIdentity(path, out WindowsDirectoryIdentity current) &&
                    current.Equals(expectedIdentity)) Directory.Delete(path);
            }
            catch (Exception) { }
        }

        private static bool HasMatchingWindowsDirectoryMarker(string directoryPath)
        {
            if (Platform != PlatformKind.Windows) return false;
            if (!TryGetWindowsDirectoryIdentity(directoryPath, out var identity)) return false;
            byte[] expected = EncodeDirectoryMarker(directoryPath, identity);
            return HasMatchingWindowsDirectoryMarker(directoryPath, identity, expected);
        }

        private static bool HasMatchingWindowsDirectoryMarker(string directoryPath,
            WindowsDirectoryIdentity expectedIdentity, byte[] expected)
        {
            if (Platform != PlatformKind.Windows || expected == null ||
                !TryGetWindowsDirectoryIdentity(directoryPath,
                    out WindowsDirectoryIdentity currentIdentity) ||
                !currentIdentity.Equals(expectedIdentity)) return false;
            string markerPath = WindowsDirectoryMarkerPath(directoryPath);
            try
            {
                if (!File.Exists(markerPath)) return false;
                FileAttributes attributes = File.GetAttributes(markerPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                if (new FileInfo(markerPath).Length != expected.Length) return false;
                using (var stream = new FileStream(markerPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read))
                {
                    byte[] actual = new byte[expected.Length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int read = stream.Read(actual, offset, actual.Length - offset);
                        if (read <= 0 || read > actual.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    for (int i = 0; i < expected.Length; i++)
                        if (actual[i] != expected[i]) return false;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool PathEntryExists(string path)
        {
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static void WriteWindowsDirectoryMarker(string directoryPath)
        {
            if (!TryGetWindowsDirectoryIdentity(directoryPath, out var identity))
                throw new IOException("Could not identify a durably published checkpoint directory.");
            string markerPath = WindowsDirectoryMarkerPath(directoryPath);
            byte[] payload = EncodeDirectoryMarker(directoryPath, identity);
            string temporary = markerPath + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None))
                {
                    stream.Write(payload, 0, payload.Length);
                    FlushFile(stream);
                }
                if (File.Exists(markerPath) || Directory.Exists(markerPath))
                {
                    if (Directory.Exists(markerPath))
                        throw new IOException("The checkpoint directory marker path is a directory.");
                    FileAttributes attributes = File.GetAttributes(markerPath);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device |
                            FileAttributes.Directory)) != 0)
                        throw new IOException("The checkpoint directory marker path is unsafe.");
                    if (!HasMatchingWindowsDirectoryMarker(directoryPath))
                        throw new IOException("A conflicting checkpoint directory marker already exists.");
                }
                else
                {
                    MoveNoReplace(temporary, markerPath);
                }
                if (!HasMatchingWindowsDirectoryMarker(directoryPath))
                    throw new IOException("The checkpoint directory durability marker did not verify.");
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception) { }
            }
        }

        private static string WindowsDirectoryMarkerPath(string directoryPath)
        {
            string fullPath = Path.GetFullPath(directoryPath);
            string parent = Path.GetDirectoryName(fullPath);
            string name = Path.GetFileName(fullPath);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name) ||
                name.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                name.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
                throw new IOException("A managed directory marker path is invalid.");
            return Path.Combine(parent, DirectoryMarkerNamespacePrefix + name +
                DirectoryMarkerVersionSuffix);
        }

        private static byte[] EncodeDirectoryMarker(string directoryPath,
            WindowsDirectoryIdentity identity)
        {
            string name = Path.GetFileName(Path.GetFullPath(directoryPath));
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            if (nameBytes.Length == 0 || nameBytes.Length > 255)
                throw new IOException("A managed directory name is outside the marker bound.");
            var payload = new byte[18 + nameBytes.Length];
            Buffer.BlockCopy(DirectoryMarkerMagic, 0, payload, 0, DirectoryMarkerMagic.Length);
            payload[4] = DirectoryMarkerVersion;
            payload[5] = (byte)nameBytes.Length;
            Buffer.BlockCopy(nameBytes, 0, payload, 6, nameBytes.Length);
            int offset = 6 + nameBytes.Length;
            WriteUInt32(payload, ref offset, identity.VolumeSerialNumber);
            WriteUInt32(payload, ref offset, identity.FileIndexHigh);
            WriteUInt32(payload, ref offset, identity.FileIndexLow);
            return payload;
        }

        private static void WriteUInt32(byte[] bytes, ref int offset, uint value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
            bytes[offset++] = (byte)(value >> 16);
            bytes[offset++] = (byte)(value >> 24);
        }

        private static bool TryGetWindowsDirectoryIdentity(string path,
            out WindowsDirectoryIdentity identity)
        {
            identity = default(WindowsDirectoryIdentity);
            if (Platform != PlatformKind.Windows) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
            }
            catch (Exception) { return false; }
            using (SafeFileHandle handle = CreateFileW(Path.GetFullPath(path),
                FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero))
            {
                if (handle == null || handle.IsInvalid ||
                    !GetFileInformationByHandle(handle, out var information)) return false;
                identity = new WindowsDirectoryIdentity(information.VolumeSerialNumber,
                    information.FileIndexHigh, information.FileIndexLow);
                return true;
            }
        }

        private struct WindowsDirectoryIdentity
        {
            internal readonly uint VolumeSerialNumber;
            internal readonly uint FileIndexHigh;
            internal readonly uint FileIndexLow;

            internal WindowsDirectoryIdentity(uint volumeSerialNumber, uint fileIndexHigh,
                uint fileIndexLow)
            {
                VolumeSerialNumber = volumeSerialNumber;
                FileIndexHigh = fileIndexHigh;
                FileIndexLow = fileIndexLow;
            }

            public override bool Equals(object other)
            {
                if (!(other is WindowsDirectoryIdentity)) return false;
                var value = (WindowsDirectoryIdentity)other;
                return VolumeSerialNumber == value.VolumeSerialNumber &&
                    FileIndexHigh == value.FileIndexHigh && FileIndexLow == value.FileIndexLow;
            }

            public override int GetHashCode()
                => unchecked((int)VolumeSerialNumber * 397 ^ (int)FileIndexHigh * 31 ^
                    (int)FileIndexLow);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileTime
        {
            internal uint Low;
            internal uint High;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowsFileInformation
        {
            internal uint FileAttributes;
            internal WindowsFileTime CreationTime;
            internal WindowsFileTime LastAccessTime;
            internal WindowsFileTime LastWriteTime;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        private static void CheckNativeResult(int result, string message)
        {
            if (result != 0) throw NativeFailure(message);
        }

        private static void NotifyOperationForTesting(string operation)
        {
#if CHECKPOINT_DURABILITY_TEST_SEAM
            OperationObserverForTesting?.Invoke(operation);
#endif
        }

        private static IOException NativeFailure(string message)
            => NativeFailure(message, Marshal.GetLastWin32Error());

        private static IOException NativeFailure(string message, int error)
            => new IOException(message + " Native error " + error + ".",
                new Win32Exception(error));

        private static void CloseDescriptor(int descriptor)
        {
            int result = Close(descriptor);
            if (result != 0)
            {
                int error = Marshal.GetLastWin32Error();
                if (error != InterruptedSystemCall)
                    throw NativeFailure("Could not close a synced directory handle.", error);
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string existingName, string newName, int flags);

        [DllImport("kernel32.dll", EntryPoint = "FlushFileBuffers", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlushFileBuffers(SafeFileHandle handle);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, int desiredAccess,
            int shareMode, IntPtr securityAttributes, int creationDisposition,
            int flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle,
            out WindowsFileInformation information);

        [DllImport("libc", EntryPoint = "uname", SetLastError = true)]
        private static extern int Uname([Out] byte[] name);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        private static extern int FsyncHandle(SafeFileHandle handle);

        [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
        private static extern int FsyncDescriptor(int descriptor);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int DarwinFcntl(SafeFileHandle handle, int command, IntPtr argument);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int DarwinFcntlDescriptor(int descriptor, int command,
            IntPtr argument);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int OpenDirectory(byte[] path, int flags);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int Close(int descriptor);

        [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
        private static extern int RenameAt2(int oldDirectory, byte[] oldPath,
            int newDirectory, byte[] newPath, uint flags);

        [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
        private static extern int RenameX(byte[] oldPath, byte[] newPath, uint flags);

        [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
        private static extern int Rename(byte[] oldPath, byte[] newPath);
    }
}
