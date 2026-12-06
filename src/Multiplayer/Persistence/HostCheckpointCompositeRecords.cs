using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The bodies one record round collected, frozen at the moment it hands over to the
    /// coordinator: for each asked member the revision it was asked to answer for and the
    /// exact body it uploaded, under the round, session and parent head they are bound to.
    /// It lives for one coordinator request.
    /// </summary>
    internal sealed class HostCheckpointRoundBodies
    {
        private readonly Dictionary<ulong, Entry> entries;

        private HostCheckpointRoundBodies(Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead, Dictionary<ulong, Entry> ownedEntries)
        {
            RoundId = roundId;
            SessionId = sessionId;
            ParentHead = parentHead;
            entries = ownedEntries;
        }

        internal Guid RoundId { get; }
        internal Guid SessionId { get; }
        internal CampaignRevisionReference ParentHead { get; }
        internal int Count => entries.Count;

        internal bool TryGet(ulong memberSteamId, out ulong expectedRevision, out byte[] body)
        {
            expectedRevision = 0UL;
            body = null;
            if (!entries.TryGetValue(memberSteamId, out Entry entry)) return false;
            expectedRevision = entry.ExpectedRevision;
            body = (byte[])entry.Body.Clone();
            return true;
        }

        internal static HostCheckpointRoundBodies Create(Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead,
            IDictionary<ulong, HostCheckpointUploadedBody> uploads)
        {
            var copy = new Dictionary<ulong, Entry>(uploads.Count);
            foreach (KeyValuePair<ulong, HostCheckpointUploadedBody> upload in uploads)
                copy.Add(upload.Key, new Entry(upload.Value.ExpectedRevision, upload.Value.CopyBody()));
            return new HostCheckpointRoundBodies(roundId, sessionId, parentHead, copy);
        }

        private sealed class Entry
        {
            internal readonly ulong ExpectedRevision;
            internal readonly byte[] Body;

            internal Entry(ulong expectedRevision, byte[] body)
            {
                ExpectedRevision = expectedRevision;
                Body = body;
            }
        }
    }

    /// <summary>
    /// The record seam of a checkpoint of more than the host. The host's own record is the
    /// host producer's, unchanged (the same seam a roster of one uses). A client's record is
    /// the host's framing of the body that client uploaded under the open round:
    /// <list type="number">
    /// <item>the round's bodies must be bound to this very session, parent head, member and
    /// revision (the parent's plus one), or the record is refused as stale;</item>
    /// <item>the host frames the exact body as the newcomer path does: the grant receipts the
    /// member already received are carried from the record the verified parent holds for it,
    /// the artifact section is empty and bound to the body's digest, and the framing is a
    /// version-2 capsule unless the exact parent carries owner history, in which case its
    /// immutable history is carried in a version-3 capsule. The host authors nothing: the content is the
    /// client's, framing only gives it a revision. Receipts the body holds natively are
    /// derived only from the grant tip the coordinator read for this attempt, never from
    /// a second read, and a request that carries no such tip frames nothing;</item>
    /// <item>the framed record goes through the typed character admission (the owner check and
    /// the canonical re-serialization of the body) before the coordinator sees it, so a body
    /// that is not that member's own, not canonical or not format 18 fails the Records stage
    /// naming the member.</item>
    /// </list>
    /// With the multi-member switch off, or with no round bound, no client's record can be
    /// produced; the host's still can.
    /// </summary>
    internal sealed class HostCheckpointCompositeRecords : IHostCheckpointMemberRecords
    {
        private readonly object sync = new object();
        private readonly IHostCheckpointMemberRecords hostRecords;
        private readonly ICompleteCheckpointCharacterAdmission admission;
        private HostCheckpointRoundBodies bound;

        internal HostCheckpointCompositeRecords(IHostCheckpointMemberRecords hostMemberRecords,
            ICompleteCheckpointCharacterAdmission characterAdmission)
        {
            if (hostMemberRecords == null) throw new ArgumentNullException(nameof(hostMemberRecords));
            if (characterAdmission == null) throw new ArgumentNullException(nameof(characterAdmission));
            hostRecords = hostMemberRecords;
            admission = characterAdmission;
        }

        /// <summary>True while a round has bound its bodies for one coordinator request.</summary>
        internal bool IsBound
        {
            get { lock (sync) return bound != null; }
        }

        /// <summary>
        /// Binds the collected bodies until the returned scope is disposed. Only the round
        /// does this, around its one coordinator request.
        /// </summary>
        internal IDisposable Bind(HostCheckpointRoundBodies bodies)
        {
            lock (sync) bound = bodies;
            return new Unbinder(this, bodies);
        }

        public bool TryPrepare(HostCheckpointMemberQuery query, out byte[] encodedRecord,
            out string refusal)
        {
            encodedRecord = null;
            refusal = "the member's record could not be prepared";
            HostCheckpointCensus census = query?.Context?.Census;
            if (census == null || query.ExpectedRevision == 0UL) return false;

            // The host's own record is captured from the live character in this process.
            if (query.ActorSteamId == census.HostSteamId)
                return hostRecords.TryPrepare(query, out encodedRecord, out refusal);

            ulong member = query.ActorSteamId;
            string label = "member " + member.ToString(CultureInfo.InvariantCulture);
            if (!HostCheckpointMultiMember.IsEnabled)
            {
                refusal = "a checkpoint of more than the host is not available";
                return false;
            }
            HostCheckpointRoundBodies bodies;
            lock (sync) bodies = bound;
            if (bodies == null)
            {
                refusal = "no record round is open, so " + label + "'s record has no carrier";
                return false;
            }

            // The body must be current under this very request: the round, the session, the
            // parent head and the revision are the coordinator's own.
            if (bodies.SessionId != census.AcceptedSessionId)
            {
                refusal = "the collected bodies are for another session";
                return false;
            }
            if (query.Context.ParentHead == null || !bodies.ParentHead.Equals(query.Context.ParentHead))
            {
                refusal = "the collected bodies are for another parent head";
                return false;
            }
            if (!bodies.TryGet(member, out ulong revision, out byte[] body))
            {
                refusal = "no body was collected for " + label;
                return false;
            }
            if (query.ParentRecord == null || query.ParentRecord.Revision == ulong.MaxValue ||
                revision != query.ExpectedRevision ||
                query.ExpectedRevision != query.ParentRecord.Revision + 1UL)
            {
                refusal = label + "'s body is not exactly one revision up";
                return false;
            }
            byte[] parentCapsule = query.CopyParentRecord();
            if (parentCapsule == null)
            {
                refusal = "the parent's record for " + label +
                    " could not be proven, so its receipts cannot be carried";
                return false;
            }

            // Frame it as the newcomer path frames a re-recorded member.
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(body);
            if (!HostCheckpointCarriedSidecars.TryBuild(parentCapsule, member, revision, digest,
                    out CampaignCharacterCapsuleGrantReceipts receipts,
                    out CampaignCharacterArtifactProjectionSection artifacts, out string carried))
            {
                refusal = label + ": " + carried;
                return false;
            }
            // A client holds no ledger: its delivered receipts are the native
            // receipt ids in the body this round collected. Extend the carried rows
            // only with rows derived from the one grant tip this attempt reads for
            // its parent head, at this exact target revision; an unreadable body or a
            // ledger that names none of its receipts keeps the carried rows. A request
            // with no attempt tip, or one for another head, never frames a client.
            CampaignGrantTip attemptTip = query.Context.GrantTip;
            if (attemptTip == null || attemptTip.Ledger == null || attemptTip.ParentHead == null ||
                !attemptTip.ParentHead.Equals(query.Context.ParentHead))
            {
                refusal = label + "'s record has no grant tip of this attempt's parent head to be framed against";
                return false;
            }
            if (HostCheckpointClientGrantReceipts.TryExtend(query.Context.ParentHead,
                    attemptTip.Ledger, parentCapsule, member, revision, body, receipts,
                    out CampaignCharacterCapsuleGrantReceipts derived))
                receipts = derived;
            if (!CampaignCharacterRecordCodec.TryEncodeCapsuleAdvancingExactParent(member,
                    parentCapsule, revision, CampaignCharacterRecordCodec.FormatOfProfileBody(body),
                    body, receipts, artifacts, out CampaignCharacterRecordFrame frame,
                    out CampaignCharacterRecordFailure framing) ||
                frame == null)
            {
                refusal = label + "'s body could not be framed (" + framing + ")";
                return false;
            }
            byte[] framed = frame.GetEncodedBytes();

            // The typed admission: the owner check and the canonical re-serialization.
            CampaignCharacterRecordFrame admitted;
            bool exactResiduals;
            CampaignCharacterRecordFailure failure;
            bool allowed;
            try
            {
                allowed = admission.TryAdmit(framed, member, query.Context.IsCurrent, out admitted,
                    out _, out exactResiduals, out failure);
            }
            catch (Exception)
            {
                refusal = "the body admission threw for " + label;
                return false;
            }
            if (!allowed || admitted == null)
            {
                refusal = label + "'s body was refused (" + failure + ")";
                return false;
            }
            if (admitted.SteamId != member || admitted.CharacterRevision != revision ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(admitted.ProfileFormatVersion) ||
                (ulong)admitted.EncodedLength != (ulong)framed.Length || !exactResiduals)
            {
                refusal = label + "'s admitted body is not the record that was framed";
                return false;
            }

            encodedRecord = framed;
            refusal = string.Empty;
            return true;
        }

        private sealed class Unbinder : IDisposable
        {
            private readonly HostCheckpointCompositeRecords owner;
            private readonly HostCheckpointRoundBodies bodies;
            private int disposed;

            internal Unbinder(HostCheckpointCompositeRecords records, HostCheckpointRoundBodies held)
            {
                owner = records;
                bodies = held;
            }

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0) return;
                lock (owner.sync)
                {
                    if (ReferenceEquals(owner.bound, bodies)) owner.bound = null;
                }
            }
        }
    }
}
