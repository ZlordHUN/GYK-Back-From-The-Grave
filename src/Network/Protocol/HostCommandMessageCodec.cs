using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Why a heads notice message was refused. <see cref="InvalidRecord"/> means
    /// the record inside the frame failed the ledger's own decode, and the
    /// ledger's failure is returned beside this value.
    /// </summary>
    public enum HostCommandHeadsNoticeMessageFailure : byte
    {
        None = 0,
        MissingMessage,
        OversizedMessage,
        WrongOpcode,
        Truncated,
        UnsupportedFrameVersion,
        WrongFrameKind,
        InvalidRecord
    }

    /// <summary>
    /// Message framing for the host-command opcodes (protocol revision 66).
    /// Byte 0 of a message is the application opcode (130 request, 131 result).
    /// The bytes from offset 1 are exactly one <see cref="HostCommandEnvelopeCodec"/>
    /// frame, so every frame offset in the envelope design is one less here.
    /// Decoding is bounded and exact: an oversized message, a wrong opcode byte,
    /// or any frame the envelope codec refuses returns false and creates no
    /// request or result object.
    /// </summary>
    public static class HostCommandMessageCodec
    {
        public const int MaximumRequestMessageBytes =
            1 + HostCommandEnvelopeCodec.MaximumRequestFrameBytes;

        public const int MaximumResultMessageBytes =
            1 + HostCommandEnvelopeCodec.MaximumResultFrameBytes;

        /// <summary>The frame version and the heads notice kind, after the opcode.</summary>
        public const int HeadsNoticeFrameHeaderBytes = 2;

        /// <summary>
        /// One heads notice message on opcode 131: the opcode, the frame header
        /// and at most one canonical heads notice record (82 bytes for four actors).
        /// </summary>
        public const int MaximumHeadsNoticeMessageBytes =
            1 + HeadsNoticeFrameHeaderBytes + ActorOperationHeadLedger.MaximumHeadsNoticeBytes;

        public static bool TryEncodeRequest(
            HostCommandRequest request,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            message = null;
            if (!HostCommandEnvelopeCodec.TryEncodeRequest(request, out byte[] frame, out failure))
            {
                return false;
            }
            return TryPrefix((byte)Op.HostCommandRequest, frame, out message, out failure);
        }

        public static bool TryEncodeResult(
            HostCommandResult result,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            message = null;
            if (!HostCommandEnvelopeCodec.TryEncodeResult(result, out byte[] frame, out failure))
            {
                return false;
            }
            return TryPrefix((byte)Op.HostCommandResult, frame, out message, out failure);
        }

        public static bool TryDecodeRequest(
            byte[] data,
            int length,
            out HostCommandRequest request,
            out HostCommandCodecFailure failure)
        {
            request = null;
            if (!TryStrip(data, length, (byte)Op.HostCommandRequest,
                    MaximumRequestMessageBytes, out byte[] frame, out failure))
            {
                return false;
            }
            return HostCommandEnvelopeCodec.TryDecodeRequest(frame, out request, out failure);
        }

        /// <summary>
        /// The request frame inside a received message, without decoding it.
        /// The opcode, the length bound and the byte-0 check are applied here;
        /// the frame's own layout is checked when the dispatcher decodes it.
        /// </summary>
        public static bool TryGetRequestFrame(
            byte[] data,
            int length,
            out byte[] frame,
            out HostCommandCodecFailure failure)
        {
            return TryStrip(data, length, (byte)Op.HostCommandRequest,
                MaximumRequestMessageBytes, out frame, out failure);
        }

        /// <summary>
        /// Wrap a request frame, as the sender's tracker holds it, in a request
        /// message: the opcode 130 byte then the frame. The frame is decoded
        /// first, so only a well-formed request leaves the member.
        /// </summary>
        public static bool TryWrapRequestFrame(
            byte[] frame,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            message = null;
            if (frame == null)
            {
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            if (!HostCommandEnvelopeCodec.TryDecodeRequest(frame, out HostCommandRequest _, out failure))
            {
                return false;
            }
            return TryPrefix((byte)Op.HostCommandRequest, frame, out message, out failure);
        }

        /// <summary>
        /// Wrap a frame already validated and owned by the host-command
        /// sender's pending tracker. This internal path avoids decoding and
        /// copying that frame before the required opcode-prefixed message copy.
        /// </summary>
        internal static bool TryWrapValidatedRequestFrame(
            byte[] frame,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            if (frame == null)
            {
                message = null;
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            return TryPrefix((byte)Op.HostCommandRequest, frame,
                out message, out failure);
        }

        /// <summary>
        /// The result frame inside a received opcode 131 message, without
        /// decoding it. The opcode and the length bound are checked here; the
        /// frame version and kind are checked when the frame is decoded.
        /// </summary>
        public static bool TryGetResultFrame(
            byte[] data,
            int length,
            out byte[] frame,
            out HostCommandCodecFailure failure)
        {
            return TryStrip(data, length, (byte)Op.HostCommandResult,
                MaximumResultMessageBytes, out frame, out failure);
        }

        /// <summary>
        /// Wrap a result frame, as the dispatcher built it, in a result message.
        /// The frame is decoded first, so only a well-formed result leaves the
        /// host, and the message is the opcode 131 byte followed by the frame.
        /// </summary>
        public static bool TryWrapResultFrame(
            byte[] frame,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            message = null;
            if (frame == null)
            {
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            if (!HostCommandEnvelopeCodec.TryDecodeResult(frame, out HostCommandResult _, out failure))
            {
                return false;
            }
            return TryPrefix((byte)Op.HostCommandResult, frame, out message, out failure);
        }

        public static bool TryDecodeResult(
            byte[] data,
            int length,
            out HostCommandResult result,
            out HostCommandCodecFailure failure)
        {
            result = null;
            if (!TryStrip(data, length, (byte)Op.HostCommandResult,
                    MaximumResultMessageBytes, out byte[] frame, out failure))
            {
                return false;
            }
            return HostCommandEnvelopeCodec.TryDecodeResult(frame, out result, out failure);
        }

        /// <summary>
        /// Wrap one heads notice record, as <see cref="ActorOperationHeadLedger.EncodeHeadsNotice"/>
        /// wrote it, in an opcode 131 message: the opcode, the frame version, the
        /// heads notice kind, then the record unchanged. The record must decode
        /// first, so only a canonical record leaves the host.
        /// </summary>
        public static bool TryEncodeHeadsNotice(
            byte[] record,
            out byte[] message,
            out ActorOperationHeadsNoticeFailure recordFailure)
        {
            message = null;
            if (record == null)
            {
                recordFailure = ActorOperationHeadsNoticeFailure.MissingNotice;
                return false;
            }
            if (!ActorOperationHeadLedger.TryDecodeHeadsNotice(record, out ActorOperationHeadsNotice _,
                    out recordFailure))
            {
                return false;
            }

            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandResult;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.HeadsNoticeFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            recordFailure = ActorOperationHeadsNoticeFailure.None;
            return true;
        }

        /// <summary>
        /// Decode one received opcode 131 message as a heads notice. The opcode,
        /// the frame version and the kind are checked before the record is read,
        /// and the record must be exact: no trailing bytes, no more actors than the
        /// bound, a canonical order. Nothing is returned for a refused message.
        /// A result frame (kind 2) is refused here with <see cref="HostCommandHeadsNoticeMessageFailure.WrongFrameKind"/>.
        /// </summary>
        public static bool TryDecodeHeadsNotice(
            byte[] data,
            int length,
            out ActorOperationHeadsNotice notice,
            out HostCommandHeadsNoticeMessageFailure failure,
            out ActorOperationHeadsNoticeFailure recordFailure)
        {
            notice = null;
            recordFailure = ActorOperationHeadsNoticeFailure.None;
            if (data == null || length < 1 || length > data.Length)
            {
                failure = HostCommandHeadsNoticeMessageFailure.MissingMessage;
                return false;
            }
            if (length > MaximumHeadsNoticeMessageBytes)
            {
                failure = HostCommandHeadsNoticeMessageFailure.OversizedMessage;
                return false;
            }
            if (data[0] != (byte)Op.HostCommandResult)
            {
                failure = HostCommandHeadsNoticeMessageFailure.WrongOpcode;
                return false;
            }
            if (length < 1 + HeadsNoticeFrameHeaderBytes)
            {
                failure = HostCommandHeadsNoticeMessageFailure.Truncated;
                return false;
            }
            if (data[1] != HostCommandContract.FrameVersion)
            {
                failure = HostCommandHeadsNoticeMessageFailure.UnsupportedFrameVersion;
                return false;
            }
            if (data[2] != HostCommandContract.HeadsNoticeFrameKind)
            {
                failure = HostCommandHeadsNoticeMessageFailure.WrongFrameKind;
                return false;
            }

            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var record = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, record, 0, recordLength);
            if (!ActorOperationHeadLedger.TryDecodeHeadsNotice(record, out notice, out recordFailure))
            {
                notice = null;
                failure = HostCommandHeadsNoticeMessageFailure.InvalidRecord;
                return false;
            }

            failure = HostCommandHeadsNoticeMessageFailure.None;
            return true;
        }

        /// <summary>
        /// Wraps one scene approval record (scene.start:v1, decisions 89-92) in an opcode 131 message: the opcode,
        /// the frame version, the scene approval kind, then the record unchanged. The record must decode first.
        /// </summary>
        public static bool TryEncodeSceneStartNotice(byte[] record, out byte[] message)
        {
            message = null;
            if (record == null || !Multiplayer.Operations.SceneStartWire.TryDecodeNotice(record, out ulong _, out string _,
                    out byte[] _, out ulong _, out ulong _))
                return false;
            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandResult;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.SceneStartNoticeFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            return true;
        }

        /// <summary>
        /// Decodes one received opcode 131 message as a scene approval. Any other opcode, version or kind is refused
        /// before the record is read, and the record must decode exactly.
        /// </summary>
        public static bool TryDecodeSceneStartNotice(byte[] data, int length, out byte[] record)
        {
            record = null;
            if (data == null || length < 1 + HeadsNoticeFrameHeaderBytes || length > data.Length ||
                length > MaximumResultMessageBytes || data[0] != (byte)Op.HostCommandResult ||
                data[1] != HostCommandContract.FrameVersion || data[2] != HostCommandContract.SceneStartNoticeFrameKind)
                return false;
            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var candidate = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, candidate, 0, recordLength);
            if (!Multiplayer.Operations.SceneStartWire.TryDecodeNotice(candidate, out ulong _, out string _,
                    out byte[] _, out ulong _, out ulong _))
                return false;
            record = candidate;
            return true;
        }

        /// <summary>
        /// Wraps one tavern event notice record (decision 113, note FY) in an opcode 131 message: the opcode, the frame version, the
        /// tavern event notice kind, then the record unchanged. The record must decode first.
        /// </summary>
        public static bool TryEncodeTavernEventNotice(byte[] record, out byte[] message)
        {
            message = null;
            if (!Multiplayer.Operations.TavernEventNoticeWire.TryDecode(record, out byte _, out ulong _, out ulong _,
                    out System.Collections.Generic.List<Multiplayer.Operations.TavernEventNoticeWire.Entry> _))
                return false;
            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandResult;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.TavernEventNoticeFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            return true;
        }

        /// <summary>
        /// Decodes one received opcode 131 message as a tavern event notice. Any other opcode, version or kind is refused before the
        /// record is read, and the record must decode exactly.
        /// </summary>
        public static bool TryDecodeTavernEventNotice(byte[] data, int length, out byte[] record)
        {
            record = null;
            if (data == null || length < 1 + HeadsNoticeFrameHeaderBytes || length > data.Length ||
                length > MaximumResultMessageBytes || data[0] != (byte)Op.HostCommandResult ||
                data[1] != HostCommandContract.FrameVersion || data[2] != HostCommandContract.TavernEventNoticeFrameKind)
                return false;
            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var candidate = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, candidate, 0, recordLength);
            if (!Multiplayer.Operations.TavernEventNoticeWire.TryDecode(candidate, out byte _, out ulong _, out ulong _,
                    out System.Collections.Generic.List<Multiplayer.Operations.TavernEventNoticeWire.Entry> _))
                return false;
            record = candidate;
            return true;
        }

        /// <summary>Wraps a current-session tavern report grant in the host-to-member opcode 131 notice lane.</summary>
        public static bool TryEncodeTavernEventReportGrant(byte[] record, out byte[] message)
        {
            message = null;
            if (!Multiplayer.Operations.TavernEventReportGrantWire.TryDecode(record,
                    out Multiplayer.Operations.TavernEventReportGrantWire.Grant _))
                return false;
            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandResult;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.TavernEventReportGrantFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            return true;
        }

        /// <summary>Decodes only the current tavern report grant frame kind and a canonical grant record.</summary>
        public static bool TryDecodeTavernEventReportGrant(byte[] data, int length, out byte[] record)
        {
            record = null;
            if (data == null || length < 1 + HeadsNoticeFrameHeaderBytes || length > data.Length ||
                length > MaximumResultMessageBytes || data[0] != (byte)Op.HostCommandResult ||
                data[1] != HostCommandContract.FrameVersion ||
                data[2] != HostCommandContract.TavernEventReportGrantFrameKind)
                return false;
            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var candidate = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, candidate, 0, recordLength);
            if (!Multiplayer.Operations.TavernEventReportGrantWire.TryDecode(candidate,
                    out Multiplayer.Operations.TavernEventReportGrantWire.Grant _))
                return false;
            record = candidate;
            return true;
        }

        /// <summary>Wraps a member acknowledgment for one applied report grant on opcode 130 frame kind 5.</summary>
        public static bool TryEncodeTavernEventReportGrantAcknowledgement(byte[] record, out byte[] message)
        {
            message = null;
            if (!Multiplayer.Operations.TavernEventReportGrantWire.TryDecodeAcknowledgement(record,
                    out Multiplayer.Operations.TavernEventReportGrantWire.Acknowledgement _))
                return false;
            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandRequest;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.TavernEventReportGrantAckFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            return true;
        }

        /// <summary>Decodes only a canonical member acknowledgment of one tavern event report grant.</summary>
        public static bool TryDecodeTavernEventReportGrantAcknowledgement(byte[] data, int length, out byte[] record)
        {
            record = null;
            if (data == null || length < 1 + HeadsNoticeFrameHeaderBytes || length > data.Length ||
                length > MaximumRequestMessageBytes || data[0] != (byte)Op.HostCommandRequest ||
                data[1] != HostCommandContract.FrameVersion ||
                data[2] != HostCommandContract.TavernEventReportGrantAckFrameKind)
                return false;
            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var candidate = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, candidate, 0, recordLength);
            if (!Multiplayer.Operations.TavernEventReportGrantWire.TryDecodeAcknowledgement(candidate,
                    out Multiplayer.Operations.TavernEventReportGrantWire.Acknowledgement _))
                return false;
            record = candidate;
            return true;
        }

        /// <summary>
        /// Wraps one zombie worker notice record (worker.zombie:v1, notes FI, FL; decision 111) in an opcode 131 message: the
        /// opcode, the frame version, the zombie notice kind, then the record unchanged. The record must decode first.
        /// </summary>
        public static bool TryEncodeZombieWorkerNotice(byte[] record, out byte[] message)
        {
            message = null;
            if (record == null || !Multiplayer.Operations.ZombieWorkerWire.TryDecodeNotice(record, out byte _, out long _,
                    out long _, out ulong _, out ulong _, out Multiplayer.Operations.ZombieWorkerPlacement _))
                return false;
            message = new byte[1 + HeadsNoticeFrameHeaderBytes + record.Length];
            message[0] = (byte)Op.HostCommandResult;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.ZombieWorkerNoticeFrameKind;
            Buffer.BlockCopy(record, 0, message, 1 + HeadsNoticeFrameHeaderBytes, record.Length);
            return true;
        }

        /// <summary>
        /// Decodes one received opcode 131 message as a zombie worker notice. Any other opcode, version or kind is refused
        /// before the record is read, and the record must decode exactly.
        /// </summary>
        public static bool TryDecodeZombieWorkerNotice(byte[] data, int length, out byte[] record)
        {
            record = null;
            if (data == null || length < 1 + HeadsNoticeFrameHeaderBytes || length > data.Length ||
                length > MaximumResultMessageBytes || data[0] != (byte)Op.HostCommandResult ||
                data[1] != HostCommandContract.FrameVersion || data[2] != HostCommandContract.ZombieWorkerNoticeFrameKind)
                return false;
            int recordLength = length - 1 - HeadsNoticeFrameHeaderBytes;
            var candidate = new byte[recordLength];
            Buffer.BlockCopy(data, 1 + HeadsNoticeFrameHeaderBytes, candidate, 0, recordLength);
            if (!Multiplayer.Operations.ZombieWorkerWire.TryDecodeNotice(candidate, out byte _, out long _, out long _,
                    out ulong _, out ulong _, out Multiplayer.Operations.ZombieWorkerPlacement _))
                return false;
            record = candidate;
            return true;
        }

        private static bool TryPrefix(
            byte opcode,
            byte[] frame,
            out byte[] message,
            out HostCommandCodecFailure failure)
        {
            message = null;
            if (frame.Length + 1 > (opcode == (byte)Op.HostCommandRequest
                    ? MaximumRequestMessageBytes
                    : MaximumResultMessageBytes))
            {
                failure = HostCommandCodecFailure.OversizedFrame;
                return false;
            }
            message = new byte[frame.Length + 1];
            message[0] = opcode;
            Buffer.BlockCopy(frame, 0, message, 1, frame.Length);
            failure = HostCommandCodecFailure.None;
            return true;
        }

        private static bool TryStrip(
            byte[] data,
            int length,
            byte opcode,
            int maximumBytes,
            out byte[] frame,
            out HostCommandCodecFailure failure)
        {
            frame = null;
            if (data == null || length < 1 || length > data.Length)
            {
                failure = HostCommandCodecFailure.MissingFrame;
                return false;
            }
            if (length > maximumBytes)
            {
                failure = HostCommandCodecFailure.OversizedFrame;
                return false;
            }
            if (data[0] != opcode)
            {
                failure = HostCommandCodecFailure.UnexpectedFrameKind;
                return false;
            }
            frame = new byte[length - 1];
            Buffer.BlockCopy(data, 1, frame, 0, length - 1);
            failure = HostCommandCodecFailure.None;
            return true;
        }
    }
}
