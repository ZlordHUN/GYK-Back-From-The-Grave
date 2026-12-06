using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Canonical bounded binary representation of ActorOperationMetadata. The
    /// codec works only with byte arrays and has no dependency on a particular
    /// message opcode, transport, persistence format, Steamworks, or Unity.
    /// Multi-field integers use little-endian order to match the existing binary
    /// protocol while remaining deterministic on every runtime.
    /// </summary>
    public static class ActorOperationMetadataCodec
    {
        private const int ProducerDigestOffset = 49;
        private const int HandlerTokenLengthOffset =
            ProducerDigestOffset + ActorOperationTriggerIdentity.ProducerDigestBytes;

        // version + six UInt64 values + producer SHA-256 + handler-token length
        public const int FixedEncodedBytes = HandlerTokenLengthOffset + 1;
        public const int MaxEncodedBytes =
            FixedEncodedBytes + ActorOperationContract.MaxHandlerTokenLength;

        public static bool TryEncode(
            ActorOperationMetadata metadata,
            out byte[] payload,
            out ActorOperationFailure failure)
        {
            payload = null;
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

            int handlerTokenLength = metadata.TriggerIdentity.HandlerToken.Length;
            payload = new byte[FixedEncodedBytes + handlerTokenLength];
            payload[0] = ActorOperationContract.WireVersion;
            WriteUInt64(payload, 1, metadata.ActorSteamId);
            WriteUInt64(payload, 9, metadata.SessionEpoch);
            WriteUInt64(payload, 17, metadata.OperationId);
            WriteUInt64(
                payload,
                25,
                metadata.ParentOperationId.HasValue
                    ? metadata.ParentOperationId.Value
                    : 0UL);
            WriteUInt64(payload, 33, metadata.ExpectedCampaignRevision);
            WriteUInt64(payload, 41, metadata.ExpectedCharacterRevision);
            metadata.TriggerIdentity.CopyProducerDigestTo(
                payload,
                ProducerDigestOffset);
            payload[HandlerTokenLengthOffset] = (byte)handlerTokenLength;
            for (int i = 0; i < handlerTokenLength; i++)
                payload[FixedEncodedBytes + i] =
                    (byte)metadata.TriggerIdentity.HandlerToken[i];

            failure = ActorOperationFailure.None;
            return true;
        }

        public static bool TryDecode(
            byte[] payload,
            out ActorOperationMetadata metadata,
            out ActorOperationFailure failure)
        {
            metadata = null;
            if (payload == null || payload.Length < FixedEncodedBytes)
            {
                failure = ActorOperationFailure.MalformedEnvelope;
                return false;
            }
            if (payload.Length > MaxEncodedBytes)
            {
                failure = ActorOperationFailure.OversizedEnvelope;
                return false;
            }
            if (payload[0] != ActorOperationContract.WireVersion)
            {
                failure = ActorOperationFailure.UnsupportedWireVersion;
                return false;
            }

            int handlerTokenLength = payload[HandlerTokenLengthOffset];
            int expectedLength = FixedEncodedBytes + handlerTokenLength;
            if (payload.Length < expectedLength)
            {
                failure = ActorOperationFailure.MalformedEnvelope;
                return false;
            }
            if (payload.Length > expectedLength)
            {
                failure = ActorOperationFailure.TrailingEnvelopeData;
                return false;
            }

            var handlerTokenChars = new char[handlerTokenLength];
            for (int i = 0; i < handlerTokenLength; i++)
            {
                handlerTokenChars[i] =
                    (char)payload[FixedEncodedBytes + i];
            }
            string handlerToken = new string(handlerTokenChars);
            var producerDigest =
                new byte[ActorOperationTriggerIdentity.ProducerDigestBytes];
            Array.Copy(
                payload,
                ProducerDigestOffset,
                producerDigest,
                0,
                producerDigest.Length);
            if (!ActorOperationTriggerIdentity.TryCreate(
                    handlerToken,
                    producerDigest,
                    out ActorOperationTriggerIdentity triggerIdentity,
                    out failure))
            {
                return false;
            }

            ulong parentValue = ReadUInt64(payload, 25);
            return ActorOperationMetadata.TryCreate(
                ReadUInt64(payload, 1),
                ReadUInt64(payload, 9),
                ReadUInt64(payload, 17),
                parentValue == 0UL ? (ulong?)null : parentValue,
                ReadUInt64(payload, 33),
                ReadUInt64(payload, 41),
                triggerIdentity,
                out metadata,
                out failure);
        }

        private static void WriteUInt64(byte[] payload, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                payload[offset + i] = (byte)(value >> (i * 8));
        }

        private static ulong ReadUInt64(byte[] payload, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)payload[offset + i] << (i * 8);
            return value;
        }
    }
}
