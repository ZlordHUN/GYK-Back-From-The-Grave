using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Reconcile only durable recipe-list effects. A catalogued successor wins
    /// over an earlier milestone's unlock; no item, work, permanent lock, or
    /// quest mutation is inferred. This is not a craft-completion transaction.
    /// </summary>
    internal static class StoryCraftReconciliation
    {
        private const int MaxEntries = 8192;
        private static readonly HashSet<GameSave> Active = new HashSet<GameSave>();

        // Passive scheduling hint only, never authorization. Keep the ordinary
        // no-op maintenance path out of Steam/character resolution; Apply still
        // recaptures and verifies everything before any actual list mutation.
        internal static bool NeedsReconciliation(GameSave save, string[] grants, string[] finishes)
        {
            var unlocked = save?.unlocked_crafts;
            var completed = save?.completed_one_time_crafts;
            if (unlocked == null || completed == null || unlocked.Count > MaxEntries || completed.Count > MaxEntries ||
                (grants?.Length ?? 0) > MaxEntries || (finishes?.Length ?? 0) > MaxEntries) return false;
            var rules = StoryCatalogRuntime.GetCraftSupersessions();
            foreach (var rule in rules)
                if (unlocked.Contains(rule.Key) && unlocked.Contains(rule.Value)) return true;
            foreach (string id in grants ?? new string[0])
            {
                if (string.IsNullOrEmpty(id) || unlocked.Contains(id)) continue;
                bool superseded = false;
                foreach (var rule in rules)
                    if (rule.Key == id && unlocked.Contains(rule.Value)) { superseded = true; break; }
                if (!superseded) return true;
            }
            foreach (string id in finishes ?? new string[0])
                if (!string.IsNullOrEmpty(id) && !completed.Contains(id)) return true;
            return false;
        }

        internal static int Apply(GameSave save, string[] unlockedCrafts,
            string[] completedOneTimeCrafts, Func<bool> isCurrent)
        {
            if (save == null || isCurrent == null || !Active.Add(save)) return 0;
            try
            {
                var unlocked = save.unlocked_crafts;
                var completed = save.completed_one_time_crafts;
                if (unlocked == null || completed == null || unlocked.Count > MaxEntries || completed.Count > MaxEntries ||
                    (unlockedCrafts?.Length ?? 0) > MaxEntries || (completedOneTimeCrafts?.Length ?? 0) > MaxEntries) return 0;
                var grants = (string[])(unlockedCrafts?.Clone() ?? new string[0]);
                var finishes = (string[])(completedOneTimeCrafts?.Clone() ?? new string[0]);
                var rules = StoryCatalogRuntime.GetCraftSupersessions();
                bool Current() => isCurrent() && ReferenceEquals(save.unlocked_crafts, unlocked) &&
                    ReferenceEquals(save.completed_one_time_crafts, completed) &&
                    unlocked.Count <= MaxEntries && completed.Count <= MaxEntries;
                bool Superseded(string id)
                {
                    foreach (var rule in rules)
                        if (rule.Key == id && unlocked.Contains(rule.Value)) return true;
                    return false;
                }
                if (!Current()) return 0;
                int changed = 0;
                foreach (string id in grants)
                {
                    if (!Current()) return changed;
                    if (string.IsNullOrEmpty(id) || unlocked.Contains(id) || Superseded(id)) continue;
                    if (unlocked.Count == MaxEntries) return changed;
                    save.UnlockCraft(id);
                    if (!Current()) return changed;
                    if (unlocked.Contains(id)) changed++;
                }
                foreach (string id in finishes)
                {
                    if (!Current()) return changed;
                    if (string.IsNullOrEmpty(id) || completed.Contains(id)) continue;
                    if (completed.Count == MaxEntries) return changed;
                    completed.Add(id);
                    changed++;
                }
                // A successor granted by this same batch also wins, regardless
                // of source array order. Re-evaluate evidence after callbacks.
                foreach (var rule in rules)
                {
                    if (!Current()) return changed;
                    if (!unlocked.Contains(rule.Value) || !unlocked.Contains(rule.Key)) continue;
                    save.LockCraft(rule.Key);
                    if (!Current()) return changed;
                    if (!unlocked.Contains(rule.Key)) changed++;
                }
                return changed;
            }
            finally { Active.Remove(save); }
        }
    }
}
