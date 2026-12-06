using System;
using System.IO;
using System.Security.Cryptography;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Inner kinds of the multiplayer save lane, opcode 132. The host asks each other
    /// member for its own character body (<see cref="Ask"/>); the member uploads it in
    /// chunks (<see cref="Upload"/>); any admitted member may ask the host for a save
    /// (<see cref="SaveRequest"/>) and is answered in two steps (<see cref="SaveResult"/>);
    /// the host tells everyone the cut is over (<see cref="CutReleased"/>). The last two
    /// kinds are reserved for the legacy-slot import (slice L5): their layout is fixed
    /// here so that slice needs no new revision, and every receiver refuses them until it
    /// lands. A decoded frame is untrusted wire data: decoding never authenticates a peer,
    /// binds a round, or admits a character body.
    /// </summary>
    internal enum MultiplayerSaveMessageKind : byte
    {
        /// <summary>Host to member: upload your own character body for one round.</summary>
        Ask = 1,

        /// <summary>Member to host: one chunk of the member's own character body.</summary>
        Upload = 2,

        /// <summary>Member to host: please save the campaign.</summary>
        SaveRequest = 3,

        /// <summary>Host to requester: the answer to one save request, in two steps.</summary>
        SaveResult = 4,

        /// <summary>Host to every member: the round is over, thaw.</summary>
        CutReleased = 5,

        /// <summary>Reserved (L5), host to member. Refused until that slice lands.</summary>
        LegacyPrepare = 6,

        /// <summary>Reserved (L5), member to host. Refused until that slice lands.</summary>
        LegacyRefusal = 7
    }

    /// <summary>
    /// The state of one save request, as told to the requester. <see cref="Started"/>, <see cref="Busy"/>
    /// and <see cref="Rejected"/> are the answer to the request itself; <see cref="Accepted"/> and
    /// <see cref="Failed"/> are the outcome of a save that started. Everything but
    /// <see cref="Started"/> ends the request.
    /// </summary>
    internal enum MultiplayerSaveResultStatus : byte
    {
        Started = 1,
        Busy = 2,
        Rejected = 3,
        Accepted = 4,
        Failed = 5
    }

    /// <summary>How a round ended, as told to every member in the thaw.</summary>
    internal enum MultiplayerSaveCutOutcome : byte
    {
        Saved = 1,
        Failed = 2
    }

    /// <summary>
    /// The session every frame of the lane names: lobby, host, session epoch and the active
    /// world generation. The world-generation envelope carries the same four values; a
    /// frame repeats them so that a decoded frame is checkable on its own, and a receiver
    /// compares them with its own session before it acts on anything else.
    /// </summary>
    internal sealed class MultiplayerSaveSession : IEquatable<MultiplayerSaveSession>
    {
        private MultiplayerSaveSession(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong worldGenerationId)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
        }

        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong WorldGenerationId { get; }

        internal static bool TryCreate(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong worldGenerationId, out MultiplayerSaveSession session)
        {
            session = null;
            if (lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL ||
                worldGenerationId == 0UL) return false;
            session = new MultiplayerSaveSession(lobbyId, hostSteamId, sessionEpoch,
                worldGenerationId);
            return true;
        }

        internal bool Matches(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong worldGenerationId)
            => LobbyId == lobbyId && HostSteamId == hostSteamId && SessionEpoch == sessionEpoch &&
               WorldGenerationId == worldGenerationId;

        public bool Equals(MultiplayerSaveSession other)
            => other != null && Matches(other.LobbyId, other.HostSteamId, other.SessionEpoch,
                other.WorldGenerationId);

        public override bool Equals(object obj) => Equals(obj as MultiplayerSaveSession);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = LobbyId.GetHashCode();
                hash = hash * 397 ^ HostSteamId.GetHashCode();
                hash = hash * 397 ^ SessionEpoch.GetHashCode();
                return hash * 397 ^ WorldGenerationId.GetHashCode();
            }
        }
    }

    /// <summary>
    /// One answer to a save request. The values are the coordinator's own: a Busy or Rejected
    /// reason is a <see cref="HostCheckpointReason"/> (Busy takes the two busy reasons,
    /// Rejected the seven refusals), a failure names the <see cref="HostCheckpointStage"/> it
    /// stopped at, its <see cref="HostCheckpointCause"/> and, when the record round failed
    /// before the coordinator ran, its <see cref="HostCheckpointRoundCause"/>. A failure
    /// names the members that had not answered (at most three, the host never among them) so
    /// the requester can say who. It carries no text and no payload.
    /// </summary>
    internal sealed class MultiplayerSaveResult : IEquatable<MultiplayerSaveResult>
    {
        private readonly ulong[] missing;

        private MultiplayerSaveResult(MultiplayerSaveResultStatus status,
            HostCheckpointReason reason, uint retryAfterMilliseconds,
            CampaignRevisionReference head, HostCheckpointStage stage,
            HostCheckpointCause cause, HostCheckpointRoundCause roundCause, ulong[] ownedMissing)
        {
            Status = status;
            Reason = reason;
            RetryAfterMilliseconds = retryAfterMilliseconds;
            Head = head;
            Stage = stage;
            Cause = cause;
            RoundCause = roundCause;
            missing = ownedMissing ?? new ulong[0];
        }

        internal MultiplayerSaveResultStatus Status { get; }

        /// <summary>Busy and Rejected: why the request was not started.</summary>
        internal HostCheckpointReason Reason { get; }

        /// <summary>Busy and Rejected: when to ask again, in milliseconds; zero when the host has no hint.</summary>
        internal uint RetryAfterMilliseconds { get; }

        /// <summary>Accepted: the head the save published; its revision is <see cref="Revision"/>.</summary>
        internal CampaignRevisionReference Head { get; }

        internal ulong Revision => Head == null ? 0UL : Head.Revision;

        /// <summary>Failed: the step the save stopped at.</summary>
        internal HostCheckpointStage Stage { get; }

        /// <summary>Failed: the kind of problem, when the coordinator ran.</summary>
        internal HostCheckpointCause Cause { get; }

        /// <summary>Failed: why the record round failed before the coordinator ran, else none.</summary>
        internal HostCheckpointRoundCause RoundCause { get; }

        /// <summary>Failed: how many members had not answered.</summary>
        internal int MissingCount => missing.Length;

        internal ulong[] CopyMissing() => (ulong[])missing.Clone();

        /// <summary>Everything but Started ends the request.</summary>
        internal bool IsTerminal => Status != MultiplayerSaveResultStatus.Started;

        internal static bool TryStarted(out MultiplayerSaveResult result)
        {
            result = new MultiplayerSaveResult(MultiplayerSaveResultStatus.Started,
                HostCheckpointReason.None, 0U, null, HostCheckpointStage.None,
                HostCheckpointCause.None, HostCheckpointRoundCause.None, null);
            return true;
        }

        internal static bool TryBusy(HostCheckpointReason reason, uint retryAfterMilliseconds,
            out MultiplayerSaveResult result)
        {
            result = null;
            if (!MultiplayerSaveMessageCodec.IsBusyReason(reason) ||
                retryAfterMilliseconds > MultiplayerSaveMessageCodec.MaximumRetryAfterMilliseconds)
                return false;
            result = new MultiplayerSaveResult(MultiplayerSaveResultStatus.Busy, reason,
                retryAfterMilliseconds, null, HostCheckpointStage.None, HostCheckpointCause.None,
                HostCheckpointRoundCause.None, null);
            return true;
        }

        internal static bool TryRejected(HostCheckpointReason reason, uint retryAfterMilliseconds,
            out MultiplayerSaveResult result)
        {
            result = null;
            if (!MultiplayerSaveMessageCodec.IsRejectedReason(reason) ||
                retryAfterMilliseconds > MultiplayerSaveMessageCodec.MaximumRetryAfterMilliseconds)
                return false;
            result = new MultiplayerSaveResult(MultiplayerSaveResultStatus.Rejected, reason,
                retryAfterMilliseconds, null, HostCheckpointStage.None, HostCheckpointCause.None,
                HostCheckpointRoundCause.None, null);
            return true;
        }

        internal static bool TryAccepted(CampaignRevisionReference head,
            out MultiplayerSaveResult result)
        {
            result = null;
            if (head == null) return false;
            result = new MultiplayerSaveResult(MultiplayerSaveResultStatus.Accepted,
                HostCheckpointReason.None, 0U, head, HostCheckpointStage.None,
                HostCheckpointCause.None, HostCheckpointRoundCause.None, null);
            return true;
        }

        /// <summary>
        /// A failure must say something: a cause, a round cause or both. The members that had
        /// not answered are strictly ascending, nonzero and at most three.
        /// </summary>
        internal static bool TryFailed(HostCheckpointStage stage, HostCheckpointCause cause,
            HostCheckpointRoundCause roundCause, ulong[] missingMembers,
            out MultiplayerSaveResult result)
        {
            result = null;
            if (!Enum.IsDefined(typeof(HostCheckpointStage), stage) ||
                !Enum.IsDefined(typeof(HostCheckpointCause), cause) ||
                !Enum.IsDefined(typeof(HostCheckpointRoundCause), roundCause) ||
                cause == HostCheckpointCause.None && roundCause == HostCheckpointRoundCause.None)
                return false;
            ulong[] copy = missingMembers == null ? new ulong[0] : (ulong[])missingMembers.Clone();
            if (copy.Length > MultiplayerSaveMessageCodec.MaximumMissingMembers) return false;
            for (int i = 0; i < copy.Length; i++)
                if (copy[i] == 0UL || i > 0 && copy[i] <= copy[i - 1]) return false;
            result = new MultiplayerSaveResult(MultiplayerSaveResultStatus.Failed,
                HostCheckpointReason.None, 0U, null, stage, cause, roundCause, copy);
            return true;
        }

        public bool Equals(MultiplayerSaveResult other)
        {
            if (other == null || Status != other.Status || Reason != other.Reason ||
                RetryAfterMilliseconds != other.RetryAfterMilliseconds || Stage != other.Stage ||
                Cause != other.Cause || RoundCause != other.RoundCause ||
                missing.Length != other.missing.Length) return false;
            if ((Head == null) != (other.Head == null) || Head != null && !Head.Equals(other.Head))
                return false;
            for (int i = 0; i < missing.Length; i++)
                if (missing[i] != other.missing[i]) return false;
            return true;
        }

        public override bool Equals(object obj) => Equals(obj as MultiplayerSaveResult);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = (int)Status;
                hash = hash * 397 ^ (int)Reason;
                hash = hash * 397 ^ (int)RetryAfterMilliseconds;
                hash = hash * 397 ^ (int)Stage;
                hash = hash * 397 ^ (int)Cause;
                hash = hash * 397 ^ (int)RoundCause;
                return hash * 397 ^ missing.Length;
            }
        }
    }

    /// <summary>
    /// Strict bounded codec for opcode 132, the multiplayer save lane. The lane is
    /// world-generation scoped, so it travels inside the world-generation envelope; every
    /// frame still repeats the session tuple (lobby, host, epoch, world generation) so that
    /// one decoded frame can be checked against the receiver's own session. All integers are
    /// little-endian, GUIDs are in canonical (big-endian group) order, and a campaign
    /// revision reference is its 61-byte canonical form. Layout, schema 1:
    /// <code>
    /// header (35):  132 | schema 1 | kind | lobby u64 | host u64 | epoch u64 | world generation u64
    /// Ask (128):    header | round guid | member u64 | parent head (61) | expected revision u64
    /// Upload:       header | round guid | member u64 | parent head (61) | expected revision u64
    ///               | total length u32 | body SHA-256 (32) | chunk index u32 | chunk length u32 | chunk
    /// SaveRequest (51):  header | request guid
    /// SaveResult:   header | request guid | status u8 | by status:
    ///               Started: nothing (52)
    ///               Busy, Rejected: reason u8 | retry-after milliseconds u32 (57)
    ///               Accepted: head (61) (113)
    ///               Failed: stage u8 | cause u8 | round cause u8 | missing count u8 | missing u64 each (56 + 8n)
    /// CutReleased (52):  header | round guid | outcome u8
    /// LegacyPrepare (164, reserved):  header | round guid | member u64 | parent head (61)
    ///               | expected revision u64 | world seed i32 | source .dat SHA-256 (32)
    /// LegacyRefusal (60, reserved):   header | round guid | member u64 | reason u8
    /// </code>
    /// An upload body is at most 2 MiB, cut into chunks of exactly 64 KiB except the last, which
    /// carries the rest; every chunk repeats the binding, the total length and the body's SHA-256
    /// so each frame is checkable on its own. A frame has exactly the length its kind implies.
    /// </summary>
    internal static class MultiplayerSaveMessageCodec
    {
        internal const byte Opcode = 132;
        internal const byte SchemaVersion = 1;

        internal const int MaximumChunkBytes = 64 * 1024;
        internal const int MaximumBodyBytes = 2 * 1024 * 1024;
        internal const int MaximumChunkCount = MaximumBodyBytes / MaximumChunkBytes;
        internal const int MaximumMissingMembers = CheckpointManifest.MaxActivePlayers - 1;

        /// <summary>One hour, the coordinator's own largest window.</summary>
        internal const uint MaximumRetryAfterMilliseconds = 60U * 60U * 1000U;

        private const int GuidBytes = 16;
        private const int DigestBytes = 32;
        private const int ReferenceBytes = CampaignLineageCodec.ReferenceSize;

        internal const int HeaderBytes = 1 + 1 + 1 + 4 * sizeof(ulong);
        internal const int AskBytes = HeaderBytes + GuidBytes + sizeof(ulong) + ReferenceBytes +
            sizeof(ulong);
        internal const int UploadFixedBytes = AskBytes + sizeof(uint) + DigestBytes +
            sizeof(uint) + sizeof(uint);
        internal const int SaveRequestBytes = HeaderBytes + GuidBytes;
        internal const int SaveResultFixedBytes = HeaderBytes + GuidBytes + 1;
        internal const int CutReleasedBytes = HeaderBytes + GuidBytes + 1;
        internal const int LegacyPrepareBytes = AskBytes + sizeof(int) + DigestBytes;
        internal const int LegacyRefusalBytes = HeaderBytes + GuidBytes + sizeof(ulong) + 1;
        internal const int MaximumFrameBytes = UploadFixedBytes + MaximumChunkBytes;

        private const int UploadTotalOffset = AskBytes;
        private const int UploadChunkIndexOffset = UploadTotalOffset + sizeof(uint) + DigestBytes;
        private const int ResultStatusOffset = HeaderBytes + GuidBytes;
        private const int FailedCountOffset = ResultStatusOffset + 1 + 3;

        internal enum Failure
        {
            None,
            MissingFrame,
            Oversized,
            Truncated,
            UnknownOpcode,
            UnknownVersion,
            UnknownKind,
            InvalidSession,
            InvalidIdentity,
            InvalidReference,
            InvalidField,
            InvalidChunk,
            InvalidResult,
            TrailingData
        }

        /// <summary>The Busy reasons of the coordinator's own vocabulary.</summary>
        internal static bool IsBusyReason(HostCheckpointReason reason)
            => reason == HostCheckpointReason.InFlight || reason == HostCheckpointReason.OtherCutOpen;

        /// <summary>The Rejected reasons of the coordinator's own vocabulary.</summary>
        internal static bool IsRejectedReason(HostCheckpointReason reason)
        {
            switch (reason)
            {
                case HostCheckpointReason.InvalidRequest:
                case HostCheckpointReason.CensusUnavailable:
                case HostCheckpointReason.NotHost:
                case HostCheckpointReason.SessionMismatch:
                case HostCheckpointReason.RequesterNotAdmitted:
                case HostCheckpointReason.NoCampaignHead:
                case HostCheckpointReason.RateLimited:
                case HostCheckpointReason.SavingDisabled:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsKnownKind(MultiplayerSaveMessageKind kind)
            => (byte)kind >= (byte)MultiplayerSaveMessageKind.Ask &&
               (byte)kind <= (byte)MultiplayerSaveMessageKind.LegacyRefusal;

        /// <summary>The number of chunks a body of this length is cut into; zero for a length outside 1..2 MiB.</summary>
        internal static int ChunkCountOf(int totalLength)
            => totalLength < 1 || totalLength > MaximumBodyBytes
                ? 0 : (totalLength + MaximumChunkBytes - 1) / MaximumChunkBytes;

        /// <summary>The exact length chunk <paramref name="index"/> of such a body has; zero when there is no such chunk.</summary>
        internal static int ChunkLengthOf(int totalLength, int index)
        {
            int count = ChunkCountOf(totalLength);
            if (index < 0 || index >= count) return 0;
            return index == count - 1 ? totalLength - index * MaximumChunkBytes : MaximumChunkBytes;
        }

        // --------------------------------------------------------------------
        // Frame

        /// <summary>
        /// Immutable plain wire values. Byte-array accessors return copies. Which values a frame
        /// carries depends on its kind (see the layout above); the others read as empty.
        /// </summary>
        internal sealed class Frame
        {
            private readonly byte[] bodyDigest;
            private readonly byte[] chunk;
            private readonly byte[] sourceDigest;

            private Frame(MultiplayerSaveMessageKind kind, MultiplayerSaveSession session,
                Guid roundId, Guid requestId, ulong memberSteamId,
                CampaignRevisionReference parentHead, ulong expectedRevision,
                int totalLength, byte[] ownedBodyDigest, int chunkIndex, byte[] ownedChunk,
                MultiplayerSaveResult result, MultiplayerSaveCutOutcome cutOutcome,
                int worldSeed, byte[] ownedSourceDigest, byte refusalReason)
            {
                Kind = kind;
                Session = session;
                RoundId = roundId;
                RequestId = requestId;
                MemberSteamId = memberSteamId;
                ParentHead = parentHead;
                ExpectedRevision = expectedRevision;
                TotalLength = totalLength;
                bodyDigest = ownedBodyDigest;
                ChunkIndex = chunkIndex;
                chunk = ownedChunk;
                Result = result;
                CutOutcome = cutOutcome;
                WorldSeed = worldSeed;
                sourceDigest = ownedSourceDigest;
                RefusalReason = refusalReason;
            }

            internal MultiplayerSaveMessageKind Kind { get; }
            internal MultiplayerSaveSession Session { get; }

            /// <summary>Ask, Upload, CutReleased and the legacy kinds: the round (empty for the others).</summary>
            internal Guid RoundId { get; }

            /// <summary>SaveRequest and SaveResult: the request (empty for the others).</summary>
            internal Guid RequestId { get; }

            /// <summary>
            /// Ask and the legacy kinds: the member the frame is about. Upload: the member whose
            /// character body this is, which must be the authenticated sender.
            /// </summary>
            internal ulong MemberSteamId { get; }

            /// <summary>Ask, Upload and LegacyPrepare: the exact parent head the round is bound to.</summary>
            internal CampaignRevisionReference ParentHead { get; }

            /// <summary>Ask, Upload and LegacyPrepare: the revision the member's record will have.</summary>
            internal ulong ExpectedRevision { get; }

            /// <summary>Upload: the whole body's length.</summary>
            internal int TotalLength { get; }

            /// <summary>Upload: the number of chunks the body is cut into.</summary>
            internal int ChunkCount => ChunkCountOf(TotalLength);

            /// <summary>Upload: this chunk's position, from zero.</summary>
            internal int ChunkIndex { get; }

            /// <summary>Upload: this chunk's length.</summary>
            internal int ChunkLength => chunk == null ? 0 : chunk.Length;

            internal byte[] CopyBodyDigest() => bodyDigest == null ? null : (byte[])bodyDigest.Clone();
            internal byte[] CopyChunk() => chunk == null ? null : (byte[])chunk.Clone();

            /// <summary>SaveResult: the answer.</summary>
            internal MultiplayerSaveResult Result { get; }

            /// <summary>CutReleased: how the round ended.</summary>
            internal MultiplayerSaveCutOutcome CutOutcome { get; }

            /// <summary>LegacyPrepare: the save's world seed.</summary>
            internal int WorldSeed { get; }

            internal byte[] CopySourceDigest() => sourceDigest == null ? null : (byte[])sourceDigest.Clone();

            /// <summary>LegacyRefusal: a nonzero reason code that slice L5 will name.</summary>
            internal byte RefusalReason { get; }

            internal static bool TryCreateAsk(MultiplayerSaveSession session, Guid roundId,
                ulong memberSteamId, CampaignRevisionReference parentHead,
                ulong expectedRevision, out Frame frame)
            {
                frame = null;
                if (!IsValidBinding(session, roundId, memberSteamId, parentHead, expectedRevision))
                    return false;
                frame = new Frame(MultiplayerSaveMessageKind.Ask, session, roundId, Guid.Empty,
                    memberSteamId, parentHead, expectedRevision, 0, null, 0, null, null,
                    default(MultiplayerSaveCutOutcome), 0, null, 0);
                return true;
            }

            /// <summary>One chunk of an upload. The binding is the ask's, echoed.</summary>
            internal static bool TryCreateUploadChunk(MultiplayerSaveSession session, Guid roundId,
                ulong memberSteamId, CampaignRevisionReference parentHead,
                ulong expectedRevision, int totalLength, byte[] bodyDigest, int chunkIndex,
                byte[] chunkBytes, out Frame frame)
            {
                frame = null;
                if (!IsValidBinding(session, roundId, memberSteamId, parentHead, expectedRevision) ||
                    !IsValidChunk(totalLength, bodyDigest, chunkIndex, chunkBytes))
                    return false;
                frame = new Frame(MultiplayerSaveMessageKind.Upload, session, roundId, Guid.Empty,
                    memberSteamId, parentHead, expectedRevision, totalLength,
                    (byte[])bodyDigest.Clone(), chunkIndex, (byte[])chunkBytes.Clone(), null,
                    default(MultiplayerSaveCutOutcome), 0, null, 0);
                return true;
            }

            /// <summary>
            /// Cuts one body into the chunk frames that answer an ask, in order. The binding is the
            /// ask's, echoed, and the member is the asked member: a member uploads only its own body.
            /// </summary>
            internal static bool TryCreateUploadChunks(Frame ask, byte[] body, out Frame[] chunks)
            {
                chunks = null;
                if (ask == null || ask.Kind != MultiplayerSaveMessageKind.Ask || body == null ||
                    body.Length < 1 || body.Length > MaximumBodyBytes) return false;
                byte[] digest = Hash(body);
                int count = ChunkCountOf(body.Length);
                var frames = new Frame[count];
                for (int i = 0; i < count; i++)
                {
                    int length = ChunkLengthOf(body.Length, i);
                    var piece = new byte[length];
                    Buffer.BlockCopy(body, i * MaximumChunkBytes, piece, 0, length);
                    if (!TryCreateUploadChunk(ask.Session, ask.RoundId, ask.MemberSteamId,
                            ask.ParentHead, ask.ExpectedRevision, body.Length, digest, i, piece,
                            out frames[i])) return false;
                }
                chunks = frames;
                return true;
            }

            internal static bool TryCreateSaveRequest(MultiplayerSaveSession session,
                Guid requestId, out Frame frame)
            {
                frame = null;
                if (session == null || requestId == Guid.Empty) return false;
                frame = new Frame(MultiplayerSaveMessageKind.SaveRequest, session, Guid.Empty,
                    requestId, 0UL, null, 0UL, 0, null, 0, null, null,
                    default(MultiplayerSaveCutOutcome), 0, null, 0);
                return true;
            }

            internal static bool TryCreateSaveResult(MultiplayerSaveSession session,
                Guid requestId, MultiplayerSaveResult result, out Frame frame)
            {
                frame = null;
                if (session == null || requestId == Guid.Empty || result == null ||
                    !IsValidResult(session, result)) return false;
                frame = new Frame(MultiplayerSaveMessageKind.SaveResult, session, Guid.Empty,
                    requestId, 0UL, null, 0UL, 0, null, 0, null, result,
                    default(MultiplayerSaveCutOutcome), 0, null, 0);
                return true;
            }

            internal static bool TryCreateCutReleased(MultiplayerSaveSession session, Guid roundId,
                MultiplayerSaveCutOutcome outcome, out Frame frame)
            {
                frame = null;
                if (session == null || roundId == Guid.Empty ||
                    outcome != MultiplayerSaveCutOutcome.Saved &&
                    outcome != MultiplayerSaveCutOutcome.Failed) return false;
                frame = new Frame(MultiplayerSaveMessageKind.CutReleased, session, roundId,
                    Guid.Empty, 0UL, null, 0UL, 0, null, 0, null, null, outcome, 0, null, 0);
                return true;
            }

            /// <summary>Reserved (L5). Built only so its layout is pinned; no role may send or read it yet.</summary>
            internal static bool TryCreateLegacyPrepare(MultiplayerSaveSession session,
                Guid roundId, ulong memberSteamId, CampaignRevisionReference parentHead,
                ulong expectedRevision, int worldSeed, byte[] sourceDigest, out Frame frame)
            {
                frame = null;
                if (!IsValidBinding(session, roundId, memberSteamId, parentHead, expectedRevision) ||
                    worldSeed < 0 || !IsDigest(sourceDigest)) return false;
                frame = new Frame(MultiplayerSaveMessageKind.LegacyPrepare, session, roundId,
                    Guid.Empty, memberSteamId, parentHead, expectedRevision, 0, null, 0, null, null,
                    default(MultiplayerSaveCutOutcome), worldSeed, (byte[])sourceDigest.Clone(), 0);
                return true;
            }

            /// <summary>Reserved (L5). Built only so its layout is pinned; no role may send or read it yet.</summary>
            internal static bool TryCreateLegacyRefusal(MultiplayerSaveSession session,
                Guid roundId, ulong memberSteamId, byte reason, out Frame frame)
            {
                frame = null;
                if (session == null || roundId == Guid.Empty || memberSteamId == 0UL ||
                    memberSteamId == session.HostSteamId || reason == 0) return false;
                frame = new Frame(MultiplayerSaveMessageKind.LegacyRefusal, session, roundId,
                    Guid.Empty, memberSteamId, null, 0UL, 0, null, 0, null, null,
                    default(MultiplayerSaveCutOutcome), 0, null, reason);
                return true;
            }

            private static bool IsValidBinding(MultiplayerSaveSession session, Guid roundId,
                ulong memberSteamId, CampaignRevisionReference parentHead, ulong expectedRevision)
                => session != null && roundId != Guid.Empty && memberSteamId != 0UL &&
                   memberSteamId != session.HostSteamId && parentHead != null &&
                   expectedRevision >= 2UL;

            private static bool IsValidChunk(int totalLength, byte[] bodyDigest, int chunkIndex,
                byte[] chunkBytes)
                => ChunkCountOf(totalLength) != 0 && IsDigest(bodyDigest) &&
                   chunkBytes != null && chunkBytes.Length != 0 &&
                   chunkBytes.Length == ChunkLengthOf(totalLength, chunkIndex);

            private static bool IsValidResult(MultiplayerSaveSession session,
                MultiplayerSaveResult result)
            {
                if (result.Status != MultiplayerSaveResultStatus.Failed) return true;
                ulong[] missingMembers = result.CopyMissing();
                for (int i = 0; i < missingMembers.Length; i++)
                    if (missingMembers[i] == session.HostSteamId) return false;
                return true;
            }

            /// <summary>Re-checks a frame that did not come through a factory, so an encode never writes an invalid one.</summary>
            internal bool IsConsistent()
            {
                switch (Kind)
                {
                    case MultiplayerSaveMessageKind.Ask:
                        return IsValidBinding(Session, RoundId, MemberSteamId, ParentHead, ExpectedRevision);
                    case MultiplayerSaveMessageKind.Upload:
                        return IsValidBinding(Session, RoundId, MemberSteamId, ParentHead, ExpectedRevision) &&
                               IsValidChunk(TotalLength, bodyDigest, ChunkIndex, chunk);
                    case MultiplayerSaveMessageKind.SaveRequest:
                        return Session != null && RequestId != Guid.Empty;
                    case MultiplayerSaveMessageKind.SaveResult:
                        return Session != null && RequestId != Guid.Empty && Result != null &&
                               IsValidResult(Session, Result);
                    case MultiplayerSaveMessageKind.CutReleased:
                        return Session != null && RoundId != Guid.Empty &&
                               (CutOutcome == MultiplayerSaveCutOutcome.Saved ||
                                CutOutcome == MultiplayerSaveCutOutcome.Failed);
                    case MultiplayerSaveMessageKind.LegacyPrepare:
                        return IsValidBinding(Session, RoundId, MemberSteamId, ParentHead, ExpectedRevision) &&
                               WorldSeed >= 0 && IsDigest(sourceDigest);
                    case MultiplayerSaveMessageKind.LegacyRefusal:
                        return Session != null && RoundId != Guid.Empty && MemberSteamId != 0UL &&
                               MemberSteamId != Session.HostSteamId && RefusalReason != 0;
                    default:
                        return false;
                }
            }
        }

        // --------------------------------------------------------------------
        // Peek

        /// <summary>
        /// Reads only the fixed header (opcode, schema, kind and the session tuple) and checks
        /// the exact frame length the kind implies, without copying a chunk or hashing anything.
        /// A peek is not a decode: a receiver that acts on a frame must decode it. It lets the
        /// receive order refuse a wrong session or a wrong direction before any real work.
        /// </summary>
        internal static bool TryPeekHeader(byte[] bytes, int length,
            out MultiplayerSaveMessageKind kind, out MultiplayerSaveSession session,
            out Failure failure)
        {
            kind = default(MultiplayerSaveMessageKind);
            session = null;
            failure = Failure.MissingFrame;
            if (bytes == null || length < 0 || length > bytes.Length) return false;
            if (length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }
            if (length < HeaderBytes)
            {
                failure = Failure.Truncated;
                return false;
            }
            if (bytes[0] != Opcode)
            {
                failure = Failure.UnknownOpcode;
                return false;
            }
            if (bytes[1] != SchemaVersion)
            {
                failure = Failure.UnknownVersion;
                return false;
            }
            var peeked = (MultiplayerSaveMessageKind)bytes[2];
            if (!IsKnownKind(peeked))
            {
                failure = Failure.UnknownKind;
                return false;
            }

            // The length check above proved the whole header present.
            int offset = 3;
            ulong lobby = ReadUInt64(bytes, ref offset);
            ulong host = ReadUInt64(bytes, ref offset);
            ulong epoch = ReadUInt64(bytes, ref offset);
            ulong generation = ReadUInt64(bytes, ref offset);
            if (!MultiplayerSaveSession.TryCreate(lobby, host, epoch, generation,
                    out MultiplayerSaveSession peekedSession))
            {
                failure = Failure.InvalidSession;
                return false;
            }

            if (!TryGetExpectedLength(peeked, bytes, length, out int expected, out failure))
                return false;
            if (length < expected)
            {
                failure = Failure.Truncated;
                return false;
            }
            if (length > expected)
            {
                failure = Failure.TrailingData;
                return false;
            }
            kind = peeked;
            session = peekedSession;
            failure = Failure.None;
            return true;
        }

        /// <summary>
        /// The exact length of a frame of this kind, from the few bytes that decide it. A length
        /// field that cannot be read yet, or that no valid frame has, fails here.
        /// </summary>
        private static bool TryGetExpectedLength(MultiplayerSaveMessageKind kind, byte[] bytes,
            int length, out int expected, out Failure failure)
        {
            expected = 0;
            failure = Failure.None;
            switch (kind)
            {
                case MultiplayerSaveMessageKind.Ask:
                    expected = AskBytes;
                    return true;
                case MultiplayerSaveMessageKind.Upload:
                {
                    if (length < UploadFixedBytes)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    int offset = UploadTotalOffset;
                    uint total = ReadUInt32(bytes, ref offset);
                    offset = UploadChunkIndexOffset;
                    uint index = ReadUInt32(bytes, ref offset);
                    uint chunkLength = ReadUInt32(bytes, ref offset);
                    if (total < 1U || total > (uint)MaximumBodyBytes ||
                        index >= (uint)ChunkCountOf((int)total) ||
                        chunkLength != (uint)ChunkLengthOf((int)total, (int)index))
                    {
                        failure = Failure.InvalidChunk;
                        return false;
                    }
                    expected = UploadFixedBytes + (int)chunkLength;
                    return true;
                }
                case MultiplayerSaveMessageKind.SaveRequest:
                    expected = SaveRequestBytes;
                    return true;
                case MultiplayerSaveMessageKind.SaveResult:
                {
                    if (length < SaveResultFixedBytes)
                    {
                        failure = Failure.Truncated;
                        return false;
                    }
                    switch ((MultiplayerSaveResultStatus)bytes[ResultStatusOffset])
                    {
                        case MultiplayerSaveResultStatus.Started:
                            expected = SaveResultFixedBytes;
                            return true;
                        case MultiplayerSaveResultStatus.Busy:
                        case MultiplayerSaveResultStatus.Rejected:
                            expected = SaveResultFixedBytes + 1 + sizeof(uint);
                            return true;
                        case MultiplayerSaveResultStatus.Accepted:
                            expected = SaveResultFixedBytes + ReferenceBytes;
                            return true;
                        case MultiplayerSaveResultStatus.Failed:
                            if (length <= FailedCountOffset)
                            {
                                failure = Failure.Truncated;
                                return false;
                            }
                            int count = bytes[FailedCountOffset];
                            if (count > MaximumMissingMembers)
                            {
                                failure = Failure.InvalidResult;
                                return false;
                            }
                            expected = FailedCountOffset + 1 + count * sizeof(ulong);
                            return true;
                        default:
                            failure = Failure.InvalidResult;
                            return false;
                    }
                }
                case MultiplayerSaveMessageKind.CutReleased:
                    expected = CutReleasedBytes;
                    return true;
                case MultiplayerSaveMessageKind.LegacyPrepare:
                    expected = LegacyPrepareBytes;
                    return true;
                case MultiplayerSaveMessageKind.LegacyRefusal:
                    expected = LegacyRefusalBytes;
                    return true;
                default:
                    failure = Failure.UnknownKind;
                    return false;
            }
        }

        // --------------------------------------------------------------------
        // Decode

        internal static bool TryDecode(byte[] bytes, int length, out Frame frame,
            out Failure failure)
        {
            frame = null;
            failure = Failure.MissingFrame;
            if (bytes == null || length < 0 || length > bytes.Length) return false;
            if (length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }

            // The frame is frozen before anything is judged, so a caller that reuses its buffer
            // cannot change what the checks below saw.
            byte[] frozen;
            try
            {
                frozen = new byte[length];
                Buffer.BlockCopy(bytes, 0, frozen, 0, length);
            }
            catch (Exception)
            {
                failure = Failure.MissingFrame;
                return false;
            }
            if (!TryPeekHeader(frozen, length, out MultiplayerSaveMessageKind kind,
                    out MultiplayerSaveSession session, out failure)) return false;

            try
            {
                int offset = HeaderBytes;
                Guid roundId = Guid.Empty;
                Guid requestId = Guid.Empty;
                ulong member = 0UL;
                CampaignRevisionReference head = null;
                ulong revision = 0UL;
                int total = 0;
                byte[] digest = null;
                int index = 0;
                byte[] chunk = null;
                MultiplayerSaveResult result = null;
                var outcome = default(MultiplayerSaveCutOutcome);
                int seed = 0;
                byte[] source = null;
                byte reason = 0;

                switch (kind)
                {
                    case MultiplayerSaveMessageKind.Ask:
                        roundId = ReadCanonicalGuid(frozen, ref offset);
                        member = ReadUInt64(frozen, ref offset);
                        head = ReadReference(frozen, ref offset);
                        revision = ReadUInt64(frozen, ref offset);
                        if (head == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        if (!Frame.TryCreateAsk(session, roundId, member, head, revision, out frame))
                        {
                            failure = Failure.InvalidIdentity;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.Upload:
                        roundId = ReadCanonicalGuid(frozen, ref offset);
                        member = ReadUInt64(frozen, ref offset);
                        head = ReadReference(frozen, ref offset);
                        revision = ReadUInt64(frozen, ref offset);
                        total = (int)ReadUInt32(frozen, ref offset);
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        index = (int)ReadUInt32(frozen, ref offset);
                        int chunkLength = (int)ReadUInt32(frozen, ref offset);
                        chunk = ReadFixed(frozen, ref offset, chunkLength);
                        if (head == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        if (!Frame.TryCreateUploadChunk(session, roundId, member, head, revision,
                                total, digest, index, chunk, out frame))
                        {
                            failure = Failure.InvalidIdentity;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.SaveRequest:
                        requestId = ReadCanonicalGuid(frozen, ref offset);
                        if (!Frame.TryCreateSaveRequest(session, requestId, out frame))
                        {
                            failure = Failure.InvalidIdentity;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.SaveResult:
                        requestId = ReadCanonicalGuid(frozen, ref offset);
                        if (!TryReadResult(frozen, ref offset, out result))
                        {
                            failure = Failure.InvalidResult;
                            return false;
                        }
                        if (!Frame.TryCreateSaveResult(session, requestId, result, out frame))
                        {
                            failure = Failure.InvalidResult;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.CutReleased:
                        roundId = ReadCanonicalGuid(frozen, ref offset);
                        outcome = (MultiplayerSaveCutOutcome)ReadByte(frozen, ref offset);
                        if (!Frame.TryCreateCutReleased(session, roundId, outcome, out frame))
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.LegacyPrepare:
                        roundId = ReadCanonicalGuid(frozen, ref offset);
                        member = ReadUInt64(frozen, ref offset);
                        head = ReadReference(frozen, ref offset);
                        revision = ReadUInt64(frozen, ref offset);
                        seed = (int)ReadUInt32(frozen, ref offset);
                        source = ReadFixed(frozen, ref offset, DigestBytes);
                        if (head == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        if (!Frame.TryCreateLegacyPrepare(session, roundId, member, head, revision,
                                seed, source, out frame))
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        break;
                    case MultiplayerSaveMessageKind.LegacyRefusal:
                        roundId = ReadCanonicalGuid(frozen, ref offset);
                        member = ReadUInt64(frozen, ref offset);
                        reason = ReadByte(frozen, ref offset);
                        if (!Frame.TryCreateLegacyRefusal(session, roundId, member, reason, out frame))
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        break;
                    default:
                        failure = Failure.UnknownKind;
                        return false;
                }

                if (offset != frozen.Length)
                {
                    frame = null;
                    failure = Failure.TrailingData;
                    return false;
                }
                failure = Failure.None;
                return true;
            }
            catch (EndOfStreamException)
            {
                frame = null;
                failure = Failure.Truncated;
                return false;
            }
            catch (Exception)
            {
                frame = null;
                failure = Failure.InvalidField;
                return false;
            }
        }

        internal static bool TryDecode(byte[] bytes, out Frame frame, out Failure failure)
        {
            if (bytes == null)
            {
                frame = null;
                failure = Failure.MissingFrame;
                return false;
            }
            return TryDecode(bytes, bytes.Length, out frame, out failure);
        }

        private static bool TryReadResult(byte[] bytes, ref int offset, out MultiplayerSaveResult result)
        {
            result = null;
            var status = (MultiplayerSaveResultStatus)ReadByte(bytes, ref offset);
            switch (status)
            {
                case MultiplayerSaveResultStatus.Started:
                    return MultiplayerSaveResult.TryStarted(out result);
                case MultiplayerSaveResultStatus.Busy:
                case MultiplayerSaveResultStatus.Rejected:
                {
                    var reason = (HostCheckpointReason)ReadByte(bytes, ref offset);
                    uint retryAfter = ReadUInt32(bytes, ref offset);
                    return status == MultiplayerSaveResultStatus.Busy
                        ? MultiplayerSaveResult.TryBusy(reason, retryAfter, out result)
                        : MultiplayerSaveResult.TryRejected(reason, retryAfter, out result);
                }
                case MultiplayerSaveResultStatus.Accepted:
                {
                    CampaignRevisionReference head = ReadReference(bytes, ref offset);
                    return head != null && MultiplayerSaveResult.TryAccepted(head, out result);
                }
                case MultiplayerSaveResultStatus.Failed:
                {
                    var stage = (HostCheckpointStage)ReadByte(bytes, ref offset);
                    var cause = (HostCheckpointCause)ReadByte(bytes, ref offset);
                    var roundCause = (HostCheckpointRoundCause)ReadByte(bytes, ref offset);
                    int count = ReadByte(bytes, ref offset);
                    if (count > MaximumMissingMembers) return false;
                    var missing = new ulong[count];
                    for (int i = 0; i < count; i++) missing[i] = ReadUInt64(bytes, ref offset);
                    return MultiplayerSaveResult.TryFailed(stage, cause, roundCause, missing, out result);
                }
                default:
                    return false;
            }
        }

        // --------------------------------------------------------------------
        // Encode

        /// <summary>
        /// The canonical bytes of a valid frame. A frame that is not valid (one of its values is
        /// out of range, or it was not made by a factory) is refused, never written.
        /// </summary>
        internal static bool TryEncode(Frame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame == null || !frame.IsConsistent()) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Opcode);
                    writer.Write(SchemaVersion);
                    writer.Write((byte)frame.Kind);
                    writer.Write(frame.Session.LobbyId);
                    writer.Write(frame.Session.HostSteamId);
                    writer.Write(frame.Session.SessionEpoch);
                    writer.Write(frame.Session.WorldGenerationId);
                    switch (frame.Kind)
                    {
                        case MultiplayerSaveMessageKind.Ask:
                            WriteBinding(writer, frame);
                            break;
                        case MultiplayerSaveMessageKind.Upload:
                            WriteBinding(writer, frame);
                            writer.Write((uint)frame.TotalLength);
                            writer.Write(frame.CopyBodyDigest());
                            writer.Write((uint)frame.ChunkIndex);
                            writer.Write((uint)frame.ChunkLength);
                            writer.Write(frame.CopyChunk());
                            break;
                        case MultiplayerSaveMessageKind.SaveRequest:
                            WriteCanonicalGuid(writer, frame.RequestId);
                            break;
                        case MultiplayerSaveMessageKind.SaveResult:
                            WriteCanonicalGuid(writer, frame.RequestId);
                            if (!WriteResult(writer, frame.Result)) return false;
                            break;
                        case MultiplayerSaveMessageKind.CutReleased:
                            WriteCanonicalGuid(writer, frame.RoundId);
                            writer.Write((byte)frame.CutOutcome);
                            break;
                        case MultiplayerSaveMessageKind.LegacyPrepare:
                            WriteBinding(writer, frame);
                            writer.Write(frame.WorldSeed);
                            writer.Write(frame.CopySourceDigest());
                            break;
                        case MultiplayerSaveMessageKind.LegacyRefusal:
                            WriteCanonicalGuid(writer, frame.RoundId);
                            writer.Write(frame.MemberSteamId);
                            writer.Write(frame.RefusalReason);
                            break;
                        default:
                            return false;
                    }
                    writer.Flush();
                    if (stream.Length > MaximumFrameBytes) return false;
                    bytes = stream.ToArray();
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static void WriteBinding(BinaryWriter writer, Frame frame)
        {
            WriteCanonicalGuid(writer, frame.RoundId);
            writer.Write(frame.MemberSteamId);
            if (!CampaignLineageCodec.TryEncodeReference(frame.ParentHead, out byte[] head, out _))
                throw new InvalidDataException();
            writer.Write(head);
            writer.Write(frame.ExpectedRevision);
        }

        private static bool WriteResult(BinaryWriter writer, MultiplayerSaveResult result)
        {
            writer.Write((byte)result.Status);
            switch (result.Status)
            {
                case MultiplayerSaveResultStatus.Started:
                    return true;
                case MultiplayerSaveResultStatus.Busy:
                case MultiplayerSaveResultStatus.Rejected:
                    writer.Write((byte)result.Reason);
                    writer.Write(result.RetryAfterMilliseconds);
                    return true;
                case MultiplayerSaveResultStatus.Accepted:
                    if (!CampaignLineageCodec.TryEncodeReference(result.Head, out byte[] head, out _))
                        return false;
                    writer.Write(head);
                    return true;
                case MultiplayerSaveResultStatus.Failed:
                    writer.Write((byte)result.Stage);
                    writer.Write((byte)result.Cause);
                    writer.Write((byte)result.RoundCause);
                    ulong[] missing = result.CopyMissing();
                    writer.Write((byte)missing.Length);
                    for (int i = 0; i < missing.Length; i++) writer.Write(missing[i]);
                    return true;
                default:
                    return false;
            }
        }

        // --------------------------------------------------------------------
        // Values

        /// <summary>SHA-256 of a whole upload body, the digest every chunk repeats.</summary>
        internal static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        internal static bool IsDigest(byte[] value) => value != null && value.Length == DigestBytes;

        /// <summary>Compares two digests without stopping at the first difference.</summary>
        internal static bool DigestEquals(byte[] left, byte[] right)
        {
            if (!IsDigest(left) || !IsDigest(right)) return false;
            int difference = 0;
            for (int i = 0; i < DigestBytes; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        // --------------------------------------------------------------------
        // Readers and writers

        private static CampaignRevisionReference ReadReference(byte[] bytes, ref int offset)
        {
            byte[] encoded = ReadFixed(bytes, ref offset, ReferenceBytes);
            return CampaignLineageCodec.TryDecodeReference(encoded,
                out CampaignRevisionReference reference, out _) ? reference : null;
        }

        private static byte[] ReadFixed(byte[] bytes, ref int offset, int length)
        {
            if (length < 0 || offset < 0 || offset > bytes.Length - length)
                throw new EndOfStreamException();
            var value = new byte[length];
            Buffer.BlockCopy(bytes, offset, value, 0, length);
            offset += length;
            return value;
        }

        private static byte ReadByte(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset >= bytes.Length) throw new EndOfStreamException();
            return bytes[offset++];
        }

        private static uint ReadUInt32(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 4) throw new EndOfStreamException();
            uint value = (uint)bytes[offset] | (uint)bytes[offset + 1] << 8 |
                (uint)bytes[offset + 2] << 16 | (uint)bytes[offset + 3] << 24;
            offset += 4;
            return value;
        }

        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 8) throw new EndOfStreamException();
            ulong value = 0;
            for (int i = 0; i < 8; i++) value |= (ulong)bytes[offset + i] << (i * 8);
            offset += 8;
            return value;
        }

        private static Guid ReadCanonicalGuid(byte[] bytes, ref int offset)
        {
            byte[] value = ReadFixed(bytes, ref offset, GuidBytes);
            Array.Reverse(value, 0, 4);
            Array.Reverse(value, 4, 2);
            Array.Reverse(value, 6, 2);
            return new Guid(value);
        }

        private static void WriteCanonicalGuid(BinaryWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            writer.Write(bytes);
        }
    }
}
