namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Whether one opcode may be dispatched while this peer has no live transport
    /// session, or only inside one.
    /// </summary>
    public enum SessionRequirement
    {
        /// <summary>
        /// Not a dispatched application opcode in this revision. Refused beside
        /// every liveness combination, so it is also the safe value to leave in the
        /// out parameter of a failed lookup.
        /// </summary>
        None = 0,

        /// <summary>
        /// Session bootstrap: admission, pre-lobby control and the native kick.
        /// These must work without a session, because they are what creates,
        /// repairs or ends one.
        /// </summary>
        Bootstrap = 1,

        /// <summary>
        /// Lobby gameplay traffic. It is only meaningful inside the session that
        /// owns it, so it is refused while no session is live in the current lobby.
        /// </summary>
        BoundSession = 2
    }

    /// <summary>
    /// The application-session requirement of every dispatched opcode.
    ///
    /// Each peer generates its own RNET transport nonce. RNET envelopes bind both
    /// endpoints, while native unreliable/fallback traffic has no per-packet epoch.
    /// This table checks that a local session exists; it does not establish the
    /// provenance of a native straggler received during a later live session.
    ///
    /// The bootstrap set is deliberately tiny and justified packet by packet:
    ///
    /// <list type="bullet">
    /// <item><c>Hello</c> is the compatibility bootstrap that admits the peer.</item>
    /// <item><c>Invite</c>, <c>LobbyRequest</c> and <c>LobbyInfo</c> are the
    /// pre-lobby control capability, already restricted to the invited or pending
    /// peers.</item>
    /// <item><c>Ping</c> and <c>Pong</c> are the keepalive that proves a session is
    /// still reachable.</item>
    /// <item><c>LobbyKick</c> must reach a member whose session is broken, which is
    /// exactly when a kick is needed.</item>
    /// </list>
    ///
    /// Everything else — including the save lane, chat, the presentation streams
    /// and the debug lanes — requires a live session. A value that is not a
    /// dispatched application opcode in this revision (an undefined value, the
    /// reserved RNET framing bytes, or the retired <c>ChatHistory</c>) has no
    /// requirement and is never admitted.
    /// </summary>
    public static class SessionAdmissionPolicy
    {
        /// <summary>
        /// The declared session requirement of one opcode. False only for values
        /// this revision does not dispatch.
        /// </summary>
        public static bool TryGetRequirement(Op op, out SessionRequirement requirement)
        {
            switch (op)
            {
                // ---- Session bootstrap ---------------------------------------
                case Op.Hello:
                case Op.Invite:
                case Op.LobbyRequest:
                case Op.LobbyInfo:
                case Op.Ping:
                case Op.Pong:
                case Op.LobbyKick:
                    requirement = SessionRequirement.Bootstrap;
                    return true;

                // ---- Everything else requires the session it belongs to -------
                case Op.GameStart:
                case Op.WorldGenerationEnvelope:
                case Op.RunningGameJoinRequest:
                case Op.RunningGameJoinResponse:
                case Op.RunningGameJoinCancel:
                case Op.WorldParticipantRoster:
                case Op.GameLoaded:
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerAnimation:
                case Op.PlayerParity:
                case Op.PlayerParamSync:
                case Op.PlayerVisualSync:
                case Op.PlayerCosmetics:
                case Op.CosmeticsRequest:
                case Op.TimeSync:
                case Op.WGODestroy:
                case Op.WGOStateSync:
                case Op.WGOTransformSync:
                case Op.WeatherSync:
                case Op.InventorySync:
                case Op.CraftSync:
                case Op.TechSync:
                case Op.QuestSync:
                case Op.ZoneNavSync:
                case Op.CombatSync:
                case Op.SpawnSync:
                case Op.DungeonSync:
                case Op.DungeonEntry:
                case Op.WorkerSync:
                case Op.FishingSync:
                case Op.FishingPresentation:
                case Op.DLCSync:
                case Op.NpcVisualSync:
                case Op.NpcInteraction:
                case Op.NpcInteractionComplete:
                case Op.WorkIndicatorSync:
                case Op.DialogueStart:
                case Op.DialogueAdvance:
                case Op.DialogueEnd:
                case Op.DialogueChoice:
                case Op.DialogueBubble:
                case Op.DialogueOptions:
                case Op.DialogueHover:
                case Op.CutsceneSync:
                case Op.CutsceneWalkTo:
                case Op.CutsceneComplete:
                case Op.CutsceneCamera:
                case Op.SceneTeleport:
                case Op.SceneFacing:
                case Op.PresentationCommand:
                case Op.SkipIntro:
                case Op.IntroSkipState:
                case Op.SleepSync:
                case Op.PlayerTrade:
                case Op.ManualSaveActivity:
                case Op.StateBaseline:
                case Op.PlayerIdentificationColor:
                case Op.CampaignBodyCapacityIntent:
                case Op.StoryItemRecord:
                case Op.JoinerProfileCommit:
                case Op.InteractionRequest:
                case Op.InteractionZeroHp:
                case Op.HostSaveListRequest:
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                case Op.NativeBootstrapEnrollment:
                case Op.MultiplayerSave:
                case Op.HostCommandRequest:
                case Op.HostCommandResult:
                case Op.ChatMessage:
                case Op.ClientLogRelay:
                case Op.Heartbeat:
                case Op.PeerHealthProbe:
                case Op.DebugGiveRequest:
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.AchievementRelay:
                case Op.GuestPresentation:
                    requirement = SessionRequirement.BoundSession;
                    return true;

                // Undefined values, the reserved framing bytes and the retired
                // chat-history opcode are not dispatched at all. None is refused
                // under every liveness combination, so a caller that only read the
                // out parameter still cannot admit one.
                default:
                    requirement = SessionRequirement.None;
                    return false;
            }
        }

        /// <summary>
        /// True when a packet with this requirement may reach a handler. A
        /// bootstrap packet needs nothing else; every other packet needs the
        /// transport session to be live and bound to the lobby this peer is in, so
        /// a straggler from a session this peer has already left cannot be applied.
        /// An unrecognized requirement is refused: the table only ever produces the
        /// declared values, and a future one must be classified here on purpose.
        /// </summary>
        public static bool IsAdmitted(
            SessionRequirement requirement,
            bool transportSessionLive,
            bool transportLobbyIsCurrent)
        {
            switch (requirement)
            {
                case SessionRequirement.Bootstrap:
                    return true;
                case SessionRequirement.BoundSession:
                    return transportSessionLive && transportLobbyIsCurrent;
                default:
                    return false;
            }
        }

        /// <summary>One diagnostic line for a refused application packet.</summary>
        public static string DescribeViolation(
            Op op,
            SessionRequirement requirement,
            bool transportSessionLive,
            bool transportLobbyIsCurrent)
        {
            string name;
            switch (requirement)
            {
                case SessionRequirement.Bootstrap:
                    name = "bootstrap";
                    break;
                case SessionRequirement.BoundSession:
                    name = "session-bound";
                    break;
                default:
                    name = "undispatched";
                    break;
            }

            return $"{op} is {name} and this peer has no live session in the " +
                $"current lobby (nonce={(transportSessionLive ? "present" : "missing")}, " +
                $"lobby={(transportLobbyIsCurrent ? "current" : "stale")})";
        }

        /// <summary>One diagnostic line for a value this revision does not dispatch.</summary>
        public static string DescribeUndispatched(byte value)
        {
            return $"0x{value:X2} is not a dispatched application opcode in this revision";
        }
    }
}
