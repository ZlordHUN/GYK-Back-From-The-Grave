using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Passive, detached capture of one existing station's version-four fields.
    /// Does not initialize components, serialize native crafts, resolve definitions,
    /// construct Items, clean leases or publish/acknowledge a world baseline.
    /// </summary>
    internal sealed class CraftNativeCapture
    {
        private static readonly FieldInfo WgoData = Field(typeof(WorldGameObject), "_data");
        private static readonly FieldInfo ItemParams = Field(typeof(Item), "_params");
        private static readonly FieldInfo ParamsProgress = Field(typeof(GameRes), "_progress");
        private static readonly FieldInfo ParamsDurability = Field(typeof(GameRes), "_durability");
        private static readonly FieldInfo Enabled = Field(typeof(CraftComponent), "_enabled");
        private static readonly FieldInfo CraftOwner = Field(typeof(CraftComponent), "_wgo");
        private static readonly FieldInfo CurrentItem = Field(typeof(CraftComponent), "_current_item");
        private static readonly FieldInfo DurabilityItem = Field(typeof(CraftComponent), "_dur_item");
        private static readonly FieldInfo QualityResult = Field(typeof(CraftComponent), "_multiquality_craft_result");
        private static readonly FieldInfo QualityId = Field(typeof(CraftComponent), "_multiquality_craft_item_id");
        private static readonly FieldInfo LastId = Field(typeof(CraftComponent), "_last_craft_id");
        private static readonly FieldInfo LastId2 = Field(typeof(CraftComponent), "_last_craft_id_2");
        private static readonly FieldInfo LastSlot = Field(typeof(CraftComponent), "_cur_last_craft_slot");
        private static readonly FieldInfo WorkerPaused = Field(typeof(CraftComponent), "_worker_is_paused");
        private static readonly FieldInfo ConsumedItems = Field(typeof(CraftComponent), "_cur_craft_items_used");

        private readonly WorldGameObject wgo;
        private readonly CraftComponent craft;
        private readonly Item data;
        private readonly GameRes parameters;
        private readonly Transform transform;
        private readonly GameObject gameObject;
        private readonly Vector3 position;
        private readonly long uniqueId;
        private readonly string objectId, tag;
        private readonly float progress;
        private readonly bool available, rawCrafting, gratitudeSpent, currentGratitude, paused;
        private readonly CraftDefinition currentCraft;
        private readonly string currentCraftId, qualityId, lastId, lastId2;
        private readonly int amount, lastSlot;
        private readonly Item currentItem, durabilityItem;
        private readonly ItemValue currentItemValue, durabilityItemValue;
        private readonly CraftDefinition.MultiqualityCraftResult quality;
        private readonly float qualityItems, qualityPerks, qualityDifficulty, qp1, qp2, qp3;
        private readonly List<CraftComponent.CraftQueueItem> queue;
        private readonly int queueCount;
        private readonly CraftComponent.CraftQueueItem[] queueItems;
        private readonly CraftSync.CraftQueueEntry[] queueValues;
        private readonly CraftSnapshot snapshot;
        private bool invalid;

        private CraftNativeCapture(WorldGameObject wgo, CraftComponent craft)
        {
            if (!CraftSnapshot.EnsureRecordTypeCoverage())
                throw new InvalidOperationException("Craft snapshot record coverage is unavailable.");
            RequireFields();
            this.wgo = wgo;
            this.craft = craft;
            if (wgo == null || craft == null || !ReferenceEquals(CraftOwner.GetValue(craft), wgo))
                throw new InvalidOperationException("Craft owner is absent or mismatched.");
            transform = wgo.transform;
            gameObject = wgo.gameObject;
            if (transform == null || gameObject == null)
                throw new InvalidOperationException("Craft scene identity is unavailable.");
            position = transform.position;
            uniqueId = wgo.unique_id;
            objectId = wgo.obj_id;
            tag = wgo.custom_tag;
            data = WgoData.GetValue(wgo) as Item;
            parameters = data == null ? null : ItemParams.GetValue(data) as GameRes;
            if (parameters == null) throw new InvalidOperationException("Craft progress storage is unavailable.");
            if (!Ownership.NativeCraftStateBoundary.TryValidateItemShape(data, parameters))
                throw new InvalidOperationException("Craft progress record has unclassified fields.");
            progress = (float)ParamsProgress.GetValue(parameters);
            currentGratitude = wgo.is_current_craft_gratitude;

            available = (bool)Enabled.GetValue(craft);
            rawCrafting = craft.is_crafting;
            currentCraft = craft.current_craft;
            currentCraftId = currentCraft == null ? null : currentCraft.id;
            amount = craft.craft_amount;
            gratitudeSpent = craft.is_gratitude_points_spent_for_craft;
            paused = (bool)WorkerPaused.GetValue(craft);
            qualityId = QualityId.GetValue(craft) as string;
            lastId = LastId.GetValue(craft) as string;
            lastId2 = LastId2.GetValue(craft) as string;
            lastSlot = (int)LastSlot.GetValue(craft);
            quality = QualityResult.GetValue(craft) as CraftDefinition.MultiqualityCraftResult;
            if (!Ownership.NativeCraftStateBoundary.TryValidateObject(quality, typeof(CraftDefinition.MultiqualityCraftResult)))
                throw new InvalidOperationException("Craft quality record has unclassified fields.");
            if (quality != null)
            {
                qualityItems = quality.value_items;
                qualityPerks = quality.value_perks;
                qualityDifficulty = quality.value_difficulty;
                qp1 = quality.qp_1; qp2 = quality.qp_2; qp3 = quality.qp_3;
            }

            currentItem = CurrentItem.GetValue(craft) as Item;
            durabilityItem = DurabilityItem.GetValue(craft) as Item;
            // Native serialization returns early when unavailable. In particular,
            // hidden items with invalid parameter storage must not be inspected.
            if (available && currentItem != null) currentItemValue = new ItemValue(currentItem);
            if (available && durabilityItem != null) durabilityItemValue = new ItemValue(durabilityItem);
            queue = craft.craft_queue;
            queueCount = queue == null ? 0 : queue.Count;
            if (available && queueCount > CraftSnapshotCodec.MaxQueueItems)
                throw new InvalidOperationException("The entire visible craft queue exceeds its bound.");
            int visibleQueueCount = available ? queueCount : 0;
            queueItems = new CraftComponent.CraftQueueItem[visibleQueueCount];
            queueValues = new CraftSync.CraftQueueEntry[visibleQueueCount];
            var wireQueue = new List<CraftSync.CraftQueueEntry>(visibleQueueCount);
            for (int i = 0; i < visibleQueueCount; i++)
            {
                var item = queue[i];
                if (item == null) throw new InvalidOperationException("Missing visible craft queue record.");
                if (!Ownership.NativeCraftStateBoundary.TryValidateObject(item, typeof(CraftComponent.CraftQueueItem)))
                    throw new InvalidOperationException("Craft queue record has unclassified fields.");
                queueItems[i] = item;
                queueValues[i] = new CraftSync.CraftQueueEntry
                {
                    // Retain raw null separately from the wire's empty-string normalization.
                    Id = item.id, N = item.n, Infinite = item.infinite,
                    IsGratitudePointsCraft = item.is_gratitude_points_craft
                };
                wireQueue.Add(new CraftSync.CraftQueueEntry
                {
                    Id = item.id ?? "", N = item.n, Infinite = item.infinite,
                    IsGratitudePointsCraft = item.is_gratitude_points_craft
                });
            }
            bool wireCrafting = available && rawCrafting && currentCraft != null;
            // Phase D d-craft4r: a running body-part job carries its part's parameters. Any other item is unchanged.
            if (!TryCaptureBodyPartParameters(wireCrafting, currentCraftId, currentItem, out var bodyKeys, out var bodyValues))
                throw new InvalidOperationException("Body part parameters cannot be carried within their bound.");
            var entry = new CraftSync.CraftStateEntry
            {
                UniqueId = uniqueId, ObjId = objectId ?? "", CustomTag = tag ?? "",
                PosX = position.x, PosY = position.y, PosZ = position.z,
                Available = available, IsCrafting = wireCrafting,
                CurrentCraftId = wireCrafting ? currentCraftId ?? "" : "",
                CraftAmount = wireCrafting ? amount : 0, Progress = progress,
                CurItemId = currentItemValue == null ? "" : currentItemValue.Id ?? "",
                CurItemDur = currentItemValue == null ? 0f : currentItemValue.Durability,
                DurItemId = durabilityItemValue == null ? "" : durabilityItemValue.Id ?? "",
                DurItemDur = durabilityItemValue == null ? 0f : durabilityItemValue.Durability,
                MultiqualityItemId = qualityId ?? "", HasMultiqualityResult = quality != null,
                MultiqualityResultValueItems = qualityItems, MultiqualityResultValuePerks = qualityPerks,
                MultiqualityResultValueDifficulty = qualityDifficulty,
                MultiqualityResultQp1 = qp1, MultiqualityResultQp2 = qp2, MultiqualityResultQp3 = qp3,
                LastCraftId = lastId ?? "", LastCraftId2 = lastId2 ?? "", CurLastCraftSlot = lastSlot,
                IsGratitudeSpent = available && gratitudeSpent,
                IsCurrentCraftGratitude = currentGratitude, WorkerIsPaused = paused, Queue = wireQueue,
                CurItemParamKeys = bodyKeys, CurItemParamValues = bodyValues
            };
            if (!CraftSnapshotCodec.TryCreate(0, new[] { entry }, out snapshot))
                throw new InvalidOperationException("Native craft state cannot fit the complete v4 grammar.");
        }

        // Reads the part's own GameRes parameter bag passively: keys sorted ordinal, values exact, and nothing written.
        private static bool TryCaptureBodyPartParameters(bool running, string craftId, Item part,
            out List<string> keys, out List<float> values)
        {
            keys = new List<string>(0);
            values = new List<float>(0);
            if (!running || part == null || !CraftBodyPartParameters.IsBodyPartCraftId(craftId)) return true;
            return TryReadBodyPartParameters(part, out keys, out values);
        }

        internal static bool TryReadBodyPartParameters(Item part, out List<string> keys, out List<float> values)
        {
            keys = new List<string>(0);
            values = new List<float>(0);
            if (part == null) return false;
            var bag = ItemParams == null ? null : ItemParams.GetValue(part) as GameRes;
            if (bag == null || bag.Types == null) return false;
            keys = new List<string>(bag.Types);
            keys.Sort(StringComparer.Ordinal);
            values = new List<float>(keys.Count);
            foreach (string key in keys) values.Add(bag.Get(key, 0f));
            return CraftBodyPartParameters.TryValidate(keys, values);
        }

        // Installs exactly the given parameters on the part's own bag: every other key is removed, and the bag keeps its identity
        // (its durability and progress fields are untouched). Refuses a part whose bag is unreadable or whose values are out of bounds.
        internal static bool TryInstallBodyPartParameters(Item part, IList<string> keys, IList<float> values)
        {
            if (part == null || !CraftBodyPartParameters.TryValidate(keys, values)) return false;
            var bag = ItemParams == null ? null : ItemParams.GetValue(part) as GameRes;
            if (bag == null || bag.Types == null) return false;
            var wanted = new HashSet<string>(keys, StringComparer.Ordinal);
            var stale = new List<string>();
            foreach (string key in bag.Types)
                if (!wanted.Contains(key)) stale.Add(key);
            foreach (string key in stale) bag.Set(key, 0f);
            part.RemoveZeroParams();
            for (int i = 0; i < keys.Count; i++) bag.Set(keys[i], values[i]);
            return true;
        }

        public static bool TryCapture(WorldGameObject wgo, CraftComponent craft, out CraftNativeCapture capture)
        {
            return TryCapture(wgo, craft, out capture, out _);
        }

        /// <summary>The craft record types are not all classified: no station can be read.</summary>
        internal const string CoverageFailure = "craft record coverage is incomplete";

        /// <summary>
        /// As <see cref="TryCapture(WorldGameObject, CraftComponent, out CraftNativeCapture)"/>,
        /// naming why the station's state could not be read.
        /// </summary>
        internal static bool TryCapture(WorldGameObject wgo, CraftComponent craft, out CraftNativeCapture capture,
            out string failure)
        {
            capture = null;
            failure = null;
            if (!CraftSnapshot.EnsureRecordTypeCoverage() || !Ownership.NativeCraftStateBoundary.EnsureCoverage())
            {
                failure = CoverageFailure;
                return false;
            }
            try
            {
                var candidate = new CraftNativeCapture(wgo, craft);
                if (!candidate.IsCurrent())
                {
                    failure = "its state changed while it was read";
                    return false;
                }
                capture = candidate;
                return true;
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        public CraftSync.CraftStateEntry CopyEntry() { return snapshot.CopyEntries()[0]; }

        internal static bool HasMeaningfulRetainedState(WorldGameObject wgo, CraftComponent craft) =>
            NameRetainedCraftField(wgo, craft) != null;

        /// <summary>
        /// Names the first craft field that a native save keeps, or null when there is none. Only state a
        /// save keeps counts: a joiner's world is always a loaded save, so a field the save drops can never
        /// be on its copy, and counting it made the host's census of a fresh new game 3573 stations against
        /// the joiner's 243 (live 12-06; the same world after a save and load agreed at 243).
        /// CraftComponent.GetSerializedCraftComponent and DeserializeCraftComponent keep:
        /// - always: the last-craft history (both ids and the slot);
        /// - only on an enabled component: a running craft (is_crafting with its definition and amount),
        ///   the queue, the items in use, the current and durability items, the quality fields and the
        ///   gratitude payment.
        /// The worker-paused flag is never saved, and a disabled component keeps nothing else.
        /// </summary>
        internal static string NameRetainedCraftField(WorldGameObject wgo, CraftComponent craft)
        {
            if (wgo == null || craft == null) return null;
            try
            {
                if (!string.IsNullOrEmpty(LastId.GetValue(craft) as string)) return "last_craft_id";
                if (!string.IsNullOrEmpty(LastId2.GetValue(craft) as string)) return "last_craft_id_2";
                if ((int)LastSlot.GetValue(craft) != 0) return "last_craft_slot";
                if (!(bool)Enabled.GetValue(craft)) return null;
                if (craft.is_crafting && craft.current_craft != null) return "running craft";
                if (craft.is_gratitude_points_spent_for_craft) return "gratitude payment";
                if (!string.IsNullOrEmpty(QualityId.GetValue(craft) as string)) return "quality item";
                if (QualityResult.GetValue(craft) != null) return "quality result";
                if (CurrentItem.GetValue(craft) != null) return "current item";
                if (DurabilityItem.GetValue(craft) != null) return "durability item";
                var queue = craft.craft_queue;
                if (queue != null && queue.Count != 0) return "queue";
                var consumed = ConsumedItems.GetValue(craft) as List<Item>;
                return consumed != null && consumed.Count != 0 ? "items in use" : null;
            }
            catch (Exception ex) { return "unreadable (" + ex.GetType().Name + ")"; }
        }

        public static bool TryReadProgress(WorldGameObject wgo, out float progress)
        {
            return TryReadProgress(wgo, out progress, out _, out _);
        }

        internal static bool TryReadProgress(WorldGameObject wgo, out float progress,
            out Item data, out GameRes parameters)
        {
            progress = 0f;
            data = null;
            parameters = null;
            try
            {
                if (!CraftSnapshot.EnsureRecordTypeCoverage()) return false;
                // Retain every available owner even when a later link/value is
                // invalid, so excluded selection facts can detect replacement.
                if (wgo == null || WgoData == null) return false;
                data = WgoData.GetValue(wgo) as Item;
                if (data == null || ItemParams == null) return false;
                parameters = ItemParams.GetValue(data) as GameRes;
                if (parameters == null || ParamsProgress == null) return false;
                float value = (float)ParamsProgress.GetValue(parameters);
                if (!Finite(value) || wgo == null || !ReferenceEquals(WgoData.GetValue(wgo), data) ||
                    !ReferenceEquals(ItemParams.GetValue(data), parameters) ||
                    !SameFloat((float)ParamsProgress.GetValue(parameters), value)) return false;
                progress = value;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Passive raw identity/content proof; an observed mismatch is terminal.</summary>
        public bool IsCurrent()
        {
            if (invalid || !CraftSnapshot.EnsureRecordTypeCoverage()) return false;
            try
            {
                if (wgo == null || transform == null || gameObject == null ||
                    !ReferenceEquals(CraftOwner.GetValue(craft), wgo) ||
                    !ReferenceEquals(wgo.transform, transform) || !ReferenceEquals(wgo.gameObject, gameObject) ||
                    wgo.unique_id != uniqueId || !SameString(wgo.obj_id, objectId) || !SameString(wgo.custom_tag, tag) ||
                    !ReferenceEquals(WgoData.GetValue(wgo), data) || !ReferenceEquals(ItemParams.GetValue(data), parameters) ||
                    !SameFloat((float)ParamsProgress.GetValue(parameters), progress) ||
                    wgo.is_current_craft_gratitude != currentGratitude) return Reject();
                Vector3 now = transform.position;
                if (!SameFloat(now.x, position.x) || !SameFloat(now.y, position.y) || !SameFloat(now.z, position.z) ||
                    (bool)Enabled.GetValue(craft) != available || craft.is_crafting != rawCrafting ||
                    !ReferenceEquals(craft.current_craft, currentCraft) ||
                    !SameString(currentCraft == null ? null : currentCraft.id, currentCraftId) ||
                    craft.craft_amount != amount || craft.is_gratitude_points_spent_for_craft != gratitudeSpent ||
                    (bool)WorkerPaused.GetValue(craft) != paused ||
                    !SameString(QualityId.GetValue(craft) as string, qualityId) ||
                    !SameString(LastId.GetValue(craft) as string, lastId) ||
                    !SameString(LastId2.GetValue(craft) as string, lastId2) ||
                    (int)LastSlot.GetValue(craft) != lastSlot ||
                    !ReferenceEquals(QualityResult.GetValue(craft), quality) ||
                    !ReferenceEquals(CurrentItem.GetValue(craft), currentItem) ||
                    !ReferenceEquals(DurabilityItem.GetValue(craft), durabilityItem) ||
                    !ReferenceEquals(craft.craft_queue, queue) || (queue == null ? 0 : queue.Count) != queueCount) return Reject();
                if (quality != null && (!SameFloat(quality.value_items, qualityItems) ||
                    !SameFloat(quality.value_perks, qualityPerks) || !SameFloat(quality.value_difficulty, qualityDifficulty) ||
                    !SameFloat(quality.qp_1, qp1) || !SameFloat(quality.qp_2, qp2) || !SameFloat(quality.qp_3, qp3))) return Reject();
                if ((currentItemValue != null && !currentItemValue.IsCurrent()) ||
                    (durabilityItemValue != null && !durabilityItemValue.IsCurrent())) return Reject();
                for (int i = 0; i < queueItems.Length; i++)
                {
                    var item = queueItems[i];
                    var value = queueValues[i];
                    if (!ReferenceEquals(queue[i], item) || !SameString(item.id, value.Id) || item.n != value.N ||
                        item.infinite != value.Infinite || item.is_gratitude_points_craft != value.IsGratitudePointsCraft) return Reject();
                }
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        private sealed class ItemValue
        {
            private readonly Item item;
            private readonly GameRes parameters;
            internal readonly string Id;
            internal readonly float Durability;

            internal ItemValue(Item item)
            {
                this.item = item;
                Id = item.id;
                parameters = ItemParams.GetValue(item) as GameRes;
                if (parameters == null) throw new InvalidOperationException("Visible craft item parameters are missing.");
                if (!Ownership.NativeCraftStateBoundary.TryValidateItemShape(item, parameters))
                    throw new InvalidOperationException("Visible craft item has unclassified fields.");
                Durability = (float)ParamsDurability.GetValue(parameters);
            }

            internal bool IsCurrent() => CraftSnapshot.EnsureRecordTypeCoverage() && SameString(item.id, Id) &&
                ReferenceEquals(ItemParams.GetValue(item), parameters) &&
                SameFloat((float)ParamsDurability.GetValue(parameters), Durability);
        }

        private bool Reject() { invalid = true; return false; }
        private static bool SameString(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }

        private static bool SameFloat(float left, float right) =>
            new FloatBits { Value = left }.Bits == new FloatBits { Value = right }.Bits;

        private static FieldInfo Field(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }

        private static void RequireFields()
        {
            if (WgoData == null || ItemParams == null || ParamsProgress == null || ParamsDurability == null ||
                Enabled == null || CraftOwner == null || CurrentItem == null || DurabilityItem == null ||
                QualityResult == null || QualityId == null || LastId == null || LastId2 == null ||
                LastSlot == null || WorkerPaused == null)
                throw new InvalidOperationException("Native craft capture fields are unavailable.");
        }
    }
}
