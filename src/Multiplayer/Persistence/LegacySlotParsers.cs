using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Name rules for one native save slot, as the four writers that name
    /// slots produce them: the native allocator (numeric <c>N</c>), the co-op
    /// allocator (<c>coop_N</c>), the manual-save allocator
    /// (<c>manual_save_N</c> and <c>coop_manual_save_N</c>) and the save
    /// receiver (<c>coop_yyyyMMdd_HHmmss</c> plus an optional <c>_N</c>).
    /// Typed campaigns own the <c>coop_</c> plus 32 hexadecimal digits shape.
    /// A name is only a hint about where a save came from; it never proves
    /// ownership.
    /// </summary>
    internal static class LegacySlotNames
    {
        internal const int MaximumClaimNameLength = 128;
        internal const string CoopPrefix = "coop_";
        private const int DownloadDateDigits = 8;

        /// <summary>
        /// True when the name can be joined to the save folder without leaving
        /// it or aliasing another file. This is the bar for reading files named
        /// after the slot; it is wider than <see cref="IsClaimSafe"/>.
        /// </summary>
        internal static bool IsLookupSafe(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 255 ||
                name == "." || name == ".." ||
                name[name.Length - 1] == '.' || name[name.Length - 1] == ' ')
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c < ' ' || c == '/' || c == '\\' || c == ':' || c == '*' ||
                    c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                    return false;
            }
            return true;
        }

        /// <summary>
        /// True for the bounded ASCII basename a conversion claim and a position
        /// sidecar's slot field may carry. Same charset and length as the
        /// canonical positions codec.
        /// </summary>
        internal static bool IsClaimSafe(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaximumClaimNameLength ||
                name == "." || name == ".." || name[name.Length - 1] == '.')
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.'))
                    return false;
            }
            return true;
        }

        internal static bool HasCoopPrefix(string name) =>
            name != null && name.StartsWith(CoopPrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The typed campaign basename shape: <c>coop_</c> and 32 hexadecimal
        /// digits, in either case, exactly like the native materialization
        /// codec reserves it. Such a slot is never a legacy save.
        /// </summary>
        internal static bool IsTypedCampaignName(string name)
        {
            if (name == null || name.Length != CoopPrefix.Length + 32 ||
                !HasCoopPrefix(name))
                return false;
            for (int i = CoopPrefix.Length; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') ||
                      (c >= 'A' && c <= 'F')))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// The receiving side's local name for a downloaded host save:
        /// <c>coop_</c>, eight date digits, an underscore and a suffix.
        /// </summary>
        internal static bool IsDownloadedCopyName(string name)
        {
            int separator = CoopPrefix.Length + DownloadDateDigits;
            if (name == null || name.Length <= separator + 1 || !HasCoopPrefix(name) ||
                name[separator] != '_')
                return false;
            for (int i = CoopPrefix.Length; i < separator; i++)
                if (name[i] < '0' || name[i] > '9') return false;
            return true;
        }
    }

    /// <summary>One member of a flat JSON object: a string or a number.</summary>
    internal sealed class LegacyJsonMember
    {
        internal LegacyJsonMember(string name, bool isNumber, string text)
        {
            Name = name;
            IsNumber = isNumber;
            Text = text;
        }

        internal string Name { get; }
        internal bool IsNumber { get; }

        /// <summary>The unescaped string, or the exact number token.</summary>
        internal string Text { get; }
    }

    /// <summary>
    /// Strict reader for one flat JSON object whose values are strings or
    /// numbers. It refuses invalid UTF-8, a byte-order mark, duplicate names,
    /// nested values, literals, unescaped control characters and trailing
    /// content, so a document it accepts has exactly one reading.
    /// </summary>
    internal static class LegacyFlatJson
    {
        internal const int MaximumMembers = 16;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static bool TryParse(byte[] bytes, int maximumBytes,
            out LegacyJsonMember[] members)
        {
            members = null;
            if (bytes == null || bytes.Length == 0 || bytes.Length > maximumBytes)
                return false;
            string text;
            try { text = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException) { return false; }

            var reader = new Reader(text);
            var parsed = new List<LegacyJsonMember>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            reader.SkipWhitespace();
            if (!reader.TryConsume('{')) return false;
            reader.SkipWhitespace();
            if (!reader.TryConsume('}'))
            {
                while (true)
                {
                    reader.SkipWhitespace();
                    if (!reader.TryReadString(out string name) || !names.Add(name) ||
                        parsed.Count >= MaximumMembers)
                        return false;
                    reader.SkipWhitespace();
                    if (!reader.TryConsume(':')) return false;
                    reader.SkipWhitespace();
                    if (reader.PeekIs('"'))
                    {
                        if (!reader.TryReadString(out string value)) return false;
                        parsed.Add(new LegacyJsonMember(name, false, value));
                    }
                    else
                    {
                        if (!reader.TryReadNumberToken(out string token)) return false;
                        parsed.Add(new LegacyJsonMember(name, true, token));
                    }
                    reader.SkipWhitespace();
                    if (reader.TryConsume('}')) break;
                    if (!reader.TryConsume(',')) return false;
                }
            }
            reader.SkipWhitespace();
            if (!reader.AtEnd) return false;
            members = parsed.ToArray();
            return true;
        }

        private sealed class Reader
        {
            private readonly string text;
            private int position;

            internal Reader(string value) { text = value; }
            internal bool AtEnd => position == text.Length;

            internal bool PeekIs(char c) => position < text.Length && text[position] == c;

            internal void SkipWhitespace()
            {
                while (position < text.Length && (text[position] == ' ' ||
                    text[position] == '\t' || text[position] == '\r' ||
                    text[position] == '\n'))
                    position++;
            }

            internal bool TryConsume(char c)
            {
                if (!PeekIs(c)) return false;
                position++;
                return true;
            }

            internal bool TryReadString(out string value)
            {
                value = null;
                if (!TryConsume('"')) return false;
                var builder = new StringBuilder();
                while (position < text.Length)
                {
                    char c = text[position++];
                    if (c == '"')
                    {
                        value = builder.ToString();
                        return true;
                    }
                    if (c < 0x20) return false;
                    if (c != '\\')
                    {
                        builder.Append(c);
                        continue;
                    }
                    if (position >= text.Length) return false;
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
                        case 'u':
                            if (position + 4 > text.Length) return false;
                            int code = 0;
                            for (int i = 0; i < 4; i++)
                            {
                                int digit = HexValue(text[position++]);
                                if (digit < 0) return false;
                                code = (code << 4) | digit;
                            }
                            builder.Append((char)code);
                            break;
                        default: return false;
                    }
                }
                return false;
            }

            internal bool TryReadNumberToken(out string token)
            {
                token = null;
                int start = position;
                if (PeekIs('-')) position++;
                if (position >= text.Length) return false;
                if (text[position] == '0')
                {
                    position++;
                    if (position < text.Length && IsDigit(text[position])) return false;
                }
                else
                {
                    if (text[position] < '1' || text[position] > '9') return false;
                    while (position < text.Length && IsDigit(text[position])) position++;
                }
                if (PeekIs('.'))
                {
                    position++;
                    int fraction = position;
                    while (position < text.Length && IsDigit(text[position])) position++;
                    if (position == fraction) return false;
                }
                if (PeekIs('e') || PeekIs('E'))
                {
                    position++;
                    if (PeekIs('+') || PeekIs('-')) position++;
                    int exponent = position;
                    while (position < text.Length && IsDigit(text[position])) position++;
                    if (position == exponent) return false;
                }
                token = text.Substring(start, position - start);
                return true;
            }

            private static bool IsDigit(char c) => c >= '0' && c <= '9';

            private static int HexValue(char c) =>
                c >= '0' && c <= '9' ? c - '0' :
                c >= 'a' && c <= 'f' ? c - 'a' + 10 :
                c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
        }
    }

    /// <summary>
    /// The native <c>.info</c> metadata shape of every legacy slot (NativeInfo
    /// format 1): exactly the four serialized <c>SaveSlotData</c> fields, with
    /// non-null strings and finite numbers. The typed reader decodes the same
    /// bytes again with the game's own schema before any conversion; this check
    /// only keeps a slot that reader would refuse from being offered.
    /// </summary>
    internal static class LegacyInfoShape
    {
        internal static bool IsNativeInfoFormat1(byte[] bytes)
        {
            if (!LegacyFlatJson.TryParse(bytes, (int)CheckpointManifest.MaxNativeInfoBytes,
                    out LegacyJsonMember[] members) || members.Length != 4)
                return false;
            for (int i = 0; i < members.Length; i++)
            {
                LegacyJsonMember member = members[i];
                switch (member.Name)
                {
                    case "stats":
                    case "real_time":
                        if (member.IsNumber) return false;
                        break;
                    case "game_time":
                    case "version":
                        if (!member.IsNumber || !IsFiniteSingle(member.Text)) return false;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool IsFiniteSingle(string token)
        {
            return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture,
                       out double value) && !double.IsNaN(value) &&
                   !double.IsInfinity((float)value);
        }
    }

    /// <summary>
    /// The host save cache (<c>coop_save_cache.txt</c>) read only as provenance:
    /// which local slots, and which <c>.dat</c> contents, were downloaded from a
    /// host. It follows the file's documented schemas (a headerless file, schema
    /// 1 and schema 2), keeps every row whose column count fits the declared
    /// schema and does not judge a row's host or seed. A file whose schema
    /// marker is malformed, repeated, late or newer is blocked as a whole by the
    /// live loader and is <see cref="IsReliable"/> false here. The host slot
    /// column is the other machine's name and is deliberately never consulted.
    /// </summary>
    internal sealed class LegacySaveCacheIndex
    {
        internal const string SchemaHeaderPrefix = "# gkc-cache-schema=";
        private const int NewestSchema = 2;

        private readonly HashSet<string> localSlots;
        private readonly HashSet<string> contentHashes;

        private LegacySaveCacheIndex(bool reliable, HashSet<string> slots,
            HashSet<string> hashes)
        {
            IsReliable = reliable;
            localSlots = slots;
            contentHashes = hashes;
        }

        /// <summary>False when the file cannot be trusted as a whole.</summary>
        internal bool IsReliable { get; }

        internal static LegacySaveCacheIndex CreateUnreliable() =>
            new LegacySaveCacheIndex(false,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.Ordinal));

        internal static LegacySaveCacheIndex Parse(byte[] bytes)
        {
            if (bytes == null) return CreateUnreliable();
            string text = new UTF8Encoding(false, false).GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);

            var slots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            int declaredSchema = 0;
            bool sawData = false;
            foreach (string rawLine in text.Split(new[] { "\r\n", "\n", "\r" },
                         StringSplitOptions.None))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                string trimmed = rawLine.TrimStart();
                if (trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    if (!trimmed.StartsWith(SchemaHeaderPrefix, StringComparison.Ordinal))
                        continue;
                    if (sawData || declaredSchema != 0 ||
                        !TryParseSchema(trimmed.Substring(SchemaHeaderPrefix.Length),
                            out int schema))
                        return CreateUnreliable();
                    declaredSchema = schema;
                    continue;
                }

                sawData = true;
                string[] parts = rawLine.Split('\t');
                if (parts.Length < 4) continue;
                bool sevenColumns = parts.Length == 7;
                bool oldColumns = parts.Length == 4 || parts.Length == 5;
                bool accepted = declaredSchema == 0 ? sevenColumns || oldColumns
                    : declaredSchema == NewestSchema ? sevenColumns : oldColumns;
                if (!accepted) continue;

                string slot = sevenColumns ? parts[3] : parts[1];
                string hash = sevenColumns ? parts[4] : parts[2];
                if (slot.Length > 0) slots.Add(slot);
                if (hash.Length == 64) hashes.Add(hash.ToLowerInvariant());
            }
            return new LegacySaveCacheIndex(true, slots, hashes);
        }

        /// <summary>True when a row names this local slot as a downloaded mirror.</summary>
        internal bool ListsLocalSlot(string basename) =>
            !string.IsNullOrEmpty(basename) && localSlots.Contains(basename);

        /// <summary>True when a row records exactly this <c>.dat</c> content.</summary>
        internal bool ListsContentHash(byte[] datSha256)
        {
            if (datSha256 == null || datSha256.Length != 32) return false;
            return contentHashes.Contains(LegacyConversionClaimKey.ToHex(datSha256));
        }

        private static bool TryParseSchema(string value, out int schema)
        {
            schema = 0;
            if (string.IsNullOrEmpty(value) || value.Length > 2) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '0' || value[i] > '9') return false;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out int parsed) || parsed < 1 || parsed > NewestSchema ||
                !string.Equals(value, parsed.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal))
                return false;
            schema = parsed;
            return true;
        }
    }

    internal enum LegacySidecarKind : byte
    {
        /// <summary>Unreadable, invalid, unsupported or ambiguous content.</summary>
        Malformed = 0,

        /// <summary>The sidecar names a different slot than the one asked about.</summary>
        SlotMismatch = 1,

        /// <summary>Entries exist but not exactly one is flagged as the host.</summary>
        HostAmbiguous = 2,

        /// <summary>The first-beta shape: version, slot and time, no entries at all.</summary>
        NoPlayers = 3,

        /// <summary>Entries with exactly one host.</summary>
        Players = 4
    }

    /// <summary>What one position sidecar says about who played the slot.</summary>
    internal sealed class LegacySidecarFacts
    {
        private readonly LegacyRoster members;

        internal LegacySidecarFacts(LegacySidecarKind kind, LegacyRoster everyone,
            ulong flaggedHost)
        {
            Kind = kind;
            members = everyone ?? LegacyRoster.Empty;
            FlaggedHost = flaggedHost;
        }

        internal LegacySidecarKind Kind { get; }

        /// <summary>Every entry, stale or live, in ascending order.</summary>
        internal LegacyRoster Members => members;

        /// <summary>The single entry flagged as host; zero unless <see cref="Kind"/> is Players.</summary>
        internal ulong FlaggedHost { get; }
    }

    /// <summary>
    /// Reads a legacy <c>.coop_positions.json</c> through the same strict codec the
    /// sidecar migration uses, so a sidecar offered for conversion is one that
    /// migration can later copy. The one extra shape is the first beta's, which
    /// wrote no <c>players</c> member: it binds no host and is not malformed.
    /// </summary>
    internal static class LegacySidecarProbe
    {
        internal static LegacySidecarFacts Probe(byte[] bytes, string basename)
        {
            try
            {
                if (CheckpointCharacterPositionsCodec.TryMigrateLegacy(bytes, basename,
                        out CheckpointCharacterPositions migrated, out var failure) &&
                    migrated != null)
                {
                    var ids = new List<ulong>(migrated.PlayerCount);
                    ulong host = 0UL;
                    for (int i = 0; i < migrated.PlayerCount; i++)
                    {
                        CheckpointCharacterPosition player = migrated.GetPlayer(i);
                        ids.Add(player.SteamId);
                        if (player.IsHost) host = player.SteamId;
                    }
                    return new LegacySidecarFacts(LegacySidecarKind.Players,
                        LegacyRoster.FromUnsorted(ids), host);
                }

                switch (failure)
                {
                    case CheckpointCharacterPositionsFailure.InvalidSlot:
                        return Of(LegacySidecarKind.SlotMismatch);
                    case CheckpointCharacterPositionsFailure.InvalidHost:
                        return Of(LegacySidecarKind.HostAmbiguous);
                    case CheckpointCharacterPositionsFailure.MalformedJson:
                        return ProbeFirstBetaShape(bytes, basename);
                    default:
                        return Of(LegacySidecarKind.Malformed);
                }
            }
            catch (Exception)
            {
                return Of(LegacySidecarKind.Malformed);
            }
        }

        private static LegacySidecarFacts ProbeFirstBetaShape(byte[] bytes, string basename)
        {
            if (!LegacyFlatJson.TryParse(bytes, CheckpointCharacterPositionsCodec.MaximumBytes,
                    out LegacyJsonMember[] members) || members.Length != 3)
                return Of(LegacySidecarKind.Malformed);
            string slot = null;
            string savedAtUtc = null;
            bool version = false;
            for (int i = 0; i < members.Length; i++)
            {
                LegacyJsonMember member = members[i];
                switch (member.Name)
                {
                    case "version":
                        if (!member.IsNumber || member.Text != "1") return Of(LegacySidecarKind.Malformed);
                        version = true;
                        break;
                    case "slot":
                        if (member.IsNumber) return Of(LegacySidecarKind.Malformed);
                        slot = member.Text;
                        break;
                    case "savedAtUtc":
                        if (member.IsNumber) return Of(LegacySidecarKind.Malformed);
                        savedAtUtc = member.Text;
                        break;
                    default:
                        return Of(LegacySidecarKind.Malformed);
                }
            }
            if (!version || slot == null || savedAtUtc == null ||
                !CheckpointCharacterPositionsCodec.ValidateMetadata(slot, savedAtUtc, out _))
                return Of(LegacySidecarKind.Malformed);
            return Of(string.Equals(slot, basename, StringComparison.Ordinal)
                ? LegacySidecarKind.NoPlayers : LegacySidecarKind.SlotMismatch);
        }

        private static LegacySidecarFacts Of(LegacySidecarKind kind) =>
            new LegacySidecarFacts(kind, LegacyRoster.Empty, 0UL);
    }

    /// <summary>What one campaign identification record says about the slot.</summary>
    internal sealed class LegacyIdentityFacts
    {
        internal LegacyIdentityFacts(int worldSeed, LegacyRoster everyone)
        {
            WorldSeed = worldSeed;
            Members = everyone ?? LegacyRoster.Empty;
        }

        /// <summary>The seed of the world the record was written for.</summary>
        internal int WorldSeed { get; }

        /// <summary>Every retained character in ascending order.</summary>
        internal LegacyRoster Members { get; }
    }

    /// <summary>
    /// Decodes a <c>.coop_identity.dat</c> record with the production decoder
    /// (magic, version, bounded count, ascending unique IDs, valid colours,
    /// unique ordinals and a matching checksum). Whether its seed belongs to
    /// the save beside it is the classifier's decision, not the decoder's.
    /// </summary>
    internal static class LegacyIdentityProbe
    {
        internal static bool TryProbe(byte[] bytes, out LegacyIdentityFacts facts)
        {
            facts = null;
            try
            {
                if (!PlayerIdentificationCampaignState.TryDecode(bytes,
                        out PlayerIdentificationCampaignState state, out _) || state == null)
                    return false;
                var ids = new List<ulong>(state.Count);
                for (int i = 0; i < state.Count; i++) ids.Add(state.GetEntry(i).SteamId);
                facts = new LegacyIdentityFacts(state.WorldSeed, LegacyRoster.FromUnsorted(ids));
                return true;
            }
            catch (Exception)
            {
                facts = null;
                return false;
            }
        }
    }

    /// <summary>
    /// An immutable, ascending, duplicate-free set of Steam IDs. It holds the
    /// players a legacy slot's own files name (never a live session roster) and
    /// is carried by the evidence, classification or claim that owns it.
    /// </summary>
    internal sealed class LegacyRoster
    {
        private readonly ulong[] ids;

        private LegacyRoster(ulong[] sortedUnique) { ids = sortedUnique; }

        internal static LegacyRoster Empty { get; } = new LegacyRoster(new ulong[0]);

        internal int Count => ids.Length;

        internal ulong this[int index] => ids[index];

        /// <summary>
        /// Builds the set from IDs in any order. Zero IDs are dropped (they name
        /// nobody) and repeats collapse to one entry.
        /// </summary>
        internal static LegacyRoster FromUnsorted(IEnumerable<ulong> values)
        {
            if (values == null) return Empty;
            var distinct = new HashSet<ulong>();
            foreach (ulong value in values)
                if (value != 0UL) distinct.Add(value);
            var sorted = new ulong[distinct.Count];
            distinct.CopyTo(sorted);
            Array.Sort(sorted);
            return new LegacyRoster(sorted);
        }

        internal bool Contains(ulong value) => Array.BinarySearch(ids, value) >= 0;

        internal LegacyRoster Union(LegacyRoster other, ulong extra)
        {
            var all = new List<ulong>(ids);
            if (other != null) all.AddRange(other.ids);
            all.Add(extra);
            return FromUnsorted(all);
        }

        /// <summary>A detached copy, ascending.</summary>
        internal ulong[] ToArray() => (ulong[])ids.Clone();
    }
}
