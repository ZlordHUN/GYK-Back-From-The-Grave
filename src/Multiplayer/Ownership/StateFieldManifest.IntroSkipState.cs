namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string IntroSkipTransportFile = "Network/Steam/SteamP2PManager.cs";
        private const string IntroSkipCodecFile = "Network/Protocol/InlineFrameCodecs.cs";
        private const string IntroSkipHolderFile = "Patches/Online/Progression/SkipIntroCutscene.cs";

        // The IntroSkipState frame (opcode 79) is the opcode and seventeen fixed bytes: a phase byte (0 request,
        // 1 grant, 2 progress, 3 cancel, 4 release), the owner's Steam id, an attempt id and the hold progress
        // (zero outside a progress frame). A member asks the host (request, cancel); the lobby owner announces
        // who holds the skip (grant, release); the holder reports its progress to everyone. The receiver keeps
        // the owner, the attempt and the progress as the intro's session state only after its own admission policy
        // agrees; nothing here is campaign state or a character's personal state.
        private static PayloadDefinition[] CreateIntroSkipStatePayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = IntroSkipStateFramePayloadId, PrimaryFile = IntroSkipTransportFile,
                CaptureSiteToken = "private void SendIntroSkipState(",
                CodecSiteToken = "private void HandleIntroSkipStateMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime },
                BuildRules = BuildIntroSkipStateRules
            }
        };

        private static StateFieldRule[] BuildIntroSkipStateRules() => Rules(
            FrameLaneRule(StateFieldAnchor.IntroSkipStateWireField, "Opcode", 'F', "Always",
                "private void SendIntroSkipState(", IntroSkipTransportFile,
                "HandleIntroSkipStateMessage(senderID, ref reader);", IntroSkipTransportFile),
            FrameLaneRule(StateFieldAnchor.IntroSkipStateWireField, "Phase", 'F', "Always",
                "w.Write((byte)phase);", IntroSkipTransportFile,
                "phase = reader.ReadByte();", IntroSkipCodecFile),
            // The owner, the attempt and the progress are kept as the intro's session state under the policy's checks.
            FrameLaneRule(StateFieldAnchor.IntroSkipStateWireField, "Owner.SteamId", 'S', "Always",
                "w.Write(ownerID.m_SteamID);", IntroSkipTransportFile,
                "ownerSteamId = reader.ReadUInt64();", IntroSkipCodecFile,
                "activeSkipperID = ownerID;", IntroSkipHolderFile),
            FrameLaneRule(StateFieldAnchor.IntroSkipStateWireField, "Attempt.Id", 'S', "Always",
                "w.Write(attemptID);", IntroSkipTransportFile,
                "attemptId = reader.ReadUInt32();", IntroSkipCodecFile,
                "activeAttemptID = attemptID;", IntroSkipHolderFile),
            FrameLaneRule(StateFieldAnchor.IntroSkipStateWireField, "Progress", 'S', "Always",
                "w.Write(progress);", IntroSkipTransportFile,
                "progress = reader.ReadFloat();", IntroSkipCodecFile,
                "activeProgress = progress;", IntroSkipHolderFile));
    }
}
