namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        /// <summary>
        /// The raw visual packet (payload version 4). Its pose stamp fields are
        /// classified here. The other header fields and the sprite and transform
        /// entries are not classified by this payload yet, so the payload does
        /// not claim full member coverage.
        /// </summary>
        public const string PlayerVisualPacketPayloadId = "player-visual-packet-record";

        private static PayloadDefinition[] CreatePlayerVisualPacketPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerVisualPacketPayloadId,
                    PrimaryFile = "Multiplayer/Cosmetics/PlayerVisualPacket.cs",
                    CaptureSiteToken = "internal static byte[] Encode(PlayerVisualPacket packet)",
                    CodecSiteToken = "internal static bool TryDecode(byte[] payload, out PlayerVisualPacket packet)",
                    MemberTypeName = "PlayerVisualPacket",
                    RequiresMemberCoverage = false,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildPlayerVisualPacketRules
                }
            };
        }

        private static StateFieldRule[] BuildPlayerVisualPacketRules()
        {
            return Rules(
                // Pose stamp (payload version 4). Decoded and used only to order
                // the raw visual deltas; no arbiter caller receives it until W5.
                Framing("PoseSequence"),
                Framing("OwnerKind"),
                Framing("ActionSequence"));
        }
    }
}
