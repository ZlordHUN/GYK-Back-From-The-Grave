using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What the owner guard decided about one host-delivered party receipt.</summary>
    public enum PartyReceiptOwnerVerdict : byte
    {
        /// <summary>The receipt may not be taken; the member's state stays as it is.</summary>
        Refused = 0,

        /// <summary>The receipt may be kept as party metadata.</summary>
        Accepted = 1,

        /// <summary>
        /// The member already holds exactly this receipt, byte for byte; there is
        /// nothing to take. Only a view built from a held receipt can say so.
        /// </summary>
        Duplicate = 2
    }

    /// <summary>Why the owner guard refused a receipt.</summary>
    public enum PartyReceiptOwnerRefusal : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The member's view, identities or noticed head are missing or inconsistent.</summary>
        InvalidInput = 1,

        /// <summary>The bytes are not exactly one canonical receipt.</summary>
        MalformedReceipt = 2,

        /// <summary>The receipt belongs to another campaign than the member's.</summary>
        ForeignCampaign = 3,

        /// <summary>The receipt names another saved host than the session host.</summary>
        ForeignHost = 4,

        /// <summary>The member is not part of the party the receipt describes.</summary>
        NotInRoster = 5,

        /// <summary>The receipt is addressed to another player than the member.</summary>
        ForeignActor = 6,

        /// <summary>The receipt's head is lower than the member's current head.</summary>
        LowerHead = 7,

        /// <summary>The receipt has the member's head revision but another head digest.</summary>
        HeadConflict = 8,

        /// <summary>A newer head was noticed and the receipt is not exactly that head.</summary>
        NoticedHeadNotCovered = 9,

        /// <summary>The member's view has no record of its own, so nothing can be compared.</summary>
        OwnRecordUnknown = 10,

        /// <summary>The receipt carries an older character revision of the member's own record.</summary>
        OwnRecordOlder = 11,

        /// <summary>The receipt carries another record at the member's own character revision.</summary>
        OwnRecordConflict = 12
    }

    /// <summary>
    /// What one member already holds of the party: the campaign, the head it has
    /// applied and the active records it knows, its own included. It is an
    /// immutable copy. It can be built from a canonical receipt the member holds
    /// or from the exact values of its lane. Only a view built from a held
    /// receipt knows that receipt's bytes, so only such a view can find a
    /// delivery to be a duplicate; a values view never does, because two
    /// receipts with the same head and records can still differ in their
    /// removal snapshot or retained-table digest.
    /// </summary>
    public sealed class PartyReceiptOwnerView
    {
        private readonly byte[] headDigest;
        private readonly byte[] receiptChecksum;
        private readonly PartyCheckpointMember[] records;

        private PartyReceiptOwnerView(Guid campaignId, ulong headRevision,
            byte[] ownedHeadDigest, byte[] ownedReceiptChecksum,
            PartyCheckpointMember[] ownedRecords)
        {
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headDigest = ownedHeadDigest;
            receiptChecksum = ownedReceiptChecksum;
            records = ownedRecords;
        }

        /// <summary>The campaign the member's head belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The head revision the member has applied. Never zero.</summary>
        public ulong HeadRevision { get; }

        /// <summary>How many active records the member knows.</summary>
        public int RecordCount => records.Length;

        /// <summary>A copy of the applied head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>One record the member knows, found by its owner.</summary>
        public bool TryGetRecord(ulong steamId, out PartyCheckpointMember record)
        {
            for (int index = 0; index < records.Length; index++)
                if (records[index].SteamId == steamId)
                {
                    record = records[index];
                    return true;
                }
            record = null;
            return false;
        }

        /// <summary>
        /// Whether the receipt's checksum equals the receipt this view was built
        /// from. False when the view was built from values and has no receipt.
        /// </summary>
        internal bool IsSameReceiptChecksum(byte[] checksum)
        {
            return receiptChecksum != null &&
                PartyCheckpointLoad.SameBytes(receiptChecksum, checksum);
        }

        /// <summary>
        /// Build a view from exact values. The records are copied; they must be
        /// one to four distinct owners.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong headRevision,
            byte[] headDigestBytes, IList<PartyCheckpointMember> knownRecords,
            out PartyReceiptOwnerView view)
        {
            view = null;
            if (campaignId == Guid.Empty || headRevision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(headDigestBytes))
                return false;

            int count;
            try { count = knownRecords == null ? 0 : knownRecords.Count; }
            catch (Exception) { return false; }
            if (!PartyCheckpointLoadPolicy.IsValidActiveCount(count)) return false;

            var copy = new PartyCheckpointMember[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = knownRecords[index];
                    if (copy[index] == null) return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            Array.Sort(copy, PartyCheckpointMember.Compare);
            for (int index = 1; index < copy.Length; index++)
                if (copy[index].SteamId == copy[index - 1].SteamId) return false;

            view = new PartyReceiptOwnerView(campaignId, headRevision,
                (byte[])headDigestBytes.Clone(), null, copy);
            return true;
        }

        /// <summary>Build a view from the canonical receipt the member holds.</summary>
        public static bool TryFromReceipt(PartyCheckpointLoadReceipt receipt,
            out PartyReceiptOwnerView view)
        {
            view = null;
            if (receipt == null) return false;
            var copy = new PartyCheckpointMember[receipt.ActiveCount];
            for (int index = 0; index < copy.Length; index++)
                copy[index] = receipt.GetActive(index);
            view = new PartyReceiptOwnerView(receipt.CampaignId, receipt.HeadRevision,
                receipt.CopyHeadDigest(), receipt.CopyDigest(), copy);
            return true;
        }
    }

    /// <summary>
    /// The guard's answer. A refusal names exactly one reason and carries no
    /// records. An accepted receipt carries the parsed receipt, whether the
    /// member's own record advanced, and the other members' records that differ
    /// from what the member knew; those are carried as metadata and are never
    /// installed on the member's machine.
    /// </summary>
    public sealed class PartyReceiptOwnerJudgement
    {
        private readonly PartyCheckpointMember[] carried;

        private PartyReceiptOwnerJudgement(PartyReceiptOwnerVerdict verdict,
            PartyReceiptOwnerRefusal refusal, PartyCheckpointLoadReceipt receipt,
            bool ownRecordAdvanced, PartyCheckpointMember[] ownedCarried)
        {
            Verdict = verdict;
            Refusal = refusal;
            Receipt = receipt;
            OwnRecordAdvanced = ownRecordAdvanced;
            carried = ownedCarried;
        }

        /// <summary>The decision.</summary>
        public PartyReceiptOwnerVerdict Verdict { get; }

        /// <summary>The reason, or None when the receipt was accepted or a duplicate.</summary>
        public PartyReceiptOwnerRefusal Refusal { get; }

        /// <summary>
        /// The parsed receipt; null when the bytes did not parse or the input was
        /// invalid. A refused judgement still names what was parsed, for
        /// diagnostics only: take a receipt only from an accepted judgement.
        /// </summary>
        public PartyCheckpointLoadReceipt Receipt { get; }

        /// <summary>Whether the receipt carries a higher character revision of the member's own record.</summary>
        public bool OwnRecordAdvanced { get; }

        /// <summary>Whether the receipt may be kept.</summary>
        public bool IsAccepted => Verdict == PartyReceiptOwnerVerdict.Accepted;

        /// <summary>How many other members' records are new or changed.</summary>
        public int CarriedCount => carried.Length;

        /// <summary>One other member's new or changed record, in ascending owner order.</summary>
        public PartyCheckpointMember GetCarried(int index)
        {
            if (index < 0 || index >= carried.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return carried[index];
        }

        /// <summary>A copy of the carried records, ascending by owner.</summary>
        public PartyCheckpointMember[] CopyCarried()
        {
            return (PartyCheckpointMember[])carried.Clone();
        }

        internal static PartyReceiptOwnerJudgement Refuse(
            PartyReceiptOwnerRefusal refusal, PartyCheckpointLoadReceipt receipt)
        {
            return new PartyReceiptOwnerJudgement(PartyReceiptOwnerVerdict.Refused,
                refusal, receipt, false, new PartyCheckpointMember[0]);
        }

        internal static PartyReceiptOwnerJudgement Duplicate(
            PartyCheckpointLoadReceipt receipt)
        {
            return new PartyReceiptOwnerJudgement(PartyReceiptOwnerVerdict.Duplicate,
                PartyReceiptOwnerRefusal.None, receipt, false,
                new PartyCheckpointMember[0]);
        }

        internal static PartyReceiptOwnerJudgement Accept(
            PartyCheckpointLoadReceipt receipt, bool ownRecordAdvanced,
            PartyCheckpointMember[] ownedCarried)
        {
            return new PartyReceiptOwnerJudgement(PartyReceiptOwnerVerdict.Accepted,
                PartyReceiptOwnerRefusal.None, receipt, ownRecordAdvanced, ownedCarried);
        }
    }

    /// <summary>
    /// The portable owner guard for a host-delivered canonical party receipt.
    ///
    /// A host can describe the whole party in one receipt, but each character
    /// record belongs to its owner. The guard decides whether one member may keep
    /// such a receipt as party metadata, and it only ever says yes for the
    /// member's own delivery:
    ///
    /// - the receipt is addressed to this member, names this session's host and
    ///   belongs to this member's campaign, and the member is in its roster;
    /// - its head is not lower than the member's head, and at the same revision
    ///   it is the same head;
    /// - when a newer head was noticed, the receipt is exactly that head;
    /// - the member's own record is never older than the one the member holds
    ///   and never another record at the same character revision.
    ///
    /// Every other member's record is only ever carried: the guard reports which
    /// ones are new or changed and installs nothing. It decides on exact values
    /// the caller already authenticated, reads no clock, writes no log and
    /// touches no game state.
    /// </summary>
    public static class PartyReceiptOwnerGuard
    {
        /// <summary>
        /// Judge receipt bytes. <paramref name="noticedRevision"/> is zero when no
        /// newer head was noticed; otherwise it and <paramref name="noticedDigest"/>
        /// name the exact head the receipt has to be.
        /// </summary>
        public static PartyReceiptOwnerJudgement Judge(byte[] receiptBytes,
            PartyReceiptOwnerView current, ulong localActor, ulong sessionHost,
            ulong noticedRevision, byte[] noticedDigest)
        {
            if (!IsValidContext(current, localActor, sessionHost, noticedRevision,
                    noticedDigest))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.InvalidInput, null);
            if (!PartyCheckpointLoadReceipt.TryParse(receiptBytes,
                    out PartyCheckpointLoadReceipt receipt))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.MalformedReceipt, null);
            return JudgeParsed(receipt, current, localActor, sessionHost,
                noticedRevision, noticedDigest);
        }

        /// <summary>Judge an already parsed canonical receipt; the rules are the same.</summary>
        public static PartyReceiptOwnerJudgement Judge(
            PartyCheckpointLoadReceipt receipt, PartyReceiptOwnerView current,
            ulong localActor, ulong sessionHost, ulong noticedRevision,
            byte[] noticedDigest)
        {
            if (!IsValidContext(current, localActor, sessionHost, noticedRevision,
                    noticedDigest))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.InvalidInput, null);
            if (receipt == null)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.MalformedReceipt, null);
            return JudgeParsed(receipt, current, localActor, sessionHost,
                noticedRevision, noticedDigest);
        }

        private static bool IsValidContext(PartyReceiptOwnerView current,
            ulong localActor, ulong sessionHost, ulong noticedRevision,
            byte[] noticedDigest)
        {
            if (current == null || localActor == 0UL || sessionHost == 0UL ||
                localActor == sessionHost)
                return false;
            if (noticedRevision == 0UL) return noticedDigest == null;
            return PartyCheckpointLoadPolicy.IsValidDigest(noticedDigest);
        }

        private static PartyReceiptOwnerJudgement JudgeParsed(
            PartyCheckpointLoadReceipt receipt, PartyReceiptOwnerView current,
            ulong localActor, ulong sessionHost, ulong noticedRevision,
            byte[] noticedDigest)
        {
            if (receipt.CampaignId != current.CampaignId)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.ForeignCampaign, receipt);
            if (receipt.HostSteamId != sessionHost)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.ForeignHost, receipt);
            if (!receipt.TryGetActive(localActor, out PartyCheckpointMember ownRecord) ||
                !receipt.TryGetActive(sessionHost, out _))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.NotInRoster, receipt);
            if (receipt.LocalActor != localActor)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.ForeignActor, receipt);

            if (receipt.HeadRevision < current.HeadRevision)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.LowerHead, receipt);
            bool sameHead = receipt.HeadRevision == current.HeadRevision;
            if (sameHead && !PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(),
                    current.CopyHeadDigest()))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.HeadConflict, receipt);

            if (noticedRevision != 0UL &&
                (receipt.HeadRevision != noticedRevision ||
                 !PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(), noticedDigest)))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.NoticedHeadNotCovered, receipt);

            if (!current.TryGetRecord(localActor, out PartyCheckpointMember knownOwn))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.OwnRecordUnknown, receipt);
            if (ownRecord.CharacterRevision < knownOwn.CharacterRevision)
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.OwnRecordOlder, receipt);
            bool ownAdvanced = ownRecord.CharacterRevision > knownOwn.CharacterRevision;
            if (!ownAdvanced && !SameRecord(ownRecord, knownOwn))
                return PartyReceiptOwnerJudgement.Refuse(
                    PartyReceiptOwnerRefusal.OwnRecordConflict, receipt);

            // Every other member's record, the host's included, is only carried.
            var carried = new List<PartyCheckpointMember>(receipt.ActiveCount);
            for (int index = 0; index < receipt.ActiveCount; index++)
            {
                PartyCheckpointMember entry = receipt.GetActive(index);
                if (entry.SteamId == localActor) continue;
                if (current.TryGetRecord(entry.SteamId, out PartyCheckpointMember known) &&
                    SameRecord(entry, known))
                    continue;
                carried.Add(entry);
            }

            // A duplicate is the exact receipt the member holds. A view without
            // a held receipt cannot prove that, so its equal-looking delivery is
            // accepted instead; taking equal content twice changes nothing.
            if (sameHead && !ownAdvanced && carried.Count == 0 &&
                current.RecordCount == receipt.ActiveCount &&
                current.IsSameReceiptChecksum(receipt.CopyDigest()))
                return PartyReceiptOwnerJudgement.Duplicate(receipt);

            return PartyReceiptOwnerJudgement.Accept(receipt, ownAdvanced,
                carried.ToArray());
        }

        private static bool SameRecord(PartyCheckpointMember left,
            PartyCheckpointMember right)
        {
            return left.SteamId == right.SteamId &&
                left.CharacterRevision == right.CharacterRevision &&
                PartyCheckpointLoad.SameBytes(left.CopyDigest(), right.CopyDigest());
        }
    }
}
