using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Durable account-local claim for one native new-campaign H1 attempt.
    /// This reserves identity and storage only; it is not a committed campaign,
    /// typed checkpoint, live-session capability, or permission to select a save.
    /// </summary>
    internal sealed class NativeBootstrapH1Namespace
    {
        private const string ClaimsDirectoryName = "native-bootstrap-h1";
        private const int MaximumClaims = 4096;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'H', (byte)'B' };
        private const byte Version = 1;

        private readonly byte[] claimBytes;

        private NativeBootstrapH1Namespace(string catalogRoot, string storeRoot,
            Guid storeId, Guid campaignId, Guid bootstrapId, Guid operationId,
            Guid stageId, ulong lobbyId, ulong sessionEpoch,
            ulong worldGenerationId, ulong loadId, ulong hostSteamId,
            ulong[] ownedRoster, byte[] ownedClaimBytes)
        {
            CatalogRoot = catalogRoot;
            StoreRoot = storeRoot;
            StoreId = storeId;
            CampaignId = campaignId;
            BootstrapId = bootstrapId;
            OperationId = operationId;
            StageId = stageId;
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            LoadId = loadId;
            HostSteamId = hostSteamId;
            acceptedRoster = (ulong[])ownedRoster.Clone();
            claimBytes = (byte[])ownedClaimBytes.Clone();
        }

        private readonly ulong[] acceptedRoster;
        internal string CatalogRoot { get; }
        internal string StoreRoot { get; }
        internal Guid StoreId { get; }
        internal Guid CampaignId { get; }
        internal Guid BootstrapId { get; }
        internal Guid OperationId { get; }
        internal Guid StageId { get; }
        internal ulong LobbyId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong WorldGenerationId { get; }
        internal ulong LoadId { get; }
        internal ulong HostSteamId { get; }

        internal bool MatchesRoster(IReadOnlyList<ulong> roster, ulong hostSteamId)
        {
            if (roster == null || hostSteamId != HostSteamId ||
                roster.Count != acceptedRoster.Length) return false;
            try
            {
                var frozen = new ulong[roster.Count];
                for (int i = 0; i < frozen.Length; i++) frozen[i] = roster[i];
                Array.Sort(frozen);
                for (int i = 0; i < frozen.Length; i++)
                    if (frozen[i] != acceptedRoster[i]) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool IsExactClaim(ICheckpointPublicationFiles files)
        {
            if (files == null) return false;
            string path = ClaimPath(CatalogRoot, CampaignId);
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path))
                    return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead ||
                        !stream.CanSeek || stream.Length != claimBytes.Length)
                        return false;
                    var actual = new byte[claimBytes.Length];
                    ReadExactly(stream, actual);
                    return BytesEqual(claimBytes, actual);
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool TryReserve(string nativeSaveFolder,
            Guid storeId, Guid campaignId, Guid bootstrapId, Guid operationId,
            Guid stageId, ulong lobbyId, ulong sessionEpoch,
            ulong worldGenerationId, ulong loadId, ulong hostSteamId,
            IReadOnlyList<ulong> acceptedRoster,
            ICheckpointPublicationFiles files, Func<bool> ownerFence,
            out NativeBootstrapH1Namespace reservation)
        {
            reservation = null;
            if (storeId == Guid.Empty || campaignId == Guid.Empty ||
                bootstrapId == Guid.Empty || operationId == Guid.Empty ||
                stageId == Guid.Empty || lobbyId == 0UL || sessionEpoch == 0UL ||
                worldGenerationId == 0UL || loadId == 0UL || hostSteamId == 0UL ||
                acceptedRoster == null || files == null || ownerFence == null ||
                !TryFence(ownerFence) ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out string catalogRoot) ||
                !TryEncodeClaim(storeId, campaignId, bootstrapId, operationId,
                    stageId, lobbyId, sessionEpoch, worldGenerationId, loadId,
                    hostSteamId, acceptedRoster, out byte[] claimBytes))
                return false;

            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                catalogRoot, storeId);
            string claimDirectory = Path.Combine(catalogRoot, ClaimsDirectoryName);
            string claimPath = ClaimPath(catalogRoot, campaignId);
            try
            {
                // The catalog itself is the only directory allowed to be created
                // outside the already-existing, captured native account folder.
                if (!EnsureDirectory(nativeSaveFolder, catalogRoot, files, ownerFence) ||
                    !TryFence(ownerFence) ||
                    !CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out CheckpointPublicationLease catalogLease, out _))
                    return false;

                using (catalogLease)
                {
                    if (!TryFence(ownerFence) ||
                        !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                            catalogRoot, out string resolvedCatalog) ||
                        !SamePath(catalogRoot, resolvedCatalog) ||
                        !EnsureDirectory(catalogRoot, claimDirectory, files, ownerFence) ||
                        !EnsureDirectory(catalogRoot,
                            Path.Combine(catalogRoot,
                                CheckpointReplicaInstallStore.ManagedDirectoryName),
                            files, ownerFence) ||
                        !TryFence(ownerFence))
                        return false;

                    string[] claims = files.ListFiles(claimDirectory);
                    if (!TryFence(ownerFence) || claims == null ||
                        claims.Length >= MaximumClaims ||
                        files.FileExists(claimPath) || files.DirectoryExists(claimPath) ||
                        Directory.Exists(storeRoot) || File.Exists(storeRoot) ||
                        !TryFence(ownerFence)) return false;

                    // Count all existing uses of this campaign and validate the
                    // store directory inventory while holding catalog -> store
                    // lock order, before reserving this new store.
                    if (!CheckpointReplicaInstallStore.TryCheckStoreBudgetForNativeBootstrap(
                            catalogRoot, storeId, campaignId, files) ||
                        !TryFence(ownerFence)) return false;

                    if (!WriteNew(files, claimPath, claimBytes, ownerFence) ||
                        !TryFence(ownerFence)) return false;

                    if (!EnsureDirectory(catalogRoot, storeRoot, files, ownerFence) ||
                        !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                            catalogRoot, out resolvedCatalog) ||
                        !SamePath(catalogRoot, resolvedCatalog) ||
                        !TryFence(ownerFence))
                        return false;
                }

                var frozenRoster = new ulong[acceptedRoster.Count];
                for (int i = 0; i < frozenRoster.Length; i++)
                    frozenRoster[i] = acceptedRoster[i];
                Array.Sort(frozenRoster);
                var candidate = new NativeBootstrapH1Namespace(catalogRoot,
                    Path.GetFullPath(storeRoot), storeId, campaignId, bootstrapId,
                    operationId, stageId, lobbyId, sessionEpoch, worldGenerationId,
                    loadId, hostSteamId, frozenRoster, claimBytes);
                if (!candidate.IsExactClaim(files) ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(
                        candidate.StoreRoot) || !TryFence(ownerFence)) return false;
                reservation = candidate;
                return true;
            }
            catch (Exception)
            {
                // The claim and any created directories are intentional durable
                // evidence. Never delete them on a failed or superseded attempt.
                reservation = null;
                return false;
            }
        }

        internal static bool TryEncodeClaim(Guid storeId, Guid campaignId,
            Guid bootstrapId, Guid operationId, Guid stageId, ulong lobbyId,
            ulong sessionEpoch, ulong worldGenerationId, ulong loadId,
            ulong hostSteamId, IReadOnlyList<ulong> acceptedRoster,
            out byte[] bytes)
        {
            bytes = null;
            if (storeId == Guid.Empty || campaignId == Guid.Empty ||
                bootstrapId == Guid.Empty || operationId == Guid.Empty ||
                stageId == Guid.Empty || lobbyId == 0UL || sessionEpoch == 0UL ||
                worldGenerationId == 0UL || loadId == 0UL || hostSteamId == 0UL ||
                acceptedRoster == null || acceptedRoster.Count < 1 ||
                acceptedRoster.Count > 4) return false;
            try
            {
                var roster = new ulong[acceptedRoster.Count];
                for (int i = 0; i < roster.Length; i++)
                {
                    roster[i] = acceptedRoster[i];
                    if (roster[i] == 0UL) return false;
                }
                Array.Sort(roster);
                bool hasHost = false;
                for (int i = 0; i < roster.Length; i++)
                {
                    if (i > 0 && roster[i - 1] == roster[i]) return false;
                    hasHost |= roster[i] == hostSteamId;
                }
                if (!hasHost || acceptedRoster.Count != roster.Length) return false;

                using (var body = new MemoryStream())
                using (var writer = new BinaryWriter(body, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    WriteGuid(writer, storeId);
                    WriteGuid(writer, campaignId);
                    WriteGuid(writer, bootstrapId);
                    WriteGuid(writer, operationId);
                    WriteGuid(writer, stageId);
                    writer.Write(lobbyId);
                    writer.Write(sessionEpoch);
                    writer.Write(worldGenerationId);
                    writer.Write(loadId);
                    writer.Write(hostSteamId);
                    writer.Write((byte)roster.Length);
                    foreach (ulong member in roster) writer.Write(member);
                    writer.Flush();
                    byte[] payload = body.ToArray();
                    byte[] digest;
                    using (SHA256 algorithm = SHA256.Create())
                        digest = algorithm.ComputeHash(payload);
                    var complete = new byte[payload.Length + digest.Length];
                    Buffer.BlockCopy(payload, 0, complete, 0, payload.Length);
                    Buffer.BlockCopy(digest, 0, complete, payload.Length, digest.Length);
                    bytes = complete;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool EnsureDirectory(string allowedParent, string path,
            ICheckpointPublicationFiles files, Func<bool> ownerFence)
        {
            if (files == null || !TryFence(ownerFence)) return false;
            try
            {
                string fullPath = Path.GetFullPath(path);
                string parent = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrEmpty(parent)) return false;
                if (!SamePath(parent, allowedParent) &&
                    !IsChildPath(allowedParent, parent)) return false;
                if (!files.DirectoryExists(fullPath))
                {
                    if (files.FileExists(fullPath) || !TryFence(ownerFence)) return false;
                    if (!files.DirectoryExists(parent) &&
                        !EnsureDirectory(allowedParent, parent, files, ownerFence)) return false;
                    if (!TryFence(ownerFence)) return false;
                    files.CreateDirectory(fullPath);
                    if (!TryFence(ownerFence)) return false;
                }
                if (!TryFence(ownerFence)) return false;
                FileAttributes attributes = File.GetAttributes(fullPath);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(fullPath) ||
                    !TryFence(ownerFence)) return false;
                return files.DirectoryExists(fullPath) && TryFence(ownerFence);
            }
            catch (Exception) { return false; }
        }

        private static bool WriteNew(ICheckpointPublicationFiles files, string path,
            byte[] payload, Func<bool> ownerFence)
        {
            if (files == null || payload == null || !TryFence(ownerFence)) return false;
            try
            {
                if (files.FileExists(path) || files.DirectoryExists(path) ||
                    !TryFence(ownerFence)) return false;
                // A file fsync alone does not make a newly-created directory
                // entry durable on POSIX. Write and fsync a same-directory
                // temporary file, then install the canonical claim with the
                // existing no-replace rename primitive, which also syncs the
                // changed parent directory.
                string pendingPath = path + ".pending-" +
                    Guid.NewGuid().ToString("N");
                using (Stream stream = files.CreateNew(pendingPath))
                {
                    if (!TryFence(ownerFence) || stream == null || !stream.CanWrite)
                        return false;
                    stream.Write(payload, 0, payload.Length);
                    if (!TryFence(ownerFence)) return false;
                    files.FlushToDisk(stream);
                    if (!TryFence(ownerFence)) return false;
                }
                if (!TryFence(ownerFence)) return false;
                files.Move(pendingPath, path);
                return TryFence(ownerFence) &&
                    TryReadExact(files, path, payload, ownerFence);
            }
            catch (Exception) { return false; }
        }

        private static bool TryReadExact(ICheckpointPublicationFiles files,
            string path, byte[] expected, Func<bool> ownerFence)
        {
            if (files == null || expected == null || !TryFence(ownerFence)) return false;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path) ||
                    !TryFence(ownerFence)) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (!TryFence(ownerFence) || stream == null || !stream.CanRead ||
                        !stream.CanSeek || stream.Length != expected.Length ||
                        !TryFence(ownerFence)) return false;
                    var actual = new byte[expected.Length];
                    ReadExactly(stream, actual);
                    return TryFence(ownerFence) && BytesEqual(expected, actual);
                }
            }
            catch (Exception) { return false; }
        }

        private static string ClaimPath(string catalogRoot, Guid campaignId) =>
            Path.Combine(Path.Combine(catalogRoot, ClaimsDirectoryName),
                campaignId.ToString("N") + ".claim");

        private static bool TryFence(Func<bool> fence)
        {
            try { return fence != null && fence(); }
            catch (Exception) { return false; }
        }

        private static bool SamePath(string left, string right) =>
            string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar),
                Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool IsChildPath(string parent, string candidate)
        {
            string root = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(candidate);
            return full.StartsWith(root, Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        private static void WriteGuid(BinaryWriter writer, Guid value) =>
            writer.Write(value.ToByteArray());

        private static void ReadExactly(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }

    /// <summary>
    /// Operation-owned adapter for each filesystem and stream edge in H1. Every
    /// storage call is fenced before and after; stream disposal still happens
    /// unconditionally even when ownership has been revoked.
    /// </summary>
    internal sealed class NativeBootstrapH1FencedFiles :
        ICheckpointPublicationFiles, ICheckpointStagingFiles
    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        internal static Action<string, string> StorageCallbackForTest;
#endif
        // Diagnostics only: how often the storage fence ran and for how long.
        internal static long FenceCheckCallCount;
        internal static long FenceCheckElapsedTicks;

        private readonly ICheckpointPublicationFiles inner;
        private readonly Func<bool> ownerFence;

        internal NativeBootstrapH1FencedFiles(ICheckpointPublicationFiles ownedInner,
            Func<bool> ownedOwnerFence)
        {
            inner = ownedInner ?? throw new ArgumentNullException(nameof(ownedInner));
            ownerFence = ownedOwnerFence ?? throw new ArgumentNullException(nameof(ownedOwnerFence));
        }

        public bool FileExists(string path) => Invoke("FileExists", path,
            () => inner.FileExists(path));
        public bool DirectoryExists(string path) => Invoke("DirectoryExists", path,
            () => inner.DirectoryExists(path));
        public Stream CreateNew(string path) => Open("CreateNew", path,
            () => inner.CreateNew(path));
        public Stream OpenRead(string path) => Open("OpenRead", path,
            () => inner.OpenRead(path));
        public void FlushToDisk(Stream stream)
        {
            Check();
            if (!(stream is FencedStream fenced))
                throw new IOException("H1 storage requires its operation-owned stream.");
            inner.FlushToDisk(fenced.Inner);
            NotifyStorageCallbackForTest("FlushToDisk", null);
            Check();
        }
        public void Replace(string source, string destination) => Mutate("Replace", destination,
            () => inner.Replace(source, destination));
        public void Move(string source, string destination) => Mutate("Move", destination,
            () => inner.Move(source, destination));
        public void MoveNoReplace(string source, string destination) => Mutate("MoveNoReplace", destination, () =>
            CheckpointPublicationDurability.MoveNoReplace(source, destination));
        public void Delete(string path) => Mutate("Delete", path, () => inner.Delete(path));
        public void CreateDirectory(string path) => Mutate("CreateDirectory", path,
            () => inner.CreateDirectory(path));
        public string[] ListFiles(string directory) => Invoke("ListFiles", directory,
            () => inner.ListFiles(directory));

        private Stream Open(string operation, string path, Func<Stream> action)
        {
            Check();
            Stream stream = action();
            if (stream == null) throw new IOException("H1 storage returned no stream.");
            try
            {
                NotifyStorageCallbackForTest(operation, path);
                Check();
                return new FencedStream(stream, Check);
            }
            catch
            {
                // OpenRead/CreateNew may invoke a callback that revokes the
                // Attempt. Do not leak the just-opened handle when the
                // post-callback fence rejects it.
                try { stream.Dispose(); }
                catch (Exception) { }
                throw;
            }
        }

        private T Invoke<T>(string operation, string path, Func<T> action)
        {
            Check();
            T result = action();
            NotifyStorageCallbackForTest(operation, path);
            Check();
            return result;
        }

        private void Mutate(string operation, string path, Action action)
        {
            Check();
            action();
            NotifyStorageCallbackForTest(operation, path);
            Check();
        }

        private static void NotifyStorageCallbackForTest(string operation, string path)
        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            StorageCallbackForTest?.Invoke(operation, path);
#endif
        }

        private void Check()
        {
            long startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (ownerFence()) return;
            }
            catch (Exception) { }
            finally
            {
                System.Threading.Interlocked.Increment(ref FenceCheckCallCount);
                System.Threading.Interlocked.Add(ref FenceCheckElapsedTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp);
            }
            throw new IOException("The native bootstrap H1 owner was revoked at a storage fence.");
        }

        private sealed class FencedStream : Stream
        {
            private readonly Stream inner;
            private readonly Action check;
            private bool disposed;

            internal FencedStream(Stream ownedInner, Action ownedCheck)
            {
                inner = ownedInner;
                check = ownedCheck;
            }

            internal Stream Inner => inner;
            public override bool CanRead
            {
                get
                {
                    if (disposed) return false;
                    check();
                    bool value = inner.CanRead;
                    check();
                    return value;
                }
            }
            public override bool CanSeek
            {
                get
                {
                    if (disposed) return false;
                    check();
                    bool value = inner.CanSeek;
                    check();
                    return value;
                }
            }
            public override bool CanWrite
            {
                get
                {
                    if (disposed) return false;
                    check();
                    bool value = inner.CanWrite;
                    check();
                    return value;
                }
            }
            public override long Length { get { check(); long v = inner.Length; check(); return v; } }
            public override long Position
            {
                get { check(); long v = inner.Position; check(); return v; }
                set { check(); inner.Position = value; check(); }
            }
            public override void Flush() { check(); inner.Flush(); check(); }
            public override int Read(byte[] buffer, int offset, int count)
            { check(); int v = inner.Read(buffer, offset, count); check(); return v; }
            public override int ReadByte() { check(); int v = inner.ReadByte(); check(); return v; }
            public override long Seek(long offset, SeekOrigin origin)
            { check(); long v = inner.Seek(offset, origin); check(); return v; }
            public override void SetLength(long value) { check(); inner.SetLength(value); check(); }
            public override void Write(byte[] buffer, int offset, int count)
            { check(); inner.Write(buffer, offset, count); check(); }
            public override void WriteByte(byte value) { check(); inner.WriteByte(value); check(); }

            protected override void Dispose(bool disposing)
            {
                if (!disposed && disposing)
                {
                    disposed = true;
                    try { inner.Dispose(); }
                    finally { check(); }
                }
                base.Dispose(disposing);
            }
        }
    }

    internal static partial class CheckpointReplicaInstallStore
    {
        /// <summary>Catalog-lock-only capacity check for an uncommitted H1 claim.</summary>
        internal static bool TryCheckStoreBudgetForNativeBootstrap(string rootPath,
            Guid storeId, Guid campaignId, ICheckpointPublicationFiles files)
        {
            return TryCheckStoreBudget(rootPath, storeId, campaignId, files,
                out CheckpointReplicaInstallFailure failure) &&
                failure == CheckpointReplicaInstallFailure.None;
        }
    }
}
