using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Protocol 66 craft container delta: the game-side bindings of CraftContainerDeltaHooks. The store applies the host's
    // checked change on the host's own containers (the same chest helpers as the zone take), and restores a crafter's
    // refused change on its copies. Nothing else in the craft lane touches these containers.
    public partial class InventorySync
    {
        /// <summary>Binds the craft container delta hooks. Called when the world sync starts; the unbind is at its end.</summary>
        internal static void BindCraftContainerDeltaHooks()
        {
            CraftContainerDeltaHooks.Store = new CraftContainerStore();
            CraftContainerDeltaHooks.SharedContainersOf = SharedCraftContainersOf;
            CraftContainerDeltaHooks.Capture = CaptureCraftContainer;
            CraftContainerDeltaHooks.ZoneOf = ZoneOfCraftObject;
        }

        internal static void UnbindCraftContainerDeltaHooks() => CraftContainerDeltaHooks.Clear();

        private static string ZoneOfCraftObject(long uniqueId)
        {
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            return wgo == null ? null : WorldZone.GetZoneOfObject(wgo)?.id;
        }

        /// <summary>The admitted, non-player containers in a station's zone, the station included when it is one.</summary>
        private static IList<long> SharedCraftContainersOf(long stationUniqueId)
        {
            var uids = new List<long>();
            string zone = ZoneOfCraftObject(stationUniqueId);
            if (string.IsNullOrEmpty(zone)) return uids;
            List<WorldGameObject> objects = WGORegistry.Instance?.SnapshotAll() ?? MainGame.me?.GetListOfWorldObjects();
            if (objects == null) return uids;
            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject wgo = objects[i];
                if (wgo == null || wgo.is_removed || wgo.data == null || wgo.is_player) continue;
                if (!ShouldSyncWgo(wgo) || !string.Equals(ZoneOfCraftObject(wgo.unique_id), zone, StringComparison.Ordinal))
                    continue;
                uids.Add(wgo.unique_id);
            }
            return uids;
        }

        private static CraftContainerSnapshot CaptureCraftContainer(long uniqueId)
        {
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            Item data = wgo?.data;
            if (data == null) return null;
            var snapshot = new CraftContainerSnapshot { ObjId = wgo.obj_id ?? string.Empty };
            var ids = new HashSet<string>(StringComparer.Ordinal);
            CollectCraftItemIds(data, ids);
            foreach (string id in ids) snapshot.Counts[id] = data.GetTotalCount(id, true);
            return snapshot;
        }

        private static void CollectCraftItemIds(Item parent, HashSet<string> ids)
        {
            if (parent == null) return;
            CollectCraftItemIdsFrom(parent.inventory, ids);
            CollectCraftItemIdsFrom(parent.secondary_inventory, ids);
        }

        private static void CollectCraftItemIdsFrom(List<Item> items, HashSet<string> ids)
        {
            if (items == null) return;
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null) continue;
                if (!string.IsNullOrEmpty(item.id)) ids.Add(item.id);
                CollectCraftItemIds(item, ids);
            }
        }

        /// <summary>The host's copy of the containers. Each change is counted and bumps the container's chest revision.</summary>
        private sealed class CraftContainerStore : ICraftContainerStore
        {
            public CraftContainerView Resolve(long uniqueId)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
                if (wgo == null || wgo.data == null) return null;
                Item data = wgo.data;
                return new CraftContainerView
                {
                    Found = true,
                    Admitted = ShouldSyncWgo(wgo),
                    ObjId = wgo.obj_id ?? string.Empty,
                    ZoneId = WorldZone.GetZoneOfObject(wgo)?.id ?? string.Empty,
                    HeldCount = id => data.GetTotalCount(id, true),
                };
            }

            public bool Remove(long uniqueId, string itemId, int count)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
                Item data = wgo?.data;
                if (data == null || count <= 0 || !ShouldSyncWgo(wgo) || data.GetTotalCount(itemId, true) < count) return false;
                int before = data.GetTotalCount(itemId, true);
                bool ok = data.RemoveItem(itemId, count, null);
                int after = data.GetTotalCount(itemId, true);
                if (!ok || before - after != count) return false;
                InventorySync.Instance?.TouchCraftContainer(uniqueId);
                return true;
            }

            public bool Add(long uniqueId, string itemId, int count)
            {
                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
                Item data = wgo?.data;
                if (data == null || count <= 0 || !ShouldSyncWgo(wgo)) return false;
                if (!data.AddItem(itemId, count)) return false;
                InventorySync.Instance?.TouchCraftContainer(uniqueId);
                return true;
            }
        }

        /// <summary>The revision bump and open-chest redraw of one container, as the V3 apply does for its own writes.</summary>
        private void TouchCraftContainer(long uniqueId)
        {
            object scope = BeginRemoteApplyScope();
            try
            {
                IncrementChestRevision(uniqueId);
                QueueOpenChestRedraw(uniqueId);
            }
            finally
            {
                EndRemoteApplyScope(scope);
            }
        }
    }
}
