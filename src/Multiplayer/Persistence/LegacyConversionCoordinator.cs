using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The one switch for converting a legacy co-op save into a typed campaign. It
    /// is off by default. Slice L3 gave the conversion its callers (the save-slot
    /// selection, the save menu and the live step), every one of which asks this
    /// switch first, so with the switch off the game behaves exactly as it did
    /// before the conversion existed. Slice L5a added the one production setter: the
    /// <c>[Saves] EnableLegacyConversion</c> setting, bound once by <c>ModConfig</c>
    /// through <see cref="BindSetting"/> and read live (default off). Tests turn it
    /// on with <see cref="EnabledForScope"/>. A source scan in the tests pins which
    /// files may name the switch and that nothing else sets it.
    /// </summary>
    internal static class LegacyConversionSwitch
    {
        private static int enabled;
        private static Func<bool> setting;

        internal static bool IsEnabled => Volatile.Read(ref enabled) != 0 || SettingIsOn();

        /// <summary>
        /// Binds the production setting's reader (the config entry's value), replacing any earlier
        /// one; the returned scope restores the earlier reader. An unreadable setting is off.
        /// </summary>
        internal static IDisposable BindSetting(Func<bool> read)
        {
            Func<bool> previous = Interlocked.Exchange(ref setting, read);
            return new SettingScope(previous);
        }

        private static bool SettingIsOn()
        {
            Func<bool> read = Volatile.Read(ref setting);
            if (read == null) return false;
            try { return read(); }
            catch (Exception) { return false; }
        }

        private sealed class SettingScope : IDisposable
        {
            private readonly Func<bool> previous;
            private int disposed;

            internal SettingScope(Func<bool> previous) { this.previous = previous; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Exchange(ref setting, previous);
            }
        }

        /// <summary>
        /// Turns the switch on until the scope is disposed, which restores what it was. The name
        /// is deliberately not <c>EnableScope</c>: another suite pins that token to the host
        /// checkpoint adapter file alone.
        /// </summary>
        internal static IDisposable EnabledForScope() => new Scope(1);

        private sealed class Scope : IDisposable
        {
            private readonly int previous;
            private int disposed;

            internal Scope(int value)
            {
                previous = Interlocked.Exchange(ref enabled, value);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0) Volatile.Write(ref enabled, previous);
            }
        }
    }

    /// <summary>How one attempt to convert a legacy slot ended.</summary>
    internal enum LegacyConversionStatus : byte
    {
        /// <summary>The switch is off. Nothing was read, written or asked.</summary>
        Disabled = 0,

        /// <summary>The request is not a host start of a named slot. Nothing was read or written.</summary>
        NotApplicable = 1,

        /// <summary>The slot is not a legacy co-op host save. Nothing was written.</summary>
        NotLegacy = 2,

        /// <summary>
        /// The slot converts only after its owner confirms once that it is their own
        /// (D7a); that confirmation is a later slice, so it is left unconverted.
        /// </summary>
        NeedsConfirmation = 3,

        /// <summary>
        /// Unsafe or unclear. Nothing more is published, nothing is guessed, the
        /// slot stays playable the old way, and the reason is logged.
        /// </summary>
        Quarantined = 4,

        /// <summary>
        /// The conversion could not finish now, or production lacks source
        /// provenance needed to start it. A later selection may resume only when
        /// the returned reason allows it. No half-finished campaign is visible.
        /// </summary>
        Deferred = 5,

        /// <summary>This attempt finished the conversion.</summary>
        Converted = 6,

        /// <summary>An earlier attempt finished it; the typed campaign is the slot to open.</summary>
        AlreadyConverted = 7
    }

    /// <summary>
    /// Why an attempt ended as it did, beyond the classifier's own
    /// <see cref="LegacySlotReason"/>. The values are not persisted.
    /// </summary>
    internal enum LegacyConversionReason : byte
    {
        None = 0,

        // Disabled / not applicable.
        SwitchOff = 1,
        NotHostStart = 2,
        InvalidRequest = 3,

        // The classifier decided (see LegacyConversionResult.Classification).
        ClassifierVerdict = 10,

        // Deferred: no publication was made; the reason says whether work can resume.
        CatalogUnavailable = 20,
        ClaimStoreUnavailable = 21,
        LiveUnavailable = 22,
        LiveRefused = 23,
        LiveSourceMismatch = 24, // L4: quarantines (the loaded bytes are not the claimed save's)
        CaptureNotKept = 25,
        SourceChanged = 26,
        CopyFailed = 27,
        StoreNotCreated = 28,
        PublicationRefused = 29,
        SelectionRefused = 30,
        MaterializationRefused = 31,
        OutcomeNotRecorded = 32,
        Superseded = 33,
        Fault = 34,
        AdmissionUnavailable = 35,
        CaptureSourceUnsupported = 36,

        // Quarantined: durable evidence disagrees with the slot or with itself.
        ClaimUnreadable = 40,
        ClaimMismatch = 41,
        OutcomeUnreadable = 42,
        SourceChangedSinceConversion = 43,
        SourceChangedDuringConversion = 44,
        ConvertedStoreMissing = 45,
        ConvertedSlotMissing = 46,
        StoreUnexpected = 47,
        SelectionConflict = 48,
        CaptureUnreadable = 49,
        LiveHostMismatch = 50,
        LiveRecordInvalid = 51,
        LiveSaveRefused = 52,
        AdmissionRefused = 53,
        QuarantineRecordUnreadable = 54
    }

    /// <summary>One request to convert one legacy slot at the host's own selection of it.</summary>
    internal sealed class LegacyConversionRequest
    {
        internal LegacyConversionRequest(string nativeSaveFolder, string basename,
            ulong localSteamId, bool isHostStart, Func<bool> isCurrent,
            bool userConfirmedOwnSave = false,
            LegacyConversionClaim expectedClaim = null)
        {
            NativeSaveFolder = nativeSaveFolder;
            Basename = basename;
            LocalSteamId = localSteamId;
            IsHostStart = isHostStart;
            IsCurrent = isCurrent;
            UserConfirmedOwnSave = userConfirmedOwnSave;
            ExpectedClaim = expectedClaim;
        }

        /// <summary>
        /// True only when the person selecting the slot has just answered, in the menu, that this
        /// save is their own (D7a). It lets a save that no position sidecar binds to a host be
        /// claimed; the confirmation then lives in the claim itself, so it is asked once.
        /// </summary>
        internal bool UserConfirmedOwnSave { get; }

        /// <summary>
        /// Optional exact canonical claim already bound to the selecting UI
        /// and native read. When supplied, a missing or changed store claim
        /// cannot be silently replaced or redirected to another campaign.
        /// </summary>
        internal LegacyConversionClaim ExpectedClaim { get; }

        /// <summary>The same request, after the person confirmed the save is their own.</summary>
        internal LegacyConversionRequest WithConfirmedOwnSave() =>
            new LegacyConversionRequest(NativeSaveFolder, Basename, LocalSteamId,
                IsHostStart, IsCurrent, true, ExpectedClaim);

        /// <summary>The same selection with its one-shot continuation fence.</summary>
        internal LegacyConversionRequest WithCurrentPredicate(Func<bool> isCurrent) =>
            new LegacyConversionRequest(NativeSaveFolder, Basename, LocalSteamId, IsHostStart,
                isCurrent, UserConfirmedOwnSave, ExpectedClaim);

        /// <summary>The native save folder that holds the slot (and the checkpoint catalog beside it).</summary>
        internal string NativeSaveFolder { get; }

        /// <summary>The slot's basename: the name of its <c>.dat</c> and <c>.info</c> without extension.</summary>
        internal string Basename { get; }

        /// <summary>The Steam ID of the person selecting the slot, as the game reports it.</summary>
        internal ulong LocalSteamId { get; }

        /// <summary>
        /// True only when this selection starts that person's own host game of the slot,
        /// alone: a joiner's selection, a spectator's and any selection that admits
        /// another player into the load never convert.
        /// </summary>
        internal bool IsHostStart { get; }

        /// <summary>
        /// Passive fence: false once the selection that asked is no longer current.
        /// It is asked before each durable step; a false ends the attempt as
        /// <see cref="LegacyConversionStatus.Deferred"/> with durable state intact.
        /// </summary>
        internal Func<bool> IsCurrent { get; }
    }

    /// <summary>The immutable answer to one <see cref="LegacyConversionRequest"/>.</summary>
    internal sealed class LegacyConversionResult
    {
        internal LegacyConversionResult(LegacyConversionStatus status, LegacyConversionReason reason,
            LegacySlotReason classification, string basename, string lastStep, string detail,
            string typedBasename = null, Guid campaignId = default(Guid),
            CampaignRevisionReference head = null)
        {
            Status = status;
            Reason = reason;
            Classification = classification;
            Basename = basename;
            LastStep = lastStep ?? string.Empty;
            Detail = detail ?? string.Empty;
            TypedBasename = typedBasename;
            CampaignId = campaignId;
            Head = head;
        }

        internal LegacyConversionStatus Status { get; }
        internal LegacyConversionReason Reason { get; }

        /// <summary>The classifier's own reason when it decided the outcome; None otherwise.</summary>
        internal LegacySlotReason Classification { get; }

        internal string Basename { get; }

        /// <summary>The last step that completed durably in this attempt or an earlier one.</summary>
        internal string LastStep { get; }

        /// <summary>A short code-owned sentence (no path, no ID) for the log.</summary>
        internal string Detail { get; }

        /// <summary>The typed campaign slot to open; set for Converted and AlreadyConverted.</summary>
        internal string TypedBasename { get; }

        internal Guid CampaignId { get; }

        /// <summary>The conversion's second publication; set for Converted and AlreadyConverted.</summary>
        internal CampaignRevisionReference Head { get; }

        internal bool OpensTypedCampaign =>
            Status == LegacyConversionStatus.Converted || Status == LegacyConversionStatus.AlreadyConverted;

        /// <summary>
        /// The plain-words reason a quarantined slot was set aside (the classifier's or the
        /// conversion's); empty for any other answer.
        /// </summary>
        internal string PlainReason =>
            Status != LegacyConversionStatus.Quarantined ? string.Empty
                : Classification != LegacySlotReason.None ? LegacyConversionWording.Reason(Classification)
                : LegacyConversionWording.Reason(Reason);

        /// <summary>
        /// Where the plain-words report of a quarantined slot was written; null when the answer is
        /// not a quarantine or the report could not be written.
        /// </summary>
        internal string ReportPath { get; set; }
    }

    /// <summary>
    /// What the live native-import load and capture produced. It is the one input of
    /// a conversion that no stored byte can supply.
    /// </summary>
    internal sealed class LegacyConversionLiveCapture
    {
        private readonly byte[] loadedDatSha256;
        private readonly byte[] recordCapsule;
        private readonly LegacyNativeImportWitness nativeImportWitness;

        internal LegacyConversionLiveCapture(ulong hostSteamId, byte[] loadedDatDigest,
            byte[] revisionOneRecordCapsule, float x, float y, float z,
            bool hasPosition = true,
            LegacyNativeImportWitness ownedNativeImportWitness = null)
        {
            HasPosition = hasPosition;
            HostSteamId = hostSteamId;
            loadedDatSha256 = loadedDatDigest == null ? null : (byte[])loadedDatDigest.Clone();
            recordCapsule = revisionOneRecordCapsule == null ? null : (byte[])revisionOneRecordCapsule.Clone();
            nativeImportWitness = ownedNativeImportWitness;
            X = x;
            Y = y;
            Z = z;
        }

        /// <summary>Whose character this is: the host of the loaded save.</summary>
        internal ulong HostSteamId { get; }

        /// <summary>SHA-256 of the exact <c>.dat</c> bytes the loaded world was decoded from.</summary>
        internal byte[] GetLoadedDatSha256() => loadedDatSha256 == null ? null : (byte[])loadedDatSha256.Clone();

        /// <summary>
        /// The host's record at character revision one: a version-2 capsule of the
        /// current profile format with zero residuals, no receipts and no artifact
        /// projections, produced by the profile's own serializer.
        /// </summary>
        internal byte[] GetRecordCapsule() => recordCapsule == null ? null : (byte[])recordCapsule.Clone();

        /// <summary>The format-specific native-import proof, or null when the
        /// producer supplied none. A configured production requirement refuses a
        /// null witness for every recognized legacy source.</summary>
        internal LegacyNativeImportWitness GetNativeImportWitness()
            => nativeImportWitness;

        /// <summary>
        /// False when the loaded world could not say where the host stands. The coordinator then seeds the
        /// position from the legacy position file's host entry (A38/L4) or defers; it never guesses one.
        /// </summary>
        internal bool HasPosition { get; }

        internal float X { get; }
        internal float Y { get; }
        internal float Z { get; }
    }

    /// <summary>Why the live step delivered no capture.</summary>
    internal enum LegacyConversionLiveRefusal : byte
    {
        /// <summary>No refusal: a capture was delivered.</summary>
        None = 0,

        /// <summary>
        /// Not now (the game was not ready, the player left, the load was cancelled):
        /// the conversion defers and the next selection tries again.
        /// </summary>
        NotNow = 1,

        /// <summary>
        /// The save itself failed the game's own admission when it was loaded through
        /// the native-import route (the closed native profile, the full-save graph
        /// checks). The same bytes will fail the same way: the slot is quarantined.
        /// </summary>
        SaveRefused = 2,

        /// <summary>
        /// The exact loaded source could not produce a format-specific native-import
        /// witness proving ownership, roots, zero mixed residuals and the load
        /// lifetime. A recognized legacy source is quarantined; it is not silently
        /// treated as a supported conversion.
        /// </summary>
        NativeWitnessRefused = 3
    }

    /// <summary>
    /// Step two of a conversion, the only game-bound one: load the claimed slot
    /// through today's native-import route (the ordinary host load of a save that
    /// is not a typed campaign) and, once the loaded world holds the host's own
    /// character, capture it with zero residuals. Main thread only. It must not
    /// write the slot's files, publish anything or select a campaign.
    /// </summary>
    internal interface ILegacyConversionLive
    {
        bool TryLoadAndCaptureHost(LegacyConversionClaim claim, Func<bool> isCurrent,
            out LegacyConversionLiveCapture capture, out LegacyConversionLiveRefusal refusal);
    }

    /// <summary>
    /// Production must prove that the classified native source has a supported, lossless mapping
    /// to the campaign character record before it creates a claim or resumes any incomplete work.
    /// The coordinator's null value is reserved for deterministic model tests that supply their own
    /// fake live capture; shipping production uses the fail-closed admission below until a legacy
    /// format witness is implemented.
    /// </summary>
    internal interface ILegacyConversionCaptureSourceAdmission
    {
        bool TryAdmit(LegacySlotClassification classification, out string refusal);
    }

    /// <summary>No legacy source format currently proves exact personal mixed-stat residuals.</summary>
    internal sealed class UnsupportedLegacyConversionCaptureSourceAdmission :
        ILegacyConversionCaptureSourceAdmission
    {
        internal const string Refusal =
            "no admitted legacy source format proves the personal mixed-stat residuals required for a campaign record";

        public bool TryAdmit(LegacySlotClassification classification, out string refusal)
        {
            refusal = Refusal;
            return false;
        }
    }

    /// <summary>One production instance; tests can pass it to the actual coordinator path.</summary>
    internal static class LegacyConversionCaptureSourceAdmissions
    {
        internal static readonly ILegacyConversionCaptureSourceAdmission UnsupportedLegacySources =
            new UnsupportedLegacyConversionCaptureSourceAdmission();
    }

    /// <summary>
    /// Converts one legacy co-op host save into a typed campaign, at the host's own
    /// first selection of the slot. Steps, each durable and each skipped when its
    /// effect is already on disk:
    /// <list type="number">
    /// <item>classify the slot (<see cref="LegacySlotClassifier"/>) and file the claim;</item>
    /// <item>make verified private copies of the <c>.dat</c> and <c>.info</c> through
    /// <see cref="LegacyMigrationTransaction"/>, pinned to the claimed digests;</item>
    /// <item>load through the native-import route and capture the host (the live seam),
    /// and keep the capture, in one record with the native-import witness of that
    /// load when one was delivered;</item>
    /// <item>publish r1 (<see cref="LegacyConversionGenesis"/>) in a fresh store;</item>
    /// <item>publish r2, the host re-framed with nothing changed;</item>
    /// <item>select the campaign, materialize <c>coop_&lt;campaign&gt;</c> and record the
    /// outcome; then reopen the result exactly as every later selection does.</item>
    /// </list>
    /// What each step finds on disk, not a counter in memory, decides where a
    /// supported attempt resumes. Production additionally requires a supported
    /// source-format witness before a new claim or any incomplete-work recovery;
    /// unsupported provenance is a nonpersistent refusal, not a quarantine.
    /// Anything else the evidence does not settle quarantines the slot: nothing
    /// more is published and the slot stays playable the old way.
    /// The legacy files are only read. Main thread only (the native slot metadata
    /// reader and the live step are).
    /// </summary>
    internal sealed class LegacyConversionCoordinator
    {
        private readonly ILegacyDatSeedReader seeds;
        private readonly ILegacyConversionLive live;
        private readonly ICheckpointPublicationFiles files;
        private readonly Func<string, ILegacySlotFileReader> readers;
        private readonly Func<Guid> newId;
        private readonly Func<DateTime> utcNow;
        private readonly Action<string> log;
        private readonly ICompleteCheckpointTypedAdmission typedAdmission;
        private readonly ILegacyConversionCaptureSourceAdmission captureSourceAdmission;
        private readonly bool requireNativeImportWitness;
        private readonly CheckpointRootDigestReader digestReader;

        /// <param name="typedAdmission">
        /// The typed admission each publication's staged candidate must pass before it is bound
        /// (see <see cref="LegacyConversionAdmissionGate"/>). The game wires the host checkpoint's
        /// own ports (the production wiring builds it); a null one means the
        /// candidates are not judged, which only a test that publishes an opaque placeholder wants.
        /// </param>
        internal LegacyConversionCoordinator(ILegacyDatSeedReader seedReader, ILegacyConversionLive liveSource,
            ICheckpointPublicationFiles publicationFiles = null,
            Func<string, ILegacySlotFileReader> readerFactory = null, Func<Guid> idSource = null,
            Func<DateTime> clock = null, Action<string> logSink = null,
            ICompleteCheckpointTypedAdmission typedAdmission = null,
            ILegacyConversionCaptureSourceAdmission captureSourceAdmission = null,
            bool requireNativeImportWitness = false,
            CheckpointRootDigestReader rootDigestReader = null)
        {
            if (seedReader == null) throw new ArgumentNullException(nameof(seedReader));
            digestReader = rootDigestReader;
            seeds = seedReader;
            live = liveSource;
            files = publicationFiles ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            readers = readerFactory ?? (folder => new LegacyFolderFileReader(folder));
            newId = idSource ?? Guid.NewGuid;
            utcNow = clock ?? (() => DateTime.UtcNow);
            log = logSink;
            this.typedAdmission = typedAdmission;
            this.captureSourceAdmission = captureSourceAdmission;
            this.requireNativeImportWitness = requireNativeImportWitness;
        }

#if CHECKPOINT_DURABILITY_TEST_SEAM
        /// <summary>
        /// Called after each durable step with its name. Tests throw from it to stop
        /// an attempt at an exact boundary, which leaves the disk as a crash there would.
        /// Compiled into the test build only: a product build has no way to stop an
        /// attempt part-way, so no player action can leave a half-done conversion on purpose.
        /// </summary>
        internal Action<string> StageObserver { get; set; }
#endif

        internal LegacyConversionResult Run(LegacyConversionRequest request)
        {
            if (!LegacyConversionSwitch.IsEnabled)
                return new LegacyConversionResult(LegacyConversionStatus.Disabled,
                    LegacyConversionReason.SwitchOff, LegacySlotReason.None,
                    request?.Basename, "none", "the conversion switch is off");
            if (request == null || !request.IsHostStart || request.LocalSteamId == 0UL ||
                string.IsNullOrEmpty(request.NativeSaveFolder) || !LegacySlotNames.IsLookupSafe(request.Basename) ||
                request.IsCurrent == null)
                return new LegacyConversionResult(LegacyConversionStatus.NotApplicable,
                    request != null && !request.IsHostStart
                        ? LegacyConversionReason.NotHostStart : LegacyConversionReason.InvalidRequest,
                    LegacySlotReason.None, request?.Basename, "none",
                    "the request is not a host start of a named slot");
            var attempt = new Attempt(this, request);
            LegacyConversionResult result;
            try { result = attempt.Execute(); }
            catch (Exception ex)
            {
                result = attempt.Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.Fault,
                    "the attempt stopped on " + ex.GetType().Name);
            }
            attempt.WriteReportIfQuarantined(result);
            Log(result);
            return result;
        }

        private void Log(LegacyConversionResult result)
        {
            if (log == null) return;
            try
            {
                log("[LegacyConversion] " + result.Status + "/" + result.Reason +
                    (result.Classification != LegacySlotReason.None ? "/" + result.Classification : string.Empty) +
                    " slot=" + (result.Basename ?? "?") + " step=" + result.LastStep + ": " + result.Detail);
            }
            catch (Exception)
            {
                // A log sink is never part of the outcome.
            }
        }

        // One attempt: the request and the facts it has established so far.
        private sealed class Attempt
        {
            private readonly LegacyConversionCoordinator owner;
            private readonly LegacyConversionRequest request;
            private string catalogRoot;
            private LegacyConversionStore store;
            private LegacySlotClassification classification;
            private LegacyConversionClaim claim;
            private byte[] key;
            private byte[] claimDigest;
            private string typedBasename;
            private string lastStep = "none";
            private LegacyConversionAdmissionGate gate;

            internal Attempt(LegacyConversionCoordinator coordinator, LegacyConversionRequest asked)
            {
                owner = coordinator;
                request = asked;
            }

            internal LegacyConversionResult Execute()
            {
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(request.NativeSaveFolder,
                        out catalogRoot))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CatalogUnavailable,
                        "the save folder's checkpoint catalog is not available");

                // 1. Classify: reads only.
                classification = LegacySlotClassifier.Classify(owner.readers(request.NativeSaveFolder),
                    owner.seeds, request.Basename, request.LocalSteamId);
                switch (classification.Outcome)
                {
                    case LegacySlotOutcome.NotLegacy:
                        return Verdict(LegacyConversionStatus.NotLegacy, "the slot is not a legacy co-op host save");
                    case LegacySlotOutcome.Quarantine:
                        return Verdict(LegacyConversionStatus.Quarantined, "the slot is quarantined: nothing is converted");
                    // A save no sidecar binds to a host is claimed only once its owner confirms (D7a); the
                    // claim lookup below decides whether that already happened.
                }
                lastStep = "classified";
                key = classification.ComputeClaimKey();
                if (key == null)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.InvalidRequest,
                        "the slot has no claim key");
                store = new LegacyConversionStore(catalogRoot, owner.files);
                if (owner.typedAdmission != null)
                    gate = new LegacyConversionAdmissionGate(owner.typedAdmission, request.IsCurrent);

                // A refusal the game's own load decided for these exact bytes stands: the save is not
                // loaded again at every selection.
                if (store.TryReadQuarantine(key, out LegacyConversionQuarantine refusedBefore,
                        out LegacyConversionStoreFailure quarantineFailure))
                    return Finish(LegacyConversionStatus.Quarantined, refusedBefore.Reason,
                        "an earlier attempt refused this exact save and it is not tried again");
                if (quarantineFailure != LegacyConversionStoreFailure.Missing)
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.QuarantineRecordUnreadable,
                        "the record of an earlier refusal cannot be read (" + quarantineFailure + ")");

                // The claim: the durable record of what is being converted.
                LegacyConversionResult refused = EstablishClaim(out LegacyConversionScan scan);
                if (refused != null) return refused;
                typedBasename = "coop_" + claim.CampaignId.ToString("N");

                if (scan.Done != null || scan.DoneUnreadable)
                    return Reopen(scan, converted: false);

                if (!CaptureSourceAdmitted(out string captureRefusal))
                    return UnsupportedCaptureSource(captureRefusal);

                return ConvertSlot();
            }

            private bool CaptureSourceAdmitted(out string refusal)
            {
                refusal = string.Empty;
                if (owner.captureSourceAdmission == null) return true;
                try
                {
                    if (owner.captureSourceAdmission.TryAdmit(classification, out refusal))
                        return true;
                }
                catch (Exception ex)
                {
                    refusal = "the legacy capture source admission failed (" + ex.GetType().Name + ")";
                }
                if (string.IsNullOrEmpty(refusal))
                    refusal = "the legacy capture source has no supported proof";
                return false;
            }

            private LegacyConversionResult UnsupportedCaptureSource(string refusal) =>
                Finish(LegacyConversionStatus.Deferred,
                    LegacyConversionReason.CaptureSourceUnsupported,
                    "conversion was not started because " + refusal + "; the original save files are unchanged and remain available through the old load path");

            // ---- the claim --------------------------------------------------

            private LegacyConversionResult EstablishClaim(out LegacyConversionScan scan)
            {
                scan = null;
                if (!store.TryScan(request.Basename, key, out scan, out LegacyConversionStoreFailure scanFailure))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.ClaimStoreUnavailable,
                        "the conversion records could not be read (" + scanFailure + ")");
                if (scan.ClaimUnreadable)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ClaimUnreadable,
                        "a claim record for this slot exists and cannot be read");

                if (scan.Claim == null)
                {
                    if (request.ExpectedClaim != null)
                        return Finish(LegacyConversionStatus.Deferred,
                            LegacyConversionReason.ClaimMismatch,
                            "the exact claim bound to this host selection is no longer stored");

                    // A claim made for other bytes of this slot is not this one's.
                    foreach (LegacyConversionClaim other in scan.OtherClaimsForBasename)
                    {
                        byte[] otherDigest = LegacySlotEvidence.Sha256(other.GetEncodedBytes());
                        if (HasDone(scan, otherDigest))
                            return Finish(LegacyConversionStatus.Quarantined,
                                LegacyConversionReason.SourceChangedSinceConversion,
                                "the slot was converted and has changed since");
                        if (owner.files.DirectoryExists(store.StoreRoot(other.StoreId)))
                            return Finish(LegacyConversionStatus.Quarantined,
                                LegacyConversionReason.SourceChangedDuringConversion,
                                "an earlier conversion of this slot published and the slot has changed since");
                    }
                    // D7a: nothing is claimed for a save no sidecar binds until its owner confirms it.
                    if (classification.Outcome == LegacySlotOutcome.ConvertibleNeedsConfirmation &&
                        !request.UserConfirmedOwnSave)
                        return Verdict(LegacyConversionStatus.NeedsConfirmation,
                            "the slot converts only after its owner confirms it is theirs");
                    if (!CaptureSourceAdmitted(out string captureRefusal))
                        return UnsupportedCaptureSource(captureRefusal);
                    if (!Fence()) return Superseded();
                    if (!TryMint(out LegacyConversionClaim minted))
                        return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.ClaimStoreUnavailable,
                            "a claim could not be minted");
                    if (!store.TryWriteClaim(minted, out LegacyConversionStoreFailure writeFailure))
                    {
                        if (writeFailure != LegacyConversionStoreFailure.AlreadyExists)
                            return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.ClaimStoreUnavailable,
                                "the claim could not be filed (" + writeFailure + ")");
                        // Another attempt filed it first; this one resumes that claim.
                        return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.ClaimStoreUnavailable,
                            "another attempt filed the claim first");
                    }
                    claim = minted;
                    lastStep = "claimed";
                    Observe("claimed");
                    scan.Claim = minted;
                }
                else
                {
                    claim = scan.Claim;
                    if (request.ExpectedClaim != null &&
                        !LegacyConversionClaimCodec.SameCanonicalClaim(
                            claim, request.ExpectedClaim))
                        return Finish(LegacyConversionStatus.Deferred,
                            LegacyConversionReason.ClaimMismatch,
                            "the stored claim no longer matches the exact host selection");
                    // A claim made on a sidecar's word does not stand in for a confirmation once the
                    // sidecar is gone: the question is asked again.
                    if (classification.Outcome == LegacySlotOutcome.ConvertibleNeedsConfirmation &&
                        !request.UserConfirmedOwnSave && claim.HostBinding != LegacyHostBinding.UserConfirmed)
                        return Verdict(LegacyConversionStatus.NeedsConfirmation,
                            "the slot converts only after its owner confirms it is theirs");
                    if (claim.HostSteamId != classification.HostSteamId ||
                        claim.WorldSeed != classification.WorldSeed ||
                        !string.Equals(claim.Basename, request.Basename, StringComparison.Ordinal))
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ClaimMismatch,
                            "the filed claim does not describe this slot's host and world");
                    lastStep = "claimed";
                }
                claimDigest = LegacySlotEvidence.Sha256(claim.GetEncodedBytes());
                return null;
            }

            private bool TryMint(out LegacyConversionClaim minted)
            {
                minted = null;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    Guid campaign = owner.newId(), storeId = owner.newId(),
                        operation = owner.newId(), stage = owner.newId();
                    if (LegacyConversionClaimCodec.TryCreate(classification, request.UserConfirmedOwnSave, campaign, storeId,
                            operation, stage, out minted, out _))
                        return true;
                }
                return false;
            }

            private static bool HasDone(LegacyConversionScan scan, byte[] claimDigest)
            {
                foreach (LegacyConversionDone done in scan.OtherDones)
                    if (LegacyConversionRecordBytes.SameBytes(done.GetClaimSha256(), claimDigest)) return true;
                return false;
            }

            // ---- converting -------------------------------------------------

            private LegacyConversionResult ConvertSlot()
            {
                string storeRoot = store.StoreRoot(claim.StoreId);

                // A crash inside this conversion's own selection leaves a journal that blocks the
                // store's recovery and that nothing else in the game settles: settle it first.
                LegacyConversionResult unsettled = SettleSelectionJournal();
                if (unsettled != null) return unsettled;

                // What is already published decides where to resume.
                CampaignRevisionReference head = null;
                if (owner.files.DirectoryExists(storeRoot))
                {
                    if (!CheckpointPublicationStore.TryRecover(storeRoot, claim.CampaignId,
                            out CheckpointRecoveryOutcome outcome, out head,
                            out CheckpointPublicationFailure recoverFailure) ||
                        outcome == CheckpointRecoveryOutcome.Ambiguous)
                    {
                        // Another holder of the store's lease is a reason to wait, not a verdict.
                        if (recoverFailure == CheckpointPublicationFailure.PublicationLockUnavailable ||
                            recoverFailure == CheckpointPublicationFailure.PublicationBusy)
                            return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.PublicationRefused,
                                "the conversion's store is busy");
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.StoreUnexpected,
                            "the conversion's store holds an interrupted publication that cannot be settled");
                    }
                }
                if (head != null && (head.CampaignId != claim.CampaignId || head.Revision > 2UL))
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.StoreUnexpected,
                        "the conversion's store holds a head the conversion did not publish");

                CampaignRevisionReference first = null;
                if (head != null)
                {
                    if (!TryVerifyHead(storeRoot, head, out first, out string why))
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.StoreUnexpected, why);
                }
                else
                {
                    LegacyConversionResult refused = PublishFirst(storeRoot, out first);
                    if (refused != null) return refused;
                }

                CampaignRevisionReference second = head != null && head.Revision == 2UL ? head : null;
                if (second == null)
                {
                    if (!Fence()) return Superseded();
                    if (!LegacyConversionGenesis.TryPublishSecond(storeRoot, claim, first, gate,
                            out second, out string refusal))
                        return PublicationRefusal(refusal);
                    lastStep = "second";
                    Observe("second");
                }
                else lastStep = "second";

                LegacyConversionResult evidenceFailure = EnsureOriginEvidence(first, second);
                if (evidenceFailure != null) return evidenceFailure;

                LegacyConversionResult finished = SelectAndMaterialize(first, second);
                if (finished != null) return finished;

                if (!Fence()) return Superseded();
                if (!LegacyConversionDoneCodec.TryCreate(claimDigest, second, out LegacyConversionDone done, out _) ||
                    !(store.TryWriteDone(key, done, out LegacyConversionStoreFailure doneFailure) ||
                      doneFailure == LegacyConversionStoreFailure.AlreadyExists))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.OutcomeNotRecorded,
                        "the finished conversion could not be recorded");
                lastStep = "done";
                Observe("done");

                if (!store.TryScan(request.Basename, key, out LegacyConversionScan after, out _) ||
                    after.Done == null)
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.OutcomeNotRecorded,
                        "the finished conversion's record could not be read back");
                return Reopen(after, converted: true);
            }

            /// <summary>
            /// A recorded conversion must still carry the exact portable origin
            /// record it published; an unreadable or disagreeing record is
            /// quarantined, never silently treated as absent. A conversion finished
            /// before this record existed simply has none and still reopens.
            /// </summary>
            private LegacyConversionResult VerifyOriginEvidence(
                CampaignRevisionReference recorded)
            {
                if (!store.TryReadOriginEvidence(claim.GetKey(),
                        out LegacyCampaignOriginEvidence evidence,
                        out LegacyConversionStoreFailure failure))
                {
                    if (failure != LegacyConversionStoreFailure.Missing)
                        return Finish(LegacyConversionStatus.Quarantined,
                            LegacyConversionReason.StoreUnexpected,
                            "the conversion's portable origin evidence could not be read (" + failure + ")");
                    // A conversion finished before the portable record existed is
                    // backfilled only from its exact claim, done record, committed
                    // r2 and witnessed r1. Missing or pruned ancestry writes
                    // nothing and still leaves the ordinary typed reopen intact.
                    if (!LegacyCampaignOriginBackfill.TryBackfill(store.CatalogRoot, claim,
                            recorded, owner.files, out evidence, out failure) ||
                        evidence == null)
                        return null;
                }
                if (evidence.CampaignId != claim.CampaignId ||
                    !evidence.MatchesClaim(claim) || evidence.Second == null ||
                    !evidence.Second.Equals(recorded))
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.StoreUnexpected,
                        "the conversion's portable origin evidence does not describe its claim and head");
                if (!LegacyOriginTransferFile.TryWrite(store.CatalogRoot, claim.CampaignId,
                        evidence.GetEncodedBytes(), owner.files, out _))
                    return Finish(LegacyConversionStatus.Deferred,
                        LegacyConversionReason.ClaimStoreUnavailable,
                        "the portable origin export copy could not be kept");
                return null;
            }

            /// <summary>
            /// Keeps the portable record of the legacy source and roster beside the
            /// claim. It is derived from the claim and the two committed publications,
            /// so a resume writes the exact same bytes and a conflicting record is
            /// refused. A receiver can later use this record to refuse a known legacy
            /// roster member whose personal import is still outstanding even when its
            /// own legacy catalog is missing.
            /// </summary>
            private LegacyConversionResult EnsureOriginEvidence(
                CampaignRevisionReference first, CampaignRevisionReference second)
            {
                if (first == null || second == null)
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.StoreUnexpected,
                        "the conversion's publications are missing for its portable origin evidence");
                if (!LegacyCampaignOriginEvidenceCodec.TryCreate(claim, first, second,
                        out LegacyCampaignOriginEvidence evidence,
                        out LegacyCampaignOriginEvidenceFailure evidenceFailure))
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.StoreUnexpected,
                        "the portable origin evidence could not be composed (" + evidenceFailure + ")");
                if (store.TryWriteOriginEvidence(key, evidence, out LegacyConversionStoreFailure storeFailure))
                    return null;
                if (storeFailure == LegacyConversionStoreFailure.Corrupt)
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.StoreUnexpected,
                        "the conversion's portable origin evidence disagrees with its claim");
                return Finish(LegacyConversionStatus.Deferred,
                    LegacyConversionReason.ClaimStoreUnavailable,
                    "the portable origin evidence could not be kept (" + storeFailure + ")");
            }

            private LegacyConversionResult PublishFirst(string storeRoot, out CampaignRevisionReference first)
            {
                first = null;
                if (!Fence()) return Superseded();

                // Verified private copies of the legacy files, pinned to the claim.
                string datPath = Path.Combine(request.NativeSaveFolder, request.Basename + LegacySlotEvidence.DatSuffix);
                string infoPath = Path.Combine(request.NativeSaveFolder, request.Basename + LegacySlotEvidence.InfoSuffix);
                if (!store.TryCopyVerified(key, datPath, LegacyConversionStore.SourceDatName,
                        (int)CheckpointManifest.MaxNativeDataBytes, claim.GetDatSha256(), request.IsCurrent,
                        out LegacyConversionStoreFailure copyFailure))
                    return CopyRefusal(copyFailure);
                lastStep = "copied-dat";
                Observe("copied-dat");
                if (!store.TryCopyVerified(key, infoPath, LegacyConversionStore.SourceInfoName,
                        (int)CheckpointManifest.MaxNativeInfoBytes, claim.GetInfoSha256(), request.IsCurrent,
                        out copyFailure))
                    return CopyRefusal(copyFailure);
                LegacyConversionResult evidenceRefused = CopyEvidence();
                if (evidenceRefused != null) return evidenceRefused;
                lastStep = "copied";
                Observe("copied");

                // The verified copies are read back before the live step. A native-import witness is
                // admitted only against the exact length of the verified .dat copy, and the bytes
                // published below are these bytes, held by digest, whatever the live step does.
                if (!store.TryReadCopy(key, LegacyConversionStore.SourceDatName,
                        (int)CheckpointManifest.MaxNativeDataBytes, claim.GetDatSha256(), out byte[] dat, out _) ||
                    !store.TryReadCopy(key, LegacyConversionStore.SourceInfoName,
                        (int)CheckpointManifest.MaxNativeInfoBytes, claim.GetInfoSha256(), out byte[] info, out _))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CopyFailed,
                        "the verified copies could not be read back");

                // The live capture: kept the moment it exists, taken at most once.
                LegacyConversionResult refused = EnsureCapture((ulong)dat.Length, out LegacyConversionCapture capture);
                if (refused != null) return refused;

                if (!Fence()) return Superseded();
                if (!store.TryCreateStore(claim.StoreId, claim.CampaignId, out LegacyConversionStoreFailure storeFailure))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.StoreNotCreated,
                        "the conversion's store could not be created (" + storeFailure + ")");
                lastStep = "store";
                Observe("store");

                if (!Fence()) return Superseded();
                // WP-11 S2: the first publication's manifest carries the legacy dat's root digests.
                if (owner.digestReader == null)
                    return PublicationRefusal("the legacy save's root-member digests were refused: " +
                        "no digest reader is wired");
                if (!owner.digestReader(dat, out CheckpointRootDigestSet rootDigests, out string digestRefusal))
                    return PublicationRefusal("the legacy save's root-member digests were refused: " +
                        digestRefusal);
                if (!LegacyConversionGenesis.TryPublishFirst(storeRoot, claim, typedBasename, dat, info,
                        capture, rootDigests, gate, out first, out string refusal))
                    return PublicationRefusal(refusal);
                lastStep = "first";
                Observe("first");
                return null;
            }

            /// <summary>
            /// The capture of this claim: the kept one, or a new one from the live step. A native-import
            /// witness has one custody rule on both paths. A new capture is kept only in one record with
            /// the canonical frame of the witness admitted for it; a kept capture is taken up only with
            /// the frame it was kept with, and only when that frame names the claimed save. A stored
            /// frame proves no load lifetime, so the lifetime is asked here, when the capture is taken,
            /// and never again. Where a witness is required, a capture without one is never taken up.
            /// This runs only before the first publication: once r1 is committed it is the durable input
            /// and the requirement is not asked again. A witness-less capture that a requirement refuses
            /// is retired while the conversion's store does not exist (nothing was staged from it), so
            /// the live step captures again in its place and the save is never stuck behind it.
            /// </summary>
            /// <param name="datLength">The exact length of the verified private copy of the claimed .dat.</param>
            private LegacyConversionResult EnsureCapture(ulong datLength, out LegacyConversionCapture capture)
            {
                capture = null;
                bool kept = store.TryReadCapture(key, claimDigest, out capture, out LegacyConversionStoreFailure readFailure);
                LegacyNativeImportWitness initiallyKeptWitness = kept ? capture.GetNativeWitness() : null;
                if (kept && capture.HostSteamId == claim.HostSteamId &&
                    owner.requireNativeImportWitness &&
                    (initiallyKeptWitness == null || !initiallyKeptWitness.IsRequiredCurrentEvidence ||
                     capture.OwnerHistory == null ||
                     !capture.OwnerHistory.MatchesOriginClaim(claim)))
                {
                    LegacyConversionResult retireRefusal = TryRetireInsufficientCapture(out bool retired);
                    if (retireRefusal != null)
                    {
                        capture = null;
                        return retireRefusal;
                    }
                    if (retired)
                    {
                        capture = null;
                        kept = false;
                        readFailure = LegacyConversionStoreFailure.Missing;
                    }
                }
                if (kept)
                {
                    if (capture.HostSteamId != claim.HostSteamId)
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.CaptureUnreadable,
                            "the kept capture is not the claimed host's");
                    LegacyNativeImportWitness keptWitness = capture.GetNativeWitness();
                    if (owner.requireNativeImportWitness &&
                        (keptWitness == null || !keptWitness.IsRequiredCurrentEvidence ||
                         capture.OwnerHistory == null ||
                         !capture.OwnerHistory.MatchesOriginClaim(claim)))
                    {
                        // Its store already exists, so a publication may have been staged from it: it stays.
                        capture = null;
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.CaptureUnreadable,
                            "the kept capture lacks a current mapper-backed native-import witness or claim-matched owner history");
                    }
                    if (keptWitness != null && !keptWitness.MatchesSource(claim, datLength))
                    {
                        capture = null;
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.CaptureUnreadable,
                            "the kept capture's native-import witness does not name the claimed save: its bytes, exact length, owner and seed");
                    }
                    lastStep = "captured";
                    return null;
                }
                if (readFailure != LegacyConversionStoreFailure.Missing)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.CaptureUnreadable,
                        "the kept capture cannot be read (" + readFailure + ")");

                if (owner.live == null)
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.LiveUnavailable,
                        "no live source can load and capture the slot yet");
                if (!Fence()) return Superseded();

                LegacyConversionLiveCapture live;
                LegacyConversionLiveRefusal refusal;
                bool captured;
                try { captured = owner.live.TryLoadAndCaptureHost(claim, request.IsCurrent, out live, out refusal); }
                catch (Exception)
                {
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.LiveRefused,
                        "the live load and capture threw");
                }
                if (!captured && refusal == LegacyConversionLiveRefusal.SaveRefused)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSaveRefused,
                        "the game refused the save when it was loaded");
                if (!captured && refusal == LegacyConversionLiveRefusal.NativeWitnessRefused)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the loaded source has no format-specific native-import witness for its exact bytes, owner, roots, residuals and load lifetime");
                if (!captured || live == null)
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.LiveRefused,
                        "the live load and capture could not be done now");
                if (live.HostSteamId != claim.HostSteamId)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveHostMismatch,
                        "the loaded character is not the claimed host's");
                if (!LegacyConversionRecordBytes.SameBytes(live.GetLoadedDatSha256(), claim.GetDatSha256()))
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the loaded world is not the claimed save");
                LegacyNativeImportWitness nativeWitness = live.GetNativeImportWitness();
                if (nativeWitness == null && owner.requireNativeImportWitness)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the loaded source has no format-specific native-import witness");
                if (nativeWitness != null && !nativeWitness.IsRequiredCurrentEvidence)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the loaded source has only an archival or unsupported native-import witness");
                // What the witness names is judged first, then whether its load is still the one in play.
                if (nativeWitness != null && !nativeWitness.MatchesSource(claim, datLength))
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the native-import witness does not name the claimed save: its bytes, exact length, owner and seed");
                if (nativeWitness != null && !nativeWitness.IsCurrent())
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the native-import witness does not prove that its load is still the one in play");
                float px = live.X, py = live.Y, pz = live.Z;
                if (!live.HasPosition &&
                    !TrySeedPositionFromSidecar(out px, out py, out pz))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.LiveRefused,
                        "the loaded world gave no position for the host and the legacy position file has none to use");
                DateTime capturedAt = owner.utcNow().ToUniversalTime();
                if (!Fence()) return Superseded();
                // The fence is the caller's callback and may end the load. The load whose witness was
                // admitted must still be the one in play when its capture is kept: nothing but pure
                // encoding stands between this question and the write.
                if (nativeWitness != null && !nativeWitness.IsCurrent())
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the native-import load ended before its capture could be kept");
                if (!LegacyConversionCaptureCodec.TryCreate(claimDigest, claim.HostSteamId, px, py, pz,
                        capturedAt, live.GetRecordCapsule(), nativeWitness, out capture,
                        out LegacyConversionRecordFailure recordFailure))
                {
                    capture = null;
                    // A witness that cannot be kept is an unproven source, not a refusal of the save's
                    // own record: nothing durable is recorded for it.
                    return recordFailure == LegacyConversionRecordFailure.InvalidNativeWitness
                        ? Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                            "the native-import witness could not be kept with its capture")
                        : Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveRecordInvalid,
                            "the captured host record was not admitted (" + recordFailure + ")");
                }
                if (owner.requireNativeImportWitness &&
                    (capture.OwnerHistory == null ||
                     !capture.OwnerHistory.MatchesOriginClaim(claim)))
                {
                    capture = null;
                    return Finish(LegacyConversionStatus.Quarantined,
                        LegacyConversionReason.LiveRecordInvalid,
                        "the captured host record lacks claim-matched original owner history");
                }
                // The frame that is about to be written is the frame that was admitted.
                LegacyNativeImportWitness keptFrame = capture.GetNativeWitness();
                if ((keptFrame == null) != (nativeWitness == null) ||
                    (keptFrame != null && !keptFrame.MatchesSource(claim, datLength)))
                {
                    capture = null;
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.LiveSourceMismatch,
                        "the native-import witness could not be kept with its capture");
                }
                if (!store.TryWriteCapture(key, capture, out LegacyConversionStoreFailure writeFailure))
                {
                    capture = null;
                    // A capture kept by a parallel attempt wins; this one resumes next time.
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CaptureNotKept,
                        "the capture could not be kept (" + writeFailure + ")");
                }
                lastStep = "captured";
                Observe("captured");
                return null;
            }

            /// <summary>
            /// Sets aside a kept capture that has no witness where one is required, so that the next capture
            /// can replace it. Only the conversion's own private file is removed, never an original save file,
            /// and only while the conversion's store does not exist: <c>TryCreateStore</c> runs after the
            /// capture is taken, so nothing was staged or published from a capture while there is no store.
            /// The selection is asked again immediately before the delete. Null with <paramref name="retired"/>
            /// true: the file is gone. Null with it false: the capture must stay (a store exists). A refusal
            /// is returned when the selection ended or the file could not be removed; the file then stays.
            /// </summary>
            private LegacyConversionResult TryRetireInsufficientCapture(out bool retired)
            {
                retired = false;
                string storeRoot = store.StoreRoot(claim.StoreId);
                if (owner.files.DirectoryExists(storeRoot)) return null;
                if (!Fence()) return Superseded();
                string path = store.WorkPath(key, LegacyConversionStore.CaptureName);
                try
                {
                    owner.files.Delete(path);
                    if (owner.files.FileExists(path)) throw new IOException("the kept capture is still there");
                }
                catch (Exception)
                {
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CaptureNotKept,
                        "the kept capture that lacks the proof a conversion now needs could not be set aside");
                }
                retired = true;
                return null;
            }

            // ---- the evidence copies (A38/L4) --------------------------------

            // The legacy position file and identification record are copied, verified, into the
            // conversion's private folder when they are usable as evidence; anything unclear (absent,
            // too large, unreadable, malformed, another slot's, ambiguous, a seed that is not this
            // save's) is ignored, never guessed. The originals are only read. A copy that cannot be
            // made because the storage failed defers; one whose source changed is ignored this time.
            private LegacyConversionResult CopyEvidence()
            {
                ILegacySlotFileReader reader = owner.readers(request.NativeSaveFolder);
                for (int i = 0; i < 2; i++)
                {
                    bool positions = i == 0;
                    string suffix = positions ? LegacySlotEvidence.SidecarSuffix : LegacySlotEvidence.IdentitySuffix;
                    int maximum = positions ? LegacySlotEvidence.MaximumSidecarBytes : LegacySlotEvidence.MaximumIdentityBytes;
                    string privateName = positions ? LegacyConversionStore.SourcePositionsName
                        : LegacyConversionStore.SourceIdentityName;
                    LegacyFileRead read = reader.Read(request.Basename + suffix, maximum);
                    if (read.State != LegacyFileState.Present || read.Bytes == null) continue;
                    if (!(positions ? IsUsableSidecar(read.Bytes) : IsUsableIdentity(read.Bytes))) continue;
                    if (!Fence()) return Superseded();
                    string sourcePath = Path.Combine(request.NativeSaveFolder, request.Basename + suffix);
                    if (store.TryCopyVerified(key, sourcePath, privateName, maximum,
                            LegacySlotEvidence.Sha256(read.Bytes), request.IsCurrent,
                            out LegacyConversionStoreFailure failure))
                        continue;
                    if (failure == LegacyConversionStoreFailure.SourceChanged) continue;
                    if (failure == LegacyConversionStoreFailure.Superseded) return Superseded();
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CopyFailed,
                        "the verified copy of the legacy " + (positions ? "position file" : "identification record") +
                        " could not be made (" + failure + ")");
                }
                return null;
            }

            private bool IsUsableSidecar(byte[] bytes) =>
                LegacySidecarProbe.Probe(bytes, request.Basename).Kind == LegacySidecarKind.Players;

            private bool IsUsableIdentity(byte[] bytes) =>
                LegacyIdentityProbe.TryProbe(bytes, out LegacyIdentityFacts facts) &&
                facts != null && facts.WorldSeed == claim.WorldSeed;

            // The host's own entry of the kept position file; false when there is no usable copy.
            private bool TrySeedPositionFromSidecar(out float x, out float y, out float z)
            {
                x = y = z = 0f;
                if (!store.TryReadPrivate(key, LegacyConversionStore.SourcePositionsName,
                        LegacySlotEvidence.MaximumSidecarBytes, out byte[] bytes) ||
                    !CheckpointCharacterPositionsCodec.TryMigrateLegacy(bytes, request.Basename,
                        out CheckpointCharacterPositions positions, out _) || positions == null)
                    return false;
                for (int i = 0; i < positions.PlayerCount; i++)
                {
                    CheckpointCharacterPosition row = positions.GetPlayer(i);
                    if (row.SteamId != claim.HostSteamId || !row.IsHost) continue;
                    x = row.X;
                    y = row.Y;
                    z = row.Z;
                    return !float.IsNaN(x) && !float.IsInfinity(x) && !float.IsNaN(y) && !float.IsInfinity(y) &&
                        !float.IsNaN(z) && !float.IsInfinity(z);
                }
                return false;
            }

            // A candidate the typed admission refused is quarantined; one it could not judge now
            // defers; any other refusal is the publication machinery's and defers.
            private LegacyConversionResult PublicationRefusal(string refusal)
            {
                if (gate != null && gate.Refused)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.AdmissionRefused, refusal);
                if (gate != null && gate.Unavailable)
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.AdmissionUnavailable, refusal);
                return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.PublicationRefused, refusal);
            }

            private LegacyConversionResult CopyRefusal(LegacyConversionStoreFailure failure) =>
                failure == LegacyConversionStoreFailure.SourceChanged
                    ? Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.SourceChanged,
                        "the slot's files changed while the conversion was running")
                    : failure == LegacyConversionStoreFailure.Superseded
                        ? Superseded()
                        : Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.CopyFailed,
                            "the verified copy could not be made (" + failure + ")");

            private bool TryVerifyHead(string storeRoot, CampaignRevisionReference head,
                out CampaignRevisionReference first, out string why)
            {
                first = null;
                why = "the conversion's store holds something this conversion did not publish";
                CheckpointCommittedSnapshot snapshot = null;
                try
                {
                    if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, head, out snapshot, out _) ||
                        snapshot == null || !snapshot.Reference.Equals(head))
                        return false;
                    if (head.Revision == 1UL)
                    {
                        if (!LegacyConversionGenesis.TryVerifyFirst(snapshot.Manifest, claim, out why)) return false;
                        first = head;
                        return true;
                    }
                    CampaignRevisionReference parent = snapshot.Manifest.Lineage?.Parent;
                    if (parent == null || parent.Revision != 1UL ||
                        !LegacyConversionGenesis.TryVerifySecond(snapshot.Manifest, claim, parent, out why))
                        return false;
                    first = parent;
                    return true;
                }
                finally
                {
                    try { snapshot?.Dispose(); }
                    catch (Exception)
                    {
                        // Closing a read-only snapshot is never part of the outcome.
                    }
                }
            }

            // ---- select, materialize ----------------------------------------

            private LegacyConversionResult SelectAndMaterialize(CampaignRevisionReference first,
                CampaignRevisionReference second)
            {
                if (!Fence()) return Superseded();
                LegacyConversionResult unsettled = SettleSelectionJournal();
                if (unsettled != null) return unsettled;
                bool selected = ActiveCampaignSelectionStore.TryReadSelection(catalogRoot, claim.CampaignId,
                    owner.files, out ActiveCampaignSelectionRecord selection,
                    out ActiveCampaignSelectionFailure readFailure);
                if (selected)
                {
                    if (selection.StoreId != claim.StoreId ||
                        selection.AnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                        selection.AnchorReference == null || !selection.AnchorReference.Equals(first))
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.SelectionConflict,
                            "the campaign is already selected as something else");
                }
                else if (readFailure == ActiveCampaignSelectionFailure.Missing)
                {
                    if (!CheckpointLocalCommitAnchorStore.TryReopen(catalogRoot, claim.StoreId, first, owner.files,
                            out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor) || anchor == null ||
                        !ActiveCampaignSelectionStore.TryCompareExchangeLocalSelection(catalogRoot, claim.CampaignId,
                            0UL, Guid.Empty, anchor, owner.files, out selection,
                            out ActiveCampaignSelectionFailure selectFailure) || selection == null ||
                        selection.Generation == 0UL || selection.StoreId != claim.StoreId ||
                        selection.AnchorReference == null || !selection.AnchorReference.Equals(first))
                        return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.SelectionRefused,
                            "the converted campaign could not be selected");
                    lastStep = "selected";
                    Observe("selected");
                }
                else
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.SelectionRefused,
                        "the converted campaign's selection could not be read");

                if (!Fence()) return Superseded();
                if (CheckpointNativeMaterializationStore.TryReopenReceipt(catalogRoot, request.NativeSaveFolder,
                        typedBasename, owner.files, out CheckpointNativeMaterializationReadReceipt existing,
                        out _) && existing != null && existing.CampaignId == claim.CampaignId &&
                    existing.StoreId == claim.StoreId && existing.SourceReference.Equals(second))
                {
                    lastStep = "materialized";
                    return null;
                }
                if (!CheckpointNativeMaterializationStore.TryMaterialize(catalogRoot, request.NativeSaveFolder,
                        claim.CampaignId, selection.Generation, selection.StoreId, second,
                        CheckpointNativeMaterializationKind.Continue, owner.files,
                        out CheckpointNativeMaterializationReadReceipt receipt,
                        out CheckpointNativeMaterializationFailure failure) || receipt == null ||
                    !string.Equals(receipt.Basename, typedBasename, StringComparison.Ordinal))
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.MaterializationRefused,
                        "the converted campaign's save slot could not be written (" + failure + ")");
                lastStep = "materialized";
                Observe("materialized");
                return null;
            }

            /// <summary>
            /// Settles an interrupted selection transaction of this campaign by its own journal.
            /// Null when there is none or it was settled; a refusal when it cannot be (a journal
            /// the store cannot read back is the store's to preserve, never the conversion's to guess).
            /// </summary>
            private LegacyConversionResult SettleSelectionJournal()
            {
                if (!ActiveCampaignSelectionStore.HasActiveSelectionJournal(catalogRoot, claim.CampaignId, owner.files))
                    return null;
                if (!ActiveCampaignSelectionStore.TryRecoverSelection(catalogRoot, claim.CampaignId, owner.files,
                        out ActiveCampaignSelectionRecoveryOutcome recovered, out _) ||
                    recovered == ActiveCampaignSelectionRecoveryOutcome.Ambiguous)
                    return Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.SelectionRefused,
                        "the converted campaign's interrupted selection could not be settled");
                return null;
            }

            // ---- reopen -----------------------------------------------------

            /// <summary>
            /// The check every selection of a converted slot ends in, including the
            /// first one's last step: the outcome record is the claim's, the store
            /// still holds the campaign, and the typed slot reopens and carries the
            /// legacy bytes exactly.
            /// </summary>
            private LegacyConversionResult Reopen(LegacyConversionScan scan, bool converted)
            {
                if (scan.DoneUnreadable || scan.Done == null ||
                    !LegacyConversionRecordBytes.SameBytes(scan.Done.GetClaimSha256(), claimDigest) ||
                    scan.Done.Head.CampaignId != claim.CampaignId)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.OutcomeUnreadable,
                        "the conversion's outcome record cannot be read or is not this claim's");
                CampaignRevisionReference recorded = scan.Done.Head;
                string storeRoot = store.StoreRoot(claim.StoreId);

                CheckpointCommittedSnapshot snapshot = null;
                try
                {
                    if (!owner.files.DirectoryExists(storeRoot) ||
                        !CheckpointPublicationStore.TryRecoverAndOpenIndexedCurrent(storeRoot, claim.CampaignId,
                            out snapshot, out _, out _) || snapshot == null ||
                        snapshot.Reference.CampaignId != claim.CampaignId ||
                        snapshot.Reference.Revision < recorded.Revision)
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ConvertedStoreMissing,
                            "the converted campaign's store is gone or unreadable");
                    if (snapshot.Reference.Revision == recorded.Revision &&
                        (!snapshot.Reference.Equals(recorded) ||
                         !LegacyConversionGenesis.TryVerifySecond(snapshot.Manifest, claim,
                            snapshot.Manifest.Lineage?.Parent, out _)))
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ConvertedStoreMissing,
                            "the converted campaign's store does not hold the recorded revision");
                }
                finally
                {
                    try { snapshot?.Dispose(); }
                    catch (Exception)
                    {
                        // Closing a read-only snapshot is never part of the outcome.
                    }
                }

                if (!CheckpointNativeMaterializationStore.TryReopenReceipt(catalogRoot, request.NativeSaveFolder,
                        typedBasename, owner.files, out CheckpointNativeMaterializationReadReceipt receipt,
                        out _) || receipt == null || receipt.CampaignId != claim.CampaignId ||
                    receipt.StoreId != claim.StoreId)
                    return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ConvertedSlotMissing,
                        "the converted campaign's save slot is missing or is not this campaign's");

                // While the campaign is still at the recorded revision the slot is
                // the legacy save: the typed load reads the verbatim legacy bytes.
                if (receipt.SourceReference.Equals(recorded))
                {
                    if (!CheckpointNativeMaterializationStore.TryBindNativeReadSource(receipt,
                            out CheckpointNativeMaterializationReadSource source, out _) || source == null)
                        return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ConvertedSlotMissing,
                            "the converted campaign's save slot cannot be bound");
                    using (source)
                    {
                        if (!source.TryReadNativeData(out byte[] nativeData) || nativeData == null ||
                            !LegacyConversionRecordBytes.SameBytes(LegacySlotEvidence.Sha256(nativeData),
                                claim.GetDatSha256()))
                            return Finish(LegacyConversionStatus.Quarantined, LegacyConversionReason.ConvertedSlotMissing,
                                "the converted campaign's save slot does not hold the legacy save");
                    }
                }
                lastStep = "reopened";
                LegacyConversionResult evidenceFailure = VerifyOriginEvidence(recorded);
                if (evidenceFailure != null) return evidenceFailure;
                // Whatever a crash left of the conversion's private files goes now; with none, nothing is touched.
                store.TryCleanupWork(key);
                return new LegacyConversionResult(
                    converted ? LegacyConversionStatus.Converted : LegacyConversionStatus.AlreadyConverted,
                    LegacyConversionReason.None, LegacySlotReason.None, request.Basename, lastStep,
                    converted ? "the slot is converted: open the typed campaign"
                        : "the slot was converted earlier: open the typed campaign",
                    typedBasename, claim.CampaignId, recorded);
            }

            // ---- helpers ----------------------------------------------------

            private bool Fence()
            {
                try { return request.IsCurrent(); }
                catch (Exception) { return false; }
            }

            private LegacyConversionResult Superseded() =>
                Finish(LegacyConversionStatus.Deferred, LegacyConversionReason.Superseded,
                    "the selection that asked is no longer current");

