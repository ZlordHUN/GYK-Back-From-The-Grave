using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Log-only reports for live inventory snapshots: one that passed item
    /// validation but was not installed (and the step it stopped at), and an
    /// autopsy table whose body appeared or went away when a snapshot was
    /// installed. Nothing here changes what is installed.
    /// </summary>
    public partial class InventorySync
    {
        private const float UninstalledSnapshotLogSeconds = 5f;
        private const int MaxLoggedAutopsyTables = 64;
        private const int MaxReportedSnapshotRows = 4;

        private float nextUninstalledSnapshotLogAt;
        private int suppressedUninstalledSnapshotLogs;
        private readonly Dictionary<string, bool> loggedAutopsyBodyPresence =
            new Dictionary<string, bool>(StringComparer.Ordinal);

        partial void NoteLiveSnapshotNotInstalled(InventorySnapshot snapshot, string stage)
        {
            if (snapshot == null) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextUninstalledSnapshotLogAt)
            {
                suppressedUninstalledSnapshotLogs++;
                return;
            }
            nextUninstalledSnapshotLogAt = now + UninstalledSnapshotLogSeconds;

            int rows = snapshot.WgoEntries?.Count ?? 0;
            var text = new StringBuilder();
            for (int i = 0; i < rows && i < MaxReportedSnapshotRows; i++)
            {
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                if (entry == null) continue;
                if (text.Length > 0) text.Append(", ");
                text.Append(ClipRejectedTargetText(entry.ObjId, 40))
                    .Append(" (").Append(ClipRejectedTargetText(entry.Key, 40)).Append(')');
            }
            if (rows > MaxReportedSnapshotRows)
                text.Append(", +").Append(rows - MaxReportedSnapshotRows).Append(" more");

            int suppressed = suppressedUninstalledSnapshotLogs;
            suppressedUninstalledSnapshotLogs = 0;
            CoopMod.Logger.LogWarning(
                "[InventorySync] Did not install inventory snapshot seq=" + snapshot.Sequence +
                " full=" + snapshot.IsFull + " rows=" + rows + " [" + text + "]: stopped at '" +
                (stage ?? "unknown") + "'" +
                (stage == "prepare" && !string.IsNullOrEmpty(snapshotPrepareRefusal)
                    ? " (" + snapshotPrepareRefusal + ")" : string.Empty) +
                (stage == "apply" || stage == "post-apply check"
                    ? (string.IsNullOrEmpty(lastCampaignHeadRefusal)
                        ? " (campaign check passed)"
                        : " (" + lastCampaignHeadRefusal + ")")
                    : string.Empty) +
                (suppressed > 0 ? " (" + suppressed + " more since the last report)" : string.Empty));
        }

        static partial void DescribeLastHeadReadRefusal(ref string reason)
        {
            reason = ActiveCampaignEnrollmentCoordinator.LastHeadReadRefusal;
        }

        partial void NoteInstalledInventoryRow(InventoryWgoEntry entry, WorldGameObject target)
        {
            if (entry == null || target == null || string.IsNullOrEmpty(entry.Key)) return;
            bool hasBody;
            string objId;
            try
            {
                if (!target.is_autopsy_table) return;
                hasBody = target.GetBodyFromInventory(true) != null;
                objId = target.obj_id;
            }
            catch (Exception)
            {
                return;
            }
            if (loggedAutopsyBodyPresence.TryGetValue(entry.Key, out bool prior))
            {
                if (prior == hasBody) return;
            }
            else if (loggedAutopsyBodyPresence.Count >= MaxLoggedAutopsyTables)
            {
                return;
            }
            loggedAutopsyBodyPresence[entry.Key] = hasBody;
            CoopMod.Logger.LogInfo(
                "[InventorySync] Installed the host's inventory for '" + objId + "' (" + entry.Key + "): " +
                (hasBody ? "a body is on the table." : "the table is empty."));
        }
    }
}
