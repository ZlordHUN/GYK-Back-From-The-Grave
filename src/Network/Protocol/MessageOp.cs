namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Binary message opcodes. Each message type has a 1-byte opcode followed by payload.
    /// More efficient than string-based protocol for frequent messages like position updates.
    /// </summary>
    public enum Op : byte
    {
        // Connection/Handshake (1-9)
        Hello = 1,        // Product version + protocol revision admission handshake
        Ping = 2,
        Pong = 9,
        Invite = 3,
        GameStart = 4,
        GameLoaded = 5,
        ReadyToPlay = 6,
        LobbyRequest = 7,  // Request lobby ID from host (for Steam Rich Presence join)
        LobbyInfo = 8,     // Host responds with lobby ID

        // Player State (10-19)
        PlayerPosition = 10,
        PlayerState = 11,
        PlayerAnimation = 12, // Animation state sync (tool use, attack, etc.)
        PlayerParity = 13,    // Full player stat/buff/action parity snapshot

        // Game Sync (20-29)
        TimeSync = 20,
        WGODestroy = 21,
        WeatherSync = 22,
        InventorySync = 23,
        WGOStateSync = 24,
        CraftSync = 25,
        TechSync = 26,
        QuestSync = 27,
        ZoneNavSync = 28,
        CombatSync = 29,

        // Dialogue (30-39)
        DialogueStart = 30,
        DialogueAdvance = 31,
        DialogueEnd = 32,
        DialogueChoice = 33,
        DialogueBubble = 34,
        DialogueOptions = 35,    // Read-only mirror of the initiating player's visible answer list
        DialogueHover = 36,      // Currently highlighted answer index (-1 = none)

        // Save Transfer (40-49)
        SaveRequest = 40,
        SaveStart = 41,
        SaveChunk = 42,
        SaveEnd = 43,
        SaveAck = 44,

        // Chat (50-59)
        ChatMessage = 50,
        ChatHistory = 51,

        // Player Cosmetics (60-69)
        PlayerCosmetics = 60,
        CosmeticsRequest = 61,

        // Cutscene/FlowScript Sync (70-79)
        CutsceneSync = 70,     // FlowScript name + origin + facing + zone + sender run number (u32, non-zero) + flags byte (bit 0 = late join); every field required
        CutsceneWalkTo = 71,  // Tell remote player to walk to a position next to the local player and face a direction
        CutsceneComplete = 76,    // FlowScript finished: name + origin + zone + the run number of the start it ends (u32, non-zero); ends only that run
        CutsceneCamera = 78,      // Mirror live cutscene CameraFlyTo/CameraFlyBack commands

        // Lobby host save slot mirror (72-74)
        HostSaveListRequest = 72, // Client -> host: please send me your save slot list
        HostSaveList = 73,        // Host -> client: here is the list of save slots (+ currently selected)
        HostSaveSelected = 74,    // Host -> all: this is the filename I just selected

        // NPC interaction sync (75)
        NpcInteraction = 75,      // Replay an NPC interaction (dialogue, intro, etc.) on the remote machine

        // Intro skip sync (77, 79)
        SkipIntro = 77,           // Tell remote player to skip the intro cutscene
        IntroSkipState = 79,      // Host-arbitrated intro skip owner and hold progress

        // Player param sync (80)
        PlayerParamSync = 80,
        PlayerVisualSync = 81,

        // Spawn sync (85)
        SpawnSync = 85,

        // Dungeon sync (90)
        DungeonSync = 90,

        // Worker sync (95)
        WorkerSync = 95,

        // Fishing sync (96)
        FishingSync = 96,

        // DLC sync (97)
        DLCSync = 97,

        // Live transform and host-authority lanes (98-100)
        WGOTransformSync = 98,
        InteractionRequest = 99,
        InteractionZeroHp = 100,
        NpcVisualSync = 101,

        // Lobby, reliable-transport, sleep, NPC-flow, trade, save UI, and debug control (102-113)
        LobbyKick = 102,          // Host asks a client to leave the lobby/session
        WorkIndicatorSync = 103,  // Remote player-owned HP/crafting progress indicator
        Heartbeat = 104,          // RNET v2 keepalive, delivered inside the reliable channel
        WorldEntryBarrier = 105,  // Prepare/ack/release barrier for synchronized world entry
        JoinerProfileCommit = 106, // Legacy host slot + SHA-256 post-save notice; not atomic character certification
        NpcInteractionComplete = 107, // Temporary NPC visual authority returned after the player-bound flow ends
        SleepSync = 108,          // Host-arbitrated sleep roster, quorum, and synchronized wake
        PlayerTrade = 109,        // Host-coordinated invitations, escrow offers, readiness, and commit
        ManualSaveActivity = 110, // Show/hide the shared vanilla saving indicator
        DebugGiveRequest = 111,   // Client -> host: request an authenticated item grant
        DebugGiveGrant = 112,     // Host -> target client: grant item on its locally-owned player
        DebugGiveResult = 113,    // Host -> requesting client: request acceptance/rejection notice
        FishingPresentation = 114, // Player-owned fishing pose and passive minigame progress
        StateBaseline = 115, // Targeted subsystem snapshots and exact applied/stale receipts
        PlayerIdentificationColor = 116, // Host-authoritative campaign colour claims/assignments
        DebugKillRequest = 117,   // Client -> host: request an authenticated kill of a named player
        DebugKillGrant = 118,     // Host -> target client: kill its locally-owned player natively
        DebugKillResult = 119,    // Host -> requesting client: request acceptance/rejection notice

        // Running-world late join and host-authorized world participation roster
        RunningGameJoinRequest = 120, // Ready lobby client -> host: request a targeted running-world load
        RunningGameJoinResponse = 121, // Host -> requester: bounded accept/refuse for one request nonce
        RunningGameJoinCancel = 122, // Requester -> host: cancel one exact accepted running-world attempt
        WorldParticipantRoster = 123, // Host -> admitted clients: current world-visible actors
        CheckpointTransfer = 124, // Authenticated preactivation passive checkpoint transfer
        WorldGenerationEnvelope = 125, // Strict application frame for one active native world lifetime
        CampaignBodyCapacityIntent = 126, // Host-arbitrated audited campaign body-capacity occurrence
        NativeBootstrapEnrollment = 127, // Exact new-game H2 entrant prepare, fresh profile, and publication notice

        // Liveness of a member reached over the native fallback route
        PeerHealthProbe = 128, // Lobby/epoch-bound probe or answer; any member -> any member, unreliable

        // Cutscene presentation commands, received in shadow mode
        PresentationCommand = 129, // Initiator -> members in its world: one epoch-bound command, checkpointed, never applied

        // Host-command transport (protocol 66, decisions 41 and 43). Byte 0 is the opcode and
        // the envelope frame starts at offset 1. Members send requests on 130; the host sends
        // results and checkpoint-head notices on 131.
        HostCommandRequest = 130, // Member -> host: one host-command request frame
        HostCommandResult = 131, // Host -> member: one host-command result frame

        // Multiplayer save lane (protocol 61).
        MultiplayerSave = 132, // World-generation lane: record-round ask, own-character upload, save request/result, cut release

        // Story quest items (protocol 61): the host's record of what the story holds and has used up
        StoryItemRecord = 133, // Member -> host: one observed story acquisition or consumption; host -> member: the campaign's current record

        // /kill outcome (protocol 66, unreleased): the target reports, to the host alone, whether the
        // grant it received started a death or was refused. The host answers the issuer on 119.
        DebugKillOutcome = 134, // Target member -> host: executed or refused stage of one granted kill intent

        // Guest dungeon entry (protocol 66, unreleased): request and host answer, entered and left notices,
        // and the host's occupancy for members. One DungeonEntryCodec frame per opcode, kind checked inside.
        DungeonEntry = 135,

        // Scene teleport (protocol 66, unreleased, decisions 87-88): the runner of a cutscene reports the teleport
        // of its own player. One SceneTeleportFrame body per frame; the receiver checks the sender and the scene.
        SceneTeleport = 136,

        // Platform achievement relay (protocol 66, unreleased, decision 114): the host sends each unlock it makes, and
        // the unlocked ids to a member when it is admitted. One AchievementRelayFrame body per frame; the receiver
        // checks the sender (the session's host), the epoch and the id.
        AchievementRelay = 137,

        // Guest presentation (protocol 66, unreleased, decisions B3 and D2): a client sends its own pose, carried item
        // and area facts directly to the other non-host members, as movement already does, so a client that watches
        // another client sees what that client does. One GuestPresentationFrame body per frame; the receiver checks the
        // sender (a remote member that is not the host), the origin, the epoch, the sender's current nonce and a
        // per-origin sequence floor. Presentation only: no campaign data, no buff, no acknowledgement.
        GuestPresentation = 138,

        // Scene facing (protocol 66, unreleased): the runner of a cutscene reports that the scene turned its own
        // player, so each participant turns the same way. One SceneFacingFrame body per frame; the receiver checks
        // the sender, the epoch and the scene, and turns only its own player while it participates.
        SceneFacing = 139,

        // Client log relay (protocol 66, unreleased, user decision 2026-12-06): a client sends batches of its own
        // log lines to the host, which writes them into its own log behind the sender's nametag. Always on. One
        // ClientLogRelay frame per batch; the receiver checks the sender (a validated member) and the frame's limits,
        // and only writes text: no state, no acknowledgement.
        ClientLogRelay = 140,

        // 0xFE and 0xFF are permanently reserved for RNET v2 wire frames and must
        // never be assigned as application Op values.
    }
}
