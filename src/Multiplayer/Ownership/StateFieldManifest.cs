using System;
using System.Collections.Generic;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The trust lane a mixed payload field belongs to. A lane answers which
    /// authorization may install a value; it is not a storage location. Every
    /// mixed payload must be split into explicit lanes so a whole serialized
    /// root is never treated as entirely shared or entirely personal.
    /// </summary>
    public enum StateFieldLane
    {
        /// <summary>Session framing consumed by the transport, never by gameplay.</summary>
        Envelope,

        /// <summary>Shared campaign content, installable only from an authoritative host checkpoint.</summary>
        SharedCampaign,

        /// <summary>Steam-ID-keyed character content, installable only from the admitted owner's record.</summary>
        CharacterRecord,

        /// <summary>Live presentation of the sending actor, installable only for the current session.</summary>
        SenderSessionRuntime,

        /// <summary>This machine's local configuration, never satisfied by peer input.</summary>
        LocalConfigurationStore,

        /// <summary>
        /// Host weather presentation, installable only when the receiver's
        /// local engine state and preset match the packet.
        /// </summary>
        MatchingEnvironmentPresentation,

        /// <summary>Lease-scoped shared workstation projection; not a host checkpoint.</summary>
        AdmittedWorkstationProjection,

        /// <summary>Session-scoped arguments to an explicitly admitted craft operation, not a peer state snapshot.</summary>
        AdmittedCraftOperation,

        /// <summary>Member-authored combat arguments consumed only after current actor, session and target admission plus host arbitration.</summary>
        AdmittedCombatOperation,

        /// <summary>Session, campaign-selector and character-shadow arguments consumed only by an admitted InventorySync v3 operation.</summary>
        AdmittedInventoryOperation,

        /// <summary>Host-admitted shared live navigation projection, not a durable checkpoint.</summary>
        AdmittedNavigationProjection,

        /// <summary>Exact host-scoped local navigation compatibility state for the active session.</summary>
        AdmittedNavigationSession,

        /// <summary>Arguments consumed only by the authenticated ZoneNav event operation.</summary>
        AdmittedNavigationOperation,

        /// <summary>Consent values consumed only by the exact trade-readiness gate.</summary>
        AdmittedTradeReadiness,

        /// <summary>Host-canonical membership of this world session, never durable campaign state.</summary>
        HostSessionMembership,

        /// <summary>
        /// A shared campaign value (a world-object health, durability, progress,
        /// death claim, loose drop or destroy; a craft or technology unlock; a
        /// fish record; a replacement or placement a member asks the host to
        /// make) authored by an admitted peer and installed by the receiver
        /// after its own exact per-field admission. It is neither a host
        /// checkpoint nor a host decision about the value: the lane records
        /// what the combat, destroy, spawn, technology-event and fishing frames
        /// do today and is scoped to the fields their vocabularies name.
        /// </summary>
        AdmittedPeerWorldEdit,

        /// <summary>Locally computed and never installed from a peer value.</summary>
        LocalDerived,
        AdmittedTradeOperation
    }

    /// <summary>
    /// What a boundary may do with a field. The enumeration deliberately cannot
    /// express "copy the peer value into any layer", so an unclassified or
    /// mismatched field cannot be given an apply-anyway disposition. The last
    /// two members describe fields that are read (and optionally published) but
    /// never installed from another process's value.
    /// </summary>
    public enum StateFieldDisposition
    {
        ConsumeAsFraming,
        InstallAuthoritative,
        InstallAdmittedOwner,
        InstallSenderSession,
        InstallLocalConfiguration,
        InstallMatchingEnvironmentPresentation,
        InstallAdmittedWorkstationProjection,
        /// <summary>Consume an argument only inside its exact authenticated craft operation/effect boundary.</summary>
        ConsumeAsAdmittedOperation,
        /// <summary>Consume a member-authored combat work amount only inside the exact host-validated operation.</summary>
        ConsumeAsAdmittedCombatOperation,
        /// <summary>Consume an argument only inside its exact authenticated InventorySync v3 operation boundary.</summary>
        ConsumeAsAdmittedInventoryOperation,
        /// <summary>Install only the exact host-admitted live navigation projection fields.</summary>
        InstallAdmittedNavigationProjection,
        /// <summary>Install only the exact host-scoped navigation lock pair in this active session.</summary>
        InstallAdmittedNavigationSession,
        /// <summary>Consume only exact ZoneNav event arguments at their variant-specific effect boundary.</summary>
        ConsumeAsAdmittedNavigationOperation,
        /// <summary>Consume only exact trade-readiness consent fields at the readiness state transition.</summary>
        ConsumeAsAdmittedTradeReadiness,
        ConsumeAsAdmittedTradeOperation,
        InstallHostSessionMembership,
        /// <summary>Install a peer-authored shared campaign value after the receiver's exact per-field admission; the fields the combat, destroy, spawn, technology-event and fishing vocabularies name.</summary>
        InstallAdmittedPeerWorldEdit,
        MatchLocalWeatherContext,
        RecomputeLocally,
        RecurseIntoChildren,

        /// <summary>
        /// Read as a replication or verification source on the process that owns
        /// the value. It is never installed into another process from a peer
        /// value, so it needs a capture site and no install site.
        /// </summary>
        ReadOnlySource
    }

    /// <summary>
    /// How a field's ownership is corroborated. A field with no anchor must
    /// still declare a lane and ownership, but it cannot borrow a key-level
    /// decision it does not have.
    /// </summary>
    public enum StateFieldAnchor
    {
        None,

        /// <summary>Resolves through the player-root policy table.</summary>
        PlayerRootField,

        /// <summary>Resolves through the player GameRes key policy.</summary>
        PlayerGameResKey,

        /// <summary>Resolves through the serialized item field policy in the payload's item context.</summary>
        ItemField,

        /// <summary>Resolves through the session actor item projection policy.</summary>
        SessionItemProjection,

        /// <summary>
        /// A member of the payload's own declared record type. It is
        /// corroborated by that type's member-coverage audit rather than by a
        /// key-level table.
        /// </summary>
        RecordMember,

        /// <summary>Resolves through the exact native GameSave field vocabulary.</summary>
        CampaignSaveField,

        /// <summary>Resolves through the independently pinned protocol-40 WGO wire vocabulary.</summary>
        WgoWireField,

        /// <summary>Resolves through the independently pinned weather wire DTO vocabulary.</summary>
        WeatherWireField,

        /// <summary>Resolves through the exact session baseline envelope record vocabulary.</summary>
        BaselineEnvelopeWireField,

        /// <summary>Resolves through the exact immutable TimeSync wire-record vocabulary.</summary>
        TimeSyncWireField,

        /// <summary>Resolves through the exact inventory snapshot v2 record vocabulary.</summary>
        InventorySnapshotV2WireField,

        /// <summary>Resolves through the exact six-variant InventorySync v3 operation record vocabulary.</summary>
        InventoryOperationV3WireField,

        /// <summary>Resolves through the exact immutable fishing-recipe request record vocabulary.</summary>
        FishingRecipeUnlockWireField,

        /// <summary>Resolves through the exact movement envelope and sender-session pose vocabulary.</summary>
        PlayerMovementWireField,

        /// <summary>Resolves through the exact refugeecamp v1 snapshot record and its native campaign map.</summary>
        RefugeeSnapshotWireField,

        /// <summary>Resolves through the exact tavern v1 snapshot record and its native campaign map.</summary>
        TavernSnapshotWireField,

        /// <summary>Resolves through the exact sparse craft snapshot and station-lease projection vocabulary.</summary>
        CraftSnapshotWireField,

        /// <summary>Resolves through the exact GCRF v1 envelope and five-way craft event grammar.</summary>
        CraftMessageWireField,

        /// <summary>Resolves through the exact v3 ZoneNav snapshot records and admitted projection.</summary>
        ZoneNavSnapshotWireField,

        /// <summary>Resolves through the exact GZNV v1 session-envelope record.</summary>
        ZoneNavMessageWireField,

        /// <summary>Resolves through the exact five-variant ZoneNav event record.</summary>
        ZoneNavEventWireField,

        /// <summary>Resolves through the exact GTRD v1 fixed trade header record.</summary>
        PlayerTradeWireHeaderWireField,

        /// <summary>Resolves through the exact GQST envelope and event-record wire vocabulary.</summary>
        QuestMessageWireField,

        /// <summary>Resolves through the exact immutable technology-snapshot record and named slot vocabulary.</summary>
        TechnologySnapshotWireField,

        /// <summary>Resolves through the exact worker-entry and registry-snapshot wire-record vocabulary.</summary>
        WorkerRegistryWireField,

        /// <summary>Resolves through the exact four-record quest full-snapshot wire vocabulary.</summary>
        QuestSnapshotWireField,

        /// <summary>Resolves through the exact three-record complete dungeon snapshot wire vocabulary.</summary>
        DungeonSnapshotWireField,

        /// <summary>Resolves through the TimeSync record's exact native day/time install sink.</summary>
        TimeSyncClockSink,

        /// <summary>Exact logical member of the retained player-trade readiness state or request fields.</summary>
        PlayerTradeReadinessWireField,
        PlayerTradeBodyField,

        /// <summary>Exact mutable field of the passive fishing-presentation record.</summary>
        FishingPresentationWireField,

        /// <summary>Resolves through the exact immutable initial-load descriptor and GameStart child schema.</summary>
        WorldEntryLoadAttemptWireField,

        /// <summary>Resolves through the exact scalar ReadyToPlay v1 frame; no CLR frame record exists.</summary>
        WorldEntryReadyWireField,

        /// <summary>Resolves through the exact scalar WorldEntryBarrier v1 frame; no CLR frame record exists.</summary>
        WorldEntryBarrierWireField,

        /// <summary>Resolves through the exact scalar RunningGameJoinRequest v1 frame; no CLR frame record exists.</summary>
        RunningGameJoinRequestWireField,
        RunningGameJoinResponseField,
        RunningGameJoinCancelField,
        WorldParticipantRosterField,
        ManualSaveActivityField,
        CharacterCosmeticsSelection,

        /// <summary>Resolves through the exact CombatSync (opcode 29) per-sub-type frame vocabulary; no CLR record exists.</summary>
        CombatSyncWireField,

        /// <summary>Resolves through the exact WGODestroy (opcode 21) scalar frame vocabulary; no CLR record exists.</summary>
        WgoDestroyWireField,

        /// <summary>Resolves through the exact SpawnSync (opcode 85) per-sub-type frame vocabulary; no CLR record exists.</summary>
        SpawnSyncWireField,

        /// <summary>Resolves through the exact TechSync (opcode 26) text-event prefix vocabulary; no CLR record exists.</summary>
        TechSyncEventWireField,

        /// <summary>Resolves through the exact CampaignBodyCapacityIntent (opcode 126) body vocabulary; no CLR record exists.</summary>
        CampaignBodyCapacityIntentWireField,

        /// <summary>Resolves through the exact FishingSync (opcode 96) per-sub-type frame vocabulary; no CLR record exists.</summary>
        FishingSyncWireField,

        /// <summary>Resolves through the exact WGOTransformSync (opcode 98) frame vocabulary; no CLR record exists.</summary>
        WgoTransformWireField,

        /// <summary>Resolves through the exact WeatherSync (opcode 22) length-prefixed frame vocabulary; the weather record has its own payloads.</summary>
        WeatherSyncWireField,

        /// <summary>Resolves through the exact WGOStateSync (opcode 24) frame vocabulary; the snapshot and envelope bodies have their own payloads.</summary>
        WgoStateSyncWireField,

        /// <summary>Resolves through the exact DLCSync (opcode 97) per-sub-type frame vocabulary; the two snapshot bodies have their own payloads.</summary>
        DlcSyncWireField,

        /// <summary>Resolves through the exact WorkerSync (opcode 95) length-prefixed frame vocabulary; the registry record has its own payloads.</summary>
        WorkerSyncWireField,

        /// <summary>Resolves through the exact StoryItemRecord (opcode 133) per-kind frame vocabulary; the record has its own codec.</summary>
        StoryItemRecordWireField,

        /// <summary>Resolves through the exact SleepSync (opcode 108) per-message-type frame vocabulary; the wake clock body has its own payload.</summary>
        SleepSyncWireField,

        /// <summary>Resolves through the exact InteractionZeroHp (opcode 100) length-prefixed member request vocabulary; no CLR record exists.</summary>
        InteractionZeroHpWireField,

        /// <summary>Resolves through the exact PlayerIdentificationColor (opcode 116) per-kind frame vocabulary; no CLR record exists.</summary>
        PlayerIdentificationColorWireField,

        /// <summary>Resolves through the exact IntroSkipState (opcode 79) per-phase frame vocabulary; no CLR record exists.</summary>
        IntroSkipStateWireField,

        /// <summary>Resolves through the exact SkipIntro (opcode 77) opcode-only frame vocabulary; no CLR record exists.</summary>
        SkipIntroWireField,

        /// <summary>Resolves through the exact NpcInteraction (opcode 75) frame vocabulary; no CLR record exists.</summary>
        NpcInteractionWireField,

        /// <summary>Resolves through the exact NpcInteractionComplete (opcode 107) frame vocabulary; no CLR record exists.</summary>
        NpcInteractionCompleteWireField,

        /// <summary>Resolves through the exact Dialogue (opcodes 30-36) per-opcode frame vocabulary; no CLR record exists.</summary>
        DialogueWireField
    }

    public enum StateFieldDiagnosticCode
    {
        UnknownPayload,
        EmptyFieldName,
        DuplicateField,
        LaneOwnershipMismatch,
        DispositionMismatch,
        NonSerializedInstall,
        UnresolvedAnchor,
        AnchorMismatch,
        InvalidAnchorKind,
        MissingLane,
        MissingOwnershipKind,
        MissingScopedChildSplit,
        MemberWithoutRule,
        RuleWithoutMember,
        SerializedFlagMismatch,
        SourceFileMissing,
        SourceTokenMissing,
        EvidenceTokenMissing,
        MissingRoleToken,
        UnexpectedRoleToken,
        MissingMemberType,
        MissingIgnoredReason,
        IgnoredMemberMissing,
        CoverageMemberUndeclared,
        UnclassifiedField,
        RecordMemberTypeMismatch,
        WireVocabularyMismatch
    }

    /// <summary>
    /// One member of a payload's record type that the manifest deliberately does
    /// not classify, with the reason it is safe to ignore.
    /// </summary>
    public sealed class StateFieldIgnoredMember
    {
        internal StateFieldIgnoredMember(string name, string reason)
        {
            Name = name ?? string.Empty;
            Reason = reason ?? string.Empty;
        }

        public string Name { get; }
        public string Reason { get; }
    }

    /// <summary>
    /// One immutable field-ownership decision for a mixed payload member. The
    /// three role tokens bind the rule to the production sites that capture,
    /// encode and install the field; an empty token inherits the payload's
    /// default for that role.
    /// </summary>
    public sealed class StateFieldRule
    {
        internal StateFieldRule(
            string fieldName,
            StateOwnershipKind ownership,
            StateFieldLane lane,
            bool serialized,
            StateFieldDisposition disposition,
            StateFieldAnchor anchorKind,
            string anchorName,
            string captureToken,
            string codecToken,
            string installToken,
            string captureFile,
            string codecFile,
            string installFile,
            string serializationCondition = "")
        {
            FieldName = fieldName;
            Ownership = ownership;
            Lane = lane;
            Serialized = serialized;
            Disposition = disposition;
            AnchorKind = anchorKind;
            AnchorName = anchorName ?? string.Empty;
            CaptureToken = captureToken ?? string.Empty;
            CodecToken = codecToken ?? string.Empty;
            InstallToken = installToken ?? string.Empty;
            CaptureFile = captureFile ?? string.Empty;
            CodecFile = codecFile ?? string.Empty;
            InstallFile = installFile ?? string.Empty;
            SerializationCondition = serializationCondition ?? string.Empty;
        }

        public string FieldName { get; }
        public StateOwnershipKind Ownership { get; }
        public StateFieldLane Lane { get; }
        public bool Serialized { get; }
        public StateFieldDisposition Disposition { get; }
        public StateFieldAnchor AnchorKind { get; }
        public string AnchorName { get; }

        /// <summary>Where the field is read out of its owning structure.</summary>
        public string CaptureToken { get; }

        /// <summary>Where the field is written or read on the wire or on disk.</summary>
        public string CodecToken { get; }

        /// <summary>Where an accepted value is installed.</summary>
        public string InstallToken { get; }

        /// <summary>File of the capture site; empty inherits the payload's primary file.</summary>
        public string CaptureFile { get; }

        /// <summary>File of the codec site; empty inherits the payload's primary file.</summary>
        public string CodecFile { get; }

        /// <summary>File of the install site; empty inherits the payload's primary file.</summary>
        public string InstallFile { get; }

        /// <summary>
        /// Optional exact wire participation condition for union-shaped records.
        /// Empty means that the field's boolean Serialized flag is sufficient.
        /// </summary>
        public string SerializationCondition { get; }

        /// <summary>
        /// The complete five-column rule the field inherits from its ownership
        /// kind. Recurse-into-children fields inherit the classify-children rule.
        /// </summary>
        public StateOwnershipRule ResolvedRule =>
            StateOwnershipPolicy.GetRule(Ownership);

        public bool IsInstallable =>
            Disposition == StateFieldDisposition.InstallAuthoritative ||
            Disposition == StateFieldDisposition.InstallAdmittedOwner ||
            Disposition == StateFieldDisposition.InstallSenderSession ||
            Disposition == StateFieldDisposition.InstallHostSessionMembership ||
            Disposition == StateFieldDisposition.InstallLocalConfiguration ||
            Disposition == StateFieldDisposition.InstallMatchingEnvironmentPresentation ||
            Disposition == StateFieldDisposition.InstallAdmittedWorkstationProjection ||
            Disposition == StateFieldDisposition.InstallAdmittedNavigationProjection ||
            Disposition == StateFieldDisposition.InstallAdmittedNavigationSession ||
            Disposition == StateFieldDisposition.InstallAdmittedPeerWorldEdit;

        public bool RequiresEffectSite => IsInstallable ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedOperation ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedCombatOperation ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedInventoryOperation ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedNavigationOperation ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedTradeReadiness ||
            Disposition == StateFieldDisposition.ConsumeAsAdmittedTradeOperation;

        public bool RecurseIntoChildren =>
            Disposition == StateFieldDisposition.RecurseIntoChildren;

        public bool IsRecomputed =>
            Disposition == StateFieldDisposition.RecomputeLocally;

        public bool IsReadOnlySource =>
            Disposition == StateFieldDisposition.ReadOnlySource;
    }

    /// <summary>
    /// One bounded, machine-readable finding from a manifest audit. Messages are
    /// built once so a reporting sink can never turn an audit into work.
    /// </summary>
    public sealed class StateFieldDiagnostic
    {
        internal StateFieldDiagnostic(
            StateFieldDiagnosticCode code,
            string payloadId,
            string fieldName,
            string message)
        {
            Code = code;
            PayloadId = payloadId ?? string.Empty;
            FieldName = fieldName ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public StateFieldDiagnosticCode Code { get; }
        public string PayloadId { get; }
        public string FieldName { get; }
        public string Message { get; }

        public override string ToString()
        {
            return "[" + Code + "] " + PayloadId + "." + FieldName + ": " +
                   Message;
        }
    }

    public sealed class StateFieldCoverage
    {
        private readonly StateOwnershipKind[] ownershipKinds;
        private readonly StateFieldLane[] lanes;
        private readonly string[] fieldNames;
        private readonly StateFieldDisposition[] dispositions;

        internal StateFieldCoverage(
            string payloadId,
            string[] fieldNames,
            StateOwnershipKind[] ownershipKinds,
            StateFieldLane[] lanes,
            StateFieldDisposition[] dispositions,
            int serializedCount)
        {
            PayloadId = payloadId ?? string.Empty;
            this.fieldNames = fieldNames ?? new string[0];
            this.ownershipKinds = ownershipKinds ?? new StateOwnershipKind[0];
            this.lanes = lanes ?? new StateFieldLane[0];
            this.dispositions =
                dispositions ?? new StateFieldDisposition[0];
            SerializedCount = serializedCount;
        }

        public string PayloadId { get; }
        public int FieldCount => fieldNames.Length;
        public int SerializedCount { get; }
        public string[] FieldNames => (string[])fieldNames.Clone();

        /// <summary>The distinct ownership kinds present, in first-seen order.</summary>
        public StateOwnershipKind[] OwnershipKinds => DistinctKinds();

        /// <summary>The distinct lanes present, in first-seen order.</summary>
        public StateFieldLane[] Lanes => DistinctLanes();

        public bool HasOwnership(StateOwnershipKind kind)
        {
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (ownershipKinds[i] == kind)
                    return true;
            }
            return false;
        }

        public bool HasLane(StateFieldLane lane)
        {
            for (int i = 0; i < lanes.Length; i++)
            {
                if (lanes[i] == lane)
                    return true;
            }
            return false;
        }

        public int CountLane(StateFieldLane lane)
        {
            int count = 0;
            for (int i = 0; i < lanes.Length; i++)
            {
                if (lanes[i] == lane)
                    count++;
            }
            return count;
        }

        public int CountOwnership(StateOwnershipKind kind)
        {
            int count = 0;
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (ownershipKinds[i] == kind)
                    count++;
            }
            return count;
        }

        public int CountDisposition(StateFieldDisposition disposition)
        {
            int count = 0;
            for (int i = 0; i < dispositions.Length; i++)
            {
                if (dispositions[i] == disposition)
                    count++;
            }
            return count;
        }

        private StateOwnershipKind[] DistinctKinds()
        {
            var distinct = new List<StateOwnershipKind>();
            for (int i = 0; i < ownershipKinds.Length; i++)
            {
                if (!distinct.Contains(ownershipKinds[i]))
                    distinct.Add(ownershipKinds[i]);
            }
            return distinct.ToArray();
        }

        private StateFieldLane[] DistinctLanes()
        {
            var distinct = new List<StateFieldLane>();
            for (int i = 0; i < lanes.Length; i++)
            {
                if (!distinct.Contains(lanes[i]))
                    distinct.Add(lanes[i]);
            }
            return distinct.ToArray();
        }
    }

    /// <summary>
    /// The machine-readable field-by-field ownership split of every mixed
    /// structure this mod captures, encodes or installs: the campaign save root,
    /// the player GameRes bag, the serialized item tree in each of its contexts,
    /// the Steam-ID character profile record, and the player-parity wire payload.
    /// It exists so that "every mixed GameSave, GameRes and Item field has an
    /// explicit owner" is a checked property rather than a reading of the codec.
    /// The manifest is dependency-free, deterministic and never performs I/O;
    /// member lists and source evidence are supplied by the caller.
    /// </summary>
    public static partial class StateFieldManifest
    {
        public const string PlayerParityPayloadId = "player-parity-snapshot";
        public const string PlayerCampaignBaselinePayloadId = "player-parity-campaign-baseline";
        public const string CampaignSavePayloadId = "campaign-save-root";
        public const string PlayerGameResPayloadId = "player-game-res-bag";
        public const string ItemCampaignPayloadId = "item-campaign-world";
        public const string ItemCharacterPayloadId = "item-character-record";
        public const string ItemSessionPayloadId = "item-session-projection";
        public const string PlayerBuffPayloadId = "player-buff-record";
        public const string SerializableWgoPayloadId = "serializable-wgo-world";
        public const string WgoSnapshotPayloadId = "wgo-snapshot-record";
        public const string WgoEntryPayloadId = "wgo-entry-record";
        public const string WgoEnvelopeHeaderPayloadId = "wgo-envelope-header";
        public const string WgoSnapshotEnvelopePayloadId = "wgo-envelope-snapshot-body";
        public const string WgoBeginEnvelopePayloadId = "wgo-envelope-begin-body";
        public const string WgoChunkEnvelopePayloadId = "wgo-envelope-chunk-body";
        public const string WgoEndEnvelopePayloadId = "wgo-envelope-end-body";
        public const string WeatherSnapshotPayloadId = "weather-snapshot-record";
        public const string WeatherScalarSharedPayloadId = "weather-scalar-shared-record";
        public const string WeatherScalarPresentationPayloadId = "weather-scalar-presentation-record";
        public const string WeatherBaseSharedPayloadId = "weather-base-shared-record";
        public const string WeatherBasePresentationPayloadId = "weather-base-presentation-record";
        public const string WeatherSwitchableSharedPayloadId = "weather-switchable-shared-record";
        public const string WeatherSwitchablePresentationPayloadId = "weather-switchable-presentation-record";
        public const string WeatherForcedPayloadId = "weather-forced-record";
        public const string WeatherLutPayloadId = "weather-lut-record";
        public const string WeatherSerializedStatePayloadId = "weather-serialized-state-record";
        public const string WeatherNativeEngineDataPayloadId = "weather-native-engine-data-record";
        public const string WeatherNativeBaseSharedPayloadId = "weather-native-base-shared-record";
        public const string WeatherNativeBasePresentationPayloadId = "weather-native-base-presentation-record";
        public const string WeatherNativeSwitchableSharedPayloadId = "weather-native-switchable-shared-record";
        public const string WeatherNativeSwitchablePresentationPayloadId = "weather-native-switchable-presentation-record";
        public const string WeatherNativeForcedPayloadId = "weather-native-forced-record";
        public const string WeatherNativeLutAtomPayloadId = "weather-native-lut-atom-record";
        public const string WeatherNativeSerializedStatePayloadId = "weather-native-serialized-state-record";
        public const string StateBaselineEnvelopePayloadId = "state-baseline-envelope-record";
        public const string StateReceiverReadyPayloadId = "state-receiver-ready-record";
        public const string TimeSyncMessagePayloadId = "time-sync-message-record";
        public const string PlayerMovementMessagePayloadId = "player-movement-message-record";
        public const string FishingRecipeUnlockMessagePayloadId = "fishing-recipe-unlock-message-record";
        public const string RefugeeCampSnapshotPayloadId = "refugee-camp-snapshot-record";
        public const string RefugeeActiveEntryPayloadId = "refugee-active-entry-record";
        public const string RefugeeInfoEntryPayloadId = "refugee-info-entry-record";
        public const string TavernEngineSnapshotPayloadId = "tavern-engine-snapshot-record";
        public const string TavernLockEntryPayloadId = "tavern-lock-entry-record";
        public const string CraftSnapshotPayloadId = "craft-snapshot-record";
        public const string CraftStateEntryPayloadId = "craft-state-entry-record";
        public const string CraftQueueEntryPayloadId = "craft-queue-entry-record";
        public const string CraftMessagePayloadId = "craft-message-record";
        public const string CraftEventPayloadId = "craft-event-record";
        public const string CraftSettlementPayloadId = "craft-settlement-record";
        public const string CraftContainerDeltaPayloadId = "craft-container-delta-record";
        public const string ZoneNavSnapshotPayloadId = "zone-nav-snapshot-record";
        public const string ZoneNavPointPayloadId = "zone-nav-point-record";
        public const string ZoneNavWorldZonePayloadId = "zone-nav-world-zone-record";
        public const string ZoneNavMessagePayloadId = "zone-nav-message-record";
        public const string ZoneNavEventPayloadId = "zone-nav-event-record";
        public const string PlayerTradeWireHeaderPayloadId = "player-trade-wire-header-record";
        public const string PlayerTradeReadyStatePayloadId = "player-trade-ready-state-record";
        public const string PlayerTradeReadyRequestPayloadId = "player-trade-ready-request-fields";
        public const string FishingPresentationStatePayloadId = "fishing-presentation-state-record";
        public const string WorldEntryLoadAttemptPayloadId = "world-entry-load-attempt-record";
        public const string WorldEntryReadyFramePayloadId = "world-entry-ready-frame";
        public const string WorldEntryBarrierFramePayloadId = "world-entry-barrier-frame";
        public const string RunningGameJoinRequestFramePayloadId = "running-game-join-request-frame";
        public const string RunningGameJoinResponsePayloadId = "running-game-join-response";
        public const string RunningGameJoinCancelPayloadId = "running-game-join-cancel-frame";
        public const string WorldParticipantRosterPayloadId = "world-participant-roster";
        public const string ManualSaveActivityPayloadId = "manual-save-activity-frame";
        public const string CharacterCosmeticsPayloadId = "character-cosmetics-state";
        public const string TechnologySnapshotPayloadId = "technology-snapshot-record";
        public const string QuestTaskSnapshotPayloadId = "quest-task-snapshot-record";
        public const string QuestNpcSnapshotPayloadId = "quest-npc-snapshot-record";
        public const string QuestActiveSnapshotPayloadId = "quest-active-snapshot-record";
        public const string QuestSnapshotPayloadId = "quest-snapshot-record";
        public const string QuestMessagePayloadId = "quest-message-record";
        public const string QuestEventPayloadId = "quest-event-record";
        public const string DungeonObjectSnapshotPayloadId = "dungeon-object-snapshot-record";
        public const string DungeonFloorSnapshotPayloadId = "dungeon-floor-snapshot-record";
        public const string DungeonRegistrySnapshotPayloadId = "dungeon-registry-snapshot-record";
        public const string CombatSyncFramePayloadId = "combat-sync-frame";
        public const string WgoDestroyFramePayloadId = "wgo-destroy-frame";
        public const string SpawnSyncFramePayloadId = "spawn-sync-frame";
        public const string TechSyncEventFramePayloadId = "tech-sync-event-frame";
        public const string CampaignBodyCapacityIntentFramePayloadId = "campaign-body-capacity-intent-frame";
        public const string FishingSyncFramePayloadId = "fishing-sync-frame";
        public const string WgoTransformFramePayloadId = "wgo-transform-frame";
        public const string WeatherSyncFramePayloadId = "weather-sync-frame";
        public const string WgoStateSyncFramePayloadId = "wgo-state-sync-frame";
        public const string DlcSyncFramePayloadId = "dlc-sync-frame";
        public const string WorkerSyncFramePayloadId = "worker-sync-frame";
        public const string StoryItemRecordFramePayloadId = "story-item-record-frame";
        public const string SleepSyncFramePayloadId = "sleep-sync-frame";
        public const string InteractionZeroHpFramePayloadId = "interaction-zero-hp-frame";
        public const string PlayerIdentificationColorFramePayloadId = "player-identification-color-frame";
        public const string IntroSkipStateFramePayloadId = "intro-skip-state-frame";
        public const string SkipIntroFramePayloadId = "skip-intro-frame";
        public const string NpcInteractionFramePayloadId = "npc-interaction-frame";
        public const string NpcInteractionCompleteFramePayloadId = "npc-interaction-complete-frame";
        public const string DialogueFramePayloadId = "dialogue-frame";
        public const string CampaignMapPayloadId = "campaign-map-root";
        public const string CampaignMapSpawnerPayloadId = "campaign-map-spawner";
        public const string CampaignMapTechDropPayloadId = "campaign-map-tech-drop";
        public const string CampaignMapCoordinatesPayloadId = "campaign-map-coordinates";
        public const string CharacterProfilePayloadId =
            "character-profile-record";
        public const string PersonalMixedStatResidualPayloadId =
            "personal-mixed-stat-residuals";
        public const string InventorySnapshotPayloadId = "inventory-snapshot-v2";
        public const string InventoryWgoEntryPayloadId = "inventory-wgo-entry-v2";
        public const string InventoryDropEntryPayloadId = "inventory-drop-entry-v2";
        public const string InventoryOperationV3ChestMoveRequestPayloadId = "inventory-operation-v3-chest-move-request";
        public const string InventoryOperationV3ChestMoveResultPayloadId = "inventory-operation-v3-chest-move-result";
        public const string InventoryOperationV3PersonalUseRequestPayloadId = "inventory-operation-v3-personal-use-request";
        public const string InventoryOperationV3PersonalUseDecisionPayloadId = "inventory-operation-v3-personal-use-decision";
        public const string InventoryOperationV3PersonalCheckpointPayloadId = "inventory-operation-v3-personal-checkpoint";
        public const string InventoryOperationV3PersonalBagAcquisitionWitnessPayloadId = "inventory-operation-v3-personal-bag-acquisition-witness";
        public const string InventoryOperationV3PersonalCheckpointAckPayloadId = "inventory-operation-v3-personal-checkpoint-ack";
        public const string InventoryOperationV3ChestMoveResultAckPayloadId = "inventory-operation-v3-chest-move-result-ack";
        public const string InventoryOperationV3FloorChestMoveRequestPayloadId = "inventory-operation-v3-floor-chest-move-request";
        public const string InventoryOperationV3FloorChestMoveForwardPayloadId = "inventory-operation-v3-floor-chest-move-forward";
        public const string InventoryOperationV3FloorChestMoveAnswerPayloadId = "inventory-operation-v3-floor-chest-move-answer";
        public const string InventoryOperationV3FloorChestContentsRelayPayloadId = "inventory-operation-v3-floor-chest-contents-relay";
        public const string InventoryOperationV3NestedChestDepositRequestPayloadId = "inventory-operation-v3-nested-chest-deposit-request";
        public const string CheckpointNativeInfoPayloadId = "checkpoint-native-save-slot-info";

        private const int MaxFieldNameLength = 64;
        private const int MaxDiagnosticCount = 256;

        private static readonly object Sync = new object();

        private static readonly PayloadDefinition[] PayloadDefinitions =
            CreatePayloadDefinitions();

        private static readonly Dictionary<string, PayloadDefinition>
            DefinitionsByPayload = IndexDefinitions();

        private static readonly Dictionary<string, StateFieldRule[]>
            CachedRules = new Dictionary<string, StateFieldRule[]>(
                StringComparer.Ordinal);

        private static readonly Dictionary<string, StateFieldDiagnostic[]>
            CachedValidation = new Dictionary<string, StateFieldDiagnostic[]>(
                StringComparer.Ordinal);

        private static readonly HashSet<string> ReportedDiagnostics =
            new HashSet<string>(StringComparer.Ordinal);

        private static Action<StateFieldDiagnostic> diagnosticSink;

        /// <summary>
        /// Optional bounded reporting sink for a manifest audit. Setting or
        /// invoking it never changes the audit result.
        /// </summary>
        public static Action<StateFieldDiagnostic> DiagnosticSink
        {
            get
            {
                lock (Sync)
                    return diagnosticSink;
            }
            set
            {
                lock (Sync)
                    diagnosticSink = value;
            }
        }

        public static string[] GetPayloadIds()
        {
            var ids = new string[PayloadDefinitions.Length];
            for (int i = 0; i < PayloadDefinitions.Length; i++)
                ids[i] = PayloadDefinitions[i].Id;
            return ids;
        }

        public static bool IsPayloadId(string payloadId)
        {
            lock (Sync)
                return DefinitionsByPayload.ContainsKey(Normalize(payloadId));
        }

        /// <summary>
        /// Returns the rules in declaration order. Evidence checks field-set
        /// coverage, not byte offsets, wire types or serialization order.
        /// </summary>
        public static StateFieldRule[] GetRules(string payloadId)
        {
            return (StateFieldRule[])GetCachedRules(payloadId).Clone();
        }

        private static StateFieldRule[] GetCachedRules(string payloadId)
        {
            string payload = Normalize(payloadId);
            lock (Sync)
            {
                StateFieldRule[] cached;
                if (CachedRules.TryGetValue(payload, out cached))
                    return cached;

                PayloadDefinition definition;
                if (!DefinitionsByPayload.TryGetValue(payload, out definition))
                    return new StateFieldRule[0];

                StateFieldRule[] built = definition.BuildRules == null
                    ? new StateFieldRule[0]
                    : definition.BuildRules();
                CachedRules[payload] = built;
                return built;
            }
        }

        public static bool TryGetRule(
            string payloadId,
            string fieldName,
            out StateFieldRule rule)
        {
            rule = null;
            string payload = Normalize(payloadId);
            if (string.IsNullOrEmpty(payload) || fieldName == null)
                return false;

            // Rules are immutable; one field lookup need not clone the entire
            // payload manifest for every member of every nested item.
            StateFieldRule[] rules = GetCachedRules(payload);
            for (int i = 0; i < rules.Length; i++)
            {
                if (string.Equals(
                        rules[i].FieldName,
                        fieldName,
                        StringComparison.Ordinal))
                {
                    rule = rules[i];
                    return true;
                }
            }

            return false;
        }

        public static string GetSourceFile(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition == null ? string.Empty : definition.PrimaryFile;
        }

        public static string GetMemberTypeName(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition == null
                ? string.Empty
                : definition.MemberTypeName;
        }

        public static bool RequiresMemberCoverage(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition != null && definition.RequiresMemberCoverage;
        }

        public static bool RequiresScopedChildSplit(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition != null && definition.RequiresScopedChildSplit;
        }

        public static string GetCaptureSiteToken(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition == null
                ? string.Empty
                : definition.CaptureSiteToken;
        }

        public static StateFieldIgnoredMember[] GetIgnoredMembers(
            string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            if (definition == null || definition.IgnoredMembers == null)
                return new StateFieldIgnoredMember[0];
            return (StateFieldIgnoredMember[])definition.IgnoredMembers.Clone();
        }

        public static StateFieldLane[] GetRequiredLanes(string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            if (definition == null || definition.RequiredLanes == null)
                return new StateFieldLane[0];
            return (StateFieldLane[])definition.RequiredLanes.Clone();
        }

        public static ItemOwnershipContext GetPayloadItemContext(
            string payloadId)
        {
            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition == null
                ? ItemOwnershipContext.Unspecified
                : definition.ItemContext;
        }

        /// <summary>
        /// The field-manifest payload that governs one item context, or the
        /// empty string when the context has no manifest. A decoder that gets an
        /// empty id must refuse the field rather than defaulting to a context.
        /// </summary>
        public static string PayloadIdForItemContext(
            ItemOwnershipContext context)
        {
            switch (context)
            {
                case ItemOwnershipContext.CampaignWorldState:
                    return ItemCampaignPayloadId;
                case ItemOwnershipContext.SteamIdCharacterState:
                    return ItemCharacterPayloadId;
                case ItemOwnershipContext.SessionActorProjection:
                    return ItemSessionPayloadId;
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// The capture site a rule actually binds to: its own token or the
        /// payload's uniform capture site.
        /// </summary>
        public static string GetEffectiveCaptureToken(
            string payloadId,
            StateFieldRule rule)
        {
            if (rule == null)
                return string.Empty;
            if (!string.IsNullOrEmpty(rule.CaptureToken))
                return rule.CaptureToken;
            return GetCaptureSiteToken(payloadId);
        }

        /// <summary>
        /// The codec site a rule actually binds to: its own token or the exact
        /// serialized member reference in the payload's primary file.
        /// </summary>
        public static string GetEffectiveCodecToken(
            string payloadId,
            StateFieldRule rule)
        {
            if (rule == null || !rule.Serialized)
                return string.Empty;
            if (!string.IsNullOrEmpty(rule.CodecToken))
                return rule.CodecToken;

            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            if (definition != null &&
                !string.IsNullOrEmpty(definition.CodecSiteToken))
            {
                return definition.CodecSiteToken;
            }

            return "." + rule.FieldName;
        }

        /// <summary>
        /// The exact install/effect consumer site a rule actually binds to.
        /// Admitted operation arguments are consumed at a named effect site
        /// without becoming campaign checkpoint fields.
        /// </summary>
        public static string GetEffectiveInstallToken(
            string payloadId,
            StateFieldRule rule)
        {
            if (rule == null || !rule.RequiresEffectSite)
                return string.Empty;
            if (!string.IsNullOrEmpty(rule.InstallToken))
                return rule.InstallToken;

            PayloadDefinition definition = Find(GetPayloadIds(), payloadId);
            return definition == null
                ? string.Empty
                : definition.InstallSiteToken;
        }

        /// <summary>
        /// The production file a rule's role binds to: its own override or the
        /// payload's primary file.
        /// </summary>
        public static string GetEffectiveRoleFile(
            string payloadId,
            StateFieldRule rule,
            string role)
        {
            if (rule != null)
            {
                if (string.Equals(role, "capture", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(rule.CaptureFile))
                {
                    return rule.CaptureFile;
                }

                if (string.Equals(role, "codec", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(rule.CodecFile))
                {
                    return rule.CodecFile;
                }

                if (string.Equals(role, "install", StringComparison.Ordinal) &&
                    !string.IsNullOrEmpty(rule.InstallFile))
                {
                    return rule.InstallFile;
                }
            }

            return GetSourceFile(payloadId);
        }

        public static StateFieldCoverage GetCoverage(string payloadId)
        {
            StateFieldRule[] rules = GetRules(payloadId);
            var fieldNames = new string[rules.Length];
            var kinds = new StateOwnershipKind[rules.Length];
            var lanes = new StateFieldLane[rules.Length];
            var dispositions = new StateFieldDisposition[rules.Length];
            int serialized = 0;

            for (int i = 0; i < rules.Length; i++)
            {
                fieldNames[i] = rules[i].FieldName;
                kinds[i] = rules[i].Ownership;
                lanes[i] = rules[i].Lane;
                dispositions[i] = rules[i].Disposition;
                if (rules[i].Serialized)
                    serialized++;
            }

            return new StateFieldCoverage(
                Normalize(payloadId),
                fieldNames,
                kinds,
                lanes,
                dispositions,
                serialized);
        }

        /// <summary>
        /// Structural audit of one payload: every field names a lane, a storable
        /// owner and a disposition the lane allows, its capture/codec/install
        /// role tokens agree with that disposition, and the payload covers the
        /// lanes it declares as mixed. Returns every finding, bounded, in
        /// declaration order.
        /// </summary>
        public static StateFieldDiagnostic[] Validate(string payloadId)
        {
            string payload = Normalize(payloadId);
            lock (Sync)
            {
                StateFieldDiagnostic[] cached;
                if (CachedValidation.TryGetValue(payload, out cached))
                    return (StateFieldDiagnostic[])cached.Clone();
            }

            StateFieldDiagnostic[] diagnostics = ValidateRules(
                payload,
                GetRules(payload));
            lock (Sync)
                CachedValidation[payload] = diagnostics;
            return (StateFieldDiagnostic[])diagnostics.Clone();
        }

        /// <summary>
        /// Checks the cached structural verdict without cloning diagnostics.
        /// Runtime gates use this on hot paths; audits that need the findings
        /// continue to call Validate.
        /// </summary>
        public static bool HasValidManifest(string payloadId)
        {
            string payload = Normalize(payloadId);
            lock (Sync)
            {
                if (CachedValidation.TryGetValue(
                        payload,
                        out StateFieldDiagnostic[] cached))
                    return cached.Length == 0;
            }

            return Validate(payload).Length == 0;
        }

        /// <summary>
        /// Structural audit of an explicit rule set. The production tables call
        /// this through <see cref="Validate(string)"/>; negative tests call it
        /// directly with synthetic rows.
        /// </summary>
        public static StateFieldDiagnostic[] ValidateRules(
            string payloadId,
            IList<StateFieldRule> rules)
        {
            string payload = Normalize(payloadId);
            var diagnostics = new List<StateFieldDiagnostic>();

            if (rules == null || rules.Count == 0)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnknownPayload,
                        payload,
                        string.Empty,
                        "no field manifest is declared for this payload"));
                if (WgoWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WgoWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (WeatherWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WeatherWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (WeatherNativeRecordVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WeatherNativeRecordVocabulary.ValidateManifest(payload, rules));
                if (TimeSyncWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TimeSyncWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (FishingRecipeUnlockWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(FishingRecipeUnlockWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (QuestMessageWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(QuestMessageWireVocabulary.ValidateManifest(payload, rules));
                if (TechnologySnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TechnologySnapshotWireVocabulary.ValidateManifest(payload, rules));
                if (WorkerRegistryWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorkerRegistryWireVocabulary.ValidateManifest(payload, rules));
                if (QuestSnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(QuestSnapshotWireVocabulary.ValidateManifest(payload, rules));
                if (DungeonSnapshotWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(DungeonSnapshotWireVocabulary.ValidateManifest(payload, rules));
                if (PlayerMovementWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerMovementWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (RefugeeSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RefugeeSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (TavernSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TavernSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (CraftSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CraftSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (CraftMessageWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CraftMessageWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(ZoneNavSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (ZoneNavWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(ZoneNavWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (PlayerTradeWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerTradeWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (PlayerTradeReadinessWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerTradeReadinessWireVocabulary.ValidateManifest(payload, rules));
                if (PlayerTradeBodyVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerTradeBodyVocabulary.ValidateManifest(payload, rules));
                if (InventorySnapshotV2WireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(InventorySnapshotV2WireProtocolVocabulary.ValidateManifest(payload, rules));
                if (InventoryOperationV3WireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(InventoryOperationV3WireProtocolVocabulary.ValidateManifest(payload, rules));
                if (FishingPresentationWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(FishingPresentationWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldEntryLoadAttemptWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (WorldEntryReadyWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldEntryReadyWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (WorldEntryBarrierWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldEntryBarrierWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (RunningGameJoinRequestWireProtocolVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RunningGameJoinRequestWireProtocolVocabulary.ValidateManifest(payload, rules));
                if (RunningGameJoinResponseVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RunningGameJoinResponseVocabulary.ValidateManifest(payload, rules));
                if (RunningGameJoinCancelVocabulary.IsPayload(payload))
                    diagnostics.AddRange(RunningGameJoinCancelVocabulary.ValidateManifest(payload, rules));
                if (WorldParticipantRosterVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorldParticipantRosterVocabulary.ValidateManifest(payload, rules));
                if (ManualSaveActivityVocabulary.IsPayload(payload))
                    diagnostics.AddRange(ManualSaveActivityVocabulary.ValidateManifest(payload, rules));
                if (CharacterCosmeticsVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CharacterCosmeticsVocabulary.ValidateManifest(payload, rules));
                if (CombatSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CombatSyncWireVocabulary.ValidateManifest(payload, rules));
                if (WgoDestroyVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WgoDestroyVocabulary.ValidateManifest(payload, rules));
                if (SpawnSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(SpawnSyncWireVocabulary.ValidateManifest(payload, rules));
                if (TechSyncEventWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(TechSyncEventWireVocabulary.ValidateManifest(payload, rules));
                if (CampaignBodyCapacityIntentWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(CampaignBodyCapacityIntentWireVocabulary.ValidateManifest(payload, rules));
                if (FishingSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(FishingSyncWireVocabulary.ValidateManifest(payload, rules));
                if (WgoTransformWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WgoTransformWireVocabulary.ValidateManifest(payload, rules));
                if (WeatherSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WeatherSyncWireVocabulary.ValidateManifest(payload, rules));
                if (WgoStateSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WgoStateSyncWireVocabulary.ValidateManifest(payload, rules));
                if (DlcSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(DlcSyncWireVocabulary.ValidateManifest(payload, rules));
                if (WorkerSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(WorkerSyncWireVocabulary.ValidateManifest(payload, rules));
                if (StoryItemRecordWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(StoryItemRecordWireVocabulary.ValidateManifest(payload, rules));
                if (SleepSyncWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(SleepSyncWireVocabulary.ValidateManifest(payload, rules));
                if (InteractionZeroHpWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(InteractionZeroHpWireVocabulary.ValidateManifest(payload, rules));
                if (PlayerIdentificationColorWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(PlayerIdentificationColorWireVocabulary.ValidateManifest(payload, rules));
                if (IntroSkipStateWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(IntroSkipStateWireVocabulary.ValidateManifest(payload, rules));
                if (SkipIntroWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(SkipIntroWireVocabulary.ValidateManifest(payload, rules));
                if (NpcInteractionWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(NpcInteractionWireVocabulary.ValidateManifest(payload, rules));
                if (NpcInteractionCompleteWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(NpcInteractionCompleteWireVocabulary.ValidateManifest(payload, rules));
                if (DialogueWireVocabulary.IsPayload(payload))
                    diagnostics.AddRange(DialogueWireVocabulary.ValidateManifest(payload, rules));
                return Bound(diagnostics);
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rules.Count; i++)
            {
                StateFieldRule rule = rules[i];
                if (rule == null)
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.EmptyFieldName,
                            payload,
                            string.Empty,
                            "a declared field is null"));
                    continue;
                }

                if (string.IsNullOrEmpty(rule.FieldName))
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.EmptyFieldName,
                            payload,
                            string.Empty,
                            "a declared field has no name"));
                    continue;
                }

                if (!seen.Add(rule.FieldName))
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.DuplicateField,
                            payload,
                            rule.FieldName,
                            "the field is declared more than once"));
                }

                ValidateRow(payload, rule, diagnostics);
            }

            ValidateMixedCoverage(payload, rules, diagnostics);
            if (payload == CampaignSavePayloadId)
            {
                // A removed rule must not become an acceptable omission just
                // because no remaining row asks the policy about that field.
                string[] requiredFields = StateOwnershipPolicy.GetCampaignSaveFieldKeys();
                for (int i = 0; i < requiredFields.Length; i++)
                {
                    if (!seen.Contains(requiredFields[i]))
                        diagnostics.Add(Create(StateFieldDiagnosticCode.MemberWithoutRule,
                            payload, requiredFields[i],
                            "the campaign-save vocabulary requires a rule for this field"));
                }
            }
            if (WgoWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (WeatherWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WeatherWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (WeatherNativeRecordVocabulary.IsPayload(payload))
                diagnostics.AddRange(WeatherNativeRecordVocabulary.ValidateManifest(payload, rules));
            if (BaselineEnvelopeWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(BaselineEnvelopeWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (TimeSyncWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(TimeSyncWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (FishingRecipeUnlockWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(FishingRecipeUnlockWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (QuestMessageWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(QuestMessageWireVocabulary.ValidateManifest(payload, rules));
            if (TechnologySnapshotWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(TechnologySnapshotWireVocabulary.ValidateManifest(payload, rules));
            if (WorkerRegistryWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorkerRegistryWireVocabulary.ValidateManifest(payload, rules));
            if (QuestSnapshotWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(QuestSnapshotWireVocabulary.ValidateManifest(payload, rules));
            if (DungeonSnapshotWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(DungeonSnapshotWireVocabulary.ValidateManifest(payload, rules));
            if (PlayerMovementWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerMovementWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (RefugeeSnapshotWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(RefugeeSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (TavernSnapshotWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(TavernSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (CraftSnapshotWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(CraftSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (CraftMessageWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(CraftMessageWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(ZoneNavSnapshotWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (ZoneNavWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(ZoneNavWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (PlayerTradeWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (PlayerTradeReadinessWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeReadinessWireVocabulary.ValidateManifest(payload, rules));
            if (PlayerTradeBodyVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeBodyVocabulary.ValidateManifest(payload, rules));
            if (InventorySnapshotV2WireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(InventorySnapshotV2WireProtocolVocabulary.ValidateManifest(payload, rules));
            if (InventoryOperationV3WireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(InventoryOperationV3WireProtocolVocabulary.ValidateManifest(payload, rules));
            if (FishingPresentationWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(FishingPresentationWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryLoadAttemptWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (WorldEntryReadyWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryReadyWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (WorldEntryBarrierWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryBarrierWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (RunningGameJoinRequestWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinRequestWireProtocolVocabulary.ValidateManifest(payload, rules));
            if (RunningGameJoinResponseVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinResponseVocabulary.ValidateManifest(payload, rules));
            if (RunningGameJoinCancelVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinCancelVocabulary.ValidateManifest(payload, rules));
            if (WorldParticipantRosterVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldParticipantRosterVocabulary.ValidateManifest(payload, rules));
            if (ManualSaveActivityVocabulary.IsPayload(payload))
                diagnostics.AddRange(ManualSaveActivityVocabulary.ValidateManifest(payload, rules));
            if (CharacterCosmeticsVocabulary.IsPayload(payload))
                diagnostics.AddRange(CharacterCosmeticsVocabulary.ValidateManifest(payload, rules));
            if (CombatSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(CombatSyncWireVocabulary.ValidateManifest(payload, rules));
            if (WgoDestroyVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoDestroyVocabulary.ValidateManifest(payload, rules));
            if (SpawnSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SpawnSyncWireVocabulary.ValidateManifest(payload, rules));
            if (TechSyncEventWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(TechSyncEventWireVocabulary.ValidateManifest(payload, rules));
            if (CampaignBodyCapacityIntentWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(CampaignBodyCapacityIntentWireVocabulary.ValidateManifest(payload, rules));
            if (FishingSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(FishingSyncWireVocabulary.ValidateManifest(payload, rules));
            if (WgoTransformWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoTransformWireVocabulary.ValidateManifest(payload, rules));
            if (WeatherSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WeatherSyncWireVocabulary.ValidateManifest(payload, rules));
            if (WgoStateSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoStateSyncWireVocabulary.ValidateManifest(payload, rules));
            if (DlcSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(DlcSyncWireVocabulary.ValidateManifest(payload, rules));
            if (WorkerSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorkerSyncWireVocabulary.ValidateManifest(payload, rules));
            if (StoryItemRecordWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(StoryItemRecordWireVocabulary.ValidateManifest(payload, rules));
            if (SleepSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SleepSyncWireVocabulary.ValidateManifest(payload, rules));
            if (InteractionZeroHpWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(InteractionZeroHpWireVocabulary.ValidateManifest(payload, rules));
            if (PlayerIdentificationColorWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerIdentificationColorWireVocabulary.ValidateManifest(payload, rules));
            if (IntroSkipStateWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(IntroSkipStateWireVocabulary.ValidateManifest(payload, rules));
            if (SkipIntroWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SkipIntroWireVocabulary.ValidateManifest(payload, rules));
            if (NpcInteractionWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(NpcInteractionWireVocabulary.ValidateManifest(payload, rules));
            if (NpcInteractionCompleteWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(NpcInteractionCompleteWireVocabulary.ValidateManifest(payload, rules));
            if (DialogueWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(DialogueWireVocabulary.ValidateManifest(payload, rules));
            return Bound(diagnostics);
        }

        public static StateFieldDiagnostic[] ValidateAll()
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            string[] payloadIds = GetPayloadIds();
            for (int i = 0; i < payloadIds.Length; i++)
                diagnostics.AddRange(Validate(payloadIds[i]));
            return diagnostics.ToArray();
        }

        /// <summary>
        /// Verifies that a live codec agrees with its declared manifest in both
        /// directions: no member lacks a rule, no rule lacks a member, and the
        /// serialized flag matches what the wire actually writes. Callers extract
        /// the member lists from production source or reflection; this method
        /// stays pure so the same audit runs in tests and diagnostics.
        /// </summary>
        public static StateFieldDiagnostic[] ValidateCodecEvidence(
            string payloadId,
            IList<string> declaredMemberNames,
            IList<string> serializedMemberNames)
        {
            string payload = Normalize(payloadId);
            StateFieldRule[] rules = GetRules(payload);
            var diagnostics = new List<StateFieldDiagnostic>();

            var declared = new HashSet<string>(
                declaredMemberNames ?? new List<string>(),
                StringComparer.Ordinal);
            var serialized = new HashSet<string>(
                serializedMemberNames ?? new List<string>(),
                StringComparer.Ordinal);
            var declaredRules = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < rules.Length; i++)
            {
                StateFieldRule rule = rules[i];
                if (string.IsNullOrEmpty(rule.FieldName))
                    continue;
                declaredRules.Add(rule.FieldName);

                if (!declared.Contains(rule.FieldName))
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.RuleWithoutMember,
                            payload,
                            rule.FieldName,
                            "the manifest declares a field the payload does not have"));
                }

                bool written = serialized.Contains(rule.FieldName);
                if (rule.Serialized != written)
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.SerializedFlagMismatch,
                            payload,
                            rule.FieldName,
                            rule.Serialized
                                ? "the manifest marks the field serialized but the codec never writes it"
                                : "the codec writes the field but the manifest marks it local-only"));
                }
            }

            foreach (string member in declared)
            {
                if (!declaredRules.Contains(member))
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.MemberWithoutRule,
                            payload,
                            member,
                            "the payload member has no ownership rule"));
                }
            }

            foreach (string member in serialized)
            {
                if (!declared.Contains(member))
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.SerializedFlagMismatch,
                            payload,
                            member,
                            "the codec writes a field the payload does not declare"));
                }
            }

            return Bound(diagnostics);
        }

        /// <summary>
        /// Verifies that every member of the payload's record type is either
        /// declared or explicitly ignored with a reason. This is the audit that
        /// rejects a newly added field: an undeclared member is a coverage
        /// failure, never a silent default.
        /// </summary>
        public static StateFieldDiagnostic[] AuditMemberCoverage(
            string payloadId,
            IList<string> actualMemberNames)
        {
            string payload = Normalize(payloadId);
            var declared = new List<string>();
            StateFieldRule[] rules = GetRules(payload);
            for (int i = 0; i < rules.Length; i++)
                declared.Add(rules[i].FieldName);
            return AuditMemberCoverage(
                payload,
                declared,
                GetIgnoredMembers(payload),
                actualMemberNames);
        }

        /// <summary>
        /// The pure coverage audit. Negative tests drive it with synthetic
        /// declared, ignored and actual member lists.
        /// </summary>
        public static StateFieldDiagnostic[] AuditMemberCoverage(
            string payloadId,
            IList<string> declaredFieldNames,
            IList<StateFieldIgnoredMember> ignoredMembers,
            IList<string> actualMemberNames)
        {
            string payload = Normalize(payloadId);
            var diagnostics = new List<StateFieldDiagnostic>();

            var declared = new HashSet<string>(
                declaredFieldNames ?? new List<string>(),
                StringComparer.Ordinal);
            var ignored = new HashSet<string>(StringComparer.Ordinal);
            if (ignoredMembers != null)
            {
                for (int i = 0; i < ignoredMembers.Count; i++)
                {
                    StateFieldIgnoredMember ignoredMember = ignoredMembers[i];
                    if (ignoredMember == null ||
                        string.IsNullOrEmpty(ignoredMember.Name))
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(ignoredMember.Reason))
                    {
                        diagnostics.Add(
                            Create(
                                StateFieldDiagnosticCode.MissingIgnoredReason,
                                payload,
                                ignoredMember.Name,
                                "an ignored member must state why it is safe to ignore"));
                    }

                    ignored.Add(ignoredMember.Name);
                }
            }

            var actual = new HashSet<string>(StringComparer.Ordinal);
            if (actualMemberNames != null)
            {
                foreach (string member in actualMemberNames)
                {
                    if (!actual.Add(member))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.DuplicateField,
                            payload, member, "multiple record fields share one manifest name"));
                    }
                }
            }

            foreach (string member in actual)
            {
                if (declared.Contains(member) || ignored.Contains(member))
                    continue;

                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payload,
                        member,
                        "the record member is neither classified nor explicitly ignored"));
            }

            foreach (string member in declared)
            {
                if (actual.Contains(member))
                    continue;

                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.RuleWithoutMember,
                        payload,
                        member,
                        "the manifest declares a field the record does not have"));
            }

            foreach (string member in ignored)
            {
                if (actual.Contains(member))
                    continue;

                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.IgnoredMemberMissing,
                        payload,
                        member,
                        "an ignored member no longer exists on the record"));
            }

            return Bound(diagnostics);
        }

        /// <summary>
        /// Verifies that every field's capture, codec and install site still
        /// exists in its declared production file, and that the payload's member
        /// type is declared when it needs coverage. The reader returns source
        /// text for a project-relative path or null when the file is
        /// unavailable.
        /// </summary>
        public static StateFieldDiagnostic[] ValidateSourceEvidence(
            string payloadId,
            Func<string, string> readSource)
        {
            string payload = Normalize(payloadId);
            StateFieldRule[] rules = GetRules(payload);
            var diagnostics = new List<StateFieldDiagnostic>();
            string primaryFile = GetSourceFile(payload);

            if (string.IsNullOrEmpty(primaryFile))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.SourceFileMissing,
                        payload,
                        string.Empty,
                        "no production file is declared for this payload"));
                return Bound(diagnostics);
            }

            if (RequiresMemberCoverage(payload) &&
                string.IsNullOrEmpty(GetMemberTypeName(payload)))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingMemberType,
                        payload,
                        string.Empty,
                        "a payload that requires member coverage must name its record type"));
            }

            if (readSource == null)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.SourceFileMissing,
                        payload,
                        string.Empty,
                        "no source reader was supplied"));
                return Bound(diagnostics);
            }

            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < rules.Length; i++)
            {
                StateFieldRule rule = rules[i];
                if (string.IsNullOrEmpty(rule.FieldName))
                    continue;

                AssertToken(
                    payload,
                    rule,
                    GetEffectiveCaptureToken(payload, rule),
                    "capture",
                    readSource,
                    cache,
                    diagnostics);
                AssertToken(
                    payload,
                    rule,
                    GetEffectiveCodecToken(payload, rule),
                    "codec",
                    readSource,
                    cache,
                    diagnostics);
                AssertToken(
                    payload,
                    rule,
                    GetEffectiveInstallToken(payload, rule),
                    "install",
                    readSource,
                    cache,
                    diagnostics);
            }

            if (CraftMessageWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(CraftMessageWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(ZoneNavSnapshotWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (ZoneNavWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(ZoneNavWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (PlayerTradeWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (PlayerTradeReadinessWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeReadinessWireVocabulary.ValidateSourceEvidence(payload, readSource));
            if (PlayerTradeBodyVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerTradeBodyVocabulary.ValidateSourceEvidence(payload, readSource));
            if (FishingPresentationWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(FishingPresentationWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryLoadAttemptWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (WorldEntryReadyWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryReadyWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (WorldEntryBarrierWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldEntryBarrierWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (RunningGameJoinRequestWireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinRequestWireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (RunningGameJoinResponseVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinResponseVocabulary.ValidateSourceEvidence(readSource));
            if (RunningGameJoinCancelVocabulary.IsPayload(payload))
                diagnostics.AddRange(RunningGameJoinCancelVocabulary.ValidateSourceEvidence(readSource));
            if (WorldParticipantRosterVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorldParticipantRosterVocabulary.ValidateSourceEvidence(readSource));
            if (ManualSaveActivityVocabulary.IsPayload(payload))
                diagnostics.AddRange(ManualSaveActivityVocabulary.ValidateSourceEvidence(readSource));
            if (CharacterCosmeticsVocabulary.IsPayload(payload))
                diagnostics.AddRange(CharacterCosmeticsVocabulary.ValidateSourceEvidence(readSource));
            if (CombatSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(CombatSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (WgoDestroyVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoDestroyVocabulary.ValidateSourceEvidence(readSource));
            if (SpawnSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SpawnSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (TechSyncEventWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(TechSyncEventWireVocabulary.ValidateSourceEvidence(readSource));
            if (CampaignBodyCapacityIntentWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(CampaignBodyCapacityIntentWireVocabulary.ValidateSourceEvidence(readSource));
            if (FishingSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(FishingSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (WgoTransformWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoTransformWireVocabulary.ValidateSourceEvidence(readSource));
            if (WeatherSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WeatherSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (WgoStateSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WgoStateSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (DlcSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(DlcSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (WorkerSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(WorkerSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (StoryItemRecordWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(StoryItemRecordWireVocabulary.ValidateSourceEvidence(readSource));
            if (SleepSyncWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SleepSyncWireVocabulary.ValidateSourceEvidence(readSource));
            if (InteractionZeroHpWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(InteractionZeroHpWireVocabulary.ValidateSourceEvidence(readSource));
            if (PlayerIdentificationColorWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(PlayerIdentificationColorWireVocabulary.ValidateSourceEvidence(readSource));
            if (IntroSkipStateWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(IntroSkipStateWireVocabulary.ValidateSourceEvidence(readSource));
            if (SkipIntroWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(SkipIntroWireVocabulary.ValidateSourceEvidence(readSource));
            if (NpcInteractionWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(NpcInteractionWireVocabulary.ValidateSourceEvidence(readSource));
            if (NpcInteractionCompleteWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(NpcInteractionCompleteWireVocabulary.ValidateSourceEvidence(readSource));
            if (DialogueWireVocabulary.IsPayload(payload))
                diagnostics.AddRange(DialogueWireVocabulary.ValidateSourceEvidence(readSource));
            if (InventorySnapshotV2WireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(InventorySnapshotV2WireProtocolVocabulary.ValidateSourceEvidence(readSource));
            if (InventoryOperationV3WireProtocolVocabulary.IsPayload(payload))
                diagnostics.AddRange(InventoryOperationV3WireProtocolVocabulary.ValidateSourceEvidence(readSource));

            return Bound(diagnostics);
        }

        /// <summary>
        /// The cached structural verdict used to guard a boundary. A payload
        /// whose manifest is inconsistent must not be captured, published or
        /// installed, because the boundary would have no declared owner for at
        /// least one field.
        /// </summary>
        public static bool IsValidForPublication(string payloadId)
        {
            return Validate(payloadId).Length == 0;
        }

        /// <summary>
        /// Reports the structural verdict of every declared payload once per
        /// process, with bounded messages. Intended for the startup self-check.
        /// </summary>
        public static void ReportInvalidPayloadsOnce()
        {
            StateFieldDiagnostic[] diagnostics = ValidateAll();
            for (int i = 0; i < diagnostics.Length; i++)
                ReportOnce(diagnostics[i]);
        }

        /// <summary>
        /// Reports a coverage failure once per payload and member, bounded. Used
        /// by a boundary that refuses to proceed because its record type gained
        /// a member the manifest does not classify.
        /// </summary>
        public static void ReportCoverageFailures(
            StateFieldDiagnostic[] diagnostics)
        {
            if (diagnostics == null)
                return;
            for (int i = 0; i < diagnostics.Length; i++)
                ReportOnce(diagnostics[i]);
        }

        public static string DescribePayload(string payloadId)
        {
            string payload = Normalize(payloadId);
            StateFieldCoverage coverage = GetCoverage(payload);
            if (coverage.FieldCount == 0)
                return "payload=" + Bound(payload) + " fields=0";

            return "payload=" + coverage.PayloadId +
                   " fields=" + coverage.FieldCount +
                   " serialized=" + coverage.SerializedCount +
                   " campaign=" +
                   coverage.CountLane(StateFieldLane.SharedCampaign) +
                   " character=" +
                   coverage.CountLane(StateFieldLane.CharacterRecord) +
                   " session=" +
                   coverage.CountLane(StateFieldLane.SenderSessionRuntime) +
                   " envelope=" +
                   coverage.CountLane(StateFieldLane.Envelope) +
                   " workstation_projection=" +
                   coverage.CountLane(StateFieldLane.AdmittedWorkstationProjection) +
                   " craft_operation=" +
                   coverage.CountLane(StateFieldLane.AdmittedCraftOperation) +
                   " combat_operation=" + coverage.CountLane(StateFieldLane.AdmittedCombatOperation) +
                   " inventory_operation=" +
                   coverage.CountLane(StateFieldLane.AdmittedInventoryOperation) +
                   " navigation_projection=" +
                   coverage.CountLane(StateFieldLane.AdmittedNavigationProjection) +
                   " navigation_session=" +
                   coverage.CountLane(StateFieldLane.AdmittedNavigationSession) +
                   " navigation_operation=" +
                   coverage.CountLane(StateFieldLane.AdmittedNavigationOperation) +
                   " trade_operation=" + coverage.CountLane(StateFieldLane.AdmittedTradeOperation) +
                   " trade_readiness=" +
                   coverage.CountLane(StateFieldLane.AdmittedTradeReadiness) +
                   " host_membership=" + coverage.CountLane(StateFieldLane.HostSessionMembership) +
                   " peer_world_edit=" + coverage.CountLane(StateFieldLane.AdmittedPeerWorldEdit) +
                   " local_config=" +
                   coverage.CountLane(
                       StateFieldLane.LocalConfigurationStore) +
                   " matching_weather=" +
                   coverage.CountLane(
                       StateFieldLane.MatchingEnvironmentPresentation) +
                   " local_derived=" +
                   coverage.CountLane(StateFieldLane.LocalDerived) +
                   " readonly_source=" +
                   coverage.CountDisposition(
                       StateFieldDisposition.ReadOnlySource);
        }

        public static string DescribeAllPayloads()
        {
            string[] payloadIds = GetPayloadIds();
            var builder = new StringBuilder();
            for (int i = 0; i < payloadIds.Length; i++)
            {
                if (builder.Length > 0)
                    builder.Append("; ");
                builder.Append(DescribePayload(payloadIds[i]));
            }
            return builder.ToString();
        }

        public static void ResetDiagnosticHistory()
        {
            lock (Sync)
                ReportedDiagnostics.Clear();
        }

        private static void AssertToken(
            string payload,
            StateFieldRule rule,
            string token,
            string role,
            Func<string, string> readSource,
            Dictionary<string, string> cache,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (string.IsNullOrEmpty(token))
                return;

            string file = GetEffectiveRoleFile(payload, rule, role);
            if (string.IsNullOrEmpty(file))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.SourceFileMissing,
                        payload,
                        rule.FieldName,
                        "the " + role + " site names no production file"));
                return;
            }

            string source;
            if (!cache.TryGetValue(file, out source))
            {
                source = readSource(file);
                cache[file] = source;
            }

            if (source == null)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.SourceFileMissing,
                        payload,
                        rule.FieldName,
                        "the " + role + " site file '" + Bound(file) +
                        "' could not be read"));
                return;
            }

            if (source.Contains(token))
                return;

            diagnostics.Add(
                Create(
                    StateFieldDiagnosticCode.SourceTokenMissing,
                    payload,
                    rule.FieldName,
                    "the " + role + " site token '" + Bound(token) +
                    "' is absent from " + Bound(file)));
        }

        private static void ValidateRow(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (!IsStorableOwnership(rule.Ownership))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingOwnershipKind,
                        payload,
                        rule.FieldName,
                        "the field has no durable or session owner"));
            }

            if (rule.Ownership == StateOwnershipKind.ContextualSplit)
            {
                if (rule.Lane != StateFieldLane.SharedCampaign &&
                    rule.Lane != StateFieldLane.CharacterRecord &&
                    rule.Lane != StateFieldLane.MatchingEnvironmentPresentation &&
                    rule.Lane != StateFieldLane.AdmittedWorkstationProjection &&
                    rule.Lane != StateFieldLane.AdmittedNavigationProjection &&
                    rule.Lane != StateFieldLane.AdmittedInventoryOperation)
                {
                    diagnostics.Add(
                        Create(
                            StateFieldDiagnosticCode.LaneOwnershipMismatch,
                            payload,
                            rule.FieldName,
                            "a split field is only meaningful inside a campaign or character container"));
                }
            }
            else if (rule.Ownership != StateOwnershipKind.Unclassified &&
                     rule.Lane != LaneFor(rule.Ownership) &&
                     !(rule.Lane == StateFieldLane.Envelope &&
                       rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                     !(rule.Lane == StateFieldLane.MatchingEnvironmentPresentation &&
                       rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedWorkstationProjection &&
                      (rule.Ownership == StateOwnershipKind.Campaign ||
                       rule.Ownership == StateOwnershipKind.SessionRuntime)) &&
                    !(rule.Lane == StateFieldLane.AdmittedCraftOperation &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedCombatOperation &&
                      rule.Ownership == StateOwnershipKind.Campaign) &&
                    !(rule.Lane == StateFieldLane.AdmittedInventoryOperation &&
                      (rule.Ownership == StateOwnershipKind.SessionRuntime ||
                       rule.Ownership == StateOwnershipKind.Character ||
                       rule.Ownership == StateOwnershipKind.Campaign ||
                       rule.Ownership == StateOwnershipKind.ContextualSplit)) &&
                    !(rule.Lane == StateFieldLane.AdmittedNavigationProjection &&
                      (rule.Ownership == StateOwnershipKind.Campaign ||
                       rule.Ownership == StateOwnershipKind.ContextualSplit)) &&
                    !(rule.Lane == StateFieldLane.AdmittedNavigationSession &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedNavigationOperation &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedTradeReadiness &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedTradeOperation &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.HostSessionMembership &&
                      rule.Ownership == StateOwnershipKind.SessionRuntime) &&
                    !(rule.Lane == StateFieldLane.AdmittedPeerWorldEdit &&
                      rule.Ownership == StateOwnershipKind.Campaign))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.LaneOwnershipMismatch,
                        payload,
                        rule.FieldName,
                        "the declared lane cannot carry the field's ownership kind"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedWorkstationProjection ||
                 rule.Disposition == StateFieldDisposition.InstallAdmittedWorkstationProjection) &&
                (!CraftSnapshotWireProtocolVocabulary.IsPayload(payload) ||
                 rule.AnchorKind != StateFieldAnchor.CraftSnapshotWireField ||
                 !CraftSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName)) &&
                !(payload == CraftEventPayloadId && rule.FieldName == "finalState" &&
                  rule.Ownership == StateOwnershipKind.ContextualSplit &&
                  rule.Lane == StateFieldLane.AdmittedWorkstationProjection &&
                  rule.Disposition == StateFieldDisposition.RecurseIntoChildren &&
                  rule.AnchorKind == StateFieldAnchor.CraftMessageWireField &&
                  CraftMessageWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "the workstation-projection lane is scoped to exact craft snapshot wire fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedCraftOperation ||
                 rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedOperation) &&
                ((payload != CraftEventPayloadId && payload != CraftSettlementPayloadId &&
                  payload != CraftContainerDeltaPayloadId) ||
                 rule.Ownership != StateOwnershipKind.SessionRuntime ||
                 rule.AnchorKind != StateFieldAnchor.CraftMessageWireField ||
                 !CraftMessageWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "admitted operation arguments are scoped only to exact craft-event and craft-settlement fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedCombatOperation ||
                 rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedCombatOperation) &&
                (payload != CombatSyncFramePayloadId ||
                 rule.Ownership != StateOwnershipKind.Campaign ||
                 rule.Lane != StateFieldLane.AdmittedCombatOperation ||
                 rule.Disposition != StateFieldDisposition.ConsumeAsAdmittedCombatOperation ||
                 rule.AnchorKind != StateFieldAnchor.CombatSyncWireField ||
                 !CombatSyncWireVocabulary.IsAdmittedOperationField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "admitted combat arguments are scoped only to exact host-validated CombatSync work fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedInventoryOperation ||
                 rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedInventoryOperation) &&
                (!InventoryOperationV3WireProtocolVocabulary.IsPayload(payload) ||
                 rule.Lane != StateFieldLane.AdmittedInventoryOperation ||
                 rule.Disposition != StateFieldDisposition.ConsumeAsAdmittedInventoryOperation ||
                 rule.AnchorKind != StateFieldAnchor.InventoryOperationV3WireField ||
                 !InventoryOperationV3WireProtocolVocabulary.IsExactOperationField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "admitted inventory arguments are scoped only to exact InventorySync v3 operation fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedNavigationOperation ||
                 rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedNavigationOperation) &&
                (payload != ZoneNavEventPayloadId || rule.Ownership != StateOwnershipKind.SessionRuntime ||
                 rule.AnchorKind != StateFieldAnchor.ZoneNavEventWireField ||
                 !ZoneNavWireProtocolVocabulary.IsExactOperationField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "admitted navigation operation arguments are scoped only to exact ZoneNav event fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedNavigationProjection ||
                 rule.Disposition == StateFieldDisposition.InstallAdmittedNavigationProjection) &&
                (rule.AnchorKind != StateFieldAnchor.ZoneNavSnapshotWireField ||
                 !ZoneNavSnapshotWireProtocolVocabulary.IsExactNavigationProjectionField(payload, rule.FieldName) ||
                 !((payload == ZoneNavSnapshotPayloadId && rule.FieldName == "WorldZones" &&
                    rule.Ownership == StateOwnershipKind.ContextualSplit &&
                    rule.Lane == StateFieldLane.AdmittedNavigationProjection &&
                    rule.Disposition == StateFieldDisposition.RecurseIntoChildren) ||
                   (payload == ZoneNavWorldZonePayloadId &&
                    (rule.FieldName == "CachedColliders" || rule.FieldName == "RootColliders") &&
                    rule.Ownership == StateOwnershipKind.Campaign &&
                    rule.Lane == StateFieldLane.AdmittedNavigationProjection &&
                    rule.Disposition == StateFieldDisposition.InstallAdmittedNavigationProjection))))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "the live navigation projection lane is scoped to the exact ZoneNav world-zone container and collider fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedNavigationSession ||
                 rule.Disposition == StateFieldDisposition.InstallAdmittedNavigationSession) &&
                (payload != ZoneNavSnapshotPayloadId ||
                 (rule.FieldName != "TeleportLocked" && rule.FieldName != "TeleportLockParam") ||
                 rule.Ownership != StateOwnershipKind.SessionRuntime ||
                 rule.Lane != StateFieldLane.AdmittedNavigationSession ||
                 rule.Disposition != StateFieldDisposition.InstallAdmittedNavigationSession ||
                 rule.AnchorKind != StateFieldAnchor.ZoneNavSnapshotWireField ||
                 !ZoneNavSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "the admitted navigation-session lane is scoped only to the exact teleport lock pair"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedTradeOperation || rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedTradeOperation) &&
                (rule.Ownership != StateOwnershipKind.SessionRuntime || rule.Lane != StateFieldLane.AdmittedTradeOperation ||
                 rule.Disposition != StateFieldDisposition.ConsumeAsAdmittedTradeOperation ||
                 rule.AnchorKind != StateFieldAnchor.PlayerTradeBodyField || !PlayerTradeBodyVocabulary.IsField(payload, rule.FieldName, true)))
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind, payload, rule.FieldName,
                    "trade operation arguments require their exact scalar body contract"));

            if ((rule.Lane == StateFieldLane.AdmittedTradeReadiness ||
                 rule.Disposition == StateFieldDisposition.ConsumeAsAdmittedTradeReadiness) &&
                (rule.Ownership != StateOwnershipKind.SessionRuntime ||
                 rule.Lane != StateFieldLane.AdmittedTradeReadiness ||
                 rule.Disposition != StateFieldDisposition.ConsumeAsAdmittedTradeReadiness ||
                 rule.AnchorKind != StateFieldAnchor.PlayerTradeReadinessWireField ||
                 !PlayerTradeReadinessWireVocabulary.IsExactAdmittedConsentField(payload, rule.FieldName)))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                    payload, rule.FieldName,
                    "the admitted trade-readiness lane is scoped only to exact readiness consent fields"));
            }

            if ((rule.Lane == StateFieldLane.AdmittedPeerWorldEdit ||
                 rule.Disposition == StateFieldDisposition.InstallAdmittedPeerWorldEdit) &&
                (rule.Ownership != StateOwnershipKind.Campaign ||
                 rule.Lane != StateFieldLane.AdmittedPeerWorldEdit ||
                 rule.Disposition != StateFieldDisposition.InstallAdmittedPeerWorldEdit ||
                 !(CombatSyncWireVocabulary.IsPeerEditField(payload, rule.FieldName, rule.AnchorKind) ||
                   WgoDestroyVocabulary.IsPeerEditField(payload, rule.FieldName, rule.AnchorKind) ||
                   SpawnSyncWireVocabulary.IsPeerEditField(payload, rule.FieldName, rule.AnchorKind) ||
                   TechSyncEventWireVocabulary.IsPeerEditField(payload, rule.FieldName, rule.AnchorKind) ||
                   FishingSyncWireVocabulary.IsPeerEditField(payload, rule.FieldName, rule.AnchorKind))))
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind, payload, rule.FieldName,
                    "the peer world-edit lane is scoped to the exact combat, destroy, spawn, technology-event and fishing frame fields"));

            if ((rule.Lane == StateFieldLane.HostSessionMembership || rule.Disposition == StateFieldDisposition.InstallHostSessionMembership) &&
                (!WorldParticipantRosterVocabulary.IsPayload(payload) || rule.FieldName != "Actors" ||
                 rule.Lane != StateFieldLane.HostSessionMembership || rule.Ownership != StateOwnershipKind.SessionRuntime ||
                 rule.Disposition != StateFieldDisposition.InstallHostSessionMembership || rule.AnchorKind != StateFieldAnchor.WorldParticipantRosterField))
                diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind, payload, rule.FieldName,
                    "host membership lane is scoped only to the roster's actor set"));

            if (!IsDispositionShapeAllowed(
                    rule.Lane,
                    rule.Ownership,
                    rule.Disposition))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.DispositionMismatch,
                        payload,
                        rule.FieldName,
                        "the declared disposition does not match its lane"));
            }

            if (!rule.Serialized &&
                !rule.IsRecomputed &&
                !rule.RecurseIntoChildren &&
                !rule.IsReadOnlySource)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.NonSerializedInstall,
                        payload,
                        rule.FieldName,
                        "a local-only field may only be recomputed or split into children"));
            }

            ValidateRoleTokens(payload, rule, diagnostics);
            ValidateAnchor(payload, rule, diagnostics);
        }

        private static void ValidateRoleTokens(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            string capture = GetEffectiveCaptureToken(payload, rule);
            if (string.IsNullOrEmpty(capture))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingRoleToken,
                        payload,
                        rule.FieldName,
                        "every field needs a capture site"));
            }

            if (rule.Serialized &&
                string.IsNullOrEmpty(GetEffectiveCodecToken(payload, rule)))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingRoleToken,
                        payload,
                        rule.FieldName,
                        "a serialized field needs a codec site"));
            }

            if (!rule.Serialized && !string.IsNullOrEmpty(rule.CodecToken))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnexpectedRoleToken,
                        payload,
                        rule.FieldName,
                        "a local-only field must not declare a codec site"));
            }

            if (rule.RequiresEffectSite &&
                string.IsNullOrEmpty(GetEffectiveInstallToken(payload, rule)))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingRoleToken,
                        payload,
                        rule.FieldName,
                        "an installable field or admitted operation argument needs an exact effect/consumer site"));
            }

            if (!rule.RequiresEffectSite &&
                !string.IsNullOrEmpty(rule.InstallToken))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnexpectedRoleToken,
                        payload,
                        rule.FieldName,
                        "a field without an install/effect sink must not declare a consumer site"));
            }

            if (rule.RecurseIntoChildren &&
                string.IsNullOrEmpty(capture) &&
                string.IsNullOrEmpty(rule.InstallToken))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingRoleToken,
                        payload,
                        rule.FieldName,
                        "a split container needs a capture or recursion site"));
            }
        }

        private static void ValidateAnchor(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            // This check is payload-wide: changing a row to RecordMember or a
            // different valid anchor cannot bypass its GameSave ownership.
            if (payload == CampaignSavePayloadId)
                ValidateCampaignSaveAnchor(payload, rule, diagnostics);
            if (payload == PlayerBuffPayloadId)
                ValidatePlayerBuffAnchor(payload, rule, diagnostics);
            ValidateCampaignMapAnchor(payload, rule, diagnostics);
            ValidateSavedWorldRecordAnchor(payload, rule, diagnostics);
            ValidateQuestRecordAnchor(payload, rule, diagnostics);
            ValidateDlcWorkerRecordAnchor(payload, rule, diagnostics);
            ValidateDungeonLogicAnchor(payload, rule, diagnostics);

            switch (rule.AnchorKind)
            {
                case StateFieldAnchor.CampaignSaveField:
                    if (payload != CampaignSavePayloadId ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a campaign-save anchor must name this exact native save field"));
                    }
                    break;
                case StateFieldAnchor.WgoWireField:
                    if (!WgoWireProtocolVocabulary.IsPayload(payload) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a WGO wire anchor must name this exact protocol field"));
                    }
                    break;
                case StateFieldAnchor.WeatherWireField:
                    if (!WeatherWireProtocolVocabulary.IsPayload(payload) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a weather wire anchor must name this exact weather DTO property"));
                    }
                    break;
                case StateFieldAnchor.BaselineEnvelopeWireField:
                    if (!BaselineEnvelopeWireProtocolVocabulary.IsPayload(payload) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a baseline envelope anchor must name this exact session record field"));
                    }
                    break;
                case StateFieldAnchor.TimeSyncWireField:
                    if (!TimeSyncWireProtocolVocabulary.IsPayload(payload) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a TimeSync wire anchor must name this exact immutable record field"));
                    }
                    break;
                case StateFieldAnchor.InventorySnapshotV2WireField:
                    if (!InventorySnapshotV2WireProtocolVocabulary.IsField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "an inventory snapshot anchor must name an exact v2 record field"));
                    }
                    break;
                case StateFieldAnchor.InventoryOperationV3WireField:
                    if (!InventoryOperationV3WireProtocolVocabulary.IsField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "an inventory operation anchor must name an exact v3 operation record field"));
                    }
                    break;
                case StateFieldAnchor.FishingRecipeUnlockWireField:
                    if (!FishingRecipeUnlockWireProtocolVocabulary.IsPayload(payload) ||
                        !FishingRecipeUnlockWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a fishing-recipe request anchor must name an exact immutable record field"));
                    }
                    break;
                case StateFieldAnchor.PlayerMovementWireField:
                    if (!PlayerMovementWireProtocolVocabulary.IsPayload(payload) ||
                        !PlayerMovementWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a player-movement wire anchor must name an exact stored or derived record member"));
                    }
                    break;
                case StateFieldAnchor.RefugeeSnapshotWireField:
                    if (!RefugeeSnapshotWireProtocolVocabulary.IsPayload(payload) ||
                        !RefugeeSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a refugee snapshot anchor must name an exact root or nested record field"));
                    }
                    break;
                case StateFieldAnchor.TavernSnapshotWireField:
                    if (!TavernSnapshotWireProtocolVocabulary.IsPayload(payload) ||
                        !TavernSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a tavern snapshot anchor must name an exact root or nested record field"));
                    }
                    break;
                case StateFieldAnchor.CraftSnapshotWireField:
                    if (!CraftSnapshotWireProtocolVocabulary.IsPayload(payload) ||
                        !CraftSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a craft snapshot anchor must name an exact root or nested wire field"));
                    }
                    break;
                case StateFieldAnchor.CraftMessageWireField:
                    if (!CraftMessageWireProtocolVocabulary.IsPayload(payload) ||
                        !CraftMessageWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a craft envelope/event anchor must name an exact logical wire field"));
                    }
                    break;
                case StateFieldAnchor.ZoneNavSnapshotWireField:
                    if (!ZoneNavSnapshotWireProtocolVocabulary.IsPayload(payload) ||
                        !ZoneNavSnapshotWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a ZoneNav anchor must name an exact snapshot or nested wire field"));
                    }
                    break;
                case StateFieldAnchor.ZoneNavMessageWireField:
                    if (payload != ZoneNavMessagePayloadId ||
                        !ZoneNavWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a GZNV message anchor must name an exact envelope field"));
                    }
                    break;
                case StateFieldAnchor.ZoneNavEventWireField:
                    if (payload != ZoneNavEventPayloadId ||
                        !ZoneNavWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a ZoneNav event anchor must name an exact event field"));
                    }
                    break;
                case StateFieldAnchor.PlayerTradeWireHeaderWireField:
                    if (!PlayerTradeWireProtocolVocabulary.IsPayload(payload) ||
                        !PlayerTradeWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a GTRD header anchor must name an exact trade-envelope field"));
                    }
                    break;
                case StateFieldAnchor.PlayerTradeBodyField:
                    if (!PlayerTradeBodyVocabulary.IsField(payload, rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind, payload, rule.FieldName, "unknown trade body field"));
                    break;
                case StateFieldAnchor.PlayerTradeReadinessWireField:
                    if (!PlayerTradeReadinessWireVocabulary.IsPayload(payload) ||
                        !PlayerTradeReadinessWireVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a trade-readiness anchor must name an exact state or scalar request field"));
                    }
                    break;
                case StateFieldAnchor.FishingPresentationWireField:
                    if (!FishingPresentationWireProtocolVocabulary.IsPayload(payload) ||
                        !FishingPresentationWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a fishing-presentation anchor must name an exact retained state field"));
                    }
                    break;
                case StateFieldAnchor.WorldEntryLoadAttemptWireField:
                    if (!WorldEntryLoadAttemptWireProtocolVocabulary.IsPayload(payload) ||
                        !WorldEntryLoadAttemptWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                            "the world-entry attempt anchor must resolve through its exact wire vocabulary"));
                    break;
                case StateFieldAnchor.WorldEntryReadyWireField:
                    if (!WorldEntryReadyWireProtocolVocabulary.IsPayload(payload) ||
                        !WorldEntryReadyWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                            "the ReadyToPlay anchor must resolve through its exact scalar v1 frame vocabulary"));
                    break;
                case StateFieldAnchor.WorldEntryBarrierWireField:
                    if (!WorldEntryBarrierWireProtocolVocabulary.IsPayload(payload) ||
                        !WorldEntryBarrierWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                            "the WorldEntryBarrier anchor must resolve through its exact scalar v1 frame vocabulary"));
                    break;
                case StateFieldAnchor.RunningGameJoinRequestWireField:
                    if (!RunningGameJoinRequestWireProtocolVocabulary.IsPayload(payload) ||
                        !RunningGameJoinRequestWireProtocolVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                            "the running-game join request anchor must resolve through its exact scalar v1 frame vocabulary"));
                    break;
                case StateFieldAnchor.RunningGameJoinResponseField:
                    if (!RunningGameJoinResponseVocabulary.IsPayload(payload) ||
                        !RunningGameJoinResponseVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                            "response fields must resolve through the exact response vocabulary"));
                    break;
                case StateFieldAnchor.RunningGameJoinCancelField:
                    if (!RunningGameJoinCancelVocabulary.IsPayload(payload) ||
                        !RunningGameJoinCancelVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact cancel scalar required"));
                    break;
                case StateFieldAnchor.WorldParticipantRosterField:
                    if (!WorldParticipantRosterVocabulary.IsPayload(payload) ||
                        !WorldParticipantRosterVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact world roster field required"));
                    break;
                case StateFieldAnchor.ManualSaveActivityField:
                    if (!ManualSaveActivityVocabulary.IsPayload(payload) || !ManualSaveActivityVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact save activity scalar required"));
                    break;
                case StateFieldAnchor.CharacterCosmeticsSelection:
                    if (!CharacterCosmeticsVocabulary.IsPayload(payload) || !CharacterCosmeticsVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact character appearance selection required"));
                    break;
                case StateFieldAnchor.CombatSyncWireField:
                    if (!CombatSyncWireVocabulary.IsPayload(payload) || !CombatSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact combat frame field required"));
                    break;
                case StateFieldAnchor.WgoDestroyWireField:
                    if (!WgoDestroyVocabulary.IsPayload(payload) || !WgoDestroyVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact destroy frame scalar required"));
                    break;
                case StateFieldAnchor.SpawnSyncWireField:
                    if (!SpawnSyncWireVocabulary.IsPayload(payload) || !SpawnSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact spawn frame field required"));
                    break;
                case StateFieldAnchor.TechSyncEventWireField:
                    if (!TechSyncEventWireVocabulary.IsPayload(payload) || !TechSyncEventWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact technology event field required"));
                    break;
                case StateFieldAnchor.CampaignBodyCapacityIntentWireField:
                    if (!CampaignBodyCapacityIntentWireVocabulary.IsPayload(payload) || !CampaignBodyCapacityIntentWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact body-capacity intent field required"));
                    break;
                case StateFieldAnchor.FishingSyncWireField:
                    if (!FishingSyncWireVocabulary.IsPayload(payload) || !FishingSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact fishing frame field required"));
                    break;
                case StateFieldAnchor.WgoTransformWireField:
                    if (!WgoTransformWireVocabulary.IsPayload(payload) || !WgoTransformWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact transform frame field required"));
                    break;
                case StateFieldAnchor.WeatherSyncWireField:
                    if (!WeatherSyncWireVocabulary.IsPayload(payload) || !WeatherSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact weather frame field required"));
                    break;
                case StateFieldAnchor.WgoStateSyncWireField:
                    if (!WgoStateSyncWireVocabulary.IsPayload(payload) || !WgoStateSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact world-object state frame field required"));
                    break;
                case StateFieldAnchor.DlcSyncWireField:
                    if (!DlcSyncWireVocabulary.IsPayload(payload) || !DlcSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact DLC frame field required"));
                    break;
                case StateFieldAnchor.WorkerSyncWireField:
                    if (!WorkerSyncWireVocabulary.IsPayload(payload) || !WorkerSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact worker frame field required"));
                    break;
                case StateFieldAnchor.StoryItemRecordWireField:
                    if (!StoryItemRecordWireVocabulary.IsPayload(payload) || !StoryItemRecordWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact story-item frame field required"));
                    break;
                case StateFieldAnchor.SleepSyncWireField:
                    if (!SleepSyncWireVocabulary.IsPayload(payload) || !SleepSyncWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact sleep frame field required"));
                    break;
                case StateFieldAnchor.InteractionZeroHpWireField:
                    if (!InteractionZeroHpWireVocabulary.IsPayload(payload) || !InteractionZeroHpWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact interaction request frame field required"));
                    break;
                case StateFieldAnchor.PlayerIdentificationColorWireField:
                    if (!PlayerIdentificationColorWireVocabulary.IsPayload(payload) || !PlayerIdentificationColorWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact identification colour frame field required"));
                    break;
                case StateFieldAnchor.IntroSkipStateWireField:
                    if (!IntroSkipStateWireVocabulary.IsPayload(payload) || !IntroSkipStateWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact intro skip state frame field required"));
                    break;
                case StateFieldAnchor.SkipIntroWireField:
                    if (!SkipIntroWireVocabulary.IsPayload(payload) || !SkipIntroWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact skip intro frame field required"));
                    break;
                case StateFieldAnchor.NpcInteractionWireField:
                    if (!NpcInteractionWireVocabulary.IsPayload(payload) || !NpcInteractionWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact NPC interaction frame field required"));
                    break;
                case StateFieldAnchor.NpcInteractionCompleteWireField:
                    if (!NpcInteractionCompleteWireVocabulary.IsPayload(payload) || !NpcInteractionCompleteWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact NPC interaction completion frame field required"));
                    break;
                case StateFieldAnchor.DialogueWireField:
                    if (!DialogueWireVocabulary.IsPayload(payload) || !DialogueWireVocabulary.IsField(rule.FieldName) || rule.AnchorName != rule.FieldName)
                        diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName, "exact dialogue frame field required"));
                    break;
                case StateFieldAnchor.QuestMessageWireField:
                    if (!QuestMessageWireVocabulary.IsPayload(payload) ||
                        !QuestMessageWireVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a GQST wire anchor must name an exact envelope or event-record field"));
                    }
                    break;
                case StateFieldAnchor.TechnologySnapshotWireField:
                    if (!TechnologySnapshotWireVocabulary.IsPayload(payload) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a technology snapshot anchor must name this exact logical field"));
                    }
                    break;
                case StateFieldAnchor.WorkerRegistryWireField:
                    if (!WorkerRegistryWireVocabulary.IsPayload(payload) ||
                        !WorkerRegistryWireVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a worker registry anchor must name an exact logical wire field"));
                    }
                    break;
                case StateFieldAnchor.QuestSnapshotWireField:
                    if (!QuestSnapshotWireVocabulary.IsPayload(payload) ||
                        !QuestSnapshotWireVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a quest snapshot anchor must name an exact logical wire field"));
                    }
                    break;
                case StateFieldAnchor.DungeonSnapshotWireField:
                    if (!DungeonSnapshotWireVocabulary.IsPayload(payload) ||
                        !DungeonSnapshotWireVocabulary.IsExactLogicalField(payload, rule.FieldName) ||
                        !string.Equals(rule.AnchorName, rule.FieldName, StringComparison.Ordinal))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a dungeon snapshot anchor must name an exact logical wire field"));
                    }
                    break;
                case StateFieldAnchor.TimeSyncClockSink:
                    if (!TimeSyncWireProtocolVocabulary.IsClockSink(payload, rule.FieldName, rule.AnchorName))
                    {
                        diagnostics.Add(Create(StateFieldDiagnosticCode.InvalidAnchorKind,
                            payload, rule.FieldName,
                            "a TimeSync clock anchor must name the exact native day/time sink"));
                    }
                    break;
                case StateFieldAnchor.PlayerRootField:
                    ValidateRootAnchor(payload, rule, diagnostics);
                    break;
                case StateFieldAnchor.PlayerGameResKey:
                    ValidateGameResAnchor(payload, rule, diagnostics);
                    break;
                case StateFieldAnchor.ItemField:
                case StateFieldAnchor.SessionItemProjection:
                    ValidateItemAnchor(payload, rule, diagnostics);
                    break;
                case StateFieldAnchor.RecordMember:
                    if (string.IsNullOrEmpty(GetMemberTypeName(payload)))
                    {
                        diagnostics.Add(
                            Create(
                                StateFieldDiagnosticCode.MissingMemberType,
                                payload,
                                rule.FieldName,
                                "a record-member anchor needs a declared record type"));
                    }
                    break;
                default:
                    if (rule.Ownership != StateOwnershipKind.SessionRuntime &&
                        rule.Ownership != StateOwnershipKind.Derived &&
                        rule.Ownership != StateOwnershipKind.ContextualSplit)
                    {
                        diagnostics.Add(
                            Create(
                                StateFieldDiagnosticCode.InvalidAnchorKind,
                                payload,
                                rule.FieldName,
                                "a field without a policy anchor may only be session, derived or split state"));
                    }
                    break;
            }
        }

        private static void ValidateCampaignSaveAnchor(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            StateOwnershipRule anchored;
            if (!StateOwnershipPolicy.TryClassifyCampaignSaveField(rule.FieldName, out anchored))
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor,
                    payload, rule.FieldName,
                    "the exact field is not in the campaign-save vocabulary"));
            }
            else if (anchored.Ownership != rule.Ownership)
            {
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch,
                    payload, rule.FieldName,
                    "the field disagrees with its campaign-save ownership"));
            }
        }

        private static void ValidateRootAnchor(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (string.IsNullOrEmpty(rule.AnchorName))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.InvalidAnchorKind,
                        payload,
                        rule.FieldName,
                        "a player-root anchor must name a root field"));
                return;
            }

            StateOwnershipRule anchored;
            if (!StateOwnershipPolicy.TryClassifyPlayerRootField(
                    rule.AnchorName,
                    out anchored))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnresolvedAnchor,
                        payload,
                        rule.FieldName,
                        "the anchor '" + Bound(rule.AnchorName) +
                        "' is not a classified player-root field"));
                return;
            }

            if (anchored.Ownership != rule.Ownership)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.AnchorMismatch,
                        payload,
                        rule.FieldName,
                        "the field disagrees with its player-root anchor"));
            }
        }

        private static void ValidateGameResAnchor(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (string.IsNullOrEmpty(rule.AnchorName))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.InvalidAnchorKind,
                        payload,
                        rule.FieldName,
                        "a GameRes key anchor must name a key"));
                return;
            }

            StateOwnershipRule anchored;
            if (!StateOwnershipPolicy.TryClassifyPlayerGameResParameter(
                    rule.AnchorName,
                    out anchored))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnresolvedAnchor,
                        payload,
                        rule.FieldName,
                        "the anchor '" + Bound(rule.AnchorName) +
                        "' is not a classified player GameRes key"));
                return;
            }

            if (anchored.Ownership != rule.Ownership)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.AnchorMismatch,
                        payload,
                        rule.FieldName,
                        "the field disagrees with its GameRes key anchor"));
            }
        }

        private static void ValidateItemAnchor(
            string payload,
            StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            ItemOwnershipContext context =
                rule.AnchorKind == StateFieldAnchor.SessionItemProjection
                    ? ItemOwnershipContext.SessionActorProjection
                    : GetPayloadItemContext(payload);

            if (context == ItemOwnershipContext.Unspecified)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.InvalidAnchorKind,
                        payload,
                        rule.FieldName,
                        "an item field anchor needs a declared item context"));
                return;
            }

            if (rule.AnchorKind == StateFieldAnchor.SessionItemProjection &&
                rule.Ownership != StateOwnershipKind.SessionRuntime)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.AnchorMismatch,
                        payload,
                        rule.FieldName,
                        "a session item projection is always session-runtime state"));
                return;
            }

            if (string.IsNullOrEmpty(rule.AnchorName))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.InvalidAnchorKind,
                        payload,
                        rule.FieldName,
                        "an item field anchor must name a field"));
                return;
            }

            StateOwnershipRule anchored;
            if (!StateOwnershipPolicy.TryClassifyItemField(
                    context,
                    rule.AnchorName,
                    out anchored))
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.UnresolvedAnchor,
                        payload,
                        rule.FieldName,
                        "the anchor '" + Bound(rule.AnchorName) +
                        "' is not a classified " + context + " item field"));
                return;
            }

            if (anchored.Ownership != rule.Ownership)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.AnchorMismatch,
                        payload,
                        rule.FieldName,
                        "the field disagrees with its item anchor"));
            }
        }

        private static void ValidateMixedCoverage(
            string payload,
            IList<StateFieldRule> rules,
            List<StateFieldDiagnostic> diagnostics)
        {
            StateFieldLane[] required = GetRequiredLanes(payload);
            if (required.Length == 0)
                return;

            var present = new HashSet<StateFieldLane>();
            for (int i = 0; i < rules.Count; i++)
            {
                if (rules[i] != null)
                    present.Add(rules[i].Lane);
            }

            for (int i = 0; i < required.Length; i++)
            {
                if (present.Contains(required[i]))
                    continue;

                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingLane,
                        payload,
                        string.Empty,
                        "the mixed payload declares no field in the " +
                        required[i] + " lane"));
            }

            bool needsSplit = false;
            for (int i = 0; i < rules.Count; i++)
            {
                if (rules[i] != null && rules[i].RecurseIntoChildren)
                {
                    needsSplit = true;
                    break;
                }
            }

            if (RequiresScopedChildSplit(payload) && !needsSplit)
            {
                diagnostics.Add(
                    Create(
                        StateFieldDiagnosticCode.MissingScopedChildSplit,
                        payload,
                        string.Empty,
                        "the mixed payload must declare a container that splits into classified children"));
            }
        }

        internal static bool IsStorableOwnership(StateOwnershipKind ownership)
        {
            switch (ownership)
            {
                case StateOwnershipKind.Campaign:
                case StateOwnershipKind.Character:
                case StateOwnershipKind.SessionRuntime:
                case StateOwnershipKind.LocalConfiguration:
                case StateOwnershipKind.Derived:
                case StateOwnershipKind.ContextualSplit:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsDispositionAllowed(
            StateFieldLane lane,
            StateOwnershipKind ownership)
        {
            switch (lane)
            {
                case StateFieldLane.Envelope:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.SharedCampaign:
                    return ownership == StateOwnershipKind.Campaign ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.CharacterRecord:
                    return ownership == StateOwnershipKind.Character ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.SenderSessionRuntime:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.MatchingEnvironmentPresentation:
                    return ownership == StateOwnershipKind.SessionRuntime ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.AdmittedWorkstationProjection:
                    return ownership == StateOwnershipKind.Campaign ||
                           ownership == StateOwnershipKind.SessionRuntime ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.AdmittedCraftOperation:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.AdmittedCombatOperation:
                    return ownership == StateOwnershipKind.Campaign;
                case StateFieldLane.AdmittedInventoryOperation:
                    return ownership == StateOwnershipKind.SessionRuntime ||
                           ownership == StateOwnershipKind.Character ||
                           ownership == StateOwnershipKind.Campaign ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.AdmittedNavigationProjection:
                    return ownership == StateOwnershipKind.Campaign ||
                           ownership == StateOwnershipKind.ContextualSplit;
                case StateFieldLane.AdmittedNavigationSession:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.AdmittedNavigationOperation:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.AdmittedTradeOperation:
                case StateFieldLane.AdmittedTradeReadiness:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.HostSessionMembership:
                    return ownership == StateOwnershipKind.SessionRuntime;
                case StateFieldLane.AdmittedPeerWorldEdit:
                    return ownership == StateOwnershipKind.Campaign;
                case StateFieldLane.LocalConfigurationStore:
                    return ownership == StateOwnershipKind.LocalConfiguration;
                case StateFieldLane.LocalDerived:
                    return ownership == StateOwnershipKind.Derived;
                default:
                    return false;
            }
        }

        internal static bool IsDispositionShapeAllowed(
            StateFieldLane lane,
            StateOwnershipKind ownership,
            StateFieldDisposition disposition)
        {
            if (disposition == StateFieldDisposition.ReadOnlySource)
            {
                return lane != StateFieldLane.Envelope &&
                       lane != StateFieldLane.LocalDerived;
            }

            if (disposition == StateFieldDisposition.MatchLocalWeatherContext)
            {
                return lane == StateFieldLane.MatchingEnvironmentPresentation &&
                       ownership == StateOwnershipKind.SessionRuntime;
            }

            if (disposition == StateFieldDisposition.RecurseIntoChildren)
            {
                // A container field splits into its children whatever the
                // container's own owner is: the children carry the authority.
                return lane == StateFieldLane.SharedCampaign ||
                       lane == StateFieldLane.CharacterRecord ||
                       lane == StateFieldLane.AdmittedWorkstationProjection ||
                       lane == StateFieldLane.AdmittedInventoryOperation ||
                       lane == StateFieldLane.AdmittedNavigationProjection ||
                       (lane == StateFieldLane.MatchingEnvironmentPresentation &&
                        ownership == StateOwnershipKind.ContextualSplit);
            }

            return IsDispositionAllowed(lane, ownership) &&
                   disposition == RequiredDisposition(lane, ownership);
        }

        internal static StateFieldDisposition RequiredDisposition(
            StateFieldLane lane,
            StateOwnershipKind ownership)
        {
            switch (lane)
            {
                case StateFieldLane.Envelope:
                    return StateFieldDisposition.ConsumeAsFraming;
                case StateFieldLane.SharedCampaign:
                    return ownership == StateOwnershipKind.ContextualSplit
                        ? StateFieldDisposition.RecurseIntoChildren
                        : StateFieldDisposition.InstallAuthoritative;
                case StateFieldLane.CharacterRecord:
                    return ownership == StateOwnershipKind.ContextualSplit
                        ? StateFieldDisposition.RecurseIntoChildren
                        : StateFieldDisposition.InstallAdmittedOwner;
                case StateFieldLane.SenderSessionRuntime:
                    return StateFieldDisposition.InstallSenderSession;
                case StateFieldLane.MatchingEnvironmentPresentation:
                    return ownership == StateOwnershipKind.ContextualSplit
                        ? StateFieldDisposition.RecurseIntoChildren
                        : StateFieldDisposition.InstallMatchingEnvironmentPresentation;
                case StateFieldLane.AdmittedWorkstationProjection:
                    return ownership == StateOwnershipKind.ContextualSplit
                        ? StateFieldDisposition.RecurseIntoChildren
                        : StateFieldDisposition.InstallAdmittedWorkstationProjection;
                case StateFieldLane.AdmittedCraftOperation:
                    return StateFieldDisposition.ConsumeAsAdmittedOperation;
                case StateFieldLane.AdmittedCombatOperation:
                    return StateFieldDisposition.ConsumeAsAdmittedCombatOperation;
                case StateFieldLane.AdmittedInventoryOperation:
                    return StateFieldDisposition.ConsumeAsAdmittedInventoryOperation;
                case StateFieldLane.AdmittedNavigationOperation:
                    return StateFieldDisposition.ConsumeAsAdmittedNavigationOperation;
                case StateFieldLane.AdmittedNavigationProjection:
                    return ownership == StateOwnershipKind.ContextualSplit
                        ? StateFieldDisposition.RecurseIntoChildren
                        : StateFieldDisposition.InstallAdmittedNavigationProjection;
                case StateFieldLane.AdmittedNavigationSession:
                    return StateFieldDisposition.InstallAdmittedNavigationSession;
                case StateFieldLane.AdmittedTradeOperation:
                    return StateFieldDisposition.ConsumeAsAdmittedTradeOperation;
                case StateFieldLane.AdmittedTradeReadiness:
                    return StateFieldDisposition.ConsumeAsAdmittedTradeReadiness;
                case StateFieldLane.HostSessionMembership:
                    return StateFieldDisposition.InstallHostSessionMembership;
                case StateFieldLane.AdmittedPeerWorldEdit:
                    return StateFieldDisposition.InstallAdmittedPeerWorldEdit;
                case StateFieldLane.LocalConfigurationStore:
                    return StateFieldDisposition.InstallLocalConfiguration;
                case StateFieldLane.LocalDerived:
                    return StateFieldDisposition.RecomputeLocally;
                default:
                    return StateFieldDisposition.RecomputeLocally;
            }
        }

        internal static StateFieldLane LaneFor(StateOwnershipKind ownership)
        {
            switch (ownership)
            {
                case StateOwnershipKind.Campaign:
                    return StateFieldLane.SharedCampaign;
                case StateOwnershipKind.Character:
                    return StateFieldLane.CharacterRecord;
                case StateOwnershipKind.SessionRuntime:
                    return StateFieldLane.SenderSessionRuntime;
                case StateOwnershipKind.LocalConfiguration:
                    return StateFieldLane.LocalConfigurationStore;
                case StateOwnershipKind.Derived:
                    return StateFieldLane.LocalDerived;
                default:
                    return StateFieldLane.LocalDerived;
            }
        }

        private static StateFieldDiagnostic Create(
            StateFieldDiagnosticCode code,
            string payloadId,
            string fieldName,
            string message)
        {
            return new StateFieldDiagnostic(
                code,
                Bound(payloadId),
                Bound(fieldName),
                message);
        }

        private static StateFieldDiagnostic[] Bound(
            List<StateFieldDiagnostic> diagnostics)
        {
            if (diagnostics.Count <= MaxDiagnosticCount)
                return diagnostics.ToArray();

            var bounded = new StateFieldDiagnostic[MaxDiagnosticCount];
            for (int i = 0; i < MaxDiagnosticCount; i++)
                bounded[i] = diagnostics[i];
            return bounded;
        }

        private static void ReportOnce(StateFieldDiagnostic diagnostic)
        {
            if (diagnostic == null)
                return;

            string key = diagnostic.Code + ":" + diagnostic.PayloadId + ":" +
                         diagnostic.FieldName;
            Action<StateFieldDiagnostic> sink;
            lock (Sync)
            {
                if (!ReportedDiagnostics.Add(key))
                    return;
                sink = diagnosticSink;
            }

            if (sink == null)
                return;

            try
            {
                sink(diagnostic);
            }
            catch
            {
                // A reporting sink must never turn an audit into an exception.
            }
        }

        private static string Normalize(string value)
        {
            return string.IsNullOrEmpty(value)
                ? string.Empty
                : value.Trim().ToLowerInvariant();
        }

        private static string Bound(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            return value.Length <= MaxFieldNameLength
                ? value
                : value.Substring(0, MaxFieldNameLength);
        }

        private static Dictionary<string, PayloadDefinition> IndexDefinitions()
        {
            var index = new Dictionary<string, PayloadDefinition>(
                StringComparer.Ordinal);
            for (int i = 0; i < PayloadDefinitions.Length; i++)
            {
                PayloadDefinition definition = PayloadDefinitions[i];
                index[Normalize(definition.Id)] = definition;
            }
            return index;
        }

        private static PayloadDefinition Find(
            string[] payloadIds,
            string payloadId)
        {
            string payload = Normalize(payloadId);
            if (string.IsNullOrEmpty(payload))
                return null;

            lock (Sync)
            {
                PayloadDefinition definition;
                return DefinitionsByPayload.TryGetValue(payload, out definition)
                    ? definition
                    : null;
            }
        }

        private sealed class PayloadDefinition
        {
            public string Id;
            public string PrimaryFile;
            public string CaptureSiteToken;
            public string CodecSiteToken;
            public string InstallSiteToken;
            public string MemberTypeName;
            public bool RequiresMemberCoverage;
            public bool RequiresScopedChildSplit;
            public StateFieldLane[] RequiredLanes;
            public StateFieldIgnoredMember[] IgnoredMembers;
            public ItemOwnershipContext ItemContext;
            public Func<StateFieldRule[]> BuildRules;
        }

        private static PayloadDefinition[] CreatePayloadDefinitions()
        {
            var definitions = new List<PayloadDefinition>();
            AddPayloads(
                definitions,
                CreatePlayerParityPayload(),
                CreatePlayerCampaignBaselinePayload(),
                CreateCampaignSavePayload(),
                CreatePlayerGameResPayload(),
                CreateItemPayloads(),
                CreateCharacterProfilePayload(),
                CreatePlayerBuffPayload(),
                CreateSerializableWgoPayload(),
                CreateWgoSnapshotPayloads(),
                CreateWeatherSnapshotPayloads(),
                CreateWeatherNativeRecordPayloads(),
                CreateBaselineEnvelopePayloads(),
                CreateTimeSyncPayloads(),
                CreatePlayerMovementPayloads(),
                CreateFishingPresentationPayloads(),
                CreatePlayerVisualPacketPayloads(),
                CreateNpcVisualFramePayloads(),
                CreateWorldEntryLoadAttemptPayloads(),
                CreateWorldEntryReadyPayloads(),
                CreateWorldEntryBarrierPayloads(),
                CreateRunningGameJoinRequestPayloads(),
                CreateRunningGameJoinResponsePayloads(),
                CreateRunningGameJoinCancelPayloads(),
                CreateWorldParticipantRosterPayloads(),
                CreateManualSaveActivityPayloads(),
                CreateCharacterCosmeticsPayloads(),
                CreatePersonalMixedStatResidualPayload(),
                CreateFishingRecipeUnlockPayloads(),
                CreateRefugeeSnapshotWirePayloads(),
                CreateTavernSnapshotWirePayloads(),
                CreateCraftSnapshotWirePayloads(),
                CreateCraftMessageWirePayloads(),
                CreateZoneNavSnapshotWirePayloads(),
                CreateZoneNavMessageWirePayloads(),
                CreateTradeWireHeaderPayloads(),
                CreateTradeReadinessPayloads(),
                CreateTradeBodyPayloads(),
                CreateInventorySnapshotV2Payloads(),
                CreateInventoryOperationV3Payloads(),
                CreateTechnologySnapshotPayloads(),
                CreateWorkerRegistryWirePayloads(),
                CreateQuestSnapshotWirePayloads(),
                CreateQuestMessageWirePayloads(),
                CreateDungeonSnapshotWirePayloads(),
                CreateCampaignMapPayloads(),
                CreateSavedWorldRecordPayloads(),
                CreateQuestRecordPayloads(),
                CreateDlcWorkerRecordPayloads(),
                CreateDungeonLogicPayloads(),
                CreateCheckpointNativeCapturePayloads(),
                CreateCombatSyncPayloads(),
                CreateWgoDestroyPayloads(),
                CreateSpawnSyncPayloads(),
                CreateTechSyncEventPayloads(),
                CreateCampaignBodyCapacityIntentPayloads(),
                CreateFishingSyncPayloads(),
                CreateWgoTransformPayloads(),
                CreateWeatherSyncPayloads(),
                CreateWgoStateSyncPayloads(),
                CreateDlcSyncPayloads(),
                CreateWorkerSyncPayloads(),
                CreateStoryItemRecordPayloads(),
                CreateSleepSyncPayloads(),
                CreateInteractionZeroHpPayloads(),
                CreatePlayerIdentificationColorPayloads(),
                CreateIntroSkipStatePayloads(),
                CreateSkipIntroPayloads(),
                CreateNpcInteractionPayloads(),
                CreateNpcInteractionCompletePayloads(),
                CreateDialoguePayloads());

            var array = definitions.ToArray();
            Array.Sort(
                array,
                (left, right) => string.CompareOrdinal(left.Id, right.Id));
            return array;
        }

        private static PayloadDefinition[] CreatePlayerCampaignBaselinePayload()
        {
            const string codecFile = "Multiplayer/Players/PlayerCampaignBaselineCodec.cs";
            return new[]
            {
                new PayloadDefinition
                {
                    Id = PlayerCampaignBaselinePayloadId,
                    PrimaryFile = codecFile,
                    CaptureSiteToken = "TryCreate(",
                    CodecSiteToken = "public static bool TryEncode(",
                    MemberTypeName = "PlayerCampaignBaselineSnapshot",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.SharedCampaign
                    },
                    BuildRules = () => Rules(
                        Rule("OriginSteamId", StateOwnershipKind.SessionRuntime,
                            StateFieldLane.Envelope, true,
                            StateFieldDisposition.ConsumeAsFraming,
                            StateFieldAnchor.None, string.Empty,
                            "OriginSteamId = originSteamId;",
                            "writer.Write(snapshot.OriginSteamId);", string.Empty,
                            codecFile, codecFile, string.Empty),
                        Rule("TransportSessionNonce", StateOwnershipKind.SessionRuntime,
                            StateFieldLane.Envelope, true,
                            StateFieldDisposition.ConsumeAsFraming,
                            StateFieldAnchor.None, string.Empty,
                            "TransportSessionNonce = transportSessionNonce;",
                            "writer.Write(snapshot.TransportSessionNonce);", string.Empty,
                            codecFile, codecFile, string.Empty),
                        Rule("Sequence", StateOwnershipKind.SessionRuntime,
                            StateFieldLane.Envelope, true,
                            StateFieldDisposition.ConsumeAsFraming,
                            StateFieldAnchor.None, string.Empty,
                            "Sequence = sequence;", "writer.Write(snapshot.Sequence);",
                            string.Empty, codecFile, codecFile, string.Empty),
                        Rule("CampaignRevision", StateOwnershipKind.SessionRuntime,
                            StateFieldLane.Envelope, true,
                            StateFieldDisposition.ConsumeAsFraming,
                            StateFieldAnchor.None, string.Empty,
                            "CampaignRevision = campaignRevision;",
                            "writer.Write(snapshot.CampaignRevision);", string.Empty,
                            codecFile, codecFile, string.Empty),
                        Rule("CampaignBodyCapacity", StateOwnershipKind.Campaign,
                            StateFieldLane.SharedCampaign, true,
                            StateFieldDisposition.InstallAuthoritative,
                            StateFieldAnchor.RecordMember, "CampaignBodyCapacity",
                            "CampaignBodyCapacity = campaignBodyCapacity;",
                            "writer.Write(snapshot.CampaignBodyCapacity);",
                            "TryInstallCampaignBodyCapacityProjection",
                            codecFile, codecFile,
                            "Multiplayer/Players/PersonalBuffState.cs"),
                        Rule("values", StateOwnershipKind.ContextualSplit,
                            StateFieldLane.SharedCampaign, true,
                            StateFieldDisposition.RecurseIntoChildren,
                            StateFieldAnchor.None, string.Empty,
                            "values = sourceValues == null",
                            "writer.Write(values[index].Value);",
                            string.Empty,
                            codecFile, codecFile, string.Empty))
                }
            };
        }

        private static void AddPayloads(
            List<PayloadDefinition> definitions,
            params PayloadDefinition[][] groups)
        {
            for (int i = 0; i < groups.Length; i++)
            {
                PayloadDefinition[] group = groups[i];
                if (group == null)
                    continue;
                for (int j = 0; j < group.Length; j++)
                {
                    if (group[j] != null)
                        definitions.Add(group[j]);
                }
            }
        }
    }
}
