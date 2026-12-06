using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Callback-free snapshot of the exact native new-save state at the normal
    /// return of InitPlayersInventory. This is content evidence only; an
    /// Attempt and its admitted actor/session custody remain the authority.
    /// </summary>
    internal sealed class NativeBootstrapFreshSourceSnapshot
    {
        private const BindingFlags InstancePrivate = BindingFlags.Instance |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags StaticPrivate = BindingFlags.Static |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const int MaxAtoms = 4096;

        private static readonly FieldInfo ItemParametersField =
            typeof(Item).GetField("_params", InstancePrivate);
        private static readonly FieldInfo GameResTypesField =
            typeof(GameRes).GetField("_res_type", InstancePrivate);
        private static readonly FieldInfo GameResValuesField =
            typeof(GameRes).GetField("_res_v", InstancePrivate);
        private static readonly FieldInfo GameResHealthField =
            typeof(GameRes).GetField("_hp", InstancePrivate);
        private static readonly FieldInfo GameResProgressField =
            typeof(GameRes).GetField("_progress", InstancePrivate);
        private static readonly FieldInfo GameResMoneyField =
            typeof(GameRes).GetField("_money", InstancePrivate);
        private static readonly FieldInfo GameResDurabilityField =
            typeof(GameRes).GetField("_durability", InstancePrivate);
        private static readonly FieldInfo GameBalanceInstanceField =
            typeof(GameBalance).GetField("_instance", StaticPrivate);

        private readonly GameSave save;
        private readonly Item item;
        private readonly FieldInfo gameSaveInventoryField;
        private readonly List<Item> inventory;
        private readonly Item[] inventoryItems;
        private readonly List<Item> toolbelt;
        private readonly Item[] toolbeltItems;
        private readonly List<PlayerBuff> buffs;
        private readonly PlayerBuff[] buffItems;
        private readonly string[] toolbarRoot;
        private readonly string[] toolbar;
        private readonly List<string> unlockedPerks;
        private readonly string[] unlockedPerkIds;
        private readonly GameRes parameters;
        private readonly RawGameResSnapshot parameterSnapshot;
        private readonly int maxHealth;
        private readonly int maxEnergy;
        private readonly int maxSanity;
        private readonly float gameVersion;
        private readonly Vector3 position;
        private readonly GameBalance balance;
        private readonly List<PerkDefinition> perkCatalog;
        private readonly PerkDefinition[] perkDefinitions;
        private readonly string[] perkIds;
        private readonly PerkDefinition[] unlockedDefinitions;
        private readonly RawGameResSnapshot[] unlockedOutputs;

        private NativeBootstrapFreshSourceSnapshot(GameSave save, Item item,
            FieldInfo gameSaveInventoryField, List<Item> inventory,
            Item[] inventoryItems, List<Item> toolbelt, Item[] toolbeltItems,
            List<PlayerBuff> buffs, PlayerBuff[] buffItems,
            string[] toolbarRoot, string[] toolbar,
            List<string> unlockedPerks, string[] unlockedPerkIds,
            GameRes parameters, RawGameResSnapshot parameterSnapshot,
            int maxHealth, int maxEnergy, int maxSanity, float gameVersion,
            Vector3 position, GameBalance balance,
            List<PerkDefinition> perkCatalog,
            PerkDefinition[] perkDefinitions, string[] perkIds,
            PerkDefinition[] unlockedDefinitions,
            RawGameResSnapshot[] unlockedOutputs)
        {
            this.save = save;
            this.item = item;
            this.gameSaveInventoryField = gameSaveInventoryField;
            this.inventory = inventory;
            this.inventoryItems = inventoryItems;
            this.toolbelt = toolbelt;
            this.toolbeltItems = toolbeltItems;
            this.buffs = buffs;
            this.buffItems = buffItems;
            this.toolbarRoot = toolbarRoot;
            this.toolbar = toolbar;
            this.unlockedPerks = unlockedPerks;
            this.unlockedPerkIds = unlockedPerkIds;
            this.parameters = parameters;
            this.parameterSnapshot = parameterSnapshot;
            this.maxHealth = maxHealth;
            this.maxEnergy = maxEnergy;
            this.maxSanity = maxSanity;
            this.gameVersion = gameVersion;
            this.position = position;
            this.balance = balance;
            this.perkCatalog = perkCatalog;
            this.perkDefinitions = perkDefinitions;
            this.perkIds = perkIds;
            this.unlockedDefinitions = unlockedDefinitions;
            this.unlockedOutputs = unlockedOutputs;
        }

        internal GameSave Save => save;
        internal Item Item => item;
        internal GameRes Parameters => parameters;
        internal List<Item> Inventory => inventory;
        internal List<Item> Toolbelt => toolbelt;
        internal List<PlayerBuff> Buffs => buffs;
        internal bool CopyParameterVectors(out string[] keys, out float[] values)
        {
            keys = null;
            values = null;
            if (parameterSnapshot == null ||
                !parameterSnapshot.CopyVectors(out keys, out values))
                return false;
            return true;
        }
        internal string[] ToolbarCopy => (string[])toolbar.Clone();
        internal int MaximumHealth => maxHealth;
        internal int MaximumEnergy => maxEnergy;
        internal int MaximumSanity => maxSanity;
        internal float GameVersion => gameVersion;
        internal Vector3 Position => position;
        internal float Health => parameterSnapshot.Health;
        internal float Money => parameterSnapshot.Money;
        internal float Progress => parameterSnapshot.Progress;
        internal float Durability => parameterSnapshot.Durability;

        internal bool TryGetParameter(string key, float missingDefault,
            out float value, out bool present)
        {
            value = missingDefault;
            present = false;
            return parameterSnapshot != null && parameterSnapshot.TryGet(key,
                missingDefault, out value, out present);
        }

        internal bool TryGetIntegerParameter(string key, int missingDefault,
            out int value)
        {
            value = missingDefault;
            if (parameterSnapshot == null ||
                !parameterSnapshot.TryGet(key, missingDefault, out float raw,
                    out bool present) || !IsFinite(raw) ||
                raw < int.MinValue || raw > int.MaxValue)
                return false;
            value = present ? (int)raw : missingDefault;
            return true;
        }

        internal bool TryCapturePersonalGrantReceipts(
            Func<string, bool> isReceipt,
            Func<bool> isCurrent,
            out List<string> receipts)
        {
            receipts = null;
            if (isReceipt == null || isCurrent == null ||
                parameterSnapshot == null || !isCurrent()) return false;
            var captured = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!parameterSnapshot.CopyVectors(out string[] keys,
                    out float[] values)) return false;
            for (int index = 0; index < keys.Length; index++)
            {
                string key = keys[index];
                if (string.IsNullOrEmpty(key) ||
                    !isCurrent()) return false;
                bool receipt = isReceipt(key);
                if (!isCurrent()) return false;
                if (!receipt) continue;
                if (!parameterSnapshot.TryGet(key, 0f, out float value,
                        out bool present) || !present || !IsFinite(value))
                    return false;
                if (!seen.Add(key) || value < 0.5f)
                    continue;
                captured.Add(key);
            }
            captured.Sort(StringComparer.Ordinal);
            if (!isCurrent()) return false;
            receipts = captured;
            return true;
        }

        internal bool Matches(GameSave candidateSave, Item candidateItem,
            FieldInfo candidateInventoryField)
        {
            try
            {
                if (!ReferenceEquals(candidateSave, save) ||
                    !ReferenceEquals(candidateItem, item) ||
                    !ReferenceEquals(candidateInventoryField,
                        gameSaveInventoryField) ||
                    gameSaveInventoryField == null ||
                    !ReferenceEquals(gameSaveInventoryField.GetValue(save), item) ||
                    !ReferenceEquals(save, this.save) ||
                    !ReferenceEquals(item, this.item) ||
                    !ReferenceEquals(item.inventory, inventory) ||
                    !SameItems(inventory, inventoryItems) || inventory.Count != 0 ||
                    !ReferenceEquals(item.secondary_inventory, toolbelt) ||
                    !SameItems(toolbelt, toolbeltItems) || toolbelt.Count != 0 ||
                    !ReferenceEquals(save.buffs, buffs) ||
                    !SameBuffs(buffs, buffItems) || buffs.Count != 0 ||
                    !ReferenceEquals(save.equipped_items, toolbarRoot) ||
                    !SameStrings(toolbarRoot, toolbar) ||
                    !ReferenceEquals(save.unlocked_perks, unlockedPerks) ||
                    !SameStrings(unlockedPerks, unlockedPerkIds) ||
                    !ReferenceEquals(ItemParametersField?.GetValue(item), parameters) ||
                    !parameterSnapshot.IsStillCurrent(parameters) ||
                    save.max_hp != maxHealth || save.max_energy != maxEnergy ||
                    save.max_sanity != maxSanity ||
                    !SameFloatBits(save.game_version, gameVersion) ||
                    !SameVectorBits(save.player_position, position) ||
                    !ReferenceEquals(GameBalanceInstanceField?.GetValue(null), balance) ||
                    ReferenceEquals(balance, null) ||
                    !ReferenceEquals(balance.perks_data, perkCatalog) ||
                    !SamePerkCatalog(perkCatalog, perkDefinitions, perkIds) ||
                    unlockedPerkIds.Length != unlockedDefinitions.Length ||
                    unlockedPerkIds.Length != unlockedOutputs.Length)
                    return false;
                for (int index = 0; index < unlockedPerkIds.Length; index++)
                {
                    if (!ReferenceEquals(unlockedDefinitions[index],
                            FindPerkDefinition(perkCatalog, unlockedPerkIds[index])) ||
                        !string.Equals(unlockedDefinitions[index]?.id,
                            unlockedPerkIds[index], StringComparison.Ordinal) ||
                        !unlockedOutputs[index].IsStillCurrent(
                            unlockedDefinitions[index]?.output_res))
                        return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryCapture(GameSave save, Item item,
            FieldInfo gameSaveInventoryField, NativeBootstrapOriginCustody.OriginLease origin,
            out NativeBootstrapFreshSourceSnapshot snapshot)
        {
            snapshot = null;
            try
            {
                if (save == null || item == null || gameSaveInventoryField == null ||
                    gameSaveInventoryField.Name != "_inventory" ||
                    gameSaveInventoryField.FieldType != typeof(Item) ||
                    gameSaveInventoryField.IsStatic ||
                    !ReferenceEquals(gameSaveInventoryField.GetValue(save), item) ||
                    ItemParametersField?.FieldType != typeof(GameRes) ||
                    GameResTypesField?.FieldType != typeof(List<string>) ||
                    GameResValuesField?.FieldType != typeof(List<float>) ||
                    GameResHealthField?.FieldType != typeof(float) ||
                    GameResProgressField?.FieldType != typeof(float) ||
                    GameResMoneyField?.FieldType != typeof(float) ||
                    GameResDurabilityField?.FieldType != typeof(float) ||
                    GameBalanceInstanceField?.FieldType != typeof(GameBalance))
                    return false;

                Vector3 originPosition;
                if (origin == null || !origin.IsPassivelyBoundTo(
                        MainGame.me, MainGame.me?.world, MainGame.me?.world_root,
                        out originPosition) ||
                    !SameVectorBits(save.player_position, originPosition))
                    return false;

                List<Item> inventory = item.inventory;
                List<Item> toolbelt = item.secondary_inventory;
                List<PlayerBuff> buffs = save.buffs;
                string[] toolbar = save.equipped_items;
                List<string> unlockedPerks = save.unlocked_perks;
                GameRes parameters = ItemParametersField.GetValue(item) as GameRes;
                if (inventory == null || inventory.Count != 0 || toolbelt == null ||
                    toolbelt.Count != 0 || buffs == null || buffs.Count != 0 ||
                    toolbar == null || toolbar.Length !=
                        GraveyardKeeperCoop.Multiplayer.Characters.CharacterToolbarState.SlotCount ||
                    unlockedPerks == null ||
                    unlockedPerks.Count > MaxAtoms || parameters == null ||
                    !RawGameResSnapshot.TryCapture(parameters,
                        out RawGameResSnapshot parameterSnapshot))
                    return false;

                Item[] inventoryItems = inventory.ToArray();
                Item[] toolbeltItems = toolbelt.ToArray();
                PlayerBuff[] buffItems = buffs.ToArray();
                string[] toolbarValues = (string[])toolbar.Clone();
                string[] perkIds = unlockedPerks.ToArray();
                var seenPerks = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < perkIds.Length; index++)
                    if (string.IsNullOrEmpty(perkIds[index]) ||
                        !seenPerks.Add(perkIds[index]))
                        return false;

                GameBalance balance = GameBalanceInstanceField.GetValue(null) as GameBalance;
                List<PerkDefinition> perkCatalog = balance?.perks_data;
                if (ReferenceEquals(balance, null) || perkCatalog == null ||
                    perkCatalog.Count > MaxAtoms)
                    return false;
                PerkDefinition[] perkDefinitions = perkCatalog.ToArray();
                string[] catalogIds = new string[perkDefinitions.Length];
                for (int index = 0; index < perkDefinitions.Length; index++)
                    catalogIds[index] = perkDefinitions[index]?.id;
                var unlockedDefinitions = new PerkDefinition[perkIds.Length];
                var unlockedOutputs = new RawGameResSnapshot[perkIds.Length];
                for (int index = 0; index < perkIds.Length; index++)
                {
                    PerkDefinition definition = FindPerkDefinition(
                        perkCatalog, perkIds[index]);
                    if (definition == null ||
                        !RawGameResSnapshot.TryCapture(definition.output_res,
                            out unlockedOutputs[index]))
                        return false;
                    unlockedDefinitions[index] = definition;
                }

                snapshot = new NativeBootstrapFreshSourceSnapshot(save, item,
                    gameSaveInventoryField, inventory, inventoryItems, toolbelt,
                    toolbeltItems, buffs, buffItems, toolbar, toolbarValues, unlockedPerks,
                    perkIds, parameters, parameterSnapshot, save.max_hp,
                    save.max_energy, save.max_sanity, save.game_version,
                    originPosition, balance, perkCatalog, perkDefinitions,
                    catalogIds, unlockedDefinitions, unlockedOutputs);
                return snapshot.Matches(save, item, gameSaveInventoryField);
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        private static PerkDefinition FindPerkDefinition(
            List<PerkDefinition> catalog, string id)
        {
            if (catalog == null || id == null) return null;
            PerkDefinition found = null;
            for (int index = 0; index < catalog.Count; index++)
            {
                PerkDefinition candidate = catalog[index];
                if (!string.Equals(candidate?.id, id, StringComparison.Ordinal))
                    continue;
                if (found != null) return null;
                found = candidate;
            }
            return found;
        }

        private static bool SamePerkCatalog(List<PerkDefinition> current,
            PerkDefinition[] expected, string[] ids)
        {
            if (current == null || expected == null || ids == null ||
                current.Count != expected.Length || ids.Length != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!ReferenceEquals(current[index], expected[index]) ||
                    !string.Equals(current[index]?.id, ids[index],
                        StringComparison.Ordinal))
                    return false;
            return true;
        }

        private static bool SameItems(List<Item> current, Item[] expected)
        {
            if (current == null || expected == null || current.Count != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!ReferenceEquals(current[index], expected[index])) return false;
            return true;
        }

        private static bool SameBuffs(List<PlayerBuff> current, PlayerBuff[] expected)
        {
            if (current == null || expected == null || current.Count != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!ReferenceEquals(current[index], expected[index])) return false;
            return true;
        }

        private static bool SameStrings(IList<string> current, string[] expected)
        {
            if (current == null || expected == null || current.Count != expected.Length)
                return false;
            for (int index = 0; index < expected.Length; index++)
                if (!string.Equals(current[index], expected[index],
                        StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool SameFloatBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static bool SameVectorBits(Vector3 left, Vector3 right) =>
            SameFloatBits(left.x, right.x) && SameFloatBits(left.y, right.y) &&
            SameFloatBits(left.z, right.z);

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class RawGameResSnapshot
        {
            private readonly GameRes target;
            private readonly List<string> types;
            private readonly List<float> values;
            private readonly string[] keys;
            private readonly float[] atomValues;
            private readonly float hp;
            private readonly float progress;
            private readonly float money;
            private readonly float durability;

            private RawGameResSnapshot(GameRes target, List<string> types,
                List<float> values, string[] keys, float[] atomValues,
                float hp, float progress, float money, float durability)
            {
                this.target = target;
                this.types = types;
                this.values = values;
                this.keys = keys;
                this.atomValues = atomValues;
                this.hp = hp;
                this.progress = progress;
                this.money = money;
                this.durability = durability;
            }

            internal bool TryGet(string key, float missingDefault,
                out float value, out bool present)
            {
                value = missingDefault;
                present = false;
                if (key == "hp") { value = hp; present = true; return true; }
                if (key == "progress") { value = progress; present = true; return true; }
                if (key == "money") { value = money; present = true; return true; }
                if (key == "durability") { value = durability; present = true; return true; }
                for (int index = 0; index < keys.Length; index++)
                    if (string.Equals(keys[index], key, StringComparison.Ordinal))
                    {
                        value = atomValues[index];
                        present = true;
                        return true;
                    }
                return true;
            }

            internal bool CopyVectors(out string[] copiedKeys,
                out float[] copiedValues)
            {
                copiedKeys = null;
                copiedValues = null;
                if (keys == null || atomValues == null ||
                    keys.Length != atomValues.Length)
                    return false;
                copiedKeys = (string[])keys.Clone();
                copiedValues = (float[])atomValues.Clone();
                return true;
            }

            internal float Health => hp;
            internal float Progress => progress;
            internal float Money => money;
            internal float Durability => durability;

            internal bool IsStillCurrent(GameRes candidate)
            {
                try
                {
                    if (!ReferenceEquals(candidate, target) ||
                        !ReferenceEquals(GameResTypesField?.GetValue(target), types) ||
                        !ReferenceEquals(GameResValuesField?.GetValue(target), values) ||
                        !SameStrings(types, keys) || values == null ||
                        values.Count != atomValues.Length ||
                        !SameFloatBits((float)GameResHealthField?.GetValue(target), hp) ||
                        !SameFloatBits((float)GameResProgressField?.GetValue(target), progress) ||
                        !SameFloatBits((float)GameResMoneyField?.GetValue(target), money) ||
                        !SameFloatBits((float)GameResDurabilityField?.GetValue(target), durability))
                        return false;
                    for (int index = 0; index < atomValues.Length; index++)
                        if (!SameFloatBits(values[index], atomValues[index])) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal static bool TryCapture(GameRes target,
                out RawGameResSnapshot snapshot)
            {
                snapshot = null;
                try
                {
                    if (target == null || GameResTypesField == null ||
                        GameResValuesField == null || GameResHealthField == null ||
                        GameResProgressField == null || GameResMoneyField == null ||
                        GameResDurabilityField == null)
                        return false;
                    var types = GameResTypesField.GetValue(target) as List<string>;
                    var values = GameResValuesField.GetValue(target) as List<float>;
                    if (types == null || values == null || types.Count != values.Count ||
                        types.Count > MaxAtoms) return false;
                    var keys = types.ToArray();
                    var atomValues = values.ToArray();
                    snapshot = new RawGameResSnapshot(target, types, values, keys,
                        atomValues, (float)GameResHealthField.GetValue(target),
                        (float)GameResProgressField.GetValue(target),
                        (float)GameResMoneyField.GetValue(target),
                        (float)GameResDurabilityField.GetValue(target));
                    return snapshot.IsStillCurrent(target);
                }
                catch (Exception) { snapshot = null; return false; }
            }
        }
    }
}
