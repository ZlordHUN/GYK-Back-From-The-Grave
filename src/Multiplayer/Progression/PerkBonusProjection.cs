using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A prepared, never self-publishing change to the two audited mixed combat
    /// resources. The caller owns exact character/session authorization and the
    /// joint progression publication. No native setters or unlocks run here.
    /// </summary>
    internal sealed partial class PerkBonusProjection
    {
        private const int MaxAtoms = 4096;
        private const int MaxDefinitions = 4096;
        private const BindingFlags InstanceFlags = BindingFlags.Instance |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        internal static readonly AccessTools.FieldRef<GameRes, List<string>> TypesField =
            CreateFieldRef<List<string>>("_res_type");
        internal static readonly AccessTools.FieldRef<GameRes, List<float>> ValuesField =
            CreateFieldRef<List<float>>("_res_v");
        private static readonly AccessTools.FieldRef<GameRes, float> HealthField =
            CreateFieldRef<float>("_hp");
        private static readonly AccessTools.FieldRef<GameRes, float> ProgressField =
            CreateFieldRef<float>("_progress");
        private static readonly AccessTools.FieldRef<GameRes, float> MoneyField =
            CreateFieldRef<float>("_money");
        private static readonly AccessTools.FieldRef<GameRes, float> DurabilityField =
            CreateFieldRef<float>("_durability");
        private static readonly FieldInfo BalanceInstanceField = FindBalanceInstanceField();

        private readonly GameBalance balance;
        private readonly List<PerkDefinition> sourceCatalog;
        private readonly PerkDefinition[] catalog;
        private readonly string[] catalogIds;
        private readonly DefinitionCapture[] definitions;
        private readonly ResourceCapture targetCapture;
        private readonly string[] expectedReplacementTypes;
        private readonly float[] expectedReplacementValues;

        public GameRes Target { get; }
        public List<string> ReplacementTypes { get; }
        public List<float> ReplacementValues { get; }
        public bool HasResourceChanges => targetCapture != null;

        /// <summary>
        /// Frozen proof of every currently unlocked perk. Historical mixed
        /// composition needs the complete membership and exact active resource
        /// signatures; the changed-only delta path is deliberately insufficient
        /// for that use.
        /// </summary>
        internal sealed class CampaignPerkMembershipCapture
        {
            private readonly GameSave save;
            private readonly List<string> sourceMembership;
            private readonly string[] membership;
            private readonly GameBalance balance;
            private readonly List<PerkDefinition> sourceCatalog;
            private readonly PerkDefinition[] catalog;
            private readonly string[] catalogIds;
            private readonly DefinitionCapture[] activeDefinitions;

            internal int Damage { get; }
            internal int Armor { get; }
            internal List<string> SourceMembership => sourceMembership;

            internal string[] CopyMembership() => (string[])membership.Clone();

            internal bool Contains(string id)
            {
                for (int index = 0; index < membership.Length; index++)
                    if (string.Equals(membership[index], id, StringComparison.Ordinal))
                        return true;
                return false;
            }

            private CampaignPerkMembershipCapture(
                GameSave save, List<string> sourceMembership, string[] membership,
                GameBalance balance, List<PerkDefinition> sourceCatalog,
                PerkDefinition[] catalog, string[] catalogIds,
                DefinitionCapture[] activeDefinitions, int damage, int armor)
            {
                this.save = save;
                this.sourceMembership = sourceMembership;
                this.membership = membership;
                this.balance = balance;
                this.sourceCatalog = sourceCatalog;
                this.catalog = catalog;
                this.catalogIds = catalogIds;
                this.activeDefinitions = activeDefinitions;
                Damage = damage;
                Armor = armor;
            }

            internal bool IsStillCurrent(bool checkNativeLookups)
                => IsStillCurrentWithInstalledMembership(
                    sourceMembership, checkNativeLookups);

            internal bool IsPreparedReplacementStillCurrent(
                CampaignPerkMembershipCapture current)
            {
                return current != null && ReferenceEquals(save, current.save) &&
                    ReferenceEquals(current.save.unlocked_perks,
                        current.sourceMembership) &&
                    current.IsStillCurrent(false) &&
                    IsStillCurrentWithInstalledMembership(
                        current.sourceMembership, false);
            }

            internal bool TryPrepareSingleAddedMembership(
                List<string> candidateMembership,
                string addedId,
                DefinitionCapture addedDefinition,
                int damage,
                int armor,
                out CampaignPerkMembershipCapture candidate)
            {
                candidate = null;
                if (candidateMembership == null || addedDefinition == null ||
                    !IsStillCurrent(false) || candidateMembership.Count != membership.Length + 1 ||
                    !string.Equals(candidateMembership[candidateMembership.Count - 1],
                        addedId, StringComparison.Ordinal))
                    return false;

                for (int index = 0; index < membership.Length; index++)
                    if (!string.Equals(candidateMembership[index], membership[index],
                            StringComparison.Ordinal))
                        return false;
                if (Contains(addedId)) return false;

                string[] nextMembership = candidateMembership.ToArray();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < nextMembership.Length; index++)
                    if (string.IsNullOrEmpty(nextMembership[index]) ||
                        !seen.Add(nextMembership[index]))
                        return false;

                var nextDefinitions = new DefinitionCapture[activeDefinitions.Length + 1];
                Array.Copy(activeDefinitions, nextDefinitions, activeDefinitions.Length);
                nextDefinitions[nextDefinitions.Length - 1] = addedDefinition;
                var prepared = new CampaignPerkMembershipCapture(
                    save, candidateMembership, nextMembership, balance, sourceCatalog,
                    catalog, catalogIds, nextDefinitions, damage, armor);
                if (!prepared.IsPreparedReplacementStillCurrent(this))
                    return false;
                candidate = prepared;
                return true;
            }

            private bool IsStillCurrentWithInstalledMembership(
                List<string> installedMembership,
                bool checkNativeLookups)
            {
                try
                {
                    if (!ReferenceEquals(save.unlocked_perks, installedMembership) ||
                        sourceMembership == null || sourceMembership.Count != membership.Length)
                        return false;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    for (int index = 0; index < membership.Length; index++)
                        if (!string.Equals(sourceMembership[index], membership[index],
                                StringComparison.Ordinal) || !seen.Add(membership[index]))
                            return false;

                    if (!ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !ReferenceEquals(balance.perks_data, sourceCatalog) ||
                        sourceCatalog == null || sourceCatalog.Count != catalog.Length)
                        return false;
                    for (int index = 0; index < catalog.Length; index++)
                        if (!ReferenceEquals(sourceCatalog[index], catalog[index]) ||
                            !string.Equals(catalog[index].id, catalogIds[index],
                                StringComparison.Ordinal))
                            return false;

                    if (checkNativeLookups && !ReferenceEquals(GameBalance.me, balance))
                        return false;
                    for (int index = 0; index < activeDefinitions.Length; index++)
                    {
                        DefinitionCapture active = activeDefinitions[index];
                        if (checkNativeLookups && !ReferenceEquals(
                                balance.GetData<PerkDefinition>(active.Id), active.Definition))
                            return false;
                        if (!active.IsStillCurrent()) return false;
                    }
                    return ReferenceEquals(ReadBalanceInstance(), balance) &&
                        ReferenceEquals(balance.perks_data, sourceCatalog);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal static CampaignPerkMembershipCapture Create(
                GameSave save, List<string> sourceMembership, string[] membership,
                GameBalance balance, List<PerkDefinition> sourceCatalog,
                PerkDefinition[] catalog, string[] catalogIds,
                DefinitionCapture[] activeDefinitions, int damage, int armor)
            {
                return new CampaignPerkMembershipCapture(save, sourceMembership,
                    membership, balance, sourceCatalog, catalog, catalogIds,
                    activeDefinitions, damage, armor);
            }
        }

        internal static bool TryCaptureCompleteMembership(
            GameSave save,
            out CampaignPerkMembershipCapture capture,
            out string error)
        {
            return TryCaptureCompleteMembership(save, null, out capture,
                out error);
        }

        /// <summary>
        /// Fresh native bootstrap admission variant. The supplied predicate is
        /// callback-free and is checked immediately after each native balance
        /// lookup, before another lookup can observe or restore changed inputs.
        /// Ordinary callers keep the legacy uncoupled overload above.
        /// </summary>
        internal static bool TryCaptureCompleteMembership(
            GameSave save,
            Func<bool> isCurrent,
            out CampaignPerkMembershipCapture capture,
            out string error)
        {
            capture = null;
            error = "active campaign perk membership could not be validated";
            if (save == null || save.unlocked_perks == null ||
                save.unlocked_perks.Count > MaxDefinitions ||
                (isCurrent != null && !isCurrent()))
                return false;

            try
            {
                List<string> sourceMembership = save.unlocked_perks;
                string[] membership = sourceMembership.ToArray();
                var seenMembership = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < membership.Length; index++)
                    if (string.IsNullOrEmpty(membership[index]) ||
                        !seenMembership.Add(membership[index]))
                    {
                        error = "active campaign perk membership is empty or duplicated";
                        return false;
                    }

                GameBalance balance = GameBalance.me;
                if ((isCurrent != null && !isCurrent()) ||
                    ReferenceEquals(balance, null) ||
                    !ReferenceEquals(ReadBalanceInstance(), balance) ||
                    !TryCaptureCatalog(balance, out List<PerkDefinition> sourceCatalog,
                        out PerkDefinition[] catalog, out string[] catalogIds))
                {
                    error = "the native perk catalog is unavailable or ambiguous";
                    return false;
                }

                var active = new DefinitionCapture[membership.Length];
                int damage = 0;
                int armor = 0;
                for (int index = 0; index < membership.Length; index++)
                {
                    string id = membership[index];
                    if (isCurrent != null && !isCurrent())
                    {
                        error = "fresh campaign perk source changed before lookup";
                        return false;
                    }
                    PerkDefinition definition = balance.GetData<PerkDefinition>(id);
                    if ((isCurrent != null && !isCurrent()) ||
                        ReferenceEquals(definition, null) ||
                        !string.Equals(definition.id, id, StringComparison.Ordinal) ||
                        !IsUniqueCatalogDefinition(catalog, catalogIds, id, definition) ||
                        !ResourceCapture.TryCapture(definition.output_res, true,
                            out ResourceCapture output) ||
                        !CampaignPerkDelta.TryValidateDefinition(id,
                            output.Types, output.Values, output.Health, output.Progress,
                            output.Money, output.Durability, out error))
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "an active perk does not match its exact audited resource signature";
                        return false;
                    }
                    if (isCurrent != null && !isCurrent())
                    {
                        error = "fresh campaign perk source changed during lookup";
                        return false;
                    }
                    active[index] = new DefinitionCapture(id, definition, output);
                    damage += id == "p_sword_master" ? 5 : id == "p_big_guy" ? 2 : 0;
                    armor += id == "p_big_guy" ? 2 : 0;
                }

                var candidate = CampaignPerkMembershipCapture.Create(save,
                    sourceMembership, membership, balance, sourceCatalog, catalog,
                    catalogIds, active, damage, armor);
                if (!candidate.IsStillCurrent(false))
                {
                    error = "campaign perk membership or definitions changed during admission";
                    return false;
                }
                if (isCurrent != null && !isCurrent())
                {
                    error = "fresh campaign perk source changed before publication";
                    return false;
                }
                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "active campaign perk membership could not be validated";
                return false;
            }
        }

        private PerkBonusProjection(
            GameRes target, GameBalance balance, List<PerkDefinition> sourceCatalog,
            PerkDefinition[] catalog, string[] catalogIds,
            DefinitionCapture[] definitions, ResourceCapture targetCapture,
            List<string> replacementTypes, List<float> replacementValues)
        {
            Target = target;
            this.balance = balance;
            this.sourceCatalog = sourceCatalog;
            this.catalog = catalog;
            this.catalogIds = catalogIds;
            this.definitions = definitions;
            this.targetCapture = targetCapture;
            ReplacementTypes = replacementTypes;
            ReplacementValues = replacementValues;
            expectedReplacementTypes = replacementTypes?.ToArray();
            expectedReplacementValues = replacementValues?.ToArray();
        }

        public static bool TryPrepare(
            GameRes target, CampaignPerkDelta delta,
            out PerkBonusProjection plan, out string error)
        {
            plan = null;
            error = "perk bonus projection could not be prepared completely";
            if (delta == null)
                return false;

            try
            {
                GameBalance balance = null;
                List<PerkDefinition> sourceCatalog = null;
                PerkDefinition[] catalog = new PerkDefinition[0];
                string[] catalogIds = new string[0];
                var definitions = new DefinitionCapture[delta.ChangedPerkCount];
                if (definitions.Length > 0)
                {
                    // me may load assets and GetData may initialize/look up
                    // native caches. Both are confined to active preparation;
                    // final publication must use the passive recheck below.
                    balance = GameBalance.me;
                    if (ReferenceEquals(balance, null) ||
                        !ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !TryCaptureCatalog(balance, out sourceCatalog, out catalog, out catalogIds))
                    {
                        error = "the native perk definition catalog is unavailable or ambiguous";
                        return false;
                    }

                    for (int index = 0; index < definitions.Length; index++)
                    {
                        string id = delta.GetChangedPerkId(index);
                        PerkDefinition definition = balance.GetData<PerkDefinition>(id);
                        if (ReferenceEquals(definition, null) ||
                            !string.Equals(definition.id, id, StringComparison.Ordinal) ||
                            !IsUniqueCatalogDefinition(catalog, catalogIds, id, definition) ||
                            !ResourceCapture.TryCapture(definition.output_res, true,
                                out ResourceCapture output) ||
                            !CampaignPerkDelta.TryValidateDefinition(id,
                                output.Types, output.Values, output.Health, output.Progress,
                                output.Money, output.Durability, out error))
                        {
                            if (string.IsNullOrEmpty(error))
                                error = "a changed native perk definition does not match its audited signature";
                            return false;
                        }
                        definitions[index] = new DefinitionCapture(id, definition, output);
                    }
                }

                ResourceCapture targetCapture = null;
                List<string> replacementTypes = null;
                List<float> replacementValues = null;
                if (delta.HasMixedChange)
                {
                    if (!ResourceCapture.TryCapture(target, false, out targetCapture) ||
                        !ValidateTargetKeys(targetCapture.Types))
                    {
                        error = "the local mixed-resource vectors are unavailable, ambiguous or oversized";
                        return false;
                    }
                    for (int index = 0; index < catalog.Length; index++)
                    {
                        if (ReferenceEquals(target, catalog[index].output_res))
                        {
                            error = "the local resource target aliases a native perk definition";
                            return false;
                        }
                    }

                    int damageIndex = Array.IndexOf(targetCapture.Types, "add_damage");
                    int armorIndex = Array.IndexOf(targetCapture.Types, "add_armor");
                    float damage = damageIndex < 0 ? 0f : targetCapture.Values[damageIndex];
                    float armor = armorIndex < 0 ? 0f : targetCapture.Values[armorIndex];
                    if (!delta.TryApply(damage, armor,
                            out float nextDamage, out float nextArmor, out error))
                        return false;

                    replacementTypes = new List<string>(targetCapture.Types);
                    replacementValues = new List<float>(targetCapture.Values);
                    if (delta.DamageDelta != 0)
                        StageAtom(replacementTypes, replacementValues, damageIndex, "add_damage", nextDamage);
                    if (delta.ArmorDelta != 0)
                        StageAtom(replacementTypes, replacementValues, armorIndex, "add_armor", nextArmor);
                    if (replacementTypes.Count > MaxAtoms)
                    {
                        error = "the mixed-resource replacement exceeds its atom bound";
                        return false;
                    }
                }

                var candidate = new PerkBonusProjection(target, balance, sourceCatalog,
                    catalog, catalogIds, definitions, targetCapture,
                    replacementTypes, replacementValues);
                if (!candidate.IsStillCurrent(false))
                {
                    error = "perk definitions or local mixed resources changed during preparation";
                    return false;
                }
                plan = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "perk bonus projection could not be prepared completely";
                return false;
            }
        }

        public bool IsStillCurrent() => IsStillCurrent(true);

        /// <summary>
        /// Active checks may consult native balance lookups. False performs only
        /// passive captured field/reference/content checks, including the raw
        /// balance singleton and catalog; it never calls the lazy me getter.
        /// The caller uses active checks before its final authority callback and
        /// passive checks after it, immediately before callback-free publication.
        /// </summary>
        public bool IsStillCurrent(bool checkDefinitions)
        {
            try
            {
                if (definitions.Length > 0)
                {
                    if (!ReferenceEquals(ReadBalanceInstance(), balance))
                        return false;
                    if (checkDefinitions)
                    {
                        if (!ReferenceEquals(GameBalance.me, balance))
                            return false;
                        for (int index = 0; index < definitions.Length; index++)
                            if (!ReferenceEquals(balance.GetData<PerkDefinition>(definitions[index].Id),
                                    definitions[index].Definition))
                                return false;
                    }

                    // Recheck after every potentially reentrant lookup. Catalog
                    // identity/order and exact IDs expose replacement even if a
                    // native cache still resolves the old definition instance.
                    if (!ReferenceEquals(ReadBalanceInstance(), balance) ||
                        !ReferenceEquals(balance.perks_data, sourceCatalog) ||
                        sourceCatalog.Count != catalog.Length)
                        return false;
                    for (int index = 0; index < catalog.Length; index++)
                        if (!ReferenceEquals(sourceCatalog[index], catalog[index]) ||
                            !string.Equals(catalog[index].id, catalogIds[index], StringComparison.Ordinal) ||
                            (targetCapture != null && ReferenceEquals(Target, catalog[index].output_res)))
                            return false;
                    for (int index = 0; index < definitions.Length; index++)
                        if (!definitions[index].IsStillCurrent())
                            return false;
                }

                if (targetCapture == null)
                    return ReplacementTypes == null && ReplacementValues == null;
                return targetCapture.IsStillCurrent() &&
                    SameStrings(ReplacementTypes, expectedReplacementTypes) &&
                    SameFloats(ReplacementValues, expectedReplacementValues);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryCaptureCatalog(
            GameBalance balance, out List<PerkDefinition> source,
            out PerkDefinition[] catalog, out string[] ids)
        {
            source = balance.perks_data;
            catalog = null;
            ids = null;
            if (source == null || source.Count > MaxDefinitions)
                return false;
            catalog = source.ToArray();
            if (catalog.Length > MaxDefinitions)
                return false;
            ids = new string[catalog.Length];
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < catalog.Length; index++)
            {
                PerkDefinition definition = catalog[index];
                if (ReferenceEquals(definition, null) || definition.id == null ||
                    !seen.Add(definition.id))
                    return false;
                ids[index] = definition.id;
            }
            return true;
        }

        private static bool IsUniqueCatalogDefinition(
            PerkDefinition[] catalog, string[] ids, string id, PerkDefinition expected)
        {
            bool found = false;
            for (int index = 0; index < catalog.Length; index++)
            {
                if (string.Equals(ids[index], id, StringComparison.Ordinal))
                {
                    if (found || !ReferenceEquals(catalog[index], expected))
                        return false;
                    found = true;
                }
                else if (IsAliasOf(ids[index], id))
                    return false;
            }
            return found;
        }

        private static bool ValidateTargetKeys(string[] keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < keys.Length; index++)
            {
                string key = keys[index];
                bool isDamage = string.Equals(key, "add_damage", StringComparison.Ordinal);
                bool isArmor = string.Equals(key, "add_armor", StringComparison.Ordinal);
                // Unknown residual atoms retain their original representation,
                // including native first-match duplicates. Only the two atoms
                // this projection owns must have an unambiguous exact key.
                if (key == null || ((isDamage || isArmor) && !seen.Add(key)) ||
                    (!isDamage && IsAliasOf(key, "add_damage")) ||
                    (!isArmor && IsAliasOf(key, "add_armor")))
                    return false;
            }
            return true;
        }

        private static bool IsAliasOf(string value, string exact)
        {
            if (value == null)
                return false;
            string normalized = value.Trim();
            int start = 0;
            while (start < normalized.Length && normalized[start] == '@')
                start++;
            return string.Equals(normalized.Substring(start), exact, StringComparison.OrdinalIgnoreCase);
        }

        private static void StageAtom(
            List<string> types, List<float> values, int index, string key, float value)
        {
            if (index >= 0)
                values[index] = value;
            else
            {
                types.Add(key);
                values.Add(value);
            }
        }

        private static AccessTools.FieldRef<GameRes, T> CreateFieldRef<T>(string name)
        {
            try
            {
                FieldInfo field = typeof(GameRes).GetField(name, InstanceFlags);
                if (field == null || field.FieldType != typeof(T) || field.IsStatic || field.IsInitOnly)
                    return null;
                return AccessTools.FieldRefAccess<GameRes, T>(field);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static FieldInfo FindBalanceInstanceField()
        {
            try
            {
                FieldInfo field = typeof(GameBalance).GetField("_instance",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                return field != null && field.FieldType == typeof(GameBalance) && field.IsStatic ? field : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static GameBalance ReadBalanceInstance()
            => BalanceInstanceField?.GetValue(null) as GameBalance;

        private static bool SameStrings(List<string> current, string[] expected)
        {
            if (current == null || expected == null || current.Count != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!string.Equals(current[index], expected[index], StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static bool SameFloats(List<float> current, float[] expected)
        {
            if (current == null || expected == null || current.Count != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!SameFloatBits(current[index], expected[index]))
                    return false;
            return true;
        }

        private static bool SameFloatBits(float left, float right)
            => new FloatBits { Bits = 0, Value = left }.Bits ==
                new FloatBits { Bits = 0, Value = right }.Bits;

        private static bool IsFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value);

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatBits
        {
            [FieldOffset(0)] public float Value;
            [FieldOffset(0)] public int Bits;
        }

        internal sealed class DefinitionCapture
        {
            public readonly string Id;
            public readonly PerkDefinition Definition;
            public readonly ResourceCapture Output;

            public DefinitionCapture(string id, PerkDefinition definition, ResourceCapture output)
            {
                Id = id;
                Definition = definition;
                Output = output;
            }

            public bool IsStillCurrent()
                => string.Equals(Definition.id, Id, StringComparison.Ordinal) &&
                    ReferenceEquals(Definition.output_res, Output.Target) && Output.IsStillCurrent();
        }

        internal sealed class ResourceCapture
        {
            public readonly GameRes Target;
            public readonly List<string> SourceTypes;
            public readonly List<float> SourceValues;
            public readonly string[] Types;
            public readonly float[] Values;
            public readonly float Health;
            public readonly float Progress;
            public readonly float Money;
            public readonly float Durability;
            private readonly bool captureSpecials;

            private ResourceCapture(GameRes target, List<string> sourceTypes, List<float> sourceValues,
                string[] types, float[] values, bool captureSpecials)
            {
                Target = target;
                SourceTypes = sourceTypes;
                SourceValues = sourceValues;
                Types = types;
                Values = values;
                this.captureSpecials = captureSpecials;
                if (captureSpecials)
                {
                    Health = HealthField(target);
                    Progress = ProgressField(target);
                    Money = MoneyField(target);
                    Durability = DurabilityField(target);
                }
            }

            public static bool TryCapture(GameRes target, bool captureSpecials, out ResourceCapture capture)
            {
                capture = null;
                if (ReferenceEquals(target, null) || TypesField == null || ValuesField == null ||
                    (captureSpecials && (HealthField == null || ProgressField == null ||
                        MoneyField == null || DurabilityField == null)))
                    return false;
                List<string> types = TypesField(target);
                List<float> values = ValuesField(target);
                if (types == null || values == null || types.Count != values.Count || types.Count > MaxAtoms)
                    return false;
                string[] frozenTypes = types.ToArray();
                float[] frozenValues = values.ToArray();
                if (frozenTypes.Length != frozenValues.Length || frozenTypes.Length > MaxAtoms)
                    return false;
                var candidate = new ResourceCapture(target, types, values, frozenTypes, frozenValues, captureSpecials);
                if (!candidate.IsStillCurrent())
                    return false;
                capture = candidate;
                return true;
            }

            public bool IsStillCurrent()
            {
                if (!ReferenceEquals(TypesField(Target), SourceTypes) ||
                    !ReferenceEquals(ValuesField(Target), SourceValues) ||
                    !SameStrings(SourceTypes, Types) || !SameFloats(SourceValues, Values))
                    return false;
                return !captureSpecials ||
                    (SameFloatBits(HealthField(Target), Health) &&
                     SameFloatBits(ProgressField(Target), Progress) &&
                     SameFloatBits(MoneyField(Target), Money) &&
                     SameFloatBits(DurabilityField(Target), Durability));
            }

            public bool TryGetValue(string key, out float value)
            {
                value = 0f;
                int found = -1;
                for (int index = 0; index < Types.Length; index++)
                    if (string.Equals(Types[index], key, StringComparison.Ordinal))
                    {
                        if (found >= 0) return false;
                        found = index;
                    }
                if (found >= 0) value = Values[found];
                return true;
            }
        }
    }
}
