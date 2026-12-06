using System;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Features;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A bounded observation of the bytes accepted by one receive lane. This
    /// value does not establish ownership or retain native custody; callers
    /// bind it to their receive attempt and recheck it at each load boundary.
    /// </summary>
    internal sealed class ReceivedSaveContentProof
    {
        private const int HashBufferBytes = 32 * 1024;

        private ReceivedSaveContentProof(string digest, long length)
        {
            Digest = digest;
            Length = length;
        }

        internal string Digest { get; }
        internal long Length { get; }

        /// <summary>Hashes immutable completed receive bytes within the lane's size bound.</summary>
        internal static bool TryFromBytes(byte[] bytes,
            out ReceivedSaveContentProof proof)
        {
            proof = null;
            if (bytes == null || bytes.Length < 1 ||
                bytes.Length > SaveStringLanePolicy.MaxTransferBytes)
                return false;

            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] digest = sha.ComputeHash(bytes);
                    proof = new ReceivedSaveContentProof(
                        ToCanonicalDigest(digest), bytes.LongLength);
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Streams a candidate slot and accepts it only when its current .dat
        /// bytes match the digest advertised for this receive request. Length
        /// is derived from the same bounded read used to calculate the digest.
        /// </summary>
        internal static bool TryFromExpectedFile(string folder, string basename,
            string expectedDigest, out ReceivedSaveContentProof proof)
        {
            proof = null;
            if (!IsValidDigest(expectedDigest))
                return false;

            string normalizedFolder;
            string path;
            long initialLength;
            if (!TryPrepareFile(folder, basename, out normalizedFolder,
                    out path, out initialLength))
                return false;

            string actualDigest;
            long actualLength;
            if (!TryHashBoundedFile(path, initialLength, out actualDigest,
                    out actualLength) ||
                !string.Equals(actualDigest, expectedDigest,
                    StringComparison.OrdinalIgnoreCase))
                return false;

            var candidate = new ReceivedSaveContentProof(actualDigest, actualLength);
            // Recheck path, attributes, length, and publication after closing
            // the handle. This is still a bounded observation, not custody.
            if (!IsSafePublishedPayload(normalizedFolder, basename, path,
                    actualLength))
                return false;

            proof = candidate;
            return true;
        }

        /// <summary>Revalidates exact path policy and the complete current payload.</summary>
        internal bool MatchesFile(string folder, string basename)
        {
            if (!IsValidDigest(Digest))
                return false;

            string normalizedFolder;
            string path;
            long initialLength;
            if (!TryPrepareFile(folder, basename, out normalizedFolder,
                    out path, out initialLength) || initialLength != Length)
                return false;

            string actualDigest;
            long actualLength;
            return TryHashBoundedFile(path, initialLength, out actualDigest,
                    out actualLength) && actualLength == Length &&
                string.Equals(actualDigest, Digest, StringComparison.Ordinal) &&
                IsSafePublishedPayload(normalizedFolder, basename, path, Length);
        }

        /// <summary>
        /// Reads one detached candidate buffer and accepts it only when those
        /// exact bytes match this proof. The optional guard runs after path and
        /// length checks and immediately before the file is opened, so callers
        /// can revalidate a captured owner and target at the read boundary.
        /// </summary>
        internal bool TryReadMatchingBytes(string folder, string basename,
            out byte[] bytes) => TryReadMatchingBytes(folder, basename, null, out bytes);

        internal bool TryReadMatchingBytes(string folder, string basename,
            Func<bool> stillCurrent, out byte[] bytes)
        {
            bytes = null;
            if (!IsValidDigest(Digest) || Length < 1 ||
                Length > SaveStringLanePolicy.MaxTransferBytes || Length > int.MaxValue)
                return false;

            string normalizedFolder;
            string path;
            long initialLength;
            if (!TryPrepareFile(folder, basename, out normalizedFolder,
                    out path, out initialLength) || initialLength != Length)
                return false;

            try
            {
                if (stillCurrent != null && !stillCurrent())
                    return false;

                byte[] candidate = new byte[(int)Length];
                using (var stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.Read, HashBufferBytes,
                    FileOptions.SequentialScan))
                using (SHA256 sha = SHA256.Create())
                {
                    int offset = 0;
                    while (offset < candidate.Length)
                    {
                        int count = stream.Read(candidate, offset,
                            Math.Min(HashBufferBytes, candidate.Length - offset));
                        if (count <= 0)
                            return false;
                        offset += count;
                        sha.TransformBlock(candidate, offset - count, count,
                            candidate, offset - count);
                    }

                    if (stream.ReadByte() != -1)
                        return false;

                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    string actualDigest = ToCanonicalDigest(sha.Hash);
                    if (!string.Equals(actualDigest, Digest, StringComparison.Ordinal))
                        return false;
                }

                if (!IsSafePublishedPayload(normalizedFolder, basename, path, Length) ||
                    (stillCurrent != null && !stillCurrent()))
                    return false;

                bytes = candidate;
                return true;
            }
            catch
            {
                bytes = null;
                return false;
            }
        }

        private static bool TryPrepareFile(string folder, string basename,
            out string normalizedFolder, out string path, out long initialLength)
        {
            normalizedFolder = null;
            path = null;
            initialLength = 0;
            try
            {
                if (!IsSafePathShape(folder, basename, out normalizedFolder,
                        out path))
                    return false;

                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return false;

                // Check the finite length before opening. In particular this
                // rejects zero-length special files such as FIFOs without
                // blocking while trying to read them.
                var info = new FileInfo(path);
                if (!info.Exists || info.Length < 1 ||
                    info.Length > SaveStringLanePolicy.MaxTransferBytes)
                    return false;

                initialLength = info.Length;
                // Only call the existing readable/publication predicate after
                // the zero-length/special-file and size checks above.
                return ManualSavePublication.IsLoadableForNativeLoad(
                    normalizedFolder, basename);
            }
            catch
            {
                normalizedFolder = null;
                path = null;
                initialLength = 0;
                return false;
            }
        }

        private static bool IsSafePathShape(string folder, string basename,
            out string normalizedFolder, out string path)
        {
            normalizedFolder = null;
            path = null;
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(basename) ||
                basename == "." || basename == ".." ||
                basename[basename.Length - 1] == '.' || basename[basename.Length - 1] == ' ')
                return false;

            if (basename.IndexOfAny(new[]
                { '/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0' }) >= 0)
                return false;

            try
            {
                if (!Path.IsPathRooted(folder) || Path.IsPathRooted(basename) ||
                    !string.Equals(Path.GetFileName(basename), basename,
                        StringComparison.Ordinal))
                    return false;

                foreach (char invalid in Path.GetInvalidFileNameChars())
                    if (basename.IndexOf(invalid) >= 0)
                        return false;

                normalizedFolder = Path.GetFullPath(folder);
                string root = Path.GetPathRoot(normalizedFolder);
                string trimFolder = normalizedFolder.TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string trimRoot = (root ?? string.Empty).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(trimFolder, trimRoot,
                        StringComparison.OrdinalIgnoreCase))
                    return false;

                path = Path.GetFullPath(Path.Combine(normalizedFolder,
                    basename + ".dat"));
                string expectedParent = trimFolder;
                string actualParent = (Path.GetDirectoryName(path) ?? string.Empty)
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                StringComparison pathComparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(expectedParent, actualParent, pathComparison);
            }
            catch
            {
                normalizedFolder = null;
                path = null;
                return false;
            }
        }

        private static bool IsSafePublishedPayload(string folder, string basename,
            string path, long expectedLength)
        {
            try
            {
                if (!ManualSavePublication.IsLoadableForNativeLoad(folder, basename))
                    return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0)
                    return false;
                var info = new FileInfo(path);
                return info.Exists && info.Length == expectedLength &&
                    info.Length <= SaveStringLanePolicy.MaxTransferBytes;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryHashBoundedFile(string path, long initialLength,
            out string digest, out long length)
        {
            digest = null;
            length = 0;
            if (string.IsNullOrEmpty(path) || initialLength < 1 ||
                initialLength > SaveStringLanePolicy.MaxTransferBytes)
                return false;

            try
            {
                using (var stream = new FileStream(path, FileMode.Open,
                    FileAccess.Read, FileShare.Read, HashBufferBytes,
                    FileOptions.SequentialScan))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] buffer = new byte[HashBufferBytes];
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        length += count;
                        if (length > SaveStringLanePolicy.MaxTransferBytes ||
                            length > initialLength)
                            return false;

                        sha.TransformBlock(buffer, 0, count, buffer, 0);
                    }

                    if (length != initialLength)
                        return false;

                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    digest = ToCanonicalDigest(sha.Hash);
                }

                var finalInfo = new FileInfo(path);
                if (!finalInfo.Exists || finalInfo.Length != length)
                {
                    digest = null;
                    length = 0;
                    return false;
                }

                return true;
            }
            catch
            {
                digest = null;
                length = 0;
                return false;
            }
        }

        private static bool IsValidDigest(string value)
        {
            if (value == null || value.Length != 64)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (!((ch >= '0' && ch <= '9') ||
                    (ch >= 'A' && ch <= 'F') ||
                    (ch >= 'a' && ch <= 'f')))
                    return false;
            }
            return true;
        }

        private static string ToCanonicalDigest(byte[] digest) =>
            BitConverter.ToString(digest).Replace("-", string.Empty).ToLowerInvariant();
    }
}
