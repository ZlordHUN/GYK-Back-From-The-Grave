using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The two inner kinds of the story-item lane (opcode 133).</summary>
    internal enum StoryQuestItemMessageKind : byte
    {
        /// <summary>
        /// A member to the host: a notice that this player's game saw a candidate quest item change.
        /// Sender/session identity is checked, but the notice alone is not proof and cannot mutate the record.
        /// </summary>
        Report = 1,

        /// <summary>
        /// The host to a member: the campaign's current record of what the story holds and has used up,
        /// whole, with the sequence of the member's own last report the host has processed.
        /// </summary>
        Set = 2
    }

    /// <summary>
    /// One frame of the story-item lane: a member's <see cref="StoryQuestItemMessageKind.Report"/> or the
    /// host's <see cref="StoryQuestItemMessageKind.Set"/>. Both are bound to the exact session (lobby,
    /// host and session epoch) and to the campaign, and a report names the authenticated actor that sent
    /// it and a sequence that rises with each report that actor makes, so a copy, a late retry or a frame of
    /// another session or campaign is recognisably not the current one. A frame is an immutable value;
    /// decoding is strict (exact length, a supported version, valid ids and a canonical record) and never
    /// repairs a frame.
    /// </summary>
    internal sealed class StoryQuestItemMessage
    {
        internal const byte Version = 1;
        internal const int ReportBodyOverhead = 1 + 1 + 8 + 8 + 8 + 16 + 8 + 8 + 1 + 1;
        internal const int SetBodyOverhead = 1 + 1 + 8 + 8 + 8 + 16 + 8 + 2;
        internal const int MaximumBodyBytes = SetBodyOverhead + StoryQuestItemRecordCodec.MaximumEncodedBytes;

        private StoryQuestItemMessage(StoryQuestItemMessageKind kind, ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, Guid campaignId)
        {
            Kind = kind;
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            CampaignId = campaignId;
        }

        internal StoryQuestItemMessageKind Kind { get; }
        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }

        /// <summary>The campaign the frame is about; empty for a game that was not opened from a campaign checkpoint.</summary>
        internal Guid CampaignId { get; }

        // Report
        internal ulong ActorSteamId { get; private set; }
        internal ulong Sequence { get; private set; }
        internal string ItemId { get; private set; }
        internal StoryQuestItemTransition Transition { get; private set; }

        // Set
        internal ulong AckSequence { get; private set; }
        internal StoryQuestItemRecord Record { get; private set; }

        internal static bool TryCreateReport(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            Guid campaignId, ulong actorSteamId, ulong sequence, string itemId,
            StoryQuestItemTransition transition, out StoryQuestItemMessage message)
        {
            message = new StoryQuestItemMessage(StoryQuestItemMessageKind.Report, lobbyId, hostSteamId,
                sessionEpoch, campaignId)
            {
                ActorSteamId = actorSteamId,
                Sequence = sequence,
                ItemId = itemId,
                Transition = transition
            };
            if (message.IsValid) return true;
            message = null;
            return false;
        }

        internal static bool TryCreateSet(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            ulong ackSequence, StoryQuestItemRecord record, out StoryQuestItemMessage message)
        {
            message = null;
            if (record == null) return false;
            message = new StoryQuestItemMessage(StoryQuestItemMessageKind.Set, lobbyId, hostSteamId,
                sessionEpoch, record.CampaignId)
            {
                AckSequence = ackSequence,
                Record = record
            };
            if (message.IsValid) return true;
            message = null;
            return false;
        }

        internal bool IsValid
        {
            get
            {
                if (LobbyId == 0UL || HostSteamId == 0UL || SessionEpoch == 0UL) return false;
                switch (Kind)
                {
                    case StoryQuestItemMessageKind.Report:
                        return ActorSteamId != 0UL && ActorSteamId != HostSteamId && Sequence != 0UL &&
                            StoryQuestItemRecord.IsValidItemId(ItemId) &&
                            (Transition == StoryQuestItemTransition.Acquired ||
                             Transition == StoryQuestItemTransition.Consumed) &&
                            AckSequence == 0UL && Record == null;
                    case StoryQuestItemMessageKind.Set:
                        return Record != null && Record.CampaignId == CampaignId &&
                            ActorSteamId == 0UL && Sequence == 0UL && ItemId == null;
                    default:
                        return false;
                }
            }
        }

        /// <summary>True when the frame belongs to the session a receiver is in.</summary>
        internal bool MatchesSession(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch) =>
            LobbyId == lobbyId && HostSteamId == hostSteamId && SessionEpoch == sessionEpoch;

        internal byte[] Encode()
        {
            if (!IsValid) return null;
            try
            {
                using (var stream = new MemoryStream(Kind == StoryQuestItemMessageKind.Report
                           ? ReportBodyOverhead + ItemId.Length : SetBodyOverhead + 256))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Version);
                    writer.Write((byte)Kind);
                    writer.Write(LobbyId);
                    writer.Write(HostSteamId);
                    writer.Write(SessionEpoch);
                    WriteGuid(writer, CampaignId);
                    if (Kind == StoryQuestItemMessageKind.Report)
                    {
                        writer.Write(ActorSteamId);
                        writer.Write(Sequence);
                        writer.Write((byte)Transition);
                        writer.Write((byte)ItemId.Length);
                        writer.Write(Encoding.ASCII.GetBytes(ItemId));
                    }
                    else
                    {
                        if (!StoryQuestItemRecordCodec.TryEncode(Record, out byte[] frame)) return null;
                        writer.Write(AckSequence);
                        writer.Write((ushort)frame.Length);
                        writer.Write(frame);
                    }
                    writer.Flush();
                    byte[] bytes = stream.ToArray();
                    return bytes.Length <= MaximumBodyBytes ? bytes : null;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static bool TryDecode(byte[] bytes, out StoryQuestItemMessage message)
        {
            message = null;
            if (bytes == null || bytes.Length < 1 + 1 + 8 + 8 + 8 + 16 || bytes.Length > MaximumBodyBytes)
                return false;
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (reader.ReadByte() != Version) return false;
                    var kind = (StoryQuestItemMessageKind)reader.ReadByte();
                    ulong lobbyId = reader.ReadUInt64();
                    ulong hostSteamId = reader.ReadUInt64();
                    ulong sessionEpoch = reader.ReadUInt64();
                    Guid campaignId = ReadGuid(reader);
                    StoryQuestItemMessage candidate;
                    if (kind == StoryQuestItemMessageKind.Report)
                    {
                        if (bytes.Length < ReportBodyOverhead + 1) return false;
                        ulong actor = reader.ReadUInt64();
                        ulong sequence = reader.ReadUInt64();
                        var transition = (StoryQuestItemTransition)reader.ReadByte();
                        int idLength = reader.ReadByte();
                        if (idLength < 1 || idLength > StoryQuestItemRecord.MaximumItemIdBytes ||
                            stream.Length - stream.Position != idLength) return false;
                        // An id is ASCII. A byte above 0x7F is refused here, not decoded as '?'.
                        byte[] idBytes = reader.ReadBytes(idLength);
                        if (Array.Exists(idBytes, b => b > 0x7F)) return false;
                        string itemId = Encoding.ASCII.GetString(idBytes);
                        if (!TryCreateReport(lobbyId, hostSteamId, sessionEpoch, campaignId, actor, sequence,
                                itemId, transition, out candidate)) return false;
                    }
                    else if (kind == StoryQuestItemMessageKind.Set)
                    {
                        if (bytes.Length < SetBodyOverhead + StoryQuestItemRecordCodec.FrameOverhead) return false;
                        ulong ack = reader.ReadUInt64();
                        int frameLength = reader.ReadUInt16();
                        if (frameLength < StoryQuestItemRecordCodec.FrameOverhead ||
                            frameLength > StoryQuestItemRecordCodec.MaximumEncodedBytes ||
                            stream.Length - stream.Position != frameLength) return false;
                        if (!StoryQuestItemRecordCodec.TryDecode(reader.ReadBytes(frameLength),
                                out StoryQuestItemRecord record, out _) || record.CampaignId != campaignId)
                            return false;
                        if (!TryCreateSet(lobbyId, hostSteamId, sessionEpoch, ack, record, out candidate))
                            return false;
                    }
                    else return false;
                    message = candidate;
                    return true;
                }
            }
            catch (Exception)
            {
                message = null;
                return false;
            }
        }

        private static void WriteGuid(BinaryWriter writer, Guid value)
        {
            byte[] bytes = value.ToByteArray();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            writer.Write(bytes);
        }

        private static Guid ReadGuid(BinaryReader reader)
        {
            byte[] bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new EndOfStreamException();
            Array.Reverse(bytes, 0, 4);
            Array.Reverse(bytes, 4, 2);
            Array.Reverse(bytes, 6, 2);
            return new Guid(bytes);
        }
    }
}
