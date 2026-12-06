using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// The durable owner of a state value. ContextualSplit is reserved for mixed
    /// roots whose children must be classified independently.
    /// </summary>
    public enum StateOwnershipKind
    {
        Campaign,
        Character,
        SessionRuntime,
        LocalConfiguration,
        Derived,
        ContextualSplit,
        Unclassified
    }

    public enum StateMutationRule
    {
        // Any admitted player may propose the operation; the host validates and
        // orders its shared-campaign effect.
        CampaignValidatedAnyPlayer,
        // The authenticated acting Steam ID selects the character record. This
        // never authorizes an arbitrary client-supplied field replacement.
        AuthenticatedSteamIdCharacterOperation,
        SessionScoped,
        LocalOnly,
        RecomputeOnly,
        ClassifyChildren,
        Reject,
        // World scheduler/simulation bookkeeping. A player's action may trigger
        // an authoritative world operation, but a peer scalar snapshot is never
        // proof that the shared NPC transition actually happened.
        CampaignHostSimulation
    }

    public enum StatePersistenceRule
    {
        CampaignCheckpoint,
        CharacterRecord,
        NotPersisted,
        LocalConfigurationStore,
        Recompute,
        ClassifyChildren,
        Reject
    }

    public enum StateBaselineRule
    {
        CampaignCheckpoint,
        CharacterRecord,
        SessionCheckpoint,
        KeepLocal,
        Recompute,
        ClassifyChildren,
        Reject
    }

    public enum StateMergeRule
    {
        CampaignRevision,
        MonotonicMaximum,
        CharacterRevision,
        SessionSequence,
        KeepLocal,
        Recompute,
        ClassifyChildren,
        Reject
    }

    public enum StateLateJoinRule
    {
        InstallCampaignCheckpoint,
        InstallCharacterRecord,
        InstallSessionCheckpoint,
        KeepLocal,
        Recompute,
        ClassifyChildren,
        Reject
    }

    public enum StateMergeDecision
    {
        Reject,
        KeepCurrent,
        ApplyIncoming
    }

    public enum StateRebaseDecision
    {
        Reject,
        NoPendingMutation,
        AlreadyAtDesiredValue,
        ReapplyDesiredValue,
        HostWinsConflict
    }

    public enum StateMergeContext
    {
        AuthoritativeCampaignCheckpoint,
        RevisionMatchedPeerMutation,
        UnrevisionedPeerMutation
    }

    public enum OnlineCampaignLoadRule
    {
        RejectUntilAuthenticatedGenerationBarrier,
        AuthenticatedGenerationBarrier
    }

    /// <summary>
    /// One complete, machine-readable policy decision for a state field.
    /// Instances are immutable and shared by all classifications of the same
    /// ownership kind.
    /// </summary>
    public sealed class StateOwnershipRule
    {
        internal StateOwnershipRule(
            string id,
            StateOwnershipKind ownership,
            StateMutationRule mutation,
            StatePersistenceRule persistence,
            StateBaselineRule baseline,
            StateMergeRule merge,
            StateLateJoinRule lateJoin)
        {
            Id = id;
            Ownership = ownership;
            Mutation = mutation;
            Persistence = persistence;
            Baseline = baseline;
            Merge = merge;
            LateJoin = lateJoin;
        }

        public string Id { get; }
        public StateOwnershipKind Ownership { get; }
        public StateMutationRule Mutation { get; }
        public StatePersistenceRule Persistence { get; }
        public StateBaselineRule Baseline { get; }
        public StateMergeRule Merge { get; }
        public StateLateJoinRule LateJoin { get; }
        public bool IsClassified => Ownership != StateOwnershipKind.Unclassified;
    }

    public enum StateOwnershipSurface
    {
        PlayerRootField,
        PlayerGameResParameter,
        BuffDefinitionResourceAtom,
        ItemField,
        PlayerGameResOverlayComposition,
        CampaignSaveField,
        WeatherSnapshotField,
        StateBaselineEnvelope,
        TimeSyncClockField,
        PlayerMovementField,
        FishingPresentationField,
        WorldEntryLoadAttemptField,
        WorldEntryReadyFrameField,
        WorldEntryBarrierFrameField,
        RunningGameJoinRequestFrameField,
        RunningGameJoinResponseField,
        RunningGameJoinCancelField,
        WorldParticipantRosterField,
        ManualSaveActivityField,
        CharacterCosmeticsField,
        CombatSyncFrameField,
        WgoDestroyFrameField,
        SpawnSyncFrameField,
        TechSyncEventFrameField,
        CampaignBodyCapacityIntentField,
        FishingSyncFrameField,
        WgoTransformFrameField,
        WeatherSyncFrameField,
        WgoStateSyncFrameField,
        DlcSyncFrameField,
        WorkerSyncFrameField,
        StoryItemRecordFrameField,
        SleepSyncFrameField,
        InteractionZeroHpFrameField,
        PlayerIdentificationColorFrameField,
        IntroSkipStateFrameField,
        SkipIntroFrameField,
        NpcInteractionFrameField,
        NpcInteractionCompleteFrameField,
        DialogueFrameField,
        FishingRecipeUnlockField,
        RefugeeCampSnapshotField,
        TavernEngineSnapshotField,
        CraftSnapshotField,
        CraftMessageField,
        CraftOperationField,
        ZoneNavSnapshotField,
        ZoneNavMessageField,
        ZoneNavEventField,
        PlayerTradeWireHeaderField,
        PlayerTradeReadinessField,
        TechnologySnapshotField,
        WorkerRegistryField,
        QuestSnapshotField,
        DungeonSnapshotField,
        PlayerTradeBodyField,
        InventorySnapshotField,
        InventoryOperationV3Field,
        /// <summary>
        /// Owner: the current lobby host, which publishes the save list and its selection, the checkpoint
        /// transfer, the multiplayer save round, the joiner profile commit and the native bootstrap enrollment.
        /// Meaning: a receiver adopts one of these payloads only from the exact host it is bound to. A member's
        /// frame is either a request the host answers (save list request, multiplayer save request), or an
        /// enrollment reply the host admits only for its own exact attempt. No member frame publishes campaign
        /// or profile state. Reasoning: each lane either carries a host-authored save, checkpoint or profile,
        /// or asks the host for one.
        /// </summary>
        HostSaveTransferField,
        /// <summary>
        /// Owner: the cutscene authority recorded by the session, meaning the peer whose selected, pending or
        /// retained cutscene session (its SenderID) or current observed record is the only peer that may drive
        /// the local character's cutscene sync, completion, camera and walk frames. Meaning: only that peer's
        /// admitted frames create or extend the session; a frame from any other peer changes no session, lease
        /// or movement. Reasoning: the cutscene lanes act on one character at a time, so the recorded session
        /// is the authority, not the lobby membership alone.
        /// </summary>
        CutsceneSessionField,
        /// <summary>
        /// Owner: the host, as the canonical decider of debug effects. The state a debug effect changes is the
        /// character of the peer that receives the grant (the named target), and the host changes only its own
        /// character, when it is the target. Meaning: a request is admitted only from an authenticated, admitted
        /// member while the host's cheat setting is on, and the target must be a current member; a grant is
        /// applied only from the exact current lobby host; a result is shown in chat only. Reasoning: /give and
        /// /kill change one character's state, so the host decides and only the receiving character may change.
        /// </summary>
        DebugCommandField,
        /// <summary>
        /// Owner: the host, as the decider of a host-command request. The frame carries a member's request
        /// (opcode 130) and the host's result (opcode 131). Meaning: until a receiver is wired, both opcodes
        /// are refused before decoding and change no state; the handler that decides a request is a later slice.
        /// </summary>
        HostCommandFrameField,
        // Added by slice d-save1a. Last, so every existing surface keeps its numeric value.
        CampaignRecordFields,
        // Added by slice P2B-S11. Last, so every existing surface keeps its numeric value.
        /// <summary>
        /// Owner: this peer's own lobby session as it stands now, meaning the exact current lobby owner for
        /// host-directed control (game start, kick), the lookup, ping or join request this peer has
        /// outstanding for a reply, and the validated lobby member for keepalive probes and cosmetics
        /// requests. Meaning: no frame of these lanes writes campaign or character state. A frame moves only
        /// this peer's own connection, lobby or screen state, or makes it send its own answer to the sender,
        /// and is acted on only when it comes from the exact sender, or answers the exact request, that the
        /// lane's row names. Reasoning: these frames drive membership, start, keepalive and display, so the
        /// judge is the session fact the receiver already holds, not an owner of a saved field.
        /// </summary>
        SessionControlField,
    }

    /// <summary>
    /// How a locally derived overlay combines with the persistent base value of a
    /// mixed player GameRes scalar. `WorldGameObject.GetParam` adds the
    /// zone-totem overlay for an ordinary read and multiplies it when the caller
    /// passes a default of exactly one, so the operator is a property of the
    /// scalar's read sites, not of the scalar's name.
    /// </summary>
    public enum StateOverlayOperator
    {
        Additive,
        Multiplicative
    }

    /// <summary>
    /// The production entry point that reconciles a mixed scalar's campaign base
    /// with its locally derived overlay. `None` means no such entry point exists,
    /// so no lane may write that scalar's campaign base: a whole-value snapshot
    /// would overwrite the local overlay.
    /// </summary>
    public enum StateOverlayReconciliation
    {
        None,
        CampaignBodyCapacityMinimum,
        CampaignPerkComposition
    }

    /// <summary>
    /// Where a mixed player GameRes scalar's persistent campaign base comes from.
    /// `None` means the scalar has no campaign base at all: its full value is the
    /// locally derived overlay plus the owner residual, and no campaign lane may
    /// write a nonzero base for it.
    /// </summary>
    public enum StateCampaignBaseSource
    {
        None,
        CampaignBodyCapacity,
        CampaignPerkMembership
    }

    /// <summary>
    /// One mixed player GameRes scalar's declared composition. The campaign base
    /// is the value the campaign lane may checkpoint; the overlay is recomputed
    /// locally from the acting character's state and is never replicated.
    /// </summary>
    public sealed class PlayerGameResOverlayComposition
    {
        internal PlayerGameResOverlayComposition(
            string key,
            StateOverlayOperator overlayOperator,
            StateCampaignBaseSource campaignBaseSource,
            StateOverlayReconciliation reconciliation,
            string entryPoint,
            string compositionEntryPoint,
            string evidence)
        {
            Key = key;
            OverlayOperator = overlayOperator;
            CampaignBaseSource = campaignBaseSource;
            Reconciliation = reconciliation;
            EntryPoint = entryPoint ?? string.Empty;
            CompositionEntryPoint = compositionEntryPoint ?? string.Empty;
            Evidence = evidence ?? string.Empty;
        }

        public string Key { get; }
        public StateOverlayOperator OverlayOperator { get; }

        /// <summary>
        /// The persistent campaign component of this scalar, or `None` when the
        /// scalar has no campaign component at all.
        /// </summary>
        public StateCampaignBaseSource CampaignBaseSource { get; }

        public StateOverlayReconciliation Reconciliation { get; }

        /// <summary>
        /// The exact production symbol that installs a campaign base without
        /// replacing the local overlay, or empty when none exists.
        /// </summary>
        public string EntryPoint { get; }

        /// <summary>
        /// The exact typed composition symbol every mixed scalar uses to combine
        /// its campaign base, owner residual and local overlay. Naming this symbol
        /// is not authority to install a campaign base; see <see cref="EntryPoint"/>.
        /// </summary>
        public string CompositionEntryPoint { get; }

        /// <summary>
        /// The audited native read site that fixes the overlay operator.
        /// </summary>
        public string Evidence { get; }

        public bool IsReconciled
        {
            get { return Reconciliation != StateOverlayReconciliation.None; }
        }
    }

    /// <summary>
    /// The durable root from which an Item receives its ownership. A session
    /// projection is a reduced, transient copy used to animate or contextualize a
    /// remote actor; it is never the persistence source for that actor's item.
    /// </summary>
    public enum ItemOwnershipContext
    {
        Unspecified,
        CampaignWorldState,
        SteamIdCharacterState,
        SessionActorProjection
    }

    /// <summary>
    /// Information supplied to the optional fail-closed diagnostic hook.
    /// </summary>
    public sealed class StateOwnershipDiagnostic
    {
        internal StateOwnershipDiagnostic(
            StateOwnershipSurface surface,
            string key,
            string normalizedKey,
            StateOwnershipRule rule)
        {
            Surface = surface;
            Key = key ?? string.Empty;
            NormalizedKey = normalizedKey;
            Rule = rule;
        }

        public StateOwnershipSurface Surface { get; }
        public string Key { get; }
        public string NormalizedKey { get; }
        public StateOwnershipRule Rule { get; }
    }

    /// <summary>
    /// A dependency-free key/value carrier used to normalize a mixed GameRes
    /// before it crosses the campaign wire boundary.
    /// </summary>
    public struct StateOwnershipValue
    {
        public StateOwnershipValue(string key, float value)
        {
            Key = key;
            Value = value;
        }

        public string Key { get; }
        public float Value { get; }
    }

    /// <summary>
    /// One audited buff definition whose periodic SmartExpression is allowed to
    /// mutate a character-owned current stat. The expression is intentionally
    /// stored verbatim so definition drift fails closed.
    /// </summary>
    public struct BuffTickScriptPolicyEntry
    {
        public BuffTickScriptPolicyEntry(string buffId, string expression)
        {
            BuffId = buffId;
            Expression = expression;
        }

        public string BuffId { get; }
        public string Expression { get; }
    }

    public enum StateValueDomainKind
    {
        BooleanFlag,
        SignedFlag,
        IntegerCounter,
        IntegerEnumeration,
        RelationshipScore,
        FiniteRange,
        FiniteEnumeration
    }

    /// <summary>
    /// Machine-readable value constraints attached to a campaign parameter.
    /// Ownership answers where a value lives; this domain answers which values
    /// are valid enough to persist or merge.
    /// </summary>
    public sealed class StateValueDomain
    {
        private readonly float[] allowedValues;

        internal StateValueDomain(
            StateValueDomainKind kind,
            float minimum,
            float maximum,
            float[] allowedValues)
        {
            Kind = kind;
            Minimum = minimum;
            Maximum = maximum;
            this.allowedValues = allowedValues == null
                ? new float[0]
                : (float[])allowedValues.Clone();
        }

        public StateValueDomainKind Kind { get; }
        public float Minimum { get; }
        public float Maximum { get; }
        public bool RequiresInteger =>
            Kind != StateValueDomainKind.FiniteRange &&
            Kind != StateValueDomainKind.FiniteEnumeration;
        public float[] AllowedValues => (float[])allowedValues.Clone();

        public bool IsValid(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) ||
                value < Minimum || value > Maximum ||
                (RequiresInteger && value != (float)Math.Truncate(value)))
            {
                return false;
            }

            if (allowedValues.Length == 0)
                return true;
            for (int i = 0; i < allowedValues.Length; i++)
            {
                if (value == allowedValues[i])
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Dependency-free catalog input used to register an exact campaign key and
    /// its value domain as one atomic policy declaration.
    /// </summary>
    public struct StateValueDomainDefinition
    {
        private readonly float[] allowedValues;

        public StateValueDomainDefinition(
            string key,
            StateValueDomainKind kind,
            float minimum,
            float maximum,
            float[] allowedValues = null)
        {
            Key = key;
            Kind = kind;
            Minimum = minimum;
            Maximum = maximum;
            this.allowedValues = allowedValues == null
                ? new float[0]
                : (float[])allowedValues.Clone();
        }

        public string Key { get; }
        public StateValueDomainKind Kind { get; }
        public float Minimum { get; }
        public float Maximum { get; }
        public float[] AllowedValues => (float[])allowedValues.Clone();
    }

    /// <summary>
    /// Dependency-free ownership policy for state currently rooted on the
    /// player Item/GameRes structures. Unknown state is rejected and reported;
    /// it is never assumed to be campaign state.
    /// </summary>
    public static class StateOwnershipPolicy
    {
        private sealed class CataloguedCampaignParameter
        {
            public string CanonicalKey;
            public StateValueDomain Domain;
        }

        public const string RelationshipParameterPrefix = "_rel_";
        public const string ItemCooldownParameterPrefix = "_cooldown_";
        public const string TutorialShownParameterPrefix = "tut_shown_";
        public const string BuffParameterPrefix = "buff_";
        public const int MaxUnclassifiedDiagnostics = 128;
        public const int MaxDiagnosticKeyLength = 96;
        public const int MaxReplicatedKeyLength = 128;
        public const int MaxCataloguedPersonalGrantReceiptParameterKeys = 512;

        private const string EmptyDiagnosticKey = "<empty>";
        private const string PersonalGrantReceiptParameterPrefix =
            "gykmp_story_grant_";
        private static readonly object Sync = new object();

        private static readonly StateOwnershipRule CampaignOwnershipRule =
            new StateOwnershipRule(
                "campaign",
                StateOwnershipKind.Campaign,
                StateMutationRule.CampaignValidatedAnyPlayer,
                StatePersistenceRule.CampaignCheckpoint,
                StateBaselineRule.CampaignCheckpoint,
                StateMergeRule.CampaignRevision,
                StateLateJoinRule.InstallCampaignCheckpoint);

        private static readonly StateOwnershipRule CharacterOwnershipRule =
            new StateOwnershipRule(
                "character",
                StateOwnershipKind.Character,
                StateMutationRule.AuthenticatedSteamIdCharacterOperation,
                StatePersistenceRule.CharacterRecord,
                StateBaselineRule.CharacterRecord,
                StateMergeRule.CharacterRevision,
                StateLateJoinRule.InstallCharacterRecord);

        private static readonly StateOwnershipRule CampaignHostSimulationRule =
            new StateOwnershipRule(
                "campaign_host_simulation",
                StateOwnershipKind.Campaign,
                StateMutationRule.CampaignHostSimulation,
                StatePersistenceRule.CampaignCheckpoint,
                StateBaselineRule.CampaignCheckpoint,
                StateMergeRule.CampaignRevision,
                StateLateJoinRule.InstallCampaignCheckpoint);

        private static readonly StateOwnershipRule CampaignRelationshipOwnershipRule =
            new StateOwnershipRule(
                "campaign_relationship",
                StateOwnershipKind.Campaign,
                StateMutationRule.CampaignValidatedAnyPlayer,
                StatePersistenceRule.CampaignCheckpoint,
                StateBaselineRule.CampaignCheckpoint,
                StateMergeRule.MonotonicMaximum,
                StateLateJoinRule.InstallCampaignCheckpoint);

        private static readonly StateOwnershipRule SessionRuntimeOwnershipRule =
            new StateOwnershipRule(
                "session_runtime",
                StateOwnershipKind.SessionRuntime,
                StateMutationRule.SessionScoped,
                StatePersistenceRule.NotPersisted,
                StateBaselineRule.SessionCheckpoint,
                StateMergeRule.SessionSequence,
                StateLateJoinRule.InstallSessionCheckpoint);

        private static readonly StateOwnershipRule LocalConfigurationOwnershipRule =
            new StateOwnershipRule(
                "local_configuration",
                StateOwnershipKind.LocalConfiguration,
                StateMutationRule.LocalOnly,
                StatePersistenceRule.LocalConfigurationStore,
                StateBaselineRule.KeepLocal,
                StateMergeRule.KeepLocal,
                StateLateJoinRule.KeepLocal);

        private static readonly StateOwnershipRule LocalSessionRuntimeRule =
            new StateOwnershipRule(
                "local_session_runtime",
                StateOwnershipKind.SessionRuntime,
                StateMutationRule.LocalOnly,
                StatePersistenceRule.NotPersisted,
                StateBaselineRule.Recompute,
                StateMergeRule.KeepLocal,
                StateLateJoinRule.Recompute);

        private static readonly StateOwnershipRule DerivedOwnershipRule =
            new StateOwnershipRule(
                "derived",
                StateOwnershipKind.Derived,
                StateMutationRule.RecomputeOnly,
                StatePersistenceRule.Recompute,
                StateBaselineRule.Recompute,
                StateMergeRule.Recompute,
                StateLateJoinRule.Recompute);

        private static readonly StateOwnershipRule ContextualSplitOwnershipRule =
            new StateOwnershipRule(
                "contextual_split",
                StateOwnershipKind.ContextualSplit,
                StateMutationRule.ClassifyChildren,
                StatePersistenceRule.ClassifyChildren,
                StateBaselineRule.ClassifyChildren,
                StateMergeRule.ClassifyChildren,
                StateLateJoinRule.ClassifyChildren);

        private static readonly StateOwnershipRule UnclassifiedOwnershipRule =
            new StateOwnershipRule(
                "unclassified",
                StateOwnershipKind.Unclassified,
                StateMutationRule.Reject,
                StatePersistenceRule.Reject,
                StateBaselineRule.Reject,
                StateMergeRule.Reject,
                StateLateJoinRule.Reject);

        private static readonly string[] KnownCampaignGameResParameterKeys =
        {
            // Exact player-GameRes keys proved by the installed base-game/DLC
            // balance and flow assets. Do not add a naming family here merely
            // because a key looks like story state: unknown keys must fail closed.
            "before_talk_with_donkey",
            "church_level",
            "confession_probability",
            "craft_tut",
            "cur_bodies_count",
            "cur_key_char",
            "cur_refugee_happiness",
            "dig_graved_skull",
            "do_remove_rednecks",
            "do_spawn_rednecks",
            "donkey_coming_chance",
            "donkey_on_scene",
            "donkeys",
            "dungeon_unlocked_11",
            // npc_donkey.dat: a Flow_SetPlayerParam node writes this key with Value 1.0 (the Donkey graph).
            "ev_s_s1_dropped_euric",
            "ghost_comes_2_home_after_1st_burial",
            "go_to_mortuary_after_skull",
            "go_to_talk_with_donkey_first_time",
            "gone_out_from_house",
            "goto_tavern",
            "has_witchers_eye",
            "in_morgue",
            "key_to_cellar",
            "memory_potion_boot_use_count",
            "memory_potion_jaw_use_count",
            "memory_potion_mode",
            "met_bishop",
            "met_donkey",
            "not_available_throw_body",
            "p_axeman",
            "p_beekeeper2",
            "p_big_guy",
            "p_blacksmith",
            "p_butcher",
            "p_cardinal",
            "p_collector",
            "p_cultist",
            "p_doctor",
            "p_eloquence",
            "p_engineer",
            "p_farmer",
            "p_fireman",
            "p_good_writer",
            "p_industriousness",
            "p_jevelery",
            "p_journalist",
            "p_mason",
            "p_master_potter",
            "p_miner",
            "p_naturalist",
            "p_persistence",
            "p_preacher",
            "p_scientist",
            "p_sword_master",
            "p_t_bee",
            "p_t_beeswax",
            "p_t_butterfly",
            "p_t_diamond",
            "p_t_emerald",
            "p_t_gold_ore",
            "p_t_lifestone",
            "p_t_maggot",
            "p_t_marble_gold",
            "p_t_moth",
            "p_t_obsidian",
            "p_t_old_books",
            // The installed Pyrite perk reads p_t_pyrite but writes the
            // misspelled p_t_pirit. Keep both exact keys classified, without
            // silently aliasing them and changing vanilla behavior.
            "p_t_pirit",
            "p_t_pyrite",
            "p_t_sand_improve",
            "p_t_silver_ore",
            "p_t_sulfur",
            "p_wine_master",
            "p_woodworker",
            "p_writer",
            "prayed_this_week",
            "rednecks_spawned",
            "skull_digged",
            "skull_talk_autopsi",
            "skull_talk_body",
            "skull_wait_in_cemetery",
            "sword_has_fixed",
            "take_tools_from_grave_chest",
            "test_tavern",
            "tools_from_grave_chest_taken",
            "tp_from_morgue_only_with_body",
            "tp_to_morgue_locked",
            "waiting_for_first_bureal",
            "was_in_tavern",
            "witch_hill_is_closed",

            // The remaining base-game/DLC keys named as literals by the installed
            // world flow scripts. `scripts/audit-player-gameres-inventory.py`
            // reproduces this list from the raw assets and fails the release gate
            // if the assets name a player parameter that no lane declares. Every
            // entry below was named by a serialized `Flow_SetPlayerParam`,
            // `Flow_AddPlayerParam`, `Flow_GetPlayerParam`, `Flow_GetPlayerParamInt`,
            // `Flow_PlayerFlag` or `Flow_PlayerParamCompare*` node input port.
            //
            // These keys have observed 0/1 setter defaults, not proved 0/1
            // domains: connected inputs, relative operations and native writers
            // may supply other values (including live zone quality).
            "about_old_keepers_unlocked",
            "actor_is_waiting_at_the_sea",
            "add_body_max",
            "add_body_min",
            "add_witcher_eye_in_trailer",
            "appear_hunchback",
            "body_in_grave",
            "camp_is_live",
            "cultist_quest_on",
            "do_despawn_refugees",
            "ev_s37_initial",
            "ev_s37_task_1_complete",
            "ev_s37_task_2_complete",
            "ev_s37_task_3_complete",
            "ev_s37_task_4_complete",
            "ev_s37_task_5_complete",
            "ev_s37_task_6_complete",
            "ev_s37_task_7_complete",
            "ev_s37_task_8_complete",
            "ev_s37_task_9_complete",
            "ev_s_s17_finished",
            "ev_s_s27_finished",
            "first_autopsi",
            "fixed_morgue_throw",
            "for_trailer",
            "ghost_not_talk_after_2nd_church_upgr",
            "huray_finished",
            "inquisitor_waits_under_mountains",
            "is_ev_d6_completed",
            "is_first_letter_red_once",
            "is_need_activate_s61_part_2",
            "is_need_drop_note_after_semon",
            "is_note_from_unknown_1_red_once",
            "is_note_from_unknown_2_red_once",
            "is_note_from_unknown_3_red_once",
            "is_second_letter_red_once",
            "is_third_letter_red_once",
            "is_zone_ev_s55_2_active",
            "its_time_build_tavern",
            "last_priest",
            "morgue_hatch_open",
            "need_sleep",
            "need_to_remove_guards",
            "normal_sleep",
            "not_first_time_in_camp",
            "on_back_to_snake_after_ritual",
            "on_the_way_now",
            "on_witch_burning",
            "plague_started",
            "player_death_after_cultist_ritual",
            "player_saw_9cs",
            "poop",
            "refugees_spawned",
            "s44_triggered",
            "s_ev_4_2_for_generic_event_sent",
            "saw_vineyard",
            "scroll_sold_2",
            "take_wood",
            "tavern_upgraded",
            "thrown_bodies",
            "unlocked_mountain_fort",
            "wathced_1cs_at_least_once",
            "wood_in_pylon",

            // Observed db_witch literals include 1 and 2; that is not proof
            // that every producer is bounded by two.
            "db_witch",

            // These 25 are read by world flow scripts but no absolute producer
            // literal for them exists in the audited corpus; their writers are
            // the runtime WGO resource vectors that the asset audit reports as
            // `dynamic_producers`. Declaring the lane is what the corpus proves;
            // their value domain stays magnitude-only rather than invented.
            "alcofest_count",
            "are_cory_and_tress_bro",
            "break_barrel",
            "demo_enter",
            "ev_28_golem_killed_count",
            "ev_s37_fails",
            "event_city_2_2_count",
            "event_city_2_3_count",
            "event_city_2_fin_count",
            "garden_deal",
            "hives_build_count",
            "key_to_storage",
            "met_witch",
            "put_wood_to_witch_pylon",
            "rat_race_count",
            "refugee_camp_roll_paused",
            "refugee_roll_paused",
            "refugee_tanner_4_1_start_count",
            "refugee_tents_build",
            "sell_scroll_to_episcop_2",
            "sharmel_song_count",
            "stand_up_count",
            "stand_ups_done",
            "thrown_zombies",
            "weather"
        };

        /// <summary>
        /// The repository's existing magnitude bound for a value whose exact
        /// range is not proved by any audited producer. It rejects NaN, infinity
        /// and implausible magnitudes without claiming a tighter domain than the
        /// corpus supports.
        /// </summary>
        private const float ObservedMagnitudeBound = 1000000000f;

        private static readonly string[] DedicatedPlayerGameResScalarKeys =
        {
            "durability",
            "hp",
            "money",
            "progress"
        };

        /// <summary>
        /// Exact raw player GameRes keys observed in the downloaded co-op save
        /// and its available backups on 2026-08-30. This is an evidence corpus,
        /// not a claim that every possible late-game save uses only these keys.
        /// Preflight still requires a non-ambiguous ownership classification.
        /// </summary>
        private static readonly string[]
            AuditedDownloadedSaveGameResParameterKeys =
        {
            "_envy",
            "_glut",
            "_lust",
            "_pride",
            "_rel_crafting_skull_3",
            "_sloth",
            "_wrath",
            "before_talk_with_donkey",
            "church_level",
            "church_qual",
            "church_quality",
            "confession_probability",
            "craft_tut",
            "cur_bodies_count",
            "cur_key_char",
            "dig_graved_skull",
            "do_not_show_wgo_qualities",
            "do_remove_rednecks",
            "do_spawn_rednecks",
            "donkey_coming_chance",
            "donkey_on_scene",
            "donkeys",
            "durability",
            "energy",
            "g",
            "ghost_comes_2_home_after_1st_burial",
            "go_to_mortuary_after_skull",
            "go_to_talk_with_donkey_first_time",
            "gone_out_from_house",
            "goto_tavern",
            "graveyard_qual",
            "graveyard_quality",
            "hp",
            "in_morgue",
            "in_tavern",
            "in_tutorial",
            "inventory_size",
            "key_to_cellar",
            "lock_tp",
            "lock_tp_param",
            "met_bishop",
            "met_donkey",
            "money",
            "not_available_throw_body",
            "prayed_this_week",
            "progress",
            "rednecks_spawned",
            "sanity",
            "skull_digged",
            "skull_talk_autopsi",
            "skull_talk_body",
            "skull_wait_in_cemetery",
            "speed",
            "take_tools_from_grave_chest",
            "temp_morgue_zone",
            "test_tavern",
            "tiredness",
            "tp_from_morgue_only_with_body",
            "tp_to_morgue_locked",
            "tut_build_wndw_not_shown",
            "tut_shown_tut_1",
            "tut_shown_tut_hud_right",
            "tut_shown_tut_pickup",
            "tut_shown_tut_tech",
            "waiting_for_first_bureal",
            "was_in_tavern",
            "witch_hill_is_closed"
        };

        private static readonly string[] KnownPersonalGameResParameterKeys =
        {
            "_envy",
            "_glut",
            "_greed",
            "_lust",
            "_pride",
            "_b",
            "_g",
            "_r",
            "_sloth",
            "_wrath",
            "b",
            "coop_shared_gerry_shovel",
            "deaths_count",
            "durability",
            "energy",
            // The first actress song (`first_actress_song`) sets this on the
            // acting player's own record through `Flow_GetPlayer` and
            // `Flow_SetWGOParam`; user decision 9 (2026-11-13) makes it
            // character-scoped.
            "first_meet_actress",
            "g",
            "gratitude_points",
            "hp",
            "inventory_size",
            // The bank-check inspection flow records this on the acting profile;
            // only its recipe unlock is a shared campaign outcome.
            "is_use_bank_check_once",
            "money",
            "progress",
            "r",
            "sanity",
            "sleep_bed_number",
            "tired",
            "tiredness",
            "v"
        };

        private static readonly string[]
            KnownLocalConfigurationGameResParameterKeys =
        {
            "do_not_show_wgo_qualities",
            "show_q_bparts",
            "tut_build_wndw_not_shown"
        };

        private static readonly string[]
            KnownContextualSplitGameResParameterKeys =
        {
            "add_armor",
            "add_damage",
            "axe_energy_k_add",
            "body_max",
            "food_multiplier",
            "increase_gp_gain",
            "increase_sin_shard_drop",
            "pickaxe_energy_k_add"
        };

        /// <summary>
        /// The one typed composition path shared by every mixed scalar. It combines
        /// the campaign base, the owner residual and the local overlay in the
        /// audited float order. Naming it is not authority to install a campaign
        /// base for a scalar whose <see cref="StateCampaignBaseSource"/> is None.
        /// </summary>
        private const string MixedStatCompositionEntryPoint =
            "MixedCharacterStatComposition.TryCompose";

        /// <summary>
        /// Every mixed player GameRes scalar's campaign-base/overlay composition.
        /// A contextual-split key without an entry here is an inventory gap: the
        /// policy cannot say which part is campaign state, so the scalar must not
        /// be checkpointed at all. Every declaration also names the shared typed
        /// composition path and the exact source of its campaign base.
        ///
        /// Every listed key is read additively. `SmartExpression.Ppar` and every
        /// native consumer above pass a default of zero, and
        /// `WorldGameObject.GetParam` only multiplies when the caller passes a
        /// default of exactly one. No audited read site for these keys does.
        /// </summary>
        private static readonly PlayerGameResOverlayComposition[]
            KnownPlayerGameResOverlayCompositions =
        {
            new PlayerGameResOverlayComposition(
                "add_armor",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.CampaignPerkMembership,
                StateOverlayReconciliation.CampaignPerkComposition,
                "PerkBonusProjection.TryApplyRuntimePerkUnlock",
                MixedStatCompositionEntryPoint,
                "HPActionComponent subtracts wgo.GetParam(\"add_armor\", 0f); " +
                "the campaign base is perk membership"),
            new PlayerGameResOverlayComposition(
                "add_damage",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.CampaignPerkMembership,
                StateOverlayReconciliation.CampaignPerkComposition,
                "PerkBonusProjection.TryApplyRuntimePerkUnlock",
                MixedStatCompositionEntryPoint,
                "WorldGameObject.GetCalculatedParam reads GetParam(\"add_damage\", 0f); " +
                "the campaign base is perk membership"),
            new PlayerGameResOverlayComposition(
                "axe_energy_k_add",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.None,
                StateOverlayReconciliation.None,
                string.Empty,
                MixedStatCompositionEntryPoint,
                "read only through Ppar, which passes 0f; no campaign base"),
            new PlayerGameResOverlayComposition(
                "body_max",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.CampaignBodyCapacity,
                StateOverlayReconciliation.CampaignBodyCapacityMinimum,
                "PersonalBuffState.TryEnsureCampaignBodyCapacityMinimum",
                MixedStatCompositionEntryPoint,
                "GameSave migration reads GetParam(\"body_max\", 0f); " +
                "the campaign base is body capacity"),
            new PlayerGameResOverlayComposition(
                "food_multiplier",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.None,
                StateOverlayReconciliation.None,
                string.Empty,
                MixedStatCompositionEntryPoint,
                "game_data.dat snack definitions read 11*Ppar(\"food_multiplier\"); " +
                "no campaign base"),
            new PlayerGameResOverlayComposition(
                "increase_gp_gain",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.None,
                StateOverlayReconciliation.None,
                string.Empty,
                MixedStatCompositionEntryPoint,
                "soul_portal.dat Flow_GetPlayerParam reads GetParam(param, 0f); " +
                "no campaign base"),
            new PlayerGameResOverlayComposition(
                "increase_sin_shard_drop",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.None,
                StateOverlayReconciliation.None,
                string.Empty,
                MixedStatCompositionEntryPoint,
                "SoulHealingWidget GetParamInt reads GetParam(name, 0f); " +
                "no campaign base"),
            new PlayerGameResOverlayComposition(
                "pickaxe_energy_k_add",
                StateOverlayOperator.Additive,
                StateCampaignBaseSource.None,
                StateOverlayReconciliation.None,
                string.Empty,
                MixedStatCompositionEntryPoint,
                "read only through Ppar, which passes 0f; no campaign base")
        };

        private static readonly Dictionary<string, PlayerGameResOverlayComposition>
            PlayerGameResOverlayCompositionByKey =
                CreatePlayerGameResOverlayCompositionIndex();

        private static readonly HashSet<string> ReportedInventoryProblems =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static Action<StateOwnershipDiagnostic> inventoryDiagnosticHook;

        private static readonly string[] KnownBuffDefinitionResourceAtomKeys =
        {
            "add_armor",
            "add_damage",
            "axe_energy_k_add",
            "body_max",
            "buff_beer",
            "buff_cleancut",
            "buff_fish_catch_time_mltplr",
            "buff_longtimer",
            "buff_plant",
            "buff_pulling_fish_mltplr",
            "buff_sins",
            "buff_survay",
            "food_multiplier",
            "increase_gp_gain",
            "increase_sin_shard_drop",
            "pickaxe_energy_k_add",
            "sleep_k_add",
            "speed_buff",
            "tired"
        };

        private static readonly string[] ContainerOwnedItemFieldKeys =
        {
            // These values follow the durable container holding the Item. A bag
            // in a Steam-ID character record is character-owned; the same fields
            // in a shared chest or world drop are campaign-owned.
            "chance_group",
            "common_chance",
            "drop_zone_id",
            "equipped_as",
            "id",
            "inventory",
            "is_unique",
            "linked_id",
            "max_value",
            "min_value",
            "multiquality_items",
            "secondary_inventory",
            "self_chance",
            "sub_name",
            "value"
        };

        private static readonly string[] ContextualItemFieldKeys =
        {
            // Item GameRes atoms require their own exact context/value catalog.
            // A worker id is a campaign foreign key even while the corresponding
            // item is temporarily in a character's custody.
            "_params",
            "worker_unique_id"
        };

        private static readonly string[] SessionActorProjectionItemFieldKeys =
        {
            // A remote carried-item projection needs only identity and presence.
            // Value is normalized by the receiver and is never an inventory count.
            "id",
            "value"
        };

        private static readonly string[] DerivedItemFieldKeys =
        {
            "_cached_drop_zone_id",
            "_cached_world_zone",
            "_cached_zone_dur_k",
            "_definition",
            "_definition_set",
            "_definition_set_id",
            "_serialize_depth",
            "_serialized_data"
        };

        private static readonly BuffTickScriptPolicyEntry[]
            KnownBuffTickScripts =
        {
            new BuffTickScriptPolicyEntry(
                "buff_dlc_refugee_persistence",
                "AddPpar(\"energy\", 1)"),
            new BuffTickScriptPolicyEntry(
                "buff_garlic_poison",
                "DecPpar(\"hp\", 1)"),
            new BuffTickScriptPolicyEntry(
                "buff_pot_berserk_poison",
                "DecPpar(\"hp\", 1)"),
            new BuffTickScriptPolicyEntry(
                "buff_pot_heal_long",
                "AddPpar(\"hp\", 1)"),
            new BuffTickScriptPolicyEntry(
                "buff_tired_tech",
                "DecPpar(\"energy\", 1)"),
            new BuffTickScriptPolicyEntry(
                "poison",
                "DecPpar(\"hp\", 2)"),
            new BuffTickScriptPolicyEntry(
                "poison_2",
                "DecPpar(\"hp\", 2)")
        };

        private static readonly Dictionary<string, StateOwnershipRule>
            PlayerRootFieldRules = CreatePlayerRootFieldRules();

        private static readonly Dictionary<string, StateOwnershipRule>
            CampaignSaveFieldRules = CreateCampaignSaveFieldRules();

        private static readonly Dictionary<string, StateOwnershipRule>
            PlayerGameResParameterRules = CreatePlayerGameResParameterRules();

        private static readonly HashSet<string> BuffDefinitionResourceAtomKeys =
            new HashSet<string>(
                KnownBuffDefinitionResourceAtomKeys,
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ContainerOwnedItemFields =
            new HashSet<string>(
                ContainerOwnedItemFieldKeys,
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ContextualItemFields =
            new HashSet<string>(
                ContextualItemFieldKeys,
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> SessionActorProjectionItemFields =
            new HashSet<string>(
                SessionActorProjectionItemFieldKeys,
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> DerivedItemFields =
            new HashSet<string>(
                DerivedItemFieldKeys,
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ExactItemFieldSpellings =
            CreateExactItemFieldSpellings();

        private static readonly HashSet<string>
            AuditedDownloadedSaveGameResParameterKeySet =
                new HashSet<string>(
                    AuditedDownloadedSaveGameResParameterKeys,
                    StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string>
            ApprovedBuffTickExpressions = CreateApprovedBuffTickExpressions();

        private static readonly Dictionary<string, StateValueDomain>
            KnownCampaignValueDomains = CreateKnownCampaignValueDomains();

        private static readonly StateValueDomain RelationshipValueDomain =
            new StateValueDomain(
                StateValueDomainKind.RelationshipScore,
                0f,
                1000f,
                null);

        private static readonly StateValueDomain PersonalGrantReceiptValueDomain =
            new StateValueDomain(
                StateValueDomainKind.BooleanFlag,
                0f,
                1f,
                null);

        private static readonly Dictionary<string, CataloguedCampaignParameter>
            CataloguedCampaignParameterKeys =
                new Dictionary<string, CataloguedCampaignParameter>(
                    StringComparer.OrdinalIgnoreCase);

        private static readonly Dictionary<string, string>
            CataloguedPersonalGrantReceiptParameterKeys =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> ReportedUnclassifiedKeys =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static Action<StateOwnershipDiagnostic> diagnosticHook;

        public static StateOwnershipRule Campaign => CampaignOwnershipRule;
        public static StateOwnershipRule CampaignRelationship =>
            CampaignRelationshipOwnershipRule;
        public static StateOwnershipRule Character => CharacterOwnershipRule;
        public static StateOwnershipRule SessionRuntime =>
            SessionRuntimeOwnershipRule;
        public static StateOwnershipRule LocalConfiguration =>
            LocalConfigurationOwnershipRule;
        public static StateOwnershipRule Derived => DerivedOwnershipRule;
        public static StateOwnershipRule ContextualSplit =>
            ContextualSplitOwnershipRule;
        public static StateOwnershipRule Unclassified => UnclassifiedOwnershipRule;

        /// <summary>
        /// Replacing the running world is an ownership-generation boundary, not a
        /// local UI action. Until the synchronized load coordinator can authenticate
        /// and acknowledge an exact generation across a frozen roster, it fails closed.
        /// </summary>
        public static OnlineCampaignLoadRule CampaignLoadBoundary =>
            OnlineCampaignLoadRule.RejectUntilAuthenticatedGenerationBarrier;

        public static bool CanReplaceCampaignWhileOnline()
        {
            return CampaignLoadBoundary ==
                   OnlineCampaignLoadRule.AuthenticatedGenerationBarrier;
        }

        /// <summary>
        /// Optional callback invoked once for each unclassified surface/key pair.
        /// Callback exceptions are isolated from classification.
        /// </summary>
        public static Action<StateOwnershipDiagnostic> DiagnosticHook
        {
            get
            {
                lock (Sync)
                    return diagnosticHook;
            }
            set
            {
                lock (Sync)
                    diagnosticHook = value;
            }
        }

        public static StateOwnershipRule GetRule(StateOwnershipKind ownership)
        {
            switch (ownership)
            {
                case StateOwnershipKind.Campaign:
                    return CampaignOwnershipRule;
                case StateOwnershipKind.Character:
                    return CharacterOwnershipRule;
                case StateOwnershipKind.SessionRuntime:
                    return SessionRuntimeOwnershipRule;
                case StateOwnershipKind.LocalConfiguration:
                    return LocalConfigurationOwnershipRule;
                case StateOwnershipKind.Derived:
                    return DerivedOwnershipRule;
                case StateOwnershipKind.ContextualSplit:
                    return ContextualSplitOwnershipRule;
                case StateOwnershipKind.Unclassified:
                default:
                    return UnclassifiedOwnershipRule;
            }
        }

        /// <summary>
        /// Classifies an exact native GameSave member, independently of the
        /// field manifest. This is the vocabulary for the mod's supported save
        /// boundaries, not permission to replace a whole GameSave or a nested
        /// object. Explicitly ignored members and future members are refused.
        /// Unlike player aliases, native member names are never normalized.
        /// </summary>
        public static StateOwnershipRule ClassifyCampaignSaveField(string fieldName)
        {
            StateOwnershipRule rule;
            if (!string.IsNullOrEmpty(fieldName) &&
                CampaignSaveFieldRules.TryGetValue(fieldName, out rule))
            {
                // Native GameSave stores position under a different name from
                // the player root. All six character-valued save members must
                // remain personal in both independent vocabularies.
                if (rule.Ownership != StateOwnershipKind.Character ||
                    ClassifyPlayerRootField(fieldName == "player_position"
                        ? "position" : fieldName).Ownership == StateOwnershipKind.Character)
                {
                    return rule;
                }
            }

            ReportUnclassified(StateOwnershipSurface.CampaignSaveField,
                fieldName, fieldName);
            return UnclassifiedOwnershipRule;
        }

        public static bool TryClassifyCampaignSaveField(
            string fieldName,
            out StateOwnershipRule rule)
        {
            rule = ClassifyCampaignSaveField(fieldName);
            return rule.IsClassified;
        }

        public static string[] GetCampaignSaveFieldKeys()
        {
            var keys = new List<string>(CampaignSaveFieldRules.Keys);
            keys.Sort(StringComparer.Ordinal);
            return keys.ToArray();
        }

        public static StateOwnershipRule ClassifyPlayerRootField(string fieldName)
        {
            string normalized = NormalizeKey(fieldName);
            StateOwnershipRule rule;
            if (!string.IsNullOrEmpty(normalized) &&
                PlayerRootFieldRules.TryGetValue(normalized, out rule))
            {
                return rule;
            }

            ReportUnclassified(
                StateOwnershipSurface.PlayerRootField,
                fieldName,
                normalized);
            return UnclassifiedOwnershipRule;
        }

        public static bool TryClassifyPlayerRootField(
            string fieldName,
            out StateOwnershipRule rule)
        {
            rule = ClassifyPlayerRootField(fieldName);
            return rule.IsClassified;
        }

        /// <summary>
        /// Classifies one concrete Item field at a boundary which has already
        /// proved the item's root context. Unknown fields and durable fields with
        /// an unspecified context fail closed. Mixed fields remain explicitly
        /// split so callers cannot turn a structural JSON check into mutation
        /// authority.
        /// </summary>
        public static StateOwnershipRule ClassifyItemField(
            ItemOwnershipContext context,
            string fieldName)
        {
            string normalized = NormalizeKey(fieldName);
            if (!string.IsNullOrEmpty(normalized))
            {
                if (DerivedItemFields.Contains(normalized))
                    return DerivedOwnershipRule;
                if (context == ItemOwnershipContext.SessionActorProjection)
                {
                    if (SessionActorProjectionItemFields.Contains(normalized))
                        return SessionRuntimeOwnershipRule;

                    ReportUnclassified(
                        StateOwnershipSurface.ItemField,
                        context + ":" + (fieldName ?? string.Empty),
                        context + ":" + normalized);
                    return UnclassifiedOwnershipRule;
                }
                if (ContextualItemFields.Contains(normalized))
                    return ContextualSplitOwnershipRule;
                if (ContainerOwnedItemFields.Contains(normalized))
                {
                    switch (context)
                    {
                        case ItemOwnershipContext.CampaignWorldState:
                            return CampaignOwnershipRule;
                        case ItemOwnershipContext.SteamIdCharacterState:
                            return CharacterOwnershipRule;
                    }
                }
            }

            ReportUnclassified(
                StateOwnershipSurface.ItemField,
                context + ":" + (fieldName ?? string.Empty),
                context + ":" + normalized);
            return UnclassifiedOwnershipRule;
        }

        public static bool TryClassifyItemField(
            ItemOwnershipContext context,
            string fieldName,
            out StateOwnershipRule rule)
        {
            rule = ClassifyItemField(context, fieldName);
            return rule.IsClassified;
        }

        /// <summary>
        /// Network and persistence JSON must use the exact Item field spelling
        /// emitted by Unity. The ordinary classifier remains case-insensitive for
        /// runtime/reflection callers, but a spelling alias on a serialized
        /// boundary fails closed instead of being silently ignored by JsonUtility.
        /// </summary>
        public static bool TryClassifyExactItemField(
            ItemOwnershipContext context,
            string fieldName,
            out StateOwnershipRule rule)
        {
            rule = ClassifyItemField(context, fieldName);
            return rule.IsClassified &&
                   fieldName != null &&
                   ExactItemFieldSpellings.Contains(fieldName);
        }

        public static string[] GetContainerOwnedItemFieldKeys()
        {
            return (string[])ContainerOwnedItemFieldKeys.Clone();
        }

        public static string[] GetContextualItemFieldKeys()
        {
            return (string[])ContextualItemFieldKeys.Clone();
        }

        public static string[] GetSessionActorProjectionItemFieldKeys()
        {
            return (string[])SessionActorProjectionItemFieldKeys.Clone();
        }

        public static string[] GetDerivedItemFieldKeys()
        {
            return (string[])DerivedItemFieldKeys.Clone();
        }

        public static StateOwnershipRule ClassifyPlayerGameResParameter(string key)
        {
            string normalized = NormalizeKey(key);
            StateOwnershipRule rule;
            if (TryClassifyReservedPlayerGameResParameter(normalized, out rule))
            {
                return rule;
            }

            if (!string.IsNullOrEmpty(normalized))
            {
                lock (Sync)
                {
                    if (CataloguedCampaignParameterKeys.ContainsKey(normalized))
                        return CampaignOwnershipRule;
                }
            }

            ReportUnclassified(
                StateOwnershipSurface.PlayerGameResParameter,
                key,
                normalized);
            return UnclassifiedOwnershipRule;
        }

        public static bool TryClassifyPlayerGameResParameter(
            string key,
            out StateOwnershipRule rule)
        {
            rule = ClassifyPlayerGameResParameter(key);
            return rule.IsClassified;
        }

        /// <summary>
        /// Classifies one resource atom contributed by a BuffDefinition. This is
        /// intentionally distinct from classifying the final mixed player GameRes:
        /// a buff contribution is derived from the character-owned active-buff list,
        /// while the same final scalar can also contain a non-buff residual.
        /// </summary>
        public static StateOwnershipRule ClassifyBuffDefinitionResourceAtom(
            string key)
        {
            string normalized = NormalizeKey(key);
            if (!string.IsNullOrEmpty(normalized) &&
                BuffDefinitionResourceAtomKeys.Contains(normalized))
            {
                return DerivedOwnershipRule;
            }

            ReportUnclassified(
                StateOwnershipSurface.BuffDefinitionResourceAtom,
                key,
                normalized);
            return UnclassifiedOwnershipRule;
        }

        public static bool TryClassifyBuffDefinitionResourceAtom(
            string key,
            out StateOwnershipRule rule)
        {
            rule = ClassifyBuffDefinitionResourceAtom(key);
            return rule.IsClassified;
        }

        public static string CanonicalizeBuffDefinitionResourceAtomKey(
            string key)
        {
            string normalized = NormalizeKey(key);
            return BuffDefinitionResourceAtomKeys.Contains(normalized)
                ? normalized.ToLowerInvariant()
                : normalized;
        }

        /// <summary>
        /// Converts the policy's merge rule into a value-level decision. A host
        /// checkpoint or revision-matched peer mutation may replace ordinary
        /// campaign fields. An authoritative checkpoint also replaces relationship
        /// values exactly, while a revision-matched peer may only advance them.
        /// Unrevisioned, character, runtime, derived, unknown, and non-finite
        /// mutations fail closed.
        /// </summary>
        public static StateMergeDecision DecidePlayerGameResMerge(
            string key,
            bool destinationHasKey,
            float currentValue,
            float incomingValue,
            StateMergeContext context)
        {
            StateOwnershipRule rule = ClassifyPlayerGameResParameter(key);
            if (rule.Ownership == StateOwnershipKind.ContextualSplit)
            {
                // A mixed scalar is a campaign base plus a locally derived
                // overlay. Only the reconciled entry point for that exact scalar
                // may write the base, so a whole-value merge or checkpoint is
                // never an acceptable lane for it. This is the boundary that
                // replaced the former broad snapshot fallback.
                return StateMergeDecision.Reject;
            }

            if (rule.Ownership != StateOwnershipKind.Campaign ||
                !IsValidPlayerGameResCampaignValue(key, currentValue) ||
                !IsValidPlayerGameResCampaignValue(key, incomingValue))
            {
                return StateMergeDecision.Reject;
            }

            if (context == StateMergeContext.UnrevisionedPeerMutation)
                return StateMergeDecision.Reject;

            if (rule.Mutation == StateMutationRule.CampaignHostSimulation &&
                context != StateMergeContext.AuthoritativeCampaignCheckpoint)
                return StateMergeDecision.Reject;

            if (rule.Merge == StateMergeRule.MonotonicMaximum &&
                context == StateMergeContext.RevisionMatchedPeerMutation)
            {
                return incomingValue > currentValue
                    ? StateMergeDecision.ApplyIncoming
                    : StateMergeDecision.KeepCurrent;
            }

            if (context == StateMergeContext.AuthoritativeCampaignCheckpoint ||
                context == StateMergeContext.RevisionMatchedPeerMutation)
            {
                return currentValue != incomingValue
                    ? StateMergeDecision.ApplyIncoming
                    : StateMergeDecision.KeepCurrent;
            }

            return StateMergeDecision.Reject;
        }

        public static bool IsFiniteReplicatedValue(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        public static bool TryGetPlayerGameResValueDomain(
            string key,
            out StateValueDomain domain)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                domain = null;
                return false;
            }

            if (normalized.StartsWith(
                    RelationshipParameterPrefix,
                    StringComparison.OrdinalIgnoreCase) &&
                HasBoundedDynamicSuffix(
                    normalized,
                    RelationshipParameterPrefix))
            {
                domain = RelationshipValueDomain;
                return true;
            }

            if (KnownCampaignValueDomains.TryGetValue(normalized, out domain))
                return true;

            lock (Sync)
            {
                if (CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                        normalized))
                {
                    domain = PersonalGrantReceiptValueDomain;
                    return true;
                }

                if (CataloguedCampaignParameterKeys.TryGetValue(
                        normalized,
                        out CataloguedCampaignParameter parameter))
                {
                    domain = parameter.Domain;
                    return true;
                }
            }

            domain = null;
            return false;
        }

        public static bool IsValidPlayerGameResCampaignValue(
            string key,
            float value)
        {
            return TryGetPlayerGameResValueDomain(key, out StateValueDomain domain) &&
                   domain.IsValid(value);
        }

        /// <summary>
        /// Detects a local campaign mutation relative to both the installed host
        /// checkpoint and, when present, the first projection already offered to
        /// that host revision. The offered comparison preserves a later reset to
        /// the installed value while the earlier offer is still in flight.
        /// </summary>
        public static bool IsPendingPlayerGameResCampaignMutation(
            string key,
            float installedValue,
            bool hasOfferedValue,
            float offeredValue,
            float desiredValue)
        {
            StateOwnershipRule rule = ClassifyPlayerGameResParameter(key);
            if (rule.Ownership != StateOwnershipKind.Campaign ||
                rule.Mutation == StateMutationRule.CampaignHostSimulation ||
                !IsValidPlayerGameResCampaignValue(key, installedValue) ||
                !IsValidPlayerGameResCampaignValue(key, desiredValue) ||
                (hasOfferedValue &&
                 !IsValidPlayerGameResCampaignValue(key, offeredValue)))
            {
                return false;
            }

            if (rule.Merge == StateMergeRule.MonotonicMaximum)
            {
                return desiredValue > installedValue ||
                       (hasOfferedValue && desiredValue > offeredValue);
            }

            return desiredValue != installedValue ||
                   (hasOfferedValue && desiredValue != offeredValue);
        }

        /// <summary>
        /// Resolves a pending local mutation after an authoritative host
        /// checkpoint. An ordinary field can be replayed when an unacknowledged
        /// offer was rejected and the host kept the installed value, or when the
        /// host explicitly acknowledged the offer and still has that value. A
        /// shared relationship may replay a further advance, but an authoritative
        /// reset below the last causally accepted value always wins.
        /// </summary>
        public static StateRebaseDecision DecidePlayerGameResPendingRebase(
            string key,
            float installedValue,
            bool hasAdoptedOfferedValue,
            float adoptedOfferedValue,
            float hostValue,
            float desiredValue)
        {
            StateOwnershipRule rule = ClassifyPlayerGameResParameter(key);
            if (rule.Ownership != StateOwnershipKind.Campaign ||
                rule.Mutation == StateMutationRule.CampaignHostSimulation ||
                !IsValidPlayerGameResCampaignValue(key, installedValue) ||
                !IsValidPlayerGameResCampaignValue(key, hostValue) ||
                !IsValidPlayerGameResCampaignValue(key, desiredValue) ||
                (hasAdoptedOfferedValue &&
                 !IsValidPlayerGameResCampaignValue(
                     key,
                     adoptedOfferedValue)))
            {
                return StateRebaseDecision.Reject;
            }

            if (!IsPendingPlayerGameResCampaignMutation(
                    key,
                    installedValue,
                    hasAdoptedOfferedValue,
                    adoptedOfferedValue,
                    desiredValue))
            {
                return StateRebaseDecision.NoPendingMutation;
            }

            if (hostValue == desiredValue)
                return StateRebaseDecision.AlreadyAtDesiredValue;

            if (rule.Merge == StateMergeRule.MonotonicMaximum)
            {
                float acceptedFloor = hasAdoptedOfferedValue
                    ? adoptedOfferedValue
                    : installedValue;
                if (hostValue < acceptedFloor)
                    return StateRebaseDecision.HostWinsConflict;
                return desiredValue > hostValue
                    ? StateRebaseDecision.ReapplyDesiredValue
                    : StateRebaseDecision.HostWinsConflict;
            }

            if (hasAdoptedOfferedValue)
            {
                return hostValue == adoptedOfferedValue
                    ? StateRebaseDecision.ReapplyDesiredValue
                    : StateRebaseDecision.HostWinsConflict;
            }

            return hostValue == installedValue
                ? StateRebaseDecision.ReapplyDesiredValue
                : StateRebaseDecision.HostWinsConflict;
        }

        /// <summary>
        /// Returns whether a classified campaign value has a material wire
        /// representation. Ordinary campaign fields keep explicit zero because
        /// zero may be a real reset. Monotonic relationship fields canonicalize
        /// zero and negative values to absence so absent and explicit-zero peers
        /// cannot continuously disagree about an otherwise identical baseline.
        /// </summary>
        public static bool IsMaterialCampaignProjectionValue(
            string key,
            float value)
        {
            StateOwnershipRule rule =
                ClassifyPlayerGameResParameter(key);
            return rule.Ownership == StateOwnershipKind.Campaign &&
                   IsValidPlayerGameResCampaignValue(key, value) &&
                   (rule.Merge != StateMergeRule.MonotonicMaximum ||
                    value > 0f);
        }

        /// <summary>
        /// Produces one sorted, canonical campaign projection from mixed
        /// player-GameRes values. Exact canonical spellings take precedence over
        /// legacy casing/whitespace aliases. Conflicting aliases without an exact
        /// canonical value fail closed instead of depending on list order.
        /// </summary>
        public static StateOwnershipValue[] ProjectPlayerGameResCampaignValues(
            IEnumerable<StateOwnershipValue> sourceValues,
            bool includeRegisteredDefaults,
            int maximumSourceValues)
        {
            if (sourceValues == null)
                throw new ArgumentNullException(nameof(sourceValues));
            if (maximumSourceValues <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumSourceValues));

            var values = new Dictionary<string, float>(StringComparer.Ordinal);
            var exactCanonicalKeys = new HashSet<string>(StringComparer.Ordinal);
            var conflictingAliasKeys =
                new HashSet<string>(StringComparer.Ordinal);
            int sourceCount = 0;
            foreach (StateOwnershipValue source in sourceValues)
            {
                sourceCount++;
                if (sourceCount > maximumSourceValues)
                {
                    throw new InvalidOperationException(
                        "Campaign projection source exceeds its value limit.");
                }

                string canonical =
                    CanonicalizePlayerGameResParameterKey(source.Key);
                if (canonical.Length > MaxReplicatedKeyLength)
                {
                    throw new InvalidOperationException(
                        "Player GameRes parameter key exceeds the wire limit.");
                }
                StateOwnershipRule rule =
                    ClassifyPlayerGameResParameter(canonical);
                if (rule.Ownership != StateOwnershipKind.Campaign)
                    continue;
                if (!IsValidPlayerGameResCampaignValue(
                        canonical,
                        source.Value))
                {
                    throw new InvalidOperationException(
                        "Campaign parameter '" +
                        BoundDiagnosticKey(canonical) +
                        "' is outside its registered value domain.");
                }

                bool isExactCanonical = string.Equals(
                    source.Key,
                    canonical,
                    StringComparison.Ordinal);
                float existing;
                if (!values.TryGetValue(canonical, out existing))
                {
                    values.Add(canonical, source.Value);
                    if (isExactCanonical)
                        exactCanonicalKeys.Add(canonical);
                    continue;
                }

                bool hasExactCanonical =
                    exactCanonicalKeys.Contains(canonical);
                if (isExactCanonical)
                {
                    if (hasExactCanonical && existing != source.Value)
                    {
                        throw new InvalidOperationException(
                            "Conflicting duplicate canonical campaign parameter.");
                    }

                    values[canonical] = source.Value;
                    exactCanonicalKeys.Add(canonical);
                }
                else if (!hasExactCanonical && existing != source.Value)
                {
                    // Defer rejection until every source value has been seen.
                    // A later exact canonical spelling is authoritative and must
                    // repair conflicting legacy aliases regardless of list order.
                    conflictingAliasKeys.Add(canonical);
                }
            }

            foreach (string conflictingAliasKey in conflictingAliasKeys)
            {
                if (!exactCanonicalKeys.Contains(conflictingAliasKey))
                {
                    throw new InvalidOperationException(
                        "Conflicting campaign parameter aliases.");
                }
            }

            if (includeRegisteredDefaults)
            {
                string[] registered = GetCataloguedCampaignParameterKeys();
                for (int i = 0; i < registered.Length; i++)
                {
                    if (!values.ContainsKey(registered[i]))
                        values.Add(registered[i], 0f);
                }
            }

            var keys = new List<string>(values.Keys);
            keys.Sort(StringComparer.Ordinal);
            var projected = new List<StateOwnershipValue>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                float value = values[key];
                if (IsMaterialCampaignProjectionValue(key, value))
                    projected.Add(new StateOwnershipValue(key, value));
            }

            if (projected.Count > maximumSourceValues)
            {
                throw new InvalidOperationException(
                    "Campaign projection exceeds its value limit.");
            }
            return projected.ToArray();
        }

        /// <summary>
        /// Trims every key and returns the exact spelling first registered by the
        /// validated story catalog. This prevents equivalent wire keys from
        /// creating whitespace or casing aliases in GameRes.
        /// </summary>
        public static string CanonicalizePlayerGameResParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
                return string.Empty;

            lock (Sync)
            {
                if (CataloguedCampaignParameterKeys.TryGetValue(
                        normalized,
                        out CataloguedCampaignParameter parameter))
                {
                    return parameter.CanonicalKey;
                }
            }

            StateOwnershipRule reserved;
            return TryClassifyReservedPlayerGameResParameter(
                       normalized,
                       out reserved)
                ? normalized.ToLowerInvariant()
                : normalized;
        }

        public static bool IsKnownPersonalPlayerGameResParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            StateOwnershipRule rule;
            return TryClassifyReservedPlayerGameResParameter(
                       normalized,
                       out rule) &&
                   rule.Ownership == StateOwnershipKind.Character;
        }

        public static string[] GetKnownPersonalPlayerGameResParameterKeys()
        {
            return (string[])KnownPersonalGameResParameterKeys.Clone();
        }

        public static string[] GetKnownCampaignPlayerGameResParameterKeys()
        {
            return (string[])KnownCampaignGameResParameterKeys.Clone();
        }

        /// <summary>
        /// Every exact player-GameRes key declared with the given ownership kind,
        /// sorted ordinally. Dynamic prefix families are not included.
        /// </summary>
        public static string[] GetPlayerGameResParameterKeys(
            StateOwnershipKind ownership)
        {
            var keys = new List<string>();
            foreach (KeyValuePair<string, StateOwnershipRule> entry in
                     PlayerGameResParameterRules)
            {
                if (entry.Value != null && entry.Value.Ownership == ownership)
                    keys.Add(entry.Key);
            }
            keys.Sort(StringComparer.Ordinal);
            return keys.ToArray();
        }

        /// <summary>
        /// Every exact player-root field in the rule table, sorted ordinally.
        /// </summary>
        public static string[] GetPlayerRootFieldKeys()
        {
            var keys = new List<string>(PlayerRootFieldRules.Keys);
            keys.Sort(StringComparer.Ordinal);
            return keys.ToArray();
        }

        /// <summary>
        /// Every player-root field the policy classifies as character state,
        /// sorted ordinally. It is derived from the rule table rather than
        /// restated, so a field that changes owner cannot leave a stale
        /// persistence claim behind.
        /// </summary>
        public static string[] GetCharacterOwnedPlayerRootFieldKeys()
        {
            var keys = new List<string>();
            foreach (KeyValuePair<string, StateOwnershipRule> entry in PlayerRootFieldRules)
            {
                if (entry.Value != null &&
                    entry.Value.Ownership == StateOwnershipKind.Character)
                {
                    keys.Add(entry.Key);
                }
            }
            keys.Sort(StringComparer.Ordinal);
            return keys.ToArray();
        }

        /// <summary>
        /// The bounded dynamic character-parameter family: every key whose exact
        /// name is built at runtime from an item id.
        /// </summary>
        public static bool IsCharacterCooldownParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            return normalized.StartsWith(
                       ItemCooldownParameterPrefix,
                       StringComparison.OrdinalIgnoreCase) &&
                   HasBoundedDynamicSuffix(normalized, ItemCooldownParameterPrefix) &&
                   ClassifyPlayerGameResParameter(normalized).Ownership ==
                       StateOwnershipKind.Character;
        }

        /// <summary>
        /// GameRes serializes these four values outside its Types/value lists.
        /// A complete raw-GameRes preflight must synthesize these atoms in
        /// addition to enumerating GameRes.Types.
        /// </summary>
        public static string[] GetDedicatedPlayerGameResScalarKeys()
        {
            return (string[])DedicatedPlayerGameResScalarKeys.Clone();
        }

        public static string[]
            GetAuditedDownloadedSavePlayerGameResParameterKeys()
        {
            return (string[])
                AuditedDownloadedSaveGameResParameterKeys.Clone();
        }

        public static bool IsAuditedDownloadedSavePlayerGameResParameterKey(
            string key)
        {
            string normalized = NormalizeKey(key);
            return !string.IsNullOrEmpty(normalized) &&
                   AuditedDownloadedSaveGameResParameterKeySet.Contains(
                       normalized);
        }

        /// <summary>
        /// Preflights one raw value from the audited downloaded-save corpus.
        /// Success means the key/value is understood well enough to route by the
        /// returned ownership rule; it does not override that rule's persistence
        /// or mutation behavior. Observed-but-ambiguous keys still fail closed.
        /// </summary>
        public static bool
            TryPreflightAuditedDownloadedSavePlayerGameResParameter(
                string key,
                float value,
                out StateOwnershipRule rule)
        {
            rule = UnclassifiedOwnershipRule;
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized) ||
                !AuditedDownloadedSaveGameResParameterKeySet.Contains(
                    normalized) ||
                !IsFiniteReplicatedValue(value))
            {
                return false;
            }

            rule = ClassifyPlayerGameResParameter(normalized);
            if (!rule.IsClassified ||
                rule.Ownership == StateOwnershipKind.ContextualSplit)
            {
                return false;
            }

            return rule.Ownership != StateOwnershipKind.Campaign ||
                   IsValidPlayerGameResCampaignValue(normalized, value);
        }

        public static string[]
            GetKnownLocalConfigurationPlayerGameResParameterKeys()
        {
            return (string[])
                KnownLocalConfigurationGameResParameterKeys.Clone();
        }

        public static string[] GetKnownBuffDefinitionResourceAtomKeys()
        {
            return (string[])KnownBuffDefinitionResourceAtomKeys.Clone();
        }

        public static BuffTickScriptPolicyEntry[] GetKnownBuffTickScripts()
        {
            return (BuffTickScriptPolicyEntry[])KnownBuffTickScripts.Clone();
        }

        public static bool TryGetApprovedBuffTickExpression(
            string buffId,
            out string expression)
        {
            expression = string.Empty;
            return !string.IsNullOrEmpty(buffId) &&
                   ApprovedBuffTickExpressions.TryGetValue(
                       buffId,
                       out expression);
        }

        public static string[]
            GetKnownContextualSplitPlayerGameResParameterKeys()
        {
            return (string[])KnownContextualSplitGameResParameterKeys.Clone();
        }

        /// <summary>
        /// Every declared mixed scalar's campaign-base/overlay composition, in
        /// declaration order.
        /// </summary>
        public static PlayerGameResOverlayComposition[]
            GetPlayerGameResOverlayCompositions()
        {
            return (PlayerGameResOverlayComposition[])
                KnownPlayerGameResOverlayCompositions.Clone();
        }

        public static bool TryGetPlayerGameResOverlayComposition(
            string key,
            out PlayerGameResOverlayComposition composition)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                composition = null;
                return false;
            }

            return PlayerGameResOverlayCompositionByKey.TryGetValue(
                normalized,
                out composition);
        }

        /// <summary>
        /// The declared mixed scalars whose campaign base has no production
        /// reconciliation entry point and whose <see cref="StateCampaignBaseSource"/>
        /// is None. Their whole value must never cross the campaign lane:
        /// installing a host snapshot would overwrite the locally derived overlay
        /// instead of merging with it.
        /// </summary>
        public static string[] GetPlayerGameResKeysWithoutOverlayReconciliation()
        {
            var keys = new List<string>();
            for (int i = 0; i < KnownPlayerGameResOverlayCompositions.Length; i++)
            {
                PlayerGameResOverlayComposition composition =
                    KnownPlayerGameResOverlayCompositions[i];
                if (!composition.IsReconciled)
                    keys.Add(composition.Key);
            }
            return keys.ToArray();
        }

        /// <summary>
        /// Returns whether a classified mixed scalar may have its campaign base
        /// applied on top of the local overlay. Only a scalar with a non-None
        /// campaign-base source and a declared reconciliation entry point answers
        /// true; everything else keeps the local value and fails closed.
        /// </summary>
        public static bool CanApplyMixedPlayerGameResCampaignBase(string key)
        {
            PlayerGameResOverlayComposition composition;
            return TryGetPlayerGameResOverlayComposition(key, out composition) &&
                   composition.CampaignBaseSource !=
                       StateCampaignBaseSource.None &&
                   composition.IsReconciled &&
                   composition.EntryPoint.Length > 0 &&
                   ClassifyPlayerGameResParameter(key).Ownership ==
                       StateOwnershipKind.ContextualSplit;
        }

        public static bool IsMixedPlayerGameResScalar(string key)
        {
            return ClassifyPlayerGameResParameter(key).Ownership ==
                   StateOwnershipKind.ContextualSplit;
        }

        /// <summary>
        /// Proves the composition inventory is complete in both directions: every
        /// contextual-split key is declared exactly once, and every declaration
        /// names a key that the rule table actually classifies as a mixed scalar.
        /// An empty result is the only accepted state.
        /// </summary>
        public static StateOwnershipDiagnostic[]
            ValidatePlayerGameResOverlayCompositions()
        {
            var diagnostics = new List<StateOwnershipDiagnostic>();
            for (int i = 0; i < KnownContextualSplitGameResParameterKeys.Length; i++)
            {
                string key = KnownContextualSplitGameResParameterKeys[i];
                if (!PlayerGameResOverlayCompositionByKey.ContainsKey(key))
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "mixed scalar has no declared campaign-base/overlay " +
                        "composition"));
                }
            }

            for (int i = 0; i < KnownPlayerGameResOverlayCompositions.Length; i++)
            {
                PlayerGameResOverlayComposition composition =
                    KnownPlayerGameResOverlayCompositions[i];
                string key = composition.Key;
                if (ClassifyPlayerGameResParameter(key).Ownership !=
                    StateOwnershipKind.ContextualSplit)
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "composition names a key that is not a mixed scalar"));
                    continue;
                }

                if (composition.IsReconciled &&
                    composition.EntryPoint.Length == 0)
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "reconciled mixed scalar has no entry point"));
                }

                if (!composition.IsReconciled &&
                    composition.EntryPoint.Length != 0)
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "unreconciled mixed scalar names an entry point"));
                }

                if (composition.CompositionEntryPoint.Length == 0)
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "mixed scalar has no typed composition entry point"));
                }

                if (!MatchesCampaignBaseSource(
                        composition.CampaignBaseSource,
                        composition.Reconciliation))
                {
                    diagnostics.Add(CompositionDiagnostic(
                        key,
                        "campaign-base source and reconciliation disagree"));
                }
            }

            return diagnostics.ToArray();
        }

        private static bool MatchesCampaignBaseSource(
            StateCampaignBaseSource source,
            StateOverlayReconciliation reconciliation)
        {
            switch (source)
            {
                case StateCampaignBaseSource.None:
                    return reconciliation == StateOverlayReconciliation.None;
                case StateCampaignBaseSource.CampaignBodyCapacity:
                    return reconciliation ==
                        StateOverlayReconciliation.CampaignBodyCapacityMinimum;
                case StateCampaignBaseSource.CampaignPerkMembership:
                    return reconciliation ==
                        StateOverlayReconciliation.CampaignPerkComposition;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Reports composition-inventory failures once per key, bounded. Used by
        /// the startup audit so a mixed scalar that gains a producer without a
        /// declared reconciliation is visible rather than silently unreplicated.
        /// </summary>
        public static void ReportInvalidPlayerGameResInventoryOnce()
        {
            StateOwnershipDiagnostic[] diagnostics =
                ValidatePlayerGameResOverlayCompositions();
            Action<StateOwnershipDiagnostic> callback = InventoryDiagnosticHook;
            for (int i = 0; i < diagnostics.Length; i++)
            {
                StateOwnershipDiagnostic diagnostic = diagnostics[i];
                lock (Sync)
                {
                    if (callback == null ||
                        ReportedInventoryProblems.Count >=
                            MaxUnclassifiedDiagnostics ||
                        !ReportedInventoryProblems.Add(
                            diagnostic.Surface + ":" + diagnostic.NormalizedKey))
                    {
                        continue;
                    }
                }

                try
                {
                    callback(diagnostic);
                }
                catch
                {
                    // A diagnostic sink must never turn a fail-closed inventory
                    // check into a startup failure.
                }
            }
        }

        public static string DescribePlayerGameResInventory()
        {
            int reconciled = 0;
            string[] unreconciled = GetPlayerGameResKeysWithoutOverlayReconciliation();
            for (int i = 0; i < KnownPlayerGameResOverlayCompositions.Length; i++)
            {
                if (KnownPlayerGameResOverlayCompositions[i].IsReconciled)
                    reconciled++;
            }

            int domainCount;
            lock (Sync)
                domainCount = KnownCampaignValueDomains.Count;

            return "player_gameres_campaign=" +
                   KnownCampaignGameResParameterKeys.Length +
                   " personal=" + KnownPersonalGameResParameterKeys.Length +
                   " mixed=" + KnownContextualSplitGameResParameterKeys.Length +
                   " mixed_reconciled=" + reconciled +
                   " mixed_unreconciled=" + unreconciled.Length +
                   " domains=" + domainCount;
        }

        /// <summary>
        /// Optional callback invoked once for each composition-inventory failure.
        /// Callback exceptions are isolated from the check.
        /// </summary>
        public static Action<StateOwnershipDiagnostic> InventoryDiagnosticHook
        {
            get
            {
                lock (Sync)
                    return inventoryDiagnosticHook;
            }
            set
            {
                lock (Sync)
                    inventoryDiagnosticHook = value;
            }
        }

        private static StateOwnershipDiagnostic CompositionDiagnostic(
            string key,
            string message)
        {
            string boundedKey = BoundDiagnosticKey(key);
            return new StateOwnershipDiagnostic(
                StateOwnershipSurface.PlayerGameResOverlayComposition,
                boundedKey + ": " + message,
                boundedKey,
                ContextualSplitOwnershipRule);
        }

        private static Dictionary<string, PlayerGameResOverlayComposition>
            CreatePlayerGameResOverlayCompositionIndex()
        {
            var index = new Dictionary<string, PlayerGameResOverlayComposition>(
                StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < KnownPlayerGameResOverlayCompositions.Length; i++)
            {
                PlayerGameResOverlayComposition composition =
                    KnownPlayerGameResOverlayCompositions[i];
                index.Add(composition.Key, composition);
            }
            return index;
        }

        /// <summary>
        /// Registers one exact campaign parameter and its value domain as one
        /// indivisible policy declaration.
        /// </summary>
        public static bool RegisterCataloguedCampaignParameterDefinition(
            StateValueDomainDefinition definition)
        {
            return RegisterCataloguedCampaignParameterDefinitions(
                       new[] { definition }) > 0;
        }

        public static void ValidateCataloguedCampaignParameterDefinition(
            StateValueDomainDefinition definition)
        {
            BuildValidatedCataloguedCampaignParameter(definition);
        }

        /// <summary>
        /// Returns whether catalogue data may explicitly register this key as
        /// campaign-owned. This check never emits an unclassified diagnostic.
        /// </summary>
        public static bool CanRegisterCataloguedCampaignParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized) ||
                normalized.Length > MaxReplicatedKeyLength)
                return false;

            lock (Sync)
            {
                if (CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                        normalized))
                    return false;
            }

            StateOwnershipRule reservedRule;
            return !TryClassifyReservedPlayerGameResParameter(
                       normalized,
                       out reservedRule) ||
                   reservedRule.Ownership == StateOwnershipKind.Campaign;
        }

        /// <summary>
        /// Atomically registers exact campaign keys with value domains. Invalid,
        /// conflicting, or non-campaign declarations reject the whole set before
        /// any global policy state changes.
        /// </summary>
        public static int RegisterCataloguedCampaignParameterDefinitions(
            IEnumerable<StateValueDomainDefinition> definitions)
        {
            return RegisterCataloguedCampaignAndPersonalGrantReceiptParameters(
                definitions, new string[0]);
        }

        /// <summary>
        /// Atomically registers exact catalogued campaign parameters and exact
        /// personal-grant receipt keys. A key cannot enter either registry if
        /// it is already owned by the other registry or a reserved policy rule.
        /// </summary>
        public static int
            RegisterCataloguedCampaignAndPersonalGrantReceiptParameters(
                IEnumerable<StateValueDomainDefinition> campaignDefinitions,
                IEnumerable<string> personalGrantReceiptKeys)
        {
            if (campaignDefinitions == null)
                throw new ArgumentNullException(nameof(campaignDefinitions));
            if (personalGrantReceiptKeys == null)
                throw new ArgumentNullException(nameof(personalGrantReceiptKeys));

            var validated = new Dictionary<string, CataloguedCampaignParameter>(
                StringComparer.OrdinalIgnoreCase);
            foreach (StateValueDomainDefinition definition in campaignDefinitions)
            {
                CataloguedCampaignParameter parameter =
                    BuildValidatedCataloguedCampaignParameter(definition);
                if (parameter == null)
                    continue;

                if (validated.TryGetValue(
                        parameter.CanonicalKey,
                        out CataloguedCampaignParameter duplicate))
                {
                    if (!DomainsEqual(duplicate.Domain, parameter.Domain))
                    {
                        throw new InvalidOperationException(
                            "Conflicting value domains for catalogued campaign " +
                            "parameter '" + parameter.CanonicalKey + "'.");
                    }
                    continue;
                }
                validated.Add(parameter.CanonicalKey, parameter);
            }

            var validatedReceiptKeys = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            foreach (string receiptKey in personalGrantReceiptKeys)
            {
                string canonical =
                    ValidateCataloguedPersonalGrantReceiptParameterKey(
                        receiptKey);
                if (validatedReceiptKeys.TryGetValue(
                        canonical, out string existingCanonical) &&
                    !string.Equals(
                        existingCanonical, canonical, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        "Personal-grant receipt key aliases are not canonical: '" +
                        canonical + "'.");
                }
                if (!validatedReceiptKeys.ContainsKey(canonical) &&
                    validatedReceiptKeys.Count >=
                        MaxCataloguedPersonalGrantReceiptParameterKeys)
                {
                    throw new InvalidOperationException(
                        "Catalogued personal-grant receipt keys exceed their " +
                        "bound.");
                }
                validatedReceiptKeys[canonical] = canonical;
            }

            int added = 0;
            lock (Sync)
            {
                foreach (KeyValuePair<string, CataloguedCampaignParameter> pair
                         in validated)
                {
                    if (validatedReceiptKeys.ContainsKey(pair.Key) ||
                        CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                            pair.Key))
                    {
                        throw new InvalidOperationException(
                            "Player parameter '" + pair.Key +
                            "' cannot be both campaign-owned and a personal-grant " +
                            "receipt.");
                    }
                }

                foreach (KeyValuePair<string, CataloguedCampaignParameter> pair
                         in validated)
                {
                    if (CataloguedCampaignParameterKeys.TryGetValue(
                            pair.Key,
                            out CataloguedCampaignParameter existing) &&
                        !DomainsEqual(existing.Domain, pair.Value.Domain))
                    {
                        throw new InvalidOperationException(
                            "Catalogued campaign parameter '" + pair.Key +
                            "' was already registered with a different value domain.");
                    }
                }

                foreach (KeyValuePair<string, string> pair
                         in validatedReceiptKeys)
                {
                    if (validated.ContainsKey(pair.Key) ||
                        CataloguedCampaignParameterKeys.ContainsKey(pair.Key) ||
                        KnownCampaignValueDomains.ContainsKey(pair.Key))
                    {
                        throw new InvalidOperationException(
                            "Player parameter '" + pair.Key +
                            "' cannot be both campaign-owned and a personal-grant " +
                            "receipt.");
                    }

                    StateOwnershipRule reservedRule;
                    if (CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                            pair.Key))
                        continue;

                    if (TryClassifyReservedPlayerGameResParameter(
                            pair.Key, out reservedRule))
                    {
                        throw new InvalidOperationException(
                            "Personal-grant receipt parameter '" + pair.Key +
                            "' conflicts with reserved " + reservedRule.Id +
                            " ownership.");
                    }
                }

                int newlyAddedReceiptKeys = 0;
                foreach (KeyValuePair<string, string> pair
                         in validatedReceiptKeys)
                {
                    if (!CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                            pair.Key))
                        newlyAddedReceiptKeys++;
                }
                if (CataloguedPersonalGrantReceiptParameterKeys.Count >
                        MaxCataloguedPersonalGrantReceiptParameterKeys -
                            newlyAddedReceiptKeys)
                {
                    throw new InvalidOperationException(
                        "Catalogued personal-grant receipt keys exceed their " +
                        "bound.");
                }

                foreach (KeyValuePair<string, CataloguedCampaignParameter> pair
                         in validated)
                {
                    if (!CataloguedCampaignParameterKeys.ContainsKey(pair.Key))
                    {
                        CataloguedCampaignParameterKeys.Add(pair.Key, pair.Value);
                        added++;
                    }
                }

                foreach (KeyValuePair<string, string> pair
                         in validatedReceiptKeys)
                {
                    if (!CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                            pair.Key))
                    {
                        CataloguedPersonalGrantReceiptParameterKeys.Add(
                            pair.Key, pair.Value);
                    }
                }
            }

            return added;
        }

        public static int RegisterCataloguedPersonalGrantReceiptParameterKeys(
            IEnumerable<string> receiptKeys)
        {
            if (receiptKeys == null)
                throw new ArgumentNullException(nameof(receiptKeys));

            int before = GetCataloguedPersonalGrantReceiptParameterKeys().Length;
            RegisterCataloguedCampaignAndPersonalGrantReceiptParameters(
                new StateValueDomainDefinition[0], receiptKeys);
            return GetCataloguedPersonalGrantReceiptParameterKeys().Length -
                   before;
        }

        public static bool IsCataloguedPersonalGrantReceiptParameterKey(
            string key)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized) ||
                !string.Equals(key, normalized, StringComparison.Ordinal))
                return false;

            lock (Sync)
                return CataloguedPersonalGrantReceiptParameterKeys.TryGetValue(
                           normalized, out string canonical) &&
                       string.Equals(
                           key, canonical, StringComparison.Ordinal);
        }

        public static string[] GetCataloguedPersonalGrantReceiptParameterKeys()
        {
            string[] result;
            lock (Sync)
            {
                result = new string[
                    CataloguedPersonalGrantReceiptParameterKeys.Count];
                CataloguedPersonalGrantReceiptParameterKeys.Values.CopyTo(
                    result, 0);
            }

            Array.Sort(result, StringComparer.Ordinal);
            return result;
        }

        public static bool IsCataloguedCampaignParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
                return false;

            lock (Sync)
                return CataloguedCampaignParameterKeys.ContainsKey(normalized);
        }

        public static string[] GetCataloguedCampaignParameterKeys()
        {
            string[] result;
            lock (Sync)
            {
                result = new string[CataloguedCampaignParameterKeys.Count];
                int index = 0;
                foreach (CataloguedCampaignParameter parameter in
                         CataloguedCampaignParameterKeys.Values)
                {
                    result[index++] = parameter.CanonicalKey;
                }
            }

            Array.Sort(result, StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>
        /// Clears once-per-key diagnostic memory. Intended for a new session or
        /// deterministic tests; it does not alter policy registrations.
        /// </summary>
        public static void ResetDiagnosticHistory()
        {
            lock (Sync)
                ReportedUnclassifiedKeys.Clear();
        }

        private static Dictionary<string, StateOwnershipRule>
            CreateCampaignSaveFieldRules()
        {
            var rules = new Dictionary<string, StateOwnershipRule>(StringComparer.Ordinal);

            // GameSave.UnlockTech/UnlockPhrase/UnlockCraft, perk and phrase
            // operations, and the mod's TechSnapshotState capture/apply all
            // operate on the same shared progression lists.
            AddRules(rules, CampaignOwnershipRule,
                "unlocked_techs", "unlocked_crafts", "locked_crafts",
                "unlocked_works", "unlocked_phrases", "unlocked_perks",
                "black_list_of_phrases", "completed_one_time_crafts",
                "revealed_techs", "visible_techs", "unlocked_tech_branches");

            // Global craft control is shared progression: the host sends it in the
            // technology snapshot, and members install it only from the host.
            AddRules(rules, CampaignOwnershipRule, "has_global_craft_control");

            // Native GameSave's world registries and campaign discovery state.
            // Their dedicated Worker/ZoneNav/Fishing/Clock/DLC boundaries, not
            // an arbitrary bag merge, authorize installation and child state.
            AddRules(rules, CampaignOwnershipRule,
                "workers", "known_world_zones", "known_fishes", "known_fishes_clear",
                "last_bait_reservoirs", "last_bait_baits", "day",
                "quests", "map", "game_logics", "dungeons", "players_tavern_engine",
                "refugees_camp_data", "dungeon_seed", "known_npcs", "drops", "gd_points",
                // Read-only version provenance from GameSave.PrepareForSave;
                // the manifest does not authorize a peer compatibility write.
                "game_version");

            // GameSave.InitPlayersInventory/PrepareForSave/SetToolbarEquipped
            // concern the native single keeper. Online these are the admitted
            // Steam-ID character's values, not the host's campaign defaults.
            AddRules(rules, CharacterOwnershipRule,
                "max_hp", "max_energy", "max_sanity", "equipped_items", "buffs",
                "player_position");
            return rules;
        }

        private static Dictionary<string, StateOwnershipRule>
            CreatePlayerRootFieldRules()
        {
            var rules = new Dictionary<string, StateOwnershipRule>(
                StringComparer.OrdinalIgnoreCase);

            AddRules(
                rules,
                CharacterOwnershipRule,
                "_hp",
                "hp",
                "health",
                "_progress",
                "progress",
                "_money",
                "money",
                "durability",
                "inventory",
                "secondary_inventory",
                "inventory_size",
                "equipment",
                "equipped_items",
                "toolbelt",
                "toolbar",
                "overhead_item",
                "buffs",
                "position",
                "cosmetics",
                "active_cosmetics",
                "max_hp",
                "max_energy",
                "max_sanity");

            AddRules(
                rules,
                SessionRuntimeOwnershipRule,
                "anim_state",
                "item_type",
                "global_state",
                "direction",
                "control_enabled",
                "tool_context",
                "attack_context",
                "remote_zone_id",
                "remote_sub_zone_id",
                "remote_is_in_dungeon",
                "remote_dungeon_level",
                "remote_dungeon_preset_name");

            AddRules(
                rules,
                LocalConfigurationOwnershipRule,
                "cosmetic_presets",
                "saved_cosmetic_presets",
                "wardrobe_presets",
                "input_bindings");

            AddRules(
                rules,
                DerivedOwnershipRule,
                "id",
                "has_overhead",
                "overhead_item_id",
                "zone_id",
                "sub_zone_id",
                "is_in_dungeon",
                "dungeon_level",
                "dungeon_preset_name");

            AddRules(
                rules,
                ContextualSplitOwnershipRule,
                "_params",
                "params",
                "player_params",
                "game_res");

            return rules;
        }

        private static HashSet<string> CreateExactItemFieldSpellings()
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            AddExactItemFieldSpellings(fields, ContainerOwnedItemFieldKeys);
            AddExactItemFieldSpellings(fields, ContextualItemFieldKeys);
            AddExactItemFieldSpellings(fields, DerivedItemFieldKeys);
            return fields;
        }

        private static void AddExactItemFieldSpellings(
            HashSet<string> destination,
            string[] fields)
        {
            for (int i = 0; i < fields.Length; i++)
                destination.Add(fields[i]);
        }

        private static Dictionary<string, StateValueDomain>
            CreateKnownCampaignValueDomains()
        {
            var domains = new Dictionary<string, StateValueDomain>(
                StringComparer.OrdinalIgnoreCase);

            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.SignedFlag,
                -1f,
                1f,
                null,
                "dig_graved_skull",
                // StoryCatalog/DLC/BetterSaveSoul/OpeningAndSoulChamber.json declares signed_flag -1..1 for this key.
                "ev_s_s1_dropped_euric",
                "go_to_mortuary_after_skull",
                "go_to_talk_with_donkey_first_time",
                "gone_out_from_house",
                "goto_tavern",
                "skull_digged",
                "skull_talk_autopsi",
                "skull_wait_in_cemetery",
                "take_tools_from_grave_chest",
                "tools_from_grave_chest_taken",
                "tp_from_morgue_only_with_body",
                "tp_to_morgue_locked",
                "waiting_for_first_bureal");

            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.BooleanFlag,
                0f,
                1f,
                null,
                "before_talk_with_donkey",
                "craft_tut",
                "do_remove_rednecks",
                "do_spawn_rednecks",
                "donkey_on_scene",
                "dungeon_unlocked_11",
                "ghost_comes_2_home_after_1st_burial",
                "has_witchers_eye",
                "in_morgue",
                "key_to_cellar",
                "met_bishop",
                "met_donkey",
                "not_available_throw_body",
                "prayed_this_week",
                "rednecks_spawned",
                "skull_talk_body",
                "sword_has_fixed",
                "test_tavern",
                "was_in_tavern",
                "witch_hill_is_closed");

            // PerkDefinition.output_res grants these exact atoms as shared
            // unlock flags. The exact allowlist above prevents this loop from
            // turning the p_ naming convention into a wildcard policy.
            for (int i = 0; i < KnownCampaignGameResParameterKeys.Length; i++)
            {
                string key = KnownCampaignGameResParameterKeys[i];
                if (key.StartsWith("p_", StringComparison.Ordinal))
                {
                    domains.Add(
                        key,
                        new StateValueDomain(
                            StateValueDomainKind.BooleanFlag,
                            0f,
                            1f,
                            null));
                }
            }

            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.IntegerCounter,
                0f,
                1000f,
                null,
                "memory_potion_boot_use_count",
                "memory_potion_jaw_use_count");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.IntegerCounter,
                0f,
                100f,
                null,
                "church_level");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.IntegerCounter,
                0f,
                1000000f,
                null,
                "cur_bodies_count",
                "donkeys");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.IntegerEnumeration,
                0f,
                16f,
                null,
                "memory_potion_mode");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.IntegerEnumeration,
                0f,
                6f,
                null,
                "cur_key_char");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteRange,
                0f,
                1f,
                null,
                "donkey_coming_chance");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteRange,
                0f,
                1000f,
                null,
                "cur_refugee_happiness");
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteEnumeration,
                0f,
                1f,
                new[] { 0f, 0.15f },
                "confession_probability");

            // Native RefugeesCampEngine assigns camp_is_live only 0 or 1.
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.BooleanFlag,
                0f,
                1f,
                null,
                "camp_is_live");

            // Serialized setter defaults are not complete producer domains.
            // Flow connections can replace those defaults, AddPlayerParam can
            // accumulate them, and C#/resource-vector writers are independent.
            // Dialogue quality caches are separately classified Derived; their
            // connected WorldZone producers are not campaign scalar writes.
            // Until each durable producer is audited, keep the same bounded
            // finite storage domain as the other new keys.
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteRange,
                -ObservedMagnitudeBound,
                ObservedMagnitudeBound,
                null,
                "about_old_keepers_unlocked",
                "actor_is_waiting_at_the_sea",
                "add_body_max",
                "add_body_min",
                "add_witcher_eye_in_trailer",
                "appear_hunchback",
                "body_in_grave",
                "cultist_quest_on",
                "do_despawn_refugees",
                "ev_s37_initial",
                "ev_s37_task_1_complete",
                "ev_s37_task_2_complete",
                "ev_s37_task_3_complete",
                "ev_s37_task_4_complete",
                "ev_s37_task_5_complete",
                "ev_s37_task_6_complete",
                "ev_s37_task_7_complete",
                "ev_s37_task_8_complete",
                "ev_s37_task_9_complete",
                "ev_s_s17_finished",
                "ev_s_s27_finished",
                "first_autopsi",
                "fixed_morgue_throw",
                "for_trailer",
                "ghost_not_talk_after_2nd_church_upgr",
                "huray_finished",
                "inquisitor_waits_under_mountains",
                "is_ev_d6_completed",
                "is_first_letter_red_once",
                "is_need_activate_s61_part_2",
                "is_need_drop_note_after_semon",
                "is_note_from_unknown_1_red_once",
                "is_note_from_unknown_2_red_once",
                "is_note_from_unknown_3_red_once",
                "is_second_letter_red_once",
                "is_third_letter_red_once",
                "is_zone_ev_s55_2_active",
                "its_time_build_tavern",
                "last_priest",
                "morgue_hatch_open",
                "need_sleep",
                "need_to_remove_guards",
                "normal_sleep",
                "not_first_time_in_camp",
                "on_back_to_snake_after_ritual",
                "on_the_way_now",
                "on_witch_burning",
                "plague_started",
                "player_death_after_cultist_ritual",
                "player_saw_9cs",
                "poop",
                "refugees_spawned",
                "s44_triggered",
                "s_ev_4_2_for_generic_event_sent",
                "saw_vineyard",
                "scroll_sold_2",
                "take_wood",
                "tavern_upgraded",
                "thrown_bodies",
                "unlocked_mountain_fort",
                "wathced_1cs_at_least_once",
                "wood_in_pylon");

            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteRange,
                -ObservedMagnitudeBound,
                ObservedMagnitudeBound,
                null,
                "db_witch");

            // No absolute producer literal exists for these keys, so the
            // declaration enforces only finiteness and the repository's existing
            // magnitude bound. It deliberately claims no counter, flag or
            // nonnegativity that the audited corpus does not prove.
            AddKnownCampaignValueDomains(
                domains,
                StateValueDomainKind.FiniteRange,
                -ObservedMagnitudeBound,
                ObservedMagnitudeBound,
                null,
                "alcofest_count",
                "are_cory_and_tress_bro",
                "break_barrel",
                "demo_enter",
                "ev_28_golem_killed_count",
                "ev_s37_fails",
                "event_city_2_2_count",
                "event_city_2_3_count",
                "event_city_2_fin_count",
                "garden_deal",
                "hives_build_count",
                "key_to_storage",
                "met_witch",
                "put_wood_to_witch_pylon",
                "rat_race_count",
                "refugee_camp_roll_paused",
                "refugee_roll_paused",
                "refugee_tanner_4_1_start_count",
                "refugee_tents_build",
                "sell_scroll_to_episcop_2",
                "sharmel_song_count",
                "stand_up_count",
                "stand_ups_done",
                "thrown_zombies",
                "weather");

            return domains;
        }

        private static void AddKnownCampaignValueDomains(
            IDictionary<string, StateValueDomain> destination,
            StateValueDomainKind kind,
            float minimum,
            float maximum,
            float[] allowedValues,
            params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
            {
                destination.Add(
                    keys[i],
                    new StateValueDomain(
                        kind,
                        minimum,
                        maximum,
                        allowedValues));
            }
        }

        private static Dictionary<string, StateOwnershipRule>
            CreatePlayerGameResParameterRules()
        {
            var rules = new Dictionary<string, StateOwnershipRule>(
                StringComparer.OrdinalIgnoreCase);

            AddRules(
                rules,
                CampaignOwnershipRule,
                KnownCampaignGameResParameterKeys);

            // Exact serialized donkey/crowd scheduler controls, not character
            // presence or permission to replay a client's local NPC simulation.
            rules["donkey_on_scene"] = CampaignHostSimulationRule;
            rules["rednecks_spawned"] = CampaignHostSimulationRule;
            rules["do_spawn_rednecks"] = CampaignHostSimulationRule;
            rules["do_remove_rednecks"] = CampaignHostSimulationRule;

            // RefugeesCampEngine pairs camp_is_live with host-owned camp data;
            // refugee_activities/deactivate_refugee_camp pair these scheduler
            // flags with spawning/despawning the shared refugee WGOs. A peer's
            // scalar snapshot proves neither operation and must not overwrite
            // the host simulation even when its campaign revision is current.
            rules["camp_is_live"] = CampaignHostSimulationRule;
            rules["refugees_spawned"] = CampaignHostSimulationRule;
            rules["do_despawn_refugees"] = CampaignHostSimulationRule;

            // do_spawn_refugees is the same scheduler-owned pair: the
            // refugee_morning_spawn row sets it and the refugee_activities
            // consumer resets it before spawning the shared refugee WGOs. A
            // peer's scalar snapshot cannot perform either transition.
            rules["do_spawn_refugees"] = CampaignHostSimulationRule;

            AddRules(rules, LocalSessionRuntimeRule, "in_tavern");

            AddRules(
                rules,
                CharacterOwnershipRule,
                KnownPersonalGameResParameterKeys);

            AddRules(
                rules,
                SessionRuntimeOwnershipRule,
                "is_invulnerable",
                "lock_tp",
                "lock_tp_param");

            AddRules(
                rules,
                LocalConfigurationOwnershipRule,
                KnownLocalConfigurationGameResParameterKeys);

            AddRules(
                rules,
                ContextualSplitOwnershipRule,
                KnownContextualSplitGameResParameterKeys);

            AddRules(
                rules,
                DerivedOwnershipRule,
                "buff_beer",
                "buff_cleancut",
                "buff_fish_catch_time_mltplr",
                "buff_longtimer",
                "buff_plant",
                "buff_pulling_fish_mltplr",
                "buff_sins",
                "buff_survay",
                "church_qual",
                "church_quality",
                "graveyard_qual",
                "graveyard_quality",
                // Exact Flow_GetQualityOfZone -> Flow_SetPlayerParam value
                // connections in npc_potter, npc_cultist and npc_merchant.
                // These are refreshed dialogue prerequisites, not independent
                // campaign progress and never another peer's scalar authority.
                "players_tavern_quality",
                "sacrifice_quality",
                "storage_quality",
                "sleep_k_add",
                "speed",
                "speed_buff",
                "temp_morgue_zone");

            return rules;
        }

        private static Dictionary<string, string>
            CreateApprovedBuffTickExpressions()
        {
            var expressions = new Dictionary<string, string>(
                StringComparer.Ordinal);
            for (int i = 0; i < KnownBuffTickScripts.Length; i++)
            {
                BuffTickScriptPolicyEntry entry = KnownBuffTickScripts[i];
                expressions.Add(entry.BuffId, entry.Expression);
            }
            return expressions;
        }

        private static void AddRules(
            IDictionary<string, StateOwnershipRule> destination,
            StateOwnershipRule rule,
            params string[] keys)
        {
            for (int i = 0; i < keys.Length; i++)
                destination.Add(keys[i], rule);
        }

        private static string ValidateCataloguedCampaignParameterKey(string key)
        {
            string normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                throw new ArgumentException(
                    "A catalogued campaign parameter key cannot be empty.",
                    nameof(key));
            }
            if (normalized.Length > MaxReplicatedKeyLength)
            {
                throw new ArgumentException(
                    "A catalogued campaign parameter key is too long.",
                    nameof(key));
            }

            StateOwnershipRule reservedRule;
            if (TryClassifyReservedPlayerGameResParameter(
                    normalized,
                    out reservedRule) &&
                reservedRule.Ownership != StateOwnershipKind.Campaign)
            {
                throw new InvalidOperationException(
                    "Catalogued campaign parameter '" + normalized +
                    "' conflicts with the reserved " + reservedRule.Id +
                    " ownership rule.");
            }

            return normalized;
        }

        private static string
            ValidateCataloguedPersonalGrantReceiptParameterKey(string key)
        {
            if (string.IsNullOrEmpty(key) ||
                !string.Equals(key, key.Trim(), StringComparison.Ordinal) ||
                key.Length > MaxReplicatedKeyLength ||
                !key.StartsWith(
                    PersonalGrantReceiptParameterPrefix,
                    StringComparison.Ordinal) ||
                key.Length <= PersonalGrantReceiptParameterPrefix.Length)
            {
                throw new ArgumentException(
                    "A personal-grant receipt parameter key must be canonical, " +
                    "bounded, and use the catalogued receipt namespace.",
                    nameof(key));
            }

            for (int index = 0; index < key.Length; index++)
            {
                char value = key[index];
                if ((value >= 'a' && value <= 'z') ||
                    (value >= '0' && value <= '9') || value == '_')
                    continue;

                throw new ArgumentException(
                    "A personal-grant receipt parameter key is not canonical.",
                    nameof(key));
            }

            return key;
        }

        private static CataloguedCampaignParameter
            BuildValidatedCataloguedCampaignParameter(
                StateValueDomainDefinition definition)
        {
            string normalized =
                ValidateCataloguedCampaignParameterKey(definition.Key);
            StateValueDomain domain = ValidateValueDomain(definition);

            if (normalized.StartsWith(
                    RelationshipParameterPrefix,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (!DomainsEqual(domain, RelationshipValueDomain))
                {
                    throw new InvalidOperationException(
                        "Relationship parameters must use the reserved " +
                        "relationship-score domain.");
                }
                return null;
            }

            if (KnownCampaignValueDomains.TryGetValue(
                    normalized,
                    out StateValueDomain knownDomain))
            {
                if (!DomainsEqual(domain, knownDomain))
                {
                    throw new InvalidOperationException(
                        "Campaign parameter '" + normalized +
                        "' conflicts with its reserved value domain.");
                }
                // A story catalog may explicitly register a built-in audited
                // key so campaign projections include an explicit zero default.
                // Keep that registration exact and idempotent.
                return new CataloguedCampaignParameter
                {
                    CanonicalKey = normalized,
                    Domain = knownDomain
                };
            }

            return new CataloguedCampaignParameter
            {
                CanonicalKey = normalized,
                Domain = domain
            };
        }

        private static StateValueDomain ValidateValueDomain(
            StateValueDomainDefinition definition)
        {
            float minimum = definition.Minimum;
            float maximum = definition.Maximum;
            float[] allowed = definition.AllowedValues;
            bool requiresInteger =
                definition.Kind != StateValueDomainKind.FiniteRange &&
                definition.Kind != StateValueDomainKind.FiniteEnumeration;
            if (!IsFiniteReplicatedValue(minimum) ||
                !IsFiniteReplicatedValue(maximum) ||
                minimum > maximum ||
                (requiresInteger &&
                 (minimum != (float)Math.Truncate(minimum) ||
                  maximum != (float)Math.Truncate(maximum))))
            {
                throw new ArgumentException(
                    requiresInteger
                        ? "Campaign value-domain bounds must be finite ordered integers."
                        : "Campaign value-domain bounds must be finite and ordered.");
            }

            switch (definition.Kind)
            {
                case StateValueDomainKind.BooleanFlag:
                    if (minimum != 0f || maximum != 1f)
                        throw new ArgumentException(
                            "Boolean flags must use the [0,1] domain.");
                    break;
                case StateValueDomainKind.SignedFlag:
                    if (minimum != -1f || maximum != 1f)
                        throw new ArgumentException(
                            "Signed flags must use the [-1,1] domain.");
                    break;
                case StateValueDomainKind.IntegerCounter:
                    if (minimum < 0f)
                        throw new ArgumentException(
                            "Integer counters cannot have a negative minimum.");
                    break;
                case StateValueDomainKind.IntegerEnumeration:
                    break;
                case StateValueDomainKind.RelationshipScore:
                    if (minimum != RelationshipValueDomain.Minimum ||
                        maximum != RelationshipValueDomain.Maximum ||
                        allowed.Length != 0)
                    {
                        throw new ArgumentException(
                            "Relationship domains must use the reserved bounds.");
                    }
                    break;
                case StateValueDomainKind.FiniteRange:
                    if (allowed.Length != 0)
                    {
                        throw new ArgumentException(
                            "Finite ranges cannot declare enumerated values.");
                    }
                    break;
                case StateValueDomainKind.FiniteEnumeration:
                    if (allowed.Length == 0)
                    {
                        throw new ArgumentException(
                            "Finite enumerations require at least one value.");
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(definition),
                        "Unsupported campaign value-domain kind.");
            }

            for (int i = 0; i < allowed.Length; i++)
            {
                float value = allowed[i];
                if (!IsFiniteReplicatedValue(value) ||
                    (requiresInteger &&
                     value != (float)Math.Truncate(value)) ||
                    value < minimum || value > maximum)
                {
                    throw new ArgumentException(
                        requiresInteger
                            ? "Enumerated campaign values must be unique integers " +
                              "inside the declared bounds."
                            : "Enumerated campaign values must be unique finite " +
                              "values inside the declared bounds.");
                }
                for (int j = 0; j < i; j++)
                {
                    if (allowed[j] == value)
                        throw new ArgumentException(
                            "Enumerated campaign values must be unique.");
                }
            }

            var domain = new StateValueDomain(
                definition.Kind,
                minimum,
                maximum,
                allowed);
            if (!domain.IsValid(0f))
            {
                // GameRes represents an absent key as zero. Registration must
                // therefore make zero a valid authoritative baseline/default;
                // otherwise absence could not be projected or cleared without
                // violating the declared domain.
                throw new ArgumentException(
                    "Campaign value domains must include the zero baseline.");
            }

            return domain;
        }

        private static bool DomainsEqual(
            StateValueDomain left,
            StateValueDomain right)
        {
            if (left == null || right == null || left.Kind != right.Kind ||
                left.Minimum != right.Minimum || left.Maximum != right.Maximum)
            {
                return false;
            }

            float[] leftAllowed = left.AllowedValues;
            float[] rightAllowed = right.AllowedValues;
            if (leftAllowed.Length != rightAllowed.Length)
                return false;
            for (int i = 0; i < leftAllowed.Length; i++)
            {
                if (leftAllowed[i] != rightAllowed[i])
                    return false;
            }
            return true;
        }

        private static bool TryClassifyReservedPlayerGameResParameter(
            string normalized,
            out StateOwnershipRule rule)
        {
            if (string.IsNullOrEmpty(normalized))
            {
                rule = UnclassifiedOwnershipRule;
                return false;
            }

            if (PlayerGameResParameterRules.TryGetValue(normalized, out rule))
                return true;

            lock (Sync)
            {
                if (CataloguedPersonalGrantReceiptParameterKeys.ContainsKey(
                        normalized))
                {
                    rule = CharacterOwnershipRule;
                    return true;
                }
            }

            if (normalized.StartsWith(
                    RelationshipParameterPrefix,
                    StringComparison.OrdinalIgnoreCase) &&
                HasBoundedDynamicSuffix(
                    normalized,
                    RelationshipParameterPrefix))
            {
                rule = CampaignRelationshipOwnershipRule;
                return true;
            }

            if (normalized.StartsWith(
                    ItemCooldownParameterPrefix,
                    StringComparison.OrdinalIgnoreCase) &&
                HasBoundedDynamicSuffix(
                    normalized,
                    ItemCooldownParameterPrefix))
            {
                rule = CharacterOwnershipRule;
                return true;
            }

            if (normalized.StartsWith(
                    TutorialShownParameterPrefix,
                    StringComparison.OrdinalIgnoreCase) &&
                HasBoundedDynamicSuffix(
                    normalized,
                    TutorialShownParameterPrefix))
            {
                rule = LocalConfigurationOwnershipRule;
                return true;
            }

            rule = UnclassifiedOwnershipRule;
            return false;
        }

        private static bool HasBoundedDynamicSuffix(
            string normalized,
            string prefix)
        {
            if (string.IsNullOrEmpty(normalized) ||
                string.IsNullOrEmpty(prefix) ||
                normalized.Length <= prefix.Length ||
                normalized.Length > MaxReplicatedKeyLength)
            {
                return false;
            }

            for (int i = prefix.Length; i < normalized.Length; i++)
            {
                if (char.IsControl(normalized[i]))
                    return false;
            }
            return true;
        }

        private static string NormalizeKey(string key)
        {
            return string.IsNullOrWhiteSpace(key)
                ? string.Empty
                : key.Trim();
        }

        private static void ReportUnclassified(
            StateOwnershipSurface surface,
            string key,
            string normalizedKey)
        {
            Action<StateOwnershipDiagnostic> callback;
            string boundedKey = BoundDiagnosticKey(normalizedKey);
            string diagnosticKey = surface + ":" +
                                   boundedKey;

            lock (Sync)
            {
                callback = diagnosticHook;
                if (callback == null ||
                    ReportedUnclassifiedKeys.Count >=
                        MaxUnclassifiedDiagnostics ||
                    !ReportedUnclassifiedKeys.Add(diagnosticKey))
                {
                    return;
                }
            }

            try
            {
                callback(
                    new StateOwnershipDiagnostic(
                        surface,
                        BoundDiagnosticKey(key),
                        boundedKey,
                        UnclassifiedOwnershipRule));
            }
            catch
            {
                // A diagnostic sink must never turn fail-closed classification
                // into a gameplay or persistence exception.
            }
        }

        public static string BoundDiagnosticKey(string key)
        {
            if (string.IsNullOrEmpty(key))
                return EmptyDiagnosticKey;

            int length = Math.Min(key.Length, MaxDiagnosticKeyLength);
            var chars = new char[length];
            for (int i = 0; i < length; i++)
                chars[i] = char.IsControl(key[i]) ? '?' : key[i];
            return new string(chars);
        }
    }
}
