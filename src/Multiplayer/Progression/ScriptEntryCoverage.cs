using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How a native call site starts or resumes script work.
    ///
    /// The game has no single "run a script" entry: a FlowScript may be created
    /// globally, attached to an object, created directly, woken by an event sent
    /// to one object, one script or every script, replaced by an inline
    /// expression, resumed through the callback of a script that finished, or
    /// set running by a start call on its graph controller with no script name.
    /// Each form reaches different native code and is watched by a different
    /// patch, so each needs its own answer. The numbers are part of the
    /// contract: contiguous from one and never reused.
    /// </summary>
    internal enum ScriptEntryKind : byte
    {
        /// <summary>Not an entry. The refused value; it never has a row.</summary>
        None = 0,

        /// <summary><c>GS.RunFlowScript</c>: a script created under the global script root.</summary>
        GlobalRun = 1,

        /// <summary><c>WorldGameObject.AttachFlowScript</c>: a script created under one object.</summary>
        AttachedRun = 2,

        /// <summary><c>CustomFlowScript.Create</c> called directly, below both wrappers above.</summary>
        DirectCreate = 3,

        /// <summary><c>WorldGameObject.FireEvent</c>: an event sent into the script attached to one object.</summary>
        WgoEvent = 4,

        /// <summary><c>CustomFlowScript.FireEvent</c>: an event sent into one script that is already running.</summary>
        ScriptEvent = 5,

        /// <summary><c>FlowScriptEngine.SendEvent</c>: an event sent to every scene script at once.</summary>
        GlobalEvent = 6,

        /// <summary>The <c>:expression</c> branch of AttachFlowScript, which evaluates a SmartExpression instead of a script.</summary>
        InlineExpression = 7,

        /// <summary>The finished callback handed over at entry, through which a waiting caller or parent script resumes.</summary>
        FinishedCallback = 8,

        /// <summary>
        /// <c>StartBehaviour</c> on a script, a controller or a graph owner, or
        /// <c>FlowScriptEngine.StartAllBehaviours</c>: a graph that already
        /// exists is set running. The call names no script and takes no actor.
        /// </summary>
        ControllerStart = 9
    }

    /// <summary>
    /// Where the acting player comes from at a native call site.
    ///
    /// Scripts read <c>MainGame.me.player</c>, so who "the player" is depends on
    /// which peer runs the script. Before a script launch can become a host
    /// command, every site must say whether the game hands it an actor at all.
    /// Only one value means it does.
    /// </summary>
    internal enum ScriptInitiatorSource : byte
    {
        /// <summary>Not a source. The refused value.</summary>
        None = 0,

        /// <summary>The call passes the interacting object, which the script keeps as its interactor.</summary>
        InteractorArgument = 1,

        /// <summary>A local player's action reaches the call, which carries no actor; the script resolves the local player itself.</summary>
        LocalPlayerImplicit = 2,

        /// <summary>The call comes from a definition, scheduler, timer or save repair with no acting player in scope.</summary>
        SystemNoPlayer = 3,

        /// <summary>The call is made by interpreted content, a Flow node or an expression function, whose own caller is not visible here.</summary>
        ParentScript = 4,

        /// <summary>The call drains an event that was stored with the object, and the stored record has no actor field.</summary>
        PersistedQueueNoActor = 5,

        /// <summary>The site is inside a native wrapper or callback: it adds no actor, and whatever the outer site had is all there is.</summary>
        ForwardedFromCaller = 6
    }

    /// <summary>
    /// What the mod does with a native call site today, strongest effect first
    /// at the high end. The value describes the effect the site itself
    /// determines; suppressions keyed by script name or by a transient state
    /// inside a patch are recorded on the wrapper row they act on.
    /// </summary>
    internal enum ScriptEntryHandling : byte
    {
        /// <summary>Not a handling. The refused value.</summary>
        None = 0,

        /// <summary>No patch records, replicates or decides the call. The script runs on whichever peer reached it.</summary>
        Unwatched = 1,

        /// <summary>
        /// A patch sees the call only to track a possible cinematic or its
        /// lifetime. Nothing is asked of the host. The recorded candidate is
        /// not inert: if the game shows the letterbox while it is still
        /// current, the cutscene lane promotes it and announces it through the
        /// same helper a syncable context uses, so such a site can end in a
        /// broadcast after all.
        /// </summary>
        CinematicCandidateOnly = 2,

        /// <summary>The call is inside a syncable context, so the acting peer announces the script after deciding to run it.</summary>
        SyncContextBroadcast = 3,

        /// <summary>
        /// A member's call is skipped for scripts the story catalogue assigns to
        /// the lobby host. Such a script runs only where the host's own game
        /// reaches the launch, under the host's player, with no initiator carried.
        /// </summary>
        HostSuppressedOnMember = 4,

        /// <summary>The host decides the entry for the requesting actor before it runs. No site has this today.</summary>
        HostDecided = 5
    }

    /// <summary>
    /// How far a site is from being a host-decided gameplay-operation entry. It
    /// is a reviewer's statement about the row; the table enforces nothing at
    /// runtime.
    /// </summary>
    internal enum ScriptEntryStatus : byte
    {
        /// <summary>Not a status. The value a forgotten assignment produces; refused.</summary>
        None = 0,

        /// <summary>No host decision exists. The row is a recorded gap.</summary>
        Open = 1,

        /// <summary>The host runs or decides part of what reaches the site, without an initiator-bound operation.</summary>
        Partial = 2,

        /// <summary>Every call through the site is decided by the host for its actor.</summary>
        Enforced = 3
    }

    /// <summary>
    /// Fixed reasons a coverage table is rejected. They are bounded codes for a
    /// build-time contract check and never contain peer-controlled text.
    /// </summary>
    internal enum ScriptEntryCoverageFault : byte
    {
        None = 0,

        /// <summary>A table reference is missing.</summary>
        TableMissing = 1,

        /// <summary>A table holds more entries than its declared capacity.</summary>
        CapacityExceeded = 2,

        /// <summary>A watched native method is malformed, duplicated or out of order.</summary>
        WatchedMethodInvalid = 3,

        /// <summary>A syncable-context method is malformed, duplicated or out of order.</summary>
        SyncContextMethodInvalid = 4,

        /// <summary>A call token entry is not <c>Token|Kind|Callee</c> with a declared kind.</summary>
        CallTokenMalformed = 5,

        /// <summary>A call token names a callee that is not a watched native method.</summary>
        CallTokenTargetUnwatched = 6,

        /// <summary>Two call token entries share one token and kind.</summary>
        CallTokenDuplicate = 7,

        /// <summary>A declared entry kind has no call token, so its sites could never be found.</summary>
        KindWithoutCallToken = 8,

        /// <summary>A watch site is not <c>File.cs#Method|Type.Method</c>.</summary>
        WatchSiteMalformed = 9,

        /// <summary>A watch site targets a method that is not watched.</summary>
        WatchSiteTargetUnwatched = 10,

        /// <summary>The watch sites are not strictly ascending, which also catches a duplicate.</summary>
        WatchSiteOutOfOrder = 11,

        /// <summary>A row does not have the eight fields, or its file or method name is malformed.</summary>
        RowMalformed = 12,

        /// <summary>The entry kind is missing or not a declared value.</summary>
        KindUnknown = 13,

        /// <summary>The initiator source is missing or not a declared value.</summary>
        InitiatorUnknown = 14,

        /// <summary>The handling is missing or not a declared value.</summary>
        HandlingUnknown = 15,

        /// <summary>The status is missing or not a declared value.</summary>
        StatusUnknown = 16,

        /// <summary>The rows are not grouped by ascending native file.</summary>
        RowOutOfOrder = 17,

        /// <summary>The row's call token is not declared for its kind.</summary>
        CallTokenUndeclared = 18,

        /// <summary>An unwatched row names a watch site.</summary>
        UnwatchedNamesWatchSite = 19,

        /// <summary>A row is declared unwatched although a registered patch targets the method it calls.</summary>
        PatchedCalleeDeclaredUnwatched = 20,

        /// <summary>A row claims a handling but names no watch site.</summary>
        HandlingWithoutWatchSite = 21,

        /// <summary>The row's watch site is not in the watch site table.</summary>
        WatchSiteUnregistered = 22,

        /// <summary>The watch site patches neither the method the row calls nor the method the row is in.</summary>
        WatchSiteTargetMismatch = 23,

        /// <summary>A row is declared enforced without a host decision.</summary>
        EnforcedWithoutHostDecision = 24,

        /// <summary>A host-decided row is declared open.</summary>
        HostDecisionDeclaredOpen = 25,

        /// <summary>A host substitution is declared open or enforced; it runs on the host but carries no initiator.</summary>
        HostSubstitutionNotPartial = 26,

        /// <summary>A row that is only observed or announced claims a host decision.</summary>
        ObservationDeclaredDecided = 27,

        /// <summary>A launch inside a syncable context is not declared as one, or a row outside claims to be.</summary>
        SyncContextMismatch = 28,

        /// <summary>A Flow node site is not attributed to its parent script, or another site is.</summary>
        ParentScriptMismatch = 29,

        /// <summary>A row claims an interactor argument at a call that cannot pass one.</summary>
        InteractorNotCarried = 30,

        /// <summary>A persisted-queue initiator is claimed for something other than an object event.</summary>
        PersistedQueueMismatch = 31,

        /// <summary>A callback row is not attributed to its caller, or a forwarded initiator is claimed at a launch or an event.</summary>
        ForwardedInitiatorMismatch = 32
    }

    /// <summary>
    /// One native call site and the reviewed statement about it. A site is
    /// identified by its file, its call token and its ordinal among that
    /// token's occurrences in the file, so a row survives unrelated edits to
    /// the decompiled file while a new call still shifts the count.
    /// </summary>
    internal readonly struct ScriptEntryRow
    {
        internal ScriptEntryRow(
            string nativeFile,
            string method,
            string callToken,
            int ordinal,
            ScriptEntryKind kind,
            ScriptInitiatorSource initiator,
            ScriptEntryHandling handling,
            ScriptEntryStatus status,
            string watchSite)
        {
            NativeFile = nativeFile ?? string.Empty;
            Method = method ?? string.Empty;
            CallToken = callToken ?? string.Empty;
            Ordinal = ordinal;
            Kind = kind;
            Initiator = initiator;
            Handling = handling;
            Status = status;
            WatchSite = watchSite ?? string.Empty;
        }

        /// <summary>Decompiled file, relative to the assembly folder, with forward slashes.</summary>
        internal string NativeFile { get; }

        /// <summary>The declared member the call is written in. A call inside a delegate belongs to the member that declares the delegate.</summary>
        internal string Method { get; }

        /// <summary>The literal text that marks the call in the file.</summary>
        internal string CallToken { get; }

        /// <summary>One-based position among this token's occurrences in the file.</summary>
        internal int Ordinal { get; }

        internal ScriptEntryKind Kind { get; }

        internal ScriptInitiatorSource Initiator { get; }

        internal ScriptEntryHandling Handling { get; }

        internal ScriptEntryStatus Status { get; }

        /// <summary><c>File.cs#Method</c> of the mod method that watches the site, or empty when nothing does.</summary>
        internal string WatchSite { get; }

        /// <summary>The native method the call is written in, as <c>Type.Method</c>.</summary>
        internal string EnclosingMethod
        {
            get { return ScriptEntryCoverage.NativeTypeOf(NativeFile) + "." + Method; }
        }
    }

    /// <summary>The text that marks one kind of entry in native source and the native method that text calls.</summary>
    internal readonly struct ScriptEntryCallToken
    {
        internal ScriptEntryCallToken(string token, ScriptEntryKind kind, string calleeTarget)
        {
            Token = token ?? string.Empty;
            Kind = kind;
            CalleeTarget = calleeTarget ?? string.Empty;
        }

        internal string Token { get; }

        internal ScriptEntryKind Kind { get; }

        /// <summary>The called native method as <c>Type.Method</c>, or empty when the call is not one a patch can target by name.</summary>
        internal string CalleeTarget { get; }
    }

    /// <summary>One mod method that patches, or reflects on, a watched native script-entry method.</summary>
    internal readonly struct ScriptEntryWatchSite
    {
        internal ScriptEntryWatchSite(string patchFile, string patchMethod, string nativeTarget)
        {
            PatchFile = patchFile ?? string.Empty;
            PatchMethod = patchMethod ?? string.Empty;
            NativeTarget = nativeTarget ?? string.Empty;
        }

        /// <summary>Product source file, relative to the source root, with forward slashes.</summary>
        internal string PatchFile { get; }

        internal string PatchMethod { get; }

        internal string NativeTarget { get; }

        /// <summary>The form a row uses to name this site.</summary>
        internal string Name
        {
            get { return PatchFile + "#" + PatchMethod; }
        }
    }

    /// <summary>
    /// The reviewed inventory of the native call sites that start or resume a
    /// script, with where each initiator comes from and what the mod does with
    /// it today. The list is closed over a fixed set of call tokens, not over
    /// every way the engine can run a graph: a site exists here because one of
    /// the tokens in the call token table occurs in the decompiled game
    /// assembly. What no token can see is not a row. That is a call made by
    /// reflection or through a stored delegate, the controller sends inside
    /// the three event wrappers, a controller the graph library starts by
    /// itself when its object is enabled, nodes of the graph library that
    /// send events from inside a script, and every launch made by the mod's
    /// own code.
    ///
    /// Scripts are where most story state changes, and they start from dozens
    /// of unrelated places: quests, technologies, crafts, zones, items, drops,
    /// prayers, save repair, timers and other scripts. Until now only the patch
    /// code knew which of those the mod sees, and nothing said which of them
    /// receive an actor. Treating every script entry as a gameplay operation
    /// needs that list first. This table is the single reviewed statement of
    /// it. It is a declaration, not enforcement: no handler consults it,
    /// nothing is carried on the wire, and an open row is a recorded gap rather
    /// than an authority claim. Its harness fails when an occurrence of a
    /// call token has no row, when a row contradicts itself, or when a patch
    /// on a watched native method is added without being registered here.
    /// </summary>
    internal static class ScriptEntryCoverage
    {
        internal const int MaxRows = 128;
        internal const int MaxCallTokens = 16;
        internal const int MaxWatchSites = 32;
        internal const int MaxWatchedMethods = 16;
        internal const int MaxSyncContextMethods = 8;
        internal const int MaxTextLength = 160;
        internal const int MaxCallTokenLength = 64;

        /// <summary>Folder of the game's Flow node classes; a call written there is made by a running script.</summary>
        internal const string FlowNodeFolder = "FlowCanvas/Nodes/";

        /// <summary>The expression interpreter; a call registered there is made by an evaluated expression.</summary>
        internal const string ExpressionFile = "SmartExpression.cs";

        /// <summary>The one native method that can hand an interactor to a script.</summary>
        internal const string AttachMethod = "WorldGameObject.AttachFlowScript";

        private const string Cutscene = "Patches/Online/Progression/CutsceneSyncPatches.cs";
        private const string Completion = "Patches/Online/Progression/CutsceneSyncPatches.NativeCompletion.cs";

        private const string RunPrefix = Cutscene + "#RunFlowScript_Prefix";
        private const string AttachPrefix = Cutscene + "#AttachFlowScript_Prefix";
        private const string WgoEventPrefix = Cutscene + "#WorldGameObjectFireEvent_Prefix";
        private const string ScriptEventPrefix = Cutscene + "#CustomFlowScriptFireEvent_Prefix";
        private const string ScriptEventParamPrefix = Cutscene + "#CustomFlowScriptFireEventWithParam_Prefix";
        private const string GlobalEventPrefix = Cutscene + "#GlobalFlowEvent_Prefix";
        private const string CompletionPostfix = Completion + "#CustomFlowScript_NativeCompletionPostfix";
        private const string ZoneStartPrefix = "Patches/Online/World/GDZoneStartPatches.cs#ExecuteEvent_Prefix";

        // The native methods through which script work starts or resumes.
        // A mod patch on any of them is a watch site and must be registered.
        // Ordinal order.
        private static readonly string[] WatchedTable =
        {
            "CustomFlowScript.Create",
            "CustomFlowScript.FireEvent",
            "CustomFlowScript.StartBehaviour",
            "CustomFlowScript.TerminateMe",
            "FlowScriptEngine.SendEvent",
            "FlowScriptEngine.StartAllBehaviours",
            "GDZone.ExecuteEvent",
            "GS.RunFlowScript",
            "GS.Spawn",
            "WorldGameObject.AttachFlowScript",
            "WorldGameObject.CheckNeededAttachedScript",
            "WorldGameObject.FireEvent"
        };

        // Native methods the cutscene lane wraps in a syncable context. A
        // launch written inside one is announced; a launch anywhere else is
        // only a candidate. Ordinal order.
        private static readonly string[] SyncContextTable =
        {
            "CraftComponent.ProcessFinishedCraft",
            "WorldGameObject.DoZeroHPActivity"
        };

        // Token|Kind|Callee. The token is the text searched for in every
        // decompiled file. One token may mark two kinds when the receiver
        // decides which native method is called.
        private static readonly string[] CallTokenTable =
        {
            "GS.RunFlowScript(|GlobalRun|GS.RunFlowScript",
            ".AttachFlowScript(|AttachedRun|WorldGameObject.AttachFlowScript",
            "CustomFlowScript.Create(|DirectCreate|CustomFlowScript.Create",
            ".FireEvent(|WgoEvent|WorldGameObject.FireEvent",
            ".FireEvent(|ScriptEvent|CustomFlowScript.FireEvent",
            "FlowScriptEngine.SendEvent(|GlobalEvent|FlowScriptEngine.SendEvent",
            "ParseExpression(flowscript_name.Substring(1))|InlineExpression|",
            "on_finished(|FinishedCallback|",

            // The receiver is a script, a controller or any graph owner, so
            // the first token names no single method a patch could target.
            ".StartBehaviour(|ControllerStart|",
            "FlowScriptEngine.StartAllBehaviours(|ControllerStart|FlowScriptEngine.StartAllBehaviours"
        };

        // File#Method|Target for every mod method that names a watched native
        // method as a patch or reflection target. Strictly ascending.
        private static readonly string[] WatchSiteTable =
        {
            // This IL-rule factory names FireEvent as an exact OnComplete
            // continuation anchor. It is not a FireEvent patch or an entry
            // authority row; it lets the native movement rewrite validate the
            // callback tail before admitting observer movement.
            "Multiplayer/Players/ObservedNativeMovementContinuationTranspiler.cs#RulesFor|WorldGameObject.FireEvent",

            // Registers the object a native spawn returned as a cutscene
            // actor. It runs after the spawn has started the object's graphs
            // and does nothing to them.
            "Multiplayer/World/NpcVisualSync.cs#Postfix|GS.Spawn",

            // Note GB (decisions 106, 111, 113): the soul extractor's default interaction hold on FireEvent. The member's
            // start is held and the host fires the event once on its own copy.
            "Patches/Online/Gameplay/GraphOnBehalfPatches.cs#FireEvent_Prefix|WorldGameObject.FireEvent",

            // Event-report graph bookkeeping retains the exact returned graph with its accepted operation, then
            // retires the ticket when that graph terminates. It observes the native lifecycle without replacing it.
            "Patches/Online/Gameplay/TavernSettlementPatches.cs#RunFlowScript_Postfix|GS.RunFlowScript",
            "Patches/Online/Gameplay/TavernSettlementPatches.cs#TavernEventGraph_Terminated|CustomFlowScript.TerminateMe",

            // Notes FM and FP (decision 111): the creation holds stop a member's craft-end script start inside a native
            // completion and let the host's on-behalf run through. They name the two start sites of ProcessFinishedCraft.
            "Patches/Online/Gameplay/ZombieWorkerCreatePatches.cs#AttachFlowScript_Prefix|WorldGameObject.AttachFlowScript",
            "Patches/Online/Gameplay/ZombieWorkerCreatePatches.cs#RunFlowScript_Prefix|GS.RunFlowScript",
            // An incomplete worker creation graph drops its callback ticket when the native script terminates.
            "Patches/Online/Gameplay/ZombieWorkerFlowSpawnPatches.cs#TerminateMe_Postfix|CustomFlowScript.TerminateMe",

            Completion + "#AttachFlowScript_NativeLifetimePostfix|WorldGameObject.AttachFlowScript",
            CompletionPostfix + "|CustomFlowScript.TerminateMe",
            Completion + "#RunFlowScript_NativeLifetimePostfix|GS.RunFlowScript",
            AttachPrefix + "|WorldGameObject.AttachFlowScript",
            ScriptEventParamPrefix + "|CustomFlowScript.FireEvent",
            ScriptEventPrefix + "|CustomFlowScript.FireEvent",
            GlobalEventPrefix + "|FlowScriptEngine.SendEvent",
            RunPrefix + "|GS.RunFlowScript",
            Cutscene + "#WorldGameObjectFireEventWithParam_Prefix|WorldGameObject.FireEvent",
            WgoEventPrefix + "|WorldGameObject.FireEvent",

            // Inside a dungeon floor scope the spawn node's call to GS.Spawn is
            // replaced by the mod's own copy of that method, which starts the
            // object's graphs itself. The native start is then not reached.
            "Patches/Online/Progression/DungeonFlowSpawnPatches.cs#Transpiler|GS.Spawn",

            // Not a patch on FireEvent: the dungeon object-event transpiler
            // lists it among the effects it expects inside the guarded callback.
            "Patches/Online/Progression/DungeonObjectEventPatches.cs#EffectMethods|WorldGameObject.FireEvent",

            // Observer replay marks (note FD): the script instance that a replayed run starts is marked after GS.RunFlowScript
            // returns, and its mark ends when the script terminates. Neither changes the native start or completion.
            "Patches/Online/Progression/ObserverReplayFlowPatches.cs#RunFlowScript_Postfix|GS.RunFlowScript",
            "Patches/Online/Progression/ObserverReplayFlowPatches.cs#TerminateMe_Prefix|CustomFlowScript.TerminateMe",
            // Captures only the catalog-bound Red Eye intro attempt, then uses its exact native-returned script; no new entry row.
            "Patches/Online/Progression/RedEyeIntroFormationRunFlowScriptPatch.cs#RunFlowScript_Prefix|GS.RunFlowScript",

            // Slice s-body3b (decision 116, note GG): the exact start nonce is copied from the native lifetime record after the
            // attached script is returned, and its end releases the object's token when that script terminates.
            "Patches/Online/Progression/SceneObjectGraphCopyPatches.cs#TerminateMe_ObjectGraphPostfix|CustomFlowScript.TerminateMe",

            // The guest's native GS.Spawn of Flow_SpawnWGO is captured after the native call (note DE). The object takes a
            // temporary ID, and the write goes through the scene lane. The capture changes no state of the native spawn.
            "Patches/Online/Progression/SceneWriteFamilyPatches.cs#SpawnWGO_Postfix|GS.Spawn",

            // Records the local actor before Gerry's exact cemetery event starts its asynchronous graph; the native event runs unchanged.
            "Patches/Online/Progression/StoryRewardNodeDeliveryPatches.cs#Prefix|WorldGameObject.FireEvent",

            // The retired-NPC wrapper falls back to the exact global native runner with the original script name and
            // callback. The TechDefinition row retains its candidate-only actor/effect classification and global-prefix binding.
            "Patches/Online/Progression/StoryTechnologyRepairFlowPatches.cs#GetNativeRunFlowScript|GS.RunFlowScript",

            // Observes one tutorial event to schedule a repair; never skips it.
            "Patches/Online/World/BishopScheduleRepairPatches.cs#WorldGameObject_FireEvent_Prefix|WorldGameObject.FireEvent",

            // Slice f-zonestarts (note FB). A catalog-bound GD zone script is held for a guest or run under the same
            // lobby-host policy as GS.RunFlowScript. The prefix is on the zone entry (ExecuteEvent), which is the method
            // the zone row sits in; CustomFlowScript.Create itself is still not patched.
            ZoneStartPrefix + "|GDZone.ExecuteEvent",

            // Marks the host's schedule-timer window for spawn_, despawn_ and do_behavior_ events. It
            // reads the event name and sets no state, and it never stops or changes the event.
            "Patches/Online/World/NpcScheduleWalkPatches.cs#Prefix|WorldGameObject.FireEvent"
        };

        // NativeFile|Method|CallToken|Kind|Initiator|Handling|Status|WatchSite.
        // Grouped by file in ordinal order and, inside a file, in source order.
        private static readonly string[] RowTable =
        {
            // Placing a building runs the craft's end script. The "name:event"
            // form starts the script, sends it one event, and then natively
            // also runs the unsplit string as a script name.
            // The script the wrapper returned is started a second time before
            // the event is sent. The result is used without a null check, so
            // a launch the global prefix skips is dereferenced here.
            "BuildModeLogics.cs|DoPlace|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,
            "BuildModeLogics.cs|DoPlace|.StartBehaviour(|ControllerStart|LocalPlayerImplicit|Unwatched|Open|",
            "BuildModeLogics.cs|DoPlace|.FireEvent(|ScriptEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + ScriptEventParamPrefix,
            "BuildModeLogics.cs|DoPlace|.FireEvent(|ScriptEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + ScriptEventPrefix,
            "BuildModeLogics.cs|DoPlace|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // Craft completion. The station lease decides who completes the
            // craft (interaction path StationCompletion); the end script is
            // still launched by the completing peer, which announces it.
            // Autonomous crafts arrive here as well, with no player at all.
            // The "name:event" form starts the returned script again, as
            // placing a building does, and with the same unchecked result.
            "CraftComponent.cs|ProcessFinishedCraft|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + RunPrefix,
            "CraftComponent.cs|ProcessFinishedCraft|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + RunPrefix,
            "CraftComponent.cs|ProcessFinishedCraft|.StartBehaviour(|ControllerStart|LocalPlayerImplicit|Unwatched|Open|",
            "CraftComponent.cs|ProcessFinishedCraft|.FireEvent(|ScriptEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + ScriptEventParamPrefix,
            "CraftComponent.cs|ProcessFinishedCraft|.FireEvent(|ScriptEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + ScriptEventPrefix,
            "CraftComponent.cs|ProcessFinishedCraft|.AttachFlowScript(|AttachedRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + AttachPrefix,
            "CraftComponent.cs|ProcessFinishedCraft|.FireEvent(|WgoEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            // The name overload forwards to the graph overload. Nothing patches
            // Create itself, which is why a direct caller is invisible.
            "CustomFlowScript.cs|Create|CustomFlowScript.Create(|DirectCreate|ForwardedFromCaller|Unwatched|Open|",

            // The script's own start method hands the call to its controller.
            "CustomFlowScript.cs|StartBehaviour|.StartBehaviour(|ControllerStart|ForwardedFromCaller|Unwatched|Open|",

            // The engine invokes the callback given at entry. A waiting parent
            // script or scheduler resumes here, on the peer that ran the script.
            "CustomFlowScript.cs|TerminateMe|on_finished(|FinishedCallback|ForwardedFromCaller|CinematicCandidateOnly|Open|" + CompletionPostfix,

            // Replays a story cutscene from the time machine menu.
            "CutsceneManager.cs|ExecuteCutscene|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // An item definition may name a script to run when it is dropped.
            "DropResGameObject.cs|Drop|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // Projectile and effect definitions fire an event at their target.
            "EventDefinition.cs|Invoke|.FireEvent(|WgoEvent|SystemNoPlayer|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            "FlowCanvas/Nodes/Flow_AddScriptToWGO.cs|RegisterPorts|.AttachFlowScript(|AttachedRun|ParentScript|CinematicCandidateOnly|Open|" + AttachPrefix,
            "FlowCanvas/Nodes/Flow_AddScriptToWGOsList.cs|RegisterPorts|.AttachFlowScript(|AttachedRun|ParentScript|CinematicCandidateOnly|Open|" + AttachPrefix,

            // Always deferred through a short native timer, so the event is
            // fired after the node that asked for it has returned.
            "FlowCanvas/Nodes/Flow_FireEvent.cs|RegisterPorts|.FireEvent(|WgoEvent|ParentScript|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            "FlowCanvas/Nodes/Flow_RunScript.cs|RegisterPorts|FlowScriptEngine.SendEvent(|GlobalEvent|ParentScript|CinematicCandidateOnly|Open|" + GlobalEventPrefix,
            "FlowCanvas/Nodes/Flow_RunScript.cs|RegisterPorts|GS.RunFlowScript(|GlobalRun|ParentScript|CinematicCandidateOnly|Open|" + RunPrefix,

            // The body of the start-everything call: each scene script's
            // controller is started in turn.
            "FlowScriptEngine.cs|StartAllBehaviours|.StartBehaviour(|ControllerStart|ForwardedFromCaller|Unwatched|Open|",

            // A zone's enter, exit and crossing events create their script
            // directly, below both wrappers. Slice f-zonestarts (note FB) gives
            // the entry a prefix: a catalog-bound script of a lobby-host
            // cutscene is held on a guest and the host is asked, and the same
            // approved token lets it run; every other start runs as before. The
            // entering player decides, and the zone runs only on that player's
            // own game (OnlineZonePatches). The script an object definition
            // attaches is loaded and started below both wrappers and below
            // Create as well; see CheckNeededAttachedScript at the end of this table.
            "GDZone.cs|ExecuteEvent|CustomFlowScript.Create(|DirectCreate|LocalPlayerImplicit|HostSuppressedOnMember|Partial|" + ZoneStartPrefix,

            // A native spawn starts every graph the new object carries. The
            // callers are spawn nodes and one behaviour tree task. Two mod
            // sites target Spawn and are registered; neither watches this
            // start: one registers the returned object as a cutscene actor,
            // the other replaces the whole call inside a dungeon floor scope
            // with the mod's own copy, which starts the graphs itself.
            "GS.cs|Spawn|.StartBehaviour(|ControllerStart|ForwardedFromCaller|Unwatched|Open|",

            // The body of the global wrapper, so every global launch passes
            // here. The prefix skips it on a member for a script the story
            // catalogue assigns to the lobby host, so such a script runs only
            // when the host's own game reaches the launch, and then under the
            // host's player. That is a substitution, not a decision for the
            // member who triggered it. It is keyed by script name, not by
            // caller, which is why it is recorded here and not on the twenty
            // global launch rows. The same prefix also skips the launch in
            // three transient states that are not ownership decisions: while
            // the host applies another player's zero-HP result, for the
            // duplicate first-sleep script of a synchronized wake, and for a
            // local duplicate of a remote live session.
            "GS.cs|RunFlowScript|CustomFlowScript.Create(|DirectCreate|ForwardedFromCaller|HostSuppressedOnMember|Partial|" + RunPrefix,

            // Save repair that runs while a save is loaded, on every peer that
            // loads one.
            "GameSave.cs|LateSaveFixer|.FireEvent(|WgoEvent|SystemNoPlayer|CinematicCandidateOnly|Open|" + WgoEventPrefix,
            "GameSave.cs|LateSaveFixer|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,

            "Item.cs|UseItem|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // Game logics run from the simulation tick, not from a player.
            "LogicData.cs|Execute|.FireEvent(|WgoEvent|SystemNoPlayer|CinematicCandidateOnly|Open|" + WgoEventPrefix,
            "LogicData.cs|RunScripts|FlowScriptEngine.SendEvent(|GlobalEvent|SystemNoPlayer|CinematicCandidateOnly|Open|" + GlobalEventPrefix,
            "LogicData.cs|RunScript|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,

            // An object that finished walking fires the event its route named.
            "MovementComponent.cs|OnComplete|.FireEvent(|WgoEvent|SystemNoPlayer|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            "PrayCraftGUI.cs|OnPrayButtonPressed|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // Quest start, success and failure scripts, run by the quest system
            // on whichever peer changed the quest state.
            "QuestDefinition.cs|StartStartingScripts|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,
            "QuestDefinition.cs|StartSucceedScript|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,
            "QuestDefinition.cs|StartFailedScript|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,

            // Entering a loaded save starts every scene script, on every peer
            // that loads one. These are the scripts the global events wake.
            "SaveSlotsMenuGUI.cs|StartPlayingGame|FlowScriptEngine.StartAllBehaviours(|ControllerStart|SystemNoPlayer|Unwatched|Open|",

            // PutBarmanToWGO moves the local player's carried item and then
            // runs a script; StartEvent fires an event at the evaluated object.
            "SmartExpression.cs|CheckExpressionInit|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,
            "SmartExpression.cs|CheckExpressionInit|.FireEvent(|WgoEvent|ParentScript|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            "TechDefinition.cs|ApplyTech|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + RunPrefix,

            // Delayed events are stored with the object as an id and a delay
            // and are saved with it. Whoever asked for the event is gone by
            // the time the queue is drained.
            "WorldGameObject.cs|UpdateDelayedEvents|.FireEvent(|WgoEvent|PersistedQueueNoActor|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            // The interaction event (interaction paths AttachedScriptQueuedEvent,
            // AttachedScriptDefaultEvent, NpcQueuedEvent and NpcDonkeyRequest).
            // Interact knows the interacting object but FireEvent does not take it.
            "WorldGameObject.cs|Interact|.FireEvent(|WgoEvent|LocalPlayerImplicit|CinematicCandidateOnly|Open|" + WgoEventPrefix,

            // The three interaction scripts (interaction paths
            // CraftInteractionScript, RunScriptInteraction and
            // ChestInteractionScript). These are the only launches that pass
            // the interacting object on.
            "WorldGameObject.cs|Interact|.AttachFlowScript(|AttachedRun|InteractorArgument|CinematicCandidateOnly|Open|" + AttachPrefix,
            "WorldGameObject.cs|Interact|.AttachFlowScript(|AttachedRun|InteractorArgument|CinematicCandidateOnly|Open|" + AttachPrefix,
            "WorldGameObject.cs|Interact|.AttachFlowScript(|AttachedRun|InteractorArgument|CinematicCandidateOnly|Open|" + AttachPrefix,

            // The script an object runs when its hit points reach zero
            // (interaction paths ZeroHpTerminalStockSkull and
            // ZeroHpTerminalOther). The interactor is passed as null. The peer
            // whose work emptied the object runs and announces the script.
            "WorldGameObject.cs|DoZeroHPActivity|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + RunPrefix,
            "WorldGameObject.cs|DoZeroHPActivity|.AttachFlowScript(|AttachedRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + AttachPrefix,
            "WorldGameObject.cs|DoZeroHPActivity|GS.RunFlowScript(|GlobalRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + RunPrefix,
            "WorldGameObject.cs|DoZeroHPActivity|.AttachFlowScript(|AttachedRun|LocalPlayerImplicit|SyncContextBroadcast|Open|" + AttachPrefix,

            // Inside the attach wrapper. An empty name and an inline expression
            // both call the finished callback at once, and the expression is
            // evaluated against the object with no character, so the interactor
            // the wrapper received is dropped. The attach prefix returns early
            // for both forms without recording anything. One state comes first:
            // while the host applies another player's zero-HP result the prefix
            // skips the whole wrapper, so on the host these three sites do not
            // run at all then.
            "WorldGameObject.cs|AttachFlowScript|on_finished(|FinishedCallback|ForwardedFromCaller|Unwatched|Open|",
            "WorldGameObject.cs|AttachFlowScript|ParseExpression(flowscript_name.Substring(1))|InlineExpression|LocalPlayerImplicit|Unwatched|Open|",
            "WorldGameObject.cs|AttachFlowScript|on_finished(|FinishedCallback|ForwardedFromCaller|Unwatched|Open|",

            // The body of the attach wrapper. The interactor it received is
            // stored on the new script right after this call.
            "WorldGameObject.cs|AttachFlowScript|CustomFlowScript.Create(|DirectCreate|InteractorArgument|CinematicCandidateOnly|Open|" + AttachPrefix,

            // Removing a building runs the removal craft's end script. A shared immediate or
            // timed removal runs it on the host, inside the host's guarded apply
            // (SpawnSync.Removal.cs, ApplyRemovalOnHost), with no acting player in scope. A
            // personal or offline removal still runs it for the local player. One row cannot
            // hold both, so the row carries the label of the shared case.
            "WorldGameObject.cs|MarkForRemoval|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,
            "WorldGameObject.cs|MarkForRemoval|GS.RunFlowScript(|GlobalRun|SystemNoPlayer|CinematicCandidateOnly|Open|" + RunPrefix,

            // The script an object definition attaches: the graph is loaded by
            // name, put on the object's own controller and, when the object
            // already had a controller, restarted here. A controller that was
            // just added is not started by this call. This is the script every
            // object event fires into, and it passes neither wrapper nor
            // Create. It runs when an object is set up or spawned, on each peer.
            "WorldGameObject.cs|CheckNeededAttachedScript|.StartBehaviour(|ControllerStart|SystemNoPlayer|Unwatched|Open|"
        };

        private static readonly ScriptEntryRow[] ParsedRows = ParseRows(RowTable);
        private static readonly ScriptEntryCallToken[] ParsedCallTokens = ParseCallTokens(CallTokenTable);
        private static readonly ScriptEntryWatchSite[] ParsedWatchSites = ParseWatchSites(WatchSiteTable);

        /// <summary>The rows as written, for the audit that compares them with native source.</summary>
        internal static readonly IReadOnlyList<string> RowText = Array.AsReadOnly(RowTable);

        /// <summary>The call tokens as written.</summary>
        internal static readonly IReadOnlyList<string> CallTokenText = Array.AsReadOnly(CallTokenTable);

        /// <summary>The watch sites as written.</summary>
        internal static readonly IReadOnlyList<string> WatchSiteText = Array.AsReadOnly(WatchSiteTable);

        /// <summary>Every row that parses. A malformed row is absent here and reported by <see cref="Validate"/>.</summary>
        internal static readonly IReadOnlyList<ScriptEntryRow> Rows = Array.AsReadOnly(ParsedRows);

        /// <summary>Every call token that parses.</summary>
        internal static readonly IReadOnlyList<ScriptEntryCallToken> CallTokens = Array.AsReadOnly(ParsedCallTokens);

        /// <summary>Every watch site that parses.</summary>
        internal static readonly IReadOnlyList<ScriptEntryWatchSite> WatchSites = Array.AsReadOnly(ParsedWatchSites);

        /// <summary>The native methods through which script work starts or resumes, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> WatchedNativeMethods = Array.AsReadOnly(WatchedTable);

        /// <summary>The native methods the cutscene lane wraps in a syncable context, in ordinal order.</summary>
        internal static readonly IReadOnlyList<string> SyncContextMethods = Array.AsReadOnly(SyncContextTable);

        /// <summary>
        /// Looks a site up by its identity. An unknown site is refused rather
        /// than answered with a default, so a caller cannot mistake a missing
        /// row for a reviewed one.
        /// </summary>
        internal static bool TryGet(string nativeFile, string callToken, int ordinal, out ScriptEntryRow row)
        {
            if (nativeFile != null && callToken != null && ordinal > 0)
            {
                for (int i = 0; i < ParsedRows.Length; i++)
                {
                    ScriptEntryRow candidate = ParsedRows[i];
                    if (candidate.Ordinal == ordinal &&
                        string.Equals(candidate.NativeFile, nativeFile, StringComparison.Ordinal) &&
                        string.Equals(candidate.CallToken, callToken, StringComparison.Ordinal))
                    {
                        row = candidate;
                        return true;
                    }
                }
            }

            row = default(ScriptEntryRow);
            return false;
        }

        /// <summary>
        /// Whether the game hands the script an actor at this kind of site.
        /// Every other source means the acting player has to be supplied by
        /// whatever intercepts the entry, because the game does not carry one.
        /// </summary>
        internal static bool CarriesInitiator(ScriptInitiatorSource source)
        {
            return source == ScriptInitiatorSource.InteractorArgument;
        }

        /// <summary>
        /// Whether the host decides the entry for the requesting actor. A host
        /// substitution does not count: the host runs the script, but for its
        /// own player.
        /// </summary>
        internal static bool IsHostDecision(ScriptEntryHandling handling)
        {
            return handling == ScriptEntryHandling.HostDecided;
        }

        /// <summary>The native type a decompiled file declares: its name without folder and extension.</summary>
        internal static string NativeTypeOf(string nativeFile)
        {
            if (string.IsNullOrEmpty(nativeFile))
                return string.Empty;
            int start = nativeFile.LastIndexOf('/') + 1;
            int end = nativeFile.EndsWith(".cs", StringComparison.Ordinal) ? nativeFile.Length - 3 : nativeFile.Length;
            return end > start ? nativeFile.Substring(start, end - start) : string.Empty;
        }

        /// <summary>
        /// Checks the built-in tables against the contract. The message is
        /// empty on success and otherwise starts with the fault's name.
        /// </summary>
        internal static bool Validate(out string firstViolation)
        {
            ScriptEntryCoverageFault fault;
            string detail;
            if (ValidateTables(RowText, CallTokenText, WatchSiteText, WatchedNativeMethods, SyncContextMethods,
                out fault, out detail))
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
            IReadOnlyList<string> rows,
            IReadOnlyList<string> callTokens,
            IReadOnlyList<string> watchSites,
            IReadOnlyList<string> watchedMethods,
            IReadOnlyList<string> syncContextMethods,
            out ScriptEntryCoverageFault fault,
            out string detail)
        {
            if (rows == null || callTokens == null || watchSites == null || watchedMethods == null ||
                syncContextMethods == null)
            {
                return Fail(ScriptEntryCoverageFault.TableMissing, "table", out fault, out detail);
            }

            if (rows.Count > MaxRows || callTokens.Count > MaxCallTokens || watchSites.Count > MaxWatchSites ||
                watchedMethods.Count > MaxWatchedMethods || syncContextMethods.Count > MaxSyncContextMethods)
            {
                return Fail(ScriptEntryCoverageFault.CapacityExceeded, "table", out fault, out detail);
            }

            for (int i = 0; i < watchedMethods.Count; i++)
            {
                if (!IsNativeMethodName(watchedMethods[i]) ||
                    (i > 0 && string.CompareOrdinal(watchedMethods[i - 1], watchedMethods[i]) >= 0))
                {
                    return Fail(ScriptEntryCoverageFault.WatchedMethodInvalid, "watched method " + i,
                        out fault, out detail);
                }
            }

            for (int i = 0; i < syncContextMethods.Count; i++)
            {
                if (!IsNativeMethodName(syncContextMethods[i]) ||
                    (i > 0 && string.CompareOrdinal(syncContextMethods[i - 1], syncContextMethods[i]) >= 0))
                {
                    return Fail(ScriptEntryCoverageFault.SyncContextMethodInvalid, "context method " + i,
                        out fault, out detail);
                }
            }

            var tokens = new List<ScriptEntryCallToken>(callTokens.Count);
            for (int i = 0; i < callTokens.Count; i++)
            {
                ScriptEntryCallToken token;
                if (!TryParseCallToken(callTokens[i], out token))
                    return Fail(ScriptEntryCoverageFault.CallTokenMalformed, "call token " + i, out fault, out detail);
                if (token.CalleeTarget.Length != 0 && !Contains(watchedMethods, token.CalleeTarget))
                {
                    return Fail(ScriptEntryCoverageFault.CallTokenTargetUnwatched, "call token " + i,
                        out fault, out detail);
                }

                ScriptEntryCallToken existing;
                if (TryFindToken(tokens, token.Token, token.Kind, out existing))
                    return Fail(ScriptEntryCoverageFault.CallTokenDuplicate, "call token " + i, out fault, out detail);
                tokens.Add(token);
            }

            foreach (ScriptEntryKind declared in Enum.GetValues(typeof(ScriptEntryKind)))
            {
                if (declared != ScriptEntryKind.None && !AnyTokenOfKind(tokens, declared))
                {
                    return Fail(ScriptEntryCoverageFault.KindWithoutCallToken, declared.ToString(),
                        out fault, out detail);
                }
            }

            var sites = new List<ScriptEntryWatchSite>(watchSites.Count);
            for (int i = 0; i < watchSites.Count; i++)
            {
                ScriptEntryWatchSite site;
                if (!TryParseWatchSite(watchSites[i], out site))
                    return Fail(ScriptEntryCoverageFault.WatchSiteMalformed, "watch site " + i, out fault, out detail);
                if (!Contains(watchedMethods, site.NativeTarget))
                {
                    return Fail(ScriptEntryCoverageFault.WatchSiteTargetUnwatched, "watch site " + i,
                        out fault, out detail);
                }

                if (i > 0 && string.CompareOrdinal(watchSites[i - 1], watchSites[i]) >= 0)
                {
                    return Fail(ScriptEntryCoverageFault.WatchSiteOutOfOrder, "watch site " + i,
                        out fault, out detail);
                }

                sites.Add(site);
            }

            string previousFile = null;
            for (int i = 0; i < rows.Count; i++)
            {
                ScriptEntryRow row;
                ScriptEntryCoverageFault rowFault;
                if (!TryParseRow(rows[i], 0, out row, out rowFault))
                    return Fail(rowFault, "row " + i, out fault, out detail);
                if (previousFile != null && string.CompareOrdinal(previousFile, row.NativeFile) > 0)
                    return Fail(ScriptEntryCoverageFault.RowOutOfOrder, "row " + i, out fault, out detail);
                previousFile = row.NativeFile;

                rowFault = ValidateRow(row, tokens, sites, syncContextMethods);
                if (rowFault != ScriptEntryCoverageFault.None)
                {
                    return Fail(rowFault, "row " + i + " " + row.NativeFile + " " + row.Method,
                        out fault, out detail);
                }
            }

            fault = ScriptEntryCoverageFault.None;
            detail = string.Empty;
            return true;
        }

        /// <summary>
        /// One startup-style line with the size of every class of row, so a
        /// log or a review shows how many script entries are still unwatched,
        /// only observed, or without an actor.
        /// </summary>
        internal static string DescribeCoverage()
        {
            int[] kinds = new int[10];
            int[] initiators = new int[7];
            int[] handlings = new int[6];
            int[] statuses = new int[4];
            for (int i = 0; i < ParsedRows.Length; i++)
            {
                ScriptEntryRow row = ParsedRows[i];
                kinds[(int)row.Kind]++;
                initiators[(int)row.Initiator]++;
                handlings[(int)row.Handling]++;
                statuses[(int)row.Status]++;
            }

            return "sites=" + ParsedRows.Length +
                " global_run=" + kinds[(int)ScriptEntryKind.GlobalRun] +
                " attached_run=" + kinds[(int)ScriptEntryKind.AttachedRun] +
                " direct_create=" + kinds[(int)ScriptEntryKind.DirectCreate] +
                " wgo_event=" + kinds[(int)ScriptEntryKind.WgoEvent] +
                " script_event=" + kinds[(int)ScriptEntryKind.ScriptEvent] +
                " global_event=" + kinds[(int)ScriptEntryKind.GlobalEvent] +
                " inline_expression=" + kinds[(int)ScriptEntryKind.InlineExpression] +
                " finished_callback=" + kinds[(int)ScriptEntryKind.FinishedCallback] +
                " controller_start=" + kinds[(int)ScriptEntryKind.ControllerStart] +
                " interactor=" + initiators[(int)ScriptInitiatorSource.InteractorArgument] +
                " local_player=" + initiators[(int)ScriptInitiatorSource.LocalPlayerImplicit] +
                " system=" + initiators[(int)ScriptInitiatorSource.SystemNoPlayer] +
                " parent_script=" + initiators[(int)ScriptInitiatorSource.ParentScript] +
                " persisted_queue=" + initiators[(int)ScriptInitiatorSource.PersistedQueueNoActor] +
                " forwarded=" + initiators[(int)ScriptInitiatorSource.ForwardedFromCaller] +
                " unwatched=" + handlings[(int)ScriptEntryHandling.Unwatched] +
                " candidate_only=" + handlings[(int)ScriptEntryHandling.CinematicCandidateOnly] +
                " sync_context=" + handlings[(int)ScriptEntryHandling.SyncContextBroadcast] +
                " host_suppressed=" + handlings[(int)ScriptEntryHandling.HostSuppressedOnMember] +
                " host_decided=" + handlings[(int)ScriptEntryHandling.HostDecided] +
                " open=" + statuses[(int)ScriptEntryStatus.Open] +
                " partial=" + statuses[(int)ScriptEntryStatus.Partial] +
                " enforced=" + statuses[(int)ScriptEntryStatus.Enforced] +
                " watched_methods=" + WatchedTable.Length +
                " watch_sites=" + ParsedWatchSites.Length;
        }

        /// <summary>
        /// Reads one row. The ordinal is supplied by the caller because it is a
        /// property of the row's position among its neighbours, not of its text.
        /// </summary>
        internal static bool TryParseRow(
            string text,
            int ordinal,
            out ScriptEntryRow row,
            out ScriptEntryCoverageFault fault)
        {
            row = default(ScriptEntryRow);
            string[] fields = SplitFields(text, 8);
            if (fields == null || !IsSourceFile(fields[0]) || !IsIdentifier(fields[1], 0, fields[1].Length) ||
                !IsCallToken(fields[2]) || (fields[7].Length != 0 && !IsWatchSiteName(fields[7])))
            {
                fault = ScriptEntryCoverageFault.RowMalformed;
                return false;
            }

            byte kind;
            byte initiator;
            byte handling;
            byte status;
            if (!TryParseName(typeof(ScriptEntryKind), fields[3], out kind))
            {
                fault = ScriptEntryCoverageFault.KindUnknown;
                return false;
            }

            if (!TryParseName(typeof(ScriptInitiatorSource), fields[4], out initiator))
            {
                fault = ScriptEntryCoverageFault.InitiatorUnknown;
                return false;
            }

            if (!TryParseName(typeof(ScriptEntryHandling), fields[5], out handling))
            {
                fault = ScriptEntryCoverageFault.HandlingUnknown;
                return false;
            }

            if (!TryParseName(typeof(ScriptEntryStatus), fields[6], out status))
            {
                fault = ScriptEntryCoverageFault.StatusUnknown;
                return false;
            }

            row = new ScriptEntryRow(fields[0], fields[1], fields[2], ordinal, (ScriptEntryKind)kind,
                (ScriptInitiatorSource)initiator, (ScriptEntryHandling)handling, (ScriptEntryStatus)status, fields[7]);
            fault = ScriptEntryCoverageFault.None;
            return true;
        }

        internal static bool TryParseCallToken(string text, out ScriptEntryCallToken token)
        {
            token = default(ScriptEntryCallToken);
            string[] fields = SplitFields(text, 3);
            byte kind;
            if (fields == null || !IsCallToken(fields[0]) ||
                !TryParseName(typeof(ScriptEntryKind), fields[1], out kind) ||
                (fields[2].Length != 0 && !IsNativeMethodName(fields[2])))
            {
                return false;
            }

            token = new ScriptEntryCallToken(fields[0], (ScriptEntryKind)kind, fields[2]);
            return true;
        }

        internal static bool TryParseWatchSite(string text, out ScriptEntryWatchSite site)
        {
            site = default(ScriptEntryWatchSite);
            string[] fields = SplitFields(text, 2);
            if (fields == null || !IsWatchSiteName(fields[0]) || !IsNativeMethodName(fields[1]))
                return false;
            int mark = fields[0].IndexOf('#');
            site = new ScriptEntryWatchSite(fields[0].Substring(0, mark), fields[0].Substring(mark + 1), fields[1]);
            return true;
        }

        private static ScriptEntryCoverageFault ValidateRow(
            ScriptEntryRow row,
            List<ScriptEntryCallToken> tokens,
            List<ScriptEntryWatchSite> sites,
            IReadOnlyList<string> syncContextMethods)
        {
            ScriptEntryCallToken token;
            if (!TryFindToken(tokens, row.CallToken, row.Kind, out token))
                return ScriptEntryCoverageFault.CallTokenUndeclared;

            string enclosing = row.EnclosingMethod;
            if (row.Handling == ScriptEntryHandling.Unwatched)
            {
                if (row.WatchSite.Length != 0)
                    return ScriptEntryCoverageFault.UnwatchedNamesWatchSite;
                if (token.CalleeTarget.Length != 0 && AnySiteTargets(sites, token.CalleeTarget))
                    return ScriptEntryCoverageFault.PatchedCalleeDeclaredUnwatched;
            }
            else
            {
                if (row.WatchSite.Length == 0)
                    return ScriptEntryCoverageFault.HandlingWithoutWatchSite;
                ScriptEntryWatchSite site;
                if (!TryFindSite(sites, row.WatchSite, out site))
                    return ScriptEntryCoverageFault.WatchSiteUnregistered;
                if (!string.Equals(site.NativeTarget, token.CalleeTarget, StringComparison.Ordinal) &&
                    !string.Equals(site.NativeTarget, enclosing, StringComparison.Ordinal))
                {
                    return ScriptEntryCoverageFault.WatchSiteTargetMismatch;
                }
            }

            if (row.Status == ScriptEntryStatus.Enforced && !IsHostDecision(row.Handling))
                return ScriptEntryCoverageFault.EnforcedWithoutHostDecision;
            if (IsHostDecision(row.Handling) && row.Status == ScriptEntryStatus.Open)
                return ScriptEntryCoverageFault.HostDecisionDeclaredOpen;
            if (row.Handling == ScriptEntryHandling.HostSuppressedOnMember && row.Status != ScriptEntryStatus.Partial)
                return ScriptEntryCoverageFault.HostSubstitutionNotPartial;
            bool observedOnly = row.Handling == ScriptEntryHandling.Unwatched ||
                row.Handling == ScriptEntryHandling.CinematicCandidateOnly ||
                row.Handling == ScriptEntryHandling.SyncContextBroadcast;
            if (observedOnly && row.Status != ScriptEntryStatus.Open)
                return ScriptEntryCoverageFault.ObservationDeclaredDecided;

            bool launch = row.Kind == ScriptEntryKind.GlobalRun || row.Kind == ScriptEntryKind.AttachedRun;
            bool inContext = launch && Contains(syncContextMethods, enclosing);
            if (row.Handling == ScriptEntryHandling.SyncContextBroadcast && !inContext)
                return ScriptEntryCoverageFault.SyncContextMismatch;
            if (inContext && (row.Handling == ScriptEntryHandling.Unwatched ||
                row.Handling == ScriptEntryHandling.CinematicCandidateOnly))
            {
                return ScriptEntryCoverageFault.SyncContextMismatch;
            }

            bool flowNode = row.NativeFile.StartsWith(FlowNodeFolder, StringComparison.Ordinal);
            bool parentScript = row.Initiator == ScriptInitiatorSource.ParentScript;
            if (flowNode && !parentScript)
                return ScriptEntryCoverageFault.ParentScriptMismatch;
            if (parentScript && !flowNode && !string.Equals(row.NativeFile, ExpressionFile, StringComparison.Ordinal))
                return ScriptEntryCoverageFault.ParentScriptMismatch;

            if (row.Initiator == ScriptInitiatorSource.InteractorArgument &&
                row.Kind != ScriptEntryKind.AttachedRun &&
                !string.Equals(enclosing, AttachMethod, StringComparison.Ordinal))
            {
                return ScriptEntryCoverageFault.InteractorNotCarried;
            }

            if (row.Initiator == ScriptInitiatorSource.PersistedQueueNoActor && row.Kind != ScriptEntryKind.WgoEvent)
                return ScriptEntryCoverageFault.PersistedQueueMismatch;

            bool forwarded = row.Initiator == ScriptInitiatorSource.ForwardedFromCaller;
            if (row.Kind == ScriptEntryKind.FinishedCallback && !forwarded)
                return ScriptEntryCoverageFault.ForwardedInitiatorMismatch;
            if (forwarded && row.Kind != ScriptEntryKind.FinishedCallback &&
                row.Kind != ScriptEntryKind.DirectCreate && row.Kind != ScriptEntryKind.ControllerStart)
            {
                return ScriptEntryCoverageFault.ForwardedInitiatorMismatch;
            }

            return ScriptEntryCoverageFault.None;
        }

        private static ScriptEntryRow[] ParseRows(string[] table)
        {
            var parsed = new List<ScriptEntryRow>(table.Length);
            for (int i = 0; i < table.Length; i++)
            {
                ScriptEntryRow row;
                ScriptEntryCoverageFault fault;
                if (!TryParseRow(table[i], 0, out row, out fault))
                    continue;
                int ordinal = 1;
                for (int k = 0; k < parsed.Count; k++)
                {
                    if (string.Equals(parsed[k].NativeFile, row.NativeFile, StringComparison.Ordinal) &&
                        string.Equals(parsed[k].CallToken, row.CallToken, StringComparison.Ordinal))
                    {
                        ordinal++;
                    }
                }

                parsed.Add(new ScriptEntryRow(row.NativeFile, row.Method, row.CallToken, ordinal, row.Kind,
                    row.Initiator, row.Handling, row.Status, row.WatchSite));
            }

            return parsed.ToArray();
        }

        private static ScriptEntryCallToken[] ParseCallTokens(string[] table)
        {
            var parsed = new List<ScriptEntryCallToken>(table.Length);
            for (int i = 0; i < table.Length; i++)
            {
                ScriptEntryCallToken token;
                if (TryParseCallToken(table[i], out token))
                    parsed.Add(token);
            }

            return parsed.ToArray();
        }

        private static ScriptEntryWatchSite[] ParseWatchSites(string[] table)
        {
            var parsed = new List<ScriptEntryWatchSite>(table.Length);
            for (int i = 0; i < table.Length; i++)
            {
                ScriptEntryWatchSite site;
                if (TryParseWatchSite(table[i], out site))
                    parsed.Add(site);
            }

            return parsed.ToArray();
        }

        private static bool Fail(
            ScriptEntryCoverageFault value,
            string where,
            out ScriptEntryCoverageFault fault,
            out string detail)
        {
            fault = value;
            detail = where;
            return false;
        }

        // Exactly the expected number of fields; an empty field is allowed and
        // a missing or extra separator is not.
        private static string[] SplitFields(string text, int expected)
        {
            if (text == null || text.Length == 0 || text.Length > MaxTextLength * 2)
                return null;
            string[] fields = text.Split('|');
            return fields.Length == expected ? fields : null;
        }

        // Names only, matched exactly: a number or a differently cased name is
        // not a declared value, and zero is never one.
        private static bool TryParseName(Type vocabulary, string text, out byte value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text))
                return false;
            string[] names = Enum.GetNames(vocabulary);
            Array values = Enum.GetValues(vocabulary);
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], text, StringComparison.Ordinal))
                {
                    value = Convert.ToByte(values.GetValue(i));
                    return value != 0;
                }
            }

            return false;
        }

        private static bool TryFindToken(
            List<ScriptEntryCallToken> tokens,
            string token,
            ScriptEntryKind kind,
            out ScriptEntryCallToken found)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Kind == kind && string.Equals(tokens[i].Token, token, StringComparison.Ordinal))
                {
                    found = tokens[i];
                    return true;
                }
            }

            found = default(ScriptEntryCallToken);
            return false;
        }

        private static bool AnyTokenOfKind(List<ScriptEntryCallToken> tokens, ScriptEntryKind kind)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Kind == kind)
                    return true;
            }

            return false;
        }

        private static bool TryFindSite(List<ScriptEntryWatchSite> sites, string name, out ScriptEntryWatchSite found)
        {
            for (int i = 0; i < sites.Count; i++)
            {
                if (string.Equals(sites[i].Name, name, StringComparison.Ordinal))
                {
                    found = sites[i];
                    return true;
                }
            }

            found = default(ScriptEntryWatchSite);
            return false;
        }

        private static bool AnySiteTargets(List<ScriptEntryWatchSite> sites, string nativeTarget)
        {
            for (int i = 0; i < sites.Count; i++)
            {
                if (string.Equals(sites[i].NativeTarget, nativeTarget, StringComparison.Ordinal))
                    return true;
            }

            return false;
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
            if (string.IsNullOrEmpty(value) || value.Length > MaxTextLength)
                return false;
            int dot = value.IndexOf('.');
            return dot > 0 &&
                dot == value.LastIndexOf('.') &&
                IsIdentifier(value, 0, dot) &&
                IsIdentifier(value, dot + 1, value.Length - dot - 1);
        }

        private static bool IsIdentifier(string value, int offset, int length)
        {
            if (value == null || length <= 0 || length > MaxTextLength)
                return false;
            for (int i = 0; i < length; i++)
            {
                char c = value[offset + i];
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > 0))
                    return false;
            }

            return true;
        }

        // A relative forward-slash path of identifier-like segments ending in
        // ".cs". No drive, no parent segment, no backslash.
        private static bool IsSourceFile(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxTextLength ||
                !value.EndsWith(".cs", StringComparison.Ordinal) || value.Length <= 3)
            {
                return false;
            }

            char previous = '/';
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                bool separator = c == '/' || c == '.';
                if (!letter && !digit && !separator)
                    return false;
                if (separator && (previous == '/' || previous == '.'))
                    return false;
                previous = c;
            }

            return true;
        }

        private static bool IsWatchSiteName(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxTextLength)
                return false;
            int mark = value.IndexOf('#');
            return mark > 0 &&
                mark == value.LastIndexOf('#') &&
                IsSourceFile(value.Substring(0, mark)) &&
                IsIdentifier(value, mark + 1, value.Length - mark - 1);
        }

        // Printable ASCII with no space and no field separator, so a token can
        // be searched for literally and written in a row unescaped.
        private static bool IsCallToken(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxCallTokenLength)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c <= ' ' || c > '~' || c == '|')
                    return false;
            }

            return true;
        }
    }
}
