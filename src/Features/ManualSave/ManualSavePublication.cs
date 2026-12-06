using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Persistent admission sidecars for newly-created manual saves. Older saves
    /// have no publication sidecars and remain visible; a save with any new
    /// sidecar is visible only after its exact pending record has a matching
    /// completion receipt.
    /// </summary>
    internal sealed class ManualSavePublication
    {
        private const string PendingSuffix = ".gyk-manual-publication.pending";
        private const string ReceiptSuffix = ".gyk-manual-publication.receipt";
        private const string TemporarySuffix = ".gyk-manual-publication.tmp";
        private const string Magic = "GYKMP-MANUAL-PUBLICATION";
        private const string Version = "1";
        private const int MaximumRecordBytes = 160;
        private const int TokenBytes = 16;
        private static readonly Encoding RecordEncoding = new UTF8Encoding(false, true);

        private readonly string token;
        private readonly string pendingPath;
        private readonly string receiptPath;
        private readonly string temporaryPath;
        private readonly byte[] pendingRecord;
        private readonly byte[] completionRecord;

        private ManualSavePublication(string folder, string basename, string token)
        {
            this.token = token;
            pendingPath = Path.Combine(folder, basename + PendingSuffix);
            receiptPath = Path.Combine(folder, basename + ReceiptSuffix);
            temporaryPath = Path.Combine(folder, basename + TemporarySuffix);
            pendingRecord = EncodeRecord("PENDING", basename, token);
            completionRecord = EncodeRecord("COMPLETE", basename, token);
        }

        internal string OperationToken => token;
        internal string PendingPath => pendingPath;
        internal string ReceiptPath => receiptPath;
        internal string TemporaryPath => temporaryPath;

        /// <summary>
        /// Exclusively creates and flushes the pending record for one exact
        /// allocator-generated filename. No existing sidecar is replaced.
        /// </summary>
        internal static ManualSavePublication CreatePending(string nativeSaveFolder,
            string exactBasename)
        {
            string folder = NormalizeAndValidateFolder(nativeSaveFolder);
            if (!IsManagedManualBasename(exactBasename))
                throw new ArgumentException("The manual save basename is not a generated solo or co-op slot.",
                    nameof(exactBasename));

            string token = CreateToken();
            var publication = new ManualSavePublication(folder, exactBasename, token);
            if (!publication.IsPathMissing(publication.pendingPath) ||
                !publication.IsPathMissing(publication.receiptPath) ||
                !publication.IsPathMissing(publication.temporaryPath))
            {
                throw new IOException("A manual save publication sidecar already occupies the reserved slot.");
            }

            using (var stream = new FileStream(publication.pendingPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, MaximumRecordBytes, FileOptions.WriteThrough))
            {
                stream.Write(publication.pendingRecord, 0, publication.pendingRecord.Length);
                stream.Flush(true);
            }

            return publication;
        }

        /// <summary>
        /// Checks that this operation still owns its exact pending bytes and
        /// that neither a receipt nor a partial receipt temp has appeared.
        /// </summary>
        internal bool HasValidPendingMarker()
        {
            return TryReadExactFile(pendingPath, pendingRecord) &&
                HasClearCompletionTargets();
        }

        internal bool HasClearCompletionTargets()
        {
            return IsPathMissing(receiptPath) && IsPathMissing(temporaryPath);
        }

        /// <summary>
        /// Publishes the completion receipt only after the coordinator has
        /// revalidated the actor, callback, native output, and notices. A
        /// failed temp write or promotion is deliberately left in place so the
        /// slot remains hidden and its bytes are not silently cleaned up.
        /// </summary>
        internal bool TryPublishCompletion(out string error)
        {
            error = null;
            try
            {
                if (!TryReadExactFile(pendingPath, pendingRecord))
                {
                    error = "The pending publication marker is missing, locked, replaced, or corrupt.";
                    return false;
                }
                if (!IsPathMissing(receiptPath) || !IsPathMissing(temporaryPath))
                {
                    error = "A completion receipt or receipt temp already occupies the reserved slot.";
                    return false;
                }

                using (var stream = new FileStream(temporaryPath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, MaximumRecordBytes, FileOptions.WriteThrough))
                {
                    stream.Write(completionRecord, 0, completionRecord.Length);
                    stream.Flush(true);
                }

                if (!TryReadExactFile(pendingPath, pendingRecord))
                {
                    error = "The pending publication marker changed before receipt promotion.";
                    return false;
                }
                if (!TryReadExactFile(temporaryPath, completionRecord))
                {
                    error = "The exclusive completion receipt temp changed before promotion.";
                    return false;
                }
                if (!IsPathMissing(receiptPath))
                {
                    error = "A completion receipt appeared before receipt promotion.";
                    return false;
                }

                // File.Move is a same-directory rename and the two-argument
                // API refuses to replace an existing destination. A successful
                // move is the irreversible discovery commit point; do not turn
                // it into a reported failure because a later reread is locked.
                File.Move(temporaryPath, receiptPath);
                return true;
            }
            catch (Exception ex)
            {
                error = "The manual save completion receipt could not be published: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Keeps legacy/manual metadata behavior unless at least one new
        /// publication sidecar exists. Managed saves require a valid matching
        /// pending record and receipt, with no leftover temporary receipt.
        /// </summary>
        internal static bool IsVisibleInDiscovery(string nativeSaveFolder, string basename)
        {
            if (!IsManagedManualBasename(basename))
                return true;

            string folder;
            try
            {
                folder = NormalizeAndValidateFolder(nativeSaveFolder);
                if (!Directory.Exists(folder)) return false;
            }
            catch
            {
                return false;
            }

            var probe = new ManualSavePublication(folder, basename, string.Empty);
            PathState pendingState = InspectPath(probe.pendingPath);
            PathState receiptState = InspectPath(probe.receiptPath);
            PathState temporaryState = InspectPath(probe.temporaryPath);

            if (pendingState == PathState.Error || receiptState == PathState.Error ||
                temporaryState == PathState.Error)
                return false;

            if (pendingState == PathState.Missing && receiptState == PathState.Missing &&
                temporaryState == PathState.Missing)
                return true;

            if (pendingState != PathState.File || receiptState != PathState.File ||
                temporaryState != PathState.Missing)
                return false;

            try
            {
                string pendingToken;
                string receiptToken;
                if (!TryReadRecord(probe.pendingPath, "PENDING", basename, out pendingToken) ||
                    !TryReadRecord(probe.receiptPath, "COMPLETE", basename, out receiptToken))
                    return false;

                return string.Equals(pendingToken, receiptToken, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Checks the read-only admission boundary immediately before a native
        /// load. Discovery intentionally remains metadata-only; this separate
        /// predicate additionally requires an existing, nonempty, readable
        /// payload for the exact safe slot basename. One byte is read only to
        /// establish current availability, not to validate or retain the save.
        /// </summary>
        internal static bool IsLoadableForNativeLoad(string nativeSaveFolder,
            string basename)
        {
            if (!IsSafeLoadBasename(basename) ||
                CheckpointNativeMaterializationStore.MustUseMaterializationIndex(basename))
                return false;

            string folder;
            try
            {
                folder = NormalizeAndValidateFolder(nativeSaveFolder);
                if (!IsSafeLoadFolder(folder) ||
                    !IsVisibleInDiscovery(folder, basename))
                    return false;
            }
            catch
            {
                return false;
            }

            string dataPath;
            try
            {
                dataPath = Path.GetFullPath(Path.Combine(folder, basename + ".dat"));
                string parent = Path.GetDirectoryName(dataPath);
                string expectedParent = folder.TrimEnd(Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
                string actualParent = (parent ?? string.Empty).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                StringComparison pathComparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                if (!string.Equals(actualParent, expectedParent, pathComparison))
                    return false;
            }
            catch
            {
                return false;
            }

            if (!IsReadableNonemptyPayload(dataPath))
                return false;

            // Sidecars and the selected folder may have changed while the
            // payload probe ran. Recheck admission after the filesystem read;
            // this remains a bounded observation, not a lock or custody claim.
            try
            {
                return IsSafeLoadFolder(folder) &&
                    IsVisibleInDiscovery(folder, basename);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSafeLoadBasename(string basename)
        {
            if (string.IsNullOrWhiteSpace(basename) || basename == "." || basename == ".." ||
                basename[basename.Length - 1] == '.' || basename[basename.Length - 1] == ' ')
                return false;

            try
            {
                if (Path.IsPathRooted(basename) ||
                    !string.Equals(Path.GetFileName(basename), basename,
                        StringComparison.Ordinal) ||
                    basename.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0)
                    return false;

                foreach (char invalidCharacter in Path.GetInvalidFileNameChars())
                    if (basename.IndexOf(invalidCharacter) >= 0)
                        return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSafeLoadFolder(string folder)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return false;

                FileAttributes attributes = System.IO.File.GetAttributes(folder);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsReadableNonemptyPayload(string dataPath)
        {
            try
            {
                FileAttributes attributes = System.IO.File.GetAttributes(dataPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return false;

                var payload = new FileInfo(dataPath);
                payload.Refresh();
                // Check length before opening: on Linux a FIFO reports zero and
                // opening it for reading could wait forever for a writer.
                if (!payload.Exists || payload.Length <= 0)
                    return false;

                using (var stream = new FileStream(dataPath, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
                {
                    if (stream.Length <= 0 || stream.ReadByte() < 0)
                        return false;
                }

                attributes = System.IO.File.GetAttributes(dataPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return false;

                payload.Refresh();
                return payload.Exists && payload.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns a fresh list for the native read callback. The source list
        /// and its slot records are never changed; visible records retain their
        /// identity and order. A null native result remains null.
        /// </summary>
        internal static List<SaveSlotData> FilterSlotsForDiscovery(
            IList<SaveSlotData> nativeSlots, string nativeSaveFolder)
        {
            if (nativeSlots == null) return null;

            var visible = new List<SaveSlotData>(nativeSlots.Count);
            foreach (SaveSlotData slot in nativeSlots)
            {
                if (slot == null || IsVisibleInDiscovery(nativeSaveFolder,
                    slot.filename_no_extension))
                    visible.Add(slot);
            }
            return visible;
        }

        private bool IsPathMissing(string path)
        {
            return InspectPath(path) == PathState.Missing;
        }

        private static bool TryReadRecord(string path, string expectedState,
            string expectedBasename, out string operationToken)
        {
            operationToken = null;
            if (InspectPath(path) != PathState.File) return false;
            byte[] bytes;
            if (!TryReadBounded(path, out bytes) || InspectPath(path) != PathState.File)
                return false;

            string text;
            try { text = RecordEncoding.GetString(bytes); }
            catch (DecoderFallbackException) { return false; }

            string[] lines = text.Split('\n');
            if (lines.Length != 6 || lines[5].Length != 0 ||
                !string.Equals(lines[0], Magic, StringComparison.Ordinal) ||
                !string.Equals(lines[1], Version, StringComparison.Ordinal) ||
                !string.Equals(lines[2], expectedState, StringComparison.Ordinal) ||
                !string.Equals(lines[3], expectedBasename, StringComparison.Ordinal) ||
                !IsValidToken(lines[4]))
                return false;

            operationToken = lines[4];
            return true;
        }

        private static bool TryReadBounded(string path, out byte[] bytes)
        {
            bytes = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.None, MaximumRecordBytes, FileOptions.SequentialScan))
                {
                    if (stream.Length <= 0 || stream.Length > MaximumRecordBytes) return false;
                    var buffer = new byte[checked((int)stream.Length)];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = buffer;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private bool TryReadExactFile(string path, byte[] expected)
        {
            if (InspectPath(path) != PathState.File) return false;
            byte[] actual;
            return TryReadBounded(path, out actual) &&
                InspectPath(path) == PathState.File && BytesEqual(expected, actual);
        }

        private static PathState InspectPath(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                    return PathState.Invalid;
                return PathState.File;
            }
            catch (FileNotFoundException) { return PathState.Missing; }
            catch (DirectoryNotFoundException) { return PathState.Missing; }
            catch { return PathState.Error; }
        }

        private static string NormalizeAndValidateFolder(string nativeSaveFolder)
        {
            if (string.IsNullOrWhiteSpace(nativeSaveFolder) || !Path.IsPathRooted(nativeSaveFolder))
                throw new ArgumentException("The native save folder must be a rooted path.",
                    nameof(nativeSaveFolder));

            string folder = Path.GetFullPath(nativeSaveFolder);
            string root = Path.GetPathRoot(folder);
            string normalizedFolder = folder.TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string normalizedRoot = (root ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(normalizedFolder, normalizedRoot, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The filesystem root cannot be used as a native save folder.",
                    nameof(nativeSaveFolder));
            return folder;
        }

        internal static bool IsManagedManualBasename(string basename)
        {
            if (string.IsNullOrEmpty(basename) ||
                !string.Equals(Path.GetFileName(basename), basename, StringComparison.Ordinal) ||
                basename.IndexOf(Path.DirectorySeparatorChar) >= 0 ||
                basename.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
                return false;

            string prefix;
            if (basename.StartsWith("manual_save_", StringComparison.Ordinal))
                prefix = "manual_save_";
            else if (basename.StartsWith("coop_manual_save_", StringComparison.Ordinal))
                prefix = "coop_manual_save_";
            else
                return false;

            string digits = basename.Substring(prefix.Length);
            int number;
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
                number > 0 && string.Equals(basename,
                    prefix + number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static byte[] EncodeRecord(string state, string basename, string token)
        {
            byte[] bytes = RecordEncoding.GetBytes(
                Magic + "\n" + Version + "\n" + state + "\n" + basename + "\n" + token + "\n");
            if (bytes.Length > MaximumRecordBytes)
                throw new InvalidDataException("The manual save publication record exceeds its size bound.");
            return bytes;
        }

        private static string CreateToken()
        {
            var bytes = new byte[TokenBytes];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);

            const string hex = "0123456789abcdef";
            var token = new StringBuilder(TokenBytes * 2);
            foreach (byte value in bytes)
            {
                token.Append(hex[value >> 4]);
                token.Append(hex[value & 0x0f]);
            }
            return token.ToString();
        }

        private static bool IsValidToken(string value)
        {
            if (value == null || value.Length != TokenBytes * 2) return false;
            foreach (char character in value)
                if (!((character >= '0' && character <= '9') ||
                    (character >= 'a' && character <= 'f')))
                    return false;
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private enum PathState
        {
            Missing,
            File,
            Invalid,
            Error
        }
    }
}
