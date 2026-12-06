using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Per-origin sequence cursors, keyed by the origin's session incarnation as
    /// well as by its Steam ID.
    ///
    /// Sequence deduplication has to survive a peer leaving and rejoining. A peer
    /// restarts its own send counter at zero whenever its sync is enabled again, so
    /// a Steam-ID-only high-water mark left behind by the previous incarnation
    /// silently suppresses every fresh message of the new one. Explicit release
    /// retires that cursor; a change between known transport nonces also starts a
    /// fresh cursor. This is local replay bookkeeping, not proof of a frame's wire
    /// epoch: native packets do not carry a nonce and cannot be authenticated here
    /// as belonging to the current rather than a previous incarnation.
    ///
    /// The incarnation is the transport's answer, never a guess:
    ///
    /// <list type="bullet">
    /// <item><c>sessionBoundary: true</c> only means transport state is absent.
    /// Absence is not evidence that this particular frame belongs to a new peer:
    /// keep deduplication until explicit peer release calls <c>Forget</c>.</item>
    /// <item>A bound nonce that differs from the recorded one is the same boundary,
    /// stated with a nonce (a peer restarts with a new nonce when it rejoins).</item>
    /// <item>An unproven incarnation — the origin is in this session but its nonce
    /// has not been learned yet — is deliberately not a boundary. Lobby member data
    /// lags behind a fresh session and native-only peers may never publish a nonce,
    /// so treating "not yet known" as "new session" would drop legitimate traffic
    /// and forfeit deduplication in the middle of a session.</item>
    /// </list>
    /// </summary>
    public sealed class OriginSequenceCursors
    {
        /// <summary>An origin whose session incarnation is not established yet.</summary>
        public const ulong UnknownIncarnation = 0UL;

        private struct Cursor
        {
            public ulong Incarnation;
            public uint Sequence;
        }

        private readonly Dictionary<ulong, Cursor> cursors = new Dictionary<ulong, Cursor>();

        /// <summary>Number of tracked origins, for diagnostics and tests.</summary>
        public int Count => cursors.Count;

        /// <summary>
        /// Accept one sequence for an origin's current incarnation and advance its
        /// cursor. Explicit Forget or a changed known incarnation starts a fresh cursor,
        /// so the new session's first message is accepted even though the previous
        /// session reached a much higher number.
        /// </summary>
        /// <param name="sessionBoundary">True when the transport reports that the
        /// origin has no state in this session at all. Retained for the transport
        /// observation contract; absence alone never resets the cursor.</param>
        public bool TryAccept(
            ulong originSteamId,
            ulong incarnation,
            bool sessionBoundary,
            uint sequence)
        {
            if (originSteamId == 0UL)
                return false;

            bool known = cursors.TryGetValue(originSteamId, out Cursor previous);
            if (known && !IsNewIncarnation(previous.Incarnation, incarnation) &&
                sequence <= previous.Sequence)
            {
                return false;
            }

            cursors[originSteamId] = new Cursor
            {
                Incarnation = incarnation != UnknownIncarnation
                    ? incarnation
                    : (known ? previous.Incarnation : UnknownIncarnation),
                Sequence = sequence
            };
            return true;
        }

        /// <summary>
        /// True when the sequence is admissible without recording it, for callers
        /// that validate a complete candidate before consuming its cursor.
        /// </summary>
        public bool CanAccept(
            ulong originSteamId,
            ulong incarnation,
            bool sessionBoundary,
            uint sequence)
        {
            if (originSteamId == 0UL)
                return false;

            return !cursors.TryGetValue(originSteamId, out Cursor previous) ||
                IsNewIncarnation(previous.Incarnation, incarnation) ||
                sequence > previous.Sequence;
        }

        /// <summary>Record an already-validated sequence.</summary>
        public void Record(
            ulong originSteamId,
            ulong incarnation,
            bool sessionBoundary,
            uint sequence)
        {
            if (originSteamId == 0UL)
                return;

            bool known = cursors.TryGetValue(originSteamId, out Cursor previous);
            cursors[originSteamId] = new Cursor
            {
                Incarnation = incarnation != UnknownIncarnation
                    ? incarnation
                    : (known ? previous.Incarnation : UnknownIncarnation),
                Sequence = sequence
            };
        }

        /// <summary>The cursor an origin reached, if any.</summary>
        public bool TryGetLastSequence(ulong originSteamId, out uint sequence)
        {
            if (cursors.TryGetValue(originSteamId, out Cursor cursor))
            {
                sequence = cursor.Sequence;
                return true;
            }

            sequence = 0U;
            return false;
        }

        public void Clear() => cursors.Clear();

        /// <summary>Retire a departed peer before a native-only rejoin can restart at zero.</summary>
        public void Forget(ulong originSteamId) => cursors.Remove(originSteamId);

        /// <summary>
        /// True when the transport reports a different known session than the
        /// cursor's. An unproven incarnation is not a new session: it only means
        /// the transport cannot tell yet, so the cursor keeps its identity and the
        /// caller keeps its previous behaviour.
        /// </summary>
        private static bool IsNewIncarnation(ulong stored, ulong incoming)
        {
            return incoming != UnknownIncarnation &&
                stored != UnknownIncarnation &&
                stored != incoming;
        }
    }
}
