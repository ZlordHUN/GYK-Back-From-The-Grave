using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Stable, bounded reasons for rejecting actor-operation metadata. These
    /// values are safe to use in diagnostics without including peer-controlled
    /// trigger text or payload data.
    /// </summary>
    public enum ActorOperationFailure
    {
        None,
        MissingMetadata,
        InvalidActorSteamId,
        InvalidSessionEpoch,
        InvalidOperationId,
        InvalidParentOperationId,
        InvalidCampaignRevision,
        InvalidCharacterRevision,
        InvalidTriggerIdentity,
        InvalidAuthenticatedActor,
        InvalidCurrentSessionEpoch,
        InvalidCurrentCampaignRevision,
        InvalidCurrentCharacterRevision,
        InvalidExpectedTriggerIdentity,
        InvalidAuthorizedParentOperationId,
        MissingIdentityContext,
        ActorMismatch,
        SessionEpochMismatch,
        ParentOperationMismatch,
        CampaignRevisionMismatch,
        CharacterRevisionMismatch,
        TriggerIdentityMismatch,
        UnsupportedWireVersion,
        MalformedEnvelope,
        OversizedEnvelope,
        TrailingEnvelopeData
    }

    /// <summary>
    /// Exact trigger provenance for one typed operation handler. HandlerToken is
    /// a closed, versioned code-owned route. ProducerDigest is the SHA-256 digest
    /// of the handler's canonical producer tuple (for example catalog, entity,
    /// transition/effect ordinal, and canonical target key). The authority must
    /// re-resolve that tuple from the typed payload and compare this identity;
    /// neither component authorizes a mutation by itself.
    /// </summary>
    public sealed class ActorOperationTriggerIdentity :
        IEquatable<ActorOperationTriggerIdentity>
    {
        public const int ProducerDigestBytes = 32;

        private readonly byte[] producerDigest;

        private ActorOperationTriggerIdentity(
            string handlerToken,
            byte[] producerDigest)
        {
            HandlerToken = handlerToken;
            this.producerDigest = (byte[])producerDigest.Clone();
        }

        public string HandlerToken { get; }

        public byte[] GetProducerDigest()
        {
            return (byte[])producerDigest.Clone();
        }

        public static bool TryCreate(
            string handlerToken,
            byte[] producerDigest,
            out ActorOperationTriggerIdentity identity,
            out ActorOperationFailure failure)
        {
            identity = null;
            if (!ActorOperationContract.IsCanonicalHandlerToken(handlerToken) ||
                !HasValidProducerDigest(producerDigest))
            {
                failure = ActorOperationFailure.InvalidTriggerIdentity;
                return false;
            }

            identity = new ActorOperationTriggerIdentity(
                handlerToken,
                producerDigest);
            failure = ActorOperationFailure.None;
            return true;
        }

        public bool Equals(ActorOperationTriggerIdentity other)
        {
            if (object.ReferenceEquals(other, null) ||
                !string.Equals(
                    HandlerToken,
                    other.HandlerToken,
                    StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < ProducerDigestBytes; i++)
            {
                if (producerDigest[i] != other.producerDigest[i])
                    return false;
            }
            return true;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as ActorOperationTriggerIdentity);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                for (int i = 0; i < HandlerToken.Length; i++)
                    hash = (hash * 31) ^ HandlerToken[i];
                for (int i = 0; i < ProducerDigestBytes; i++)
                    hash = (hash * 31) ^ producerDigest[i];
                return hash;
            }
        }

        public static bool operator ==(
            ActorOperationTriggerIdentity left,
            ActorOperationTriggerIdentity right)
        {
            if (object.ReferenceEquals(left, right))
                return true;
            return !object.ReferenceEquals(left, null) && left.Equals(right);
        }

        public static bool operator !=(
            ActorOperationTriggerIdentity left,
            ActorOperationTriggerIdentity right)
        {
            return !(left == right);
        }

        internal void CopyProducerDigestTo(byte[] destination, int offset)
        {
            Array.Copy(
                producerDigest,
                0,
                destination,
                offset,
                ProducerDigestBytes);
        }

        internal static bool IsValid(ActorOperationTriggerIdentity identity)
        {
            return !object.ReferenceEquals(identity, null) &&
                   ActorOperationContract.IsCanonicalHandlerToken(
                       identity.HandlerToken) &&
                   HasValidProducerDigest(identity.producerDigest);
        }

        private static bool HasValidProducerDigest(byte[] value)
        {
            if (value == null || value.Length != ProducerDigestBytes)
                return false;

            byte aggregate = 0;
            for (int i = 0; i < value.Length; i++)
                aggregate |= value[i];
            return aggregate != 0;
        }
    }

    /// <summary>
    /// Transport-neutral metadata carried by every authoritative actor
    /// operation. An instance decoded from a peer is still only a claim. It
    /// becomes trusted only after the two-stage admission path binds it to the
    /// admitted sender and current application-session epoch, performs receipt
    /// lookup, and then checks the exact expected heads, parent evidence, and
    /// the typed handler's expected trigger identity. The two expected
    /// revisions are session heads, the per-session counters of the host's
    /// head source (decision D1 of HOST_COMMAND_PATH.md); they are never
    /// durable checkpoint revisions.
    /// </summary>
    public sealed class ActorOperationMetadata : IEquatable<ActorOperationMetadata>
    {
        private ActorOperationMetadata(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            ulong? parentOperationId,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ActorOperationTriggerIdentity triggerIdentity)
        {
            ActorSteamId = actorSteamId;
            SessionEpoch = sessionEpoch;
            OperationId = operationId;
            ParentOperationId = parentOperationId;
            ExpectedCampaignRevision = expectedCampaignRevision;
            ExpectedCharacterRevision = expectedCharacterRevision;
            TriggerIdentity = triggerIdentity;
        }

        public ulong ActorSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong OperationId { get; }
        public ulong? ParentOperationId { get; }
        public ulong ExpectedCampaignRevision { get; }
        public ulong ExpectedCharacterRevision { get; }
        public ActorOperationTriggerIdentity TriggerIdentity { get; }
        public bool HasParentOperationId => ParentOperationId.HasValue;

        public bool Equals(ActorOperationMetadata other)
        {
            return !object.ReferenceEquals(other, null) &&
                   ActorSteamId == other.ActorSteamId &&
                   SessionEpoch == other.SessionEpoch &&
                   OperationId == other.OperationId &&
                   ParentOperationId == other.ParentOperationId &&
                   ExpectedCampaignRevision ==
                       other.ExpectedCampaignRevision &&
                   ExpectedCharacterRevision ==
                       other.ExpectedCharacterRevision &&
                   TriggerIdentity == other.TriggerIdentity;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as ActorOperationMetadata);
        }

        /// <summary>
        /// Stable value hash for in-process maps and receipt comparisons. Durable
        /// receipt keys must still store the full epoch, actor, and operation ID;
        /// this 32-bit hash is never an authority token or payload digest.
        /// </summary>
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = CombineHash(hash, ActorSteamId);
                hash = CombineHash(hash, SessionEpoch);
                hash = CombineHash(hash, OperationId);
                hash = CombineHash(
                    hash,
                    ParentOperationId.HasValue
                        ? ParentOperationId.Value
                        : 0UL);
                hash = CombineHash(hash, ExpectedCampaignRevision);
                hash = CombineHash(hash, ExpectedCharacterRevision);
                hash = (hash * 31) ^ TriggerIdentity.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(
            ActorOperationMetadata left,
            ActorOperationMetadata right)
        {
            if (object.ReferenceEquals(left, right))
                return true;
            return !object.ReferenceEquals(left, null) && left.Equals(right);
        }

        public static bool operator !=(
            ActorOperationMetadata left,
            ActorOperationMetadata right)
        {
            return !(left == right);
        }

        public static bool TryCreate(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            ulong? parentOperationId,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ActorOperationTriggerIdentity triggerIdentity,
            out ActorOperationMetadata metadata,
            out ActorOperationFailure failure)
        {
            metadata = null;
            failure = ActorOperationContract.ValidateMetadataValues(
                actorSteamId,
                sessionEpoch,
                operationId,
                parentOperationId,
                expectedCampaignRevision,
                expectedCharacterRevision,
                triggerIdentity);
            if (failure != ActorOperationFailure.None)
                return false;

            metadata = new ActorOperationMetadata(
                actorSteamId,
                sessionEpoch,
                operationId,
                parentOperationId,
                expectedCampaignRevision,
                expectedCharacterRevision,
                triggerIdentity);
            return true;
        }

        private static int CombineHash(int hash, ulong value)
        {
            unchecked
            {
                return (hash * 31) ^
                       (int)value ^
                       (int)(value >> 32);
            }
        }
    }

    /// <summary>
    /// Immutable identity scope created after structural, actor, and application
    /// session checks. A receipt store uses this scope before revision checks so
    /// an exact retry can return its original result after a successful operation
    /// advanced either head. This is not permission to execute a new
    /// operation.
    /// </summary>
    public sealed class ActorOperationIdentityContext
    {
        private ActorOperationIdentityContext(ActorOperationMetadata metadata)
        {
            Metadata = metadata;
        }

        public ActorOperationMetadata Metadata { get; }
        public ulong AuthenticatedActorSteamId => Metadata.ActorSteamId;
        public ulong SessionEpoch => Metadata.SessionEpoch;
        public ulong OperationId => Metadata.OperationId;

        /// <summary>
        /// Bind the peer's actor assertion to the admitted transport principal and
        /// a host-owned application epoch. The epoch must not be substituted with
        /// a peer-local route nonce or diagnostic session label.
        /// </summary>
        public static bool TryAuthenticate(
            ActorOperationMetadata metadata,
            ulong authenticatedActorSteamId,
            ulong currentSessionEpoch,
            out ActorOperationIdentityContext identity,
            out ActorOperationFailure failure)
        {
            identity = null;

            if (metadata == null)
            {
                failure = ActorOperationFailure.MissingMetadata;
                return false;
            }

            failure = ActorOperationContract.ValidateMetadataValues(
                metadata.ActorSteamId,
                metadata.SessionEpoch,
                metadata.OperationId,
                metadata.ParentOperationId,
                metadata.ExpectedCampaignRevision,
                metadata.ExpectedCharacterRevision,
                metadata.TriggerIdentity);
            if (failure != ActorOperationFailure.None)
                return false;

            if (authenticatedActorSteamId == 0UL)
            {
                failure = ActorOperationFailure.InvalidAuthenticatedActor;
                return false;
            }
            if (currentSessionEpoch == 0UL)
            {
                failure = ActorOperationFailure.InvalidCurrentSessionEpoch;
                return false;
            }
            if (metadata.ActorSteamId != authenticatedActorSteamId)
            {
                failure = ActorOperationFailure.ActorMismatch;
                return false;
            }
            if (metadata.SessionEpoch != currentSessionEpoch)
            {
                failure = ActorOperationFailure.SessionEpochMismatch;
                return false;
            }

            identity = new ActorOperationIdentityContext(metadata);
            failure = ActorOperationFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Immutable context authorized to execute one new operation. It can only be
    /// created from an authenticated identity after the caller has performed its
    /// receipt lookup. The private constructor keeps peer metadata from becoming
    /// executable merely because it decoded successfully.
    /// </summary>
    public sealed class ActorOperationContext
    {
        private ActorOperationContext(ActorOperationIdentityContext identity)
        {
            Identity = identity;
        }

        public ActorOperationIdentityContext Identity { get; }
        public ActorOperationMetadata Metadata => Identity.Metadata;
        public ulong AuthenticatedActorSteamId =>
            Identity.AuthenticatedActorSteamId;
        public ulong SessionEpoch => Metadata.SessionEpoch;
        public ulong OperationId => Metadata.OperationId;
        public ulong? ParentOperationId => Metadata.ParentOperationId;
        public ulong ExpectedCampaignRevision =>
            Metadata.ExpectedCampaignRevision;
        public ulong ExpectedCharacterRevision =>
            Metadata.ExpectedCharacterRevision;
        public ActorOperationTriggerIdentity TriggerIdentity =>
            Metadata.TriggerIdentity;
        public bool HasParentOperationId => Metadata.HasParentOperationId;

        /// <summary>
        /// Authorize a new operation after receipt lookup reported that its
        /// (epoch, actor, operation ID) key is new. Every value in this call is
        /// authority-owned and must be resolved independently of the peer
        /// envelope. Revision zero is reserved for a head the host cannot state.
        /// For a child operation, authorizedParentOperationId must come from a
        /// validated parent context or receipt in the same actor/epoch scope.
        /// </summary>
        internal static bool TryCreateAfterReceiptMiss(
            ActorOperationIdentityContext identity,
            ulong currentSessionEpoch,
            ulong currentCampaignRevision,
            ulong currentCharacterRevision,
            ActorOperationTriggerIdentity expectedTriggerIdentity,
            ulong? authorizedParentOperationId,
            out ActorOperationContext context,
            out ActorOperationFailure failure)
        {
            context = null;
            if (identity == null)
            {
                failure = ActorOperationFailure.MissingIdentityContext;
                return false;
            }
            if (currentSessionEpoch == 0UL)
            {
                failure = ActorOperationFailure.InvalidCurrentSessionEpoch;
                return false;
            }
            if (identity.SessionEpoch != currentSessionEpoch)
            {
                failure = ActorOperationFailure.SessionEpochMismatch;
                return false;
            }
            if (currentCampaignRevision == 0UL)
            {
                failure = ActorOperationFailure.InvalidCurrentCampaignRevision;
                return false;
            }
            if (currentCharacterRevision == 0UL)
            {
                failure = ActorOperationFailure.InvalidCurrentCharacterRevision;
                return false;
            }
            if (!ActorOperationTriggerIdentity.IsValid(expectedTriggerIdentity))
            {
                failure = ActorOperationFailure.InvalidExpectedTriggerIdentity;
                return false;
            }
            if (authorizedParentOperationId.HasValue &&
                (authorizedParentOperationId.Value == 0UL ||
                 authorizedParentOperationId.Value == identity.OperationId))
            {
                failure =
                    ActorOperationFailure.InvalidAuthorizedParentOperationId;
                return false;
            }

            ActorOperationMetadata metadata = identity.Metadata;
            if (metadata.ParentOperationId != authorizedParentOperationId)
            {
                failure = ActorOperationFailure.ParentOperationMismatch;
                return false;
            }
            if (metadata.ExpectedCampaignRevision != currentCampaignRevision)
            {
                failure = ActorOperationFailure.CampaignRevisionMismatch;
                return false;
            }
            if (metadata.ExpectedCharacterRevision != currentCharacterRevision)
            {
                failure = ActorOperationFailure.CharacterRevisionMismatch;
                return false;
            }
            if (metadata.TriggerIdentity != expectedTriggerIdentity)
            {
                failure = ActorOperationFailure.TriggerIdentityMismatch;
                return false;
            }

            context = new ActorOperationContext(identity);
            failure = ActorOperationFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Versioned invariants shared by in-process, persisted, and network adapters.
    /// The contract intentionally has no Steamworks, Unity, lobby, or transport
    /// dependency.
    /// </summary>
    public static class ActorOperationContract
    {
        public const byte WireVersion = 1;
        public const int MaxHandlerTokenLength = 128;

        internal static ActorOperationFailure ValidateMetadataValues(
            ulong actorSteamId,
            ulong sessionEpoch,
            ulong operationId,
            ulong? parentOperationId,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            ActorOperationTriggerIdentity triggerIdentity)
        {
            if (actorSteamId == 0UL)
                return ActorOperationFailure.InvalidActorSteamId;
            if (sessionEpoch == 0UL)
                return ActorOperationFailure.InvalidSessionEpoch;
            if (operationId == 0UL)
                return ActorOperationFailure.InvalidOperationId;
            if (parentOperationId.HasValue &&
                (parentOperationId.Value == 0UL ||
                 parentOperationId.Value == operationId))
            {
                return ActorOperationFailure.InvalidParentOperationId;
            }
            if (expectedCampaignRevision == 0UL)
                return ActorOperationFailure.InvalidCampaignRevision;
            if (expectedCharacterRevision == 0UL)
                return ActorOperationFailure.InvalidCharacterRevision;
            if (!ActorOperationTriggerIdentity.IsValid(triggerIdentity))
                return ActorOperationFailure.InvalidTriggerIdentity;

            return ActorOperationFailure.None;
        }

        /// <summary>
        /// Handler tokens are exact, versioned, code-owned routes, not raw script
        /// names, expressions, catalog IDs, display text, or peer-controlled
        /// content. The grammar is domain.handler[:sub-handler]:vN using
        /// lower-case ASCII, with one domain, one handler, at most one
        /// sub-handler, and one canonical nonzero decimal version.
        /// </summary>
        public static bool IsCanonicalHandlerToken(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > MaxHandlerTokenLength)
            {
                return false;
            }

            int versionSeparator = value.LastIndexOf(":v", StringComparison.Ordinal);
            if (versionSeparator <= 0 || versionSeparator + 2 >= value.Length)
            {
                return false;
            }

            int subHandlerSeparator = value.IndexOf(':');
            if (subHandlerSeparator == versionSeparator)
                subHandlerSeparator = -1;
            else if (subHandlerSeparator < 0 ||
                     value.IndexOf(':', subHandlerSeparator + 1) !=
                         versionSeparator)
            {
                return false;
            }

            int routeEnd = subHandlerSeparator >= 0
                ? subHandlerSeparator
                : versionSeparator;
            int handlerSeparator = value.IndexOf('.');
            if (handlerSeparator <= 0 ||
                handlerSeparator >= routeEnd - 1 ||
                value.IndexOf('.', handlerSeparator + 1) >= 0 ||
                !IsTokenSegment(value, 0, handlerSeparator) ||
                !IsTokenSegment(
                    value,
                    handlerSeparator + 1,
                    routeEnd - handlerSeparator - 1))
            {
                return false;
            }

            if (subHandlerSeparator >= 0 &&
                !IsTokenSegment(
                    value,
                    subHandlerSeparator + 1,
                    versionSeparator - subHandlerSeparator - 1))
            {
                return false;
            }

            for (int i = versionSeparator + 2; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                    return false;
            }
            return value[versionSeparator + 2] != '0';
        }

        public static string GetDiagnosticCode(ActorOperationFailure failure)
        {
            switch (failure)
            {
                case ActorOperationFailure.None:
                    return "actor_operation.ok";
                case ActorOperationFailure.MissingMetadata:
                    return "actor_operation.missing_metadata";
                case ActorOperationFailure.InvalidActorSteamId:
                    return "actor_operation.invalid_actor";
                case ActorOperationFailure.InvalidSessionEpoch:
                    return "actor_operation.invalid_epoch";
                case ActorOperationFailure.InvalidOperationId:
                    return "actor_operation.invalid_id";
                case ActorOperationFailure.InvalidParentOperationId:
                    return "actor_operation.invalid_parent";
                case ActorOperationFailure.InvalidCampaignRevision:
                    return "actor_operation.invalid_campaign_revision";
                case ActorOperationFailure.InvalidCharacterRevision:
                    return "actor_operation.invalid_character_revision";
                case ActorOperationFailure.InvalidTriggerIdentity:
                    return "actor_operation.invalid_trigger";
                case ActorOperationFailure.InvalidAuthenticatedActor:
                    return "actor_operation.authority_actor_unavailable";
                case ActorOperationFailure.InvalidCurrentSessionEpoch:
                    return "actor_operation.authority_epoch_unavailable";
                case ActorOperationFailure.InvalidCurrentCampaignRevision:
                    return "actor_operation.authority_campaign_unavailable";
                case ActorOperationFailure.InvalidCurrentCharacterRevision:
                    return "actor_operation.authority_character_unavailable";
                case ActorOperationFailure.InvalidExpectedTriggerIdentity:
                    return "actor_operation.authority_trigger_invalid";
                case ActorOperationFailure.InvalidAuthorizedParentOperationId:
                    return "actor_operation.authority_parent_invalid";
                case ActorOperationFailure.MissingIdentityContext:
                    return "actor_operation.missing_identity_context";
                case ActorOperationFailure.ActorMismatch:
                    return "actor_operation.actor_mismatch";
                case ActorOperationFailure.SessionEpochMismatch:
                    return "actor_operation.epoch_mismatch";
                case ActorOperationFailure.ParentOperationMismatch:
                    return "actor_operation.parent_mismatch";
                case ActorOperationFailure.CampaignRevisionMismatch:
                    return "actor_operation.campaign_revision_mismatch";
                case ActorOperationFailure.CharacterRevisionMismatch:
                    return "actor_operation.character_revision_mismatch";
                case ActorOperationFailure.TriggerIdentityMismatch:
                    return "actor_operation.trigger_mismatch";
                case ActorOperationFailure.UnsupportedWireVersion:
                    return "actor_operation.unsupported_wire_version";
                case ActorOperationFailure.MalformedEnvelope:
                    return "actor_operation.malformed_envelope";
                case ActorOperationFailure.OversizedEnvelope:
                    return "actor_operation.oversized_envelope";
                case ActorOperationFailure.TrailingEnvelopeData:
                    return "actor_operation.trailing_envelope_data";
                default:
                    return "actor_operation.unknown_failure";
            }
        }

        private static bool IsAsciiLowerOrDigit(char value)
        {
            return (value >= 'a' && value <= 'z') ||
                   (value >= '0' && value <= '9');
        }

        private static bool IsTokenSegment(
            string value,
            int offset,
            int length)
        {
            if (length <= 0 ||
                !IsAsciiLowerOrDigit(value[offset]) ||
                !IsAsciiLowerOrDigit(value[offset + length - 1]))
            {
                return false;
            }

            for (int i = offset; i < offset + length; i++)
            {
                char c = value[i];
                if (!IsAsciiLowerOrDigit(c) && c != '-' && c != '_')
                    return false;
            }
            return true;
        }
    }
}
