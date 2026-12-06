using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Closed tables of what the story itself removes, so a catalogue repair never puts it back (decision C13).
    ///
    /// Reload reconciliation can only add: it re-applies catalogue minimums and set-unions. A native script can
    /// remove a known NPC from the journal, lock a craft or take a phrase off the blacklist, and the catalogue
    /// still names the removed thing, so every repair pass would recreate it. A save that is missing one of
    /// these (damaged, or simply past the point where the story removed it) stays that way until the story
    /// touches it again. Real script writes, quest commits and host commands are not repairs: they keep the
    /// native behaviour and never consult this class.
    ///
    /// Every decision lives here (the tables, the filters and the technology test), because the repair files that
    /// call it are compiled by no portable suite; their call sites are one exact statement each. The
    /// three tables are checked against the audited producers:
    /// <c>scripts/audit-story-terminal-removals.py</c> reads the string literals below and fails when they differ
    /// from the non-test <c>FLow_RemoveNPCFromKnownNPCList</c> graphs and from the unmasked catalogue hazards of
    /// <c>Flow_LockCraft</c> and the phrase un-blacklist. Keep one literal per entry and no code in the braces.
    /// </summary>
    internal static class StoryRemovalGuard
    {
        // deactivate_refugee_camp (five refugees), ev_s_s35, npc_smiler and refugee_ev_s55_2. The test graph's own
        // two ids are deliberately absent.
        private static readonly string[] NpcIds =
        {
            "npc_euric",
            "npc_marquis_teodoro_jr",
            "npc_master_alarich",
            "npc_refugee_coffin_maker",
            "npc_refugee_cook",
            "npc_refugee_moneylender",
            "npc_refugee_tanner",
            "npc_smiler",
        };

        // Flow_LockCraft removals that a catalogue unlock would undo. The refugee build crafts are masked by
        // Flow_LockCraftList (the permanent lock list) and insert_stamp_into_table by the catalogue's own
        // craftSupersessions rule, so neither is here.
        private static readonly string[] CraftIds =
        {
            "death_emulsion",
            "pagan_amulet",
            "souls_builddesk::soul_extractor_upgrd_to_2",
        };

        // Phrases that a native script takes off the blacklist and a catalogue record would put back.
        private static readonly string[] BlacklistedPhraseIds =
        {
            "merchant_2c",
        };

        private static readonly HashSet<string> NpcSet = new HashSet<string>(NpcIds, StringComparer.Ordinal);
        private static readonly HashSet<string> CraftSet = new HashSet<string>(CraftIds, StringComparer.Ordinal);
        private static readonly HashSet<string> PhraseSet =
            new HashSet<string>(BlacklistedPhraseIds, StringComparer.Ordinal);

        /// <summary>The known NPC id, after alias resolution, is one a story script removes.</summary>
        internal static bool IsGuardedNpc(string npcId) => !string.IsNullOrEmpty(npcId) && NpcSet.Contains(npcId);

        /// <summary>A catalogue unlock of this craft would undo a native lock.</summary>
        internal static bool IsGuardedCraft(string craftId) =>
            !string.IsNullOrEmpty(craftId) && CraftSet.Contains(craftId);

        /// <summary>A catalogue blacklist entry for this phrase would undo a native un-blacklist.</summary>
        internal static bool IsGuardedBlacklistedPhrase(string phraseId) =>
            !string.IsNullOrEmpty(phraseId) && PhraseSet.Contains(phraseId);

        /// <summary>
        /// The craft ids a repair may still unlock: the input itself when none is guarded, otherwise a copy
        /// without the guarded ids in the original order. Call it before the passive prefilter and the apply, so
        /// the two see the same list.
        /// </summary>
        internal static string[] FilterCrafts(string[] craftIds) => Without(craftIds, IsGuardedCraft);

        /// <summary>
        /// The blacklist phrases a repair may still add, the same shape as <see cref="FilterCrafts"/>: the input
        /// itself when none is guarded, otherwise a copy without the guarded phrases.
        /// </summary>
        internal static string[] FilterBlacklistedPhrases(string[] phraseIds) => Without(phraseIds, IsGuardedBlacklistedPhrase);

        /// <summary>
        /// Whether a technology's own craft list carries a retired recipe. Native <c>UnlockTech</c> copies that
        /// list into the unlocked crafts without going through <c>UnlockCraft</c>, so a technology repair would
        /// bring the recipe back (and a member would relay the unlock to the host). The technology is left
        /// alone instead. An entry may carry the native <c>@</c> prefix, which the native copy strips.
        /// </summary>
        internal static bool GrantsGuardedCraft(IEnumerable<string> technologyCrafts)
        {
            if (technologyCrafts == null) return false;
            foreach (string craft in technologyCrafts)
            {
                if (string.IsNullOrEmpty(craft)) continue;
                if (IsGuardedCraft(craft[0] == '@' ? craft.Substring(1) : craft)) return true;
            }
            return false;
        }

        /// <summary>
        /// The guarded recipes of a technology's craft list that the save does not hold yet: the ones a native
        /// unlock would add back. A recipe the save already holds is not in it, so the story has not retired it
        /// and it is never locked. Read this before the unlock, lock what it names after.
        /// </summary>
        internal static string[] GuardedCraftsAbsentFrom(IEnumerable<string> technologyCrafts, ICollection<string> unlockedCrafts)
        {
            var absent = new List<string>();
            if (technologyCrafts == null) return absent.ToArray();
            foreach (string craft in technologyCrafts)
            {
                if (string.IsNullOrEmpty(craft)) continue;
                string id = craft[0] == '@' ? craft.Substring(1) : craft;
                if (IsGuardedCraft(id) && !absent.Contains(id) && (unlockedCrafts == null || !unlockedCrafts.Contains(id)))
                    absent.Add(id);
            }
            return absent.ToArray();
        }

        /// <summary>
        /// Locks again the recipes <see cref="GuardedCraftsAbsentFrom"/> named, after the native unlock added
        /// them, and only those that are unlocked now. Returns how many it locked.
        /// </summary>
        internal static int LockWithheldCrafts(string[] withheld, ICollection<string> unlockedCrafts, Action<string> lockCraft)
        {
            if (withheld == null || unlockedCrafts == null || lockCraft == null) return 0;
            int locked = 0;
            for (int i = 0; i < withheld.Length; i++)
            {
                if (!IsGuardedCraft(withheld[i]) || !unlockedCrafts.Contains(withheld[i])) continue;
                lockCraft(withheld[i]);
                locked++;
            }
            return locked;
        }

        private static string[] Without(string[] ids, Func<string, bool> guarded)
        {
            if (ids == null) return null;
            int kept = 0;
            for (int i = 0; i < ids.Length; i++)
                if (!guarded(ids[i])) kept++;
            if (kept == ids.Length) return ids;
            var result = new string[kept];
            int next = 0;
            for (int i = 0; i < ids.Length; i++)
                if (!guarded(ids[i])) result[next++] = ids[i];
            return result;
        }

        /// <summary>The audited tables, as copies, for the audit and its tests.</summary>
        internal static string[] GetNpcIds() => (string[])NpcIds.Clone();

        internal static string[] GetCraftIds() => (string[])CraftIds.Clone();

        internal static string[] GetBlacklistedPhraseIds() => (string[])BlacklistedPhraseIds.Clone();
    }
}
