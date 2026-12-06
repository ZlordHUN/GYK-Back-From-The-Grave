using System;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Where a returning-character shadow observation was taken.</summary>
    internal enum ReturningShadowTrigger : byte
    {
        /// <summary>The host's start of an existing typed campaign, for the lobby roster.</summary>
        HostStart = 1,

        /// <summary>The host's source decision for one player joining a running game.</summary>
        RunningJoin = 2
    }

    /// <summary>
    /// What the read-only returning-character decision said for one joining
    /// actor. The first three kinds are the carry-forward verdicts that would
    /// permit an install; none of them installs anything here.
    /// </summary>
    internal enum ReturningShadowKind : byte
    {
        /// <summary>The recorded claim is the head's own record for that actor.</summary>
        Current = 1,

        /// <summary>A proven older head whose record for that actor is unchanged.</summary>
        CarryForward = 2,

        /// <summary>The host's record for that actor advanced past the claim.</summary>
        Superseded = 3,

        /// <summary>The head holds no record for that actor (never enrolled).</summary>
        NotEnrolled = 4,

        /// <summary>No lineage claim was available, so there was nothing to compare.</summary>
        NoClaim = 5,

        /// <summary>The claim names another campaign, a later head, or unproven ancestry.</summary>
        Refused = 6,

        /// <summary>The decision could not be taken (busy store, changed session, failure).</summary>
        Unavailable = 7
    }

    /// <summary>
    /// One immutable shadow decision. Every field is a number, a code-owned
    /// token, or a sanitized and truncated native slot name, so a line can
    /// never carry caller-controlled free text.
    /// </summary>
    internal sealed class ReturningShadowEntry
    {
        internal const string LinePrefix = "[ReturningShadow] ";
        internal const int MaximumSlotCharacters = 48;
        internal const int MaximumTokenCharacters = 64;

        internal ReturningShadowEntry(ReturningShadowTrigger trigger, ulong actorSteamId,
            bool actorIsHost, Guid campaignId, ulong headRevision, byte[] headDigest,
            ReturningShadowKind kind, string reason, string claim, ulong lobbyId,
            ulong sessionEpoch, string nativeSlot)
        {
            Trigger = trigger;
            ActorSteamId = actorSteamId;
            ActorIsHost = actorIsHost;
            Kind = kind;
            Reason = Token(reason);
            Body = BuildBody(trigger, actorSteamId, actorIsHost, campaignId, headRevision,
                headDigest, kind, Reason, Token(claim), lobbyId, sessionEpoch, nativeSlot);
        }

        internal ReturningShadowTrigger Trigger { get; }
        internal ulong ActorSteamId { get; }
        internal bool ActorIsHost { get; }
        internal ReturningShadowKind Kind { get; }
        internal string Reason { get; }

        /// <summary>The line text without the log prefix or a sequence number.</summary>
        internal string Body { get; }

        /// <summary>The one log line for this actor.</summary>
        internal string Line => LinePrefix + Body;

        internal static string TriggerToken(ReturningShadowTrigger trigger)
        {
            switch (trigger)
            {
                case ReturningShadowTrigger.HostStart: return "host_start";
                case ReturningShadowTrigger.RunningJoin: return "running_join";
                default: return "unknown";
            }
        }

        /// <summary>Keeps lower-case letters, digits and a few separators; bounded.</summary>
        internal static string Token(string value)
        {
            if (string.IsNullOrEmpty(value)) return "none";
            var text = new StringBuilder(Math.Min(value.Length, MaximumTokenCharacters));
            for (int i = 0; i < value.Length && text.Length < MaximumTokenCharacters; i++)
            {
                char c = value[i];
                bool keep = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                    c == '_' || c == ':' || c == '/' || c == '@' || c == '.' || c == '-';
                text.Append(keep ? c : '_');
            }
            return text.ToString();
        }

        internal static string SlotToken(string nativeSlot)
        {
            if (string.IsNullOrEmpty(nativeSlot)) return "none";
            var text = new StringBuilder(Math.Min(nativeSlot.Length, MaximumSlotCharacters));
            for (int i = 0; i < nativeSlot.Length && text.Length < MaximumSlotCharacters; i++)
            {
                char c = nativeSlot[i];
                bool keep = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-';
                text.Append(keep ? c : '_');
            }
            return text.ToString();
        }

        internal static string KindToken(ReturningShadowKind kind)
        {
            switch (kind)
            {
                case ReturningShadowKind.Current: return "Current";
                case ReturningShadowKind.CarryForward: return "CarryForward";
                case ReturningShadowKind.Superseded: return "Superseded";
                case ReturningShadowKind.NotEnrolled: return "NotEnrolled";
                case ReturningShadowKind.NoClaim: return "NoClaim";
                case ReturningShadowKind.Refused: return "Refused";
                case ReturningShadowKind.Unavailable: return "Unavailable";
                default: return "Unknown";
            }
        }

        private static string BuildBody(ReturningShadowTrigger trigger, ulong actorSteamId,
            bool actorIsHost, Guid campaignId, ulong headRevision, byte[] headDigest,
            ReturningShadowKind kind, string reason, string claim, ulong lobbyId,
            ulong sessionEpoch, string nativeSlot)
        {
            string campaign = campaignId.ToString("N").Substring(0, 8);
            return "trigger=" + TriggerToken(trigger) +
                " actor=" + actorSteamId +
                " role=" + (actorIsHost ? "host" : "member") +
                " campaign=" + campaign +
                " head=r" + headRevision + ":" + DigestPrefix(headDigest) +
                " claim=" + claim +
                " decision=" + KindToken(kind) +
                " reason=" + reason +
                " slot=" + SlotToken(nativeSlot) +
                " session=lobby:" + lobbyId + "/epoch:" + sessionEpoch +
                " shadow=read_only";
        }

        private static string DigestPrefix(byte[] digest)
        {
            if (digest == null || digest.Length < 4) return "none";
            const string hex = "0123456789abcdef";
            var text = new char[8];
            for (int i = 0; i < 4; i++)
            {
                text[2 * i] = hex[digest[i] >> 4];
                text[2 * i + 1] = hex[digest[i] & 15];
            }
            return new string(text);
        }
    }

    /// <summary>
    /// Bounded in-memory evidence of returning-character shadow decisions: the
    /// newest <see cref="Capacity"/> entries plus per-kind totals since the
    /// process started. It holds plain immutable data, takes no callback and no
    /// lock while anything else runs, and is only ever read by the host-only
    /// <c>/retention</c> view. Dependency-free on purpose, so the debug command
    /// links it without any storage code.
    /// </summary>
    internal sealed class ReturningShadowLog
    {
        internal const int Capacity = 16;
        internal const int DefaultSummaryLines = 8;
        private const int KindSlots = 8;

        internal static readonly ReturningShadowLog Shared = new ReturningShadowLog();

        private readonly object gate = new object();
        private readonly ReturningShadowEntry[] entries = new ReturningShadowEntry[Capacity];
        private readonly long[] sequences = new long[Capacity];
        private readonly long[] kindTotals = new long[KindSlots];
        private int next;
        private int count;
        private long total;

        /// <summary>Every entry recorded since the process started (or the last clear).</summary>
        internal long Total
        {
            get { lock (gate) return total; }
        }

        internal long TotalOf(ReturningShadowKind kind)
        {
            int slot = (int)kind;
            if (slot < 0 || slot >= KindSlots) return 0;
            lock (gate) return kindTotals[slot];
        }

        /// <summary>Stores one entry and returns its sequence number (1-based).</summary>
        internal long Record(ReturningShadowEntry entry)
        {
            if (entry == null) return 0;
            lock (gate)
            {
                total++;
                int slot = (int)entry.Kind;
                if (slot >= 0 && slot < KindSlots) kindTotals[slot]++;
                entries[next] = entry;
                sequences[next] = total;
                next = (next + 1) % Capacity;
                if (count < Capacity) count++;
                return total;
            }
        }

        /// <summary>A detached copy of up to <paramref name="maximum"/> entries, newest first.</summary>
        internal ReturningShadowEntry[] Snapshot(int maximum)
        {
            lock (gate)
            {
                return CopyNewestFirstLocked(maximum, out _);
            }
        }

        /// <summary>
        /// The operator view: one totals header and up to
        /// <paramref name="maximumEntryLines"/> newest entries, all read under
        /// one lock so the totals and the lines agree. Empty while nothing has
        /// been recorded, so a session with no join stays silent.
        /// </summary>
        internal string[] Describe(int maximumEntryLines)
        {
            long[] numbers;
            ReturningShadowEntry[] shown;
            long all;
            var perKind = new long[KindSlots];
            lock (gate)
            {
                all = total;
                Array.Copy(kindTotals, perKind, KindSlots);
                shown = CopyNewestFirstLocked(maximumEntryLines, out numbers);
            }
            if (all == 0) return new string[0];

            var lines = new string[1 + shown.Length];
            lines[0] = "returning-shadow decisions=" + all +
                " current=" + perKind[(int)ReturningShadowKind.Current] +
                " carry_forward=" + perKind[(int)ReturningShadowKind.CarryForward] +
                " superseded=" + perKind[(int)ReturningShadowKind.Superseded] +
                " not_enrolled=" + perKind[(int)ReturningShadowKind.NotEnrolled] +
                " no_claim=" + perKind[(int)ReturningShadowKind.NoClaim] +
                " refused=" + perKind[(int)ReturningShadowKind.Refused] +
                " unavailable=" + perKind[(int)ReturningShadowKind.Unavailable] +
                " shown=" + shown.Length + " (read-only; nothing installed or written)";
            for (int i = 0; i < shown.Length; i++)
                lines[1 + i] = "#" + numbers[i] + " " + shown[i].Body;
            return lines;
        }

        private ReturningShadowEntry[] CopyNewestFirstLocked(int maximum, out long[] numbers)
        {
            int take = Math.Max(0, Math.Min(maximum, count));
            var copy = new ReturningShadowEntry[take];
            numbers = new long[take];
            for (int i = 0; i < take; i++)
            {
                int index = (next - 1 - i + 2 * Capacity) % Capacity;
                copy[i] = entries[index];
                numbers[i] = sequences[index];
            }
            return copy;
        }

        /// <summary>Forgets every entry and total. Used by tests and a future session reset.</summary>
        internal void Clear()
        {
            lock (gate)
            {
                Array.Clear(entries, 0, entries.Length);
                Array.Clear(sequences, 0, sequences.Length);
                Array.Clear(kindTotals, 0, kindTotals.Length);
                next = 0;
                count = 0;
                total = 0;
            }
        }
    }
}
