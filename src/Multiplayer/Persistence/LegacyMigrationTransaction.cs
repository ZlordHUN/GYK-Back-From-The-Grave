using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyMigrationFailure
    {
        None,
        InvalidRequest,
        SourceMissing,
        SourceUnreadable,
        SourceTooLarge,
        SourceChanged,
        ConversionFailed,
        ConvertedTooLarge,
        StageExists,
        StageWriteFailed,
        StageReopenFailed,
        StageMismatch,
        DestinationExists,
        PromotionFailed,
        DestinationMismatch,
        OwnershipChanged
    }

    /// <summary>
    /// Evidence returned by one successful legacy migration. The digests identify
    /// the exact source bytes that were read and the exact converted bytes that
    /// were promoted; they are not authority to use the destination as a
    /// checkpoint or profile without a separate verified read.
    /// </summary>
    internal sealed class LegacyMigrationResult
    {
        private readonly byte[] sourceDigest;
        private readonly byte[] convertedDigest;

        internal LegacyMigrationResult(string sourcePath, string destinationPath,
            long sourceByteLength, long convertedByteLength,
            byte[] ownedSourceDigest, byte[] ownedConvertedDigest)
        {
            SourcePath = sourcePath;
            DestinationPath = destinationPath;
            SourceByteLength = sourceByteLength;
            ConvertedByteLength = convertedByteLength;
            sourceDigest = ownedSourceDigest;
            convertedDigest = ownedConvertedDigest;
        }

        internal string SourcePath { get; }
        internal string DestinationPath { get; }
        internal long SourceByteLength { get; }
        internal long ConvertedByteLength { get; }
        internal byte[] GetSourceDigest() => (byte[])sourceDigest.Clone();
        internal byte[] GetConvertedDigest() => (byte[])convertedDigest.Clone();
    }

    /// <summary>
    /// One explicit, format-agnostic legacy migration. The caller supplies the
    /// exact source and destination paths, an optional digest pin for the source
    /// identity and a converter. The transaction:
    ///
    /// 1. reads the source within a bound and hashes those exact bytes;
    /// 2. refuses a source whose digest does not match the caller's identity pin;
    /// 3. converts an independent working copy of those bytes;
    /// 4. writes the converted bytes to a new stage file and flushes it;
    /// 5. reopens the stage and compares its exact bytes with the conversion;
    /// 6. rereads the source to prove the original was not changed meanwhile;
    /// 7. renames the verified stage to a destination that did not exist.
    ///
    /// The transaction never writes or deletes the source, and an existing
    /// destination is never overwritten. Changes made to the source during the
    /// converter callback are detected against the original private buffer. Any
    /// failure after the stage was created leaves the stage in place as evidence;
    /// a caller that wants to retry uses a new stage name. The transaction does
    /// not infer ownership from a path, filename,
    /// host, seed or inventory, and it does not authenticate the converter's
    /// semantic identity checks. A successful move is file publication, not
    /// checkpoint, character-record, grant or session authority.
    /// </summary>
    internal static class LegacyMigrationTransaction
    {
        internal const int DefaultMaximumBytes = 16 * 1024 * 1024;
        internal const int MaximumSupportedBytes = 256 * 1024 * 1024;
        internal const int DigestBytes = 32;

        internal static bool TryMigrate(
            ICheckpointPublicationFiles files,
            string sourcePath,
            string stagePath,
            string destinationPath,
            byte[] expectedSourceDigest,
            Func<byte[], byte[]> convert,
            out LegacyMigrationResult result,
            out LegacyMigrationFailure failure)
            => TryMigrate(files, sourcePath, stagePath, destinationPath,
                expectedSourceDigest, DefaultMaximumBytes, convert, out result,
                out failure);

        internal static bool TryMigrate(
            ICheckpointPublicationFiles files,
            string sourcePath,
            string stagePath,
            string destinationPath,
            byte[] expectedSourceDigest,
            int maximumBytes,
            Func<byte[], byte[]> convert,
            out LegacyMigrationResult result,
            out LegacyMigrationFailure failure)
            => TryMigrate(files, sourcePath, stagePath, destinationPath,
                expectedSourceDigest, maximumBytes, convert, null, out result,
                out failure);

        internal static bool TryMigrate(
            ICheckpointPublicationFiles files,
            string sourcePath,
            string stagePath,
            string destinationPath,
            byte[] expectedSourceDigest,
            int maximumBytes,
            Func<byte[], byte[]> convert,
            Func<bool> isCurrent,
            out LegacyMigrationResult result,
            out LegacyMigrationFailure failure)
        {
            result = null;
            failure = LegacyMigrationFailure.InvalidRequest;
            if (files == null || convert == null || maximumBytes <= 0 ||
                maximumBytes > MaximumSupportedBytes ||
                !IsDistinctPath(sourcePath, stagePath) ||
                !IsDistinctPath(sourcePath, destinationPath) ||
                !IsDistinctPath(stagePath, destinationPath)) return false;
            if (expectedSourceDigest != null &&
                expectedSourceDigest.Length != DigestBytes) return false;

            failure = LegacyMigrationFailure.DestinationExists;
            if (files.FileExists(destinationPath)) return false;
            failure = LegacyMigrationFailure.StageExists;
            if (files.FileExists(stagePath)) return false;

            failure = LegacyMigrationFailure.SourceMissing;
            if (!files.FileExists(sourcePath)) return false;
            failure = LegacyMigrationFailure.SourceUnreadable;
            if (!TryReadBounded(files, sourcePath, maximumBytes, out byte[] originalSourceBytes,
                    out bool sourceTooLarge))
            {
                if (sourceTooLarge) failure = LegacyMigrationFailure.SourceTooLarge;
                return false;
            }

            byte[] sourceDigest = Hash(originalSourceBytes);
            failure = LegacyMigrationFailure.SourceChanged;
            if (expectedSourceDigest != null &&
                !BytesEqual(expectedSourceDigest, sourceDigest)) return false;

            failure = LegacyMigrationFailure.ConversionFailed;
            byte[] convertedOutput;
            try
            {
                // The converter is caller code. Give it an independent working
                // copy so its mutations cannot rewrite the bytes used for the
                // source-identity check below.
                convertedOutput = convert((byte[])originalSourceBytes.Clone());
            }
            catch (Exception)
            {
                return false;
            }
            if (convertedOutput == null || convertedOutput.Length == 0) return false;
            failure = LegacyMigrationFailure.ConvertedTooLarge;
            if (convertedOutput.Length > maximumBytes) return false;

            // Freeze the converter's result before invoking any filesystem
            // adapter. A callback that still holds its returned array cannot
            // change the bytes that are staged, compared or promoted.
            failure = LegacyMigrationFailure.ConversionFailed;
            byte[] convertedBytes;
            try { convertedBytes = (byte[])convertedOutput.Clone(); }
            catch (Exception) { return false; }

            // The wrapper may be doing work under revocable ownership. Recheck
            // immediately before creating the stage, after all caller-controlled
            // conversion work has completed.
            if (!IsCurrent(isCurrent))
            {
                failure = LegacyMigrationFailure.OwnershipChanged;
                return false;
            }

            failure = LegacyMigrationFailure.StageWriteFailed;
            try
            {
                using (Stream stream = files.CreateNew(stagePath))
                {
                    // Streams are returned by the filesystem adapter. Keep the
                    // frozen comparison bytes private even if a faulty stream
                    // mutates the buffer it receives.
                    byte[] writeBuffer = (byte[])convertedBytes.Clone();
                    stream.Write(writeBuffer, 0, writeBuffer.Length);
                    files.FlushToDisk(stream);
                }
            }
            catch (Exception)
            {
                return false;
            }

            failure = LegacyMigrationFailure.StageReopenFailed;
            if (!TryReadBounded(files, stagePath, maximumBytes, out byte[] stagedBytes,
                    out _)) return false;
            failure = LegacyMigrationFailure.StageMismatch;
            if (!BytesEqual(convertedBytes, stagedBytes)) return false;

            // The converter may have touched the source while it ran. Re-read the
            // original and require the exact bytes observed before conversion.
            failure = LegacyMigrationFailure.SourceChanged;
            if (!TryReadBounded(files, sourcePath, maximumBytes, out byte[] rereadBytes,
                    out _) ||
                !BytesEqual(originalSourceBytes, rereadBytes)) return false;

            // Stage creation, flushes and reads are adapter calls and may take
            // long enough for the ownership fence to expire. Never promote a
            // staged value after that authority has been revoked.
            if (!IsCurrent(isCurrent))
            {
                failure = LegacyMigrationFailure.OwnershipChanged;
                return false;
            }

            failure = LegacyMigrationFailure.PromotionFailed;
            try
            {
                files.Move(stagePath, destinationPath);
            }
            catch (Exception)
            {
                return false;
            }

            failure = LegacyMigrationFailure.DestinationMismatch;
            if (!TryReadBounded(files, destinationPath, maximumBytes,
                    out byte[] promotedBytes, out _) ||
                !BytesEqual(convertedBytes, promotedBytes)) return false;

            result = new LegacyMigrationResult(sourcePath, destinationPath,
                originalSourceBytes.Length, convertedBytes.Length,
                sourceDigest, Hash(convertedBytes));
            failure = LegacyMigrationFailure.None;
            return true;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null) return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool IsDistinctPath(string left, string right)
            => !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                !string.Equals(left, right, StringComparison.Ordinal);

        /// <summary>
        /// Reads at most <paramref name="maximum"/> bytes. A longer file reports
        /// <paramref name="tooLarge"/> instead of returning a truncated buffer.
        /// </summary>
        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes, out bool tooLarge)
        {
            bytes = null;
            tooLarge = false;
            try
            {
                using (Stream stream = files.OpenRead(path))
                {
                    var buffer = new byte[Math.Min(maximum, 4096) + 1];
                    int length = 0;
                    while (true)
                    {
                        if (length == buffer.Length)
                        {
                            if (length > maximum)
                            {
                                tooLarge = true;
                                return false;
                            }
                            int grownLength = buffer.Length > maximum / 2
                                ? maximum + 1
                                : Math.Min(maximum + 1, buffer.Length * 2);
                            if (grownLength <= buffer.Length)
                            {
                                tooLarge = true;
                                return false;
                            }
                            var grown = new byte[grownLength];
                            Array.Copy(buffer, grown, length);
                            buffer = grown;
                        }
                        int read = stream.Read(buffer, length, buffer.Length - length);
                        if (read <= 0) break;
                        length += read;
                    }
                    if (length > maximum)
                    {
                        tooLarge = true;
                        return false;
                    }
                    var owned = new byte[length];
                    Array.Copy(buffer, owned, length);
                    bytes = owned;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create())
                return algorithm.ComputeHash(bytes);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
