using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The answer of <see cref="ServedCheckpointReceiptLedger.TryGet"/>.</summary>
    internal enum ServedCheckpointReceiptLookup : byte
    {
        /// <summary>Nothing is on record for that exact attempt and peer (never recorded, retired or evicted).</summary>
        Missing = 0,

        /// <summary>The one receipt the host recorded for that exact attempt and peer.</summary>
        Found = 1,

        /// <summary>The host recorded two different receipts for that exact attempt and peer.</summary>
        Conflicted = 2
    }

    /// <summary>
    /// What the host actually served each remote member, kept for the world-entry
    /// barrier. For one exact (attempt object, authenticated peer) the host records
    /// the receipt of the checkpoint its transfer runtime offered and had installed:
    /// the served reference (campaign, revision, manifest hash) plus that peer's
    /// record digest from the served manifest. The barrier then judges the peer's
    /// Prepared report against this record, not against the host's own enrollment
    /// alone, so a typed new game (where the host loads no checkpoint and has no
    /// enrollment to compare) and a running join have an expectation too.
    /// <para>
    /// The table is static, lock-guarded and bounded. It is keyed by the attempt
    /// object itself (never by its load id or a value copy) and the peer, and each
    /// entry carries the host's <see cref="ActorOperationSessionBinding"/>, so a
    /// session that ends, a peer that leaves or a replaced attempt can only ever
    /// make an entry disappear. Every way an entry can be lost (retirement,
    /// eviction by the bound, a session that is no longer current) turns into
    /// <see cref="ServedCheckpointReceiptLookup.Missing"/>, which the barrier
    /// refuses: a lost entry never matches a stale or foreign report. A second,
    /// different receipt for a key marks it <see cref="ServedCheckpointReceiptLookup.Conflicted"/>
    /// for good rather than choosing one of them.
    /// </para>
    /// <para>
    /// The ledger decides nothing about the network: the transport records it
    /// after its own authentication and exactness checks, and the barrier reads
    /// it. Recording is bookkeeping and is never a permission to release.
    /// </para>
    /// </summary>
    internal static class ServedCheckpointReceiptLedger
    {
        /// <summary>At most four members per attempt, and a few attempts of one session.</summary>
        internal const int MaximumEntries = 16;

        private sealed class Entry
        {
            internal readonly WorldEntryLoadAttempt Attempt;
            internal readonly ulong Peer;
            internal readonly ActorOperationSessionBinding Session;
            internal readonly WorldEntryInstalledReceipt Receipt;
            internal bool Conflicted;

            internal Entry(WorldEntryLoadAttempt attempt, ulong peer,
                ActorOperationSessionBinding session, WorldEntryInstalledReceipt receipt)
            {
                Attempt = attempt;
                Peer = peer;
                Session = session;
                Receipt = receipt;
            }
        }

        private static readonly object Gate = new object();
        // Oldest first; eviction removes index 0.
        private static readonly List<Entry> Entries = new List<Entry>(MaximumEntries);

        /// <summary>Entries currently held. For diagnostics and tests.</summary>
        internal static int Count
        {
            get { lock (Gate) return Entries.Count; }
        }

        /// <summary>
        /// Records the receipt of the checkpoint the host served <paramref name="peer"/>
        /// in <paramref name="attempt"/>. Only a host session, an attempt that
        /// belongs to that session and names the peer as a remote member, and a typed
        /// receipt are accepted. A repeat of an equal receipt is idempotent. A
        /// different receipt for the same key marks the key conflicted for good and
        /// is refused (the first receipt is never replaced).
        /// </summary>
        internal static bool TryRecord(ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt, ulong peer, WorldEntryInstalledReceipt receipt)
        {
            if (session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId ||
                attempt == null || !attempt.MatchesSession(session) ||
                peer == 0UL || peer == session.HostSteamId || !attempt.Contains(peer) ||
                ReferenceEquals(receipt, null) || !receipt.HasCampaign ||
                !IsCurrentSession(session))
                return false;

            bool conflict = false;
            bool recorded;
            lock (Gate)
            {
                Entry existing = Find(attempt, peer);
                if (existing != null)
                {
                    if (existing.Conflicted)
                        recorded = false;
                    else if (!ReferenceEquals(existing.Session, session))
                        recorded = false;
                    else if (existing.Receipt.Equals(receipt))
                        recorded = true;
                    else
                    {
                        existing.Conflicted = true;
                        conflict = true;
                        recorded = false;
                    }
                }
                else
                {
                    // The bound drops the oldest entry, which then reads as Missing.
                    while (Entries.Count >= MaximumEntries) Entries.RemoveAt(0);
                    Entries.Add(new Entry(attempt, peer, session, receipt));
                    recorded = true;
                }
            }
            if (conflict)
                Log("[ServedReceipt] Two different checkpoint receipts were served to " +
                    peer + " in one load attempt; the barrier will refuse that member.");
            return recorded;
        }

        /// <summary>
        /// The receipt recorded for exactly this attempt object and peer. An entry
        /// whose host session is no longer the current one is dropped and reads as
        /// missing.
        /// </summary>
        internal static ServedCheckpointReceiptLookup TryGet(WorldEntryLoadAttempt attempt,
            ulong peer, out WorldEntryInstalledReceipt receipt)
        {
            receipt = null;
            if (attempt == null || peer == 0UL) return ServedCheckpointReceiptLookup.Missing;

            ActorOperationSessionBinding session;
            lock (Gate)
            {
                Entry entry = Find(attempt, peer);
                if (entry == null) return ServedCheckpointReceiptLookup.Missing;
                session = entry.Session;
            }
            // The session lookup takes its own lock, so it runs outside the table's.
            if (!IsCurrentSession(session))
            {
                RetireSession(session);
                return ServedCheckpointReceiptLookup.Missing;
            }

            lock (Gate)
            {
                Entry entry = Find(attempt, peer);
                if (entry == null || !ReferenceEquals(entry.Session, session))
                    return ServedCheckpointReceiptLookup.Missing;
                if (entry.Conflicted) return ServedCheckpointReceiptLookup.Conflicted;
                receipt = entry.Receipt;
                return ServedCheckpointReceiptLookup.Found;
            }
        }

        /// <summary>Removes every entry of exactly this host session. Returns how many.</summary>
        internal static int RetireSession(ActorOperationSessionBinding session)
        {
            if (session == null) return 0;
            lock (Gate) return Entries.RemoveAll(entry => ReferenceEquals(entry.Session, session));
        }

        /// <summary>Removes every entry of this peer, in any attempt. Returns how many.</summary>
        internal static int RetirePeer(ulong peer)
        {
            if (peer == 0UL) return 0;
            lock (Gate) return Entries.RemoveAll(entry => entry.Peer == peer);
        }

        /// <summary>Removes every entry of exactly this attempt object. Returns how many.</summary>
        internal static int RetireAttempt(WorldEntryLoadAttempt attempt)
        {
            if (attempt == null) return 0;
            lock (Gate) return Entries.RemoveAll(entry => ReferenceEquals(entry.Attempt, attempt));
        }

        /// <summary>Empties the table: the transport's shutdown and the tests.</summary>
        internal static void Reset()
        {
            lock (Gate) Entries.Clear();
        }

        private static Entry Find(WorldEntryLoadAttempt attempt, ulong peer)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                if (ReferenceEquals(entry.Attempt, attempt) && entry.Peer == peer)
                    return entry;
            }
            return null;
        }

        // Passive: the host's own live application session, never a Steam query.
        private static bool IsCurrentSession(ActorOperationSessionBinding session) =>
            session != null &&
            ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                session.LocalActorSteamId, out ActorOperationSessionBinding live) &&
            ReferenceEquals(live, session);

        private static void Log(string message)
        {
            try { CoopMod.Logger.LogWarning(message); }
            catch (Exception) { }
        }
    }
}
