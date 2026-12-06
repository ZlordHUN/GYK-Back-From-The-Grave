using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>What one settlement granted: the amount for the opener and the rows the host's own window shows.</summary>
    internal sealed class TavernSettlementReceipt
    {
        public static readonly string[] NoRows = new string[0];

        public TavernSettlementReceipt(float amount, string[] labels, string[] values)
        {
            Amount = amount;
            Labels = labels ?? NoRows;
            Values = values ?? NoRows;
        }

        /// <summary>The amount granted to the opener, finite and not negative.</summary>
        public float Amount { get; }

        /// <summary>Row labels of the host's window, in order. Empty when the answer came from a record.</summary>
        public string[] Labels { get; }

        /// <summary>Row values of the host's window, one per label.</summary>
        public string[] Values { get; }
    }

    /// <summary>
    /// The campaign part of a tavern settlement, run once on the host's copy (notes FG). The host's live
    /// implementation runs the cashbox's or the barmen's campaign work and returns what it granted. The
    /// implementation writes no member's purse: the opener's game credits its own purse from the grant.
    /// </summary>
    internal interface ITavernSettlementEffects
    {
        /// <summary>
        /// Runs the campaign part of one settlement. It checks the target and every precondition before it
        /// writes anything, and returns false with nothing changed when the settlement cannot run. On true it
        /// returns the receipt, whose amount is finite and not negative.
        /// </summary>
        bool TrySettle(byte kind, long targetUniqueId, string eventId, out TavernSettlementReceipt receipt);
    }

    /// <summary>
    /// Extra host-side proof required for a member's event report. The implementation checks the canonical barman object and
    /// consumes a session witness recorded from an authenticated, host-applied event craft completion.
    /// </summary>
    internal interface ITavernEventReportWitness
    {
        bool TryAuthorizeEventReport(TavernSettlementBook book, ulong epoch, ulong actorSteamId,
            long targetUniqueId, string eventId, float now, long expectedCraftStationUniqueId, ulong expectedOperationId);
    }

    /// <summary>The only event reports the reviewed tavern crafts can produce.</summary>
    internal static class TavernEventReportPolicy
    {
        internal static bool IsSupportedEventId(string eventId) => TryGetCraftId(eventId, out string _);

        internal static bool IsReviewedAutomaticCraft(string craftId, bool isAutomatic) =>
            isAutomatic && TryGetEventId(craftId, out string _);

        internal static bool TryGetCraftId(string eventId, out string craftId)
        {
            craftId = null;
            switch (eventId)
            {
                case "alcofest": craftId = "players_tavern_builddesk::tavern_alcofest"; return true;
                case "rat_race": craftId = "players_tavern_builddesk::tavern_rat_race"; return true;
                case "sharmel_song": craftId = "players_tavern_builddesk::tavern_sharmel_song"; return true;
                case "stand_up": craftId = "players_tavern_builddesk::tavern_stand_up"; return true;
                default: return false;
            }
        }

        internal static bool TryGetEventId(string craftId, out string eventId)
        {
            eventId = null;
            switch (craftId)
            {
                case "players_tavern_builddesk::tavern_alcofest": eventId = "alcofest"; return true;
                case "players_tavern_builddesk::tavern_rat_race": eventId = "rat_race"; return true;
                case "players_tavern_builddesk::tavern_sharmel_song": eventId = "sharmel_song"; return true;
                case "players_tavern_builddesk::tavern_stand_up": eventId = "stand_up"; return true;
                default: return false;
            }
        }
    }

    /// <summary>
    /// The one settle path of tavern.settlement:v1, shared by the wire handler and the host's own window.
    /// A resend is answered from the record. Otherwise the lease is taken, the campaign part runs once, and the
    /// answer is recorded. A failed campaign part gives the lease back, so a refused settlement leaves no lease behind.
    /// </summary>
    internal static class TavernSettlementAuthority
    {
        /// <summary>Settles one window. False, with nothing applied, when the target is busy, unknown or invalid.</summary>
        internal static bool TrySettle(
            TavernSettlementBook book,
            ITavernSettlementEffects effects,
            ulong epoch,
            WorkstationHolder holder,
            byte kind,
            long targetUniqueId,
            string eventId,
            ulong nonce,
            float now,
            out uint revision,
            out TavernSettlementReceipt receipt,
            bool requireEventReportWitness = false,
            long expectedCraftStationUniqueId = 0L,
            ulong expectedOperationId = 0UL,
            TavernSettlementReceiptNamespace receiptNamespace = TavernSettlementReceiptNamespace.TypedRequest)
        {
            revision = 0U;
            receipt = null;
            if (book == null || effects == null || !TavernSettlementWire.IsSettlementKind(kind) || targetUniqueId <= 0L ||
                (receiptNamespace != TavernSettlementReceiptNamespace.TypedRequest &&
                 receiptNamespace != TavernSettlementReceiptNamespace.NativeEventGraph))
                return false;
            if (kind == TavernSettlementWire.EventReportKind && !TavernSettlementWire.IsWireEventId(eventId))
                return false;

            // A resend of a settled window is answered from its record: nothing runs again.
            if (book.TryGetRecord(holder.ActorSteamId, targetUniqueId, nonce, out TavernSettlementBook.Settled settled,
                    receiptNamespace))
            {
                revision = settled.Revision;
                receipt = new TavernSettlementReceipt(settled.Amount, null, null);
                return true;
            }

            // A holder that already holds the target has an open window, so a new one is busy.
            if (book.Open(epoch, targetUniqueId, holder, now, out uint granted) != WorkstationLeaseOutcome.Granted)
                return false;

            // A member's event report needs a one-use host witness from its completed event craft. The host's own native
            // report path does not set this flag: it already ran the event locally.
            if (requireEventReportWitness &&
                (kind != TavernSettlementWire.EventReportKind ||
                 !(effects is ITavernEventReportWitness witness) ||
                 !witness.TryAuthorizeEventReport(book, epoch, holder.ActorSteamId, targetUniqueId,
                     eventId ?? string.Empty, now, expectedCraftStationUniqueId, expectedOperationId)))
            {
                book.Close(epoch, targetUniqueId, holder, granted, now);
                return false;
            }

            if (!effects.TrySettle(kind, targetUniqueId, eventId ?? string.Empty, out TavernSettlementReceipt ran) ||
                ran == null || !IsGrantable(ran.Amount))
            {
                book.Close(epoch, targetUniqueId, holder, granted, now);
                return false;
            }

            if (!book.TryRecord(holder.ActorSteamId, targetUniqueId, nonce,
                    new TavernSettlementBook.Settled(granted, ran.Amount), receiptNamespace))
            {
                book.Close(epoch, targetUniqueId, holder, granted, now);
                return false;
            }

            revision = granted;
            receipt = ran;
            return true;
        }

        internal static bool IsGrantable(float amount)
        {
            return !float.IsNaN(amount) && !float.IsInfinity(amount) && amount >= 0f;
        }
    }
}
