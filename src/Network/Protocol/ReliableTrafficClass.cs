namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// How urgently one reliable application frame has to leave the local send
    /// queue.
    ///
    /// Every reliable send used to share one ordered queue per peer, so a save
    /// transfer or a snapshot burst sat in front of the keepalive, the world-entry
    /// barrier and ordinary gameplay, and a queue filled by bulk payload refused
    /// the control frame that would have ended the stall. The class is the single
    /// reviewed answer to "may this frame wait behind a bulk burst, and may a bulk
    /// burst use up its admission budget?". It is a local scheduling decision
    /// only: it is not on the wire, it grants no authority, and it never
    /// validates the frame it describes.
    /// </summary>
    public enum ReliableTrafficClass : byte
    {
        /// <summary>
        /// Not a class. This is the value left in an out parameter for an
        /// undefined or retired opcode, and the scheduler refuses it, so a
        /// default-initialized value can never be scheduled as control traffic.
        /// </summary>
        None = 0,

        /// <summary>
        /// Small session and world-entry control frames whose delay stalls a
        /// whole session (handshake, keepalive, barrier, join admission, roster).
        /// The ordered-lane model keeps it in order with gameplay of the same peer
        /// and lets it overtake bulk only.
        /// </summary>
        Control = 1,

        /// <summary>
        /// Everything whose order against other gameplay frames is not proven
        /// independent. This is the default for any frame the table cannot name.
        /// </summary>
        Gameplay = 2,

        /// <summary>
        /// Chunked save-transfer payload. It may be delayed behind gameplay but
        /// keeps a guaranteed share of the bytes, so it cannot be starved.
        /// </summary>
        Bulk = 3
    }

    /// <summary>
    /// Bit set of traffic classes a caller is able to send right now. A caller
    /// that cannot take bulk at the moment (for example because the ordered lane
    /// is busy) leaves the bit out instead of dequeuing and re-queuing.
    /// </summary>
    public static class ReliableTrafficClassMask
    {
        public const int None = 0;
        public const int Control = 1;
        public const int Gameplay = 2;
        public const int Bulk = 4;
        public const int All = Control | Gameplay | Bulk;

        /// <summary>The bit of one class; zero for anything that is not a class.</summary>
        public static int Of(ReliableTrafficClass cls)
        {
            switch (cls)
            {
                case ReliableTrafficClass.Control:
                    return Control;
                case ReliableTrafficClass.Gameplay:
                    return Gameplay;
                case ReliableTrafficClass.Bulk:
                    return Bulk;
                default:
                    return None;
            }
        }
    }

    /// <summary>
    /// The reviewed traffic class of every application opcode and of every
    /// complete outbound frame.
    ///
    /// The table is exhaustive on purpose: an opcode added without a class
    /// decision is not classified, which fails the opcode-coverage test instead
    /// of silently inheriting a priority. At run time such a frame is scheduled
    /// as gameplay, never as control and never as bulk, so a missing decision can
    /// neither jump the queue nor be parked behind it.
    ///
    /// Bulk is deliberately minimal. Snapshot lanes (state baselines, WGO state,
    /// zone navigation, inventory) stay gameplay because their order against the
    /// deltas of the same lane is not proven independent; moving one of them is a
    /// separate reviewed change with its own receiver evidence.
    /// </summary>
    public static class OpcodeTrafficClassPolicy
    {
        /// <summary>
        /// True for an opcode whose frame must still finish delivery after its
        /// peer is released: the host's kick, which a released peer has to receive.
        /// A release keeps such a frame until it is sent or times out instead of
        /// cancelling it (see <see cref="ReliableSendLanes{T}"/>). Only LobbyKick
        /// qualifies, because it is the only frame the revert notes name.
        /// </summary>
        public static bool FinishesDeliveryOnRelease(Op op) => op == Op.LobbyKick;

        /// <summary>The ordered application lane.</summary>
        public const int ApplicationLane = 0;

        /// <summary>
        /// The lobby lane. It is a separate ordered stream, so classifying all of
        /// it as one class cannot reorder it against the application lane or
        /// against itself.
        /// </summary>
        public const int LobbyLane = 1;

        /// <summary>
        /// Offset of the inner application opcode inside a world-generation
        /// envelope: wrapper opcode, version, lobby, host, session epoch, world
        /// generation, sender nonce and the inner length. It repeats
        /// WorldGenerationEnvelopeCodec.FixedHeaderBytes so that this policy stays
        /// linkable without the codec's reader/writer dependencies; the scheduler
        /// suite links the real codec and fails when the two differ.
        /// </summary>
        internal const int EnvelopeInnerOpcodeOffset =
            1 + 1 + 5 * sizeof(ulong) + sizeof(int);

        /// <summary>
        /// The declared class of one opcode. False, with
        /// <see cref="ReliableTrafficClass.None"/>, for values that are not
        /// dispatched application opcodes in this revision (undefined, retired
        /// and the transport-reserved tags).
        /// </summary>
        public static bool TryClassify(Op op, out ReliableTrafficClass cls)
        {
            switch (op)
            {
                // ---- Admission, keepalive and lobby control ------------------
                // Small, rare, and a session stalls until they arrive.
                case Op.Hello:
                case Op.Ping:
                case Op.Pong:
                case Op.Invite:
                case Op.LobbyRequest:
                case Op.LobbyInfo:
                case Op.LobbyKick:
                case Op.Heartbeat:
                case Op.PeerHealthProbe:
                    cls = ReliableTrafficClass.Control;
                    return true;

                // ---- World-entry barrier and running-world admission ---------
                // Every member waits on these; none of them carries world state.
                case Op.GameStart:
                case Op.GameLoaded:
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                case Op.RunningGameJoinRequest:
                case Op.RunningGameJoinResponse:
                case Op.RunningGameJoinCancel:
                case Op.WorldParticipantRoster:
                    cls = ReliableTrafficClass.Control;
                    return true;

                // ---- Bulk transfer payload -----------------------------------
                // Only the payload frames. The request and acknowledgement travel
                // opposite to the payload and stay gameplay, so a bulk backlog on
                // one side never delays the handshake that drives the transfer.
                //
                // These five legacy binary save opcodes are dispatched on receive
                // only. The live checkpoint transfer uses CheckpointTransfer, one
                // opcode for both handshake and content; it remains gameplay so
                // those phases keep their established order. ClassifyFrame
                // recognizes the legacy string lane by the dispatcher's prefix
                // test: the host's strings are bulk, the member's request strings
                // gameplay.
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                    cls = ReliableTrafficClass.Bulk;
                    return true;

                // ---- Gameplay transfer opcodes -----------------------------
                // The legacy request and acknowledgement stay beside gameplay.
                // CheckpointTransfer carries every protocol phase on one opcode,
                // so its request and content keep one ordered classification.
                case Op.SaveRequest:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                case Op.NativeBootstrapEnrollment:
                case Op.MultiplayerSave:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Host-command transport ----------------------------------
                // The request and the result are small and must not fill a peer's
                // control budget, so they travel as gameplay.
                case Op.HostCommandRequest:
                case Op.HostCommandResult:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Envelope wrapper ----------------------------------------
                // The wrapper alone says nothing; a complete frame is classified
                // by its inner opcode in ClassifyFrame.
                case Op.WorldGenerationEnvelope:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Player state and presentation ---------------------------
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
                case Op.GuestPresentation:
                case Op.PlayerIdentificationColor:
                case Op.ChatMessage:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;
                // A client's log lines: small frames (8 KiB of text at most) that keep
                // their own order. Bulk is reserved for the bulk-transfer lane.
                case Op.ClientLogRelay:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Gameplay lanes, including every snapshot lane -----------
                // Snapshots stay beside their deltas until a lane proves that its
                // receiver tolerates the reordering.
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
                case Op.CutsceneSync:
                case Op.CutsceneWalkTo:
                case Op.CutsceneComplete:
                case Op.CutsceneCamera:
                case Op.SceneTeleport:
                case Op.SceneFacing:
                case Op.PresentationCommand:
                case Op.NpcInteraction:
                case Op.NpcInteractionComplete:
                case Op.SkipIntro:
                case Op.IntroSkipState:
                case Op.SpawnSync:
                case Op.DungeonSync:
                case Op.DungeonEntry:
                case Op.WorkerSync:
                case Op.FishingSync:
                case Op.DLCSync:
                case Op.WGOTransformSync:
                case Op.NpcVisualSync:
                case Op.SleepSync:
                case Op.PlayerTrade:
                case Op.ManualSaveActivity:
                case Op.StateBaseline:
                case Op.CampaignBodyCapacityIntent:
                case Op.StoryItemRecord:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Host save-slot mirror, grants and relays ----------------
                case Op.HostSaveListRequest:
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                case Op.JoinerProfileCommit:
                case Op.InteractionRequest:
                case Op.InteractionZeroHp:
                case Op.DebugGiveRequest:
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.AchievementRelay:
                    cls = ReliableTrafficClass.Gameplay;
                    return true;

                // ---- Retired/legacy opcodes ----------------------------------
                // Chat history is not a dispatched opcode; it has no class.
                case Op.ChatHistory:
                    cls = ReliableTrafficClass.None;
                    return false;

                default:
                    cls = ReliableTrafficClass.None;
                    return false;
            }
        }

        /// <summary>
        /// The class of one complete outbound frame on one lane. Always one of
        /// the three classes: anything this table cannot name is gameplay.
        ///
        /// A frame above the single native reliable packet size is gameplay
        /// whatever it carries. The native route sends such a frame as numbered
        /// fragments whose identifiers are committed in admission order, so all
        /// of them must leave through one queue; letting a class overtake would
        /// make the receiver discard the overtaken message.
        /// </summary>
        public static ReliableTrafficClass ClassifyFrame(int lane, byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length)
                return ReliableTrafficClass.Gameplay;
            if (length > WorldApplicationTransportLimits.MaxNativeReliablePacketBytes)
                return ReliableTrafficClass.Gameplay;
            // The lobby lane carries chat and ready text in frames of up to
            // 256 KiB. It is one gameplay stream (product decision of
            // 2026-10-28): as control, four large lobby frames would fill a
            // peer's control byte budget and refuse its heartbeats and
            // barriers.
            if (lane == LobbyLane)
                return ReliableTrafficClass.Gameplay;
            if (lane != ApplicationLane)
                return ReliableTrafficClass.Gameplay;

            // The legacy string save lane is recognized by the dispatcher's own
            // prefix test. The host's transfer strings (SAVE_*) are one ordered
            // bulk stream. The member's REQUEST_SAVE and REQUEST_SAVE_HASHED
            // strings travel the other way and start and retry the transfer,
            // so they are gameplay, like the binary request opcode (product
            // decision of 2026-10-28). The prefix test admits only the SAVE_
            // and REQUEST_SAVE prefixes, so the first byte tells them apart.
            // CheckpointTransfer is a separate binary opcode and stays
            // gameplay because it carries both handshake and content phases.
            if (OpcodeDirectionPolicy.IsLegacySaveFrame(data, length))
                return data[0] == (byte)'S'
                    ? ReliableTrafficClass.Bulk
                    : ReliableTrafficClass.Gameplay;

            Op op = (Op)data[0];
            if (op == Op.WorldGenerationEnvelope)
            {
                // A wrapper without an inner opcode is never valid and gets no
                // priority. One that claims to wrap another wrapper is not
                // valid either; the table gives the wrapper itself gameplay.
                if (length <= EnvelopeInnerOpcodeOffset)
                    return ReliableTrafficClass.Gameplay;
                op = (Op)data[EnvelopeInnerOpcodeOffset];
            }

            return TryClassify(op, out ReliableTrafficClass cls)
                ? cls
                : ReliableTrafficClass.Gameplay;
        }
    }
}