#if CHECKPOINT_DURABILITY_TEST_SEAM
            private void Observe(string stage) => owner.StageObserver?.Invoke(stage);
#else
            private static void Observe(string stage) { }
#endif

            private LegacyConversionResult Verdict(LegacyConversionStatus status, string detail) =>
                new LegacyConversionResult(status, LegacyConversionReason.ClassifierVerdict,
                    classification.Reason, request.Basename, lastStep, detail);

            internal LegacyConversionResult Finish(LegacyConversionStatus status,
                LegacyConversionReason reason, string detail)
            {
                if (status == LegacyConversionStatus.Quarantined && key != null && store != null &&
                    LegacyConversionQuarantineCodec.IsRecordable(reason) &&
                    LegacyConversionQuarantineCodec.TryCreate(key, reason,
                        out LegacyConversionQuarantine record, out _))
                {
                    // Written once; an existing record is the same refusal. A failed write only means
                    // the refusal is found again, the same way, at the next selection.
                    store.TryWriteQuarantine(key, record, out _);
                }
                return new LegacyConversionResult(status, reason, LegacySlotReason.None, request.Basename,
                    lastStep, detail, null,
                    claim == null ? Guid.Empty : claim.CampaignId);
            }

            /// <summary>
            /// A quarantined slot gets its plain-words report. Best effort and never part of the
            /// outcome: the answer is the same whether or not the report could be written.
            /// </summary>
            internal void WriteReportIfQuarantined(LegacyConversionResult result)
            {
                if (result == null || result.Status != LegacyConversionStatus.Quarantined ||
                    catalogRoot == null) return;
                try
                {
                    var reports = store ?? new LegacyConversionStore(catalogRoot, owner.files);
                    string code = result.Classification != LegacySlotReason.None
                        ? "Quarantined/" + result.Classification : "Quarantined/" + result.Reason;
                    if (reports.TryWriteReport(request.Basename,
                            LegacyConversionWording.Report(request.Basename, result.PlainReason, code),
                            out string path))
                        result.ReportPath = path;
                }
                catch (Exception)
                {
                    // A report is advice for the player, never an input of any decision.
                }
            }
        }
    }
}
