namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string FishingPresentationStateFile =
            "Multiplayer/Gameplay/FishingPresentationState.cs";
        private const string FishingPresentationSyncFile =
            "Multiplayer/Gameplay/FishingPresentationSync.cs";

        private static PayloadDefinition[] CreateFishingPresentationPayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = FishingPresentationStatePayloadId,
                    PrimaryFile = FishingPresentationStateFile,
                    CaptureSiteToken = "var state = new FishingPresentationState",
                    CodecSiteToken = "internal static bool TryDeserialize(byte[] payload, out FishingPresentationState state)",
                    MemberTypeName = "FishingPresentationState",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.SenderSessionRuntime },
                    BuildRules = BuildFishingPresentationStateRules
                }
            };
        }

        private static StateFieldRule[] BuildFishingPresentationStateRules()
        {
            return Rules(
                FishingPresentationFraming("Sequence", "state.Sequence = unchecked(localSequence + 1);",
                    "writer.Write(state.Sequence);", "Sequence = sequence,"),
                FishingPresentationFraming("PoseSequence", "state.PoseSequence = unchecked(localPoseSequence + 1);",
                    "writer.Write(state.PoseSequence);", "PoseSequence = poseSequence,"),
                FishingPresentationFraming("ActionSequence", "state.ActionSequence = session.Manager.CurrentLocalActionSequence();",
                    "writer.Write(state.ActionSequence);", "ActionSequence = actionSequence,"),
                FishingPresentationFraming("OwnerKind", "state.OwnerKind = FishingPresentationCodec.OwnerKindFishing;",
                    "writer.Write(state.OwnerKind);", "OwnerKind = ownerKind,"),
                FishingPresentationValue("Active", "Active = true,", "state.Active ? ActiveFlag : 0",
                    "Active = (flags & ActiveFlag) != 0,"),
                FishingPresentationValue("Phase", "Phase = (byte)gui.state,", "writer.Write(state.Phase);",
                    "Phase = reader.ReadByte(),"),
                FishingPresentationValue("FacingRight", "FacingRight = gui.is_to_right,",
                    "state.FacingRight ? FacingRightFlag : 0", "FacingRight = (flags & FacingRightFlag) != 0,"),
                FishingPresentationValue("Distance", "Distance = gui.state >= FishingGUI.FishingState.WaitingForBite",
                    "writer.Write(state.Distance);", "Distance = reader.ReadByte(),"),
                FishingPresentationValue("CanTakeOut", "CanTakeOut = gui.can_take_out,",
                    "state.CanTakeOut ? CanTakeOutFlag : 0", "CanTakeOut = (flags & CanTakeOutFlag) != 0,"),
                FishingPresentationValue("Success", "Success = gui.state == FishingGUI.FishingState.TakingOut",
                    "state.Success ? SuccessFlag : 0", "Success = (flags & SuccessFlag) != 0,"),
                FishingPresentationValue("FishItemId", "state.FishItemId = (FishField?.GetValue(gui) as Item)?.id ?? string.Empty;",
                    "StrictUtf8.GetBytes(state.FishItemId)", "candidate.FishItemId = StrictUtf8.GetString(reader.ReadBytes(fishItemBytes));"),
                FishingPresentationValue("RodPosition", "state.RodPosition = gui.fishing_rod != null",
                    "writer.Write(state.RodPosition);", "RodPosition = reader.ReadSingle(),"),
                FishingPresentationValue("FishPosition", "state.FishPosition = gui.fish_tf != null",
                    "writer.Write(state.FishPosition);", "FishPosition = reader.ReadSingle(),"),
                FishingPresentationValue("RodSize", "state.RodSize = gui.fishing_rod != null",
                    "writer.Write(state.RodSize);", "RodSize = reader.ReadSingle(),"),
                FishingPresentationValue("Progress", "state.Progress = gui.progress_bar != null",
                    "writer.Write(state.Progress);", "Progress = reader.ReadSingle(),"),
                FishingPresentationValue("AnimationHash", "state.AnimationHash = info.fullPathHash;",
                    "writer.Write(state.AnimationHash);", "AnimationHash = reader.ReadInt32(),"),
                FishingPresentationValue("AnimationTime", "state.AnimationTime = Mathf.Max(0f, info.normalizedTime);",
                    "writer.Write(state.AnimationTime);", "AnimationTime = reader.ReadSingle(),"),
                FishingPresentationValue("AnimationSpeed", "state.AnimationSpeed = Mathf.Clamp(animator.speed * info.speed * info.speedMultiplier, 0f, 10f);",
                    "writer.Write(state.AnimationSpeed);", "AnimationSpeed = reader.ReadSingle(),"),
                FishingPresentationValue("AnimationLength", "state.AnimationLength = Mathf.Clamp(info.length, 0f, 120f);",
                    "writer.Write(state.AnimationLength);", "AnimationLength = reader.ReadSingle(),"));
        }

        private static StateFieldRule FishingPresentationFraming(
            string name, string capture, string write, string read)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, true,
                StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.FishingPresentationWireField, name,
                capture, write, string.Empty, FishingPresentationSyncFile, FishingPresentationStateFile,
                string.Empty, "Always");
        }

        private static StateFieldRule FishingPresentationValue(
            string name, string capture, string write, string read)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime, true,
                StateFieldDisposition.InstallSenderSession, StateFieldAnchor.FishingPresentationWireField, name,
                capture, write, "remote.State = state;", FishingPresentationSyncFile,
                FishingPresentationStateFile, FishingPresentationSyncFile, "Always");
        }
    }
}
