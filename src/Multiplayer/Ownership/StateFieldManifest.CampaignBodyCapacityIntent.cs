namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        // The CampaignBodyCapacityIntent frame (opcode 126) is one 66-byte body for a
        // member's request (kind 1) and the host's result (kind 2). A request names an
        // audited occurrence and the campaign revision the member read; it carries no
        // amount. The host resolves the occurrence through its closed producer table,
        // applies the +1 to its own character and returns a result that the requesting
        // member uses only to resume its own pending flow continuation. The campaign
        // value itself reaches members through the player-parity snapshot manifest. The
        // authority around this frame (session, enrollment head, operation binding) is
        // bound by another change; this manifest only declares the fields.
        private static PayloadDefinition[] CreateCampaignBodyCapacityIntentPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = CampaignBodyCapacityIntentFramePayloadId, PrimaryFile = "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs",
                CaptureSiteToken = "internal const int BodyBytes = 66;",
                CodecSiteToken = "internal static bool TryDecode(byte[] bytes,",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime
                },
                BuildRules = BuildCampaignBodyCapacityIntentRules
            }
        };

        private static StateFieldRule[] BuildCampaignBodyCapacityIntentRules()
        {
            const string campaignBodyCapacityFlowProducerPatches = "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs";
            const string campaignBodyCapacityIntentMessage = "Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs";
            return Rules(
                // ---- Session pin and identity, every body
                CampaignBodyCapacityIntentRule("Version", 'F', "Always",
                    "internal const byte Version = 1;", campaignBodyCapacityIntentMessage,
                    "if (reader.ReadByte() != Version) return false;", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("Kind", 'F', "Always",
                    "Kind = kind;", campaignBodyCapacityIntentMessage,
                    "var kind = (CampaignBodyCapacityIntentKind)reader.ReadByte();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("LobbyId", 'F', "Always",
                    "LobbyId = lobbyId;", campaignBodyCapacityIntentMessage,
                    "ulong lobbyId = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("HostSteamId", 'F', "Always",
                    "HostSteamId = hostSteamId;", campaignBodyCapacityIntentMessage,
                    "ulong hostId = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("SessionEpoch", 'F', "Always",
                    "SessionEpoch = sessionEpoch;", campaignBodyCapacityIntentMessage,
                    "ulong epoch = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("ActorSteamId", 'F', "Always",
                    "ActorSteamId = actorSteamId;", campaignBodyCapacityIntentMessage,
                    "ulong actorId = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("Nonce", 'F', "Always",
                    "Nonce = nonce;", campaignBodyCapacityIntentMessage,
                    "ulong nonce = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                // ---- The member's request names an audited occurrence and the revision it read; it carries no amount
                CampaignBodyCapacityIntentRule("Occurrence", 'F', "Always",
                    "Occurrence = occurrence;", campaignBodyCapacityIntentMessage,
                    "var occurrence = (CampaignBodyCapacityOccurrence)reader.ReadByte();", campaignBodyCapacityIntentMessage),
                CampaignBodyCapacityIntentRule("ExpectedRevision", 'F', "Kind == 1",
                    "ExpectedRevision = expectedRevision;", campaignBodyCapacityIntentMessage,
                    "ulong expectedRevision = reader.ReadUInt64();", campaignBodyCapacityIntentMessage),
                // ---- The host's result: the requester keeps it only to resume its own pending flow continuation
                CampaignBodyCapacityIntentRule("Accepted", 'S', "Kind == 2",
                    "Accepted = accepted;", campaignBodyCapacityIntentMessage,
                    "bool accepted = reader.ReadBoolean();", campaignBodyCapacityIntentMessage,
                    "pending.HasResult = true;", campaignBodyCapacityFlowProducerPatches),
                CampaignBodyCapacityIntentRule("CanRetry", 'S', "Kind == 2",
                    "CanRetry = canRetry;", campaignBodyCapacityIntentMessage,
                    "bool canRetry = reader.ReadBoolean();", campaignBodyCapacityIntentMessage,
                    "pending.AwaitingRetryBaseline = true;", campaignBodyCapacityFlowProducerPatches),
                CampaignBodyCapacityIntentRule("CanonicalRevision", 'S', "Kind == 2",
                    "CanonicalRevision = canonicalRevision;", campaignBodyCapacityIntentMessage,
                    "ulong canonicalRevision = reader.ReadUInt64();", campaignBodyCapacityIntentMessage,
                    "pending.AcceptedRevision = message.CanonicalRevision;", campaignBodyCapacityFlowProducerPatches),
                CampaignBodyCapacityIntentRule("CanonicalBodyCapacity", 'S', "Kind == 2",
                    "CanonicalBodyCapacity = canonicalBodyCapacity;", campaignBodyCapacityIntentMessage,
                    "float bodyCapacity = reader.ReadSingle();", campaignBodyCapacityIntentMessage,
                    "pending.AcceptedBodyCapacity = message.CanonicalBodyCapacity;", campaignBodyCapacityFlowProducerPatches),
                CampaignBodyCapacityIntentRule("Reserved", 'F', "Always",
                    "writer.Write((byte)0);", campaignBodyCapacityIntentMessage,
                    "if (reader.ReadByte() != 0) return false;", campaignBodyCapacityIntentMessage));
        }

        private static StateFieldRule CampaignBodyCapacityIntentRule(string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile,
            string install = "", string installFile = "")
        {
            switch (kind)
            {
                case 'S': // a value of the sender's own session presentation or operation
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                        StateFieldDisposition.InstallSenderSession, StateFieldAnchor.CampaignBodyCapacityIntentWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                default: // framing, identity or selector the receiver consumes
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CampaignBodyCapacityIntentWireField, name,
                        capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);
            }
        }
    }
}
