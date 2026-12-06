using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using Newtonsoft.Json;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Typed reason for a legacy native JSON refusal. Only code-owned names and
    /// schema paths are reported; input text never reaches a diagnostic.
    /// </summary>
    internal enum NativeSaveJsonRefusalKind : byte
    {
        None,
        AbsentOrOversize,
        Malformed,
        Shape,
        UnknownField,
        DuplicateField,
        OmittedFieldPresent,
        MissingField,
        WrongType,
        Bounds,
        NonNullUnityObject,
        TrailingData
    }

    internal sealed class NativeSaveJsonRefusal
    {
        internal NativeSaveJsonRefusalKind Kind;
        internal string Bound;
        internal string Expected;
        internal string FieldPath;
    }

    /// <summary>Typed, bounded JSON walk before Unity's permissive FromJSON.</summary>
    internal static class NativeSaveJsonPreflight
    {
        private sealed class Budget
        {
            internal struct PathSegment
            {
                internal string Name;
                internal int Index;
                internal bool IsIndex;
            }

            internal int Nodes;
            internal int Fields;
            internal int Collections;
            internal long StringUnits;
            internal int EmbeddedValidationCalls;
            internal long EmbeddedValidationCharacters;
            internal readonly List<PathSegment> Path =
                new List<PathSegment>();
            internal readonly NativeSaveJsonRefusal Refusal =
                new NativeSaveJsonRefusal();

            internal bool EnterField(string name)
            {
                if (Path.Count >= NativeSaveBinaryPreflight.MaxDiagnosticPathSegments)
                    return false;
                Path.Add(new PathSegment
                {
                    Name = string.IsNullOrEmpty(name) ? "?" : name
                });
                return true;
            }

            internal bool EnterIndex(int index)
            {
                if (Path.Count >= NativeSaveBinaryPreflight.MaxDiagnosticPathSegments)
                    return false;
                Path.Add(new PathSegment { Index = index, IsIndex = true });
                return true;
            }

            internal void Leave(bool entered)
            {
                if (entered && Path.Count > 0)
                    Path.RemoveAt(Path.Count - 1);
            }

            internal void Refuse(NativeSaveJsonRefusalKind kind, string bound,
                string expected)
            {
                if (Refusal.Kind != NativeSaveJsonRefusalKind.None) return;
                Refusal.Kind = kind;
                Refusal.Bound = bound;
                Refusal.Expected = expected;
                Refusal.FieldPath = DescribePath();
            }

            internal string DescribePath()
            {
                if (Path.Count == 0) return "<root>";
                var text = new StringBuilder();
                for (int i = 0; i < Path.Count; i++)
                {
                    PathSegment segment = Path[i];
                    int separatorLength = segment.IsIndex || text.Length == 0 ? 0 : 1;
                    int segmentLength = segment.IsIndex
                        ? 2 + segment.Index.ToString(CultureInfo.InvariantCulture).Length
                        : segment.Name.Length;
                    if (text.Length + separatorLength + segmentLength >
                        NativeSaveBinaryPreflight.MaxDiagnosticPathCharacters)
                    {
                        text.Append("...");
                        break;
                    }
                    if (separatorLength != 0) text.Append('/');
                    if (segment.IsIndex)
                        text.Append('[').Append(segment.Index.ToString(
                            CultureInfo.InvariantCulture)).Append(']');
                    else
                        text.Append(segment.Name);
                }
                return text.Length == 0 ? "<root>" : text.ToString();
            }
        }

        internal static bool TryValidate(string json,
            NativeSaveBinaryPreflight.TypeShape root, out string error)
        {
            return TryValidate(json, root, out error, out _);
        }

        internal static bool TryValidate(string json,
            NativeSaveBinaryPreflight.TypeShape root, out string error,
            out NativeSaveJsonRefusal refusal)
        {
            refusal = new NativeSaveJsonRefusal();
            error = "legacy native JSON has no admitted closed shape";
            if (string.IsNullOrEmpty(json) || root == null ||
                Encoding.UTF8.GetByteCount(json) > NativeSaveBinaryPreflight.MaxBytes)
            {
                refusal.Kind = NativeSaveJsonRefusalKind.AbsentOrOversize;
                refusal.Bound = "absent-or-oversize";
                refusal.Expected = "root-record";
                refusal.FieldPath = "<root>";
                error = "legacy native JSON is absent or exceeds its outer byte bound";
                AppendDiagnostic(refusal, root, ref error);
                return false;
            }
            try
            {
                using (var text = new StringReader(json))
                using (var reader = new JsonTextReader(text)
                {
                    MaxDepth = NativeSaveBinaryPreflight.MaxDepth,
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double,
                    // Additional content is classified as trailing data rather
                    // than being left to the reader's exception path.
                    SupportMultipleContent = true
                })
                {
                    var budget = new Budget();
                    if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    {
                        budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                            "root-record", "object");
                        error = "legacy native JSON root is not a closed record";
                        refusal = budget.Refusal;
                        AppendDiagnostic(refusal, root, ref error);
                        return false;
                    }
                    if (!TryReadRecord(reader, root, budget, 0, out error))
                    {
                        refusal = budget.Refusal;
                        if (refusal.Kind == NativeSaveJsonRefusalKind.None)
                        {
                            refusal.Kind = NativeSaveJsonRefusalKind.Shape;
                            refusal.Bound = "closed-schema";
                            refusal.Expected = "record";
                            refusal.FieldPath = budget.DescribePath();
                        }
                        AppendDiagnostic(refusal, root, ref error);
                        return false;
                    }
                    if (reader.Read())
                    {
                        budget.Refuse(NativeSaveJsonRefusalKind.TrailingData,
                            "trailing-data", "end-of-input");
                        error = "legacy native JSON has trailing or unclassified data";
                        refusal = budget.Refusal;
                        AppendDiagnostic(refusal, root, ref error);
                        return false;
                    }
                    error = string.Empty;
                    return true;
                }
            }
            catch (Exception)
            {
                refusal.Kind = NativeSaveJsonRefusalKind.Malformed;
                refusal.Bound = "malformed";
                refusal.Expected = "json";
                refusal.FieldPath = "<unknown>";
                error = "legacy native JSON could not be inspected safely";
                AppendDiagnostic(refusal, root, ref error);
                return false;
            }
        }

        /// <summary>
        /// Reads the exact all-zero Unity object reference the installed JSON
        /// writer emits for a null UnityEngine.Object. The token is bounded to
        /// its two integer properties; any instance ID or unknown member is
        /// refused with the typed non-null receipt.
        /// </summary>
        private static bool TryReadNullUnityObject(JsonTextReader reader,
            Budget budget, int depth)
        {
            if (reader.TokenType != JsonToken.StartObject ||
                depth + 1 > NativeSaveBinaryPreflight.MaxDepth ||
                ++budget.Nodes > NativeSaveBinaryPreflight.MaxNodes)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.NonNullUnityObject,
                    "non-null-unity-object", "null-reference");
                return false;
            }
            bool sawFile = false, sawPath = false;
            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType != JsonToken.PropertyName ||
                    ++budget.Fields > NativeSaveBinaryPreflight.MaxFields)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.NonNullUnityObject,
                        "non-null-unity-object", "null-reference");
                    return false;
                }
                string name = (string)reader.Value;
                if (!reader.Read() || reader.TokenType != JsonToken.Integer ||
                    (name != "m_FileID" && name != "m_PathID"))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.NonNullUnityObject,
                        "non-null-unity-object", "null-reference");
                    return false;
                }
                long value;
                try { value = Convert.ToInt64(reader.Value, CultureInfo.InvariantCulture); }
                catch (Exception) { value = 1L; }
                if (value != 0L ||
                    (name == "m_FileID" && sawFile) ||
                    (name == "m_PathID" && sawPath))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.NonNullUnityObject,
                        "non-null-unity-object", "null-reference");
                    return false;
                }
                if (name == "m_FileID") sawFile = true;
                else sawPath = true;
            }
            if (reader.TokenType != JsonToken.EndObject || !sawFile || !sawPath)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.NonNullUnityObject,
                    "non-null-unity-object", "null-reference");
                return false;
            }
            return true;
        }

        private static bool TryReadRecord(JsonTextReader reader,
            NativeSaveBinaryPreflight.TypeShape shape, Budget budget, int depth,
            out string error)
        {
            error = "legacy native JSON record exceeds its closed schema or bounds";
            if (shape == null)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                    "record-shape", "record");
                return false;
            }
            if (depth > NativeSaveBinaryPreflight.MaxDepth ||
                ++budget.Nodes > NativeSaveBinaryPreflight.MaxNodes)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Bounds,
                    "record-budget", "record");
                return false;
            }

            var fields = new Dictionary<string, NativeSaveBinaryPreflight.FieldShape>(StringComparer.Ordinal);
            foreach (NativeSaveBinaryPreflight.FieldShape field in shape.Fields.Values)
            {
                if (fields.ContainsKey(field.Name))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                        "duplicate-schema-field", field.Name);
                    return false;
                }
                fields.Add(field.Name, field);
            }
            var seen = new HashSet<int>();
            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType == JsonToken.Comment ||
                    reader.TokenType != JsonToken.PropertyName)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                        "record-member", "field");
                    return false;
                }
                if (++budget.Fields > NativeSaveBinaryPreflight.MaxFields)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Bounds,
                        "field-budget", "field");
                    return false;
                }
                string name = (string)reader.Value;
                if (!fields.TryGetValue(name, out NativeSaveBinaryPreflight.FieldShape field))
                {
                    // The input name is deliberately not reported.
                    budget.Refuse(NativeSaveJsonRefusalKind.UnknownField,
                        "unknown-field", "known-field");
                    return false;
                }
                if (!seen.Add(field.Hash))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.DuplicateField,
                        "duplicate-field", field.Name);
                    return false;
                }
                bool entered = budget.EnterField(field.Name);
                if (!reader.Read() ||
                    !TryReadValue(reader, field, budget, depth + 1, out error))
                {
                    budget.Leave(entered);
                    return false;
                }
                budget.Leave(entered);
            }
            if (reader.TokenType != JsonToken.EndObject)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                    "unterminated-record", "end-object");
                return false;
            }
            foreach (int hash in shape.Fields.Keys)
                if (!seen.Contains(hash) && !shape.OptionalHashes.Contains(hash))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.MissingField,
                        "missing-field", shape.Fields[hash].Name);
                    error = "legacy native JSON omits a required field";
                    return false;
                }
            error = string.Empty;
            return true;
        }

        private static bool TryReadValue(JsonTextReader reader,
            NativeSaveBinaryPreflight.FieldShape field, Budget budget, int depth,
            out string error)
        {
            error = "legacy native JSON value has the wrong type or exceeds its bounds";
            if (field == null)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                    "value-shape", "value");
                return false;
            }
            if (depth > NativeSaveBinaryPreflight.MaxDepth ||
                ++budget.Nodes > NativeSaveBinaryPreflight.MaxNodes)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Bounds,
                    "value-budget", field.Kind.ToString());
                return false;
            }
            if (field.Kind == NativeSaveBinaryPreflight.Kind.JsonOmitted)
            {
                // The serializer that produced this shape never emits the
                // field. Any present value, including null, is outside the
                // admitted shape and is refused with a typed receipt.
                budget.Refuse(NativeSaveJsonRefusalKind.OmittedFieldPresent,
                    "json-omitted-field", "absent");
                return false;
            }
            if (reader.TokenType == JsonToken.Null)
            {
                if (field.AllowNull && IsReferenceKind(field.Kind))
                    return true;
                budget.Refuse(NativeSaveJsonRefusalKind.WrongType,
                    "null-value", field.Kind.ToString());
                return false;
            }

            switch (field.Kind)
            {
                case NativeSaveBinaryPreflight.Kind.Boolean:
                    return Accept(reader.TokenType == JsonToken.Boolean,
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Int32:
                    return Accept(TryInteger(reader, int.MinValue, int.MaxValue, out _),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Enum32:
                    return Accept(TryInteger(reader, int.MinValue, int.MaxValue,
                            out long enum32) &&
                        (field.EnumType == null || Enum.IsDefined(field.EnumType, (int)enum32)),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Int64:
                    return Accept(TryInteger(reader, long.MinValue, long.MaxValue, out _),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Enum64:
                    return Accept(TryInteger(reader, long.MinValue, long.MaxValue,
                            out long enum64) &&
                        (field.EnumType == null || Enum.IsDefined(field.EnumType, enum64)),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Single:
                    return Accept(TryFiniteNumber(reader, true), budget, field);
                case NativeSaveBinaryPreflight.Kind.Double:
                    return Accept(TryFiniteNumber(reader, false), budget, field);
                case NativeSaveBinaryPreflight.Kind.Byte:
                    return Accept(TryInteger(reader, byte.MinValue, byte.MaxValue, out _),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Character:
                    if (reader.TokenType != JsonToken.String ||
                        ((string)reader.Value).Length != 1)
                        return Reject(budget, field);
                    return Accept(AddString((string)reader.Value, budget) &&
                        TryValidateEmbeddedText(field, (string)reader.Value, budget),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.String:
                    if (reader.TokenType != JsonToken.String) return Reject(budget, field);
                    string text = (string)reader.Value;
                    return Accept(AddString(text, budget) &&
                        TryValidateEmbeddedText(field, text, budget), budget, field);
                case NativeSaveBinaryPreflight.Kind.Vector2:
                    return TryReadVector(reader, new[] { "x", "y" }, budget, depth);
                case NativeSaveBinaryPreflight.Kind.Vector3:
                    return TryReadVector(reader, new[] { "x", "y", "z" }, budget, depth);
                case NativeSaveBinaryPreflight.Kind.Quaternion:
                    return TryReadVector(reader, new[] { "x", "y", "z", "w" }, budget, depth);
                case NativeSaveBinaryPreflight.Kind.Record:
                    if (reader.TokenType != JsonToken.StartObject)
                        return Reject(budget, field);
                    return TryReadRecord(reader, field.Record, budget, depth + 1, out error);
                case NativeSaveBinaryPreflight.Kind.List:
                case NativeSaveBinaryPreflight.Kind.Array:
                    if (reader.TokenType != JsonToken.StartArray || field.Element == null)
                        return Reject(budget, field);
                    return TryReadArray(reader, field.Element, field.MaximumItems, budget,
                        depth + 1, out error);
                case NativeSaveBinaryPreflight.Kind.ByteArray:
                    if (reader.TokenType != JsonToken.StartArray) return Reject(budget, field);
                    var byteElement = new NativeSaveBinaryPreflight.FieldShape
                    {
                        Name = "$byte",
                        Hash = 0,
                        Kind = NativeSaveBinaryPreflight.Kind.Byte,
                        AllowNull = false
                    };
                    return TryReadArray(reader, byteElement, field.MaximumItems, budget,
                        depth + 1, out error);
                case NativeSaveBinaryPreflight.Kind.UnityObjectNull:
                    // Installed Unity writes a null UnityEngine.Object as
                    // {"m_FileID":0,"m_PathID":0}; older/detached writers may
                    // emit JSON null (accepted above). Only the exact all-zero
                    // reference is admitted; any instance ID is refused with a
                    // typed receipt instead of being passed to FromJSON.
                    return Accept(TryReadNullUnityObject(reader, budget, depth),
                        budget, field);
                case NativeSaveBinaryPreflight.Kind.Json:
                default:
                    return Reject(budget, field);
            }
        }

        private static bool Accept(bool accepted, Budget budget,
            NativeSaveBinaryPreflight.FieldShape field)
        {
            if (accepted) return true;
            budget.Refuse(NativeSaveJsonRefusalKind.WrongType, "value",
                field.Kind.ToString());
            return false;
        }

        private static bool Reject(Budget budget,
            NativeSaveBinaryPreflight.FieldShape field)
        {
            budget.Refuse(NativeSaveJsonRefusalKind.WrongType, "value",
                field.Kind.ToString());
            return false;
        }

        private static bool TryReadArray(JsonTextReader reader,
            NativeSaveBinaryPreflight.FieldShape element, int maximum,
            Budget budget, int depth, out string error)
        {
            error = "legacy native JSON collection exceeds its bounds";
            int count = 0;
            while (reader.Read() && reader.TokenType != JsonToken.EndArray)
            {
                if (reader.TokenType == JsonToken.Comment)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                        "collection-member", "value");
                    return false;
                }
                if (++count > maximum ||
                    (budget.Collections += 1) > NativeSaveBinaryPreflight.MaxCollectionItems)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Bounds,
                        "collection-budget", "element");
                    return false;
                }
                bool entered = budget.EnterIndex(count - 1);
                if (!TryReadValue(reader, element, budget, depth + 1, out error))
                {
                    budget.Leave(entered);
                    return false;
                }
                budget.Leave(entered);
            }
            if (reader.TokenType != JsonToken.EndArray)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                    "unterminated-collection", "end-array");
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool TryReadVector(JsonTextReader reader, string[] componentNames,
            Budget budget, int depth)
        {
            if (reader.TokenType != JsonToken.StartObject)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.WrongType,
                    "vector-record", "object");
                return false;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonToken.EndObject)
            {
                if (reader.TokenType != JsonToken.PropertyName)
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                        "vector-member", "component");
                    return false;
                }
                string name = (string)reader.Value;
                if (!componentNames.Contains(name, StringComparer.Ordinal) ||
                    !seen.Add(name) ||
                    !reader.Read() || ++budget.Nodes > NativeSaveBinaryPreflight.MaxNodes ||
                    !TryFiniteNumber(reader, true))
                {
                    budget.Refuse(NativeSaveJsonRefusalKind.WrongType,
                        "vector-component", "finite-number");
                    return false;
                }
            }
            if (reader.TokenType != JsonToken.EndObject || seen.Count != componentNames.Length)
            {
                budget.Refuse(NativeSaveJsonRefusalKind.Shape,
                    "vector-shape", "complete-vector");
                return false;
            }
            return true;
        }

        private static bool TryInteger(JsonTextReader reader, long minimum, long maximum,
            out long value)
        {
            value = 0;
            if (reader.TokenType != JsonToken.Integer) return false;
            if (reader.Value is long number) value = number;
            else if (reader.Value is int intValue) value = intValue;
            else return false;
            return value >= minimum && value <= maximum;
        }

        private static bool TryFiniteNumber(JsonTextReader reader, bool single)
        {
            if (reader.TokenType != JsonToken.Integer && reader.TokenType != JsonToken.Float)
                return false;
            if (!double.TryParse(Convert.ToString(reader.Value, CultureInfo.InvariantCulture),
                    NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                double.IsNaN(value) || double.IsInfinity(value))
                return false;
            return !single || Math.Abs(value) <= float.MaxValue;
        }

        private static bool AddString(string value, Budget budget)
        {
            if (value == null || value.Length > NativeSaveBinaryPreflight.MaxStringUnits)
                return false;
            budget.StringUnits += value.Length;
            return budget.StringUnits <= NativeSaveBinaryPreflight.MaxTotalStringUnits;
        }

        private static bool TryValidateEmbeddedText(
            NativeSaveBinaryPreflight.FieldShape field, string value, Budget budget)
        {
            if (field.ValidateText == null)
                return true;
            if (value == null ||
                ++budget.EmbeddedValidationCalls > NativeSaveBinaryPreflight.MaxEmbeddedValidationCalls ||
                (budget.EmbeddedValidationCharacters += value.Length) >
                    NativeSaveBinaryPreflight.MaxEmbeddedValidationCharacters)
                return false;
            return field.ValidateText(value);
        }

        private static bool IsReferenceKind(NativeSaveBinaryPreflight.Kind kind) =>
            kind == NativeSaveBinaryPreflight.Kind.String ||
            kind == NativeSaveBinaryPreflight.Kind.Record ||
            kind == NativeSaveBinaryPreflight.Kind.List ||
            kind == NativeSaveBinaryPreflight.Kind.Array ||
            kind == NativeSaveBinaryPreflight.Kind.ByteArray ||
            kind == NativeSaveBinaryPreflight.Kind.Json ||
            kind == NativeSaveBinaryPreflight.Kind.UnityObjectNull;

        private static void AppendDiagnostic(NativeSaveJsonRefusal refusal,
            NativeSaveBinaryPreflight.TypeShape root, ref string error)
        {
            if (refusal == null ||
                refusal.Kind == NativeSaveJsonRefusalKind.None)
                return;
            string schema = Truncate(root == null ? "unknown" : root.Name,
                NativeSaveBinaryPreflight.MaxDiagnosticSegmentCharacters);
            string path = string.IsNullOrEmpty(refusal.FieldPath)
                ? "<root>" : refusal.FieldPath;
            error = (error ?? string.Empty) + " [schema=" + schema +
                "; field=" + path +
                "; expected=" + Truncate(refusal.Expected ?? "value",
                    NativeSaveBinaryPreflight.MaxDiagnosticSegmentCharacters) +
                "; bound=" + Truncate(refusal.Bound ?? "json",
                    NativeSaveBinaryPreflight.MaxDiagnosticSegmentCharacters) + "]";
        }

        private static string Truncate(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Length <= maximum ? value : value.Substring(0, maximum);
        }
    }

    internal static class NativeLegacyItemJsonBoundary
    {
        private const int MaxSerializedChildrenCharacters = 4 * 1024 * 1024;

        internal static bool TryValidateSerializedChildren(string children, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(children)) return true;
            if (children.Length > MaxSerializedChildrenCharacters ||
                Encoding.UTF8.GetByteCount(children) > MaxSerializedChildrenCharacters)
            {
                error = "serialized Item children exceed their aggregate character bound";
                return false;
            }

            bool campaign = BoundedItemJson.TryValidateSerializedChildren(children,
                ItemOwnershipContext.CampaignWorldState, out error);
            if (campaign) return true;
            bool character = BoundedItemJson.TryValidateSerializedChildren(children,
                ItemOwnershipContext.SteamIdCharacterState, out string characterError);
            if (character) { error = string.Empty; return true; }
            if (!string.IsNullOrEmpty(characterError)) error = characterError;
            return false;
        }
    }
}
