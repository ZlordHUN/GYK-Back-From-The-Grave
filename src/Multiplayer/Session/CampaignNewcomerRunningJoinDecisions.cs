using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The decision table of the running-join newcomer route, free of Steam,
    /// Unity and storage: one decision per joining peer for its exact attempt
    /// and session, the one enrollment slot, and the order in which a request
    /// is decided. Production keeps one shared table; tests make their own.
    /// </summary>
    internal sealed class CampaignNewcomerRunningJoinDecisions
    {
        internal enum Decision
        {
            /// <summary>Serve the current head as before.</summary>
            NotNewcomer,
            /// <summary>This joiner's enrollment is running.</summary>
            Enrolling,
            /// <summary>Not decided yet: a source is being prepared, or another joiner's
            /// enrollment holds the one slot.</summary>
            Waiting,
            /// <summary>Serve exactly the committed continuation.</summary>
            Ready,
            /// <summary>Refuse the transfer now.</summary>
            Refused
        }

        private sealed class Outcome
        {
            internal readonly object Attempt;
            internal readonly object Session;
            internal readonly Decision Decision;
            internal readonly CampaignRevisionReference Committed;

            internal Outcome(object attempt, object session, Decision decision,
                CampaignRevisionReference committed)
            {
                Attempt = attempt;
                Session = session;
                Decision = decision;
                Committed = committed;
            }

            internal bool IsFor(object attempt, object session) =>
                attempt != null && session != null && ReferenceEquals(Attempt, attempt) &&
                ReferenceEquals(Session, session);
        }

        internal static readonly CampaignNewcomerRunningJoinDecisions Shared =
            new CampaignNewcomerRunningJoinDecisions();

        private readonly object gate = new object();
        // The latest decision for each joining peer, for its exact attempt and
        // session; a retried or re-sent request never decides again.
        private readonly Dictionary<ulong, Outcome> outcomes = new Dictionary<ulong, Outcome>();
        private object slotOwner;

        /// <summary>
        /// Decides one request. A remembered decision for the exact attempt and
        /// session stands; a waiting one is decided again only once the slot is
        /// free and no host checkpoint source is being prepared. Nothing is
        /// decided while a source is being prepared: that worker holds the store
        /// leases every decision reads, and a read that took them would fail
        /// the preparation instead. <paramref name="decide"/> runs at most once
        /// per call and its answer is remembered; it never answers
        /// <see cref="Decision.Ready"/>, which only <see cref="Settle"/> records.
        /// </summary>
        internal Decision Consult(ulong peer, object attempt, object session,
            Func<bool> sourcePreparationPending, Func<Decision> decide,
            out CampaignRevisionReference expectedReference)
        {
            expectedReference = null;
            if (peer == 0UL || attempt == null || session == null ||
                sourcePreparationPending == null || decide == null)
                return Decision.NotNewcomer;
            Outcome known;
            bool slotHeld;
            lock (gate)
            {
                outcomes.TryGetValue(peer, out known);
                slotHeld = slotOwner != null;
            }
            if (known != null && known.IsFor(attempt, session))
            {
                switch (known.Decision)
                {
                    case Decision.Ready:
                        expectedReference = known.Committed;
                        return Decision.Ready;
                    case Decision.Waiting:
                        if (slotHeld) return Decision.Waiting;
                        break;
                    default:
                        return known.Decision;
                }
            }
            if (sourcePreparationPending())
                return Record(peer, attempt, session, Decision.Waiting);
            Decision decided = decide();
            if (decided == Decision.Ready) decided = Decision.Refused;
            return Record(peer, attempt, session, decided);
        }

        private Decision Record(ulong peer, object attempt, object session, Decision decision)
        {
            lock (gate) outcomes[peer] = new Outcome(attempt, session, decision, null);
            return decision;
        }

        /// <summary>
        /// Records how an enrollment ended for exactly the attempt it began
        /// for: <see cref="Decision.Ready"/> with its committed continuation, or
        /// <see cref="Decision.Refused"/>. A peer whose decision was forgotten
        /// or replaced since is left alone.
        /// </summary>
        internal bool Settle(ulong peer, object attempt, object session, Decision decision,
            CampaignRevisionReference committed)
        {
            if (decision != Decision.Ready && decision != Decision.Refused) return false;
            if (decision == Decision.Ready && committed == null) return false;
            lock (gate)
            {
                if (!outcomes.TryGetValue(peer, out Outcome known) ||
                    !known.IsFor(attempt, session))
                    return false;
                outcomes[peer] = new Outcome(attempt, session, decision,
                    decision == Decision.Ready ? committed : null);
                return true;
            }
        }

        /// <summary>
        /// True while this exact attempt's enrollment runs or its continuation
        /// waits to be pinned: its request outlives the ordinary source wait.
        /// </summary>
        internal bool IsHolding(ulong peer, object attempt, object session)
        {
            lock (gate)
            {
                return outcomes.TryGetValue(peer, out Outcome known) &&
                    known.IsFor(attempt, session) &&
                    (known.Decision == Decision.Enrolling || known.Decision == Decision.Ready);
            }
        }

        /// <summary>True when this exact attempt's joiner could not be enrolled.</summary>
        internal bool IsRefused(ulong peer, object attempt, object session)
        {
            lock (gate)
            {
                return outcomes.TryGetValue(peer, out Outcome known) &&
                    known.IsFor(attempt, session) && known.Decision == Decision.Refused;
            }
        }

        /// <summary>Takes the one enrollment slot for <paramref name="owner"/> if it is free.</summary>
        internal bool TryTakeSlot(object owner)
        {
            if (owner == null) return false;
            lock (gate)
            {
                if (slotOwner != null) return false;
                slotOwner = owner;
                return true;
            }
        }

        /// <summary>Frees the slot only for its exact owner.</summary>
        internal void ReleaseSlot(object owner)
        {
            lock (gate)
            {
                if (owner != null && ReferenceEquals(slotOwner, owner)) slotOwner = null;
            }
        }

        internal object SlotOwner
        {
            get { lock (gate) return slotOwner; }
        }

        /// <summary>
        /// Session teardown: forgets every decision and frees the slot,
        /// returning its previous owner so the caller can retire it.
        /// </summary>
        internal object Clear()
        {
            lock (gate)
            {
                object previous = slotOwner;
                slotOwner = null;
                outcomes.Clear();
                return previous;
            }
        }
    }
}
