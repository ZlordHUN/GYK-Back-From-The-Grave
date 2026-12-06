namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        // The FishingSync frame (opcode 96) is one byte of version, one byte of
        // sub-type and a per-sub-type body. The host sends the catch report (0) and its
        // periodic fish knowledge (1), and a client takes either only from the host its
        // session is bound to. A member sends the discovery report (3) of a species it
        // newly landed, and only the host takes it, from an admitted member that is not
        // the host. A member also says a real species it holds again when the host's
        // snapshot lacks it, a few at a time and with a growing wait, so a lost report is
        // repaired. Nothing sends the last-bait sub-type (2), so it is refused. Every
        // fish id a receiver installs names a real fish of this game, and the lists only
        // grow. OpcodeOwnershipPolicy declares the opcode host-canonical; the report is
        // the one member request on it.
        private static PayloadDefinition[] CreateFishingSyncPayloads() => new[]
        {
            new PayloadDefinition
            {
                Id = FishingSyncFramePayloadId, PrimaryFile = "Multiplayer/Gameplay/FishingSync.cs",
                CaptureSiteToken = "internal const byte SubFishCaught = 0;",
                CodecSiteToken = "private void OnFishingSyncReceived(CSteamID senderID, byte[] payload)",
                RequiredLanes = new[]
                {
                    StateFieldLane.Envelope, StateFieldLane.AdmittedPeerWorldEdit, StateFieldLane.SharedCampaign
                },
                BuildRules = BuildFishingSyncRules
            }
        };

        private static StateFieldRule[] BuildFishingSyncRules()
        {
            const string fishingSync = "Multiplayer/Gameplay/FishingSync.cs";
            return Rules(
                // ---- Frame header, every sub-type
                FishingSyncRule("Version", 'F', "Always",
                    "private const byte PayloadVersion = 1;", fishingSync,
                    "TryReadPayloadWithSubtype(payload, PayloadVersion, (reader, subType) =>", fishingSync),
                FishingSyncRule("SubType", 'F', "Always",
                    "internal const byte SubFishCaught = 0;", fishingSync,
                    "TryReadPayloadWithSubtype(payload, PayloadVersion, (reader, subType) =>", fishingSync),
                FishingSyncRule("Sequence", 'F', "SubType == 0 || SubType == 1 || SubType == 3",
                    "bw.Write(sequence);", fishingSync,
                    "object acceptance = CaptureSequenceAcceptance(sequence, senderID);", fishingSync),
                // ---- 0: the host reports a catch; the receiver only logs it
                FishingSyncRule("FishCaught.FishId", 'F', "SubType == 0",
                    "bw.Write(fishId ?? \"\");", fishingSync,
                    "string fishId = BoundedBinaryReads.ReadString(reader);", fishingSync),
                FishingSyncRule("FishCaught.FishClearName", 'F', "SubType == 0",
                    "bw.Write(fishClearName ?? \"\");", fishingSync,
                    "string fishClearName = BoundedBinaryReads.ReadString(reader);", fishingSync),
                FishingSyncRule("FishCaught.FilletCraftId", 'F', "SubType == 0",
                    "bw.Write(filletCraftId ?? \"\");", fishingSync,
                    "string filletCraftId = BoundedBinaryReads.ReadString(reader);", fishingSync),
                // ---- 1: the host's periodic fish knowledge; a member adds only the entries that name a real fish of this game and that it lacks, from the bound host only
                FishingSyncRule("FishDiscovery.KnownCount", 'F', "SubType == 1",
                    "bw.Write((ushort)knownCount);", fishingSync,
                    "int knownCount = reader.ReadUInt16();", fishingSync),
                FishingSyncRule("FishDiscovery.KnownFishes", 'H', "SubType == 1",
                    "bw.Write(save.known_fishes[i] ?? \"\");", fishingSync,
                    "known[i] = BoundedBinaryReads.ReadString(reader);", fishingSync,
                    "save.known_fishes.Add(fish);", fishingSync),
                FishingSyncRule("FishDiscovery.ClearCount", 'F', "SubType == 1",
                    "bw.Write((ushort)clearCount);", fishingSync,
                    "int clearCount = reader.ReadUInt16();", fishingSync),
                FishingSyncRule("FishDiscovery.KnownFishesClear", 'H', "SubType == 1",
                    "bw.Write(save.known_fishes_clear[i] ?? \"\");", fishingSync,
                    "clear[i] = BoundedBinaryReads.ReadString(reader);", fishingSync,
                    "save.known_fishes_clear.Add(fish);", fishingSync),
                // ---- 3: a member reports a species it newly landed; the host adds what names a real fish of this game and lacks, and its snapshot spreads it
                FishingSyncRule("FishReport.FishId", 'P', "SubType == 3",
                    "bw.Write(fishId ?? \"\");", fishingSync,
                    "string fishId = BoundedBinaryReads.ReadString(reader);", fishingSync,
                    "save.known_fishes.Add(fishId);", fishingSync),
                FishingSyncRule("FishReport.FishClearName", 'P', "SubType == 3",
                    "bw.Write(fishClearName ?? \"\");", fishingSync,
                    "string fishClearName = BoundedBinaryReads.ReadString(reader);", fishingSync,
                    "save.known_fishes_clear.Add(species);", fishingSync),
                FishingSyncRule("FishReport.FilletCraftId", 'F', "SubType == 3",
                    "bw.Write(filletCraftId ?? \"\");", fishingSync,
                    "string filletCraftId = BoundedBinaryReads.ReadString(reader);", fishingSync));
        }

        private static StateFieldRule FishingSyncRule(string name, char kind, string condition,
            string capture, string captureFile, string codec, string codecFile,
            string install = "", string installFile = "")
        {
            switch (kind)
            {
                case 'H': // a value authored by the host that a receiver installs from the lobby owner only
                    return Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                        StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.FishingSyncWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                case 'P': // a value authored by a member or peer that the receiver installs
                    return Rule(name, StateOwnershipKind.Campaign, StateFieldLane.AdmittedPeerWorldEdit, true,
                        StateFieldDisposition.InstallAdmittedPeerWorldEdit, StateFieldAnchor.FishingSyncWireField, name,
                        capture, codec, install, captureFile, codecFile, installFile, condition);
                default: // framing, identity or selector the receiver consumes
                    return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                        StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.FishingSyncWireField, name,
                        capture, codec, string.Empty, captureFile, codecFile, string.Empty, condition);
            }
        }
    }
}
