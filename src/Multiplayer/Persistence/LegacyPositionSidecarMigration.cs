using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Migrates one bounded legacy <c>.coop_positions.json</c> sidecar into the
    /// canonical position component through the staged, verified transaction.
    /// The source is never modified; a new destination is staged, reopened,
    /// compared and promoted only while the caller's ownership fence stays true.
    /// <para>
    /// This is file publication, not checkpoint or character authority. The
    /// caller must supply the exact source/destination paths and prove that it
    /// owns the selected campaign and slot before invoking it. The slot is used
    /// only to reject a sidecar that names a different slot; it is never used to
    /// infer ownership.
    /// </para>
    /// </summary>
    internal static class LegacyPositionSidecarMigration
    {
        /// <summary>
        /// Converts and publishes one legacy sidecar. The ownership fence is
        /// checked before the first read and again after promotion. A false
        /// result with <see cref="LegacyMigrationFailure.OwnershipChanged"/> and
        /// a non-null <paramref name="result"/> means the destination may
        /// already exist: the caller must revalidate it under a live fence
        /// instead of assuming the migration did not happen.
        /// </summary>
        internal static bool TryMigrate(ICheckpointPublicationFiles files,
            string sourcePath, string stagePath, string destinationPath,
            string expectedSlot, byte[] expectedSourceDigest,
            Func<bool> isCurrent, out LegacyMigrationResult result,
            out LegacyMigrationFailure failure)
        {
            result = null;
            failure = LegacyMigrationFailure.InvalidRequest;
            if (files == null || string.IsNullOrEmpty(sourcePath) ||
                string.IsNullOrEmpty(stagePath) ||
                string.IsNullOrEmpty(destinationPath) ||
                string.IsNullOrEmpty(expectedSlot) || isCurrent == null)
                return false;

            failure = LegacyMigrationFailure.OwnershipChanged;
            if (!IsCurrent(isCurrent)) return false;

            bool migrated = LegacyMigrationTransaction.TryMigrate(files,
                sourcePath, stagePath, destinationPath, expectedSourceDigest,
                CheckpointCharacterPositionsCodec.MaximumBytes,
                bytes => Convert(bytes, expectedSlot), isCurrent,
                out result, out failure);
            if (!migrated) return false;

            // The fence may expire after promotion. Keep the transaction's
            // evidence in `result`, but never report success from under a fence
            // that is no longer live.
            if (!IsCurrent(isCurrent))
            {
                failure = LegacyMigrationFailure.OwnershipChanged;
                return false;
            }
            return true;
        }

        /// <summary>
        /// The position codec's failure is deliberately collapsed to a null
        /// conversion: this transaction is format-agnostic and does not publish
        /// a partial conversion for any reason.
        /// </summary>
        private static byte[] Convert(byte[] legacyBytes, string expectedSlot)
        {
            if (!CheckpointCharacterPositionsCodec.TryMigrateLegacy(legacyBytes,
                    expectedSlot, out CheckpointCharacterPositions positions,
                    out _) || positions == null)
                return null;
            return positions.GetEncodedBytes();
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
