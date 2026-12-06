using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The live station's host-side stock and ground-drop path for worker removal.</summary>
    internal sealed partial class ZombieWorkerLiveStations
    {
        internal static readonly ZombieWorkerLiveStations Instance = new ZombieWorkerLiveStations();

        public bool TryReadRemovalTargetIdentity(long targetUniqueId, out object targetIdentity)
        {
            targetIdentity = null;
            if (targetUniqueId <= 0L) return false;
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            if (target == null || target.is_removed || target.unique_id != targetUniqueId ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false), target))
                return false;
            targetIdentity = target;
            return true;
        }

        /// <summary>
        /// A craft removal's shared steps on the host's copy (notes FU, operation 5): the target must link exactly this worker.
        /// The removal first succeeds through the same backpack rule as a take; only then is the worker's ground item dropped
        /// at the target. A refused stock removal issues neither the ground item nor porter cargo. The mine counter does not
        /// move: the native removal does not move it. Nothing here reads or writes the host player.
        /// </summary>
        public bool TryRemoveOnHost(long targetUniqueId, long workerUniqueId)
        {
            return TryRemoveOnHostOutcome(targetUniqueId, workerUniqueId) == ZombieWorkerRemovalOutcome.Removed;
        }

        public ZombieWorkerRemovalOutcome TryRemoveOnHostOutcome(long targetUniqueId, long workerUniqueId)
        {
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (target == null || worker == null || worker.worker == null ||
                !ZombieWorkerLinkTakeMutationPolicy.RemovalMayRun(ReferenceEquals(target.linked_worker, worker)))
                return ZombieWorkerRemovalOutcome.Refused;

            Item workerItem;
            try { workerItem = worker.worker.GetOnGroundItem(); }
            catch (Exception) { return ZombieWorkerRemovalOutcome.Refused; }
            if (workerItem == null)
                return ZombieWorkerRemovalOutcome.Refused;
            ZombieWorkerRemovalOutcome removal = RemoveToStockOnHost(target, worker);
            if (removal != ZombieWorkerRemovalOutcome.Removed)
                return removal;
            try
            {
                target.DropItem(workerItem, Direction.None, default(Vector3), 1f, true);
                return ZombieWorkerRemovalOutcome.Removed;
            }
            catch (Exception)
            {
                return ZombieWorkerRemovalOutcome.Interrupted;
            }
        }

        /// <summary>
        /// The native removal, run once on the host's copy for a member's request (notes FU, GD). The backpack rule is
        /// ZombieWorkerLinkTakeMutationPolicy.EmptiesBackpack: only at a porter station is the backpack emptied before the
        /// removal, so the native backpack drop (which lands at the acting player's feet, the host's own) drops nothing; the
        /// items then drop at the target's own position, through the host's drop path. At any other bench the backpack stays
        /// with the worker.
        /// </summary>
        private static ZombieWorkerRemovalOutcome RemoveToStockOnHost(WorldGameObject target, WorldGameObject worker)
        {
            if (target == null || worker == null || worker.worker == null || target.is_removed || worker.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(target.unique_id, false), target) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker) ||
                !ZombieWorkerLinkTakeMutationPolicy.RemovalMayRun(ReferenceEquals(target.linked_worker, worker)) ||
                !CanRemoveWorkerToStock(worker))
                return ZombieWorkerRemovalOutcome.Refused;

            bool porterTarget = target.obj_def != null && target.obj_def.type == ObjectDefinition.ObjType.PorterStation;
            List<Item> backpackItems = null;
            Item backpack;
            List<Item> originalBackpackInventory;
            List<Item> detachedBackpackInventory = null;
            try
            {
                backpack = worker.worker.GetBackpack();
                originalBackpackInventory = backpack?.inventory;
                if (ZombieWorkerLinkTakeMutationPolicy.EmptiesBackpack(porterTarget) && backpack != null &&
                    originalBackpackInventory != null && originalBackpackInventory.Count > 0)
                {
                    backpackItems = originalBackpackInventory;
                    detachedBackpackInventory = new List<Item>();
                    backpack.inventory = detachedBackpackInventory;
                }
            }
            catch (Exception) { return ZombieWorkerRemovalOutcome.Refused; }

            string refusal = null;
            ZombieWorkerRemovalOutcome outcome = ZombieWorkerRemovalGate.TryRun(
                () => target != null && worker != null && !target.is_removed && !worker.is_removed &&
                    ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(target.unique_id, false), target) &&
                    ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker) &&
                    ZombieWorkerLinkTakeMutationPolicy.RemovalMayRun(ReferenceEquals(target.linked_worker, worker)),
                () => CanRemoveWorkerToStock(worker),
                () =>
                {
                    refusal = ZombieWorkerRemovalShims.RemoveWorkerToStock(worker, "");
                    return refusal;
                },
                () =>
                {
                    if (backpackItems != null && backpack != null &&
                        ReferenceEquals(backpack.inventory, detachedBackpackInventory))
                        backpack.inventory = originalBackpackInventory;
                },
                () =>
                {
                    if (backpackItems != null)
                        target.DropItems(backpackItems, Direction.None);
                });
            if (outcome != ZombieWorkerRemovalOutcome.Removed && !string.IsNullOrEmpty(refusal))
                CoopMod.Logger.LogWarning("[ZombieWorker] Removal on host: " + refusal);
            return outcome;
        }

        private static bool CanRemoveWorkerToStock(WorldGameObject worker)
        {
            GDPoint stockPoint = WorldMap.GetGDPointByGDTag("default_destroy_point", false, true);
            return worker != null && stockPoint != null && stockPoint.transform != null;
        }

        /// <summary>The worker's stock object on this copy, through its registry entry. Null when it does not resolve.</summary>
        private static WorldGameObject StockObject(long workerUniqueId)
        {
            Worker worker = ZombieWorkerLinkTakeHold.RegistryWorker(workerUniqueId);
            WorldGameObject stock = worker == null ? null : worker.worker_wgo;
            return stock;
        }
    }
}
