using System;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The single production consumer for a lobby-confirmed original native read.
    /// It adapts only the current in-window owner record and witness into the
    /// coordinator's live port. Generic conversion entry points remain closed.
    /// </summary>
    internal static partial class LegacyConversionProduction
    {
        private sealed class PendingConversionOnlyRead
        {
            internal LegacyOriginalLoadSelection Selection;
            internal LegacyConversionHostStartContinuation Continuation;
            internal LegacyConversionClaim Claim;
            internal LegacyOriginalLoadCapture Capture;
            internal LegacyConversionResult Result;
            internal CheckpointNativeMaterializationReadReceipt Receipt;
            internal string Refusal;
        }

        private static readonly ConditionalWeakTable<LocalHostNativeReadClaim,
            PendingConversionOnlyRead> pendingConversionOnlyReads =
                new ConditionalWeakTable<LocalHostNativeReadClaim,
                    PendingConversionOnlyRead>();

        /// <summary>
        /// Runs only after the real native decoder published the exact original
        /// slot. True means that this confirmed conversion-only read owns the
        /// decision and its original world completion must be suppressed, even
        /// when capture or conversion is refused.
        /// </summary>
        internal static bool TryHandleConversionOnlyNativeRead(
            LocalHostNativeReadClaim nativeReadClaim, byte[] decodedBytes,
            GameSave decoded)
        {
            if (nativeReadClaim == null || decodedBytes == null || decoded == null ||
                !TryGetCurrentOriginalLoadSelection(nativeReadClaim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection))
                return false;

            var pending = new PendingConversionOnlyRead { Selection = selection };
            pendingConversionOnlyReads.Remove(nativeReadClaim);
            pendingConversionOnlyReads.Add(nativeReadClaim, pending);
            try
            {
                if (!TryGetHostStartContinuation(selection,
                        out LegacyConversionHostStartContinuation continuation) ||
                    continuation == null)
                {
                    pending.Refusal = "the confirmed host selection is no longer current";
                    return true;
                }
                pending.Continuation = continuation;

                // The UI selection has already filed and read back this exact
                // durable claim before the native read was reserved. Consuming
                // it here binds the import to that one native claim.
                if (!TryConsumeForConversion(selection, nativeReadClaim,
                        out LegacyConversionClaim claim) || claim == null ||
                    !LegacyConversionClaimCodec.SameCanonicalClaim(
                        selection.Claim, claim))
                {
                    pending.Refusal = "the confirmed source claim could not be consumed";
                    return true;
                }
                pending.Claim = claim;

                ActorOperationSessionBinding session = nativeReadClaim.Session;
                if (!LegacyConversionSwitch.IsEnabled ||
                    !IsExactHostOriginalRead(nativeReadClaim, session, claim) ||
                    !continuation.IsCurrent())
                {
                    pending.Refusal = "the confirmed host read is no longer eligible";
                    return true;
                }

                // A post-decode source token is a phase-specific check. The
                // pre-selection UI predicate is spent once the real decoder
                // has published its selected object, so do not ask it here.
                if (!LocalHostNativeReadCoordinator.TryObserveLegacyOriginalPostDecodeSource(
                        nativeReadClaim, decodedBytes, decoded, out object sourceIdentity) ||
                    sourceIdentity == null)
                {
                    pending.Refusal = "the exact original native read could not be retained";
                    return true;
                }

                TryGetCurrentOriginalLoadCapture(nativeReadClaim, claim,
                    out LegacyOriginalLoadCapture capture);
                pending.Capture = capture;

                bool IsCurrent()
                {
                    try
                    {
                        return LegacyConversionSwitch.IsEnabled &&
                            continuation.IsCurrent() &&
                            IsConversionOnly(selection) &&
                            IsExactHostOriginalRead(nativeReadClaim, session, claim) &&
                            LocalHostNativeReadCoordinator.IsLegacyOriginalPostDecodeSourceCurrent(
                                sourceIdentity, nativeReadClaim, decodedBytes, decoded) &&
                            (capture == null || capture.IsCurrentFor(claim));
                    }
                    catch (Exception) { return false; }
                }

                if (!IsCurrent())
                {
                    pending.Refusal = "the selected original read changed before conversion";
                    return true;
                }

                var sourceAdmission = new ConfirmedOriginalSourceAdmission(
                    claim, session.LocalActorSteamId, IsCurrent);
                var liveSource = new CurrentOriginalCaptureLiveSource(
                    nativeReadClaim, claim, capture, IsCurrent);
                var coordinator = new LegacyConversionCoordinator(CreateSeedReader(),
                    liveSource,
                    logSink: line => CoopMod.Logger.LogInfo(line),
                    typedAdmission: CreateTypedAdmission(),
                    captureSourceAdmission: sourceAdmission,
                    requireNativeImportWitness: true,
                    rootDigestReader: NativeRootDigestProduction.TryReadRootDigestSet);
                var request = new LegacyConversionRequest(nativeReadClaim.Folder,
                    nativeReadClaim.Filename, session.LocalActorSteamId,
                    isHostStart: true, isCurrent: IsCurrent,
                    userConfirmedOwnSave: true, expectedClaim: claim);
                LegacyConversionResult result = coordinator.Run(request);
                if (result == null || !result.OpensTypedCampaign ||
                    !TryValidateTypedHandoff(nativeReadClaim, claim, result,
                        IsCurrent, out CheckpointNativeMaterializationReadReceipt receipt))
                {
                    pending.Refusal = result == null
                        ? "the conversion did not produce a typed campaign"
                        : result.Status + "/" + result.Reason;
                    return true;
                }

                pending.Result = result;
                pending.Receipt = receipt;
                return true;
            }
            catch (Exception ex)
            {
                pending.Refusal = "the confirmed conversion stopped on " +
                    ex.GetType().Name;
                try { CoopMod.Logger.LogWarning(
                    "[LegacyConversion] Confirmed native-read conversion stopped: " +
                    ex.GetType().Name); }
                catch { }
                return true;
            }
        }

        /// <summary>
        /// Called only after the native-read coordinator restored the captured
        /// pre-read roots and retired the exact unadvertised local read cycle.
        /// </summary>
        internal static void CompleteConversionOnlyNativeRead(
            LocalHostNativeReadClaim nativeReadClaim, bool rootsRestored,
            string nativeReadRefusal)
        {
            if (nativeReadClaim == null ||
                !pendingConversionOnlyReads.TryGetValue(nativeReadClaim,
                    out PendingConversionOnlyRead pending))
            {
                AbortConversionOnlyNativeRead(nativeReadClaim,
                    "the exact confirmed source did not reach its conversion consumer");
                return;
            }
            pendingConversionOnlyReads.Remove(nativeReadClaim);

            LegacyConversionHostStartContinuation continuation = pending.Continuation;
            if (continuation == null && pending.Selection != null)
                TryGetHostStartContinuation(pending.Selection, out continuation);
            if (continuation == null)
            {
                CoopMod.Logger.LogWarning(
                    "[LegacyConversion] Confirmed original read was stopped without a current lobby continuation");
                return;
            }

            try
            {
                Func<bool> handoffCurrent = () =>
                    IsConfirmedOriginalReadCurrentAfterRestore(
                        nativeReadClaim, pending.Selection, pending.Claim,
                        continuation);
                if (rootsRestored && pending.Result != null && pending.Claim != null &&
                    pending.Receipt != null && handoffCurrent() &&
                    TryValidateTypedHandoff(nativeReadClaim, pending.Claim,
                        pending.Result, handoffCurrent,
                        out CheckpointNativeMaterializationReadReceipt currentReceipt) &&
                    currentReceipt.IsCurrent())
                {
                    if (!continuation.CompleteManagedHandoff(
                            pending.Result.TypedBasename))
                        continuation.AbortConversionOnly(
                            "the exact lobby selection changed before typed reopen");
                    return;
                }

                string refusal = !rootsRestored
                    ? (nativeReadRefusal ??
                        "the exact original read roots could not be restored")
                    : pending.Refusal ??
                    "the converted campaign's selected head changed before reopen";
                continuation.AbortConversionOnly(refusal);
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning(
                    "[LegacyConversion] Confirmed host handoff stopped on " +
                    ex.GetType().Name); }
                catch { }
                try { continuation.AbortConversionOnly(
                    "the converted campaign could not be selected safely"); }
                catch { }
            }
        }

        private static bool IsConfirmedOriginalReadCurrentAfterRestore(
            LocalHostNativeReadClaim nativeReadClaim,
            LegacyOriginalLoadSelection selection,
            LegacyConversionClaim expectedClaim,
            LegacyConversionHostStartContinuation continuation)
        {
            if (!LegacyConversionSwitch.IsEnabled || nativeReadClaim == null ||
                selection == null || expectedClaim == null || continuation == null ||
                !ReferenceEquals(selection.NativeReadClaim, nativeReadClaim) ||
                !ReferenceEquals(selection.HostStartContinuation, continuation) ||
                !LegacyConversionClaimCodec.SameCanonicalClaim(selection.Claim,
                    expectedClaim) ||
                !IsConversionOnly(selection) ||
                !IsExactHostOriginalRead(nativeReadClaim,
                    nativeReadClaim.Session, expectedClaim) ||
                !continuation.IsCurrent())
                return false;

            try
            {
                ActorOperationSessionBinding session = nativeReadClaim.Session;
                LegacySlotClassification currentClassification =
                    LegacySlotClassifier.Classify(
                        new LegacyFolderFileReader(nativeReadClaim.Folder),
                        CreateSeedReader(), expectedClaim.Basename,
                        session.LocalActorSteamId);
                return ExactClaimMatchesSelection(expectedClaim,
                        currentClassification, session.LocalActorSteamId) &&
                    continuation.IsCurrent();
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Returns an un-decoded or pre-publication local-only attempt to the
        /// lobby through its exact host continuation. Ordinary reads are left
        /// to the native coordinator's existing refusal path.
        /// </summary>
        internal static bool AbortConversionOnlyNativeRead(
            LocalHostNativeReadClaim nativeReadClaim, string reason)
        {
            if (nativeReadClaim == null ||
                !TryGetCurrentOriginalLoadSelection(nativeReadClaim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection))
                return false;

            try
            {
                if (TryGetHostStartContinuation(selection,
                        out LegacyConversionHostStartContinuation continuation) &&
                    continuation != null)
                    continuation.AbortConversionOnly(string.IsNullOrEmpty(reason)
                        ? "the confirmed original save could not be converted safely"
                        : reason);
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning(
                    "[LegacyConversion] Could not return the confirmed read to the lobby: " +
                    ex.GetType().Name); }
                catch { }
            }
            return true;
        }

        private static bool IsExactHostOriginalRead(
            LocalHostNativeReadClaim nativeReadClaim,
            ActorOperationSessionBinding session, LegacyConversionClaim claim)
        {
            if (nativeReadClaim == null || session == null || claim == null ||
                !nativeReadClaim.WasSelected || !nativeReadClaim.IsBinary ||
                nativeReadClaim.NativeReadReceipt != null ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL ||
                session.HostSteamId != session.LocalActorSteamId ||
                nativeReadClaim.Attempt == null ||
                !nativeReadClaim.Attempt.MatchesSession(session) ||
                !ReferenceEquals(nativeReadClaim.Session, session) ||
                !string.Equals(nativeReadClaim.Filename,
                    nativeReadClaim.Slot?.filename_no_extension,
                    StringComparison.Ordinal) ||
                !string.Equals(nativeReadClaim.Filename, claim.Basename,
                    StringComparison.Ordinal) ||
                claim.HostSteamId != session.LocalActorSteamId ||
                claim.WorldSeed < 0 || claim.CampaignId == Guid.Empty ||
                claim.StoreId == Guid.Empty || claim.OperationId == Guid.Empty ||
                claim.StageId == Guid.Empty)
                return false;
            return true;
        }

        private static bool TryValidateTypedHandoff(
            LocalHostNativeReadClaim nativeReadClaim,
            LegacyConversionClaim claim, LegacyConversionResult result,
            Func<bool> isCurrent,
            out CheckpointNativeMaterializationReadReceipt receipt)
        {
            receipt = null;
            return nativeReadClaim != null && TryValidateCurrentTypedHandoff(
                nativeReadClaim.Folder, claim, result, isCurrent, out receipt);
        }

        /// <summary>
        /// Verifies the currently indexed typed row against the coordinator's
        /// recorded r2 and the actual selected store head. Used both before the
        /// native read for an already-completed conversion and after conversion.
        /// </summary>
        internal static bool TryValidateCurrentTypedHandoff(
            string nativeSaveFolder, LegacyConversionClaim claim,
            LegacyConversionResult result, Func<bool> isCurrent,
            out CheckpointNativeMaterializationReadReceipt receipt)
        {
            receipt = null;
            if (string.IsNullOrEmpty(nativeSaveFolder) || claim == null || result == null ||
                isCurrent == null || result.CampaignId != claim.CampaignId ||
                result.Head == null || result.Head.CampaignId != claim.CampaignId ||
                result.Head.Revision < 2UL ||
                !string.Equals(result.TypedBasename,
                    "coop_" + claim.CampaignId.ToString("N"),
                    StringComparison.Ordinal) || !isCurrent() ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out string catalogRoot) ||
                string.IsNullOrEmpty(catalogRoot))
                return false;

            var store = new LegacyConversionStore(catalogRoot,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
            string storeRoot = store.StoreRoot(claim.StoreId);
            if (!CheckpointNativeMaterializationStore.TryReopenReceipt(
                    catalogRoot, nativeSaveFolder, result.TypedBasename,
                    out CheckpointNativeMaterializationReadReceipt candidate,
                    out _) || candidate == null ||
                candidate.CampaignId != claim.CampaignId ||
                candidate.StoreId != claim.StoreId ||
                !string.Equals(candidate.Basename, result.TypedBasename,
                    StringComparison.Ordinal) ||
                !CheckpointPublicationStore.TryReadHead(storeRoot,
                    claim.CampaignId, out CampaignRevisionReference selectedHead,
                    out _) || selectedHead == null ||
                !candidate.SourceReference.Equals(selectedHead) ||
                selectedHead.Revision < result.Head.Revision ||
                !CampaignNewcomerEnrollmentPublication.TryProveSelectedHeadDescendsFrom(
                    storeRoot, selectedHead, result.Head,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores) ||
                !candidate.IsCurrent() || !isCurrent() ||
                !CheckpointPublicationStore.TryReadHead(storeRoot,
                    claim.CampaignId, out CampaignRevisionReference currentHead,
                    out _) || currentHead == null ||
                !currentHead.Equals(selectedHead) ||
                !candidate.SourceReference.Equals(currentHead))
                return false;

            receipt = candidate;
            return true;
        }

        private sealed class ConfirmedOriginalSourceAdmission :
            ILegacyConversionCaptureSourceAdmission
        {
            private readonly LegacyConversionClaim exactClaim;
            private readonly ulong expectedOwner;
            private readonly Func<bool> isCurrent;

            internal ConfirmedOriginalSourceAdmission(
                LegacyConversionClaim ownedClaim, ulong owner,
                Func<bool> current)
            {
                exactClaim = ownedClaim;
                expectedOwner = owner;
                isCurrent = current;
            }

            public bool TryAdmit(LegacySlotClassification classification,
                out string refusal)
            {
                refusal = "the confirmed original-source selection is no longer current";
                if (exactClaim == null || expectedOwner == 0UL ||
                    isCurrent == null || !isCurrent() ||
                    !ExactClaimMatchesSelection(exactClaim, classification,
                        expectedOwner) || !isCurrent())
                    return false;
                refusal = string.Empty;
                return true;
            }
        }

        private sealed class CurrentOriginalCaptureLiveSource : ILegacyConversionLive
        {
            private readonly LocalHostNativeReadClaim nativeReadClaim;
            private readonly LegacyConversionClaim exactClaim;
            private readonly LegacyOriginalLoadCapture capture;
            private readonly Func<bool> isCurrent;

            internal CurrentOriginalCaptureLiveSource(
                LocalHostNativeReadClaim readClaim,
                LegacyConversionClaim claim, LegacyOriginalLoadCapture exactCapture,
                Func<bool> current)
            {
                nativeReadClaim = readClaim;
                exactClaim = claim;
                capture = exactCapture;
                isCurrent = current;
            }

            public bool TryLoadAndCaptureHost(LegacyConversionClaim claim,
                Func<bool> coordinatorCurrent,
                out LegacyConversionLiveCapture live,
                out LegacyConversionLiveRefusal refusal)
            {
                live = null;
                refusal = LegacyConversionLiveRefusal.NotNow;
                if (capture == null || nativeReadClaim == null || exactClaim == null ||
                    !LegacyConversionClaimCodec.SameCanonicalClaim(
                        exactClaim, claim) || coordinatorCurrent == null ||
                    isCurrent == null || !Current(coordinatorCurrent) ||
                    capture.OwnerSteamId != exactClaim.HostSteamId ||
                    !LegacyConversionRecordBytes.SameBytes(
                        capture.GetLoadedDatSha256(), exactClaim.GetDatSha256()) ||
                    capture.OwnerHistory == null ||
                    !capture.OwnerHistory.MatchesOriginClaim(exactClaim) ||
                    capture.Witness == null ||
                    !capture.Witness.IsRequiredCurrentEvidence ||
                    !capture.Witness.MatchesSource(exactClaim,
                        (ulong)nativeReadClaim.FileLength) ||
                    !capture.Witness.IsCurrent() ||
                    !capture.TryGetPosition(exactClaim,
                        out Vector3 position) || !Current(coordinatorCurrent))
                {
                    return false;
                }

                live = new LegacyConversionLiveCapture(capture.OwnerSteamId,
                    capture.GetLoadedDatSha256(), capture.GetEncodedRecord(),
                    position.x, position.y, position.z,
                    hasPosition: true,
                    ownedNativeImportWitness: capture.Witness);
                if (!Current(coordinatorCurrent))
                {
                    live = null;
                    return false;
                }
                refusal = LegacyConversionLiveRefusal.None;
                return true;
            }

            private bool Current(Func<bool> coordinatorCurrent)
            {
                try
                {
                    return coordinatorCurrent() && isCurrent() &&
                        capture != null && capture.IsCurrentFor(exactClaim) &&
                        nativeReadClaim.Attempt?.MatchesSession(
                            nativeReadClaim.Session) == true;
                }
                catch (Exception) { return false; }
            }
        }
    }
}
