using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>What the host does with one save-request frame, once the frame budget let it through.</summary>
    internal enum MultiplayerSaveRequestVerdict : byte
    {
        /// <summary>A new request: it is now the sender's one pending request, and the host asks the coordinator.</summary>
        New = 1,

        /// <summary>The sender repeated a request id the ledger knows: the host replays what it recorded (nothing, if it recorded nothing yet).</summary>
        Replay,

        /// <summary>Another request of this sender is still pending: the host answers Busy.</summary>
        SenderPending,

        /// <summary>A new request too soon after the sender's last one: the host answers Rejected as rate limited, with a retry-after.</summary>
        TooSoon,

        /// <summary>The ledger tracks as many senders as it may and none is idle: the host drops the frame.</summary>
        NoRoom,

        /// <summary>No real sender or no request id: nothing to judge.</summary>
        Invalid
    }

    /// <summary>
    /// The host's memory of the save requests of its members, which makes the request lane
    /// bounded and idempotent:
    /// <list type="bullet">
    /// <item><b>One pending request per sender.</b> A sender whose earlier request has not ended
    /// is answered Busy for any other request id.</item>
    /// <item><b>A repeated id replays its result.</b> A sender that repeats a request id (a retry
    /// that crossed the answer) gets what the ledger recorded for it, never a second save. The
    /// last <see cref="RetainedPerSender"/> requests of a sender are kept for
    /// <see cref="RetentionMilliseconds"/>.</item>
    /// <item><b>A per-sender rate row.</b> A new request within <see cref="CooldownMilliseconds"/>
    /// of the sender's previous new request is refused with the time left, so one member cannot
    /// hold the coordinator's own global interval for itself. The frame budget of the kind bounds
    /// the frames; this bounds the saves.</item>
    /// </list>
    /// A request that ends (accepted, failed, busy or rejected) is no longer pending. A pending
    /// request that is never answered expires after <see cref="PendingTimeoutMilliseconds"/>, so a
    /// lost answer cannot lock a sender out. The ledger never decides whether a save may happen:
    /// that is the coordinator's. It holds no body, no payload and no record of any character.
    /// <para>
    /// Time is the caller's, in milliseconds of a monotonic clock; a clock that goes backwards
    /// counts as no time passed. The table holds at most <see cref="MaximumSenders"/> senders and
    /// never grows from peer input: the caller admits only authenticated members. The owner must
    /// <see cref="Forget"/> a released sender and <see cref="Clear"/> the ledger at a session boundary.
    /// </para>
    /// </summary>
    internal sealed class MultiplayerSaveRequestLedger
    {
        /// <summary>Four members and the host would be five; the table allows for rejoins on top.</summary>
        internal const int MaximumSenders = 8;

        internal const int RetainedPerSender = 4;

        /// <summary>The least time between two new requests of one sender.</summary>
        internal const long CooldownMilliseconds = 10L * 1000L;

        /// <summary>The longest a request may stay pending without an answer.</summary>
        internal const long PendingTimeoutMilliseconds = 2L * 60L * 1000L;

        /// <summary>How long an ended request is remembered for replay.</summary>
        internal const long RetentionMilliseconds = 10L * 60L * 1000L;

        /// <summary>The hint given to a sender whose earlier request is still pending.</summary>
        internal const uint PendingRetryAfterMilliseconds = 5000U;

        private sealed class Entry
        {
            internal Guid RequestId;
            internal MultiplayerSaveResult Latest;
            internal long CreatedMilliseconds;

            internal bool IsPending => Latest == null || !Latest.IsTerminal;
        }

        private sealed class SenderState
        {
            internal readonly List<Entry> Entries = new List<Entry>(RetainedPerSender);
            internal long LastNewMilliseconds;
        }

        private readonly object sync = new object();
        private readonly Dictionary<ulong, SenderState> senders = new Dictionary<ulong, SenderState>();

        /// <summary>The number of senders held.</summary>
        internal int SenderCount
        {
            get { lock (sync) return senders.Count; }
        }

        /// <summary>
        /// Judges one request of an authenticated, admitted sender. Replay is checked first, then
        /// the sender's one pending request, then its rate row; only a request that passes all
        /// three is <see cref="MultiplayerSaveRequestVerdict.New"/> and becomes pending. For a
        /// replay, <paramref name="replay"/> is the latest result recorded for the id (null when
        /// none was recorded yet). <paramref name="retryAfterMilliseconds"/> is set for the two
        /// refusals that tell the sender when to ask again.
        /// </summary>
        internal MultiplayerSaveRequestVerdict Admit(ulong senderSteamId, Guid requestId,
            long nowMilliseconds, out MultiplayerSaveResult replay, out uint retryAfterMilliseconds)
        {
            replay = null;
            retryAfterMilliseconds = 0U;
            if (senderSteamId == 0UL || requestId == Guid.Empty)
                return MultiplayerSaveRequestVerdict.Invalid;
            lock (sync)
            {
                senders.TryGetValue(senderSteamId, out SenderState state);
                if (state != null)
                {
                    Purge(state, nowMilliseconds);
                    Entry known = Find(state, requestId);
                    if (known != null)
                    {
                        replay = known.Latest;
                        return MultiplayerSaveRequestVerdict.Replay;
                    }
                    if (HasPending(state))
                    {
                        retryAfterMilliseconds = PendingRetryAfterMilliseconds;
                        return MultiplayerSaveRequestVerdict.SenderPending;
                    }
                    long elapsed = Elapsed(nowMilliseconds, state.LastNewMilliseconds);
                    if (elapsed < CooldownMilliseconds)
                    {
                        retryAfterMilliseconds = (uint)(CooldownMilliseconds - elapsed);
                        return MultiplayerSaveRequestVerdict.TooSoon;
                    }
                }
                else
                {
                    if (senders.Count >= MaximumSenders && !MakeRoom(nowMilliseconds))
                        return MultiplayerSaveRequestVerdict.NoRoom;
                    state = new SenderState();
                    senders.Add(senderSteamId, state);
                }

                if (state.Entries.Count >= RetainedPerSender) DropOldestEnded(state);
                state.Entries.Add(new Entry { RequestId = requestId, CreatedMilliseconds = nowMilliseconds });
                state.LastNewMilliseconds = nowMilliseconds;
                return MultiplayerSaveRequestVerdict.New;
            }
        }

        /// <summary>
        /// Records the host's answer to a request the ledger holds. A request goes from nothing to
        /// Started to one ending result, or straight to an ending result; the first ending result
        /// stays and nothing follows it. False means the request is not held, the result is empty,
        /// or the request has already ended.
        /// </summary>
        internal bool Record(ulong senderSteamId, Guid requestId, MultiplayerSaveResult result,
            long nowMilliseconds)
        {
            if (senderSteamId == 0UL || requestId == Guid.Empty || result == null) return false;
            lock (sync)
            {
                if (!senders.TryGetValue(senderSteamId, out SenderState state)) return false;
                Purge(state, nowMilliseconds);
                Entry entry = Find(state, requestId);
                if (entry == null || entry.Latest != null && entry.Latest.IsTerminal) return false;
                entry.Latest = result;
                return true;
            }
        }

        /// <summary>The latest result recorded for a request, if the ledger still holds it.</summary>
        internal bool TryGetLatest(ulong senderSteamId, Guid requestId, out MultiplayerSaveResult latest)
        {
            latest = null;
            lock (sync)
            {
                if (!senders.TryGetValue(senderSteamId, out SenderState state)) return false;
                Entry entry = Find(state, requestId);
                if (entry == null) return false;
                latest = entry.Latest;
                return true;
            }
        }

        /// <summary>True while the sender has a request that has not ended.</summary>
        internal bool HasPendingRequest(ulong senderSteamId, long nowMilliseconds)
        {
            lock (sync)
            {
                if (!senders.TryGetValue(senderSteamId, out SenderState state)) return false;
                Purge(state, nowMilliseconds);
                return HasPending(state);
            }
        }

        /// <summary>Drops everything about a sender that was released.</summary>
        internal void Forget(ulong senderSteamId)
        {
            lock (sync) senders.Remove(senderSteamId);
        }

        internal void Clear()
        {
            lock (sync) senders.Clear();
        }

        private static Entry Find(SenderState state, Guid requestId)
        {
            for (int i = 0; i < state.Entries.Count; i++)
                if (state.Entries[i].RequestId == requestId) return state.Entries[i];
            return null;
        }

        private static bool HasPending(SenderState state)
        {
            for (int i = 0; i < state.Entries.Count; i++)
                if (state.Entries[i].IsPending) return true;
            return false;
        }

        /// <summary>Drops what has aged out: a pending request nobody answered, and an ended one past its retention.</summary>
        private static void Purge(SenderState state, long nowMilliseconds)
        {
            for (int i = state.Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = state.Entries[i];
                long age = Elapsed(nowMilliseconds, entry.CreatedMilliseconds);
                if (entry.IsPending ? age >= PendingTimeoutMilliseconds : age >= RetentionMilliseconds)
                    state.Entries.RemoveAt(i);
            }
        }

        private static void DropOldestEnded(SenderState state)
        {
            for (int i = 0; i < state.Entries.Count; i++)
            {
                if (state.Entries[i].IsPending) continue;
                state.Entries.RemoveAt(i);
                return;
            }
            // Only one request can be pending, so a full list always has an ended one; if it does
            // not, the oldest entry goes rather than the list growing.
            state.Entries.RemoveAt(0);
        }

        /// <summary>
        /// Drops one sender with nothing pending whose last new request is past its cooldown and
        /// whose entries have all aged out, which loses nothing, and reports whether it did.
        /// </summary>
        private bool MakeRoom(long nowMilliseconds)
        {
            bool found = false;
            ulong victim = 0UL;
            foreach (KeyValuePair<ulong, SenderState> pair in senders)
            {
                Purge(pair.Value, nowMilliseconds);
                if (pair.Value.Entries.Count != 0 ||
                    Elapsed(nowMilliseconds, pair.Value.LastNewMilliseconds) < CooldownMilliseconds)
                    continue;
                if (!found || pair.Key < victim)
                {
                    victim = pair.Key;
                    found = true;
                }
            }
            return found && senders.Remove(victim);
        }

        /// <summary>Time since a reading; a clock that went backwards counts as none.</summary>
        private static long Elapsed(long nowMilliseconds, long thenMilliseconds)
        {
            long elapsed = nowMilliseconds - thenMilliseconds;
            return elapsed < 0L ? 0L : elapsed;
        }
    }
}
