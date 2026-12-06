using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The protective ledger's writer for a co-op host world that has no campaign store: a typed new game whose fresh
    /// host registered no head, and a raw legacy save. It keeps the folded protective records in memory only, so
    /// nothing is written to disk and nothing is restored; it exists so that the host's autopsy part moves and members'
    /// placements get the same verdicts as on a typed world (a part is not moved twice while its move is unfinished, a
    /// placement is not settled twice). Pickup rows (reservations, collects, releases, partial pickups) never reach it:
    /// <c>CampaignProtectiveRecords</c> folds them in memory for every world, typed or not, and asks this appender only for
    /// its head (zero once the world is gone), so a pickup is judged as on a typed world (a reserved drop is not granted
    /// twice, a collected drop is not collected twice).
    /// A finished part move (Applied or Abandoned) is retired as soon as it is recorded, because this ledger has no save
    /// to publish it and the part key repeats for the next body on the same table. A host crash loses these rows,
    /// which at worst lets one pickup happen twice and never loses an item.
    /// <para>
    /// The appender is tied to one host world. Every append asks <c>isWorldCurrent</c> first and refuses once that
    /// world is no longer the current host world; the binder retires the ledger when another world binds.
    /// </para>
    /// </summary>
    internal sealed class CampaignSessionProtectiveAppender : ICampaignProtectiveAppender
    {
        private readonly object gate = new object();
        private readonly Func<bool> isWorldCurrent;
        private CampaignRecords records;

        internal CampaignSessionProtectiveAppender(CampaignRecords initial, Func<bool> isWorldCurrent)
        {
            records = initial ?? throw new ArgumentNullException(nameof(initial));
            this.isWorldCurrent = isWorldCurrent ?? throw new ArgumentNullException(nameof(isWorldCurrent));
        }

        /// <summary>
        /// The revision stamped on every row. Nothing is persisted, so there is no head to advance. Zero once the world is no
        /// longer the current host world: the ledger asks for it before it keeps a pickup row in memory (BINDER-S2) and refuses on
        /// zero, as it refuses every append here.
        /// </summary>
        public ulong HeadRevision => WorldIsCurrent() ? 1UL : 0UL;

        /// <summary>
        /// The folded records this appender holds: the part moves and placements it was asked to append. The bound ledger also
        /// holds the pickup rows it keeps itself, which this appender never sees.
        /// </summary>
        internal CampaignRecords Records
        {
            get { lock (gate) return records; }
        }

        public bool TryAppend(CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            out CampaignRecords folded)
        {
            folded = null;
            lock (gate)
            {
                if (entry == null || !WorldIsCurrent()) return false;
                IReadOnlyCollection<CampaignDropReceipt> expired =
                    expiredDropReceipts ?? (IReadOnlyCollection<CampaignDropReceipt>)Array.Empty<CampaignDropReceipt>();
                if (!CampaignRecords.TryFold(records, new[] { entry }, 2UL, expired,
                        out CampaignRecords next, out CampaignObligationsFailure failure))
                {
                    // Only a full list is retried, and only after the settled rows are dropped the way a publication
                    // drops them. Open rows (Running crafts, awaiting placements) are never dropped. Drop rows do not arrive
                    // here: the ledger keeps and bounds them itself.
                    if (failure != CampaignObligationsFailure.TooManyRecords ||
                        !CampaignProtectiveRecords.TryPrune(records, records, expired, out CampaignRecords pruned) ||
                        !CampaignRecords.TryFold(pruned, new[] { entry }, 2UL, expired, out next, out _))
                        return false;
                }
                // A finished part move is retired at once. The store keeps it until a save publishes it; this ledger has no
                // save, and the part key is the autopsy table's id plus the part's position, so a second body on the same
                // table would otherwise be refused for the rest of the session. A Running row stays (a part that did not
                // finish never moves again), and no other list is touched.
                next = WithoutFinishedPartMoves(next);
                // The world may have moved on while the fold ran: nothing is kept for a world that is gone.
                if (next == null || !WorldIsCurrent()) return false;
                records = next;
                folded = next;
                return true;
            }
        }

        // Null when the set cannot be rebuilt: the append is then refused and nothing changes.
        private static CampaignRecords WithoutFinishedPartMoves(CampaignRecords folded)
        {
            if (folded == null) return null;
            var open = new List<CampaignCraftEffect>(folded.CraftEffects.Count);
            foreach (CampaignCraftEffect row in folded.CraftEffects)
                if (row.State != CampaignRecords.CraftStateApplied && row.State != CampaignRecords.CraftStateAbandoned)
                    open.Add(row);
            if (open.Count == folded.CraftEffects.Count) return folded;
            return CampaignRecords.TryCreate(folded.CampaignId, folded.Floor, folded.HasTombstoneTruncation,
                    folded.TombstoneTruncatedBeforeRevision, folded.Tombstones, folded.DeathVerdicts,
                    folded.WatermarkDay, folded.PartialDays, folded.DropReceipts, open, folded.BuildPlacements,
                    out CampaignRecords without, out _) ? without : null;
        }

        private bool WorldIsCurrent()
        {
            try
            {
                return isWorldCurrent();
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
