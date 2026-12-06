using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal sealed class CheckpointStartupRecoveryReport
    {
        internal const int MaximumDiagnostics = 16;
        private readonly List<string> diagnostics = new List<string>();

        internal int StoresExamined;
        internal int StoreEntriesInspected;
        internal int CampaignsExamined;
        internal int CampaignEntriesInspected;
        internal int CampaignsRecovered;
        internal int MaterializationIntentsExamined;
        internal int MaterializationIntentsRecovered;
        internal int MaterializationIntentFailures;
        internal int AmbiguousCampaigns;
        internal int FailedCampaigns;
        internal bool Incomplete;

        internal IReadOnlyList<string> Diagnostics => diagnostics;
        internal bool HasWork => CampaignsExamined != 0 ||
            CampaignsRecovered != 0 || MaterializationIntentsExamined != 0 ||
            MaterializationIntentsRecovered != 0 || diagnostics.Count != 0;

        internal void Note(string message)
        {
            if (!string.IsNullOrEmpty(message) && diagnostics.Count < MaximumDiagnostics)
                diagnostics.Add(message);
        }

        internal void MarkIncomplete(string message)
        {
            Incomplete = true;
            Note(message);
        }

        internal string Describe()
        {
            string summary = "stores=" + StoresExamined +
                ", storeEntries=" + StoreEntriesInspected +
                ", campaigns=" + CampaignsExamined +
                ", campaignEntries=" + CampaignEntriesInspected +
                ", recovered=" + CampaignsRecovered +
                ", materializationIntents=" + MaterializationIntentsExamined +
                ", materialized=" + MaterializationIntentsRecovered +
                ", materializationIntentFailures=" + MaterializationIntentFailures +
                ", ambiguous=" + AmbiguousCampaigns +
                ", failed=" + FailedCampaigns +
                ", incomplete=" + Incomplete;
            return diagnostics.Count == 0
                ? summary
                : summary + " (" + string.Join("; ", diagnostics) + ")";
        }
    }

    /// <summary>
    /// One bounded recovery pass over the checkpoint catalog before campaign
    /// selection. It validates each managed store before traversing it, counts
    /// every inspected directory entry against a fixed cap, and preserves all
    /// quarantine evidence. An ambiguous campaign is reported and left for an
    /// explicit operator action; this pass never selects or opens a head.
    /// </summary>
    internal static class CheckpointStartupRecovery
    {
        internal const int MaximumStores = 64;
        internal const int MaximumCampaigns = 256;
        internal const int MaximumMaterializationIntents = 256;

        internal static bool TryRun(string nativeSaveFolder,
            out CheckpointStartupRecoveryReport report)
        {
            report = new CheckpointStartupRecoveryReport();
            if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(nativeSaveFolder,
                    out string catalogRoot))
            {
                report.MarkIncomplete("catalog_unresolved");
                return false;
            }

            string storesRoot = Path.Combine(catalogRoot,
                CheckpointReplicaInstallStore.ManagedDirectoryName);
            if (!TryInspectDirectory(storesRoot, out bool storesExist,
                    out string storesError))
            {
                report.MarkIncomplete("stores:" + storesError);
                return false;
            }
            if (!storesExist) return true;
            if (!IsDirectChild(catalogRoot, storesRoot) ||
                !TryValidateDirectory(storesRoot))
            {
                report.MarkIncomplete("stores:invalid_root");
                return false;
            }

            if (!TryListBoundedEntries(storesRoot, MaximumStores,
                    out List<string> stores, out int inspected,
                    out string storesListError))
            {
                report.StoreEntriesInspected = inspected;
                report.MarkIncomplete("stores:" + storesListError);
                return false;
            }
            report.StoreEntriesInspected = inspected;

            // Sorting this bounded list keeps the first recovery attempt stable.
            stores.Sort(StringComparer.Ordinal);
            int selectionIntentsInspected = 0;
            foreach (string storeRoot in stores)
            {
                string storeName = Path.GetFileName(storeRoot);
                if (!Guid.TryParseExact(storeName, "N", out Guid storeId) ||
                    storeId == Guid.Empty ||
                    !string.Equals(storeName, storeId.ToString("N"),
                        StringComparison.Ordinal))
                    continue;

                if (!TryValidateStoreRoot(catalogRoot, storeRoot))
                {
                    report.MarkIncomplete("store_invalid");
                    continue;
                }
                report.StoresExamined++;
                RecoverStore(catalogRoot, nativeSaveFolder, storeRoot, storeId,
                    ref selectionIntentsInspected, report);
            }
            return !report.Incomplete;
        }

        private static void RecoverStore(string catalogRoot, string nativeSaveFolder,
            string storeRoot, Guid storeId, ref int selectionIntentsInspected,
            CheckpointStartupRecoveryReport report)
        {
            int remainingEntries = MaximumCampaigns - report.CampaignEntriesInspected;
            if (remainingEntries <= 0)
            {
                report.MarkIncomplete("campaign_bound");
                return;
            }
            if (!TryListCampaigns(storeRoot, report, remainingEntries,
                    out List<Guid> campaigns)) return;

            // Only a selection journal bound to an exact materialization intent
            // may be resolved before publication recovery. An intent with no
            // selection journal may name a head whose publication journal still
            // needs to advance it.
            PrepareSelectionJournalsBeforePublication(catalogRoot, nativeSaveFolder, storeRoot,
                storeId, ref selectionIntentsInspected, report);

            foreach (Guid campaignId in campaigns)
            {
                if (report.CampaignsExamined >= MaximumCampaigns)
                {
                    report.MarkIncomplete("campaign_bound");
                    return;
                }
                report.CampaignsExamined++;
                bool recovered;
                CheckpointRecoveryOutcome outcome;
                CheckpointPublicationFailure failure;
                try
                {
                    recovered = CheckpointPublicationStore.TryRecover(storeRoot,
                        campaignId, out outcome, out _, out failure);
                }
                catch (Exception exception)
                {
                    recovered = false;
                    outcome = CheckpointRecoveryOutcome.Ambiguous;
                    failure = CheckpointPublicationFailure.StorageFailure;
                    report.MarkIncomplete("campaign_throw:" + exception.GetType().Name);
                }
                if (!recovered)
                {
                    report.FailedCampaigns++;
                    if (outcome == CheckpointRecoveryOutcome.Ambiguous)
                        report.AmbiguousCampaigns++;
                    report.Note("campaign:" + campaignId.ToString("N") + ":" + failure);
                    if (failure == CheckpointPublicationFailure.StorageFailure ||
                        failure == CheckpointPublicationFailure.InvalidRoot ||
                        failure == CheckpointPublicationFailure.PublicationBusy ||
                        failure == CheckpointPublicationFailure.PublicationLockUnavailable)
                        report.MarkIncomplete("campaign_incomplete");
                    continue;
                }
                if (outcome != CheckpointRecoveryOutcome.None)
                    report.CampaignsRecovered++;
            }

            // Publication recovery may have advanced the fork head, reaffirmed its
            // local anchor, or recovered an interrupted source continuation. Only
            // then can owed native materialization safely complete in this startup.
            RecoverMaterializationIntents(catalogRoot, nativeSaveFolder, storeRoot,
                storeId, report);
        }

        private static void PrepareSelectionJournalsBeforePublication(string catalogRoot,
            string nativeSaveFolder, string storeRoot, Guid storeId,
            ref int inspected, CheckpointStartupRecoveryReport report)
        {
            if (!CheckpointNativeMaterializationIntentStore.TryList(storeRoot,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    out CheckpointNativeMaterializationIntent[] intents))
            {
                report.MarkIncomplete("materialization_intents_invalid");
                return;
            }
            if (intents == null || intents.Length == 0) return;
            if (intents.Length > MaximumMaterializationIntents - inspected)
            {
                report.MarkIncomplete("materialization_intent_bound");
                return;
            }
            inspected += intents.Length;

            foreach (CheckpointNativeMaterializationIntent intent in intents)
            {
                if (intent == null || intent.StoreId != storeId ||
                    !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                        catalogRoot, nativeSaveFolder) ||
                    !SamePath(intent.CatalogRoot, catalogRoot) ||
                    !SamePath(intent.StoreRoot, storeRoot) ||
                    !SamePath(intent.NativeFolder, nativeSaveFolder)) continue;

                // Each helper is a no-op when this exact campaign has no selection
                // journal. A present journal is replayed only after its intent's
                // committed target, anchor, and expected record are verified.
                try
                {
                    if (intent.Kind == CheckpointMaterializationIntentKind.Fork)
                        CheckpointNativeMaterializationIntentStore
                            .TryRecoverForkSelectionJournalBeforePublication(intent,
                                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                    else if (intent.Kind == CheckpointMaterializationIntentKind.Continue)
                        CheckpointNativeMaterializationIntentStore
                            .TryRecoverContinueSelectionJournalBeforePublication(intent,
                                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                }
                catch (Exception) { }
            }
        }

        private static void RecoverMaterializationIntents(string catalogRoot,
            string nativeSaveFolder, string storeRoot, Guid storeId,
            CheckpointStartupRecoveryReport report)
        {
            if (!CheckpointNativeMaterializationIntentStore.TryList(storeRoot,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    out CheckpointNativeMaterializationIntent[] intents))
            {
                report.MaterializationIntentFailures++;
                report.MarkIncomplete("materialization_intents_invalid");
                return;
            }
            if (intents == null || intents.Length == 0) return;
            if (intents.Length > MaximumMaterializationIntents -
                    report.MaterializationIntentsExamined)
            {
                report.MarkIncomplete("materialization_intent_bound");
                return;
            }

            foreach (CheckpointNativeMaterializationIntent intent in intents)
            {
                report.MaterializationIntentsExamined++;
                if (intent == null || intent.StoreId != storeId ||
                    !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                        catalogRoot, nativeSaveFolder) ||
                    !SamePath(intent.CatalogRoot, catalogRoot) ||
                    !SamePath(intent.StoreRoot, storeRoot) ||
                    !SamePath(intent.NativeFolder, nativeSaveFolder))
                {
                    report.MaterializationIntentFailures++;
                    report.Note("materialization_intent:foreign");
                    continue;
                }

                bool recovered;
                try
                {
                    if (CheckpointNativeMaterializationIntentStore.IsUncommitted(intent,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores))
                    {
                        recovered = CheckpointNativeMaterializationIntentStore.TryDeleteExact(
                            storeRoot, intent,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);
                    }
                    else
                    {
                        recovered = CheckpointNativeMaterializationIntentStore.TryRecover(intent,
                            CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                            out string _);
                    }
                }
                catch (Exception)
                {
                    recovered = false;
                }
                if (recovered)
                {
                    report.MaterializationIntentsRecovered++;
                    continue;
                }
                report.MaterializationIntentFailures++;
                report.Note("materialization_intent:" + intent.OperationId.ToString("N") +
                    ":unresolved");
            }
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar), comparison);
            }
            catch (Exception) { return false; }
        }

        private static bool TryListCampaigns(string storeRoot,
            CheckpointStartupRecoveryReport report, int maximumEntries,
            out List<Guid> campaigns)
        {
            campaigns = new List<Guid>();
            string headsPath = CheckpointPublicationStore.HeadsPath(storeRoot);
            if (!TryInspectDirectory(headsPath, out bool headsExist,
                    out string headsError))
            {
                report.MarkIncomplete("heads:" + headsError);
                return false;
            }
            if (!headsExist) return true;
            if (!IsDirectChild(storeRoot, headsPath) ||
                !TryValidateDirectory(headsPath))
            {
                report.MarkIncomplete("heads:invalid_root");
                return false;
            }

            if (!TryListBoundedEntries(headsPath, maximumEntries,
                    out List<string> entries, out int inspected,
                    out string listError))
            {
                report.CampaignEntriesInspected += inspected;
                report.MarkIncomplete("heads:" + listError);
                return false;
            }
            report.CampaignEntriesInspected += inspected;
            entries.Sort(StringComparer.Ordinal);

            var seen = new HashSet<Guid>();
            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                string extension;
                if (name.EndsWith(".head", StringComparison.Ordinal))
                    extension = ".head";
                else if (name.EndsWith(".journal", StringComparison.Ordinal))
                    extension = ".journal";
                else
                    continue;

                string stem = name.Substring(0, name.Length - extension.Length);
                if (!Guid.TryParseExact(stem, "N", out Guid campaignId) ||
                    campaignId == Guid.Empty ||
                    !string.Equals(stem, campaignId.ToString("N"), StringComparison.Ordinal))
                {
                    report.MarkIncomplete("campaign_name_invalid");
                    continue;
                }

                if (!TryValidateEvidenceFile(entry))
                {
                    report.MarkIncomplete("campaign_evidence_invalid");
                    report.AmbiguousCampaigns++;
                    report.FailedCampaigns++;
                    continue;
                }
                if (seen.Add(campaignId)) campaigns.Add(campaignId);
            }
            return true;
        }

        /// <summary>
        /// Reads at most limit + 1 raw entries. The extra entry distinguishes a
        /// complete scan at the limit from a truncated one; it is included in
        /// the inspected count, including when it is unrelated or invalid.
        /// </summary>
        private static bool TryListBoundedEntries(string path, int limit,
            out List<string> entries, out int inspected, out string error)
        {
            entries = new List<string>(Math.Min(limit, 64));
            inspected = 0;
            error = null;
            try
            {
                using (IEnumerator<string> iterator =
                       Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                {
                    while (iterator.MoveNext())
                    {
                        inspected++;
                        if (inspected > limit)
                        {
                            error = "entry_bound";
                            return false;
                        }
                        entries.Add(iterator.Current);
                    }
                }
                return true;
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name;
                return false;
            }
        }

        private static bool TryInspectDirectory(string path, out bool exists,
            out string error)
        {
            exists = false;
            error = null;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                exists = true;
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                {
                    error = "invalid_directory";
                    return false;
                }
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception exception)
            {
                error = exception.GetType().Name;
                return false;
            }
        }

        private static bool TryValidateDirectory(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    Directory.Exists(path);
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateEvidenceFile(string path)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateStoreRoot(string catalogRoot, string storeRoot)
        {
            try
            {
                return IsDirectChild(Path.Combine(catalogRoot,
                        CheckpointReplicaInstallStore.ManagedDirectoryName), storeRoot) &&
                    CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        storeRoot, out string resolvedCatalog) &&
                    PathEquals(resolvedCatalog, catalogRoot) &&
                    TryValidateDirectory(storeRoot);
            }
            catch (Exception) { return false; }
        }

        private static bool IsDirectChild(string parent, string child)
        {
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(child)) return false;
            try
            {
                string fullParent = Path.GetFullPath(parent);
                string fullChild = Path.GetFullPath(child);
                return PathEquals(Path.GetDirectoryName(fullChild), fullParent);
            }
            catch (Exception) { return false; }
        }

        private static bool PathEquals(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(
                    TrimEndingSeparator(Path.GetFullPath(left)),
                    TrimEndingSeparator(Path.GetFullPath(right)), comparison);
            }
            catch (Exception) { return false; }
        }

        private static string TrimEndingSeparator(string path)
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            int end = path.Length;
            while (end > root.Length &&
                (path[end - 1] == Path.DirectorySeparatorChar ||
                 path[end - 1] == Path.AltDirectorySeparatorChar))
                end--;
            return end == path.Length ? path : path.Substring(0, end);
        }
    }
}
