using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Orders one remote avatar's raw sprite/transform deltas by the sequence its
    /// packets already carry.
    ///
    /// A visual packet is a delta: it holds only the keys that changed since the
    /// sender's previous packet, and the periodic full snapshot is too large for
    /// the unreliable lane, so it travels on the reliable one and can arrive
    /// after deltas that were captured later. Applying packets in arrival order
    /// lets that delayed snapshot repaint every sprite and transform with older
    /// values until each key happens to change again.
    ///
    /// The order is kept per key, not per packet. An older packet can still hold
    /// the newest value of a key that no later packet touched, so refusing the
    /// whole packet would lose state that nothing is going to resend for up to
    /// one full-snapshot interval. Each key therefore remembers the sequence
    /// that last wrote it and admits only a strictly newer one.
    ///
    /// The order is the tuple (packet sequence, pose sequence), compared
    /// lexicographically. The pose sequence is the sender's pose counter
    /// (<see cref="PlayerParityPoseStampCodec"/>). It only decides between two
    /// packets that carry the same packet sequence, so a pose counter that moved
    /// back is dropped for every key it shares with a newer tuple. A tuple that
    /// is equal is not newer, as before.
    ///
    /// The character scale is one value sent on every packet, so it has a single
    /// order of its own. The newest admitted scale is retained because a
    /// caller that applies a delayed packet's surviving entries has to reassert
    /// it afterwards: one of those entries may be the character transform.
    ///
    /// This is local ordering bookkeeping only. It performs no player lookup, no
    /// native write and no logging, takes the epoch and incarnation from its
    /// caller, and its lifetime is the caller's avatar/session state. A packet
    /// it cannot order is refused whole and leaves every field unchanged.
    /// </summary>
    internal sealed class PlayerVisualDeltaCursor
    {
        /// <summary>
        /// Sprite and transform deltas are keyed separately, so one avatar can
        /// legitimately use twice the per-packet entry bound. The table never
        /// grows past this from peer input: a packet that would exceed it is
        /// refused instead of evicting an ordered key.
        /// </summary>
        internal const int MaxKeys = 2 * PlayerVisualPacketCodec.MaxEntries;

        /// <summary>A sender whose transport incarnation is not established yet.</summary>
        internal const ulong UnknownIncarnation = 0UL;

        /// <summary>The order of the packet that last wrote a key or the scale.</summary>
        private struct Order
        {
            internal uint Sequence;
            internal uint Pose;
        }

        private readonly Dictionary<ulong, Order> sequences = new Dictionary<ulong, Order>();
        private ulong boundEpoch;
        private ulong boundIncarnation;
        private Order scale;

        /// <summary>Number of ordered keys, for bounds checks and tests.</summary>
        internal int Count => sequences.Count;

        /// <summary>True once a scale has been admitted in the current binding.</summary>
        internal bool HasScale { get; private set; }

        /// <summary>The newest admitted scale; meaningful only while <see cref="HasScale"/>.</summary>
        internal float ScaleX { get; private set; } = 1f;

        /// <summary>
        /// True when <see cref="TryFilter"/> would admit this packet. Nothing is
        /// recorded, so a caller can refuse a malformed or unbounded packet
        /// before it changes any other state for the same packet.
        /// </summary>
        internal bool CanFilter(
            ulong epoch, ulong incarnation, uint sequence, uint poseSequence, float scaleX, IList<string> entries)
        {
            return TryStage(epoch, incarnation, sequence, poseSequence, scaleX, entries, null, out _);
        }

        /// <summary>
        /// Admit one packet. <paramref name="accepted"/> receives, in packet
        /// order, the entries whose key had no newer writer; it is empty when
        /// the packet is refused or nothing in it is new. <paramref name="applyScale"/>
        /// is true only when this packet is newer than the admitted scale;
        /// otherwise the caller must keep <see cref="ScaleX"/>.
        ///
        /// Entries that share a key inside one packet are equally new and are
        /// all kept in order, as they were before sequencing existed.
        /// </summary>
        internal bool TryFilter(
            ulong epoch, ulong incarnation, uint sequence, uint poseSequence, float scaleX,
            IList<string> entries, List<string> accepted, out bool applyScale)
        {
            applyScale = false;
            if (accepted == null || ReferenceEquals(accepted, entries))
                return false;
            accepted.Clear();

            int count = entries == null ? 0 : entries.Count;
            ulong[] keys = count > 0 && count <= PlayerVisualPacketCodec.MaxEntries
                ? new ulong[count]
                : null;
            if (!TryStage(epoch, incarnation, sequence, poseSequence, scaleX, entries, keys, out bool reset))
                return false;

            // Everything was validated above; nothing below can refuse.
            if (reset)
            {
                sequences.Clear();
                HasScale = false;
                scale = default(Order);
                ScaleX = 1f;
            }
            // A new epoch is a new session: the previous session's incarnation
            // says nothing about it. Inside one epoch an unknown incarnation
            // keeps the one already learned.
            if (boundEpoch != epoch || incarnation != UnknownIncarnation)
                boundIncarnation = incarnation;
            boundEpoch = epoch;

            // Decide every entry against the table as it was before this
            // packet, then record, so equal keys in one packet stay equal.
            var order = new Order { Sequence = sequence, Pose = poseSequence };
            for (int i = 0; i < count; i++)
            {
                if (!sequences.TryGetValue(keys[i], out Order stored) || IsNewer(order, stored))
                    accepted.Add(entries[i]);
            }
            for (int i = 0; i < count; i++)
            {
                if (!sequences.TryGetValue(keys[i], out Order stored) || IsNewer(order, stored))
                    sequences[keys[i]] = order;
            }

            applyScale = !HasScale || IsNewer(order, scale);
            if (applyScale)
            {
                HasScale = true;
                scale = order;
                ScaleX = scaleX;
            }
            return true;
        }

        /// <summary>
        /// Validates a whole packet without changing anything and, when
        /// <paramref name="keys"/> is supplied, fills it with each entry's key.
        /// </summary>
        private bool TryStage(
            ulong epoch, ulong incarnation, uint sequence, uint poseSequence, float scaleX,
            IList<string> entries, ulong[] keys, out bool reset)
        {
            reset = false;
            if (epoch == 0UL || sequence == 0U || poseSequence == 0U ||
                float.IsNaN(scaleX) || float.IsInfinity(scaleX))
                return false;
            int count = entries == null ? 0 : entries.Count;
            if (count > PlayerVisualPacketCodec.MaxEntries)
                return false;

            reset = IsNewBinding(epoch, incarnation);
            int known = reset ? 0 : sequences.Count;
            HashSet<ulong> fresh = null;
            for (int i = 0; i < count; i++)
            {
                string entry = entries[i];
                if (string.IsNullOrEmpty(entry) ||
                    !DeferredPlayerVisualBuffer.TryGetKey(entry, out ulong key))
                    return false;
                if (keys != null)
                    keys[i] = key;
                if (!reset && sequences.ContainsKey(key))
                    continue;
                if (fresh == null)
                    fresh = new HashSet<ulong>();
                fresh.Add(key);
            }

            return fresh == null || fresh.Count <= MaxKeys - known;
        }

        /// <summary>
        /// The sender restarts its sequence at one for a new epoch and for a new
        /// transport incarnation, so either starts a fresh table. An unknown
        /// incarnation is not evidence of a new one (the same rule as
        /// <c>OriginSequenceCursors</c>): resetting on it would let any
        /// delayed packet through whenever the transport cannot tell yet.
        /// </summary>
        private bool IsNewBinding(ulong epoch, ulong incarnation)
        {
            if (boundEpoch != 0UL && boundEpoch != epoch)
                return true;
            return incarnation != UnknownIncarnation &&
                boundIncarnation != UnknownIncarnation &&
                boundIncarnation != incarnation;
        }

        // Serial comparison, matching PlayerCarryVisualCursor: a sequence that
        // wrapped is still newer, and an ambiguous half-range one is not.
        private static bool IsNewer(uint sequence, uint stored)
        {
            return unchecked((int)(sequence - stored)) > 0;
        }

        // The packet sequence decides first. The pose sequence decides only
        // between two packets with the same packet sequence, so an equal tuple
        // is not newer and keeps today's refusal.
        private static bool IsNewer(Order candidate, Order stored)
        {
            if (candidate.Sequence != stored.Sequence)
                return IsNewer(candidate.Sequence, stored.Sequence);
            return IsNewer(candidate.Pose, stored.Pose);
        }
    }
}
