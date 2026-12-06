namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string SkipIntroTransportFile = "Network/Steam/SteamP2PManager.cs";

        // The SkipIntro frame (opcode 77) is the opcode alone: a player who skipped the opening intro tells
        // everyone, and a receiver whose own intro is still showing skips it locally. There is no body, so nothing
        // is installed; the receiver's own state decides whether anything happens.
        private static PayloadDefinition[] CreateSkipIntroPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = SkipIntroFramePayloadId, PrimaryFile = SkipIntroTransportFile,
                CaptureSiteToken = "public void SendSkipIntro()",
                CodecSiteToken = "private void HandleSkipIntroMessage(",
                RequiredLanes = new[] { StateFieldLane.Envelope },
                BuildRules = BuildSkipIntroRules
            }
        };

        private static StateFieldRule[] BuildSkipIntroRules() => Rules(
            FrameLaneRule(StateFieldAnchor.SkipIntroWireField, "Opcode", 'F', "Always",
                "public void SendSkipIntro()", SkipIntroTransportFile,
                "InlineFrameCodecs.TryReadEmpty(ref reader)", SkipIntroTransportFile));
    }
}
