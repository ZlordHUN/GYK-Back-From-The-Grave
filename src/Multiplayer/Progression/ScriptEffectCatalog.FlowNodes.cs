using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How far the review of one Flow node got. The distinction exists so that
    /// a row nobody could finish is visible as such: a missing decision that
    /// looks like a decision is worse than no row.
    /// </summary>
    internal enum ScriptNodeReview : byte
    {
        /// <summary>Not reviewed. Refused.</summary>
        None = 0,

        /// <summary>
        /// The node's own decompiled body, and where it hands off the native
        /// callee it names, decide the row.
        /// </summary>
        Decided,

        /// <summary>
        /// The node hands its effect to native code that was not read to the
        /// end, or to a data-defined expression whose content the source does
        /// not hold. The row lists only what the lines that were read show,
        /// so its effect set is a lower bound and its player binding may be
        /// too weak. A consumer must treat the node as able to do anything.
        /// </summary>
        Undecided
    }

    /// <summary>
    /// One reviewed Flow node row: the shared rule plus the facts only a node
    /// has. Immutable once parsed.
    /// </summary>
    internal sealed class ScriptFlowNodeRule
    {
        internal ScriptFlowNodeRule(ScriptEffectRule rule, string directWrite, int evidenceLine,
            string evidenceToken, ScriptNodeReview review)
        {
            Rule = rule;
            DirectWrite = directWrite ?? string.Empty;
            EvidenceLine = evidenceLine;
            EvidenceToken = evidenceToken ?? string.Empty;
            Review = review;
        }

        /// <summary>The columns every table shares.</summary>
        internal ScriptEffectRule Rule { get; }

        /// <summary>The node class name exactly as the game declares it.</summary>
        internal string Name => Rule.Name;

        /// <summary>
        /// Empty, or the save collection the node writes without going through
        /// the native method that normally guards it. Such a write is
        /// invisible to a patch on that method, which is why it is recorded.
        /// </summary>
        internal string DirectWrite { get; }

        /// <summary>
        /// The 1-based line of the node's decompiled source file that
        /// justifies the effect class.
        /// </summary>
        internal int EvidenceLine { get; }

        /// <summary>Text that must occur on <see cref="EvidenceLine"/>.</summary>
        internal string EvidenceToken { get; }

        internal ScriptNodeReview Review { get; }

        internal bool IsDecided => Review == ScriptNodeReview.Decided;

        /// <summary>
        /// True when the node starts a script, attaches one or fires an
        /// event. What runs then is chosen by graph data, so the row cannot
        /// say what it changes.
        /// </summary>
        internal bool StartsOtherExecution
            => (Rule.Continuation & ScriptEffectCatalog.StartsOtherExecution) != 0;

        /// <summary>
        /// False only for a decided row that declares no mutation and starts
        /// no other execution. An undecided row always answers true, because
        /// its effect set is a lower bound, and so does a row that starts a
        /// script or fires an event, because the row describes the node and
        /// not what the node sets running.
        /// </summary>
        internal bool MayMutate
            => Review != ScriptNodeReview.Decided || Rule.IsMutation || StartsOtherExecution;
    }

    /// <summary>
    /// The Flow node classes the game defines. A story script is a graph of
    /// these nodes, so they are the entry points through which a script
    /// changes the world, and the native runtime executes each of them on
    /// whichever peer ran the graph, against that peer's local player.
    /// </summary>
    internal static partial class ScriptEffectCatalog
    {
        /// <summary>
        /// The most Flow node rows the table may hold. The decompiled game
        /// declares 328; the headroom is for a game update, and a larger table
        /// is refused whole.
        /// </summary>
        internal const int MaxFlowNodes = 512;

        /// <summary>The shared six columns plus DirectWrite, Evidence and Review.</summary>
        internal const int FlowNodeColumnCount = 9;

        /// <summary>
        /// The longest serialized type name the normalizer reads. Real names
        /// stay under 400 characters; a longer one is refused before any work
        /// is done on it.
        /// </summary>
        internal const int MaxSerializedTypeLength = 1024;

        /// <summary>
        /// How many wrappers the normalizer removes. A wrapper around a
        /// wrapper does not occur in the game's graphs, but the loop must be
        /// bounded anyway, and a deeper nesting is refused instead of guessed.
        /// </summary>
        internal const int MaxTypeUnwrapDepth = 8;

        internal const int MaxEvidenceLine = 9999;
        internal const int MaxEvidenceTokenLength = 96;

        /// <summary>
        /// An evidence token must hold an identifier at least this long. A
        /// bracket or a two-letter word occurs on almost any line, so a token
        /// made of one would anchor the row to nothing.
        /// </summary>
        internal const int MinEvidenceIdentifierLength = 4;

        private const int DirectWriteColumn = 6;
        private const int EvidenceColumn = 7;
        private const int ReviewColumn = 8;
        private const char EvidenceSeparator = ':';

        private const string NodeNamespacePrefix = "FlowCanvas.Nodes.";
        private const string SimplexWrapperPrefix = "SimplexNodeWrapper`1[[";
        private const string RelayInputPrefix = "RelayValueInput`1[[";
        private const string RelayOutputPrefix = "RelayValueOutput`1[[";

        internal const ScriptContinuation StartsOtherExecution =
            ScriptContinuation.NestedScript | ScriptContinuation.AttachedScript |
            ScriptContinuation.WgoEvent | ScriptContinuation.GlobalEvent;

        /// <summary>
        /// One row per game-defined Flow node class, in ordinal name order:
        /// <c>Name|Effects|PlayerBinding|Continuation|Status|CoverageSite|DirectWrite|Evidence|Review</c>.
        /// <para>
        /// The set is every class under the decompiled <c>FlowCanvas/Nodes</c>
        /// and <c>FlowScript_Blocks</c> trees and the root <c>Flow_*.cs</c>
        /// files whose base is <c>MyFlowNode</c>, <c>PureFunctionNode</c>,
        /// <c>MyPureFunctionNode</c>, <c>FlowControlNode</c> or
        /// <c>EventNode</c>, without the two shared bases themselves. Library
        /// nodes of the graph framework are not in it: the framework node
        /// table holds the ones the story graphs use, and a lookup here for
        /// one of them finds nothing.
        /// </para>
        /// <para>
        /// The suite re-derives from each node's source: the name set, the
        /// whole continuation column, which nodes name the local player, which
        /// are value-only and so may only be queries, which queries choose
        /// between flow outputs, which write a save collection directly, and
        /// that every evidence line holds its token. The effect class, the
        /// read/write split and the choice of evidence line are a reviewed
        /// judgement the suite can only keep consistent with those facts.
        /// </para>
        /// <para>
        /// How the shared vocabulary is applied to a node. A campaign mutation
        /// is a write to the save, to a world object (parameters, inventory,
        /// position, variation, active state) or to engine state every peer
        /// must agree on, such as time of day and weather. A character
        /// mutation is any write through the local player: its parameters,
        /// inventory and carried item, and also its position, control lock
        /// and animation state. Shared presentation is camera, sound, speech,
        /// animation and non-interactive overlays; initiator-only UI is a
        /// window that takes input. Opening a window is recorded as such and
        /// what the player then does inside it stays unattributed to the node,
        /// unless the window's open method itself moves state. A query that
        /// has two or more flow outputs also declares control flow, because
        /// its answer picks the branch that runs. A row declares a character
        /// mutation exactly when it is bound <c>LocalPlayerWrite</c>.
        /// </para>
        /// <para>
        /// The player binding is the strongest one the node body or a native
        /// method it calls directly shows, whatever the player is used for: a
        /// window that only draws the local player's inventory or redraws its
        /// status bars is bound <c>LocalPlayerRead</c>, because what it shows
        /// depends on whose game ran the node. A row that reaches no player
        /// is <c>ContextWgoOnly</c> exactly when its source takes a world
        /// object and falls back to the context object when it is unset.
        /// <c>Flow_AddItemToWGO</c> takes a world object with no such fallback,
        /// so it is <c>NoPlayer</c>.
        /// </para>
        /// <para>
        /// The review read each node body and, where the body only forwards
        /// to one native method, that method. For a row that declares no
        /// mutation, every native method the body calls was then checked for
        /// a write; for every row, each such method was checked for naming
        /// the local player. A method called on a receiver whose class the
        /// source does not show was left out, and callees of callees were
        /// never followed, except for the ten rows the second read of
        /// 2026-10-28 decided by reading their callees to the end.
        /// Twenty-six rows bind the local player through a callee and not in
        /// their own body; the suite pins that list with the native line that
        /// shows it, and re-derives from the callees it can resolve by name
        /// that no other row belongs on it. Three rows are
        /// <c>Undecided</c>: the three nodes whose own source evaluates a
        /// data-defined expression, which the suite refuses to see decided.
        /// <c>Flow_CalculatePrayEvent</c> is decided (slice w-pray1, decision
        /// 78). Its callee, <c>PrayLogics.CalculatePray</c>, evaluates the
        /// pray events' expressions, and those read the local player's
        /// parameters through <c>Ppar</c> (<c>SmartExpression.cs:79</c>,
        /// the player is <c>MainGame.me.player</c>), so its binding is
        /// <c>LocalPlayerRead</c>. No native line names the player, so the
        /// suite pins the eight records it reads instead, by digest, in
        /// <c>FlowNodeTests</c> and in <c>player_gameres_flow_anchors.py</c>.
        /// Some decided rows rest on checked-in data their callees evaluate;
        /// the catalog document lists it.
        /// </para>
        /// <para>
        /// Read to the end of each body on 2026-11-13.
        /// <c>Flow_add_player_param_after_hp_0_k</c> scales the owning object's
        /// data-defined vector by <c>add_player_param_after_hp_0_k.EvaluateFloat</c>
        /// and adds it to <c>MainGame.me.player</c>: the write is
        /// <c>LocalPlayerWrite</c>, and its scale comes from data, not source.
        /// <c>Flow_TavernEventSpawnVisitors</c> spawns visitor and viewer world
        /// objects (a campaign mutation) with counts taken from the event's
        /// data-defined <c>visitors_count</c> and <c>viewers_count</c>. Both
        /// stay <c>Undecided</c>: the suite refuses a decided row for any node
        /// whose own body evaluates an expression, and that rule stays as it is.
        /// </para>
        /// <para>
        /// The status column has one criterion so it can be recomputed: a row
        /// is <c>Partial</c> exactly when a patch file under
        /// <c>Patches</c> names the node class in a <c>typeof</c>, and its
        /// coverage site is that file and that expression. Two of those files
        /// are local co-op patches that do nothing in an online session. Every
        /// other row is <c>Open</c>, which does not mean no mod code is
        /// reached: patches on the native methods a node calls, and the state
        /// lanes that replicate what it leaves behind, are outside this
        /// column. No row is <c>Enforced</c>.
        /// </para>
        /// <para>
        /// Keep this initializer free of comments and of quotes inside rows: a
        /// source audit reads it with a regular expression.
        /// </para>
        /// </summary>
        private static readonly string[] FlowNodeTable =
        {
            "FLow_RemoveNPCFromKnownNPCList|CampaignMutation|NoPlayer|Synchronous|Open|||18:known_npcs.RemoveNPC(|Decided",
            "FlowFlow_IllustrationsGUI_Vendor|SharedPresentation|NoPlayer|Synchronous|Open|||27:illustrations_gui.Open(|Decided",
            "Flow_ActivateSpawners|CampaignMutation|NoPlayer|Synchronous+LatentOutput+NativeTimer|Partial|Patches/Online/Gameplay/StorySpawnerSyncPatch.cs#typeof(Flow_ActivateSpawners)||36:ActivateSpawner(|Decided",
            "Flow_AddBodyToWGO|Query|NoPlayer|Synchronous|Open|||21:flow_out.Call(f)|Decided",
            "Flow_AddCameraFilterSceneInThePast|SharedPresentation|NoPlayer|Synchronous|Open|||26:AddComponent<CameraFilterPack_Blur_Tilt_Shift_Hole>|Decided",
            "Flow_AddForcedWeatherState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||39:AddForcedWeatherState(|Decided",
            "Flow_AddInteractionEvent|CampaignMutation|ContextWgoOnly|Synchronous|Open|||28:AddInteractionEvent(|Decided",
            "Flow_AddItemToItemsInventory|CampaignMutation|NoPlayer|Synchronous|Open|||28:.AddItem(|Decided",
            "Flow_AddItemToWGO|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||28:.AddToInventory(|Decided",
            "Flow_AddItemToWGOsList|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||32:.AddToInventory(|Decided",
            "Flow_AddLocalWeatherState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||29:AddLocalWeatherState(|Decided",
            "Flow_AddMoney|CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_AddMoney)||19:player.AddToParams(|Decided",
            "Flow_AddNatureWeatherState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||59:AddNatureWeatherState(|Decided",
            "Flow_AddObjCraftItemsToPlayer|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_AddObjCraftItemsToPlayer)||26:player.AddToInventory(|Decided",
            "Flow_AddPhraseToBlacklist|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/StoryFlowSharedWritePatches.cs#typeof(Flow_AddPhraseToBlacklist)|black_list_of_phrases|25:black_list_of_phrases.Remove(|Decided",
            "Flow_AddPlaceItemsToTent|CampaignMutation|ContextWgoOnly|Synchronous|Open|||20:AddItemsOnTentAppear(|Decided",
            "Flow_AddPlayerParam|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs#typeof(Flow_AddPlayerParam)||20:player.AddToParams(|Decided",
            "Flow_AddRelation|CharacterMutation|LocalPlayerWrite|Synchronous|Open|||25:player.AddToParams(|Decided",
            "Flow_AddScriptToWGO|ControlFlow|ContextWgoOnly|Synchronous+AttachedScript|Open|||26:.AttachFlowScript(|Decided",
            "Flow_AddScriptToWGOsList|ControlFlow|ContextWgoOnly|Synchronous+AttachedScript|Open|||31:.AttachFlowScript(|Decided",
            "Flow_AddToString|Query|NoPlayer|Synchronous|Open|||21:in_str_1.value|Decided",
            "Flow_AddWGOParam|CampaignMutation|ContextWgoOnly|Synchronous|Open|||24:.AddToParams(|Decided",
            "Flow_AffectCinematic|SharedPresentation|LocalPlayerRead|Synchronous|Open|||19:GS.AffectCinematic(|Decided",
            "Flow_AlwaysEnableChunk|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteChunkPatches.cs#typeof(Flow_AlwaysEnableChunk)||23:always_active|Decided",
            "Flow_Answer|Query|NoPlayer|Synchronous|Open|||18:d_price|Decided",
            "Flow_AnswersArray|Query|NoPlayer|Synchronous|Open|||27:GetData()|Decided",
            "Flow_AttachInvisibleWorker|CampaignMutation|ContextWgoOnly|Synchronous|Open|||20:WorldMap.AttachInvisibleWorker(|Decided",
            "Flow_BlackListPhrase|CampaignMutation|NoPlayer|Synchronous|Open|||18:AddPhraseToBlackList(|Decided",
            "Flow_BodyArrivedNotify|SharedPresentation|NoPlayer|Synchronous|Open|||17:body_arrived_gui.Display(|Decided",
            "Flow_CalculateGratitudePoints|Query|NoPlayer|Synchronous|Open|||30:CalculatePointsAfterSoulRelease(|Decided",
            "Flow_CalculatePrayEvent|CampaignMutation|LocalPlayerRead|Synchronous|Open|||28:PrayLogics.CalculatePray(|Decided",
            "Flow_CameraCinematicFly|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||38:CameraTools.CameraCinematicFly(|Decided",
            "Flow_CameraCinematics|SharedPresentation|ContextWgoOnly|Synchronous+LatentOutput|Open|||21:CameraTools.PlayCinematics(|Decided",
            "Flow_CameraFade|SharedPresentation|LocalPlayerRead|Synchronous+LatentOutput+NativeTimer|Open|||34:CameraTools.Fade(|Decided",
            "Flow_CameraFilterTVWideScreen|SharedPresentation|NoPlayer|Synchronous|Open|||25:AddComponent<CameraFilterPack_TV_WideScreenHV>|Decided",
            "Flow_CameraFilterVCRGlitch|SharedPresentation|NoPlayer|Synchronous|Open|||26:AddComponent<CameraFilterPack_FX_Glitch1>|Decided",
            "Flow_CameraFly|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||33:CameraTools.CameraFlyTo(|Decided",
            "Flow_CameraLetterbox|SharedPresentation|NoPlayer|Synchronous+LatentOutput+NativeTimer|Open|||19:CameraTools.TweenLetterbox(|Decided",
            "Flow_CameraShake|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||37:shaker.Shake(|Decided",
            "Flow_CampMusic|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||19:SetCampMusic(|Decided",
            "Flow_CanInsertItemIntoWGO|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||20:CanInsertItem(|Decided",
            "Flow_ChangeEnvironment|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||18:ChangeEnvironment(|Decided",
            "Flow_ChangeWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||26:.ReplaceWithObject(|Decided",
            "Flow_ChangeWGOsList|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||36:.ReplaceWithObject(|Decided",
            "Flow_CharSleep|CampaignMutation+CharacterMutation+SharedPresentation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous+LatentOutput|Open|||21:sleep_gui.Open(|Decided",
            "Flow_CharWait|CampaignMutation+CharacterMutation+SharedPresentation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous+LatentOutput|Open|||19:waiting_gui.Open(|Decided",
            "Flow_CheckKeyQuest|CampaignMutation|NoPlayer|Synchronous|Open|||18:quests.CheckKeyQuests(|Decided",
            "Flow_CheckPhraseInBlackList|Query|NoPlayer|Synchronous|Open|||21:black_list_of_phrases.Contains(|Decided",
            "Flow_ChurchDonatBox|Query|NoPlayer|Synchronous|Open|||20:WorldMap.GetWorldGameObjectByCustomTag(|Decided",
            "Flow_ClearItemInSoulWidget|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||21:ClearSoulItemInGUI(|Decided",
            "Flow_ClearWGOInventory|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open||inventory|26:inventory.Clear(|Decided",
            "Flow_ClearWGOsListInventory|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open||inventory|30:inventory.Clear(|Decided",
            "Flow_CompareRelation|Query+ControlFlow|LocalPlayerRead|Synchronous|Open|||27:player.GetParam(|Decided",
            "Flow_ConditionFloatValue|Query|NoPlayer|Synchronous|Open|||21:par_value_true.value|Decided",
            "Flow_ContainsSerializedEvent|Query|ContextWgoOnly|Synchronous|Open|||24:ContainsSerializedEvent(|Decided",
            "Flow_CornerTalk|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||22:corner_talk.Say(|Decided",
            "Flow_CornerTalkHide|SharedPresentation|NoPlayer|Synchronous|Open|||18:corner_talk.Hide(|Decided",
            "Flow_CreateItem|Query|NoPlayer|Synchronous|Open|||15:Item(item_id,|Decided",
            "Flow_CreateWGOsList|Query|NoPlayer|Synchronous|Open|||16:out_list_var|Decided",
            "Flow_CustomForIterator|Query+ControlFlow|NoPlayer|Synchronous|Open|||33:current++|Decided",
            "Flow_CustomTeleportToDungeonLvl|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|LatentOutput+NativeTimer|Partial|Patches/Online/Progression/DungeonScriptedEntryPatches.cs#typeof(Flow_CustomTeleportToDungeonLvl)||24:TeleportToDungeonLevelCustom(|Decided",
            "Flow_DebugLogWGO|Query|NoPlayer|Synchronous|Open|||20:flow_out.Call(f)|Decided",
            "Flow_DespawnTavernVisitor|CampaignMutation|ContextWgoOnly|Synchronous|Open|||27:players_tavern_engine.RemoveVisitor(|Decided",
            "Flow_DestroyWGO|CampaignMutation|ContextWgoOnly|Synchronous|Open|||25:.DestroyMe(|Decided",
            "Flow_DestroyWGOIfNotNull|CampaignMutation|ContextWgoOnly|Synchronous|Open|||22:.DestroyMe(|Decided",
            "Flow_DestroyWGOOrStages|CampaignMutation|NoPlayer|Synchronous|Open|||33:.DestroyMe(|Decided",
            "Flow_DestroyWGOsListIfNotNull|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteTavernEventPatches.cs#typeof(FlowCanvas.Nodes.Flow_DestroyWGOsListIfNotNull)||31:.DestroyMe(|Decided",
            "Flow_DisableGDPoint|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/World/GDPointStateFlowPatch.cs#typeof(Flow_DisableGDPoint)||24:gameObject.SetActive(|Decided",
            "Flow_DisablePlayerAnimation|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||23:player_char.SetAnimationState(|Decided",
            "Flow_DisableUpdateTrails|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||19:Trail.UpdateTrails|Decided",
            "Flow_DisableWeather|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||20:weather_is_forced|Decided",
            "Flow_DoDamageToWGO|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/SceneWriteDamagePatches.cs#typeof(Flow_DoDamageToWGO)||36:hp.DecHP(|Decided",
            "Flow_DoTavernSellings|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/TavernSalesPatches.cs#typeof(FlowCanvas.Nodes.Flow_DoTavernSellings)|inventory|57:inventory.RemoveAt(|Decided",
            "Flow_DoesWGOOnCoordsExist|Query+ControlFlow|NoPlayer|Synchronous|Open|||30:WorldMap.DoesWGOOnCoordsExist(|Decided",
            "Flow_DoesWGOStayOnGDPoint|Query|ContextWgoOnly|Synchronous|Open|||25:is_wgo_stay|Decided",
            "Flow_DonateToBox|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||21:.AddToParams(|Decided",
            "Flow_DrawPuffFx|SharedPresentation|ContextWgoOnly|Synchronous|Open|||22:.DrawPuffFX(|Decided",
            "Flow_DropBody|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Open|||39:.DropItem(|Decided",
            "Flow_DropItem|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/StoryRewardNodeDeliveryPatches.cs#typeof(Flow_DropItem)||47:.DropItem(|Decided",
            "Flow_DropItemAndFly|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||34:.DropItemAndFly(|Decided",
            "Flow_DropRat|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Open|||49:.DropItem(|Decided",
            "Flow_DropStory|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||31:.DropStory(|Decided",
            "Flow_EnableGlobalCraftControl|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/StoryFlowSharedWritePatches.cs#typeof(Flow_EnableGlobalCraftControl)||18:has_global_craft_control|Decided",
            "Flow_EnableWorldZone|CampaignMutation|NoPlayer|Synchronous|Open|||24:EnableWorldZone(|Decided",
            "Flow_EndScript|ControlFlow|NoPlayer|Synchronous|Open|||20:TerminateMe(|Decided",
            "Flow_ExhumeBodyFromWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||35:.DropItem(|Decided",
            "Flow_FadeSoundToVolume|SharedPresentation|NoPlayer|Synchronous|Open|||22:MasterAudio.FadeSoundGroupToVolume(|Decided",
            "Flow_FeedRefugees|CampaignMutation|NoPlayer|Synchronous|Open|||23:FeedRefugeeForCycle(|Decided",
            "Flow_FilterWGOsList|Query|ContextWgoOnly|Synchronous|Open|||46:filtered_wgos.Add(|Decided",
            "Flow_FindGDPoint|Query|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DungeonPointLookupPatches.cs#typeof(Flow_FindGDPoint)||27:WorldMap.GetGDPointByName(|Decided",
            "Flow_FindGDPoints|Query|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DungeonPointLookupPatches.cs#typeof(Flow_FindGDPoints)||27:WorldMap.GetGDPointsByName(|Decided",
            "Flow_FindNearestGDFromList|Query|ContextWgoOnly|Synchronous|Open|||30:FIndNearestGDPointFromList(|Decided",
            "Flow_FindWGO|Query|NoPlayer|Synchronous|Open|||28:WorldMap.GetWorldGameObjectByObjId(|Decided",
            "Flow_FindWGOByCoord|Query|NoPlayer|Synchronous|Open|||29:WorldMap.FindWGOs(|Decided",
            "Flow_FindWGOsList|Query|NoPlayer|Synchronous|Open|||28:WorldMap.GetWorldGameObjectsByObjId(|Decided",
            "Flow_FinishQuest|CampaignMutation|NoPlayer|Synchronous|Open|||19:quests.ForceQuestEnd(|Decided",
            "Flow_FireEvent|ControlFlow|ContextWgoOnly|Synchronous+LatentOutput+WgoEvent+NativeTimer|Open|||38:.FireEvent(|Decided",
            "Flow_FollowWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous+LatentOutput|Open|||34:FollowTarget(|Decided",
            "Flow_ForceTimeOfDay|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Open|||25:TimeOfDay.me.time_of_day|Decided",
            "Flow_FreeAllIdlePoints|CampaignMutation|NoPlayer|Synchronous|Open|||55:data.SetParam(|Decided",
            "Flow_FromIListToList|Query|NoPlayer|Synchronous|Open|||18:_out_list|Decided",
            "Flow_GDPointTagStartsWith|Query+ControlFlow|NoPlayer|Synchronous|Open|||29:gd_tag.StartsWith(|Decided",
            "Flow_GJAnimRandomTriggerEnable|SharedPresentation|NoPlayer|Synchronous|Open|||29:SetRollActive(|Decided",
            "Flow_GenerateSoul|CampaignMutation|ContextWgoOnly|Synchronous|Open|||40:RemoveBodyPartFromBody(|Decided",
            "Flow_GetAvailableTavernIdlePoints|Query|NoPlayer|Synchronous|Open|||27:WorldMap.GetGDPointByGDTag(|Decided",
            "Flow_GetBodyFromInventory|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||45:body_item|Decided",
            "Flow_GetChurchPrayPlace|CampaignMutation|NoPlayer|Synchronous|Open|||20:PrayLogics.GetPrayPlace(|Decided",
            "Flow_GetCopyOfWGOParams|Query|ContextWgoOnly|Synchronous|Open|||19:GetParams().Clone(|Decided",
            "Flow_GetCrafteryWGO|Query|NoPlayer|Synchronous|Open|||18:GetCrafteryWGO(|Decided",
            "Flow_GetCurGDPoint|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||29:cur_gd_point|Decided",
            "Flow_GetCurWGO|Query|ContextWgoOnly|Synchronous|Open|||20:base.wgo|Decided",
            "Flow_GetCurrentWGO|Query|ContextWgoOnly|Synchronous|Open|||20:current_wgo|Decided",
            "Flow_GetCustomTag|Query|ContextWgoOnly|Synchronous|Open|||28:custom_tag|Decided",
            "Flow_GetDayN|Query|NoPlayer|Synchronous|Open|||31:save.day|Decided",
            "Flow_GetDayOfWeek|Query+ControlFlow|NoPlayer|Synchronous|Open|||26:day_of_week|Decided",
            "Flow_GetDirection|Query|ContextWgoOnly|Synchronous|Open|||34:direction.ToDirection(|Decided",
            "Flow_GetFishingPoint|Query|ContextWgoOnly|Synchronous|Open|||17:fishing_point_tag|Decided",
            "Flow_GetGarryWashTalkPos|Query|LocalPlayerRead|Synchronous|Open|||20:garry_wash_talk_pos|Decided",
            "Flow_GetIdlePoint|CampaignMutation|ContextWgoOnly|Synchronous|Open|||96:.SetParam(|Decided",
            "Flow_GetItemParam|Query|NoPlayer|Synchronous|Open|||27:.GetParam(|Decided",
            "Flow_GetLinkedWorker|Query|ContextWgoOnly|Synchronous|Open|||19:linked_worker|Decided",
            "Flow_GetNullGameObject|Query|NoPlayer|Synchronous|Open|||18:Invoke()|Decided",
            "Flow_GetObjectsInZone|Query|NoPlayer|Synchronous|Open|||39:GetZoneWGOs(|Decided",
            "Flow_GetOverhead|Query+ControlFlow|LocalPlayerRead|Synchronous|Partial|Patches/LocalCoop/LocalCoopDialoguePatches.cs#typeof(FlowCanvas.Nodes.Flow_GetOverhead)||23:GetOverheadItem(|Decided",
            "Flow_GetPlayer|Query|LocalPlayerRead|Synchronous|Partial|Patches/LocalCoop/LocalCoopDialoguePatches.cs#typeof(FlowCanvas.Nodes.Flow_GetPlayer)||20:MainGame.me.player|Decided",
            "Flow_GetPlayerParam|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/PlayerParamPureReadPatches.cs#typeof(Flow_GetPlayerParam)||20:player.GetParam(|Decided",
            "Flow_GetPlayerParamInt|Query|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/PlayerParamPureReadPatches.cs#typeof(Flow_GetPlayerParamInt)||20:player.GetParamInt(|Decided",
            "Flow_GetQualityOfZone|Query|NoPlayer|Synchronous|Open|||24:GetTotalQuality(|Decided",
            "Flow_GetRandomString|Query|NoPlayer|Synchronous|Open|||41:random_string|Decided",
            "Flow_GetRefugee|Query|NoPlayer|Synchronous|Open|||17:active_refugee_list|Decided",
            "Flow_GetRefugeesHomeGDTag|Query|ContextWgoOnly|Synchronous|Open|||20:GetRefugeesHomeGDTag(|Decided",
            "Flow_GetSecondsToTheMidnight|Query|NoPlayer|Synchronous|Open|||18:GetSecondsToTheMidnight(|Decided",
            "Flow_GetSoulItemFromInventory|Query|ContextWgoOnly|Synchronous|Open|||26:GetItemOfType(|Decided",
            "Flow_GetSpawnedRefugeeWGOList|Query|NoPlayer|Synchronous|Open|||21:GetSpawnedRefugeeList(|Decided",
            "Flow_GetStockWGO|Query|NoPlayer|Synchronous|Open|||27:GDPoint.GetIdlePrefix(|Decided",
            "Flow_GetTimeOfDay|Query+ControlFlow|NoPlayer|Synchronous|Open|||25:GetTimeK(|Decided",
            "Flow_GetWGOItemList|Query|ContextWgoOnly|Synchronous|Open|||31:data.inventory|Decided",
            "Flow_GetWGOObjId|Query|ContextWgoOnly|Synchronous|Open|||27:obj_id|Decided",
            "Flow_GetWGOParam|Query|ContextWgoOnly|Synchronous|Open|||25:wgo.GetParam(|Decided",
            "Flow_GoTo|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous+LatentOutput|Open|||80:character.GoTo(|Decided",
            "Flow_HUDEnable|SharedPresentation|NoPlayer|Synchronous|Open|||18:EnableHUD(|Decided",
            "Flow_HasEquippedItem|Query+ControlFlow|LocalPlayerRead|Synchronous|Open|||21:GetEquippedItem(|Decided",
            "Flow_HasItemCountInInventory|Query|ContextWgoOnly|Synchronous|Open|||49:GetItemsCount(|Decided",
            "Flow_HasItemInInventory|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||49:HasItemInInventory(|Decided",
            "Flow_HasItemInItemsInventory|Query+ControlFlow|NoPlayer|Synchronous|Open|||48:HasItemInInventory(|Decided",
            "Flow_HideGameGUI|InitiatorOnlyUi|LocalPlayerRead|Synchronous|Open|||17:game_gui.Hide(|Decided",
            "Flow_HideRelationGUI|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||18:relation.Hide(|Decided",
            "Flow_InitChurchPray|CampaignMutation|NoPlayer|Synchronous|Open|||17:PrayLogics.InitPrayPlacesList(|Decided",
            "Flow_IsCraftUnlocked|Query+ControlFlow|NoPlayer|Synchronous|Open|||24:unlocked_crafts.Contains(|Decided",
            "Flow_IsCurGDPointIsIdlePoint|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||37:TryParseIdlePointTag(|Decided",
            "Flow_IsDLCAvailable|Query+ControlFlow|NoPlayer|Synchronous|Open|||24:DLCEngine.IsDLCAvailable(|Decided",
            "Flow_IsDungeonLvlCompleted|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DungeonCompletionQueryPatches.cs#typeof(Flow_IsDungeonLvlCompleted)||27:UpdateDungeonState(|Decided",
            "Flow_IsGDPointEnable|Query|NoPlayer|Synchronous|Open|||23:activeSelf|Decided",
            "Flow_IsGlobalCraftControlEnabled|Query+ControlFlow|NoPlayer|Synchronous|Open|||22:GlobalCraftControlGUI.is_global_control_active|Decided",
            "Flow_IsItemWorkerZombie|Query+ControlFlow|NoPlayer|Synchronous|Open|||16:is_worker|Decided",
            "Flow_IsKnownWorldZone|Query+ControlFlow|NoPlayer|Synchronous|Open|||39:known_world_zones.Contains(|Decided",
            "Flow_IsPlayerEnable|Query+ControlFlow|LocalPlayerRead|Synchronous|Open|||20:GS.IsPlayerEnable(|Decided",
            "Flow_IsTechUnlocked|Query+ControlFlow|NoPlayer|Synchronous|Open|||24:unlocked_techs.Contains(|Decided",
            "Flow_IsWGOInRange|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||34:IsInRange(|Decided",
            "Flow_IsWGOInStock|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||23:WorldMap.GetGDPointByGDTag(|Decided",
            "Flow_IsWGONotNull|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||21:par_wgo.value|Decided",
            "Flow_IsWGOsListNotNull|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||22:par_wgo.value|Decided",
            "Flow_ItemNameCompare|Query+ControlFlow|NoPlayer|Synchronous|Open|||20:in_item.value|Decided",
            "Flow_LastLetterAorB|Query+ControlFlow|NoPlayer|Synchronous|Open|||27:last_letter_is_A|Decided",
            "Flow_LazyInput|Query+ControlFlow|NoPlayer|LatentOutput|Open|||33:LazyInput.GetKeyDown(|Decided",
            "Flow_LoadDungeon|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/DungeonLoadPatches.cs#typeof(Flow_LoadDungeon)||20:TeleportToDungeonLevel(|Decided",
            "Flow_LoadSubscene|CampaignMutation+SharedPresentation|LocalPlayerRead|LatentOutput|Open|||54:SubsceneLoadManager.Load(|Decided",
            "Flow_LoadSubsceneInBackGround|CampaignMutation|NoPlayer|Synchronous+LatentOutput|Open|||21:SubsceneLoadManager.Load(|Decided",
            "Flow_LockCraft|CampaignMutation|NoPlayer|Synchronous|Open|||18:LockCraft(|Decided",
            "Flow_LockCraftList|CampaignMutation|NoPlayer|Synchronous|Open|||20:LockCraftForever(|Decided",
            "Flow_LockTeleports|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_LockTeleports)||20:player.data.SetParam(|Decided",
            "Flow_LowpassSFX|SharedPresentation|NoPlayer|Synchronous|Open|||18:mixer.SetFloat(|Decided",
            "Flow_MoveWithCustomAnimation|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous+LatentOutput|Open|||46:CurveMoveTo(|Decided",
            "Flow_MultiAnswer|CharacterMutation+InitiatorOnlyUi+ControlFlow|LocalPlayerWrite|Synchronous+LatentOutput|Open|||77:player.ShowMultianswer(|Decided",
            "Flow_MultipleAnswer|Query|NoPlayer|Synchronous|Open|||16:MultipleAnswerData(|Decided",
            "Flow_NearestDockPoint|Query|LocalPlayerRead|Synchronous|Open|||38:player.transform.position|Decided",
            "Flow_NextVariation|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||28:NextVariationRadiobutton(|Decided",
            "Flow_OpenAsChest|InitiatorOnlyUi|LocalPlayerRead|Synchronous|Open|||21:chest.Open(|Decided",
            "Flow_OpenCraft|InitiatorOnlyUi|ContextWgoOnly|Synchronous|Open|||18:OpenCraftGUI(|Decided",
            "Flow_OpenDungeonWindow|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||17:dungeon_window.Open(|Decided",
            "Flow_OpenLastPrayReport|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||17:pray_report.Open(|Decided",
            "Flow_OpenMap|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||17:game_gui.OpenAtTab(|Decided",
            "Flow_OpenMerchantTraidingResult|CampaignMutation+CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Open|||19:OpenMerchantTraidingResult(|Decided",
            "Flow_OpenOrganEnhancer|InitiatorOnlyUi|LocalPlayerRead|Synchronous|Open|||21:organ_enhancer_gui.Open(|Decided",
            "Flow_OpenTavernCashbox|CampaignMutation+CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/TavernSettlementPatches.cs#typeof(FlowCanvas.Nodes.Flow_OpenTavernCashbox)||19:OpenTavernCashbox(|Decided",
            "Flow_OpenTimeMachineGUI|CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Open|||21:time_machine_gui.Open(|Decided",
            "Flow_OvrMusic|SharedPresentation|NoPlayer|Synchronous|Open|||21:PlayOvrMusic(|Decided",
            "Flow_ParamCompare|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||31:.GetParam(|Decided",
            "Flow_ParamFlag|Query+ControlFlow|ContextWgoOnly|Synchronous|Open|||27:GetParamInt(|Decided",
            "Flow_PausePlaylist|SharedPresentation|NoPlayer|Synchronous|Open|||27:MasterAudio.PausePlaylist(|Decided",
            "Flow_PerspectiveTextGUI|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||22:OpenSlidingText(|Decided",
            "Flow_PlaceRoadForTent|CampaignMutation|ContextWgoOnly|Synchronous|Open|||20:PlaceRoadAndAuxiliaryForTent(|Decided",
            "Flow_PlayAmbient|SharedPresentation|NoPlayer|Synchronous|Open|||26:MasterAudio.TriggerPlaylistClip(|Decided",
            "Flow_PlayMusic|Query|NoPlayer|Synchronous|Open|||21:flow_out.Call(f)|Decided",
            "Flow_PlaySound|SharedPresentation|NoPlayer|Synchronous|Open|||20:MasterAudio.PlaySound(|Decided",
            "Flow_PlayerEnable|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||20:GS.SetPlayerEnable(|Decided",
            "Flow_PlayerFlag|Query+ControlFlow|LocalPlayerRead|Synchronous|Open|||20:player.GetParamInt(|Decided",
            "Flow_PlayerParamCompare|Query+ControlFlow|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/PlayerParamCompareFlowPatches.cs#typeof(Flow_PlayerParamCompare)||22:MainGame.me.player|Decided",
            "Flow_PlayerParamCompareInt|Query+ControlFlow|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/PlayerParamCompareFlowPatches.cs#typeof(Flow_PlayerParamCompareInt)||22:MainGame.me.player|Decided",
            "Flow_PlayerThrowBody|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||19:ThrowBodyInRiver(|Decided",
            "Flow_PopRandomGOFromList|Query|NoPlayer|Synchronous|Open|||30:RemoveAt(|Decided",
            "Flow_PopRandomWGOFromList|Query|ContextWgoOnly|Synchronous|Open|||30:RemoveAt(|Decided",
            "Flow_PostRefreshZone|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Open|||21:PostRefreshZone(|Decided",
            "Flow_PrayForBuff|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|LatentOutput|Open|||18:DoPrayForBuff(|Decided",
            "Flow_PreRefreshZone|CampaignMutation|NoPlayer|Synchronous|Open|||21:PreRefreshZone(|Decided",
            "Flow_ProcessMerchantTraiding|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteFamilyPatches.cs#typeof(FlowCanvas.Nodes.Flow_ProcessMerchantTraiding)||68:data.RemoveItem(|Decided",
            "Flow_PutInventoryToZoneWGOs|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open||inventory|56:PutToAllPossibleInventoriesSmart(|Decided",
            "Flow_PutItemToZoneWGOs|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||48:PutToAllPossibleInventoriesSmart(|Decided",
            "Flow_RandomFloat|Query|NoPlayer|Synchronous|Open|||28:Random.Range(|Decided",
            "Flow_RandomIdlePointsGroup|Query|NoPlayer|Synchronous|Open|||23:Random.Range(|Decided",
            "Flow_RandomInt|Query|NoPlayer|Synchronous|Open|||28:Random.Range(|Decided",
            "Flow_RefugeeCooking|CampaignMutation|ContextWgoOnly|Synchronous|Open|||29:StartCooking(|Decided",
            "Flow_RefugeeParams|CampaignMutation|ContextWgoOnly|Synchronous|Open|||28:.SetParam(|Decided",
            "Flow_RemoveGhosts|CampaignMutation|NoPlayer|Synchronous|Open|||55:.DestroyMe(|Decided",
            "Flow_RemoveInteractionEvent|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/StoryFlowSharedWritePatches.cs#typeof(Flow_RemoveInteractionEvent)|custom_interaction_events|25:custom_interaction_events.Remove(|Decided",
            "Flow_RemoveItemFromInventory|CampaignMutation|ContextWgoOnly|Synchronous|Open|||36:data.RemoveItem(|Decided",
            "Flow_RemoveItemFromItemsInventory|CampaignMutation|NoPlayer|Synchronous|Open|||35:.RemoveItem(|Decided",
            "Flow_RemoveLocalWeatherState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||33:TryRemoveLocalWeatherState(|Decided",
            "Flow_RemoveNPCToStock|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||40:OnCameToGDPoint(|Decided",
            "Flow_RemoveOneTimeCraft|CampaignMutation|NoPlayer|Synchronous|Open||completed_one_time_crafts|19:completed_one_time_crafts.Remove(|Decided",
            "Flow_RemoveZombieWorkerToStock|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerFlowRemovalPatches.cs#typeof(Flow_RemoveZombieWorkerToStock)||26:WorldMap.RemoveZombieWorkerToStock(|Decided",
            "Flow_RendomFlow|Query+ControlFlow|NoPlayer|Synchronous|Open|||21:Random.Range(|Decided",
            "Flow_ResetAnimator|SharedPresentation|ContextWgoOnly|Synchronous|Open|||22:ResetAnimator(|Decided",
            "Flow_ResetItemCooldown|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_ResetItemCooldown)||18:player.SetParam(|Decided",
            "Flow_RevealCrafth|CampaignMutation+InitiatorOnlyUi|LocalPlayerRead|Synchronous+LatentOutput|Partial|Patches/Online/Progression/StoryFlowSharedWritePatches.cs#typeof(Flow_RevealCrafth)|completed_one_time_crafts|43:completed_one_time_crafts.Add(|Decided",
            "Flow_RevealTech|CampaignMutation+InitiatorOnlyUi|LocalPlayerRead|Synchronous+LatentOutput|Open|||21:RevealHiddenTech(|Decided",
            "Flow_RunScript|ControlFlow|NoPlayer|Synchronous+LatentOutput+NestedScript+GlobalEvent|Open|||28:GS.RunFlowScript(|Decided",
            "Flow_SaveAndExitDungeon|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous+LatentOutput+NativeTimer|Partial|Patches/Online/Progression/DungeonExitPatches.cs#typeof(Flow_SaveAndExitDungeon)||34:TeleportWithFade(|Decided",
            "Flow_SetAnimatorParam|SharedPresentation|ContextWgoOnly|Synchronous|Open|||46:animator.SetFloat(|Decided",
            "Flow_SetCampAlarichMusic|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||19:SetCampMusicAlarich(|Decided",
            "Flow_SetCarryingItem|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||40:SetCarryingItem(|Decided",
            "Flow_SetCharacterDirection|SharedPresentation|ContextWgoOnly|Synchronous|Open|||40:character.LookAt(|Decided",
            "Flow_SetCustomTag|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteCustomTagPatches.cs#typeof(Flow_SetCustomTag)||28:.custom_tag|Decided",
            "Flow_SetCustomVariation|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||69:variationsSet.variation|Decided",
            "Flow_SetDurabilityFoItems|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteFamilyPatches.cs#typeof(FlowCanvas.Nodes.Flow_SetDurabilityFoItems)||38:item.durability|Decided",
            "Flow_SetEnvironmentPreset|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||20:SetEnvironmentPreset(|Decided",
            "Flow_SetGameResToWGO|CampaignMutation|ContextWgoOnly|Synchronous|Open|||21:data.SetParam(|Decided",
            "Flow_SetInventorySize|CampaignMutation|ContextWgoOnly|Synchronous|Open|||27:SetInventorySize(|Decided",
            "Flow_SetOverhead|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||24:SetOverheadItem(|Decided",
            "Flow_SetPlayerAnimatorState|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||20:SetGlobalState(|Decided",
            "Flow_SetPlayerParam|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_SetPlayerParam)||20:player.SetParam(|Decided",
            "Flow_SetPseudoTime|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||21:TimeOfDay.me.time_of_day|Decided",
            "Flow_SetSkinToWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||20:.ApplySkin(|Decided",
            "Flow_SetTaskState|CampaignMutation+SharedPresentation+InitiatorOnlyUi|LocalPlayerRead|Synchronous+LatentOutput|Open|||35:save.SetTaskState(|Decided",
            "Flow_SetTime|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Open|||19:SetTimeK(|Decided",
            "Flow_SetVariationByIndex|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||28:SetVariationByIndex(|Decided",
            "Flow_SetWGOParam|CampaignMutation|ContextWgoOnly|Synchronous|Open|||27:.SetParam(|Decided",
            "Flow_SetWGOScale|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/SceneWriteScalePatches.cs#typeof(Flow_SetWGOScale)||40:localScale|Decided",
            "Flow_SetWGOState|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||28:gameObject.SetActive(|Decided",
            "Flow_SetWGOsListParam|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||34:.SetParam(|Decided",
            "Flow_SetWGOsListState|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||33:gameObject.SetActive(|Decided",
            "Flow_SetWeather|Query|NoPlayer|Synchronous|Open|||24:flow_out.Call(f)|Decided",
            "Flow_SetWeatherForced|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||31:forced_value|Decided",
            "Flow_SetWeatherGlobalState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||18:SetEngineGlobalState(|Decided",
            "Flow_SetWeatherImmediate|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||30:SetValueImmediate(|Decided",
            "Flow_ShowEndingTitles|CampaignMutation+SharedPresentation+InitiatorOnlyUi+ControlFlow|NoPlayer|Synchronous|Open|||17:StopPlayingGame(|Decided",
            "Flow_ShowIllustration|SharedPresentation|NoPlayer|Synchronous|Open|||20:ShowIllustration(|Decided",
            "Flow_ShowIntro|SharedPresentation|NoPlayer|Synchronous+LatentOutput|Open|||22:Intro.ShowIntro(|Decided",
            "Flow_ShowNPCsList|InitiatorOnlyUi|NoPlayer|Synchronous|Open|||17:game_gui.OpenAtTab(|Decided",
            "Flow_ShowSubtitle|SharedPresentation|NoPlayer|Synchronous+LatentOutput+NativeTimer|Open|||34:illustrations_gui.SetText(|Decided",
            "Flow_ShowTextWindow|InitiatorOnlyUi|NoPlayer|Synchronous+LatentOutput|Open|||30:text_window.Open(|Decided",
            "Flow_ShowWGOQuality|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_ShowWGOQuality)||19:player.data.SetParam(|Decided",
            "Flow_SmartRes|Query|NoPlayer|Synchronous|Open|||25:GameResAtom(|Decided",
            "Flow_SpawnNPC|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous+LatentOutput+NativeTimer|Open|||30:GS.Spawn(|Decided",
            "Flow_SpawnNPCFromStock|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||55:OnCameToGDPoint(|Decided",
            "Flow_SpawnNewWorker|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Gameplay/ZombieWorkerFlowSpawnPatches.cs#typeof(Flow_SpawnNewWorker)||55:CreateNewWorker(|Decided",
            "Flow_SpawnNextRefugee|CampaignMutation|NoPlayer|Synchronous|Open|||28:SpawnNextRefugeeAtTransform(|Decided",
            "Flow_SpawnNextRefugeeFromCraft|CampaignMutation|NoPlayer|Synchronous|Open|||27:SpawnNextRefugeeAtTransformFromCraft(|Decided",
            "Flow_SpawnTavernVisitor|CampaignMutation|NoPlayer|Synchronous|Open|||34:AddNewVisitor(|Decided",
            "Flow_SpawnWGO|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DungeonFlowSpawnPatches.cs#typeof(Flow_SpawnWGO)||25:GS.Spawn(|Decided",
            "Flow_SpawnWSO|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DungeonFlowSpawnPatches.cs#typeof(Flow_SpawnWSO)||37:Instantiate<WorldSimpleObject>(|Decided",
            "Flow_SpawnZombieWorkerFromStock|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||24:WorldMap.SpawnZombieWorkerFromStock(|Decided",
            "Flow_SpreadFaithIncome|CampaignMutation|ContextWgoOnly|Synchronous|Open|||20:PrayLogics.SpreadFaithIncome(|Decided",
            "Flow_SpreadMoneyIncome|CampaignMutation|ContextWgoOnly|Synchronous|Open|||21:PrayLogics.SpreadMoneyIncome(|Decided",
            "Flow_StartCampLive|CampaignMutation+CharacterMutation|LocalPlayerWrite|Synchronous|Open|||21:StartCampLive(|Decided",
            "Flow_StartCraftByName|CampaignMutation|ContextWgoOnly|Synchronous|Open|||32:TryStartCraft(|Decided",
            "Flow_StartCraftWGO|CampaignMutation|ContextWgoOnly|Synchronous|Open|||26:craft.Craft(|Decided",
            "Flow_StartCraftWGOsList|CampaignMutation|ContextWgoOnly|Synchronous|Open|||32:craft.Craft(|Decided",
            "Flow_StartFishing|CharacterMutation+SharedPresentation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Open|||24:fishing.Open(|Decided",
            "Flow_StartQuest|CampaignMutation|NoPlayer|Synchronous|Open|||26:quests.StartQuest(|Decided",
            "Flow_StopAnyMovement|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||22:StopMovement(|Decided",
            "Flow_StopCraft|CampaignMutation|ContextWgoOnly|Synchronous|Open|||23:CancelRemovalCraft(|Decided",
            "Flow_StopFollowWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||27:StopTargetFollowing(|Decided",
            "Flow_StopSound|SharedPresentation|NoPlayer|Synchronous|Open|||26:MasterAudio.StopAllOfSound(|Decided",
            "Flow_StoreEnvironmentEngineState|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||25:StoreEnvironmentEngineState(|Decided",
            "Flow_StoreEnvironmentPreset|CampaignMutation+SharedPresentation|NoPlayer|Synchronous|Open|||25:StoreEnvironmentPreset(|Decided",
            "Flow_StoreObject|Query|NoPlayer|Synchronous|Open|||19:in_object.value|Decided",
            "Flow_Talk|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous+LatentOutput|Open|||64:obj_wgo.Say(|Decided",
            "Flow_TavernEngineAddGDPoint|CampaignMutation|NoPlayer|Synchronous|Open|||25:players_tavern_engine.AddGDPoint(|Decided",
            "Flow_TavernEngineGetGDPointsForEvent|Query|LocalPlayerRead|Synchronous|Open|||34:EvaluateFloat(|Undecided",
            "Flow_TavernEngineGetIdlePoint|CampaignMutation|ContextWgoOnly|Synchronous|Partial|Patches/Online/Progression/TavernIdleLockPatches.cs#typeof(FlowCanvas.Nodes.Flow_TavernEngineGetIdlePoint)||30:TryGetAvailablePoint(|Decided",
            "Flow_TavernEngineNeedToSpawn|Query+ControlFlow|NoPlayer|Synchronous|Open|||21:players_tavern_engine.locks.Count|Decided",
            "Flow_TavernEngineRemoveVisitors|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/SceneWriteTavernEventPatches.cs#typeof(FlowCanvas.Nodes.Flow_TavernEngineRemoveVisitors)||24:TemporarilyRemoveVisitors(|Decided",
            "Flow_TavernEventReport|CampaignMutation+CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Gameplay/TavernSettlementPatches.cs#typeof(FlowCanvas.Nodes.Flow_TavernEventReport)||34:OpenPlayersTavernEventResult(|Decided",
            "Flow_TavernEventSpawnVisitors|CampaignMutation+SharedPresentation|LocalPlayerRead|Synchronous|Partial|Patches/Online/Progression/SceneWriteTavernEventPatches.cs#typeof(FlowCanvas.Nodes.Flow_TavernEventSpawnVisitors)||72:GS.Spawn(|Undecided",
            "Flow_TavernWGOsClear|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/SceneWriteFamilyPatches.cs#typeof(FlowCanvas.Nodes.Flow_TavernWGOsClear)||20:WorldMap.DeleteWGO(|Decided",
            "Flow_TeleportToWGO|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous+LatentOutput|Open|||48:TeleportWithFade(|Decided",
            "Flow_TeleportWGOToGDPoint|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||28:TeleportToGDPoint(|Decided",
            "Flow_TimeEnable|CampaignMutation|NoPlayer|Synchronous|Open|||19:EnableTime(|Decided",
            "Flow_TransformedGetWorker|CampaignMutation|ContextWgoOnly|Synchronous|Open|||65:Worker.TransformWorker(|Decided",
            "Flow_TransitionToSnapshot|SharedPresentation|NoPlayer|Synchronous|Open|||23:SmartAudioEngine.me.TransitionToSnapshot(|Decided",
            "Flow_TriggerAnimation|SharedPresentation|ContextWgoOnly|Synchronous+LatentOutput|Open|||24:TriggerSmartAnimation(|Decided",
            "Flow_TriggerSinShardCharge|SharedPresentation|LocalPlayerRead|Synchronous|Open|||20:player.TriggerSmartAnimation(|Decided",
            "Flow_TryFreeIdlePoint|CampaignMutation|ContextWgoOnly|Synchronous|Open|||43:data.SetParam(|Decided",
            "Flow_TryGetCurrentDungeonLevelNum|Query+ControlFlow|NoPlayer|Synchronous|Open|||27:cur_dungeon_preset.dungeon_level|Decided",
            "Flow_TryLoadNextDungeonLevel|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous+LatentOutput+NativeTimer|Partial|Patches/Online/Progression/DungeonNextFloorPatches.cs#typeof(Flow_TryLoadNextDungeonLevel)||38:TeleportToDungeonLevel(|Decided",
            "Flow_TryRemoveStackedChurchVisitors|CampaignMutation|NoPlayer|Synchronous|Partial|Patches/Online/Progression/SceneWriteChurchPatches.cs#typeof(Flow_TryRemoveStackedChurchVisitors)||17:TryRemoveStackedChurchVisitors(|Decided",
            "Flow_TrySetAnchorToChar|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||38:SetAnchor(|Decided",
            "Flow_TrySpawnGhosts|CampaignMutation|NoPlayer|Synchronous|Open|||45:WorldMap.SpawnWGO(|Decided",
            "Flow_TutorialWindow|CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|LatentOutput|Open|||18:tutorial.Open(|Decided",
            "Flow_UnloadLastSubscene|CampaignMutation+CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous+LatentOutput|Open|||87:SubsceneLoadManager.UnloadLastScene(|Decided",
            "Flow_UnloadLastSubsceneWithoutFade|CampaignMutation|NoPlayer|Synchronous|Open|||19:SubsceneLoadManager.UnloadLastScene(|Decided",
            "Flow_UnlockCraft|CampaignMutation|NoPlayer|Synchronous|Open|||18:save.UnlockCraft(|Decided",
            "Flow_UnlockPhrase|CampaignMutation|NoPlayer|Synchronous|Open|||18:save.UnlockPhrase(|Decided",
            "Flow_UnlockTech|CampaignMutation+InitiatorOnlyUi|LocalPlayerRead|Synchronous+LatentOutput|Open|||22:save.UnlockTech(|Decided",
            "Flow_UnlockTechBranch|CampaignMutation|NoPlayer|Synchronous|Open|||18:save.UnlockTechBranch(|Decided",
            "Flow_UnloopParticlAndDeleteWGO|CampaignMutation+SharedPresentation|ContextWgoOnly|Synchronous|Open|||24:DoDelete(|Decided",
            "Flow_UpdateIngameProgressBar|SharedPresentation|ContextWgoOnly|Synchronous|Open|||32:UpdateBar(|Decided",
            "Flow_UpdateRefugeeHappiness|CampaignMutation|NoPlayer|Synchronous|Open|||26:UpdateRefugeeCampValues(|Decided",
            "Flow_UpdateRoundAndSort|SharedPresentation|ContextWgoOnly|Synchronous|Open|||33:DoUpdateStuff(|Decided",
            "Flow_UseItemFromInventory|CharacterMutation|LocalPlayerWrite|Synchronous|Partial|Patches/Online/Progression/ObserverReplayFlowPatches.cs#typeof(Flow_UseItemFromInventory)||27:player.UseItemFromInventory(|Decided",
            "Flow_Vendor|CharacterMutation+InitiatorOnlyUi|LocalPlayerWrite|Synchronous+LatentOutput|Open|||28:vendor.Open(|Decided",
            "Flow_WaitDay|CampaignMutation+SharedPresentation|NoPlayer|Synchronous+LatentOutput+NativeTimer|Open|||20:TimeOfDay.me.time_of_day|Decided",
            "Flow_WaitForFlow|Query+ControlFlow|NoPlayer|Synchronous|Open|||33:CheckFlowsActivated()|Decided",
            "Flow_WaitObj|Query+ControlFlow|NoPlayer|Synchronous+LatentOutput+NativeTimer|Open|||21:par_o.value|Decided",
            "Flow_add_player_param_after_hp_0_k|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||28:player.AddToParams(|Undecided",
            "PlayerSteppedOnShit|CharacterMutation+SharedPresentation|LocalPlayerWrite|Synchronous|Open|||22:SetMovementModifiers(|Decided",
            "StartDelayedEvent|ControlFlow|NoPlayer|LatentOutput|Open|||19:StartCoroutine(|Decided"
        };

        // Declared after the table it parses: within one part of a class the
        // field initializers run in textual order.
        private static readonly FlowNodeSet FlowNodes = BuildFlowNodes(FlowNodeTable);

        /// <summary>
        /// One parsed Flow node table. Like every table of the catalog, one
        /// with any violation holds no rows at all.
        /// </summary>
        private sealed class FlowNodeSet
        {
            internal FlowNodeSet(ScriptFlowNodeRule[] rules, Dictionary<string, ScriptFlowNodeRule> index,
                string violation)
            {
                Rules = rules;
                Index = index;
                Violation = violation;
            }

            internal ScriptFlowNodeRule[] Rules { get; }
            internal Dictionary<string, ScriptFlowNodeRule> Index { get; }
            internal string Violation { get; }
        }

        /// <summary>
        /// Looks one node up by its exact class name. An unknown name, and
        /// every name while the table fails review, is refused: the caller
        /// must treat an unclassified node as undecided, never as harmless.
        /// </summary>
        internal static bool TryGetFlowNode(string typeName, out ScriptFlowNodeRule rule)
        {
            return TryFindFlowNode(FlowNodes, typeName, out rule);
        }

        /// <summary>
        /// The same lookup against a supplied table, so the claim that a table
        /// with any violation answers nothing can be exercised. The rows are
        /// parsed and searched by the code that serves the production table.
        /// </summary>
        internal static bool TryGetFlowNode(string[] rows, string typeName, out ScriptFlowNodeRule rule)
        {
            return TryFindFlowNode(BuildFlowNodes(rows), typeName, out rule);
        }

        /// <summary>
        /// Looks a node up by the type name a serialized graph stores for it.
        /// </summary>
        internal static bool TryGetFlowNodeBySerializedType(string rawSerializedType,
            out ScriptFlowNodeRule rule)
        {
            rule = null;
            string name;
            return TryNormalizeNodeType(rawSerializedType, out name) && TryGetFlowNode(name, out rule);
        }

        private static bool TryFindFlowNode(FlowNodeSet set, string typeName, out ScriptFlowNodeRule rule)
        {
            rule = null;
            if (string.IsNullOrEmpty(typeName) || typeName.Length > MaxNameLength)
                return false;
            return set.Index.TryGetValue(typeName, out rule);
        }

        /// <summary>
        /// Reduces the type name a serialized graph stores to the class name
        /// the table is keyed by. A graph stores most nodes as
        /// <c>SimplexNodeWrapper`1[[Actual.Type, Assembly, ...]]</c>; the
        /// wrapper says nothing about what the node does, so it is removed
        /// first and only then are the remaining generic arguments dropped.
        /// Doing that in the other order would truncate a wrapped generic node
        /// into a name that is neither the wrapper nor the class.
        /// <para>
        /// The rule is the one the item-producer source audit applies, with
        /// two deliberate differences: <c>RelayValueOutput</c> is unwrapped
        /// like <c>RelayValueInput</c>, and anything the audit would pass
        /// through as it is (an empty name, an over-long one, more wrappers
        /// than the bound, a result that fails the name rule) is refused
        /// here. A refusal means undecided, never harmless.
        /// </para>
        /// </summary>
        internal static bool TryNormalizeNodeType(string rawSerializedType, out string name)
        {
            name = null;
            if (string.IsNullOrEmpty(rawSerializedType) || rawSerializedType.Length > MaxSerializedTypeLength)
                return false;
            string text = rawSerializedType;
            int unwrapped = 0;
            int prefixLength;
            while (TryMatchWrapperPrefix(text, out prefixLength))
            {
                if (unwrapped == MaxTypeUnwrapDepth)
                    return false;
                unwrapped++;
                text = text.Substring(prefixLength).Trim();
            }
            int tick = text.IndexOf('`');
            if (tick >= 0)
                text = text.Substring(0, tick);
            int cut = text.IndexOfAny(new[] { ',', ']' });
            if (cut >= 0)
                text = text.Substring(0, cut);
            int nested = text.LastIndexOf('+');
            if (nested >= 0)
                text = text.Substring(nested + 1);
            int qualifier = text.LastIndexOf('.');
            if (qualifier >= 0)
                text = text.Substring(qualifier + 1);
            if (!IsWellFormedName(text))
                return false;
            name = text;
            return true;
        }

        private static bool TryMatchWrapperPrefix(string text, out int length)
        {
            int start = text.StartsWith(NodeNamespacePrefix, StringComparison.Ordinal)
                ? NodeNamespacePrefix.Length
                : 0;
            if (HasAt(text, start, SimplexWrapperPrefix))
            {
                length = start + SimplexWrapperPrefix.Length;
                return true;
            }
            if (HasAt(text, start, RelayInputPrefix))
            {
                length = start + RelayInputPrefix.Length;
                return true;
            }
            if (HasAt(text, start, RelayOutputPrefix))
            {
                length = start + RelayOutputPrefix.Length;
                return true;
            }
            length = 0;
            return false;
        }

        private static bool HasAt(string text, int start, string token)
        {
            return text.Length - start >= token.Length &&
                string.CompareOrdinal(text, start, token, 0, token.Length) == 0;
        }

        /// <summary>Every classified node, in ordinal name order.</summary>
        internal static ScriptFlowNodeRule[] GetFlowNodes()
            => (ScriptFlowNodeRule[])FlowNodes.Rules.Clone();

        /// <summary>The declared rows as text, for a comparison with the source.</summary>
        internal static string[] GetFlowNodeTable()
            => (string[])FlowNodeTable.Clone();

        /// <summary>
        /// Checks a table of Flow node rows. The production table is checked
        /// through <see cref="Validate"/>; this overload exists so the refusal
        /// of each malformed row class can be exercised without editing it.
        /// </summary>
        internal static bool ValidateFlowNodes(string[] rows, out string firstViolation)
        {
            ScriptFlowNodeRule[] rules;
            return TryReadFlowNodes(rows, out rules, out firstViolation);
        }

        /// <summary>
        /// Parses a table of Flow node rows and hands back what a caller of
        /// that table would be able to see. On any violation that is an empty
        /// array, never the rows that parsed before the bad one.
        /// </summary>
        internal static bool TryReadFlowNodes(string[] rows, out ScriptFlowNodeRule[] rules,
            out string firstViolation)
        {
            FlowNodeSet set = BuildFlowNodes(rows);
            rules = (ScriptFlowNodeRule[])set.Rules.Clone();
            firstViolation = set.Violation;
            return firstViolation == null;
        }

        /// <summary>
        /// Parses and checks one Flow node row: the shared columns and rules
        /// first, then the three columns and the rules only a node has.
        /// </summary>
        internal static bool TryParseFlowNode(string row, out ScriptFlowNodeRule node, out string violation)
        {
            node = null;
            ScriptEffectRule rule;
            string[] columns;
            if (!TryParseRule(row, FlowNodeColumnCount, out rule, out columns, out violation))
                return false;
            string directWrite = columns[DirectWriteColumn];
            if (directWrite.Length > 0 && !IsDirectWriteCollection(directWrite))
            {
                violation = rule.Name + " names unknown direct-write collection '" + directWrite + "'";
                return false;
            }
            int evidenceLine;
            string evidenceToken;
            if (!TryParseEvidence(columns[EvidenceColumn], out evidenceLine, out evidenceToken))
            {
                violation = rule.Name + " names malformed evidence '" + columns[EvidenceColumn] +
                    "'; the form is Line:Token";
                return false;
            }
            ScriptNodeReview review;
            if (!TryParseReview(columns[ReviewColumn], out review))
            {
                violation = rule.Name + " declares unknown review state '" + columns[ReviewColumn] + "'";
                return false;
            }
            var parsed = new ScriptFlowNodeRule(rule, directWrite, evidenceLine, evidenceToken, review);
            if (!ValidateFlowNode(parsed, out violation))
                return false;
            node = parsed;
            return true;
        }

        /// <summary>
        /// The rules a Flow node row must satisfy beyond the shared ones. Each
        /// refuses a combination that would make the row contradict itself.
        /// </summary>
        internal static bool ValidateFlowNode(ScriptFlowNodeRule node, out string violation)
        {
            if (node == null || node.Rule == null)
            {
                violation = "a flow node rule is missing";
                return false;
            }
            ScriptEffectRule rule = node.Rule;
            if (!ValidateRule(rule, out violation))
                return false;
            if (node.DirectWrite.Length > 0 && !IsDirectWriteCollection(node.DirectWrite))
            {
                violation = rule.Name + " names unknown direct-write collection '" + node.DirectWrite + "'";
                return false;
            }
            if (node.EvidenceLine < 1 || node.EvidenceLine > MaxEvidenceLine ||
                !IsWellFormedEvidenceToken(node.EvidenceToken))
            {
                violation = rule.Name + " carries no usable evidence";
                return false;
            }
            if (node.Review != ScriptNodeReview.Decided && node.Review != ScriptNodeReview.Undecided)
            {
                violation = rule.Name + " declares no review state or an undefined one";
                return false;
            }
            // The item list belongs to the expression evaluator; a node has
            // value ports and no such list.
            if (rule.PlayerBinding == ScriptPlayerBinding.ItemListOnly)
            {
                violation = rule.Name + " is a flow node and binds the expression item list";
                return false;
            }
            // A node's handler either reaches a flow output (or returns its
            // value) in the same call or does so later; a row must say which.
            if ((rule.Continuation & (ScriptContinuation.Synchronous | ScriptContinuation.LatentOutput)) == 0)
            {
                violation = rule.Name + " declares neither a synchronous nor a latent output";
                return false;
            }
            if (rule.Has(ScriptContinuation.NativeTimer) && !rule.Has(ScriptContinuation.LatentOutput))
            {
                violation = rule.Name + " schedules a native timer and declares nothing latent";
                return false;
            }
            if (rule.Has(ScriptEffects.Query) && (rule.Continuation & StartsOtherExecution) != 0)
            {
                violation = rule.Name + " is declared a query and starts other execution";
                return false;
            }
            if ((rule.Continuation & StartsOtherExecution) != 0 && !rule.Has(ScriptEffects.ControlFlow))
            {
                violation = rule.Name + " starts other execution and declares no control flow";
                return false;
            }
            // A direct write to a save collection is a campaign mutation by
            // definition, whatever else the node does.
            if (node.DirectWrite.Length > 0 && !rule.Has(ScriptEffects.CampaignMutation))
            {
                violation = rule.Name + " writes " + node.DirectWrite + " directly and declares no campaign mutation";
                return false;
            }
            // Every write through the local player is a character mutation
            // and nothing else is, so the two columns cannot disagree about
            // whether the acting character is changed.
            if (rule.Has(ScriptEffects.CharacterMutation) !=
                (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite))
            {
                violation = rule.Name + " must declare a character mutation exactly when it writes through " +
                    "the local player";
                return false;
            }
            // Enforcement is a claim about a known effect; an effect nobody
            // finished reading cannot be claimed as owned.
            if (node.Review == ScriptNodeReview.Undecided && rule.Status == ScriptCoverageStatus.Enforced)
            {
                violation = rule.Name + " is undecided and still claims enforced coverage";
                return false;
            }
            violation = null;
            return true;
        }

        /// <summary>
        /// The save collections a node is known to write without the native
        /// method that guards them. A name outside this list is refused so the
        /// column cannot become free text.
        /// </summary>
        internal static bool IsDirectWriteCollection(string name)
        {
            switch (name)
            {
                case "inventory":
                case "completed_one_time_crafts":
                case "custom_interaction_events":
                case "black_list_of_phrases":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Evidence is <c>Line:Token</c>: a 1-based line number written
        /// without a sign or leading zero, and text naming an identifier that
        /// must occur on that line of the node's decompiled source. Only the first separator
        /// splits, so a token may contain a colon.
        /// </summary>
        internal static bool TryParseEvidence(string text, out int line, out string token)
        {
            line = 0;
            token = null;
            if (string.IsNullOrEmpty(text))
                return false;
            int separator = text.IndexOf(EvidenceSeparator);
            if (separator < 1 || separator > 4 || separator == text.Length - 1 || text[0] == '0')
                return false;
            int value = 0;
            for (int i = 0; i < separator; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9')
                    return false;
                value = value * 10 + (c - '0');
            }
            string candidate = text.Substring(separator + 1);
            if (value < 1 || value > MaxEvidenceLine || !IsWellFormedEvidenceToken(candidate))
                return false;
            line = value;
            token = candidate;
            return true;
        }

        /// <summary>
        /// Printable ASCII without a space, a quote or the column separator,
        /// so a token survives the row text unchanged and cannot end a column,
        /// and holding an identifier of at least
        /// <see cref="MinEvidenceIdentifierLength"/> characters, so it names
        /// something instead of matching any line.
        /// </summary>
        internal static bool IsWellFormedEvidenceToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > MaxEvidenceTokenLength)
                return false;
            int run = 0;
            int longest = 0;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (c <= ' ' || c > '~' || c == '"' || c == ColumnSeparator)
                    return false;
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                // A digit continues an identifier and cannot start one.
                run = letter || (digit && run > 0) ? run + 1 : 0;
                if (run > longest)
                    longest = run;
            }
            return longest >= MinEvidenceIdentifierLength;
        }

        internal static bool TryParseReview(string text, out ScriptNodeReview review)
        {
            switch (text)
            {
                case "Decided": review = ScriptNodeReview.Decided; return true;
                case "Undecided": review = ScriptNodeReview.Undecided; return true;
                default: review = ScriptNodeReview.None; return false;
            }
        }

        /// <summary>
        /// Parses a whole Flow node table. Any violation empties it. The rows
        /// must be in strict ordinal name order: that gives the table one
        /// spelling, makes a duplicate impossible and keeps a diff of two
        /// versions readable.
        /// </summary>
        private static FlowNodeSet BuildFlowNodes(string[] rows)
        {
            string violation;
            ScriptFlowNodeRule[] rules;
            Dictionary<string, ScriptFlowNodeRule> index;
            if (!TryBuildFlowNodes(rows, out rules, out index, out violation))
            {
                return new FlowNodeSet(new ScriptFlowNodeRule[0],
                    new Dictionary<string, ScriptFlowNodeRule>(StringComparer.Ordinal), violation);
            }
            return new FlowNodeSet(rules, index, null);
        }

        private static bool TryBuildFlowNodes(string[] rows, out ScriptFlowNodeRule[] rules,
            out Dictionary<string, ScriptFlowNodeRule> index, out string violation)
        {
            rules = null;
            index = null;
            if (rows == null || rows.Length == 0)
            {
                violation = "the flow node table is empty";
                return false;
            }
            if (rows.Length > MaxFlowNodes)
            {
                violation = "the flow node table holds " + rows.Length + " rows; its capacity is " +
                    MaxFlowNodes;
                return false;
            }
            var parsedRules = new ScriptFlowNodeRule[rows.Length];
            var parsedIndex = new Dictionary<string, ScriptFlowNodeRule>(rows.Length, StringComparer.Ordinal);
            string previous = null;
            for (int i = 0; i < rows.Length; i++)
            {
                ScriptFlowNodeRule node;
                if (!TryParseFlowNode(rows[i], out node, out violation))
                    return false;
                if (previous != null && string.CompareOrdinal(previous, node.Name) >= 0)
                {
                    violation = node.Name + " is declared twice or out of ordinal order in the flow node table";
                    return false;
                }
                previous = node.Name;
                parsedIndex.Add(node.Name, node);
                parsedRules[i] = node;
            }
            rules = parsedRules;
            index = parsedIndex;
            violation = null;
            return true;
        }

        private static string DescribeFlowNodes()
        {
            ScriptFlowNodeRule[] nodes = FlowNodes.Rules;
            int query = 0, campaign = 0, character = 0, presentation = 0, ui = 0, controlFlow = 0;
            int playerRead = 0, playerWrite = 0, deferred = 0, directWrite = 0, undecided = 0;
            int open = 0, partial = 0, enforced = 0;
            for (int i = 0; i < nodes.Length; i++)
            {
                ScriptEffectRule rule = nodes[i].Rule;
                if (rule.Has(ScriptEffects.Query)) query++;
                if (rule.Has(ScriptEffects.CampaignMutation)) campaign++;
                if (rule.Has(ScriptEffects.CharacterMutation)) character++;
                if (rule.Has(ScriptEffects.SharedPresentation)) presentation++;
                if (rule.Has(ScriptEffects.InitiatorOnlyUi)) ui++;
                if (rule.Has(ScriptEffects.ControlFlow)) controlFlow++;
                if (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerRead) playerRead++;
                if (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite) playerWrite++;
                if (rule.Continuation != ScriptContinuation.Synchronous) deferred++;
                if (nodes[i].DirectWrite.Length > 0) directWrite++;
                if (nodes[i].Review == ScriptNodeReview.Undecided) undecided++;
                switch (rule.Status)
                {
                    case ScriptCoverageStatus.Open: open++; break;
                    case ScriptCoverageStatus.Partial: partial++; break;
                    case ScriptCoverageStatus.Enforced: enforced++; break;
                }
            }
            return "flow nodes=" + nodes.Length +
                " query=" + query +
                " campaign=" + campaign +
                " character=" + character +
                " presentation=" + presentation +
                " ui=" + ui +
                " control-flow=" + controlFlow +
                " local-player-read=" + playerRead +
                " local-player-write=" + playerWrite +
                " deferred=" + deferred +
                " direct-write=" + directWrite +
                " undecided=" + undecided +
                " open=" + open +
                " partial=" + partial +
                " enforced=" + enforced;
        }
    }
}
