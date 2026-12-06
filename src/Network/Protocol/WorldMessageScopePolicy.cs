namespace GraveyardKeeperCoop.Network
{
    /// <summary>Explicit lifetime class for every application opcode.</summary>
    public enum WorldMessageScope : byte
    {
        None = 0,
        Bootstrap = 1,
        SessionControl = 2,
        LoadTransferControl = 3,
        WorldGeneration = 4,
        EnvelopeWrapper = 5
    }

    /// <summary>
    /// World generation is separate from application-session membership and
    /// per-peer load-attempt identity. Keep this exhaustive: new dispatched
    /// opcodes must choose their lifetime deliberately.
    /// </summary>
    public static class WorldMessageScopePolicy
    {
        public static bool TryGetScope(Op op, out WorldMessageScope scope)
        {
            switch (op)
            {
                case Op.Hello:
                case Op.Ping:
                case Op.Pong:
                case Op.Invite:
                case Op.LobbyRequest:
                case Op.LobbyInfo:
                case Op.LobbyKick:
                    scope = WorldMessageScope.Bootstrap;
                    return true;

                case Op.Heartbeat:
                case Op.PeerHealthProbe:
                case Op.ChatMessage:
                case Op.ClientLogRelay:
                case Op.HostSaveListRequest:
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                    scope = WorldMessageScope.SessionControl;
                    return true;

                case Op.GameStart:
                case Op.GameLoaded:
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                case Op.RunningGameJoinRequest:
                case Op.RunningGameJoinResponse:
                case Op.RunningGameJoinCancel:
                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                case Op.NativeBootstrapEnrollment:
                    scope = WorldMessageScope.LoadTransferControl;
                    return true;

                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerAnimation:
                case Op.PlayerParity:
                case Op.TimeSync:
                case Op.WGODestroy:
                case Op.WeatherSync:
                case Op.InventorySync:
                case Op.WGOStateSync:
                case Op.CraftSync:
                case Op.TechSync:
                case Op.QuestSync:
                case Op.ZoneNavSync:
                case Op.CombatSync:
                case Op.DialogueStart:
                case Op.DialogueAdvance:
                case Op.DialogueEnd:
                case Op.DialogueChoice:
                case Op.DialogueBubble:
                case Op.DialogueOptions:
                case Op.DialogueHover:
                case Op.PlayerCosmetics:
                case Op.CosmeticsRequest:
                case Op.CutsceneSync:
                case Op.CutsceneWalkTo:
                case Op.CutsceneComplete:
                case Op.CutsceneCamera:
                case Op.SceneTeleport:
                case Op.SceneFacing:
                case Op.PresentationCommand:
                case Op.NpcInteraction:
                case Op.SkipIntro:
                case Op.IntroSkipState:
                case Op.PlayerParamSync:
                case Op.PlayerVisualSync:
                case Op.SpawnSync:
                case Op.DungeonSync:
                case Op.DungeonEntry:
                case Op.WorkerSync:
                case Op.FishingSync:
                case Op.DLCSync:
                case Op.WGOTransformSync:
                case Op.InteractionRequest:
                case Op.InteractionZeroHp:
                case Op.NpcVisualSync:
                case Op.WorkIndicatorSync:
                case Op.JoinerProfileCommit:
                case Op.NpcInteractionComplete:
                case Op.SleepSync:
                case Op.PlayerTrade:
                case Op.ManualSaveActivity:
                case Op.DebugGiveRequest:
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.FishingPresentation:
                case Op.StateBaseline:
                case Op.PlayerIdentificationColor:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.AchievementRelay:
                case Op.GuestPresentation:
                case Op.WorldParticipantRoster:
                case Op.CampaignBodyCapacityIntent:
                case Op.MultiplayerSave:
                case Op.StoryItemRecord:
                case Op.HostCommandRequest:
                case Op.HostCommandResult:
                    scope = WorldMessageScope.WorldGeneration;
                    return true;

                case Op.WorldGenerationEnvelope:
                    scope = WorldMessageScope.EnvelopeWrapper;
                    return true;

                // Retired and undefined values are intentionally not classified.
                default:
                    scope = WorldMessageScope.None;
                    return false;
            }
        }

        public static bool IsWorldGenerationMessage(Op op) =>
            TryGetScope(op, out WorldMessageScope scope) &&
            scope == WorldMessageScope.WorldGeneration;
    }
}
