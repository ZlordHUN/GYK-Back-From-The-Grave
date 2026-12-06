using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Log only (InventorySync.SnapshotDiagnostics.cs).
        partial void NoteInstalledInventoryRow(InventoryWgoEntry entry, WorldGameObject target);

        private bool ApplySnapshotCore(
            InventorySnapshot snapshot,
            PreparedSnapshotItems prepared,
            SnapshotReceiveLease receiveLease,
            bool requireExactWgoRows = false)
        {
            if (snapshot == null || prepared == null ||
                (requireExactWgoRows &&
                 prepared.Wgo.Count != snapshot.WgoEntries.Count) ||
                !IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                !IsSnapshotCampaignHeadCurrent(receiveLease))
                return false;
            object remoteApplyScope = BeginRemoteApplyScope();
            try
            {
                var appliedEntries = new List<InventoryWgoEntry>(
                    snapshot.WgoEntries.Count);
                for (int i = 0; i < snapshot.WgoEntries.Count; i++)
                {
                    if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease))
                        return false;
                    InventoryWgoEntry entry = snapshot.WgoEntries[i];
                    if (entry == null || entry.IsLocalPlayerInventory)
                    {
                        if (requireExactWgoRows) return false;
                        continue;
                    }
                    if (!prepared.Wgo.TryGetValue(entry,
                            out PreparedWgoInventory preparedEntry))
                    {
                        if (requireExactWgoRows) return false;
                        continue;
                    }
                    if (!IsSnapshotPreparedTargetCurrent(
                            snapshot,
                            receiveLease,
                            entry,
                            preparedEntry,
                            requireOriginalInventoryState: true))
                        return false;
                    if (!ApplyWgoEntry(
                            entry,
                            preparedEntry.Target,
                            preparedEntry.Item,
                            () => IsSnapshotPreparedTargetCurrent(
                                snapshot,
                                receiveLease,
                                entry,
                                preparedEntry,
                                requireOriginalInventoryState: true),
                            () => IsSnapshotPreparedTargetCurrent(
                                snapshot,
                                receiveLease,
                                entry,
                                preparedEntry,
                                requireOriginalInventoryState: false),
                            // The typed-campaign head is checked before the
                            // target's content. The head reader can invoke
                            // callbacks, so the content comparison and passive
                            // target/operation checks must remain after it.
                            beforeMutation: () =>
                                IsSnapshotCampaignHeadCurrent(receiveLease),
                            // The head and fingerprint test seams can run
                            // callbacks. Check the head, fingerprint the target,
                            // check the head again, then leave a final content
                            // and passive target/operation fence at the sink.
                            // Production's cheap fingerprint is a callback-free
                            // read of the admitted Item fields; the test seam
                            // deliberately exercises a callback-capable reader.
                            candidateCurrent: () =>
                                IsSnapshotCampaignHeadCurrent(receiveLease) &&
                                IsSnapshotPreparedTargetContentCurrent(
                                    snapshot,
                                    receiveLease,
                                    entry,
                                    preparedEntry) &&
                                IsSnapshotCampaignHeadCurrent(receiveLease) &&
                                IsSnapshotPreparedTargetContentCurrent(
                                    snapshot,
                                    receiveLease,
                                    entry,
                                    preparedEntry) &&
                                IsSnapshotPreparedItemContentCurrent(preparedEntry)))
                        return false;
                    appliedEntries.Add(entry);
                    if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                        !IsSnapshotCampaignHeadCurrent(receiveLease))
                        return false;
                    NoteInstalledInventoryRow(entry, preparedEntry.Target);
                }
                snapshot.WgoEntries = appliedEntries;

                if (snapshot.HasDrops)
                {
                    if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                        !IsSnapshotCampaignHeadCurrent(receiveLease))
                        return false;
                    bool applyDrops = requireExactWgoRows;
                    if (!requireExactWgoRows)
                    {
                        string currentDropsFingerprint = BuildDropsFingerprint(CaptureDrops(
                            () => IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease)));
                        // CaptureDrops may run serializers and native identity
                        // readers. Recheck the admitted head after those reads,
                        // then finish with callback-free lease/list identity
                        // checks before deciding to mutate any drop.
                        if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                            !IsSnapshotCampaignHeadCurrent(receiveLease) ||
                            !IsSnapshotReceiveOperationPassiveCurrent(snapshot, receiveLease))
                            return false;
                        applyDrops = snapshot.DropsFingerprint != currentDropsFingerprint;
                    }

                    // A targeted baseline is a full replacement. Its exact
                    // readback decides whether installation succeeded, so do
                    // not invoke the ordinary fingerprint capture path here:
                    // that path may allocate registration IDs and deliberately
                    // has weaker position semantics (rounded XY, no Z).
                    if (applyDrops &&
                        !ApplyDrops(snapshot.Drops, prepared.Drops, snapshot, receiveLease))
                        return false;
                    if (!IsSnapshotCampaignHeadCurrent(receiveLease))
                        return false;
                }

                if (!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) ||
                    !IsSnapshotCampaignHeadCurrent(receiveLease))
                    return false;
                RedrawInventoryUi();
                return IsSnapshotReceiveOperationCurrent(snapshot, receiveLease) &&
                    IsSnapshotCampaignHeadCurrent(receiveLease);
            }
            finally
            {
                EndRemoteApplyScope(remoteApplyScope);
            }
        }
    }
}
