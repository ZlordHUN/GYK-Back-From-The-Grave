namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        /// <summary>
        /// The NPC visual frame header (payload version 8). Its owner kind is
        /// classified here. The other header fields and the NPC entries are not
        /// classified by this payload yet, so the payload does not claim full
        /// member coverage.
        /// </summary>
        public const string NpcVisualFramePayloadId = "npc-visual-frame-record";

        private static PayloadDefinition[] CreateNpcVisualFramePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = NpcVisualFramePayloadId,
                    PrimaryFile = "Multiplayer/World/NpcVisualSync.cs",
                    CaptureSiteToken = "private static byte[] SerializePayload(",
                    CodecSiteToken = "private static bool DeserializePayload(",
                    MemberTypeName = "NpcVisualSync",
                    RequiresMemberCoverage = false,
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildNpcVisualFrameRules
                }
            };
        }

        private static StateFieldRule[] BuildNpcVisualFrameRules()
        {
            return Rules(
                // Owner kind (payload version 8). Written on the generic lane and
                // gated on receive before any entry is read.
                Framing("OwnerKind"));
        }
    }
}
