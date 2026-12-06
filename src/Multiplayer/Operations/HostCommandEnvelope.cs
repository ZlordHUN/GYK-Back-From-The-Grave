using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// How the host answered one command. Committed and Rejected are the two
    /// terminal receipt states and are the only answers that carry a result;
    /// every other value tells the sender that no receipt was produced for
    /// this exact request. Zero is deliberately not a disposition, so a
    /// zero-filled or truncated frame can never be read as an answer.
    /// </summary>
    public enum HostCommandDisposition : byte
    {
        Committed = 1,
        Rejected = 2,
        Refused = 3,
        Busy = 4,
        Conflict = 5,
        Indeterminate = 6
    }

    /// <summary>
    /// Closed set of reasons the host declined to reserve an operation. A
    /// refusal leaves no receipt, so each value has to say enough for the
    /// sender to decide between restamping, waiting and giving up without the
    /// host echoing any peer-controlled text. The numeric values are wire
    /// values and must never be renumbered.
    /// </summary>
    public enum HostCommandRefusal : byte
    {
        None = 0,
        StaleCampaignRevision = 1,
        StaleCharacterRevision = 2,
        TriggerMismatch = 3,
        ParentUnavailable = 4,
        UnknownHandler = 5,
        PayloadInvalid = 6,
        Capacity = 7,
        RateLimited = 8,
        NotAdmitted = 9,
        AuthorityUnavailable = 10,
        StaleOperationId = 11,
        EpochMismatch = 12
    }

    /// <summary>
    /// Stable, bounded reasons a host-command request or result could not be
    /// created, encoded or decoded. They never contain peer-controlled bytes,
    /// so they are safe to log for a frame that came from another player.
    /// </summary>
    public enum HostCommandCodecFailure : byte
    {
        None = 0,
        MissingRequest,
        MissingResult,
        MissingReceipt,
        MissingMetadata,
        InvalidMetadata,
        MissingPayload,
        OversizedPayload,
        InvalidAcknowledgedFloor,
        InvalidSemanticIntentId,
        InvalidResultKey,
        InvalidDisposition,
        InvalidRefusal,
        MissingRefusal,
        UnexpectedRefusal,
        UnexpectedReplay,
        InvalidRevision,
        InvalidPayloadFingerprint,
        InvalidResultFingerprint,
        MissingResultFingerprint,
        UnexpectedResultFingerprint,
        ResultFingerprintMismatch,
        MissingResultBytes,
        OversizedResult,
        UnexpectedResultBytes,
        UnsupportedReceiptState,
        MissingFrame,
        TruncatedFrame,
        OversizedFrame,
        TrailingFrameData,
        UnsupportedFrameVersion,
        UnexpectedFrameKind,
        UnsupportedFlags,
        InvalidMetadataLength
    }

    /// <summary>
    /// Shared bounds, wire constants and diagnostics for the universal host
    /// command frames. The bounds are taken from the receipt gate instead of
    /// being restated, because a frame larger than the gate accepts could be
    /// decoded and then never be reserved, and a result larger than the gate
    /// stores could never be replayed byte for byte.
    /// </summary>
    public static class HostCommandContract
    {
        public const byte FrameVersion = 1;
        public const byte RequestFrameKind = 1;
        public const byte ResultFrameKind = 2;

        /// <summary>
        /// Host to member, on opcode 131: a heads notice record, as the head
        /// ledger's notice encoding writes it, behind the frame version and this
        /// kind. It is not a result.
        /// </summary>
        public const byte HeadsNoticeFrameKind = 3;

        /// <summary>
        /// Member to host, on opcode 130: a heads query, with no operation ID.
        /// It carries the member's own actor and epoch and nothing else, and
        /// the host answers only with that member's heads notice on opcode 131.
        /// It is not a request and never reaches the dispatcher. Its bounds are
        /// <see cref="HostCommandHeadsQuery.FrameBytes"/> for the frame.
        /// </summary>
        public const byte HeadsQueryFrameKind = 4;

        /// <summary>
        /// Host to each member, on opcode 131: one scene approval notice (scene.start:v1, decisions 89-92). Its record
        /// is the runner, the scene, the nonce, the session generation and the host's sequence.
        /// </summary>
        public const byte SceneStartNoticeFrameKind = 5;

        /// <summary>
        /// Host to each member, on opcode 131: one zombie worker notice (worker.zombie:v1, notes FI, FL; decision 111) after an
        /// applied link or take. Its record is the zombie notice record, <see cref="Multiplayer.Operations.ZombieWorkerWire"/>.
        /// </summary>
        public const byte ZombieWorkerNoticeFrameKind = 6;

        /// <summary>
        /// Host to each member, on opcode 131: one tavern event notice (decision 113, notes FW to FY) after the host's own tavern
        /// engine visitor move or event visitor spawn. Its record is <see cref="Multiplayer.Operations.TavernEventNoticeWire"/>.
        /// </summary>
        public const byte TavernEventNoticeFrameKind = 7;

        /// <summary>
        /// Host to the admitted initiator, on opcode 131: one tavern event report grant, bound to the session and accepted craft
        /// operation that completed the event graph. Its record is <see cref="Multiplayer.Operations.TavernEventReportGrantWire"/>.
        /// </summary>
        public const byte TavernEventReportGrantFrameKind = 8;

        /// <summary>Member to host, on opcode 130: confirms its exactly-once application of one frame-kind-8 report grant.</summary>
        public const byte TavernEventReportGrantAckFrameKind = 5;

        public const int MaximumPayloadBytes =
            ActorOperationReceiptGate.DefaultMaximumCanonicalPayloadBytes;
        public const int MaximumResultBytes =
            ActorOperationReceiptGate.DefaultMaximumResultBytes;
        public const int FingerprintBytes =
            ActorOperationReceiptGate.FingerprintBytes;
        public const int SemanticIntentIdBytes = 16;

        /// <summary>
        /// Undefined bytes are refused before any combination rule is
        /// applied, so a later protocol value can never be accepted by an
        /// older build as something it merely resembles.
        /// </summary>
        public static bool IsDefined(HostCommandDisposition disposition)
        {
            switch (disposition)
            {
                case HostCommandDisposition.Committed:
                case HostCommandDisposition.Rejected:
                case HostCommandDisposition.Refused:
                case HostCommandDisposition.Busy:
                case HostCommandDisposition.Conflict:
                case HostCommandDisposition.Indeterminate:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefined(HostCommandRefusal refusal)
        {
            switch (refusal)
            {
                case HostCommandRefusal.None:
                case HostCommandRefusal.StaleCampaignRevision:
                case HostCommandRefusal.StaleCharacterRevision:
                case HostCommandRefusal.TriggerMismatch:
                case HostCommandRefusal.ParentUnavailable:
                case HostCommandRefusal.UnknownHandler:
                case HostCommandRefusal.PayloadInvalid:
                case HostCommandRefusal.Capacity:
                case HostCommandRefusal.RateLimited:
                case HostCommandRefusal.NotAdmitted:
                case HostCommandRefusal.AuthorityUnavailable:
                case HostCommandRefusal.StaleOperationId:
                case HostCommandRefusal.EpochMismatch:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Only the two terminal receipt states carry a stored result and its
        /// fingerprint, and only they can be a replay of an earlier answer.
        /// </summary>
        public static bool CarriesReceipt(HostCommandDisposition disposition)
        {
            return disposition == HostCommandDisposition.Committed ||
                   disposition == HostCommandDisposition.Rejected;
        }

        public static string GetDiagnosticCode(HostCommandCodecFailure failure)
        {
            switch (failure)
            {
                case HostCommandCodecFailure.None:
                    return "host_command.ok";
                case HostCommandCodecFailure.MissingRequest:
                    return "host_command.missing_request";
                case HostCommandCodecFailure.MissingResult:
                    return "host_command.missing_result";
                case HostCommandCodecFailure.MissingReceipt:
                    return "host_command.missing_receipt";
                case HostCommandCodecFailure.MissingMetadata:
                    return "host_command.missing_metadata";
                case HostCommandCodecFailure.InvalidMetadata:
                    return "host_command.invalid_metadata";
                case HostCommandCodecFailure.MissingPayload:
                    return "host_command.missing_payload";
                case HostCommandCodecFailure.OversizedPayload:
                    return "host_command.payload_too_large";
                case HostCommandCodecFailure.InvalidAcknowledgedFloor:
                    return "host_command.invalid_acknowledged_floor";
                case HostCommandCodecFailure.InvalidSemanticIntentId:
                    return "host_command.invalid_semantic_intent";
                case HostCommandCodecFailure.InvalidResultKey:
                    return "host_command.invalid_result_key";
                case HostCommandCodecFailure.InvalidDisposition:
                    return "host_command.invalid_disposition";
                case HostCommandCodecFailure.InvalidRefusal:
                    return "host_command.invalid_refusal";
                case HostCommandCodecFailure.MissingRefusal:
                    return "host_command.missing_refusal";
                case HostCommandCodecFailure.UnexpectedRefusal:
                    return "host_command.unexpected_refusal";
                case HostCommandCodecFailure.UnexpectedReplay:
                    return "host_command.unexpected_replay";
                case HostCommandCodecFailure.InvalidRevision:
                    return "host_command.invalid_revision";
                case HostCommandCodecFailure.InvalidPayloadFingerprint:
                    return "host_command.invalid_payload_fingerprint";
                case HostCommandCodecFailure.InvalidResultFingerprint:
                    return "host_command.invalid_result_fingerprint";
                case HostCommandCodecFailure.MissingResultFingerprint:
                    return "host_command.missing_result_fingerprint";
                case HostCommandCodecFailure.UnexpectedResultFingerprint:
                    return "host_command.unexpected_result_fingerprint";
                case HostCommandCodecFailure.ResultFingerprintMismatch:
                    return "host_command.result_fingerprint_mismatch";
                case HostCommandCodecFailure.MissingResultBytes:
                    return "host_command.missing_result_bytes";
                case HostCommandCodecFailure.OversizedResult:
                    return "host_command.result_too_large";
                case HostCommandCodecFailure.UnexpectedResultBytes:
                    return "host_command.unexpected_result_bytes";
                case HostCommandCodecFailure.UnsupportedReceiptState:
                    return "host_command.unsupported_receipt_state";
                case HostCommandCodecFailure.MissingFrame:
                    return "host_command.missing_frame";
                case HostCommandCodecFailure.TruncatedFrame:
                    return "host_command.truncated_frame";
                case HostCommandCodecFailure.OversizedFrame:
                    return "host_command.frame_too_large";
                case HostCommandCodecFailure.TrailingFrameData:
                    return "host_command.trailing_frame_data";
                case HostCommandCodecFailure.UnsupportedFrameVersion:
                    return "host_command.unsupported_frame_version";
                case HostCommandCodecFailure.UnexpectedFrameKind:
                    return "host_command.unexpected_frame_kind";
                case HostCommandCodecFailure.UnsupportedFlags:
                    return "host_command.unsupported_flags";
                case HostCommandCodecFailure.InvalidMetadataLength:
                    return "host_command.invalid_metadata_length";
                default:
                    return "host_command.unknown_failure";
            }
        }

        public static string GetDiagnosticCode(
            HostCommandDisposition disposition)
        {
            switch (disposition)
            {
                case HostCommandDisposition.Committed:
                    return "host_command.committed";
                case HostCommandDisposition.Rejected:
                    return "host_command.rejected";
                case HostCommandDisposition.Refused:
                    return "host_command.refused";
                case HostCommandDisposition.Busy:
                    return "host_command.busy";
                case HostCommandDisposition.Conflict:
                    return "host_command.conflict";
                case HostCommandDisposition.Indeterminate:
                    return "host_command.indeterminate";
                default:
                    return "host_command.unknown_disposition";
            }
        }

        public static string GetDiagnosticCode(HostCommandRefusal refusal)
        {
            switch (refusal)
            {
                case HostCommandRefusal.None:
                    return "host_command.refusal.none";
                case HostCommandRefusal.StaleCampaignRevision:
                    return "host_command.refusal.stale_campaign_revision";
                case HostCommandRefusal.StaleCharacterRevision:
                    return "host_command.refusal.stale_character_revision";
                case HostCommandRefusal.TriggerMismatch:
                    return "host_command.refusal.trigger_mismatch";
                case HostCommandRefusal.ParentUnavailable:
                    return "host_command.refusal.parent_unavailable";
                case HostCommandRefusal.UnknownHandler:
                    return "host_command.refusal.unknown_handler";
                case HostCommandRefusal.PayloadInvalid:
                    return "host_command.refusal.payload_invalid";
                case HostCommandRefusal.Capacity:
                    return "host_command.refusal.capacity";
                case HostCommandRefusal.RateLimited:
                    return "host_command.refusal.rate_limited";
                case HostCommandRefusal.NotAdmitted:
                    return "host_command.refusal.not_admitted";
                case HostCommandRefusal.AuthorityUnavailable:
                    return "host_command.refusal.authority_unavailable";
                case HostCommandRefusal.StaleOperationId:
                    return "host_command.refusal.stale_operation_id";
                case HostCommandRefusal.EpochMismatch:
                    return "host_command.refusal.epoch_mismatch";
                default:
                    return "host_command.refusal.unknown";
            }
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;

            int difference = 0;
            for (int i = 0; i < left.Length; i++)
                difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }

    /// <summary>
    /// One command a player asks the host to execute. It wraps the Phase A
    /// actor-operation metadata unchanged rather than restating actor, epoch,
    /// operation ID, revisions or trigger, so there is exactly one identity
    /// contract. The handler route is the metadata's handler token; a second
    /// command-kind field would be a second thing a peer could make disagree.
    /// A decoded instance is still only a claim: it is not authenticated,
    /// admitted or executable until the host binds it to the transport sender
    /// and the current application epoch and passes it through the receipt
    /// gate.
    /// </summary>
    public sealed class HostCommandRequest
    {
        private readonly byte[] canonicalPayload;
        private readonly byte[] semanticIntentId;

        private HostCommandRequest(
            ActorOperationMetadata metadata,
            byte[] canonicalPayload,
            ulong acknowledgedResultFloor,
            byte[] semanticIntentId)
        {
            Metadata = metadata;
            this.canonicalPayload = canonicalPayload;
            AcknowledgedResultFloor = acknowledgedResultFloor;
            this.semanticIntentId = semanticIntentId;
        }

        public ActorOperationMetadata Metadata { get; }
        public ulong ActorSteamId => Metadata.ActorSteamId;
        public ulong SessionEpoch => Metadata.SessionEpoch;
        public ulong OperationId => Metadata.OperationId;
        public string HandlerToken => Metadata.TriggerIdentity.HandlerToken;

        /// <summary>
        /// Highest operation ID up to which the sender holds every result, or
        /// zero for none. It is a hint that lets the host stop retaining
        /// answers nobody will ask for again; it is always below this
        /// request's own operation ID, because a sender cannot already hold
        /// the answer to the command it is sending.
        /// </summary>
        public ulong AcknowledgedResultFloor { get; }

        public int CanonicalPayloadLength => canonicalPayload.Length;

        /// <summary>
        /// Whether the reserved persistence-scoped intent ID is present. The
        /// field exists so the durable Phase A operation key can be carried
        /// later without another wire revision; nothing may treat it as
        /// identity or authority until that key is defined.
        /// </summary>
        public bool HasSemanticIntentId => semanticIntentId != null;

        public byte[] GetCanonicalPayload()
        {
            return (byte[])canonicalPayload.Clone();
        }

        /// <summary>The reserved intent ID, or null when it is absent.</summary>
        public byte[] GetSemanticIntentId()
        {
            return semanticIntentId == null
                ? null
                : (byte[])semanticIntentId.Clone();
        }

        /// <summary>
        /// The receipt gate's fingerprint of this request's payload, which is
        /// what a result must carry to prove which request it answers.
        /// </summary>
        public byte[] ComputePayloadFingerprint()
        {
            return ActorOperationReceiptGate.ComputePayloadFingerprint(
                canonicalPayload);
        }

        /// <summary>
        /// Create a request from caller-owned values. Both arrays are copied,
        /// so later changes to the caller's buffers cannot alter a request
        /// that has already been fingerprinted or queued for retry. Pass null
        /// for semanticIntentId when it is absent.
        /// </summary>
        public static bool TryCreate(
            ActorOperationMetadata metadata,
            byte[] canonicalPayload,
            ulong acknowledgedResultFloor,
            byte[] semanticIntentId,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure)
        {
            return TryCreate(
                metadata,
                canonicalPayload,
                acknowledgedResultFloor,
                semanticIntentId,
                copyBuffers: true,
                out request,
                out failure);
        }

        /// <summary>
        /// Decoder entry point. The codec has just allocated both arrays from
        /// the frame, so copying them again would only double the largest
        /// allocation a peer can cause; every validation rule is the same.
        /// </summary>
        internal static bool TryCreateFromOwnedBuffers(
            ActorOperationMetadata metadata,
            byte[] canonicalPayload,
            ulong acknowledgedResultFloor,
            byte[] semanticIntentId,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure)
        {
            return TryCreate(
                metadata,
                canonicalPayload,
                acknowledgedResultFloor,
                semanticIntentId,
                copyBuffers: false,
                out request,
                out failure);
        }

        internal void CopyCanonicalPayloadTo(byte[] destination, int offset)
        {
            Buffer.BlockCopy(
                canonicalPayload,
                0,
                destination,
                offset,
                canonicalPayload.Length);
        }

        internal void CopySemanticIntentIdTo(byte[] destination, int offset)
        {
            Buffer.BlockCopy(
                semanticIntentId,
                0,
                destination,
                offset,
                semanticIntentId.Length);
        }

        private static bool TryCreate(
            ActorOperationMetadata metadata,
            byte[] canonicalPayload,
            ulong acknowledgedResultFloor,
            byte[] semanticIntentId,
            bool copyBuffers,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure)
        {
            request = null;
            if (metadata == null)
            {
                failure = HostCommandCodecFailure.MissingMetadata;
                return false;
            }
            if (ActorOperationContract.ValidateMetadataValues(
                    metadata.ActorSteamId,
                    metadata.SessionEpoch,
                    metadata.OperationId,
                    metadata.ParentOperationId,
                    metadata.ExpectedCampaignRevision,
                    metadata.ExpectedCharacterRevision,
                    metadata.TriggerIdentity) != ActorOperationFailure.None)
            {
                failure = HostCommandCodecFailure.InvalidMetadata;
                return false;
            }
            if (canonicalPayload == null)
            {
                failure = HostCommandCodecFailure.MissingPayload;
                return false;
            }
            if (canonicalPayload.Length >
                HostCommandContract.MaximumPayloadBytes)
            {
                failure = HostCommandCodecFailure.OversizedPayload;
                return false;
            }
            if (acknowledgedResultFloor >= metadata.OperationId)
            {
                failure = HostCommandCodecFailure.InvalidAcknowledgedFloor;
                return false;
            }
            if (semanticIntentId != null &&
                !IsValidSemanticIntentId(semanticIntentId))
            {
                failure = HostCommandCodecFailure.InvalidSemanticIntentId;
                return false;
            }

            request = new HostCommandRequest(
                metadata,
                copyBuffers
                    ? (byte[])canonicalPayload.Clone()
                    : canonicalPayload,
                acknowledgedResultFloor,
                semanticIntentId == null || !copyBuffers
                    ? semanticIntentId
                    : (byte[])semanticIntentId.Clone());
            failure = HostCommandCodecFailure.None;
            return true;
        }

        /// <summary>
        /// Zero is reserved for "absent" in every identifier of this
        /// contract, and absence is expressed by the frame flag. An all-zero
        /// ID that claims to be present is therefore refused instead of
        /// creating a second spelling of "no intent ID".
        /// </summary>
        private static bool IsValidSemanticIntentId(byte[] value)
        {
            if (value.Length != HostCommandContract.SemanticIntentIdBytes)
                return false;

            byte aggregate = 0;
            for (int i = 0; i < value.Length; i++)
                aggregate |= value[i];
            return aggregate != 0;
        }
    }

    /// <summary>
    /// The host's single answer to one request, keyed like a receipt by
    /// application epoch, actor and operation ID. It carries the payload
    /// fingerprint of the request it answers, so an answer for one payload
    /// can never be taken for the answer to another payload reusing the same
    /// operation ID, and it carries the durable heads the sender needs to
    /// stamp its next command. The shape is closed: each disposition admits
    /// exactly one combination of refusal, fingerprint and result bytes, so a
    /// value has one encoding and an inconsistent frame cannot be created or
    /// decoded.
    /// </summary>
    public sealed class HostCommandResult
    {
        private readonly byte[] payloadFingerprint;
        private readonly byte[] resultFingerprint;
        private readonly byte[] canonicalResult;

        private HostCommandResult(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            HostCommandDisposition disposition,
            HostCommandRefusal refusal,
            bool replayed,
            ulong campaignRevision,
            ulong characterRevision,
            byte[] payloadFingerprint,
            byte[] resultFingerprint,
            byte[] canonicalResult)
        {
            ActorSteamId = actorSteamId;
            SessionEpoch = sessionEpoch;
            OperationId = operationId;
            Disposition = disposition;
            Refusal = refusal;
            Replayed = replayed;
            CampaignRevision = campaignRevision;
            CharacterRevision = characterRevision;
            this.payloadFingerprint = payloadFingerprint;
            this.resultFingerprint = resultFingerprint;
            this.canonicalResult = canonicalResult;
        }

        public ulong ActorSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong OperationId { get; }
        public HostCommandDisposition Disposition { get; }
        public HostCommandRefusal Refusal { get; }

        /// <summary>
        /// True when the host returned a stored receipt instead of executing.
        /// A replay is otherwise byte-identical to the original answer, so
        /// this bit is the only way to tell a retry from a first execution.
        /// </summary>
        public bool Replayed { get; }

        /// <summary>
        /// Resulting campaign head for Committed and Rejected, the host's
        /// current head for the other dispositions, or zero when the host
        /// could not state one.
        /// </summary>
        public ulong CampaignRevision { get; }

        /// <summary>
        /// Resulting head of the acting character for Committed and Rejected,
        /// its current head for the other dispositions, or zero when the host
        /// could not state one.
        /// </summary>
        public ulong CharacterRevision { get; }

        public bool HasResultFingerprint => resultFingerprint != null;
        public int CanonicalResultLength => canonicalResult.Length;

        public byte[] GetPayloadFingerprint()
        {
            return (byte[])payloadFingerprint.Clone();
        }

        /// <summary>The stored result fingerprint, or null without one.</summary>
        public byte[] GetResultFingerprint()
        {
            return resultFingerprint == null
                ? null
                : (byte[])resultFingerprint.Clone();
        }

        public byte[] GetCanonicalResult()
        {
            return (byte[])canonicalResult.Clone();
        }

        /// <summary>
        /// Whether this answer belongs to exactly that request: same epoch,
        /// actor and operation ID, and the same payload bytes. A sender must
        /// check this before acting on a result, because the receipt key
        /// alone does not distinguish two payloads sent under one ID.
        /// </summary>
        public bool MatchesRequest(HostCommandRequest request)
        {
            return request != null &&
                   ActorSteamId == request.ActorSteamId &&
                   SessionEpoch == request.SessionEpoch &&
                   OperationId == request.OperationId &&
                   HostCommandContract.BytesEqual(
                       payloadFingerprint,
                       request.ComputePayloadFingerprint());
        }

        /// <summary>
        /// Create a result from caller-owned values, copying every array.
        /// Pass null for resultFingerprint when the disposition carries none.
        /// </summary>
        public static bool TryCreate(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            HostCommandDisposition disposition,
            HostCommandRefusal refusal,
            bool replayed,
            ulong campaignRevision,
            ulong characterRevision,
            byte[] payloadFingerprint,
            byte[] resultFingerprint,
            byte[] canonicalResult,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            failure = Validate(
                actorSteamId,
                sessionEpoch,
                operationId,
                disposition,
                refusal,
                replayed,
                campaignRevision,
                characterRevision,
                payloadFingerprint,
                resultFingerprint,
                canonicalResult);
            if (failure != HostCommandCodecFailure.None)
                return false;

            result = new HostCommandResult(
                actorSteamId,
                sessionEpoch,
                operationId,
                disposition,
                refusal,
                replayed,
                campaignRevision,
                characterRevision,
                (byte[])payloadFingerprint.Clone(),
                resultFingerprint == null
                    ? null
                    : (byte[])resultFingerprint.Clone(),
                (byte[])canonicalResult.Clone());
            return true;
        }

        /// <summary>
        /// Turn a terminal gate receipt into the answer for its operation. A
        /// reserved or indeterminate receipt has no result to return and is
        /// refused, so a caller cannot publish a commit that the gate did not
        /// record. The receipt's own fingerprints are reused unchanged, which
        /// is what keeps a replayed answer byte-identical to the original
        /// apart from the replay bit.
        /// </summary>
        public static bool TryFromReceipt(
            ActorOperationReceipt receipt,
            bool replayed,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (receipt == null)
            {
                failure = HostCommandCodecFailure.MissingReceipt;
                return false;
            }
            if (receipt.Metadata == null)
            {
                failure = HostCommandCodecFailure.MissingMetadata;
                return false;
            }

            HostCommandDisposition disposition;
            if (receipt.State == ActorOperationReceiptState.Committed)
                disposition = HostCommandDisposition.Committed;
            else if (receipt.State ==
                     ActorOperationReceiptState.DeterministicallyRejected)
                disposition = HostCommandDisposition.Rejected;
            else
            {
                failure = HostCommandCodecFailure.UnsupportedReceiptState;
                return false;
            }

            return TryCreate(
                receipt.Metadata.ActorSteamId,
                receipt.Metadata.SessionEpoch,
                receipt.Metadata.OperationId,
                disposition,
                HostCommandRefusal.None,
                replayed,
                receipt.ResultingCampaignRevision,
                receipt.ResultingCharacterRevision,
                receipt.GetPayloadFingerprint(),
                receipt.GetResultFingerprint(),
                receipt.GetCanonicalResult(),
                out result,
                out failure);
        }

        /// <summary>
        /// Turn the terminal receipt of an earlier attempt into the answer to a
        /// later request that carries the same semantic intent under another
        /// operation ID. TryFromReceipt answers with the receipt's own
        /// operation ID, which a sender that resent the action under a fresh
        /// one would never match, so this answers under the request's. It is
        /// always a replay, and apart from the operation ID and the replay bit
        /// it is the original answer: the same heads, result and fingerprints.
        ///
        /// A receipt answers only a request of the same epoch and actor and
        /// with the same payload, and a reserved or indeterminate receipt
        /// answers nothing, so the result always matches the request it is
        /// built for and never speaks for another player or another command.
        /// </summary>
        public static bool TryReplayReceiptFor(
            ActorOperationReceipt receipt,
            HostCommandRequest request,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (receipt == null)
            {
                failure = HostCommandCodecFailure.MissingReceipt;
                return false;
            }
            if (receipt.Metadata == null)
            {
                failure = HostCommandCodecFailure.MissingMetadata;
                return false;
            }
            if (request == null)
            {
                failure = HostCommandCodecFailure.MissingRequest;
                return false;
            }

            HostCommandDisposition disposition;
            if (receipt.State == ActorOperationReceiptState.Committed)
                disposition = HostCommandDisposition.Committed;
            else if (receipt.State ==
                     ActorOperationReceiptState.DeterministicallyRejected)
                disposition = HostCommandDisposition.Rejected;
            else
            {
                failure = HostCommandCodecFailure.UnsupportedReceiptState;
                return false;
            }

            if (receipt.Metadata.ActorSteamId != request.ActorSteamId ||
                receipt.Metadata.SessionEpoch != request.SessionEpoch)
            {
                failure = HostCommandCodecFailure.InvalidResultKey;
                return false;
            }
            if (!HostCommandContract.BytesEqual(
                    receipt.GetPayloadFingerprint(),
                    request.ComputePayloadFingerprint()))
            {
                failure = HostCommandCodecFailure.InvalidPayloadFingerprint;
                return false;
            }

            return TryCreate(
                request.ActorSteamId,
                request.SessionEpoch,
                request.OperationId,
                disposition,
                HostCommandRefusal.None,
                true,
                receipt.ResultingCampaignRevision,
                receipt.ResultingCharacterRevision,
                receipt.GetPayloadFingerprint(),
                receipt.GetResultFingerprint(),
                receipt.GetCanonicalResult(),
                out result,
                out failure);
        }

        /// <summary>
        /// Answer for a request the host declined before reserving it. The
        /// key is taken from the request's own metadata so the sender can
        /// match it, and the current heads are returned so a stale sender
        /// can restamp without a separate query. Pass zero for a head the
        /// host cannot state.
        /// </summary>
        public static bool TryCreateRefusal(
            ActorOperationMetadata metadata,
            HostCommandRefusal refusal,
            ulong currentCampaignRevision,
            ulong currentCharacterRevision,
            byte[] payloadFingerprint,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (metadata == null)
            {
                failure = HostCommandCodecFailure.MissingMetadata;
                return false;
            }

            return TryCreate(
                metadata.ActorSteamId,
                metadata.SessionEpoch,
                metadata.OperationId,
                HostCommandDisposition.Refused,
                refusal,
                false,
                currentCampaignRevision,
                currentCharacterRevision,
                payloadFingerprint,
                null,
                new byte[0],
                out result,
                out failure);
        }

        /// <summary>
        /// Answer for a request whose operation ID already has a receipt that
        /// cannot be replayed to it: still executing (Busy), claimed by a
        /// different request (Conflict), or of unknown outcome
        /// (Indeterminate). None of them carries a result, and none is a
        /// permission to execute again.
        /// </summary>
        public static bool TryCreateStatus(
            ActorOperationMetadata metadata,
            HostCommandDisposition disposition,
            ulong currentCampaignRevision,
            ulong currentCharacterRevision,
            byte[] payloadFingerprint,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (metadata == null)
            {
                failure = HostCommandCodecFailure.MissingMetadata;
                return false;
            }
            if (disposition != HostCommandDisposition.Busy &&
                disposition != HostCommandDisposition.Conflict &&
                disposition != HostCommandDisposition.Indeterminate)
            {
                failure = HostCommandCodecFailure.InvalidDisposition;
                return false;
            }

            return TryCreate(
                metadata.ActorSteamId,
                metadata.SessionEpoch,
                metadata.OperationId,
                disposition,
                HostCommandRefusal.None,
                false,
                currentCampaignRevision,
                currentCharacterRevision,
                payloadFingerprint,
                null,
                new byte[0],
                out result,
                out failure);
        }

        /// <summary>
        /// Decoder entry point: the arrays were just allocated from the frame
        /// and are owned by the new instance. Validation is identical to the
        /// public factory, so a frame can never describe a result that the
        /// host could not have created.
        /// </summary>
        internal static bool TryCreateFromOwnedBuffers(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            HostCommandDisposition disposition,
            HostCommandRefusal refusal,
            bool replayed,
            ulong campaignRevision,
            ulong characterRevision,
            byte[] payloadFingerprint,
            byte[] resultFingerprint,
            byte[] canonicalResult,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            failure = Validate(
                actorSteamId,
                sessionEpoch,
                operationId,
                disposition,
                refusal,
                replayed,
                campaignRevision,
                characterRevision,
                payloadFingerprint,
                resultFingerprint,
                canonicalResult);
            if (failure != HostCommandCodecFailure.None)
                return false;

            result = new HostCommandResult(
                actorSteamId,
                sessionEpoch,
                operationId,
                disposition,
                refusal,
                replayed,
                campaignRevision,
                characterRevision,
                payloadFingerprint,
                resultFingerprint,
                canonicalResult);
            return true;
        }

        internal void CopyPayloadFingerprintTo(byte[] destination, int offset)
        {
            Buffer.BlockCopy(
                payloadFingerprint,
                0,
                destination,
                offset,
                payloadFingerprint.Length);
        }

        internal void CopyResultFingerprintTo(byte[] destination, int offset)
        {
            Buffer.BlockCopy(
                resultFingerprint,
                0,
                destination,
                offset,
                resultFingerprint.Length);
        }

        internal void CopyCanonicalResultTo(byte[] destination, int offset)
        {
            Buffer.BlockCopy(
                canonicalResult,
                0,
                destination,
                offset,
                canonicalResult.Length);
        }

        private static HostCommandCodecFailure Validate(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            HostCommandDisposition disposition,
            HostCommandRefusal refusal,
            bool replayed,
            ulong campaignRevision,
            ulong characterRevision,
            byte[] payloadFingerprint,
            byte[] resultFingerprint,
            byte[] canonicalResult)
        {
            if (actorSteamId == 0UL ||
                sessionEpoch == 0UL ||
                operationId == 0UL)
            {
                return HostCommandCodecFailure.InvalidResultKey;
            }
            if (!HostCommandContract.IsDefined(disposition))
                return HostCommandCodecFailure.InvalidDisposition;
            if (!HostCommandContract.IsDefined(refusal))
                return HostCommandCodecFailure.InvalidRefusal;
            if (payloadFingerprint == null ||
                payloadFingerprint.Length !=
                    HostCommandContract.FingerprintBytes)
            {
                return HostCommandCodecFailure.InvalidPayloadFingerprint;
            }
            if (canonicalResult == null)
                return HostCommandCodecFailure.MissingResultBytes;
            if (canonicalResult.Length >
                HostCommandContract.MaximumResultBytes)
            {
                return HostCommandCodecFailure.OversizedResult;
            }
            if (resultFingerprint != null &&
                resultFingerprint.Length !=
                    HostCommandContract.FingerprintBytes)
            {
                return HostCommandCodecFailure.InvalidResultFingerprint;
            }

            if (HostCommandContract.CarriesReceipt(disposition))
            {
                if (refusal != HostCommandRefusal.None)
                    return HostCommandCodecFailure.UnexpectedRefusal;
                if (resultFingerprint == null)
                    return HostCommandCodecFailure.MissingResultFingerprint;
                if (campaignRevision == 0UL || characterRevision == 0UL)
                    return HostCommandCodecFailure.InvalidRevision;

                // The fingerprint is redundant with the bytes on purpose: it
                // is what the receipt stores, and checking it here means a
                // frame whose result was altered in transit or assembled from
                // two different receipts is refused before anything acts on it.
                if (!HostCommandContract.BytesEqual(
                        resultFingerprint,
                        ActorOperationReceiptGate.ComputeResultFingerprint(
                            canonicalResult)))
                {
                    return HostCommandCodecFailure.ResultFingerprintMismatch;
                }
                return HostCommandCodecFailure.None;
            }

            if (disposition == HostCommandDisposition.Refused)
            {
                if (refusal == HostCommandRefusal.None)
                    return HostCommandCodecFailure.MissingRefusal;
            }
            else if (refusal != HostCommandRefusal.None)
            {
                return HostCommandCodecFailure.UnexpectedRefusal;
            }

            if (replayed)
                return HostCommandCodecFailure.UnexpectedReplay;
            if (resultFingerprint != null)
                return HostCommandCodecFailure.UnexpectedResultFingerprint;
            if (canonicalResult.Length != 0)
                return HostCommandCodecFailure.UnexpectedResultBytes;
            return HostCommandCodecFailure.None;
        }
    }
}
