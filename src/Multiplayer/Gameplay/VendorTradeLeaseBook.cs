using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's book of who may trade with one NPC vendor at a time
    /// (owner decision 77). A vendor is a station for the lease table: its
    /// key is the vendor object's unique ID, and the holder is the actor
    /// incarnation (Steam ID, session generation, admission generation) that
    /// opened the trade window.
    /// </summary>
    /// <remarks>
    /// Only the table's own entry points are used here, so the lease rules
    /// (busy, stale holder, expiry, peer release, epoch) are the reviewed
    /// ones in <see cref="WorkstationLeaseTable"/>. A closed trade window
    /// ends its lease with <see cref="WorkstationReleaseReason.Completed"/>,
    /// which keeps no late-completion grace: a vendor trade has no later
    /// completion to honour. The composition holds the book, registers the
    /// route, and ends a departed peer's leases in its peer records.
    /// The book also holds the session's <see cref="Sales"/>: the sales the
    /// host decided under these leases. A sale is decided only for the
    /// lease's own holder, so the lease is the sale's exclusive right.
    /// </remarks>
    internal sealed class VendorTradeLeaseBook
    {
        private readonly WorkstationLeaseTable table;
        private readonly List<WorkstationLeaseRelease> sink = new List<WorkstationLeaseRelease>();

        internal VendorTradeLeaseBook(ulong sessionEpoch)
        {
            table = new WorkstationLeaseTable(sessionEpoch);
            Sales = new VendorSaleBook(sessionEpoch);
        }

        /// <summary>
        /// The session's book on the sales the host decided. A restored
        /// campaign brings its receipts (see <see cref="VendorSaleReceipt"/>).
        /// </summary>
        internal VendorSaleBook Sales { get; }

        internal ulong SessionEpoch => table.SessionEpoch;

        /// <summary>Vendors with a stored lease, including lapsed ones not swept yet.</summary>
        internal int LiveLeaseCount => table.LiveLeaseCount;

        /// <summary>Grace records kept after a lease ended. A closed trade window keeps none.</summary>
        internal int ReleasedRecordCount => table.ReleasedRecordCount;

        /// <summary>
        /// Grant the vendor to <paramref name="holder"/>, or keep the grant it
        /// already has. Any other member gets <see cref="WorkstationLeaseOutcome.Busy"/>.
        /// </summary>
        internal WorkstationLeaseOutcome Open(
            ulong epoch,
            long vendorUniqueId,
            WorkstationHolder holder,
            float now,
            out uint revision)
        {
            return table.TryAcquire(epoch, vendorUniqueId, holder, now, out revision);
        }

        /// <summary>Heartbeat while the trade window stays open.</summary>
        internal WorkstationLeaseOutcome Renew(
            ulong epoch,
            long vendorUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            return table.TryRenew(epoch, vendorUniqueId, holder, revision, now);
        }

        /// <summary>The holder's trade window closed. Only the exact lifetime ends.</summary>
        internal WorkstationLeaseOutcome Close(
            ulong epoch,
            long vendorUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            return table.TryRelease(epoch, vendorUniqueId, holder, revision, WorkstationReleaseReason.Completed, now);
        }

        /// <summary>Ends every lease whose deadline has passed. Returns how many ended.</summary>
        internal int ExpireDue(float now)
        {
            sink.Clear();
            return table.ExpireDue(now, sink);
        }

        /// <summary>A departed peer's leases end, whatever their incarnation. Returns how many ended.</summary>
        internal int ReleasePeer(ulong actorSteamId, float now)
        {
            // The payer's session is over, so the witnesses of its pending sales are gone with it.
            // A sale it did deliver is already committed and keeps its outcome.
            Sales.RefundPayer(actorSteamId, VendorSaleRefundReason.PayerLeft, now);
            sink.Clear();
            return table.ReleasePeer(actorSteamId, now, sink);
        }

        /// <summary>A table-wide boundary (scene change, world load) ends every lease.</summary>
        internal bool ReleaseAll(WorkstationReleaseReason reason)
        {
            Sales.RefundAll(VendorSaleRefundReason.SessionEnded);
            sink.Clear();
            return table.ReleaseAll(reason, sink);
        }

        /// <summary>True only while this exact incarnation holds this exact lifetime.</summary>
        internal bool IsHeldBy(
            ulong epoch,
            long vendorUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            return table.IsHeldBy(epoch, vendorUniqueId, holder, revision, now);
        }

        /// <summary>Who holds the vendor now, for a busy notice. A lapsed lease has no holder.</summary>
        internal bool TryGetHolder(long vendorUniqueId, float now, out WorkstationHolder holder, out uint revision)
        {
            return table.TryGetHolder(vendorUniqueId, now, out holder, out revision);
        }
    }

    /// <summary>Where one host-decided vendor sale stands.</summary>
    internal enum VendorSaleState : byte
    {
        /// <summary>
        /// The host decided this exact sale and the payer may still run its one
        /// native commit. Nothing is owed yet: neither the stock nor the payment
        /// stands, and no bag may be credited for it.
        /// </summary>
        Reserved = 1,

        /// <summary>
        /// The purchased bag reached the payer's inventory and the host
        /// published that. The stock and payment outcome stands and the bag is
        /// covered once.
        /// </summary>
        Committed = 2,

        /// <summary>Not delivered. Nothing is owed, and this serial is never granted again.</summary>
        Refunded = 3
    }

    /// <summary>Why a reservation ended without a delivery.</summary>
    internal enum VendorSaleRefundReason : byte
    {
        None = 0,

        /// <summary>The payer reported that it will not run the native commit for its grant.</summary>
        Cancelled = 1,

        /// <summary>No insertion witness reached the host within the reservation's lifetime.</summary>
        TimedOut = 2,

        /// <summary>The payer left the session.</summary>
        PayerLeft = 3,

        /// <summary>The session or the world ended.</summary>
        SessionEnded = 4
    }

    /// <summary>The host's answer to a request to decide one sale.</summary>
    internal enum VendorSaleDecision : byte
    {
        /// <summary>Nothing changed: a bad request, a refunded serial, or a book that is full.</summary>
        Refused = 0,

        /// <summary>A new reservation stands under the payer's lease.</summary>
        Granted = 1,

        /// <summary>The same payer asked again for the same reserved sale. The reservation is unchanged.</summary>
        Replayed = 2,

        /// <summary>The serial already names a reservation for another offer, vendor or lease.</summary>
        Conflict = 3
    }

    /// <summary>The host's answer to a request to refund one reservation.</summary>
    internal enum VendorSaleRefundOutcome : byte
    {
        /// <summary>No reservation of this payer has the serial.</summary>
        NotReserved = 0,
        Refunded = 1,
        AlreadyRefunded = 2,

        /// <summary>The sale was delivered; its outcome stands and cannot be refunded.</summary>
        AlreadyCommitted = 3
    }

    /// <summary>Bounded shapes of a sale the host accepts. Every bound is refused, never truncated.</summary>
    internal static class VendorSaleRules
    {
        /// <summary>
        /// The first serial a sale may use. A sale's witness id is the text
        /// "payer Steam ID:serial", the same shape as a drop id, and a drop
        /// serial counts from one up. Sales and drops therefore never share an
        /// id for any world that hands out fewer than two billion drops.
        /// </summary>
        internal const uint SaleSerialFloor = 0x80000000U;

        /// <summary>Every record a session's book keeps, refunded ones included. A full book refuses new sales.</summary>
        internal const int MaximumSales = 4096;

        /// <summary>Reservations one payer may have waiting for their insertion witness.</summary>
        internal const int MaximumReservedPerPayer = 8;

        /// <summary>
        /// How long the host keeps a reservation that no insertion witness
        /// reached. The payer runs its native commit within one lease interval
        /// of its request, and its witness travels with the next inventory
        /// report, so a witness always has time to arrive before this passes.
        /// </summary>
        internal const float ReservationSeconds = 60f;

        internal const int MaximumItemIdBytes = 64;
        internal const int DigestHexBytes = 64;

        internal static bool IsSaleSerial(uint serial) => serial >= SaleSerialFloor;

        /// <summary>1 to 64 printable ASCII characters without a space, which covers every native item id.</summary>
        internal static bool IsItemId(string itemId)
        {
            if (string.IsNullOrEmpty(itemId) || itemId.Length > MaximumItemIdBytes)
                return false;
            foreach (char c in itemId)
                if (c < 0x21 || c > 0x7E)
                    return false;
            return true;
        }

        internal static bool IsDigest(string digest)
        {
            if (digest == null || digest.Length != DigestHexBytes)
                return false;
            foreach (char c in digest)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex)
                    return false;
            }
            return true;
        }

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>The witness id of one payer's sale, or null for a payer or serial a sale cannot have.</summary>
        internal static string FormatWitnessId(ulong actorSteamId, uint serial)
        {
            if (actorSteamId == 0UL || !IsSaleSerial(serial))
                return null;
            return actorSteamId.ToString(CultureInfo.InvariantCulture) + ":" +
                serial.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Reads a sale's witness id. False for anything that is not exactly the
        /// canonical text of a payer and a sale serial, a drop id included.
        /// </summary>
        internal static bool TryParseWitnessId(string witnessId, out ulong actorSteamId, out uint serial)
        {
            actorSteamId = 0UL;
            serial = 0U;
            if (string.IsNullOrEmpty(witnessId))
                return false;
            int colon = witnessId.IndexOf(':');
            return colon > 0 && colon < witnessId.Length - 1 &&
                ulong.TryParse(witnessId.Substring(0, colon), NumberStyles.None,
                    CultureInfo.InvariantCulture, out actorSteamId) && actorSteamId != 0UL &&
                uint.TryParse(witnessId.Substring(colon + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out serial) && IsSaleSerial(serial) &&
                string.Equals(witnessId, FormatWitnessId(actorSteamId, serial), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The exact sale a member asks the host to decide: the digest of the
    /// offer fingerprint it froze (both offers, both balances and the native
    /// total), the payment, and the one purchased bag a later credit may name.
    /// The wire builds it from bounded fields; nothing here reads the game.
    /// </summary>
    internal sealed class VendorSaleOffer
    {
        internal string Digest;
        /// <summary>The payer's money moves by this amount and the vendor's till by its negation.</summary>
        internal float Total;

        /// <summary>The one purchased bag a credit may name, or empty when the offer credits no bag.</summary>
        internal string PurchasedItemId = string.Empty;

        /// <summary>True when a later bag credit may be tied to this sale.</summary>
        internal bool CreditsBag => PurchasedItemId.Length != 0;

        internal bool IsValid => VendorSaleRules.IsDigest(Digest) && VendorSaleRules.IsFinite(Total) &&
            (PurchasedItemId == null || PurchasedItemId.Length == 0 || VendorSaleRules.IsItemId(PurchasedItemId));

        /// <summary>Another request is the same sale only when every field is equal.</summary>
        internal bool SameContent(VendorSaleOffer other) =>
            other != null && string.Equals(Digest, other.Digest, StringComparison.Ordinal) &&
            BitConverter.ToInt32(BitConverter.GetBytes(Total), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(other.Total), 0) &&
            string.Equals(PurchasedItemId ?? string.Empty, other.PurchasedItemId ?? string.Empty,
                StringComparison.Ordinal);

        /// <summary>The SHA-256 of an offer fingerprint, as 64 lower-case hex characters.</summary>
        internal static string DigestOf(string fingerprint)
        {
            if (string.IsNullOrEmpty(fingerprint))
                return null;
            byte[] hash;
            using (SHA256 sha = SHA256.Create())
                hash = sha.ComputeHash(Encoding.UTF8.GetBytes(fingerprint));
            var text = new StringBuilder(VendorSaleRules.DigestHexBytes);
            for (int i = 0; i < hash.Length; i++)
                text.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }
    }

    /// <summary>
    /// One sale the host decided. The lease revision belongs to the session
    /// that decided it; a receipt restores every other field. A record is
    /// never mutated into another sale: its state only moves forward, from
    /// Reserved to Committed or Refunded. Every move changes the state, so a
    /// claim, which names the state it was taken in, goes stale with the move.
    /// </summary>
    internal sealed class VendorSaleRecord
    {
        internal string Key;
        internal ulong ActorSteamId;
        internal long VendorId;
        internal uint LeaseRevision;
        internal uint Serial;
        internal VendorSaleOffer Offer = new VendorSaleOffer();
        internal VendorSaleState State;
        internal VendorSaleRefundReason RefundReason;
        internal float DecidedAt;
        internal float SettledAt;

        /// <summary>
        /// The book whose session issued this sale's credit. Null for a
        /// committed receipt another session restored: that bag was covered
        /// there, and the next session's baseline holds it.
        /// </summary>
        internal VendorSaleBook CreditedBy;
    }

    /// <summary>
    /// The host's permission to publish one purchased bag's credit. It names
    /// the record and the state the credit was decided in, so a refund or a
    /// later publication makes it stale.
    /// </summary>
    internal sealed class VendorSaleClaim
    {
        // Read by the book alone, when it checks the claim; no other code acts on them.
        internal readonly VendorSaleBook Book;
        internal readonly VendorSaleRecord Record;
        internal readonly VendorSaleState StateAtClaim;

        internal VendorSaleClaim(VendorSaleBook book, VendorSaleRecord record)
        {
            Book = book;
            Record = record;
            StateAtClaim = record.State;
        }

        /// <summary>True when publishing this claim commits the sale, so this session owes its one credit.</summary>
        internal bool Commits => StateAtClaim == VendorSaleState.Reserved;

        internal bool IsCurrent => Book != null && Book.IsClaimCurrent(this);
    }

    /// <summary>
    /// The host's book of the sales it decided under the vendor leases
    /// (Phase A, nested inventory item 6). The host owns it. A sale is keyed by
    /// the authenticated payer and the serial the payer drew once, so one
    /// player's sale can never be another's, and the same serial cannot buy
    /// twice: a repeated request for a reserved sale is answered from the
    /// record and a refunded one is refused for good.
    /// <para>
    /// A reservation records the stock and payment outcome the host authorized,
    /// and nothing else: no native stock, till or purse is written here. It
    /// becomes <see cref="VendorSaleState.Committed"/> only when the payer's
    /// insertion witness for that exact bag is published with its credit, and
    /// that publication is the sale's single credit. A reservation that is not
    /// delivered is refunded: by the payer's report, by its lifetime, or when
    /// the payer leaves.
    /// </para>
    /// </summary>
    internal sealed class VendorSaleBook
    {
        private readonly Dictionary<string, VendorSaleRecord> records =
            new Dictionary<string, VendorSaleRecord>(StringComparer.Ordinal);

        internal VendorSaleBook(ulong sessionEpoch)
        {
            SessionEpoch = sessionEpoch;
        }

        internal ulong SessionEpoch { get; }

        /// <summary>Every record, all states included.</summary>
        internal int Count => records.Count;

        /// <summary>Reservations still waiting for their insertion witness.</summary>
        internal int ReservedCount
        {
            get
            {
                int count = 0;
                foreach (VendorSaleRecord record in records.Values)
                    if (record.State == VendorSaleState.Reserved)
                        count++;
                return count;
            }
        }

        /// <summary>
        /// Decide one sale for the authenticated payer under the lease the
        /// caller already renewed. An offer that credits no bag is granted
        /// without a record: there is nothing to tie a credit to. A sale that
        /// credits a bag reserves its stock and payment outcome.
        /// </summary>
        internal VendorSaleDecision Decide(
            ulong epoch,
            ulong actorSteamId,
            long vendorId,
            uint leaseRevision,
            VendorSaleOffer offer,
            uint serial,
            float now,
            out VendorSaleRecord record)
        {
            record = null;
            ExpireDue(now);
            if (epoch != SessionEpoch || actorSteamId == 0UL || vendorId <= 0L ||
                !WorkstationLeasePolicy.IsGrantableRevision(leaseRevision) || offer == null ||
                !offer.IsValid || !VendorSaleRules.IsSaleSerial(serial) ||
                !VendorSaleRules.IsFinite(now))
                return VendorSaleDecision.Refused;

            string key = VendorSaleRules.FormatWitnessId(actorSteamId, serial);
            if (!offer.CreditsBag)
                return VendorSaleDecision.Granted;
            if (records.TryGetValue(key, out VendorSaleRecord existing))
            {
                if (!existing.Offer.SameContent(offer) || existing.VendorId != vendorId ||
                    existing.LeaseRevision != leaseRevision)
                    return existing.State == VendorSaleState.Refunded
                        ? VendorSaleDecision.Refused
                        : VendorSaleDecision.Conflict;
                if (existing.State != VendorSaleState.Reserved)
                    return VendorSaleDecision.Refused;
                record = existing;
                return VendorSaleDecision.Replayed;
            }

            if (records.Count >= VendorSaleRules.MaximumSales || ReservedFor(actorSteamId) >= VendorSaleRules.MaximumReservedPerPayer)
                return VendorSaleDecision.Refused;
            record = new VendorSaleRecord
            {
                Key = key,
                ActorSteamId = actorSteamId,
                VendorId = vendorId,
                LeaseRevision = leaseRevision,
                Serial = serial,
                Offer = offer,
                State = VendorSaleState.Reserved,
                DecidedAt = now
            };
            records.Add(key, record);
            return VendorSaleDecision.Granted;
        }

        /// <summary>
        /// Refund one reservation of the payer. A delivered sale keeps its
        /// outcome, and a sale of another payer is never touched.
        /// </summary>
        internal VendorSaleRefundOutcome Refund(
            ulong actorSteamId, uint serial, VendorSaleRefundReason reason, float now)
        {
            string key = VendorSaleRules.FormatWitnessId(actorSteamId, serial);
            if (key == null || !records.TryGetValue(key, out VendorSaleRecord record))
                return VendorSaleRefundOutcome.NotReserved;
            if (record.State == VendorSaleState.Committed)
                return VendorSaleRefundOutcome.AlreadyCommitted;
            if (record.State == VendorSaleState.Refunded)
                return VendorSaleRefundOutcome.AlreadyRefunded;
            RefundRecord(record, reason, now);
            return VendorSaleRefundOutcome.Refunded;
        }

        /// <summary>Refund every reservation the payer still has. Returns how many ended.</summary>
        internal int RefundPayer(ulong actorSteamId, VendorSaleRefundReason reason, float now)
        {
            int count = 0;
            foreach (VendorSaleRecord record in records.Values)
                if (record.ActorSteamId == actorSteamId && record.State == VendorSaleState.Reserved)
                {
                    RefundRecord(record, reason, now);
                    count++;
                }
            return count;
        }

        /// <summary>Refund every reservation in the book. Returns how many ended.</summary>
        internal int RefundAll(VendorSaleRefundReason reason)
        {
            int count = 0;
            foreach (VendorSaleRecord record in records.Values)
                if (record.State == VendorSaleState.Reserved)
                {
                    RefundRecord(record, reason, record.DecidedAt);
                    count++;
                }
            return count;
        }

        /// <summary>Refund every reservation past its lifetime. Returns how many ended.</summary>
        internal int ExpireDue(float now)
        {
            if (!VendorSaleRules.IsFinite(now))
                return 0;
            int count = 0;
            foreach (VendorSaleRecord record in records.Values)
                if (record.State == VendorSaleState.Reserved &&
                    now - record.DecidedAt >= VendorSaleRules.ReservationSeconds)
                {
                    RefundRecord(record, VendorSaleRefundReason.TimedOut, now);
                    count++;
                }
            return count;
        }

        /// <summary>
        /// The claim a bag credit for this payer's witness may be published
        /// under. The witness id must be this payer's own sale, the bag must be
        /// the one purchased bag, and the sale must not have been refunded. A
        /// claim on a committed sale re-answers a witness whose acknowledgement
        /// was lost; it commits nothing and adds no credit.
        /// </summary>
        internal bool TryGetCreditClaim(
            ulong actorSteamId, string witnessId, string itemId, int value, float now, out VendorSaleClaim claim)
        {
            claim = null;
            // A reservation past its lifetime is refunded before it can be read.
            if (VendorSaleRules.IsFinite(now) && now > 0f)
                ExpireDue(now);
            if (!VendorSaleRules.TryParseWitnessId(witnessId, out ulong owner, out uint serial) ||
                owner != actorSteamId ||
                !records.TryGetValue(witnessId, out VendorSaleRecord record) ||
                (record.State != VendorSaleState.Reserved && record.State != VendorSaleState.Committed) ||
                value != 1 || string.IsNullOrEmpty(itemId) ||
                !string.Equals(record.Offer.PurchasedItemId, itemId, StringComparison.Ordinal))
                return false;
            claim = new VendorSaleClaim(this, record);
            return true;
        }

        /// <summary>True while the claim's sale is still in the state the claim was taken in.</summary>
        internal bool IsClaimCurrent(VendorSaleClaim claim)
        {
            if (claim == null || claim.Book != this)
                return false;
            return records.TryGetValue(claim.Record.Key, out VendorSaleRecord current) &&
                ReferenceEquals(current, claim.Record) && current.State == claim.StateAtClaim;
        }

        /// <summary>
        /// Publish a claim: a reserved sale becomes committed with this book as
        /// the session that credited it. False, changing nothing, for a stale claim.
        /// </summary>
        internal bool TryCommit(VendorSaleClaim claim, float now)
        {
            if (!IsClaimCurrent(claim) || !VendorSaleRules.IsFinite(now))
                return false;
            if (claim.StateAtClaim == VendorSaleState.Reserved)
            {
                claim.Record.State = VendorSaleState.Committed;
                claim.Record.SettledAt = now;
                claim.Record.CreditedBy = this;
            }
            return true;
        }

        /// <summary>
        /// What the decided sales did to one vendor. Only committed sales
        /// count: the till moved by their payments and the stock lost their
        /// bags. A reservation changes nothing until it is delivered.
        /// </summary>
        internal bool TryGetVendorEffect(long vendorId, out float tillDelta, out int purchasedBags,
            out int reservedBags, out int refundedBags)
        {
            tillDelta = 0f;
            purchasedBags = 0;
            reservedBags = 0;
            refundedBags = 0;
            foreach (VendorSaleRecord record in records.Values)
            {
                if (record.VendorId != vendorId)
                    continue;
                switch (record.State)
                {
                    case VendorSaleState.Committed:
                        // Binary-compatible order: the same sales give the same sum on every host.
                        tillDelta += -record.Offer.Total;
                        purchasedBags++;
                        break;
                    case VendorSaleState.Reserved:
                        reservedBags++;
                        break;
                    case VendorSaleState.Refunded:
                        refundedBags++;
                        break;
                }
            }
            return true;
        }

        /// <summary>Try to read one record, for a diagnostic or a test.</summary>
        internal bool TryGetRecord(ulong actorSteamId, uint serial, out VendorSaleRecord record) =>
            records.TryGetValue(VendorSaleRules.FormatWitnessId(actorSteamId, serial) ?? string.Empty, out record) &&
            record != null;

        /// <summary>Every record as a receipt, in canonical order, for the campaign's durable records.</summary>
        internal List<VendorSaleReceipt> ExportReceipts()
        {
            var receipts = new List<VendorSaleReceipt>(records.Count);
            foreach (VendorSaleRecord record in records.Values)
                receipts.Add(new VendorSaleReceipt(record.ActorSteamId, record.Serial, record.VendorId,
                    record.Offer.Digest, record.Offer.Total, record.Offer.PurchasedItemId, record.State,
                    record.RefundReason));
            receipts.Sort(VendorSaleReceiptCodec.Compare);
            return receipts;
        }

        /// <summary>
        /// Bring back the receipts a restored campaign holds. A receipt that is
        /// already in the book is left as it is, so a restore never repeats or
        /// undoes a result. A restored reservation waited in a session that is
        /// over, so its lifetime starts again at <paramref name="now"/>: the
        /// witness of a sale the payer did deliver can still commit it. Returns
        /// how many receipts were added.
        /// </summary>
        internal int Restore(IReadOnlyList<VendorSaleReceipt> receipts, float now)
        {
            if (receipts == null)
                return 0;
            int added = 0;
            for (int i = 0; i < receipts.Count && records.Count < VendorSaleRules.MaximumSales; i++)
            {
                VendorSaleReceipt receipt = receipts[i];
                if (!receipt.IsValid || records.ContainsKey(receipt.WitnessId))
                    continue;
                var offer = new VendorSaleOffer
                {
                    Digest = receipt.Digest,
                    Total = receipt.Total,
                    PurchasedItemId = receipt.PurchasedItemId
                };
                records.Add(receipt.WitnessId, new VendorSaleRecord
                {
                    Key = receipt.WitnessId,
                    ActorSteamId = receipt.ActorSteamId,
                    VendorId = receipt.VendorId,
                    Serial = receipt.Serial,
                    Offer = offer,
                    State = receipt.State,
                    RefundReason = receipt.RefundReason,
                    DecidedAt = now,
                    SettledAt = receipt.State == VendorSaleState.Committed ? now : 0f,
                    // A lease revision and a crediting session belong to the session that decided the sale.
                    LeaseRevision = 0U,
                    CreditedBy = null
                });
                added++;
            }
            return added;
        }

        private int ReservedFor(ulong actorSteamId)
        {
            int count = 0;
            foreach (VendorSaleRecord record in records.Values)
                if (record.ActorSteamId == actorSteamId && record.State == VendorSaleState.Reserved)
                    count++;
            return count;
        }

        private static void RefundRecord(VendorSaleRecord record, VendorSaleRefundReason reason, float now)
        {
            record.State = VendorSaleState.Refunded;
            record.RefundReason = reason;
            record.SettledAt = now;
        }
    }

    /// <summary>
    /// One decided sale as the campaign keeps it across sessions: the payer,
    /// the serial, the vendor, the exact offer's digest and payment, the
    /// purchased bag, and where the sale stands. The lease revision and the
    /// session that issued a credit are not part of it: both belong to one
    /// session of the host.
    /// </summary>
    internal readonly struct VendorSaleReceipt
    {
        internal VendorSaleReceipt(
            ulong actorSteamId, uint serial, long vendorId, string digest, float total, string purchasedItemId,
            VendorSaleState state, VendorSaleRefundReason refundReason)
        {
            ActorSteamId = actorSteamId;
            Serial = serial;
            VendorId = vendorId;
            Digest = digest ?? string.Empty;
            Total = total;
            PurchasedItemId = purchasedItemId ?? string.Empty;
            State = state;
            RefundReason = refundReason;
        }

        internal ulong ActorSteamId { get; }
        internal uint Serial { get; }
        internal long VendorId { get; }
        internal string Digest { get; }
        internal float Total { get; }
        internal string PurchasedItemId { get; }
        internal VendorSaleState State { get; }
        internal VendorSaleRefundReason RefundReason { get; }

        internal string WitnessId => VendorSaleRules.FormatWitnessId(ActorSteamId, Serial);

        /// <summary>Every field in a shape the book accepts, and a reason only on a refunded sale.</summary>
        internal bool IsValid =>
            VendorSaleRules.IsSaleSerial(Serial) && VendorId > 0L && VendorSaleRules.IsDigest(Digest) &&
            VendorSaleRules.IsFinite(Total) && VendorSaleRules.IsItemId(PurchasedItemId) &&
            (State == VendorSaleState.Reserved || State == VendorSaleState.Committed ||
             State == VendorSaleState.Refunded) &&
            (State == VendorSaleState.Refunded
                ? RefundReason != VendorSaleRefundReason.None
                : RefundReason == VendorSaleRefundReason.None);
    }

    internal enum VendorSaleReceiptFailure : byte
    {
        None = 0,
        Malformed,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidRecord,
        NonCanonical,
        TooManyRecords,
        TooManyBytes
    }

    /// <summary>
    /// The receipts of one session's sale book as one bounded, checksummed
    /// block: "GKVS", the version (1), the count (4 bytes, little endian), the
    /// records in canonical order, then the SHA-256 of everything before it.
    /// A record is the payer (8), the serial (4), the vendor (8), the payment
    /// (4, the float's bits), the state (1), the refund reason (1), the digest
    /// (32) and the purchased item id (1 byte length, then the ASCII text).
    /// Decoding refuses a duplicate, a record out of order, a bad digest or a
    /// state with no reason, so a reader sees exactly what was written.
    /// </summary>
    internal static class VendorSaleReceiptCodec
    {
        internal const byte Version = 1;
        internal const int MaximumEncodedBytes = 1024 * 1024;
        internal const int FixedRecordBytes = 8 + 4 + 8 + 4 + 1 + 1 + 32 + 1;

        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'V', (byte)'S' };

        internal static int Compare(VendorSaleReceipt left, VendorSaleReceipt right)
        {
            if (left.ActorSteamId != right.ActorSteamId)
                return left.ActorSteamId < right.ActorSteamId ? -1 : 1;
            return left.Serial != right.Serial ? (left.Serial < right.Serial ? -1 : 1) : 0;
        }

        internal static bool TryEncode(IReadOnlyList<VendorSaleReceipt> receipts, out byte[] encoded)
        {
            encoded = null;
            if (!BitConverter.IsLittleEndian || receipts == null ||
                receipts.Count > VendorSaleRules.MaximumSales)
                return false;
            var body = new byte[4 + 1 + 4];
            body[0] = Magic[0];
            body[1] = Magic[1];
            body[2] = Magic[2];
            body[3] = Magic[3];
            body[4] = Version;
            WriteUInt32(body, 5, (uint)receipts.Count);
            using (var stream = new MemoryStream())
            {
                stream.Write(body, 0, body.Length);
                for (int i = 0; i < receipts.Count; i++)
                {
                    VendorSaleReceipt receipt = receipts[i];
                    if (!receipt.IsValid || i > 0 && Compare(receipts[i - 1], receipt) >= 0)
                        return false;
                    var row = new byte[FixedRecordBytes + receipt.PurchasedItemId.Length];
                    int at = 0;
                    at += WriteUInt64(row, at, receipt.ActorSteamId);
                    at += WriteUInt32(row, at, receipt.Serial);
                    at += WriteUInt64(row, at, (ulong)receipt.VendorId);
                    at += WriteUInt32(row, at, BitConverter.ToUInt32(BitConverter.GetBytes(receipt.Total), 0));
                    row[at++] = (byte)receipt.State;
                    row[at++] = (byte)receipt.RefundReason;
                    at += WriteHex(row, at, receipt.Digest);
                    row[at++] = (byte)receipt.PurchasedItemId.Length;
                    Encoding.ASCII.GetBytes(receipt.PurchasedItemId, 0, receipt.PurchasedItemId.Length, row, at);
                    stream.Write(row, 0, row.Length);
                }
                if (stream.Length + 32 > MaximumEncodedBytes)
                    return false;
                byte[] plain = stream.ToArray();
                byte[] hash;
                using (SHA256 sha = SHA256.Create())
                    hash = sha.ComputeHash(plain);
                encoded = new byte[plain.Length + hash.Length];
                Buffer.BlockCopy(plain, 0, encoded, 0, plain.Length);
                Buffer.BlockCopy(hash, 0, encoded, plain.Length, hash.Length);
                return true;
            }
        }

        internal static bool TryDecode(byte[] encoded, out List<VendorSaleReceipt> receipts,
            out VendorSaleReceiptFailure failure)
        {
            receipts = null;
            failure = VendorSaleReceiptFailure.Malformed;
            if (!BitConverter.IsLittleEndian)
                return false;
            if (encoded != null && encoded.Length > MaximumEncodedBytes)
            {
                failure = VendorSaleReceiptFailure.TooManyBytes;
                return false;
            }
            if (encoded == null || encoded.Length < 4 + 1 + 4 + 32)
                return false;
            if (encoded[0] != Magic[0] || encoded[1] != Magic[1] || encoded[2] != Magic[2] || encoded[3] != Magic[3])
                return false;
            failure = VendorSaleReceiptFailure.UnsupportedVersion;
            if (encoded[4] != Version)
                return false;
            failure = VendorSaleReceiptFailure.InvalidChecksum;
            int plainLength = encoded.Length - 32;
            byte[] expected;
            using (SHA256 sha = SHA256.Create())
                expected = sha.ComputeHash(encoded, 0, plainLength);
            for (int i = 0; i < 32; i++)
                if (expected[i] != encoded[plainLength + i])
                    return false;
            failure = VendorSaleReceiptFailure.Malformed;
            uint count = ReadUInt32(encoded, 5);
            if (count > VendorSaleRules.MaximumSales)
            {
                failure = VendorSaleReceiptFailure.TooManyRecords;
                return false;
            }
            var result = new List<VendorSaleReceipt>((int)count);
            int at = 9;
            for (uint i = 0; i < count; i++)
            {
                if (at + FixedRecordBytes > plainLength)
                    return false;
                ulong actorSteamId = ReadUInt64(encoded, at);
                at += 8;
                uint serial = ReadUInt32(encoded, at);
                at += 4;
                ulong vendor = ReadUInt64(encoded, at);
                at += 8;
                float total = BitConverter.ToSingle(BitConverter.GetBytes(ReadUInt32(encoded, at)), 0);
                at += 4;
                byte state = encoded[at++];
                byte reason = encoded[at++];
                string digest = ReadHex(encoded, at);
                at += 32;
                int idLength = encoded[at++];
                if (idLength == 0 || at + idLength > plainLength)
                    return false;
                string itemId = Encoding.ASCII.GetString(encoded, at, idLength);
                at += idLength;
                if (vendor > (ulong)long.MaxValue)
                    return false;
                var receipt = new VendorSaleReceipt(actorSteamId, serial, (long)vendor, digest, total, itemId,
                    (VendorSaleState)state, (VendorSaleRefundReason)reason);
                failure = VendorSaleReceiptFailure.InvalidRecord;
                if (!receipt.IsValid)
                    return false;
                failure = VendorSaleReceiptFailure.NonCanonical;
                if (result.Count > 0 && Compare(result[result.Count - 1], receipt) >= 0)
                    return false;
                result.Add(receipt);
            }
            if (at != plainLength)
            {
                failure = VendorSaleReceiptFailure.Malformed;
                return false;
            }
            failure = VendorSaleReceiptFailure.None;
            receipts = result;
            return true;
        }

        private static int WriteUInt32(byte[] target, int at, uint value)
        {
            for (int i = 0; i < 4; i++)
                target[at + i] = (byte)(value >> (8 * i));
            return 4;
        }

        private static int WriteUInt64(byte[] target, int at, ulong value)
        {
            for (int i = 0; i < 8; i++)
                target[at + i] = (byte)(value >> (8 * i));
            return 8;
        }

        private static int WriteHex(byte[] target, int at, string hex)
        {
            for (int i = 0; i < hex.Length; i += 2)
                target[at + (i >> 1)] = (byte)(HexValue(hex[i]) * 16 + HexValue(hex[i + 1]));
            return hex.Length >> 1;
        }

        private static int HexValue(char c) => c <= '9' ? c - '0' : c - 'a' + 10;

        private static uint ReadUInt32(byte[] source, int at)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++)
                value |= (uint)source[at + i] << (8 * i);
            return value;
        }

        private static ulong ReadUInt64(byte[] source, int at)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)source[at + i] << (8 * i);
            return value;
        }

        private static string ReadHex(byte[] source, int at)
        {
            var text = new StringBuilder(VendorSaleRules.DigestHexBytes);
            for (int i = 0; i < 32; i++)
                text.Append(source[at + i].ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }
    }

    /// <summary>
    /// Where the host's nested-chest custody finds the live sale book before it
    /// credits a purchased bag. Production installs the resolver beside the
    /// vendor host seams; a suite installs its own. With none installed no
    /// purchased bag is ever credited.
    /// </summary>
    internal static class VendorSaleCreditSource
    {
        private static Func<VendorSaleBook> resolver;
        private static Func<float> clockSeconds;

        /// <summary>The live book, or null when there is none or its resolver throws.</summary>
        internal static VendorSaleBook Current
        {
            get
            {
                Func<VendorSaleBook> read = resolver;
                try
                {
                    return read?.Invoke();
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>The host clock the live book is kept on, or zero when none is installed.</summary>
        internal static float Now
        {
            get
            {
                Func<float> read = clockSeconds;
                try
                {
                    return read?.Invoke() ?? 0f;
                }
                catch (Exception)
                {
                    return 0f;
                }
            }
        }

        /// <summary>Installs the resolver and the clock together: a book is always read on its own clock.</summary>
        internal static void Install(Func<VendorSaleBook> value, Func<float> clock)
        {
            resolver = value;
            clockSeconds = clock;
        }
    }
}
