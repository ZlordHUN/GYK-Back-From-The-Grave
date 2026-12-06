using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>What the save-slot selection does next with a legacy slot.</summary>
    internal enum LegacySelectionAction : byte
    {
        /// <summary>Nothing to convert (or it could not be converted now): load the slot the old way.</summary>
        ContinueOldWay = 0,

        /// <summary>The slot is converted: load this typed campaign slot instead.</summary>
        OpenTypedSlot = 1,

        /// <summary>The one-time question is open; this selection ends and the answer re-drives it.</summary>
        Wait = 2
    }

    /// <summary>The answer to the one-time question, or that it is still open.</summary>
    internal enum LegacyOwnSaveAnswer : byte
    {
        /// <summary>The question is shown and not answered yet; the answer arrives later.</summary>
        Pending = 0,

        /// <summary>"Convert it to a campaign".</summary>
        Convert = 1,

        /// <summary>"Not now": nothing is recorded and the question comes again next time.</summary>
        NotNow = 2
    }

    /// <summary>The menu's side of the one-time question (the game shows a dialog; a test answers).</summary>
    internal interface ILegacyOwnSavePrompt
    {
        LegacyOwnSaveAnswer Ask(string basename);
    }

    internal sealed class LegacySelectionOutcome
    {
        internal LegacySelectionOutcome(LegacySelectionAction action, LegacyConversionResult result,
            string typedBasename = null)
        {
            Action = action;
            Result = result;
            TypedBasename = typedBasename;
        }

        internal LegacySelectionAction Action { get; }

        /// <summary>The coordinator's last answer; null when the coordinator was not asked.</summary>
        internal LegacyConversionResult Result { get; }

        internal string TypedBasename { get; }
    }

    /// <summary>
    /// The save-slot selection's use of the conversion. Called for a legacy slot before the old
    /// load path, only while the switch is on; with the switch off it answers
    /// <see cref="LegacySelectionAction.ContinueOldWay"/> without asking the coordinator anything.
    /// </summary>
    internal sealed class LegacyConversionSelection
    {
        private readonly LegacyConversionCoordinator coordinator;

        internal LegacyConversionSelection(LegacyConversionCoordinator conversion)
        {
            coordinator = conversion ?? throw new ArgumentNullException(nameof(conversion));
        }

        internal LegacySelectionOutcome Select(LegacyConversionRequest request, ILegacyOwnSavePrompt prompt)
        {
            if (!LegacyConversionSwitch.IsEnabled || request == null)
                return new LegacySelectionOutcome(LegacySelectionAction.ContinueOldWay, null);
            LegacyConversionResult result = coordinator.Run(request);
            if (result.Status == LegacyConversionStatus.NeedsConfirmation)
            {
                LegacyOwnSaveAnswer answer = prompt == null ? LegacyOwnSaveAnswer.NotNow : prompt.Ask(request.Basename);
                if (answer == LegacyOwnSaveAnswer.Pending)
                    return new LegacySelectionOutcome(LegacySelectionAction.Wait, result);
                if (answer != LegacyOwnSaveAnswer.Convert)
                    return new LegacySelectionOutcome(LegacySelectionAction.ContinueOldWay, result);
                result = coordinator.Run(request.WithConfirmedOwnSave());
            }
            return Map(result);
        }

        /// <summary>The answer "Convert it to a campaign" arrived after the selection had waited for it.</summary>
        internal LegacySelectionOutcome Confirm(LegacyConversionRequest request)
        {
            if (!LegacyConversionSwitch.IsEnabled || request == null)
                return new LegacySelectionOutcome(LegacySelectionAction.ContinueOldWay, null);
            return Map(coordinator.Run(request.WithConfirmedOwnSave()));
        }

        private static LegacySelectionOutcome Map(LegacyConversionResult result) =>
            result.OpensTypedCampaign
                ? new LegacySelectionOutcome(LegacySelectionAction.OpenTypedSlot, result, result.TypedBasename)
                : new LegacySelectionOutcome(LegacySelectionAction.ContinueOldWay, result);
    }

    internal enum LegacySlotMenuKind : byte
    {
        /// <summary>Nothing to show: an ordinary row.</summary>
        Plain = 0,

        /// <summary>The row carries "Needs attention" and a note row explains why.</summary>
        NeedsAttention = 1,

        /// <summary>The first selection asks the one-time question.</summary>
        NeedsConfirmation = 2,

        /// <summary>The slot was converted; selecting it opens its campaign.</summary>
        Converted = 3
    }

    internal sealed class LegacySlotMenuState
    {
        internal static readonly LegacySlotMenuState Plain =
            new LegacySlotMenuState(LegacySlotMenuKind.Plain, null, null, null, null);

        internal LegacySlotMenuState(LegacySlotMenuKind kind, string basename, string reason,
            string reportText, string reportPath)
        {
            Kind = kind;
            Basename = basename;
            Reason = reason ?? string.Empty;
            ReportText = reportText;
            ReportPath = reportPath;
        }

        internal LegacySlotMenuKind Kind { get; }
        internal string Basename { get; }

        /// <summary>The plain-words reason (NeedsAttention only).</summary>
        internal string Reason { get; }

        /// <summary>The report's words (NeedsAttention only).</summary>
        internal string ReportText { get; }

        /// <summary>Where the report is (to be) written (NeedsAttention only).</summary>
        internal string ReportPath { get; }

        /// <summary>What the player reads when they choose the note row.</summary>
        internal string Note => Kind == LegacySlotMenuKind.NeedsAttention
            ? LegacyConversionWording.Note(Basename, Reason, ReportPath) : string.Empty;
    }

    /// <summary>
    /// What the save menu shows for a slot, decided from the slot's files and the conversion's own
    /// records alone (reads only; nothing is loaded and nothing but the reading is asked of the game).
    /// A slot is "Needs attention" when the classifier set it aside or when the game's own load
    /// refused its exact bytes (the durable quarantine record); a quarantine that only the
    /// conversion's other evidence reveals (a missing store, a damaged claim) is found, and shown, when
    /// the slot is selected. With the switch off every slot is plain and nothing is read.
    /// </summary>
    internal sealed class LegacyConversionMenu
    {
        private readonly ILegacyDatSeedReader seeds;
        private readonly ICheckpointPublicationFiles files;
        private readonly Func<string, ILegacySlotFileReader> readers;

        internal LegacyConversionMenu(ILegacyDatSeedReader seedReader,
            ICheckpointPublicationFiles publicationFiles = null,
            Func<string, ILegacySlotFileReader> readerFactory = null)
        {
            seeds = seedReader ?? throw new ArgumentNullException(nameof(seedReader));
            files = publicationFiles ?? CheckpointPublicationStore.DefaultFilesForAuxiliaryStores;
            readers = readerFactory ?? (folder => new LegacyFolderFileReader(folder));
        }

        internal LegacySlotMenuState Describe(string nativeSaveFolder, string basename, ulong localSteamId)
        {
            if (!LegacyConversionSwitch.IsEnabled || string.IsNullOrEmpty(nativeSaveFolder) ||
                !LegacySlotNames.IsLookupSafe(basename) || localSteamId == 0UL)
                return LegacySlotMenuState.Plain;
            try
            {
                if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(nativeSaveFolder, out string catalogRoot))
                    return LegacySlotMenuState.Plain;
                var store = new LegacyConversionStore(catalogRoot, files);
                LegacySlotClassification classification = LegacySlotClassifier.Classify(
                    readers(nativeSaveFolder), seeds, basename, localSteamId);
                switch (classification.Outcome)
                {
                    case LegacySlotOutcome.Quarantine:
                        return Attention(store, basename, LegacyConversionWording.Reason(classification.Reason),
                            "Quarantined/" + classification.Reason);
                    case LegacySlotOutcome.ConvertibleHostBound:
                    case LegacySlotOutcome.ConvertibleNeedsConfirmation:
                        break;
                    default:
                        return LegacySlotMenuState.Plain;
                }
                byte[] key = classification.ComputeClaimKey();
                if (key == null) return LegacySlotMenuState.Plain;
                if (store.TryReadQuarantine(key, out LegacyConversionQuarantine refused, out LegacyConversionStoreFailure qf))
                    return Attention(store, basename, LegacyConversionWording.Reason(refused.Reason),
                        "Quarantined/" + refused.Reason);
                if (qf != LegacyConversionStoreFailure.Missing)
                    return Attention(store, basename,
                        LegacyConversionWording.Reason(LegacyConversionReason.QuarantineRecordUnreadable),
                        "Quarantined/" + LegacyConversionReason.QuarantineRecordUnreadable);
                if (!store.TryScan(basename, key, out LegacyConversionScan scan, out _) || scan == null)
                    return LegacySlotMenuState.Plain;
                if (scan.Done != null) return new LegacySlotMenuState(LegacySlotMenuKind.Converted, basename, null, null, null);
                bool confirmed = scan.Claim != null && scan.Claim.HostBinding == LegacyHostBinding.UserConfirmed;
                if (classification.Outcome == LegacySlotOutcome.ConvertibleNeedsConfirmation && !confirmed)
                    return new LegacySlotMenuState(LegacySlotMenuKind.NeedsConfirmation, basename, null, null, null);
                return LegacySlotMenuState.Plain;
            }
            catch (Exception)
            {
                // A menu line is never worth a fault in the menu.
                return LegacySlotMenuState.Plain;
            }
        }

        private static LegacySlotMenuState Attention(LegacyConversionStore store, string basename,
            string reason, string code) =>
            new LegacySlotMenuState(LegacySlotMenuKind.NeedsAttention, basename, reason,
                LegacyConversionWording.Report(basename, reason, code), store.ReportPath(basename));

        /// <summary>
        /// Writes the report a note row names (the player chose the row). Best effort; the note
        /// reads the same whether or not the file could be written.
        /// </summary>
        internal bool TryWriteReport(string nativeSaveFolder, LegacySlotMenuState state)
        {
            if (state == null || state.Kind != LegacySlotMenuKind.NeedsAttention ||
                !CheckpointNativeMaterializationCatalogRoot.TryResolve(nativeSaveFolder, out string catalogRoot))
                return false;
            try
            {
                return new LegacyConversionStore(catalogRoot, files).TryWriteReport(state.Basename,
                    state.ReportText, out _);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
