using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Canonical bounded binary frames for a host command and its result.
    /// Like ActorOperationMetadataCodec this works on byte arrays only and has
    /// no dependency on a message opcode, transport, Steamworks or Unity, so
    /// the same bytes can be carried by any lane and tested without the game.
    /// The embedded actor-operation metadata is the Phase A encoding, byte
    /// for byte; this codec only frames it. Multi-byte integers are
    /// little-endian. Every frame is consumed exactly: a short frame, a long
    /// frame, an unknown version, kind or flag and an out-of-range length are
    /// each refused before a request or result object exists.
    /// </summary>
    public static class HostCommandEnvelopeCodec
    {
        private const byte RequestFlagSemanticIntentId = 0x01;
        private const byte RequestKnownFlags = RequestFlagSemanticIntentId;

        private const byte ResultFlagReplayed = 0x01;
        private const byte ResultFlagResultFingerprint = 0x02;
        private const byte ResultKnownFlags =
            ResultFlagReplayed | ResultFlagResultFingerprint;

        // version + kind + flags + metadata length
        private const int RequestPrefixBytes = 5;

        // acknowledged floor + payload length
        private const int RequestSuffixBytes = 12;

        /// <summary>
        /// Largest request this codec produces or accepts: the largest
        /// metadata record, the reserved intent ID and the largest payload.
        /// </summary>
        public const int MaximumRequestFrameBytes =
            RequestPrefixBytes +
            ActorOperationMetadataCodec.MaxEncodedBytes +
            RequestSuffixBytes +
            HostCommandContract.SemanticIntentIdBytes +
            HostCommandContract.MaximumPayloadBytes;

        // version + kind, the three UInt64 key values, disposition + refusal +
        // flags, the two UInt64 revisions and the payload fingerprint
        private const int ResultFixedBytes =
            2 + 24 + 3 + 16 + HostCommandContract.FingerprintBytes;

        /// <summary>
        /// Smallest result: the fixed fields and an empty result length, with
        /// no result fingerprint.
        /// </summary>
        public const int MinimumResultFrameBytes = ResultFixedBytes + 2;

        public const int MaximumResultFrameBytes =
            MinimumResultFrameBytes +
            HostCommandContract.FingerprintBytes +
            HostCommandContract.MaximumResultBytes;

        public static bool TryEncodeRequest(
            HostCommandRequest request,
            out byte[] frame,
            out HostCommandCodecFailure failure)
        {
            frame = null;
            if (request == null)
            {
                failure = HostCommandCodecFailure.MissingRequest;
                return false;
            }
            if (!ActorOperationMetadataCodec.TryEncode(
                    request.Metadata,
                    out byte[] metadata,
                    out ActorOperationFailure _))
            {
                failure = HostCommandCodecFailure.InvalidMetadata;
                return false;
            }

            bool hasIntentId = request.HasSemanticIntentId;
            int payloadLength = request.CanonicalPayloadLength;
            var encoded = new byte[
                RequestPrefixBytes +
                metadata.Length +
                RequestSuffixBytes +
                (hasIntentId
                    ? HostCommandContract.SemanticIntentIdBytes
                    : 0) +
                payloadLength];

            encoded[0] = HostCommandContract.FrameVersion;
            encoded[1] = HostCommandContract.RequestFrameKind;
            encoded[2] = hasIntentId ? RequestFlagSemanticIntentId : (byte)0;
            int offset = 3;
            WriteUInt16(encoded, ref offset, (ushort)metadata.Length);
            Buffer.BlockCopy(metadata, 0, encoded, offset, metadata.Length);
            offset += metadata.Length;
            WriteUInt64(encoded, ref offset, request.AcknowledgedResultFloor);
            if (hasIntentId)
            {
                request.CopySemanticIntentIdTo(encoded, offset);
                offset += HostCommandContract.SemanticIntentIdBytes;
            }
            WriteUInt32(encoded, ref offset, (uint)payloadLength);
            request.CopyCanonicalPayloadTo(encoded, offset);

            frame = encoded;
            failure = HostCommandCodecFailure.None;
            return true;
        }

        public static bool TryDecodeRequest(
            byte[] frame,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure)
        {
            return TryDecodeRequest(
                frame,
                out request,
                out failure,
                out ActorOperationFailure _);
        }

        /// <summary>
        /// Decode a request and, when the embedded metadata is what was
        /// wrong, also report the Phase A reason. That reason is a bounded
        /// enum, so a diagnostic can name the rule that failed without
        /// repeating anything the peer wrote.
        /// </summary>
        public static bool TryDecodeRequest(
            byte[] frame,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure,
            out ActorOperationFailure metadataFailure)
        {
            request = null;
            metadataFailure = ActorOperationFailure.None;
            if (frame == null)
            {
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            if (frame.Length > MaximumRequestFrameBytes)
            {
                failure = HostCommandCodecFailure.OversizedFrame;
                return false;
            }

            int offset = 0;
            if (!TryReadHeader(
                    frame,
                    ref offset,
                    HostCommandContract.RequestFrameKind,
                    out failure))
            {
                return false;
            }
            if (!TryReadByte(frame, ref offset, out byte flags))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if ((flags & ~RequestKnownFlags) != 0)
            {
                failure = HostCommandCodecFailure.UnsupportedFlags;
                return false;
            }

            if (!TryReadUInt16(frame, ref offset, out ushort metadataLength))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (metadataLength < ActorOperationMetadataCodec.FixedEncodedBytes ||
                metadataLength > ActorOperationMetadataCodec.MaxEncodedBytes)
            {
                failure = HostCommandCodecFailure.InvalidMetadataLength;
                return false;
            }
            if (!TryReadBytes(
                    frame,
                    ref offset,
                    metadataLength,
                    out byte[] metadataBytes) ||
                !TryReadUInt64(
                    frame,
                    ref offset,
                    out ulong acknowledgedResultFloor))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }

            byte[] semanticIntentId = null;
            if ((flags & RequestFlagSemanticIntentId) != 0 &&
                !TryReadBytes(
                    frame,
                    ref offset,
                    HostCommandContract.SemanticIntentIdBytes,
                    out semanticIntentId))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }

            if (!TryReadUInt32(frame, ref offset, out uint payloadLength))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (payloadLength > (uint)HostCommandContract.MaximumPayloadBytes)
            {
                failure = HostCommandCodecFailure.OversizedPayload;
                return false;
            }
            if (!TryReadBytes(
                    frame,
                    ref offset,
                    (int)payloadLength,
                    out byte[] canonicalPayload))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (offset != frame.Length)
            {
                failure = HostCommandCodecFailure.TrailingFrameData;
                return false;
            }

            if (!ActorOperationMetadataCodec.TryDecode(
                    metadataBytes,
                    out ActorOperationMetadata metadata,
                    out metadataFailure))
            {
                failure = HostCommandCodecFailure.InvalidMetadata;
                return false;
            }

            return HostCommandRequest.TryCreateFromOwnedBuffers(
                metadata,
                canonicalPayload,
                acknowledgedResultFloor,
                semanticIntentId,
                out request,
                out failure);
        }

        public static bool TryEncodeResult(
            HostCommandResult result,
            out byte[] frame,
            out HostCommandCodecFailure failure)
        {
            frame = null;
            if (result == null)
            {
                failure = HostCommandCodecFailure.MissingResult;
                return false;
            }

            bool hasResultFingerprint = result.HasResultFingerprint;
            int resultLength = result.CanonicalResultLength;
            var encoded = new byte[
                MinimumResultFrameBytes +
                (hasResultFingerprint
                    ? HostCommandContract.FingerprintBytes
                    : 0) +
                resultLength];

            encoded[0] = HostCommandContract.FrameVersion;
            encoded[1] = HostCommandContract.ResultFrameKind;
            int offset = 2;
            WriteUInt64(encoded, ref offset, result.ActorSteamId);
            WriteUInt64(encoded, ref offset, result.SessionEpoch);
            WriteUInt64(encoded, ref offset, result.OperationId);
            int flags = 0;
            if (result.Replayed)
                flags |= ResultFlagReplayed;
            if (hasResultFingerprint)
                flags |= ResultFlagResultFingerprint;
            encoded[offset] = (byte)result.Disposition;
            encoded[offset + 1] = (byte)result.Refusal;
            encoded[offset + 2] = (byte)flags;
            offset += 3;
            WriteUInt64(encoded, ref offset, result.CampaignRevision);
            WriteUInt64(encoded, ref offset, result.CharacterRevision);
            result.CopyPayloadFingerprintTo(encoded, offset);
            offset += HostCommandContract.FingerprintBytes;
            if (hasResultFingerprint)
            {
                result.CopyResultFingerprintTo(encoded, offset);
                offset += HostCommandContract.FingerprintBytes;
            }
            WriteUInt16(encoded, ref offset, (ushort)resultLength);
            result.CopyCanonicalResultTo(encoded, offset);

            frame = encoded;
            failure = HostCommandCodecFailure.None;
            return true;
        }

        public static bool TryDecodeResult(
            byte[] frame,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (frame == null)
            {
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            if (frame.Length > MaximumResultFrameBytes)
            {
                failure = HostCommandCodecFailure.OversizedFrame;
                return false;
            }

            int offset = 0;
            if (!TryReadHeader(
                    frame,
                    ref offset,
                    HostCommandContract.ResultFrameKind,
                    out failure))
            {
                return false;
            }
            if (!TryReadUInt64(frame, ref offset, out ulong actorSteamId) ||
                !TryReadUInt64(frame, ref offset, out ulong sessionEpoch) ||
                !TryReadUInt64(frame, ref offset, out ulong operationId) ||
                !TryReadByte(frame, ref offset, out byte disposition) ||
                !TryReadByte(frame, ref offset, out byte refusal) ||
                !TryReadByte(frame, ref offset, out byte flags))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if ((flags & ~ResultKnownFlags) != 0)
            {
                failure = HostCommandCodecFailure.UnsupportedFlags;
                return false;
            }

            if (!TryReadUInt64(frame, ref offset, out ulong campaignRevision) ||
                !TryReadUInt64(frame, ref offset, out ulong characterRevision) ||
                !TryReadBytes(
                    frame,
                    ref offset,
                    HostCommandContract.FingerprintBytes,
                    out byte[] payloadFingerprint))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }

            byte[] resultFingerprint = null;
            if ((flags & ResultFlagResultFingerprint) != 0 &&
                !TryReadBytes(
                    frame,
                    ref offset,
                    HostCommandContract.FingerprintBytes,
                    out resultFingerprint))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }

            if (!TryReadUInt16(frame, ref offset, out ushort resultLength))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (resultLength > HostCommandContract.MaximumResultBytes)
            {
                failure = HostCommandCodecFailure.OversizedResult;
                return false;
            }
            if (!TryReadBytes(
                    frame,
                    ref offset,
                    resultLength,
                    out byte[] canonicalResult))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (offset != frame.Length)
            {
                failure = HostCommandCodecFailure.TrailingFrameData;
                return false;
            }

            return HostCommandResult.TryCreateFromOwnedBuffers(
                actorSteamId,
                sessionEpoch,
                operationId,
                (HostCommandDisposition)disposition,
                (HostCommandRefusal)refusal,
                (flags & ResultFlagReplayed) != 0,
                campaignRevision,
                characterRevision,
                payloadFingerprint,
                resultFingerprint,
                canonicalResult,
                out result,
                out failure);
        }

        /// <summary>
        /// Version and kind are checked before anything else is read, so a
        /// frame from a future layout or a result offered where a request is
        /// expected is refused by name and none of its other bytes are ever
        /// interpreted under the wrong layout.
        /// </summary>
        private static bool TryReadHeader(
            byte[] frame,
            ref int offset,
            byte expectedKind,
            out HostCommandCodecFailure failure)
        {
            if (!TryReadByte(frame, ref offset, out byte version))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (version != HostCommandContract.FrameVersion)
            {
                failure = HostCommandCodecFailure.UnsupportedFrameVersion;
                return false;
            }
            if (!TryReadByte(frame, ref offset, out byte kind))
            {
                failure = HostCommandCodecFailure.TruncatedFrame;
                return false;
            }
            if (kind != expectedKind)
            {
                failure = HostCommandCodecFailure.UnexpectedFrameKind;
                return false;
            }

            failure = HostCommandCodecFailure.None;
            return true;
        }

        private static bool TryReadByte(
            byte[] frame,
            ref int offset,
            out byte value)
        {
            if (frame.Length - offset < 1)
            {
                value = 0;
                return false;
            }

            value = frame[offset];
            offset++;
            return true;
        }

        private static bool TryReadUInt16(
            byte[] frame,
            ref int offset,
            out ushort value)
        {
            if (frame.Length - offset < 2)
            {
                value = 0;
                return false;
            }

            value = (ushort)(frame[offset] | (frame[offset + 1] << 8));
            offset += 2;
            return true;
        }

        private static bool TryReadUInt32(
            byte[] frame,
            ref int offset,
            out uint value)
        {
            value = 0U;
            if (frame.Length - offset < 4)
                return false;

            for (int i = 0; i < 4; i++)
                value |= (uint)frame[offset + i] << (i * 8);
            offset += 4;
            return true;
        }

        private static bool TryReadUInt64(
            byte[] frame,
            ref int offset,
            out ulong value)
        {
            value = 0UL;
            if (frame.Length - offset < 8)
                return false;

            for (int i = 0; i < 8; i++)
                value |= (ulong)frame[offset + i] << (i * 8);
            offset += 8;
            return true;
        }

        /// <summary>
        /// The count is always checked against the bytes that remain before
        /// the array is allocated, and the whole frame is already bounded, so
        /// a length field can never make this allocate more than the frame
        /// that carried it.
        /// </summary>
        private static bool TryReadBytes(
            byte[] frame,
            ref int offset,
            int count,
            out byte[] value)
        {
            if (count < 0 || frame.Length - offset < count)
            {
                value = null;
                return false;
            }

            value = new byte[count];
            Buffer.BlockCopy(frame, offset, value, 0, count);
            offset += count;
            return true;
        }

        private static void WriteUInt16(
            byte[] frame,
            ref int offset,
            ushort value)
        {
            frame[offset] = (byte)value;
            frame[offset + 1] = (byte)(value >> 8);
            offset += 2;
        }

        private static void WriteUInt32(
            byte[] frame,
            ref int offset,
            uint value)
        {
            for (int i = 0; i < 4; i++)
                frame[offset + i] = (byte)(value >> (i * 8));
            offset += 4;
        }

        private static void WriteUInt64(
            byte[] frame,
            ref int offset,
            ulong value)
        {
            for (int i = 0; i < 8; i++)
                frame[offset + i] = (byte)(value >> (i * 8));
            offset += 8;
        }
    }
}
