namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private static PayloadDefinition[] CreateWorldEntryBarrierPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = WorldEntryBarrierFramePayloadId,
                    PrimaryFile = "Multiplayer/Session/WorldEntryLoadCodec.cs",
                    CaptureSiteToken = "public static byte[] WriteBarrier(",
                    CodecSiteToken = "public static bool TryReadBarrier(",
                    RequiredLanes = new[] { StateFieldLane.Envelope },
                    BuildRules = BuildWorldEntryBarrierRules
                }
            };
        }

        private static StateFieldRule[] BuildWorldEntryBarrierRules()
        {
            const string file = "Multiplayer/Session/WorldEntryLoadCodec.cs";
            // The first eight scalars are every barrier frame. The last five are the
            // installed-checkpoint receipt, which only the longer Prepared report
            // carries and which the host compares before it releases world entry.
            const string preparedOnly = "Prepared report only";
            return Rules(
                WorldEntryBarrierField("Opcode", "Op.WorldEntryBarrier",
                    "new MsgWriter(Op.WorldEntryBarrier, BarrierBytes)", file),
                WorldEntryBarrierField("Version", "Version", "writer.Write(Version);", file),
                WorldEntryBarrierField("LobbyId", "attempt.LobbyId",
                    "writer.Write(attempt.LobbyId);", file),
                WorldEntryBarrierField("HostSteamId", "attempt.HostSteamId",
                    "writer.Write(attempt.HostSteamId);", file),
                WorldEntryBarrierField("SessionEpoch", "attempt.SessionEpoch",
                    "writer.Write(attempt.SessionEpoch);", file),
                WorldEntryBarrierField("WorldGenerationId", "attempt.WorldGenerationId",
                    "writer.Write(attempt.WorldGenerationId);", file),
                WorldEntryBarrierField("LoadId", "attempt.LoadId",
                    "writer.Write(attempt.LoadId);", file),
                WorldEntryBarrierField("Phase", "phase",
                    "writer.Write((byte)phase);", file),
                WorldEntryBarrierField("ReceiptKind", "receipt.HasCampaign",
                    "writer.Write((byte)(receipt.HasCampaign ? 1 : 0));", file, preparedOnly),
                WorldEntryBarrierField("CampaignId", "receipt.CampaignId",
                    "writer.WriteRaw(receipt.CampaignId.ToByteArray());", file, preparedOnly),
                WorldEntryBarrierField("Revision", "receipt.Revision",
                    "writer.Write(receipt.Revision);", file, preparedOnly),
                WorldEntryBarrierField("ManifestHash", "receipt.GetManifestHash()",
                    "writer.WriteRaw(receipt.GetManifestHash());", file, preparedOnly),
                WorldEntryBarrierField("OwnRecordDigest", "receipt.GetOwnRecordDigest()",
                    "writer.WriteRaw(receipt.GetOwnRecordDigest());", file, preparedOnly));
        }

        private static StateFieldRule WorldEntryBarrierField(
            string name, string capture, string codec, string file, string condition = "") =>
            Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.WorldEntryBarrierWireField, name,
                capture, codec, string.Empty, file, file, string.Empty, condition);
    }
}
