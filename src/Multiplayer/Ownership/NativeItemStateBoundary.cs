using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Runtime backing-type gate for the bounded item codec and its callers.
    /// This proves field coverage, not authority to transfer an item or execute
    /// its expressions. In particular a GameRes inside an item uses item atom
    /// semantics; the player bag manifest is reused only for its native shape.
    /// </summary>
    internal static class NativeItemStateBoundary
    {
        private const int MaxNodes = 8192;
        private const int MaxChildren = 1024;
        private const int MaxDepth = 4;
        private const BindingFlags InstanceFields =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo ItemParametersField =
            typeof(Item).GetField("_params", InstanceFields);
        private static readonly FieldInfo ParameterTypesField =
            typeof(GameRes).GetField("_res_type", InstanceFields);
        private static readonly FieldInfo ParameterValuesField =
            typeof(GameRes).GetField("_res_v", InstanceFields);

        private sealed class ItemIdentityComparer : IEqualityComparer<Item>
        {
            internal static readonly ItemIdentityComparer Instance = new ItemIdentityComparer();
            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);
            public int GetHashCode(Item value) => RuntimeHelpers.GetHashCode(value);
        }

        // Session JSON has two fields, but is materialized as a full native Item.
        // Audit both this projection and that full backing type. Never pretend
        // the other 23 fields vanished from the installed game assembly.
        private struct SessionItemFields
        {
#pragma warning disable 0649
            public string id;
            public int value;
#pragma warning restore 0649
        }

        internal static bool EnsureCoverage(ItemOwnershipContext context)
        {
            return EnsureCoverage(context, typeof(Item), typeof(GameRes), out _);
        }

        internal static bool EnsureCoverage(
            ItemOwnershipContext context,
            Type itemType,
            Type parameterType,
            out string error)
        {
            error = string.Empty;
            string payload;
            switch (context)
            {
                case ItemOwnershipContext.CampaignWorldState:
                    payload = StateFieldManifest.ItemCampaignPayloadId;
                    break;
                case ItemOwnershipContext.SteamIdCharacterState:
                    payload = StateFieldManifest.ItemCharacterPayloadId;
                    break;
                case ItemOwnershipContext.SessionActorProjection:
                    if (!StateFieldRecordGuard.EnsureCoverage(
                            StateFieldManifest.ItemSessionPayloadId, typeof(SessionItemFields)) ||
                        !StateFieldRecordGuard.EnsureCoverage(
                            StateFieldManifest.ItemCharacterPayloadId, itemType))
                    {
                        error = "session item projection or native backing fields are unclassified";
                        return false;
                    }
                    payload = StateFieldManifest.ItemCampaignPayloadId;
                    break;
                default:
                    error = "item ownership context is unspecified or unsupported";
                    return false;
            }

            if (!StateFieldRecordGuard.EnsureCoverage(payload, itemType) ||
                !StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, parameterType))
            {
                error = "native item or nested GameRes fields are unclassified";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Check the entire supplied tree before native serialization callbacks
        /// change _serialize_depth/_serialized_data, or an installer publishes it.
        /// Derived runtime types must pass too; auditing only typeof(Item) would
        /// silently miss fields introduced on a child or its parameter bag.
        /// </summary>
        internal static bool TryValidateForInstall(
            Item item, ItemOwnershipContext context, out string error)
        {
            return TryValidateForInstall(item, context, out _, out error);
        }

        internal static bool TryValidateForInstall(
            Item item, ItemOwnershipContext context, out int validatedNodeCount,
            out string error)
        {
            validatedNodeCount = 0;
            if (!EnsureCoverage(context, typeof(Item), typeof(GameRes), out error))
                return false;
            if (item == null)
                return true;

            var pending = new Stack<KeyValuePair<Item, int>>();
            var activePath = new HashSet<Item>(ItemIdentityComparer.Instance);
            int nodeCount = 0;
            pending.Push(new KeyValuePair<Item, int>(item, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                Item current = entry.Key;
                if (entry.Value < 0)
                {
                    activePath.Remove(current);
                    continue;
                }
                if (current == null || entry.Value > MaxDepth ||
                    ++nodeCount > MaxNodes || !activePath.Add(current))
                {
                    error = "native item tree is null, cyclic or exceeds its bounds";
                    return false;
                }
                GameRes parameters = current.GetParams();
                if (parameters == null ||
                    !EnsureCoverage(context, current.GetType(), parameters.GetType(), out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "native item parameter bag is missing";
                    return false;
                }
                // Native InitializeInventoryTillIndex deliberately repeats one
                // empty Item reference across slots. Repeated siblings are safe
                // to encode independently; only ancestor cycles are refused.
                pending.Push(new KeyValuePair<Item, int>(current, -1));
                if (!QueueChildren(current.inventory, entry.Value + 1, pending, false, out error) ||
                    !QueueChildren(current.secondary_inventory, entry.Value + 1, pending, true, out error))
                    return false;
            }
            validatedNodeCount = nodeCount;
            return true;
        }

        /// <summary>
        /// Serializes the native primary-item representation after the caller has
        /// preflighted the complete tree and agreed to represent its secondary
        /// slots in the bounded profile envelope assembled after this callback.
        /// This escape hatch is deliberately internal to the profile tree codec:
        /// ordinary callers must use <see cref="TrySerialize"/> or the root
        /// variant, which refuse any secondary state that would otherwise vanish.
        /// </summary>
        internal static bool TrySerializePrimaryForSecondaryTree(
            Item item, ItemOwnershipContext context, Func<bool> isCurrent,
            out string json, out string error)
        {
            json = string.Empty;
            if (!TryValidateForInstall(item, context, out error))
                return false;
            if (item == null)
                return true;
            if (!IsCurrent(isCurrent))
            {
                error = "captured item tree changed before native serialization";
                return false;
            }
            try
            {
                json = item.ToJSON(0);
                if (!IsCurrent(isCurrent))
                {
                    json = string.Empty;
                    error = "captured item tree changed during native serialization";
                    return false;
                }
                if (!string.IsNullOrEmpty(json))
                {
                    error = string.Empty;
                    return true;
                }
                error = "native item capture produced no JSON";
            }
            catch (Exception)
            {
                error = "native item capture failed";
            }
            json = string.Empty;
            return false;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            if (isCurrent == null) return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Reads the current tree's producer claim, including the raw text of
        /// all four native expressions and the bounded count of diagnostic
        /// parameter atoms. Reading never evaluates expressions or runs
        /// serialization callbacks. Unknown atoms remain non-claims, and the
        /// generation tuple uses the same sentinels and bounds as the document lane.
        /// </summary>
        internal static bool TryClaim(Item item, out ItemProducerClaim claim,
            out string error)
        {
            return TryClaim(item, ItemOwnershipContext.CampaignWorldState,
                out claim, out error);
        }

        internal static bool TryClaim(Item item, ItemOwnershipContext context,
            out ItemProducerClaim claim, out string error)
        {
            return TryClaimCore(item, context, true, MaxDepth,
                out claim, out error);
        }

        /// <summary>
        /// Collects item producer evidence below a native player-root wrapper.
        /// The caller must first validate the wrapper's GameRes with its separate
        /// player-root ownership policy. The root's own parameter bag is therefore
        /// omitted here, while every actual carried Item child is still checked
        /// with the item atom policy and its per-item bound.
        /// </summary>
        internal static bool TryClaimPlayerRoot(Item root,
            ItemOwnershipContext context, out ItemProducerClaim claim,
            out string error)
        {
            return TryClaimPlayerRoot(root, context, allowProfileWrapperDepth: false,
                out claim, out error);
        }

        /// <summary>
        /// Format-20's personal tree adds one native player-root wrapper above
        /// the profile's depth-four item tree. Use the extra level only after
        /// the caller has admitted that format and separately validated the
        /// player GameRes wrapper; the ordinary root check remains depth four.
        /// </summary>
        internal static bool TryClaimPlayerRoot(Item root,
            ItemOwnershipContext context, bool allowProfileWrapperDepth,
            out ItemProducerClaim claim, out string error)
        {
            return TryClaimCore(root, context, false,
                allowProfileWrapperDepth ? MaxDepth + 1 : MaxDepth,
                out claim, out error);
        }

        private static bool TryClaimCore(Item item, ItemOwnershipContext context,
            bool includeRootParameterAtoms, int maxDepth,
            out ItemProducerClaim claim,
            out string error)
        {
            claim = default(ItemProducerClaim);
            try
            {
                return TryReadClaim(item, context, includeRootParameterAtoms, maxDepth,
                    out claim, out error);
            }
            catch (Exception)
            {
                claim = default(ItemProducerClaim);
                error = "native item producer claim could not be read safely";
                return false;
            }
        }

        private static bool TryReadClaim(Item item, ItemOwnershipContext context,
            bool includeRootParameterAtoms, int maxDepth,
            out ItemProducerClaim claim,
            out string error)
        {
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (item == null) return true;

            var pending = new Stack<KeyValuePair<Item, int>>();
            var activePath = new HashSet<Item>(ItemIdentityComparer.Instance);
            int nodeCount = 0;
            var aggregate = new ItemProducerClaimBuilder();
            pending.Push(new KeyValuePair<Item, int>(item, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                Item current = entry.Key;
                if (entry.Value < 0)
                {
                    activePath.Remove(current);
                    continue;
                }
                if (current == null || entry.Value > maxDepth ||
                    ++nodeCount > MaxNodes || !activePath.Add(current))
                {
                    error = "native item tree is null, cyclic or exceeds its bounds";
                    return false;
                }

                if (current.self_chance == null || current.common_chance == null)
                {
                    error = "native item chance expression is missing";
                    return false;
                }
                int unclassifiedAtoms = 0;
                if ((includeRootParameterAtoms || !ReferenceEquals(current, item)) &&
                    !TryReadParameterAtoms(current, context,
                        out unclassifiedAtoms, out error))
                    return false;
                if (!TryAdmitExpression(current.min_value, out ItemExpressionShape minShape,
                        out float minConstant, out error) ||
                    !TryAdmitExpression(current.max_value, out ItemExpressionShape maxShape,
                        out float maxConstant, out error) ||
                    !TryAdmitExpression(current.self_chance, out ItemExpressionShape selfShape,
                        out float selfConstant, out error) ||
                    !TryAdmitExpression(current.common_chance, out ItemExpressionShape commonShape,
                        out float commonConstant, out error))
                    return false;
                var generation = new ItemGenerationTuple
                {
                    LinkedId = current.linked_id,
                    ChanceGroup = current.chance_group,
                    WorkerUniqueId = current.worker_unique_id,
                    IsUnique = current.is_unique,
                    MultiqualityCount = current.multiquality_items == null
                        ? -1 : current.multiquality_items.Count,
                    MinValue = minShape,
                    MinValueConstant = minConstant,
                    MaxValue = maxShape,
                    MaxValueConstant = maxConstant,
                    SelfChance = selfShape,
                    SelfChanceConstant = selfConstant,
                    CommonChance = commonShape,
                    CommonChanceConstant = commonConstant
                };
                if (!ItemGenerationMetadataPolicy.TryValidateTuple(
                        context, in generation,
                        out ItemSemanticsFailure generationFailure))
                {
                    error = "native item generation metadata is not admissible: " +
                        generationFailure;
                    return false;
                }

                int generationFields = 0;
                if (current.linked_id >= 0) generationFields++;
                if (current.chance_group >= 0) generationFields++;
                int definitionFields = 0;
                if (current.is_unique) definitionFields++;
                if (current.multiquality_items != null &&
                    current.multiquality_items.Count > 0) definitionFields++;
                long workerId = current.worker_unique_id > 0
                    ? current.worker_unique_id : 0L;
                int producerTextFields = 0;
                if (generation.MinValue == ItemExpressionShape.ProducerText) producerTextFields++;
                if (generation.MaxValue == ItemExpressionShape.ProducerText) producerTextFields++;
                if (generation.SelfChance == ItemExpressionShape.ProducerText) producerTextFields++;
                if (generation.CommonChance == ItemExpressionShape.ProducerText) producerTextFields++;

                int claimFields = generationFields + definitionFields + producerTextFields +
                    (workerId > 0 ? 1 : 0);
                if (claimFields > 0 || unclassifiedAtoms > 0)
                {
                    var node = new ItemProducerClaim
                    {
                        // Keep the document decoder's semantics: diagnostic
                        // unknown atoms are retained on the claim but never
                        // make an otherwise claim-free item require a producer.
                        Nodes = claimFields > 0 ? 1 : 0,
                        GenerationFields = generationFields,
                        DefinitionFields = definitionFields,
                        ProducerTextFields = producerTextFields,
                        UnclassifiedAtoms = unclassifiedAtoms,
                        WorkerIds = workerId > 0 ? new[] { workerId } : null,
                        WorkerReferences = workerId > 0 ? 1 : 0
                    };
                    if (!aggregate.TryAdd(in node,
                            out ItemProducerFailure claimFailure))
                    {
                        error = "native item producer claim refused: " +
                            ItemProducerCustodyPolicy.Describe(claimFailure);
                        return false;
                    }
                }

                pending.Push(new KeyValuePair<Item, int>(current, -1));
                if (!QueueChildren(current.inventory, entry.Value + 1, pending, false, out error) ||
                    !QueueChildren(current.secondary_inventory, entry.Value + 1, pending, true, out error))
                    return false;
            }
            if (aggregate.TryBuild(out claim, out ItemProducerFailure failure)) return true;
            error = "native item producer claim refused: " +
                ItemProducerCustodyPolicy.Describe(failure);
            return false;
        }

        private static bool TryReadParameterAtoms(Item item,
            ItemOwnershipContext context, out int unclassifiedAtoms,
            out string error)
        {
            unclassifiedAtoms = 0;
            error = string.Empty;
            GameRes parameters = ItemParametersField?.GetValue(item) as GameRes;
            if (parameters == null || ParameterTypesField == null ||
                ParameterValuesField == null ||
                !(ParameterTypesField.GetValue(parameters) is List<string> keys) ||
                !(ParameterValuesField.GetValue(parameters) is List<float> values) ||
                keys.Count != values.Count ||
                keys.Count > ItemParameterAtomPolicy.MaxParameterAtoms)
            {
                error = "native item parameter vectors have an unsupported shape";
                return false;
            }

            return ItemParameterAtomPolicy.TryValidateAtoms(context, keys,
                values, out unclassifiedAtoms, out error);
        }

        /// <summary>
        /// Admits one native expression and classifies its shape. The admission
        /// proves the runtime type's fields are all audited, that every serialized
        /// field is present with its native type, that the values the evaluator
        /// reads directly are finite, and that the cached numeric value agrees
        /// with the serialized text. Reading is all this does: no expression is
        /// parsed or evaluated here.
        /// </summary>
        private static bool TryAdmitExpression(SmartExpression expression,
            out ItemExpressionShape shape, out float constant, out string error)
        {
            shape = ItemExpressionShape.Absent;
            constant = 0f;
            if (ItemExpressionAdmission.TryAdmit(expression, out shape, out constant,
                    out ItemExpressionAdmissionFailure failure))
            {
                error = string.Empty;
                return true;
            }
            error = "native item expression is not admissible: " +
                ItemExpressionAdmission.Describe(failure);
            return false;
        }

        /// <summary>
        /// Checks a native candidate's field coverage and current producer claim
        /// against the supplied target and attribution. This does not install
        /// anything or authenticate the attribution: callers must resolve and
        /// retain their own authority. No live installer uses this overload yet.
        /// </summary>
        internal static bool TryValidateForInstall(
            Item item,
            in ItemInstallTarget target,
            ItemProducerEvidence producer,
            out ItemProducerClaim claim,
            out ItemProducerFailure producerFailure,
            out string error)
        {
            claim = default(ItemProducerClaim);
            producerFailure = ItemProducerFailure.None;
            if (!TryValidateForInstall(item, target.Context, out error))
                return false;
            if (!TryClaim(item, target.Context, out claim, out error))
                return false;
            if (DecideInstall(in claim, in target, producer, out producerFailure,
                    out error))
                return true;
            claim = default(ItemProducerClaim);
            return false;
        }

        /// <summary>
        /// Checks a previously decoded claim and the current native tree. The
        /// detached summary cannot conceal a current worker or expression
        /// claim. This is not an identity or content-hash binding to the JSON.
        /// </summary>
        internal static bool TryValidateForInstall(
            Item item,
            in ItemInstallTarget target,
            in ItemProducerClaim decodedClaim,
            ItemProducerEvidence producer,
            out ItemProducerFailure producerFailure,
            out string error)
        {
            producerFailure = ItemProducerFailure.None;
            if (!TryValidateForInstall(item, target.Context, out error))
                return false;
            if (!TryClaim(item, target.Context, out ItemProducerClaim currentClaim, out error))
                return false;
            if (!DecideInstall(in decodedClaim, in target, producer, out producerFailure,
                    out error))
                return false;
            return DecideInstall(in currentClaim, in target, producer,
                out producerFailure, out error);
        }

        private static bool DecideInstall(
            in ItemProducerClaim claim,
            in ItemInstallTarget target,
            ItemProducerEvidence producer,
            out ItemProducerFailure producerFailure,
            out string error)
        {
            error = string.Empty;
            if (!ItemProducerCustodyPolicy.Decide(in claim, in target, producer,
                    out producerFailure))
            {
                error = "item producer custody refused: " +
                    ItemProducerCustodyPolicy.Describe(producerFailure);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Strict native capture for a leaf, a carried item or any item whose
        /// secondary_inventory the caller does not carry itself. Native
        /// Item.ToJSON writes primary children into _serialized_data and never
        /// writes secondary_inventory, so a non-empty secondary list on any node
        /// would be dropped without a trace. Such a tree is refused before the
        /// first ToJSON (which mutates the serialization caches). The check
        /// walks the same bounds as TryValidateForInstall: depth 4 and 8,192
        /// nodes. The load-side TryValidateForInstall never makes this refusal,
        /// so a save that holds such a list stays loadable.
        /// </summary>
        internal static bool TrySerialize(
            Item item, ItemOwnershipContext context, out string json, out string error)
        {
            return TrySerializeCore(item, context, false, out json, out error);
        }

        /// <summary>
        /// Native capture for a root whose own secondary_inventory the caller
        /// carries separately (a campaign container entry's SecondaryItemJsons,
        /// the player root's toolbelt list). Only the root's own list is exempt:
        /// every other node, including each item inside that list, is refused
        /// when it carries a secondary list the native JSON would drop.
        /// </summary>
        internal static bool TrySerializeRootWithCarriedSecondary(
            Item item, ItemOwnershipContext context, out string json, out string error)
        {
            return TrySerializeCore(item, context, true, out json, out error);
        }

        private static bool TrySerializeCore(
            Item item,
            ItemOwnershipContext context,
            bool rootCarriesSecondary,
            out string json,
            out string error)
        {
            json = string.Empty;
            if (!TryValidateForInstall(item, context, out error))
                return false;
            if (item == null)
                return true;
            // The session projection writes only the definition id and a count
            // of one; it never calls native ToJSON, so no secondary list is
            // dropped from a document it never produces.
            if (context != ItemOwnershipContext.SessionActorProjection &&
                !TryRefuseNestedSecondary(item, rootCarriesSecondary, out error))
                return false;
            try
            {
                // Native Item.ToJSON emits the whole record and mutates its
                // serialization caches. A remote carry visual needs only the
                // definition id and a synthetic count of one; never leak worker
                // links, inventory, GameRes atoms or producer expressions here.
                if (context == ItemOwnershipContext.SessionActorProjection)
                {
                    using (var text = new StringWriter())
                    using (var writer = new JsonTextWriter(text))
                    {
                        writer.WriteStartObject();
                        writer.WritePropertyName("id");
                        writer.WriteValue(item.id);
                        writer.WritePropertyName("value");
                        writer.WriteValue(1);
                        writer.WriteEndObject();
                        writer.Flush();
                        json = text.ToString();
                    }
                    int tokens = 0;
                    if (ItemJsonStateValidation.TryReadEnvelope(json, context,
                            ref tokens, 16, out _, out error))
                        return true;
                    json = string.Empty;
                    return false;
                }
                json = item.ToJSON(0);
                if (!string.IsNullOrEmpty(json))
                    return true;
                error = "native item capture produced no JSON";
            }
            catch (Exception)
            {
                error = "native item capture failed";
            }
            json = string.Empty;
            return false;
        }

        private static string NestedSecondaryBoundsText =>
            "to depth " + MaxDepth + ", " + MaxNodes + " nodes";

        private enum NestedSecondaryScan
        {
            Clear,
            Nested,
            OutOfBounds
        }

        /// <summary>
        /// True when native Item JSON would silently drop a secondary_inventory
        /// item of this tree (see <see cref="TrySerialize"/>), so a caller can
        /// withhold that one container, drop or item before it serializes
        /// anything. It is exactly the refusal's test and nothing more: a tree
        /// that is null, cyclic or past the bounds is not "nested" here (the
        /// serializer refuses it through its own bound checks) and a null slot
        /// carries nothing. Reads lists only; no native callback runs.
        /// </summary>
        internal static bool HasNestedSecondary(Item item, bool rootCarriesSecondary)
        {
            if (item == null)
                return false;
            return ScanNestedSecondary(item, rootCarriesSecondary, out _) ==
                NestedSecondaryScan.Nested;
        }

        private static bool TryRefuseNestedSecondary(
            Item root, bool rootCarriesSecondary, out string error)
        {
            return ScanNestedSecondary(root, rootCarriesSecondary, out error) ==
                NestedSecondaryScan.Clear;
        }

        /// <summary>
        /// Walks the tree the serializer would write. A slot holding null
        /// carries nothing and is ignored (the profile and inventory codecs
        /// write an empty placeholder for it). The walk is bounded by the same
        /// depth and node limits as TryValidateForInstall and fails closed
        /// beyond them.
        /// </summary>
        private static NestedSecondaryScan ScanNestedSecondary(
            Item root, bool rootCarriesSecondary, out string error)
        {
            error = string.Empty;
            var pending = new Stack<KeyValuePair<Item, int>>();
            int nodeCount = 0;
            pending.Push(new KeyValuePair<Item, int>(root, 0));
            while (pending.Count > 0)
            {
                KeyValuePair<Item, int> entry = pending.Pop();
                Item current = entry.Key;
                if (current == null || entry.Value > MaxDepth || ++nodeCount > MaxNodes)
                {
                    error = "native item tree is null or exceeds its bounds (" +
                        NestedSecondaryBoundsText + ") while checking secondary_inventory";
                    return NestedSecondaryScan.OutOfBounds;
                }
                bool isRoot = entry.Value == 0;
                List<Item> secondary = current.secondary_inventory;
                if (!(isRoot && rootCarriesSecondary) && HasSecondaryItem(secondary))
                {
                    error = "native item JSON cannot carry a nested secondary_inventory (" +
                        (isRoot ? "root" : "depth " + entry.Value) + " item '" +
                        (current.id ?? string.Empty) + "' holds " + secondary.Count +
                        " secondary slot(s); checked " + NestedSecondaryBoundsText + ")";
                    return NestedSecondaryScan.Nested;
                }
                List<Item> primary = current.inventory;
                if (primary != null)
                {
                    if (primary.Count > MaxChildren)
                    {
                        error = "native item tree has too many children (" +
                            NestedSecondaryBoundsText + ")";
                        return NestedSecondaryScan.OutOfBounds;
                    }
                    for (int i = 0; i < primary.Count; i++)
                        pending.Push(new KeyValuePair<Item, int>(primary[i], entry.Value + 1));
                }
                // A secondary list is exempt only at the root. The items inside
                // it are still nodes of the tree: their own lists are refused.
                if (isRoot && rootCarriesSecondary && secondary != null)
                {
                    if (secondary.Count > MaxChildren)
                    {
                        error = "native item tree has too many children (" +
                            NestedSecondaryBoundsText + ")";
                        return NestedSecondaryScan.OutOfBounds;
                    }
                    for (int i = 0; i < secondary.Count; i++)
                        if (secondary[i] != null)
                            pending.Push(new KeyValuePair<Item, int>(secondary[i], entry.Value + 1));
                }
            }
            return NestedSecondaryScan.Clear;
        }

        private static bool HasSecondaryItem(List<Item> secondary)
        {
            if (secondary == null)
                return false;
            for (int i = 0; i < secondary.Count; i++)
                if (secondary[i] != null)
                    return true;
            return false;
        }

        private static bool QueueChildren(
            List<Item> children, int depth, Stack<KeyValuePair<Item, int>> pending,
            bool allowEmptySlots,
            out string error)
        {
            error = string.Empty;
            if (children == null)
                return true;
            if (children.Count > MaxChildren || pending.Count + children.Count > MaxNodes)
            {
                error = "native item tree has too many children";
                return false;
            }
            for (int i = 0; i < children.Count; i++)
            {
                // Secondary slots are serialized separately by the profile and
                // inventory codecs, where a null slot has an empty placeholder.
                // Item.OnBeforeSerialize never visits secondary_inventory.
                if (allowEmptySlots && children[i] == null)
                    continue;
                pending.Push(new KeyValuePair<Item, int>(children[i], depth));
            }
            return true;
        }
    }
}
