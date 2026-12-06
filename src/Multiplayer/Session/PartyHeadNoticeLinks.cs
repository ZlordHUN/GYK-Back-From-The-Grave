using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a receiver makes of a head notice's previous-revision link.</summary>
    internal enum PartyHeadNoticeLinkVerdict : byte
    {
        /// <summary>The link does not name an earlier revision of this head.</summary>
        Refused = 0,

        /// <summary>The host sent this recipient no earlier notice.</summary>
        FirstNotice = 1,

        /// <summary>The link names the head this receiver already holds.</summary>
        Contiguous = 2,

        /// <summary>
        /// The link names a head this receiver does not hold, so a notice was
        /// missed. The receiver records it; recovery stays the checkpoint path.
        /// </summary>
        Gap = 3
    }

    /// <summary>
    /// Host side, one record per admitted recipient: the head revision the host
    /// last sent to that recipient and the link that notice carried. A record
    /// belongs to one pending receiver admission. A re-admitted actor gets a fresh
    /// record, so its first notice links to zero. The caller releases a record when
    /// its admission is retired and clears all of them with the readiness state.
    /// The link is what this recipient was sent, never the head another recipient
    /// was sent.
    /// </summary>
    internal sealed class PartyHeadNoticeLinks
    {
        private sealed class Record
        {
            internal object Admission;
            internal ulong SentRevision;
            internal ulong SentLink;
        }

        private readonly Dictionary<ulong, Record> records =
            new Dictionary<ulong, Record>();

        /// <summary>How many recipients hold a record.</summary>
        internal int Count => records.Count;

        /// <summary>
        /// The link for a notice of <paramref name="revision"/> to this recipient,
        /// judged without changing anything. A first notice links to zero. A newer
        /// revision links to the revision last sent to this recipient. A retry of
        /// the revision already sent reuses its link, so its bytes do not change.
        /// An older revision than the last one sent is refused.
        /// </summary>
        internal bool TryPrepare(ulong actor, object admission, ulong revision,
            out ulong link)
        {
            link = 0UL;
            if (actor == 0UL || admission == null || revision == 0UL)
                return false;
            if (!records.TryGetValue(actor, out Record record) ||
                !ReferenceEquals(record.Admission, admission))
                return true;
            if (record.SentRevision == revision)
            {
                link = record.SentLink;
                return true;
            }
            if (record.SentRevision > revision)
                return false;
            link = record.SentRevision;
            return true;
        }

        /// <summary>
        /// Record that the notice of <paramref name="revision"/> with
        /// <paramref name="link"/> was sent to this recipient. The link must be the
        /// one <see cref="TryPrepare"/> gives for the same inputs, or nothing changes.
        /// </summary>
        internal bool NoteSent(ulong actor, object admission, ulong revision, ulong link)
        {
            if (!TryPrepare(actor, admission, revision, out ulong expected) ||
                expected != link)
                return false;
            if (!records.TryGetValue(actor, out Record record) ||
                !ReferenceEquals(record.Admission, admission))
            {
                record = new Record { Admission = admission };
                records[actor] = record;
            }
            record.SentRevision = revision;
            record.SentLink = link;
            return true;
        }

        /// <summary>
        /// Drop this recipient's record. A null admission drops whatever record the
        /// actor holds; otherwise only a record of that same admission is dropped.
        /// </summary>
        internal void Release(ulong actor, object admission)
        {
            if (!records.TryGetValue(actor, out Record record))
                return;
            if (admission == null || ReferenceEquals(record.Admission, admission))
                records.Remove(actor);
        }

        /// <summary>Drop every record: a new readiness, session or lobby.</summary>
        internal void Clear() => records.Clear();

        /// <summary>
        /// Receiver side: judge a notice's link against the applied head this
        /// receiver holds. The codec has already refused a link at or above the
        /// revision; this check repeats that so the verdict is safe on its own.
        /// </summary>
        internal static PartyHeadNoticeLinkVerdict Judge(ulong revision, ulong previousRevision,
            ulong appliedRevision)
        {
            if (revision == 0UL || previousRevision >= revision)
                return PartyHeadNoticeLinkVerdict.Refused;
            if (previousRevision == 0UL)
                return PartyHeadNoticeLinkVerdict.FirstNotice;
            return previousRevision == appliedRevision
                ? PartyHeadNoticeLinkVerdict.Contiguous
                : PartyHeadNoticeLinkVerdict.Gap;
        }
    }
}
