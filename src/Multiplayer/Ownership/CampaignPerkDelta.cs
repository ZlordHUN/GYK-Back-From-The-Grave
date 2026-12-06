using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The audited campaign contribution changing between two native perk
    /// memberships. Duplicate list entries do not grant a perk twice; unknown
    /// unchanged identifiers remain opaque rather than being guessed or erased.
    /// </summary>
    internal sealed class CampaignPerkDelta
    {
        private const int MaximumPerksPerList = 4096;
        private const double MaximumScalarMagnitude = 1000000000d;
        private static readonly HashSet<string> AuditedPerks = new HashSet<string>(
            new[]
            {
                "p_blacksmith", "p_woodworker", "p_mason", "p_engineer",
                "p_writer", "p_good_writer", "p_jevelery", "p_wine_master",
                "p_scientist", "p_sword_master", "p_fireman", "p_miner",
                "p_big_guy", "p_master_potter", "p_journalist", "p_collector",
                "p_farmer", "p_beekeeper2", "p_butcher", "p_axeman",
                "p_doctor", "p_naturalist", "p_cultist", "p_preacher",
                "p_cardinal", "p_t_gold_ore", "p_t_silver_ore", "p_t_pyrite",
                "p_t_sulfur", "p_t_lifestone", "p_t_sand_improve", "p_t_beeswax",
                "p_t_butterfly", "p_t_moth", "p_t_bee", "p_t_old_books",
                "p_t_maggot", "p_persistence", "p_industriousness", "p_eloquence",
                "p_t_obsidian", "p_t_marble_gold", "p_t_emerald", "p_t_diamond"
            }, StringComparer.Ordinal);

        private readonly string[] changedPerks;

        private CampaignPerkDelta(string[] changedPerks, int damageDelta, int armorDelta)
        {
            this.changedPerks = (string[])changedPerks.Clone();
            DamageDelta = damageDelta;
            ArmorDelta = armorDelta;
        }

        public int DamageDelta { get; }
        public int ArmorDelta { get; }
        public int ChangedPerkCount => changedPerks.Length;
        public bool HasMixedChange => DamageDelta != 0 || ArmorDelta != 0;

        public string GetChangedPerkId(int index)
        {
            if (index < 0 || index >= changedPerks.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return changedPerks[index];
        }

        public static bool TryCreate(
            IList<string> before, IList<string> after,
            out CampaignPerkDelta delta, out string error)
        {
            delta = null;
            try
            {
                if (!TryFreezeMembership(before, out string[] oldIds) ||
                    !TryFreezeMembership(after, out string[] newIds))
                {
                    error = "perk membership is incomplete or exceeds its bound";
                    return false;
                }

                var oldMembership = new HashSet<string>(oldIds, StringComparer.Ordinal);
                var newMembership = new HashSet<string>(newIds, StringComparer.Ordinal);
                var changed = new HashSet<string>(oldMembership, StringComparer.Ordinal);
                changed.SymmetricExceptWith(newMembership);
                var changedIds = new List<string>(changed);
                changedIds.Sort(StringComparer.Ordinal);
                int damage = 0;
                int armor = 0;
                foreach (string id in changedIds)
                {
                    if (!AuditedPerks.Contains(id))
                    {
                        error = "perk transition contains an unaudited changed identifier";
                        return false;
                    }
                    int direction = newMembership.Contains(id) ? 1 : -1;
                    damage += direction * DamageContribution(id);
                    armor += direction * ArmorContribution(id);
                }
                delta = new CampaignPerkDelta(changedIds.ToArray(), damage, armor);
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "perk membership could not be captured completely";
                return false;
            }
        }

        /// <summary>
        /// Validate the complete resource signature of one changed native
        /// definition. Icons, stars and visibility do not produce resources.
        /// Every audited perk grants one flag; only two grant mixed combat
        /// additions. Pyrite's misspelled vanilla output must remain exact.
        /// </summary>
        public static bool TryValidateDefinition(
            string perkId, IList<string> keys, IList<float> values,
            float hp, float progress, float money, float durability,
            out string error)
        {
            try
            {
                if (perkId == null || !AuditedPerks.Contains(perkId) ||
                    keys == null || values == null ||
                    hp != 0f || progress != 0f || money != 0f || durability != 0f)
                {
                    error = "perk definition is unaudited or has unexpected special resources";
                    return false;
                }

                int damage = DamageContribution(perkId);
                int armor = ArmorContribution(perkId);
                int expectedCount = 1 + (damage == 0 ? 0 : 1) + (armor == 0 ? 0 : 1);
                if (keys.Count != expectedCount || values.Count != expectedCount)
                {
                    error = "perk definition resource vectors do not match the audited shape";
                    return false;
                }
                string flag = perkId == "p_t_pyrite" ? "p_t_pirit" : perkId;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < expectedCount; index++)
                {
                    string key = keys[index];
                    if (key == null || !seen.Add(key))
                    {
                        error = "perk definition contains an invalid or duplicate resource key";
                        return false;
                    }
                    float expected;
                    if (string.Equals(key, flag, StringComparison.Ordinal))
                        expected = 1f;
                    else if (damage != 0 && string.Equals(key, "add_damage", StringComparison.Ordinal))
                        expected = damage;
                    else if (armor != 0 && string.Equals(key, "add_armor", StringComparison.Ordinal))
                        expected = armor;
                    else
                    {
                        error = "perk definition contains an unaudited resource key";
                        return false;
                    }
                    if (values[index] != expected)
                    {
                        error = "perk definition contains an unexpected resource value";
                        return false;
                    }
                }
                if (keys.Count != expectedCount || values.Count != expectedCount)
                {
                    error = "perk definition resource vectors changed during validation";
                    return false;
                }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "perk definition could not be validated completely";
                return false;
            }
        }

        /// <summary>
        /// Change only nonzero campaign deltas. An unaffected scalar retains
        /// its original bits, including signed zero or an unrelated invalid
        /// value. A failed affected scalar leaves both output values untouched.
        /// </summary>
        public bool TryApply(
            float currentDamage, float currentArmor,
            out float nextDamage, out float nextArmor, out string error)
        {
            nextDamage = currentDamage;
            nextArmor = currentArmor;
            if (!TryApplyScalar(currentDamage, DamageDelta, out float damage) ||
                !TryApplyScalar(currentArmor, ArmorDelta, out float armor))
            {
                error = "perk delta would produce an invalid or inexact mixed resource value";
                return false;
            }
            nextDamage = damage;
            nextArmor = armor;
            error = string.Empty;
            return true;
        }

        private static bool TryFreezeMembership(IList<string> source, out string[] ids)
        {
            ids = null;
            if (source == null)
                return false;
            int count = source.Count;
            if (count < 0 || count > MaximumPerksPerList)
                return false;
            var captured = new string[count];
            for (int index = 0; index < count; index++)
            {
                string value = source[index];
                if (value == null)
                    return false;
                captured[index] = value;
            }
            if (source.Count != count)
                return false;
            ids = captured;
            return true;
        }

        private static int DamageContribution(string id)
            => id == "p_sword_master" ? 5 : id == "p_big_guy" ? 2 : 0;

        private static int ArmorContribution(string id)
            => id == "p_big_guy" ? 2 : 0;

        private static bool TryApplyScalar(float current, int delta, out float next)
        {
            next = current;
            if (delta == 0)
                return true;
            if (!IsBounded(current))
                return false;
            double result = (double)current + delta;
            if (!IsBounded(result))
                return false;
            float rounded = (float)result;
            // The reverse check also catches a tiny/subnormal residual lost in
            // double addition before the conversion back to float.
            if ((double)rounded != result || (double)rounded - delta != current)
                return false;
            next = rounded;
            return true;
        }

        private static bool IsBounded(double value)
            => !double.IsNaN(value) && !double.IsInfinity(value) &&
                Math.Abs(value) <= MaximumScalarMagnitude;
    }
}
