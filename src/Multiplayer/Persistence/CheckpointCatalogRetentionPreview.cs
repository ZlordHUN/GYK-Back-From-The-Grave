using System;
using System.Diagnostics;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One selected campaign's retention dependency. The recent floor is the
    /// oldest revision that the campaign head, its immediate parent and the
    /// requested recent window require. The selection anchor may lower that floor
    /// further; the preview reports both values and never authorizes deletion.
    /// </summary>
    internal sealed class CheckpointCatalogRetentionPreviewEntry
    {
        internal CheckpointCatalogRetentionPreviewEntry(
            CheckpointCatalogSelectionDependency dependency, ulong recentFloor)
        {
            Dependency = dependency ?? throw new ArgumentNullException(nameof(dependency));
            RecentFloor = recentFloor < 1UL ? 1UL : recentFloor;
            ulong anchorRevision = dependency.Record.AnchorReference.Revision;
            EarliestRetainedRevision = anchorRevision < RecentFloor
                ? anchorRevision
                : RecentFloor;
            AnchorPinsFloor = anchorRevision < RecentFloor;
            AnchorMatchesHead = dependency.AnchorMatchesHead;
            AnchorBeyondHead = anchorRevision > dependency.StoreHead.Revision;
        }

        internal CheckpointCatalogSelectionDependency Dependency { get; }
        internal Guid CampaignId => Dependency.Record.CampaignId;
        internal string CampaignIdText => CampaignId.ToString("N");
        internal Guid StoreId => Dependency.Record.StoreId;
        internal ulong SelectionGeneration => Dependency.Record.Generation;
        internal ActiveCampaignSelectionAnchorKind AnchorKind =>
            Dependency.Record.AnchorKind;
        internal CampaignRevisionReference Head => Dependency.StoreHead;
        internal CampaignRevisionReference Anchor =>
            Dependency.Record.AnchorReference;
        internal ulong RecentFloor { get; }
        internal ulong EarliestRetainedRevision { get; }
        internal bool AnchorPinsFloor { get; }
        internal bool AnchorMatchesHead { get; }
        internal bool AnchorBeyondHead { get; }
    }

    /// <summary>
    /// Read-only catalog retention preview. It consumes the catalog dependency
    /// inventory (selections plus each selected store's head under
    /// catalog-before-store lease ordering) and reports the exact revision floor
    /// each selection imposes. Building the preview creates no plan, acquires no
    /// lease itself, repairs nothing and deletes nothing; a separate explicit
    /// <see cref="TryPlanEntry"/> call may create one anchor-pinned plan, while
    /// managed catalog-store cleanup remains refused until that plan is applied
    /// through an exact selected-store transaction.
    /// </summary>
    internal sealed class CheckpointCatalogRetentionPreview
    {
        private readonly string catalogRoot;
        private readonly CheckpointCatalogRetentionPreviewEntry[] entries;

        private CheckpointCatalogRetentionPreview(string ownedCatalogRoot,
            CheckpointCatalogRetentionPreviewEntry[] ownedEntries)
        {
            catalogRoot = ownedCatalogRoot;
            entries = ownedEntries;
        }

        internal string CatalogRoot => catalogRoot;
        internal int Count => entries.Length;
        internal CheckpointCatalogRetentionPreviewEntry GetEntry(int index) =>
            entries[index];

        internal bool TryPlanEntry(int index, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryPlanEntry(index, policy, files, () => clock.ElapsedMilliseconds,
                out plan, out failure);
        }

        /// <summary>
        /// Builds a real, anchor-pinned retention plan for one previewed
        /// selection under catalog-before-store lease ordering. The selection
        /// anchor plus the store's local anchors and passive-install receipts
        /// can only widen retention, and applying the returned plan is still
        /// refused because its root is a managed catalog store.
        /// </summary>
        internal bool TryPlanEntry(int index, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            out CheckpointRetentionPlan plan, out CheckpointRetentionFailure failure)
        {
            plan = null;
            failure = CheckpointRetentionFailure.InvalidRoot;
            if (index < 0 || index >= entries.Length || policy == null ||
                files == null) return false;
            CheckpointCatalogRetentionPreviewEntry entry = entries[index];
            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot,
                entry.StoreId);
            if (!CheckpointRetention.TryPlanSelectedStore(catalogRoot, entry.StoreId,
                    storeRoot, policy, entry.Dependency.Record, files, elapsedMilliseconds,
                    out plan, out failure)) return false;
            CheckpointRetentionCampaign campaign = null;
            for (int i = 0; i < plan.CampaignCount; i++)
                if (plan.GetCampaign(i).CampaignId == entry.CampaignId)
                    campaign = plan.GetCampaign(i);
            if (campaign == null || !campaign.Head.Equals(entry.Head))
            {
                // The store head moved after the preview was built.
                plan = null;
                failure = CheckpointRetentionFailure.PlanStale;
                return false;
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        internal static bool TryBuild(string catalogRoot,
            CheckpointRetentionPolicy policy, ICheckpointPublicationFiles files,
            out CheckpointCatalogRetentionPreview preview,
            out CheckpointCatalogDependencyFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryBuild(catalogRoot, policy, files,
                () => clock.ElapsedMilliseconds, out preview, out failure);
        }

        internal static bool TryBuild(string catalogRoot,
            CheckpointRetentionPolicy policy, ICheckpointPublicationFiles files,
            Func<long> elapsedMilliseconds,
            out CheckpointCatalogRetentionPreview preview,
            out CheckpointCatalogDependencyFailure failure)
        {
            preview = null;
            failure = CheckpointCatalogDependencyFailure.InvalidPolicy;
            if (policy == null) return false;
            if (!CheckpointCatalogDependencyInventory.TryLoad(catalogRoot, files,
                    policy.MaximumPlanMilliseconds, elapsedMilliseconds,
                    out CheckpointCatalogDependencyInventory inventory,
                    out failure)) return false;

            var values = new CheckpointCatalogRetentionPreviewEntry[inventory.SelectionCount];
            ulong keep = (ulong)policy.KeepRecentRevisions;
            ulong pinnedWindow = keep < 2UL ? 2UL : keep;
            for (int i = 0; i < inventory.SelectionCount; i++)
            {
                CheckpointCatalogSelectionDependency dependency =
                    inventory.GetSelection(i);
                ulong headRevision = dependency.StoreHead.Revision;
                ulong recentFloor = headRevision <= pinnedWindow
                    ? 1UL
                    : headRevision - pinnedWindow + 1UL;
                values[i] = new CheckpointCatalogRetentionPreviewEntry(
                    dependency, recentFloor);
            }
            preview = new CheckpointCatalogRetentionPreview(inventory.CatalogRoot, values);
            failure = CheckpointCatalogDependencyFailure.None;
            return true;
        }
    }
}
