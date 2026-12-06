using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Inner message kinds for the reliable, session-runtime opcode 124 lane.
    /// A decoded frame is untrusted wire data. Decoding never authenticates a
    /// peer, binds an accepted load attempt, pins a selected checkpoint, or
    /// creates received identity-support custody.
    /// </summary>
    internal enum CheckpointTransferMessageKind : byte
    {
        Request = 1,
        Offer = 2,
        Credit = 3,
        Chunk = 4,
        End = 5,
        PassiveResult = 6,
        Cancel = 7,
        SelectedHead = 8,
        SelectedHeadAccepted = 9,
        /// <summary>
        /// Receiver to host only. The receiver's report that it re-hashed its own
        /// installed replica of the offered checkpoint: the reference, the ACK session
        /// GUID the offer froze, and the container and durable revision-index digests
        /// it read back. It is bookkeeping about a replica; it moves no head and
        /// grants nothing, and the host binds it to the authenticated sender.
        /// </summary>
        DurableReplicaAck = 10,
        /// <summary>
        /// Receiver to host only. A returning peer's own claim of its last recorded
        /// character lineage, or an explicit "no claim", bound to the agreed
        /// SelectedHead digest and reference of the transfer attempt. It changes only
        /// the authenticated sender's own claim; the host still decides it against
        /// its own served head. A host reads it (the returning-claim handler) and
        /// answers with <see cref="ReturningDecision"/>. The receiver sends it from its
        /// native-entry probe when it holds a local candidate, or as an explicit no-claim.
        /// </summary>
        ReturningClaim = 11,
        /// <summary>
        /// Host to receiver only. The host's decision about one
        /// <see cref="ReturningClaim"/> of that attempt: a decision code, the refusal
        /// reason of a refusal, and the decided head when the decision installs a
        /// record. Only a host sends it, in answer to a <see cref="ReturningClaim"/>;
        /// no receiver reads it yet, so a receiver ignores it exactly like an unknown
        /// kind.
        /// </summary>
        ReturningDecision = 12
    }

    internal enum CheckpointTransferPassiveResult : byte
    {
        Refused = 0,
        PassiveReplicaInstalled = 1,
        ExactReplicaAvailable = 2
    }

    /// <summary>
    /// The host's answer to a returning peer's claim (inner kind 12). A frame
    /// carries the decided head exactly for <see cref="Current"/>,
    /// <see cref="CarryForward"/> and <see cref="HostNewer"/>, and a reason byte
    /// from 1 to <see cref="CheckpointTransferMessageCodec.MaximumReturningRefusalReason"/>
    /// exactly for <see cref="Refused"/>: a refusal always says why, and nothing
    /// else carries a reason. The codec only checks that domain; the meaning of
    /// each reason belongs to the returning-claim exchange policy.
    /// </summary>
    internal enum CheckpointTransferReturningDecision : byte
    {
        Current = 1,
        CarryForward = 2,
        Refused = 3,
        NoClaim = 4,
        HostNewer = 5
    }

    internal enum CheckpointTransferCancelReason : byte
    {
        Superseded = 1,
        SessionRetired = 2,
        AttemptRetired = 3,
        CapacityUnavailable = 4,
        ProtocolViolation = 5,
        StorageFailure = 6
    }

    /// <summary>
    /// Strict bounded codec for opcode 124. The frame carries only correlation
    /// values supplied by the sender; the receiving transport must independently
    /// authenticate and compare every value against its exact current session,
    /// accepted attempt, transfer phase, and private operation owner.
    /// <para>
    /// Schema 3 (protocol revision 61) adds the optional ACK context to the offer
    /// and inner kind 10. Schema 2 frames are refused as an unknown version.
    /// </para>
    /// </summary>
    internal static class CheckpointTransferMessageCodec
    {
        internal const byte Opcode = 124;
        internal const byte SchemaVersion = 3;
        /// <summary>
        /// Offer-only schema: the v3 body plus one bounded opaque portable
        /// legacy-origin frame. A receiver that has not adopted schema 4 refuses
        /// exactly that offer; ordinary v3 offers keep their old bytes.
        /// </summary>
        internal const byte OriginSchemaVersion = 4;
        internal const int MaximumLegacyOriginBytes = 4096;
        internal const int MaximumChunkBytes = 64 * 1024;
        internal static readonly ulong MaximumContainerBytes = checked(
            (ulong)CheckpointReplicaInstallRecordCodec.MaximumContainerBytes);
        internal const int MaximumOfferBytes = 24 * 1024;
        internal const int MaximumFrameBytes = 66 * 1024;
        private const int DigestBytes = 32;
        private const int MaximumAttemptDescriptorBytes = 512;
        private static readonly byte[] SelectionAgreementDomain =
            Encoding.ASCII.GetBytes("BFTG/CHECKPOINT-SELECTION-AGREEMENT/v1\0");
        private const int CommonBytes = 1 + 1 + 1 + 16 + 6 * 8;
        private const int MaximumSupportBytes = 4 + 1 + CampaignLineageCodec.ReferenceSize +
            2 + CheckpointCampaignIdentitySupportCodec.MaximumCampaignIds * 16 + DigestBytes;

        internal enum Failure
        {
            None,
            MissingFrame,
            Oversized,
            Truncated,
            UnknownOpcode,
            UnknownVersion,
            UnknownKind,
            InvalidCommonIdentity,
            InvalidField,
            InvalidReference,
            InvalidWitness,
            InvalidIdentitySupport,
            TrailingData,
            InvalidAck
        }

        /// <summary>Who may author a kind. Either role may author an <see cref="Either"/> kind.</summary>
        internal enum KindSender : byte
        {
            Host = 1,
            Receiver = 2,
            Either = 3
        }

        /// <summary>
        /// What a frame of a kind may change on the side that reads it. A transfer kind
        /// belongs to one exact transfer attempt. A report kind may change only the
        /// authenticated sender's own replica record, never another peer's, the head,
        /// a character or readiness.
        /// </summary>
        internal enum KindScope : byte
        {
            TransferAttempt = 1,
            OwnReplicaRecord = 2,
            /// <summary>
            /// May change only the authenticated sender's own returning-character
            /// claim for the exact attempt, never another peer's claim, the head, a
            /// character record or readiness.
            /// </summary>
            OwnCharacterClaim = 3
        }

        /// <summary>
        /// One reviewed row of the inner-kind policy: direction, ownership scope and
        /// frame budget. A budget of 0 frames means the transfer state machine bounds
        /// the kind itself.
        /// </summary>
        internal sealed class KindRow
        {
            internal KindRow(CheckpointTransferMessageKind kind, KindSender sender,
                KindScope scope, int maximumFramesPerWindow, float windowSeconds)
            {
                Kind = kind;
                Sender = sender;
                Scope = scope;
                MaximumFramesPerWindow = maximumFramesPerWindow;
                WindowSeconds = windowSeconds;
            }

            internal CheckpointTransferMessageKind Kind { get; }
            internal KindSender Sender { get; }
            internal KindScope Scope { get; }
            internal int MaximumFramesPerWindow { get; }
            internal float WindowSeconds { get; }
            internal bool IsMetered => MaximumFramesPerWindow > 0;
        }

        /// <summary>
        /// A durable replica report's frame budget: a receiver sends one report per
        /// installed row and repeats it at most twice, so eight frames in a minute
        /// from one sender for one checkpoint is generous and still bounded.
        /// </summary>
        internal const int MaximumReplicaAckFramesPerWindow = 8;
        internal const float ReplicaAckWindowSeconds = 60f;

        /// <summary>
        /// A returning claim's frame budget: the same bound as a durable report. A
        /// receiver sends one claim per attempt and repeats it a few times while it
        /// waits for the host's decision, so eight frames in a minute from one sender
        /// is generous and still bounded.
        /// </summary>
        internal const int MaximumReturningClaimFramesPerWindow = 8;
        internal const float ReturningClaimWindowSeconds = 60f;

        /// <summary>The fixed size of the optional returning-peer claim a kind-11 frame carries.</summary>
        internal const int ReturningClaimBytes = 105;

        /// <summary>
        /// The reason bytes a refused kind-12 decision may carry: 1 up to this value, and a
        /// refusal always carries one. The values themselves are the returning-claim
        /// exchange policy's (this codec is linked by suites that do not link it, so it holds
        /// only the domain, and a test pins the two together).
        /// </summary>
        internal const byte MinimumReturningRefusalReason = 1;
        internal const byte MaximumReturningRefusalReason = 8;

        private static readonly KindRow[] KindRows =
        {
            new KindRow(CheckpointTransferMessageKind.Request, KindSender.Receiver, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.Offer, KindSender.Host, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.Credit, KindSender.Receiver, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.Chunk, KindSender.Host, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.End, KindSender.Host, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.PassiveResult, KindSender.Either, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.Cancel, KindSender.Either, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.SelectedHead, KindSender.Host, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.SelectedHeadAccepted, KindSender.Receiver, KindScope.TransferAttempt, 0, 0f),
            new KindRow(CheckpointTransferMessageKind.DurableReplicaAck, KindSender.Receiver, KindScope.OwnReplicaRecord,
                MaximumReplicaAckFramesPerWindow, ReplicaAckWindowSeconds),
            new KindRow(CheckpointTransferMessageKind.ReturningClaim, KindSender.Receiver, KindScope.OwnCharacterClaim,
                MaximumReturningClaimFramesPerWindow, ReturningClaimWindowSeconds),
            new KindRow(CheckpointTransferMessageKind.ReturningDecision, KindSender.Host, KindScope.TransferAttempt, 0, 0f)
        };

        /// <summary>The reviewed policy row of a known kind.</summary>
        internal static bool TryGetKindRow(CheckpointTransferMessageKind kind, out KindRow row)
        {
            for (int index = 0; index < KindRows.Length; index++)
            {
                if (KindRows[index].Kind != kind) continue;
                row = KindRows[index];
                return true;
            }
            row = null;
            return false;
        }

        /// <summary>
        /// Whether a frame of this kind may arrive from this role at this role. A host
        /// reads only what a receiver may author and a receiver only what the host may
        /// author; an unknown kind is never allowed.
        /// </summary>
        internal static bool IsKindAllowed(CheckpointTransferMessageKind kind,
            bool localIsHost, bool senderIsHost)
        {
            if (!TryGetKindRow(kind, out KindRow row) || localIsHost == senderIsHost)
                return false;
            switch (row.Sender)
            {
                case KindSender.Host: return senderIsHost;
                case KindSender.Receiver: return !senderIsHost;
                case KindSender.Either: return true;
                default: return false;
            }
        }

        /// <summary>Immutable plain wire values. Byte array accessors return copies.</summary>
        internal sealed class Frame
        {
            private readonly byte[] digest;
            private readonly byte[] identitySupportDigest;
            private readonly byte[] witnessBytes;
            private readonly byte[] identitySupportBytes;
            private readonly byte[] legacyOriginBytes;
            private readonly byte[] chunkBytes;
            private readonly byte[] ackPackageDigest;
            private readonly byte[] ackTransferDigest;
            private readonly byte[] revisionIndexDigest;
            private readonly byte[] returningClaimBytes;

            private Frame(CheckpointTransferMessageKind kind, Guid transferId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                CampaignRevisionReference reference, ulong totalBytes,
                byte[] ownedDigest, byte[] ownedIdentitySupportDigest,
                byte[] ownedWitnessBytes,
                byte[] ownedIdentitySupportBytes, byte[] ownedLegacyOriginBytes,
                ulong offset, byte[] ownedChunkBytes,
                CheckpointTransferPassiveResult result,
                CheckpointTransferCancelReason cancelReason, AckFields ack = null,
                byte[] ownedReturningClaimBytes = null,
                CheckpointTransferReturningDecision returningDecision = default(CheckpointTransferReturningDecision),
                byte returningRefusalReason = 0)
            {
                Kind = kind;
                TransferId = transferId;
                LobbyId = lobbyId;
                HostSteamId = hostSteamId;
                SessionEpoch = sessionEpoch;
                WorldGenerationId = worldGenerationId;
                LoadId = loadId;
                ReceiverSteamId = receiverSteamId;
                Reference = reference;
                TotalBytes = totalBytes;
                digest = CloneOrNull(ownedDigest);
                identitySupportDigest = CloneOrNull(ownedIdentitySupportDigest);
                witnessBytes = CloneOrNull(ownedWitnessBytes);
                identitySupportBytes = CloneOrNull(ownedIdentitySupportBytes);
                legacyOriginBytes = CloneOrNull(ownedLegacyOriginBytes);
                Offset = offset;
                chunkBytes = CloneOrNull(ownedChunkBytes);
                Result = result;
                CancelReason = cancelReason;
                AckSessionId = ack == null ? Guid.Empty : ack.SessionId;
                ackPackageDigest = CloneOrNull(ack?.PackageDigest);
                ackTransferDigest = CloneOrNull(ack?.TransferDigest);
                revisionIndexDigest = CloneOrNull(ack?.IndexDigest);
                returningClaimBytes = CloneOrNull(ownedReturningClaimBytes);
                ReturningDecisionCode = returningDecision;
                ReturningRefusalReason = returningRefusalReason;
            }

            internal CheckpointTransferMessageKind Kind { get; }
            internal Guid TransferId { get; }
            internal ulong LobbyId { get; }
            internal ulong HostSteamId { get; }
            internal ulong SessionEpoch { get; }
            internal ulong WorldGenerationId { get; }
            internal ulong LoadId { get; }
            internal ulong ReceiverSteamId { get; }
            internal CampaignRevisionReference Reference { get; }
            internal ulong TotalBytes { get; }
            internal ulong Offset { get; }
            internal CheckpointTransferPassiveResult Result { get; }
            internal CheckpointTransferCancelReason CancelReason { get; }
            /// <summary>
            /// The ACK session GUID of an offer that froze ACK context, or of a durable
            /// replica report; <c>Guid.Empty</c> for every other frame.
            /// </summary>
            internal Guid AckSessionId { get; }
            /// <summary>True for an offer that carries the host's frozen ACK context.</summary>
            internal bool HasAckContext => Kind == CheckpointTransferMessageKind.Offer &&
                AckSessionId != Guid.Empty;
            internal byte[] GetAckPackageDigest() => CloneOrNull(ackPackageDigest);
            internal byte[] GetAckTransferDigest() => CloneOrNull(ackTransferDigest);
            /// <summary>The container digest a durable replica report re-hashed.</summary>
            internal byte[] GetInstalledContainerDigest() =>
                Kind == CheckpointTransferMessageKind.DurableReplicaAck ? CloneOrNull(digest) : null;
            internal byte[] GetRevisionIndexDigest() => CloneOrNull(revisionIndexDigest);
            internal byte[] GetDigest() => CloneOrNull(digest);
            internal byte[] GetSelectionAgreementDigest() =>
                Kind == CheckpointTransferMessageKind.SelectedHead ||
                Kind == CheckpointTransferMessageKind.SelectedHeadAccepted
                    ? CloneOrNull(digest) : null;
            /// <summary>
            /// The SelectedHead agreement digest a returning claim or decision is bound
            /// to. It is a separate accessor on purpose: only the selected-head kinds
            /// expose <see cref="GetSelectionAgreementDigest"/>.
            /// </summary>
            internal byte[] GetReturningAgreementDigest() =>
                Kind == CheckpointTransferMessageKind.ReturningClaim ||
                Kind == CheckpointTransferMessageKind.ReturningDecision
                    ? CloneOrNull(digest) : null;
            /// <summary>
            /// True for a returning claim that carries the 105-byte claim; false for the
            /// explicit "no claim" and for every other kind.
            /// </summary>
            internal bool HasReturningClaim => Kind == CheckpointTransferMessageKind.ReturningClaim &&
                returningClaimBytes != null;
            /// <summary>The claim of a returning claim frame, or null for "no claim" and every other kind.</summary>
            internal byte[] GetReturningClaimBytes() =>
                Kind == CheckpointTransferMessageKind.ReturningClaim
                    ? CloneOrNull(returningClaimBytes) : null;
            /// <summary>The host's decision of a returning decision frame; 0 for every other kind.</summary>
            internal CheckpointTransferReturningDecision ReturningDecisionCode { get; }
            /// <summary>The refusal reason of a refused returning decision; 0 for every other frame.</summary>
            internal byte ReturningRefusalReason { get; }
            /// <summary>True for a returning decision that carries the decided head (in <see cref="Reference"/>).</summary>
            internal bool HasDecidedHead => Kind == CheckpointTransferMessageKind.ReturningDecision &&
                Reference != null;
            internal byte[] GetIdentitySupportDigest() => CloneOrNull(identitySupportDigest);
            internal byte[] GetWitnessBytes() => CloneOrNull(witnessBytes);
            internal byte[] GetIdentitySupportBytes() => CloneOrNull(identitySupportBytes);
            /// <summary>True for an offer made under schema 4 that carries a
            /// bounded opaque portable legacy-origin frame.</summary>
            internal bool HasLegacyOrigin => Kind == CheckpointTransferMessageKind.Offer &&
                legacyOriginBytes != null && legacyOriginBytes.Length > 0;
            internal byte[] GetLegacyOriginBytes() => CloneOrNull(legacyOriginBytes);
            internal byte[] GetChunkBytes() => CloneOrNull(chunkBytes);

            /// <summary>
            /// A copy of one already-validated offer with the optional schema-4
            /// origin block. No other kind may carry it.
            /// </summary>
            private Frame WithLegacyOrigin(byte[] ownedLegacyOrigin)
            {
                if (Kind != CheckpointTransferMessageKind.Offer ||
                    !ValidateLegacyOriginBytes(ownedLegacyOrigin,
                        Reference == null ? Guid.Empty : Reference.CampaignId)) return null;
                return new Frame(Kind, TransferId, LobbyId, HostSteamId, SessionEpoch,
                    WorldGenerationId, LoadId, ReceiverSteamId, Reference, TotalBytes,
                    CloneOrNull(digest), CloneOrNull(identitySupportDigest),
                    CloneOrNull(witnessBytes), CloneOrNull(identitySupportBytes),
                    CloneOrNull(ownedLegacyOrigin), Offset, CloneOrNull(chunkBytes),
                    Result, CancelReason,
                    Kind == CheckpointTransferMessageKind.DurableReplicaAck ||
                    HasAckContext
                        ? new AckFields(AckSessionId, GetAckPackageDigest(),
                            GetAckTransferDigest(), GetRevisionIndexDigest())
                        : null);
            }

            internal static bool TryCreateRequest(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.Request, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, 0, null, null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreateOffer(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, CampaignRevisionReference reference,
                ulong totalBytes, byte[] contentDigest, byte[] witness,
                byte[] identitySupport, out Frame frame)
            {
                byte[] supportDigest = identitySupport == null ||
                    identitySupport.Length > MaximumSupportBytes
                    ? null : Hash(identitySupport);
                return TryCreate(CheckpointTransferMessageKind.Offer, transferId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, reference, totalBytes, contentDigest,
                    supportDigest, witness, identitySupport, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);
            }

            /// <summary>An offer with one bounded portable legacy-origin frame.
            /// Null origin keeps the exact v3 bytes.</summary>
            internal static bool TryCreateOffer(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, CampaignRevisionReference reference,
                ulong totalBytes, byte[] contentDigest, byte[] witness,
                byte[] identitySupport, byte[] legacyOrigin, out Frame frame)
            {
                frame = null;
                if (!TryCreateOffer(transferId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, receiverSteamId, reference,
                        totalBytes, contentDigest, witness, identitySupport,
                        out Frame baseFrame)) return false;
                if (legacyOrigin == null)
                {
                    frame = baseFrame;
                    return true;
                }
                frame = baseFrame.WithLegacyOrigin(legacyOrigin);
                return frame != null;
            }

            /// <summary>
            /// An offer that also freezes the host's ACK context for the offered
            /// checkpoint. The package digest must be the offer's content digest.
            /// </summary>
            internal static bool TryCreateOffer(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, CampaignRevisionReference reference,
                ulong totalBytes, byte[] contentDigest, byte[] witness,
                byte[] identitySupport, Guid ackSessionId, byte[] ackPackageDigest,
                byte[] ackTransferDigest, out Frame frame)
            {
                frame = null;
                byte[] supportDigest = identitySupport == null ||
                    identitySupport.Length > MaximumSupportBytes
                    ? null : Hash(identitySupport);
                return TryCreateWithAck(CheckpointTransferMessageKind.Offer, transferId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, reference, totalBytes, contentDigest,
                    supportDigest, witness, identitySupport, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason),
                    new AckFields(ackSessionId, ackPackageDigest, ackTransferDigest, null),
                    out frame);
            }

            /// <summary>An ACK-context offer with one bounded portable origin
            /// frame. Null origin keeps the exact v3 bytes.</summary>
            internal static bool TryCreateOffer(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, CampaignRevisionReference reference,
                ulong totalBytes, byte[] contentDigest, byte[] witness,
                byte[] identitySupport, Guid ackSessionId, byte[] ackPackageDigest,
                byte[] ackTransferDigest, byte[] legacyOrigin, out Frame frame)
            {
                frame = null;
                if (!TryCreateOffer(transferId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, receiverSteamId, reference,
                        totalBytes, contentDigest, witness, identitySupport,
                        ackSessionId, ackPackageDigest, ackTransferDigest,
                        out Frame baseFrame)) return false;
                if (legacyOrigin == null)
                {
                    frame = baseFrame;
                    return true;
                }
                frame = baseFrame.WithLegacyOrigin(legacyOrigin);
                return frame != null;
            }

            /// <summary>
            /// The receiver's durable replica report: the offered reference, the ACK
            /// session GUID its offer froze, and the container and durable
            /// revision-index digests it re-hashed from its own installed replica.
            /// </summary>
            internal static bool TryCreateDurableReplicaAck(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, CampaignRevisionReference reference,
                Guid ackSessionId, byte[] installedContainerDigest,
                byte[] revisionIndexDigest, out Frame frame)
                => TryCreateWithAck(CheckpointTransferMessageKind.DurableReplicaAck,
                    transferId, lobbyId, hostSteamId, sessionEpoch, worldGenerationId,
                    loadId, receiverSteamId, reference, 0, installedContainerDigest,
                    null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason),
                    new AckFields(ackSessionId, null, null, revisionIndexDigest), out frame);

            internal static bool TryCreateCredit(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, ulong persistedThrough,
                out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.Credit, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, 0, null, null, null, null, persistedThrough, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreateChunk(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, ulong offset, byte[] bytes,
                out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.Chunk, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, 0, null, null, null, null, offset, bytes,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreateEnd(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId, ulong totalBytes,
                byte[] contentDigest, out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.End, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, totalBytes, contentDigest, null, null, null, 0,
                    null, default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreatePassiveResult(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId,
                CheckpointTransferPassiveResult result,
                out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.PassiveResult, transferId,
                    lobbyId, hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, 0, null, null, null, null, 0, null, result,
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreateCancel(Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId,
                CheckpointTransferCancelReason reason, out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.Cancel, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, null, 0, null, null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult), reason, out frame);

            internal static bool TryCreateSelectedHead(Guid transferId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                byte[] agreementDigest, out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.SelectedHead,
                    transferId, lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, receiverSteamId, null, 0,
                    agreementDigest, null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            internal static bool TryCreateSelectedHeadAccepted(Guid transferId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                byte[] agreementDigest, out Frame frame)
                => TryCreate(CheckpointTransferMessageKind.SelectedHeadAccepted,
                    transferId, lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, receiverSteamId, null, 0,
                    agreementDigest, null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), out frame);

            /// <summary>
            /// A returning peer's claim for one transfer attempt: the SelectedHead
            /// agreement digest, the agreed reference, and either the 105-byte claim
            /// or null for an explicit "no claim". The factory checks the claim's
            /// structure only; whether it names the sender and the served campaign is
            /// the host's decision, never the codec's.
            /// </summary>
            internal static bool TryCreateReturningClaim(Guid transferId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                byte[] agreementDigest, CampaignRevisionReference reference,
                byte[] claimOrNull, out Frame frame)
                => TryCreateReturning(CheckpointTransferMessageKind.ReturningClaim,
                    transferId, lobbyId, hostSteamId, sessionEpoch, worldGenerationId,
                    loadId, receiverSteamId, agreementDigest, reference, claimOrNull,
                    default(CheckpointTransferReturningDecision), 0, out frame);

            /// <summary>
            /// The host's decision about one returning claim: the SelectedHead
            /// agreement digest, the decision code, the refusal reason (0 unless the
            /// decision is Refused) and the decided head, which must be present
            /// exactly for Current, CarryForward and HostNewer.
            /// </summary>
            internal static bool TryCreateReturningDecision(Guid transferId,
                ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                byte[] agreementDigest, CheckpointTransferReturningDecision decision,
                byte reason, CampaignRevisionReference decidedHeadOrNull,
                out Frame frame)
                => TryCreateReturning(CheckpointTransferMessageKind.ReturningDecision,
                    transferId, lobbyId, hostSteamId, sessionEpoch, worldGenerationId,
                    loadId, receiverSteamId, agreementDigest, decidedHeadOrNull, null,
                    decision, reason, out frame);

            internal static Frame CreateValidatedDecoded(
                CheckpointTransferMessageKind kind, Guid transferId, ulong lobbyId,
                ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
                ulong loadId, ulong receiverSteamId,
                CampaignRevisionReference reference, ulong totalBytes,
                byte[] digest, byte[] supportDigest, byte[] witness,
                byte[] identitySupport, ulong offset, byte[] chunk,
                CheckpointTransferPassiveResult result,
                CheckpointTransferCancelReason cancelReason, AckFields ack = null,
                byte[] legacyOrigin = null, byte[] returningClaim = null,
                byte returningDecision = 0, byte returningRefusalReason = 0)
            {
                if (!IsKnownKind(kind) || !IsValidCommon(transferId, lobbyId,
                        hostSteamId, sessionEpoch, worldGenerationId, loadId,
                        receiverSteamId) ||
                    !ValidateBody(kind, reference, totalBytes, digest,
                        supportDigest, witness, identitySupport, offset, chunk,
                        result, cancelReason, ack, legacyOrigin, returningClaim,
                        returningDecision, returningRefusalReason)) return null;
                return new Frame(kind, transferId, lobbyId, hostSteamId,
                    sessionEpoch, worldGenerationId, loadId, receiverSteamId,
                    reference, totalBytes, digest, supportDigest, witness,
                    identitySupport, legacyOrigin, offset, chunk, result,
                    cancelReason, ack, returningClaim,
                    (CheckpointTransferReturningDecision)returningDecision,
                    returningRefusalReason);
            }

            private static bool TryCreateReturning(CheckpointTransferMessageKind kind,
                Guid transferId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                byte[] agreementDigest, CampaignRevisionReference reference,
                byte[] claim, CheckpointTransferReturningDecision decision,
                byte reason, out Frame frame)
            {
                frame = null;
                if (!IsValidCommon(transferId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, receiverSteamId) ||
                    !ValidateBody(kind, reference, 0, agreementDigest, null, null,
                        null, 0, null, default(CheckpointTransferPassiveResult),
                        default(CheckpointTransferCancelReason), null, null, claim,
                        (byte)decision, reason)) return false;
                frame = new Frame(kind, transferId, lobbyId, hostSteamId,
                    sessionEpoch, worldGenerationId, loadId, receiverSteamId,
                    reference, 0, agreementDigest, null, null, null, null, 0, null,
                    default(CheckpointTransferPassiveResult),
                    default(CheckpointTransferCancelReason), null, claim, decision,
                    reason);
                return true;
            }

            private static bool TryCreate(CheckpointTransferMessageKind kind,
                Guid transferId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                CampaignRevisionReference reference, ulong totalBytes, byte[] digest,
                byte[] supportDigest, byte[] witness, byte[] identitySupport,
                ulong offset, byte[] chunk,
                CheckpointTransferPassiveResult result,
                CheckpointTransferCancelReason cancelReason, out Frame frame)
                => TryCreateWithAck(kind, transferId, lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, receiverSteamId, reference, totalBytes,
                    digest, supportDigest, witness, identitySupport, offset, chunk,
                    result, cancelReason, null, out frame);

            private static bool TryCreateWithAck(CheckpointTransferMessageKind kind,
                Guid transferId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong receiverSteamId,
                CampaignRevisionReference reference, ulong totalBytes, byte[] digest,
                byte[] supportDigest, byte[] witness, byte[] identitySupport,
                ulong offset, byte[] chunk,
                CheckpointTransferPassiveResult result,
                CheckpointTransferCancelReason cancelReason, AckFields ack,
                out Frame frame)
            {
                frame = null;
                if (!IsValidCommon(transferId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, receiverSteamId) ||
                    !ValidateBody(kind, reference, totalBytes, digest, supportDigest, witness,
                        identitySupport, offset, chunk, result, cancelReason, ack))
                    return false;
                frame = new Frame(kind, transferId, lobbyId, hostSteamId,
                    sessionEpoch, worldGenerationId, loadId, receiverSteamId,
                    reference, totalBytes, digest, supportDigest, witness,
                    identitySupport, null, offset,
                    chunk, result, cancelReason, ack);
                return true;
            }
        }

        /// <summary>
        /// The ACK values a frame may carry beyond the shared fields: an offer's frozen
        /// context (the session GUID, the package digest and the transfer identity
        /// digest) or a report's session GUID and revision-index digest.
        /// </summary>
        internal sealed class AckFields
        {
            internal AckFields(Guid sessionId, byte[] packageDigest, byte[] transferDigest,
                byte[] indexDigest)
            {
                SessionId = sessionId;
                PackageDigest = packageDigest;
                TransferDigest = transferDigest;
                IndexDigest = indexDigest;
            }

            internal Guid SessionId { get; }
            internal byte[] PackageDigest { get; }
            internal byte[] TransferDigest { get; }
            internal byte[] IndexDigest { get; }
        }

        internal static bool TryDecode(byte[] bytes, out Frame frame, out Failure failure)
        {
            frame = null;
            failure = Failure.MissingFrame;
            if (bytes == null || bytes.Length < CommonBytes) return false;
            if (bytes.Length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }

            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = Failure.MissingFrame;
                return false;
            }

            try
            {
                int offset = 0;
                if (frozen[offset++] != Opcode)
                {
                    failure = Failure.UnknownOpcode;
                    return false;
                }
                byte version = frozen[offset++];
                if (version != SchemaVersion && version != OriginSchemaVersion)
                {
                    failure = Failure.UnknownVersion;
                    return false;
                }
                CheckpointTransferMessageKind kind =
                    (CheckpointTransferMessageKind)frozen[offset++];
                if (!IsKnownKind(kind))
                {
                    failure = Failure.UnknownKind;
                    return false;
                }
                // Schema 4 exists only for the optional offer origin block; every
                // other kind keeps schema 3 and a version-4 body is unknown.
                if (version == OriginSchemaVersion &&
                    kind != CheckpointTransferMessageKind.Offer)
                {
                    failure = Failure.UnknownVersion;
                    return false;
                }

                Guid transferId = ReadCanonicalGuid(frozen, ref offset);
                ulong lobbyId = ReadUInt64(frozen, ref offset);
                ulong hostSteamId = ReadUInt64(frozen, ref offset);
                ulong sessionEpoch = ReadUInt64(frozen, ref offset);
                ulong worldGenerationId = ReadUInt64(frozen, ref offset);
                ulong loadId = ReadUInt64(frozen, ref offset);
                ulong receiverSteamId = ReadUInt64(frozen, ref offset);
                if (!IsValidCommon(transferId, lobbyId, hostSteamId, sessionEpoch,
                        worldGenerationId, loadId, receiverSteamId))
                {
                    failure = Failure.InvalidCommonIdentity;
                    return false;
                }

                CampaignRevisionReference reference = null;
                ulong totalBytes = 0;
                byte[] digest = null;
                byte[] supportDigest = null;
                byte[] witness = null;
                byte[] support = null;
                byte[] legacyOrigin = null;
                ulong bodyOffset = 0;
                byte[] chunk = null;
                CheckpointTransferPassiveResult result =
                    default(CheckpointTransferPassiveResult);
                CheckpointTransferCancelReason cancelReason =
                    default(CheckpointTransferCancelReason);
                AckFields ack = null;
                byte[] returningClaim = null;
                byte returningDecision = 0;
                byte returningReason = 0;

                switch (kind)
                {
                    case CheckpointTransferMessageKind.Request:
                        break;
                    case CheckpointTransferMessageKind.Offer:
                        reference = ReadReference(frozen, ref offset);
                        if (reference == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        totalBytes = ReadUInt64(frozen, ref offset);
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        supportDigest = ReadFixed(frozen, ref offset, DigestBytes);
                        witness = ReadVariable(frozen, ref offset,
                            CheckpointTransitionWitnessCodec.MaximumEncodedBytes);
                        support = ReadVariable(frozen, ref offset, MaximumSupportBytes);
                        if (version == OriginSchemaVersion)
                            legacyOrigin = ReadVariable(frozen, ref offset,
                                MaximumLegacyOriginBytes);
                        byte ackFlag = ReadByte(frozen, ref offset);
                        if (ackFlag > 1)
                        {
                            failure = Failure.InvalidAck;
                            return false;
                        }
                        if (ackFlag == 1)
                        {
                            Guid ackSessionId = ReadCanonicalGuid(frozen, ref offset);
                            byte[] ackPackage = ReadFixed(frozen, ref offset, DigestBytes);
                            byte[] ackTransfer = ReadFixed(frozen, ref offset, DigestBytes);
                            ack = new AckFields(ackSessionId, ackPackage, ackTransfer, null);
                            if (!ValidateAckContext(ack, digest))
                            {
                                failure = Failure.InvalidAck;
                                return false;
                            }
                        }
                        if (!ValidateOffer(reference, totalBytes, digest, supportDigest,
                                witness, support, legacyOrigin))
                        {
                            failure = Failure.InvalidWitness;
                            return false;
                        }
                        break;
                    case CheckpointTransferMessageKind.Credit:
                        bodyOffset = ReadUInt64(frozen, ref offset);
                        break;
                    case CheckpointTransferMessageKind.Chunk:
                        bodyOffset = ReadUInt64(frozen, ref offset);
                        uint chunkLength = ReadUInt32(frozen, ref offset);
                        if (chunkLength == 0 || chunkLength > MaximumChunkBytes ||
                            (ulong)offset + chunkLength > (ulong)frozen.Length)
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        chunk = new byte[(int)chunkLength];
                        Buffer.BlockCopy(frozen, offset, chunk, 0, chunk.Length);
                        offset += chunk.Length;
                        break;
                    case CheckpointTransferMessageKind.End:
                        totalBytes = ReadUInt64(frozen, ref offset);
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        break;
                    case CheckpointTransferMessageKind.PassiveResult:
                        result = (CheckpointTransferPassiveResult)ReadByte(frozen, ref offset);
                        break;
                    case CheckpointTransferMessageKind.Cancel:
                        cancelReason = (CheckpointTransferCancelReason)ReadByte(frozen, ref offset);
                        break;
                    case CheckpointTransferMessageKind.SelectedHead:
                    case CheckpointTransferMessageKind.SelectedHeadAccepted:
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        break;
                    case CheckpointTransferMessageKind.DurableReplicaAck:
                        reference = ReadReference(frozen, ref offset);
                        if (reference == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        Guid reportSessionId = ReadCanonicalGuid(frozen, ref offset);
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        byte[] reportIndex = ReadFixed(frozen, ref offset, DigestBytes);
                        ack = new AckFields(reportSessionId, null, null, reportIndex);
                        break;
                    case CheckpointTransferMessageKind.ReturningClaim:
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        reference = ReadReference(frozen, ref offset);
                        if (reference == null)
                        {
                            failure = Failure.InvalidReference;
                            return false;
                        }
                        byte claimPresence = ReadByte(frozen, ref offset);
                        if (claimPresence > 1)
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        if (claimPresence == 1)
                        {
                            returningClaim = ReadFixed(frozen, ref offset, ReturningClaimBytes);
                            if (!IsValidReturningClaim(returningClaim))
                            {
                                failure = Failure.InvalidField;
                                return false;
                            }
                        }
                        break;
                    case CheckpointTransferMessageKind.ReturningDecision:
                        digest = ReadFixed(frozen, ref offset, DigestBytes);
                        returningDecision = ReadByte(frozen, ref offset);
                        returningReason = ReadByte(frozen, ref offset);
                        byte headPresence = ReadByte(frozen, ref offset);
                        if (headPresence > 1 || !IsValidReturningDecision(
                                returningDecision, returningReason, headPresence == 1))
                        {
                            failure = Failure.InvalidField;
                            return false;
                        }
                        if (headPresence == 1)
                        {
                            reference = ReadReference(frozen, ref offset);
                            if (reference == null)
                            {
                                failure = Failure.InvalidReference;
                                return false;
                            }
                        }
                        break;
                }

                if (version == OriginSchemaVersion &&
                    (kind != CheckpointTransferMessageKind.Offer ||
                     !ValidateLegacyOriginBytes(legacyOrigin,
                         reference == null ? Guid.Empty : reference.CampaignId)))
                {
                    failure = Failure.InvalidField;
                    return false;
                }
                if (offset != frozen.Length)
                {
                    failure = Failure.TrailingData;
                    return false;
                }
                if (!ValidateBody(kind, reference, totalBytes, digest, supportDigest, witness,
                        support, bodyOffset, chunk, result, cancelReason, ack,
                        legacyOrigin, returningClaim, returningDecision, returningReason))
                {
                    failure = kind == CheckpointTransferMessageKind.DurableReplicaAck
                        ? Failure.InvalidAck : Failure.InvalidField;
                    return false;
                }
                frame = Frame.CreateValidatedDecoded(kind, transferId, lobbyId,
                    hostSteamId, sessionEpoch, worldGenerationId, loadId,
                    receiverSteamId, reference, totalBytes, digest, supportDigest,
                    witness, support, bodyOffset, chunk, result, cancelReason, ack,
                    legacyOrigin, returningClaim, returningDecision, returningReason);
                if (frame == null)
                {
                    failure = Failure.InvalidField;
                    return false;
                }
                failure = Failure.None;
                return true;
            }
            catch (EndOfStreamException)
            {
                failure = Failure.Truncated;
                return false;
            }
            catch (Exception)
            {
                failure = Failure.InvalidField;
                return false;
            }
        }

        internal static bool TryDecode(byte[] bytes, int length,
            out Frame frame, out Failure failure)
        {
            frame = null;
            failure = Failure.MissingFrame;
            if (bytes == null || length < 0 || length > bytes.Length) return false;
            if (length == bytes.Length) return TryDecode(bytes, out frame, out failure);
            if (length > MaximumFrameBytes)
            {
                failure = Failure.Oversized;
                return false;
            }
            if (length < CommonBytes)
            {
                failure = Failure.Truncated;
                return false;
            }

            byte[] exact;
            try
            {
                exact = new byte[length];
                Buffer.BlockCopy(bytes, 0, exact, 0, length);
            }
            catch (Exception)
            {
                failure = Failure.MissingFrame;
                return false;
            }
            return TryDecode(exact, out frame, out failure);
        }

        internal static bool TryEncode(Frame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame == null || !IsValidCommon(frame.TransferId, frame.LobbyId,
                    frame.HostSteamId, frame.SessionEpoch, frame.WorldGenerationId,
                    frame.LoadId, frame.ReceiverSteamId)) return false;
            byte[] digest = frame.GetDigest();
            byte[] supportDigest = frame.GetIdentitySupportDigest();
            byte[] witness = frame.GetWitnessBytes();
            byte[] support = frame.GetIdentitySupportBytes();
            byte[] legacyOrigin = frame.GetLegacyOriginBytes();
            byte[] chunk = frame.GetChunkBytes();
            byte[] returningClaim = frame.GetReturningClaimBytes();
            var ackFields = new AckFields(frame.AckSessionId, frame.GetAckPackageDigest(),
                frame.GetAckTransferDigest(), frame.GetRevisionIndexDigest());
            AckFields ack = frame.Kind == CheckpointTransferMessageKind.DurableReplicaAck ||
                frame.HasAckContext ? ackFields : null;
            if (!ValidateBody(frame.Kind, frame.Reference, frame.TotalBytes,
                    digest, supportDigest, witness, support, frame.Offset, chunk, frame.Result,
                    frame.CancelReason, ack, legacyOrigin, returningClaim,
                    (byte)frame.ReturningDecisionCode, frame.ReturningRefusalReason))
                return false;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Opcode);
                    writer.Write(legacyOrigin == null ? SchemaVersion
                        : OriginSchemaVersion);
                    writer.Write((byte)frame.Kind);
                    WriteCanonicalGuid(writer, frame.TransferId);
                    writer.Write(frame.LobbyId);
                    writer.Write(frame.HostSteamId);
                    writer.Write(frame.SessionEpoch);
                    writer.Write(frame.WorldGenerationId);
                    writer.Write(frame.LoadId);
                    writer.Write(frame.ReceiverSteamId);
                    switch (frame.Kind)
                    {
                        case CheckpointTransferMessageKind.Request:
                            break;
                        case CheckpointTransferMessageKind.Offer:
                            if (!CampaignLineageCodec.TryEncodeReference(frame.Reference,
                                    out byte[] referenceBytes, out _)) return false;
                            writer.Write(referenceBytes);
                            writer.Write(frame.TotalBytes);
                            writer.Write(digest);
                            writer.Write(supportDigest);
                            WriteVariable(writer, witness);
                            WriteVariable(writer, support);
                            if (legacyOrigin != null)
                                WriteVariable(writer, legacyOrigin);
                            if (ack == null) writer.Write((byte)0);
                            else
                            {
                                writer.Write((byte)1);
                                WriteCanonicalGuid(writer, ack.SessionId);
                                writer.Write(ack.PackageDigest);
                                writer.Write(ack.TransferDigest);
                            }
                            break;
                        case CheckpointTransferMessageKind.Credit:
                            writer.Write(frame.Offset);
                            break;
                        case CheckpointTransferMessageKind.Chunk:
                            writer.Write(frame.Offset);
                            writer.Write((uint)chunk.Length);
                            writer.Write(chunk);
                            break;
                        case CheckpointTransferMessageKind.End:
                            writer.Write(frame.TotalBytes);
                            writer.Write(digest);
                            break;
                        case CheckpointTransferMessageKind.PassiveResult:
                            writer.Write((byte)frame.Result);
                            break;
                        case CheckpointTransferMessageKind.Cancel:
                            writer.Write((byte)frame.CancelReason);
                            break;
                        case CheckpointTransferMessageKind.SelectedHead:
                        case CheckpointTransferMessageKind.SelectedHeadAccepted:
                            writer.Write(digest);
                            break;
                        case CheckpointTransferMessageKind.DurableReplicaAck:
                            if (!CampaignLineageCodec.TryEncodeReference(frame.Reference,
                                    out byte[] reportReference, out _)) return false;
                            writer.Write(reportReference);
                            WriteCanonicalGuid(writer, ack.SessionId);
                            writer.Write(digest);
                            writer.Write(ack.IndexDigest);
                            break;
                        case CheckpointTransferMessageKind.ReturningClaim:
                            if (!CampaignLineageCodec.TryEncodeReference(frame.Reference,
                                    out byte[] claimReference, out _)) return false;
                            writer.Write(digest);
                            writer.Write(claimReference);
                            if (returningClaim == null) writer.Write((byte)0);
                            else
                            {
                                writer.Write((byte)1);
                                writer.Write(returningClaim);
                            }
                            break;
                        case CheckpointTransferMessageKind.ReturningDecision:
                            writer.Write(digest);
                            writer.Write((byte)frame.ReturningDecisionCode);
                            writer.Write(frame.ReturningRefusalReason);
                            if (frame.Reference == null) writer.Write((byte)0);
                            else
                            {
                                if (!CampaignLineageCodec.TryEncodeReference(frame.Reference,
                                        out byte[] decidedHead, out _)) return false;
                                writer.Write((byte)1);
                                writer.Write(decidedHead);
                            }
                            break;
                        default:
                            return false;
                    }
                    writer.Flush();
                    if (stream.Length > MaximumFrameBytes ||
                        frame.Kind == CheckpointTransferMessageKind.Offer &&
                        stream.Length > MaximumOfferBytes) return false;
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

        private static bool ValidateBody(CheckpointTransferMessageKind kind,
            CampaignRevisionReference reference, ulong totalBytes, byte[] digest,
            byte[] supportDigest, byte[] witness, byte[] support, ulong offset, byte[] chunk,
            CheckpointTransferPassiveResult result,
            CheckpointTransferCancelReason cancelReason, AckFields ack = null,
            byte[] legacyOrigin = null, byte[] returningClaim = null,
            byte returningDecision = 0, byte returningRefusalReason = 0)
        {
            // Only an offer may carry ACK context and only a report may carry its
            // GUID and index digest; every other kind carries none.
            if (kind != CheckpointTransferMessageKind.Offer &&
                kind != CheckpointTransferMessageKind.DurableReplicaAck && ack != null)
                return false;
            if (kind != CheckpointTransferMessageKind.Offer && legacyOrigin != null)
                return false;
            // Only a returning claim may carry a claim; only a returning decision may
            // carry a decision code or a refusal reason. Every other kind carries none.
            if (kind != CheckpointTransferMessageKind.ReturningClaim && returningClaim != null)
                return false;
            if (kind != CheckpointTransferMessageKind.ReturningDecision &&
                (returningDecision != 0 || returningRefusalReason != 0))
                return false;
            switch (kind)
            {
                case CheckpointTransferMessageKind.Request:
                    return reference == null && totalBytes == 0 && digest == null &&
                        supportDigest == null &&
                        witness == null && support == null && offset == 0 && chunk == null;
                case CheckpointTransferMessageKind.Offer:
                    return ValidateOffer(reference, totalBytes, digest, supportDigest,
                        witness, support, legacyOrigin) &&
                        offset == 0 && chunk == null &&
                        (ack == null || ValidateAckContext(ack, digest));
                case CheckpointTransferMessageKind.Credit:
                    return reference == null && totalBytes == 0 && digest == null &&
                        supportDigest == null &&
                        witness == null && support == null && chunk == null &&
                        offset <= MaximumContainerBytes;
                case CheckpointTransferMessageKind.Chunk:
                    return reference == null && totalBytes == 0 && digest == null &&
                        supportDigest == null &&
                        witness == null && support == null && chunk != null &&
                        chunk.Length > 0 && chunk.Length <= MaximumChunkBytes &&
                        offset <= MaximumContainerBytes &&
                        (ulong)chunk.Length <= MaximumContainerBytes - offset;
                case CheckpointTransferMessageKind.End:
                    return reference == null && totalBytes > 0 &&
                        totalBytes <= MaximumContainerBytes && IsDigest(digest) &&
                        supportDigest == null &&
                        witness == null && support == null && offset == 0 && chunk == null;
                case CheckpointTransferMessageKind.PassiveResult:
                    return reference == null && totalBytes == 0 && digest == null &&
                        supportDigest == null &&
                        witness == null && support == null && offset == 0 && chunk == null &&
                        (result == CheckpointTransferPassiveResult.Refused ||
                         result == CheckpointTransferPassiveResult.PassiveReplicaInstalled ||
                         result == CheckpointTransferPassiveResult.ExactReplicaAvailable);
                case CheckpointTransferMessageKind.Cancel:
                    return reference == null && totalBytes == 0 && digest == null &&
                        supportDigest == null &&
                        witness == null && support == null && offset == 0 && chunk == null &&
                        (byte)cancelReason >= (byte)CheckpointTransferCancelReason.Superseded &&
                        (byte)cancelReason <= (byte)CheckpointTransferCancelReason.StorageFailure;
                case CheckpointTransferMessageKind.SelectedHead:
                case CheckpointTransferMessageKind.SelectedHeadAccepted:
                    return reference == null && totalBytes == 0 && IsDigest(digest) &&
                        supportDigest == null && witness == null && support == null &&
                        offset == 0 && chunk == null;
                case CheckpointTransferMessageKind.DurableReplicaAck:
                    return reference != null && totalBytes == 0 && IsDigest(digest) &&
                        supportDigest == null && witness == null && support == null &&
                        offset == 0 && chunk == null && ack != null &&
                        ack.SessionId != Guid.Empty && ack.PackageDigest == null &&
                        ack.TransferDigest == null && IsDigest(ack.IndexDigest);
                case CheckpointTransferMessageKind.ReturningClaim:
                    return reference != null && totalBytes == 0 && IsDigest(digest) &&
                        supportDigest == null && witness == null && support == null &&
                        offset == 0 && chunk == null &&
                        result == default(CheckpointTransferPassiveResult) &&
                        cancelReason == default(CheckpointTransferCancelReason) &&
                        (returningClaim == null || IsValidReturningClaim(returningClaim));
                case CheckpointTransferMessageKind.ReturningDecision:
                    return totalBytes == 0 && IsDigest(digest) &&
                        supportDigest == null && witness == null && support == null &&
                        offset == 0 && chunk == null &&
                        result == default(CheckpointTransferPassiveResult) &&
                        cancelReason == default(CheckpointTransferCancelReason) &&
                        IsValidReturningDecision(returningDecision,
                            returningRefusalReason, reference != null);
                default:
                    return false;
            }
        }

        /// <summary>
        /// The decision grammar of inner kind 12: a code from 1 to 5, a reason byte
        /// that is 1 to <see cref="MaximumReturningRefusalReason"/> exactly when the
        /// decision is Refused and 0 otherwise, and a decided head that is present
        /// exactly for Current, CarryForward and HostNewer.
        /// </summary>
        private static bool IsValidReturningDecision(byte decision, byte reason,
            bool headPresent)
        {
            if (decision < (byte)CheckpointTransferReturningDecision.Current ||
                decision > (byte)CheckpointTransferReturningDecision.HostNewer) return false;
            bool refused = decision == (byte)CheckpointTransferReturningDecision.Refused;
            if (refused
                ? reason < MinimumReturningRefusalReason || reason > MaximumReturningRefusalReason
                : reason != 0) return false;
            bool installs = decision == (byte)CheckpointTransferReturningDecision.Current ||
                decision == (byte)CheckpointTransferReturningDecision.CarryForward ||
                decision == (byte)CheckpointTransferReturningDecision.HostNewer;
            return installs == headPresent;
        }

        /// <summary>
        /// Structural validation of the optional 105-byte returning-peer claim, the
        /// same checks as the opcode-127 enrollment lane makes of its claim (this
        /// codec is linked by suites that do not link the claim type, so it cannot
        /// reference it): version 1, then a campaign id, a head revision, a head
        /// manifest hash, a character Steam id, a character revision and a character
        /// state digest, none of them zero. Whether the claim names the sender and the
        /// served campaign is the host's decision, never the codec's.
        /// </summary>
        private static bool IsValidReturningClaim(byte[] claim)
        {
            if (claim == null || claim.Length != ReturningClaimBytes || claim[0] != 1)
                return false;
            var campaign = new byte[16];
            Buffer.BlockCopy(claim, 1, campaign, 0, campaign.Length);
            if (new Guid(campaign) == Guid.Empty) return false;
            if (BitConverter.ToUInt64(claim, 17) == 0UL) return false;
            bool headHash = false;
            for (int i = 25; i < 57; i++) headHash |= claim[i] != 0;
            if (!headHash) return false;
            if (BitConverter.ToUInt64(claim, 57) == 0UL) return false;
            if (BitConverter.ToUInt64(claim, 65) == 0UL) return false;
            bool stateDigest = false;
            for (int i = 73; i < ReturningClaimBytes; i++) stateDigest |= claim[i] != 0;
            return stateDigest;
        }

        // The frozen context of an offer: a GUID, a package digest that is the
        // offer's own content digest, and a transfer identity digest. The receiver
        // re-derives the transfer digest from its installed bytes before it reports.
        private static bool ValidateAckContext(AckFields ack, byte[] contentDigest)
        {
            return ack != null && ack.SessionId != Guid.Empty && ack.IndexDigest == null &&
                IsDigest(ack.PackageDigest) && IsDigest(ack.TransferDigest) &&
                IsDigest(contentDigest) && DigestEquals(ack.PackageDigest, contentDigest);
        }

        private static bool ValidateOffer(CampaignRevisionReference reference,
            ulong totalBytes, byte[] digest, byte[] supportDigest, byte[] witness,
            byte[] support, byte[] legacyOrigin)
        {
            if (reference == null || totalBytes == 0 ||
                totalBytes > MaximumContainerBytes || !IsDigest(digest) ||
                !IsDigest(supportDigest) ||
                witness == null || witness.Length == 0 ||
                witness.Length > CheckpointTransitionWitnessCodec.MaximumEncodedBytes ||
                support == null || support.Length == 0 ||
                support.Length > MaximumSupportBytes) return false;
            if (!IsOptionalLegacyOriginForCampaign(legacyOrigin, reference.CampaignId))
                return false;

            if (!CheckpointTransitionWitnessCodec.TryDecode(witness,
                    out CheckpointTransitionWitness decodedWitness, out _) ||
                !reference.Equals(decodedWitness.ChildReference)) return false;
            if (!CheckpointCampaignIdentitySupportCodec.TryDecode(support,
                    out CampaignRevisionReference supportReference,
                    out Guid[] supportIds, out _) ||
                supportIds == null || supportIds.Length == 0 ||
                !reference.Equals(supportReference)) return false;
            return DigestEquals(supportDigest, Hash(support));
        }

        /// <summary>
        /// Checks only the bounded GKLO transfer-frame contract used by opcode
        /// 124. Full evidence decoding, canonicality, ancestry and enrollment
        /// consequences remain the receiver's responsibility.
        /// </summary>
        internal static bool IsOptionalLegacyOriginForCampaign(byte[] origin,
            Guid expectedCampaign)
            => expectedCampaign != Guid.Empty && (origin == null ||
                ValidateLegacyOriginBytes(origin, expectedCampaign));

        private static bool ValidateLegacyOriginBytes(byte[] origin,
            Guid expectedCampaign)
        {
            if (origin == null || origin.Length < 21 ||
                origin.Length > MaximumLegacyOriginBytes ||
                origin[0] != (byte)'G' || origin[1] != (byte)'K' ||
                origin[2] != (byte)'L' || origin[3] != (byte)'O' ||
                origin[4] != 1 || expectedCampaign == Guid.Empty) return false;
            try
            {
                var campaign = new byte[16];
                Buffer.BlockCopy(origin, 5, campaign, 0, campaign.Length);
                return new Guid(campaign) == expectedCampaign;
            }
            catch (Exception) { return false; }
        }

        private static bool IsValidCommon(Guid transferId, ulong lobbyId,
            ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId,
            ulong loadId, ulong receiverSteamId)
            => transferId != Guid.Empty && lobbyId != 0 && hostSteamId != 0 &&
               sessionEpoch != 0 && worldGenerationId != 0 && loadId != 0 &&
               receiverSteamId != 0 && receiverSteamId != hostSteamId;

        private static bool IsKnownKind(CheckpointTransferMessageKind kind)
            => (byte)kind >= (byte)CheckpointTransferMessageKind.Request &&
               (byte)kind <= (byte)CheckpointTransferMessageKind.ReturningDecision;

        /// <summary>
        /// Computes the separate, content-and-attempt agreement identity. The
        /// attempt descriptor must be the canonical bytes produced for the
        /// already admitted immutable attempt; this helper does not authenticate
        /// or mint that admission. It intentionally does not alter the durable,
        /// content-only transfer fingerprint.
        /// </summary>
        internal static bool TryComputeSelectionAgreementDigest(
            byte[] canonicalAttemptDescriptor,
            CampaignRevisionReference reference, ulong containerLength,
            byte[] containerDigest, byte[] witnessBytes,
            byte[] identitySupportDigest, out byte[] agreementDigest)
        {
            agreementDigest = null;
            if (canonicalAttemptDescriptor == null ||
                canonicalAttemptDescriptor.Length == 0 ||
                canonicalAttemptDescriptor.Length > MaximumAttemptDescriptorBytes ||
                reference == null || containerLength == 0 ||
                containerLength > MaximumContainerBytes || !IsDigest(containerDigest) ||
                witnessBytes == null || witnessBytes.Length == 0 ||
                witnessBytes.Length > CheckpointTransitionWitnessCodec.MaximumEncodedBytes ||
                !IsDigest(identitySupportDigest) ||
                !CheckpointTransitionWitnessCodec.TryDecode(witnessBytes,
                    out CheckpointTransitionWitness witness, out _) || witness == null ||
                !reference.Equals(witness.ChildReference) ||
                !CampaignLineageCodec.TryEncodeReference(reference,
                    out byte[] encodedReference, out _)) return false;

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(SelectionAgreementDomain);
                    writer.Write((uint)canonicalAttemptDescriptor.Length);
                    writer.Write(canonicalAttemptDescriptor);
                    writer.Write(encodedReference);
                    writer.Write(containerLength);
                    writer.Write(containerDigest);
                    writer.Write(Hash(witnessBytes));
                    writer.Write(identitySupportDigest);
                    writer.Flush();
                    agreementDigest = Hash(stream.ToArray());
                    return IsDigest(agreementDigest);
                }
            }
            catch (Exception)
            {
                agreementDigest = null;
                return false;
            }
        }

        private static bool IsDigest(byte[] value) => value != null && value.Length == DigestBytes;

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static bool DigestEquals(byte[] left, byte[] right)
        {
            if (!IsDigest(left) || !IsDigest(right)) return false;
            int difference = 0;
            for (int index = 0; index < DigestBytes; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private static CampaignRevisionReference ReadReference(byte[] bytes, ref int offset)
        {
            byte[] encoded = ReadFixed(bytes, ref offset, CampaignLineageCodec.ReferenceSize);
            if (encoded == null ||
                !CampaignLineageCodec.TryDecodeReference(encoded,
                    out CampaignRevisionReference reference, out _)) return null;
            return reference;
        }

        private static byte[] ReadVariable(byte[] bytes, ref int offset, int maximum)
        {
            uint length = ReadUInt32(bytes, ref offset);
            if (length == 0 || length > maximum)
                throw new InvalidDataException();
            if ((ulong)offset + length > (ulong)bytes.Length)
                throw new EndOfStreamException();
            byte[] value = new byte[(int)length];
            Buffer.BlockCopy(bytes, offset, value, 0, value.Length);
            offset += value.Length;
            return value;
        }

        private static byte[] ReadFixed(byte[] bytes, ref int offset, int length)
        {
            if (length < 0 || offset < 0 || offset > bytes.Length - length)
                throw new EndOfStreamException();
            byte[] value = new byte[length];
            Buffer.BlockCopy(bytes, offset, value, 0, length);
            offset += length;
            return value;
        }

        private static byte ReadByte(byte[] bytes, ref int offset)
        {
            if (offset >= bytes.Length) throw new EndOfStreamException();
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
            for (int index = 0; index < 8; index++)
                value |= (ulong)bytes[offset + index] << (index * 8);
            offset += 8;
            return value;
        }

        private static Guid ReadCanonicalGuid(byte[] bytes, ref int offset)
        {
            byte[] value = ReadFixed(bytes, ref offset, 16);
            Array.Reverse(value, 0, 4);
            Array.Reverse(value, 4, 2);
            Array.Reverse(value, 6, 2);
            return new Guid(value);
        }

        private static void WriteVariable(BinaryWriter writer, byte[] bytes)
        {
            writer.Write((uint)bytes.Length);
            writer.Write(bytes);
        }

        private static void WriteCanonicalGuid(BinaryWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            writer.Write(bytes);
        }

        private static byte[] CloneOrNull(byte[] value)
            => value == null ? null : (byte[])value.Clone();
    }
}
