using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The host-authoritative session configuration as one canonical wire token.
    ///
    /// Some settings change shared, persisted or authoritative behaviour instead of
    /// only the local presentation: which world-state streams participate, whether
    /// high-risk interactions are relayed to the host, which object ids are
    /// host-authoritative, whether a joiner's personal profile survives the host's
    /// load, whether debug commands apply for every player, which DLC subsystems
    /// synchronize, and whether the reliable channel deliberately drops datagrams.
    /// Two peers that disagree about one of those do not merely look different: one
    /// of them skips or performs a shared mutation the other does not, and the load
    /// barrier's receiver proof is itself computed from a configuration-gated
    /// receiver set, so a disagreement can stall admission instead of surfacing.
    /// The token is therefore part of the admission identity, not a preference
    /// exchange. Purely local presentation, input, pacing, chat, cosmetics and
    /// diagnostics settings are deliberately not part of it.
    ///
    /// The encoding is a sorted multiset of <c>id=value</c> pairs joined by ';'.
    /// Every known id is emitted exactly once except the repeatable allowlist id,
    /// values are bounded ASCII, and equivalent configurations produce one
    /// byte-identical token, so two peers compare the same way everywhere. An
    /// unavailable or malformed token never matches anything.
    /// </summary>
    public static class AuthorityConfigIdentity
    {
        /// <summary>Bytes of one canonical token.</summary>
        public const int MaxTokenBytes = 320;
        // Steam rich-presence values are limited to 256 bytes. Leave headroom
        // for a terminator and use two keys for the full supported lobby token.
        public const int PresencePartBytes = 240;

        public static string PresencePart(string token, bool tail)
        {
            if (!TryNormalize(token, out string normalized))
                return string.Empty;
            if (tail)
                return normalized.Length > PresencePartBytes
                    ? normalized.Substring(PresencePartBytes) : string.Empty;
            return normalized.Substring(0, Math.Min(PresencePartBytes, normalized.Length));
        }

        public static string FromPresenceParts(string head, string tail)
        {
            if (string.IsNullOrEmpty(head) || head.Length > PresencePartBytes ||
                (tail ?? string.Empty).Length > MaxTokenBytes - PresencePartBytes)
                return string.Empty;
            return TryNormalize(head + (tail ?? string.Empty), out string normalized)
                ? normalized : string.Empty;
        }

        /// <summary>
        /// Pairs in one token. The repeatable allowlist id can contribute several,
        /// so this bounds both the fixed keys and a shared object-id list.
        /// </summary>
        public const int MaxPairs = 24;

        public const int MaxIdLength = 32;

        public const int MaxValueLength = 64;

        // Wire ids. Renaming one changes the token, so they are part of the
        // protocol revision like any other body field.
        public const string KeyCheats = "cheats";
        public const string KeyDlcRefugees = "dlc_refugees";
        public const string KeyDlcSouls = "dlc_souls";
        public const string KeyDlcStories = "dlc_stories";
        public const string KeyHostAuthorityIds = "host_authority_ids";
        public const string KeyHostAuthorityInteractions = "host_authority_interactions";
        public const string KeyJoinerProfilePersistence = "joiner_profile_persistence";
        public const string KeyChaosDropRate = "test_chaos_drop_rate";
        /// <summary>
        /// Fingerprint of the developer fault-injection settings: "off", or eight
        /// lowercase hex digits computed by NetworkFaultSettings. The settings
        /// themselves are too long for a value.
        /// </summary>
        public const string KeyFaults = "test_faults";
        public const string FaultsOff = "off";
        public const string KeyWgoStateSync = "wgo_state_sync";
        public const string KeyWgoTransformSync = "wgo_transform_sync";

        // Ordinal-sorted so a token can be produced and compared without a lookup.
        private static readonly string[] KnownKeys =
        {
            KeyCheats,
            KeyDlcRefugees,
            KeyDlcSouls,
            KeyDlcStories,
            KeyHostAuthorityIds,
            KeyHostAuthorityInteractions,
            KeyJoinerProfilePersistence,
            KeyChaosDropRate,
            KeyFaults,
            KeyWgoStateSync,
            KeyWgoTransformSync
        };

        /// <summary>
        /// The ids this revision understands. A build that has no reader for an id
        /// here is a build bug: tokens carrying an id outside this list are
        /// rejected instead of trusted.
        /// </summary>
        public static IReadOnlyList<string> KnownKeyIds => KnownKeys;

        /// <summary>
        /// Encodes pairs into the canonical token. Invalid, unknown or
        /// unbalanced entries throw instead of producing a token the strict
        /// decoder would reject.
        /// </summary>
        public static string Encode(IEnumerable<KeyValuePair<string, string>> pairs)
        {
            if (pairs == null)
                throw new ArgumentNullException(nameof(pairs));

            var sorted = new List<KeyValuePair<string, string>>();
            foreach (var pair in pairs)
            {
                if (!IsKnownKey(pair.Key) || !IsValidId(pair.Key) ||
                    !IsValidValue(pair.Value) || !IsTypedValue(pair.Key, pair.Value))
                {
                    throw new ArgumentException(
                        $"Invalid authority-config entry '{pair.Key}={pair.Value}'");
                }

                sorted.Add(pair);
            }

            if (sorted.Count > MaxPairs)
                throw new ArgumentException(
                    $"Authority-config token exceeds {MaxPairs} entries");

            sorted.Sort(ComparePairs);
            for (int i = 1; i < sorted.Count; i++)
            {
                if (sorted[i].Key == sorted[i - 1].Key &&
                    sorted[i].Key != KeyHostAuthorityIds &&
                    sorted[i].Value != sorted[i - 1].Value)
                    throw new ArgumentException("Contradictory authority-config values");
            }
            var text = new StringBuilder();
            for (int i = 0; i < sorted.Count; i++)
            {
                if (i > 0)
                    text.Append(';');
                text.Append(sorted[i].Key).Append('=').Append(sorted[i].Value);
            }

            string token = text.ToString();
            if (token.Length > MaxTokenBytes)
                throw new ArgumentException(
                    $"Authority-config token exceeds {MaxTokenBytes} bytes");

            return token;
        }

        /// <summary>
        /// Re-encodes a received token into its canonical form. Order and
        /// duplicate identical entries are tolerated; empty entries, unknown ids,
        /// illegal characters and unpaired values are rejected so a malformed
        /// claim never normalizes into something that matches. An absent token is
        /// unavailable, never an empty configuration.
        /// </summary>
        public static bool TryNormalize(string raw, out string token)
        {
            token = string.Empty;
            if (raw == null)
                return false;

            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxTokenBytes)
                return false;

            // The canonical form never has an empty entry, so a stray separator is
            // rejected instead of silently dropped.
            if (trimmed[0] == ';' || trimmed[trimmed.Length - 1] == ';')
                return false;

            var pairs = new List<KeyValuePair<string, string>>();
            int index = 0;
            while (index < trimmed.Length)
            {
                int separator = trimmed.IndexOf(';', index);
                string entry = separator < 0
                    ? trimmed.Substring(index)
                    : trimmed.Substring(index, separator - index);
                index = separator < 0 ? trimmed.Length : separator + 1;

                int equals = entry.IndexOf('=');
                if (equals <= 0 || equals == entry.Length - 1)
                    return false;

                string id = entry.Substring(0, equals);
                string value = entry.Substring(equals + 1);
                if (!IsValidId(id) || !IsValidValue(value) || !IsKnownKey(id) ||
                    !IsTypedValue(id, value))
                    return false;

                pairs.Add(new KeyValuePair<string, string>(id, value));
                if (pairs.Count > MaxPairs)
                    return false;
            }

            pairs.Sort(ComparePairs);
            for (int i = pairs.Count - 1; i > 0; i--)
            {
                if (ComparePairs(pairs[i], pairs[i - 1]) == 0)
                    pairs.RemoveAt(i);
                else if (pairs[i].Key == pairs[i - 1].Key &&
                    pairs[i].Key != KeyHostAuthorityIds)
                    return false;
            }

            token = Encode(pairs);
            return true;
        }

        /// <summary>
        /// True only when both sides are valid and byte-identical after
        /// normalization. An unavailable token on either side never matches.
        /// </summary>
        public static bool IsMatch(string left, string right)
        {
            return TryNormalize(left, out string normalizedLeft) &&
                TryNormalize(right, out string normalizedRight) &&
                string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
        }

        /// <summary>
        /// One line per setting that differs, written from the joiner's point of
        /// view: the host's value first, then the reading player's. Empty when the
        /// tokens are equal or either cannot be parsed, in which case the caller
        /// reports the unavailable side instead.
        /// </summary>
        public static string DescribeDifferences(string hostToken, string yoursToken)
        {
            if (!TryNormalize(hostToken, out string normalizedHost) ||
                !TryNormalize(yoursToken, out string normalizedYours))
            {
                return string.Empty;
            }

            if (string.Equals(normalizedHost, normalizedYours, StringComparison.Ordinal))
                return string.Empty;

            Dictionary<string, List<string>> host = GroupByKey(normalizedHost);
            Dictionary<string, List<string>> yours = GroupByKey(normalizedYours);
            var text = new StringBuilder();
            for (int i = 0; i < KnownKeys.Length; i++)
            {
                string id = KnownKeys[i];
                string hostValues = JoinValues(host, id);
                string yoursValues = JoinValues(yours, id);
                if (string.Equals(hostValues, yoursValues, StringComparison.Ordinal))
                    continue;

                if (text.Length > 0)
                    text.Append("; ");
                text.Append(DescribeKey(id))
                    .Append(" (host: ").Append(Display(hostValues))
                    .Append(", yours: ").Append(Display(yoursValues))
                    .Append(')');
            }

            return text.ToString();
        }

        /// <summary>
        /// The user-visible name of one setting: the exact configuration path, so
        /// a rejection tells the player where to change it.
        /// </summary>
        public static string DescribeKey(string id)
        {
            switch (id)
            {
                case KeyCheats:
                    return "Cheats/EnableCheats";
                case KeyDlcRefugees:
                    return "DLC/EnableDLCRefugees";
                case KeyDlcSouls:
                    return "DLC/EnableDLCSouls";
                case KeyDlcStories:
                    return "DLC/EnableDLCStories";
                case KeyHostAuthorityIds:
                    return "Network/HostAuthorityObjectIds";
                case KeyHostAuthorityInteractions:
                    return "Network/EnableHostAuthorityInteractions";
                case KeyJoinerProfilePersistence:
                    return "Network/EnableJoinerProfilePersistence";
                case KeyChaosDropRate:
                    return "Debug/ReliableChannelChaosDropRate";
                case KeyFaults:
                    return "Debug/NetworkFault* (fault injection)";
                case KeyWgoStateSync:
                    return "Performance/EnableLiveWGOStateSyncOptimized";
                case KeyWgoTransformSync:
                    return "Network/EnableLiveWGOTransformSync";
                default:
                    return id ?? string.Empty;
            }
        }

        private static bool IsKnownKey(string id)
        {
            for (int i = 0; i < KnownKeys.Length; i++)
            {
                if (string.Equals(KnownKeys[i], id, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool IsValidId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
                return false;

            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool allowed =
                    (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') ||
                    c == '_';
                if (!allowed)
                    return false;
            }

            return true;
        }

        private static bool IsValidValue(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxValueLength)
                return false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed =
                    (c >= '0' && c <= '9') ||
                    (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    c == '.' || c == '-' || c == '_' || c == '+';
                if (!allowed)
                    return false;
            }

            return true;
        }

        /// <summary>True for "off" or eight lowercase hex digits.</summary>
        public static bool IsFaultFingerprint(string value)
        {
            if (value == FaultsOff)
                return true;
            if (value == null || value.Length != 8)
                return false;
            foreach (char c in value)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }
            return true;
        }

        private static bool IsTypedValue(string id, string value)
        {
            if (id == KeyHostAuthorityIds)
                return true;
            if (id == KeyFaults)
                return IsFaultFingerprint(value);
            if (id != KeyChaosDropRate)
                return value == "true" || value == "false";
            return float.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out float rate) &&
                !float.IsNaN(rate) && !float.IsInfinity(rate) &&
                rate >= 0f && rate <= 0.95f &&
                rate.ToString("R", CultureInfo.InvariantCulture) == value;
        }

        private static int ComparePairs(
            KeyValuePair<string, string> left,
            KeyValuePair<string, string> right)
        {
            int byKey = string.CompareOrdinal(left.Key, right.Key);
            return byKey != 0
                ? byKey
                : string.CompareOrdinal(left.Value, right.Value);
        }

        private static Dictionary<string, List<string>> GroupByKey(string token)
        {
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            string[] entries = token.Split(';');
            for (int i = 0; i < entries.Length; i++)
            {
                int equals = entries[i].IndexOf('=');
                if (equals <= 0)
                    continue;

                string id = entries[i].Substring(0, equals);
                if (!map.TryGetValue(id, out List<string> values))
                {
                    values = new List<string>();
                    map[id] = values;
                }

                values.Add(entries[i].Substring(equals + 1));
            }

            return map;
        }

        private static string JoinValues(
            Dictionary<string, List<string>> values,
            string id)
        {
            if (!values.TryGetValue(id, out List<string> entries) ||
                entries.Count == 0)
            {
                return string.Empty;
            }

            entries.Sort(StringComparer.Ordinal);
            return string.Join(", ", entries.ToArray());
        }

        private static string Display(string values)
        {
            return string.IsNullOrEmpty(values) ? "not set" : values;
        }
    }
}
