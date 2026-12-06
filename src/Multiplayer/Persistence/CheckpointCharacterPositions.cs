using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>An immutable, Steam-ID-keyed position in one checkpoint payload.</summary>
    public sealed class CheckpointCharacterPosition
    {
        internal CheckpointCharacterPosition(ulong steamId, bool isHost,
            float x, float y, float z)
        {
            SteamId = steamId;
            IsHost = isHost;
            X = NormalizeZero(x);
            Y = NormalizeZero(y);
            Z = NormalizeZero(z);
        }

        public ulong SteamId { get; }
        public bool IsHost { get; }
        public float X { get; }
        public float Y { get; }
        public float Z { get; }

        private static float NormalizeZero(float value) => value == 0f ? 0f : value;
    }

    /// <summary>
    /// Immutable parsed or encoded checkpoint positions. The byte accessor returns
    /// a copy, and the row accessor returns immutable values.
    /// </summary>
    public sealed class CheckpointCharacterPositions
    {
        private readonly byte[] encodedBytes;
        private readonly CheckpointCharacterPosition[] players;

        internal CheckpointCharacterPositions(byte[] ownedBytes, string slot,
            string savedAtUtc, CheckpointCharacterPosition[] ownedPlayers)
        {
            encodedBytes = ownedBytes;
            Slot = slot;
            SavedAtUtc = savedAtUtc;
            players = ownedPlayers;
        }

        public int Version => CheckpointCharacterPositionsCodec.Version;
        public string Slot { get; }
        public string SavedAtUtc { get; }
        public int PlayerCount => players.Length;
        public CheckpointCharacterPosition GetPlayer(int index) => players[index];
        public byte[] GetEncodedBytes() => (byte[])encodedBytes.Clone();
    }

    public enum CheckpointCharacterPositionsFailure
    {
        None,
        MissingInput,
        InvalidLength,
        InvalidEncoding,
        MalformedJson,
        DuplicateField,
        UnknownField,
        UnsupportedVersion,
        NonCanonical,
        InvalidSlot,
        InvalidTimestamp,
        InvalidPlayerCount,
        InvalidSteamId,
        DuplicateSteamId,
        UnsortedPlayers,
        InvalidHost,
        InvalidPosition,
        InvalidCharacterSet,
        MissingCharacter,
        ExtraCharacter,
        InvalidActiveRoster,
        DescriptorMismatch,
        OwnerMismatch,
        RevisionMismatch,
        ContentMismatch,
        ProfileNotAdmitted,
        Superseded
    }

    /// <summary>
    /// Canonical JSON-v1 codec for the existing `.coop_positions.json` payload.
    /// The exact compact property order is version, slot, savedAtUtc, players;
    /// each player is steamId, isHost, x, y, z. UTF-8 has no BOM. Float values use
    /// invariant G9 precision, an uppercase E, an explicit exponent sign and at
    /// least two exponent digits. Both signs of zero encode as `0`.
    /// </summary>
    public static class CheckpointCharacterPositionsCodec
    {
        public const int Version = 1;
        public const int MaximumBytes = (int)CheckpointManifest.MaxNativePositionsBytes;
        public const int MaximumPlayers = CheckpointManifest.MaxCharacters;
        public const int MaximumSlotLength = 128;
        public const float MaximumPositionMagnitude = 1000000f;

        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        /// <summary>
        /// Encodes values supplied by an already admitted checkpoint adapter.
        /// This pure codec validates the canonical schema and bounds only; it
        /// does not establish that any position came from a character profile.
        /// </summary>
        public static bool TryEncode(string slot, string savedAtUtc,
            IList<CheckpointCharacterPosition> players,
            out CheckpointCharacterPositions positions,
            out CheckpointCharacterPositionsFailure failure)
        {
            positions = null;
            if (!ValidateMetadata(slot, savedAtUtc, out failure)) return false;
            if (players == null)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }
            if (players.Count < 1 || players.Count > MaximumPlayers)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidPlayerCount;
                return false;
            }

            CheckpointCharacterPosition[] frozenPlayers;
            try
            {
                // The count was bounded before allocation.
                frozenPlayers = new CheckpointCharacterPosition[players.Count];
                int hostCount = 0;
                ulong previousSteamId = 0UL;
                for (int i = 0; i < players.Count; i++)
                {
                    CheckpointCharacterPosition player = players[i];
                    if (player == null || player.SteamId == 0UL)
                    {
                        failure = CheckpointCharacterPositionsFailure.InvalidSteamId;
                        return false;
                    }
                    if (i > 0 && player.SteamId == previousSteamId)
                    {
                        failure = CheckpointCharacterPositionsFailure.DuplicateSteamId;
                        return false;
                    }
                    if (i > 0 && player.SteamId < previousSteamId)
                    {
                        failure = CheckpointCharacterPositionsFailure.UnsortedPlayers;
                        return false;
                    }
                    if (!IsValidPosition(player.X) || !IsValidPosition(player.Y) ||
                        !IsValidPosition(player.Z))
                    {
                        failure = CheckpointCharacterPositionsFailure.InvalidPosition;
                        return false;
                    }
                    if (player.IsHost) hostCount++;
                    frozenPlayers[i] = new CheckpointCharacterPosition(
                        player.SteamId, player.IsHost, player.X, player.Y, player.Z);
                    previousSteamId = player.SteamId;
                }
                if (hostCount != 1)
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidHost;
                    return false;
                }
            }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }

            if (!TrySerialize(slot, savedAtUtc, frozenPlayers,
                    out byte[] encoded, out failure))
                return false;
            positions = new CheckpointCharacterPositions(encoded, slot,
                savedAtUtc, frozenPlayers);
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        /// <summary>
        /// Decodes a bounded immutable frame and requires its bytes to equal the
        /// codec's one canonical JSON representation.
        /// </summary>
        public static bool TryDecode(byte[] bytes,
            out CheckpointCharacterPositions positions,
            out CheckpointCharacterPositionsFailure failure)
        {
            positions = null;
            if (bytes == null || bytes.Length == 0)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }
            if (bytes.Length > MaximumBytes)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }

            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }
            if (frozen.Length >= 3 && frozen[0] == 0xef &&
                frozen[1] == 0xbb && frozen[2] == 0xbf)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidEncoding;
                return false;
            }

            string json;
            try { json = StrictUtf8.GetString(frozen); }
            catch (DecoderFallbackException)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidEncoding;
                return false;
            }

            if (!TryParse(json, out string slot, out string savedAtUtc,
                    out CheckpointCharacterPosition[] players, out failure))
                return false;
            if (!ValidateMetadata(slot, savedAtUtc, out failure)) return false;
            if (!ValidatePlayers(players, out failure)) return false;
            if (!TrySerialize(slot, savedAtUtc, players,
                    out byte[] canonical, out failure))
                return false;
            if (!BytesEqual(frozen, canonical))
            {
                failure = CheckpointCharacterPositionsFailure.NonCanonical;
                return false;
            }

            positions = new CheckpointCharacterPositions(frozen, slot,
                savedAtUtc, players);
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        /// <summary>
        /// Converts one bounded legacy <c>.coop_positions.json</c> sidecar into the
        /// canonical component without reading or writing any file. The legacy
        /// writer emitted the same fields in pretty-printed JSON with players in
        /// capture order, so migration parses that exact schema, requires the
        /// caller's expected slot, sorts players by Steam ID, and re-encodes the
        /// canonical form. The input is never modified. This is content
        /// transformation only: the caller still stages, reopens and promotes the
        /// result and preserves the original sidecar.
        /// </summary>
        public static bool TryMigrateLegacy(byte[] legacyBytes, string expectedSlot,
            out CheckpointCharacterPositions migrated,
            out CheckpointCharacterPositionsFailure failure)
        {
            migrated = null;
            if (legacyBytes == null || legacyBytes.Length == 0)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }
            if (legacyBytes.Length > MaximumBytes)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }

            byte[] frozen;
            try { frozen = (byte[])legacyBytes.Clone(); }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }
            if (frozen.Length >= 3 && frozen[0] == 0xef &&
                frozen[1] == 0xbb && frozen[2] == 0xbf)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidEncoding;
                return false;
            }

            string json;
            try { json = StrictUtf8.GetString(frozen); }
            catch (DecoderFallbackException)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidEncoding;
                return false;
            }

            if (!TryParse(json, out string slot, out string savedAtUtc,
                    out CheckpointCharacterPosition[] players, out failure))
                return false;
            if (!ValidateMetadata(slot, savedAtUtc, out failure)) return false;
            if (string.IsNullOrEmpty(expectedSlot) ||
                !string.Equals(slot, expectedSlot, StringComparison.Ordinal))
            {
                // The sidecar's slot is identity, not a suggestion. Never migrate
                // another slot's positions into the caller's target by filename.
                failure = CheckpointCharacterPositionsFailure.InvalidSlot;
                return false;
            }
            try
            {
                Array.Sort(players, (left, right) =>
                    left.SteamId.CompareTo(right.SteamId));
            }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.MissingInput;
                return false;
            }
            if (!ValidatePlayers(players, out failure)) return false;
            if (!TrySerialize(slot, savedAtUtc, players,
                    out byte[] encoded, out failure)) return false;
            migrated = new CheckpointCharacterPositions(encoded, slot,
                savedAtUtc, players);
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        internal static bool ValidateMetadata(string slot, string savedAtUtc,
            out CheckpointCharacterPositionsFailure failure)
        {
            if (!IsSafeDiagnosticBasename(slot))
            {
                failure = CheckpointCharacterPositionsFailure.InvalidSlot;
                return false;
            }
            if (!IsCanonicalUtcTimestamp(savedAtUtc))
            {
                failure = CheckpointCharacterPositionsFailure.InvalidTimestamp;
                return false;
            }
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        private static bool ValidatePlayers(CheckpointCharacterPosition[] players,
            out CheckpointCharacterPositionsFailure failure)
        {
            if (players == null || players.Length < 1 || players.Length > MaximumPlayers)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidPlayerCount;
                return false;
            }
            int hostCount = 0;
            ulong previousSteamId = 0UL;
            for (int i = 0; i < players.Length; i++)
            {
                CheckpointCharacterPosition player = players[i];
                if (player == null || player.SteamId == 0UL)
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidSteamId;
                    return false;
                }
                if (i > 0 && player.SteamId == previousSteamId)
                {
                    failure = CheckpointCharacterPositionsFailure.DuplicateSteamId;
                    return false;
                }
                if (i > 0 && player.SteamId < previousSteamId)
                {
                    failure = CheckpointCharacterPositionsFailure.UnsortedPlayers;
                    return false;
                }
                if (!IsValidPosition(player.X) || !IsValidPosition(player.Y) ||
                    !IsValidPosition(player.Z))
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidPosition;
                    return false;
                }
                if (player.IsHost) hostCount++;
                previousSteamId = player.SteamId;
            }
            if (hostCount != 1)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidHost;
                return false;
            }
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        private static bool TrySerialize(string slot, string savedAtUtc,
            CheckpointCharacterPosition[] players, out byte[] encoded,
            out CheckpointCharacterPositionsFailure failure)
        {
            encoded = null;
            try
            {
                // All textual fields are ASCII after metadata validation, and all
                // numeric spellings have a small fixed upper bound. Each append
                // is still guarded before StringBuilder can grow.
                var builder = new StringBuilder(128 + players.Length * 192);
                if (!Append(builder, "{\"version\":1,\"slot\":\"", out failure) ||
                    !Append(builder, slot, out failure) ||
                    !Append(builder, "\",\"savedAtUtc\":\"", out failure) ||
                    !Append(builder, savedAtUtc, out failure) ||
                    !Append(builder, "\",\"players\":[", out failure))
                    return false;

                for (int i = 0; i < players.Length; i++)
                {
                    CheckpointCharacterPosition player = players[i];
                    if (i != 0 && !Append(builder, ",", out failure)) return false;
                    if (!Append(builder, "{\"steamId\":\"", out failure) ||
                        !Append(builder, player.SteamId.ToString(CultureInfo.InvariantCulture), out failure) ||
                        !Append(builder, "\",\"isHost\":", out failure) ||
                        !Append(builder, player.IsHost ? "true" : "false", out failure) ||
                        !Append(builder, ",\"x\":", out failure) ||
                        !Append(builder, FormatFloat(player.X), out failure) ||
                        !Append(builder, ",\"y\":", out failure) ||
                        !Append(builder, FormatFloat(player.Y), out failure) ||
                        !Append(builder, ",\"z\":", out failure) ||
                        !Append(builder, FormatFloat(player.Z), out failure) ||
                        !Append(builder, "}", out failure))
                        return false;
                }
                if (!Append(builder, "]}", out failure)) return false;
                string json = builder.ToString();
                if (json.Length == 0 || json.Length > MaximumBytes)
                {
                    failure = CheckpointCharacterPositionsFailure.InvalidLength;
                    return false;
                }
                encoded = StrictUtf8.GetBytes(json);
                if (encoded.Length == 0 || encoded.Length > MaximumBytes)
                {
                    encoded = null;
                    failure = CheckpointCharacterPositionsFailure.InvalidLength;
                    return false;
                }
                failure = CheckpointCharacterPositionsFailure.None;
                return true;
            }
            catch (Exception)
            {
                encoded = null;
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }
        }

        private static bool Append(StringBuilder builder, string value,
            out CheckpointCharacterPositionsFailure failure)
        {
            if (value == null || builder.Length > MaximumBytes - value.Length)
            {
                failure = CheckpointCharacterPositionsFailure.InvalidLength;
                return false;
            }
            builder.Append(value);
            failure = CheckpointCharacterPositionsFailure.None;
            return true;
        }

        private static bool TryParse(string json, out string slot,
            out string savedAtUtc, out CheckpointCharacterPosition[] players,
            out CheckpointCharacterPositionsFailure failure)
        {
            slot = null;
            savedAtUtc = null;
            players = null;
            var reader = new JsonReader(json);
            try
            {
                reader.SkipWhitespace();
                reader.Expect('{');
                var seen = new HashSet<string>(StringComparer.Ordinal);
                bool hasVersion = false;
                bool hasSlot = false;
                bool hasTimestamp = false;
                bool hasPlayers = false;
                int version = 0;
                var parsedPlayers = new List<CheckpointCharacterPosition>();

                reader.SkipWhitespace();
                if (!reader.TryConsume('}'))
                {
                    while (true)
                    {
                        reader.SkipWhitespace();
                        string name = reader.ReadString();
                        if (!seen.Add(name))
                        {
                            failure = CheckpointCharacterPositionsFailure.DuplicateField;
                            return false;
                        }
                        reader.SkipWhitespace();
                        reader.Expect(':');
                        reader.SkipWhitespace();
                        switch (name)
                        {
                            case "version":
                                version = reader.ReadInt32();
                                hasVersion = true;
                                break;
                            case "slot":
                                slot = reader.ReadString();
                                hasSlot = true;
                                break;
                            case "savedAtUtc":
                                savedAtUtc = reader.ReadString();
                                hasTimestamp = true;
                                break;
                            case "players":
                                ParsePlayers(reader, parsedPlayers);
                                hasPlayers = true;
                                break;
                            default:
                                failure = CheckpointCharacterPositionsFailure.UnknownField;
                                return false;
                        }
                        reader.SkipWhitespace();
                        if (reader.TryConsume('}')) break;
                        reader.Expect(',');
                    }
                }
                reader.SkipWhitespace();
                if (!reader.AtEnd)
                {
                    failure = CheckpointCharacterPositionsFailure.MalformedJson;
                    return false;
                }
                if (!hasVersion || !hasSlot || !hasTimestamp || !hasPlayers)
                {
                    failure = CheckpointCharacterPositionsFailure.MalformedJson;
                    return false;
                }
                if (version != Version)
                {
                    failure = CheckpointCharacterPositionsFailure.UnsupportedVersion;
                    return false;
                }
                players = parsedPlayers.ToArray();
                failure = CheckpointCharacterPositionsFailure.None;
                return true;
            }
            catch (JsonParseException ex)
            {
                failure = ex.Failure;
                return false;
            }
            catch (Exception)
            {
                failure = CheckpointCharacterPositionsFailure.MalformedJson;
                return false;
            }
        }

        private static void ParsePlayers(JsonReader reader,
            List<CheckpointCharacterPosition> players)
        {
            reader.Expect('[');
            reader.SkipWhitespace();
            if (reader.TryConsume(']')) return;
            while (true)
            {
                if (players.Count >= MaximumPlayers)
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.InvalidPlayerCount);
                players.Add(ParsePlayer(reader));
                reader.SkipWhitespace();
                if (reader.TryConsume(']')) return;
                reader.Expect(',');
                reader.SkipWhitespace();
            }
        }

        private static CheckpointCharacterPosition ParsePlayer(JsonReader reader)
        {
            reader.Expect('{');
            reader.SkipWhitespace();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string steamIdText = null;
            bool isHost = false;
            float x = 0f;
            float y = 0f;
            float z = 0f;
            bool hasSteamId = false;
            bool hasIsHost = false;
            bool hasX = false;
            bool hasY = false;
            bool hasZ = false;
            if (!reader.TryConsume('}'))
            {
                while (true)
                {
                    reader.SkipWhitespace();
                    string name = reader.ReadString();
                    if (!seen.Add(name))
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.DuplicateField);
                    reader.SkipWhitespace();
                    reader.Expect(':');
                    reader.SkipWhitespace();
                    switch (name)
                    {
                        case "steamId": steamIdText = reader.ReadString(); hasSteamId = true; break;
                        case "isHost": isHost = reader.ReadBoolean(); hasIsHost = true; break;
                        case "x": x = reader.ReadSingle(); hasX = true; break;
                        case "y": y = reader.ReadSingle(); hasY = true; break;
                        case "z": z = reader.ReadSingle(); hasZ = true; break;
                        default: throw new JsonParseException(CheckpointCharacterPositionsFailure.UnknownField);
                    }
                    reader.SkipWhitespace();
                    if (reader.TryConsume('}')) break;
                    reader.Expect(',');
                }
            }
            if (!hasSteamId || !hasIsHost || !hasX || !hasY || !hasZ)
                throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
            if (!ulong.TryParse(steamIdText, NumberStyles.None,
                    CultureInfo.InvariantCulture, out ulong steamId) || steamId == 0UL)
                throw new JsonParseException(CheckpointCharacterPositionsFailure.InvalidSteamId);
            if (!IsValidPosition(x) || !IsValidPosition(y) || !IsValidPosition(z))
                throw new JsonParseException(CheckpointCharacterPositionsFailure.InvalidPosition);
            return new CheckpointCharacterPosition(steamId, isHost, x, y, z);
        }

        private static string FormatFloat(float value)
        {
            if (value == 0f) return "0";
            string formatted = value.ToString("G9", CultureInfo.InvariantCulture);
            int exponentIndex = formatted.IndexOfAny(new[] { 'E', 'e' });
            if (exponentIndex < 0) return formatted;
            string mantissa = formatted.Substring(0, exponentIndex);
            int exponent = int.Parse(formatted.Substring(exponentIndex + 1),
                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            string sign = exponent < 0 ? "-" : "+";
            string magnitude = Math.Abs(exponent).ToString("D2", CultureInfo.InvariantCulture);
            return mantissa + "E" + sign + magnitude;
        }

        private static bool IsValidPosition(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value) &&
               value >= -MaximumPositionMagnitude && value <= MaximumPositionMagnitude;

        private static bool IsSafeDiagnosticBasename(string slot)
        {
            if (string.IsNullOrEmpty(slot) || slot.Length > MaximumSlotLength ||
                slot == "." || slot == ".." || slot[slot.Length - 1] == '.')
                return false;
            for (int i = 0; i < slot.Length; i++)
            {
                char c = slot[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.'))
                    return false;
            }
            return true;
        }

        private static bool IsCanonicalUtcTimestamp(string savedAtUtc)
        {
            if (string.IsNullOrEmpty(savedAtUtc)) return false;
            if (!DateTime.TryParseExact(savedAtUtc, "O",
                    CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                    out DateTime parsed) || parsed.Kind != DateTimeKind.Utc)
                return false;
            return string.Equals(parsed.ToString("O", CultureInfo.InvariantCulture),
                savedAtUtc, StringComparison.Ordinal);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private sealed class JsonReader
        {
            private readonly string text;
            private int position;

            public JsonReader(string text) { this.text = text ?? string.Empty; }
            public bool AtEnd => position == text.Length;

            public void SkipWhitespace()
            {
                while (position < text.Length && (text[position] == ' ' ||
                    text[position] == '\t' || text[position] == '\r' || text[position] == '\n'))
                    position++;
            }

            public bool TryConsume(char value)
            {
                if (position >= text.Length || text[position] != value) return false;
                position++;
                return true;
            }

            public void Expect(char value)
            {
                if (!TryConsume(value))
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
            }

            public string ReadString()
            {
                Expect('"');
                var builder = new StringBuilder();
                while (position < text.Length)
                {
                    char c = text[position++];
                    if (c == '"') return builder.ToString();
                    if (c < 0x20)
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                    if (c == '\\')
                    {
                        if (position >= text.Length)
                            throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                        char escaped = text[position++];
                        switch (escaped)
                        {
                            case '"': builder.Append('"'); break;
                            case '\\': builder.Append('\\'); break;
                            case '/': builder.Append('/'); break;
                            case 'b': builder.Append('\b'); break;
                            case 'f': builder.Append('\f'); break;
                            case 'n': builder.Append('\n'); break;
                            case 'r': builder.Append('\r'); break;
                            case 't': builder.Append('\t'); break;
                            case 'u': AppendUnicodeEscape(builder); break;
                            default: throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                        }
                    }
                    else if (char.IsHighSurrogate(c))
                    {
                        if (position >= text.Length || !char.IsLowSurrogate(text[position]))
                            throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                        builder.Append(c).Append(text[position++]);
                    }
                    else if (char.IsLowSurrogate(c))
                    {
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                    }
                    else builder.Append(c);
                    if (builder.Length > MaximumBytes)
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.InvalidLength);
                }
                throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
            }

            private void AppendUnicodeEscape(StringBuilder builder)
            {
                char first = ReadHexCodeUnit();
                if (char.IsLowSurrogate(first))
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                if (!char.IsHighSurrogate(first))
                {
                    builder.Append(first);
                    return;
                }
                if (position + 2 > text.Length || text[position++] != '\\' || text[position++] != 'u')
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                char second = ReadHexCodeUnit();
                if (!char.IsLowSurrogate(second))
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                builder.Append(first).Append(second);
            }

            private char ReadHexCodeUnit()
            {
                if (position + 4 > text.Length)
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                int value = 0;
                for (int i = 0; i < 4; i++)
                {
                    char c = text[position++];
                    int digit = c >= '0' && c <= '9' ? c - '0' :
                        c >= 'a' && c <= 'f' ? c - 'a' + 10 :
                        c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
                    if (digit < 0)
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                    value = (value << 4) | digit;
                }
                return (char)value;
            }

            public int ReadInt32()
            {
                string number = ReadNumberToken();
                if (!int.TryParse(number, NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out int value))
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                return value;
            }

            public float ReadSingle()
            {
                string number = ReadNumberToken();
                if (!float.TryParse(number, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out float value))
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.InvalidPosition);
                return value;
            }

            private string ReadNumberToken()
            {
                int start = position;
                if (position < text.Length && text[position] == '-') position++;
                if (position >= text.Length)
                    throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                if (text[position] == '0')
                {
                    position++;
                    if (position < text.Length && IsDigit(text[position]))
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                }
                else
                {
                    if (text[position] < '1' || text[position] > '9')
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                    while (position < text.Length && IsDigit(text[position])) position++;
                }
                if (position < text.Length && text[position] == '.')
                {
                    position++;
                    int fractionStart = position;
                    while (position < text.Length && IsDigit(text[position])) position++;
                    if (position == fractionStart)
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                }
                if (position < text.Length && (text[position] == 'e' || text[position] == 'E'))
                {
                    position++;
                    if (position < text.Length && (text[position] == '+' || text[position] == '-')) position++;
                    int exponentStart = position;
                    while (position < text.Length && IsDigit(text[position])) position++;
                    if (position == exponentStart)
                        throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
                }
                return text.Substring(start, position - start);
            }

            public bool ReadBoolean()
            {
                if (ConsumeKeyword("true")) return true;
                if (ConsumeKeyword("false")) return false;
                throw new JsonParseException(CheckpointCharacterPositionsFailure.MalformedJson);
            }

            private bool ConsumeKeyword(string keyword)
            {
                if (position + keyword.Length > text.Length ||
                    string.CompareOrdinal(text, position, keyword, 0, keyword.Length) != 0)
                    return false;
                position += keyword.Length;
                return true;
            }

            private static bool IsDigit(char c) => c >= '0' && c <= '9';
        }

        private sealed class JsonParseException : Exception
        {
            public JsonParseException(CheckpointCharacterPositionsFailure failure)
            {
                Failure = failure;
            }
            public CheckpointCharacterPositionsFailure Failure { get; }
        }
    }
}
