using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyOriginTransferFileFailure : byte
    {
        None = 0,
        Missing,
        Corrupt,
        Conflict,
        StorageFailure
    }

    /// <summary>
    /// Bound raw custody of one portable origin frame beside a checkpoint
    /// catalog. This file deliberately does not decode the frame: the transfer
    /// lane moves authenticated opaque bytes, and the world-entry newcomer
    /// reader performs canonical, campaign, head and ancestry checks before the
    /// evidence can refuse or admit anything. A same-campaign frame is never
    /// replaced by different bytes; an exact frame is idempotent.
    /// </summary>
    internal static class LegacyOriginTransferFile
    {
        internal const string DirectoryName = "legacy-origin-portable";
        internal const string FileExtension = ".origin";
        internal const int MaximumBytes = 4096;
        internal const int MaximumEntries = 256;

        internal static string DirectoryPath(string catalogRoot)
            => string.IsNullOrEmpty(catalogRoot)
                ? null : Path.Combine(catalogRoot, DirectoryName);

        internal static string PathFor(string catalogRoot, Guid campaignId)
            => string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty
                ? null : Path.Combine(DirectoryPath(catalogRoot),
                    campaignId.ToString("N") + FileExtension);

        internal static bool TryRead(string catalogRoot, Guid campaignId,
            ICheckpointPublicationFiles files, out byte[] bytes)
            => TryRead(catalogRoot, campaignId, files, out bytes,
                out LegacyOriginTransferFileFailure _);

        /// <summary>
        /// Reads one optional origin record and distinguishes a genuinely
        /// absent record from unsafe or unreadable existing storage. Callers
        /// that build a transfer offer may omit only Missing; every other
        /// failure must stop offer creation.
        /// </summary>
        internal static bool TryRead(string catalogRoot, Guid campaignId,
            ICheckpointPublicationFiles files, out byte[] bytes,
            out LegacyOriginTransferFileFailure failure)
        {
            bytes = null;
            failure = LegacyOriginTransferFileFailure.StorageFailure;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                files == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string resolved) || !SamePath(resolved, catalogRoot)) return false;
            string directory = DirectoryPath(resolved);
            string path = PathFor(resolved, campaignId);
            try
            {
                if (files.FileExists(directory))
                {
                    failure = LegacyOriginTransferFileFailure.Corrupt;
                    return false;
                }
                if (!files.DirectoryExists(directory))
                {
                    failure = PathEntryExists(directory) || files.FileExists(path)
                        ? LegacyOriginTransferFileFailure.Corrupt
                        : LegacyOriginTransferFileFailure.Missing;
                    return false;
                }
                if (!CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                        directory) || files.DirectoryExists(path))
                {
                    failure = LegacyOriginTransferFileFailure.Corrupt;
                    return false;
                }
                if (!files.FileExists(path))
                {
                    failure = PathEntryExists(path)
                        ? LegacyOriginTransferFileFailure.Corrupt
                        : LegacyOriginTransferFileFailure.Missing;
                    return false;
                }
                if (!IsManagedRegularFile(path))
                {
                    failure = LegacyOriginTransferFileFailure.Corrupt;
                    return false;
                }
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek) return false;
                    if (stream.Length < 1 || stream.Length > MaximumBytes)
                    {
                        failure = LegacyOriginTransferFileFailure.Corrupt;
                        return false;
                    }
                    var buffer = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() >= 0) return false;
                    bytes = buffer;
                    failure = LegacyOriginTransferFileFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        /// <summary>
        /// Transfer offers may omit only a truly absent origin frame. Existing
        /// corrupt, colliding, reparse-point or unreadable storage is an offer
        /// refusal, not an absent origin.
        /// </summary>
        internal static bool TryReadOptionalForOffer(string catalogRoot,
            Guid campaignId, ICheckpointPublicationFiles files, out byte[] bytes)
        {
            if (TryRead(catalogRoot, campaignId, files, out bytes,
                    out LegacyOriginTransferFileFailure failure))
                return true;
            if (failure == LegacyOriginTransferFileFailure.Missing)
            {
                bytes = null;
                return true;
            }
            bytes = null;
            return false;
        }

        internal static bool TryWrite(string catalogRoot, Guid campaignId, byte[] bytes,
            ICheckpointPublicationFiles files,
            out LegacyOriginTransferFileFailure failure)
        {
            failure = LegacyOriginTransferFileFailure.StorageFailure;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                bytes == null || bytes.Length < 1 || bytes.Length > MaximumBytes ||
                files == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string resolved) || !SamePath(resolved, catalogRoot)) return false;
            string directory = DirectoryPath(resolved);
            string path = PathFor(resolved, campaignId);
            try
            {
                if (files.FileExists(directory) || files.DirectoryExists(path))
                {
                    failure = LegacyOriginTransferFileFailure.Corrupt;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquire(resolved,
                        out CheckpointPublicationLease lease, out _)) return false;
                using (lease)
                {
                    if (!files.DirectoryExists(directory))
                    {
                        if (files.FileExists(directory))
                        {
                            failure = LegacyOriginTransferFileFailure.Corrupt;
                            return false;
                        }
                        files.CreateDirectory(directory);
                        if (!CheckpointPublicationDurability.ValidateExistingDirectory(
                                directory)) return false;
                    }
                    else if (!CheckpointPublicationDurability
                                 .ValidateExistingDirectoryReadOnly(directory))
                    {
                        failure = LegacyOriginTransferFileFailure.Corrupt;
                        return false;
                    }
                    if (files.DirectoryExists(path))
                    {
                        failure = LegacyOriginTransferFileFailure.Corrupt;
                        return false;
                    }
                    if (files.FileExists(path)) return Exact(files, path, bytes, out failure);
                    string[] names = files.ListFiles(directory);
                    if (names == null || names.Length >= MaximumEntries)
                    {
                        failure = LegacyOriginTransferFileFailure.Corrupt;
                        return false;
                    }
                    string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                    bool moved = false;
                    try
                    {
                        using (Stream stream = files.CreateNew(temporary))
                        {
                            if (stream == null || !stream.CanWrite) return false;
                            stream.Write(bytes, 0, bytes.Length);
                            files.FlushToDisk(stream);
                        }
                        try
                        {
                            files.Move(temporary, path);
                            moved = true;
                        }
                        catch (Exception)
                        {
                            if (files.FileExists(path))
                                return Exact(files, path, bytes, out failure);
                            return false;
                        }
                        if (!files.FileExists(path)) return false;
                        if (!Exact(files, path, bytes, out failure)) return false;
                        failure = LegacyOriginTransferFileFailure.None;
                        return true;
                    }
                    finally
                    {
                        if (!moved)
                        {
                            try { if (files.FileExists(temporary)) files.Delete(temporary); }
                            catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception)
            {
                failure = LegacyOriginTransferFileFailure.StorageFailure;
                return false;
            }
        }

        private static bool Exact(ICheckpointPublicationFiles files, string path,
            byte[] expected, out LegacyOriginTransferFileFailure failure)
        {
            failure = LegacyOriginTransferFileFailure.Conflict;
            if (files.DirectoryExists(path) || !files.FileExists(path) ||
                !IsManagedRegularFile(path))
            {
                failure = LegacyOriginTransferFileFailure.Corrupt;
                return false;
            }
            try
            {
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length != expected.Length) return false;
                    var buffer = new byte[expected.Length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() >= 0) return false;
                    for (int index = 0; index < buffer.Length; index++)
                        if (buffer[index] != expected[index]) return false;
                    failure = LegacyOriginTransferFileFailure.None;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool IsManagedRegularFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// File.Exists and Directory.Exists follow links and report false for
        /// dangling links and inaccessible paths. Probe attributes first and,
        /// when the target reports missing, enumerate its parent so a dangling
        /// directory entry is still treated as existing unsafe evidence. Any
        /// inspection error fails closed as an existing entry.
        /// </summary>
        private static bool PathEntryExists(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            try
            {
                File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception) { return true; }

            try
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return true;
                string target = Path.GetFullPath(path);
                string[] entries = Directory.GetFileSystemEntries(parent);
                if (entries == null) return true;
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                for (int index = 0; index < entries.Length; index++)
                    if (string.Equals(Path.GetFullPath(entries[index]), target, comparison))
                        return true;
                return false;
            }
            catch (Exception) { return true; }
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.GetFullPath(right).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }
}
