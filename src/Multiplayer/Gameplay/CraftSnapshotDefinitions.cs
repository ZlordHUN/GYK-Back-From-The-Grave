using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Read-only definition preflight for decoded sparse craft batches. No items,
    /// crafts or native caches are created here. This proves the referenced
    /// catalog facts, not that later native deserialization is callback-free.
    /// </summary>
    internal sealed class CraftSnapshotDefinitions
    {
        internal const int MaxDefinitionRecords = 131072;
        private static readonly FieldInfo BalanceInstance = typeof(GameBalance).GetField(
            "_instance", BindingFlags.Static | BindingFlags.NonPublic);

        private readonly GameBalance balance;
        private readonly Catalog<CraftDefinition> crafts;
        private readonly Catalog<ObjectCraftDefinition> objectCrafts;
        private readonly Catalog<ItemDefinition> items;
        private bool invalid;
        private bool preparing;

        private CraftSnapshotDefinitions(GameBalance owner)
        {
            balance = owner;
            List<CraftDefinition> craftList = balance.craft_data;
            List<ObjectCraftDefinition> objectCraftList = balance.craft_obj_data;
            List<ItemDefinition> itemList = balance.items_data;
            if (craftList == null || objectCraftList == null || itemList == null ||
                (long)craftList.Count + objectCraftList.Count + itemList.Count > MaxDefinitionRecords)
                throw new InvalidOperationException("Craft definition catalogs are absent or exceed their bound.");
            crafts = new Catalog<CraftDefinition>(craftList);
            objectCrafts = new Catalog<ObjectCraftDefinition>(objectCraftList);
            items = new Catalog<ItemDefinition>(itemList);
        }

        public static bool TryCapture(out CraftSnapshotDefinitions definitions)
        {
            definitions = null;
            try
            {
                // GameBalance.me may load assets and initialize native caches.
                // Only an already loaded native owner is eligible for preflight.
                if (BalanceInstance == null) return false;
                var balance = BalanceInstance.GetValue(null) as GameBalance;
                if (balance == null) return false;
                var candidate = new CraftSnapshotDefinitions(balance);
                if (!candidate.IsCurrent()) return false;
                definitions = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Preflight only fields the available native craft path resolves.
        /// History and multiquality IDs remain stored strings; unavailable
        /// records do not deserialize current crafts, queues or items.
        /// </summary>
        public bool TryPrepare(CraftSync.CraftStateEntry entry, Func<bool> stillCurrent)
        {
            if (invalid || preparing) { invalid = true; return false; }
            preparing = true;
            try
            {
                if (entry == null) return Reject();
                if (!entry.Available)
                    return Check(() => !entry.Available && stillCurrent != null && stillCurrent() && !entry.Available);

                // Freeze the requested identities before callback-capable lookups.
                string currentId = entry.CurrentCraftId;
                string currentItemId = entry.CurItemId;
                string durabilityItemId = entry.DurItemId;
                var queue = entry.Queue;
                int queueCount = queue == null ? 0 : queue.Count;
                if (queueCount > CraftSnapshotCodec.MaxQueueItems) return Reject();
                var queueItems = new CraftSync.CraftQueueEntry[queueCount];
                var queueIds = new string[queueCount];
                for (int i = 0; i < queueCount; i++)
                {
                    var item = queue[i];
                    if (item == null || string.IsNullOrEmpty(item.Id)) return Reject();
                    queueItems[i] = item;
                    queueIds[i] = item.Id;
                }

                Func<bool> entryCurrent = () => entry.Available &&
                    string.Equals(entry.CurrentCraftId, currentId, StringComparison.Ordinal) &&
                    string.Equals(entry.CurItemId, currentItemId, StringComparison.Ordinal) &&
                    string.Equals(entry.DurItemId, durabilityItemId, StringComparison.Ordinal) &&
                    QueueMatches(entry.Queue, queue, queueItems, queueIds);
                Func<bool> valid = () => entryCurrent() && stillCurrent != null && stillCurrent() && entryCurrent();
                if (!Check(valid)) return false;

                if (!string.IsNullOrEmpty(currentId))
                {
                    if (!TryLookup(crafts, currentId, valid, out CraftDefinition definition)) return false;
                    if (definition == null &&
                        (!TryLookup(objectCrafts, currentId, valid, out ObjectCraftDefinition fallback) || fallback == null))
                        return Reject();
                }
                for (int i = 0; i < queueIds.Length; i++)
                {
                    if (!TryLookup(crafts, queueIds[i], valid, out CraftDefinition definition) || definition == null)
                        return Reject();
                }
                if (!TryPrepareItem(currentItemId, valid) || !TryPrepareItem(durabilityItemId, valid)) return false;
                return Check(valid);
            }
            catch (Exception) { return Reject(); }
            finally { preparing = false; }
        }

        /// <summary>Passive exact owner/list/reference/ID proof. Observed failure is terminal.</summary>
        public bool IsCurrent()
        {
            if (invalid) return false;
            try
            {
                if (balance == null || BalanceInstance == null ||
                    !ReferenceEquals(BalanceInstance.GetValue(null), balance) ||
                    !crafts.IsCurrent(balance.craft_data) ||
                    !objectCrafts.IsCurrent(balance.craft_obj_data) ||
                    !items.IsCurrent(balance.items_data)) return Reject();
                return true;
            }
            catch (Exception) { return Reject(); }
        }

        /// <summary>
        /// Read only a current definition already checked by TryPrepare, using
        /// native normal-craft then object-craft precedence. No native lookup or
        /// cache initialization occurs here; an unprepared ID simply fails.
        /// </summary>
        internal bool TryGetPreparedCurrentCraft(string id, out CraftDefinition definition)
        {
            definition = null;
            if (!IsCurrent()) return false;
            if (string.IsNullOrEmpty(id)) return true;
            if (!crafts.Checked.TryGetValue(id, out CraftDefinition current)) return false;
            if (current == null)
            {
                if (!objectCrafts.Checked.TryGetValue(id, out ObjectCraftDefinition fallback) || fallback == null)
                    return false;
                current = fallback;
            }
            // IsCurrent pins the catalog owner, list contents and exact IDs;
            // Checked entries were admitted only after exact reference checking.
            if (!IsCurrent()) return false;
            definition = current;
            return true;
        }

        private bool TryPrepareItem(string id, Func<bool> stillCurrent)
        {
            // Item's constructor intentionally has no definition for these sentinels.
            if (string.IsNullOrEmpty(id) || id == "empty" || id == "_empty_") return true;
            return TryLookup(items, id, stillCurrent, out ItemDefinition definition) &&
                (definition != null || Reject());
        }

        private bool TryLookup<T>(Catalog<T> catalog, string id, Func<bool> stillCurrent, out T definition)
            where T : BalanceBaseObject
        {
            definition = null;
            if (catalog.IsAmbiguous(id)) return Reject();
            // Repeated IDs need no second native call. Every entry still ends
            // with the complete passive catalog and caller proof.
            if (catalog.Checked.TryGetValue(id, out definition)) return true;
            if (!Check(stillCurrent)) return false;
            T result = balance.GetDataOrNull<T>(id);
            // Observe native changes before another caller callback could hide them.
            if (!IsCurrent() || !catalog.Matches(id, result) || !Check(stillCurrent)) return Reject();
            catalog.Checked.Add(id, result);
            definition = result;
            return true;
        }

        private bool Check(Func<bool> stillCurrent)
        {
            if (!IsCurrent() || stillCurrent == null) return Reject();
            try
            {
                if (!stillCurrent()) return Reject();
                return IsCurrent();
            }
            catch (Exception) { return Reject(); }
        }

        private bool Reject() { invalid = true; return false; }

        private static bool QueueMatches(List<CraftSync.CraftQueueEntry> current,
            List<CraftSync.CraftQueueEntry> captured, CraftSync.CraftQueueEntry[] entries, string[] ids)
        {
            if (!ReferenceEquals(current, captured) || (current == null ? 0 : current.Count) != entries.Length) return false;
            for (int i = 0; i < entries.Length; i++)
                if (!ReferenceEquals(current[i], entries[i]) ||
                    !string.Equals(entries[i].Id, ids[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private sealed class Catalog<T> where T : BalanceBaseObject
        {
            private readonly List<T> source;
            private readonly T[] entries;
            private readonly string[] ids;
            private readonly Dictionary<string, T> byId = new Dictionary<string, T>(StringComparer.Ordinal);
            private readonly HashSet<string> ambiguous = new HashSet<string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, T> Checked = new Dictionary<string, T>(StringComparer.Ordinal);

            internal Catalog(List<T> source)
            {
                this.source = source;
                entries = source.ToArray();
                ids = new string[entries.Length];
                for (int i = 0; i < entries.Length; i++)
                {
                    T entry = entries[i];
                    ids[i] = entry == null ? null : entry.id;
                    // Unrelated incomplete catalog records do not make a used,
                    // uniquely resolved definition ambiguous. Their raw identity
                    // and null/empty ID are still retained by the passive proof.
                    if (string.IsNullOrEmpty(ids[i])) continue;
                    if (byId.TryGetValue(ids[i], out T previous))
                    {
                        if (!ReferenceEquals(previous, entry)) ambiguous.Add(ids[i]);
                    }
                    else byId.Add(ids[i], entry);
                }
            }

            internal bool IsAmbiguous(string id) { return ambiguous.Contains(id); }

            internal bool Matches(string id, T result)
            {
                byId.TryGetValue(id, out T expected);
                return ReferenceEquals(expected, result) &&
                    (result == null || string.Equals(result.id, id, StringComparison.Ordinal));
            }

            internal bool IsCurrent(List<T> current)
            {
                if (!ReferenceEquals(current, source) || current.Count != entries.Length) return false;
                for (int i = 0; i < entries.Length; i++)
                    if (!ReferenceEquals(current[i], entries[i]) ||
                        !string.Equals(entries[i] == null ? null : entries[i].id, ids[i], StringComparison.Ordinal)) return false;
                return true;
            }
        }
    }
}
