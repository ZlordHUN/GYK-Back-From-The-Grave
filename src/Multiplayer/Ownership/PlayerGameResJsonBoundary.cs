using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Exact, bounded framing for the mixed player bag. Validate the whole frame
    /// before constructing a native GameRes; Unity JSON otherwise silently drops
    /// unknown fields. Atom ownership is still decided by the receiving lane,
    /// never by this structural admission.
    /// </summary>
    internal static class PlayerGameResJsonBoundary
    {
        internal const int MaxParameters = 2048;
        private const int MaxBytes = 128 * 1024;

        internal static bool EnsureCoverage()
        {
            return StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.PlayerGameResPayloadId, typeof(GameRes));
        }

        internal static bool TryDeserialize(string json, out GameRes value, out string error)
        {
            value = null;
            error = string.Empty;
            if (!EnsureCoverage())
            {
                error = "player GameRes field manifest does not cover the native record";
                return false;
            }
            if (string.IsNullOrEmpty(json) || json.Length > MaxBytes ||
                Encoding.UTF8.GetByteCount(json) > MaxBytes ||
                !ItemJsonSyntaxValidation.IsValid(json, 2, out _))
            {
                error = "player GameRes JSON has invalid syntax or bounds";
                return false;
            }

            try
            {
                List<string> keys = null;
                List<float> values = null;
                var scalars = new Dictionary<string, float>(StringComparer.Ordinal);
                var fields = new HashSet<string>(StringComparer.Ordinal);
                using (var text = new StringReader(json))
                using (var reader = new JsonTextReader(text))
                {
                    reader.MaxDepth = 2;
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.FloatParseHandling = FloatParseHandling.Double;
                    RequireRead(reader, JsonToken.StartObject);
                    while (reader.Read() && reader.TokenType != JsonToken.EndObject)
                    {
                        if (reader.TokenType != JsonToken.PropertyName)
                            throw new InvalidDataException();
                        string field = (string)reader.Value;
                        StateFieldRule rule;
                        if (!fields.Add(field) ||
                            !StateFieldManifest.TryGetRule(
                                StateFieldManifest.PlayerGameResPayloadId, field, out rule) ||
                            !rule.Serialized)
                            throw new InvalidDataException();
                        switch (field)
                        {
                            case "_res_type":
                                RequireRead(reader, JsonToken.StartArray);
                                keys = new List<string>();
                                var seen = new HashSet<string>(StringComparer.Ordinal);
                                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                                {
                                    if (keys.Count >= MaxParameters || reader.TokenType != JsonToken.String)
                                        throw new InvalidDataException();
                                    string key = (string)reader.Value;
                                    if (string.IsNullOrEmpty(key) || key.Length > 512 || !seen.Add(key) ||
                                        key == "hp" || key == "progress" || key == "money" || key == "durability")
                                        throw new InvalidDataException();
                                    keys.Add(key);
                                }
                                if (reader.TokenType != JsonToken.EndArray)
                                    throw new InvalidDataException();
                                break;
                            case "_res_v":
                                RequireRead(reader, JsonToken.StartArray);
                                values = new List<float>();
                                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                                {
                                    if (values.Count >= MaxParameters)
                                        throw new InvalidDataException();
                                    values.Add(ReadFinite(reader));
                                }
                                if (reader.TokenType != JsonToken.EndArray)
                                    throw new InvalidDataException();
                                break;
                            case "_hp":
                            case "_progress":
                            case "_money":
                            case "_durability":
                                if (!reader.Read()) throw new InvalidDataException();
                                scalars.Add(field.Substring(1), ReadFinite(reader));
                                break;
                            default:
                                // A future manifest row needs an explicit codec,
                                // not permission to let a generic decoder ignore it.
                                throw new InvalidDataException();
                        }
                    }
                    if (reader.TokenType != JsonToken.EndObject || reader.Read() ||
                        keys == null || values == null || keys.Count != values.Count)
                        throw new InvalidDataException();
                }

                // No native candidate or setter is reached until every field,
                // vector and scalar has been admitted. This object is detached;
                // callers must still project/authorize before live mutation.
                var candidate = new GameRes();
                for (int i = 0; i < keys.Count; i++)
                    candidate.Set(keys[i], values[i]);
                foreach (var scalar in scalars)
                    candidate.Set(scalar.Key, scalar.Value);
                value = candidate;
                return true;
            }
            catch (Exception)
            {
                error = "player GameRes JSON contains an unknown, duplicate or invalid field";
                return false;
            }
        }

        internal static GameRes Deserialize(string json)
        {
            if (!TryDeserialize(json, out GameRes value, out string error))
                throw new InvalidDataException(error);
            return value;
        }

        private static void RequireRead(JsonTextReader reader, JsonToken token)
        {
            if (!reader.Read() || reader.TokenType != token)
                throw new InvalidDataException();
        }

        private static float ReadFinite(JsonTextReader reader)
        {
            if (reader.TokenType != JsonToken.Integer && reader.TokenType != JsonToken.Float)
                throw new InvalidDataException();
            double number = Convert.ToDouble(reader.Value, CultureInfo.InvariantCulture);
            if (double.IsNaN(number) || double.IsInfinity(number) ||
                number < -float.MaxValue || number > float.MaxValue)
                throw new InvalidDataException();
            return (float)number;
        }
    }
}
