using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Who owns one native save root member.</summary>
    internal enum LegacyNativeImportRootOwner : byte
    {
        Unclassified = 0,
        Campaign = 1,
        Character = 2
    }

    /// <summary>
    /// Classifies native save root members from the <c>campaign-save-root</c> field manifest.
    /// For members that manifest ignores, the 2026-11-13 decision assigns the owner
    /// from its recorded reason. LegacyNativeImportCoreTests checks each entry against
    /// its manifest row or reason. An unknown member prevents the import witness.
    /// </summary>
    internal static class LegacyNativeImportOwnershipTable
    {
        internal const string CatalogPayload = "campaign-save-root";
        internal const string CatalogFile = "Multiplayer/Ownership/StateFieldManifest.CampaignSave.cs";
        internal const string UserDecisionNote = "classified by the user's decision of 2026-11-13";

        /// <summary>One root member and its owner. A catalog-ignored entry carries its reason text.</summary>
        internal sealed class Entry
        {
            internal Entry(string member, LegacyNativeImportRootOwner owner, string catalogHelper,
                string catalogReason = null)
            {
                Member = member;
                Owner = owner;
                CatalogHelper = catalogHelper;
                CatalogReason = catalogReason;
            }

            internal string Member { get; }
            internal LegacyNativeImportRootOwner Owner { get; }
            /// <summary>The helper call in the catalog file that declares the row, for example "SaveMutation(".</summary>
            internal string CatalogHelper { get; }
            /// <summary>The catalog's reason text for an ignored member; null for a declared row.</summary>
            internal string CatalogReason { get; }

            /// <summary>The source pin this entry cites.</summary>
            internal string Pin => CatalogReason == null
                ? CatalogPayload + " row " + CatalogHelper.TrimEnd('(') + " " + Member
                : CatalogPayload + " catalog ignored member " + Member + " (reason '" + CatalogReason + "'); " +
                  UserDecisionNote;
        }

        private const LegacyNativeImportRootOwner C = LegacyNativeImportRootOwner.Campaign;
        private const LegacyNativeImportRootOwner P = LegacyNativeImportRootOwner.Character;
        private const string Ignored = "StateFieldIgnoredMember(";

        internal static readonly Entry[] Entries =
        {
            new Entry("unlocked_techs", C, "SaveMutation("),
            new Entry("unlocked_crafts", C, "SaveMutation("),
            new Entry("locked_crafts", C, "SaveMutation("),
            new Entry("unlocked_works", C, "SaveMutation("),
            new Entry("unlocked_phrases", C, "SaveMutation("),
            new Entry("unlocked_perks", C, "SaveMutation("),
            new Entry("black_list_of_phrases", C, "SaveMutation("),
            new Entry("completed_one_time_crafts", C, "SaveMutation("),
            new Entry("has_global_craft_control", C, "SaveMutation("),
            new Entry("revealed_techs", C, "SaveMutation("),
            new Entry("visible_techs", C, "SaveMutation("),
            new Entry("unlocked_tech_branches", C, "SaveMutation("),
            new Entry("workers", C, "SaveMutationIn("),
            new Entry("known_world_zones", C, "SaveMutationIn("),
            new Entry("known_fishes", C, "SaveMutationIn("),
            new Entry("known_fishes_clear", C, "SaveMutationIn("),
            new Entry("drops", C, "SaveRow("),
            new Entry("gd_points", C, "SaveRow("),
            new Entry("day", C, "Rule("),
            new Entry("quests", C, "SaveReadOnly("),
            new Entry("map", C, "SaveReadOnly("),
            new Entry("game_logics", C, "SaveReadOnly("),
            new Entry("dungeons", C, "SaveReadOnly("),
            new Entry("players_tavern_engine", C, "SaveReadOnly("),
            new Entry("refugees_camp_data", C, "SaveReadOnly("),
            new Entry("dungeon_seed", C, "SaveReadOnly("),
            new Entry("known_npcs", C, "SaveReadOnly("),
            new Entry("game_version", C, "SaveReadOnly("),
            new Entry("last_bait_reservoirs", C, "SaveReadOnly("),
            new Entry("last_bait_baits", C, "SaveReadOnly("),
            new Entry("max_hp", P, "SaveCharacter("),
            new Entry("max_energy", P, "SaveCharacter("),
            new Entry("max_sanity", P, "SaveCharacter("),
            new Entry("equipped_items", P, "SaveCharacter("),
            new Entry("buffs", P, "SaveCharacter("),
            new Entry("player_position", P, "Rule("),
            new Entry("_environment_engine_data", C, Ignored,
                "environment state is replicated by the weather stream"),
            new Entry("_environment_preset", C, Ignored,
                "environment preset is owned by the weather stream"),
            new Entry("_serialized_time_of_day", C, Ignored,
                "time of day is owned by the clock stream"),
            new Entry("_stored_environment_preset", C, Ignored,
                "stored preset is owned by the weather stream"),
            new Entry("crafts", C, Ignored,
                "craft containers are replicated by the craft snapshots"),
            new Entry("obj_crafts", C, Ignored,
                "object craft containers are replicated by craft snapshots"),
            new Entry("unique_id_iterator", C, Ignored,
                "the identity allocator is owned by the worker registry"),
            new Entry("_inventory", P, Ignored,
                "the player bag travels in the character record"),
            new Entry("achievements", P, Ignored,
                "achievements are local profile state"),
            new Entry("max_version", P, Ignored,
                "save format ceiling is local compatibility state"),
        };

        /// <summary>The ten catalog-ignored member names, in catalog order.</summary>
        internal static readonly string[] CatalogIgnoredMembers =
        {
            "_environment_engine_data", "_environment_preset", "_serialized_time_of_day",
            "_stored_environment_preset", "crafts", "obj_crafts", "unique_id_iterator",
            "_inventory", "achievements", "max_version"
        };

        /// <summary>True when every entry is named, classified and unique.</summary>
        internal static bool IsWellFormed(IReadOnlyList<Entry> entries)
        {
            if (entries == null) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < entries.Count; index++)
            {
                Entry entry = entries[index];
                if (entry == null || string.IsNullOrEmpty(entry.Member) ||
                    entry.Owner == LegacyNativeImportRootOwner.Unclassified ||
                    !seen.Add(entry.Member)) return false;
            }
            return true;
        }

        /// <summary>Classifies one root member. A name the table does not decide is Unclassified and returns false.</summary>
        internal static bool TryClassify(IReadOnlyList<Entry> entries, string member,
            out LegacyNativeImportRootOwner owner)
        {
            owner = LegacyNativeImportRootOwner.Unclassified;
            if (entries == null || string.IsNullOrEmpty(member)) return false;
            for (int index = 0; index < entries.Count; index++)
            {
                if (string.Equals(entries[index].Member, member, StringComparison.Ordinal))
                {
                    owner = entries[index].Owner;
                    return true;
                }
            }
            return false;
        }
    }
}
