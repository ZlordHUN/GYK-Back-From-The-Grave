using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The wire form of the one terminal operation a client may ask the host to
    /// run: the zero-hit-point transition of a host-authoritative object.
    ///
    /// The layout is version 2 and is fixed by the protocol revision, so this
    /// class only moves it out of the Unity component that used to own it. It
    /// lives apart from that component for one reason: the bytes come from a
    /// peer, and code that parses peer bytes has to be executable by a test that
    /// does not need the game. Nothing here may change what is accepted without
    /// a protocol revision.
    ///
    /// <code>
    /// byte   version            = 2
    /// u64    sessionEpoch       little-endian, never zero
    /// u64    operationId        little-endian, never zero
    /// i64    uniqueId           little-endian, never zero
    /// u16    objectIdByteCount  little-endian, 1..64
    /// bytes  objectId           strict UTF-8, exactly objectIdByteCount bytes
    /// </code>
    ///
    /// Three rules matter more than the layout:
    ///
    /// <list type="bullet">
    /// <item>Nothing is trusted before the whole frame is accepted. The declared
    /// length must account for every remaining byte, so a short frame, a long
    /// frame and trailing bytes are all refused, and on refusal every out value
    /// is the refused default.</item>
    /// <item>Peer bytes never throw. Malformed UTF-8 is a refusal, not an
    /// exception, so a caller needs no handler around a decode.</item>
    /// <item>The accepted object ids are the caller's closed list, compared
    /// exactly. A new typed handler extends the list it passes; it cannot widen
    /// the grammar, and an id that is merely well formed is still refused.</item>
    /// </list>
    /// </summary>
    internal static class InteractionTerminalCodec
    {
        public const byte PayloadVersion = 2;

        /// <summary>Version, epoch, operation, unique id and the length prefix.</summary>
        public const int FixedBytes =
            sizeof(byte) + sizeof(ulong) + sizeof(ulong) + sizeof(long) +
            sizeof(ushort);

        public const int MaximumObjectIdBytes = 64;

        public const int MaximumPayloadBytes =
            FixedBytes + MaximumObjectIdBytes;

        // Strict on purpose: the lenient encoding would turn a malformed
        // sequence into a replacement character and compare the result.
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        /// <summary>
        /// Build the frame for one operation. A false result leaves a null
        /// payload: a zero identifier, an id outside the accepted list or an id
        /// that does not fit is something the receiver would refuse, so it is
        /// never put on the wire.
        /// </summary>
        public static bool TrySerialize(
            ulong sessionEpoch,
            ulong operationId,
            long uniqueId,
            string objectId,
            IList<string> acceptedObjectIds,
            out byte[] payload)
        {
            payload = null;
            if (sessionEpoch == 0UL || operationId == 0UL ||
                uniqueId == 0L ||
                !IsAcceptedObjectId(objectId, acceptedObjectIds))
            {
                return false;
            }

            byte[] objectIdBytes;
            try
            {
                objectIdBytes = StrictUtf8.GetBytes(objectId);
            }
            catch (ArgumentException)
            {
                // An unpaired surrogate has no UTF-8 form.
                return false;
            }

            if (objectIdBytes.Length == 0 ||
                objectIdBytes.Length > MaximumObjectIdBytes)
            {
                return false;
            }

            byte[] frame = new byte[FixedBytes + objectIdBytes.Length];
            int offset = 0;
            frame[offset++] = PayloadVersion;
            WriteUInt64(frame, ref offset, sessionEpoch);
            WriteUInt64(frame, ref offset, operationId);
            WriteUInt64(frame, ref offset, unchecked((ulong)uniqueId));
            frame[offset++] = (byte)(objectIdBytes.Length & 0xFF);
            frame[offset++] = (byte)((objectIdBytes.Length >> 8) & 0xFF);
            Buffer.BlockCopy(
                objectIdBytes,
                0,
                frame,
                offset,
                objectIdBytes.Length);
            payload = frame;
            return true;
        }

        /// <summary>
        /// Parse one frame. True only when every field is present, every
        /// identifier is nonzero, the declared id length accounts for exactly
        /// the remaining bytes, the id is well-formed UTF-8 and it is one of the
        /// accepted ids. Otherwise the out values are zero and the empty id.
        /// </summary>
        public static bool TryDeserialize(
            byte[] payload,
            IList<string> acceptedObjectIds,
            out ulong sessionEpoch,
            out ulong operationId,
            out long uniqueId,
            out string objectId)
        {
            sessionEpoch = 0UL;
            operationId = 0UL;
            uniqueId = 0L;
            objectId = "";

            if (payload == null ||
                payload.Length <= FixedBytes ||
                payload.Length > MaximumPayloadBytes ||
                payload[0] != PayloadVersion)
            {
                return false;
            }

            int offset = 1;
            ulong parsedEpoch = ReadUInt64(payload, ref offset);
            ulong parsedOperation = ReadUInt64(payload, ref offset);
            long parsedUniqueId =
                unchecked((long)ReadUInt64(payload, ref offset));
            int objectIdByteCount =
                payload[offset] | (payload[offset + 1] << 8);
            offset += sizeof(ushort);

            if (parsedEpoch == 0UL || parsedOperation == 0UL ||
                parsedUniqueId == 0L || objectIdByteCount <= 0 ||
                objectIdByteCount > MaximumObjectIdBytes ||
                payload.Length - offset != objectIdByteCount)
            {
                return false;
            }

            string parsedObjectId;
            try
            {
                parsedObjectId = StrictUtf8.GetString(
                    payload,
                    offset,
                    objectIdByteCount);
            }
            catch (ArgumentException)
            {
                // DecoderFallbackException: not UTF-8.
                return false;
            }

            if (!IsAcceptedObjectId(parsedObjectId, acceptedObjectIds))
                return false;

            sessionEpoch = parsedEpoch;
            operationId = parsedOperation;
            uniqueId = parsedUniqueId;
            objectId = parsedObjectId;
            return true;
        }

        /// <summary>
        /// Exact, case-sensitive membership in the caller's list. The comparison
        /// is done here, entry by entry, so the answer cannot depend on a
        /// comparer the caller's collection happens to use: a case-insensitive
        /// set must not make a differently cased id acceptable on the wire.
        /// </summary>
        public static bool IsAcceptedObjectId(
            string objectId,
            IList<string> acceptedObjectIds)
        {
            if (string.IsNullOrEmpty(objectId) || acceptedObjectIds == null)
                return false;

            for (int index = 0; index < acceptedObjectIds.Count; index++)
            {
                string accepted = acceptedObjectIds[index];
                if (!string.IsNullOrEmpty(accepted) &&
                    string.Equals(
                        accepted,
                        objectId,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static void WriteUInt64(
            byte[] buffer,
            ref int offset,
            ulong value)
        {
            for (int index = 0; index < sizeof(ulong); index++)
            {
                buffer[offset++] = (byte)(value & 0xFFUL);
                value >>= 8;
            }
        }

        private static ulong ReadUInt64(byte[] buffer, ref int offset)
        {
            ulong value = 0UL;
            for (int index = 0; index < sizeof(ulong); index++)
                value |= (ulong)buffer[offset++] << (8 * index);
            return value;
        }
    }
}
