using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Where a character-owned value is durably carried.</summary>
    public enum CharacterPersistenceKind
    {
        /// <summary>A dedicated joiner-profile record field.</summary>
        ProfileField,

        /// <summary>The joiner profile's character GameRes parameter lane.</summary>
        ParameterLane,

        /// <summary>Inside the joiner profile's serialized item tree.</summary>
        ItemTree,

        /// <summary>The immutable character appearance record.</summary>
        AppearanceRecord,

        /// <summary>Recomputed locally; deliberately never persisted.</summary>
        Recomputed
    }

    /// <summary>
    /// What makes a claimed name a character value. The distinction is what the
    /// claim has to prove: a policy name is classified by
    /// <see cref="StateOwnershipPolicy"/>, while a record member is a declared
    /// field of the character record that the key vocabulary does not name and
    /// that the record's own member-coverage audit (and the manifest
    /// corroboration gate) is responsible for.
    /// </summary>
    public enum CharacterPersistenceSource
    {
        /// <summary>The name resolves in the ownership policy as character state.</summary>
        Policy,

        /// <summary>A declared member of the character record itself.</summary>
        RecordMember
    }

    public struct CharacterPersistenceGap
    {
        public CharacterPersistenceGap(string name, string reason)
        {
            Name = name;
            Reason = reason;
        }

        public string Name;
        public string Reason;
    }

    /// <summary>
    /// The complete persistence claim for character-owned state. Every name the
    /// completed policy classifies as character state must appear exactly once,
    /// with the mechanism that actually carries it, and every claim must name a
    /// value the policy really owns. The table is checked in both directions so a
    /// newly character-owned field cannot be silently dropped on the floor.
    ///
    /// A claim names the record member(s) that carry the value. A multi-part value
    /// such as the saved position names all of its members, so a claim can never
    /// be satisfied by one third of what is actually stored. The other direction —
    /// that every character-lane record field is claimed — is proved against the
    /// record's field manifest where both representations are available.
    /// </summary>
    public static class CharacterPersistenceCoverage
    {
        public const string CooldownFamily = "_cooldown_";

        private sealed class Claim
        {
            public Claim(string name, CharacterPersistenceKind kind,
                CharacterPersistenceSource source, params string[] members)
            {
                Name = name;
                Kind = kind;
                Source = source;
                Members = members ?? new string[0];
            }

            public string Name;
            public CharacterPersistenceKind Kind;
            public CharacterPersistenceSource Source;
            public string[] Members;
        }

        private static Claim Policy(string name, CharacterPersistenceKind kind,
            params string[] members)
        {
            return new Claim(name, kind, CharacterPersistenceSource.Policy, members);
        }

        private static Claim Record(string name, CharacterPersistenceKind kind,
            params string[] members)
        {
            return new Claim(name, kind, CharacterPersistenceSource.RecordMember, members);
        }

        private static readonly Claim[] Claims =
        {
            // The dedicated profile scalars. Each is a record field, not a
            // parameter, so the parameter lane never reads or clears it.
            Policy("health", CharacterPersistenceKind.ProfileField, "health"),
            Policy("_hp", CharacterPersistenceKind.ProfileField, "health"),
            Policy("hp", CharacterPersistenceKind.ProfileField, "health"),
            Policy("progress", CharacterPersistenceKind.ProfileField, "progress"),
            Policy("_progress", CharacterPersistenceKind.ProfileField, "progress"),
            Policy("money", CharacterPersistenceKind.ProfileField, "money"),
            Policy("_money", CharacterPersistenceKind.ProfileField, "money"),
            Policy("durability", CharacterPersistenceKind.ProfileField, "durability"),
            Policy("inventory", CharacterPersistenceKind.ItemTree, "inventoryItems"),
            Policy("inventory_size", CharacterPersistenceKind.ProfileField, "inventorySize"),

            // The player's secondary inventory is the toolbelt; the quick slots
            // are the separate bounded toolbar record.
            Policy("secondary_inventory", CharacterPersistenceKind.ItemTree,
                "toolbeltItems"),
            Policy("toolbar", CharacterPersistenceKind.ProfileField, "toolbarState"),
            Policy("toolbelt", CharacterPersistenceKind.ItemTree, "toolbeltItems"),
            Policy("overhead_item", CharacterPersistenceKind.ProfileField,
                "overheadItemJson"),
            Policy("buffs", CharacterPersistenceKind.ProfileField, "buffJsons"),
            Policy("position", CharacterPersistenceKind.ProfileField,
                "positionX", "positionY", "positionZ"),
            Policy("cosmetics", CharacterPersistenceKind.AppearanceRecord,
                "cosmeticsState"),
            Policy("active_cosmetics", CharacterPersistenceKind.AppearanceRecord,
                "cosmeticsState"),

            // Equipment is not a separate record: an equipped entry is an
            // ordinary inventory item that carries its equip slot, so both names
            // resolve to the serialized inventory tree.
            Policy("equipment", CharacterPersistenceKind.ItemTree, "inventoryItems"),
            Policy("equipped_items", CharacterPersistenceKind.ItemTree, "inventoryItems"),

            Policy("max_hp", CharacterPersistenceKind.ProfileField, "maximumHealth"),
            Policy("max_energy", CharacterPersistenceKind.ProfileField, "maximumEnergy"),
            Policy("max_sanity", CharacterPersistenceKind.ProfileField, "maximumSanity"),

            // The GameRes parameters that have a dedicated profile field.
            Policy("energy", CharacterPersistenceKind.ProfileField, "energy"),
            Policy("tiredness", CharacterPersistenceKind.ProfileField, "tiredness"),
            Policy("tired", CharacterPersistenceKind.ProfileField, "tired"),
            Policy("sanity", CharacterPersistenceKind.ProfileField, "sanity"),
            Policy("gratitude_points", CharacterPersistenceKind.ProfileField,
                "refugeeGratitudePoints"),
            Policy("r", CharacterPersistenceKind.ProfileField, "redTechnologyPoints"),
            Policy("g", CharacterPersistenceKind.ProfileField, "greenTechnologyPoints"),
            Policy("b", CharacterPersistenceKind.ProfileField, "blueTechnologyPoints"),
            Policy("v", CharacterPersistenceKind.ProfileField, "violetTechnologyPoints"),

            // Every remaining character-owned parameter is carried by the lane.
            Policy("_b", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_g", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_r", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_envy", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_glut", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_greed", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_lust", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_pride", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_sloth", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("_wrath", CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("deaths_count", CharacterPersistenceKind.ParameterLane,
                "characterParameters"),
            Policy("coop_shared_gerry_shovel",
                CharacterPersistenceKind.ParameterLane, "characterParameters"),
            Policy("is_use_bank_check_once", CharacterPersistenceKind.ParameterLane,
                "characterParameters"),
            Policy("sleep_bed_number", CharacterPersistenceKind.ParameterLane,
                "characterParameters"),
            Policy("first_meet_actress", CharacterPersistenceKind.ParameterLane,
                "characterParameters"),

            // Character record members the key vocabulary does not name. Each is a
            // declared, installable field of the character-profile manifest, and
            // the corroboration gate requires exactly that, so a claim cannot
            // borrow a member it does not have.
            Record("buff_capture_time", CharacterPersistenceKind.ProfileField,
                "buffsCapturedAtGameTime"),
            Record("identification_color", CharacterPersistenceKind.ProfileField,
                "identificationColor"),
            Record("personal_grant_receipts", CharacterPersistenceKind.ProfileField,
                "personalGrantReceipts"),
            Record("mixed_stat_residuals", CharacterPersistenceKind.ProfileField,
                "mixedStatResiduals"),
            // Format 19: the custody ids credited to this character (no producer yet; WP-6 stage 2 (iii)).
            Record("payer_credit_marker", CharacterPersistenceKind.ProfileField,
                "payerCreditMarker"),

            // Native Item.UseItem stores remaining duration, and
            // ItemsDurabilityManager subtracts elapsed time. This is personal
            // state, not an absolute timestamp that becomes invalid on load.
            Policy(CooldownFamily, CharacterPersistenceKind.ParameterLane,
                "characterParameters")
        };

        public static int ClaimCount => Claims.Length;

        public static string[] GetDeclaredNames()
        {
            var names = new List<string>(Claims.Length);
            for (int i = 0; i < Claims.Length; i++) names.Add(Claims[i].Name);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        /// <summary>
        /// The complete claim for one name: the mechanism, what makes it a
        /// character value, and every record member that carries it.
        /// </summary>
        public static bool TryGetClaimMembers(string name,
            out CharacterPersistenceKind kind,
            out CharacterPersistenceSource source,
            out string[] members)
        {
            kind = CharacterPersistenceKind.Recomputed;
            source = CharacterPersistenceSource.Policy;
            members = new string[0];
            if (string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < Claims.Length; i++)
            {
                if (!string.Equals(Claims[i].Name, name, StringComparison.Ordinal))
                    continue;
                kind = Claims[i].Kind;
                source = Claims[i].Source;
                members = (string[])Claims[i].Members.Clone();
                return true;
            }
            return false;
        }

        /// <summary>
        /// The mechanism and the first carrying member for one name. Kept for
        /// callers that only need to know how a value is carried.
        /// </summary>
        public static bool TryGetClaim(string name, out CharacterPersistenceKind kind,
            out string member)
        {
            member = string.Empty;
            if (!TryGetClaimMembers(name, out kind, out _, out string[] members))
                return false;
            if (members.Length > 0) member = members[0];
            return true;
        }

        /// <summary>
        /// Every record member the claim table names, sorted and distinct. This is
        /// the claimed half of the record; the manifest corroboration gate proves
        /// it matches the record's own installable character fields.
        /// </summary>
        public static string[] GetClaimedMembers()
        {
            var members = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < Claims.Length; i++)
                for (int m = 0; m < Claims[i].Members.Length; m++)
                    if (!string.IsNullOrEmpty(Claims[i].Members[m]) &&
                        seen.Add(Claims[i].Members[m]))
                    {
                        members.Add(Claims[i].Members[m]);
                    }
            members.Sort(StringComparer.Ordinal);
            return members.ToArray();
        }

        /// <summary>
        /// Proves the claim table covers the completed policy exactly: every
        /// character-owned root field and every character-owned parameter is
        /// declared once, a policy claim names a value the policy really owns, a
        /// persisted claim names at least one carrying member while a recomputed
        /// claim names none, and a member is never claimed twice by one name.
        /// </summary>
        public static CharacterPersistenceGap[] Validate()
        {
            var gaps = new List<CharacterPersistenceGap>();
            var required = new List<string>();
            required.AddRange(StateOwnershipPolicy.GetCharacterOwnedPlayerRootFieldKeys());
            required.AddRange(
                StateOwnershipPolicy.GetKnownPersonalPlayerGameResParameterKeys());
            required.Add(CooldownFamily);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < required.Count; i++)
            {
                string name = required[i];
                // A dedicated scalar is reachable both as a player-root field and
                // as a GameRes parameter. That is one value with two spellings,
                // not two pieces of state.
                if (!seen.Add(name))
                    continue;
                if (!TryGetClaim(name, out _, out _))
                {
                    gaps.Add(new CharacterPersistenceGap(
                        name,
                        "character-owned value has no declared persistence"));
                }
            }

            for (int i = 0; i < Claims.Length; i++)
            {
                Claim claim = Claims[i];
                if (claim.Name == CooldownFamily) continue;
                if (claim.Source == CharacterPersistenceSource.Policy &&
                    !IsCharacterOwned(claim.Name))
                {
                    gaps.Add(new CharacterPersistenceGap(
                        claim.Name,
                        "persistence claim names a value the policy does not own"));
                }
                if (claim.Source == CharacterPersistenceSource.RecordMember &&
                    claim.Kind == CharacterPersistenceKind.Recomputed)
                {
                    gaps.Add(new CharacterPersistenceGap(
                        claim.Name,
                        "a recomputed value cannot be a record member"));
                }
                if (claim.Kind == CharacterPersistenceKind.Recomputed)
                {
                    if (claim.Members.Length != 0)
                    {
                        gaps.Add(new CharacterPersistenceGap(
                            claim.Name,
                            "recomputed value names a carrying member"));
                    }
                }
                else if (claim.Members.Length == 0)
                {
                    gaps.Add(new CharacterPersistenceGap(
                        claim.Name,
                        "persisted value names no carrying member"));
                }

                var members = new HashSet<string>(StringComparer.Ordinal);
                for (int m = 0; m < claim.Members.Length; m++)
                {
                    if (string.IsNullOrEmpty(claim.Members[m]) ||
                        !members.Add(claim.Members[m]))
                    {
                        gaps.Add(new CharacterPersistenceGap(
                            claim.Name,
                            "persisted value names an empty or duplicated member"));
                        break;
                    }
                }
            }

            for (int i = 0; i < Claims.Length; i++)
                for (int j = i + 1; j < Claims.Length; j++)
                    if (string.Equals(Claims[i].Name, Claims[j].Name, StringComparison.Ordinal))
                        gaps.Add(new CharacterPersistenceGap(
                            Claims[i].Name,
                            "persistence is claimed more than once"));

            return gaps.ToArray();
        }

        private static bool IsCharacterOwned(string name)
        {
            if (StateOwnershipPolicy.ClassifyPlayerGameResParameter(name).Ownership ==
                StateOwnershipKind.Character)
            {
                return true;
            }

            string[] roots = StateOwnershipPolicy.GetCharacterOwnedPlayerRootFieldKeys();
            for (int i = 0; i < roots.Length; i++)
                if (string.Equals(roots[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }
}
