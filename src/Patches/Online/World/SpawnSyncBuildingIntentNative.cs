using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The native side of a member's approved building placement (decision 75). The
    /// builder's game takes the materials itself, through the game's own placement,
    /// and only after the host has approved the intent. The bypass lets that one call
    /// through the intent gate in <see cref="SpawnSyncPatches"/>; it is set for exactly
    /// one call and cleared in a finally block.
    /// </summary>
    internal static class SpawnSyncBuildingIntentNative
    {
        private static bool bypassIntentGate;
        private static bool placementStarted;
        private static MethodInfo doPlace;
        private static FieldInfo currentCraft;

        /// <summary>True only while the approved call runs, so the intent gate lets it through.</summary>
        internal static bool BypassingIntentGate => bypassIntentGate;

        /// <summary>
        /// Set by the placement prefix once the approved call has passed its admission and
        /// will take the cost. A call the prefix refuses before that point takes nothing.
        /// </summary>
        internal static void MarkPlacementStarted()
        {
            if (bypassIntentGate) placementStarted = true;
        }

        internal static bool PlacementStarted => placementStarted;

        /// <summary>
        /// Reads what the builder can pay for the approved object at the approved spot,
        /// before the native placement runs. Returns false when any of the game's own
        /// placement checks would stop the cost from being taken.
        /// </summary>
        internal static bool TryReadPayable(
            string objId, Vector3 position, out List<KeyValuePair<string, int>> needs)
        {
            needs = null;
            try
            {
                BuildModeLogics logics = MainGame.me?.build_mode_logics;
                if (logics == null || !FloatingWorldGameObject.can_be_built) return false;
                WorldGameObject candidate = FloatingWorldGameObject.cur_floating?.wobj;
                if (candidate == null || candidate.obj_id != objId) return false;
                Vector3 spot = FloatingWorldGameObject.cur_floating_pos;
                if (!BuildingIntentRules.SamePosition(
                        spot.x, spot.y, spot.z, position.x, position.y, position.z)) return false;
                ObjectCraftDefinition craft = ReadCurrentCraft(logics);
                if (craft == null || craft.needs == null || !logics.CanBuild(craft)) return false;
                var list = new List<KeyValuePair<string, int>>(craft.needs.Count);
                foreach (Item item in craft.needs)
                {
                    if (item == null || string.IsNullOrEmpty(item.id) || item.value <= 0) return false;
                    list.Add(new KeyValuePair<string, int>(item.id, item.value));
                }
                needs = list;
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[SpawnSync] Could not read the approved build cost: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Runs the game's own placement once for the approved intent. The call takes the
        /// cost and creates the object, and the sync records both through its normal path.
        /// </summary>
        internal static void PlaceApproved()
        {
            BuildModeLogics logics = MainGame.me?.build_mode_logics;
            if (logics == null) return;
            if (doPlace == null)
                doPlace = typeof(BuildModeLogics).GetMethod("DoPlace", BindingFlags.NonPublic | BindingFlags.Instance);
            if (doPlace == null)
                throw new MissingMethodException("BuildModeLogics.DoPlace");
            placementStarted = false;
            bypassIntentGate = true;
            try
            {
                doPlace.Invoke(logics, null);
            }
            finally
            {
                bypassIntentGate = false;
            }
        }

        // Decision EE: the native take is observed around DoPlace, by source. The counts are read
        // before DoPlace, and the split is read at the commit, which runs after the removal.
        private static FieldInfo multiInventoryField;
        private static List<Inventory> captureSources;
        private static List<WorldGameObject> captureContainers;
        private static List<string> captureItemIds;
        private static List<int> captureBefore;
        private static List<string[]> captureSets;
        private static List<int> captureValues;

        internal static bool TakeCaptureActive => captureSources != null;

        /// <summary>
        /// Records the sources the native cost may come from, per concrete item id: a cost line with
        /// several quality levels is taken through its quality members, as the native removal does.
        /// Returns false, leaving the capture off, when the sources or the ids cannot be split exactly.
        /// The caller then keeps today's flow for that recipe; nothing is declined for it.
        /// </summary>
        internal static bool BeginTakeCapture(out string reason)
        {
            captureSources = null;
            reason = string.Empty;
            BuildModeLogics logics = MainGame.me?.build_mode_logics;
            if (logics == null) { reason = "no build mode"; return false; }
            ObjectCraftDefinition craft = ReadCurrentCraft(logics);
            if (craft == null || craft.needs == null) { reason = "no cost"; return false; }
            if (multiInventoryField == null)
                multiInventoryField = typeof(BuildModeLogics).GetField("_multi_inventory", BindingFlags.NonPublic | BindingFlags.Instance);
            var mi = multiInventoryField?.GetValue(logics) as MultiInventory;
            Item player = MainGame.me.player?.data;
            if (mi == null || player == null || mi.all == null) { reason = "no build inventory"; return false; }

            var sets = new List<string[]>(craft.needs.Count);
            var values = new List<int>(craft.needs.Count);
            foreach (Item need in craft.needs)
            {
                if (need == null || string.IsNullOrEmpty(need.id) || need.value <= 0) { reason = "unreadable cost line"; return false; }
                // The native removal takes a cost line without its own definition through its quality members.
                string[] set = need.definition == null && need.multiquality_items != null && need.multiquality_items.Count > 0
                    ? need.multiquality_items.ToArray()
                    : new[] { need.id };
                sets.Add(set);
                values.Add(need.value);
            }
            if (!SpawnSyncZoneTakeRules.TryPlanCandidates(sets, out List<string> ids))
            { reason = "a quality member is shared by two cost lines"; return false; }

            WorldZone zone = WorldZone.GetZoneByID(logics.cur_build_zone_id, true);
            List<WorldGameObject> zoneWgos = zone?.GetZoneWGOs() ?? new List<WorldGameObject>();
            var sources = new List<Inventory>(mi.all);
            var containers = new List<WorldGameObject>(sources.Count);
            foreach (Inventory source in sources)
            {
                if (source?.data == null) { reason = "an unreadable source"; return false; }
                WorldGameObject container = null;
                if (!ReferenceEquals(source.data, player) && !IsOnPlayer(player, source.data))
                {
                    foreach (WorldGameObject candidate in zoneWgos)
                        if (candidate != null && ReferenceEquals(candidate.data, source.data))
                        {
                            container = candidate;
                            break;
                        }
                    if (container == null) { reason = "a source outside the zone and the personal inventory"; return false; }
                }
                containers.Add(container);
            }

            var before = new List<int>(sources.Count * ids.Count);
            for (int s = 0; s < sources.Count; s++)
                foreach (string id in ids)
                    before.Add(sources[s].data.GetTotalCount(id, true));

            captureSources = sources;
            captureContainers = containers;
            captureItemIds = ids;
            captureBefore = before;
            captureSets = sets;
            captureValues = values;
            return true;
        }

        /// <summary>Reads what the capture removed, split by source, and ends the capture.</summary>
        internal static bool EndTakeCapture(
            out List<KeyValuePair<string, int>> personal, out List<ZoneTakeEntry> zone)
        {
            personal = new List<KeyValuePair<string, int>>();
            zone = new List<ZoneTakeEntry>();
            if (captureSources == null) return false;
            var rows = new List<ZoneTakeRow>();
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            int index = 0;
            for (int s = 0; s < captureSources.Count; s++)
            {
                WorldGameObject container = captureContainers[s];
                for (int i = 0; i < captureItemIds.Count; i++, index++)
                {
                    string id = captureItemIds[i];
                    int taken = captureBefore[index] - captureSources[s].data.GetTotalCount(id, true);
                    if (taken <= 0) continue;
                    totals.TryGetValue(id, out int sum);
                    totals[id] = sum + taken;
                    rows.Add(new ZoneTakeRow
                    {
                        FromZoneContainer = container != null,
                        ContainerUniqueId = container != null ? container.unique_id : 0L,
                        ContainerObjId = container != null ? container.obj_id : string.Empty,
                        ItemId = id,
                        Count = taken
                    });
                }
            }
            // Each cost line must be paid exactly, through its own quality members.
            bool balanced = true;
            for (int line = 0; line < captureSets.Count; line++)
            {
                int paid = 0;
                foreach (string id in captureSets[line])
                {
                    totals.TryGetValue(id, out int taken);
                    paid += taken;
                }
                if (paid != captureValues[line]) balanced = false;
            }
            SpawnSyncZoneTakeRules.Split(rows, personal, zone);
            captureSources = null;
            captureContainers = null;
            captureItemIds = null;
            captureBefore = null;
            captureSets = null;
            captureValues = null;
            if (!balanced)
                CoopMod.Logger.LogError("[SpawnSync] The native building take was not exact per cost line; the split is logged, not refused.");
            return balanced;
        }

        private static bool IsOnPlayer(Item player, Item data)
        {
            if (player.inventory == null) return false;
            foreach (Item item in player.inventory)
                if (ReferenceEquals(item, data)) return true;
            return false;
        }

        /// <summary>Returns a recorded cost to the builder's own inventory.</summary>
        internal static bool TryReturnItems(List<KeyValuePair<string, int>> items)
        {
            if (items == null || items.Count == 0) return true;
            bool all = true;
            try
            {
                MultiInventory inventory = MainGame.me.player.GetMultiInventory(
                    null, "", MultiInventory.PlayerMultiInventory.DontChange, false, false, false);
                foreach (KeyValuePair<string, int> item in items)
                    all &= inventory != null && inventory.AddItem(item.Key, item.Value);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError("[SpawnSync] Could not return a building cost: " + ex.Message);
                return false;
            }
            return all;
        }

        private static ObjectCraftDefinition ReadCurrentCraft(BuildModeLogics logics)
        {
            if (currentCraft == null)
                currentCraft = typeof(BuildModeLogics).GetField("_cd", BindingFlags.NonPublic | BindingFlags.Instance);
            return currentCraft?.GetValue(logics) as ObjectCraftDefinition;
        }
    }
}
