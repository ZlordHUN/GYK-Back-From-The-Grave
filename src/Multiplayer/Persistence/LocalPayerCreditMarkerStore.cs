using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// What a payer's game does with an order's custody id (Phase A WP-6 stage 2, sub-slice iii-a). The decision is made
    /// before any credit, and only <see cref="Credit"/> leads to a credit and a marker add.
    /// </summary>
    internal enum PayerCreditDecision : byte
    {
        /// <summary>A zero id, or a nonzero id with no marker loaded (decision G'): today's credit, no marker.</summary>
        NoMarker = 1,
        /// <summary>A nonzero id not yet credited, below the cap: credit, then add the id.</summary>
        Credit = 2,
        /// <summary>The live marker already holds the id: consume without a credit and answer AlreadySettled.</summary>
        AlreadyCredited = 3,
        /// <summary>The marker is at its cap: answer Failed with no credit, and warn once per session.</summary>
        AtCap = 4,
        /// <summary>A marker is bound to another Steam ID, so a nonzero id fails closed.</summary>
        Unbound = 5
    }

    /// <summary>What a host's retire notice does to the live marker (WP-6 stage 2 (iv)).</summary>
    internal enum PayerCreditPruneResult : byte
    {
        /// <summary>The id was held: it is removed from the marker and tombstoned.</summary>
        Pruned = 1,
        /// <summary>The id is not held by this game for this owner: the notice is ignored.</summary>
        NotHeld = 2,
        /// <summary>The tombstone set is full: the id is kept (unpruned, at the cap rule).</summary>
        Full = 3
    }

    /// <summary>
    /// The live payer-credit marker of the local character (WP-6 stage 2, decision C). It is the marker the installed
    /// record carried at world entry, bound to the local Steam ID. It is bound after a profile install succeeds and
    /// cleared at session end, on a character change and on a failed install. It never holds or answers for another player: every decision and every
    /// snapshot names the Steam ID, and a different one gets nothing. Its contents reach the next checkpoint body
    /// through <see cref="SnapshotFor"/>, so the credit and the marker become durable together at that round.
    /// </summary>
    internal sealed class LocalPayerCreditMarkerStore
    {
        /// <summary>The store of the running game. Portable suites construct their own.</summary>
        internal static readonly LocalPayerCreditMarkerStore Local = new LocalPayerCreditMarkerStore();

        private ulong steamId;
        private PayerCreditMarker marker;
        private bool capWarned;
        private bool unboundCaptureReported;
        private bool unboundDecisionReported;
        // WP-6 stage 2 (iv): ids pruned after the host's retire notice. Session-only: every restore reloads the ledger and
        // the markers from the same checkpoint, and no later checkpoint holds a pruned id as RefundOwed.
        private readonly HashSet<Guid> pruned = new HashSet<Guid>();

        internal LocalPayerCreditMarkerStore() { }

        public bool IsBound => marker != null;
        public int Count => marker == null ? 0 : marker.Count;
        public ulong SteamId => steamId;

        /// <summary>Binds the loaded marker to this Steam ID. A missing identity or marker clears the store.</summary>
        public bool TryLoad(ulong loadedSteamId, PayerCreditMarker loaded)
        {
            if (loadedSteamId == 0UL || loaded == null)
            {
                Clear();
                return false;
            }
            steamId = loadedSteamId;
            marker = loaded;
            capWarned = false;
            return true;
        }

        /// <summary>Forgets the marker, its binding and the cap warning. Called at session end and on a character change.</summary>
        public void Clear()
        {
            steamId = 0UL;
            marker = null;
            capWarned = false;
            unboundCaptureReported = false;
            unboundDecisionReported = false;
            pruned.Clear();
        }

        /// <summary>
        /// Prunes one id after the host's retire notice (WP-6 stage 2 (iv)). It removes the id from the live marker and records
        /// a tombstone, so a later order for the id is answered AlreadySettled. A notice for an id this game does not hold, or
        /// from another owner, is ignored. A full tombstone set keeps the id (the unpruned cap rule).
        /// </summary>
        public PayerCreditPruneResult Retire(ulong ownerSteamId, Guid custodyId)
        {
            if (marker == null || steamId != ownerSteamId || custodyId == Guid.Empty || !marker.Contains(custodyId))
                return PayerCreditPruneResult.NotHeld;
            if (pruned.Count >= PayerCreditMarker.MaximumIds) return PayerCreditPruneResult.Full;
            PayerCreditMarker shrunk;
            if (!marker.TryWithout(custodyId, out shrunk)) return PayerCreditPruneResult.NotHeld;
            marker = shrunk;
            pruned.Add(custodyId);
            return PayerCreditPruneResult.Pruned;
        }

        /// <summary>True when this game pruned the id after the host's retire (a tombstone).</summary>
        public bool IsPruned(ulong ownerSteamId, Guid custodyId) =>
            marker != null && steamId == ownerSteamId && custodyId != Guid.Empty && pruned.Contains(custodyId);

        public bool IsBoundTo(ulong ownerSteamId) =>
            marker != null && steamId == ownerSteamId;

        public bool Holds(ulong ownerSteamId, Guid custodyId) =>
            marker != null && steamId == ownerSteamId && custodyId != Guid.Empty && marker.Contains(custodyId);

        /// <summary>The marker to write into a checkpoint body, only for the bound owner; null otherwise.</summary>
        public PayerCreditMarker SnapshotFor(ulong ownerSteamId) =>
            marker != null && steamId == ownerSteamId ? marker : null;

        /// <summary>
        /// The one decision for an order's custody id. It reads only the store and changes nothing: a zero id keeps
        /// today's credit, a held id is consumed without credit, and a new id credits only below the cap and when
        /// this game's marker is bound to the owner.
        /// </summary>
        public PayerCreditDecision Decide(ulong ownerSteamId, Guid custodyId)
        {
            if (custodyId == Guid.Empty) return PayerCreditDecision.NoMarker;
            // Decision G': a missed binding route must never cost the refund. With no marker loaded, a nonzero id
            // takes today's credit with no marker, and the host logs it once (TakeUnboundDecisionWarning).
            if (marker == null) return PayerCreditDecision.NoMarker;
            if (steamId != ownerSteamId) return PayerCreditDecision.Unbound;
            if (pruned.Contains(custodyId) || marker.Contains(custodyId)) return PayerCreditDecision.AlreadyCredited;
            if (marker.Count >= PayerCreditMarker.MaximumIds) return PayerCreditDecision.AtCap;
            return PayerCreditDecision.Credit;
        }

        /// <summary>
        /// Adds the id after its credit. It accepts only the <see cref="PayerCreditDecision.Credit"/> decision for this
        /// owner, so a held or capped id can never be added again.
        /// </summary>
        public bool TryRecordCredit(ulong ownerSteamId, Guid custodyId, PayerCreditDecision decision, out PayerCreditMarkerFailure failure)
        {
            failure = PayerCreditMarkerFailure.EmptyId;
            PayerCreditDecision current = Decide(ownerSteamId, custodyId);
            if (current == PayerCreditDecision.AtCap) { failure = PayerCreditMarkerFailure.Full; return false; }
            if (decision != PayerCreditDecision.Credit || current != PayerCreditDecision.Credit) return false;
            PayerCreditMarker grown;
            if (!marker.TryWithCredit(custodyId, out grown, out failure)) return false;
            marker = grown;
            return true;
        }

        /// <summary>True once per session when a nonzero order is credited with no marker loaded; the warning is then logged.</summary>
        public bool TakeUnboundDecisionWarning()
        {
            if (unboundDecisionReported) return false;
            unboundDecisionReported = true;
            return true;
        }

        /// <summary>True once per session when a capture finds no bound marker; the error is then logged.</summary>
        public bool TakeUnboundCaptureError()
        {
            if (unboundCaptureReported) return false;
            unboundCaptureReported = true;
            return true;
        }

        /// <summary>True once per bound session when a credit is refused at the cap; the warning is then logged.</summary>
        public bool TakeCapWarning()
        {
            if (capWarned) return false;
            capWarned = true;
            return true;
        }
    }
}
