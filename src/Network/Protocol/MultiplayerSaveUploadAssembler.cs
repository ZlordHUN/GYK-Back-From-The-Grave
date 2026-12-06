using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>What the assembler did with one upload chunk. Only <see cref="Accepted"/> and <see cref="Completed"/> keep the chunk.</summary>
    internal enum MultiplayerSaveChunkVerdict : byte
    {
        /// <summary>The chunk is the member's next one and is kept; more are expected.</summary>
        Accepted = 1,

        /// <summary>The chunk was the last: the whole body is in hand and hashes to the digest it declared.</summary>
        Completed,

        /// <summary>No round is open, so nobody was asked.</summary>
        NotCollecting,

        /// <summary>Not an upload chunk at all.</summary>
        Malformed,

        /// <summary>Stale: it answers another round.</summary>
        WrongRound,

        /// <summary>Foreign: it names another session.</summary>
        WrongSession,

        /// <summary>Stale: it is bound to a parent head that is not the round's.</summary>
        WrongHead,

        /// <summary>Foreign: its owner is not a member the round asked (the host and outsiders included).</summary>
        NotAsked,

        /// <summary>Foreign: the authenticated sender is not the character's owner.</summary>
        SenderNotOwner,

        /// <summary>Stale: not exactly the revision the member was asked for.</summary>
        WrongRevision,

        /// <summary>The member's body is already complete (or spent), or this chunk was taken already; the first stays.</summary>
        Duplicate,

        /// <summary>Not the member's next chunk (the first must be chunk zero, then in order).</summary>
        OutOfOrder,

        /// <summary>The total length or the digest differs from what the member's first chunk declared.</summary>
        Mismatch,

        /// <summary>The whole body does not hash to the digest it declared. The member's upload is spent.</summary>
        BadDigest
    }

    /// <summary>
    /// One member's whole upload, in hand and verified against its own digest: the binding it
    /// answered, the member whose character body it claims to be, and the exact bytes. It is
    /// content only. The host's round still checks it is this round's, this session's and this
    /// head's, the asked member's own and exactly one revision up, and the typed admission still
    /// judges the body, before anything is published.
    /// </summary>
    internal sealed class MultiplayerSaveCompletedUpload
    {
        private readonly byte[] body;

        internal MultiplayerSaveCompletedUpload(Guid roundId, MultiplayerSaveSession session,
            CampaignRevisionReference parentHead, ulong memberSteamId, ulong expectedRevision,
            byte[] ownedBody)
        {
            RoundId = roundId;
            Session = session;
            ParentHead = parentHead;
            MemberSteamId = memberSteamId;
            ExpectedRevision = expectedRevision;
            body = ownedBody;
        }

        internal Guid RoundId { get; }
        internal MultiplayerSaveSession Session { get; }
        internal CampaignRevisionReference ParentHead { get; }

        /// <summary>Whose character the body claims to be; equal to the authenticated sender.</summary>
        internal ulong MemberSteamId { get; }

        internal ulong ExpectedRevision { get; }
        internal int BodyLength => body.Length;
        internal byte[] CopyBody() => (byte[])body.Clone();
    }

    /// <summary>
    /// The host's collector of the chunked uploads of one record round: it turns a member's
    /// chunk frames into that member's whole body, or refuses the chunk, with every limit
    /// applied before anything is buffered. It knows only what the round asked, so it can be
    /// judged on its own:
    /// <list type="bullet">
    /// <item>A chunk is kept only if it answers the open round, this session and the round's
    /// parent head; its owner is a member the round asked and is the authenticated sender; and it
    /// is exactly the revision that member was asked for. The sender must be the record owner and
    /// on the round's roster, whatever the frame claims (<see cref="MultiplayerSaveLanePolicy.JudgeUploadSender"/>).</item>
    /// <item>Chunks arrive in order, once: the first is chunk zero and declares the total length
    /// (at most 2 MiB) and the body's SHA-256; every later chunk repeats both; a chunk that is not
    /// the next, or repeats one taken, or disagrees, is refused and changes nothing.</item>
    /// <item>At most three members are asked and at most 2 MiB is buffered for each, only after a
    /// chunk passed every check above; a member's buffer is freed the moment its body is complete.</item>
    /// <item>The last chunk completes the body only if it hashes to the declared digest. A bad
    /// body spends the member's upload for the round: the first attempt is the only attempt, and
    /// the round then ends at its deadline naming the member.</item>
    /// </list>
    /// The assembler holds no clock: the round owns the deadline. The owner calls
    /// <see cref="TryOpen"/> and <see cref="TryExpect"/> when the round asks, hands every chunk frame
    /// with its authenticated sender to <see cref="Accept"/>, and calls <see cref="Close"/> at every
    /// exit of the round, which drops every partial body.
    /// </summary>
    internal sealed class MultiplayerSaveUploadAssembler
    {
        private sealed class Slot
        {
            internal ulong MemberSteamId;
            internal ulong ExpectedRevision;
            internal int TotalLength;
            internal byte[] Digest;
            internal byte[] Partial;
            internal int NextIndex;
            internal bool Spent;
        }

        private readonly object sync = new object();
        private readonly MultiplayerSaveSession session;
        private readonly List<Slot> slots = new List<Slot>(MultiplayerSaveMessageCodec.MaximumMissingMembers);
        private Guid roundId;
        private CampaignRevisionReference parentHead;

        internal MultiplayerSaveUploadAssembler(MultiplayerSaveSession session)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            this.session = session;
        }

        /// <summary>The session this collector serves; a chunk that names another is refused.</summary>
        internal MultiplayerSaveSession Session => session;

        internal bool IsOpen
        {
            get { lock (sync) return roundId != Guid.Empty; }
        }

        internal Guid CurrentRoundId
        {
            get { lock (sync) return roundId; }
        }

        /// <summary>The parent head the open round is bound to; null with no round open.</summary>
        internal CampaignRevisionReference CurrentParentHead
        {
            get { lock (sync) return parentHead; }
        }

        /// <summary>Starts collecting for one round. Only one round is open at a time.</summary>
        internal bool TryOpen(Guid round, CampaignRevisionReference head)
        {
            if (round == Guid.Empty || head == null) return false;
            lock (sync)
            {
                if (roundId != Guid.Empty) return false;
                roundId = round;
                parentHead = head;
                return true;
            }
        }

        /// <summary>
        /// Adds a member the round asked, with the revision it was asked for. The host is never
        /// asked, a member is asked once, and at most three members can be.
        /// </summary>
        internal bool TryExpect(ulong memberSteamId, ulong expectedRevision)
        {
            if (memberSteamId == 0UL || memberSteamId == session.HostSteamId || expectedRevision < 2UL)
                return false;
            lock (sync)
            {
                if (roundId == Guid.Empty ||
                    slots.Count >= MultiplayerSaveMessageCodec.MaximumMissingMembers ||
                    Find(memberSteamId) != null) return false;
                slots.Add(new Slot { MemberSteamId = memberSteamId, ExpectedRevision = expectedRevision });
                return true;
            }
        }

        /// <summary>The members asked whose body is not in hand and whose upload is not spent, ascending.</summary>
        internal ulong[] CopyWaitingMembers()
        {
            lock (sync)
            {
                var waiting = new List<ulong>(slots.Count);
                for (int i = 0; i < slots.Count; i++)
                    if (!slots[i].Spent) waiting.Add(slots[i].MemberSteamId);
                waiting.Sort();
                return waiting.ToArray();
            }
        }

        /// <summary>
        /// Takes one chunk frame from an authenticated sender. The verdict names the first check
        /// that failed, in the order the round's own offer uses (round, session, head, asked,
        /// sender, revision), then the chunk rules. A refused chunk changes nothing, except that
        /// a body that fails its digest spends the member's upload.
        /// </summary>
        internal MultiplayerSaveChunkVerdict Accept(ulong authenticatedSender,
            MultiplayerSaveMessageCodec.Frame frame, out MultiplayerSaveCompletedUpload completed)
        {
            completed = null;
            if (frame == null || frame.Kind != MultiplayerSaveMessageKind.Upload ||
                frame.Session == null || frame.ParentHead == null)
                return MultiplayerSaveChunkVerdict.Malformed;
            lock (sync)
            {
                if (roundId == Guid.Empty) return MultiplayerSaveChunkVerdict.NotCollecting;
                if (frame.RoundId != roundId) return MultiplayerSaveChunkVerdict.WrongRound;
                if (!session.Equals(frame.Session)) return MultiplayerSaveChunkVerdict.WrongSession;
                if (!frame.ParentHead.Equals(parentHead)) return MultiplayerSaveChunkVerdict.WrongHead;

                Slot slot = Find(frame.MemberSteamId);
                switch (MultiplayerSaveLanePolicy.JudgeUploadSender(authenticatedSender,
                            frame.MemberSteamId, AskedMembers()))
                {
                    case MultiplayerSaveUploadSender.NotOnRoster:
                        return MultiplayerSaveChunkVerdict.NotAsked;
                    case MultiplayerSaveUploadSender.SenderNotOwner:
                        return MultiplayerSaveChunkVerdict.SenderNotOwner;
                }
                if (slot == null) return MultiplayerSaveChunkVerdict.NotAsked;
                if (frame.ExpectedRevision != slot.ExpectedRevision)
                    return MultiplayerSaveChunkVerdict.WrongRevision;

                if (slot.Spent) return MultiplayerSaveChunkVerdict.Duplicate;
                if (slot.Partial == null)
                {
                    if (frame.ChunkIndex != 0) return MultiplayerSaveChunkVerdict.OutOfOrder;
                    slot.TotalLength = frame.TotalLength;
                    slot.Digest = frame.CopyBodyDigest();
                    slot.Partial = new byte[frame.TotalLength];
                    slot.NextIndex = 0;
                }
                else
                {
                    if (frame.TotalLength != slot.TotalLength ||
                        !MultiplayerSaveMessageCodec.DigestEquals(frame.CopyBodyDigest(), slot.Digest))
                        return MultiplayerSaveChunkVerdict.Mismatch;
                    if (frame.ChunkIndex < slot.NextIndex) return MultiplayerSaveChunkVerdict.Duplicate;
                    if (frame.ChunkIndex > slot.NextIndex) return MultiplayerSaveChunkVerdict.OutOfOrder;
                }

                byte[] piece = frame.CopyChunk();
                Buffer.BlockCopy(piece, 0, slot.Partial,
                    slot.NextIndex * MultiplayerSaveMessageCodec.MaximumChunkBytes, piece.Length);
                slot.NextIndex++;
                if (slot.NextIndex < frame.ChunkCount) return MultiplayerSaveChunkVerdict.Accepted;

                byte[] body = slot.Partial;
                bool genuine = MultiplayerSaveMessageCodec.DigestEquals(
                    MultiplayerSaveMessageCodec.Hash(body), slot.Digest);
                slot.Partial = null;
                slot.Spent = true;
                if (!genuine) return MultiplayerSaveChunkVerdict.BadDigest;
                completed = new MultiplayerSaveCompletedUpload(roundId, session, parentHead,
                    slot.MemberSteamId, slot.ExpectedRevision, body);
                return MultiplayerSaveChunkVerdict.Completed;
            }
        }

        /// <summary>Ends the round's collection and drops every partial body and every expectation.</summary>
        internal void Close()
        {
            lock (sync)
            {
                roundId = Guid.Empty;
                parentHead = null;
                slots.Clear();
            }
        }

        private Slot Find(ulong memberSteamId)
        {
            for (int i = 0; i < slots.Count; i++)
                if (slots[i].MemberSteamId == memberSteamId) return slots[i];
            return null;
        }

        private IList<ulong> AskedMembers()
        {
            var asked = new List<ulong>(slots.Count);
            for (int i = 0; i < slots.Count; i++) asked.Add(slots[i].MemberSteamId);
            return asked;
        }
    }
}
