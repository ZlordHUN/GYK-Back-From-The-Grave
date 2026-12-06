using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The per-sender frame budget of the craft settlement lane: for each authenticated sender and subtype,
    /// at most <see cref="CraftSettlementKindRow.MaximumFramesPerWindow"/> frames in one fixed window of
    /// <see cref="CraftSettlementKindRow.WindowMilliseconds"/>. The funnel's own row for the craft opcode is
    /// unmetered (its snapshots and lease events share the opcode, and the subtype is in the body), so the
    /// receive path charges this before it decodes a settlement frame, after it has checked the session and
    /// the sender, and drops what it refuses.
    /// <para>
    /// The table never grows from peer input: a window exists only for a sender the caller has already
    /// authenticated and a subtype that has a budget, at most <see cref="Capacity"/> of them. A new window
    /// that does not fit is refused unless an expired window can make room, which loses nothing. Time is the
    /// caller's: a clock that goes backwards opens a fresh window instead of stalling one. The instance is
    /// owned by one session; the owner must <see cref="Forget"/> a released sender and <see cref="Clear"/> the
    /// budget at a session boundary.
    /// </para>
    /// </summary>
    internal sealed class CraftSettlementFrameBudget
    {
        /// <summary>Four members and the host, every metered subtype, with room to spare.</summary>
        internal const int Capacity = 32;

        private readonly struct Key : IEquatable<Key>
        {
            internal Key(ulong senderSteamId, byte subtype)
            {
                SenderSteamId = senderSteamId;
                Subtype = subtype;
            }

            internal ulong SenderSteamId { get; }
            internal byte Subtype { get; }

            public bool Equals(Key other) => SenderSteamId == other.SenderSteamId && Subtype == other.Subtype;
            public override bool Equals(object obj) => obj is Key other && Equals(other);

            public override int GetHashCode()
            {
                unchecked { return SenderSteamId.GetHashCode() * 397 ^ Subtype; }
            }
        }

        private sealed class Window
        {
            internal long StartMilliseconds;
            internal int Count;
        }

        private readonly object sync = new object();
        private readonly Dictionary<Key, Window> windows = new Dictionary<Key, Window>();

        /// <summary>The number of windows held.</summary>
        internal int Count
        {
            get { lock (sync) return windows.Count; }
        }

        /// <summary>
        /// Charges one frame. False means the frame is over its sender's budget for this subtype, the subtype
        /// has no budget, the sender is not a real identity, or the table has no room for a new window; the
        /// caller drops the frame in every case.
        /// </summary>
        internal bool TryCharge(ulong senderSteamId, byte subtype, long nowMilliseconds)
        {
            if (senderSteamId == 0UL ||
                !CraftSettlementLanePolicy.TryGetRow(subtype, out CraftSettlementKindRow row) ||
                !row.IsMetered) return false;
            var key = new Key(senderSteamId, subtype);
            lock (sync)
            {
                if (!windows.TryGetValue(key, out Window window))
                {
                    if (windows.Count >= Capacity && !MakeRoom(nowMilliseconds)) return false;
                    window = new Window { StartMilliseconds = nowMilliseconds, Count = 0 };
                    windows.Add(key, window);
                }
                else if (nowMilliseconds < window.StartMilliseconds ||
                    nowMilliseconds - window.StartMilliseconds >= row.WindowMilliseconds)
                {
                    window.StartMilliseconds = nowMilliseconds;
                    window.Count = 0;
                }
                if (window.Count >= row.MaximumFramesPerWindow) return false;
                window.Count++;
                return true;
            }
        }

        /// <summary>Drops every window of a sender that was released.</summary>
        internal void Forget(ulong senderSteamId)
        {
            lock (sync)
            {
                var gone = new List<Key>();
                foreach (KeyValuePair<Key, Window> pair in windows)
                    if (pair.Key.SenderSteamId == senderSteamId) gone.Add(pair.Key);
                for (int i = 0; i < gone.Count; i++) windows.Remove(gone[i]);
            }
        }

        internal void Clear()
        {
            lock (sync) windows.Clear();
        }

        /// <summary>
        /// Drops one window that has run out, which is lossless: its sender would get the same empty window
        /// back. The first such window in a fixed order, so the choice does not depend on table layout.
        /// </summary>
        private bool MakeRoom(long nowMilliseconds)
        {
            bool found = false;
            Key victim = default(Key);
            foreach (KeyValuePair<Key, Window> pair in windows)
            {
                CraftSettlementLanePolicy.TryGetRow(pair.Key.Subtype, out CraftSettlementKindRow row);
                if (row == null || nowMilliseconds >= pair.Value.StartMilliseconds &&
                    nowMilliseconds - pair.Value.StartMilliseconds < row.WindowMilliseconds)
                    continue;
                if (!found || Precedes(pair.Key, victim))
                {
                    victim = pair.Key;
                    found = true;
                }
            }
            return found && windows.Remove(victim);
        }

        private static bool Precedes(Key left, Key right)
            => left.SenderSteamId != right.SenderSteamId
                ? left.SenderSteamId < right.SenderSteamId
                : left.Subtype < right.Subtype;
    }
}
