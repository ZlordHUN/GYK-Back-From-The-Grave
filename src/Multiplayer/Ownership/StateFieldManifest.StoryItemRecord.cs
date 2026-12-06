namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string StoryItemTransportFile = "Network/Steam/SteamP2PManager.StoryQuestItems.cs";
        private const string StoryItemMessageFile = "Multiplayer/Progression/StoryQuestItemMessage.cs";
        private const string StoryItemRuntimeFile = "Multiplayer/Progression/StoryQuestItemRuntime.cs";

        // The StoryItemRecord frame (opcode 133) is the opcode and one body of a version, a kind, the
        // session the frame is bound to (lobby, host, epoch) and the campaign. Kind 1 is a member's
        // report: the authenticated actor, a sequence that rises with each report, whether the story
        // acquired or used up the item, and the item's id. The host takes it only from a current,
        // validated member that speaks for itself and is in the world, judges it against its own
        // evidence and answers with the whole record; the report alone changes nothing. Kind 2 is the
        // host's whole record with the sequence of the member's last report it processed, and a member
        // installs it only from the exact lobby owner, inside the session it names and for its campaign,
        // and only when newer than the one it holds. Every other kind is refused.
        private static PayloadDefinition[] CreateStoryItemRecordPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = StoryItemRecordFramePayloadId, PrimaryFile = StoryItemMessageFile,
                CaptureSiteToken = "internal byte[] Encode()",
                CodecSiteToken = "internal static bool TryDecode(byte[] bytes, out StoryQuestItemMessage message)",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SharedCampaign },
                BuildRules = BuildStoryItemRecordRules
            }
        };

        private static StateFieldRule[] BuildStoryItemRecordRules()
        {
            StateFieldAnchor a = StateFieldAnchor.StoryItemRecordWireField;
            return Rules(
                // ---- Frame header and the session pin, every kind
                FrameLaneRule(a, "Opcode", 'F', "Always",
                    "using (var writer = new MsgWriter(Op.StoryItemRecord, body.Length + 1))", StoryItemTransportFile,
                    "if (reader.Op != Op.StoryItemRecord || reader.Remaining < 2 ||", StoryItemTransportFile),
                FrameLaneRule(a, "Version", 'F', "Always",
                    "writer.Write(Version);", StoryItemMessageFile,
                    "if (reader.ReadByte() != Version) return false;", StoryItemMessageFile),
                FrameLaneRule(a, "Kind", 'F', "Always",
                    "writer.Write((byte)Kind);", StoryItemMessageFile,
                    "var kind = (StoryQuestItemMessageKind)reader.ReadByte();", StoryItemMessageFile),
                FrameLaneRule(a, "LobbyId", 'F', "Always",
                    "writer.Write(LobbyId);", StoryItemMessageFile,
                    "ulong lobbyId = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "HostSteamId", 'F', "Always",
                    "writer.Write(HostSteamId);", StoryItemMessageFile,
                    "ulong hostSteamId = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "SessionEpoch", 'F', "Always",
                    "writer.Write(SessionEpoch);", StoryItemMessageFile,
                    "ulong sessionEpoch = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "CampaignId", 'F', "Always",
                    "WriteGuid(writer, CampaignId);", StoryItemMessageFile,
                    "Guid campaignId = ReadGuid(reader);", StoryItemMessageFile),
                // ---- 1: a member's report; the host judges it and the report itself installs nothing
                FrameLaneRule(a, "Report.ActorSteamId", 'F', "Kind == 1",
                    "writer.Write(ActorSteamId);", StoryItemMessageFile,
                    "ulong actor = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "Report.Sequence", 'F', "Kind == 1",
                    "writer.Write(Sequence);", StoryItemMessageFile,
                    "ulong sequence = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "Report.Transition", 'F', "Kind == 1",
                    "writer.Write((byte)Transition);", StoryItemMessageFile,
                    "var transition = (StoryQuestItemTransition)reader.ReadByte();", StoryItemMessageFile),
                FrameLaneRule(a, "Report.ItemIdLength", 'F', "Kind == 1",
                    "writer.Write((byte)ItemId.Length);", StoryItemMessageFile,
                    "int idLength = reader.ReadByte();", StoryItemMessageFile),
                FrameLaneRule(a, "Report.ItemId", 'F', "Kind == 1",
                    "writer.Write(Encoding.ASCII.GetBytes(ItemId));", StoryItemMessageFile,
                    "string itemId = Encoding.ASCII.GetString(idBytes);", StoryItemMessageFile),
                // ---- 2: the host's whole record, installed by a member from the lobby owner only
                FrameLaneRule(a, "Set.AckSequence", 'F', "Kind == 2",
                    "writer.Write(AckSequence);", StoryItemMessageFile,
                    "ulong ack = reader.ReadUInt64();", StoryItemMessageFile),
                FrameLaneRule(a, "Set.RecordLength", 'F', "Kind == 2",
                    "writer.Write((ushort)frame.Length);", StoryItemMessageFile,
                    "int frameLength = reader.ReadUInt16();", StoryItemMessageFile),
                FrameLaneRule(a, "Set.Record", 'H', "Kind == 2",
                    "writer.Write(frame);", StoryItemMessageFile,
                    "if (!StoryQuestItemRecordCodec.TryDecode(reader.ReadBytes(frameLength),", StoryItemMessageFile,
                    "if (StoryQuestItemView.TryInstallNewer(set.Record))", StoryItemRuntimeFile));
        }
    }
}
