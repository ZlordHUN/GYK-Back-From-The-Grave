namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        // The WGOTransformSync frame (opcode 98) is one byte of version, the host's
        // batch sequence, an entry count and that many entries of an object id and its
        // position. Only the host writes it; a host never consumes it, and a client takes
        // a batch only for the lobby owner's proved world scope, per object only when the
        // batch is newer than the last one taken. Positions are live shared-object state
        // installed as correction targets; the full state snapshot stays the
        // authoritative reconciliation path.
        private static PayloadDefinition[] CreateWgoTransformPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = WgoTransformFramePayloadId, PrimaryFile = "Multiplayer/Players/LiveWgoTransformFrame.cs",
                CaptureSiteToken = "internal static byte[] Encode(uint sequence, IList<LiveWgoTransformEntry> entries)",
                CodecSiteToken = "internal static bool TryDecode(byte[] payload, out uint sequence,",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.SharedCampaign
                },
                BuildRules = BuildWgoTransformRules
            }
        };

        private static StateFieldRule[] BuildWgoTransformRules()
        {
            const string liveWGOTransformSync = "Multiplayer/Players/LiveWGOTransformSync.cs";
            const string liveWgoTransformFrame = "Multiplayer/Players/LiveWgoTransformFrame.cs";
            return Rules(
                // ---- Frame header and the entry list, written by the host only
                WgoTransformRule("Version", 'F', "Always",
                    "internal const byte PayloadVersion = 1;", liveWgoTransformFrame,
                    "if (reader.ReadByte() != PayloadVersion) return false;", liveWgoTransformFrame),
                WgoTransformRule("Sequence", 'F', "Always",
                    "writer.Write(sequence);", liveWgoTransformFrame,
                    "uint batch = reader.ReadUInt32();", liveWgoTransformFrame),
                WgoTransformRule("Count", 'F', "Always",
                    "writer.Write((ushort)count);", liveWgoTransformFrame,
                    "int count = reader.ReadUInt16();", liveWgoTransformFrame),
                // ---- One entry per moved object: the object, then its position
                WgoTransformRule("Entry.UniqueId", 'F', "Always",
                    "writer.Write(entry.UniqueId);", liveWgoTransformFrame,
                    "UniqueId = reader.ReadInt64(),", liveWgoTransformFrame),
                WgoTransformRule("Entry.X", 'H', "Always",
                    "writer.Write(entry.X);", liveWgoTransformFrame,
                    "X = reader.ReadSingle(),", liveWgoTransformFrame,
                    "targetPositions[uniqueId] = new TransformTarget", liveWGOTransformSync),
                WgoTransformRule("Entry.Y", 'H', "Always",
                    "writer.Write(entry.Y);", liveWgoTransformFrame,
                    "Y = reader.ReadSingle(),", liveWgoTransformFrame,
                    "targetPositions[uniqueId] = new TransformTarget", liveWGOTransformSync),
                WgoTransformRule("Entry.Z", 'H', "Always",
                    "writer.Write(entry.Z);", liveWgoTransformFrame,
                    "Z = reader.ReadSingle()", liveWgoTransformFrame,
                    "targetPositions[uniqueId] = new TransformTarget", liveWGOTransformSync));
        }

        private static StateFieldRule WgoTransformRule(string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile,
            string install = "", string installFile = "")
        {
            switch (kind)
            {
                case 'H': // a value authored by the host that a receiver installs from the lobby owner only
                    return Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                        StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.WgoTransformWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                default: // framing, identity or selector the receiver consumes
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.WgoTransformWireField, name,
                        capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);
            }
        }
    }
}
