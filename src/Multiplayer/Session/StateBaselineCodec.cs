using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Bounded subsystem baseline envelope. Receipts and the convergence notice
    /// have no body; offers carry one exact, namespace- and digest-validated
    /// technology, worker, weather, quest, navigation, saved-dungeon, inventory,
    /// craft or campaign-parity snapshot; the receiver's convergence report
    /// carries one canonical summary of at most sixteen lanes. Parsing is
    /// deliberately separate from transport sender authorization.
    /// </summary>
    public static class StateBaselineCodec
    {
        public const byte Version = 1;
        public const int HeaderBytes = 83;
        // The union bound covers whichever independent full projection is
        // larger; all remain below ReliableTransport's 8 MiB logical limit.
        public const int MaxFrameBytes = HeaderBytes + sizeof(int) +
            (InventorySnapshotV2Codec.MaxFrameBytes > PlayerCampaignBaselineCodec.MaxPayloadBytes
                ? (InventorySnapshotV2Codec.MaxFrameBytes > CraftMessageCodec.MaxPayloadBytes
                    ? InventorySnapshotV2Codec.MaxFrameBytes : CraftMessageCodec.MaxPayloadBytes)
                : (PlayerCampaignBaselineCodec.MaxPayloadBytes > CraftMessageCodec.MaxPayloadBytes
                    ? PlayerCampaignBaselineCodec.MaxPayloadBytes : CraftMessageCodec.MaxPayloadBytes));

        /// <summary>
        /// The longest frame a receiver can legitimately send the host: a report with a
        /// full summary. Every other receiver-to-host frame is exactly the header.
        /// </summary>
        public const int MaxReportFrameBytes = HeaderBytes + sizeof(int) + BaselineConvergenceSummary.MaxBytes;

        /// <summary>
        /// Whether a frame of this many bytes can be a convergence report: the header, the
        /// body length and a whole summary. The host tests this before it reads anything, so a
        /// receiver can send it nothing longer than the header except a frame of exactly such a
        /// length, which is at most <see cref="MaxReportFrameBytes"/>; any other long frame is
        /// refused unread, as an offer-sized frame always was.
        /// </summary>
        public static bool IsReportFrameLength(int length) =>
            length >= HeaderBytes + sizeof(int) &&
            BaselineConvergenceSummary.IsValidLength(length - HeaderBytes - sizeof(int));

        public static byte[] Write(StateBaselineMessage message)
        {
            if (message == null || !message.EnsureEnvelopeCoverage()) return null;
            byte[] payload = message.CopyPayload();
            int length = HeaderBytes + (payload == null ? 0 : sizeof(int) + payload.Length);
            using (var writer = new MsgWriter(Op.StateBaseline, length))
            {
                writer.Write(Version);
                writer.Write((byte)message.Kind);
                writer.Write(message.Request.LobbyId);
                writer.Write(message.Request.HostSteamId);
                writer.Write(message.Request.SessionEpoch);
                writer.Write(message.Request.ActorSteamId);
                writer.Write(message.Request.RequestId);
                writer.Write(message.Sequence);
                writer.WriteRaw(message.CopyDigest());
                if (payload != null) writer.WriteBytes(payload);
                return writer.ToArray();
            }
        }

        public static bool TryRead(ref MsgReader reader, out StateBaselineMessage message)
        {
            message = null;
            if (!StateBaselineMessage.EnsureRecordTypeCoverage()) return false;
            try
            {
                if (reader.Op != Op.StateBaseline || reader.Length < HeaderBytes ||
                    reader.Length > MaxFrameBytes || reader.Remaining != reader.Length - 1 ||
                    reader.ReadByte() != Version)
                    return false;
                var kind = (StateBaselineKind)reader.ReadByte();
                if (!StateBaselineMessage.IsWireKind(kind))
                    return false;
                ulong lobby = reader.ReadUInt64();
                ulong host = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                ulong actor = reader.ReadUInt64();
                ulong requestId = reader.ReadUInt64();
                ulong sequence = reader.ReadUInt64();
                if (!StateBaselineMessage.IsValidSequence(kind, sequence) || !StateReceiverReady.TryCreateDecoded(lobby, host, epoch,
                        actor, requestId, out StateReceiverReady request))
                    return false;
                byte[] digest = reader.ReadRawBytes(StateBaselineMessage.DigestBytes);
                if (!StateBaselineMessage.HasBody(kind))
                    return reader.Remaining == 0 && StateBaselineMessage.TryCreateDecodedReceipt(
                        request, kind, sequence, digest, out message);

                if (reader.Remaining < sizeof(int)) return false;
                int length = reader.ReadInt32();
                if (length < StateBaselineMessage.MinimumPayloadBytes(kind) ||
                    length > StateBaselineMessage.MaximumPayloadBytes(kind) ||
                    length != reader.Remaining)
                    return false;
                byte[] payload = reader.ReadRawBytes(length);
                StateBaselineMessage candidate;
                // The report's attempt is its sequence and its digest is computed over the
                // bytes, so both are checked against the header as an offer's are.
                bool created =
                    kind == StateBaselineKind.ConvergenceReport
                        ? StateBaselineMessage.TryCreateReport(request, sequence, payload,
                            out candidate)
                    : kind == StateBaselineKind.PartyHeadNotice
                        ? StateBaselineMessage.TryCreatePartyHeadNotice(request, payload,
                            sequence, out candidate)
                    : kind == StateBaselineKind.PartyHeadBaseline
                        ? StateBaselineMessage.TryCreatePartyHeadBaseline(request, payload,
                            sequence, out candidate)
                    : kind == StateBaselineKind.PartyHeadDeltas
                        ? StateBaselineMessage.TryCreatePartyHeadDeltas(request, payload,
                            out candidate)
                        : StateBaselineMessage.TryCreateSnapshot(request, kind, payload,
                            out candidate);
                if (reader.Remaining != 0 || !created || candidate.Sequence != sequence ||
                    !candidate.MatchesDigest(digest))
                    return false;
                message = candidate;
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}
