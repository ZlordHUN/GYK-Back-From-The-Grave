using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Which fault profile one outbound packet is judged against.
    ///
    /// Loss on a position datagram, loss on a handshake frame and a bandwidth
    /// limit on a save transfer are three different experiments. One shared rate
    /// cannot express "starve the bulk payload but keep control clean", which is
    /// exactly the situation a session has to survive, so every packet is filed
    /// under one of three independently configured channels first.
    ///
    /// This is a test-injection grouping only. It is not the send scheduler's
    /// traffic class, it is not on the wire and it grants no authority.
    /// </summary>
    internal enum NetworkFaultChannel : byte
    {
        /// <summary>
        /// Not a channel. This is what a packet that cannot be classified gets,
        /// and a plan never perturbs it: a default-initialized value can never
        /// make the injector touch traffic.
        /// </summary>
        None = 0,

        /// <summary>Native datagrams: movement, presentation, time and probes.</summary>
        Unreliable = 1,

        /// <summary>
        /// Everything reliable that is not bulk payload: handshake, route
        /// negotiation, acknowledgements, keepalive and ordinary gameplay frames.
        /// </summary>
        ReliableControl = 2,

        /// <summary>The save transfer and the targeted baseline snapshots.</summary>
        BulkTransfer = 3
    }

    /// <summary>
    /// What the caller has to do with one packet. Zero is <see cref="Pass"/> on
    /// purpose: for an injector the refused, harmless outcome is "leave the
    /// packet alone", so a default-initialized decision injects nothing.
    /// </summary>
    internal enum NetworkFaultAction : byte
    {
        /// <summary>Send it now.</summary>
        Pass = 0,

        /// <summary>
        /// Lose it silently. The caller reports the send as accepted, because a
        /// lost datagram is indistinguishable from a delivered one at the sender.
        /// </summary>
        Drop = 1,

        /// <summary>
        /// Report the send as refused. This is how a saturated send queue looks
        /// to its caller: the raw send returns false and nothing leaves.
        /// </summary>
        RefuseSend = 2,

        /// <summary>Keep it until <see cref="NetworkFaultDecision.ReleaseAt"/>.</summary>
        Hold = 3
    }

    /// <summary>
    /// Fault rates and limits for one channel.
    ///
    /// The text form is the configuration surface, so it is deliberately closed:
    /// seven known keys, decimal digits and a point only, no culture, no
    /// exponent, no whitespace. A profile that cannot be read is refused whole
    /// instead of being half applied, because a tester who mistyped a profile
    /// must not conclude anything from a run that silently injected something
    /// else.
    /// </summary>
    internal struct NetworkFaultProfile
    {
        /// <summary>
        /// No rate reaches one. A link that loses or refuses everything is a
        /// partition, which is a separate scripted fault; a rate has to leave a
        /// retransmitting sender some chance to get through.
        /// </summary>
        public const float MaxRate = 0.95f;

        /// <summary>Longest configurable delay.</summary>
        public const float MaxDelaySeconds = 5f;

        /// <summary>
        /// Rates have a resolution of one in ten thousand and delays of one
        /// millisecond. Both are whole numbers internally, so the canonical text
        /// is exact and the same on every runtime, with no float formatting.
        /// </summary>
        public const int RateScale = 10000;

        public const int MaxRateUnits = 9500;
        public const int MaxDelayMilliseconds = 5000;

        /// <summary>Longer text is refused before it is scanned.</summary>
        public const int MaxTextLength = 128;

        private const int KeyLoss = 0;
        private const int KeyDuplicate = 1;
        private const int KeyReorder = 2;
        private const int KeyCorrupt = 3;
        private const int KeySendFailure = 4;
        private const int KeyDelay = 5;
        private const int KeyBandwidth = 6;

        private static readonly string[] KeyNames =
        {
            "loss", "dup", "reorder", "corrupt", "fail", "delay", "bw"
        };

        /// <summary>Chance that a packet is lost silently.</summary>
        public float Loss;

        /// <summary>
        /// Chance that a surviving packet is emitted twice. Under a bandwidth
        /// limit the second copy is charged like any other bytes and is left out
        /// when the budget has no room for it.
        /// </summary>
        public float Duplicate;

        /// <summary>Chance that a surviving packet is held back so later ones overtake it.</summary>
        public float Reorder;

        /// <summary>Chance that one bit of a surviving packet is flipped.</summary>
        public float Corrupt;

        /// <summary>Chance that the send is reported as refused.</summary>
        public float SendFailure;

        public float DelayMinSeconds;
        public float DelayMaxSeconds;

        /// <summary>
        /// Bytes per second with one second of burst; zero is unlimited.
        ///
        /// A small limit is a partition for large packets, not a slow link: a
        /// datagram above one second of budget is always lost, and reliable
        /// bytes above six seconds of budget (the burst plus the longest wait)
        /// are always refused, however long the link was idle. Keep the limit
        /// above the largest datagram and above one sixth of the largest
        /// reliable packet unless that partition is the experiment.
        /// </summary>
        public int BandwidthBytesPerSecond;

        /// <summary>True when the normalized profile injects nothing.</summary>
        public bool IsDefault
        {
            get
            {
                return RateUnits(Loss) == 0 && RateUnits(Duplicate) == 0 &&
                    RateUnits(Reorder) == 0 && RateUnits(Corrupt) == 0 &&
                    RateUnits(SendFailure) == 0 &&
                    DelayMilliseconds(DelayMinSeconds) == 0 &&
                    DelayMilliseconds(DelayMaxSeconds) == 0 &&
                    BandwidthBytesPerSecond <= 0;
            }
        }

        /// <summary>
        /// The profile a plan actually runs. Every out-of-range value moves to
        /// the nearest harmless bound: a rate that is not a number is no fault
        /// at all, never the maximum.
        /// </summary>
        public NetworkFaultProfile Normalize()
        {
            int minimum = DelayMilliseconds(DelayMinSeconds);
            int maximum = DelayMilliseconds(DelayMaxSeconds);
            if (maximum < minimum)
                maximum = minimum;

            var normalized = default(NetworkFaultProfile);
            normalized.Loss = RateUnits(Loss) / (float)RateScale;
            normalized.Duplicate = RateUnits(Duplicate) / (float)RateScale;
            normalized.Reorder = RateUnits(Reorder) / (float)RateScale;
            normalized.Corrupt = RateUnits(Corrupt) / (float)RateScale;
            normalized.SendFailure = RateUnits(SendFailure) / (float)RateScale;
            normalized.DelayMinSeconds = minimum / 1000f;
            normalized.DelayMaxSeconds = maximum / 1000f;
            normalized.BandwidthBytesPerSecond =
                BandwidthBytesPerSecond < 0 ? 0 : BandwidthBytesPerSecond;
            return normalized;
        }

        /// <summary>
        /// The one text form of the normalized profile: every key, in a fixed
        /// order. Two profiles behave the same exactly when this text is equal.
        /// </summary>
        public string ToCanonicalString()
        {
            int minimum = DelayMilliseconds(DelayMinSeconds);
            int maximum = DelayMilliseconds(DelayMaxSeconds);
            if (maximum < minimum)
                maximum = minimum;

            return KeyNames[KeyLoss] + "=" + FormatRate(RateUnits(Loss)) +
                "," + KeyNames[KeyDuplicate] + "=" + FormatRate(RateUnits(Duplicate)) +
                "," + KeyNames[KeyReorder] + "=" + FormatRate(RateUnits(Reorder)) +
                "," + KeyNames[KeyCorrupt] + "=" + FormatRate(RateUnits(Corrupt)) +
                "," + KeyNames[KeySendFailure] + "=" + FormatRate(RateUnits(SendFailure)) +
                "," + KeyNames[KeyDelay] + "=" + FormatWhole(minimum) + "-" + FormatWhole(maximum) +
                "," + KeyNames[KeyBandwidth] + "=" +
                FormatWhole(BandwidthBytesPerSecond < 0 ? 0 : BandwidthBytesPerSecond);
        }

        /// <summary>
        /// Reads <c>loss=0.35,dup=0.05,reorder=0.1,corrupt=0,fail=0.1,delay=20-250,bw=65536</c>.
        /// Keys may be omitted and may come in any order; the empty text is the
        /// default profile. Delays are whole milliseconds, either one value or a
        /// range. Anything else is refused and leaves the default profile in
        /// <paramref name="profile"/>: an unknown or repeated key, a missing
        /// value, whitespace, a sign, an exponent, a comma decimal, more than
        /// four decimals, or a value outside the documented range.
        /// </summary>
        public static bool TryParse(string text, out NetworkFaultProfile profile)
        {
            profile = default(NetworkFaultProfile);
            if (text == null || text.Length > MaxTextLength)
                return false;
            if (text.Length == 0)
                return true;

            var parsed = default(NetworkFaultProfile);
            int seen = 0;
            int position = 0;
            while (true)
            {
                int end = text.IndexOf(',', position);
                if (end < 0)
                    end = text.Length;
                int separator = text.IndexOf('=', position, end - position);
                if (separator <= position || separator + 1 >= end)
                    return false;

                int key = KeyIndex(text, position, separator - position);
                if (key < 0 || (seen & (1 << key)) != 0)
                    return false;
                seen |= 1 << key;
                if (!TryReadValue(key, text, separator + 1, end, ref parsed))
                    return false;

                if (end == text.Length)
                    break;
                position = end + 1;
                if (position >= text.Length)
                    return false;
            }

            profile = parsed.Normalize();
            return true;
        }

        /// <summary>A rate in ten-thousandths, clamped; anything that is not a number is zero.</summary>
        internal static int RateUnits(float rate)
        {
            if (float.IsNaN(rate) || float.IsInfinity(rate) || rate <= 0f)
                return 0;
            if (rate >= MaxRate)
                return MaxRateUnits;
            int units = (int)Math.Round(rate * (double)RateScale);
            return units > MaxRateUnits ? MaxRateUnits : units;
        }

        /// <summary>A delay in whole milliseconds, clamped; anything that is not a number is zero.</summary>
        internal static int DelayMilliseconds(float seconds)
        {
            if (float.IsNaN(seconds) || float.IsInfinity(seconds) || seconds <= 0f)
                return 0;
            if (seconds >= MaxDelaySeconds)
                return MaxDelayMilliseconds;
            int milliseconds = (int)Math.Round(seconds * 1000.0);
            return milliseconds > MaxDelayMilliseconds ? MaxDelayMilliseconds : milliseconds;
        }

        private static int KeyIndex(string text, int start, int length)
        {
            for (int i = 0; i < KeyNames.Length; i++)
            {
                string name = KeyNames[i];
                if (name.Length == length &&
                    string.CompareOrdinal(text, start, name, 0, length) == 0)
                    return i;
            }

            return -1;
        }

        private static bool TryReadValue(
            int key, string text, int start, int end, ref NetworkFaultProfile parsed)
        {
            if (key == KeyDelay)
            {
                int dash = text.IndexOf('-', start, end - start);
                long minimum;
                long maximum;
                if (dash < 0)
                {
                    if (!TryReadWhole(text, start, end, 4, out minimum))
                        return false;
                    maximum = minimum;
                }
                else if (!TryReadWhole(text, start, dash, 4, out minimum) ||
                    !TryReadWhole(text, dash + 1, end, 4, out maximum))
                {
                    return false;
                }

                if (minimum > maximum || maximum > MaxDelayMilliseconds)
                    return false;
                parsed.DelayMinSeconds = minimum / 1000f;
                parsed.DelayMaxSeconds = maximum / 1000f;
                return true;
            }

            if (key == KeyBandwidth)
            {
                long bytesPerSecond;
                if (!TryReadWhole(text, start, end, 10, out bytesPerSecond) ||
                    bytesPerSecond > int.MaxValue)
                    return false;
                parsed.BandwidthBytesPerSecond = (int)bytesPerSecond;
                return true;
            }

            int units;
            if (!TryReadRateUnits(text, start, end, out units))
                return false;
            float rate = units / (float)RateScale;
            switch (key)
            {
                case KeyLoss:
                    parsed.Loss = rate;
                    return true;
                case KeyDuplicate:
                    parsed.Duplicate = rate;
                    return true;
                case KeyReorder:
                    parsed.Reorder = rate;
                    return true;
                case KeyCorrupt:
                    parsed.Corrupt = rate;
                    return true;
                case KeySendFailure:
                    parsed.SendFailure = rate;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Digits, then optionally a point and one to four more digits. Nothing else.</summary>
        private static bool TryReadRateUnits(string text, int start, int end, out int units)
        {
            units = 0;
            int index = start;
            long whole = 0;
            int wholeDigits = 0;
            while (index < end && IsDigit(text[index]))
            {
                if (++wholeDigits > 4)
                    return false;
                whole = whole * 10 + (text[index] - '0');
                index++;
            }

            if (wholeDigits == 0)
                return false;

            int fraction = 0;
            int fractionDigits = 0;
            if (index < end)
            {
                if (text[index] != '.')
                    return false;
                index++;
                while (index < end && IsDigit(text[index]))
                {
                    if (++fractionDigits > 4)
                        return false;
                    fraction = fraction * 10 + (text[index] - '0');
                    index++;
                }

                if (fractionDigits == 0 || index != end)
                    return false;
            }

            for (int i = fractionDigits; i < 4; i++)
                fraction *= 10;
            long total = whole * RateScale + fraction;
            if (total > MaxRateUnits)
                return false;
            units = (int)total;
            return true;
        }

        private static bool TryReadWhole(string text, int start, int end, int maxDigits, out long value)
        {
            value = 0;
            if (end <= start || end - start > maxDigits)
                return false;
            for (int i = start; i < end; i++)
            {
                if (!IsDigit(text[i]))
                    return false;
                value = value * 10 + (text[i] - '0');
            }

            return true;
        }

        // char.IsDigit also accepts digits of other scripts; the grammar is ASCII.
        private static bool IsDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static string FormatRate(int units)
        {
            if (units <= 0)
                return "0";
            var digits = new char[4];
            int value = units;
            for (int i = 3; i >= 0; i--)
            {
                digits[i] = (char)('0' + value % 10);
                value /= 10;
            }

            int length = 4;
            while (length > 1 && digits[length - 1] == '0')
                length--;
            return "0." + new string(digits, 0, length);
        }

        internal static string FormatWhole(long value)
        {
            if (value <= 0)
                return "0";
            var digits = new char[20];
            int index = digits.Length;
            while (value > 0)
            {
                digits[--index] = (char)('0' + (int)(value % 10));
                value /= 10;
            }

            return new string(digits, index, digits.Length - index);
        }
    }

    /// <summary>
    /// The verdict for one packet. The default value is an untouched
    /// <see cref="NetworkFaultAction.Pass"/>, including "no corruption": the bit
    /// index is stored offset by one so that zero cannot mean "flip bit zero".
    /// </summary>
    internal readonly struct NetworkFaultDecision
    {
        private readonly int corruptBitPlusOne;

        internal NetworkFaultDecision(
            NetworkFaultAction action, float releaseAt, bool duplicate, bool reordered, int corruptBitIndex)
        {
            Action = action;
            ReleaseAt = releaseAt;
            Duplicate = duplicate;
            Reordered = reordered;
            corruptBitPlusOne = corruptBitIndex < 0 ? 0 : corruptBitIndex + 1;
        }

        public NetworkFaultAction Action { get; }

        /// <summary>When a held packet is due. Meaningful only for <see cref="NetworkFaultAction.Hold"/>.</summary>
        public float ReleaseAt { get; }

        /// <summary>
        /// Emit one extra, uncorrupted copy the same way as the packet itself:
        /// sent now for a pass, held until the same time for a hold.
        /// </summary>
        public bool Duplicate { get; }

        /// <summary>The hold includes the reorder window. Reported for diagnostics only.</summary>
        public bool Reordered { get; }

        /// <summary>The bit to flip in the packet (not in its duplicate), or -1.</summary>
        public int CorruptBitIndex => corruptBitPlusOne - 1;

        /// <summary>True when the packet goes out now, once and unmodified.</summary>
        public bool IsUntouched =>
            Action == NetworkFaultAction.Pass && !Duplicate && corruptBitPlusOne == 0;
    }

    /// <summary>What one channel decided so far. A copy; changing it changes nothing.</summary>
    internal struct NetworkFaultCounters
    {
        /// <summary>Decisions that consumed random draws. Passed + Held + Dropped + Refused.</summary>
        public long Decided;
        public long Passed;
        public long Held;
        public long Dropped;
        public long Refused;
        public long Duplicated;
        public long Corrupted;
        public long Reordered;

        /// <summary>Holds that include a wait for the token bucket.</summary>
        public long BandwidthDeferred;

        /// <summary>Drops and refusals caused by the token bucket rather than by a rate.</summary>
        public long BandwidthRejected;

        /// <summary>
        /// The part of <see cref="BandwidthRejected"/> that no idle time could
        /// have let through: the packet is larger than the limit can ever pass.
        /// Not zero means the limit is a partition for those packets, so a
        /// transfer that fails beside it is not evidence of a recovery bug.
        /// </summary>
        public long BandwidthOversized;

        /// <summary>
        /// Duplicates the rate picked and the token bucket had no room for. The
        /// packet itself was decided on its own and is counted there; its
        /// decision reports no duplicate and <see cref="Duplicated"/> does not
        /// count one.
        /// </summary>
        public long BandwidthDuplicatesSkipped;
    }

    /// <summary>Receives one released packet. The buffer belongs to the receiver from here on.</summary>
    internal delegate void NetworkFaultReleaseSink(ulong peer, int lane, byte[] data);

    /// <summary>
    /// Deterministic core of the developer fault injector: it decides, per
    /// packet and per channel, whether to pass, lose, refuse, delay, duplicate,
    /// reorder or corrupt, and it keeps the delayed packets.
    ///
    /// Why a plan instead of a random drop rate. A recovery bug found under
    /// random loss cannot be found again, and a fix cannot be shown to work. The
    /// plan is a pure function of its seed, its three profiles and the sequence
    /// of calls it receives, so a failing run is replayed by repeating the seed.
    /// Every channel draws from its own stream, and every decision consumes the
    /// same number of draws whatever it decides, so traffic on one channel never
    /// changes the faults of another and changing one rate never changes which
    /// packets another fault picks.
    ///
    /// The plan performs no I/O and reads no clock: the caller passes time in
    /// and acts on the decision. It is inert unless a profile says otherwise. A
    /// plan whose three profiles are default draws nothing, counts nothing and
    /// holds nothing, so constructing one cannot change traffic.
    ///
    /// Not thread-safe. One plan belongs to one sender on one thread.
    /// </summary>
    internal sealed class NetworkFaultPlan
    {
        /// <summary>
        /// Capacity of the delay queue. It never grows: a packet that does not
        /// fit is refused and counted, so a burst cannot turn the injector into
        /// an unbounded buffer.
        /// </summary>
        public const int MaxHeldPackets = 256;

        public const int MaxHeldBytes = 4 * 1024 * 1024;

        /// <summary>
        /// Extra hold given to a reordered packet. Anything decided after it on
        /// the same link and due before it has passed overtakes it.
        /// </summary>
        public const float ReorderHoldSeconds = 0.1f;

        /// <summary>
        /// Longest wait for bandwidth. A packet that would wait longer is
        /// refused instead, like a full send queue, which also bounds the debt
        /// the bucket can accumulate.
        /// </summary>
        public const float MaxBandwidthWaitSeconds = 5f;

        /// <summary>
        /// Random draws consumed by every decision on an active channel:
        /// refusal, loss, duplication, reorder, corruption, the bit and the delay.
        /// </summary>
        public const int DrawsPerDecision = 7;

        /// <summary>Passed as the original opcode when a frame carries no application opcode.</summary>
        public const int NoOpcode = -1;

        /// <summary>
        /// The value <see cref="LogicalOpcode"/> reports for the text save lane.
        /// It lies outside the opcode byte range and outside the traffic
        /// counters' kind values, so neither can be mistaken for it.
        /// </summary>
        public const int LegacySaveOpcode = 0x10000;

        /// <summary>First byte of an RNET envelope. Repeats the transport's private tag.</summary>
        public const byte RnetEnvelopeTag = 0xFE;

        /// <summary>First byte of an RNET acknowledgement. Repeats the transport's private tag.</summary>
        public const byte RnetAckTag = 0xFF;

        /// <summary>
        /// Offset of the inner opcode inside a world-generation envelope. It
        /// repeats WorldGenerationEnvelopeCodec.FixedHeaderBytes so this file
        /// stays linkable without the codec; the fault-plan suite reads the
        /// codec source and fails when the two differ.
        /// </summary>
        internal const int WorldEnvelopeInnerOpcodeOffset =
            1 + 1 + 5 * sizeof(ulong) + sizeof(int);

        private const int ChannelCount = 3;

        private sealed class ChannelState
        {
            public NetworkFaultProfile Profile;
            public bool Inert;
            public int FailUnits;
            public int LossUnits;
            public int DuplicateUnits;
            public int ReorderUnits;
            public int CorruptUnits;
            public int DelayMinMilliseconds;
            public int DelaySpanMilliseconds;
            public int BytesPerSecond;
            public ulong SeedState;
            public ulong Rng;
            public double Tokens;
            public double LastRefillAt;
            public bool HasClock;
            public NetworkFaultCounters Counters;
        }

        private struct HeldPacket
        {
            public ulong Peer;
            public int Lane;
            public byte[] Data;
            public float ReleaseAt;
            public long Order;
        }

        private readonly ChannelState[] channels = new ChannelState[ChannelCount];
        private readonly List<HeldPacket> held = new List<HeldPacket>();
        private readonly bool active;
        private int heldBytes;
        private long nextOrder;
        private long holdDrops;
        private long releasedPackets;
        private long discardedPackets;

        public NetworkFaultPlan(
            ulong seed,
            NetworkFaultProfile unreliable,
            NetworkFaultProfile reliableControl,
            NetworkFaultProfile bulk)
        {
            Seed = seed;
            ulong mix = seed;
            channels[0] = CreateChannel(unreliable, ref mix);
            channels[1] = CreateChannel(reliableControl, ref mix);
            channels[2] = CreateChannel(bulk, ref mix);
            active = !channels[0].Inert || !channels[1].Inert || !channels[2].Inert;
        }

        public ulong Seed { get; }

        /// <summary>
        /// False when all three profiles are default. An inactive plan passes
        /// every packet without a draw and without changing any state.
        /// </summary>
        public bool IsActive => active;

        public int HeldPackets => held.Count;
        public int HeldBytes => heldBytes;

        /// <summary>Packets the caller asked to hold and the queue refused. Each one is lost.</summary>
        public long HoldDrops => holdDrops;

        public long ReleasedPackets => releasedPackets;
        public long DiscardedPackets => discardedPackets;

        /// <summary>When the earliest held packet is due; positive infinity when nothing is held.</summary>
        public float NextReleaseAt => held.Count == 0 ? float.PositiveInfinity : held[0].ReleaseAt;

        /// <summary>The normalized profile a channel runs; the default profile for anything else.</summary>
        public NetworkFaultProfile GetProfile(NetworkFaultChannel channel)
        {
            ChannelState state = StateOf(channel);
            return state == null ? default(NetworkFaultProfile) : state.Profile;
        }

        public NetworkFaultCounters GetCounters(NetworkFaultChannel channel)
        {
            ChannelState state = StateOf(channel);
            return state == null ? default(NetworkFaultCounters) : state.Counters;
        }

        /// <summary>
        /// The channel's generator state. Exposed so a test can prove that a
        /// call drew nothing; it is not a source of randomness for callers.
        /// </summary>
        internal ulong GetStreamState(NetworkFaultChannel channel)
        {
            ChannelState state = StateOf(channel);
            return state == null ? 0UL : state.Rng;
        }

        /// <summary>
        /// Decides one packet of <paramref name="length"/> bytes at
        /// <paramref name="now"/> seconds.
        ///
        /// A refused send is decided first and loss second, so neither consumes
        /// bandwidth. A packet that survives both is charged to the token
        /// bucket, and so is its duplicate, because a second copy is bytes on
        /// the link like any other; the delay, the reorder window and any wait
        /// for bandwidth add up to the hold. Anything the plan cannot judge (an
        /// inactive plan, an inert channel, no channel, no bytes, a time that
        /// is not a number) passes untouched without a draw.
        /// </summary>
        public NetworkFaultDecision Decide(NetworkFaultChannel channel, int length, float now)
        {
            if (!active)
                return default(NetworkFaultDecision);
            ChannelState state = StateOf(channel);
            if (state == null || state.Inert || length <= 0 ||
                float.IsNaN(now) || float.IsInfinity(now))
                return default(NetworkFaultDecision);

            // Always the same seven draws in the same order. A decision that
            // stops early still consumes all of them, which is what keeps the
            // remaining sequence independent of the configured rates.
            ulong failDraw = XorShift64Star(ref state.Rng);
            ulong lossDraw = XorShift64Star(ref state.Rng);
            ulong duplicateDraw = XorShift64Star(ref state.Rng);
            ulong reorderDraw = XorShift64Star(ref state.Rng);
            ulong corruptDraw = XorShift64Star(ref state.Rng);
            ulong bitDraw = XorShift64Star(ref state.Rng);
            ulong delayDraw = XorShift64Star(ref state.Rng);

            state.Counters.Decided++;
            if (Hit(failDraw, state.FailUnits))
            {
                state.Counters.Refused++;
                return new NetworkFaultDecision(NetworkFaultAction.RefuseSend, 0f, false, false, -1);
            }

            if (Hit(lossDraw, state.LossUnits))
            {
                state.Counters.Dropped++;
                return new NetworkFaultDecision(NetworkFaultAction.Drop, 0f, false, false, -1);
            }

            bool duplicate = Hit(duplicateDraw, state.DuplicateUnits);
            double wait = 0.0;
            if (state.BytesPerSecond > 0)
            {
                // A datagram that does not fit is gone; nobody queues it.
                bool queues = channel != NetworkFaultChannel.Unreliable;
                Refill(state, now);
                if (!TryCharge(state, length, queues, ref wait))
                {
                    state.Counters.BandwidthRejected++;
                    if (NeverFits(state, length, queues))
                        state.Counters.BandwidthOversized++;
                    if (queues)
                    {
                        state.Counters.Refused++;
                        return new NetworkFaultDecision(NetworkFaultAction.RefuseSend, 0f, false, false, -1);
                    }

                    state.Counters.Dropped++;
                    return new NetworkFaultDecision(NetworkFaultAction.Drop, 0f, false, false, -1);
                }

                // The duplicate is a second packet of the same size right behind
                // the first. Were it free, a limited link would carry up to
                // twice its rate. When the bucket has no room for it, it is left
                // out and the packet itself goes on as decided.
                if (duplicate && !TryCharge(state, length, queues, ref wait))
                {
                    duplicate = false;
                    state.Counters.BandwidthDuplicatesSkipped++;
                }

                if (wait > 0.0)
                    state.Counters.BandwidthDeferred++;
            }

            int delayMilliseconds = state.DelayMinMilliseconds +
                Scale(delayDraw, state.DelaySpanMilliseconds);
            bool reordered = Hit(reorderDraw, state.ReorderUnits);
            int corruptBit = -1;
            if (Hit(corruptDraw, state.CorruptUnits))
            {
                long bits = (long)length * 8;
                corruptBit = Scale(bitDraw, bits > int.MaxValue ? int.MaxValue : (int)bits);
            }

            if (reordered)
                state.Counters.Reordered++;
            if (duplicate)
                state.Counters.Duplicated++;
            if (corruptBit >= 0)
                state.Counters.Corrupted++;

            double hold = wait + delayMilliseconds / 1000.0 +
                (reordered ? ReorderHoldSeconds : 0.0);
            if (hold <= 0.0)
            {
                state.Counters.Passed++;
                return new NetworkFaultDecision(NetworkFaultAction.Pass, 0f, duplicate, false, corruptBit);
            }

            state.Counters.Held++;
            return new NetworkFaultDecision(
                NetworkFaultAction.Hold, (float)(now + hold), duplicate, reordered, corruptBit);
        }

        /// <summary>
        /// Keeps a copy of one packet until <paramref name="releaseAt"/>. The
        /// copy matters: a reliable sender retransmits from the buffer it passed
        /// in, and a packet in flight must not change when its sender edits
        /// that buffer. When <paramref name="corruptBitIndex"/> is not negative
        /// the bit is flipped in the copy only.
        ///
        /// False when the queue is full, the packet is empty or oversized, or the
        /// time is not a number. The packet is then lost and counted in
        /// <see cref="HoldDrops"/>; nothing is evicted to make room. An inactive
        /// plan holds nothing and counts nothing.
        /// </summary>
        public bool TryHold(ulong peer, int lane, byte[] data, float releaseAt, int corruptBitIndex = -1)
        {
            if (!active)
                return false;
            if (data == null || data.Length == 0 || data.Length > MaxHeldBytes ||
                float.IsNaN(releaseAt) || float.IsInfinity(releaseAt) ||
                held.Count >= MaxHeldPackets || heldBytes > MaxHeldBytes - data.Length)
            {
                holdDrops++;
                return false;
            }

            var copy = new byte[data.Length];
            Buffer.BlockCopy(data, 0, copy, 0, data.Length);
            if (corruptBitIndex >= 0)
                ApplyCorruption(copy, corruptBitIndex);

            // Sorted by release time; equal times keep insertion order because
            // the scan stops at the first entry that is not later.
            int position = held.Count;
            while (position > 0 && held[position - 1].ReleaseAt > releaseAt)
                position--;
            held.Insert(position, new HeldPacket
            {
                Peer = peer,
                Lane = lane,
                Data = copy,
                ReleaseAt = releaseAt,
                Order = nextOrder++
            });
            heldBytes += copy.Length;
            return true;
        }

        /// <summary>
        /// Hands every packet due at <paramref name="now"/> to
        /// <paramref name="sink"/>, earliest release time first and insertion
        /// order within one time. Each packet leaves the queue before the sink
        /// sees it, so the sink may hold, discard or clear. A packet held from
        /// inside the sink waits for the next call, which is what keeps one call
        /// finite. Without a sink nothing is released and nothing is lost.
        /// </summary>
        public int Release(float now, NetworkFaultReleaseSink sink)
        {
            if (sink == null || float.IsNaN(now) || held.Count == 0)
                return 0;

            long limit = nextOrder;
            int released = 0;
            while (true)
            {
                int index = FirstDue(now, limit);
                if (index < 0)
                    break;
                HeldPacket packet = held[index];
                held.RemoveAt(index);
                heldBytes -= packet.Data.Length;
                releasedPackets++;
                released++;
                sink(packet.Peer, packet.Lane, packet.Data);
            }

            return released;
        }

        /// <summary>
        /// Forgets every packet held for one peer and returns how many there
        /// were. A sender that releases a peer uses this so nothing addressed
        /// to the departed peer leaves afterwards.
        /// </summary>
        public int DiscardPeer(ulong peer)
        {
            int removed = 0;
            for (int i = held.Count - 1; i >= 0; i--)
            {
                if (held[i].Peer != peer)
                    continue;
                heldBytes -= held[i].Data.Length;
                held.RemoveAt(i);
                removed++;
            }

            discardedPackets += removed;
            return removed;
        }

        /// <summary>
        /// Returns the plan to the state it was constructed in: nothing held,
        /// full buckets, zero counters and every stream back at its seed, so the
        /// next session replays the same faults.
        /// </summary>
        public void Clear()
        {
            held.Clear();
            heldBytes = 0;
            holdDrops = 0;
            releasedPackets = 0;
            discardedPackets = 0;
            for (int i = 0; i < channels.Length; i++)
                Reset(channels[i]);
        }

        /// <summary>One line naming the seed and the three canonical profiles, for a log or a failure message.</summary>
        public string Describe()
        {
            return "seed=0x" + FormatHex(Seed) +
                " unreliable=[" + channels[0].Profile.ToCanonicalString() + "]" +
                " reliable_control=[" + channels[1].Profile.ToCanonicalString() + "]" +
                " bulk=[" + channels[2].Profile.ToCanonicalString() + "]";
        }

        /// <summary>
        /// Flips one bit and never changes the length. Bit zero is the lowest
        /// bit of the first byte. False, with the buffer untouched, when the
        /// index is outside the buffer. Callers corrupt a copy, never a buffer a
        /// sender may retransmit from.
        /// </summary>
        public static bool ApplyCorruption(byte[] buffer, int bitIndex)
        {
            if (buffer == null || bitIndex < 0 || (bitIndex >> 3) >= buffer.Length)
                return false;
            buffer[bitIndex >> 3] ^= (byte)(1 << (bitIndex & 7));
            return true;
        }

        /// <summary>
        /// The channel of one outbound frame.
        ///
        /// An RNET frame is recognized by its tag before the send type is
        /// considered: the reliable channel travels as datagrams, so the send
        /// type alone would file every reliable byte under
        /// <see cref="NetworkFaultChannel.Unreliable"/>. An envelope hides the
        /// application opcode (a continuation fragment starts with arbitrary
        /// payload bytes), so the sender supplies the opcode of the logical
        /// frame as <paramref name="originalOpcode"/>; envelope kinds without
        /// one pass <see cref="NoOpcode"/> and are control.
        ///
        /// Bulk is the save transfer, its text predecessor and the baseline
        /// snapshots. That is wider than the send scheduler's bulk class, which
        /// keeps baselines with gameplay for ordering reasons; a fault channel
        /// orders nothing, it only selects which profile applies.
        /// </summary>
        public static NetworkFaultChannel Classify(
            bool reliableSend, byte[] data, int length, int originalOpcode)
        {
            if (data == null || length < 1 || length > data.Length)
                return NetworkFaultChannel.None;

            byte tag = data[0];
            if (tag == RnetAckTag)
                return NetworkFaultChannel.ReliableControl;
            if (tag == RnetEnvelopeTag)
            {
                return IsBulkOpcode(originalOpcode)
                    ? NetworkFaultChannel.BulkTransfer
                    : NetworkFaultChannel.ReliableControl;
            }

            if (!reliableSend)
                return NetworkFaultChannel.Unreliable;
            return IsBulkOpcode(LogicalOpcode(data, length))
                ? NetworkFaultChannel.BulkTransfer
                : NetworkFaultChannel.ReliableControl;
        }

        /// <summary>
        /// The opcode a reliable sender remembers for the fragments of one
        /// complete application frame: the inner opcode of a world-generation
        /// envelope, <see cref="LegacySaveOpcode"/> for the text save lane, the
        /// first byte otherwise, and <see cref="NoOpcode"/> for no frame at all.
        /// </summary>
        public static int LogicalOpcode(byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length)
                return NoOpcode;
            if (IsLegacySaveFrame(data, length))
                return LegacySaveOpcode;

            int opcode = data[0];
            if (opcode != (int)Op.WorldGenerationEnvelope || length <= WorldEnvelopeInnerOpcodeOffset)
                return opcode;
            return data[WorldEnvelopeInnerOpcodeOffset];
        }

        /// <summary>True for the opcodes filed under <see cref="NetworkFaultChannel.BulkTransfer"/>.</summary>
        public static bool IsBulkOpcode(int opcode)
        {
            if (opcode == LegacySaveOpcode)
                return true;
            if (opcode < 0 || opcode > 255)
                return false;
            switch ((Op)opcode)
            {
                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                case Op.StateBaseline:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// A seed for one directed link, so every link of a session gets its own
        /// fault sequence from one scenario seed and the two directions of a
        /// pair differ.
        /// </summary>
        public static ulong DeriveSeed(ulong seed, ulong fromNode, ulong toNode)
        {
            ulong state = seed;
            state = SplitMix64(ref state) ^ fromNode;
            state = SplitMix64(ref state) ^ toNode;
            return SplitMix64(ref state);
        }

        /// <summary>SplitMix64. Spreads one seed into unrelated stream seeds.</summary>
        internal static ulong SplitMix64(ref ulong state)
        {
            unchecked
            {
                state += 0x9E3779B97F4A7C15UL;
                ulong z = state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>xorshift64*. The state must not be zero and never becomes zero.</summary>
        internal static ulong XorShift64Star(ref ulong state)
        {
            unchecked
            {
                ulong x = state;
                x ^= x >> 12;
                x ^= x << 25;
                x ^= x >> 27;
                state = x;
                return x * 0x2545F4914F6CDD1DUL;
            }
        }

        /// <summary>
        /// Maps a draw onto 0..range-1 from its upper half, with whole-number
        /// arithmetic only, so a decision never depends on floating-point
        /// rounding.
        /// </summary>
        internal static int Scale(ulong draw, int range)
        {
            if (range <= 1)
                return 0;
            return (int)(((draw >> 32) * (ulong)range) >> 32);
        }

        private static bool Hit(ulong draw, int units)
        {
            return Scale(draw, NetworkFaultProfile.RateScale) < units;
        }

        // The same prefix test as OpcodeDirectionPolicy.IsLegacySaveFrame,
        // repeated so this file links without the direction table; the
        // fault-plan suite compares the two over a frame table.
        private static bool IsLegacySaveFrame(byte[] data, int length)
        {
            string prefix = data[0] == (byte)'S' ? "SAVE_" : "REQUEST_SAVE";
            if (length < prefix.Length)
                return false;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (data[i] != (byte)prefix[i])
                    return false;
            }

            return true;
        }

        private static ChannelState CreateChannel(NetworkFaultProfile profile, ref ulong mix)
        {
            NetworkFaultProfile normalized = profile.Normalize();
            ulong streamSeed = SplitMix64(ref mix);
            var state = new ChannelState
            {
                Profile = normalized,
                Inert = normalized.IsDefault,
                FailUnits = NetworkFaultProfile.RateUnits(normalized.SendFailure),
                LossUnits = NetworkFaultProfile.RateUnits(normalized.Loss),
                DuplicateUnits = NetworkFaultProfile.RateUnits(normalized.Duplicate),
                ReorderUnits = NetworkFaultProfile.RateUnits(normalized.Reorder),
                CorruptUnits = NetworkFaultProfile.RateUnits(normalized.Corrupt),
                DelayMinMilliseconds = NetworkFaultProfile.DelayMilliseconds(normalized.DelayMinSeconds),
                BytesPerSecond = normalized.BandwidthBytesPerSecond,
                // xorshift cannot leave zero, so zero is never used as a seed.
                SeedState = streamSeed == 0UL ? 0x9E3779B97F4A7C15UL : streamSeed
            };
            state.DelaySpanMilliseconds =
                NetworkFaultProfile.DelayMilliseconds(normalized.DelayMaxSeconds) -
                state.DelayMinMilliseconds + 1;
            Reset(state);
            return state;
        }

        private static void Reset(ChannelState state)
        {
            state.Rng = state.SeedState;
            state.Tokens = state.BytesPerSecond;
            state.LastRefillAt = 0.0;
            state.HasClock = false;
            state.Counters = default(NetworkFaultCounters);
        }

        // One second of burst: the bucket starts full and never holds more than
        // one second of budget. Time that runs backwards refills nothing.
        private static void Refill(ChannelState state, float now)
        {
            if (!state.HasClock)
            {
                state.HasClock = true;
                state.LastRefillAt = now;
                return;
            }

            if (now <= state.LastRefillAt)
                return;
            double tokens = state.Tokens + (now - state.LastRefillAt) * state.BytesPerSecond;
            state.Tokens = tokens > state.BytesPerSecond ? state.BytesPerSecond : tokens;
            state.LastRefillAt = now;
        }

        /// <summary>
        /// Charges one packet to the bucket. False, with the bucket untouched,
        /// when it does not fit: a datagram that finds the bucket short, or
        /// queued bytes that would wait longer than the bound. Queued bytes that
        /// do fit inside the bound put the bucket into debt, so whatever is
        /// charged next waits behind them and the bytes released by any time
        /// never exceed the burst plus the rate.
        /// </summary>
        private static bool TryCharge(ChannelState state, int length, bool queues, ref double wait)
        {
            if (state.Tokens < length)
            {
                if (!queues)
                    return false;
                double needed = (length - state.Tokens) / state.BytesPerSecond;
                if (needed > MaxBandwidthWaitSeconds)
                    return false;

                // Debt only grows inside one decision, so the later wait is the
                // longer one: a packet and its duplicate leave together once
                // the bucket has paid for both.
                wait = needed;
            }

            state.Tokens -= length;
            return true;
        }

        /// <summary>
        /// True when no idle time lets this packet through. The bucket never
        /// holds more than one second of budget, so a larger datagram is always
        /// lost, and queued bytes that would outwait the bound even from a full
        /// bucket are always refused.
        /// </summary>
        private static bool NeverFits(ChannelState state, int length, bool queues)
        {
            double shortfall = length - (double)state.BytesPerSecond;
            return queues
                ? shortfall / state.BytesPerSecond > MaxBandwidthWaitSeconds
                : shortfall > 0.0;
        }

        private ChannelState StateOf(NetworkFaultChannel channel)
        {
            switch (channel)
            {
                case NetworkFaultChannel.Unreliable:
                    return channels[0];
                case NetworkFaultChannel.ReliableControl:
                    return channels[1];
                case NetworkFaultChannel.BulkTransfer:
                    return channels[2];
                default:
                    return null;
            }
        }

        private int FirstDue(float now, long limit)
        {
            for (int i = 0; i < held.Count; i++)
            {
                if (held[i].ReleaseAt > now)
                    return -1;
                if (held[i].Order < limit)
                    return i;
            }

            return -1;
        }

        private static string FormatHex(ulong value)
        {
            var digits = new char[16];
            for (int i = 15; i >= 0; i--)
            {
                int nibble = (int)(value & 0xFUL);
                digits[i] = (char)(nibble < 10 ? '0' + nibble : 'A' + nibble - 10);
                value >>= 4;
            }

            return new string(digits);
        }
    }
}
