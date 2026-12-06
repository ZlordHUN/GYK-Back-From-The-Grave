using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>One exact drop row that was in a pending append chain at load.</summary>
    internal sealed class CampaignProtectiveAppendEvent
    {
        internal CampaignProtectiveAppendEvent(string dropId, uint sequence, byte[] bodyDigest)
        {
            DropId = dropId ?? string.Empty;
            Sequence = sequence;
            BodyDigest = bodyDigest == null ? Array.Empty<byte>() : (byte[])bodyDigest.Clone();
        }

        internal string DropId { get; }
        internal uint Sequence { get; }
        internal byte[] BodyDigest { get; }
    }

    /// <summary>
    /// The exact loaded protective cut's drop rows and append position. Per-drop sequences distinguish an identical
    /// persisted receipt from the same body appended again after this cut was captured.
    /// </summary>
    internal sealed class CampaignProtectiveAppendCursor
    {
        private readonly Dictionary<string, uint> dropSequences;
        private readonly Dictionary<string, IReadOnlyList<CampaignProtectiveAppendEvent>> loadedDropEvents;
        private readonly IReadOnlyList<CampaignDropReceipt> loadedDropReceipts;

        internal CampaignProtectiveAppendCursor(CampaignRevisionReference parentHead, int pendingAppendCount,
            IDictionary<string, uint> dropSequences,
            IReadOnlyCollection<CampaignDropReceipt> loadedDropReceipts = null,
            IReadOnlyCollection<CampaignProtectiveAppendEvent> loadedDropEvents = null)
        {
            ParentHead = parentHead;
            PendingAppendCount = pendingAppendCount;
            this.dropSequences = dropSequences == null
                ? new Dictionary<string, uint>(StringComparer.Ordinal)
                : new Dictionary<string, uint>(dropSequences, StringComparer.Ordinal);
            var eventsByDrop = new Dictionary<string, List<CampaignProtectiveAppendEvent>>(StringComparer.Ordinal);
            if (loadedDropEvents != null)
                foreach (CampaignProtectiveAppendEvent entry in loadedDropEvents)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.DropId) || entry.Sequence == 0 ||
                        entry.BodyDigest == null || entry.BodyDigest.Length != 32) continue;
                    if (!eventsByDrop.TryGetValue(entry.DropId, out List<CampaignProtectiveAppendEvent> dropEvents))
                    {
                        dropEvents = new List<CampaignProtectiveAppendEvent>();
                        eventsByDrop.Add(entry.DropId, dropEvents);
                    }
                    dropEvents.Add(new CampaignProtectiveAppendEvent(entry.DropId, entry.Sequence, entry.BodyDigest));
                }
            this.loadedDropEvents = new Dictionary<string, IReadOnlyList<CampaignProtectiveAppendEvent>>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<CampaignProtectiveAppendEvent>> entry in eventsByDrop)
                this.loadedDropEvents.Add(entry.Key, entry.Value.AsReadOnly());
            this.loadedDropReceipts = loadedDropReceipts == null
                ? Array.Empty<CampaignDropReceipt>()
                : new List<CampaignDropReceipt>(loadedDropReceipts);
        }

        internal CampaignRevisionReference ParentHead { get; }
        internal int PendingAppendCount { get; }
        internal IReadOnlyList<CampaignDropReceipt> LoadedDropReceipts => loadedDropReceipts;

        internal bool TryGetDropSequence(string dropId, out uint sequence) =>
            dropSequences.TryGetValue(dropId ?? string.Empty, out sequence);

        internal bool TryGetLoadedDropEvents(string dropId, out IReadOnlyList<CampaignProtectiveAppendEvent> events)
        {
            return loadedDropEvents.TryGetValue(dropId ?? string.Empty, out events);
        }
    }

    /// <summary>
    /// Appends one protective single-entry record durably to the admitted head and returns the records the new tip
    /// carries. The game glue implements it over <see cref="CampaignGrantAppendStore.TryAppendProtective"/>.
    /// </summary>
    public interface ICampaignProtectiveAppender
    {
        /// <summary>
        /// The revision of the admitted head the records are appended to. Zero when there is none, or when the writer's
        /// world is no longer the current one: the ledger then refuses even the pickup rows it keeps in memory only.
        /// </summary>
        ulong HeadRevision { get; }

        bool TryAppend(CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            out CampaignRecords folded);
    }

    /// <summary>The runtime appender that carries the immutable load cut through to the exact-head store.</summary>
    internal interface ICampaignProtectiveCursorAppender : ICampaignProtectiveAppender
    {
        bool TryAppend(CampaignRecords entry, IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts,
            CampaignProtectiveAppendCursor cursor, out CampaignRecords folded);
    }

    /// <summary>
    /// The host's protective records in memory: drop receipts, autopsy part moves and build placements. An autopsy
    /// part move or a build placement is appended through <see cref="ICampaignProtectiveAppender"/> before its effect,
    /// and the in-memory view changes only when the append succeeded (save design 3.5 step 1; decision CE). Restored
    /// records are bound before admission by <see cref="CampaignRecordsBinder"/>. Every craft key that already has a
    /// row is refused. A part move's key names the world load it was made in (<see cref="BoundLoadId"/>), so within one
    /// loaded world a Running move reads as Unknown and is never re-run, while a move the game closed on without saving
    /// is discarded with the rest of that unsaved progress: the save brings the part back and it can be cut again.
    /// <para>
    /// Drop receipts (reservations, collects, releases and partial pickups) are kept in memory only (decision Q-B2 of
    /// 2026-11-24, option A). A save load forgets them in any case (decision A4), so a crash changes nothing, and a
    /// pickup costs none of the 256 durable appends allowed between two saves, which the story grants, part moves and
    /// placements share. The in-memory rows still fold with the same <c>CampaignRecords.TryFold</c> the store uses,
    /// so a collected drop is not collected twice and a reservation is not granted to two winners. A durable append
    /// still returns the store's folded records, which are merged with the in-memory drop rows. Each write asks the
    /// writer for its head revision first and refuses on zero (the host appender reports zero once its binding or store
    /// is no longer the exact current one). Only when the 4096-row drop bound is reached are the oldest settled rows
    /// forgotten; open reservations never are.
    /// </para>
    /// </summary>
    public static class CampaignProtectiveRecords
    {
        /// <summary>The refusal code a reservation carries when the host releases it without a payment.</summary>
        public const ushort ReleasedUnpaidCode = 256;

        private static readonly object gate = new object();
        private static CampaignRecords current;
        private static ICampaignProtectiveAppender writer;
        private static CampaignProtectiveAppendCursor appendCursor;
        // Drop identity counters restart with a loaded world. Snapshot the exact rows present at bind; revision alone
        // cannot distinguish a receipt appended and a reload at the same published head.
        private static readonly Dictionary<string, CampaignDropReceipt> expiredDropReceipts =
            new Dictionary<string, CampaignDropReceipt>(StringComparer.Ordinal);
        // The drop rows written in this process, by drop id. They are never appended to the store and never sent to the
        // writer: the bound records hold them in memory only, and they are forgotten with the binding.
        private static readonly Dictionary<string, CampaignDropReceipt> memoryDropRows =
            new Dictionary<string, CampaignDropReceipt>(StringComparer.Ordinal);
        // When each in-memory drop row was last written (a counter), so the bound forgets the least recently written first.
        private static readonly Dictionary<string, ulong> memoryDropWrites =
            new Dictionary<string, ulong>(StringComparer.Ordinal);
        private static ulong memoryDropWriteCount;
        // How many of the oldest settled in-memory drop rows are forgotten when the 4096-row bound is reached.
        private const int SettledDropRowsForgottenAtTheBound = 1024;

        public static IReadOnlyList<CampaignDropReceipt> CopyExpiredDropReceipts()
        {
            lock (gate) return new List<CampaignDropReceipt>(expiredDropReceipts.Values);
        }

        internal static void CopyExpiredDropState(out IReadOnlyList<CampaignDropReceipt> receipts,
            out CampaignProtectiveAppendCursor cursor)
        {
            lock (gate)
            {
                receipts = new List<CampaignDropReceipt>(expiredDropReceipts.Values);
                cursor = appendCursor;
            }
        }

        // The part moves this process started (their Running rows). A Running row restored from the store is Unknown:
        // it has no Applied from this process, so the move is never completed or repeated after a restart.
        private static readonly HashSet<string> startedHere = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>True once a campaign's records are bound. Unbound, every write is refused.</summary>
        public static bool IsBound
        {
            get { lock (gate) return current != null; }
        }

        // Which world load this binding belongs to: a fresh id at every bind (one bind per loaded world). An autopsy
        // part move names it (CraftSync.AutopsyPartDigest), so a move recorded before the game closed without saving
        // never blocks the same cut after that save is loaded again (user decision 2026-12-04: what an unsaved autopsy
        // did is discarded with the rest of the unsaved progress).
        private static Guid boundLoadId;

        /// <summary>The bound world load's id; empty while nothing is bound.</summary>
        public static Guid BoundLoadId
        {
            get { lock (gate) return current == null ? Guid.Empty : boundLoadId; }
        }

        /// <summary>
        /// Binds the restored records of the campaign's admitted head. Returns false (and changes nothing) when a
        /// campaign is already bound or an argument is missing.
        /// </summary>
        public static bool Bind(CampaignRecords restored, ICampaignProtectiveAppender appender)
            => Bind(restored, appender, null);

        internal static bool Bind(CampaignRecords restored, ICampaignProtectiveAppender appender,
            CampaignProtectiveAppendCursor cursor)
        {
            if (restored == null || appender == null) return false;
            lock (gate)
            {
                if (current != null) return false;
                expiredDropReceipts.Clear();
                foreach (CampaignDropReceipt row in restored.DropReceipts)
                    expiredDropReceipts[row.DropId] = row;
                if (cursor != null)
                    foreach (CampaignDropReceipt row in cursor.LoadedDropReceipts)
                        expiredDropReceipts[row.DropId] = row;
                memoryDropRows.Clear();
                memoryDropWrites.Clear();
                memoryDropWriteCount = 0UL;
                current = restored;
                writer = appender;
                appendCursor = cursor;
                boundLoadId = Guid.NewGuid();
                startedHere.Clear();
                return true;
            }
        }

        /// <summary>Drops the binding. A later campaign binds again.</summary>
        internal static void Unbind()
        {
            lock (gate)
            {
                current = null;
                writer = null;
                appendCursor = null;
                expiredDropReceipts.Clear();
                memoryDropRows.Clear();
                memoryDropWrites.Clear();
                memoryDropWriteCount = 0UL;
                startedHere.Clear();
            }
        }

        /// <summary>The drop ids the bound records hold as collected, for the claim book's durable set.</summary>
        public static IReadOnlyList<string> CollectedDropIds()
        {
            lock (gate)
            {
                var ids = new List<string>();
                if (current != null)
                    foreach (CampaignDropReceipt entry in current.DropReceipts)
                        if (IsCurrentDropReceiptLocked(entry) && entry.Outcome == CampaignRecords.DropOutcomeCollected)
                            ids.Add(entry.DropId);
                return ids;
            }
        }

        /// <summary>
        /// Phase D d-drop3. The reservations the bound records hold, for the claim book to restore as live grants after a
        /// host restart. Each row names the drop, the winner, the item and its value.
        /// </summary>
        public static IReadOnlyList<CampaignDropReceipt> ReservedDrops()
        {
            lock (gate)
            {
                var rows = new List<CampaignDropReceipt>();
                if (current != null)
                    foreach (CampaignDropReceipt entry in current.DropReceipts)
                        if (IsCurrentDropReceiptLocked(entry) && entry.Outcome == CampaignRecords.DropOutcomeReserved)
                            rows.Add(entry);
                return rows;
            }
        }

        /// <summary>
        /// Phase D d-drop3. The outcome the bound records hold for one drop: whether the records can be judged, and the row
        /// (none, Collected, Reserved or Released) with its winner. Read only.
        /// </summary>
        public static bool TryReadDropRow(string dropId, out byte state, out ulong winner) =>
            TryReadDropRow(dropId, out state, out winner, out _, out _);

        /// <summary>d-wgo7b. As above, and for a partial row the attempt it was granted in and the count it took.</summary>
        public static bool TryReadDropRow(string dropId, out byte state, out ulong winner, out ulong attempt, out int count)
        {
            lock (gate)
            {
                state = DropOutcomeRowNone;
                winner = 0UL;
                attempt = 0UL;
                count = 0;
                if (current == null) return false;
                CampaignDropReceipt? row = DropRowLocked(dropId);
                if (row == null) return true;
                state = row.Value.Outcome;
                winner = row.Value.WinnerSteamId;
                if (state == CampaignRecords.DropOutcomePartial)
                {
                    attempt = row.Value.Attempt;
                    count = row.Value.ItemValue;
                }
                return true;
            }
        }

        /// <summary>The row value a read reports when a drop has no row.</summary>
        public const byte DropOutcomeRowNone = 0;

        /// <summary>
        /// Phase D d-drop3. Records a grant's reservation before the host answers it. A repeat for the same winner writes
        /// nothing and succeeds; a collected drop, or a reservation to another winner, is refused.
        /// </summary>
        public static bool TryRecordDropReservation(string dropId, uint ordinal, ulong winnerSteamId, string itemId, int itemValue)
        {
            lock (gate)
            {
                if (current == null || writer == null || string.IsNullOrEmpty(dropId) || winnerSteamId == 0UL ||
                    string.IsNullOrEmpty(itemId) || itemValue <= 0) return false;
                CampaignDropReceipt? row = DropRowLocked(dropId);
                if (row != null)
                {
                    if (row.Value.Outcome == CampaignRecords.DropOutcomeCollected) return false;
                    if (row.Value.Outcome == CampaignRecords.DropOutcomeReserved)
                        return row.Value.WinnerSteamId == winnerSteamId;
                }
                ulong headRevision = writer.HeadRevision;
                if (headRevision == 0UL) return false;
                if (!CampaignRecords.TryWrapDrop(current.CampaignId, new CampaignDropReceipt(dropId, ordinal,
                        winnerSteamId, CampaignRecords.DropOutcomeReserved, headRevision, itemId, itemValue),
                        out CampaignRecords entry)) return false;
                return AppendLocked(entry, headRevision);
            }
        }

        /// <summary>
        /// Phase D d-drop3. Records that an unawarded reservation of this winner is released, before the host forgets the
        /// grant. Nothing reserved to this winner is nothing to release (true). A reservation to another winner, or a
        /// collected drop, is refused.
        /// </summary>
        public static bool TryRecordDropRelease(string dropId, ulong winnerSteamId)
        {
            lock (gate)
            {
                if (current == null || writer == null || string.IsNullOrEmpty(dropId)) return false;
                CampaignDropReceipt? row = DropRowLocked(dropId);
                if (row == null || row.Value.Outcome != CampaignRecords.DropOutcomeReserved) return row == null || row.Value.Outcome == CampaignRecords.DropOutcomeReleased;
                if (row.Value.WinnerSteamId != winnerSteamId) return false;
                ulong headRevision = writer.HeadRevision;
                if (headRevision == 0UL) return false;
                if (!CampaignRecords.TryWrapDrop(current.CampaignId, new CampaignDropReceipt(dropId, row.Value.Ordinal,
                        winnerSteamId, CampaignRecords.DropOutcomeReleased, headRevision), out CampaignRecords entry))
                    return false;
                return AppendLocked(entry, headRevision);
            }
        }

        /// <summary>
        /// Records one drop collect before the host applies it. False (nothing applied) when the campaign is not
        /// bound, the drop already has a receipt, or the append fails.
        /// </summary>
        public static bool TryRecordDropCollect(string dropId, uint ordinal, ulong winnerSteamId)
        {
            lock (gate)
            {
                if (current == null || writer == null || string.IsNullOrEmpty(dropId)) return false;
                // Phase D d-drop3: a collect settles a reservation only for its winner; a Collected row refuses a second.
                CampaignDropReceipt? row = DropRowLocked(dropId);
                if (row != null && (row.Value.Outcome == CampaignRecords.DropOutcomeCollected ||
                    (row.Value.Outcome == CampaignRecords.DropOutcomeReserved && row.Value.WinnerSteamId != winnerSteamId)))
                    return false;
                ulong headRevision = writer.HeadRevision;
                if (headRevision == 0UL) return false;
                if (!CampaignRecords.TryWrapDrop(current.CampaignId, new CampaignDropReceipt(dropId, ordinal,
                        winnerSteamId, CampaignRecords.DropOutcomeCollected, headRevision), out CampaignRecords entry))
                    return false;
                return AppendLocked(entry, headRevision);
            }
        }

        /// <summary>
        /// d-wgo7b. Whether a partial receipt can be recorded. Read only: the partial row is new, and the drop's reservation
        /// is Reserved to this winner for this item at the value the remainder leaves (its value less the count taken).
        /// </summary>
        public static bool CanRecordDropPartial(string rowKey, string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int count, int remaining, ulong attempt)
        {
            lock (gate) return PartialReceiptJudgedLocked(rowKey, dropId, ordinal, winnerSteamId, itemId, count, remaining, attempt);
        }

        /// <summary>
        /// d-wgo7b. Records one partial collect: its partial row, keyed by its drop and attempt, then the drop's reservation released. The partial row never makes the drop collected: the collected set, the
        /// tombstones and the claim book's durable ids ignore it. Refused (nothing written) when the check fails.
        /// </summary>
        public static bool TryRecordDropPartial(string rowKey, string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int count, int remaining, ulong attempt)
        {
            lock (gate)
            {
                if (!PartialReceiptJudgedLocked(rowKey, dropId, ordinal, winnerSteamId, itemId, count, remaining, attempt)) return false;
                CampaignDropReceipt? existing = DropRowLocked(rowKey);
                ulong headRevision = 0UL;
                if (existing == null)
                {
                    headRevision = writer.HeadRevision;
                    if (headRevision == 0UL) return false;
                    if (!CampaignRecords.TryWrapDrop(current.CampaignId, new CampaignDropReceipt(rowKey, ordinal, winnerSteamId,
                            CampaignRecords.DropOutcomePartial, headRevision, itemId, count, attempt, remaining), out CampaignRecords partial) ||
                        !AppendLocked(partial, headRevision)) return false;
                }
                // Retry after a successful partial-row append but failed release completes only the missing release step.
                // A retry after both appends succeeded is idempotent and never creates another row.
                CampaignDropReceipt? reservation = DropRowLocked(dropId);
                if (reservation == null) return false;
                if (reservation.Value.Outcome != CampaignRecords.DropOutcomeReserved) return true;
                CampaignDropReceipt reserved = reservation.Value;
                if (reserved.WinnerSteamId != winnerSteamId || reserved.ItemId != itemId ||
                    reserved.ItemValue - count != remaining) return true;
                if (headRevision == 0UL)
                {
                    headRevision = writer.HeadRevision;
                    if (headRevision == 0UL) return false;
                }
                if (!CampaignRecords.TryWrapDrop(current.CampaignId, new CampaignDropReceipt(dropId, reserved.Ordinal, winnerSteamId,
                        CampaignRecords.DropOutcomeReleased, headRevision), out CampaignRecords releasedRow))
                    return false;
                return AppendLocked(releasedRow, headRevision);
            }
        }

        private static bool PartialReceiptJudgedLocked(string rowKey, string dropId, uint ordinal, ulong winnerSteamId, string itemId,
            int count, int remaining, ulong attempt)
        {
            if (current == null || writer == null || string.IsNullOrEmpty(rowKey) || string.IsNullOrEmpty(dropId) || ordinal == 0U ||
                winnerSteamId == 0UL || string.IsNullOrEmpty(itemId) || count <= 0 || remaining <= 0 || attempt == 0UL) return false;
            CampaignDropReceipt? partial = DropRowLocked(rowKey);
            if (partial != null)
                return partial.Value.Outcome == CampaignRecords.DropOutcomePartial && partial.Value.DropId == rowKey &&
                    partial.Value.Ordinal == ordinal && partial.Value.WinnerSteamId == winnerSteamId &&
                    partial.Value.ItemId == itemId && partial.Value.ItemValue == count &&
                    partial.Value.Attempt == attempt && partial.Value.Remaining == remaining;
            CampaignDropReceipt? reserved = DropRowLocked(dropId);
            return reserved != null && reserved.Value.Outcome == CampaignRecords.DropOutcomeReserved &&
                reserved.Value.WinnerSteamId == winnerSteamId && reserved.Value.ItemId == itemId &&
                reserved.Value.ItemValue - count == remaining;
        }

        /// <summary>True when the bound records hold a Collected receipt for the drop, restored or appended.</summary>
        public static bool IsDropCollected(string dropId)
        {
            lock (gate)
            {
                CampaignDropReceipt? row = current == null ? null : DropRowLocked(dropId);
                return row != null && row.Value.Outcome == CampaignRecords.DropOutcomeCollected;
            }
        }

        /// <summary>Records that a part leaves a body. Refused when any row already names the part.</summary>
        /// <summary>
        /// Why the last <see cref="TryRecordCraftRunning"/> refused, for the
        /// caller's log line. Empty after a successful write.
        /// </summary>
        public static string LastCraftRunningRefusal { get; private set; } = string.Empty;

        public static bool TryRecordCraftRunning(ulong jobId, byte[] partDigest, ulong bodyUniqueId)
        {
            lock (gate)
            {
                if (current == null || writer == null)
                {
                    LastCraftRunningRefusal = current == null
                        ? "the campaign records are not bound"
                        : "the campaign records have no writer";
                    return false;
                }
                CampaignCraftEffect? existing = CraftRowLocked(jobId, partDigest);
                if (existing != null)
                {
                    LastCraftRunningRefusal = "this part of this body already has a record (state " +
                        existing.Value.State + " of 1 Running, 2 Applied, 3 Unknown, 4 Abandoned)";
                    return false;
                }
                if (!CampaignRecords.TryWrapCraft(current.CampaignId, new CampaignCraftEffect(jobId, partDigest,
                        bodyUniqueId, CampaignRecords.CraftStateRunning), out CampaignRecords entry))
                {
                    LastCraftRunningRefusal = "the record could not be encoded";
                    return false;
                }
                if (!AppendLocked(entry))
                {
                    LastCraftRunningRefusal = "the record could not be written to the campaign store";
                    return false;
                }
                LastCraftRunningRefusal = string.Empty;
                startedHere.Add(CampaignRecords.CraftKey(new CampaignCraftEffect(jobId, partDigest, bodyUniqueId,
                    CampaignRecords.CraftStateRunning)));
                return true;
            }
        }

        /// <summary>Records that the craft of a moved part started. Only a Running row can move to Applied.</summary>
        public static bool TryRecordCraftApplied(ulong jobId, byte[] partDigest, ulong bodyUniqueId)
        {
            lock (gate)
            {
                CampaignCraftEffect? found = CraftRowLocked(jobId, partDigest);
                if (current == null || writer == null || found == null || found.Value.State != CampaignRecords.CraftStateRunning) return false;
                if (!startedHere.Contains(CampaignRecords.CraftKey(new CampaignCraftEffect(jobId, partDigest, bodyUniqueId,
                        CampaignRecords.CraftStateRunning)))) return false;
                if (!CampaignRecords.TryWrapCraft(current.CampaignId, new CampaignCraftEffect(jobId, partDigest,
                        bodyUniqueId, CampaignRecords.CraftStateApplied), out CampaignRecords entry)) return false;
                return AppendLocked(entry);
            }
        }

        /// <summary>
        /// Records that a part move failed in this process after its Running row was written and the part went back into
        /// its body. Only a Running row this process started can move to Abandoned. A restored Running row reads as Unknown
        /// and is never abandoned or re-run. The row goes once the published head holds it, and then the part can move again.
        /// </summary>
        public static bool TryRecordCraftAbandoned(ulong jobId, byte[] partDigest, ulong bodyUniqueId)
        {
            lock (gate)
            {
                CampaignCraftEffect? found = CraftRowLocked(jobId, partDigest);
                if (current == null || writer == null || found == null) return false;
                if (!(found.Value.State == CampaignRecords.CraftStateRunning)) return false;
                bool startedByThisProcess = startedHere.Contains(CampaignRecords.CraftKey(new CampaignCraftEffect(jobId,
                    partDigest, bodyUniqueId, CampaignRecords.CraftStateRunning)));
                if (!startedByThisProcess) return false;
                if (!CampaignRecords.TryWrapCraft(current.CampaignId, new CampaignCraftEffect(jobId, partDigest,
                        bodyUniqueId, CampaignRecords.CraftStateAbandoned), out CampaignRecords entry)) return false;
                return AppendLocked(entry);
            }
        }

        /// <summary>True when any row names the part (Running reads as Unknown: it is never re-run).</summary>
        public static bool IsCraftRecorded(ulong jobId, byte[] partDigest)
        {
            lock (gate) return current != null && CraftRowLocked(jobId, partDigest) != null;
        }

        /// <summary>
        /// Records a reservation before the host answers the intent. A repeated intent for a row that is still
        /// Reserved succeeds without a write; any other existing row refuses.
        /// </summary>
        public static bool TryRecordPlacementReserved(ulong builderSteamId, ulong operationId)
        {
            lock (gate)
            {
                CampaignBuildPlacement? existing = PlacementRowLocked(builderSteamId, operationId);
                if (existing != null && current != null && existing.Value.State == CampaignRecords.PlacementStateReserved) return true;
                if (current == null || writer == null || existing != null) return false;
                // At most MaximumAwaitingBuildPlacements reservations await an outcome. Settled rows do not count here.
                if (AwaitingPlacementCountLocked() >= CampaignRecords.MaximumAwaitingBuildPlacements) return false;
                if (!CampaignRecords.TryWrapPlacement(current.CampaignId, new CampaignBuildPlacement(builderSteamId,
                        operationId, CampaignRecords.PlacementStateReserved, string.Empty, 0), out CampaignRecords entry))
                    return false;
                return AppendLocked(entry);
            }
        }

        /// <summary>Records a placed building with its canonical object before the host answers it.</summary>
        public static bool TryRecordPlacementPlaced(ulong builderSteamId, ulong operationId, string objectId)
        {
            lock (gate)
            {
                if (current == null || writer == null || !PlacementMayMoveLocked(builderSteamId, operationId)) return false;
                if (!CampaignRecords.TryWrapPlacement(current.CampaignId, new CampaignBuildPlacement(builderSteamId,
                        operationId, CampaignRecords.PlacementStatePlaced, objectId ?? string.Empty, 0),
                        out CampaignRecords entry)) return false;
                return AppendLocked(entry);
            }
        }

        /// <summary>
        /// Records a refused placement with its code before the host answers it. The host decides the refund from
        /// this row: the builder refunds once on the answer.
        /// </summary>
        public static bool TryRecordPlacementRefused(ulong builderSteamId, ulong operationId, ushort code)
        {
            lock (gate)
            {
                if (current == null || writer == null || code == 0 || !PlacementMayMoveLocked(builderSteamId, operationId)) return false;
                if (!CampaignRecords.TryWrapPlacement(current.CampaignId, new CampaignBuildPlacement(builderSteamId,
                        operationId, CampaignRecords.PlacementStateRefused, string.Empty, code),
                        out CampaignRecords entry)) return false;
                return AppendLocked(entry);
            }
        }

        /// <summary>The placement row's state (1 Reserved, 2 Placed, 3 Refused), or 0 when there is no row.</summary>
        public static byte PlacementState(ulong builderSteamId, ulong operationId)
        {
            lock (gate)
            {
                CampaignBuildPlacement row = PlacementRowLocked(builderSteamId, operationId) ??
                    new CampaignBuildPlacement(0UL, 0UL, 0, string.Empty, 0);
                return row.State;
            }
        }

        /// <summary>
        /// Removes settled rows the published head already holds. The overload with a load cut also expires its exact
        /// prior-session Reserved drops; fresh reservations, Running crafts and awaiting placements remain.
        /// </summary>
        public static bool TryPrune(CampaignRecords candidate, CampaignRecords published, out CampaignRecords pruned)
            => TryPrune(candidate, published, Array.Empty<CampaignDropReceipt>(), out pruned);

        /// <summary>
        /// Also drops Reserved rows from the exact load cut. Their offers belong to the prior native drop identity
        /// lifetime; their removal becomes part of this prospective successor while live reservations and unrelated
        /// protective rows remain.
        /// </summary>
        internal static bool TryPrune(CampaignRecords candidate, CampaignRecords published,
            IReadOnlyCollection<CampaignDropReceipt> expiredDropReceipts, out CampaignRecords pruned)
        {
            pruned = null;
            if (candidate == null || published == null || candidate.CampaignId != published.CampaignId ||
                expiredDropReceipts == null) return false;
            // Phase D d-save1b2 (save design 3.5 step 5). A finished receipt goes once the published head holds it. That
            // head's world capture comes after every append it folds in (CompleteCheckpointComposition: the grant tip is
            // read before CaptureNative and rechecked after it), and the collect is applied on the same Unity main thread
            // as its receipt, so the world already lacks the drop. An unpublished row is kept as archival store history;
            // the next load snapshots all carried drop rows as expired for the fresh native drop-identity lifetime.
            // Phase D d-drop3: an in-session reservation is never pruned. A Reserved row in the exact loaded cut expires
            // into this successor; a Collected or Released row goes once the head holds it.
            var drops = new List<CampaignDropReceipt>();
            foreach (CampaignDropReceipt row in candidate.DropReceipts)
            {
                if (row.Outcome == CampaignRecords.DropOutcomeReserved &&
                    CampaignRecords.ContainsExactDropReceipt(expiredDropReceipts, row)) continue;
                if (row.Outcome != CampaignRecords.DropOutcomeReserved && PublishedDropHeld(published, row)) continue;
                drops.Add(row);
            }
            var crafts = new List<CampaignCraftEffect>();
            foreach (CampaignCraftEffect row in candidate.CraftEffects)
            {
                if ((row.State == CampaignRecords.CraftStateApplied || row.State == CampaignRecords.CraftStateAbandoned) &&
                    PublishedCraftApplied(published, row)) continue;
                crafts.Add(row);
            }
            var placements = new List<CampaignBuildPlacement>();
            foreach (CampaignBuildPlacement row in candidate.BuildPlacements)
            {
                if ((row.State == CampaignRecords.PlacementStatePlaced || row.State == CampaignRecords.PlacementStateRefused) &&
                    PublishedPlacementSettled(published, row)) continue;
                placements.Add(row);
            }
            return CampaignRecords.TryCreate(candidate.CampaignId, candidate.Floor, candidate.HasTombstoneTruncation,
                candidate.TombstoneTruncatedBeforeRevision, candidate.Tombstones, candidate.DeathVerdicts,
                candidate.WatermarkDay, candidate.PartialDays, drops, crafts, placements,
                out pruned, out _) && pruned != null;
        }

        private static bool PublishedDropHeld(CampaignRecords published, CampaignDropReceipt row)
        {
            foreach (CampaignDropReceipt held in published.DropReceipts)
                if (held.DropId == row.DropId && held.WinnerSteamId == row.WinnerSteamId &&
                    held.Revision >= row.Revision &&
                    (held.Outcome == row.Outcome ||
                     (row.Outcome == CampaignRecords.DropOutcomeReserved && held.Outcome != CampaignRecords.DropOutcomeReserved)))
                    return true;
            return false;
        }

        private static bool PublishedCraftApplied(CampaignRecords published, CampaignCraftEffect row)
        {
            string key = CampaignRecords.CraftKey(row);
            foreach (CampaignCraftEffect held in published.CraftEffects)
                if (CampaignRecords.CraftKey(held) == key && held.State >= CampaignRecords.CraftStateApplied) return true;
            return false;
        }

        private static bool PublishedPlacementSettled(CampaignRecords published, CampaignBuildPlacement row)
        {
            string key = CampaignRecords.PlacementKey(row);
            foreach (CampaignBuildPlacement held in published.BuildPlacements)
                if (CampaignRecords.PlacementKey(held) == key && held.State >= row.State) return true;
            return false;
        }

        private static CampaignDropReceipt? DropRowLocked(string dropId)
        {
            foreach (CampaignDropReceipt entry in current.DropReceipts)
                if (entry.DropId == dropId && IsCurrentDropReceiptLocked(entry)) return entry;
            return null;
        }

        // A row is current when this process wrote it, or when the loaded cut does not hold its drop id as expired.
        private static bool IsCurrentDropReceiptLocked(CampaignDropReceipt entry) =>
            memoryDropRows.ContainsKey(entry.DropId) || !expiredDropReceipts.ContainsKey(entry.DropId);

        private static CampaignCraftEffect? CraftRowLocked(ulong jobId, byte[] partDigest)
        {
            if (current == null || partDigest == null) return null;
            string key = CampaignRecords.CraftKey(new CampaignCraftEffect(jobId, partDigest, 0UL, 0));
            foreach (CampaignCraftEffect row in current.CraftEffects)
                if (CampaignRecords.CraftKey(row) == key) return row;
            return null;
        }

        private static CampaignBuildPlacement? PlacementRowLocked(ulong builderSteamId, ulong operationId)
        {
            if (current == null) return null;
            string key = CampaignRecords.PlacementKey(new CampaignBuildPlacement(builderSteamId, operationId, 0, string.Empty, 0));
            foreach (CampaignBuildPlacement row in current.BuildPlacements)
                if (CampaignRecords.PlacementKey(row) == key) return row;
            return null;
        }

        // The reservations still awaiting their outcome in the bound records.
        private static int AwaitingPlacementCountLocked()
        {
            int count = 0;
            if (current != null)
                foreach (CampaignBuildPlacement row in current.BuildPlacements)
                    if (row.State == CampaignRecords.PlacementStateReserved) count++;
            return count;
        }

        // A placement may gain its outcome only from no row (a new key) or from Reserved.
        private static bool PlacementMayMoveLocked(ulong builderSteamId, ulong operationId)
        {
            CampaignBuildPlacement? row = PlacementRowLocked(builderSteamId, operationId);
            return row == null || row.Value.State == CampaignRecords.PlacementStateReserved;
        }

        private static bool AppendLocked(CampaignRecords entry, ulong inMemoryDropHeadRevision = 0UL)
        {
            // Q-B2: a pickup record never reaches the store. It is folded in memory (see KeepDropRowInMemoryLocked).
            if (entry.TrySingleEntry(out byte kind, out string key, out _) && kind == 1)
                return KeepDropRowInMemoryLocked(entry, key, inMemoryDropHeadRevision);
            IReadOnlyCollection<CampaignDropReceipt> expired = new List<CampaignDropReceipt>(expiredDropReceipts.Values);
            CampaignRecords folded = null;
            bool appended = writer is ICampaignProtectiveCursorAppender cursorWriter
                ? cursorWriter.TryAppend(entry, expired, appendCursor, out folded)
                : writer != null && writer.TryAppend(entry, expired, out folded);
            if (!appended || folded == null || folded.CampaignId != current.CampaignId) return false;
            // The store's folded records carry no pickup row of this process: put the in-memory rows back.
            if (!TryMergeMemoryDropRowsLocked(folded, out CampaignRecords merged)) return false;
            current = merged;
            return true;
        }

        // Folds one drop row into the bound records without a durable append. It refuses exactly what the store's fold
        // refuses (a collected drop twice, a backward move), and when the writer reports no current head.
        private static bool KeepDropRowInMemoryLocked(CampaignRecords entry, string key,
            ulong admittedHeadRevision)
        {
            if (writer == null) return false;
            // The public drop mutation obtains this exact revision once and uses it both for
            // the receipt and the prospective in-memory fold. Reopening the head here used to
            // repeat the same expensive currentness proof for every pickup.
            ulong head = admittedHeadRevision != 0UL ? admittedHeadRevision : writer.HeadRevision;
            if (head == 0UL) return false;
            ulong nextRevision = head == ulong.MaxValue ? 0UL : head + 1UL;
            if (!TryFoldDropRowLocked(entry, nextRevision, out CampaignRecords folded, out CampaignObligationsFailure failure))
            {
                // Only a full drop list is retried, and only after the oldest settled rows are forgotten.
                if (failure != CampaignObligationsFailure.TooManyRecords || ForgetSettledDropRowsLocked() == 0 ||
                    !TryFoldDropRowLocked(entry, nextRevision, out folded, out _)) return false;
            }
            memoryDropRows[key] = entry.DropReceipts[0];
            memoryDropWrites[key] = ++memoryDropWriteCount;
            current = folded;
            return true;
        }

        private static bool TryFoldDropRowLocked(CampaignRecords entry, ulong nextRevision, out CampaignRecords folded,
            out CampaignObligationsFailure failure)
        {
            // A row this process wrote is never replaceable as an expired row, even when it equals one exactly.
            var expired = new List<CampaignDropReceipt>(expiredDropReceipts.Count);
            foreach (KeyValuePair<string, CampaignDropReceipt> row in expiredDropReceipts)
                if (!memoryDropRows.ContainsKey(row.Key)) expired.Add(row.Value);
            return CampaignRecords.TryFold(current, new[] { entry }, nextRevision, expired, out folded, out failure);
        }

        // The store's folded records with this process's drop rows in place of any row at the same drop id.
        private static bool TryMergeMemoryDropRowsLocked(CampaignRecords folded, out CampaignRecords merged)
        {
            merged = folded;
            if (memoryDropRows.Count == 0) return true;
            while (true)
            {
                var drops = new List<CampaignDropReceipt>(folded.DropReceipts.Count + memoryDropRows.Count);
                foreach (CampaignDropReceipt row in folded.DropReceipts)
                    if (!memoryDropRows.ContainsKey(row.DropId)) drops.Add(row);
                drops.AddRange(memoryDropRows.Values);
                drops.Sort((a, b) => string.CompareOrdinal(a.DropId, b.DropId));
                if (CampaignRecords.TryCreate(folded.CampaignId, folded.Floor, folded.HasTombstoneTruncation,
                        folded.TombstoneTruncatedBeforeRevision, folded.Tombstones, folded.DeathVerdicts,
                        folded.WatermarkDay, folded.PartialDays, drops, folded.CraftEffects, folded.BuildPlacements,
                        out merged, out CampaignObligationsFailure failure) && merged != null) return true;
                if (failure != CampaignObligationsFailure.TooManyRecords || ForgetSettledDropRowsLocked() == 0)
                {
                    merged = null;
                    return false;
                }
            }
        }

        // Forgets the least recently written settled in-memory drop rows (Collected, Released, Partial) when the drop list is full. Drop ids
        // are unique within a world, so a forgotten row can only matter to a replayed request, and then the failure is a
        // duplicate, never a lost item. Reserved rows are open and stay. Returns how many rows were forgotten.
        private static int ForgetSettledDropRowsLocked()
        {
            var settled = new List<CampaignDropReceipt>();
            foreach (CampaignDropReceipt row in memoryDropRows.Values)
                if (row.Outcome != CampaignRecords.DropOutcomeReserved) settled.Add(row);
            if (settled.Count == 0 || current == null) return 0;
            settled.Sort((a, b) => memoryDropWrites[a.DropId].CompareTo(memoryDropWrites[b.DropId]));
            int count = Math.Min(settled.Count, SettledDropRowsForgottenAtTheBound);
            var gone = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++) gone.Add(settled[i].DropId);
            var kept = new List<CampaignDropReceipt>(current.DropReceipts.Count);
            foreach (CampaignDropReceipt row in current.DropReceipts)
                if (!gone.Contains(row.DropId)) kept.Add(row);
            if (!CampaignRecords.TryCreate(current.CampaignId, current.Floor, current.HasTombstoneTruncation,
                    current.TombstoneTruncatedBeforeRevision, current.Tombstones, current.DeathVerdicts,
                    current.WatermarkDay, current.PartialDays, kept, current.CraftEffects, current.BuildPlacements,
                    out CampaignRecords smaller, out _) || smaller == null) return 0;
            current = smaller;
            foreach (string id in gone)
            {
                memoryDropRows.Remove(id);
                memoryDropWrites.Remove(id);
            }
            return count;
        }
    }
}
