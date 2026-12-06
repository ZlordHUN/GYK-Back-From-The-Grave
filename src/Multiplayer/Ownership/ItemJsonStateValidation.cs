using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Validates the serialized state Unity will actually consume, before Item's
    /// deserialization callbacks run. This is value/encoding validation, NOT proof
    /// of an item's producer, its custody, or permission to mutate its container.
    /// In particular, never evaluate received SmartExpressions to validate them.
    /// </summary>
    internal static class ItemJsonStateValidation
    {
        internal static bool TryReadEnvelope(
            string json,
            ItemOwnershipContext context,
            ref int tokenCount,
            int maxTokens,
            out string serializedChildren,
            out string error)
            => TryReadEnvelope(json, context, ref tokenCount, maxTokens,
                out serializedChildren, out _, out error);

        /// <summary>
        /// Reads one item envelope and reports the producer claim it carries.
        /// The claim is descriptive ground truth about the document plus the
        /// bounded count of atoms no policy classifies; it is never authority to
        /// install, and <see cref="ItemProducerCustodyPolicy.Decide"/> decides custody.
        /// </summary>
        internal static bool TryReadEnvelope(
            string json,
            ItemOwnershipContext context,
            ref int tokenCount,
            int maxTokens,
            out string serializedChildren,
            out ItemProducerClaim claim,
            out string error)
        {
            serializedChildren = string.Empty;
            claim = default(ItemProducerClaim);
            error = string.Empty;
            if (context == ItemOwnershipContext.Unspecified ||
                string.IsNullOrWhiteSpace(json) || tokenCount < 0 ||
                maxTokens <= 0 || tokenCount > maxTokens)
            {
                error = "item state has invalid context or bounds";
                return false;
            }

            if (!ItemJsonSyntaxValidation.IsValid(json, 32, out error))
                return false;

            using (var text = new StringReader(json))
            using (var reader = new JsonTextReader(text))
            {
                reader.MaxDepth = 32;
                reader.DateParseHandling = DateParseHandling.None;
                reader.FloatParseHandling = FloatParseHandling.Double;
                var state = new StateReader(reader, tokenCount, maxTokens);
                try
                {
                    state.ReadRequired();
                    state.ReadItem(context, out string children, out claim);
                    if (state.ReadNext())
                        throw new InvalidDataException("item JSON contains trailing data");
                    serializedChildren = children;
                    return true;
                }
                catch (InvalidDataException ex)
                {
                    claim = default(ItemProducerClaim);
                    error = ex.Message;
                    return false;
                }
                catch (Exception)
                {
                    // Parser exceptions can contain arbitrary input. Never relay it
                    // into logs, and never publish partially validated child data.
                    claim = default(ItemProducerClaim);
                    error = "item JSON could not be read safely";
                    return false;
                }
                finally
                {
                    tokenCount = state.TokenCount;
                }
            }
        }

        private sealed class StateReader
        {
            private readonly JsonTextReader reader;
            private readonly int maxTokens;
            internal int TokenCount { get; private set; }

            internal StateReader(JsonTextReader reader, int count, int limit)
            {
                this.reader = reader;
                TokenCount = count;
                maxTokens = limit;
            }

            internal bool ReadNext()
            {
                if (!reader.Read())
                    return false;
                if (TokenCount >= maxTokens)
                    throw new InvalidDataException("item JSON has too many tokens");
                TokenCount++;
                if (reader.TokenType == JsonToken.Comment)
                    throw new InvalidDataException("comments are not valid in item JSON");
                return true;
            }

            internal void ReadRequired()
            {
                if (!ReadNext())
                    throw new InvalidDataException("item JSON is incomplete");
            }

            private void Require(JsonToken token)
            {
                if (reader.TokenType != token)
                    throw new InvalidDataException("item JSON field has an invalid type");
            }

            private string Property(HashSet<string> seen)
            {
                Require(JsonToken.PropertyName);
                string name = (string)reader.Value;
                if (string.IsNullOrEmpty(name) || !seen.Add(name))
                    throw new InvalidDataException("item JSON repeats a field");
                ReadRequired();
                return name;
            }

            internal void ReadItem(
                ItemOwnershipContext context,
                out string serializedChildren,
                out ItemProducerClaim claim)
            {
                Require(JsonToken.StartObject);
                serializedChildren = string.Empty;
                claim = default(ItemProducerClaim);
                int unclassifiedAtoms = 0;
                var generation = new ItemGenerationTuple
                {
                    LinkedId = -1,
                    ChanceGroup = -1,
                    WorkerUniqueId = -1L
                };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (ReadNext() && reader.TokenType != JsonToken.EndObject)
                {
                    string name = Property(seen);
                    if (!StateOwnershipPolicy.TryClassifyExactItemField(
                            context, name, out StateOwnershipRule _))
                        throw new InvalidDataException("item JSON contains an unclassified root field");
                    // The field manifest is the second authority: a field the
                    // policy knows but the manifest does not admit in this
                    // context is refused before any Item is materialized, so the
                    // decoder cannot accept state with no declared owner.
                    StateFieldRule fieldRule;
                    string payloadId =
                        StateFieldManifest.PayloadIdForItemContext(context);
                    if (string.IsNullOrEmpty(payloadId) ||
                        !StateFieldManifest.TryGetRule(
                            payloadId, name, out fieldRule) ||
                        !fieldRule.Serialized)
                    {
                        throw new InvalidDataException(
                            "item JSON contains a nonserialized field");
                    }

                    switch (name)
                    {
                        case "id":
                        case "drop_zone_id":
                        case "sub_name":
                            ReadString(true);
                            break;
                        case "value":
                            ReadInteger(int.MinValue, int.MaxValue);
                            break;
                        case "linked_id":
                            generation.LinkedId =
                                (int)ReadInteger(int.MinValue, int.MaxValue);
                            break;
                        case "chance_group":
                            generation.ChanceGroup =
                                (int)ReadInteger(int.MinValue, int.MaxValue);
                            break;
                        case "_serialize_depth":
                            ReadInteger(int.MinValue, int.MaxValue);
                            break;
                        case "worker_unique_id":
                            generation.WorkerUniqueId = ReadInteger(
                                long.MinValue,
                                long.MaxValue);
                            break;
                        case "equipped_as":
                            long equipment = ReadInteger(0, 13);
                            // ItemDefinition.EquipmentType has a gap from 7 to 11.
                            if (equipment > 6 && equipment < 12)
                                throw new InvalidDataException("item equipment type is undefined");
                            break;
                        case "is_unique":
                            Require(JsonToken.Boolean);
                            generation.IsUnique = (bool)reader.Value;
                            break;
                        case "min_value":
                        case "max_value":
                        case "self_chance":
                        case "common_chance":
                            {
                                bool simplified;
                                float cached;
                                string expression = ReadExpression(
                                    name == "min_value" || name == "max_value",
                                    out simplified,
                                    out cached);
                                bool present = expression != null;
                                float constant;
                                ItemExpressionShape shape =
                                    ItemGenerationMetadataPolicy
                                        .ClassifyExpression(
                                            present,
                                            expression,
                                            simplified,
                                            cached,
                                            out constant);
                                if (name == "min_value")
                                {
                                    generation.MinValue = shape;
                                    generation.MinValueConstant = constant;
                                }
                                else if (name == "max_value")
                                {
                                    generation.MaxValue = shape;
                                    generation.MaxValueConstant = constant;
                                }
                                else if (name == "self_chance")
                                {
                                    generation.SelfChance = shape;
                                    generation.SelfChanceConstant = constant;
                                }
                                else
                                {
                                    generation.CommonChance = shape;
                                    generation.CommonChanceConstant = constant;
                                }
                            }
                            break;
                        case "multiquality_items":
                            generation.MultiqualityCount =
                                ReadStringArray(false).Count;
                            break;
                        case "_params":
                            ReadParameters(context, out int unclassified);
                            unclassifiedAtoms += unclassified;
                            break;
                        case "_serialized_data":
                            serializedChildren = ReadString(true) ?? string.Empty;
                            break;
                        default:
                            // inventory/secondary_inventory and the remaining
                            // derived caches are NOT emitted by Item.ToJSON.
                            // Unity ignores them; accepting them would silently
                            // discard state rather than preserving an item tree.
                            throw new InvalidDataException("item JSON contains a nonserialized field");
                    }
                }
                Require(JsonToken.EndObject);

                // The metadata tuple is a generation claim. It is coherence
                // checked in every context, and a claim is classified so an
                // installer can demand the producer or worker-custody evidence
                // it needs. This decoder never grants that authority itself.
                if (!ItemGenerationMetadataPolicy.TryValidateTuple(
                        context,
                        in generation,
                        out ItemSemanticsFailure generationFailure))
                {
                    throw new InvalidDataException(
                        "item generation metadata is not admissible: " +
                        generationFailure);
                }
                claim = BuildClaim(in generation, unclassifiedAtoms);
            }

            /// <summary>
            /// The claim one envelope carries, bounded and split by what it
            /// proves. The counters mirror the audited
            /// <see cref="ItemGenerationTuple.ClaimsProducer"/> shape: a resolved
            /// numeric constant on its own is not a claim, the absent sentinels
            /// are not claims, and a worker reference is remembered by identity.
            /// </summary>
            private static ItemProducerClaim BuildClaim(
                in ItemGenerationTuple generation,
                int unclassifiedAtoms)
            {
                int generationFields = 0;
                if (generation.LinkedId >= 0) generationFields++;
                if (generation.ChanceGroup >= 0) generationFields++;

                int definitionFields = 0;
                if (generation.IsUnique) definitionFields++;
                if (generation.MultiqualityCount > 0) definitionFields++;

                int producerText = 0;
                if (generation.MinValue == ItemExpressionShape.ProducerText) producerText++;
                if (generation.MaxValue == ItemExpressionShape.ProducerText) producerText++;
                if (generation.SelfChance == ItemExpressionShape.ProducerText) producerText++;
                if (generation.CommonChance == ItemExpressionShape.ProducerText) producerText++;

                long workerId = generation.WorkerUniqueId > 0
                    ? generation.WorkerUniqueId : 0L;
                int workerReferences = workerId > 0 ? 1 : 0;

                // An unclassified atom is reported but is not itself a claim: it
                // must never make an item require a producer. Only generation
                // metadata, unresolved expression text and a worker reference do.
                int claims = generationFields + definitionFields + producerText +
                    workerReferences;
                return new ItemProducerClaim
                {
                    Nodes = claims > 0 ? 1 : 0,
                    GenerationFields = generationFields,
                    DefinitionFields = definitionFields,
                    ProducerTextFields = producerText,
                    UnclassifiedAtoms = unclassifiedAtoms,
                    WorkerIds = workerId > 0 ? new[] { workerId } : null,
                    WorkerReferences = workerReferences
                };
            }

            private string ReadString(bool allowNull)
            {
                if (allowNull && reader.TokenType == JsonToken.Null)
                    return null;
                Require(JsonToken.String);
                return (string)reader.Value;
            }

            private long ReadInteger(long minimum, long maximum)
            {
                Require(JsonToken.Integer);
                // Oversized JSON integers may be BigInteger, never a CLR Int64.
                if (!(reader.Value is long))
                    throw new InvalidDataException("item integer exceeds its storage range");
                long value = (long)reader.Value;
                if (value < minimum || value > maximum)
                    throw new InvalidDataException("item integer exceeds its storage range");
                return value;
            }

            private float ReadFloat()
            {
                if (reader.TokenType != JsonToken.Integer && reader.TokenType != JsonToken.Float)
                    throw new InvalidDataException("item scalar is not numeric");
                if (!(reader.Value is long) && !(reader.Value is double))
                    throw new InvalidDataException("item scalar exceeds its storage range");
                double value = Convert.ToDouble(reader.Value, CultureInfo.InvariantCulture);
                float stored = (float)value;
                if (double.IsNaN(value) || double.IsInfinity(value) ||
                    float.IsNaN(stored) || float.IsInfinity(stored))
                    throw new InvalidDataException("item scalar is not finite in game storage");
                return stored;
            }

            private List<string> ReadStringArray(bool parameterKeys)
            {
                Require(JsonToken.StartArray);
                var result = new List<string>();
                var seen = parameterKeys ? new HashSet<string>(StringComparer.Ordinal) : null;
                int maximum = parameterKeys
                    ? ItemParameterAtomPolicy.MaxParameterAtoms
                    : ItemGenerationMetadataPolicy.MaxMultiqualityItems;
                while (ReadNext() && reader.TokenType != JsonToken.EndArray)
                {
                    // Bound allocations while reading, not only after the whole
                    // document has accumulated an attacker-controlled vector.
                    if (result.Count >= maximum)
                        throw new InvalidDataException("item string vector exceeds its bound");
                    string value = ReadString(false);
                    if (parameterKeys &&
                        (string.IsNullOrEmpty(value) || !seen.Add(value) ||
                         value == "hp" || value == "progress" || value == "money" || value == "durability"))
                        throw new InvalidDataException("item parameters have duplicate or shadowed keys");
                    result.Add(value);
                }
                Require(JsonToken.EndArray);
                return result;
            }

            private List<float> ReadFloatList()
            {
                Require(JsonToken.StartArray);
                var result = new List<float>();
                while (ReadNext() && reader.TokenType != JsonToken.EndArray)
                {
                    result.Add(ReadFloat());
                    if (result.Count >
                        ItemParameterAtomPolicy.MaxParameterAtoms)
                    {
                        throw new InvalidDataException(
                            "item parameter vector exceeds its bound");
                    }
                }
                Require(JsonToken.EndArray);
                return result;
            }

            private void ReadParameters(
                ItemOwnershipContext context,
                out int unclassifiedAtoms)
            {
                unclassifiedAtoms = 0;
                Require(JsonToken.StartObject);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                List<string> keys = null;
                List<float> values = null;
                bool hasKeys = false;
                bool hasValues = false;
                while (ReadNext() && reader.TokenType != JsonToken.EndObject)
                {
                    switch (Property(seen))
                    {
                        case "_res_type":
                            keys = ReadStringArray(true);
                            hasKeys = true;
                            break;
                        case "_res_v":
                            values = ReadFloatList();
                            hasValues = true;
                            break;
                        case "_hp":
                        case "_progress":
                        case "_money":
                        case "_durability":
                            // Campaign WGO GameRes writes bypass Item's clamping
                            // properties. Do not impose character-only ranges here.
                            ReadFloat();
                            break;
                        default:
                            throw new InvalidDataException("item parameters contain an unknown field");
                    }
                }
                Require(JsonToken.EndObject);
                if (!hasKeys || !hasValues || keys.Count != values.Count ||
                    keys.Count > ItemParameterAtomPolicy.MaxParameterAtoms)
                    throw new InvalidDataException("item parameter vectors do not have exact parity");

                // Every atom is classified in the item's concrete context before
                // any Item exists. An atom that is positively owned by another
                // lane refuses the bag; an atom no policy knows is reported and
                // admitted structurally, because the asset-derived vocabulary is
                // not yet exhaustive and no unknown atom may silently acquire an
                // owner or install authority.
                if (!ItemParameterAtomPolicy.TryValidateAtoms(
                        context,
                        keys,
                        values,
                        out unclassifiedAtoms,
                        out string atomError))
                {
                    throw new InvalidDataException(atomError);
                }
            }

            private string ReadExpression(
                bool allowNull,
                out bool simplified,
                out float cached)
            {
                simplified = false;
                cached = 0f;
                if (allowNull && reader.TokenType == JsonToken.Null)
                    return null;
                Require(JsonToken.StartObject);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string expression = string.Empty;
                while (ReadNext() && reader.TokenType != JsonToken.EndObject)
                {
                    switch (Property(seen))
                    {
                        case "_expression":
                            expression = ReadString(true) ?? string.Empty;
                            break;
                        case "_simplified":
                            Require(JsonToken.Boolean);
                            simplified = (bool)reader.Value;
                            break;
                        case "_simpified_float":
                            cached = ReadFloat();
                            break;
                        case "default_value":
                            ReadFloat();
                            break;
                        default:
                            throw new InvalidDataException("item expression contains an unknown field");
                    }
                }
                Require(JsonToken.EndObject);
                // SmartExpression.FromString uses this exact numeric parser. A
                // cached value must not contradict its serialized expression.
                // Non-numeric producer expressions remain opaque: parsing or
                // evaluating them could mutate game state, and source authority
                // requires a separate trusted producer tuple, not a text filter.
                if (simplified &&
                    (!float.TryParse(expression, NumberStyles.Any, CultureInfo.InvariantCulture, out float numeric) ||
                     float.IsNaN(numeric) || float.IsInfinity(numeric) || numeric != cached))
                    throw new InvalidDataException("item expression cache disagrees with its literal");
                return expression;
            }
        }
    }
}
