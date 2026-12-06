using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One reviewed way a player's interaction or tool work reaches game state.
    ///
    /// Native <c>WorldGameObject.Interact</c> is one method with many outcomes:
    /// it may consume a queued story event, launch a FlowScript, open a menu or
    /// fall through to a component, and tool work reaches crafts, hit points and
    /// terminal transitions through calls of its own. "Is Interact
    /// host-authoritative" therefore has no single answer. Each value names one
    /// outcome so the answer is recorded per outcome, and a new outcome cannot
    /// appear without a row. The numbers are part of the contract: they are
    /// contiguous from one and never reused.
    /// </summary>
    internal enum InteractPath : byte
    {
        /// <summary>Not a path. The refused value; it never has a row.</summary>
        None = 0,

        /// <summary>The <c>interact_&lt;obj id&gt;</c> key-quest check that runs before the target's Interact.</summary>
        KeyQuestCheck = 1,

        /// <summary>The <c>disabled_interactions</c> gate that ends Interact with a refusal bubble.</summary>
        DisabledInteractionGate = 2,

        /// <summary>A non-NPC object with an attached script consumes its first queued one-shot event.</summary>
        AttachedScriptQueuedEvent = 3,

        /// <summary>The default <c>interaction</c> event fired into an attached script when no queued event is consumed.</summary>
        AttachedScriptDefaultEvent = 4,

        /// <summary>A client's interaction with the Donkey, which the host approves before the client runs it.</summary>
        NpcDonkeyRequest = 5,

        /// <summary>An NPC consumes its first queued one-shot event (intros and story hand-offs).</summary>
        NpcQueuedEvent = 6,

        /// <summary>A Craft-type object whose valid interaction launches a FlowScript instead of the craft menu.</summary>
        CraftInteractionScript = 7,

        /// <summary>The craft menu a Craft-type object opens through the component fallback.</summary>
        CraftStationMenu = 8,

        /// <summary>A RunScript-type object launches its valid interaction's FlowScript.</summary>
        RunScriptInteraction = 9,

        /// <summary>The build desk's first use: the tutorial opens, a player parameter and a queued event are consumed.</summary>
        BuilderFirstUseTutorial = 10,

        /// <summary>The build menu a Builder-type object opens.</summary>
        BuilderMenu = 11,

        /// <summary>A Chest-type object whose valid interaction launches a FlowScript instead of the chest menu.</summary>
        ChestInteractionScript = 12,

        /// <summary>The chest menu.</summary>
        ChestMenu = 13,

        /// <summary>The grave menu.</summary>
        GraveMenu = 14,

        /// <summary>A player starts work on an arbitrated craft station.</summary>
        StationStart = 15,

        /// <summary>A player's tool work advances the craft of an arbitrated station.</summary>
        StationWork = 16,

        /// <summary>The craft of an arbitrated station finishes and its results are produced.</summary>
        StationCompletion = 17,

        /// <summary>Craft work the station lease deliberately leaves out: graves, hidden crafts and mob timers.</summary>
        UnarbitratedCraftWork = 18,

        /// <summary>Tool work that lowers a target's hit points (digging, chopping, mining).</summary>
        HpToolWork = 19,

        /// <summary>The zero-hit-point terminal of the stock prologue <c>graved_skull</c>.</summary>
        ZeroHpTerminalStockSkull = 20,

        /// <summary>The zero-hit-point terminal of every other object.</summary>
        ZeroHpTerminalOther = 21,

        /// <summary>Tool work on an object that is being removed.</summary>
        RemovalWork = 22,

        /// <summary>The mod's own interaction with another player's avatar, which opens the trade prompt.</summary>
        PlayerTradePrompt = 23,

        /// <summary>Interact reached no script, menu or acting component.</summary>
        InertInteraction = 24
    }

    /// <summary>
    /// Who decides before a path changes state. Zero is the value a forgotten
    /// assignment produces, so an unreviewed path can never read as decided.
    /// </summary>
    internal enum InteractAuthority : byte
    {
        /// <summary>No decision recorded. Refused for every row.</summary>
        Undecided = 0,

        /// <summary>
        /// The path changes nothing another peer or a save could observe: it
        /// shows a bubble or opens a menu for the acting player. What the menu
        /// does afterwards belongs to that menu's own lane, not to this table.
        /// </summary>
        PresentationOnly = 1,

        /// <summary>
        /// The requester relays one operation; the host validates it, records
        /// it and executes the native terminal for the requesting actor.
        /// </summary>
        HostTerminalOperation = 2,

        /// <summary>
        /// The requester asks first and runs the native path itself only after
        /// the host approved that request.
        /// </summary>
        HostApprovedRequest = 3,

        /// <summary>
        /// The native path runs only for the actor that holds the host-granted
        /// lease of the station.
        /// </summary>
        HostStationLease = 4,

        /// <summary>
        /// The requester asks the host for an exclusive claim on one object
        /// before the native path runs. No path row uses it. The handler rows
        /// of an ordinary object's zero-health graph do: the host's death
        /// round picks the one game that runs the object's zero-health
        /// activity. (Drop pickup, which is decided by a claim too, is outside
        /// this table.)
        /// </summary>
        HostClaim = 5,

        /// <summary>
        /// The acting peer runs the native path for its own player and the
        /// result is replicated afterwards. No host decision precedes the
        /// change: this is the open authority gap, never a finished state.
        /// </summary>
        ReplicatedAfterLocalExecution = 6
    }

    /// <summary>
    /// How completely the code of this revision does what a row's authority
    /// says. This describes code that already exists elsewhere, as read by a
    /// reviewer; the table itself enforces nothing at runtime.
    /// </summary>
    internal enum InteractCoverageStatus : byte
    {
        /// <summary>Not a status. The value a forgotten assignment produces; refused.</summary>
        None = 0,

        /// <summary>
        /// The declared authority is what every peer does on this path. For a
        /// presentation-only row it means the path was reviewed as producing no
        /// shared or story state, so there is nothing for the host to decide.
        /// </summary>
        Enforced = 1,

        /// <summary>A host decision exists, but part of the path still bypasses it or lacks an operation receipt.</summary>
        Partial = 2,

        /// <summary>No host decision exists. The row is a recorded gap with a backlog item.</summary>
        Open = 3
    }

    /// <summary>
    /// Whose player the native effects of a path are applied to. Rewards,
    /// energy, tool wear and player parameters are per character, so executing
    /// a path "on the host" is only correct inside the requester's actor scope.
    /// </summary>
    internal enum InteractActorSource : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        None = 0,

        /// <summary>The acting peer runs the path for its own local player.</summary>
        ActingPeerLocalPlayer = 1,

        /// <summary>The host runs the path inside the requesting actor's scope, never as the host's own player.</summary>
        HostActorScope = 2
    }

    /// <summary>
    /// What a registered Harmony patch can do to the native call it targets.
    /// A patch that can skip or rewrite the call can change who is allowed to
    /// run a path, so the strongest effect of each site is part of the review.
    /// </summary>
    internal enum InteractPatchEffect : byte
    {
        /// <summary>Not recorded. Refused.</summary>
        None = 0,

        /// <summary>Runs before or after the native call, which always executes.</summary>
        WrapsNative = 1,

        /// <summary>Has a prefix that may skip the native call.</summary>
        MaySkipNative = 2,

        /// <summary>Has a transpiler that rewrites the native body.</summary>
        RewritesNative = 3
    }

    /// <summary>
    /// Fixed reasons a coverage table is rejected. They are bounded codes for
    /// a build-time contract check and never contain peer-controlled text.
    /// </summary>
    internal enum InteractCoverageFault : byte
    {
        None = 0,

        /// <summary>A table reference is missing.</summary>
        TableMissing = 1,

        /// <summary>There is not exactly one row per declared path.</summary>
        RowCountMismatch = 2,

        /// <summary>A row is not at its path's position, which also catches a duplicate, a missing or an undeclared path.</summary>
        RowOutOfOrder = 3,

        /// <summary>The native site is not written as <c>Type.Method</c>.</summary>
        NativeSiteMalformed = 4,

        /// <summary>The native site is not a watched native method, so patches on it would go unreviewed.</summary>
        NativeSiteUnwatched = 5,

        /// <summary>The authority is not a declared value.</summary>
        AuthorityUnknown = 6,

        /// <summary>The status is missing or not a declared value.</summary>
        StatusUnknown = 7,

        /// <summary>The actor source is missing or not a declared value.</summary>
        ActorSourceUnknown = 8,

        /// <summary>A path that produces no story state still has no recorded decision.</summary>
        PathUndecided = 9,

        /// <summary>A story-producing path is undecided or declared presentation-only.</summary>
        StoryWithoutDecision = 10,

        /// <summary>A path that produces no story state claims a host decision or a replication gap.</summary>
        PresentationClaimsAuthority = 11,

        /// <summary>A presentation-only row is not complete, or carries a handler, owner, lane or backlog item.</summary>
        PresentationCarriesMetadata = 12,

        /// <summary>A host-decision row is declared open.</summary>
        HostDecisionOpen = 13,

        /// <summary>A host-decision row has no canonical handler token.</summary>
        HandlerTokenInvalid = 14,

        /// <summary>Two rows share one handler token.</summary>
        HandlerTokenDuplicate = 15,

        /// <summary>A row without a host decision carries a handler token, which would imply a handler exists.</summary>
        HandlerTokenUnexpected = 16,

        /// <summary>A host-decision row names no owning type, or a row without a host decision names one.</summary>
        OwnerTypeInvalid = 17,

        /// <summary>A story-producing row names no replication lane.</summary>
        ReplicationLaneInvalid = 18,

        /// <summary>A path that runs locally and is replicated afterwards is declared enforced.</summary>
        ReplicatedDeclaredEnforced = 19,

        /// <summary>A partial or open row has no known backlog item, or an enforced row carries one.</summary>
        BacklogIdInvalid = 20,

        /// <summary>The actor source contradicts the authority.</summary>
        ActorSourceMismatch = 21,

        /// <summary>A watched native method is malformed, duplicated or out of order.</summary>
        WatchedMethodInvalid = 22,

        /// <summary>A patch site is malformed or targets a method that is not watched.</summary>
        PatchSiteInvalid = 23,

        /// <summary>The patch sites are not strictly ascending, which also catches a duplicate.</summary>
        PatchSiteOutOfOrder = 24,

        /// <summary>A handler-set table reference is missing.</summary>
        HandlerTableMissing = 25,

        /// <summary>A handler row names a path that is undeclared, has no row, or produces no story state.</summary>
        HandlerPathInvalid = 26,

        /// <summary>A handler row names a graph in a form no graph name has.</summary>
        HandlerGraphInvalid = 27,

        /// <summary>A handler row names a graph that is not among the known graphs.</summary>
        HandlerGraphUnknown = 28,

        /// <summary>One graph has two handler rows on one path.</summary>
        HandlerDuplicate = 29,

        /// <summary>A handler row's authority is undeclared, undecided or presentation-only.</summary>
        HandlerAuthorityInvalid = 30,

        /// <summary>A handler row's status is missing or not a declared value.</summary>
        HandlerStatusInvalid = 31,

        /// <summary>A handler row with a host decision is declared open.</summary>
        HandlerHostDecisionOpen = 32,

        /// <summary>A handler row that runs locally and is replicated afterwards is not declared open.</summary>
        HandlerReplicatedNotOpen = 33,

        /// <summary>A handler row is declared enforced and carries no handler token.</summary>
        HandlerEnforcedWithoutToken = 34,

        /// <summary>A handler row with a host decision has no canonical handler token.</summary>
        HandlerRowTokenInvalid = 35,

        /// <summary>A handler row without a host decision carries a handler token.</summary>
        HandlerRowTokenUnexpected = 36,

        /// <summary>A handler row names no replication lane.</summary>
        HandlerLaneInvalid = 37,

        /// <summary>A partial or open handler row has no known backlog item, or an enforced one carries one.</summary>
        HandlerBacklogInvalid = 38,

        /// <summary>A handler the data lists has no row.</summary>
        HandlerMissing = 39,

        /// <summary>A handler row names a handler the data does not list.</summary>
        HandlerExtra = 40,

        /// <summary>A path row is better than one of its handlers, so the path reads as closed while a handler is not.</summary>
        PathStatusAheadOfHandlers = 41
    }

    /// <summary>
    /// The recorded decision for one path. Handler tokens are declarative: no
    /// message carries them yet, and a token only says which typed handler a
    /// future host command for this path must be routed to.
    /// </summary>
    internal readonly struct InteractCoverageRow
    {
        internal InteractCoverageRow(
            InteractPath path,
            string nativeSite,
            bool storyProducing,
            InteractAuthority authority,
            InteractCoverageStatus status,
            string handlerToken,
            string ownerType,
            string replicationLane,
            string backlogId,
            InteractActorSource actorSource)
        {
            Path = path;
            NativeSite = nativeSite ?? string.Empty;
            StoryProducing = storyProducing;
            Authority = authority;
            Status = status;
            HandlerToken = handlerToken ?? string.Empty;
            OwnerType = ownerType ?? string.Empty;
            ReplicationLane = replicationLane ?? string.Empty;
            BacklogId = backlogId ?? string.Empty;
            ActorSource = actorSource;
        }

        internal InteractPath Path { get; }

        /// <summary>The native <c>Type.Method</c> in which the path is taken.</summary>
        internal string NativeSite { get; }

        /// <summary>True when the path can change quest, script, inventory, world-object or character state.</summary>
        internal bool StoryProducing { get; }

        internal InteractAuthority Authority { get; }

        internal InteractCoverageStatus Status { get; }

        /// <summary>Canonical actor-operation handler token; empty unless the host decides.</summary>
        internal string HandlerToken { get; }

        /// <summary>The mod type that owns the host decision; empty unless the host decides.</summary>
        internal string OwnerType { get; }

        /// <summary>
        /// The opcode lane that carries this path's request and decision, or,
        /// for an open row, the first lane that tells other peers the path ran.
        /// Effects a script produces afterwards travel on their own lanes.
        /// </summary>
        internal string ReplicationLane { get; }

        /// <summary>The backlog item that owns the remaining work; empty for an enforced row.</summary>
        internal string BacklogId { get; }

        internal InteractActorSource ActorSource { get; }
    }

    /// <summary>One reviewed Harmony patch on a watched native method.</summary>
    internal readonly struct InteractPatchSite
    {
        internal InteractPatchSite(string nativeTarget, string patchFile, InteractPatchEffect effect)
        {
            NativeTarget = nativeTarget ?? string.Empty;
            PatchFile = patchFile ?? string.Empty;
            Effect = effect;
        }

        /// <summary>The patched native <c>Type.Method</c>.</summary>
        internal string NativeTarget { get; }

        /// <summary>The patch file, relative to the source root, with forward slashes.</summary>
        internal string PatchFile { get; }

        /// <summary>The strongest effect any patch method of that file has on the target.</summary>
        internal InteractPatchEffect Effect { get; }
    }

    /// <summary>
    /// The recorded decision for one native handler behind a path. A path such as the default interaction event
    /// fires one event into whatever graph an object has attached, so the path stands for many handlers, and the
    /// host may have decided some of them and not others. A path's row stays open while any of its handlers has no
    /// host decision. The handler token is the route token of the host command that decides it, so one token may
    /// belong to many rows.
    /// </summary>
    internal readonly struct InteractHandlerRow
    {
        internal InteractHandlerRow(
            InteractPath path,
            string graph,
            InteractAuthority authority,
            InteractCoverageStatus status,
            string handlerToken,
            string replicationLane,
            string backlogId)
        {
            Path = path;
            Graph = graph ?? string.Empty;
            Authority = authority;
            Status = status;
            HandlerToken = handlerToken ?? string.Empty;
            ReplicationLane = replicationLane ?? string.Empty;
            BacklogId = backlogId ?? string.Empty;
        }

        /// <summary>The path whose handler set lists this graph.</summary>
        internal InteractPath Path { get; }

        /// <summary>The graph that handles the path's event, by the name the story graph manifest gives it.</summary>
        internal string Graph { get; }

        internal InteractAuthority Authority { get; }

        internal InteractCoverageStatus Status { get; }

        /// <summary>Canonical route token of the host command that decides this handler; empty unless the host decides.</summary>
        internal string HandlerToken { get; }

        /// <summary>The opcode lane that carries this handler's request, or, for an open handler, its path's lane.</summary>
        internal string ReplicationLane { get; }

        /// <summary>The backlog item that owns the remaining work; empty for an enforced handler.</summary>
        internal string BacklogId { get; }
    }

    /// <summary>One handler of one path, as the story data lists it: the answer a handler table is compared with.</summary>
    internal readonly struct InteractHandlerKey
    {
        internal InteractHandlerKey(InteractPath path, string graph)
        {
            Path = path;
            Graph = graph ?? string.Empty;
        }

        internal InteractPath Path { get; }

        internal string Graph { get; }
    }

    /// <summary>
    /// The closed inventory of every way <c>WorldGameObject.Interact</c> and
    /// tool work reach game state, with the authority decision each one has
    /// today.
    ///
    /// Until now that knowledge lived in the patches themselves and in a
    /// configured list of object ids: nothing stated which outcomes the host
    /// decides and which still run on the acting peer, so a new story-producing
    /// branch or a new Harmony patch on the interaction path could not be told
    /// apart from a reviewed one. This table is the single reviewed statement.
    /// It is a declaration, not enforcement: no handler consults it, nothing is
    /// carried on the wire, and an open row is a recorded gap rather than an
    /// authority claim. Its harness fails when a path has no decision, when a
    /// row contradicts itself, or when a Harmony patch on a watched native
    /// method is added without being registered here.
    ///
    /// Two paths stand for many native handlers: the default interaction event
    /// is fired into whatever graph an object has attached, and a zero-hit-point
    /// terminal starts whatever graph the object names. Each of those paths has
    /// a handler set, one <see cref="InteractHandlerRow"/> per graph, and a
    /// path row stays open while any of its handlers has no host decision. The
    /// handler sets are compared with the story graph manifest by the harness;
    /// the file itself has no access to the manifest.
    /// </summary>
    internal static class InteractAuthorityCoverage
    {
        // Numeric values of the native ObjectDefinition.InteractionType. They
        // are mirrored as plain numbers so this file needs no game assembly;
        // the harness reads the native enum and fails on drift. Three is not a
        // native member.
        internal const int NativeInteractionNone = 0;
        internal const int NativeInteractionCraft = 1;
        internal const int NativeInteractionRunScript = 2;
        internal const int NativeInteractionBuilder = 4;
        internal const int NativeInteractionChest = 5;
        internal const int NativeInteractionGrave = 6;

        internal const int MaxIdentifierLength = 64;
        internal const int MaxPatchFileLength = 160;

        // Backlog items that may own an unfinished row. A row cannot invent
        // an owner: finishing or re-assigning a gap is an edit to this list.
        internal const string BacklogInteractStoryPaths = "STORY-10";
        internal const string BacklogStoryWorkFlows = "STORY-11";
        internal const string BacklogCraftAuthority = "P1-15";
        internal const string BacklogInteractionCoverage = "P1-20";

        // Route tokens of the host commands that decide a handler. A handler row names the route as the host
        // command catalog does. The Donkey token is the inventory's own name, the one its path row carries.
        private const string GraphOnBehalfToken = "graph.onbehalf:v1";
        private const string SceneStartToken = "scene.start:v1";
        private const string DonkeyToken = "world.npc-interact:donkey:v1";
        private const string ObjectDeathToken = "object.death:v1";
        private const string HostCommandLane = "HostCommandRequest";

        private const string InteractionComponentInteract = "InteractionComponent.Interact";
        private const string WorldObjectInteract = "WorldGameObject.Interact";
        private const string WorldObjectDoAction = "WorldGameObject.DoAction";
        private const string WorldObjectZeroHp = "WorldGameObject.DoZeroHPActivity";
        private const string WorldObjectMarkForRemoval = "WorldGameObject.MarkForRemoval";
        private const string BuildModeProcessRemovingCraft = "BuildModeLogics.ProcessRemovingCraft";
        private const string ToolUseCurrentTool = "ToolComponent.UseCurrentTool";
        private const string HpDoAction = "HPActionComponent.DoAction";
        private const string CraftInteract = "CraftComponent.Interact";
        private const string CraftAsPlayer = "CraftComponent.CraftAsPlayer";
        private const string CraftReally = "CraftComponent.CraftReally";
        private const string CraftTryStartFromQueue = "CraftComponent.TryStartCraftFromQueue";
        private const string CraftEnqueue = "CraftComponent.EnqueueCraft";
        private const string CraftStartRemoval = "CraftComponent.StartRemovalCraft";
        private const string CraftDoAction = "CraftComponent.DoAction";
        private const string CraftProcessFinished = "CraftComponent.ProcessFinishedCraft";
        private const string CraftEnd = "CraftComponent.End";

        private static readonly string[] BacklogTable =
        {
            BacklogCraftAuthority,
            BacklogInteractionCoverage,
            BacklogInteractStoryPaths,
            BacklogStoryWorkFlows
        };

        // Every native method a row names as its site, the remaining methods
        // of the interaction and tool-work call chain, and the craft start,
        // finish and cancel family. A Harmony patch on any of them must be a
        // registered patch site. Ordinal order.
        private static readonly string[] WatchedTable =
        {
            BuildModeProcessRemovingCraft,
            "CraftComponent.Cancel",
            "CraftComponent.CancelRemovalCraft",
            "CraftComponent.Craft",
            CraftAsPlayer,
            CraftReally,
            CraftDoAction,
            CraftEnd,
            CraftEnqueue,
            "CraftComponent.FinishCurrentCraft",
            CraftInteract,
            CraftProcessFinished,
            CraftStartRemoval,
            CraftTryStartFromQueue,
            HpDoAction,
            InteractionComponentInteract,
            ToolUseCurrentTool,
            WorldObjectDoAction,
            WorldObjectZeroHp,
            WorldObjectInteract,
            WorldObjectMarkForRemoval
        };

        // One row per path, in path order.
        private static readonly InteractCoverageRow[] Table =
        {
            // The check runs on the acting peer against its own quest state
            // before the target is even asked; the quest lane then carries
            // whatever the check started or finished.
            Open(InteractPath.KeyQuestCheck, InteractionComponentInteract, "QuestSync",
                BacklogInteractStoryPaths),

            // Reads one object parameter and shows a refusal bubble.
            Presentation(InteractPath.DisabledInteractionGate, WorldObjectInteract),

            // The acting peer removes the queued event and fires it; the
            // shortened queue is replicated as an interaction-events delta
            // only after the event has already run locally.
            Open(InteractPath.AttachedScriptQueuedEvent, WorldObjectInteract, "SpawnSync",
                BacklogInteractStoryPaths),

            // The event runs in the acting peer's copy of the attached
            // script. The cutscene lane only records it as a possible
            // cinematic, and for an NPC the acting peer also announces the
            // interaction on the NPC lane; nothing asks the host first.
            // Handler set: the attached graphs that have an `interaction` custom event (see HandlerTable). Only the
            // Donkey's handler has a host decision, so the row stays Open. soul_extractor is not in the set: its only
            // custom event is extract_soul, so the default interaction event reaches no node of that graph.
            Open(InteractPath.AttachedScriptDefaultEvent, WorldObjectInteract, "CutsceneSync",
                BacklogInteractStoryPaths),

            // A client's Donkey interaction is suppressed until the host has
            // admitted the requester's current character and answered. The
            // host arbitrates the presentation lane only: the client then
            // runs the player-bound script itself, and no operation identity
            // or receipt exists, so the row stays partial.
            HostDecided(InteractPath.NpcDonkeyRequest, WorldObjectInteract,
                InteractAuthority.HostApprovedRequest, InteractCoverageStatus.Partial,
                "world.npc-interact:donkey:v1", "NpcInteractionSyncPatches", "NpcInteraction",
                BacklogInteractStoryPaths, InteractActorSource.ActingPeerLocalPlayer),

            // An NPC's queued intro or hand-off event is consumed by the
            // acting peer, which announces the interaction for observation
            // after it has decided to run it.
            Open(InteractPath.NpcQueuedEvent, WorldObjectInteract, "NpcInteraction",
                BacklogInteractStoryPaths),

            // The three script branches attach a FlowScript on the acting
            // peer; the cutscene lane broadcasts what was attached.
            Open(InteractPath.CraftInteractionScript, WorldObjectInteract, "CutsceneSync",
                BacklogInteractStoryPaths),

            // Opens the craft menu. Starting a craft from it is StationStart.
            Presentation(InteractPath.CraftStationMenu, CraftInteract),

            Open(InteractPath.RunScriptInteraction, WorldObjectInteract, "CutsceneSync",
                BacklogInteractStoryPaths),

            // Clears the acting player's own tutorial parameter and removes
            // the object's queued first_use event, which is shared state.
            Open(InteractPath.BuilderFirstUseTutorial, WorldObjectInteract, "SpawnSync",
                BacklogInteractStoryPaths),

            Presentation(InteractPath.BuilderMenu, WorldObjectInteract),

            Open(InteractPath.ChestInteractionScript, WorldObjectInteract, "CutsceneSync",
                BacklogInteractStoryPaths),

            Presentation(InteractPath.ChestMenu, WorldObjectInteract),

            Presentation(InteractPath.GraveMenu, WorldObjectInteract),

            // The start and the per-frame work are suppressed until the host
            // has granted this actor the station's lease; the host grants
            // itself only while no member holds it.
            HostDecided(InteractPath.StationStart, CraftAsPlayer,
                InteractAuthority.HostStationLease, InteractCoverageStatus.Enforced,
                "craft.station:start:v1", "CraftSync", "CraftSync",
                string.Empty, InteractActorSource.ActingPeerLocalPlayer),

            HostDecided(InteractPath.StationWork, CraftDoAction,
                InteractAuthority.HostStationLease, InteractCoverageStatus.Enforced,
                "craft.station:work:v1", "CraftSync", "CraftSync",
                string.Empty, InteractActorSource.ActingPeerLocalPlayer),

            // The host accepts a completion from the current holder and
            // revision, but also from a just-released lease and from the
            // unversioned revision zero, and keeps no per-operation receipt.
            HostDecided(InteractPath.StationCompletion, CraftProcessFinished,
                InteractAuthority.HostStationLease, InteractCoverageStatus.Partial,
                "craft.station:complete:v1", "CraftSync", "CraftSync",
                BacklogCraftAuthority, InteractActorSource.ActingPeerLocalPlayer),

            // Graves, hidden crafts and mob timers are excluded from lease
            // arbitration on purpose, so two players may work and complete.
            Open(InteractPath.UnarbitratedCraftWork, CraftDoAction, "CraftSync",
                BacklogCraftAuthority),

            // Each hit is applied locally and the new hit points are sent as
            // a field change; no one arbitrates who lands the last hit.
            Open(InteractPath.HpToolWork, HpDoAction, "CombatSync",
                BacklogStoryWorkFlows),

            // The one host-executed terminal: the client relays a session-
            // and operation-bound request, the host checks the actor, the
            // ledger and the stock definition, then runs the native terminal
            // inside the requester's actor scope. This holds while the
            // host-authority interaction setting is on and its object list
            // names the stock id; both belong to the session's authoritative
            // configuration, and the list, not this table, still selects.
            HostDecided(InteractPath.ZeroHpTerminalStockSkull, WorldObjectZeroHp,
                InteractAuthority.HostTerminalOperation, InteractCoverageStatus.Enforced,
                "world.zero-hp:graved-skull:v1", "HostAuthorityInteractionSync", "InteractionZeroHp",
                string.Empty, InteractActorSource.HostActorScope),

            // Every other terminal (rewards, parameters, drops, replacement
            // object, follow-up script) runs on whichever peer reaches zero,
            // except where the host's death round picks that peer first.
            // Handler set: the graphs the objects' script_after_hp_0 names (see HandlerTable). A local hit that brings
            // an ordinary object (type Default, with health) to zero waits for the host's round, and only the granted
            // winner runs the zero-health activity (object.death:v1, protocol revision 62). On top of that, the start of
            // grave_exhume and on_craft_finished_steep_yellow_bl_R is held on the winner's game and the host runs it once
            // (graph.onbehalf:v1, note GB), and three named starts ask the host first (scene.start:v1). The graphs of
            // objects that are not ordinary (two golem graphs on mobs, the zombie NPC's) have no round, so they still run
            // on whichever peer reaches zero, and the row stays Open while any handler is like that.
            Open(InteractPath.ZeroHpTerminalOther, WorldObjectZeroHp, "CombatSync",
                BacklogInteractionCoverage),

            // Removal work is outside lease arbitration like the grave.
            Open(InteractPath.RemovalWork, ToolUseCurrentTool, "CraftSync",
                BacklogCraftAuthority),

            // Opens the trade prompt; the trade itself is negotiated and
            // committed on its own host-coordinated lane.
            Presentation(InteractPath.PlayerTradePrompt, InteractionComponentInteract),

            // No type branch and no acting component: the only component that
            // overrides Interact is the craft component, and it requires the
            // Craft type. A RunScript object without a valid script ends the
            // same way.
            Presentation(InteractPath.InertInteraction, WorldObjectInteract)
        };

        // Every Harmony patch on a watched native method, with the strongest
        // effect that file's patch methods have on it. Ordinal order by
        // target, then by file.
        private static readonly InteractPatchSite[] PatchSiteTable =
        {
            Site(BuildModeProcessRemovingCraft, "Patches/Online/World/BuildModeRemovingCraftPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site("CraftComponent.Cancel", "Patches/Online/Gameplay/CraftSyncPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(CraftAsPlayer, "Patches/Online/Gameplay/CraftSyncPatches.cs", InteractPatchEffect.MaySkipNative),
            Site(CraftReally, "Patches/Online/Gameplay/CraftSyncPatches.cs", InteractPatchEffect.MaySkipNative),
            Site(CraftDoAction, "Patches/Online/Gameplay/AutonomousCraftProductionPatch.cs",
                InteractPatchEffect.MaySkipNative),
            Site(CraftEnd, "Patches/Online/Gameplay/CraftEndPatch.cs", InteractPatchEffect.WrapsNative),
            Site(CraftEnqueue, "Patches/Online/Gameplay/CraftSyncPatches.cs", InteractPatchEffect.WrapsNative),
            Site(CraftProcessFinished, "Patches/Online/Gameplay/CraftFinishedProgressionSyncPatch.cs",
                InteractPatchEffect.MaySkipNative),
            Site(CraftProcessFinished, "Patches/Online/Progression/CutsceneSyncPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(CraftStartRemoval, "Patches/Online/Gameplay/CraftSyncPatches.cs", InteractPatchEffect.MaySkipNative),
            Site(CraftStartRemoval, "Patches/Online/Gameplay/ZombieWorkerRemovalPatches.cs", InteractPatchEffect.RewritesNative),
            Site(CraftTryStartFromQueue, "Patches/Online/Gameplay/CraftSyncPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(HpDoAction, "Patches/Online/Gameplay/CombatSyncPatches.cs", InteractPatchEffect.MaySkipNative),
            Site(HpDoAction, "Patches/Online/Gameplay/WorkIndicatorSyncPatches.cs", InteractPatchEffect.WrapsNative),
            Site(InteractionComponentInteract, "Patches/LocalCoop/LocalCoopDialogueActivityPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(InteractionComponentInteract, "Patches/Online/Cosmetics/WardrobeCustomizationPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(InteractionComponentInteract, "Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(InteractionComponentInteract, "Patches/Online/World/OnlineInteractionActivityPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(ToolUseCurrentTool, "Patches/Diagnostics/AnimationDiagnosticPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(ToolUseCurrentTool, "Patches/Online/Gameplay/WorkIndicatorSyncPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectDoAction, "Patches/Online/Gameplay/WorkIndicatorSyncPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectZeroHp, "Patches/Online/Gameplay/CombatSyncPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectZeroHp, "Patches/Online/Gameplay/PlayerDeathTransitionPatches.cs",
                InteractPatchEffect.RewritesNative),
            Site(WorldObjectZeroHp, "Patches/Online/Progression/CutsceneSyncPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectZeroHp, "Patches/Online/Progression/DungeonMirrorPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectZeroHp, "Patches/Online/World/HostAuthorityInteractionPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectInteract, "Patches/Online/Cosmetics/WardrobeCustomizationPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectInteract, "Patches/Online/Progression/StoryItemAccessPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectInteract, "Patches/Online/World/HostAuthorityInteractionPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectInteract, "Patches/Online/World/NpcInteractionSyncPatches.PresentationPolicy.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectInteract, "Patches/Online/World/NpcInteractionSyncPatches.cs",
                InteractPatchEffect.MaySkipNative),
            Site(WorldObjectInteract, "Patches/Online/World/OnlineInteractionPatches.cs",
                InteractPatchEffect.WrapsNative),
            Site(WorldObjectInteract, "Patches/Online/World/SpawnSyncPatches.cs", InteractPatchEffect.WrapsNative),
            // Decision 95: a shared immediate removal is handed to the host, so the native branch may be skipped.
            Site(WorldObjectMarkForRemoval, "Patches/Online/World/WorldGameObjectRemovalPatches.cs",
                InteractPatchEffect.MaySkipNative),
        };

        // The handler sets of the two paths that stand for many native handlers. A set lists every graph the story
        // data names for the path, one row each, in path order and then in ordinal order of the graph name. The set
        // is derived from StoryInventory/graph-manifest.json by the harness, which fails on a missing, an extra or an
        // unknown graph.
        //
        // - AttachedScriptDefaultEvent: the graphs that objs_data attached_script names and that have an `interaction`
        //   custom event. A graph name that more than one asset carries is listed when any of its assets has the event.
        // - ZeroHpTerminalOther: the graphs that objs_data script_after_hp_0 names for any object but the stock
        //   graved_skull, which is its own path. A `g:` value runs the graph globally and any other value attaches it.
        //
        // A handler is host-decided only where code already makes the host decide before the handler starts:
        // - the Donkey's interaction (its path row, NpcDonkeyRequest);
        // - the death round (object.death:v1, HostClaim, Partial): a local hit that brings an ordinary object to zero
        //   waits for the host's round and only the granted winner runs the zero-health activity. Ordinary means
        //   type Default with health in its definition (CombatSync.IsOrdinaryObjectDeath). A graph gets this decision
        //   only when every object that names it is of that type (the suite pins the object types it read from
        //   game_data.dat). It stays Partial because the round picks the runner and checks nothing the graph writes,
        //   because a script's own zero-health action (Action_DoZeroHP) and a game that cannot arbitrate run the
        //   activity natively, and because the death frame carries no completion receipt;
        // - the two reviewed graphs a member's game holds for graph.onbehalf:v1 (GraphOnBehalfGraphs), on top of the
        //   round: the host checks the granted winner and runs the graph once;
        // - the three event objects whose named start the host admits only for the member it granted the death to
        //   (scene.start:v1, SceneStartObjectEvents, on top of the round). Their catalog scenes are lobby-host,
        //   covered and named: tavern_broken_bottles:g:fix_tavern_broken_bottles,
        //   warehouse_broken_barrels:g:fix_warehouse_broken_barrels and toilet_door_broken_for_fix:g:fix_krezvold_toilet_door
        //   in StoryCatalog/DLC/BetterSaveSoul/VillageRampageAndRepairs.json.
        // Every other handler runs on the acting peer and is replicated afterwards, so it is open: the attached
        // handlers of the default interaction event and the zero-health graphs of mobs and NPCs. An open start that a
        // lobby-host scene announces to the host after it has begun is still open (the host then answers each shared
        // write): no decision precedes it.
        private static readonly InteractHandlerRow[] HandlerTable =
        {
            // AttachedScriptDefaultEvent: the attached graphs that carry an `interaction` custom event.
            DefaultEventHandler("alarich_fainted"),
            DefaultEventHandler("cashbox"),
            DefaultEventHandler("church_budka_1"),
            DefaultEventHandler("church_budka_2"),
            DefaultEventHandler("contraband_box"),
            DefaultEventHandler("crafting_skull_3"),
            DefaultEventHandler("donat_box"),
            DefaultEventHandler("donat_box_inside"),
            DefaultEventHandler("dungeon_loot_box"),
            DefaultEventHandler("egg_seller"),
            DefaultEventHandler("fishing"),
            DefaultEventHandler("garden_builddesk_broken"),
            DefaultEventHandler("graveyard_zone_lvlup2"),
            DefaultEventHandler("meet_obstruction"),
            DefaultEventHandler("mine_zombie"),
            DefaultEventHandler("npc_actor"),
            DefaultEventHandler("npc_actress"),
            DefaultEventHandler("npc_alarich"),
            DefaultEventHandler("npc_astrologer"),
            DefaultEventHandler("npc_beekeeper"),
            DefaultEventHandler("npc_bishop"),
            DefaultEventHandler("npc_blacksmith"),
            DefaultEventHandler("npc_captain"),
            DefaultEventHandler("npc_carpenter"),
            DefaultEventHandler("npc_clotho_refugees"),
            DefaultEventHandler("npc_cultist"),
            DefaultEventHandler("npc_dig"),
            DecidedHandler(InteractPath.AttachedScriptDefaultEvent, "npc_donkey",
                InteractAuthority.HostApprovedRequest, InteractCoverageStatus.Partial, DonkeyToken,
                "NpcInteraction", BacklogInteractStoryPaths),
            DefaultEventHandler("npc_engineer"),
            DefaultEventHandler("npc_euric"),
            DefaultEventHandler("npc_farmer"),
            DefaultEventHandler("npc_farmers son"),
            DefaultEventHandler("npc_ghost"),
            DefaultEventHandler("npc_guard"),
            DefaultEventHandler("npc_guard_11_test_for_trailer"),
            DefaultEventHandler("npc_guard_5"),
            DefaultEventHandler("npc_guard_6"),
            DefaultEventHandler("npc_guard_torch"),
            DefaultEventHandler("npc_gypsy"),
            DefaultEventHandler("npc_hunchback"),
            DefaultEventHandler("npc_inquisitor"),
            DefaultEventHandler("npc_light_keeper"),
            DefaultEventHandler("npc_merchant"),
            DefaultEventHandler("npc_miller"),
            DefaultEventHandler("npc_mrs chain"),
            DefaultEventHandler("npc_potter"),
            DefaultEventHandler("npc_redneck"),
            DefaultEventHandler("npc_refugee"),
            DefaultEventHandler("npc_refugee_coffin_maker"),
            DefaultEventHandler("npc_refugee_cook"),
            DefaultEventHandler("npc_refugee_moneylender"),
            DefaultEventHandler("npc_refugee_tanner"),
            DefaultEventHandler("npc_royal_box"),
            DefaultEventHandler("npc_shepherd"),
            DefaultEventHandler("npc_shepherds_wife"),
            DefaultEventHandler("npc_smiler"),
            DefaultEventHandler("npc_tavern owner"),
            DefaultEventHandler("npc_tavern_barman"),
            DefaultEventHandler("npc_tavern_visitor"),
            DefaultEventHandler("npc_teodoro"),
            DefaultEventHandler("npc_teodoro_quagmire"),
            DefaultEventHandler("npc_vampire_carl_bounded"),
            DefaultEventHandler("npc_witch"),
            DefaultEventHandler("npc_wood_cutter"),
            DefaultEventHandler("refugee_purple_cloud"),
            DefaultEventHandler("soul_portal"),
            DefaultEventHandler("steep_yellow_blockage_R_o"),
            DefaultEventHandler("stone_stock"),
            DefaultEventHandler("talking_skull"),
            DefaultEventHandler("tavern_cashbox"),
            DefaultEventHandler("tavern_outside_zombie_fence"),
            DefaultEventHandler("tavern_skull"),
            DefaultEventHandler("tavern_time_machine"),
            DefaultEventHandler("vendor_stall_and_tent"),
            DefaultEventHandler("wood_stock"),
            DefaultEventHandler("worker_zombie"),
            DefaultEventHandler("zombie_in_mortuary"),
            DefaultEventHandler("zombie_sawmill_unfinished_placer"),

            // ZeroHpTerminalOther: the graphs that a script_after_hp_0 names, for every object but the stock graved_skull.
            DeathRoundHandler("carrot_box_building"),
            DecidedHandler(InteractPath.ZeroHpTerminalOther, "fix_krezvold_toilet_door",
                InteractAuthority.HostApprovedRequest, InteractCoverageStatus.Enforced, SceneStartToken,
                HostCommandLane, string.Empty),
            DecidedHandler(InteractPath.ZeroHpTerminalOther, "fix_tavern_broken_bottles",
                InteractAuthority.HostApprovedRequest, InteractCoverageStatus.Enforced, SceneStartToken,
                HostCommandLane, string.Empty),
            DecidedHandler(InteractPath.ZeroHpTerminalOther, "fix_warehouse_broken_barrels",
                InteractAuthority.HostApprovedRequest, InteractCoverageStatus.Enforced, SceneStartToken,
                HostCommandLane, string.Empty),
            DecidedHandler(InteractPath.ZeroHpTerminalOther, "grave_exhume",
                InteractAuthority.HostTerminalOperation, InteractCoverageStatus.Enforced, GraphOnBehalfToken,
                HostCommandLane, string.Empty),
            DeathRoundHandler("on_contraband_box_build"),
            DecidedHandler(InteractPath.ZeroHpTerminalOther, "on_craft_finished_steep_yellow_bl_R",
                InteractAuthority.HostTerminalOperation, InteractCoverageStatus.Enforced, GraphOnBehalfToken,
                HostCommandLane, string.Empty),
            ZeroHpHandler("on_damage_zombie"),
            DeathRoundHandler("on_elevator_place_end_work"),
            ZeroHpHandler("on_kill_golem_ev_28"),
            ZeroHpHandler("on_kill_other_golem_ev_28"),
            DeathRoundHandler("on_pile_diegged_with_chest"),
            DeathRoundHandler("on_pile_digged"),
            DeathRoundHandler("on_refugee_camp_farm_fence_build"),
            DeathRoundHandler("on_refugee_camp_garden_fence_build"),
            DeathRoundHandler("on_refugee_camp_observation_tower_place_hp0"),
            DeathRoundHandler("on_refugee_camp_sword_rack_place_hp0"),
            DeathRoundHandler("on_refugee_cooking_table_placed"),
            DeathRoundHandler("on_refugee_tent_place_4_hp0"),
            DeathRoundHandler("on_refugee_tent_place_5_hp0"),
            DeathRoundHandler("on_refugee_tent_place_6_hp0"),
            DeathRoundHandler("on_refugee_tent_place_7_hp0"),
            DeathRoundHandler("on_tavern_barrel_built"),
            DeathRoundHandler("on_tavern_table_built"),
            DeathRoundHandler("on_time_machine_digged"),
            DeathRoundHandler("pile_on_ground_quagmire_digged"),
            DeathRoundHandler("pile_on_ground_with_jaw_digged"),
            DeathRoundHandler("place_coffin_workplace"),
            DeathRoundHandler("place_marquis_workplace"),
            DeathRoundHandler("place_prefabs_for_zmb_sawmill"),
            DeathRoundHandler("place_refugee_bed"),
            DeathRoundHandler("place_refugee_hive"),
            DeathRoundHandler("place_tanner_workplace"),
            DeathRoundHandler("unlock_donkey_coming"),
        };

        /// <summary>One row per path, in path order.</summary>
        internal static readonly IReadOnlyList<InteractCoverageRow> Rows = Array.AsReadOnly(Table);

        /// <summary>Native methods whose Harmony patches must be registered, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> WatchedNativeMethods = Array.AsReadOnly(WatchedTable);

        /// <summary>The reviewed Harmony patches on watched native methods.</summary>
        internal static readonly IReadOnlyList<InteractPatchSite> PatchSites = Array.AsReadOnly(PatchSiteTable);

        /// <summary>The backlog items that may own an unfinished row, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> BacklogIds = Array.AsReadOnly(BacklogTable);

        /// <summary>The handler sets of the paths that stand for many native handlers.</summary>
        internal static readonly IReadOnlyList<InteractHandlerRow> HandlerRows = Array.AsReadOnly(HandlerTable);

        /// <summary>
        /// The row of one path. False, with the default row (no path, no
        /// decision), for <see cref="InteractPath.None"/> and any undeclared
        /// value.
        /// </summary>
        internal static bool TryGet(InteractPath path, out InteractCoverageRow row)
        {
            int index = (int)path - 1;
            if (index >= 0 && index < Table.Length && Table[index].Path == path)
            {
                row = Table[index];
                return true;
            }

            row = default(InteractCoverageRow);
            return false;
        }

        /// <summary>
        /// The path the native type switch of <c>WorldGameObject.Interact</c>
        /// takes for one <c>ObjectDefinition.InteractionType</c> value.
        /// <paramref name="hasValidInteractionScript"/> is true when the
        /// object's valid interaction names a script the branch would launch.
        ///
        /// The answer is deliberately the cautious one: whenever a script could
        /// launch, the script path is reported even though natively a Craft or
        /// RunScript object launches it only on the starting interaction. Two
        /// outcomes are not distinguishable from these inputs and are reported
        /// as the presentation path they share a branch with: a Chest whose
        /// valid interaction has an empty script (natively inert) is reported
        /// as the chest menu, and the build desk's first-use tutorial, which
        /// is selected by object id and a player parameter, is reported as the
        /// build menu. A caller that gates on story production must test the
        /// tutorial condition itself. An unknown value fails closed.
        /// </summary>
        internal static bool TryClassifyNativeInteractionType(
            int nativeValue,
            bool hasValidInteractionScript,
            out InteractPath path)
        {
            switch (nativeValue)
            {
                case NativeInteractionNone:
                    path = InteractPath.InertInteraction;
                    return true;
                case NativeInteractionCraft:
                    path = hasValidInteractionScript
                        ? InteractPath.CraftInteractionScript
                        : InteractPath.CraftStationMenu;
                    return true;
                case NativeInteractionRunScript:
                    path = hasValidInteractionScript
                        ? InteractPath.RunScriptInteraction
                        : InteractPath.InertInteraction;
                    return true;
                case NativeInteractionBuilder:
                    path = InteractPath.BuilderMenu;
                    return true;
                case NativeInteractionChest:
                    path = hasValidInteractionScript
                        ? InteractPath.ChestInteractionScript
                        : InteractPath.ChestMenu;
                    return true;
                case NativeInteractionGrave:
                    path = InteractPath.GraveMenu;
                    return true;
                default:
                    path = InteractPath.None;
                    return false;
            }
        }

        /// <summary>True for the authorities in which the host decides before the native path runs.</summary>
        internal static bool IsHostDecision(InteractAuthority authority)
        {
            switch (authority)
            {
                case InteractAuthority.HostTerminalOperation:
                case InteractAuthority.HostApprovedRequest:
                case InteractAuthority.HostStationLease:
                case InteractAuthority.HostClaim:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Whether, in this revision, a host decision precedes the path's
        /// change. False for a presentation-only path and for a recorded gap,
        /// which is the honest current answer and not a permission. True for
        /// <see cref="InteractPath.None"/> and any undeclared value: a path
        /// nobody reviewed must never read as free to change state.
        /// </summary>
        internal static bool RequiresHostDecisionBeforeMutation(InteractPath path)
        {
            InteractCoverageRow row;
            return !TryGet(path, out row) || IsHostDecision(row.Authority);
        }

        /// <summary>
        /// Checks the built-in tables against the contract. The message is
        /// empty on success and otherwise starts with the fault's name.
        /// </summary>
        internal static bool Validate(out string firstViolation)
        {
            InteractCoverageFault fault;
            string detail;
            if (ValidateTables(Rows, WatchedNativeMethods, PatchSites, out fault, out detail))
            {
                firstViolation = string.Empty;
                return true;
            }

            firstViolation = fault + ": " + detail;
            return false;
        }

        /// <summary>
        /// The contract itself, over any tables, so each rule can be shown to
        /// reject a table that breaks it. It reports the first fault only.
        /// </summary>
        internal static bool ValidateTables(
            IReadOnlyList<InteractCoverageRow> rows,
            IReadOnlyList<string> watchedMethods,
            IReadOnlyList<InteractPatchSite> patchSites,
            out InteractCoverageFault fault,
            out string detail)
        {
            if (rows == null || watchedMethods == null || patchSites == null)
                return Fail(InteractCoverageFault.TableMissing, "table", out fault, out detail);

            for (int i = 0; i < watchedMethods.Count; i++)
            {
                if (!IsNativeMethodName(watchedMethods[i]) ||
                    (i > 0 && string.CompareOrdinal(watchedMethods[i - 1], watchedMethods[i]) >= 0))
                {
                    return Fail(InteractCoverageFault.WatchedMethodInvalid, "watched method " + i,
                        out fault, out detail);
                }
            }

            int declaredPaths = 0;
            foreach (InteractPath declared in Enum.GetValues(typeof(InteractPath)))
            {
                if (declared != InteractPath.None)
                    declaredPaths++;
            }

            if (rows.Count != declaredPaths)
            {
                return Fail(InteractCoverageFault.RowCountMismatch,
                    rows.Count + " rows for " + declaredPaths + " paths", out fault, out detail);
            }

            var handlerTokens = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                InteractCoverageRow row = rows[i];
                if ((int)row.Path != i + 1 || !Enum.IsDefined(typeof(InteractPath), row.Path))
                    return Fail(InteractCoverageFault.RowOutOfOrder, "row " + i, out fault, out detail);

                InteractCoverageFault rowFault = ValidateRow(row, watchedMethods, handlerTokens);
                if (rowFault != InteractCoverageFault.None)
                    return Fail(rowFault, row.Path.ToString(), out fault, out detail);
            }

            for (int i = 0; i < patchSites.Count; i++)
            {
                InteractPatchSite site = patchSites[i];
                if (!IsNativeMethodName(site.NativeTarget) ||
                    !Contains(watchedMethods, site.NativeTarget) ||
                    !IsPatchFile(site.PatchFile) ||
                    !IsDeclaredEffect(site.Effect))
                {
                    return Fail(InteractCoverageFault.PatchSiteInvalid, "patch site " + i, out fault, out detail);
                }

                if (i > 0 && ComparePatchSites(patchSites[i - 1], site) >= 0)
                {
                    return Fail(InteractCoverageFault.PatchSiteOutOfOrder, "patch site " + i,
                        out fault, out detail);
                }
            }

            fault = InteractCoverageFault.None;
            detail = string.Empty;
            return true;
        }

        /// <summary>
        /// One startup-style line with the size of every class of row, so a
        /// log shows how much of the interaction path is still open.
        /// </summary>
        internal static string DescribeCoverage()
        {
            int story = 0;
            int hostEnforced = 0;
            int hostPartial = 0;
            int open = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                InteractCoverageRow row = Table[i];
                if (row.StoryProducing)
                    story++;
                if (IsHostDecision(row.Authority))
                {
                    if (row.Status == InteractCoverageStatus.Enforced)
                        hostEnforced++;
                    else
                        hostPartial++;
                }
                else if (row.Authority == InteractAuthority.ReplicatedAfterLocalExecution)
                {
                    open++;
                }
            }

            return "paths=" + Table.Length +
                " story=" + story +
                " presentation=" + (Table.Length - story) +
                " host_enforced=" + hostEnforced +
                " host_partial=" + hostPartial +
                " open=" + open +
                " watched_methods=" + WatchedTable.Length +
                " patch_sites=" + PatchSiteTable.Length;
        }

        /// <summary>
        /// Checks the built-in handler sets against the contract that needs no data: every row is well formed and
        /// consistent with its path row. The message is empty on success and otherwise starts with the fault's name.
        /// The comparison with the story graph manifest is the harness's.
        /// </summary>
        internal static bool ValidateHandlerSets(out string firstViolation)
        {
            InteractCoverageFault fault;
            string detail;
            if (ValidateHandlerSets(Rows, HandlerRows, null, null, out fault, out detail))
            {
                firstViolation = string.Empty;
                return true;
            }

            firstViolation = fault + ": " + detail;
            return false;
        }

        /// <summary>
        /// The handler-set contract over any tables, so each rule can be shown to reject a table that breaks it. It
        /// reports the first fault only. <paramref name="expected"/> is the handler set the story data lists and
        /// <paramref name="knownGraphs"/> every graph name the data has; a null list skips that comparison.
        /// </summary>
        internal static bool ValidateHandlerSets(
            IReadOnlyList<InteractCoverageRow> pathRows,
            IReadOnlyList<InteractHandlerRow> handlerRows,
            IReadOnlyList<InteractHandlerKey> expected,
            IReadOnlyList<string> knownGraphs,
            out InteractCoverageFault fault,
            out string detail)
        {
            if (pathRows == null || handlerRows == null)
                return Fail(InteractCoverageFault.HandlerTableMissing, "table", out fault, out detail);

            HashSet<string> graphs = null;
            if (knownGraphs != null)
            {
                graphs = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < knownGraphs.Count; i++)
                {
                    if (knownGraphs[i] != null)
                        graphs.Add(knownGraphs[i]);
                }
            }

            var present = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < handlerRows.Count; i++)
            {
                InteractHandlerRow handler = handlerRows[i];
                InteractCoverageFault rowFault = ValidateHandlerRow(handler, pathRows, graphs, present);
                if (rowFault != InteractCoverageFault.None)
                    return Fail(rowFault, handler.Path + " " + handler.Graph, out fault, out detail);
            }

            if (expected != null)
            {
                var wanted = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < expected.Count; i++)
                {
                    string key = HandlerKey(expected[i].Path, expected[i].Graph);
                    wanted.Add(key);
                    if (!present.Contains(key))
                    {
                        return Fail(InteractCoverageFault.HandlerMissing, expected[i].Path + " " + expected[i].Graph,
                            out fault, out detail);
                    }
                }

                for (int i = 0; i < handlerRows.Count; i++)
                {
                    if (!wanted.Contains(HandlerKey(handlerRows[i].Path, handlerRows[i].Graph)))
                    {
                        return Fail(InteractCoverageFault.HandlerExtra, handlerRows[i].Path + " " + handlerRows[i].Graph,
                            out fault, out detail);
                    }
                }
            }

            // A path reads as no better than its worst handler: while one handler has no host decision the path is
            // open, and while one has a partial decision the path is not enforced.
            for (int i = 0; i < handlerRows.Count; i++)
            {
                InteractCoverageRow pathRow;
                if (!TryFindPathRow(pathRows, handlerRows[i].Path, out pathRow) ||
                    (byte)pathRow.Status < (byte)handlerRows[i].Status)
                {
                    return Fail(InteractCoverageFault.PathStatusAheadOfHandlers,
                        handlerRows[i].Path + " " + handlerRows[i].Graph, out fault, out detail);
                }
            }

            fault = InteractCoverageFault.None;
            detail = string.Empty;
            return true;
        }

        /// <summary>
        /// One startup-style line with the size of every handler set and how many of its handlers the host decides,
        /// kept apart from <see cref="DescribeCoverage"/> so that line does not change.
        /// </summary>
        internal static string DescribeHandlerSets()
        {
            int slots = Table.Length + 1;
            var total = new int[slots];
            var enforced = new int[slots];
            var partial = new int[slots];
            var open = new int[slots];
            int handlers = 0;
            for (int i = 0; i < HandlerTable.Length; i++)
            {
                int slot = (int)HandlerTable[i].Path;
                if (slot < 1 || slot >= slots)
                    continue;
                handlers++;
                total[slot]++;
                if (HandlerTable[i].Status == InteractCoverageStatus.Enforced)
                    enforced[slot]++;
                else if (HandlerTable[i].Status == InteractCoverageStatus.Partial)
                    partial[slot]++;
                else
                    open[slot]++;
            }

            int sets = 0;
            string sizes = string.Empty;
            for (int slot = 1; slot < slots; slot++)
            {
                if (total[slot] == 0)
                    continue;
                sets++;
                sizes += " " + (InteractPath)slot + "=" + total[slot] +
                    "(enforced=" + enforced[slot] + " partial=" + partial[slot] + " open=" + open[slot] + ")";
            }

            return "handler_sets=" + sets + " handlers=" + handlers + sizes;
        }

        private static InteractCoverageFault ValidateRow(
            InteractCoverageRow row,
            IReadOnlyList<string> watchedMethods,
            HashSet<string> handlerTokens)
        {
            if (!IsNativeMethodName(row.NativeSite))
                return InteractCoverageFault.NativeSiteMalformed;
            if (!Contains(watchedMethods, row.NativeSite))
                return InteractCoverageFault.NativeSiteUnwatched;
            if (!IsDeclaredAuthority(row.Authority))
                return InteractCoverageFault.AuthorityUnknown;
            if (row.Status != InteractCoverageStatus.Enforced &&
                row.Status != InteractCoverageStatus.Partial &&
                row.Status != InteractCoverageStatus.Open)
            {
                return InteractCoverageFault.StatusUnknown;
            }

            if (row.ActorSource != InteractActorSource.ActingPeerLocalPlayer &&
                row.ActorSource != InteractActorSource.HostActorScope)
            {
                return InteractCoverageFault.ActorSourceUnknown;
            }

            if (row.Authority == InteractAuthority.Undecided)
            {
                return row.StoryProducing
                    ? InteractCoverageFault.StoryWithoutDecision
                    : InteractCoverageFault.PathUndecided;
            }

            bool hostDecision = IsHostDecision(row.Authority);
            if ((row.ActorSource == InteractActorSource.HostActorScope) !=
                (row.Authority == InteractAuthority.HostTerminalOperation))
            {
                return InteractCoverageFault.ActorSourceMismatch;
            }

            if (row.Authority == InteractAuthority.PresentationOnly)
            {
                if (row.StoryProducing)
                    return InteractCoverageFault.StoryWithoutDecision;
                if (row.Status != InteractCoverageStatus.Enforced ||
                    row.HandlerToken.Length != 0 ||
                    row.OwnerType.Length != 0 ||
                    row.ReplicationLane.Length != 0 ||
                    row.BacklogId.Length != 0)
                {
                    return InteractCoverageFault.PresentationCarriesMetadata;
                }

                return InteractCoverageFault.None;
            }

            if (!row.StoryProducing)
                return InteractCoverageFault.PresentationClaimsAuthority;
            if (!IsIdentifier(row.ReplicationLane, 0, row.ReplicationLane.Length))
                return InteractCoverageFault.ReplicationLaneInvalid;

            if (hostDecision)
            {
                if (row.Status == InteractCoverageStatus.Open)
                    return InteractCoverageFault.HostDecisionOpen;
                if (!ActorOperationContract.IsCanonicalHandlerToken(row.HandlerToken))
                    return InteractCoverageFault.HandlerTokenInvalid;
                if (!handlerTokens.Add(row.HandlerToken))
                    return InteractCoverageFault.HandlerTokenDuplicate;
                if (!IsIdentifier(row.OwnerType, 0, row.OwnerType.Length))
                    return InteractCoverageFault.OwnerTypeInvalid;
            }
            else
            {
                if (row.Status == InteractCoverageStatus.Enforced)
                    return InteractCoverageFault.ReplicatedDeclaredEnforced;
                if (row.HandlerToken.Length != 0)
                    return InteractCoverageFault.HandlerTokenUnexpected;
                if (row.OwnerType.Length != 0)
                    return InteractCoverageFault.OwnerTypeInvalid;
            }

            bool backlogExpected = row.Status != InteractCoverageStatus.Enforced;
            if (backlogExpected != (row.BacklogId.Length != 0) ||
                (backlogExpected && !Contains(BacklogIds, row.BacklogId)))
            {
                return InteractCoverageFault.BacklogIdInvalid;
            }

            return InteractCoverageFault.None;
        }

        private static InteractCoverageRow Presentation(InteractPath path, string nativeSite)
        {
            return new InteractCoverageRow(
                path,
                nativeSite,
                false,
                InteractAuthority.PresentationOnly,
                InteractCoverageStatus.Enforced,
                string.Empty,
                string.Empty,
                string.Empty,
                string.Empty,
                InteractActorSource.ActingPeerLocalPlayer);
        }

        private static InteractCoverageRow Open(
            InteractPath path,
            string nativeSite,
            string replicationLane,
            string backlogId)
        {
            return new InteractCoverageRow(
                path,
                nativeSite,
                true,
                InteractAuthority.ReplicatedAfterLocalExecution,
                InteractCoverageStatus.Open,
                string.Empty,
                string.Empty,
                replicationLane,
                backlogId,
                InteractActorSource.ActingPeerLocalPlayer);
        }

        private static InteractCoverageRow HostDecided(
            InteractPath path,
            string nativeSite,
            InteractAuthority authority,
            InteractCoverageStatus status,
            string handlerToken,
            string ownerType,
            string replicationLane,
            string backlogId,
            InteractActorSource actorSource)
        {
            return new InteractCoverageRow(
                path,
                nativeSite,
                true,
                authority,
                status,
                handlerToken,
                ownerType,
                replicationLane,
                backlogId,
                actorSource);
        }

        private static InteractHandlerRow DefaultEventHandler(string graph)
        {
            return new InteractHandlerRow(
                InteractPath.AttachedScriptDefaultEvent,
                graph,
                InteractAuthority.ReplicatedAfterLocalExecution,
                InteractCoverageStatus.Open,
                string.Empty,
                "CutsceneSync",
                BacklogInteractStoryPaths);
        }

        private static InteractHandlerRow ZeroHpHandler(string graph)
        {
            return new InteractHandlerRow(
                InteractPath.ZeroHpTerminalOther,
                graph,
                InteractAuthority.ReplicatedAfterLocalExecution,
                InteractCoverageStatus.Open,
                string.Empty,
                "CombatSync",
                BacklogInteractionCoverage);
        }

        private static InteractHandlerRow DeathRoundHandler(string graph)
        {
            return new InteractHandlerRow(
                InteractPath.ZeroHpTerminalOther,
                graph,
                InteractAuthority.HostClaim,
                InteractCoverageStatus.Partial,
                ObjectDeathToken,
                "CombatSync",
                BacklogInteractionCoverage);
        }

        private static InteractHandlerRow DecidedHandler(
            InteractPath path,
            string graph,
            InteractAuthority authority,
            InteractCoverageStatus status,
            string handlerToken,
            string replicationLane,
            string backlogId)
        {
            return new InteractHandlerRow(path, graph, authority, status, handlerToken, replicationLane, backlogId);
        }

        private static InteractPatchSite Site(string nativeTarget, string patchFile, InteractPatchEffect effect)
        {
            return new InteractPatchSite(nativeTarget, patchFile, effect);
        }

        private static bool Fail(
            InteractCoverageFault value,
            string where,
            out InteractCoverageFault fault,
            out string detail)
        {
            fault = value;
            detail = where;
            return false;
        }

        private static bool IsDeclaredAuthority(InteractAuthority authority)
        {
            switch (authority)
            {
                case InteractAuthority.Undecided:
                case InteractAuthority.PresentationOnly:
                case InteractAuthority.ReplicatedAfterLocalExecution:
                    return true;
                default:
                    return IsHostDecision(authority);
            }
        }

        private static bool IsDeclaredEffect(InteractPatchEffect effect)
        {
            return effect == InteractPatchEffect.WrapsNative ||
                effect == InteractPatchEffect.MaySkipNative ||
                effect == InteractPatchEffect.RewritesNative;
        }

        private static int ComparePatchSites(InteractPatchSite left, InteractPatchSite right)
        {
            int byTarget = string.CompareOrdinal(left.NativeTarget, right.NativeTarget);
            return byTarget != 0 ? byTarget : string.CompareOrdinal(left.PatchFile, right.PatchFile);
        }

        private static InteractCoverageFault ValidateHandlerRow(
            InteractHandlerRow handler,
            IReadOnlyList<InteractCoverageRow> pathRows,
            HashSet<string> knownGraphs,
            HashSet<string> present)
        {
            InteractCoverageRow pathRow;
            if (!Enum.IsDefined(typeof(InteractPath), handler.Path) ||
                !TryFindPathRow(pathRows, handler.Path, out pathRow) ||
                !pathRow.StoryProducing ||
                pathRow.Authority == InteractAuthority.PresentationOnly)
            {
                return InteractCoverageFault.HandlerPathInvalid;
            }

            if (!IsGraphName(handler.Graph))
                return InteractCoverageFault.HandlerGraphInvalid;
            if (knownGraphs != null && !knownGraphs.Contains(handler.Graph))
                return InteractCoverageFault.HandlerGraphUnknown;
            if (!present.Add(HandlerKey(handler.Path, handler.Graph)))
                return InteractCoverageFault.HandlerDuplicate;

            if (handler.Authority != InteractAuthority.ReplicatedAfterLocalExecution && !IsHostDecision(handler.Authority))
                return InteractCoverageFault.HandlerAuthorityInvalid;
            if (handler.Status != InteractCoverageStatus.Enforced &&
                handler.Status != InteractCoverageStatus.Partial &&
                handler.Status != InteractCoverageStatus.Open)
            {
                return InteractCoverageFault.HandlerStatusInvalid;
            }

            if (handler.Status == InteractCoverageStatus.Enforced && handler.HandlerToken.Length == 0)
                return InteractCoverageFault.HandlerEnforcedWithoutToken;

            if (IsHostDecision(handler.Authority))
            {
                if (handler.Status == InteractCoverageStatus.Open)
                    return InteractCoverageFault.HandlerHostDecisionOpen;
                if (!ActorOperationContract.IsCanonicalHandlerToken(handler.HandlerToken))
                    return InteractCoverageFault.HandlerRowTokenInvalid;
            }
            else
            {
                if (handler.Status != InteractCoverageStatus.Open)
                    return InteractCoverageFault.HandlerReplicatedNotOpen;
                if (handler.HandlerToken.Length != 0)
                    return InteractCoverageFault.HandlerRowTokenUnexpected;
            }

            if (!IsIdentifier(handler.ReplicationLane, 0, handler.ReplicationLane.Length))
                return InteractCoverageFault.HandlerLaneInvalid;

            bool backlogExpected = handler.Status != InteractCoverageStatus.Enforced;
            if (backlogExpected != (handler.BacklogId.Length != 0) ||
                (backlogExpected && !Contains(BacklogIds, handler.BacklogId)))
            {
                return InteractCoverageFault.HandlerBacklogInvalid;
            }

            return InteractCoverageFault.None;
        }

        private static bool TryFindPathRow(
            IReadOnlyList<InteractCoverageRow> pathRows,
            InteractPath path,
            out InteractCoverageRow row)
        {
            for (int i = 0; i < pathRows.Count; i++)
            {
                if (pathRows[i].Path == path)
                {
                    row = pathRows[i];
                    return true;
                }
            }

            row = default(InteractCoverageRow);
            return false;
        }

        private static string HandlerKey(InteractPath path, string graph)
        {
            return (byte)path + "|" + graph;
        }

        /// <summary>
        /// A graph name as the manifest spells it: letters, digits and underscores, with single spaces between
        /// them (three NPC graphs have one), starting with a letter or an underscore.
        /// </summary>
        private static bool IsGraphName(string value)
        {
            if (value == null || value.Length == 0 || value.Length > MaxIdentifierLength)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == ' ')
                {
                    if (i == 0 || i == value.Length - 1 || value[i - 1] == ' ')
                        return false;
                    continue;
                }

                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > 0))
                    return false;
            }

            return true;
        }

        private static bool Contains(IReadOnlyList<string> values, string value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], value, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool IsNativeMethodName(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            int dot = value.IndexOf('.');
            return dot > 0 &&
                value.IndexOf('.', dot + 1) < 0 &&
                IsIdentifier(value, 0, dot) &&
                IsIdentifier(value, dot + 1, value.Length - dot - 1);
        }

        private static bool IsIdentifier(string value, int offset, int length)
        {
            if (value == null || length <= 0 || length > MaxIdentifierLength)
                return false;
            for (int i = offset; i < offset + length; i++)
            {
                char c = value[i];
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > offset))
                    return false;
            }

            return true;
        }

        private static bool IsPatchFile(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > MaxPatchFileLength ||
                !value.EndsWith(".cs", StringComparison.Ordinal) ||
                value.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                value.IndexOf("//", StringComparison.Ordinal) >= 0)
            {
                return false;
            }

            char first = value[0];
            if (!((first >= 'A' && first <= 'Z') || (first >= 'a' && first <= 'z')))
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.' || c == '/';
                if (!allowed)
                    return false;
            }

            return true;
        }
    }
}
