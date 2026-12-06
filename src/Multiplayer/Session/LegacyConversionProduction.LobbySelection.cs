using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LegacyConversionProduction
    {
        private static readonly ConditionalWeakTable<SaveSlotData,
            LegacyLobbyHostReadApproval> lobbyHostReadApprovals =
                new ConditionalWeakTable<SaveSlotData, LegacyLobbyHostReadApproval>();

        internal static LegacyLobbyHostStartInspection InspectLobbyHostStartSlot(
            string folder, string basename, ulong localSteamId,
            Func<bool> isCurrent)
        {
            if (!LegacyConversionSwitch.IsEnabled || string.IsNullOrEmpty(folder) ||
                string.IsNullOrEmpty(basename) || localSteamId == 0UL ||
                isCurrent == null || !SafeCurrent(isCurrent))
                return LegacyLobbyHostStartInspection.Unsafe("selection is stale");

            try
            {
                var reader = new LegacyFolderFileReader(folder);
                LegacySlotClassification classification = LegacySlotClassifier.Classify(
                    reader, CreateSeedReader(), basename, localSteamId);
                if (!SafeCurrent(isCurrent))
                    return LegacyLobbyHostStartInspection.Unsafe("selection changed during source inspection");
                if (classification == null)
                    return LegacyLobbyHostStartInspection.Unsafe("the selected slot could not be classified");
                if (classification.Outcome == LegacySlotOutcome.NotLegacy)
                    return LegacyLobbyHostStartInspection.Ordinary(classification);
                if (!classification.IsConvertible)
                    return LegacyLobbyHostStartInspection.Unsafe(
                        LegacySlotReasonText(classification.Reason), classification);

                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        folder, out string catalogRoot) ||
                    string.IsNullOrEmpty(catalogRoot))
                    return LegacyLobbyHostStartInspection.Unsafe(
                        "the managed catalog could not be resolved", classification);
                var store = new LegacyConversionStore(catalogRoot,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                byte[] key = classification.ComputeClaimKey();
                if (key == null || !store.TryScan(basename, key,
                        out LegacyConversionScan scan,
                        out LegacyConversionStoreFailure scanFailure) ||
                    scan == null || scan.ClaimUnreadable || scan.DoneUnreadable ||
                    scanFailure != LegacyConversionStoreFailure.None)
                    return LegacyLobbyHostStartInspection.Unsafe(
                        "the conversion records could not be checked", classification);

                if (HasConflictingCompletedSource(scan, store))
                    return LegacyLobbyHostStartInspection.Unsafe(
                        "another conversion record already claims this slot", classification);

                LegacyConversionClaim claim = scan.Claim;
                if (claim != null && !ExactClaimMatchesSelection(claim,
                        classification, localSteamId))
                    return LegacyLobbyHostStartInspection.Unsafe(
                        "the filed claim does not match this slot", classification);

                if (claim == null &&
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.FileExists(
                        store.OriginPath(key)))
                    return LegacyLobbyHostStartInspection.Unsafe(
                        "an origin record exists without its exact filed claim", classification);

                if (scan.Done != null)
                {
                    if (claim == null || scan.Done.Head == null ||
                        !LegacyConversionRecordBytes.SameBytes(
                            scan.Done.GetClaimSha256(),
                            LegacySlotEvidence.Sha256(claim.GetEncodedBytes())))
                        return LegacyLobbyHostStartInspection.Unsafe(
                            "the completed outcome does not match its claim", classification);

                    // The ordinary coordinator's done path reopens the exact
                    // current materialization and proves its descent from r2.
                    // Its source admission remains unsupported for every new or
                    // interrupted conversion.
                    LegacyConversionResult reopened = CreateCoordinator().Run(
                        new LegacyConversionRequest(folder, basename, localSteamId,
                            true, isCurrent, true));
                    if (!SafeCurrent(isCurrent) || reopened == null ||
                        reopened.Status != LegacyConversionStatus.AlreadyConverted ||
                        !LegacySlotNames.IsTypedCampaignName(reopened.TypedBasename) ||
                        !TryValidateCurrentTypedHandoff(folder, claim, reopened,
                            isCurrent,
                            out CheckpointNativeMaterializationReadReceipt receipt) ||
                        receipt == null)
                        return LegacyLobbyHostStartInspection.Unsafe(
                            "the completed campaign's current managed save could not be verified",
                            classification, claim);
                    return LegacyLobbyHostStartInspection.Completed(classification,
                        claim, reopened.TypedBasename, receipt);
                }

                if (scan.Claim == null)
                {
                    // Any evidence sharing this basename but filed under a
                    // different source key is a changed or conflicting source.
                    if (scan.OtherClaimsForBasename.Count != 0)
                        return LegacyLobbyHostStartInspection.Unsafe(
                            "the source changed after an earlier conversion claim",
                            classification);
                }

                // A durable claim records source identity. It never substitutes
                // for this attempt's lobby confirmation, including sidecar-bound
                // and previously user-confirmed claims.
                return LegacyLobbyHostStartInspection.NeedsConfirmation(
                    classification, claim);
            }
            catch (Exception)
            {
                return LegacyLobbyHostStartInspection.Unsafe(
                    "the selected slot's source could not be checked");
            }
        }

        /// <summary>
        /// Files and reads back one claim only after the real lobby dialog's
        /// affirmative answer. Reclassification ties that answer to unchanged
        /// source bytes, actor, folder and slot identity.
        /// </summary>
        internal static bool TryFileConfirmedLobbyHostClaim(string folder,
            string basename, ulong localSteamId,
            LegacySlotClassification expectedClassification,
            LegacyConversionClaim expectedExistingClaim, Func<bool> isCurrent,
            out LegacyConversionClaim claim)
        {
            claim = null;
            if (!LegacyConversionSwitch.IsEnabled || expectedClassification == null ||
                !expectedClassification.IsConvertible || expectedClassification.HostSteamId != localSteamId ||
                !SafeCurrent(isCurrent)) return false;

            LegacyLobbyHostStartInspection current = InspectLobbyHostStartSlot(
                folder, basename, localSteamId, isCurrent);
            if (!SafeCurrent(isCurrent) || current == null ||
                current.Kind != LegacyLobbyHostStartKind.NeedsConfirmation ||
                !SameClassification(current.Classification, expectedClassification) ||
                !SameClaim(current.Claim, expectedExistingClaim))
                return false;

            if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    folder, out string catalogRoot) || string.IsNullOrEmpty(catalogRoot))
                return false;
            var store = new LegacyConversionStore(catalogRoot,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
            byte[] key = expectedClassification.ComputeClaimKey();
            if (key == null || !store.TryScan(basename, key,
                    out LegacyConversionScan before,
                    out LegacyConversionStoreFailure beforeFailure) ||
                before == null || before.ClaimUnreadable || before.DoneUnreadable ||
                before.Done != null || HasConflictingCompletedSource(before, store) ||
                beforeFailure != LegacyConversionStoreFailure.None ||
                !SafeCurrent(isCurrent))
                return false;

            LegacyConversionClaim filed = before.Claim;
            if (filed == null)
            {
                for (int retry = 0; retry < 4 && filed == null; retry++)
                {
                    if (!LegacyConversionClaimCodec.TryCreate(
                            expectedClassification, true,
                            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                            out LegacyConversionClaim candidate, out _) ||
                        candidate == null || !SafeCurrent(isCurrent))
                        return false;
                    if (!store.TryWriteClaim(candidate,
                            out LegacyConversionStoreFailure writeFailure))
                    {
                        if (writeFailure != LegacyConversionStoreFailure.AlreadyExists)
                            return false;
                        break;
                    }
                    filed = candidate;
                }
            }

            if (!SafeCurrent(isCurrent) || filed == null ||
                !ExactClaimMatchesSelection(filed, expectedClassification, localSteamId) ||
                (expectedExistingClaim != null &&
                 !LegacyConversionRecordBytes.SameBytes(filed.GetEncodedBytes(),
                    expectedExistingClaim.GetEncodedBytes())) ||
                (expectedExistingClaim == null &&
                 (CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.DirectoryExists(
                      store.StoreRoot(filed.StoreId)) ||
                  CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.FileExists(
                      store.OriginPath(filed.GetKey())))) ||
                !store.TryScan(basename, key, out LegacyConversionScan after,
                    out LegacyConversionStoreFailure afterFailure) ||
                after == null || after.ClaimUnreadable || after.DoneUnreadable ||
                after.Done != null || HasConflictingCompletedSource(after, store) ||
                afterFailure != LegacyConversionStoreFailure.None ||
                after.Claim == null ||
                !LegacyConversionRecordBytes.SameBytes(after.Claim.GetEncodedBytes(),
                    filed.GetEncodedBytes()) || !SafeCurrent(isCurrent))
                return false;

            claim = after.Claim;
            return true;
        }

        private static bool HasConflictingCompletedSource(
            LegacyConversionScan scan, LegacyConversionStore store)
        {
            if (scan == null || store == null) return true;
            foreach (LegacyConversionClaim other in scan.OtherClaimsForBasename)
            {
                if (other == null) return true;
                byte[] digest = LegacySlotEvidence.Sha256(other.GetEncodedBytes());
                foreach (LegacyConversionDone done in scan.OtherDones)
                    if (done != null && LegacyConversionRecordBytes.SameBytes(
                            done.GetClaimSha256(), digest))
                        return true;
                if (CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.DirectoryExists(
                        store.StoreRoot(other.StoreId)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Returns the marker for this exact native claim without checking whether
        /// the selection is still current. A stale conversion-only read must
        /// remain recognizable so its native completion cannot fall through to
        /// loading the original world.
        /// </summary>
        internal static bool TryGetCurrentOriginalLoadSelection(
            LocalHostNativeReadClaim nativeReadClaim,
            out LegacyOriginalLoadSelection selection)
        {
            selection = null;
            if (nativeReadClaim == null || nativeReadClaim.NativeReadReceipt != null ||
                !nativeReadClaim.IsBinary || !nativeReadClaim.WasSelected)
                return false;

            if (selectedOriginalClaims.TryGetValue(nativeReadClaim,
                    out LegacyOriginalLoadSelection existing))
            {
                selection = existing;
                return true;
            }

            SaveSlotData slot = nativeReadClaim.Slot;
            if (slot == null || !lobbyHostReadApprovals.TryGetValue(slot,
                    out LegacyLobbyHostReadApproval approval) ||
                !approval.MatchesNativeClaimIdentity(nativeReadClaim) ||
                !approval.Continuation.TryBindNativeReadClaim(nativeReadClaim))
                return false;

            // This selection is a suppression marker even if files, UI, actor,
            // session or attempt became stale. Capture and conversion still
            // require currentness when the one-shot authority is consumed.
            var marker = new LegacyOriginalLoadSelection(nativeReadClaim,
                approval.Claim, approval.SourceGameTime, approval.Continuation);
            try
            {
                selectedOriginalClaims.Add(nativeReadClaim, marker);
                selection = marker;
                return true;
            }
            catch (ArgumentException)
            {
                if (selectedOriginalClaims.TryGetValue(nativeReadClaim,
                        out existing))
                {
                    selection = existing;
                    return true;
                }
                return false;
            }
        }

        internal static bool IsConversionOnly(
            LegacyOriginalLoadSelection selection) =>
            selection?.HostStartContinuation != null;

        internal static bool IsCurrentHostStartReadSource(
            SaveSlotData slot, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            LegacyConversionHostStartContinuation continuation)
        {
            if (!TryGetBoundHostStartReadClaim(slot, session, attempt,
                    continuation, out LocalHostNativeReadClaim claim))
                return false;
            return LocalHostNativeReadCoordinator
                .IsCurrentLegacyLobbyReadSource(claim);
        }

        internal static bool TryUnwindHostStartLoadingUi(
            SaveSlotData slot, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            LegacyConversionHostStartContinuation continuation)
        {
            return TryGetBoundHostStartReadClaim(slot, session, attempt,
                    continuation, out LocalHostNativeReadClaim claim) &&
                claim.TryHideOwnedLoadingOverlay();
        }

        private static bool TryGetBoundHostStartReadClaim(
            SaveSlotData slot, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            LegacyConversionHostStartContinuation continuation,
            out LocalHostNativeReadClaim claim)
        {
            claim = null;
            if (slot == null || session == null || attempt == null ||
                continuation == null ||
                !lobbyHostReadApprovals.TryGetValue(slot,
                    out LegacyLobbyHostReadApproval approval) ||
                !ReferenceEquals(approval.Session, session) ||
                !ReferenceEquals(approval.Attempt, attempt) ||
                !ReferenceEquals(approval.Continuation, continuation) ||
                !continuation.TryGetBoundNativeReadClaim(
                    out LocalHostNativeReadClaim bound) ||
                !approval.MatchesNativeClaimIdentity(bound) ||
                !selectedOriginalClaims.TryGetValue(bound,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection) ||
                !ReferenceEquals(selection.HostStartContinuation, continuation) ||
                !ReferenceEquals(selection.NativeReadClaim, bound))
                return false;

            claim = bound;
            return true;
        }

        /// <summary>
        /// True only inside the native menu's exact selected host-read call.
        /// The low-priority vanilla load prefix uses this to avoid marking the
        /// unpublished conversion read as a running lobby or arming a respawn
        /// side effect.
        /// </summary>
        internal static bool IsConversionOnlyLocalHostOnLoadSlot()
        {
            LocalHostNativeReadClaim claim =
                LocalHostNativeReadCoordinator.CurrentOnLoadSlotClaim;
            return claim != null &&
                TryGetCurrentOriginalLoadSelection(claim,
                    out LegacyOriginalLoadSelection selection) &&
                IsConversionOnly(selection);
        }

        /// <summary>
        /// Consumes the conversion-only admission once, for the exact selected
        /// read claim and its bound selection. This does not clear the marker.
        /// </summary>
        internal static bool TryConsumeForConversion(
            LegacyOriginalLoadSelection selection,
            LocalHostNativeReadClaim nativeReadClaim,
            out LegacyConversionClaim canonicalClaim)
        {
            canonicalClaim = null;
            if (selection == null || nativeReadClaim == null ||
                !selectedOriginalClaims.TryGetValue(nativeReadClaim,
                    out LegacyOriginalLoadSelection current) ||
                !ReferenceEquals(current, selection) ||
                !ReferenceEquals(selection.NativeReadClaim, nativeReadClaim) ||
                selection.Claim == null ||
                !IsConversionOnly(selection))
                return false;

            LegacyConversionHostStartContinuation continuation =
                selection.HostStartContinuation;
            if (!continuation.TryConsumeReadAuthorization(selection,
                    nativeReadClaim))
                return false;
            canonicalClaim = selection.Claim;
            return true;
        }

        internal static bool TryGetHostStartContinuation(
            LegacyOriginalLoadSelection selection,
            out LegacyConversionHostStartContinuation continuation)
        {
            continuation = selection?.HostStartContinuation;
            return continuation != null;
        }

        /// <summary>
        /// Associates a filed claim with one exact lobby row, actor session and
        /// unpublished attempt before SaveSystemPatches can reserve the native
        /// read. This is not a general production source admission.
        /// </summary>
        internal static bool TryRegisterHostStartSelection(
            SaveSlotData slot, ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, string folder, string basename,
            LegacyConversionClaim claim, float sourceGameTime,
            LegacyConversionHostStartContinuation continuation)
        {
            if (!LegacyConversionSwitch.IsEnabled || slot == null ||
                session?.Role != ActorOperationSessionRole.Host || attempt == null ||
                claim == null || continuation == null ||
                string.IsNullOrEmpty(folder) ||
                !string.Equals(slot.filename_no_extension, basename,
                    StringComparison.Ordinal) ||
                !string.Equals(claim.Basename, basename, StringComparison.Ordinal) ||
                claim.HostSteamId != session.LocalActorSteamId ||
                !attempt.MatchesSession(session) ||
                !LegacySlotNames.IsClaimSafe(basename) ||
                !LegacyOriginalSaveClockMath.Matches(slot.game_time,
                    sourceGameTime))
                return false;

            string normalizedFolder;
            try { normalizedFolder = NormalizeFolder(folder); }
            catch (Exception) { return false; }
            var approval = new LegacyLobbyHostReadApproval(slot, session,
                attempt, normalizedFolder, basename, claim, sourceGameTime,
                continuation);
            if (lobbyHostReadApprovals.TryGetValue(slot,
                    out LegacyLobbyHostReadApproval existing))
            {
                if (!existing.Continuation.IsTerminal) return false;
                lobbyHostReadApprovals.Remove(slot);
            }
            try
            {
                lobbyHostReadApprovals.Add(slot, approval);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        internal static void RetireHostStartSelection(
            SaveSlotData slot,
            LegacyConversionHostStartContinuation continuation)
        {
            if (slot != null && continuation != null &&
                lobbyHostReadApprovals.TryGetValue(slot,
                    out LegacyLobbyHostReadApproval approval) &&
                ReferenceEquals(approval.Continuation, continuation))
                lobbyHostReadApprovals.Remove(slot);
        }

        private static LegacyConversionHostStartContinuation
            TryBindLobbyHostReadApproval(LocalHostNativeReadClaim nativeReadClaim,
                LegacyConversionClaim selected,
                LegacySlotClassification classification)
        {
            if (nativeReadClaim == null || selected == null ||
                classification == null || nativeReadClaim.Slot == null ||
                !lobbyHostReadApprovals.TryGetValue(nativeReadClaim.Slot,
                    out LegacyLobbyHostReadApproval approval) ||
                !approval.MatchesNativeClaimIdentity(nativeReadClaim) ||
                !LegacyConversionRecordBytes.SameBytes(
                    selected.GetEncodedBytes(), approval.Claim.GetEncodedBytes()) ||
                !approval.MatchesClassification(classification) ||
                !approval.Continuation.IsCurrent() ||
                !approval.Continuation.TryBindNativeReadClaim(nativeReadClaim))
                return null;
            return approval.Continuation;
        }

        private static string NormalizeFolder(string folder) =>
            Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);

        private static bool SafeCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent != null && isCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool SameClassification(LegacySlotClassification left,
            LegacySlotClassification right) => left != null && right != null &&
            left.Outcome == right.Outcome && left.HostSteamId == right.HostSteamId &&
            left.WorldSeed == right.WorldSeed &&
            string.Equals(left.Basename, right.Basename, StringComparison.Ordinal) &&
            LegacyConversionRecordBytes.SameBytes(left.GetDatSha256(),
                right.GetDatSha256()) &&
            LegacyConversionRecordBytes.SameBytes(left.GetInfoSha256(),
                right.GetInfoSha256()) && SameRoster(left.Roster, right.Roster);

        private static bool SameClaim(LegacyConversionClaim left,
            LegacyConversionClaim right) => left == null || right == null
            ? left == null && right == null
            : LegacyConversionRecordBytes.SameBytes(left.GetEncodedBytes(),
                right.GetEncodedBytes());

        private static string LegacySlotReasonText(LegacySlotReason reason)
        {
            try { return LegacyConversionWording.Reason(reason); }
            catch (Exception) { return "the selected older co-op save is not safe to convert"; }
        }

        private sealed class LegacyLobbyHostReadApproval
        {
            internal LegacyLobbyHostReadApproval(SaveSlotData slot,
                ActorOperationSessionBinding session,
                WorldEntryLoadAttempt attempt, string folder, string basename,
                LegacyConversionClaim claim, float sourceGameTime,
                LegacyConversionHostStartContinuation continuation)
            {
                Slot = slot;
                Session = session;
                Attempt = attempt;
                Folder = folder;
                Basename = basename;
                Claim = claim;
                SourceGameTime = sourceGameTime;
                Continuation = continuation;
            }

            internal SaveSlotData Slot { get; }
            internal ActorOperationSessionBinding Session { get; }
            internal WorldEntryLoadAttempt Attempt { get; }
            internal string Folder { get; }
            internal string Basename { get; }
            internal LegacyConversionClaim Claim { get; }
            internal float SourceGameTime { get; }
            internal LegacyConversionHostStartContinuation Continuation { get; }

            internal bool MatchesClassification(
                LegacySlotClassification classification) =>
                classification != null && classification.IsConvertible &&
                classification.HostSteamId == Claim.HostSteamId &&
                classification.WorldSeed == Claim.WorldSeed &&
                string.Equals(classification.Basename, Basename,
                    StringComparison.Ordinal) &&
                LegacyConversionRecordBytes.SameBytes(
                    classification.GetDatSha256(), Claim.GetDatSha256()) &&
                LegacyConversionRecordBytes.SameBytes(
                    classification.GetInfoSha256(), Claim.GetInfoSha256());

            internal bool MatchesNativeClaimIdentity(
                LocalHostNativeReadClaim nativeReadClaim)
            {
                if (nativeReadClaim == null ||
                    !ReferenceEquals(nativeReadClaim.Slot, Slot) ||
                    !ReferenceEquals(nativeReadClaim.Session, Session) ||
                    !ReferenceEquals(nativeReadClaim.Attempt, Attempt) ||
                    !string.Equals(nativeReadClaim.Filename, Basename,
                        StringComparison.Ordinal) || !nativeReadClaim.IsBinary ||
                    nativeReadClaim.NativeReadReceipt != null)
                    return false;
                try
                {
                    return string.Equals(NormalizeFolder(nativeReadClaim.Folder),
                        Folder, Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal);
                }
                catch (Exception) { return false; }
            }
        }
    }

    internal enum LegacyLobbyHostStartKind : byte
    {
        Ordinary = 0,
        NeedsConfirmation = 1,
        Completed = 2,
        Unsafe = 3
    }

    internal sealed class LegacyLobbyHostStartInspection
    {
        private LegacyLobbyHostStartInspection(LegacyLobbyHostStartKind kind,
            LegacySlotClassification classification, LegacyConversionClaim claim,
            string typedBasename, string reason,
            CheckpointNativeMaterializationReadReceipt verifiedReceipt = null)
        {
            Kind = kind;
            Classification = classification;
            Claim = claim;
            TypedBasename = typedBasename;
            Reason = reason ?? string.Empty;
            VerifiedReceipt = verifiedReceipt;
        }

        internal LegacyLobbyHostStartKind Kind { get; }
        internal LegacySlotClassification Classification { get; }
        internal LegacyConversionClaim Claim { get; }
        internal string TypedBasename { get; }
        internal string Reason { get; }
        internal CheckpointNativeMaterializationReadReceipt VerifiedReceipt { get; }

        internal static LegacyLobbyHostStartInspection Ordinary(
            LegacySlotClassification classification) =>
            new LegacyLobbyHostStartInspection(LegacyLobbyHostStartKind.Ordinary,
                classification, null, null, null);

        internal static LegacyLobbyHostStartInspection NeedsConfirmation(
            LegacySlotClassification classification, LegacyConversionClaim claim) =>
            new LegacyLobbyHostStartInspection(
                LegacyLobbyHostStartKind.NeedsConfirmation, classification,
                claim, null, null);

        internal static LegacyLobbyHostStartInspection Completed(
            LegacySlotClassification classification, LegacyConversionClaim claim,
            string typedBasename,
            CheckpointNativeMaterializationReadReceipt verifiedReceipt) =>
            new LegacyLobbyHostStartInspection(LegacyLobbyHostStartKind.Completed,
                classification, claim, typedBasename, null, verifiedReceipt);

        internal static LegacyLobbyHostStartInspection Unsafe(string reason,
            LegacySlotClassification classification = null,
            LegacyConversionClaim claim = null) =>
            new LegacyLobbyHostStartInspection(LegacyLobbyHostStartKind.Unsafe,
                classification, claim, null, reason);
    }

    /// <summary>
    /// Opaque, one-read host lobby authorization. It remains as the selection's
    /// conversion-only marker after the read authority is consumed.
    /// </summary>
    internal sealed class LegacyConversionHostStartContinuation
    {
        private readonly Func<bool> isCurrent;
        private readonly Func<string, bool> complete;
        private readonly Action<string> abort;
        private LocalHostNativeReadClaim nativeReadClaim;
        private int consumed;
        private int terminal;

        internal LegacyConversionHostStartContinuation(Func<bool> isCurrent,
            Func<string, bool> complete, Action<string> abort)
        {
            this.isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent));
            this.complete = complete ?? throw new ArgumentNullException(nameof(complete));
            this.abort = abort ?? throw new ArgumentNullException(nameof(abort));
        }

        internal bool IsTerminal => Volatile.Read(ref terminal) != 0;

        internal bool IsCurrent()
        {
            if (IsTerminal) return false;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        internal bool CompleteManagedHandoff(string typedBasename)
        {
            if (!LegacySlotNames.IsTypedCampaignName(typedBasename) ||
                !IsCurrent() || Interlocked.CompareExchange(ref terminal, 1, 0) != 0)
                return false;
            try
            {
                if (complete(typedBasename)) return true;
                abort("the verified managed save could not be selected in the lobby");
                return false;
            }
            catch (Exception ex)
            {
                try { abort("the managed lobby handoff failed (" +
                    ex.GetType().Name + ")"); }
                catch (Exception) { }
                return false;
            }
        }

        internal bool AbortConversionOnly(string reason)
        {
            if (Interlocked.CompareExchange(ref terminal, 1, 0) != 0)
                return false;
            try { abort(string.IsNullOrEmpty(reason)
                ? "the conversion-only read was refused" : reason); }
            catch (Exception) { }
            return true;
        }

        internal bool TryBindNativeReadClaim(LocalHostNativeReadClaim claim)
        {
            if (claim == null) return false;
            LocalHostNativeReadClaim bound = Interlocked.CompareExchange(
                ref nativeReadClaim, claim, null);
            return bound == null || ReferenceEquals(bound, claim);
        }

        internal bool TryGetBoundNativeReadClaim(
            out LocalHostNativeReadClaim claim)
        {
            claim = Volatile.Read(ref nativeReadClaim);
            return claim != null;
        }

        internal bool TryConsumeReadAuthorization(
            LegacyOriginalLoadSelection selection,
            LocalHostNativeReadClaim claim)
        {
            if (selection == null || claim == null ||
                !ReferenceEquals(selection.HostStartContinuation, this) ||
                !ReferenceEquals(selection.NativeReadClaim, claim) ||
                !ReferenceEquals(Volatile.Read(ref nativeReadClaim), claim) ||
                !IsCurrent() || Interlocked.CompareExchange(ref consumed, 1, 0) != 0)
                return false;
            return IsCurrent();
        }

    }
}
