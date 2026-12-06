using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What one local-network discovery datagram is. <see cref="None"/> is the
    /// refused value: anything that is not provably one of the two known shapes
    /// is ignored without a reply, a table entry or a log line.
    /// </summary>
    public enum LanDatagramKind
    {
        None = 0,
        Request = 1,
        Advertisement = 2
    }

    /// <summary>Outcome of offering one advertisement to the bounded table.</summary>
    public enum LanTableResult
    {
        None = 0,
        Added = 1,
        Updated = 2,
        RejectedFull = 3,
        RejectedPerSource = 4,
        RejectedSourceConflict = 5,
        RejectedInvalid = 6
    }

    /// <summary>
    /// One decoded local-network advertisement. Every value is an unauthenticated
    /// hint read from a UDP broadcast: it may decide what a browser row shows,
    /// never who is admitted. Steam identities are plain numbers here so the
    /// policy stays free of Steam types.
    /// </summary>
    public sealed class LanAdvertisement
    {
        /// <summary>Second wire field: the sender's plugin version, written unencoded.</summary>
        public string SenderVersion;
        public ulong LobbyId;
        public ulong HostSteamId;
        public string HostName;
        public int CurrentPlayers;
        public int MaxPlayers;
        public string Status;
        public string Visibility;
        public string ModVersion;
        public string DlcRequirements;
        public string ProtocolRevision;
        public string GameBuild;
        public string AuthorityConfig;

        public LanAdvertisement Clone()
        {
            return (LanAdvertisement)MemberwiseClone();
        }
    }

    /// <summary>One table row handed to a reader: a copy, never the live entry.</summary>
    public sealed class LanDiscoveredServer
    {
        public LanAdvertisement Advertisement;
        public string Source;
        public long LastSeenMs;
    }

    /// <summary>
    /// Bounds and strict parsing for local-network discovery. The discovery port
    /// accepts datagrams from any machine on the segment, before Steam has
    /// authenticated anyone, so every number here limits what an unauthenticated
    /// sender can make this process allocate, remember, answer or log. A datagram
    /// that violates a bound is ignored as a whole: nothing is truncated or
    /// repaired, because a repaired hint would be shown to the player as if the
    /// host had sent it.
    /// </summary>
    public static class LanDiscoveryPolicy
    {
        public const string ProtocolMagic = "GYKCOOP_LAN_V1";
        public const string DiscoveryRequest = "DISCOVER";

        /// <summary>Largest datagram examined at all; stays under one Ethernet frame.</summary>
        public const int MaxDatagramBytes = 1400;

        /// <summary>
        /// Largest probe. A probe is answered with a much larger advertisement, so
        /// it has no reason to carry more than its four short fields.
        /// </summary>
        public const int MaxRequestBytes = 256;

        /// <summary>Fields in one datagram; the current advertisement has fourteen.</summary>
        public const int MaxFields = 16;

        /// <summary>Fields an advertisement had before the optional tail was added.</summary>
        public const int MinAdvertisementFields = 10;

        public const int MinRequestFields = 2;

        /// <summary>
        /// Characters of one wire field. It has to hold the base64 form of the
        /// longest canonical shared-settings token (320 bytes, 428 characters), so
        /// it cannot be smaller than that without hiding a legitimate host.
        /// </summary>
        public const int MaxEncodedFieldChars = 512;

        /// <summary>Decoded host name; a Steam persona name is at most 32 code points.</summary>
        public const int MaxHostNameChars = 64;

        /// <summary>Decoded status, visibility, version, revision, build and DLC text, and the raw sender version.</summary>
        public const int MaxShortTextChars = 64;

        /// <summary>Decoded shared-settings token; equals <c>AuthorityConfigIdentity.MaxTokenBytes</c>.</summary>
        public const int MaxAuthorityConfigChars = 320;

        /// <summary>The supported party size. A larger advertised limit is not a session this build can join.</summary>
        public const int MaxPlayersPerSession = 4;

        public const int MaxDiscoveredServers = 32;

        /// <summary>
        /// Lobbies one source address may hold. Two, not one, so a host that
        /// recreates its lobby is listed again before the old row has expired.
        /// </summary>
        public const int MaxServersPerSourceAddress = 2;

        /// <summary>Characters of a source key; an address in text form is far shorter.</summary>
        public const int MaxSourceKeyChars = 64;

        public const int ReplyMinIntervalPerSourceMs = 1000;

        /// <summary>Probe replies granted at once, and per second once the burst is spent.</summary>
        public const int ReplyGlobalBurst = 8;

        public const int ReplyGlobalRefillIntervalMs = 1000 / ReplyGlobalBurst;

        public const int MaxTrackedReplySources = 64;

        public const int LogMinIntervalPerKeyMs = 30000;
        public const int LogGlobalBurst = 4;
        public const int LogGlobalRefillIntervalMs = 15000;

        /// <summary>First pause after receive errors in a row that were not timeouts.</summary>
        public const int FirstReceiveErrorPauseMs = 25;

        /// <summary>
        /// Longest such pause; well under the half second a stop waits for the
        /// listener thread, so a stop still finds it gone.
        /// </summary>
        public const int MaxReceiveErrorPauseMs = 200;

        /// <summary>
        /// How long the listener pauses after <paramref name="consecutiveErrors"/>
        /// receive errors in a row that were not timeouts. One error costs nothing;
        /// from the second on the pause doubles from 25 ms up to 200 ms, so a socket
        /// that fails at once on every call cannot spin a core, while a received
        /// datagram or an ordinary timeout starts the count again.
        /// </summary>
        public static int ReceiveErrorPauseMs(int consecutiveErrors)
        {
            if (consecutiveErrors < 2)
                return 0;
            int doublings = consecutiveErrors - 2;
            if (doublings >= 3)
                return MaxReceiveErrorPauseMs;
            return Math.Min(MaxReceiveErrorPauseMs, FirstReceiveErrorPauseMs << doublings);
        }

        private const int MaxIdDigits = 20;
        private const int MaxCountDigits = 3;

        // Throws on malformed input in both directions: a field that is not
        // well-formed UTF-8 is refused instead of being shown with substitutes.
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Characters of the padded base64 form of <paramref name="byteCount"/> bytes.</summary>
        public static int Base64Length(int byteCount)
        {
            return byteCount <= 0 ? 0 : ((byteCount + 2) / 3) * 4;
        }

        /// <summary>
        /// Decides what one datagram is, decoding it exactly once. The advertisement
        /// is non-null only for <see cref="LanDatagramKind.Advertisement"/>.
        /// </summary>
        public static LanDatagramKind Classify(byte[] bytes, int length, out LanAdvertisement advertisement)
        {
            advertisement = null;
            string[] fields;
            if (!TrySplit(bytes, length, out fields))
                return LanDatagramKind.None;
            if (!string.Equals(fields[0], ProtocolMagic, StringComparison.Ordinal))
                return LanDatagramKind.None;

            if (fields.Length >= MinRequestFields &&
                string.Equals(fields[1], DiscoveryRequest, StringComparison.Ordinal))
            {
                return length <= MaxRequestBytes ? LanDatagramKind.Request : LanDatagramKind.None;
            }

            LanAdvertisement decoded;
            if (!TryBuildAdvertisement(fields, out decoded))
                return LanDatagramKind.None;

            advertisement = decoded;
            return LanDatagramKind.Advertisement;
        }

        /// <summary>True when the datagram is a well-formed discovery probe.</summary>
        public static bool TryParseRequest(byte[] bytes, int length)
        {
            LanAdvertisement ignored;
            return Classify(bytes, length, out ignored) == LanDatagramKind.Request;
        }

        /// <summary>True when the datagram is a well-formed advertisement inside every bound.</summary>
        public static bool TryDecodeAdvertisement(byte[] bytes, int length, out LanAdvertisement advertisement)
        {
            return Classify(bytes, length, out advertisement) == LanDatagramKind.Advertisement;
        }

        /// <summary>
        /// The pipe-separated advertisement text. The format is the one earlier
        /// builds wrote, so the local-network wire is unchanged. This formats
        /// only; use <see cref="TryEncodeDatagram"/> to send.
        /// </summary>
        public static string Encode(LanAdvertisement advertisement)
        {
            if (advertisement == null)
                throw new ArgumentNullException(nameof(advertisement));

            return string.Join("|", new[]
            {
                ProtocolMagic,
                advertisement.SenderVersion ?? "",
                advertisement.LobbyId.ToString(CultureInfo.InvariantCulture),
                advertisement.HostSteamId.ToString(CultureInfo.InvariantCulture),
                EncodeText(advertisement.HostName),
                advertisement.CurrentPlayers.ToString(CultureInfo.InvariantCulture),
                advertisement.MaxPlayers.ToString(CultureInfo.InvariantCulture),
                EncodeText(advertisement.Status),
                EncodeText(advertisement.Visibility),
                EncodeText(advertisement.ModVersion),
                EncodeText(advertisement.DlcRequirements),
                EncodeText(advertisement.ProtocolRevision),
                EncodeText(advertisement.GameBuild),
                EncodeText(advertisement.AuthorityConfig)
            });
        }

        /// <summary>
        /// Builds the datagram for an advertisement, or refuses. A host must never
        /// broadcast what a receiver of the same build would ignore, so the result
        /// is decoded again and has to reproduce the input exactly.
        /// </summary>
        public static bool TryEncodeDatagram(LanAdvertisement advertisement, out byte[] datagram)
        {
            datagram = null;
            if (advertisement == null)
                return false;

            byte[] bytes;
            try
            {
                bytes = StrictUtf8.GetBytes(Encode(advertisement));
            }
            catch (ArgumentException)
            {
                return false;
            }

            LanAdvertisement decoded;
            if (Classify(bytes, bytes.Length, out decoded) != LanDatagramKind.Advertisement ||
                !AreEqual(advertisement, decoded))
            {
                return false;
            }

            datagram = bytes;
            return true;
        }

        /// <summary>Builds a discovery probe, or refuses one a receiver would ignore.</summary>
        public static bool TryEncodeRequestDatagram(string senderVersion, string protocolRevision, out byte[] datagram)
        {
            datagram = null;
            byte[] bytes;
            try
            {
                bytes = StrictUtf8.GetBytes(string.Join("|", new[]
                {
                    ProtocolMagic,
                    DiscoveryRequest,
                    senderVersion ?? "",
                    protocolRevision ?? ""
                }));
            }
            catch (ArgumentException)
            {
                return false;
            }

            LanAdvertisement ignored;
            if (Classify(bytes, bytes.Length, out ignored) != LanDatagramKind.Request)
                return false;

            datagram = bytes;
            return true;
        }

        /// <summary>Field-by-field equality; a missing string equals an empty one, as on the wire.</summary>
        public static bool AreEqual(LanAdvertisement left, LanAdvertisement right)
        {
            if (left == null || right == null)
                return left == null && right == null;

            return left.LobbyId == right.LobbyId &&
                left.HostSteamId == right.HostSteamId &&
                left.CurrentPlayers == right.CurrentPlayers &&
                left.MaxPlayers == right.MaxPlayers &&
                SameText(left.SenderVersion, right.SenderVersion) &&
                SameText(left.HostName, right.HostName) &&
                SameText(left.Status, right.Status) &&
                SameText(left.Visibility, right.Visibility) &&
                SameText(left.ModVersion, right.ModVersion) &&
                SameText(left.DlcRequirements, right.DlcRequirements) &&
                SameText(left.ProtocolRevision, right.ProtocolRevision) &&
                SameText(left.GameBuild, right.GameBuild) &&
                SameText(left.AuthorityConfig, right.AuthorityConfig);
        }

        private static bool SameText(string left, string right)
        {
            return string.Equals(left ?? "", right ?? "", StringComparison.Ordinal);
        }

        // Every legitimate datagram is printable ASCII: the magic, decimal
        // numbers, base64 and a plain version string. Checking that first means
        // no text decoder ever sees attacker bytes, and counting separators
        // before splitting means a datagram of 1,400 pipes allocates nothing.
        private static bool TrySplit(byte[] bytes, int length, out string[] fields)
        {
            fields = null;
            if (bytes == null || length < 1 || length > bytes.Length || length > MaxDatagramBytes)
                return false;

            int fieldCount = 1;
            int fieldChars = 0;
            for (int index = 0; index < length; index++)
            {
                byte value = bytes[index];
                if (value < 0x20 || value > 0x7E)
                    return false;
                if (value == (byte)'|')
                {
                    fieldCount++;
                    if (fieldCount > MaxFields)
                        return false;
                    fieldChars = 0;
                    continue;
                }

                fieldChars++;
                if (fieldChars > MaxEncodedFieldChars)
                    return false;
            }

            var result = new string[fieldCount];
            var buffer = new char[MaxEncodedFieldChars];
            int field = 0;
            int used = 0;
            for (int index = 0; index < length; index++)
            {
                byte value = bytes[index];
                if (value == (byte)'|')
                {
                    result[field++] = new string(buffer, 0, used);
                    used = 0;
                    continue;
                }

                buffer[used++] = (char)value;
            }

            result[field] = new string(buffer, 0, used);
            fields = result;
            return true;
        }

        private static bool TryBuildAdvertisement(string[] fields, out LanAdvertisement advertisement)
        {
            advertisement = null;
            if (fields.Length < MinAdvertisementFields)
                return false;
            if (fields[1].Length > MaxShortTextChars)
                return false;

            ulong lobbyId;
            ulong hostSteamId;
            int currentPlayers;
            int maxPlayers;
            if (!TryParseId(fields[2], out lobbyId) || lobbyId == 0UL ||
                !TryParseId(fields[3], out hostSteamId) ||
                !TryParseCount(fields[5], out currentPlayers) ||
                !TryParseCount(fields[6], out maxPlayers))
            {
                return false;
            }

            if (maxPlayers < 1 || maxPlayers > MaxPlayersPerSession ||
                currentPlayers < 0 || currentPlayers > maxPlayers)
            {
                return false;
            }

            string hostName;
            string status;
            string visibility;
            string modVersion;
            string dlcRequirements;
            string protocolRevision;
            string gameBuild;
            string authorityConfig;
            if (!TryDecodeText(fields[4], MaxHostNameChars, out hostName) ||
                !TryDecodeText(fields[7], MaxShortTextChars, out status) ||
                !TryDecodeText(fields[8], MaxShortTextChars, out visibility) ||
                !TryDecodeText(fields[9], MaxShortTextChars, out modVersion) ||
                !TryDecodeOptional(fields, 10, MaxShortTextChars, out dlcRequirements) ||
                !TryDecodeOptional(fields, 11, MaxShortTextChars, out protocolRevision) ||
                !TryDecodeOptional(fields, 12, MaxShortTextChars, out gameBuild) ||
                !TryDecodeOptional(fields, 13, MaxAuthorityConfigChars, out authorityConfig))
            {
                return false;
            }

            advertisement = new LanAdvertisement
            {
                SenderVersion = fields[1],
                LobbyId = lobbyId,
                HostSteamId = hostSteamId,
                HostName = hostName,
                CurrentPlayers = currentPlayers,
                MaxPlayers = maxPlayers,
                Status = status,
                Visibility = visibility,
                ModVersion = modVersion,
                DlcRequirements = dlcRequirements,
                ProtocolRevision = protocolRevision,
                GameBuild = gameBuild,
                AuthorityConfig = authorityConfig
            };
            return true;
        }

        // One identity has exactly one spelling: plain decimal digits with no
        // sign, padding or leading zero, as ToString writes it.
        private static bool TryParseId(string text, out ulong value)
        {
            value = 0UL;
            if (!IsCanonicalDecimal(text, MaxIdDigits))
                return false;
            return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseCount(string text, out int value)
        {
            value = 0;
            if (!IsCanonicalDecimal(text, MaxCountDigits))
                return false;
            return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static bool IsCanonicalDecimal(string text, int maxDigits)
        {
            if (string.IsNullOrEmpty(text) || text.Length > maxDigits)
                return false;
            if (text.Length > 1 && text[0] == '0')
                return false;
            for (int index = 0; index < text.Length; index++)
            {
                if (text[index] < '0' || text[index] > '9')
                    return false;
            }

            return true;
        }

        private static bool TryDecodeOptional(string[] fields, int index, int maxChars, out string text)
        {
            if (index >= fields.Length)
            {
                text = "";
                return true;
            }

            return TryDecodeText(fields[index], maxChars, out text);
        }

        // An empty field is empty text. Anything else must be canonical padded
        // base64 of well-formed UTF-8 with no control characters: a failure is a
        // refusal of the whole datagram, never an empty string, because blanking a
        // field would turn a malformed advertisement into a plausible one.
        private static bool TryDecodeText(string encoded, int maxChars, out string text)
        {
            text = "";
            if (encoded.Length == 0)
                return true;
            if (encoded.Length % 4 != 0)
                return false;

            for (int index = 0; index < encoded.Length; index++)
            {
                char c = encoded[index];
                bool alphabet = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '+' || c == '/';
                if (alphabet)
                    continue;
                if (c != '=' || index < encoded.Length - 2)
                    return false;
            }

            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                return false;
            }

            if (raw.Length == 0 ||
                !string.Equals(Convert.ToBase64String(raw), encoded, StringComparison.Ordinal))
            {
                return false;
            }

            string decoded;
            try
            {
                decoded = StrictUtf8.GetString(raw);
            }
            catch (ArgumentException)
            {
                return false;
            }

            if (decoded.Length == 0 || decoded.Length > maxChars)
                return false;
            for (int index = 0; index < decoded.Length; index++)
            {
                char c = decoded[index];
                // Decoded text reaches the log and the browser row; a line break
                // in a host name must not be able to forge a second log line.
                if (char.IsControl(c) || c == '\u2028' || c == '\u2029')
                    return false;
            }

            text = decoded;
            return true;
        }

        private static string EncodeText(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "";

            return Convert.ToBase64String(StrictUtf8.GetBytes(value));
        }

        /// <summary>
        /// Milliseconds from <paramref name="thenMs"/> to <paramref name="nowMs"/>,
        /// saturating instead of wrapping so an absurd clock reading can only make
        /// something look old, never young.
        /// </summary>
        internal static long Elapsed(long nowMs, long thenMs)
        {
            if (nowMs <= thenMs)
                return 0L;
            long elapsed = nowMs - thenMs;
            return elapsed < 0L ? long.MaxValue : elapsed;
        }
    }

    /// <summary>
    /// The discovered-server list. Its size is fixed at construction and no
    /// datagram can enlarge it: when it is full, or one source already holds its
    /// share, a new advertisement is refused rather than an existing row evicted,
    /// so a flood of forged lobby identities cannot push out a host the player
    /// can already see. Rows leave only by going stale. Callers pass a monotonic
    /// time; the table holds no clock and is not thread-safe.
    /// </summary>
    public sealed class LanDiscoveryTable
    {
        private sealed class Entry
        {
            public LanAdvertisement Advertisement;
            public string Source;
            public long LastSeenMs;
        }

        private readonly int maxServers;
        private readonly int maxPerSource;
        private readonly long staleMs;
        private readonly List<Entry> entries;

        public LanDiscoveryTable(int maxServers, int maxPerSource, long staleMs)
        {
            if (maxServers < 1 || maxPerSource < 1 || maxPerSource > maxServers || staleMs < 1L)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxServers),
                    "Discovery table bounds must be positive and the per-source share must fit.");
            }

            this.maxServers = maxServers;
            this.maxPerSource = maxPerSource;
            this.staleMs = staleMs;
            entries = new List<Entry>(maxServers);
        }

        public int Count => entries.Count;

        /// <summary>
        /// Offers one decoded advertisement heard from <paramref name="source"/>.
        /// A lobby already listed from another address keeps its row until that
        /// row goes stale: the first address heard stays the endpoint shown.
        /// </summary>
        public LanTableResult Upsert(ulong lobbyId, string source, LanAdvertisement advertisement, long nowMs)
        {
            if (lobbyId == 0UL || advertisement == null || advertisement.LobbyId != lobbyId ||
                string.IsNullOrEmpty(source) || source.Length > LanDiscoveryPolicy.MaxSourceKeyChars)
            {
                return LanTableResult.RejectedInvalid;
            }

            Prune(nowMs);

            int fromSource = 0;
            for (int index = 0; index < entries.Count; index++)
            {
                Entry entry = entries[index];
                bool sameSource = string.Equals(entry.Source, source, StringComparison.Ordinal);
                if (entry.Advertisement.LobbyId == lobbyId)
                {
                    if (!sameSource)
                        return LanTableResult.RejectedSourceConflict;

                    entry.Advertisement = advertisement.Clone();
                    entry.LastSeenMs = nowMs;
                    return LanTableResult.Updated;
                }

                if (sameSource)
                    fromSource++;
            }

            if (fromSource >= maxPerSource)
                return LanTableResult.RejectedPerSource;
            if (entries.Count >= maxServers)
                return LanTableResult.RejectedFull;

            entries.Add(new Entry
            {
                Advertisement = advertisement.Clone(),
                Source = source,
                LastSeenMs = nowMs
            });
            return LanTableResult.Added;
        }

        /// <summary>
        /// Removes rows not heard for longer than the stale interval and returns
        /// how many left. A row stamped later than <paramref name="nowMs"/> (the
        /// clock went backwards) is re-stamped to now, so it still expires.
        /// </summary>
        public int Prune(long nowMs)
        {
            int removed = 0;
            for (int index = entries.Count - 1; index >= 0; index--)
            {
                Entry entry = entries[index];
                if (entry.LastSeenMs > nowMs)
                {
                    entry.LastSeenMs = nowMs;
                    continue;
                }

                if (LanDiscoveryPolicy.Elapsed(nowMs, entry.LastSeenMs) > staleMs)
                {
                    entries.RemoveAt(index);
                    removed++;
                }
            }

            return removed;
        }

        /// <summary>Copies of the current rows in the order they were first heard.</summary>
        public List<LanDiscoveredServer> Snapshot()
        {
            var snapshot = new List<LanDiscoveredServer>(entries.Count);
            for (int index = 0; index < entries.Count; index++)
            {
                Entry entry = entries[index];
                snapshot.Add(new LanDiscoveredServer
                {
                    Advertisement = entry.Advertisement.Clone(),
                    Source = entry.Source,
                    LastSeenMs = entry.LastSeenMs
                });
            }

            return snapshot;
        }

        public void Clear()
        {
            entries.Clear();
        }
    }

    /// <summary>
    /// Decides whether an unauthenticated datagram may cause an answer. A probe
    /// is a few bytes and its answer is a full advertisement sent to whatever
    /// source address the probe claimed, so unanswered restraint is what keeps a
    /// host from being used to flood a third machine: one answer per source per
    /// interval, and a global bucket that holds the total however many sources
    /// are claimed. The source table is capped and evicts its oldest grant; with
    /// the production constants the global bucket admits fewer grants per
    /// interval than the table holds, so a rotation of forged sources cannot
    /// evict a grant that is still inside its interval. The same gate bounds the
    /// discovery log lines. Callers pass a monotonic time; the limiter holds no
    /// clock and is not thread-safe.
    /// </summary>
    public sealed class LanReplyLimiter
    {
        private readonly long minIntervalPerSourceMs;
        private readonly int globalBurst;
        private readonly long globalRefillIntervalMs;
        private readonly int maxTrackedSources;
        private readonly Dictionary<string, long> lastGrantMs =
            new Dictionary<string, long>(StringComparer.Ordinal);

        private bool anchored;
        private long lastNowMs;
        private long refillAnchorMs;
        private int tokens;

        public LanReplyLimiter(
            long minIntervalPerSourceMs,
            int globalBurst,
            long globalRefillIntervalMs,
            int maxTrackedSources)
        {
            if (minIntervalPerSourceMs < 1L || globalBurst < 1 || globalRefillIntervalMs < 1L ||
                maxTrackedSources < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(globalBurst),
                    "Reply limiter bounds must be positive.");
            }

            this.minIntervalPerSourceMs = minIntervalPerSourceMs;
            this.globalBurst = globalBurst;
            this.globalRefillIntervalMs = globalRefillIntervalMs;
            this.maxTrackedSources = maxTrackedSources;
        }

        public int TrackedSources => lastGrantMs.Count;

        /// <summary>
        /// True when <paramref name="sourceKey"/> may be answered now. A refusal
        /// costs nothing and records nothing, so refused traffic cannot move the
        /// table or the bucket.
        /// </summary>
        public bool ShouldReply(string sourceKey, long nowMs)
        {
            if (string.IsNullOrEmpty(sourceKey) || sourceKey.Length > LanDiscoveryPolicy.MaxSourceKeyChars)
                return false;

            Advance(nowMs);

            long last;
            bool known = lastGrantMs.TryGetValue(sourceKey, out last);
            if (known && LanDiscoveryPolicy.Elapsed(nowMs, last) < minIntervalPerSourceMs)
                return false;
            if (tokens <= 0)
                return false;

            if (!known && lastGrantMs.Count >= maxTrackedSources)
                EvictOldest();
            tokens--;
            lastGrantMs[sourceKey] = nowMs;
            return true;
        }

        public void Clear()
        {
            lastGrantMs.Clear();
            anchored = false;
            lastNowMs = 0L;
            refillAnchorMs = 0L;
            tokens = 0;
        }

        private void Advance(long nowMs)
        {
            if (!anchored)
            {
                anchored = true;
                lastNowMs = nowMs;
                refillAnchorMs = nowMs;
                tokens = globalBurst;
                return;
            }

            if (nowMs < lastNowMs)
            {
                // The clock went backwards. Earn nothing for it, and pull every
                // later stamp back to now so no source waits longer than one
                // interval and nothing is owed for time that did not pass.
                refillAnchorMs = nowMs;
                var later = new List<string>();
                foreach (KeyValuePair<string, long> pair in lastGrantMs)
                {
                    if (pair.Value > nowMs)
                        later.Add(pair.Key);
                }

                for (int index = 0; index < later.Count; index++)
                    lastGrantMs[later[index]] = nowMs;
            }

            lastNowMs = nowMs;
            long earned = LanDiscoveryPolicy.Elapsed(nowMs, refillAnchorMs) / globalRefillIntervalMs;
            if (earned <= 0L)
                return;

            if (earned >= globalBurst - tokens)
            {
                tokens = globalBurst;
                refillAnchorMs = nowMs;
                return;
            }

            tokens += (int)earned;
            refillAnchorMs += earned * globalRefillIntervalMs;
        }

        private void EvictOldest()
        {
            bool found = false;
            string oldestKey = null;
            long oldestAt = 0L;
            foreach (KeyValuePair<string, long> pair in lastGrantMs)
            {
                // Ties break on the key so the choice never depends on the
                // dictionary's enumeration order.
                if (!found || pair.Value < oldestAt ||
                    (pair.Value == oldestAt && string.CompareOrdinal(pair.Key, oldestKey) < 0))
                {
                    found = true;
                    oldestKey = pair.Key;
                    oldestAt = pair.Value;
                }
            }

            if (found)
                lastGrantMs.Remove(oldestKey);
        }
    }
}
