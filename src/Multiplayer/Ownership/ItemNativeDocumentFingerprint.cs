using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The native-serialization half of exact document equivalence. It asks the
    /// admitted tree, including every secondary slot, to serialize itself through
    /// the native Item serializer, then compares the serialized tree with the
    /// received documents using a bounded semantic fingerprint. It accepts
    /// supported child-wrapper spellings, omitted native defaults and
    /// equivalent native float encodings while retaining every item-state field.
    /// The separate ItemDocumentFingerprint remains byte-exact evidence that
    /// the offered strings are the original operation input.
    /// </summary>
    internal sealed class ItemNativeDocumentFingerprint
    {
        private const int MaximumDocumentUtf8Bytes = 1024 * 1024;
        private const int MaximumSecondaryDocuments = 256;
        private const long MaximumTotalUtf8Bytes = 4L * 1024 * 1024;
        private const int MaximumNodes = 8192;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        private readonly ItemOwnershipContext context;
        private readonly byte[] digest;

        private ItemNativeDocumentFingerprint(
            ItemOwnershipContext context, byte[] digest)
        {
            this.context = context;
            this.digest = digest;
        }

        internal static bool TryCreate(
            Item item,
            ItemOwnershipContext context,
            out ItemNativeDocumentFingerprint fingerprint,
            out string error)
        {
            fingerprint = null;
            error = "the admitted native item is absent";
            if (item == null) return false;

            try
            {
                // The admitted root carries its own secondary list below, one
                // document per slot. Each slot is serialized strictly, so a
                // list nested inside the root or inside a slot is refused.
                if (!NativeItemStateBoundary.TrySerializeRootWithCarriedSecondary(
                        item, context, out string primaryJson, out error) ||
                    string.IsNullOrEmpty(primaryJson))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the admitted native item produced no document";
                    return false;
                }

                List<Item> candidateSecondaries = item.secondary_inventory;
                if (candidateSecondaries != null &&
                    candidateSecondaries.Count > MaximumSecondaryDocuments)
                {
                    error = "the admitted native item has too many secondary slots";
                    return false;
                }

                List<string> serializedSecondaries = null;
                if (candidateSecondaries != null)
                {
                    serializedSecondaries = new List<string>(candidateSecondaries.Count);
                    for (int i = 0; i < candidateSecondaries.Count; i++)
                    {
                        Item secondary = candidateSecondaries[i];
                        if (secondary == null)
                        {
                            serializedSecondaries.Add(null);
                            continue;
                        }
                        if (!NativeItemStateBoundary.TrySerialize(secondary, context,
                                out string secondaryJson, out error) ||
                            string.IsNullOrEmpty(secondaryJson))
                        {
                            if (string.IsNullOrEmpty(error))
                                error = "an admitted native secondary item produced no document";
                            return false;
                        }
                        serializedSecondaries.Add(secondaryJson);
                    }
                }

                if (!TryComputeSemanticDigest(context, primaryJson,
                        serializedSecondaries, out byte[] digest, out error))
                    return false;
                fingerprint = new ItemNativeDocumentFingerprint(context, digest);
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                fingerprint = null;
                error = "the admitted native item could not be serialized safely";
                return false;
            }
        }

        /// <summary>
        /// Compares the native candidate with the original documents by item
        /// state, allowing equivalent formatting of supported nested child
        /// wrappers, omitted native defaults and numeric float encodings.
        /// Callers first compare these inputs with the captured byte-exact
        /// ItemDocumentFingerprint.
        /// </summary>
        internal bool Matches(
            string itemJson,
            IList<string> secondaryItemJsons)
        {
            if (!TryComputeSemanticDigest(context, itemJson, secondaryItemJsons,
                    out byte[] current, out _))
                return false;
            return SameBytes(digest, current);
        }

        private static bool TryComputeSemanticDigest(
            ItemOwnershipContext context,
            string primaryJson,
            IList<string> secondaryJsons,
            out byte[] digest,
            out string error)
        {
            digest = null;
            error = "the received item document is absent";
            if (string.IsNullOrEmpty(primaryJson)) return false;
            if (secondaryJsons != null &&
                secondaryJsons.Count > MaximumSecondaryDocuments)
            {
                error = "the received item document has too many secondary slots";
                return false;
            }

            try
            {
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer, Utf8, true))
                {
                    writer.Write((ushort)1); // Semantic format version.
                    long totalBytes = 0;
                    int totalNodes = 0;
                    if (!TryAppendTree(writer, context, primaryJson,
                            ref totalBytes, ref totalNodes, out error))
                        return false;

                    int secondaryCount = secondaryJsons == null ? 0 : secondaryJsons.Count;
                    writer.Write(secondaryCount);
                    for (int i = 0; i < secondaryCount; i++)
                    {
                        string secondaryJson = secondaryJsons[i];
                        bool present = !string.IsNullOrEmpty(secondaryJson);
                        writer.Write(present ? (byte)1 : (byte)0);
                        if (present && !TryAppendTree(writer, context, secondaryJson,
                                ref totalBytes, ref totalNodes, out error))
                            return false;
                    }
                    writer.Flush();
                    using (SHA256 hash = SHA256.Create())
                        digest = hash.ComputeHash(buffer.ToArray());
                }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                digest = null;
                error = "the item document could not be compared safely";
                return false;
            }
        }

        private static bool TryAppendTree(
            BinaryWriter writer,
            ItemOwnershipContext context,
            string rootJson,
            ref long totalBytes,
            ref int totalNodes,
            out string error)
        {
            error = "the item document exceeds its byte bound";
            if (!BoundedItemJson.TryGetSerializedTreeNodes(rootJson, context,
                    out string[] documents, out int[][] childIndexes, out error))
                return false;
            if (documents == null || childIndexes == null ||
                documents.Length == 0 || documents.Length != childIndexes.Length ||
                documents.Length > MaximumNodes - totalNodes)
            {
                error = "the item document exceeds its node bound";
                return false;
            }
            totalNodes += documents.Length;

            var nodeDigests = new byte[documents.Length][];
            for (int i = documents.Length - 1; i >= 0; i--)
            {
                string json = documents[i];
                int bytes = Utf8.GetByteCount(json);
                if (bytes <= 0 || bytes > MaximumDocumentUtf8Bytes ||
                    bytes > MaximumTotalUtf8Bytes - totalBytes)
                {
                    error = "the item document exceeds its byte bound";
                    return false;
                }
                totalBytes += bytes;
                if (!TryCanonicalizeEnvelope(json, out byte[] fields, out error))
                    return false;

                int[] children = childIndexes[i];
                if (children == null || children.Length > 1024)
                {
                    error = "the item document exceeds its child bound";
                    return false;
                }
                using (var nodeBuffer = new MemoryStream())
                using (var nodeWriter = new BinaryWriter(nodeBuffer, Utf8, true))
                {
                    nodeWriter.Write(fields.Length);
                    nodeWriter.Write(fields);
                    nodeWriter.Write(children.Length);
                    for (int child = 0; child < children.Length; child++)
                    {
                        int childIndex = children[child];
                        if (childIndex <= i || childIndex >= documents.Length ||
                            nodeDigests[childIndex] == null)
                        {
                            error = "the item document has invalid child indexes";
                            return false;
                        }
                        nodeWriter.Write(nodeDigests[childIndex]);
                    }
                    nodeWriter.Flush();
                    using (SHA256 hash = SHA256.Create())
                        nodeDigests[i] = hash.ComputeHash(nodeBuffer.ToArray());
                }
            }

            writer.Write(nodeDigests[0]);
            error = string.Empty;
            return true;
        }

        private static bool TryCanonicalizeEnvelope(
            string json, out byte[] canonical, out string error)
        {
            canonical = null;
            error = "the item document could not be normalized safely";
            using (var text = new StringReader(json))
            using (var reader = new JsonTextReader(text))
            using (var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture))
            using (var writer = new JsonTextWriter(output))
            {
                reader.DateParseHandling = DateParseHandling.None;
                reader.FloatParseHandling = FloatParseHandling.Double;
                reader.MaxDepth = 32;
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                {
                    error = "the item document is not an object";
                    return false;
                }
                JObject envelope = JObject.Load(reader);
                if (reader.Read())
                {
                    error = "the item document contains trailing data";
                    return false;
                }
                envelope.Remove("_serialize_depth");
                envelope.Remove("_serialized_data");
                NormalizeNativeDefaults(envelope);
                WriteCanonicalToken(writer, envelope);
                writer.Flush();
                canonical = Utf8.GetBytes(output.ToString());
                if (canonical.Length > MaximumDocumentUtf8Bytes)
                {
                    canonical = null;
                    error = "the normalized item document exceeds its byte bound";
                    return false;
                }
                error = string.Empty;
                return true;
            }
        }

        private static void NormalizeNativeDefaults(JObject envelope)
        {
            SetDefault(envelope, "id", JValue.CreateString("empty"));
            SetDefault(envelope, "value", new JValue(-1));
            SetDefault(envelope, "min_value", JValue.CreateNull());
            SetDefault(envelope, "max_value", JValue.CreateNull());
            SetDefault(envelope, "linked_id", new JValue(-1));
            SetDefault(envelope, "self_chance", CreateEmptyExpression());
            SetDefault(envelope, "common_chance", CreateEmptyExpression());
            SetDefault(envelope, "chance_group", new JValue(-1));
            SetDefault(envelope, "is_unique", new JValue(false));
            SetDefault(envelope, "multiquality_items", new JArray());
            SetDefault(envelope, "equipped_as", new JValue(0));
            SetDefault(envelope, "drop_zone_id", JValue.CreateString(string.Empty));
            SetDefault(envelope, "worker_unique_id", new JValue(-1L));
            SetDefault(envelope, "_params", CreateEmptyParameters());
            SetDefault(envelope, "sub_name", JValue.CreateString(string.Empty));

            if (envelope["_params"] is JObject parameters)
            {
                SetDefault(parameters, "_res_type", new JArray());
                SetDefault(parameters, "_res_v", new JArray());
                SetDefault(parameters, "_hp", new JValue(0f));
                SetDefault(parameters, "_progress", new JValue(0f));
                SetDefault(parameters, "_money", new JValue(0f));
                SetDefault(parameters, "_durability", new JValue(0f));
                NormalizeFloatArray(parameters["_res_v"]);
                NormalizeFloat(parameters, "_hp");
                NormalizeFloat(parameters, "_progress");
                NormalizeFloat(parameters, "_money");
                NormalizeFloat(parameters, "_durability");
            }
            NormalizeExpression(envelope["min_value"]);
            NormalizeExpression(envelope["max_value"]);
            NormalizeExpression(envelope["self_chance"]);
            NormalizeExpression(envelope["common_chance"]);
        }

        private static JObject CreateEmptyParameters() => new JObject
        {
            ["_res_type"] = new JArray(),
            ["_res_v"] = new JArray(),
            ["_hp"] = 0f,
            ["_progress"] = 0f,
            ["_money"] = 0f,
            ["_durability"] = 0f
        };

        private static JObject CreateEmptyExpression() => new JObject
        {
            ["_expression"] = JValue.CreateNull(),
            ["_simplified"] = false,
            ["_simpified_float"] = 0f,
            ["default_value"] = 0f
        };

        private static void NormalizeExpression(JToken token)
        {
            if (!(token is JObject expression)) return;
            SetDefault(expression, "_expression", JValue.CreateNull());
            SetDefault(expression, "_simplified", new JValue(false));
            SetDefault(expression, "_simpified_float", new JValue(0f));
            SetDefault(expression, "default_value", new JValue(0f));
            NormalizeFloat(expression, "_simpified_float");
            NormalizeFloat(expression, "default_value");
        }

        private static void NormalizeFloatArray(JToken token)
        {
            if (!(token is JArray values)) return;
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] is JValue value &&
                    (value.Type == JTokenType.Integer || value.Type == JTokenType.Float))
                    values[i] = new JValue(Convert.ToSingle(value.Value,
                        System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        private static void NormalizeFloat(JObject parent, string name)
        {
            if (parent[name] is JValue value &&
                (value.Type == JTokenType.Integer || value.Type == JTokenType.Float))
                parent[name] = new JValue(Convert.ToSingle(value.Value,
                    System.Globalization.CultureInfo.InvariantCulture));
        }

        private static void SetDefault(JObject parent, string name, JToken value)
        {
            if (parent[name] == null)
                parent[name] = value;
        }

        private static void WriteCanonicalToken(JsonWriter writer, JToken token)
        {
            if (token is JObject obj)
            {
                writer.WriteStartObject();
                var properties = new List<JProperty>(obj.Properties());
                properties.Sort((left, right) =>
                    StringComparer.Ordinal.Compare(left.Name, right.Name));
                for (int i = 0; i < properties.Count; i++)
                {
                    writer.WritePropertyName(properties[i].Name);
                    WriteCanonicalToken(writer, properties[i].Value);
                }
                writer.WriteEndObject();
                return;
            }
            if (token is JArray array)
            {
                writer.WriteStartArray();
                foreach (JToken child in array)
                    WriteCanonicalToken(writer, child);
                writer.WriteEndArray();
                return;
            }
            token.WriteTo(writer);
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
