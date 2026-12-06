using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed partial class NativeFreshPersonalStateSource
    {
        /// <summary>
        /// Materializes a separate inventory record from this private recipe.
        /// The exact one-shot coordinator frame is consumed before any source
        /// currentness check; this never accepts or rewrites a caller-owned Item.
        /// </summary>
        internal bool TryCreateOwnedH1InventoryCandidate(
            NativeCampaignBootstrapCoordinator.H1InventoryFrame frame,
            out Item candidate)
        {
            candidate = null;
            if (frame == null || !frame.TryConsumeInventoryAllocation(this))
                return false;
            if (!IsStillCurrent() || !admission.ValidateContentBoundary(out _))
                return false;

            try
            {
                NativeFreshPersonalStateProducer.NativeFields fields = admission.Fields;
                Item owned = FormatterServices.GetUninitializedObject(typeof(Item)) as Item;
                GameRes ownedParameters = FormatterServices.GetUninitializedObject(
                    typeof(GameRes)) as GameRes;
                SmartExpression self = CloneExpression(item.self_chance);
                SmartExpression common = CloneExpression(item.common_chance);
                if (owned == null || ownedParameters == null || self == null ||
                    common == null)
                    return false;

                fields.ItemId.SetValue(owned, item.id);
                fields.ItemValue.SetValue(owned, item.value);
                fields.ItemMinValue.SetValue(owned, item.min_value);
                fields.ItemMaxValue.SetValue(owned, item.max_value);
                fields.ItemLinkedId.SetValue(owned, item.linked_id);
                fields.ItemSelfChance.SetValue(owned, self);
                fields.ItemCommonChance.SetValue(owned, common);
                fields.ItemChanceGroup.SetValue(owned, item.chance_group);
                fields.ItemIsUnique.SetValue(owned, item.is_unique);
                fields.ItemMultiqualityItems.SetValue(owned,
                    new List<string>(item.multiquality_items));
                fields.ItemEquippedAs.SetValue(owned, item.equipped_as);
                fields.ItemDropZoneId.SetValue(owned, item.drop_zone_id);
                fields.ItemWorkerUniqueId.SetValue(owned, item.worker_unique_id);
                fields.ItemParameters.SetValue(owned, ownedParameters);
                fields.ItemInventory.SetValue(owned, new List<Item>());
                fields.ItemSecondaryInventory.SetValue(owned, new List<Item>());
                fields.ItemSerializeDepth.SetValue(owned,
                    fields.ItemSerializeDepth.GetValue(item));
                fields.ItemSerializedData.SetValue(owned,
                    fields.ItemSerializedData.GetValue(item));
                fields.ItemCachedDropZoneId.SetValue(owned,
                    fields.ItemCachedDropZoneId.GetValue(item));
                fields.ItemCachedWorldZone.SetValue(owned,
                    fields.ItemCachedWorldZone.GetValue(item));
                fields.ItemCachedZoneDurability.SetValue(owned,
                    fields.ItemCachedZoneDurability.GetValue(item));
                fields.ItemSubName.SetValue(owned, item.sub_name);
                fields.ItemDefinitionCache.SetValue(owned,
                    fields.ItemDefinitionCache.GetValue(item));
                fields.ItemDefinitionCacheSet.SetValue(owned,
                    fields.ItemDefinitionCacheSet.GetValue(item));
                fields.ItemDefinitionCacheId.SetValue(owned,
                    fields.ItemDefinitionCacheId.GetValue(item));

                // Item("inventory") normally runs CheckAndInitBagItem before
                // InitPlayersInventory assigns the result to GameSave. Preserve
                // that constructor-time state: a catalog Bag starts with only
                // its native bag-size parameter; absent/non-bag definitions
                // start with empty vectors. The later native writes advance it.
                var ownedKeys = new List<string>();
                var ownedValues = new List<float>();
                if (InventoryDefinitionIsBag)
                {
                    int initialSize = InventoryConstructorSize;
                    if (initialSize <= 0 || initialSize > 4096) return false;
                    ownedKeys.Add("inventory_size");
                    ownedValues.Add(initialSize);
                }
                fields.ResourceTypes.SetValue(ownedParameters, ownedKeys);
                fields.ResourceValues.SetValue(ownedParameters, ownedValues);
                fields.ResourceHealth.SetValue(ownedParameters, 0f);
                fields.ResourceProgress.SetValue(ownedParameters, 0f);
                fields.ResourceMoney.SetValue(ownedParameters, 0f);
                fields.ResourceDurability.SetValue(ownedParameters, 1f);

                if (!frame.BindInventoryCandidate(owned, ownedParameters,
                        ownedKeys, ownedValues))
                    return false;
                candidate = owned;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Applies one exact native InitPlayersInventory write to the private
        /// candidate already bound to the consumed H1 allocation frame. The
        /// coordinator marks the sequence step in progress and checks live
        /// owner/session/target state before calling this method; this method
        /// then reproduces the one field-level GameRes.Set effect without
        /// invoking the patched native setter.
        /// </summary>
        internal bool TryApplyOwnedH1InventoryWrite(
            NativeCampaignBootstrapCoordinator.H1InventoryFrame frame,
            Item candidate,
            NativeCampaignBootstrapCoordinator.H1InventoryWriteKind kind,
            string parameter, float value, int expectedStep)
        {
            if (frame == null || candidate == null || expectedStep < 0 ||
                !frame.IsBoundInventoryCandidate(this, candidate, expectedStep) ||
                !IsStillCurrent() || !admission.ValidateContentBoundary(out _))
                return false;

            try
            {
                int keyIndex;
                NativeFreshPersonalStateProducer.NativeFields fields = admission.Fields;
                GameRes parameters = frame.InventoryParameters;
                List<string> types = frame.InventoryTypes;
                List<float> values = frame.InventoryValues;
                // Currentness and admission above may execute callbacks. Recheck
                // every retained mutable root and save publication afterward,
                // immediately before the first field/vector mutation.
                if (!frame.IsBoundInventoryRootsCurrent(this, candidate,
                        expectedStep) ||
                    !HasExpectedH1InventoryWritePrefix(parameters, types, values,
                        expectedStep))
                    return false;

                switch (kind)
                {
                    case NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.InventorySize:
                        if (expectedStep != 0 || parameter != null ||
                            !TryGetH1ParameterForStep(0, out string sizeKey,
                                out float sizeValue) ||
                            !SameH1Float(value, sizeValue)) return false;
                        parameter = sizeKey;
                        value = sizeValue;
                        break;
                    case NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.Health:
                        if (expectedStep != 1 || parameter != null ||
                            !SameH1Float(value, 100f)) return false;
                        fields.ResourceHealth.SetValue(parameters, value);
                        return true;
                    case NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.Parameter:
                        if (expectedStep < 2 || expectedStep > 9 ||
                            !TryGetH1ParameterForStep(expectedStep,
                                out string expectedParameter, out float expectedValue) ||
                            !string.Equals(parameter, expectedParameter,
                                StringComparison.Ordinal) ||
                            !SameH1Float(value, expectedValue)) return false;
                        break;
                    default:
                        return false;
                }

                int expectedVectorIndex = expectedStep == 0
                    ? 0 : expectedStep - 1;
                keyIndex = types.IndexOf(parameter);
                if (keyIndex < 0)
                {
                    if (types.Count != expectedVectorIndex ||
                        values.Count != types.Count)
                        return false;
                    types.Add(parameter);
                    values.Add(value);
                }
                else
                {
                    if (keyIndex >= values.Count ||
                        keyIndex != expectedVectorIndex)
                        return false;
                    values[keyIndex] = value;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal bool IsExpectedH1InventoryWrite(
            NativeCampaignBootstrapCoordinator.H1InventoryWriteKind kind,
            string parameter, float value, int step)
        {
            if (step == 0)
                return kind == NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.InventorySize &&
                    parameter == null && SameH1Float(value, 20f);
            if (step == 1)
                return kind == NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.Health &&
                    parameter == null && SameH1Float(value, 100f);
            return step >= 2 && step <= 9 &&
                kind == NativeCampaignBootstrapCoordinator.H1InventoryWriteKind.Parameter &&
                TryGetH1ParameterForStep(step, out string expectedKey,
                    out float expectedValue) &&
                string.Equals(parameter, expectedKey, StringComparison.Ordinal) &&
                SameH1Float(value, expectedValue);
        }

        private bool TryGetH1ParameterForStep(int step, out string key,
            out float value)
        {
            key = null;
            value = 0f;
            int sourceIndex = step == 0 ? 0 : step - 1;
            if (step < 0 || step > 9 || sourceIndex >= parameterTypes.Count ||
                sourceIndex >= parameterValues.Count || parameterTypes.Count != 9 ||
                parameterValues.Count != 9) return false;
            key = parameterTypes[sourceIndex];
            value = parameterValues[sourceIndex];
            return !string.IsNullOrEmpty(key);
        }

        internal bool HasExactOwnedH1InventoryRoots(
            NativeCampaignBootstrapCoordinator.H1InventoryFrame frame,
            Item candidate, GameRes exactParameters, List<string> exactTypes,
            List<float> exactValues)
        {
            try
            {
                NativeFreshPersonalStateProducer.NativeFields fields =
                    admission?.Fields;
                return frame != null && candidate != null && fields != null &&
                    ReferenceEquals(NativeFreshPersonalStateProducer
                        .ReadItemParameters(candidate), exactParameters) &&
                    ReferenceEquals(fields.ResourceTypes.GetValue(exactParameters),
                        exactTypes) &&
                    ReferenceEquals(fields.ResourceValues.GetValue(exactParameters),
                        exactValues) &&
                    exactTypes.Count == exactValues.Count &&
                    exactTypes.Count <= 9;
            }
            catch (Exception) { return false; }
        }

        private bool HasExpectedH1InventoryWritePrefix(GameRes parameters,
            List<string> types, List<float> values, int nextStep)
        {
            if (parameters == null || types == null || values == null ||
                types.Count != values.Count || types.GetType() != typeof(List<string>) ||
                values.GetType() != typeof(List<float>)) return false;
            int expectedCount = nextStep == 0
                ? (InventoryDefinitionIsBag ? 1 : 0)
                : nextStep <= 2 ? 1 : nextStep - 1;
            float expectedHealth = nextStep >= 2 ? 100f : 0f;
            NativeFreshPersonalStateProducer.NativeFields fields = admission.Fields;
            if (types.Count != expectedCount ||
                !SameH1Float((float)fields.ResourceHealth.GetValue(parameters), expectedHealth) ||
                !SameH1Float((float)fields.ResourceProgress.GetValue(parameters), 0f) ||
                !SameH1Float((float)fields.ResourceMoney.GetValue(parameters), 0f) ||
                !SameH1Float((float)fields.ResourceDurability.GetValue(parameters), 1f))
                return false;
            for (int index = 0; index < expectedCount; index++)
            {
                if (index >= parameterTypes.Count || index >= parameterValues.Count ||
                    !string.Equals(types[index], parameterTypes[index],
                        StringComparison.Ordinal))
                    return false;
                float expectedValue = nextStep == 0 && index == 0 &&
                    InventoryDefinitionIsBag
                    ? InventoryConstructorSize : parameterValues[index];
                if (!SameH1Float(values[index], expectedValue)) return false;
            }
            return true;
        }

        private static bool SameH1Float(float left, float right) =>
            NativeFreshPersonalStateProducer.FloatBits(left) ==
            NativeFreshPersonalStateProducer.FloatBits(right);

        /// <summary>
        /// Replaces only GameSave.ctor's exact new Item() edge. The constructor
        /// semantics are materialized without the hooked Item/GameRes bodies or
        /// balance lookup: Item("empty", -1), empty roots, durability one, and
        /// an unset definition cache.
        /// </summary>
        internal bool TryCreateOwnedH1EmptyInventory(
            NativeCampaignBootstrapCoordinator.H1GameSaveFrame frame,
            out Item candidate)
        {
            candidate = null;
            if (frame == null || !frame.TryConsumePlaceholderAllocation(this))
                return false;
            if (!IsStillCurrent() || !admission.ValidateContentBoundary(out _))
                return false;
            try
            {
                NativeFreshPersonalStateProducer.NativeFields fields = admission.Fields;
                Item owned = FormatterServices.GetUninitializedObject(typeof(Item)) as Item;
                GameRes ownedParameters = FormatterServices.GetUninitializedObject(
                    typeof(GameRes)) as GameRes;
                SmartExpression self = CreateEmptyExpression();
                SmartExpression common = CreateEmptyExpression();
                if (owned == null || ownedParameters == null || self == null ||
                    common == null)
                    return false;

                fields.ItemId.SetValue(owned, "empty");
                fields.ItemValue.SetValue(owned, -1);
                fields.ItemMinValue.SetValue(owned, null);
                fields.ItemMaxValue.SetValue(owned, null);
                fields.ItemLinkedId.SetValue(owned, -1);
                fields.ItemSelfChance.SetValue(owned, self);
                fields.ItemCommonChance.SetValue(owned, common);
                fields.ItemChanceGroup.SetValue(owned, -1);
                fields.ItemIsUnique.SetValue(owned, false);
                fields.ItemMultiqualityItems.SetValue(owned, new List<string>());
                fields.ItemEquippedAs.SetValue(owned,
                    Enum.ToObject(fields.ItemEquippedAs.FieldType, 0));
                fields.ItemDropZoneId.SetValue(owned, string.Empty);
                fields.ItemWorkerUniqueId.SetValue(owned, -1L);
                fields.ItemParameters.SetValue(owned, ownedParameters);
                fields.ItemInventory.SetValue(owned, new List<Item>());
                fields.ItemSecondaryInventory.SetValue(owned, new List<Item>());
                fields.ItemSerializeDepth.SetValue(owned, 0);
                fields.ItemSerializedData.SetValue(owned, string.Empty);
                fields.ItemCachedDropZoneId.SetValue(owned, string.Empty);
                fields.ItemCachedWorldZone.SetValue(owned, null);
                fields.ItemCachedZoneDurability.SetValue(owned, 1f);
                fields.ItemSubName.SetValue(owned, string.Empty);
                fields.ItemDefinitionCache.SetValue(owned, null);
                fields.ItemDefinitionCacheSet.SetValue(owned, false);
                fields.ItemDefinitionCacheId.SetValue(owned, string.Empty);
                fields.ResourceTypes.SetValue(ownedParameters, new List<string>());
                fields.ResourceValues.SetValue(ownedParameters, new List<float>());
                fields.ResourceHealth.SetValue(ownedParameters, 0f);
                fields.ResourceProgress.SetValue(ownedParameters, 0f);
                fields.ResourceMoney.SetValue(ownedParameters, 0f);
                fields.ResourceDurability.SetValue(ownedParameters, 1f);

                if (!frame.BindPlaceholder(owned)) return false;
                candidate = owned;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static SmartExpression CloneExpression(SmartExpression source)
        {
            if (source == null || source.GetType() != typeof(SmartExpression))
                return null;
            try
            {
                Type type = typeof(SmartExpression);
                FieldInfo[] fields = type.GetFields(BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly);
                var clone = FormatterServices.GetUninitializedObject(type) as
                    SmartExpression;
                if (clone == null) return null;
                for (int index = 0; index < fields.Length; index++)
                {
                    FieldInfo field = fields[index];
                    object value = field.GetValue(source);
                    if (value != null && !field.FieldType.IsValueType &&
                        field.FieldType != typeof(string))
                        return null;
                    field.SetValue(clone, value);
                }
                return clone;
            }
            catch (Exception) { return null; }
        }

        private static SmartExpression CreateEmptyExpression()
        {
            try
            {
                Type type = typeof(SmartExpression);
                var expression = FormatterServices.GetUninitializedObject(type) as
                    SmartExpression;
                FieldInfo text = type.GetField("_expression", BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly);
                if (expression == null || text == null || text.FieldType != typeof(string))
                    return null;
                text.SetValue(expression, string.Empty);
                return expression;
            }
            catch (Exception) { return null; }
        }
    }
}
