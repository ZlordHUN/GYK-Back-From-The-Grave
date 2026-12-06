using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        /// <summary>
        /// Host side of a building's zone take (decision EE). The check runs on the host's own
        /// containers before any removal. The removal reuses the chest helpers of the V3 path: the
        /// once-only record and the uncertainty quarantine, the remote apply scope, the chest
        /// revision and the open-chest redraw. It needs no operation lease, because it runs
        /// synchronously inside the placement handler. The host's periodic snapshot carries the
        /// new container state to the members.
        /// </summary>
        internal bool TryApplySharedZoneTake(
            ulong senderSteamId,
            long placementId,
            List<ZoneTakeEntry> entries,
            string zoneId,
            out Action undo)
        {
            undo = null;
            if (entries == null || entries.Count == 0) return true;

            string key = "zone-take:" + senderSteamId + ":" + placementId;
            if (processedChestOperations.Contains(key) || uncertainChestOperations.Contains(key))
            {
                CoopMod.Logger.LogWarning($"[InventorySync] Refused a repeated zone take: {key}");
                return false;
            }

            ZoneTakeRefusal verdict = SpawnSyncZoneTakeRules.Evaluate(entries, zoneId, ResolveZoneTakeContainer);
            if (verdict != ZoneTakeRefusal.None)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Refused a zone take from {senderSteamId}: temp_uid={placementId}, reason={verdict}");
                return false;
            }

            // Once per placement: the record is kept before the first removal.
            processedChestOperations.Add(key);
            var removed = new List<ZoneTakeEntry>(entries.Count);
            var touched = new List<long>(entries.Count);
            object scope = BeginRemoteApplyScope();
            try
            {
                foreach (ZoneTakeEntry entry in entries)
                {
                    WorldGameObject chest = WorldMap.GetWorldGameObjectByUniqueId(entry.ContainerUniqueId, false);
                    Item data = chest?.data;
                    if (data == null)
                    {
                        RestoreSharedZoneTake(removed, touched);
                        return false;
                    }
                    int before = data.GetTotalCount(entry.ItemId, true);
                    uncertainChestOperations.Add(key);
                    bool ok = data.RemoveItem(entry.ItemId, entry.Count, null);
                    int after = data.GetTotalCount(entry.ItemId, true);
                    if (!ok || (long)before - after != entry.Count)
                    {
                        // Left quarantined: the removal cannot be verified, so nothing is retried or refunded here.
                        CoopMod.Logger.LogError(
                            "[InventorySync] A zone take returned an unverifiable native result/delta; " +
                            $"operation {key} remains quarantined");
                        RestoreSharedZoneTake(removed, touched);
                        return false;
                    }
                    uncertainChestOperations.Remove(key);
                    removed.Add(entry);
                    if (!touched.Contains(entry.ContainerUniqueId)) touched.Add(entry.ContainerUniqueId);
                }
            }
            finally
            {
                EndRemoteApplyScope(scope);
            }

            foreach (long uniqueId in touched)
            {
                IncrementChestRevision(uniqueId);
                QueueOpenChestRedraw(uniqueId);
            }
            undo = () => RestoreSharedZoneTake(removed, touched);
            CoopMod.Logger.LogInfo(
                $"[InventorySync] Applied zone take from {senderSteamId}: temp_uid={placementId}, entries={removed.Count}");
            return true;
        }

        private void RestoreSharedZoneTake(List<ZoneTakeEntry> removed, List<long> touched)
        {
            if (removed.Count == 0) return;
            object scope = BeginRemoteApplyScope();
            try
            {
                foreach (ZoneTakeEntry entry in removed)
                {
                    WorldGameObject chest = WorldMap.GetWorldGameObjectByUniqueId(entry.ContainerUniqueId, false);
                    chest?.data?.AddItem(entry.ItemId, entry.Count);
                }
            }
            finally
            {
                EndRemoteApplyScope(scope);
            }
            foreach (long uniqueId in touched)
                IncrementChestRevision(uniqueId);
            removed.Clear();
        }

        private static ZoneTakeContainerView ResolveZoneTakeContainer(long uniqueId)
        {
            var view = new ZoneTakeContainerView();
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            if (wgo == null || wgo.data == null) return view;
            Item data = wgo.data;
            view.Found = true;
            view.Admitted = ShouldSyncWgo(wgo);
            view.ObjId = wgo.obj_id ?? string.Empty;
            view.ZoneId = WorldZone.GetZoneOfObject(wgo)?.id ?? string.Empty;
            view.HeldCount = id => data.GetTotalCount(id, true);
            return view;
        }
    }
}
