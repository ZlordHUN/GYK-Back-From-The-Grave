using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The verdict on one station lease request, before the host changes any
    /// lease state. <see cref="CraftSync"/> turns it into the grant or refusal
    /// frame and its reason text.
    /// </summary>
    internal enum CraftLeaseVerdict
    {
        Granted = 0,
        InvalidStation,
        ForeignCancel,
        StatePending,
        InUse,
        IdentityExhausted
    }

    /// <summary>Takes the next lease revision of a station from the identity table.</summary>
    internal delegate bool CraftLeaseRevisionAllocator(long uniqueId, out uint revision);

    /// <summary>
    /// The facts one lease request is decided on. The live lane reads each
    /// fact from its own state, in its own order, and gates the lookups that
    /// have side effects itself. The decision reads nothing else.
    /// </summary>
    internal struct CraftLeaseFacts
    {
        /// <summary>The station's canonical unique id, the key of the allocator.</summary>
        internal long UniqueId;

        /// <summary>The station is one the craft lane arbitrates for this request.</summary>
        internal bool ValidStation;

        /// <summary>This host's own player holds the station.</summary>
        internal bool LocallyOwned;

        /// <summary>Another actor holds the live lease.</summary>
        internal bool HeldByOther;

        /// <summary>The requester holds the live lease.</summary>
        internal bool HeldBySender;

        /// <summary>Another actor's item-boundary hold, released in its completion grace, is open.</summary>
        internal bool ReleasedToOther;

        /// <summary>This host's own player still holds its item boundary on the station.</summary>
        internal bool HostBoundaryHeld;

        /// <summary>The request is a cancel of the running craft.</summary>
        internal bool IsCancel;

        /// <summary>A cancel would take another player's paid job whose materials are unsettled.</summary>
        internal bool UnsettledForeignCancel;

        /// <summary>The station has a change this host has not yet handed to the transport.</summary>
        internal bool DirtyStation;

        /// <summary>The unsent change set holds this station.</summary>
        internal bool UnsentHostChange;

        /// <summary>The station's last release was the requester's own, so its change is the requester's to receive.</summary>
        internal bool ReleasedToSender;

        /// <summary>The station's current lease revision, zero when it has none.</summary>
        internal uint CurrentRevision;
    }

    /// <summary>
    /// The one decision of a station lease request. It has no Unity, Steam or
    /// game dependency, so the live lane and the tests call the same code.
    /// </summary>
    internal static class CraftLeaseDecision
    {
        /// <summary>
        /// Decides one request. <paramref name="revision"/> is the revision the
        /// verdict carries: the station's current revision, the newly allocated
        /// revision of a grant, or whatever the allocator returned when it failed.
        /// The allocator is called only when the request would be granted and
        /// needs a new revision.
        /// </summary>
        internal static CraftLeaseVerdict Decide(CraftLeaseFacts facts, CraftLeaseRevisionAllocator allocate,
            out uint revision)
        {
            bool granted = facts.ValidStation && !facts.LocallyOwned && !facts.HostBoundaryHeld &&
                !facts.HeldByOther && !facts.ReleasedToOther;
            // Phase A (A13e): a request that says it is for a cancel is refused on a paid job whose payer is
            // another player while the payer's materials are unsettled, whatever the requester's own gate did.
            bool foreignCancel = granted && facts.IsCancel && facts.UnsettledForeignCancel;
            if (foreignCancel) granted = false;
            // Phase B: a change this host has not yet handed to the transport,
            // such as a craft it just ended or cancelled or another player's
            // hand-back it just took, is not on the requester's game yet, and a
            // grant now would let it act on the older state. The request is
            // refused until the change is sent. The holder's request is exempt,
            // and so is that of the player the station was just released from
            // while its own state and release are the only unsent change.
            bool ownUnsentChange = !facts.UnsentHostChange && facts.ReleasedToSender;
            bool statePending = granted && !facts.HeldBySender && facts.DirtyStation && !ownUnsentChange;
            if (statePending) granted = false;

            revision = facts.CurrentRevision;
            CraftLeaseVerdict verdict = granted ? CraftLeaseVerdict.Granted
                : !facts.ValidStation ? CraftLeaseVerdict.InvalidStation
                : foreignCancel ? CraftLeaseVerdict.ForeignCancel
                : statePending ? CraftLeaseVerdict.StatePending
                : CraftLeaseVerdict.InUse;
            if (granted && ((!facts.HeldBySender || revision == 0U)
                    ? !allocate(facts.UniqueId, out revision)
                    : revision == uint.MaxValue))
                return CraftLeaseVerdict.IdentityExhausted;
            return verdict;
        }

        /// <summary>
        /// The verdict the station lease route answers on the facts it read. The allocator names the next revision
        /// after the station's current one and commits nothing, so the live identity table never advances from a route
        /// answer. A station at the top of the range is refused its revision, as the live table refuses it.
        /// </summary>
        internal static CraftLeaseVerdict DecideWithoutCommit(CraftLeaseFacts facts, out uint revision)
        {
            return Decide(facts, (long uniqueId, out uint allocated) =>
            {
                allocated = 0U;
                if (uniqueId != facts.UniqueId || facts.CurrentRevision == uint.MaxValue) return false;
                allocated = facts.CurrentRevision + 1U;
                return true;
            }, out revision);
        }
    }
}
