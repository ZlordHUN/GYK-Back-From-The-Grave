using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Passive identity proof for a sparse update that does not deserialize a
    /// craft. The v4 capture/readback separately proves represented values. This
    /// retains existing item/custody identities and either the original queue
    /// or its exact detached successor, not deep consumed-item contents or a
    /// complete transferable crafting baseline.
    /// </summary>
    internal sealed class CraftNativePreservation
    {
        internal const int MaxConsumedItems = 8192;
        private static readonly FieldInfo CraftOwner = Field(typeof(CraftComponent), "_wgo");
        private static readonly FieldInfo CurrentItem = Field(typeof(CraftComponent), "_current_item");
        private static readonly FieldInfo DurabilityItem = Field(typeof(CraftComponent), "_dur_item");
        private static readonly FieldInfo QualityResult = Field(typeof(CraftComponent), "_multiquality_craft_result");
        private static readonly FieldInfo ConsumedItems = Field(typeof(CraftComponent), "_cur_craft_items_used");
        private static readonly FieldInfo ItemParams = Field(typeof(Item), "_params");
        private static readonly FieldInfo ParamsDurability = Field(typeof(GameRes), "_durability");

        private readonly WorldGameObject wgo;
        private readonly CraftComponent craft;
        private readonly CraftDefinition currentCraft;
        private readonly Item currentItem, durabilityItem;
        private readonly CraftDefinition.MultiqualityCraftResult quality;
        private readonly QueueState queue;
        private QueueState preparedQueue;
        private readonly List<Item> consumed;
        private readonly Item[] consumedItems;
        private DurabilitySlot currentDurability, toolDurability;
        private bool durabilityPrepared, durabilityApplied;
        private bool queuePrepared, queueApplied;
        private bool invalid;

        internal bool HasDurabilityChanges => durabilityPrepared &&
            ((currentDurability != null && currentDurability.Changed) ||
             (toolDurability != null && toolDurability.Changed));
        internal bool HasQueueChanges => queuePrepared && preparedQueue != null;
        internal bool HasRichItemCustody => currentItem != null || durabilityItem != null || consumedItems.Length != 0;

        private CraftNativePreservation(WorldGameObject wgo, CraftComponent craft)
        {
            if (CraftOwner == null || CurrentItem == null || DurabilityItem == null ||
                QualityResult == null || ConsumedItems == null)
                throw new InvalidOperationException("Native craft preservation fields are unavailable.");
            if (wgo == null || craft == null || !ReferenceEquals(CraftOwner.GetValue(craft), wgo))
                throw new InvalidOperationException("Native craft preservation owner is unavailable.");
            this.wgo = wgo;
            this.craft = craft;
            currentCraft = craft.current_craft;
            currentItem = CurrentItem.GetValue(craft) as Item;
            durabilityItem = DurabilityItem.GetValue(craft) as Item;
            quality = QualityResult.GetValue(craft) as CraftDefinition.MultiqualityCraftResult;
            var nativeQueue = craft.craft_queue;
            consumed = ConsumedItems.GetValue(craft) as List<Item>;
            if ((nativeQueue == null ? 0 : nativeQueue.Count) > CraftSnapshotCodec.MaxQueueItems ||
                (consumed == null ? 0 : consumed.Count) > MaxConsumedItems)
                throw new InvalidOperationException("Native craft preservation lists exceed their bounds.");
            // Items are retained only by reference; queue records use raw fields.
            // Reading Item properties, serializing or cloning here could
            // initialize native data and lose existing custody.
            queue = new QueueState(nativeQueue);
            consumedItems = consumed == null ? new Item[0] : consumed.ToArray();
        }

        internal static bool TryCapture(WorldGameObject wgo, CraftComponent craft,
            out CraftNativePreservation proof)
        {
            return TryCapture(wgo, craft, out proof, out _);
        }

        /// <summary>As the other overload, naming why the station could not be pinned.</summary>
        internal static bool TryCapture(WorldGameObject wgo, CraftComponent craft,
            out CraftNativePreservation proof, out string failure)
        {
            proof = null;
            failure = null;
            try
            {
                var candidate = new CraftNativePreservation(wgo, craft);
                if (!candidate.IsCurrent())
                {
                    failure = "its preserved state changed while it was read";
                    return false;
                }
                proof = candidate;
                return true;
            }
            catch (Exception ex)
            {
                failure = "preservation " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// An empty serialized ID must not hide a present native Item that normal
        /// deserialization would remove. Disabled records never deserialize items.
        /// </summary>
        internal bool MatchesItemPresence(CraftSync.CraftStateEntry entry)
        {
            if (entry == null || !IsCurrent()) return false;
            if (!entry.Available) return true;
            return string.IsNullOrEmpty(entry.CurItemId) == (currentItem == null) &&
                string.IsNullOrEmpty(entry.DurItemId) == (durabilityItem == null);
        }

        /// <summary>
        /// Stage only the pending list of an unchanged active craft. Fresh rows
        /// also discard each native row's lazy definition cache without mutating
        /// another station that happens to share the old list or row objects.
        /// The caller has already validated definitions and all other v4 fields.
        /// </summary>
        internal bool TryPrepareQueue(CraftSync.CraftStateEntry entry)
        {
            if (queuePrepared || entry == null || !IsCurrent()) return Reject();
            try
            {
                // Disabled native serialization hides its queue, and native
                // deserialization returns without touching that hidden list.
                if (entry.Available && !queue.Matches(entry.Queue))
                {
                    if (!entry.IsCrafting || !craft.is_crafting || currentCraft == null ||
                        string.IsNullOrEmpty(currentCraft.id) ||
                        !string.Equals(currentCraft.id, entry.CurrentCraftId, StringComparison.Ordinal)) return Reject();
                    var incoming = entry.Queue;
                    int count = incoming == null ? 0 : incoming.Count;
                    if (count > CraftSnapshotCodec.MaxQueueItems) return Reject();
                    var replacement = new List<CraftComponent.CraftQueueItem>(count);
                    for (int i = 0; i < count; i++)
                    {
                        var item = incoming[i];
                        if (item == null || string.IsNullOrEmpty(item.Id)) return Reject();
                        replacement.Add(new CraftComponent.CraftQueueItem
                        {
                            id = item.Id, n = item.N, infinite = item.Infinite,
                            is_gratitude_points_craft = item.IsGratitudePointsCraft
                        });
                    }
                    preparedQueue = new QueueState(replacement);
                }
                queuePrepared = true;
                return IsCurrent();
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>
        /// One callback-free reference swap, never EnqueueCraft/TryStart/Cancel.
        /// The successor becomes this proof's pinned queue before callbacks can
        /// run; an equal queue keeps its exact existing list and row identities.
        /// </summary>
        internal bool TryApplyQueue()
        {
            if (!queuePrepared || queueApplied || !IsCurrent()) return Reject();
            queueApplied = true;
            if (preparedQueue != null) craft.craft_queue = preparedQueue.List;
            return IsCurrent();
        }

        /// <summary>
        /// Prepare both visible durability writes before either can take effect.
        /// Native Item.durability clamps onto its existing GameRes storage; no
        /// Item getter, constructor or callback is needed to reproduce that write.
        /// </summary>
        internal bool TryPrepareDurability(CraftSync.CraftStateEntry entry)
        {
            if (durabilityPrepared || !MatchesItemPresence(entry)) return Reject();
            try
            {
                if (entry.Available)
                {
                    if (ItemParams == null || ParamsDurability == null ||
                        ParamsDurability.FieldType != typeof(float) || ParamsDurability.IsInitOnly) return Reject();
                    if (currentItem != null) currentDurability = new DurabilitySlot(currentItem, entry.CurItemDur);
                    if (durabilityItem != null) toolDurability = new DurabilitySlot(durabilityItem, entry.DurItemDur);
                    if (currentDurability != null && toolDurability != null &&
                        ReferenceEquals(currentDurability.Parameters, toolDurability.Parameters) &&
                        !SameFloat(currentDurability.Desired, toolDurability.Desired)) return Reject();
                }
                durabilityPrepared = true;
                return IsCurrent() && OriginalDurabilityIsCurrent();
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>
        /// Callback-free, one-use write. Check the complete original pair before
        /// changing a field; shared agreeing storage is written at most once.
        /// The caller immediately captures and guards the complete v4 readback.
        /// </summary>
        internal bool TryApplyDurability()
        {
            if (!durabilityPrepared || durabilityApplied || !IsCurrent()) return Reject();
            try
            {
                if (!OriginalDurabilityIsCurrent()) return false;
                durabilityApplied = true;
                if (currentDurability != null && currentDurability.Changed)
                    ParamsDurability.SetValue(currentDurability.Parameters, currentDurability.Desired);
                if (toolDurability != null && toolDurability.Changed &&
                    (currentDurability == null || !ReferenceEquals(toolDurability.Parameters, currentDurability.Parameters)))
                    ParamsDurability.SetValue(toolDurability.Parameters, toolDurability.Desired);
                return IsCurrent() &&
                    ((currentDurability == null || currentDurability.HasValue(currentDurability.Desired)) &&
                     (toolDurability == null || toolDurability.HasValue(toolDurability.Desired)) || Reject());
            }
            catch (Exception) { return Reject(); }
        }

        internal bool MatchesTarget(WorldGameObject target, CraftComponent component) =>
            ReferenceEquals(wgo, target) && ReferenceEquals(craft, component) && IsCurrent();

        internal Item[] CopyRetainedItems()
        {
            if (!IsCurrent()) return null;
            var result = new List<Item>(consumedItems.Length + 2);
            AddUnique(result, currentItem);
            AddUnique(result, durabilityItem);
            for (int i = 0; i < consumedItems.Length; i++) AddUnique(result, consumedItems[i]);
            return result.ToArray();
        }

        private static void AddUnique(List<Item> items, Item candidate)
        {
            if (candidate == null) return;
            for (int i = 0; i < items.Count; i++)
                if (ReferenceEquals(items[i], candidate)) return;
            items.Add(candidate);
        }

        internal bool TryGetChangedDurabilityStorage(out GameRes current, out GameRes tool)
        {
            current = null; tool = null;
            if (!durabilityPrepared || !IsCurrent()) return false;
            if (currentDurability != null && currentDurability.Changed) current = currentDurability.Parameters;
            if (toolDurability != null && toolDurability.Changed) tool = toolDurability.Parameters;
            return true;
        }

        private bool OriginalDurabilityIsCurrent() =>
            ((currentDurability == null || currentDurability.HasValue(currentDurability.Original)) &&
             (toolDurability == null || toolDurability.HasValue(toolDurability.Original))) || Reject();

        /// <summary>Any observed replacement, reordering or exception is terminal.</summary>
        internal bool IsCurrent()
        {
            if (invalid) return false;
            try
            {
                if (wgo == null || craft == null || !ReferenceEquals(CraftOwner.GetValue(craft), wgo) ||
                    !ReferenceEquals(craft.current_craft, currentCraft) ||
                    !ReferenceEquals(CurrentItem.GetValue(craft), currentItem) ||
                    !ReferenceEquals(DurabilityItem.GetValue(craft), durabilityItem) ||
                    !ReferenceEquals(QualityResult.GetValue(craft), quality) ||
                    !(queueApplied && preparedQueue != null ? preparedQueue : queue).IsCurrent(craft.craft_queue) ||
                    !ReferenceEquals(ConsumedItems.GetValue(craft), consumed) ||
                    (consumed == null ? 0 : consumed.Count) != consumedItems.Length) return Reject();
                for (int i = 0; i < consumedItems.Length; i++)
                    if (!ReferenceEquals(consumed[i], consumedItems[i])) return Reject();
                // The pre-write and applied v4 captures pin durability values.
                // This longer-lived identity proof must survive our own writes.
                if ((currentDurability != null && !currentDurability.IsCurrent()) ||
                    (toolDurability != null && !toolDurability.IsCurrent())) return Reject();
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        private bool Reject() { invalid = true; return false; }

        private sealed class QueueState
        {
            internal readonly List<CraftComponent.CraftQueueItem> List;
            private readonly CraftComponent.CraftQueueItem[] items;
            private readonly CraftSync.CraftQueueEntry[] values;

            internal QueueState(List<CraftComponent.CraftQueueItem> list)
            {
                List = list;
                items = list == null ? new CraftComponent.CraftQueueItem[0] : list.ToArray();
                values = new CraftSync.CraftQueueEntry[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    // Hidden disabled queues may contain null records. Preserve
                    // them without evaluating or repairing native state.
                    if (item == null) continue;
                    values[i] = new CraftSync.CraftQueueEntry
                    { Id = item.id, N = item.n, Infinite = item.infinite,
                      IsGratitudePointsCraft = item.is_gratitude_points_craft };
                }
            }

            internal bool IsCurrent(List<CraftComponent.CraftQueueItem> current)
            {
                if (!ReferenceEquals(current, List) || (current == null ? 0 : current.Count) != items.Length)
                    return false;
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i]; var value = values[i];
                    if (!ReferenceEquals(current[i], item)) return false;
                    if (item != null && (!string.Equals(item.id, value.Id, StringComparison.Ordinal) ||
                        item.n != value.N || item.infinite != value.Infinite ||
                        item.is_gratitude_points_craft != value.IsGratitudePointsCraft)) return false;
                }
                return true;
            }

            internal bool Matches(List<CraftSync.CraftQueueEntry> incoming)
            {
                if ((incoming == null ? 0 : incoming.Count) != values.Length) return false;
                for (int i = 0; i < values.Length; i++)
                {
                    var left = values[i]; var right = incoming[i];
                    if (left == null || right == null ||
                        !string.Equals(left.Id ?? "", right.Id ?? "", StringComparison.Ordinal) ||
                        left.N != right.N || left.Infinite != right.Infinite ||
                        left.IsGratitudePointsCraft != right.IsGratitudePointsCraft) return false;
                }
                return true;
            }
        }

        private sealed class DurabilitySlot
        {
            private readonly Item item;
            internal readonly GameRes Parameters;
            internal readonly float Original, Desired;
            internal bool Changed => !SameFloat(Original, Desired);

            internal DurabilitySlot(Item item, float incoming)
            {
                this.item = item;
                Parameters = ItemParams.GetValue(item) as GameRes;
                if (Parameters == null || !Finite(incoming))
                    throw new InvalidOperationException("Visible craft item durability storage is unavailable.");
                Original = (float)ParamsDurability.GetValue(Parameters);
                if (!Finite(Original)) throw new InvalidOperationException("Native craft item durability is not finite.");
                Desired = incoming < 0f ? 0f : incoming > 1f ? 1f : incoming;
            }

            internal bool IsCurrent() => ReferenceEquals(ItemParams.GetValue(item), Parameters);
            internal bool HasValue(float expected) => IsCurrent() &&
                SameFloat((float)ParamsDurability.GetValue(Parameters), expected);
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool SameFloat(float left, float right) => Finite(left) && Finite(right) &&
            new FloatBits { Value = left }.Bits == new FloatBits { Value = right }.Bits;

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] internal float Value;
            [FieldOffset(0)] internal int Bits;
        }

        private static FieldInfo Field(Type type, string name)
        {
            for (; type != null; type = type.BaseType)
            {
                var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            return null;
        }
    }
}
