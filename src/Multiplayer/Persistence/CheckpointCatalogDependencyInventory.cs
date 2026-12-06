using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointCatalogDependencyFailure
    {
        None,
        InvalidRoot,
        PublicationBusy,
        PublicationLockUnavailable,
        Ambiguous,
        EntryLimitReached,
        InvalidSelection,
        InvalidPolicy,
        StoreUnavailable,
        BudgetExceeded,
        StorageFailure
    }

    /// <summary>
    /// One visible campaign selection and the exact head of the store it names.
    /// The selection anchor and the store head are reported separately: the
    /// anchor records the install selected at the last switch, while the store's
    /// head is the visible moving revision. This inventory does not decide that
    /// they match or that cleanup is safe.
    /// </summary>
    internal sealed class CheckpointCatalogSelectionDependency
    {
        internal CheckpointCatalogSelectionDependency(
            ActiveCampaignSelectionRecord record,
            CampaignRevisionReference storeHead)
        {
            Record = record ?? throw new ArgumentNullException(nameof(record));
            StoreHead = storeHead ?? throw new ArgumentNullException(nameof(storeHead));
        }

        internal ActiveCampaignSelectionRecord Record { get; }
        internal CampaignRevisionReference StoreHead { get; }
        internal bool AnchorMatchesHead => StoreHead.Equals(Record.AnchorReference);
    }

    /// <summary>
    /// A bounded, read-only view of one managed campaign catalog. Loading takes
    /// the existing catalog publication-lease sentinel and then each selected
    /// store's existing sentinel in catalog-before-store order; it creates no
    /// sentinel, campaign record or directory, repairs no retired disposition and
    /// deletes nothing.
    ///
    /// The inventory proves only that every readable selection resolves to an
    /// existing store with a readable campaign head. Journals, malformed or
    /// unknown catalog entries and missing stores are reported as ambiguity or
    /// unavailability. It is input for a future catalog-aware cleanup plan, not
    /// authorization for that plan.
    /// </summary>
    internal sealed class CheckpointCatalogDependencyInventory
    {
        internal const int MaximumSelections = 256;
        internal const int MaximumStores = 256;

        private readonly CheckpointCatalogSelectionDependency[] selections;
        private readonly Guid[] storeIds;

        private CheckpointCatalogDependencyInventory(
            string catalogRoot,
            CheckpointCatalogSelectionDependency[] ownedSelections,
            Guid[] ownedStoreIds)
        {
            CatalogRoot = catalogRoot;
            selections = ownedSelections;
            storeIds = ownedStoreIds;
            var selected = new HashSet<Guid>();
            for (int i = 0; i < ownedSelections.Length; i++)
                selected.Add(ownedSelections[i].Record.StoreId);
            SelectedStoreCount = selected.Count;
            UnreferencedStoreCount = ownedStoreIds.Length - SelectedStoreCount;
        }

        internal string CatalogRoot { get; }
        internal int SelectionCount => selections.Length;
        internal int CatalogStoreCount => storeIds.Length;
        internal int SelectedStoreCount { get; }
        internal int UnreferencedStoreCount { get; }
        internal CheckpointCatalogSelectionDependency GetSelection(int index) =>
            selections[index];
        internal Guid GetStoreId(int index) => storeIds[index];

        internal static bool TryLoad(string catalogRoot,
            ICheckpointPublicationFiles files,
            out CheckpointCatalogDependencyInventory inventory,
            out CheckpointCatalogDependencyFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryLoad(catalogRoot, files,
                CheckpointRetentionPolicy.Default.MaximumPlanMilliseconds,
                () => clock.ElapsedMilliseconds, out inventory, out failure);
        }

        internal static bool TryLoad(string catalogRoot,
            ICheckpointPublicationFiles files, long maximumPlanMilliseconds,
            Func<long> elapsedMilliseconds,
            out CheckpointCatalogDependencyInventory inventory,
            out CheckpointCatalogDependencyFailure failure)
        {
            inventory = null;
            failure = CheckpointCatalogDependencyFailure.InvalidRoot;
            if (files == null || maximumPlanMilliseconds < 0L || !CheckpointPublicationStore
                    .TryResolveManagedRootForAuxiliary(catalogRoot, out string rootPath))
                return false;
            failure = CheckpointCatalogDependencyFailure.StorageFailure;
            if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                    out failure)) return false;
            if (!CheckpointPublicationLease.TryAcquireExisting(rootPath,
                    out CheckpointPublicationLease lease,
                    out CheckpointPublicationFailure leaseFailure))
            {
                failure = MapLeaseFailure(leaseFailure);
                return false;
            }
            using (lease)
            {
                try
                {
                    if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                            out failure) ||
                        !TryReadSelections(rootPath, files, maximumPlanMilliseconds,
                            elapsedMilliseconds,
                            out ActiveCampaignSelectionRecord[] records,
                            out failure) ||
                        !TryReadStoreIds(rootPath, files, maximumPlanMilliseconds,
                            elapsedMilliseconds, out Guid[] storeIds,
                            out failure)) return false;

                    var selected = new CheckpointCatalogSelectionDependency[records.Length];
                    for (int i = 0; i < records.Length; i++)
                    {
                        if (!CheckBudget(maximumPlanMilliseconds,
                                elapsedMilliseconds, out failure)) return false;
                        ActiveCampaignSelectionRecord record = records[i];
                        if (Array.BinarySearch(storeIds, record.StoreId) < 0)
                        {
                            failure = CheckpointCatalogDependencyFailure.StoreUnavailable;
                            return false;
                        }
                        string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                            rootPath, record.StoreId);
                        if (!CheckBudget(maximumPlanMilliseconds,
                                elapsedMilliseconds, out failure)) return false;
                        if (!CheckpointPublicationLease.TryAcquireExisting(storeRoot,
                                out CheckpointPublicationLease storeLease,
                                out CheckpointPublicationFailure storeLeaseFailure))
                        {
                            failure = MapLeaseFailure(storeLeaseFailure);
                            return false;
                        }
                        CampaignRevisionReference head;
                        using (storeLease)
                        {
                            if (!CheckBudget(maximumPlanMilliseconds,
                                    elapsedMilliseconds, out failure)) return false;
                            if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                                    record.CampaignId, out head,
                                    out CheckpointPublicationFailure headFailure) ||
                                head == null)
                            {
                                failure = headFailure == CheckpointPublicationFailure.HeadMissing
                                    ? CheckpointCatalogDependencyFailure.StoreUnavailable
                                    : CheckpointCatalogDependencyFailure.Ambiguous;
                                return false;
                            }
                        }
                        selected[i] = new CheckpointCatalogSelectionDependency(record, head);
                    }

                    inventory = new CheckpointCatalogDependencyInventory(rootPath,
                        selected, storeIds);
                    failure = CheckpointCatalogDependencyFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    inventory = null;
                    failure = CheckpointCatalogDependencyFailure.StorageFailure;
                    return false;
                }
            }
        }

        private static bool TryReadSelections(string rootPath,
            ICheckpointPublicationFiles files, long maximumPlanMilliseconds,
            Func<long> elapsedMilliseconds,
            out ActiveCampaignSelectionRecord[] records,
            out CheckpointCatalogDependencyFailure failure)
        {
            records = new ActiveCampaignSelectionRecord[0];
            failure = CheckpointCatalogDependencyFailure.Ambiguous;
            string directory = Path.Combine(rootPath,
                ActiveCampaignSelectionStore.ManagedDirectoryName);
            if (!files.DirectoryExists(directory))
            {
                failure = files.FileExists(directory)
                    ? CheckpointCatalogDependencyFailure.Ambiguous
                    : CheckpointCatalogDependencyFailure.None;
                return failure == CheckpointCatalogDependencyFailure.None;
            }
            if (files.FileExists(directory))
            {
                failure = CheckpointCatalogDependencyFailure.Ambiguous;
                return false;
            }
            string[] names;
            try
            {
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                names = files.ListFiles(directory);
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                if (Directory.GetDirectories(directory).Length != 0)
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
            }
            catch (Exception)
            {
                failure = CheckpointCatalogDependencyFailure.StorageFailure;
                return false;
            }
            if (names == null || names.Length > MaximumSelections * 2)
            {
                failure = CheckpointCatalogDependencyFailure.EntryLimitReached;
                return false;
            }
            var values = new List<ActiveCampaignSelectionRecord>(names.Length);
            for (int i = 0; i < names.Length; i++)
            {
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                string name = names[i];
                if (name.EndsWith(".selection-journal", StringComparison.Ordinal))
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
                bool retired = name.EndsWith(".selection-retired",
                    StringComparison.Ordinal);
                if (!retired && !name.EndsWith(".selection", StringComparison.Ordinal))
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
                string suffix = retired ? ".selection-retired" : ".selection";
                string stem = name.Substring(0, name.Length - suffix.Length);
                if (!Guid.TryParseExact(stem, "N", out Guid campaignId) ||
                    campaignId == Guid.Empty ||
                    !string.Equals(stem, campaignId.ToString("N"), StringComparison.Ordinal))
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
                if (retired)
                {
                    if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                            out failure)) return false;
                    if (!ActiveCampaignSelectionStore.TryValidateRetiredSelectionReadOnly(
                            rootPath, campaignId, files, out bool present, out bool valid) ||
                        !present || !valid)
                    {
                        failure = CheckpointCatalogDependencyFailure.Ambiguous;
                        return false;
                    }
                    continue;
                }
                string path = Path.Combine(directory, name);
                if (files.DirectoryExists(path) ||
                    !TryReadBounded(files, path,
                        ActiveCampaignSelectionCodec.MaximumEncodedSize,
                        out byte[] bytes) ||
                    !ActiveCampaignSelectionCodec.TryDecode(bytes,
                        out ActiveCampaignSelectionRecord record) ||
                    record == null || record.CampaignId != campaignId)
                {
                    failure = CheckpointCatalogDependencyFailure.InvalidSelection;
                    return false;
                }
                if (values.Count >= MaximumSelections)
                {
                    failure = CheckpointCatalogDependencyFailure.EntryLimitReached;
                    return false;
                }
                values.Add(record);
            }
            values.Sort(CompareRecords);
            for (int i = 1; i < values.Count; i++)
                if (values[i - 1].CampaignId == values[i].CampaignId)
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
            records = values.ToArray();
            failure = CheckpointCatalogDependencyFailure.None;
            return true;
        }

        private static bool TryReadStoreIds(string rootPath,
            ICheckpointPublicationFiles files, long maximumPlanMilliseconds,
            Func<long> elapsedMilliseconds, out Guid[] storeIds,
            out CheckpointCatalogDependencyFailure failure)
        {
            storeIds = new Guid[0];
            failure = CheckpointCatalogDependencyFailure.Ambiguous;
            string directory = Path.Combine(rootPath,
                CheckpointReplicaInstallStore.ManagedDirectoryName);
            if (!files.DirectoryExists(directory))
            {
                failure = files.FileExists(directory)
                    ? CheckpointCatalogDependencyFailure.Ambiguous
                    : CheckpointCatalogDependencyFailure.None;
                return failure == CheckpointCatalogDependencyFailure.None;
            }
            string[] directories;
            string[] filesInDirectory;
            try
            {
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                directories = Directory.GetDirectories(directory);
                filesInDirectory = Directory.GetFiles(directory);
            }
            catch (Exception)
            {
                failure = CheckpointCatalogDependencyFailure.StorageFailure;
                return false;
            }
            if (directories.Length > MaximumStores ||
                filesInDirectory.Length > MaximumStores)
            {
                failure = CheckpointCatalogDependencyFailure.EntryLimitReached;
                return false;
            }
            var ids = new List<Guid>(directories.Length);
            for (int i = 0; i < directories.Length; i++)
            {
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                string name = Path.GetFileName(directories[i]);
                if (!Guid.TryParseExact(name, "N", out Guid storeId) ||
                    storeId == Guid.Empty ||
                    !string.Equals(name, storeId.ToString("N"), StringComparison.Ordinal) ||
                    ids.Contains(storeId) ||
                    !CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                        directories[i]))
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
                ids.Add(storeId);
            }
            for (int i = 0; i < filesInDirectory.Length; i++)
            {
                if (!CheckBudget(maximumPlanMilliseconds, elapsedMilliseconds,
                        out failure)) return false;
                // Windows stores one write-through initialization marker as a
                // sibling of each managed directory. No other catalog file is
                // expected here; anything else is preserved as ambiguity.
                if (!CheckpointRetention.IsValidatedDirectoryMarkerForChildren(
                        directory, directories, filesInDirectory[i]))
                {
                    failure = CheckpointCatalogDependencyFailure.Ambiguous;
                    return false;
                }
            }
            ids.Sort();
            storeIds = ids.ToArray();
            failure = CheckpointCatalogDependencyFailure.None;
            return true;
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long physicalLength = new FileInfo(path).Length;
                if (physicalLength <= 0L || physicalLength > maximum) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite ||
                        !stream.CanSeek || stream.Length <= 0L ||
                        stream.Length > maximum || stream.Length != physicalLength) return false;
                    var buffer = new byte[maximum + 1];
                    int length = 0;
                    while (true)
                    {
                        int read = stream.Read(buffer, length,
                            buffer.Length - length);
                        if (read <= 0) break;
                        length += read;
                        if (length == buffer.Length) break;
                    }
                    if (length != stream.Length || length > maximum ||
                        stream.ReadByte() != -1) return false;
                    var owned = new byte[length];
                    Array.Copy(buffer, owned, length);
                    bytes = owned;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool CheckBudget(long maximumPlanMilliseconds,
            Func<long> elapsedMilliseconds,
            out CheckpointCatalogDependencyFailure failure)
        {
            failure = CheckpointCatalogDependencyFailure.None;
            if (maximumPlanMilliseconds <= 0L) return true;
            try
            {
                if (elapsedMilliseconds != null &&
                    elapsedMilliseconds() <= maximumPlanMilliseconds) return true;
            }
            catch (Exception) { }
            failure = CheckpointCatalogDependencyFailure.BudgetExceeded;
            return false;
        }

        private static int CompareRecords(ActiveCampaignSelectionRecord left,
            ActiveCampaignSelectionRecord right)
            => left.CampaignId.CompareTo(right.CampaignId);

        private static CheckpointCatalogDependencyFailure MapLeaseFailure(
            CheckpointPublicationFailure failure)
        {
            if (failure == CheckpointPublicationFailure.PublicationBusy)
                return CheckpointCatalogDependencyFailure.PublicationBusy;
            if (failure == CheckpointPublicationFailure.PublicationLockUnavailable)
                return CheckpointCatalogDependencyFailure.PublicationLockUnavailable;
            return CheckpointCatalogDependencyFailure.StorageFailure;
        }
    }
}
