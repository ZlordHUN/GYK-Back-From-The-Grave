using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// Reports whether this exact native load selected the typed-checkpoint
        /// route. This remains true after admission/promotion failure so callers
        /// cannot fall back to scalar hash/seed import for a selected modern
        /// checkpoint.
        /// </summary>
        internal static bool IsTypedCheckpointRequiredForExactSave(
            GameSave exactDecodedSave)
        {
            if (exactDecodedSave == null) return false;
#if CONNECTED_RECEIVED_ENTRY_TESTS
            return SaveTransferManager.HasReceivedNativeEntryCleanupOwnerForExactSave(
                exactDecodedSave);
#else
            lock (Sync)
                if (ReferenceEquals(typedCheckpointRequiredRouteSave,
                        exactDecodedSave))
                    return true;
            PostDecodeSource source = activePostDecodeSource;
            return (source != null &&
                    ReferenceEquals(source.Decoded, exactDecodedSave) &&
                    Volatile.Read(ref source.TypedCheckpointRequired) != 0) ||
                SaveTransferManager.HasReceivedNativeEntryCleanupOwnerForExactSave(
                    exactDecodedSave);
#endif
        }

        /// <summary>
        /// Classifies this exact GameSave object as having come from the
        /// received-entry materialization path. The weak identity is retained
        /// after owner replacement solely to prevent stale-load cleanup from
        /// adopting a successor; it grants no native or character authority.
        /// </summary>
        internal static bool IsReceivedTypedCheckpointRequiredForExactSave(
            GameSave exactDecodedSave) => exactDecodedSave != null &&
                SaveTransferManager.HasReceivedNativeEntryCleanupOwnerForExactSave(
                    exactDecodedSave);

        /// <summary>
        /// Exact active typed-head retrieval at the pre-spawn boundary. The
        /// required-route bit is checked independently so a stale/disposed
        /// selected head cannot be mistaken for an explicit legacy import.
        /// </summary>
        internal static bool TryGetActiveTypedCheckpointForExactSave(
            GameSave exactDecodedSave, out TypedCheckpointCustody typedHead,
            out object activeWorldCustody, out bool required)
        {
            required = IsTypedCheckpointRequiredForExactSave(exactDecodedSave);
            return TryGetActiveTypedCheckpoint(exactDecodedSave, out typedHead,
                out activeWorldCustody);
        }

        /// <summary>Callback-free live-root/head-lifetime check after promotion.</summary>
        internal static bool IsActiveWorldCustodyCurrent(object activeWorldCustody,
            GameSave exactDecoded, TypedCheckpointCustody expectedHead)
        {
#if CONNECTED_RECEIVED_ENTRY_TESTS
            return SaveTransferManager.IsPromotedReceivedTypedWorldCurrent(
                activeWorldCustody, exactDecoded, expectedHead);
#else
            return SaveTransferManager.IsPromotedReceivedTypedWorldCurrent(
                activeWorldCustody, exactDecoded, expectedHead) ||
                (activeWorldCustody is ActiveTypedWorldCustody custody &&
                 custody.IsCurrent(exactDecoded, expectedHead));
#endif
        }

        /// <summary>
        /// Returns the registered typed head only after native Stage-4 promotion.
        /// This is a pre-spawn/admission boundary API; live hot paths should use
        /// the returned opaque handle with IsActiveWorldCustodyCurrent.
        /// </summary>
        internal static bool TryGetActiveTypedCheckpoint(GameSave exactDecodedSave,
            out TypedCheckpointCustody typedHead, out object activeWorldCustody)
        {
            typedHead = null;
            activeWorldCustody = null;
            if (SaveTransferManager.TryGetPromotedReceivedTypedCheckpoint(
                    exactDecodedSave, out typedHead, out activeWorldCustody,
                    out WorldGenerationNativeRoots _))
                return true;
#if CONNECTED_RECEIVED_ENTRY_TESTS
            return false;
#else
            PostDecodeSource source = activePostDecodeSource;
            TypedCheckpointCustody candidate = source?.TypedCheckpoint;
            object active = source?.ActiveTypedWorldCustody;
            if (source == null || candidate == null || active == null ||
                !ReferenceEquals(candidate.DecodedSave, exactDecodedSave) ||
                !candidate.IsCurrent() ||
                !IsActiveWorldCustodyCurrent(active, exactDecodedSave, candidate))
                return false;
            typedHead = candidate;
            activeWorldCustody = active;
            return true;
#endif
        }

    }
}
