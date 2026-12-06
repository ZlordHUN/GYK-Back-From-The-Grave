using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Exact buff framing before Unity can silently ignore unknown fields.
    /// This validates detached records; definitions, authority and contribution
    /// arithmetic remain the installer's responsibility. Tick phase is derived.
    /// </summary>
    internal static class PersonalBuffRecordBoundary
    {
        private const int MaxBytes = 4096;

        internal static bool TryValidateJson(string json, out string error)
        {
            error = string.Empty;
            if (!PersonalBuffFieldBoundary.EnsureCoverage(typeof(PlayerBuff)))
            {
                error = "native buff fields are unclassified";
                return false;
            }
            if (string.IsNullOrEmpty(json) || json.Length > MaxBytes ||
                Encoding.UTF8.GetByteCount(json) > MaxBytes ||
                !ItemJsonSyntaxValidation.IsValid(json, 1, out _))
            {
                error = "buff JSON has invalid syntax or bounds";
                return false;
            }
            try
            {
                var fields = new HashSet<string>(StringComparer.Ordinal);
                using (var text = new StringReader(json))
                using (var reader = new JsonTextReader(text))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.FloatParseHandling = FloatParseHandling.Double;
                    reader.MaxDepth = 1;
                    if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                        throw new InvalidDataException();
                    while (reader.Read() && reader.TokenType != JsonToken.EndObject)
                    {
                        if (reader.TokenType != JsonToken.PropertyName)
                            throw new InvalidDataException();
                        string field = (string)reader.Value;
                        if (!fields.Add(field) || !StateFieldManifest.TryGetRule(
                                StateFieldManifest.PlayerBuffPayloadId, field, out StateFieldRule rule) ||
                            !rule.Serialized || !reader.Read())
                            throw new InvalidDataException();
                        switch (field)
                        {
                            case "buff_id":
                                if (reader.TokenType != JsonToken.String)
                                    throw new InvalidDataException();
                                string id = (string)reader.Value;
                                if (string.IsNullOrWhiteSpace(id) || id.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                                    !string.Equals(id, id.Trim(), StringComparison.Ordinal))
                                    throw new InvalidDataException();
                                break;
                            case "end_time":
                                ReadNumber(reader, -1000000000d, 1000000000d);
                                break;
                            case "_tick_time":
                                ReadNumber(reader, 0d, 1000000d);
                                break;
                            default:
                                throw new InvalidDataException();
                        }
                    }
                    if (reader.TokenType != JsonToken.EndObject || reader.Read() ||
                        !fields.Contains("buff_id") || !fields.Contains("end_time"))
                        throw new InvalidDataException();
                }
                return true;
            }
            catch (Exception)
            {
                error = "buff JSON contains an unknown, duplicate or invalid field";
                return false;
            }
        }

        internal static bool TryDeserialize(string json, out PlayerBuff buff, out string error)
        {
            buff = null;
            if (!TryValidateJson(json, out error)) return false;
            try
            {
                PlayerBuff candidate = JsonUtility.FromJson<PlayerBuff>(json);
                if (candidate != null && PersonalBuffFieldBoundary.EnsureCoverage(candidate.GetType()) &&
                    PersonalBuffState.TryResetTickTime(candidate))
                {
                    buff = candidate;
                    return true;
                }
            }
            catch (Exception) { /* Never return a partially decoded native candidate. */ }
            error = "native buff decoding failed";
            return false;
        }

        internal static bool TrySerialize(PlayerBuff buff, out string json, out string error)
        {
            json = string.Empty;
            error = "native buff fields are unclassified or unavailable";
            if (buff == null || !PersonalBuffFieldBoundary.EnsureCoverage(buff.GetType())) return false;
            try
            {
                string candidate = JsonUtility.ToJson(buff);
                if (!TryValidateJson(candidate, out error)) return false;
                json = candidate;
                return true;
            }
            catch (Exception)
            {
                error = "native buff capture failed";
                return false;
            }
        }

        private static void ReadNumber(JsonTextReader reader, double minimum, double maximum)
        {
            if (reader.TokenType != JsonToken.Integer && reader.TokenType != JsonToken.Float)
                throw new InvalidDataException();
            double number = Convert.ToDouble(reader.Value, CultureInfo.InvariantCulture);
            if (double.IsNaN(number) || double.IsInfinity(number) || number < minimum || number > maximum)
                throw new InvalidDataException();
        }
    }
}
