using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// Prevents a native writer from changing the exact selected legacy
        /// files while their confirmed conversion-only read is in flight.
        /// Match the physical path as well as the basename so a duplicate slot
        /// object cannot write through the same native files.
        /// </summary>
        internal static bool IsConversionOnlyOriginalSaveWriteTarget(
            SaveSlotData slot)
        {
            if (slot == null || string.IsNullOrEmpty(slot.filename_no_extension))
                return false;

            LocalHostNativeReadClaim[] candidates;
            lock (Sync)
            {
                candidates = new[]
                {
                    currentCall,
                    loadingCallback,
                    preBeginWait?.Claim,
                    pending?.Claim,
                    ActivePostDecodeSource?.Claim
                };
            }

            foreach (LocalHostNativeReadClaim claim in candidates)
            {
                if (claim == null || !claim.IsBinary ||
                    claim.NativeReadReceipt != null ||
                    !string.Equals(slot.filename_no_extension, claim.Filename,
                        StringComparison.Ordinal) ||
                    !MatchesExactNativeWriterPath(slot, claim))
                    continue;

                try
                {
                    if (LegacyConversionProduction.TryGetCurrentOriginalLoadSelection(
                            claim, out LegacyOriginalLoadSelection selection) &&
                        LegacyConversionProduction.IsConversionOnly(selection))
                        return true;
                }
                catch (Exception) { }
            }

            return false;
        }

        internal static bool IsConversionOnlyOriginalSaveWriteTarget(
            object[] args)
        {
            if (args == null) return false;
            foreach (object argument in args)
                if (argument is SaveSlotData slot &&
                    IsConversionOnlyOriginalSaveWriteTarget(slot))
                    return true;
            return false;
        }

        private static bool MatchesExactNativeWriterPath(SaveSlotData slot,
            LocalHostNativeReadClaim claim)
        {
            if (claim == null || string.IsNullOrEmpty(claim.DataPath)) return false;
            try
            {
                string writerPath = Path.GetFullPath(Path.Combine(
                    PlatformSpecific.GetSaveFolder(),
                    slot.filename_no_extension + ".dat"));
                string claimedPath = Path.GetFullPath(claim.DataPath);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(writerPath, claimedPath, comparison);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Restores the exact pre-read save roots for a confirmed conversion-only
        /// native read. The ordinary completion callback is never invoked for this
        /// read, so no original world or save can be started from the decoded object.
        /// </summary>
        private static bool TryRestoreAndRetireConversionOnlySource(
            PendingRead operation, PostDecodeSource source, GameSave decoded,
            out string refusal)
        {
            refusal = "the exact conversion-only native source is no longer current";
            if (operation?.Claim == null || source == null || decoded == null ||
                !ReferenceEquals(source, ActivePostDecodeSource) ||
                !ReferenceEquals(source.Claim, operation.Claim) ||
                !ReferenceEquals(source.Decoded, decoded) ||
                !ReferenceEquals(source.InputBytes, operation.Bytes) ||
                Volatile.Read(ref source.InstalledTransition) != 0 ||
                source.NativeReadSource != null || source.TypedCheckpoint != null ||
                source.ActiveTypedWorldCustody != null ||
                Volatile.Read(ref source.TypedCheckpointRequired) != 0 ||
                !IsExactConversionOnlySourceIdentity(operation, source, decoded) ||
                !ReferenceEquals(source.Game?.world_root, source.PriorWorldRoot) ||
                !IsCapturedOrDecoded(source.Game?.save, source.PriorSave, decoded) ||
                !IsCapturedOrDecoded(source.Game?.save_slot,
                    source.PriorSaveSlot, source.Slot) ||
                !IsCapturedOrDecoded(source.Slot?.linked_save,
                    source.PriorLinkedSave, decoded))
            {
                RetireExactUnpublishedSourceIfStillOwned(operation, source, decoded);
                return false;
            }

            try
            {
                // These are the exact roots captured before decoding. Field
                // assignments do not run save/load callbacks, and no observer
                // can execute between the ownership checks and restoration.
                source.Game.save = source.PriorSave;
                source.Game.save_slot = source.PriorSaveSlot;
                source.Slot.linked_save = source.PriorLinkedSave;
                if (!source.IsOriginalRootsCurrent() ||
                    !ReferenceEquals(source, ActivePostDecodeSource))
                {
                    RetireExactUnpublishedSourceIfStillOwned(operation, source, decoded);
                    refusal = "the original read roots changed during safe restoration";
                    return false;
                }

                RetireUnpublishedPostDecodeSource(source);
                refusal = string.Empty;
                return !ReferenceEquals(source, ActivePostDecodeSource);
            }
            catch (Exception ex)
            {
                RetireExactUnpublishedSourceIfStillOwned(operation, source, decoded);
                refusal = "the exact original read roots could not be restored (" +
                    ex.GetType().Name + ")";
                return false;
            }
        }

        private static void RetireExactUnpublishedSourceIfStillOwned(
            PendingRead operation, PostDecodeSource source, GameSave decoded)
        {
            if (operation?.Claim == null || source == null || decoded == null ||
                !ReferenceEquals(source, ActivePostDecodeSource) ||
                !ReferenceEquals(source.Claim, operation.Claim) ||
                !ReferenceEquals(source.Decoded, decoded) ||
                !ReferenceEquals(source.InputBytes, operation.Bytes) ||
                Volatile.Read(ref source.InstalledTransition) != 0 ||
                source.NativeReadSource != null || source.TypedCheckpoint != null ||
                source.ActiveTypedWorldCustody != null ||
                Volatile.Read(ref source.TypedCheckpointRequired) != 0)
                return;

            RetireUnpublishedPostDecodeSource(source);
        }

        private static bool IsExactConversionOnlySourceIdentity(
            PendingRead operation, PostDecodeSource source, GameSave decoded)
        {
            LocalHostNativeReadClaim claim = operation?.Claim;
            if (claim == null || source == null || decoded == null ||
                !ReferenceEquals(source.Claim, claim) ||
                !ReferenceEquals(source.Decoded, decoded) ||
                !ReferenceEquals(source.InputBytes, operation.Bytes) ||
                !ReferenceEquals(source.Session, claim.Session) ||
                !ReferenceEquals(source.Attempt, claim.Attempt) ||
                !ReferenceEquals(source.Game, claim.Game) ||
                !ReferenceEquals(source.Slot, claim.Slot) ||
                claim.NativeReadReceipt != null || !claim.IsBinary ||
                operation.Bytes == null || operation.Bytes.LongLength != claim.FileLength ||
                source.SourceBytes == null || source.SourceBytes.Length != operation.Bytes.Length ||
                source.SourceDigest == null || source.SourceDigest.Length != 32 ||
                !ByteArraysEqual(source.SourceBytes, operation.Bytes) ||
                !ByteArraysEqual(source.SourceDigest, HashSha256(operation.Bytes)) ||
                !ReferenceEquals(source, ActivePostDecodeSource) ||
                !source.IsSessionAttemptCurrent() ||
                claim.LoadingUiRoots?.IsCurrent() != true)
                return false;

            return ReferenceEquals(source, ActivePostDecodeSource) &&
                source.IsSessionAttemptCurrent() && claim.LoadingUiRoots.IsCurrent();
        }

        private static bool IsCapturedOrDecoded<T>(T current, T captured, T decoded)
            where T : class => ReferenceEquals(current, captured) ||
                ReferenceEquals(current, decoded);

        private static byte[] HashSha256(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private static bool TryCapturePrivateConversionCycle(
            LocalHostNativeReadClaim claim, PostDecodeSource source,
            out object cycle)
        {
            cycle = null;
            if (claim?.LoadSync == null || claim.Attempt == null) return false;
            object candidate = source?.Cycle ?? claim.LoadSync.CurrentWorldEntryCycle;
            if (candidate == null ||
                !claim.LoadSync.IsCurrentLocalConversionReadOwner(
                    candidate, claim.Attempt))
                return false;
            cycle = candidate;
            return ReferenceEquals(claim.LoadSync.CurrentWorldEntryCycle, candidate) &&
                claim.LoadSync.IsCurrentLocalConversionReadOwner(candidate,
                    claim.Attempt);
        }

        private static void RetireExactPrivateConversionCycle(
            LocalHostNativeReadClaim claim, object cycle)
        {
            if (claim?.LoadSync == null || claim.Attempt == null || cycle == null)
                return;

            try
            {
                if (claim.LoadSync.IsCurrentLocalConversionReadOwner(
                        cycle, claim.Attempt))
                    claim.LoadSync.RetireLocalConversionReadCycle(
                        claim.Attempt, cycle);
            }
            catch (Exception) { }

            try
            {
                SteamP2PManager transport = claim.Transport;
                if (transport != null &&
                    ReferenceEquals(transport.ActiveWorldEntryAttempt,
                        claim.Attempt))
                    transport.TryRetireLocalConversionWorldEntryLoad(
                        claim.Attempt);
            }
            catch (Exception) { }
        }
    }
}
