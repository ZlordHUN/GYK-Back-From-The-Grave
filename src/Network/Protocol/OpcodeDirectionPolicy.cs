using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Which lobby role may send one application opcode.
    ///
    /// The application lane mixes messages that are authored by one role only
    /// (admission, lobby control, host grants, world-entry start) with lanes that
    /// both roles legitimately use (requests followed by host-canonical snapshots,
    /// per-player movement and presentation, chat, cosmetics, trade and sleep
    /// negotiation). Without a declared policy each handler has to remember the
    /// rule for its own opcode, and a missing check is invisible: a client could
    /// make the host process a host-only operation, or a client could be made to
    /// accept a peer-authored message its subsystem assumes came from the host.
    /// This table is the single reviewed answer, checked before any handler parses
    /// the payload.
    /// </summary>
    public enum OpDirection
    {
        /// <summary>
        /// Not a dispatched application opcode (undefined value, or a value this
        /// revision reserves). Always rejected: an unknown opcode is never
        /// forwarded to a subsystem.
        /// </summary>
        None = 0,

        /// <summary>Only the current lobby owner may send it to a member.</summary>
        HostToClient = 1,

        /// <summary>Only a non-owner member may send it to the owner.</summary>
        ClientToHost = 2,

        /// <summary>
        /// Either role may send it. The owning subsystem still validates the
        /// sender for its own authority rules (expected host, actor ownership,
        /// session binding), which is not duplicated here.
        /// </summary>
        Bidirectional = 3,

        /// <summary>
        /// Chunked bulk lane (the save/checkpoint transfer). Either role may send
        /// it, because the request/acknowledgement frames travel opposite to the
        /// payload frames; the transfer state machine binds the peer, the transfer
        /// identity and the receive-boundary limits.
        /// </summary>
        BulkTransfer = 4
    }

    public static class OpcodeDirectionPolicy
    {
        /// <summary>The only remaining non-opcode application frames.</summary>
        public static bool IsLegacySaveFrame(byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length)
                return false;
            string prefix = data[0] == (byte)'S' ? "SAVE_" : "REQUEST_SAVE";
            if (length < prefix.Length)
                return false;
            for (int i = 0; i < prefix.Length; i++)
                if (data[i] != (byte)prefix[i])
                    return false;
            return true;
        }

        /// <summary>
        /// The declared direction of one opcode. False only for values that are
        /// not dispatched application opcodes in this revision.
        /// </summary>
        public static bool TryGetDirection(Op op, out OpDirection direction)
        {
            switch (op)
            {
                // ---- Admission and pre-lobby control -------------------------
                // The compatibility Hello is a client's bootstrap message to the
                // host. It is consumed by the ingress before dispatch, and the
                // direction is declared here so the table stays complete.
                case Op.Hello:
                    direction = OpDirection.ClientToHost;
                    return true;
                case Op.Ping:
                case Op.Pong:
                    // Both roles keepalive and probe each other.
                    direction = OpDirection.Bidirectional;
                    return true;
                case Op.Invite:
                    // Any member may invite a friend into the lobby it is in.
                    direction = OpDirection.Bidirectional;
                    return true;
                case Op.LobbyRequest:
                    // A joining peer asks the host for the lobby identity.
                    direction = OpDirection.ClientToHost;
                    return true;
                case Op.LobbyInfo:
                    // The host answers with its lobby identity.
                    direction = OpDirection.HostToClient;
                    return true;

                // ---- World-entry barrier ------------------------------------
                // The host starts the attempt and drives Prepare/Release; each
                // member reports its own readiness and Prepared acknowledgement.
                case Op.GameStart:
                    direction = OpDirection.HostToClient;
                    return true;
                case Op.RunningGameJoinResponse:
                case Op.WorldParticipantRoster:
                    direction = OpDirection.HostToClient;
                    return true;
                case Op.WorldGenerationEnvelope:
                    // The inner opcode's direction is checked after strict
                    // envelope admission; the wrapper itself is transport-only.
                    direction = OpDirection.Bidirectional;
                    return true;
                case Op.RunningGameJoinRequest:
                case Op.RunningGameJoinCancel:
                    direction = OpDirection.ClientToHost;
                    return true;
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                    direction = OpDirection.Bidirectional;
                    return true;
                case Op.GameLoaded:
                    // The state-receiver readiness proof is client-authored.
                    direction = OpDirection.ClientToHost;
                    return true;

                // ---- Player state and presentation ---------------------------
                // Every peer authors its own player; visuals are per-owner.
                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerAnimation:
                case Op.PlayerParity:
                case Op.PlayerVisualSync:
                case Op.PlayerParamSync:
                case Op.PlayerCosmetics:
                case Op.CosmeticsRequest:
                case Op.WorkIndicatorSync:
                case Op.FishingPresentation:
                case Op.ChatMessage:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Host-canonical gameplay lanes ---------------------------
                // Requests/snapshots travel to the host and canonical state back
                // to members, so both roles send on these opcodes.
                case Op.TimeSync:
                case Op.WGODestroy:
                case Op.InventorySync:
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
                case Op.CutsceneSync:
                case Op.CutsceneWalkTo:
                case Op.CutsceneComplete:
                case Op.CutsceneCamera:
                case Op.NpcInteraction:
                case Op.NpcInteractionComplete:
                case Op.SkipIntro:
                case Op.IntroSkipState:
                case Op.SpawnSync:
                case Op.DungeonSync:
                case Op.DungeonEntry:
                case Op.FishingSync:
                case Op.WGOTransformSync:
                case Op.NpcVisualSync:
                case Op.SleepSync:
                case Op.PlayerTrade:
                case Op.ManualSaveActivity:
                case Op.StateBaseline:
                case Op.PlayerIdentificationColor:
                case Op.CampaignBodyCapacityIntent:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Host-canonical live-world state ------------------------
                // Members never author or relay a snapshot as canonical state.
                case Op.WGOStateSync:
                // Only the host writes these three; no member-to-host sender exists, so the
                // funnel refuses a member frame before any handler (S13g, was Bidirectional).
                case Op.WeatherSync:
                case Op.WorkerSync:
                case Op.DLCSync:
                    direction = OpDirection.HostToClient;
                    return true;

                // ---- Host-authored control and grants ------------------------
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                case Op.LobbyKick:
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.AchievementRelay:
                    direction = OpDirection.HostToClient;
                    return true;

                // ---- Host-authored post-save notice --------------------------
                // After its save completes, the host announces the exact slot and
                // save hash to every admitted member, and each member records its
                // own character profile against it. Only the host sends it
                // (JoinerProfileManager.NotifyHostSaveCompleted requires the host
                // role) and the receiver binds it to the host as sender.
                case Op.JoinerProfileCommit:
                    direction = OpDirection.HostToClient;
                    return true;

                // ---- Client-authored requests --------------------------------
                case Op.HostSaveListRequest:
                case Op.DebugGiveRequest:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                    direction = OpDirection.ClientToHost;
                    return true;

                // ---- Client diagnostics ------------------------------------------
                // A client's own log lines, written into the host's log.
                case Op.ClientLogRelay:
                    direction = OpDirection.ClientToHost;
                    return true;

                // ---- Host-authority interaction relay ------------------------
                // Clients relay validated high-risk operations to the host.
                case Op.InteractionRequest:
                case Op.InteractionZeroHp:
                    direction = OpDirection.ClientToHost;
                    return true;

                // ---- Bulk transfer -------------------------------------------
                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                    direction = OpDirection.BulkTransfer;
                    return true;

                // ---- Lobby-lane keepalive ------------------------------------
                case Op.Heartbeat:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Native-route health probe -------------------------------
                // Every member judges every other member it reaches natively,
                // clients included, so either role may probe and answer.
                case Op.PeerHealthProbe:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Presentation commands -----------------------------------
                // The initiator of a cutscene, host or client, sends them to the
                // members of its world, and each receiver checkpoints them
                // under the authenticated sender.
                case Op.SceneTeleport:
                case Op.SceneFacing:
                case Op.PresentationCommand:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Guest presentation -------------------------------------
                // Sent by a client to the other clients. The table has no client-to-client
                // direction, so the lane is declared bidirectional like the other
                // sender-authored presentation, and the receiver refuses a host
                // as local role or as sender before it reads the body.
                case Op.GuestPresentation:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Story quest items ---------------------------------------
                // A member reports what its game saw and the host answers with the
                // campaign's whole record, on one opcode. Each inner kind is authored
                // by one role: its reviewed row in StoryQuestItemLanePolicy fixes the
                // direction, and the lane checks it before the payload is read.
                case Op.StoryItemRecord:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Native bootstrap enrollment -----------------------------
                // Prepare/Published travel host to entrant and Profile travels
                // entrant to host on one opcode; the enrollment coordinator
                // enforces each kind's role against the exact attempt.
                case Op.NativeBootstrapEnrollment:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Host-command transport ----------------------------------
                // A member sends a request to the host, and the host answers with
                // one result. Each opcode has one direction, so the other role's
                // frame is refused before it is read.
                case Op.HostCommandRequest:
                    direction = OpDirection.ClientToHost;
                    return true;
                case Op.HostCommandResult:
                    direction = OpDirection.HostToClient;
                    return true;

                // ---- Multiplayer save lane -----------------------------------
                // The host asks a member for its own character body and tells it
                // the result and the thaw; a member uploads its own body and asks
                // for a save. The opcode is bidirectional because it carries both;
                // the direction of each inner kind is its reviewed row in
                // MultiplayerSaveLanePolicy, checked before the kind is read.
                case Op.MultiplayerSave:
                    direction = OpDirection.Bidirectional;
                    return true;

                // ---- Retired/legacy opcodes ----------------------------------
                // Chat history is exchanged as a legacy string message, not as an
                // application opcode. The value is retired, so it is not
                // admissible; the save lane is authorized separately in
                // SaveStringLanePolicy.
                case Op.ChatHistory:
                    direction = OpDirection.None;
                    return false;

                default:
                    direction = OpDirection.None;
                    return false;
            }
        }

        /// <summary>
        /// True when a packet may be dispatched. <paramref name="localIsHost"/>
        /// is this peer's role in the lobby; <paramref name="senderIsHost"/> says
        /// whether the sender is the exact current lobby owner.
        /// </summary>
        public static bool IsAllowed(
            OpDirection direction,
            bool localIsHost,
            bool senderIsHost)
        {
            switch (direction)
            {
                case OpDirection.HostToClient:
                    return !localIsHost && senderIsHost;
                case OpDirection.ClientToHost:
                    return localIsHost && !senderIsHost;
                case OpDirection.Bidirectional:
                case OpDirection.BulkTransfer:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when a packet may be dispatched, including the opcode lookup. An
        /// unknown opcode is never allowed.
        /// </summary>
        public static bool IsAllowed(Op op, bool localIsHost, bool senderIsHost)
        {
            return TryGetDirection(op, out OpDirection direction) &&
                IsAllowed(direction, localIsHost, senderIsHost);
        }

        /// <summary>
        /// One log line naming the opcode, the declared direction and both roles,
        /// so a rejection is diagnosable without a packet capture.
        /// </summary>
        public static string DescribeViolation(
            Op op,
            OpDirection direction,
            bool localIsHost,
            bool senderIsHost)
        {
            string requirement;
            switch (direction)
            {
                case OpDirection.HostToClient:
                    requirement = "only the lobby host may send it";
                    break;
                case OpDirection.ClientToHost:
                    requirement = "only a lobby member may send it to the host";
                    break;
                case OpDirection.None:
                    requirement = "it is not a dispatched application opcode";
                    break;
                default:
                    requirement = "it is not admissible";
                    break;
            }

            return $"{op} is {direction} ({requirement}); " +
                $"local_role={(localIsHost ? "host" : "client")}, " +
                $"sender_role={(senderIsHost ? "host" : "client")}";
        }
    }
}
