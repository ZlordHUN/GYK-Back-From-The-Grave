using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded, direct-reference isolation for sparse in-place durability writes.
    /// A changed GameRes may be observed by several Items in its own station,
    /// but not by another resolved row, including skipped or disabled rows.
    /// This does not traverse nested inventories or prove global item custody.
    /// </summary>
    internal sealed class CraftDurabilityIsolation
    {
        internal const int MaxDirectItemObservations = 131072;
        private static readonly FieldInfo WgoData = Field(typeof(WorldGameObject), "_data");
        private static readonly FieldInfo CraftOwner = Field(typeof(CraftComponent), "_wgo");
        private static readonly FieldInfo CurrentItem = Field(typeof(CraftComponent), "_current_item");
        private static readonly FieldInfo DurabilityItem = Field(typeof(CraftComponent), "_dur_item");
        private static readonly FieldInfo ConsumedItems = Field(typeof(CraftComponent), "_cur_craft_items_used");
        private static readonly FieldInfo ItemParams = Field(typeof(Item), "_params");

        private readonly Row[] rows;
        private readonly CraftNativePreservation[] plans;
        private readonly bool[] transitioned;
        private readonly Dictionary<GameRes, int> changedOwners =
            new Dictionary<GameRes, int>(ReferenceComparer<GameRes>.Instance);
        private int observationCount;
        private int activeRow = -1;
        private bool invalid;

        private CraftDurabilityIsolation(WorldGameObject[] targets, CraftComponent[] crafts,
            CraftNativePreservation[] plans)
        {
            if (WgoData == null || CraftOwner == null || CurrentItem == null ||
                DurabilityItem == null || ConsumedItems == null || ItemParams == null ||
                targets == null || crafts == null || plans == null || targets.Length == 0 ||
                targets.Length > CraftSnapshotCodec.MaxEntries || targets.Length != crafts.Length ||
                targets.Length != plans.Length)
                throw new InvalidOperationException("Craft durability isolation inputs are unavailable.");
            this.plans = (CraftNativePreservation[])plans.Clone();
            rows = new Row[targets.Length];
            transitioned = new bool[targets.Length];
            var targetSet = new HashSet<WorldGameObject>(ReferenceComparer<WorldGameObject>.Instance);
            var craftSet = new HashSet<CraftComponent>(ReferenceComparer<CraftComponent>.Instance);
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] == null || crafts[i] == null || !targetSet.Add(targets[i]) || !craftSet.Add(crafts[i]))
                    throw new InvalidOperationException("Craft durability isolation rows are not unique.");
                var plan = this.plans[i];
                if (plan == null) continue;
                if (!plan.MatchesTarget(targets[i], crafts[i]) ||
                    !plan.TryGetChangedDurabilityStorage(out var current, out var tool) ||
                    !AddChangedOwner(current, i) || !AddChangedOwner(tool, i))
                    throw new InvalidOperationException("Craft durability plans have conflicting storage.");
            }
            for (int i = 0; i < targets.Length; i++)
            {
                var row = new Row(targets[i], crafts[i], MaxDirectItemObservations - observationCount);
                if (!row.IsIsolated(changedOwners, i))
                    throw new InvalidOperationException("Changed craft durability is shared by another resolved row.");
                rows[i] = row;
                observationCount += row.ObservationCount;
            }
        }

        internal static bool TryCapture(WorldGameObject[] targets, CraftComponent[] crafts,
            CraftNativePreservation[] plans, out CraftDurabilityIsolation proof)
        {
            proof = null;
            try
            {
                var candidate = new CraftDurabilityIsolation(targets, crafts, plans);
                if (!candidate.IsCurrent()) return false;
                proof = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Allow one non-preserved row's intentional native reconstruction. The
        /// live row is still scanned for forbidden aliases around every callback.
        /// Other rows retain their original or already-applied reference graph.
        /// </summary>
        internal bool BeginNativeApply(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= rows.Length || activeRow >= 0 || plans[rowIndex] != null ||
                transitioned[rowIndex] || !IsCurrent()) return Reject();
            activeRow = rowIndex;
            return true;
        }

        internal bool EndNativeApply(int rowIndex)
        {
            if (activeRow != rowIndex || rowIndex < 0 || rowIndex >= rows.Length || !IsCurrent()) return Reject();
            try
            {
                var previous = rows[rowIndex];
                int remaining = MaxDirectItemObservations - observationCount + previous.ObservationCount;
                var applied = new Row(previous.Target, previous.Craft, remaining);
                if (!applied.IsCurrent() || !applied.IsIsolated(changedOwners, rowIndex)) return Reject();
                rows[rowIndex] = applied;
                observationCount += applied.ObservationCount - previous.ObservationCount;
                transitioned[rowIndex] = true;
                activeRow = -1;
                return IsCurrent();
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>Passive reference-only proof. An observed failure is terminal.</summary>
        internal bool IsCurrent()
        {
            if (invalid) return false;
            try
            {
                for (int i = 0; i < rows.Length; i++)
                {
                    var row = rows[i];
                    if (plans[i] != null && !plans[i].MatchesTarget(row.Target, row.Craft)) return Reject();
                    if (i == activeRow)
                    {
                        int remaining = MaxDirectItemObservations - observationCount + row.ObservationCount;
                        if (!row.ObserveMutable(changedOwners, i, remaining)) return Reject();
                    }
                    else if (!row.IsCurrent()) return Reject();
                }
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        private bool AddChangedOwner(GameRes parameters, int row)
        {
            if (parameters == null) return true;
            if (changedOwners.TryGetValue(parameters, out int previous)) return previous == row;
            changedOwners.Add(parameters, row);
            return true;
        }

        private bool Reject() { invalid = true; return false; }

        private sealed class Row
        {
            internal readonly WorldGameObject Target;
            internal readonly CraftComponent Craft;
            private readonly ItemLink data, current, tool;
            private readonly List<Item> consumed;
            private readonly ItemLink[] consumedItems;
            internal int ObservationCount => 3 + consumedItems.Length;

            internal Row(WorldGameObject target, CraftComponent craft, int remaining)
            {
                Target = target; Craft = craft;
                if (!HasOwner()) throw new InvalidOperationException("Craft durability row owner changed.");
                data = new ItemLink(WgoData.GetValue(target) as Item);
                current = new ItemLink(CurrentItem.GetValue(craft) as Item);
                tool = new ItemLink(DurabilityItem.GetValue(craft) as Item);
                consumed = ConsumedItems.GetValue(craft) as List<Item>;
                int count = consumed == null ? 0 : consumed.Count;
                if (count > CraftNativePreservation.MaxConsumedItems || 3 + count > remaining)
                    throw new InvalidOperationException("Craft durability direct-reference graph exceeds its bound.");
                consumedItems = new ItemLink[count];
                for (int i = 0; i < count; i++) consumedItems[i] = new ItemLink(consumed[i]);
            }

            internal bool IsCurrent()
            {
                if (!HasOwner() || !ReferenceEquals(WgoData.GetValue(Target), data.Item) ||
                    !ReferenceEquals(CurrentItem.GetValue(Craft), current.Item) ||
                    !ReferenceEquals(DurabilityItem.GetValue(Craft), tool.Item) ||
                    !ReferenceEquals(ConsumedItems.GetValue(Craft), consumed) ||
                    (consumed == null ? 0 : consumed.Count) != consumedItems.Length ||
                    !data.IsCurrent() || !current.IsCurrent() || !tool.IsCurrent()) return false;
                for (int i = 0; i < consumedItems.Length; i++)
                    if (!ReferenceEquals(consumed[i], consumedItems[i].Item) || !consumedItems[i].IsCurrent()) return false;
                return true;
            }

            internal bool IsIsolated(Dictionary<GameRes, int> changed, int row)
            {
                if (!data.IsIsolated(changed, row) || !current.IsIsolated(changed, row) || !tool.IsIsolated(changed, row))
                    return false;
                for (int i = 0; i < consumedItems.Length; i++)
                    if (!consumedItems[i].IsIsolated(changed, row)) return false;
                return true;
            }

            internal bool ObserveMutable(Dictionary<GameRes, int> changed, int row, int remaining)
            {
                if (!HasOwner()) return false;
                var liveData = new ItemLink(WgoData.GetValue(Target) as Item);
                var liveCurrent = new ItemLink(CurrentItem.GetValue(Craft) as Item);
                var liveTool = new ItemLink(DurabilityItem.GetValue(Craft) as Item);
                var liveConsumed = ConsumedItems.GetValue(Craft) as List<Item>;
                int count = liveConsumed == null ? 0 : liveConsumed.Count;
                if (count > CraftNativePreservation.MaxConsumedItems || count + 3 > remaining ||
                    !liveData.IsIsolated(changed, row) || !liveCurrent.IsIsolated(changed, row) ||
                    !liveTool.IsIsolated(changed, row)) return false;
                for (int i = 0; i < count; i++)
                    if (!new ItemLink(liveConsumed[i]).IsIsolated(changed, row)) return false;
                return HasOwner() && ReferenceEquals(WgoData.GetValue(Target), liveData.Item) &&
                    ReferenceEquals(CurrentItem.GetValue(Craft), liveCurrent.Item) &&
                    ReferenceEquals(DurabilityItem.GetValue(Craft), liveTool.Item) &&
                    ReferenceEquals(ConsumedItems.GetValue(Craft), liveConsumed) &&
                    (liveConsumed == null ? 0 : liveConsumed.Count) == count &&
                    liveData.IsCurrent() && liveCurrent.IsCurrent() && liveTool.IsCurrent();
            }

            private bool HasOwner() => Target != null && Craft != null && ReferenceEquals(CraftOwner.GetValue(Craft), Target);
        }

        private struct ItemLink
        {
            internal readonly Item Item;
            private readonly GameRes parameters;

            internal ItemLink(Item item)
            {
                Item = item;
                // Hidden/null parameter stores are legal observations; they can
                // never alias a non-null visible storage selected for writing.
                parameters = item == null ? null : ItemParams.GetValue(item) as GameRes;
            }

            internal bool IsCurrent() => Item == null || ReferenceEquals(ItemParams.GetValue(Item), parameters);
            internal bool IsIsolated(Dictionary<GameRes, int> changed, int row) =>
                parameters == null || !changed.TryGetValue(parameters, out int owner) || owner == row;
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) => RuntimeHelpers.GetHashCode(value);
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
