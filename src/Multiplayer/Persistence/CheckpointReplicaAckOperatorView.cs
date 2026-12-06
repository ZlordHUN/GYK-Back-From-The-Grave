using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointReplicaAckViewStatus
    {
        Ready,
        NoCatalog,
        InvalidInput,
        CatalogUnavailable
    }

    /// <summary>
    /// Read-only operator view of the durable replica ACKs: for each selected
    /// campaign, which published revisions have a frozen roster and which of their
    /// required remote peers are pending, acknowledged or failed.
    /// <list type="bullet">
    /// <item>It reads only the durable roster and peer records, under the catalog
    /// lease and then each selected store's lease, in that order. It writes,
    /// repairs and deletes nothing and holds no live capability.</item>
    /// <item>A roster that cannot be read exactly is reported as unreadable with its
    /// reason, never as empty or zero. A head without a roster is reported as
    /// absent: that means none was frozen (no remote peer was required, or the
    /// freeze did not run), not that nobody needs the revision.</item>
    /// <item>Output is bounded: at most <see cref="MaximumRevisionsPerCampaign"/>
    /// revisions per campaign, newest first, and a hard line cap that ends with an
    /// explicit truncation marker.</item>
    /// </list>
    /// Authority to see this is the caller's: the chat command shows it to the
    /// host only. This type does not decide who may read it.
    /// </summary>
    internal static class CheckpointReplicaAckOperatorView
    {
        internal const int DefaultMaximumLines = 40;
        internal const int MaximumLines = 120;
        internal const int MaximumRevisionsPerCampaign = 16;

        internal static bool TryDescribeFromNativeSaveFolder(string nativeSaveFolder,
            ICheckpointPublicationFiles files, int maximumLines, out string[] lines,
            out CheckpointReplicaAckViewStatus status)
        {
            lines = new string[0];
            status = CheckpointReplicaAckViewStatus.InvalidInput;
            if (string.IsNullOrWhiteSpace(nativeSaveFolder) || files == null) return false;
            if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(nativeSaveFolder,
                    out string catalogRoot))
            {
                status = CheckpointReplicaAckViewStatus.CatalogUnavailable;
                lines = new[] { "replica-acks unavailable reason=CatalogRoot" };
                return false;
            }
            return TryDescribeCatalog(catalogRoot, files, maximumLines, out lines,
                out status);
        }

        internal static bool TryDescribeCatalog(string catalogRoot,
            ICheckpointPublicationFiles files, int maximumLines, out string[] lines,
            out CheckpointReplicaAckViewStatus status)
        {
            lines = new string[0];
            status = CheckpointReplicaAckViewStatus.InvalidInput;
            if (string.IsNullOrWhiteSpace(catalogRoot) || files == null) return false;
            if (maximumLines < 3) maximumLines = 3;
            if (maximumLines > MaximumLines) maximumLines = MaximumLines;
            try
            {
                if (!files.DirectoryExists(catalogRoot))
                {
                    if (files.FileExists(catalogRoot))
                    {
                        status = CheckpointReplicaAckViewStatus.CatalogUnavailable;
                        lines = new[] { "replica-acks unavailable reason=CatalogRoot" };
                        return false;
                    }
                    status = CheckpointReplicaAckViewStatus.NoCatalog;
                    lines = new[] { "replica-acks selections=0 catalog=absent" };
                    return true;
                }
                if (!CheckpointCatalogDependencyInventory.TryLoad(catalogRoot, files,
                        out CheckpointCatalogDependencyInventory inventory,
                        out CheckpointCatalogDependencyFailure inventoryFailure))
                {
                    status = CheckpointReplicaAckViewStatus.CatalogUnavailable;
                    lines = new[] { "replica-acks unavailable reason=" + inventoryFailure };
                    return false;
                }
                if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                        out string rootPath) ||
                    !CheckpointPublicationLease.TryAcquireExisting(rootPath,
                        out CheckpointPublicationLease catalogLease, out _))
                {
                    status = CheckpointReplicaAckViewStatus.CatalogUnavailable;
                    lines = new[] { "replica-acks unavailable reason=CatalogLease" };
                    return false;
                }
                var all = new List<string>();
                using (catalogLease)
                {
                    int rosterCount = 0;
                    var body = new List<string>();
                    for (int i = 0; i < inventory.SelectionCount; i++)
                    {
                        CheckpointCatalogSelectionDependency selection = inventory.GetSelection(i);
                        DescribeSelection(rootPath, selection, files, body, ref rosterCount);
                    }
                    all.Add("replica-acks selections=" +
                        inventory.SelectionCount.ToString(CultureInfo.InvariantCulture) +
                        " rosters=" + rosterCount.ToString(CultureInfo.InvariantCulture));
                    all.AddRange(body);
                }
                lines = Bound(all, maximumLines);
                status = CheckpointReplicaAckViewStatus.Ready;
                return true;
            }
            catch (Exception)
            {
                lines = new[] { "replica-acks unavailable reason=StorageFailure" };
                status = CheckpointReplicaAckViewStatus.CatalogUnavailable;
                return false;
            }
        }

        private static void DescribeSelection(string catalogRoot,
            CheckpointCatalogSelectionDependency selection, ICheckpointPublicationFiles files,
            List<string> output, ref int rosterCount)
        {
            CampaignRevisionReference head = selection.StoreHead;
            string campaign = head.CampaignIdText;
            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot,
                selection.Record.StoreId);
            if (!CheckpointPublicationLease.TryAcquireExisting(storeRoot,
                    out CheckpointPublicationLease storeLease, out _))
            {
                output.Add("replica-ack campaign=" + campaign + " head=" +
                    head.Revision.ToString(CultureInfo.InvariantCulture) +
                    " unavailable reason=StoreLease");
                return;
            }
            using (storeLease)
            {
                string[] names = ListCommitNames(storeRoot, head.CampaignId,
                    out bool listed, out bool overLimit);
                if (!listed)
                {
                    output.Add("replica-ack campaign=" + campaign + " head=" +
                        head.Revision.ToString(CultureInfo.InvariantCulture) +
                        " unreadable=AmbiguousEntry");
                    return;
                }
                var references = new List<CampaignRevisionReference>();
                int unparsed = 0;
                for (int i = 0; i < names.Length; i++)
                {
                    if (TryParseCommitName(campaign, names[i],
                            out CampaignRevisionReference reference))
                        references.Add(reference);
                    else unparsed++;
                }
                references.Sort(CompareNewestFirst);
                bool headFound = false;
                int shown = 0;
                for (int i = 0; i < references.Count; i++)
                {
                    CampaignRevisionReference reference = references[i];
                    bool isHead = reference.Equals(head);
                    headFound |= isHead;
                    if (shown >= MaximumRevisionsPerCampaign && !isHead)
                    {
                        overLimit = true;
                        continue;
                    }
                    shown++;
                    rosterCount++;
                    DescribeRoster(storeRoot, reference, isHead, files, output);
                }
                if (!headFound)
                    output.Add("replica-ack campaign=" + campaign + " revision=" +
                        head.Revision.ToString(CultureInfo.InvariantCulture) +
                        " manifest=" + head.ManifestHashText.Substring(0, 12) +
                        " head=yes roster=absent");
                if (unparsed != 0 || overLimit)
                    output.Add("replica-ack campaign=" + campaign +
                        (unparsed != 0 ? " ambiguous=" +
                            unparsed.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                        (overLimit ? " more=true" : string.Empty));
            }
        }

        private static void DescribeRoster(string storeRoot,
            CampaignRevisionReference reference, bool isHead,
            ICheckpointPublicationFiles files, List<string> output)
        {
            string prefix = "replica-ack campaign=" + reference.CampaignIdText +
                " revision=" + reference.Revision.ToString(CultureInfo.InvariantCulture) +
                " manifest=" + reference.ManifestHashText.Substring(0, 12) +
                (isHead ? " head=yes" : " head=no");
            if (!CheckpointReplicaAckStore.TryRead(storeRoot, reference, files,
                    out CheckpointReplicaAckRoster roster, out CheckpointReplicaAckFailure failure) ||
                roster == null)
            {
                output.Add(prefix + " unreadable=" + failure);
                return;
            }
            output.Add(prefix + " peers=" +
                roster.Count.ToString(CultureInfo.InvariantCulture) +
                " pending=" + roster.PendingCount.ToString(CultureInfo.InvariantCulture) +
                " acknowledged=" +
                roster.AcknowledgedCount.ToString(CultureInfo.InvariantCulture) +
                " failed=" + roster.FailedCount.ToString(CultureInfo.InvariantCulture) +
                " complete=" + (roster.IsComplete ? "yes" : "no"));
            for (int i = 0; i < roster.Count; i++)
            {
                CheckpointReplicaAckEntry entry = roster.GetEntry(i);
                string state = entry.State == CheckpointReplicaAckState.Acknowledged
                    ? "acknowledged"
                    : entry.State == CheckpointReplicaAckState.Failed
                        ? "failed reason=" +
                            ((int)entry.FailureReason).ToString(CultureInfo.InvariantCulture)
                        : "pending";
                output.Add("  replica-ack-peer steam=" +
                    entry.SteamId.ToString(CultureInfo.InvariantCulture) + " state=" + state);
            }
        }

        private static string[] ListCommitNames(string storeRoot, Guid campaignId,
            out bool listed, out bool overLimit)
        {
            listed = false;
            overLimit = false;
            string ackRoot = Path.Combine(storeRoot, CheckpointReplicaAckStore.ManagedDirectoryName);
            if (File.Exists(ackRoot)) return new string[0];
            if (!Directory.Exists(ackRoot))
            {
                listed = true;
                return new string[0];
            }
            string campaignDirectory = Path.Combine(ackRoot, campaignId.ToString("N"));
            if (File.Exists(campaignDirectory)) return new string[0];
            if (!Directory.Exists(campaignDirectory))
            {
                listed = true;
                return new string[0];
            }
            string[] directories = Directory.GetDirectories(campaignDirectory);
            int limit = MaximumRevisionsPerCampaign * 4;
            if (directories.Length > limit)
            {
                overLimit = true;
                Array.Resize(ref directories, limit);
            }
            var names = new string[directories.Length];
            for (int i = 0; i < names.Length; i++) names[i] = Path.GetFileName(directories[i]);
            listed = true;
            return names;
        }

        private static bool TryParseCommitName(string campaignIdText, string name,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (string.IsNullOrEmpty(name) || name.Length != 20 + 1 + 64 || name[20] != '_')
                return false;
            string revisionText = name.Substring(0, 20);
            if (!ulong.TryParse(revisionText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong revision) || revision == 0UL ||
                !string.Equals(revisionText,
                    revision.ToString("D20", CultureInfo.InvariantCulture),
                    StringComparison.Ordinal)) return false;
            return CampaignRevisionReference.TryParse(campaignIdText, revision,
                name.Substring(21), out reference, out _);
        }

        private static int CompareNewestFirst(CampaignRevisionReference left,
            CampaignRevisionReference right)
        {
            int byRevision = right.Revision.CompareTo(left.Revision);
            return byRevision != 0 ? byRevision
                : string.CompareOrdinal(left.ManifestHashText, right.ManifestHashText);
        }

        private static string[] Bound(List<string> all, int maximumLines)
        {
            if (all.Count <= maximumLines) return all.ToArray();
            var bounded = new string[maximumLines];
            for (int i = 0; i < maximumLines - 1; i++) bounded[i] = all[i];
            bounded[maximumLines - 1] = "replica-acks truncated=true";
            return bounded;
        }
    }
}
