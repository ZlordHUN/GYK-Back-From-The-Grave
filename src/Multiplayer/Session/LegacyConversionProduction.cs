using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The game-bound wiring for legacy conversion. The classifier and durable model remain
    /// available for review and for model tests, but production refuses new or interrupted
    /// conversion work until a supported legacy source format proves a lossless personal record.
    /// A completed conversion still reopens through the normal typed campaign route.
    /// </summary>
    internal static partial class LegacyConversionProduction
    {
        private static readonly ConditionalWeakTable<LocalHostNativeReadClaim,
            LegacyOriginalLoadSelection> selectedOriginalClaims =
                new ConditionalWeakTable<LocalHostNativeReadClaim, LegacyOriginalLoadSelection>();

        /// <summary>
        /// The seed reader a classification of real saves uses. Building it runs no
        /// probe; each read asks <see cref="NativeSaveIngressProfile"/> for the
        /// verified binary profile (the serializer compatibility probes run on
        /// the first read, then the answer is cached) and walks the whole frame with it.
        /// Main thread only, like every other caller of that profile.
        /// </summary>
        internal static ILegacyDatSeedReader CreateSeedReader() =>
            new LegacyDatSeedReader(NativeSaveIngressProfile.TryGetBinaryProfile);

        /// <summary>
        /// The typed admission used when reopening an already completed conversion.
        /// An incomplete conversion is refused before it reaches this admission or
        /// adopts any staged work.
        /// </summary>
        internal static ICompleteCheckpointTypedAdmission CreateTypedAdmission()
        {
            if (!CompleteCheckpointTypedAdmission.TryCreate(
                    new NativeSavePreflightAdmission(NativeSaveIngressProfile.TryGetBinaryProfile,
                        announceLoadingHold: false),
                    new TypedCapsuleCharacterAdmission(),
                    new LegacyConversionArtifactEvidenceRefusal(),
                    out CompleteCheckpointTypedAdmission admission))
                throw new InvalidOperationException("the legacy conversion's typed admission could not be built");
            return admission;
        }

        /// <summary>
        /// Installs the selected legacy source's passive baseline as soon as
        /// the bounded binary decoder returns, before permit completion or any
        /// callback-capable validation can inspect or alter the decoded graph.
        /// Unselected, disabled, typed and JSON reads return without personal
        /// data access.
        /// </summary>
        internal static void NoteNativeHostDecodedRoot(
            LocalHostNativeReadClaim claim, byte[] decodedBytes, GameSave decoded)
        {
            if (!LegacyConversionSwitch.IsEnabled || claim == null ||
                !claim.IsBinary || claim.NativeReadReceipt != null ||
                decodedBytes == null || decoded == null ||
                !selectedOriginalClaims.TryGetValue(claim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection))
                return;

            try
            {
                JoinerProfileManager profiles = JoinerProfileManager.Instance;
                if (profiles == null ||
                    !profiles.TryCaptureLegacyOriginalLoadBaseline(selection, claim,
                        decodedBytes, decoded, out _))
                    selection.RefuseCapture();
            }
            catch (Exception)
            {
                selection.RefuseCapture();
            }
        }

        /// <summary>Captures content from a current selected original native read, if bound.</summary>
        internal static void NoteNativeHostLoaded(LocalHostNativeReadClaim claim,
            byte[] decodedBytes, GameSave decoded)
        {
            if (!LegacyConversionSwitch.IsEnabled || claim == null ||
                decodedBytes == null || decoded == null ||
                !selectedOriginalClaims.TryGetValue(claim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection))
                return;

            JoinerProfileManager profiles = JoinerProfileManager.Instance;
            LegacyOriginalLoadCapture capture = null;
            LegacyOriginalLoadCapture consumed = null;
            string refusal = "the profile manager is unavailable";
            if (profiles == null ||
                !profiles.TryCaptureLegacyOriginalLoadRecord(
                    selection, claim, decodedBytes, decoded,
                    out capture, out refusal) ||
                capture == null ||
                !TryGetCurrentOriginalLoadCapture(claim, out consumed) ||
                !ReferenceEquals(capture, consumed))
            {
                selection.RefuseCapture();
                CoopMod.Logger.LogInfo("[LegacyConversion] Original source record was refused: " +
                    (string.IsNullOrEmpty(refusal) ? "unknown" : refusal));
            }
        }

        /// <summary>
        /// Attaches only a pre-existing, exact durable legacy claim to this
        /// already-authenticated host-start selection. This is a read-only
        /// classification; it never mints or writes a conversion claim.
        /// </summary>
        internal static bool TryBindExistingClaimForNativeStart(
            LocalHostNativeReadClaim nativeReadClaim)
        {
            bool bound = TryBindExistingClaimForNativeStartCore(nativeReadClaim);
            if (!bound && nativeReadClaim != null &&
                TryGetCurrentOriginalLoadSelection(nativeReadClaim,
                    out LegacyOriginalLoadSelection marker) &&
                IsConversionOnly(marker))
            {
                // Retain completion suppression for this exact intended read,
                // while ensuring an unvalidated/stale native selection cannot
                // produce a host character capture.
                marker.RefuseCapture();
            }
            return bound;
        }

        private static bool TryBindExistingClaimForNativeStartCore(
            LocalHostNativeReadClaim nativeReadClaim)
        {
            if (!LegacyConversionSwitch.IsEnabled || nativeReadClaim == null ||
                nativeReadClaim.NativeReadReceipt != null || !nativeReadClaim.IsBinary ||
                !nativeReadClaim.WasSelected ||
                !nativeReadClaim.IsCurrentBeforeSelection())
                return false;
            if (selectedOriginalClaims.TryGetValue(nativeReadClaim, out _))
                return false;

            try
            {
                ActorOperationSessionBinding session = nativeReadClaim.Session;
                ulong owner = session?.LocalActorSteamId ?? 0UL;
                if (owner == 0UL || session.Role != ActorOperationSessionRole.Host ||
                    session.HostSteamId != owner ||
                    !string.Equals(nativeReadClaim.Filename,
                        nativeReadClaim.Slot?.filename_no_extension,
                        StringComparison.Ordinal))
                    return false;

                var reader = new LegacyFolderFileReader(nativeReadClaim.Folder);
                LegacySlotClassification classification = LegacySlotClassifier.Classify(
                    reader, CreateSeedReader(), nativeReadClaim.Filename, owner);
                if (classification == null || !classification.IsConvertible ||
                    classification.HostSteamId != owner ||
                    classification.WorldSeed < 0 ||
                    !nativeReadClaim.IsCurrentBeforeSelection())
                    return false;

                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                        nativeReadClaim.Folder, out string catalogRoot) ||
                    string.IsNullOrEmpty(catalogRoot))
                    return false;
                var store = new LegacyConversionStore(catalogRoot,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                byte[] key = classification.ComputeClaimKey();
                if (key == null || !store.TryScan(nativeReadClaim.Filename,
                        key, out LegacyConversionScan scan,
                        out LegacyConversionStoreFailure scanFailure) ||
                    scan == null || scan.ClaimUnreadable || scan.DoneUnreadable ||
                    HasConflictingCompletedSource(scan, store) || scan.Claim == null ||
                    scanFailure != LegacyConversionStoreFailure.None)
                    return false;

                LegacyConversionClaim selected = scan.Claim;
                if (!ExactClaimMatchesSelection(selected, classification, owner))
                    return false;

                LegacyConversionHostStartContinuation hostStartContinuation =
                    TryBindLobbyHostReadApproval(nativeReadClaim, selected,
                        classification);
                bool hasClaimStore =
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.DirectoryExists(
                        store.StoreRoot(selected.StoreId));
                if ((hasClaimStore || scan.Done != null ||
                     CheckpointPublicationStore.DefaultFilesForAuxiliaryStores.FileExists(
                         store.OriginPath(selected.GetKey()))) &&
                    hostStartContinuation == null)
                    return false;
                if (scan.Done != null &&
                    (!LegacyConversionRecordBytes.SameBytes(
                        scan.Done.GetClaimSha256(),
                        LegacySlotEvidence.Sha256(selected.GetEncodedBytes())) ||
                     scan.Done.Head == null ||
                     scan.Done.Head.CampaignId != selected.CampaignId))
                    return false;

                LegacyFileRead info = reader.Read(
                    nativeReadClaim.Filename + LegacySlotEvidence.InfoSuffix,
                    LegacySlotEvidence.MaximumInfoBytes);
                if (info.State != LegacyFileState.Present ||
                    !LegacyConversionRecordBytes.SameBytes(
                        LegacySlotEvidence.Sha256(info.Bytes), selected.GetInfoSha256()) ||
                    !CheckpointNativeMetadata.TryDecode(info.Bytes,
                        out CheckpointNativeMetadata metadata, out _) ||
                    metadata == null || !SameFloatBits(metadata.GameTime,
                        nativeReadClaim.Slot.game_time) ||
                    !nativeReadClaim.IsCurrentBeforeSelection())
                    return false;

                var binding = new LegacyOriginalLoadSelection(nativeReadClaim,
                    selected, metadata.GameTime, hostStartContinuation);
                selectedOriginalClaims.Remove(nativeReadClaim);
                selectedOriginalClaims.Add(nativeReadClaim, binding);
                return nativeReadClaim.IsCurrentBeforeSelection();
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Read-only consumer for one matching current native-read/legacy-claim
        /// pair. It returns an immutable capsule candidate and performs no
        /// publication or file write.
        /// </summary>
        internal static bool TryGetCurrentOriginalLoadCapture(
            LocalHostNativeReadClaim nativeReadClaim,
            out LegacyOriginalLoadCapture capture)
        {
            capture = null;
            if (!LegacyConversionSwitch.IsEnabled || nativeReadClaim == null ||
                !selectedOriginalClaims.TryGetValue(nativeReadClaim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection) ||
                !selection.TryGetCurrentCapture(selection.Claim,
                    out LegacyOriginalLoadCapture candidate) || candidate == null)
                return false;
            capture = candidate;
            return true;
        }

        internal static bool TryGetCurrentOriginalLoadCapture(
            LocalHostNativeReadClaim nativeReadClaim,
            LegacyConversionClaim expectedClaim,
            out LegacyOriginalLoadCapture capture)
        {
            capture = null;
            if (!LegacyConversionSwitch.IsEnabled || nativeReadClaim == null ||
                expectedClaim == null ||
                !selectedOriginalClaims.TryGetValue(nativeReadClaim,
                    out LegacyOriginalLoadSelection selection) ||
                !IsConversionOnly(selection) ||
                !selection.TryGetCurrentCapture(expectedClaim,
                    out LegacyOriginalLoadCapture candidate) || candidate == null)
                return false;
            capture = candidate;
            return true;
        }

        private static bool ExactClaimMatchesSelection(
            LegacyConversionClaim claim,
            LegacySlotClassification classification, ulong expectedOwner)
        {
            if (claim == null || classification == null ||
                !classification.IsConvertible || expectedOwner == 0UL ||
                claim.HostSteamId != expectedOwner ||
                claim.WorldSeed != classification.WorldSeed ||
                claim.CampaignId == Guid.Empty || claim.StoreId == Guid.Empty ||
                claim.OperationId == Guid.Empty || claim.StageId == Guid.Empty ||
                !string.Equals(claim.Basename, classification.Basename,
                    StringComparison.Ordinal) ||
                !LegacyConversionRecordBytes.SameBytes(claim.GetDatSha256(),
                    classification.GetDatSha256()) ||
                !LegacyConversionRecordBytes.SameBytes(claim.GetInfoSha256(),
                    classification.GetInfoSha256()) ||
                !SameRoster(claim.Roster, classification.Roster))
                return false;

            if (classification.HostBinding == LegacyHostBinding.Sidecar)
                return claim.HostBinding == LegacyHostBinding.Sidecar;
            return classification.Outcome == LegacySlotOutcome.ConvertibleNeedsConfirmation &&
                claim.HostBinding == LegacyHostBinding.UserConfirmed;
        }

        private static bool SameRoster(LegacyRoster left, LegacyRoster right)
        {
            if (left == null || right == null || left.Count != right.Count) return false;
            for (int index = 0; index < left.Count; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        private static bool SameFloatBits(float left, float right) =>
            LegacyOriginalSaveClockMath.Matches(left, right);

        /// <summary>There is no deferred production capture while source admission is unsupported.</summary>
        internal static void Tick() { }

        internal static LegacyConversionCoordinator CreateCoordinator() =>
            new LegacyConversionCoordinator(CreateSeedReader(), new UnsupportedLegacyLiveSource(),
                logSink: line => CoopMod.Logger.LogInfo(line),
                typedAdmission: CreateTypedAdmission(),
                captureSourceAdmission: LegacyConversionCaptureSourceAdmissions.UnsupportedLegacySources,
                requireNativeImportWitness: true,
                rootDigestReader: NativeRootDigestProduction.TryReadRootDigestSet);

        internal static LegacyConversionSelection CreateSelection() =>
            new LegacyConversionSelection(CreateCoordinator());

        internal static LegacyConversionMenu CreateMenu() => new LegacyConversionMenu(CreateSeedReader());

        // No game-bound producer is connected to the production coordinator. This is a
        // second fail-closed boundary if a future call is added without source admission.
        private sealed class UnsupportedLegacyLiveSource : ILegacyConversionLive
        {
            public bool TryLoadAndCaptureHost(LegacyConversionClaim claim,
                Func<bool> isCurrent, out LegacyConversionLiveCapture capture,
                out LegacyConversionLiveRefusal refusal)
            {
                capture = null;
                refusal = LegacyConversionLiveRefusal.NotNow;
                return false;
            }
        }

        // The typed admission reads the character body with the profile's own reader.
        private sealed class TypedCapsuleCharacterAdmission : ICompleteCheckpointCharacterAdmission
        {
            public bool TryAdmit(byte[] exactRecord, ulong expectedSteamId, Func<bool> isCurrent,
                out CampaignCharacterRecordFrame frame, out CheckpointCharacterPosition position,
                out bool hasExactResiduals, out CampaignCharacterRecordFailure failure)
                => JoinerProfileManager.TryReadTypedCapsule(exactRecord, expectedSteamId,
                    isCurrent, out frame, out position, out _, out hasExactResiduals, out failure);
        }
    }

    /// <summary>
    /// One exact selected legacy claim bound to one authenticated native load.
    /// It is process-local admission state, never a new persisted claim.
    /// </summary>
    internal sealed class LegacyOriginalLoadSelection
    {
        private readonly LocalHostNativeReadClaim nativeReadClaim;
        private readonly float originalGameTime;
        private int captureState;
        private byte[] exactDatBytes;
        private byte[] exactDatSnapshot;
        private byte[] exactDatDigest;
        private GameSave decodedSave;
        private LegacyOriginalLoadBaseline originalBaseline;
        private object postDecodeSource;
        private LegacyOriginalLoadCapture capture;

        internal LegacyOriginalLoadSelection(LocalHostNativeReadClaim readClaim,
            LegacyConversionClaim selectedClaim, float sourceGameTime,
            LegacyConversionHostStartContinuation hostStartContinuation = null)
        {
            nativeReadClaim = readClaim ?? throw new ArgumentNullException(nameof(readClaim));
            Claim = selectedClaim ?? throw new ArgumentNullException(nameof(selectedClaim));
            originalGameTime = sourceGameTime;
            HostStartContinuation = hostStartContinuation;
        }

        internal LegacyConversionClaim Claim { get; }
        internal LocalHostNativeReadClaim NativeReadClaim => nativeReadClaim;
        internal float OriginalGameTime => originalGameTime;
        internal LegacyConversionHostStartContinuation HostStartContinuation { get; }

        /// <summary>
        /// Reserves this selected binary read before original personal content
        /// is passively pinned. This local transition makes no native, Steam,
        /// resolver, profile, or ownership-mapper calls.
        /// </summary>
        internal bool TryReserveCapture(LocalHostNativeReadClaim readClaim,
            byte[] bytes, GameSave save)
        {
            if (!ReferenceEquals(nativeReadClaim, readClaim) || bytes == null ||
                save == null || !LegacyConversionSwitch.IsEnabled ||
                Interlocked.CompareExchange(ref captureState, 4, 0) != 0)
                return false;
            try
            {
                byte[] snapshot = (byte[])bytes.Clone();
                byte[] digest = HashBytes(snapshot);
                if (snapshot.LongLength != readClaim.FileLength ||
                    !LegacyConversionRecordBytes.SameBytes(digest, Claim.GetDatSha256()))
                {
                    Interlocked.Exchange(ref captureState, 3);
                    return false;
                }
                exactDatBytes = bytes;
                exactDatSnapshot = snapshot;
                exactDatDigest = digest;
                decodedSave = save;
                return true;
            }
            catch (Exception)
            {
                Interlocked.Exchange(ref captureState, 3);
                return false;
            }
        }

        internal bool TryBeginCapture(LocalHostNativeReadClaim readClaim,
            byte[] bytes, GameSave save, out object sourceIdentity,
            out string refusal)
        {
            sourceIdentity = null;
            refusal = "the original native read no longer owns this legacy selection";
            if (!ReferenceEquals(nativeReadClaim, readClaim) || bytes == null ||
                save == null || !LegacyConversionSwitch.IsEnabled ||
                Volatile.Read(ref captureState) != 4 ||
                !ReferenceEquals(exactDatBytes, bytes) ||
                !ReferenceEquals(decodedSave, save) || !BytesMatchSnapshot())
                return false;

            if (!LocalHostNativeReadCoordinator.TryObserveLegacyOriginalPostDecodeSource(
                    nativeReadClaim, bytes, save, out object source) || source == null ||
                !LocalHostNativeReadCoordinator.IsLegacyOriginalPostDecodeSourceCurrent(
                    source, nativeReadClaim, bytes, save) ||
                !LegacyConversionRecordBytes.SameBytes(
                    exactDatDigest, Claim.GetDatSha256()) ||
                !SameFloatBits(nativeReadClaim.Slot?.game_time ?? float.NaN,
                    originalGameTime))
            {
                Interlocked.Exchange(ref captureState, 3);
                return false;
            }
            postDecodeSource = source;
            if (Interlocked.CompareExchange(ref captureState, 1, 4) != 4)
            {
                Interlocked.Exchange(ref captureState, 3);
                return false;
            }
            if (!IsCurrentCapture(readClaim, source, bytes, save))
            {
                Interlocked.Exchange(ref captureState, 3);
                return false;
            }
            sourceIdentity = source;
            refusal = string.Empty;
            return true;
        }

        internal bool IsCurrentCapture(LocalHostNativeReadClaim readClaim,
            object sourceIdentity, byte[] bytes, GameSave save)
        {
            int state = Volatile.Read(ref captureState);
            return (state == 1 || state == 2) &&
                LegacyConversionSwitch.IsEnabled &&
                ReferenceEquals(nativeReadClaim, readClaim) &&
                ReferenceEquals(exactDatBytes, bytes) &&
                BytesMatchSnapshot() &&
                ReferenceEquals(decodedSave, save) &&
                ReferenceEquals(postDecodeSource, sourceIdentity) &&
                SameFloatBits(nativeReadClaim.Slot?.game_time ?? float.NaN,
                    originalGameTime) &&
                LocalHostNativeReadCoordinator.IsLegacyOriginalPostDecodeSourceCurrent(
                    sourceIdentity, readClaim, bytes, save);
        }

        internal bool IsCurrentSourceSnapshot(byte[] bytes, GameSave save)
        {
            int state = Volatile.Read(ref captureState);
            return (state == 4 || state == 1 || state == 2) &&
                LegacyConversionSwitch.IsEnabled &&
                ReferenceEquals(exactDatBytes, bytes) && BytesMatchSnapshot() &&
                ReferenceEquals(decodedSave, save) &&
                SameFloatBits(nativeReadClaim.Slot?.game_time ?? float.NaN,
                    originalGameTime);
        }

        internal bool TryBindOriginalBaseline(LegacyOriginalLoadBaseline baseline)
        {
            if (baseline == null || Volatile.Read(ref captureState) != 4 ||
                !ReferenceEquals(baseline.Save, decodedSave) ||
                !BytesMatchSnapshot() ||
                Interlocked.CompareExchange(ref originalBaseline, baseline, null) != null)
                return false;
            return baseline.PersonalSourceCurrent() && BytesMatchSnapshot();
        }

        internal bool TryGetCurrentOriginalBaseline(byte[] bytes, GameSave save,
            out LegacyOriginalLoadBaseline baseline)
        {
            baseline = Volatile.Read(ref originalBaseline);
            return baseline != null && Volatile.Read(ref captureState) == 4 &&
                ReferenceEquals(baseline.Save, save) && ReferenceEquals(save, decodedSave) &&
                IsCurrentSourceSnapshot(bytes, save) &&
                baseline.Clock.IsStillCurrent() && baseline.PersonalSourceCurrent();
        }

        internal bool TryGetReservedDatDigest(out byte[] digest)
        {
            digest = null;
            int state = Volatile.Read(ref captureState);
            if ((state != 1 && state != 2) || exactDatDigest == null ||
                !BytesMatchSnapshot()) return false;
            digest = (byte[])exactDatDigest.Clone();
            return true;
        }

        internal bool IsCurrentCandidate(object sourceIdentity, GameSave save,
            byte[] loadedDatSha256, LegacyConversionClaim expectedClaim) =>
            (Volatile.Read(ref captureState) == 1 ||
                Volatile.Read(ref captureState) == 2) &&
            LegacyConversionClaimCodec.SameCanonicalClaim(Claim, expectedClaim) &&
            ReferenceEquals(decodedSave, save) &&
            ReferenceEquals(postDecodeSource, sourceIdentity) &&
            LegacyConversionSwitch.IsEnabled &&
            LegacyConversionRecordBytes.SameBytes(
                Claim.GetDatSha256(), loadedDatSha256) &&
            LegacyConversionRecordBytes.SameBytes(
                exactDatDigest, loadedDatSha256) && BytesMatchSnapshot() &&
            SameFloatBits(nativeReadClaim.Slot?.game_time ?? float.NaN,
                originalGameTime) &&
            LocalHostNativeReadCoordinator.IsLegacyOriginalPostDecodeSourceCurrent(
                sourceIdentity, nativeReadClaim, exactDatBytes, save);

        internal bool CompleteCapture(LegacyOriginalLoadCapture candidate)
        {
            if (candidate == null || Volatile.Read(ref captureState) != 1 ||
                !candidate.IsCurrentFor(Claim)) return false;
            capture = candidate;
            return Interlocked.CompareExchange(ref captureState, 2, 1) == 1 &&
                candidate.IsCurrentFor(Claim);
        }

        internal bool TryGetCurrentCapture(LegacyConversionClaim expectedClaim,
            out LegacyOriginalLoadCapture candidate)
        {
            candidate = null;
            LegacyOriginalLoadCapture current = capture;
            if (Volatile.Read(ref captureState) != 2 || current == null ||
                !LegacyConversionClaimCodec.SameCanonicalClaim(Claim, expectedClaim) ||
                !current.IsCurrentFor(expectedClaim)) return false;
            candidate = current;
            return true;
        }

        internal void RefuseCapture()
        {
            if (Interlocked.CompareExchange(ref captureState, 3, 2) == 2) return;
            if (Interlocked.CompareExchange(ref captureState, 3, 1) == 1) return;
            Interlocked.CompareExchange(ref captureState, 3, 0);
            Interlocked.CompareExchange(ref captureState, 3, 4);
        }

        private bool BytesMatchSnapshot() => exactDatBytes != null &&
            exactDatSnapshot != null && exactDatBytes.Length == exactDatSnapshot.Length &&
            LegacyConversionRecordBytes.SameBytes(exactDatBytes, exactDatSnapshot);

        private static bool SameFloatBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static byte[] HashBytes(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }
    }
}
