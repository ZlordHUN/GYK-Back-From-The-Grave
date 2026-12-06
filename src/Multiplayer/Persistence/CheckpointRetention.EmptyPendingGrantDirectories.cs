using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The narrow explicit maintenance action for abandoned empty grant directories.
    /// It is separate from planning and automatic retention: review stays read-only,
    /// while this action uses the current selected store's leases and lifecycle gate.
    /// </summary>
    public static partial class CheckpointRetention
    {
        internal const int MaximumAbandonedPendingGrantDirectoriesPerRun = 64;
        internal const int MaximumAbandonedPendingGrantEntriesPerRun = 16384;

        private const string AbandonedPendingMarkerPrefix = ".checkpoint-durable-";
        private const string AbandonedPendingMarkerSuffix = ".v1";
        private const int MaximumAbandonedPendingMarkerBytes = 273;
        private static readonly byte[] AbandonedPendingMarkerMagic =
            { (byte)'G', (byte)'K', (byte)'D', (byte)'M' };
        private static readonly UTF8Encoding StrictMarkerUtf8 =
            new UTF8Encoding(false, true);

        private sealed class AbandonedPendingGrantDirectory
        {
            internal AbandonedPendingGrantDirectory(Guid campaignId, ulong revision,
                string directoryPath, string markerPath, CampaignRevisionReference head,
                byte[] markerBytes)
            {
                CampaignId = campaignId;
                Revision = revision;
                DirectoryPath = directoryPath;
                MarkerPath = markerPath;
                Head = head;
                MarkerBytes = markerBytes == null ? null : (byte[])markerBytes.Clone();
            }

            internal Guid CampaignId { get; }
            internal ulong Revision { get; }
            internal string DirectoryPath { get; }
            internal string MarkerPath { get; }
            internal CampaignRevisionReference Head { get; }
            internal byte[] MarkerBytes { get; }
            internal bool IsOrphanMarker => DirectoryPath == null;
        }

        /// <summary>
        /// Explicitly removes a bounded batch of canonical, empty pending-grant
        /// directories older than known campaign heads in one active selected store.
        /// This operation is deliberately not called by automatic retention or by the
        /// read-only <c>/retention</c> review. The caller must already hold its
        /// campaign save/load exclusion; the supplied lifecycle gate is checked during
        /// inventory and immediately before every mutation.
        /// </summary>
        internal static bool TryPruneAbandonedEmptyPendingGrantDirectories(
            string catalogRoot, Guid storeId, string storeRoot,
            CheckpointRetentionPolicy policy,
            ActiveCampaignSelectionRecord selectionIdentity,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            Func<bool> stillAdmitted, out int removedDirectories,
            out int removedMarkers, out int deferredDirectories,
            out CheckpointRetentionFailure failure)
        {
            removedDirectories = 0;
            removedMarkers = 0;
            deferredDirectories = 0;
            failure = CheckpointRetentionFailure.InvalidPolicy;
            if (policy == null || files == null || selectionIdentity == null ||
                storeId == Guid.Empty || selectionIdentity.StoreId != storeId ||
                selectionIdentity.AnchorReference == null ||
                selectionIdentity.AnchorReference.CampaignId != selectionIdentity.CampaignId)
                return false;
            if (policy.MaximumApplyMilliseconds > 0L && elapsedMilliseconds == null)
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!StillAdmitted(stillAdmitted))
            {
                failure = CheckpointRetentionFailure.Superseded;
                return false;
            }
            if (!TryCheckApplyTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string catalogPath) ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out string managedRoot, out Guid parsedStoreId) ||
                parsedStoreId != storeId ||
                !SamePath(Path.GetFullPath(managedRoot), catalogPath) ||
                !SamePath(Path.GetFullPath(storeRoot),
                    CheckpointReplicaInstallStore.StoreRootPath(catalogPath, storeId)))
            {
                failure = CheckpointRetentionFailure.InvalidRoot;
                return false;
            }

            if (!CheckpointPublicationLease.TryAcquireExisting(catalogPath,
                    out CheckpointPublicationLease catalogLease,
                    out CheckpointPublicationFailure catalogFailure))
            {
                failure = MapRootFailure(catalogFailure);
                return false;
            }
            using (catalogLease)
            {
                if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!TryReadExactSelection(catalogPath, selectionIdentity, files))
                {
                    failure = CheckpointRetentionFailure.PlanStale;
                    return false;
                }
                if (!CheckpointPublicationLease.TryAcquireExisting(storeRoot,
                        out CheckpointPublicationLease storeLease,
                        out CheckpointPublicationFailure storeFailure))
                {
                    failure = MapRootFailure(storeFailure);
                    return false;
                }
                using (storeLease)
                {
                    try
                    {
                        if (!CheckpointPublicationStore.TryValidateManagedDirectories(storeRoot))
                        {
                            failure = CheckpointRetentionFailure.InvalidRoot;
                            return false;
                        }
                        if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                        {
                            failure = CheckpointRetentionFailure.BudgetExceeded;
                            return false;
                        }
                        if (!TryReadExactSelection(catalogPath, selectionIdentity, files))
                        {
                            failure = CheckpointRetentionFailure.PlanStale;
                            return false;
                        }
                        if (!TryReadHeadsUnderLease(storeRoot, files, null,
                                out Dictionary<Guid, CampaignRevisionReference> heads,
                                out failure)) return false;
                        if (!heads.TryGetValue(selectionIdentity.CampaignId,
                                out CampaignRevisionReference selectedHead) ||
                            selectionIdentity.AnchorReference.Revision > selectedHead.Revision ||
                            selectionIdentity.AnchorReference.Revision == selectedHead.Revision &&
                            !selectionIdentity.AnchorReference.Equals(selectedHead))
                        {
                            failure = CheckpointRetentionFailure.PlanStale;
                            return false;
                        }

                        string grantRoot = Path.Combine(storeRoot,
                            CampaignGrantAppendStore.ManagedDirectoryName);
                        if (files.FileExists(grantRoot))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        if (!files.DirectoryExists(grantRoot))
                        {
                            failure = CheckpointRetentionFailure.None;
                            return true;
                        }
                        if (!IsSafeManagedDirectory(grantRoot))
                        {
                            failure = CheckpointRetentionFailure.AmbiguousEvidence;
                            return false;
                        }
                        if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                elapsedMilliseconds, stillAdmitted, out failure))
                            return false;

                        int inspectedEntries = 0;
                        if (!TryListAbandonedPendingEntries(grantRoot,
                                CheckpointRetentionPlan.MaximumInspectableHeads * 2,
                                policy, elapsedMilliseconds, stillAdmitted,
                                ref inspectedEntries,
                                out string[] campaignDirectories, out string[] rootFiles,
                                out failure)) return false;
                        var campaignDirectoryByName = new Dictionary<string, string>(
                            Path.DirectorySeparatorChar == '\\'
                                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        for (int i = 0; i < campaignDirectories.Length; i++)
                        {
                            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                    elapsedMilliseconds, stillAdmitted, out failure))
                                return false;
                            string name = Path.GetFileName(campaignDirectories[i]);
                            if (!TryParseCampaignDirectoryName(name, out _) ||
                                !IsSafeManagedDirectory(campaignDirectories[i]) ||
                                campaignDirectoryByName.ContainsKey(name))
                            {
                                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                return false;
                            }
                            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                    elapsedMilliseconds, stillAdmitted, out failure))
                                return false;
                            campaignDirectoryByName.Add(name, campaignDirectories[i]);
                        }
                        for (int i = 0; i < rootFiles.Length; i++)
                        {
                            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                    elapsedMilliseconds, stillAdmitted, out failure))
                                return false;
                            if (!IsValidatedDirectoryMarkerForIndexedChild(grantRoot,
                                    campaignDirectoryByName, rootFiles[i]))
                            {
                                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                return false;
                            }
                            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                    elapsedMilliseconds, stillAdmitted, out failure))
                                return false;
                        }
                        Array.Sort(campaignDirectories, StringComparer.Ordinal);

                        var candidates = new List<AbandonedPendingGrantDirectory>();
                        for (int c = 0; c < campaignDirectories.Length; c++)
                        {
                            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                    elapsedMilliseconds, stillAdmitted, out failure))
                                return false;
                            string campaignDirectory = campaignDirectories[c];
                            Guid campaignId = Guid.ParseExact(
                                Path.GetFileName(campaignDirectory), "N");
                            if (!heads.TryGetValue(campaignId,
                                    out CampaignRevisionReference campaignHead))
                                continue; // No current head is not proof of age.

                            int remainingEntries = MaximumAbandonedPendingGrantEntriesPerRun -
                                inspectedEntries;
                            if (remainingEntries <= 0)
                            {
                                failure = CheckpointRetentionFailure.EntryLimitReached;
                                return false;
                            }
                            if (!TryListAbandonedPendingEntries(campaignDirectory,
                                    remainingEntries, policy, elapsedMilliseconds,
                                    stillAdmitted,
                                    ref inspectedEntries, out string[] pendingDirectories,
                                    out string[] campaignFiles, out failure)) return false;
                            var pendingDirectoryByName = new Dictionary<string, string>(
                                Path.DirectorySeparatorChar == '\\'
                                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                            for (int h = 0; h < pendingDirectories.Length; h++)
                            {
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                                string leaf = Path.GetFileName(pendingDirectories[h]);
                                if (!TryParsePendingHeadDirectoryName(leaf,
                                        out ulong revision, out _) ||
                                    !IsSafeManagedDirectory(pendingDirectories[h]) ||
                                    pendingDirectoryByName.ContainsKey(leaf))
                                {
                                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                    return false;
                                }
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                                pendingDirectoryByName.Add(leaf, pendingDirectories[h]);
                            }

                            var orphanMarkers = new List<AbandonedPendingGrantDirectory>();
                            for (int f = 0; f < campaignFiles.Length; f++)
                            {
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                                string marker = campaignFiles[f];
                                bool validatedChildMarker =
                                    IsValidatedDirectoryMarkerForIndexedChild(
                                        campaignDirectory, pendingDirectoryByName,
                                        marker);
                                if (!validatedChildMarker)
                                {
                                    if (!TryClassifyAbandonedPendingOrphanMarker(
                                            campaignDirectory, campaignId, campaignHead,
                                            pendingDirectoryByName, marker,
                                            out AbandonedPendingGrantDirectory orphan))
                                    {
                                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                        return false;
                                    }
                                    orphanMarkers.Add(orphan);
                                }
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                            }

                            for (int h = 0; h < pendingDirectories.Length; h++)
                            {
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                                if (!TryParsePendingHeadDirectoryName(
                                        Path.GetFileName(pendingDirectories[h]),
                                        out ulong revision, out _) ||
                                    revision >= campaignHead.Revision) continue;
                                if (!TryIsDirectoryEmpty(pendingDirectories[h],
                                        policy, elapsedMilliseconds, stillAdmitted,
                                        ref inspectedEntries,
                                        out bool empty, out failure)) return false;
                                if (!empty) continue;
                                string marker = Path.Combine(campaignDirectory,
                                    AbandonedPendingMarkerPrefix +
                                    Path.GetFileName(pendingDirectories[h]) +
                                    AbandonedPendingMarkerSuffix);
                                bool hasMarker = File.Exists(marker);
                                if (hasMarker &&
                                    !IsValidatedDirectoryMarkerForIndexedChild(
                                        campaignDirectory, pendingDirectoryByName, marker))
                                {
                                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                    return false;
                                }
                                byte[] markerBytes = null;
                                if (hasMarker &&
                                    !TryReadAbandonedPendingMarker(marker,
                                        Path.GetFileName(pendingDirectories[h]),
                                        out markerBytes))
                                {
                                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                                    return false;
                                }
                                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                                        elapsedMilliseconds, stillAdmitted, out failure))
                                    return false;
                                candidates.Add(new AbandonedPendingGrantDirectory(
                                    campaignId, revision, pendingDirectories[h],
                                    hasMarker ? marker : null, campaignHead, markerBytes));
                            }
                            candidates.AddRange(orphanMarkers);
                        }

                        candidates.Sort(CompareAbandonedPendingCandidates);
                        int workCount = Math.Min(candidates.Count,
                            MaximumAbandonedPendingGrantDirectoriesPerRun);
                        deferredDirectories = candidates.Count - workCount;
                        for (int i = 0; i < workCount; i++)
                        {
                            AbandonedPendingGrantDirectory candidate = candidates[i];
                            if (!StillAdmitted(stillAdmitted))
                            {
                                failure = CheckpointRetentionFailure.Superseded;
                                return false;
                            }
                            if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                            {
                                failure = CheckpointRetentionFailure.BudgetExceeded;
                                return false;
                            }
                            if (!TryConfirmCurrentAbandonedPendingAuthority(
                                    catalogPath, selectionIdentity, storeRoot, candidate,
                                    files, out failure))
                            {
                                return false;
                            }
                            if (candidate.IsOrphanMarker)
                            {
                                if (!TryRemoveAbandonedPendingOrphanMarker(catalogPath,
                                        selectionIdentity, storeRoot, candidate, files,
                                        policy, elapsedMilliseconds, stillAdmitted,
                                        out bool markerRemoved, out failure)) return false;
                                if (markerRemoved) removedMarkers++;
                                continue;
                            }

                            if (!TryRecheckAbandonedPendingDirectory(storeRoot, candidate,
                                    campaignDirectories, policy, elapsedMilliseconds,
                                    stillAdmitted,
                                    ref inspectedEntries, out bool directoryPresent,
                                    out bool stillEmpty, out failure)) return false;
                            if (!directoryPresent) continue;
                            if (!stillEmpty) continue; // New evidence is retained.

                            if (!StillAdmitted(stillAdmitted))
                            {
                                failure = CheckpointRetentionFailure.Superseded;
                                return false;
                            }
                            if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                            {
                                failure = CheckpointRetentionFailure.BudgetExceeded;
                                return false;
                            }
                            if (!TryConfirmCurrentAbandonedPendingAuthority(
                                    catalogPath, selectionIdentity, storeRoot, candidate,
                                    files, out failure)) return false;
                            Directory.Delete(candidate.DirectoryPath, false);
                            removedDirectories++;
                            if (candidate.MarkerPath != null)
                            {
                                if (!StillAdmitted(stillAdmitted))
                                {
                                    failure = CheckpointRetentionFailure.Superseded;
                                    return false;
                                }
                                if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                                {
                                    failure = CheckpointRetentionFailure.BudgetExceeded;
                                    return false;
                                }
                                if (!TryDeleteExactAbandonedPendingMarker(catalogPath,
                                        selectionIdentity, storeRoot, candidate, files,
                                        out failure))
                                {
                                    return false;
                                }
                                removedMarkers++;
                            }
                        }
                        failure = CheckpointRetentionFailure.None;
                        return true;
                    }
                    catch (Exception)
                    {
                        failure = CheckpointRetentionFailure.StorageFailure;
                        return false;
                    }
                }
            }
        }

        private static bool TryReadExactSelection(string catalogRoot,
            ActiveCampaignSelectionRecord expected, ICheckpointPublicationFiles files)
            => ActiveCampaignSelectionStore.TryReadSelectionReadOnlyUnderLease(
                catalogRoot, expected.CampaignId, files,
                out ActiveCampaignSelectionRecord current) &&
                expected.ExactlyEquals(current);

        private static bool TryParseCampaignDirectoryName(string name, out Guid campaignId)
        {
            campaignId = Guid.Empty;
            return Guid.TryParseExact(name, "N", out campaignId) &&
                campaignId != Guid.Empty && string.Equals(name,
                    campaignId.ToString("N"), StringComparison.Ordinal);
        }

        private static bool IsValidatedDirectoryMarkerForIndexedChild(string parentPath,
            Dictionary<string, string> childDirectoriesByName, string entryPath)
        {
            if (childDirectoriesByName == null || string.IsNullOrEmpty(parentPath) ||
                string.IsNullOrEmpty(entryPath)) return false;
            StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string entryName = Path.GetFileName(entryPath);
            if (entryName.Length <= AbandonedPendingMarkerPrefix.Length +
                    AbandonedPendingMarkerSuffix.Length ||
                !entryName.StartsWith(AbandonedPendingMarkerPrefix, comparison) ||
                !entryName.EndsWith(AbandonedPendingMarkerSuffix, comparison))
                return false;

            string childName = entryName.Substring(AbandonedPendingMarkerPrefix.Length,
                entryName.Length - AbandonedPendingMarkerPrefix.Length -
                AbandonedPendingMarkerSuffix.Length);
            if (!childDirectoriesByName.TryGetValue(childName, out string childPath) ||
                !string.Equals(entryName, AbandonedPendingMarkerPrefix +
                    Path.GetFileName(childPath) + AbandonedPendingMarkerSuffix,
                    comparison)) return false;
            try
            {
                string expectedParent = Path.GetFullPath(Path.GetDirectoryName(childPath));
                if (!string.Equals(Path.GetFullPath(parentPath), expectedParent,
                        comparison)) return false;
            }
            catch (Exception) { return false; }
            return CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                childPath, entryPath);
        }

        private static bool TryListAbandonedPendingEntries(string directory,
            int localLimit, CheckpointRetentionPolicy policy,
            Func<long> elapsedMilliseconds, Func<bool> stillAdmitted,
            ref int inspected,
            out string[] childDirectories, out string[] files,
            out CheckpointRetentionFailure failure)
        {
            childDirectories = new string[0];
            files = new string[0];
            failure = CheckpointRetentionFailure.StorageFailure;
            if (localLimit <= 0)
            {
                failure = CheckpointRetentionFailure.EntryLimitReached;
                return false;
            }
            if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                    elapsedMilliseconds, stillAdmitted, out failure)) return false;
            var directories = new List<string>();
            var plainFiles = new List<string>();
            int localCount = 0;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                            elapsedMilliseconds, stillAdmitted, out failure)) return false;
                    inspected++;
                    localCount++;
                    if (inspected > MaximumAbandonedPendingGrantEntriesPerRun ||
                        localCount > localLimit)
                    {
                        failure = CheckpointRetentionFailure.EntryLimitReached;
                        return false;
                    }
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    {
                        failure = CheckpointRetentionFailure.AmbiguousEvidence;
                        return false;
                    }
                    if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                            elapsedMilliseconds, stillAdmitted, out failure)) return false;
                    if ((attributes & FileAttributes.Directory) != 0)
                        directories.Add(entry);
                    else
                        plainFiles.Add(entry);
                }
                if (directories.Count + plainFiles.Count > localLimit)
                {
                    failure = CheckpointRetentionFailure.EntryLimitReached;
                    return false;
                }
                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                        elapsedMilliseconds, stillAdmitted, out failure)) return false;
                childDirectories = directories.ToArray();
                files = plainFiles.ToArray();
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryIsDirectoryEmpty(string path,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            Func<bool> stillAdmitted, ref int inspected, out bool empty,
            out CheckpointRetentionFailure failure)
        {
            empty = false;
            failure = CheckpointRetentionFailure.StorageFailure;
            try
            {
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(path)
                           .GetEnumerator())
                {
                    if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                            elapsedMilliseconds, stillAdmitted, out failure)) return false;
                    if (entries.MoveNext())
                    {
                        inspected++;
                        if (inspected > MaximumAbandonedPendingGrantEntriesPerRun)
                        {
                            failure = CheckpointRetentionFailure.EntryLimitReached;
                            return false;
                        }
                    }
                    else empty = true;
                }
                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                        elapsedMilliseconds, stillAdmitted, out failure)) return false;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryCheckAbandonedPendingInventoryBoundary(
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            Func<bool> stillAdmitted, out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.Superseded;
            if (!StillAdmitted(stillAdmitted)) return false;
            if (!TryCheckApplyTime(policy, elapsedMilliseconds))
            {
                failure = CheckpointRetentionFailure.BudgetExceeded;
                return false;
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool TryRecheckAbandonedPendingDirectory(
            string storeRoot, AbandonedPendingGrantDirectory candidate,
            string[] campaignDirectories,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            Func<bool> stillAdmitted,
            ref int inspected, out bool present, out bool empty,
            out CheckpointRetentionFailure failure)
        {
            present = false;
            empty = false;
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                        elapsedMilliseconds, stillAdmitted, out failure)) return false;
                string campaignDirectory = Path.GetDirectoryName(candidate.DirectoryPath);
                string campaignName = Path.GetFileName(campaignDirectory);
                string canonicalPath = Path.Combine(campaignDirectory,
                    Path.GetFileName(candidate.DirectoryPath));
                if (!TryParseCampaignDirectoryName(campaignName,
                        out Guid campaignId) || campaignId != candidate.CampaignId ||
                    !IsSafePendingCampaignPath(storeRoot, campaignDirectory, campaignId))
                    return false;
                if (!SamePath(candidate.DirectoryPath, canonicalPath) ||
                    !PathArrayContains(campaignDirectories, campaignDirectory) ||
                    !TryParsePendingHeadDirectoryName(Path.GetFileName(canonicalPath),
                        out ulong revision, out _) || revision != candidate.Revision)
                    return false;
                if (!Directory.Exists(canonicalPath))
                {
                    failure = CheckpointRetentionFailure.None;
                    return true;
                }
                if (!IsSafeManagedDirectory(canonicalPath)) return false;
                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                        elapsedMilliseconds, stillAdmitted, out failure)) return false;
                string markerPath = Path.Combine(campaignDirectory,
                    AbandonedPendingMarkerPrefix + Path.GetFileName(canonicalPath) +
                    AbandonedPendingMarkerSuffix);
                bool markerExists = File.Exists(markerPath);
                if (candidate.MarkerPath == null)
                {
                    if (markerExists) return false;
                }
                else
                {
                    if (!markerExists || !SamePath(candidate.MarkerPath, markerPath) ||
                        !CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            canonicalPath, markerPath) ||
                        !TryReadAbandonedPendingMarker(markerPath,
                            Path.GetFileName(canonicalPath), out byte[] markerBytes) ||
                        !SameBytes(candidate.MarkerBytes, markerBytes)) return false;
                }
                if (!TryCheckAbandonedPendingInventoryBoundary(policy,
                        elapsedMilliseconds, stillAdmitted, out failure)) return false;
                present = true;
                return TryIsDirectoryEmpty(canonicalPath, policy, elapsedMilliseconds,
                    stillAdmitted, ref inspected, out empty, out failure);
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryClassifyAbandonedPendingOrphanMarker(
            string campaignDirectory, Guid campaignId,
            CampaignRevisionReference campaignHead,
            Dictionary<string, string> pendingDirectoryByName,
            string markerPath, out AbandonedPendingGrantDirectory candidate)
        {
            candidate = null;
            string name = Path.GetFileName(markerPath);
            if (name.Length <= AbandonedPendingMarkerPrefix.Length +
                    AbandonedPendingMarkerSuffix.Length ||
                !name.StartsWith(AbandonedPendingMarkerPrefix, StringComparison.Ordinal) ||
                !name.EndsWith(AbandonedPendingMarkerSuffix, StringComparison.Ordinal))
                return false;
            string leaf = name.Substring(AbandonedPendingMarkerPrefix.Length,
                name.Length - AbandonedPendingMarkerPrefix.Length -
                AbandonedPendingMarkerSuffix.Length);
            if (!TryParsePendingHeadDirectoryName(leaf, out ulong revision, out _) ||
                revision >= campaignHead.Revision) return false;
            if (pendingDirectoryByName != null &&
                pendingDirectoryByName.ContainsKey(leaf)) return false;
            string expectedMarker = Path.Combine(campaignDirectory,
                AbandonedPendingMarkerPrefix + leaf + AbandonedPendingMarkerSuffix);
            string missingDirectory = Path.Combine(campaignDirectory, leaf);
            if (!SamePath(markerPath, expectedMarker) || Directory.Exists(missingDirectory) ||
                File.Exists(missingDirectory) ||
                !TryReadAbandonedPendingMarker(markerPath, leaf, out byte[] markerBytes))
                return false;
            candidate = new AbandonedPendingGrantDirectory(campaignId, revision,
                null, markerPath, campaignHead, markerBytes);
            return true;
        }

        private static bool TryConfirmCurrentAbandonedPendingAuthority(
            string catalogRoot, ActiveCampaignSelectionRecord selectionIdentity,
            string storeRoot, AbandonedPendingGrantDirectory candidate,
            ICheckpointPublicationFiles files, out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.PlanStale;
            if (!TryReadExactSelection(catalogRoot, selectionIdentity, files)) return false;
            if (!TryReadHeadsUnderLease(storeRoot, files, null,
                    out Dictionary<Guid, CampaignRevisionReference> currentHeads,
                    out failure)) return false;
            if (!currentHeads.TryGetValue(candidate.CampaignId,
                    out CampaignRevisionReference currentHead) ||
                !candidate.Head.Equals(currentHead) ||
                candidate.Revision >= currentHead.Revision)
            {
                failure = CheckpointRetentionFailure.PlanStale;
                return false;
            }
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool TryRemoveAbandonedPendingOrphanMarker(
            string catalogRoot, ActiveCampaignSelectionRecord selectionIdentity,
            string storeRoot, AbandonedPendingGrantDirectory candidate,
            ICheckpointPublicationFiles files,
            CheckpointRetentionPolicy policy, Func<long> elapsedMilliseconds,
            Func<bool> stillAdmitted, out bool removed,
            out CheckpointRetentionFailure failure)
        {
            removed = false;
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            try
            {
                string campaignDirectory = Path.GetDirectoryName(candidate.MarkerPath);
                string markerName = Path.GetFileName(candidate.MarkerPath);
                if (!IsSafePendingCampaignPath(storeRoot, campaignDirectory,
                        candidate.CampaignId)) return false;
                string leaf = markerName.Substring(AbandonedPendingMarkerPrefix.Length,
                    markerName.Length - AbandonedPendingMarkerPrefix.Length -
                    AbandonedPendingMarkerSuffix.Length);
                if (!TryParsePendingHeadDirectoryName(leaf, out ulong revision, out _) ||
                    revision != candidate.Revision ||
                    !SamePath(candidate.MarkerPath, Path.Combine(campaignDirectory,
                        AbandonedPendingMarkerPrefix + leaf + AbandonedPendingMarkerSuffix)) ||
                    Directory.Exists(Path.Combine(campaignDirectory, leaf)) ||
                    File.Exists(Path.Combine(campaignDirectory, leaf)) ||
                    !TryReadAbandonedPendingMarker(candidate.MarkerPath, leaf,
                        out byte[] markerBytes) ||
                    !SameBytes(candidate.MarkerBytes, markerBytes)) return false;
                if (!StillAdmitted(stillAdmitted))
                {
                    failure = CheckpointRetentionFailure.Superseded;
                    return false;
                }
                if (!TryCheckApplyTime(policy, elapsedMilliseconds))
                {
                    failure = CheckpointRetentionFailure.BudgetExceeded;
                    return false;
                }
                if (!TryConfirmCurrentAbandonedPendingAuthority(catalogRoot,
                        selectionIdentity, storeRoot, candidate, files, out failure))
                    return false;
                // The lifecycle and current-head callbacks above may yield to
                // another owner. Re-read the exact marker last so a replaced or
                // changed file is never removed under an old inventory snapshot.
                if (Directory.Exists(Path.Combine(campaignDirectory, leaf)) ||
                    File.Exists(Path.Combine(campaignDirectory, leaf)) ||
                    !TryReadAbandonedPendingMarker(candidate.MarkerPath, leaf,
                        out byte[] finalMarkerBytes) ||
                    !SameBytes(candidate.MarkerBytes, finalMarkerBytes))
                {
                    failure = CheckpointRetentionFailure.AmbiguousEvidence;
                    return false;
                }
                files.Delete(candidate.MarkerPath);
                removed = true;
                failure = CheckpointRetentionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointRetentionFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryDeleteExactAbandonedPendingMarker(string catalogRoot,
            ActiveCampaignSelectionRecord selectionIdentity, string storeRoot,
            AbandonedPendingGrantDirectory candidate, ICheckpointPublicationFiles files,
            out CheckpointRetentionFailure failure)
        {
            failure = CheckpointRetentionFailure.AmbiguousEvidence;
            string markerPath = candidate.MarkerPath;
            string deletedDirectory = candidate.DirectoryPath;
            string parent = Path.GetDirectoryName(deletedDirectory);
            string campaignName = Path.GetFileName(parent);
            if (!TryParseCampaignDirectoryName(campaignName, out Guid campaignId) ||
                campaignId != candidate.CampaignId ||
                !IsSafePendingCampaignPath(storeRoot, parent, campaignId)) return false;
            string expectedMarker = Path.Combine(parent,
                AbandonedPendingMarkerPrefix + Path.GetFileName(deletedDirectory) +
                AbandonedPendingMarkerSuffix);
            if (!SamePath(markerPath, expectedMarker) ||
                Directory.Exists(deletedDirectory) || File.Exists(deletedDirectory) ||
                !TryReadAbandonedPendingMarker(markerPath,
                    Path.GetFileName(deletedDirectory), out byte[] markerBytes) ||
                !SameBytes(candidate.MarkerBytes, markerBytes)) return false;
            if (!TryConfirmCurrentAbandonedPendingAuthority(catalogRoot,
                    selectionIdentity, storeRoot, candidate, files, out failure)) return false;
            // Recheck after every read/callback above. The local lock excludes
            // cooperating writers; a hostile same-user filesystem actor can
            // still race the final path check and unlink.
            if (!IsSafePendingCampaignPath(storeRoot, parent, campaignId) ||
                !SamePath(markerPath, expectedMarker) ||
                Directory.Exists(deletedDirectory) || File.Exists(deletedDirectory) ||
                !TryReadAbandonedPendingMarker(markerPath,
                    Path.GetFileName(deletedDirectory), out byte[] finalMarkerBytes) ||
                !SameBytes(candidate.MarkerBytes, finalMarkerBytes))
            {
                failure = CheckpointRetentionFailure.AmbiguousEvidence;
                return false;
            }
            files.Delete(markerPath);
            failure = CheckpointRetentionFailure.None;
            return true;
        }

        private static bool IsSafePendingCampaignPath(string storeRoot,
            string campaignDirectory, Guid campaignId)
        {
            if (string.IsNullOrEmpty(storeRoot) || string.IsNullOrEmpty(campaignDirectory) ||
                campaignId == Guid.Empty) return false;
            string grantRoot = Path.Combine(storeRoot,
                CampaignGrantAppendStore.ManagedDirectoryName);
            string expectedCampaign = Path.Combine(grantRoot, campaignId.ToString("N"));
            return SamePath(campaignDirectory, expectedCampaign) &&
                IsSafeManagedDirectory(storeRoot) && IsSafeManagedDirectory(grantRoot) &&
                IsSafeManagedDirectory(campaignDirectory);
        }

        private static bool TryReadAbandonedPendingMarker(string markerPath,
            string expectedChildName, out byte[] markerBytes)
        {
            markerBytes = null;
            try
            {
                if (string.IsNullOrEmpty(expectedChildName) ||
                    !IsPlainAbandonedPendingMarker(markerPath)) return false;
                FileAttributes attributes = File.GetAttributes(markerPath);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                byte[] bytes;
                using (var stream = new FileStream(markerPath, FileMode.Open,
                    FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length < 19L ||
                        stream.Length > MaximumAbandonedPendingMarkerBytes) return false;
                    bytes = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0 || read > bytes.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                }
                if (bytes.Length < 19 || bytes[0] != AbandonedPendingMarkerMagic[0] ||
                    bytes[1] != AbandonedPendingMarkerMagic[1] ||
                    bytes[2] != AbandonedPendingMarkerMagic[2] ||
                    bytes[3] != AbandonedPendingMarkerMagic[3] ||
                    bytes[4] != CheckpointPublicationDurability.DirectoryMarkerVersion)
                    return false;
                int childNameLength = bytes[5];
                if (childNameLength == 0 || bytes.Length != 18 + childNameLength)
                    return false;
                string encodedChildName = StrictMarkerUtf8.GetString(bytes, 6,
                    childNameLength);
                if (!string.Equals(encodedChildName, expectedChildName,
                        StringComparison.Ordinal)) return false;
                markerBytes = bytes;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsPlainAbandonedPendingMarker(string markerPath)
        {
            try
            {
                if (!File.Exists(markerPath) || Directory.Exists(markerPath)) return false;
                FileAttributes attributes = File.GetAttributes(markerPath);
                return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }

        private static bool PathArrayContains(string[] paths, string expected)
        {
            for (int i = 0; i < paths.Length; i++)
                if (SamePath(paths[i], expected)) return true;
            return false;
        }

        private static int CompareAbandonedPendingCandidates(
            AbandonedPendingGrantDirectory left, AbandonedPendingGrantDirectory right)
        {
            int campaign = left.CampaignId.CompareTo(right.CampaignId);
            if (campaign != 0) return campaign;
            int revision = left.Revision.CompareTo(right.Revision);
            if (revision != 0) return revision;
            return string.Compare(Path.GetFileName(left.DirectoryPath ?? left.MarkerPath),
                Path.GetFileName(right.DirectoryPath ?? right.MarkerPath),
                StringComparison.Ordinal);
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                string leftFull = Path.GetFullPath(left).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rightFull = Path.GetFullPath(right).TrimEnd(
                    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(leftFull, rightFull,
                    Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }
}
