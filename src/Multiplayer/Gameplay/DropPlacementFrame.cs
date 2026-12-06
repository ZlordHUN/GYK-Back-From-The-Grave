using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One accepted native collection. The frame pins the actor, session, save, drop lifetime and placement target while
    /// the Harmony callbacks observe the exact AddToInventory call that CollectDrop makes.
    /// </summary>
    internal sealed class DropPlacementFrame
    {
        private const ushort MaxBagRootIndex = 4095;
        internal sealed class Insertion
        {
            internal DropPlacementFrame Frame;
            internal WorldGameObject Target;
            internal Item Item;
            internal int Before;
            internal bool Counted;
            internal bool Completed;
        }

        [ThreadStatic]
        private static DropPlacementFrame active;

        private readonly DropPlacementFrame previous;
        private readonly Func<bool> isCurrent;
        private readonly Func<bool> canRestore;
        private readonly Func<WorldGameObject, Item, bool> matchesPlacement;
        private readonly Func<WorldGameObject, bool> allowsTarget;
        private readonly Func<int> countCollector;
        private bool entered;
        private bool nativeResult;
        private bool threw;
        private bool insertionActive;
        private bool insertionCompleted;
        private bool insertionBeforeKnown;
        private bool insertionAfterKnown;
        private bool stale;
        private bool collectCountKnown;
        private bool ambiguous;
        private bool collectPostfixSeen;
        private bool campPathSuppressed;
        private bool uncertainInsertionEffects;
        private bool mayAutoUse;
        private int insertionBefore;
        private int insertionAfter;
        private int collectBefore;
        private readonly bool personal;
        private readonly bool trackEmptyBag;
        private readonly List<Item> primaryRootsBefore;
        private readonly List<Item> secondaryRootsBefore;
        private readonly Item[] primaryRootReferencesBefore;
        private readonly Item[] secondaryRootReferencesBefore;

        private DropPlacementFrame(MainGame game, GameSave save, ActorOperationSessionBinding session, object lifetime,
            DropResGameObject drop, WorldGameObject collector, Item inventory, string itemId, int value,
            bool personal, Func<bool> isCurrent, Func<bool> canRestore,
            Func<WorldGameObject, Item, bool> matchesPlacement, Func<WorldGameObject, bool> allowsTarget,
            Func<int> countCollector, bool trackEmptyBag)
        {
            Game = game;
            Save = save;
            Session = session;
            Lifetime = lifetime;
            Drop = drop;
            Collector = collector;
            Inventory = inventory;
            ItemId = itemId;
            Value = value;
            this.personal = personal;
            this.trackEmptyBag = trackEmptyBag && personal && value == 1;
            this.isCurrent = isCurrent;
            this.canRestore = canRestore;
            this.matchesPlacement = matchesPlacement;
            this.allowsTarget = allowsTarget;
            this.countCollector = countCollector;
            if (this.trackEmptyBag && inventory != null)
            {
                primaryRootsBefore = inventory.inventory;
                secondaryRootsBefore = inventory.secondary_inventory;
                primaryRootReferencesBefore = CaptureOccupiedPrimaryRootReferences(
                    primaryRootsBefore, () => IsCurrent() && IsWorldCurrent());
                secondaryRootReferencesBefore = CaptureRootReferences(secondaryRootsBefore);
                if (primaryRootReferencesBefore == null || secondaryRootReferencesBefore == null)
                    this.trackEmptyBag = false;
            }
            previous = active;
            if (personal && TryCount(countCollector, out int before))
            {
                collectBefore = before;
                collectCountKnown = true;
            }
            active = this;
        }

        internal MainGame Game { get; }
        internal GameSave Save { get; }
        internal ActorOperationSessionBinding Session { get; }
        internal object Lifetime { get; }
        internal DropResGameObject Drop { get; }
        internal WorldGameObject Collector { get; }
        internal Item Inventory { get; }
        internal string ItemId { get; }
        internal int Value { get; }
        internal bool CollectPostfixSeen => collectPostfixSeen;
        internal bool IsKnownSuppressedCampInsertion => campPathSuppressed && !stale && !ambiguous;

        internal static DropPlacementFrame Begin(MainGame game, GameSave save, ActorOperationSessionBinding session,
            object lifetime, DropResGameObject drop, WorldGameObject collector, Item inventory, string itemId, int value,
            bool personal, Func<bool> isCurrent, Func<bool> canRestore,
            Func<WorldGameObject, Item, bool> matchesPlacement, Func<WorldGameObject, bool> allowsTarget,
            Func<int> countCollector, bool trackEmptyBag = false) =>
            new DropPlacementFrame(game, save, session, lifetime, drop, collector, inventory, itemId, value,
                personal, isCurrent, canRestore, matchesPlacement, allowsTarget, countCollector,
                trackEmptyBag);

        internal static Insertion BeginInsertion(WorldGameObject target, Item item)
        {
            DropPlacementFrame frame = active;
            if (frame == null || !frame.IsCurrent() || target == null || item == null ||
                frame.matchesPlacement == null || !frame.matchesPlacement(target, item) ||
                frame.allowsTarget == null || !frame.allowsTarget(target)) return null;

            var state = new Insertion { Frame = frame, Target = target, Item = item };
            if (frame.insertionActive || frame.entered)
            {
                frame.ambiguous = true;
                return state;
            }
            frame.entered = true;
            frame.insertionActive = true;
            frame.uncertainInsertionEffects |= !frame.personal || MayHaveNonPersonalInsertionEffects(target, item);
            frame.mayAutoUse |= MayAutoUse(item);
            if (frame.personal && TryCount(() => target.data?.GetItemsCount(frame.ItemId, true) ?? -1, out int before))
            {
                state.Counted = true;
                state.Before = before;
                frame.insertionBefore = before;
                frame.insertionBeforeKnown = true;
            }
            return state;
        }

        internal static void CompleteInsertion(Insertion state, bool result, Exception exception)
        {
            if (state?.Frame == null || state.Completed) return;
            state.Completed = true;
            DropPlacementFrame frame = state.Frame;
            if (!ReferenceEquals(active, frame) || !frame.IsCurrent())
            {
                frame.stale = true;
                return;
            }
            if (!ReferenceEquals(state.Target?.data, frame.Inventory) && ReferenceEquals(state.Target, frame.Collector))
            {
                frame.stale = true;
                return;
            }
            frame.nativeResult = exception == null && result;
            frame.threw = exception != null;
            frame.insertionActive = false;
            frame.insertionCompleted = true;
            if (frame.personal)
            {
                if (state.Counted && TryCount(() => state.Target?.data?.GetItemsCount(frame.ItemId, true) ?? -1,
                        out int after))
                {
                    frame.insertionAfter = after;
                    frame.insertionAfterKnown = true;
                }
                else if (!frame.nativeResult) frame.stale = true;
            }
        }

        internal static bool SuppressCollectNotification(DropResGameObject drop, WorldGameObject player)
        {
            DropPlacementFrame frame = active;
            if (frame == null || !ReferenceEquals(frame.Drop, drop) || !ReferenceEquals(frame.Collector, player)) return false;
            frame.collectPostfixSeen = true;
            return true;
        }

        internal static void NoteCampInsertionSuppressed(WorldGameObject target, Item item)
        {
            DropPlacementFrame frame = active;
            if (frame == null || !frame.IsCurrent() || frame.ItemId != "refugee_happiness_item" ||
                target == null || target.custom_tag != "refugee_camp_progress_obj" || item == null ||
                !ReferenceEquals(item, frame.Drop?.res) || item.id != frame.ItemId || item.value != frame.Value) return;
            frame.campPathSuppressed = true;
            if (frame.entered) frame.ambiguous = true;
        }

        internal DropPlacementOutcome Decide()
        {
            if (!ReferenceEquals(active, this) || !IsCurrent()) stale = true;
            if (stale || ambiguous || campPathSuppressed)
                return DropPlacementOutcome.Unclear;
            if (entered && insertionCompleted && nativeResult && !threw)
                return DropPlacementOutcome.Placed;
            int before = collectBefore;
            int after = collectBefore;
            if (personal && (!collectCountKnown || !TryCount(countCollector, out after)))
                return DropPlacementOutcome.Unclear;
            if (entered && insertionCompleted)
            {
                before = insertionBefore;
                after = insertionAfter;
            }
            return DropPlacementPolicy.Decide(entered && insertionCompleted, nativeResult, threw,
                before, after, Value, personal, uncertainInsertionEffects || (threw && mayAutoUse));
        }

        internal bool MayRestore
        {
            get
            {
                if (stale || !IsWorldCurrent()) return false;
                // If placement cannot be proved, leave a recoverable source drop in this exact world. A custom output,
                // auto-use callback, nested insertion, or shared camp callback may already have had an effect; a rare
                // duplicate is preferable to losing the drop. The caller rechecks this pinned lifetime immediately
                // before the write. Ambiguity alone does not make the still-owned source unsafe to restore.
                return true;
            }
        }

        internal bool TryGetUnambiguousPartialCount(out int added)
        {
            added = 0;
            if (stale || ambiguous || uncertainInsertionEffects || mayAutoUse || !personal || !entered || !insertionCompleted ||
                !insertionBeforeKnown || !insertionAfterKnown || !IsCurrent() || !IsWorldCurrent()) return false;
            int delta = insertionAfter - insertionBefore;
            if (delta <= 0 || delta >= Value || !TryCount(countCollector, out int current) ||
                current != insertionAfter) return false;
            added = delta;
            return true;
        }

        internal bool TryGetNewEmptyBagRoot(
            out Item bag, out bool rootSecondary, out ushort rootIndex)
        {
            bag = null;
            rootSecondary = false;
            rootIndex = 0;
            if (!trackEmptyBag || stale || ambiguous || !personal ||
                !entered || !insertionCompleted || !nativeResult || threw ||
                !IsCurrent() || !IsWorldCurrent() ||
                !ReferenceEquals(Collector?.data, Inventory) ||
                !TryFindSingleNewPrimaryRoot(
                    primaryRootsBefore, primaryRootReferencesBefore,
                    Inventory?.inventory, out Item primary, out ushort primaryIndex) ||
                !TryFindSingleNewRoot(
                    secondaryRootsBefore, secondaryRootReferencesBefore,
                    Inventory?.secondary_inventory, out Item secondary, out ushort secondaryIndex))
                return false;

            if (primary != null && secondary != null)
                return false;
            Item candidate = primary ?? secondary;
            if (candidate == null || !DropPlacementPolicy.IsEmptyNativeBag(
                    candidate, () => IsCurrent() && IsWorldCurrent()) ||
                !string.Equals(candidate.id, ItemId, StringComparison.Ordinal) ||
                !IsCurrent() || !IsWorldCurrent())
                return false;
            bag = candidate;
            rootSecondary = secondary != null;
            rootIndex = secondary != null ? secondaryIndex : primaryIndex;
            return true;
        }

        internal void End()
        {
            if (ReferenceEquals(active, this)) active = previous;
            else stale = true;
        }

        private bool IsCurrent()
        {
            try { return isCurrent != null && isCurrent(); }
            catch (Exception) { return false; }
        }

        private bool IsWorldCurrent()
        {
            try { return canRestore != null && canRestore(); }
            catch (Exception) { return false; }
        }

        private static bool MayHaveNonPersonalInsertionEffects(WorldGameObject target, Item item)
        {
            try
            {
                if (item?.definition == null) return true;
                List<CustomItemInsertion> insertions = target?.obj_def?.custom_insertions;
                if (insertions == null) return true;
                foreach (CustomItemInsertion insertion in insertions)
                    if (insertion != null && string.Equals(insertion.item_id, item.id, StringComparison.Ordinal)) return true;
                return false;
            }
            catch (Exception) { return true; }
        }

        private static bool MayAutoUse(Item item)
        {
            try { return item?.definition == null || item.definition.can_be_used && item.definition.autouse; }
            catch (Exception) { return true; }
        }

        private static bool TryCount(Func<int> read, out int count)
        {
            count = 0;
            try
            {
                count = read != null ? read() : -1;
                return count >= 0;
            }
            catch (Exception) { return false; }
        }

        private static Item[] CaptureRootReferences(List<Item> roots)
        {
            if (roots == null) return Array.Empty<Item>();
            if (roots.Count > 1024) return null;
            var copy = new Item[roots.Count];
            for (int i = 0; i < roots.Count; i++)
            {
                copy[i] = roots[i];
                for (int previous = 0; previous < i; previous++)
                    if (ReferenceEquals(copy[previous], copy[i])) return null;
            }
            return copy;
        }

        private static Item[] CaptureOccupiedPrimaryRootReferences(
            List<Item> roots, Func<bool> isCurrent)
        {
            if (roots == null || roots.Count > 1024 ||
                !IsCurrent(isCurrent))
                return null;
            try
            {
                var occupied = new List<Item>(roots.Count);
                int count = roots.Count;
                for (int i = 0; i < count; i++)
                {
                    Item item = roots[i];
                    bool empty = item == null || item.IsEmpty();
                    if (!IsCurrent(isCurrent) || roots.Count != count ||
                        !ReferenceEquals(roots[i], item))
                        return null;
                    if (!empty)
                        occupied.Add(item);
                }
                return IsCurrent(isCurrent) ? occupied.ToArray() : null;
            }
            catch (Exception) { return null; }
        }

        private bool TryFindSingleNewPrimaryRoot(
            List<Item> beforeList,
            Item[] occupiedBefore,
            List<Item> current,
            out Item added,
            out ushort addedIndex)
        {
            added = null;
            addedIndex = 0;
            if (beforeList == null || occupiedBefore == null || current == null ||
                !ReferenceEquals(beforeList, current) ||
                current.Count != occupiedBefore.Length + 1 || current.Count > 1024 ||
                current.Count - 1 > MaxBagRootIndex || !IsCurrent() || !IsWorldCurrent())
                return false;

            for (int i = 0; i < occupiedBefore.Length; i++)
            {
                Item prior = occupiedBefore[i];
                if (!ReferenceEquals(current[i], prior) || prior == null)
                    return false;
                if (!TryReadIsEmpty(prior, out bool priorEmpty) || priorEmpty ||
                    !ReferenceEquals(current[i], prior) ||
                    !IsCurrent() || !IsWorldCurrent())
                    return false;
            }

            Item candidate = current[occupiedBefore.Length];
            if (candidate == null || !TryReadIsEmpty(candidate, out bool candidateEmpty))
                return false;
            if (candidateEmpty || !ReferenceEquals(
                    current[occupiedBefore.Length], candidate) ||
                !IsCurrent() || !IsWorldCurrent())
                return false;
            for (int i = 0; i < occupiedBefore.Length; i++)
                if (ReferenceEquals(candidate, occupiedBefore[i]))
                    return false;
            List<Item> exactCurrent = Inventory?.inventory;
            if (!ReferenceEquals(beforeList, exactCurrent) ||
                current.Count != occupiedBefore.Length + 1 ||
                !IsCurrent() || !IsWorldCurrent())
                return false;
            for (int i = 0; i < occupiedBefore.Length; i++)
                if (!ReferenceEquals(current[i], occupiedBefore[i]))
                    return false;
            if (!ReferenceEquals(
                    current[occupiedBefore.Length], candidate))
                return false;
            added = candidate;
            addedIndex = (ushort)occupiedBefore.Length;
            return true;
        }

        private static bool TryReadIsEmpty(Item item, out bool empty)
        {
            empty = true;
            try
            {
                if (item == null) return false;
                empty = item.IsEmpty();
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent != null && isCurrent(); }
            catch (Exception) { return false; }
        }

        private static bool TryFindSingleNewRoot(
            List<Item> beforeList,
            Item[] before,
            List<Item> current,
            out Item added,
            out ushort addedIndex)
        {
            added = null;
            addedIndex = 0;
            if (before == null || !ReferenceEquals(beforeList, current) ||
                (current == null && before.Length != 0) ||
                (current != null &&
                    (current.Count < before.Length || current.Count > before.Length + 1 ||
                     current.Count > 1024)))
                return false;

            var foundBefore = new bool[before.Length];
            int currentCount = current?.Count ?? 0;
            for (int i = 0; i < currentCount; i++)
            {
                Item item = current[i];
                int priorIndex = -1;
                for (int j = 0; j < before.Length; j++)
                    if (ReferenceEquals(item, before[j]))
                    {
                        priorIndex = j;
                        break;
                    }
                if (priorIndex >= 0)
                {
                    if (foundBefore[priorIndex]) return false;
                    foundBefore[priorIndex] = true;
                    continue;
                }
                if (added != null || item == null || i > MaxBagRootIndex)
                    return false;
                added = item;
                addedIndex = (ushort)i;
            }
            for (int i = 0; i < foundBefore.Length; i++)
                if (!foundBefore[i]) return false;
            return true;
        }
    }
}
