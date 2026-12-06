using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private MethodInfo chestFullRedrawMethod;
        private FieldInfo chestObjectField;

        // The host's answer to a chest move on a container that is withheld from
        // synchronization (an item in it holds a secondary list the native item
        // JSON cannot carry). The refusal names no entry: none can be built.
        internal const string WithheldContainerReason =
            "this container holds an item that cannot be synchronized";

        internal static bool ShouldSyncWgo(
            WorldGameObject wgo,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (wgo == null || wgo.data == null || wgo.is_removed || wgo.IsDisabled())
                return false;
            if (!IsCurrentOrUnscoped(isCurrent) ||
                SpawnSync.IsTransientBuildingPreview(wgo))
                return false;
            if (!IsCurrentOrUnscoped(isCurrent) || wgo.is_player)
                return false;

            Item data = wgo.data;
            if ((data.inventory != null && data.inventory.Count > 0) ||
                (data.secondary_inventory != null && data.secondary_inventory.Count > 0))
                return IsCurrentOrUnscoped(isCurrent);
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (data.inventory_size > 0)
                return true;

            ObjectDefinition objDef = wgo.obj_def;
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            return objDef != null &&
                (objDef.inventory_size > 0 ||
                 objDef.open_in_multiinventory ||
                 (objDef.can_insert_items != null && objDef.can_insert_items.Count > 0) ||
                 objDef.can_insert_items_limit > 0) &&
                IsCurrentOrUnscoped(isCurrent);
        }

        private static WorldGameObject ResolveWgo(
            InventoryWgoEntry entry,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent) || entry == null ||
                entry.IsLocalPlayerInventory)
                return null;

            if (entry.UniqueId > 0L)
            {
                if (!IsCurrentOrUnscoped(isCurrent) ||
                    string.IsNullOrEmpty(entry.ObjId) ||
                    !NativeWgoIdResolver.TryResolveExact(
                        entry.UniqueId,
                        entry.ObjId,
                        entry.CustomTag ?? string.Empty,
                        out WorldGameObject exactTarget,
                        out NativeWgoIdResolver.Binding _))
                    return null;
                return IsCurrentOrUnscoped(isCurrent) ? exactTarget : null;
            }

            if (!string.IsNullOrEmpty(entry.CustomTag))
            {
                WorldGameObject byTag =
                    WorldMap.GetWorldGameObjectByCustomTag(entry.CustomTag, true);
                if (!IsCurrentOrUnscoped(isCurrent)) return null;
                if (byTag != null)
                    return byTag;
            }

            if (string.IsNullOrEmpty(entry.ObjId))
                return null;

            Vector3 entryPosition = ToUnityVector3(entry.Position);
            WorldGameObject registryMatch = WGORegistry.Instance?.ResolveNearest(
                entry.ObjId, entryPosition, 128f);
            if (!IsCurrentOrUnscoped(isCurrent)) return null;
            if (registryMatch != null)
                return registryMatch;

            List<WorldGameObject> worldObjects =
                MainGame.me?.GetListOfWorldObjects();
            if (!IsCurrentOrUnscoped(isCurrent) || worldObjects == null)
                return null;
            WorldGameObject nearest = null;
            float nearestDistance = 128f * 128f;
            for (int i = 0; i < worldObjects.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return null;
                WorldGameObject candidate = worldObjects[i];
                if (candidate == null || candidate.obj_id != entry.ObjId ||
                    candidate.GetComponent<RemoteBuildingPreviewMarker>() != null)
                    continue;
                if (!IsCurrentOrUnscoped(isCurrent))
                    return null;

                float distance =
                    (candidate.transform.position - entryPosition).sqrMagnitude;
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = candidate;
                }
            }
            return IsCurrentOrUnscoped(isCurrent) ? nearest : null;
        }

        private uint IncrementChestRevision(
            long uniqueId,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                return 0U;
            chestRevisions.TryGetValue(uniqueId, out uint revision);
            unchecked { revision++; }
            if (!IsCurrentOrUnscoped(isCurrent))
                return 0U;
            chestRevisions[uniqueId] = revision;
            return revision;
        }

        private static string BuildChestRevisionToken(
            WorldGameObject chest,
            Func<bool> isCurrent = null)
        {
            if (!IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException(
                    "Operation scope changed before chest revision capture.");
            Item data = chest?.data;
            string json = SerializeCampaignChestAwareWgoRoot(
                chest, data, isLocalPlayerInventory: false, isCurrent);
            List<string> secondary = SerializeCampaignChestAwareWgoSecondary(
                chest, data?.secondary_inventory,
                isLocalPlayerInventory: false, isCurrent);
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(chest?.data, data))
                throw new InvalidOperationException(
                    "Chest changed during revision-token capture.");
            unchecked
            {
                const ulong offset = 14695981039346656037UL;
                const ulong prime = 1099511628211UL;
                ulong hash = offset;
                for (int i = 0; i < json.Length; i++)
                {
                    hash ^= json[i];
                    hash *= prime;
                }
                hash ^= 0xff;
                hash *= prime;
                hash ^= (uint)secondary.Count;
                hash *= prime;
                for (int i = 0; i < secondary.Count; i++)
                {
                    string child = secondary[i] ?? string.Empty;
                    hash ^= (uint)child.Length;
                    hash *= prime;
                    for (int j = 0; j < child.Length; j++)
                    {
                        hash ^= child[j];
                        hash *= prime;
                    }
                    hash ^= 0xfe;
                    hash *= prime;
                }
                return hash.ToString("X16");
            }
        }

        private void QueueOpenChestRedraw(
            long uniqueId,
            Func<bool> isCurrent = null)
        {
            try
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return;
                ChestGUI gui = GUIElements.me?.chest;
                if (!IsCurrentOrUnscoped(isCurrent) || gui == null || !gui.is_shown)
                    return;

                if (chestObjectField == null)
                    chestObjectField = typeof(ChestGUI).GetField(
                        "_chest_obj",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                if (!IsCurrentOrUnscoped(isCurrent)) return;

                WorldGameObject openChest =
                    chestObjectField?.GetValue(gui) as WorldGameObject;
                if (!IsCurrentOrUnscoped(isCurrent)) return;
                if (openChest != null && openChest.unique_id == uniqueId)
                    affectedViews.Queue(new AffectedViewKey(AffectedViewKind.OpenChest, uniqueId), gui, AffectedWindows.LocalActor());
            }
            catch (Exception ex)
            {
                if (IsCurrentOrUnscoped(isCurrent))
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Could not queue synchronized chest redraw: {ex.Message}");
            }
        }

        // ToUnityVector3 lives in InventorySync.SnapshotVector3.cs so every
        // harness that compiles a caller links one definition.

        private static InventoryWgoEntry BuildCampaignOperationWgoEntry(
            WorldGameObject wgo,
            Func<bool> isCurrent)
        {
            if (wgo == null || !IsCurrentOrUnscoped(isCurrent))
                throw new InvalidOperationException(
                    "Operation scope changed before campaign WGO capture.");
            Transform capturedTransform = wgo.transform;
            Vector3 capturedPosition = capturedTransform.position;
            long uniqueId = wgo.unique_id;
            string objId = wgo.obj_id ?? string.Empty;
            string customTag = wgo.custom_tag ?? string.Empty;
            Item capturedData = wgo.data;
            List<Item> inventory = capturedData?.inventory;
            List<Item> secondary = capturedData?.secondary_inventory;
            bool TargetCurrent() => IsCurrentOrUnscoped(isCurrent) &&
                ReferenceEquals(wgo.transform, capturedTransform) &&
                capturedTransform.position == capturedPosition &&
                wgo.unique_id == uniqueId &&
                string.Equals(wgo.obj_id ?? string.Empty, objId, StringComparison.Ordinal) &&
                string.Equals(wgo.custom_tag ?? string.Empty, customTag, StringComparison.Ordinal) &&
                ReferenceEquals(wgo.data, capturedData) &&
                ReferenceEquals(capturedData?.inventory, inventory) &&
                ReferenceEquals(capturedData?.secondary_inventory, secondary);

            if (capturedData == null || !TargetCurrent() ||
                !ShouldSyncWgo(wgo, TargetCurrent))
                throw new InvalidOperationException(
                    "Campaign WGO changed or is not sync-eligible.");

            bool nestedChestTree = UsesCampaignChestItemTree(wgo, TargetCurrent);
            if (NativeItemStateBoundary.HasNestedSecondary(capturedData, true) &&
                !nestedChestTree)
                throw new InvalidDataException(
                    "campaign WGO has nested secondary state outside a registered native chest");
            string itemJson = nestedChestTree
                ? SerializeCampaignChestItemTree(capturedData,
                    rootSecondaryCarried: true, TargetCurrent)
                : SerializeRootItem(capturedData,
                    ItemOwnershipContext.CampaignWorldState, TargetCurrent);
            List<string> secondaryJson = nestedChestTree
                ? SerializeCampaignChestItemList(secondary, TargetCurrent)
                : SerializeItemList(secondary,
                    ItemOwnershipContext.CampaignWorldState, TargetCurrent);

            var entry = new InventoryWgoEntry
            {
                IsLocalPlayerInventory = false,
                UniqueId = uniqueId,
                ObjId = objId,
                CustomTag = customTag,
                Position = new InventorySnapshotV2Codec.Vector3Value
                {
                    X = capturedPosition.x,
                    Y = capturedPosition.y,
                    Z = capturedPosition.z
                },
                ItemJson = itemJson,
                SecondaryItemJsons = secondaryJson,
                Key = BuildWgoKey(false, uniqueId, objId, customTag, capturedPosition)
            };
            entry.Fingerprint = BuildCheapItemFingerprint(capturedData);
            if (!TargetCurrent())
                throw new InvalidOperationException(
                    "Campaign WGO changed after operation capture.");
            return entry;
        }

        private static string BuildCheapWgoFingerprint(
            WorldGameObject wgo,
            bool isLocalPlayerInventory) =>
            BuildCheapItemFingerprint(wgo?.data);

        // The cheap fingerprint is capture-local change detection: no codec writes
        // it to the wire or a save. For the container it covers inventory_size and
        // both item lists. For every item beneath them it covers what Item.ToJSON
        // serializes: id, value, the durability/hp/progress/money scalars,
        // inventory_size, the generation metadata (linked_id, chance_group,
        // is_unique, equipped_as, worker_unique_id, drop_zone_id, sub_name,
        // multiquality_items and the four SmartExpressions) and every other
        // _params atom, plus the item's own inventory and secondary_inventory.
        // _serialize_depth and _serialized_data are derived serialization state;
        // the children they describe are walked directly. The container's own
        // id, scalars and _params are left out on purpose: a crafting station
        // advances its progress every frame and other sync lanes own that state.
        //
        // The bounds are the item serialization boundary's (NativeItemStateBoundary
        // MaxDepth and MaxNodes), so nothing the wire could carry is invisible
        // here: a deeper or larger tree is refused when it is serialized. Past a
        // bound the text records what is cheap and exact instead of dropping it:
        // "~d<inventory>/<secondary>" counts the lists below the last level,
        // "~n<k>" counts k unvisited siblings, ",P~<count>" and "~q" mark an
        // oversized parameter bag and quality family, and "~c" marks an item that
        // is its own ancestor. Every marker is a function of the state, so equal
        // state still fingerprints equal (an installed snapshot cannot look like
        // a local change) and an item added or removed past a bound still moves a
        // count. The remaining blind spot is an in-place scalar edit past a bound.
        //
        // A plain item keeps the legacy "id,value,durability,hp,progress,money,size"
        // text and default-valued metadata prints nothing, so a flat inventory
        // costs what it did. Item order is state; parameter insertion order is not.
        private const int FingerprintMaxDepth = 4;
        private const int FingerprintMaxNodes = 8192;
        private const int FingerprintMaxQualityNames = 64;
        private const int FingerprintMaxParameters = 64;
        private const string FingerprintInventorySizeParameter = "inventory_size";

        private sealed class FingerprintFrame
        {
            internal readonly Item Item;
            internal readonly FingerprintFrame Parent;

            internal FingerprintFrame(Item item, FingerprintFrame parent)
            {
                Item = item;
                Parent = parent;
            }
        }

        private struct FingerprintBudget
        {
            internal Item Root;
            internal int Nodes;
        }

        private static string BuildCheapItemFingerprint(Item data)
        {
            if (data == null)
                return "empty";
            var builder = new StringBuilder(64);
            var budget = new FingerprintBudget { Root = data, Nodes = 1 };
            builder.Append("sz:").Append(data.inventory_size).Append('|');
            AppendRootListFingerprint(builder, data.inventory, ref budget);
            builder.Append('|');
            AppendRootListFingerprint(builder, data.secondary_inventory, ref budget);
            return builder.ToString();
        }

        private static void AppendRootListFingerprint(
            StringBuilder builder,
            List<Item> items,
            ref FingerprintBudget budget)
        {
            if (items == null)
            {
                builder.Append("n:0");
                return;
            }
            builder.Append("c:").Append(items.Count);
            AppendItemListFingerprint(builder, items, 1, null, ref budget);
        }

        // depth is the depth of the items in this list (the container is 0);
        // ownerFrame is the chain of their ancestors below the container.
        private static void AppendItemListFingerprint(
            StringBuilder builder,
            List<Item> items,
            int depth,
            FingerprintFrame ownerFrame,
            ref FingerprintBudget budget)
        {
            builder.Append('{');
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null)
                {
                    builder.Append("n;");
                    continue;
                }
                if (IsFingerprintAncestor(item, ownerFrame, ref budget))
                {
                    builder.Append("~c;");
                    continue;
                }
                if (budget.Nodes >= FingerprintMaxNodes)
                {
                    builder.Append("~n").Append(items.Count - i).Append(';');
                    break;
                }
                budget.Nodes++;
                AppendItemNodeFingerprint(builder, item, depth, ownerFrame, ref budget);
            }
            builder.Append('}');
        }

        private static bool IsFingerprintAncestor(
            Item item,
            FingerprintFrame ownerFrame,
            ref FingerprintBudget budget)
        {
            if (ReferenceEquals(item, budget.Root))
                return true;
            for (FingerprintFrame frame = ownerFrame; frame != null; frame = frame.Parent)
            {
                if (ReferenceEquals(item, frame.Item))
                    return true;
            }
            return false;
        }

        private static void AppendItemNodeFingerprint(
            StringBuilder builder,
            Item item,
            int depth,
            FingerprintFrame ownerFrame,
            ref FingerprintBudget budget)
        {
            // Durability is compared to the hundredth. A body on a table keeps
            // rotting on each game by itself, so the exact values never match:
            // every check found a change and the whole table (about 12 KB,
            // ~40 ms to apply) went back and forth every few seconds. A rot
            // step now counts once per hundredth; any larger change still
            // counts at once.
            builder.Append(item.id ?? string.Empty).Append(',')
                .Append(item.value).Append(',')
                .Append(Mathf.Round(item.durability * 100f) / 100f).Append(',')
                .Append(item.hp).Append(',')
                .Append(item.progress).Append(',')
                .Append(item.money).Append(',')
                .Append(item.inventory_size);
            AppendItemStateFingerprint(builder, item);

            List<Item> inventory = item.inventory;
            List<Item> secondary = item.secondary_inventory;
            int inventoryCount = inventory == null ? 0 : inventory.Count;
            int secondaryCount = secondary == null ? 0 : secondary.Count;
            if (inventoryCount > 0 || secondaryCount > 0)
            {
                if (depth >= FingerprintMaxDepth)
                {
                    builder.Append("~d").Append(inventoryCount)
                        .Append('/').Append(secondaryCount);
                }
                else
                {
                    var frame = new FingerprintFrame(item, ownerFrame);
                    if (inventoryCount > 0)
                    {
                        builder.Append('i').Append(inventoryCount);
                        AppendItemListFingerprint(
                            builder, inventory, depth + 1, frame, ref budget);
                    }
                    if (secondaryCount > 0)
                    {
                        builder.Append('s').Append(secondaryCount);
                        AppendItemListFingerprint(
                            builder, secondary, depth + 1, frame, ref budget);
                    }
                }
            }
            builder.Append(';');
        }

        // Every Item.ToJSON field that is not one of the scalars written by
        // AppendItemNodeFingerprint, skipping values the game's constructor
        // leaves at their defaults.
        private static void AppendItemStateFingerprint(StringBuilder builder, Item item)
        {
            if (item.linked_id != -1)
                builder.Append(",L").Append(item.linked_id);
            if (item.chance_group != -1)
                builder.Append(",G").Append(item.chance_group);
            if (item.is_unique)
                builder.Append(",U");
            if ((int)item.equipped_as != 0)
                builder.Append(",E").Append((int)item.equipped_as);
            if (item.worker_unique_id != -1L)
                builder.Append(",W").Append(item.worker_unique_id);
            AppendFingerprintText(builder, ",Z", item.drop_zone_id);
            AppendFingerprintText(builder, ",N", item.sub_name);
            AppendQualityFamilyFingerprint(builder, item.multiquality_items);
            AppendExpressionFingerprint(builder, ",m", item.min_value);
            AppendExpressionFingerprint(builder, ",M", item.max_value);
            AppendExpressionFingerprint(builder, ",S", item.self_chance);
            AppendExpressionFingerprint(builder, ",C", item.common_chance);
            AppendParameterFingerprint(builder, item.GetParams());
        }

        // Free text is length-prefixed so a separator inside it cannot make two
        // different states print the same.
        private static void AppendFingerprintText(
            StringBuilder builder,
            string tag,
            string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            builder.Append(tag).Append(text.Length).Append(':').Append(text);
        }

        private static void AppendQualityFamilyFingerprint(
            StringBuilder builder,
            List<string> names)
        {
            int count = names == null ? 0 : names.Count;
            if (count == 0)
                return;
            builder.Append(",Q").Append(count);
            int shown = count < FingerprintMaxQualityNames ? count : FingerprintMaxQualityNames;
            for (int i = 0; i < shown; i++)
            {
                string name = names[i] ?? string.Empty;
                builder.Append(':').Append(name.Length).Append(':').Append(name);
            }
            if (shown < count)
                builder.Append("~q");
        }

        // Only the stored text and numeric fallback are read; an expression is
        // never evaluated. A missing expression and an empty one are the same.
        private static void AppendExpressionFingerprint(
            StringBuilder builder,
            string tag,
            SmartExpression expression)
        {
            if (expression == null)
                return;
            string raw = expression.GetRawExpressionString() ?? string.Empty;
            float fallback = expression.default_value;
            if (raw.Length == 0 && fallback == 0f)
                return;
            builder.Append(tag).Append(raw.Length).Append(':').Append(raw);
            if (fallback != 0f)
                builder.Append('/').Append(fallback);
        }

        // GameRes keeps its atoms in insertion order, so they are emitted by
        // name: the same parameters set in another order fingerprint the same.
        // Atoms the game's own GameRes.RemoveZeroValues would prune (magnitude
        // below 0.0001) are skipped, because a prune must not look like a change;
        // inventory_size is already part of the item prefix.
        private static void AppendParameterFingerprint(
            StringBuilder builder,
            GameRes parameters)
        {
            List<string> names = parameters?.Types;
            int count = names == null ? 0 : names.Count;
            if (count == 0)
                return;
            if (count > FingerprintMaxParameters)
            {
                builder.Append(",P~").Append(count);
                return;
            }
            string[] ordered = null;
            if (count > 1)
            {
                ordered = new string[count];
                names.CopyTo(ordered);
                Array.Sort(ordered, StringComparer.Ordinal);
            }
            bool opened = false;
            for (int i = 0; i < count; i++)
            {
                string name = ordered == null ? names[i] : ordered[i];
                if (name == null ||
                    string.Equals(name, FingerprintInventorySizeParameter,
                        StringComparison.Ordinal))
                    continue;
                float value = parameters.Get(name, 0f);
                if ((double)Math.Abs(value) < 0.0001)
                    continue;
                builder.Append(opened ? ";" : ",P(")
                    .Append(name).Append('=').Append(value);
                opened = true;
            }
            if (opened)
                builder.Append(')');
        }

        private static bool IsCurrentOrUnscoped(Func<bool> isCurrent)
        {
            if (isCurrent == null)
                return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
