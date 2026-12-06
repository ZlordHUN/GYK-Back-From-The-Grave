using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What kind of emergency mechanism one inventory row records.
    ///
    /// Shared story state has no single decider yet: whichever peer's native
    /// quest system fires first broadcasts, and every other peer is repaired
    /// afterwards. Those repairs are of different sorts and are retired by
    /// different generic mechanisms, so each row names its sort. The numbers
    /// are part of the declaration: contiguous from one and never reused.
    /// </summary>
    internal enum StoryRepairKind : byte
    {
        /// <summary>Not a kind. The refused value; it never has a row.</summary>
        None = 0,

        /// <summary>A hardcoded quest id decides, gates or forces one quest transition outside the catalog.</summary>
        HardcodedQuestTransition = 1,

        /// <summary>A catalogued observer start or success effect applied to a peer that did not run the native scripts.</summary>
        CatalogObserverEffect = 2,

        /// <summary>A catalogued task milestone applied as a monotone minimum instead of a committed transition.</summary>
        TaskMilestoneEffect = 3,

        /// <summary>A rule that picks a winner when two peers disagree, without a revision to order them.</summary>
        MergePolicy = 4,

        /// <summary>A guard that keeps a native additive reward from being applied twice.</summary>
        RewardIdempotence = 5,

        /// <summary>A hand-kept record that one character already received a personal story grant.</summary>
        PersonalGrantReceipt = 6,

        /// <summary>A pass, or a call of one, that re-applies durable effects to converge after the fact.</summary>
        ReconciliationPass = 7,

        /// <summary>A wall-clock limit after which the mod stops waiting and forces an outcome.</summary>
        TimeoutFailover = 8,

        /// <summary>A retry count or retry spacing for a step that has no acknowledgement to wait for.</summary>
        RetryPacing = 9,

        /// <summary>
        /// A literal that is spelled like a quest id but is not used as one: a
        /// player-parameter key, or an ordinary word such as "start" that the
        /// catalog also uses as a quest id. Recorded so the quest-id gate stays
        /// exact; the name is historical and covers every such namesake.
        /// </summary>
        ParameterNamesake = 10
    }

    /// <summary>
    /// The generic mechanism that retires a row. Naming it per row turns
    /// "remove the quest-specific repairs" into a list that can be burned down
    /// one mechanism at a time. None of these mechanisms is wired to a row by
    /// this declaration: a name here is a plan, not an implementation.
    /// </summary>
    internal enum StoryRepairReplacement : byte
    {
        /// <summary>No replacement recorded. Refused for every row.</summary>
        None = 0,

        /// <summary>One host-committed quest transition whose result carries the absolute state every peer installs.</summary>
        QuestTransitionCommit = 1,

        /// <summary>A recorded script operation, so a script effect is applied once per operation instead of once per session.</summary>
        ScriptOperationReceipt = 2,

        /// <summary>The grant ledger, keyed by the operation that completed the story step.</summary>
        GrantLedger = 3,

        /// <summary>An acknowledged presentation checkpoint in place of a guessed wall-clock window.</summary>
        PresentationCheckpoint = 4,

        /// <summary>The terminal result of a host command in place of a local guess or a wait limit.</summary>
        HostCommandResult = 5,

        /// <summary>Ordering by campaign revision in place of a monotone or first-wins merge.</summary>
        CampaignRevisionOrdering = 6,

        /// <summary>Nothing to replace: the row exists only to explain a namesake literal.</summary>
        NotARepair = 7,

        /// <summary>Retries end only when the current reliable transport accepts this exact peer's send.</summary>
        TransportAcceptedSend = 8
    }

    /// <summary>
    /// Burn-down state of one row. Zero is what a forgotten assignment
    /// produces, so an unreviewed row can never read as open or replaced.
    /// </summary>
    internal enum StoryRepairStatus : byte
    {
        /// <summary>No state recorded. Refused for every row.</summary>
        None = 0,

        /// <summary>The repair is still in source and still needed.</summary>
        Open = 1,

        /// <summary>The replacement took over and the row's literal tokens are gone from its file.</summary>
        Replaced = 2,

        /// <summary>The row is not a repair, so it is never counted as open work.</summary>
        NotApplicable = 3
    }

    /// <summary>
    /// Why a table or a row was refused. Naming the reason lets the suite pin
    /// which rule caught a seeded mistake instead of accepting any failure.
    /// </summary>
    internal enum StoryRepairFault : byte
    {
        None = 0,
        MissingTable = 1,
        EmptyTable = 2,
        CapacityExceeded = 3,
        MissingRow = 4,
        MalformedId = 5,
        DuplicateId = 6,
        UndeclaredKind = 7,
        UndeclaredReplacement = 8,
        UndeclaredStatus = 9,
        MalformedSite = 10,
        MissingTokens = 11,
        MalformedToken = 12,
        DuplicateToken = 13,
        UnknownBacklogId = 14,
        MissingNote = 15,
        NamesakeMismatch = 16,
        FailoverConstantMismatch = 17,
        FailoverFileNotWatched = 18,
        MalformedQuestLiteral = 19,
        DuplicateQuestLiteral = 20,
        UnorderedQuestLiteral = 21,
        UnexplainedQuestLiteral = 22,
        MalformedVolume = 23,
        DuplicateVolume = 24,
        UnorderedVolume = 25,
        MalformedWatchedScope = 26,
        DuplicateWatchedScope = 27,
        MemberMissingFromSource = 28,
        TokenMissingFromSource = 29,
        ReplacedTokenStillInSource = 30,
        MalformedPass = 31,
        UnexplainedPass = 32,
        MalformedPassReference = 33,
        DuplicatePassReference = 34,
        UnorderedPassReference = 35,
        UnexplainedPassReference = 36,
        MalformedExclusion = 37,
        DuplicateExclusion = 38,
        UnorderedExclusion = 39,
        ExclusionIsPass = 40,
        UndeclaredRole = 41,
        HostRowMismatch = 42,
        MalformedSurfaceClass = 43,
        MalformedLibraryExclusion = 44,
        DuplicateLibraryExclusion = 45,
        UnorderedLibraryExclusion = 46,
        MalformedQuestConstant = 47,
        DuplicateQuestConstant = 48,
        UnorderedQuestConstant = 49,
        UnexplainedQuestConstant = 50
    }

    /// <summary>
    /// What the declaration says about one member the surface rules find. The
    /// zero value is the refusal: a member that is neither a counted pass nor
    /// an exclusion with a reason has not been reviewed.
    /// </summary>
    internal enum StoryRepairSurface : byte
    {
        None = 0,

        /// <summary>A listed pass: every reference to it is counted.</summary>
        CountedPass = 1,

        /// <summary>Found by a rule, reviewed, and not a repair; the exclusion states why.</summary>
        Excluded = 2,

        /// <summary>
        /// A type whose name says it repairs and that is listed as a repair
        /// class, so its entry points and outside uses are read one by one.
        /// </summary>
        RepairClass = 3
    }

    /// <summary>
    /// What a row's member is to the repair it records. The difference
    /// decides whether the member's callers are counted: a method that is the
    /// repair must be a counted pass, while a general handler that merely
    /// hosts a repair has callers that say nothing about it.
    /// </summary>
    internal enum StoryRepairRole : byte
    {
        /// <summary>No role recorded. Refused for every row.</summary>
        None = 0,

        /// <summary>
        /// The member is the repair itself, or the constant or field that
        /// holds it. When it is a method, it has to be a counted pass.
        /// </summary>
        Member = 1,

        /// <summary>
        /// The member is a general-purpose method (a message handler, a
        /// frame tick, a patch entry point) that calls a pass or holds the
        /// repair inline. Its callers are not counted, so it may be neither a
        /// counted pass nor carry a name that says it repairs, and it may
        /// not be a method of a repair class, where nothing is general.
        /// </summary>
        Host = 2
    }

    /// <summary>
    /// One reviewed repair, failover or namesake. A row is immutable and holds
    /// only what a reader needs to find the code and to know what retires it.
    /// </summary>
    internal sealed class StoryRepairRow
    {
        private readonly string[] tokens;

        /// <summary>A row whose member is the repair itself (<see cref="StoryRepairRole.Member"/>).</summary>
        internal StoryRepairRow(
            string id,
            StoryRepairKind kind,
            string site,
            StoryRepairReplacement replacement,
            StoryRepairStatus status,
            string backlogId,
            string note,
            string[] tokens)
            : this(id, kind, StoryRepairRole.Member, site, replacement, status, backlogId, note, tokens)
        {
        }

        internal StoryRepairRow(
            string id,
            StoryRepairKind kind,
            StoryRepairRole role,
            string site,
            StoryRepairReplacement replacement,
            StoryRepairStatus status,
            string backlogId,
            string note,
            string[] tokens)
        {
            Id = id;
            Kind = kind;
            Role = role;
            Site = site;
            Replacement = replacement;
            Status = status;
            BacklogId = backlogId;
            Note = note;
            this.tokens = tokens == null ? null : (string[])tokens.Clone();
        }

        /// <summary>Stable lower-case name of the row, unique in the table.</summary>
        internal string Id { get; }

        internal StoryRepairKind Kind { get; }

        /// <summary>Whether the member is the repair or only hosts it.</summary>
        internal StoryRepairRole Role { get; }

        /// <summary>Where the repair lives: <c>relative/path/File.cs#Member</c>, relative to the source root.</summary>
        internal string Site { get; }

        internal StoryRepairReplacement Replacement { get; }

        internal StoryRepairStatus Status { get; }

        /// <summary>The roadmap item whose completion retires the row.</summary>
        internal string BacklogId { get; }

        /// <summary>Why the repair exists and what the replacement has to carry.</summary>
        internal string Note { get; }

        /// <summary>
        /// Literal source text that identifies the repair inside its file. A
        /// failover row's single token is the constant with its value, so a
        /// changed limit has to be restated here.
        /// </summary>
        internal IReadOnlyList<string> Tokens =>
            tokens == null ? null : (IReadOnlyList<string>)Array.AsReadOnly(tokens);

        /// <summary>The file part of <see cref="Site"/>, or null when the site is malformed.</summary>
        internal string File
        {
            get
            {
                int mark = Site == null ? -1 : Site.IndexOf('#');
                return mark <= 0 ? null : Site.Substring(0, mark);
            }
        }

        /// <summary>The member part of <see cref="Site"/>, or null when the site is malformed.</summary>
        internal string Member
        {
            get
            {
                int mark = Site == null ? -1 : Site.IndexOf('#');
                return mark <= 0 || mark == Site.Length - 1 ? null : Site.Substring(mark + 1);
            }
        }
    }

    /// <summary>
    /// One quest id that appears as a whole string literal in one file, with
    /// the number of times it appears. The suite scans every source file and
    /// requires the found set to equal this table, so a new hardcoded quest id
    /// (or one more literal of a known one) cannot arrive without a decision.
    /// A use through a constant is counted by the sibling constant table.
    /// </summary>
    internal struct StoryRepairQuestLiteral
    {
        internal StoryRepairQuestLiteral(string file, string questId, int occurrences)
        {
            File = file;
            QuestId = questId;
            Occurrences = occurrences;
        }

        internal string File { get; }

        internal string QuestId { get; }

        internal int Occurrences { get; }
    }

    /// <summary>
    /// One constant that holds a quest id, in one file, with the number of
    /// times its name appears there as code (its declaration included). New
    /// quest-specific code in a file that already has such a constant is
    /// written with the constant, not with a second literal, so the literal
    /// count alone would not see it. The suite finds every constant whose
    /// value is exactly one catalogued quest id, counts its references in
    /// every source file and requires the found set to equal this table.
    /// </summary>
    internal struct StoryRepairQuestConstant
    {
        internal StoryRepairQuestConstant(string file, string constant, string questId, int occurrences)
        {
            File = file;
            Constant = constant;
            QuestId = questId;
            Occurrences = occurrences;
        }

        /// <summary>The file the references are counted in.</summary>
        internal string File { get; }

        /// <summary>The constant as <c>Type.Member</c>, the type being the class that declares it.</summary>
        internal string Constant { get; }

        /// <summary>The catalogued quest id the constant holds.</summary>
        internal string QuestId { get; }

        internal int Occurrences { get; }
    }

    /// <summary>
    /// One repair pass named in one file, with the number of times its name
    /// appears there as code (its declaration included). A pass is retired
    /// only when nothing calls it, so the suite counts every reference and
    /// requires the found set to equal this table: a new call site, even in a
    /// file that already has a row, cannot arrive without a decision.
    /// </summary>
    internal struct StoryRepairPassReference
    {
        internal StoryRepairPassReference(string file, string member, int occurrences)
        {
            File = file;
            Member = member;
            Occurrences = occurrences;
        }

        internal string File { get; }

        internal string Member { get; }

        internal int Occurrences { get; }
    }

    /// <summary>
    /// One member the surface rules find that is not a repair pass, with the
    /// reason. An exclusion names a type and a member, never a bare name, so
    /// excusing one member cannot excuse a later namesake in another class.
    /// It also states how many method declarations carry that name in the
    /// class, so a new overload cannot inherit the excuse of the old one.
    /// </summary>
    internal struct StoryRepairExclusion
    {
        internal StoryRepairExclusion(string site, int declarations, string reason)
        {
            Site = site;
            Declarations = declarations;
            Reason = reason;
        }

        /// <summary>The excluded member as <c>Type.Member</c>.</summary>
        internal string Site { get; }

        /// <summary>
        /// Method declarations of this name in the class's files. Zero for a
        /// member that is not a method: a property, a field or a nested type.
        /// </summary>
        internal int Declarations { get; }

        /// <summary>Why the member is not a repair pass.</summary>
        internal string Reason { get; }
    }

    /// <summary>
    /// One library whose members the surface rules find but whose type names
    /// this declaration does not write. A library that nothing consults yet
    /// is pinned by its own suite: no product file may write its type names,
    /// a string in a table included, so that wiring it is a reviewed change.
    /// An exclusion keyed by <c>Type.Member</c> would break that pin. The
    /// declaration therefore describes such a library in plain words, says
    /// how many of its members are excused and why, and the suite holds the
    /// names behind the words and requires the counts to agree.
    /// </summary>
    internal struct StoryRepairLibraryExclusion
    {
        internal StoryRepairLibraryExclusion(string library, int members, string reason)
        {
            Library = library;
            Members = members;
            Reason = reason;
        }

        /// <summary>The library in lower-case words, never a type name.</summary>
        internal string Library { get; }

        /// <summary>How many members of the library the surface rules find and this entry excuses.</summary>
        internal int Members { get; }

        /// <summary>Why those members are not repair passes.</summary>
        internal string Reason { get; }
    }

    /// <summary>
    /// One measured size of the catalogued repair surface. The catalog drives
    /// most observer repairs, so its volume is the burn-down figure; pinning it
    /// here makes a catalog edit restate that figure instead of drifting.
    /// </summary>
    internal struct StoryRepairCatalogVolume
    {
        internal StoryRepairCatalogVolume(string field, int count)
        {
            Field = field;
            Count = count;
        }

        internal string Field { get; }

        internal int Count { get; }
    }

    /// <summary>
    /// The inventory of the quest-specific emergency repairs and story
    /// timeout failovers found so far, each mapped to the generic mechanism
    /// that replaces it. It is closed in one sense only: its suite fails
    /// when one of its rules finds something the tables do not classify.
    ///
    /// Why it exists: the roadmap asks for these repairs to be removed, but
    /// "the repairs" was never a list. They are spread over hardcoded quest
    /// ids, catalogue-driven observer effects, monotone merges and wall-clock
    /// limits, and new ones are easy to add under deadline pressure. This
    /// table makes the list explicit, and its suite fails when a hardcoded
    /// quest id, a failover constant or the catalogued repair volume changes
    /// without a row, when a listed repair pass or a constant that holds a
    /// quest id gains or loses a reference, when the surface rules find a
    /// member that is neither a counted pass, a listed repair class nor an
    /// exclusion with a reason, or when a row's method is not a counted
    /// pass.
    ///
    /// It is a declaration, not enforcement. No runtime code consults it, it
    /// removes no repair, and a row marked open says only that a reviewer
    /// found the repair and named its replacement. The pass list is held to
    /// what the rules read and to nothing more: every method of the repair
    /// classes, private ones and local functions included, every use of
    /// those classes from outside, every method and type in the source tree
    /// whose name says it repairs, every "Ensure" or "Restore" method in the
    /// watched scope, and every method a row names as its repair. A repair
    /// under a neutral name in a class that is not listed, which calls no
    /// counted pass and names no quest id by literal or by constant, is seen
    /// by no gate, so this table is not a proof that the list of repairs is
    /// whole.
    /// </summary>
    internal static class StoryRepairInventory
    {
        /// <summary>
        /// Upper bound of every table. The tables are compile-time data and
        /// never grow at run time; the bound makes an accidental generated or
        /// duplicated block fail validation instead of passing silently.
        /// </summary>
        internal const int MaxRows = 168;

        /// <summary>
        /// Upper bound of the pass reference table, which holds one entry per
        /// file and pass and is therefore larger than the row table.
        /// </summary>
        internal const int MaxReferences = 512;

        private const string NativeStartupAchievementPhaseReason =
            "Read-only phase and currentness predicates for native startup achievement handling. They inspect the exact " +
            "receipt stage and admitted save/session roots; they write no achievement, story or campaign state.";

        /// <summary>
        /// Upper bound of the exclusion table. The name rule reads the whole
        /// source tree and the entry rule reads every method of the repair
        /// classes, so most of what they find is not story repair and the
        /// table of reasons is the largest one. It holds the six host quest
        /// adoption and lookup members added with the host quest routes, the
        /// member fish-outcome restore added with the member store (decision CE),
        /// the generated shared-write coverage lookup (decision 90), the
        /// occupant floor drop reconcile (d-floor3), the two shared-write
        /// script root loaders (decision 96), and five floor-session mirror or
        /// exact item-rollback helpers, plus the one-use primitive-admission
        /// scope and factory for the explicit morgue-count repair, plus the
        /// exact transient scope and adapter for retired-NPC technology flows,
        /// and two native-startup achievement phase predicates, plus the
        /// per-player starter trunk's view read and one-time put-back.
        /// </summary>
        internal const int MaxExclusions = 416;


        /// <summary>Longest accepted id, site, token or note, in characters.</summary>
        internal const int MaxTextLength = 512;

        private const string QuestMachine = "P1-06";
        private const string QuestLifecycle = "STORY-04";
        private const string StoryCoverage = "STORY-30";
        private const string GameplayCoverage = "P3-09";

        private const string Cutscene = "Patches/Online/Progression/CutsceneSyncPatches.cs";
        private const string CutscenePresentation =
            "Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs";
        private const string NpcInteraction = "Patches/Online/World/NpcInteractionSyncPatches.cs";
        private const string OnlineInteraction = "Patches/Online/World/OnlineInteractionPatches.cs";
        private const string JoinerIntro = "Patches/Online/Progression/IntroSyncPatch.JoinerIntro.cs";
        private const string SkipIntro = "Patches/Online/Progression/SkipIntroCutscene.cs";
        private const string QuestPatches = "Patches/Online/Progression/QuestSyncPatches.cs";
        private const string Quest = "Multiplayer/Progression/QuestSync.cs";
        private const string QuestSnapshots = "Multiplayer/Progression/QuestSync.Snapshots.cs";
        private const string SideEffects = "Multiplayer/Progression/QuestSideEffectSync.cs";
        private const string SideEffectTaskMilestones =
            "Multiplayer/Progression/QuestSideEffectSync.TaskMilestones.cs";
        private const string Dialogue = "Multiplayer/Progression/DialogueSync.cs";
        private const string RewardTransitions = "Multiplayer/Progression/NativeQuestRewardTransitions.cs";
        private const string CertificateDrop = "Multiplayer/Progression/FirstBurialCertificateDrop.cs";
        private const string ProfileRestore = "Multiplayer/Players/JoinerProfileManager.Restore.cs";
        private const string ProfileManager = "Multiplayer/Players/JoinerProfileManager.cs";
        private const string ProfileCharacter = "Multiplayer/Players/JoinerProfileManager.ReceivedCharacterProfile.cs";
        private const string ProfileRuntimeState = "Multiplayer/Players/JoinerProfileManager.ReceivedEntryRuntimeState.cs";
        private const string TechSnapshots = "Multiplayer/Progression/TechSync.Snapshots.cs";
        private const string TechFishingRecipes = "Multiplayer/Progression/TechSync.FishingRecipes.cs";
        private const string Dungeon = "Multiplayer/Progression/DungeonSync.cs";
        private const string DungeonEntry = "Multiplayer/Progression/DungeonEntryHandshake.cs";
        private const string DungeonEntryRuntime = "Multiplayer/Progression/DungeonEntrySync.cs";
        private const string SkipArbiter = "Multiplayer/Progression/PresentationSkipArbiter.cs";
        private const string BodyCapacityFlow =
            "Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs";
        private const string OwnershipPolicy = "Multiplayer/Ownership/StateOwnershipPolicy.cs";
        private const string SideEffectStoryItems = "Multiplayer/Progression/QuestSideEffectSync.StoryItems.cs";
        private const string SideEffectStarterClaims =
            "Multiplayer/Progression/QuestSideEffectSync.StarterClaims.cs";
        private const string SideEffectStarterLedger =
            "Multiplayer/Progression/QuestSideEffectSync.StarterLedger.cs";
        private const string CombatSync = "Multiplayer/Gameplay/CombatSync.cs";
        private const string StoryGrantLedger =
            "Multiplayer/Progression/StoryGrantLedger.cs";
        private const string StoryGrantLedgerMilestones =
            "Multiplayer/Progression/StoryGrantLedger.Milestones.cs";
        private const string SideEffectCrafts = "Multiplayer/Progression/QuestSideEffectSync.Crafts.cs";
        private const string CraftReconciliation = "Multiplayer/Progression/StoryCraftReconciliation.cs";
        private const string CatalogRuntime = "Multiplayer/Progression/StoryCatalogRuntime.cs";
        private const string StoryItemAccess = "Patches/Online/Progression/StoryItemAccessPatches.cs";
        private const string InventorySnapshotSend = "Multiplayer/Gameplay/InventorySync.SnapshotSend.cs";
        private const string InventoryHandlers = "Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs";
        private const string InventoryProducers =
            "Multiplayer/Gameplay/InventorySync.OperationV3LocalProducers.cs";
        private const string BishopRepair = "Patches/Online/World/BishopScheduleRepairPatches.cs";
        private const string SpawnPatches = "Patches/Online/World/SpawnSyncPatches.cs";
        private const string Spawn = "Multiplayer/World/SpawnSync.cs";
        private const string PathFailure = "Patches/Diagnostics/MovementPathFailureDiagnostic.cs";
        private const string ObservedMovement = "Multiplayer/Players/ObservedCutsceneMovement.cs";
        private const string TokenInventory = "Multiplayer/Ownership/StoryTokenInventory.cs";
        private const string CinematicState = "Patches/Online/Progression/OnlineCinematicStatePatches.cs";
        private const string Combat = "Multiplayer/Gameplay/CombatSync.cs";
        private const string NpcVisual = "Multiplayer/World/NpcVisualSync.cs";
        private const string SpawnScheduleWalks = "Multiplayer/World/SpawnSync.ScheduleWalks.cs";

        private static readonly string[] BacklogTable =
        {
            QuestMachine,
            QuestLifecycle,
            StoryCoverage,
            GameplayCoverage
        };

        /// <summary>
        /// Where the failover gate looks. An entry that ends in a slash is a
        /// directory and covers every source file below it, so a limit in a
        /// story file that does not exist yet is caught: new story code lands
        /// in new files. Any other entry is a class stem and covers
        /// <c>stem.cs</c> and every partial <c>stem.*.cs</c>.
        /// </summary>
        private static readonly string[] WatchedScopeTable =
        {
            "Multiplayer/Players/JoinerProfileManager",
            "Multiplayer/Progression/",
            "Patches/Diagnostics/MovementPathFailureDiagnostic",
            "Patches/Online/Progression/",
            "Patches/Online/World/BishopScheduleRepairPatches",
            "Patches/Online/World/NpcInteractionSyncPatches",
            "Patches/Online/World/OnlineInteractionPatches"
        };

        /// <summary>
        /// Name fragments that mark a declaration as a wait limit or retry
        /// budget. Matching is case-sensitive, and the upper-case time-to-live
        /// fragment keeps its leading underscore, on purpose: a looser match
        /// would also hit "Settle" and "SETTLE", which are delays, not limits.
        /// </summary>
        private static readonly string[] FailoverNameFragments =
        {
            "TIMEOUT",
            "Timeout",
            "_TTL",
            "Ttl",
            "MAX_WAIT",
            "MaxWait",
            "RETR",
            "Retr",
            "DEADLINE",
            "Deadline",
            "STALE",
            "Stale",
            "REISSUE",
            "Reissue",
            "STALL",
            "Stall"
        };

        /// <summary>
        /// The repair passes whose every reference is counted. Each is an
        /// entry point, a hardcoded repair helper, a delivery leaf, a
        /// private step that writes state, a recovery component or a
        /// catalogue accessor through which story state is re-applied after
        /// the fact; a pass with an unlisted caller would keep running after
        /// its rows were closed. A bare name is
        /// counted wherever it appears as code. A dotted <c>Type.Member</c>
        /// name, for a member whose own name is too common to count, is
        /// counted where it is written with its type and, inside its own
        /// class, by its member name alone. Ordered by name (ordinal).
        /// </summary>
        private static readonly string[] PassTable =
        {
            "AdoptLegacyStoryGrantReceipts",
            "ApplyClaimedStarterGrants",
            "ApplyDurableEffects",
            "ApplyGerryDigUpDonkeyProgression",
            "ApplyGerryDigUpProgression",
            "ApplyNewSucceededQuests",
            "ApplyObserverStartEffects",
            "ApplyPersonalGrantReceipts",
            "ApplyPersonalItemGrants",
            "ApplyRemoteCutscenePersonalItemGrants",
            "ApplyRemoteYorickCompletionState",
            "ApplyStoryCrafts",
            "ApplySucceededQuestGlobalScripts",
            "ApplySucceededQuestParameterRepair",
            "ApplySucceededQuestPersonalItemGrants",
            "ApplyTaskMilestoneDurableEffects",
            "ApplyTaskMilestonePersonalItemGrants",
            "ApplyTaskMilestones",
            "ApplyTaskStateMinimums",
            "ApplyUnlocks",
            "BishopScheduleRepairPatches.MainGame_Update_Postfix",
            "BishopScheduleRepairPatches.Tick",
            "BishopScheduleRepairPatches.WorldGameObject_FireEvent_Prefix",
            "CanDeliverPersonalRewardSource",
            "CaptureMilestoneContext",
            "CaptureSharedGerryShovelCollectionContext",
            "CaptureStarterClaimContext",
            "CleanupConsumedStoryTokens",
            "ClearPersistentMarker",
            "ClearPersonalGrantReceipts",
            "ConfirmStockPlacement",
            "ConsumeExactUntouchedSeed",
            "CutsceneNpcPathRecovery",
            "DeliverClaimedStarterGrants",
            "DispatchLocalPresentationRestored",
            "DispatchRecovery",
            "DonkeyExitRecovery",
            "EnsureDonkeyVisibleForGerryDigUp",
            "EnsureFirstBishopIntroEvent",
            "EnsureFirstCemeteryTutorialEvent",
            "EnsureFirstDonkeyIntroEvent",
            "EnsureGerryVisible",
            "EnsureHoradricAfterSlimeEvent",
            "EnsureKrezvoldLetterIntroEvent",
            "EnsureLocalCutscenePersonalItemGrantAllocation",
            "GetCraftSupersessions",
            "GetCutscenePersonalItemGrants",
            "GetCutscenesWithPersonalItemGrants",
            "GetObserverStartEffects",
            "GetObserverSuccessEffects",
            "GetObserverSuccessPersonalItemGrants",
            "GetObserverSuccessScripts",
            "GetPersonalGrantReceiptIds",
            "GetPersonalRewardSource",
            "GetQuestIdsWithObserverStartEffects",
            "GetQuestIdsWithObserverSuccessEffects",
            "GetStarterUnitReceiptId",
            "GetTaskMilestones",
            "IsMilestoneContinuationCurrent",
            "IsRepairDepartureRoute",
            "IsTaskMilestoneActive",
            "IsUnfinishedTutorial",
            "LegacyReceiptAdoptionId",
            "MarkCreated",
            "MarkQuestSucceededWithoutScripts",
            "MarkRemoteFirstBurialCutsceneHandoff",
            "MergeTerminalQuestStates",
            "NeedsReconciliation",
            "NormalizeMissedTutorialArrival",
            "ObserveGdPointArrival",
            "ObserveVanillaGoingHome",
            "OnLocalQuestStarted",
            "OnLocalQuestSucceeded",
            "OnMilestoneReached",
            "OnRemoteQuestStarted",
            "OnRemoteQuestSucceeded",
            "OnSharedGerryShovelCollected",
            "PlaceAtStock",
            "QuestSideEffectSync.SetPlayerParam",
            "ReconcileCompletedCutscenePersonalItemGrants",
            "ReconcileCurrentQuestEffects",
            "ReconcileCurrentTaskMilestones",
            "ReconcileKnownFishingRecipes",
            "ReconcilePersonalRewardSourceAfterRemoteQuestState",
            "ReconcilePersonalRewardSourceContainer",
            "ReconcilePublishedQuestSnapshot",
            "ReconcileStoryItemAccess",
            "ReconcileSucceededQuestEffects",
            "ReconcileSucceededQuestParameters",
            "RecordPersonalItemGrantReceipts",
            "RecordStarterClaimLedger",
            "RecordSucceededQuestPersonalItemGrantReceipts",
            "RecoverFailedRoute",
            "RemovePristineCatalogSeedItems",
            "RepairDeparture",
            "ResolvePersonalRewardSourceContainer",
            "RestoreGerryDigUpPlayerSpeedIfNeeded",
            "RestoreInteractionEventFirst",
            "RestoreLocalPlayerSpeedFloor",
            "RunGlobalFlowScript",
            "ShouldApplyRemoteQuestAsDurableStateOnly",
            "ShouldSkipRepair",
            "StartQuestIfNeeded",
            "StoryCraftReconciliation.Apply",
            "StoryGrantLedger.OnStarterClaimed",
            "StoryTokenInventory.TryReconcile",
            "TryAdoptLegacyTutorialBishop",
            "TryBeginCutsceneRecovery",
            "TryClaimPersonalRewardSource",
            "TryEquipPersonalGrant",
            "TryGetPersonalRewardSourceForContainer",
            "TryGetTransition",
            "TryMergeTaskStates",
            "TryPreparePersonalRewardContainerForMove"
        };

        /// <summary>
        /// The repair classes, as class stems. Every method of these
        /// classes, private ones and local functions included, and every
        /// member reached through the class name from another file, must be
        /// a counted pass or an exclusion: these classes hold the catalogue,
        /// the code that re-applies it and one hardcoded story repair, so a
        /// new method is a new step of a repair and a new way in is a new
        /// repair path. Private methods are read because that is where the
        /// state is written, and because a patch class is entered through
        /// private methods bound by attribute. No method of a repair class
        /// is a host: its frame tick and its patch entry points exist for
        /// the repair. A type whose name says it repairs has to be listed
        /// here or excluded. Ordered by stem (ordinal).
        /// </summary>
        private static readonly string[] SurfaceClassTable =
        {
            "Multiplayer/Progression/QuestSideEffectSync",
            "Multiplayer/Progression/StoryCatalogRuntime",
            "Multiplayer/Progression/StoryCraftReconciliation",
            "Patches/Online/World/BishopScheduleRepairPatches"
        };

        /// <summary>
        /// Name fragments that mark a method or a type as a repair. Every
        /// method and every type declared anywhere in the source tree whose
        /// name holds one of them must be a counted pass, a repair class or
        /// an exclusion. Matching is case-sensitive. Ordered (ordinal).
        /// </summary>
        private static readonly string[] PassNameFragments =
        {
            "Adopt",
            "Reapply",
            "Reconcil",
            "Recover",
            "Repair"
        };

        /// <summary>
        /// Further fragments read only in the watched scope. "Ensure" and
        /// "Restore" name story repairs there (a lost one-shot interaction
        /// event is "ensured", a missing one "restored"), but across the
        /// whole tree they mostly name lazy initialisation and undo, so the
        /// rule would drown in excuses. Ordered (ordinal).
        /// </summary>
        private static readonly string[] WatchedPassNameFragments =
        {
            "Ensure",
            "Restore"
        };

        // Reasons shared by a family of excluded members. Each exclusion still states its own reason; a family
        // shares the wording because its members are excluded for the same cause.
        private const string CheckpointFilesReason =
            "Crash recovery of the campaign's own checkpoint, staging or selection files on disk. It " +
            "resolves an interrupted write, reads no catalogue and re-applies no story effect.";
        private const string LocalConfigFilesReason =
            "Recovery of the machine-local configuration file from its backup or from the trusted live " +
            "source. It holds no campaign story state.";
        private const string InterruptedLoadReason =
            "An ownership check or a teardown step for a save load that was interrupted. It authorises " +
            "cleanup only, never installation, and names no quest.";
        private const string RevisionGapReason =
            "Generic resend of one peer's personal-state checkpoint after a revision gap, keyed by peer " +
            "and revision. It names no quest and replays no catalogued effect.";
        private const string WireCoverageReason =
            "A self-check that a codec or record table covers every declared field. It changes no game " +
            "state.";
        private const string LazyBindingReason =
            "Creates a session binding, a subscription or a cached handle before first use. It changes no " +
            "story state.";
        private const string RetainedDialogueProjectionReason =
            "Reconciles retained owner records with the bounded local dialogue UI projection. It may prune or " +
            "retire ordinary presentation and invoke native UI cleanup callbacks; it does not replay durable " +
            "story repair.";
        private const string PresentationRestoreReason =
            "Puts back local presentation (camera, controls, HUD, a journal card or a scroll position) " +
            "after a scene or a refresh. It writes no durable story state.";
        private const string PresentationNativeRestoreReason =
            "Closes one selected presentation's transient fade or letterbox ownership and asks the native " +
            "screen adapter to undo only effects that exact presentation still holds. It writes no quest, " +
            "campaign record or catalogued story effect.";
        private const string PresentationNativeRestoreDiagnosticReason =
            "Reports a declined or thrown native screen restore by incrementing the bounded presentation " +
            "failure count and writing a local note; it changes no screen, quest or campaign state.";
        private const string PresentationNativeScreenSinkReason =
            "Native adapter for restoring a previously held local fade or letterbox from the selected " +
            "presentation's applier; it writes transient presentation only, not a quest, campaign record " +
            "or catalogued story effect.";
        private const string StoryTechnologyRepairBoundaryReason =
            "Scopes the existing ApplyUnlocks catalogue technology repair to its exact missing NPC, save, " +
            "technology and historical ApplyTech flow. These helpers and the Harmony adapter hold only " +
            "transient context, suppress that one retired-NPC flow, and report an unavailable patch shape; " +
            "they write no quest, campaign, personal or inventory state.";
        private const string ObserverCameraOwnershipReason =
            "Validates or retires one remote cutscene camera presentation against its exact actor, local " +
            "session, world, controller and native target ownership. It changes transient camera state only.";
        private const string ObserverCameraRestoreReason =
            "Restores the selected remote camera only while its retained cutscene actor/admission, local " +
            "session, world, controller and native target remain current; it changes transient camera " +
            "presentation only.";
        private const string ObservedControlRestoreReason =
            "Applies transient native control effects only while the exact released lease's local actor, " +
            "world and target remain current and no successor owns those controls; it writes no durable " +
            "story or campaign state.";
        private const string ProfileInstallReason =
            "A step of installing a character's stored profile on join, which the code calls a restore. " +
            "The story passes it runs are counted on their own; this member re-applies no catalogued " +
            "effect itself.";
        private const string SessionAuthorityReason =
            "Reads the session or host authority that a grant or a campaign write must hold. It returns a " +
            "predicate or a bool and writes nothing, so it is a guard, not a repair.";
        private const string ScopedUndoReason =
            "Puts back the values a scoped operation captured before it ran. It is the undo half of that " +
            "operation, not a story repair.";
        private const string PolicyTableReason =
            "A member of a dependency-free policy or ledger class: a table lookup, a predicate or the class's own " +
            "bookkeeping. It touches no game object, names no quest and re-applies no story effect.";
        private const string VisualReassertReason =
            "Reasserts a visual or animation state for one actor after a local component overwrote it. " +
            "Presentation only; it writes no durable story state.";
        private const string RecoveryTestHookReason =
            "A debug fault-injection hook for the zone snapshot recovery test. It delivers no story " +
            "effect.";
        private const string RelationshipAliasReason =
            "Keeps the two parameter keys of one NPC relationship (the save id and the displayed alias) " +
            "equal for the local character. It runs for every NPC, names no quest and replays no " +
            "catalogued effect.";
        private const string BishopBookkeepingReason =
            "A lookup, a predicate, a log line or a bookkeeping step of the Bishop schedule repair. The " +
            "repair and its entry points are counted passes.";
        private const string MorgueCounterReason =
            "Part of the debug command an operator types to correct the morgue body counter. It is not " +
            "quest-specific and never runs on its own.";
        private const string CraftResendReason =
            "Idle-time resend of craft station state so that a peer which missed a snapshot converges. " +
            "Generic craft replication; it names no quest and replays no catalogued effect.";
        private const string CatalogRecordReason =
            "The record type of one catalogued repair entry. Data only; the passes that apply it are " +
            "counted.";
        private const string CheckpointTypeReason =
            "A result or helper type of checkpoint and character-record recovery on disk. It reads no " +
            "catalogue and re-applies no story effect.";
        private const string CheckpointStartupRecoveryReason =
            "A bounded pre-selection recovery pass over exact on-disk checkpoint-publication transactions. " +
            "It may complete journaled storage transitions, but does not select a campaign for play or " +
            "apply story effects.";
        private const string CheckpointStartupReportReason =
            "A report of the bounded pre-selection checkpoint recovery pass. It carries storage counters " +
            "and diagnostics only, not campaign or character story state.";
        private const string CheckpointMaterializationIntentStartupRecoveryReason =
            "A bounded startup replay of exact native-save materialization intents after publication recovery. " +
            "It verifies the intent's store, native folder, campaign and selected checkpoint before restoring a " +
            "native slot or clearing an uncommitted intent. Persistence continuity only; it applies no story effects.";
        private const string ActorIntervalRecoveryReason =
            "Crash recovery of the exact initialized actor-operation interval transaction. It verifies the " +
            "selected store and committed interval head before completing persisted lifecycle markers; it " +
            "does not read quest data or replay story effects.";
        private const string NativeMaterializationRecoveryReason =
            "Recovery of the exact durable native-save materialization journal against its selected typed " +
            "checkpoint and metadata evidence. This repairs persistence continuity only; it does not " +
            "interpret or re-apply story effects.";
        private const string ReplicaInstallRecoveryReason =
            "Recovery of an exact received checkpoint mapping under the held catalog and store leases. The " +
            "helpers validate its journal, quota and container identity; they do not apply story state.";
        private const string TransferReservationRecoveryReason =
            "Recovery of the current checkpoint-transfer reservation and its bounded durable-growth " +
            "accounting. It is transfer lifecycle bookkeeping, not a story-state repair.";
        private const string NativeBootstrapCustodyReason =
            "Native startup or scene-generation ownership bookkeeping. It follows the exact load cycle and " +
            "active scene scopes; it changes no save or campaign story state.";
        private const string NativeBootstrapStorageRecoveryReason =
            "Enables or checks the exact H1/H2 publication recovery fence using the captured " +
            "operation, stage, parent, candidate and journal identity. It supports durable storage transaction " +
            "continuity, not live profile installation or campaign story state.";
        private const string CampaignNewcomerStorageRecoveryReason =
            "Enables or checks the exact newcomer-enrollment publication recovery fence using the captured " +
            "operation, stage, base head, candidate and journal identity. It supports durable storage " +
            "transaction continuity, not live profile installation or campaign story state.";
        private const string CheckpointSelectedRecoveryReason =
            "Continues, verifies or deletes only exact selected checkpoint-publication recovery state " +
            "under captured selected-head and journal checks. It repairs storage continuity; it does " +
            "not interpret or replay story effects.";
        private const string ForkSelectionJournalRecoveryReason =
            "Recovers only the selection journal for the exact committed fork after verifying its target head, " +
            "parent lineage and local commit anchor. It repairs campaign-selection persistence and applies no " +
            "story effects.";
        private const string DurableReplicaAckAdoptionReason =
            "Restores a frozen replica-ACK roster into the in-memory owner after a restart. It reopens " +
            "the durable roster and offer identity only; it writes no campaign, story, grant or inventory state.";
        private const string CheckpointContentPublicationReason =
            "Retries durable checkpoint-content publication or adopts only an exact byte-verified committed " +
            "head, then can retry retirement of pending grant appends for a published continuation. It performs " +
            "no story transition, does not authenticate an actor and does not claim atomic runtime installation.";
        private const string PublishedContinuationSlotRecoveryReason =
            "Re-materializes the exact already-published next continuation when publication ended before " +
            "refreshing that native save slot. It checks the captured selection/store/generation, exact next " +
            "revision and parent lineage under the caller's live owner fence. It can change durable checkpoint " +
            "storage and native-slot materialization state; it does not select a campaign or apply story effects.";
        private const string RunningJoinRecoveryCurrentnessReason =
            "Currentness predicate for host running-join slot recovery with callback-capable request/admission " +
            "checks. It checks that the exact accepted request, lobby, game, selected slot, actor session and " +
            "world-entry attempt remain current. It performs no direct story or storage writes and does not itself " +
            "grant authority; the caller uses its result as a continuation fence.";
        private const string RunningJoinSlotRecoveryReason =
            "Host running-join wrapper for recovering the exact already-published continuation. It supplies the " +
            "caller currentness fence to storage recovery, binds the returned receipt to the same selected slot, " +
            "and verifies that receipt remains current before continuing. It can change checkpoint/native-slot " +
            "materialization state but does not apply catalogued story effects.";
        private const string HostStartSlotRecoveryReason =
            "Host-start wrapper for recovering the exact already-published continuation under the current " +
            "HostStartAuthority fence. It binds the recovered receipt to the selected slot and rechecks both " +
            "receipt and authority. It can change durable checkpoint/native-slot state but does not apply " +
            "catalogued story effects.";
        private const string ManualSlotClaimReason =
            "Occupancy bookkeeping for the explicitly selected untracked manual save slot before a native " +
            "data-only write. It verifies exact slot, save and folder identity and may create a durable " +
            "claim marker; an existing marker grants no ownership of the saved content. It applies no " +
            "story effect.";
        private const string ReceivedTypedEntryCustodyReason =
            "Custody checks and callback bookkeeping for an exact received typed-checkpoint materialization. " +
            "They protect the current owner, target and generation; the separately validated materialization " +
            "path owns content changes, and these helpers replay no catalogued story effect.";
        private const string WorldEntryRecoveryReason =
            "A passive identity check that closes a native world-entry recovery-owner query after callbacks. " +
            "It grants no recovery or installation authority and changes no story state.";
        private const string SleepRosterReason =
            "Sleep presentation and the host's sleep roster for the lobby members. It names no quest and " +
            "writes no story state.";
        private const string SleepRecoveryReason =
            "The local character's own energy and health rest while it sleeps: the native sleep loop's rate, " +
            "its per-frame gain gate and its credit ledger. It names no quest and writes no story state.";
        private const string LayoutReapplyReason =
            "Re-lays out a lobby window after the screen resolution changed. User interface only.";
        private const string CurrencyGuardReason =
            "A staleness guard: whether the save, the character and the session a pass captured are still " +
            "the current ones. It writes nothing.";
        private const string LostFishReportRecoveryResetReason =
            "Clears only bounded local lost-report retry state: pending fish reports, cached host snapshots and " +
            "the sequence-operation binding. It changes no save data or campaign fish-discovery state.";
        private const string StoryItemEvidenceOwnerReason =
            "Read-only native-observation guard: checks that the live local observer resolves the exact owner " +
            "inside the current character tree and, for consumption, that the item is absent. It writes no " +
            "inventory or story record; session/evidence checks and mutation remain with the runtime caller.";
        private const string SideEffectLookupReason =
            "A lookup or a predicate the story passes read through: it resolves the local character or a " +
            "reward container, or tests what they hold. It writes nothing; the passes that act on the answer " +
            "are counted.";
        private const string CatalogLoadReason =
            "Load-time parsing, validation or indexing of the embedded catalogue, or a helper of the audit " +
            "that compares a native quest definition with its catalogue record. It delivers no effect; the " +
            "accessors that hand out the loaded data are counted passes.";
        private const string CatalogLookupReason =
            "A private lookup inside the loaded catalogue. The accessors that read repair data through it are " +
            "counted passes, and it hands nothing to a caller outside the class.";

        /// <summary>
        /// Members the surface rules find that are not story repair passes,
        /// each with the number of method declarations it covers and its
        /// reason. The suite refuses an entry the rules no longer find and
        /// one whose declaration count has changed, so the list can keep
        /// neither a stale excuse nor an inherited one. Most entries are
        /// here because the name rule reads the whole tree and the entry
        /// rule reads every method of the repair classes: checkpoint
        /// recovery, transport recovery, presentation restores, catalogue
        /// validation and the predicates of a repair share a class or a
        /// vocabulary with repair without touching story state. Ordered by
        /// site (ordinal).
        /// </summary>
        private static readonly StoryRepairExclusion[] ExclusionTable =
        {
            new StoryRepairExclusion("AchievementRelayPatches.AchievementLateSaveFixerRepairScopePatch", 0,
                "Harmony adapter that opens and closes the exact received-save scope around native LateSaveFixer; " +
                "it guards platform-account repair and applies no story effect."),
            new StoryRepairExclusion("AchievementRelayPatches.AchievementPrepareAfterLoadRepairScopePatch", 0,
                "Harmony adapter that scopes native PrepareAfterLoad historical callbacks to one exact received save; " +
                "it applies no story effect."),
            new StoryRepairExclusion("AchievementRelayPatches.BeginHistoricalRemoteSaveRepair", 1,
                "Enters the callback-scoped gate that prevents a received host save's historical achievements from " +
                "being written to the member's platform account. It does not mutate campaign story state."),
            new StoryRepairExclusion("AchievementRelayPatches.HasHistoricalRepairForCurrentSave", 1,
                "Checks whether the exact current received-save callback is still active before suppressing a native " +
                "historical achievement. It is a scope predicate and writes no campaign state."),
            new StoryRepairExclusion("AchievementRelayPatches.HistoricalSaveRepairScope", 0,
                "Identity record for one received-save historical platform-callback scope. It carries the save and " +
                "session authority, but stores and applies no story effect."),
            new StoryRepairExclusion("AchievementRelayPolicy.EnsureEpoch", 1,
                "Clears the achievement relay's session-local id and recipient retry ledger when its epoch changes; " +
                "this is transport bookkeeping and does not repair story state."),
            new StoryRepairExclusion("ActiveCampaignSelectionStore.ActiveCampaignSelectionRecoveryOutcome", 0, CheckpointTypeReason),
            new StoryRepairExclusion("ActiveCampaignSelectionStore.TryRecoverSelection", 1, CheckpointFilesReason),
            new StoryRepairExclusion("ActiveCampaignSelectionStore.TryRecoverSelectionCore", 1,
                "Shared persistence helper for active-campaign selection journal recovery. It restores selection " +
                "metadata only; it changes no story state."),
            new StoryRepairExclusion("ActiveCampaignSelectionStore.TryRecoverSelectionExactJournal", 1,
                "Recovers the exact active-campaign selection journal from persisted files. It restores selection " +
                "metadata only; it changes no story state."),
            new StoryRepairExclusion("ActorOperationIntervalStore.TryRecoverInitialized", 1, ActorIntervalRecoveryReason),
            new StoryRepairExclusion("ActorOperationIntervalStore.TryRecoverInitializedCore", 1, ActorIntervalRecoveryReason),
            new StoryRepairExclusion("AnimatorStateMismatchPatch.ReconcileWalkingAnimatorState", 1, VisualReassertReason),
            new StoryRepairExclusion("AnimatorStateMismatchPatch.ShouldReconcileNpcAnimatorState", 1, VisualReassertReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.CanMutateWorld", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.CurrentOrNextNightDeparture", 1,
                "Computes the game time of the current or the next nightly departure. A pure calculation; it writes " +
                "nothing."),
            new StoryRepairExclusion("BishopScheduleRepairPatches.GetBishopCandidates", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.GetRepairWaitReason", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.HasMissedTutorialArrivalIdentity", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.HasNativeDepartureStartedAtOrigin", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsAtDepartureOrigin", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsAtExactTutorialFinishPosition", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsAtStock", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsAtTutorialFinishPosition", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsBishop", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsCanonicalTutorialArrival", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsExactDepartureRoute", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsFinite", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsHostSessionActive", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsLegacyTutorialCandidate", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsMissedTutorialArrival", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsPresentationBusy", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsRegularSpawnBoundary", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsRepairReadyAtOrigin", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.IsSameSession", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.LogLegacyCandidateDiagnostics", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.LogRepairWait", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.RemoveRepairActor", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.ResetRuntimeState", 1,
                "Clears the repair's per-session memory when the session or the save changes. It writes nothing to " +
                "the world; a repair it interrupts is queued again by the driver."),
            new StoryRepairExclusion("BishopScheduleRepairPatches.ResolveMarkedBishop", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.ResolveRepairBishop", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("BishopScheduleRepairPatches.TryRevalidateDeparture", 1, BishopBookkeepingReason),
            new StoryRepairExclusion("CampaignNewcomerEnrollmentPublication.EnableExactRecovery", 1, CampaignNewcomerStorageRecoveryReason),
            new StoryRepairExclusion("CampaignNewcomerEnrollmentPublication.IsExactRecoveryTransactionPresent", 1, CampaignNewcomerStorageRecoveryReason),
            new StoryRepairExclusion("CampaignNewcomerEnrollmentPublication.IsRecoveryCurrent", 1, CampaignNewcomerStorageRecoveryReason),
            new StoryRepairExclusion("CampaignNewcomerEnrollmentPublication.TryRecoverPublishedContinuation", 1, PublishedContinuationSlotRecoveryReason),
            new StoryRepairExclusion("CampaignNewcomerRunningJoinEnrollment.IsRunningJoinRecoveryCurrent", 1, RunningJoinRecoveryCurrentnessReason),
            new StoryRepairExclusion("CampaignNewcomerRunningJoinEnrollment.TryRecoverRunningJoinSlot", 1, RunningJoinSlotRecoveryReason),
            new StoryRepairExclusion("CharacterRecordLineage.CharacterRecordRecovery", 0, CheckpointTypeReason),
            new StoryRepairExclusion("CheckpointNativeMaterializationIntentStore.TryRecover", 1, NativeMaterializationRecoveryReason),
            new StoryRepairExclusion("CheckpointNativeMaterializationIntentStore.TryRecoverContinueSelectionJournalBeforePublication", 1,
                "Recovers only the exact sealed native-save campaign-selection journal carried by checkpoint " +
                "materialization before publication. It restores checkpoint selection persistence only; it " +
                "performs no story repair."),
            new StoryRepairExclusion("CheckpointNativeMaterializationIntentStore.TryRecoverForkSelectionJournalBeforePublication", 1, ForkSelectionJournalRecoveryReason),
            new StoryRepairExclusion("CheckpointNativeMaterializationStore.TryRecoverPending", 4, NativeMaterializationRecoveryReason),
            new StoryRepairExclusion("CheckpointNativeMaterializationStore.TryRecoverPendingCore", 1, NativeMaterializationRecoveryReason),
            new StoryRepairExclusion("CheckpointPublication.CheckpointRecoveryOutcome", 0, CheckpointTypeReason),
            new StoryRepairExclusion("CheckpointPublication.StoreRecoveryNotices", 0, CheckpointTypeReason),
            new StoryRepairExclusion("CheckpointPublication.TryContinueSelectedRecovery", 1, CheckpointSelectedRecoveryReason),
            new StoryRepairExclusion("CheckpointPublication.TryDeleteRecoveryJournal", 1, CheckpointSelectedRecoveryReason),
            new StoryRepairExclusion("CheckpointPublication.TryOpenCommittedForSelectionRecoveryUnderLease", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecover", 2, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecoverAndOpenIndexedCurrent", 2, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecoverAndOpenIndexedCurrentUnderLease", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecoverCore", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecoverSelectedUnderLease", 1, CheckpointSelectedRecoveryReason),
            new StoryRepairExclusion("CheckpointPublication.TryRecoverUnderLease", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointPublicationReservation.TryReconcilePendingTemporaryArtifacts", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointReplicaAckOwner.TryAdoptDurableRoster", 1,
                DurableReplicaAckAdoptionReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.EntryExistsForRecovery", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.SameMappingForRecovery", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryCheckRecoveryQuota", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryReadMappingsForExactRecovery", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryRecoverOrReopenReceivedUnderCatalogLease", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryRecoverPassiveInstall", 2, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryRecoverUnderLease", 1, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointReplicaInstallStore.TryVerifyRecoveryContainer", 1, ReplicaInstallRecoveryReason),
            new StoryRepairExclusion("CheckpointStagingStore.TryRecover", 2, CheckpointFilesReason),
            new StoryRepairExclusion("CheckpointStartupRecovery.CheckpointStartupRecovery", 0, CheckpointStartupRecoveryReason),
            new StoryRepairExclusion("CheckpointStartupRecovery.CheckpointStartupRecoveryReport", 0, CheckpointStartupReportReason),
            new StoryRepairExclusion("CheckpointStartupRecovery.RecoverMaterializationIntents", 1, CheckpointMaterializationIntentStartupRecoveryReason),
            new StoryRepairExclusion("CheckpointStartupRecovery.RecoverStore", 1, CheckpointStartupRecoveryReason),
            new StoryRepairExclusion("CheckpointTransferReservationStore.TryActivateRecoveredReservation", 1, TransferReservationRecoveryReason),
            new StoryRepairExclusion("CheckpointTransferReservationStore.TryCalculateRecoveryGrowth", 1, TransferReservationRecoveryReason),
            new StoryRepairExclusion("CombatSync.ReconcileFloorMirror", 1,
                "Reconciles an occupant's floor drops with the holder's admitted snapshot: counts follow it, a key a newer " +
                "snapshot no longer lists is removed, and a missing key is asked for from the host. It creates through the " +
                "existing floor drop create and moves no story item."),
            new StoryRepairExclusion("CompleteCheckpointComposition.TryPublishOrAdopt", 1, CheckpointContentPublicationReason),
            new StoryRepairExclusion("CompleteCheckpointComposition.TryPublishOrAdoptWithinBudget", 1, CheckpointContentPublicationReason),
            new StoryRepairExclusion("CraftSync.ResetCraftRecovery", 1, CraftResendReason),
            new StoryRepairExclusion("CraftSync.SendCraftRecoveryPage", 1, CraftResendReason),
            new StoryRepairExclusion("CraftSync.TryAdoptAutopsyInventoryRefresh", 1,
                "Rebinds one craft event proof to the inventory object the autopsy replaced, after the replacement " +
                "was proven to keep the selected corpse. Craft plumbing; it names no quest."),
            new StoryRepairExclusion("CutsceneSyncPatches.ApplyObservedControlRestoreEffects", 1, ObservedControlRestoreReason),
            new StoryRepairExclusion("CutsceneSyncPatches.CanRestoreObserverCameraToken", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("CutsceneSyncPatches.EnsureOwnedSyncContextDialogue", 1,
                "Gives a scene this player runs from an interaction its first shared dialogue owner. Presentation " +
                "ownership, not a repair of durable state."),
            new StoryRepairExclusion("CutsceneSyncPatches.EnsureRemoteCutsceneReceiver", 1, LazyBindingReason),
            new StoryRepairExclusion("CutsceneSyncPatches.EnsureRetainedRemoteCutscenes", 1, LazyBindingReason),
            new StoryRepairExclusion("CutsceneSyncPatches.EnsureSharedCutsceneDialogueOwner", 1,
                "Gives a cutscene that starts on both peers the same first dialogue owner. Presentation ownership, " +
                "not a repair of durable state."),
            new StoryRepairExclusion("CutsceneSyncPatches.NoteDeferredControlRestore", 1,
                "Remembers one released observed-control lease whose controls were still held when the scene ended. " +
                "It changes no control, story or campaign state."),
            new StoryRepairExclusion("CutsceneSyncPatches.RestoreDeferredControlLeaseAfterEngineFinish", 1,
                "Consumes a retained one-shot input-restore receipt only after the exact mirrored engine finishes; " +
                "the shared policy separately gates actor, world, target and successor before native restore."),
            new StoryRepairExclusion("CutsceneSyncPatches.RestoreLocalPlayerControls", 1, PresentationRestoreReason),
            new StoryRepairExclusion("CutsceneSyncPatches.RestoreReleasedObservedControlLeaseWithPolicy", 1,
                "Applies a retained restoration receipt only to its exact still-current local actor, world and " +
                "control target after lease release. This is transient input restoration, not a story or grant write."),
            new StoryRepairExclusion("CutsceneSyncPatches.RestoreRemoteCameraSafely", 1, ObserverCameraRestoreReason),
            new StoryRepairExclusion("CutsceneSyncPatches.RestoreRemoteCutsceneCamera", 1, PresentationRestoreReason),
            new StoryRepairExclusion("CutsceneSyncPatches.TickDeferredControlRestore", 1, ObservedControlRestoreReason),
            new StoryRepairExclusion("DialogueSync.EnsureCutsceneDialogueOwner", 1,
                "Gives a cutscene that starts on both peers the same first dialogue owner. Presentation ownership, " +
                "not a repair of durable state."),
            new StoryRepairExclusion("DialogueSync.EnsureDialogueSession", 1, LazyBindingReason),
            new StoryRepairExclusion("DialogueSync.EnsureRetainedDialogueCoordinator", 1, RetainedDialogueProjectionReason),
            new StoryRepairExclusion("DialogueSync.EnsureRetainedDialoguePresentation", 1, RetainedDialogueProjectionReason),
            new StoryRepairExclusion("DialogueSync.EnsureSayMethod", 1, LazyBindingReason),
            new StoryRepairExclusion("DungeonEntrySync.EnsureHostOccupancyMirror", 1,
                "Begins the host-occupancy mirror only for a current non-host session binding. This is transient " +
                "room membership projection state, not a catalogue-driven story effect."),
            new StoryRepairExclusion("DungeonFloorChestProtocol.Restore", 1,
                "Restores the exact initiating player's floor-chest item take after a failed or partial operation, " +
                "only while its actor/session reservation is current. Transaction rollback; no story quest is named " +
                "and no catalogue effect is applied."),
            new StoryRepairExclusion("DungeonFloorChestProtocol.RestoreOwnTake", 1,
                "Restores the exact local take for the still-current actor and operation reservation after a failed " +
                "floor-chest move. This is personal inventory transaction rollback, not story-state repair."),
            new StoryRepairExclusion("DungeonFloorChestRegistrar.Restore", 1,
                "Restores only the captured personal item tree and list positions for its current reservation when " +
                "the floor-chest move fails. This is exact inventory rollback, not a catalogue story effect."),
            new StoryRepairExclusion("DungeonFloorChestRegistrar.RestorePartial", 1,
                "Undoes only item references changed during a failed floor-chest debit preflight while the same " +
                "personal scope remains current. This is transaction rollback, not story repair."),
            new StoryRepairExclusion("DungeonGenerationScope.Restore", 1, ScopedUndoReason),
            new StoryRepairExclusion("DungeonPickerTransition.Restore", 1, ScopedUndoReason),
            new StoryRepairExclusion("DungeonPickerTransition.RestoreExit", 1, ScopedUndoReason),
            new StoryRepairExclusion("DungeonSnapshotCodec.EnsureWireFieldCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("DungeonSync.EnsureSequenceBinding", 1, LazyBindingReason),
            new StoryRepairExclusion("FishingSync.ResetLostReportRecovery", 1, LostFishReportRecoveryResetReason),
            new StoryRepairExclusion("FriendInviteGUI.ReapplyResolutionLayoutAfterUiSettles", 1, LayoutReapplyReason),
            new StoryRepairExclusion("GameLoadSync.AdoptPair", 1, NativeBootstrapCustodyReason),
            new StoryRepairExclusion("GameTimeSync.ReapplyAllRemoteSleepPresentations", 1, SleepRosterReason),
            new StoryRepairExclusion("GameTimeSync.ReapplyRemoteSleepPresentation", 1, SleepRosterReason),
            new StoryRepairExclusion("GameTimeSync.ReconcileHostSleepRoster", 1, SleepRosterReason),
            new StoryRepairExclusion("HostCommandComposition.TryAdoptQuestLists", 1,
                "Rebuilds the host-local quest ledger from the host's own quest lists before any quest command is committed. " +
                "It writes no native state and repairs no story state."),
            new StoryRepairExclusion("HostCommandHeadsStore.TryAdoptStatedHeads", 1,
                "Takes the operation heads the host states for this client into the client's host-command " +
                "heads store, after the host, session and epoch checks. Transport plumbing; it names no quest."),
            new StoryRepairExclusion("HostReplicaAckProduction.TryAdoptDurableRoster", 1,
                DurableReplicaAckAdoptionReason),
            new StoryRepairExclusion("IntroSyncPatch.RestoreHudAfterIntro_Postfix", 1, PresentationRestoreReason),
            new StoryRepairExclusion("InventorySync.RecoverLeakedRemoteApplyScope", 1,
                "Clears a remote inventory apply marker still active at the start of a frame so inventory sends " +
                "resume. Transport bookkeeping; it writes no item, quest or campaign state."),
            new StoryRepairExclusion("InventorySync.RepairRejectedPersonalItemCount", 1,
                "Rolls back the local item count of a chest move the host rejected. Generic inventory rollback for " +
                "any item; it names no quest and replays no catalogued effect."),
            new StoryRepairExclusion("InventorySync.TryAdoptOutgoingSnapshotSequence", 1,
                "Takes over the retained outgoing snapshot sequence for a session binding. Transport sequencing " +
                "only."),
            new StoryRepairExclusion("JoinerProfileManager.AbortFailedLiveCharacterRestore", 1, ProfileInstallReason),
            new StoryRepairExclusion("JoinerProfileManager.AdoptOwnedTypedProfilePromotion", 1,
                "A local function of profile restore that takes over a promoted typed profile object. It reads no " +
                "catalogue and re-applies no story effect."),
            new StoryRepairExclusion("JoinerProfileManager.EnsureEnrollmentMarker", 1,
                "Writes the marker file that records a character's enrolment in a campaign. File bookkeeping; no " +
                "story state."),
            new StoryRepairExclusion("JoinerProfileManager.EnsurePlayerRootManifestCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("JoinerProfileManager.EnsureRecordManifestCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("JoinerProfileManager.IsNativeStartupReceiptAchievementRepairPhase", 1,
                NativeStartupAchievementPhaseReason),
            new StoryRepairExclusion("JoinerProfileManager.IsNativeStartupReceiptAchievementRepairPhasePassive", 1,
                NativeStartupAchievementPhaseReason),
            new StoryRepairExclusion("JoinerProfileManager.OwnsRestore", 1, ProfileInstallReason),
            new StoryRepairExclusion("JoinerProfileManager.RestoreTargetCurrent", 1,
                "Revalidates the exact prepared character, profile, save, world and session before an install step. " +
                "It is an authority predicate and performs no story repair."),
            new StoryRepairExclusion("JoinerProfileManager.TryLiveRestoreFailureStep", 1, ProfileInstallReason),
            new StoryRepairExclusion("JoinerProfileManager.TryPromoteTypedProfileToRestoreContinuation", 1, ProfileInstallReason),
            new StoryRepairExclusion("JoinerProfileManager.TryStartPreparedCharacterRestore", 1, ProfileInstallReason),
            new StoryRepairExclusion("JoinerProfileManager.TryStopPreviousCharacterRestore", 1, ProfileInstallReason),
            new StoryRepairExclusion("KnownNpcJournalRefresh.Restore", 1, PresentationRestoreReason),
            new StoryRepairExclusion("KnownNpcJournalRefresh.RestoreScroll", 1, PresentationRestoreReason),
            new StoryRepairExclusion("LobbyGUI.IsReceivedSaveRecoveryTargetCurrent", 1, InterruptedLoadReason),
            new StoryRepairExclusion("LobbyGUI.IsRecoveryTargetCurrent", 1, InterruptedLoadReason),
            new StoryRepairExclusion("LobbyGUI.ReapplyResolutionLayoutAfterUiSettles", 1, LayoutReapplyReason),
            new StoryRepairExclusion("LobbyGUI.TryRecoverHostStartSlot", 1, HostStartSlotRecoveryReason),
            new StoryRepairExclusion("LocalHostNativeReadCoordinator.IsCurrentForOwnedRecovery", 1, InterruptedLoadReason),
            new StoryRepairExclusion("LocalHostNativeReadCoordinator.TryRetireCurrentForRecovery", 1, InterruptedLoadReason),
            new StoryRepairExclusion("ManualSaveNativeWriteCoordinator.TryAdoptUntrackedManualSlotClaim", 1, ManualSlotClaimReason),
            new StoryRepairExclusion("MorgueCountRepairCommand.MorgueCountRepairGameAdapter", 0, MorgueCounterReason),
            new StoryRepairExclusion("MorgueCountRepairOperation.IMorgueCountRepairAdapter", 0, MorgueCounterReason),
            new StoryRepairExclusion("MorgueCountRepairOperation.MorgueCountRepairConfirmation", 0, MorgueCounterReason),
            new StoryRepairExclusion("MorgueCountRepairOperation.MorgueCountRepairContext", 0, MorgueCounterReason),
            new StoryRepairExclusion("MorgueCountRepairOperation.MorgueCountRepairOperation", 0, MorgueCounterReason),
            new StoryRepairExclusion("MorgueCountRepairOperation.MorgueCountRepairProposal", 0, MorgueCounterReason),
            new StoryRepairExclusion("MovementPathFailureDiagnostic.Ensure", 1,
                "Attaches the guard that keeps the donkey's dropped corpse hidden on its cart sprites during one " +
                "departure. A visual guard only; the route recoveries of this file are counted passes."),
            new StoryRepairExclusion("NativeBootstrapEntrantRoute.AdoptNativeEntryPreparation", 1,
                "Records the prepared character load that native entry left behind, so the entrant route's " +
                "pre-handoff cleanup cancels exactly that load. Load-lifecycle bookkeeping; it reads no catalogue " +
                "and re-applies no story effect."),
            new StoryRepairExclusion("NativeBootstrapH1Publication.EnableExactRecovery", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapH1Publication.IsExactRecoveryTransactionPresent", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapH1Publication.IsRecoveryCurrent", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapH2Publication.EnableExactRecovery", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapH2Publication.IsExactRecoveryTransactionPresent", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapH2Publication.IsRecoveryCurrent", 1, NativeBootstrapStorageRecoveryReason),
            new StoryRepairExclusion("NativeBootstrapOriginCustody.ReconcileSceneGenerations", 1, NativeBootstrapCustodyReason),
            new StoryRepairExclusion("NpcInteractionSyncPatches.RestoreLocalNpcInteractionControls", 1, PresentationRestoreReason),
            new StoryRepairExclusion("NpcVisualSync.IsRegisteredLocalCutsceneActorForPathRecovery", 1,
                "A predicate: whether an NPC is an enrolled local cutscene actor. The recovery it gates is a " +
                "counted pass."),
            new StoryRepairExclusion("NpcVisualSync.ReapplyLatestAuthoritativeVisual", 1, VisualReassertReason),
            new StoryRepairExclusion("ObserverCameraLeaseOwner.CanContinueDetachedRestore", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("ObserverCameraLeaseOwner.IsExpectedDetachedRestoreResult", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("ObserverCameraLeaseOwner.IsOwnedCameraRestoreBroadcastSuppressed", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("ObserverCameraLeaseOwner.MayRestoreDetachedLocalState", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("ObserverCameraLeaseOwner.ScheduleLocalRestore", 1, ObserverCameraOwnershipReason),
            new StoryRepairExclusion("OnlineCoopManager.ClearClientPartyRecovery", 1,
                "Clears the client's session-local party checkpoint recovery metadata; it changes readiness bookkeeping, not " +
                "story repair state."),
            new StoryRepairExclusion("OnlineCoopManager.IsRedEyeIntroNameTagAdopted", 1,
                "Passively checks whether the exact Red Eye name tag is held by a current local formation or remote " +
                "peer record; it protects cleanup from destroying an adopted tag and applies no story effect."),
            new StoryRepairExclusion("OnlineCoopManager.IsRedEyeIntroNameTagAdoptedByManager", 1,
                "Passively checks one manager's local formation and held remote name-tag records; it protects cleanup " +
                "from destroying an adopted tag and applies no story effect."),
            new StoryRepairExclusion("OnlineCoopManager.IsRedEyeIntroPresentationAdopted", 1,
                "Passively checks whether the exact Red Eye presentation candidate is already adopted by a current " +
                "manager; it protects ownership during cleanup and applies no story effect."),
            new StoryRepairExclusion("OnlineCoopManager.IsRedEyeIntroPresentationAdoptedByManager", 1,
                "Passively checks the exact local or held remote presentation ownership records for a manager; it " +
                "protects cleanup from destroying an adopted player and applies no story effect."),
            new StoryRepairExclusion("OnlineCoopManager.NoteHostPartyHeadRecovery", 1,
                "Records a later-head recovery request for the coordinator; it changes party notification state, not " +
                "story repair state."),
            new StoryRepairExclusion("OnlineCoopManager.ReconcileRemoteActionVisual", 1, VisualReassertReason),
            new StoryRepairExclusion("OnlineInteractionPatches.AdmitsSleepRecoveryGain", 1, SleepRecoveryReason),
            new StoryRepairExclusion("OnlineInteractionPatches.RestorePassThroughTeleportLock", 1,
                "Puts back the local player's own teleport lock after a one-exit pass-through, only inside its " +
                "window and only if nothing else wrote the lock meanwhile. It is not sent to other players and " +
                "replays no catalogued story effect."),
            new StoryRepairExclusion("OpcodeOwnershipPolicy.CanAdoptSenderCharacterState", 1, PolicyTableReason),
            new StoryRepairExclusion("PerkBonusProjection.RestoreTargetAndMembership", 1, ScopedUndoReason),
            new StoryRepairExclusion("PlayerIdentificationCampaign.TryReconcile", 1,
                "Assigns or keeps one name colour per admitted roster member. Player identification, not story " +
                "state."),
            new StoryRepairExclusion("PlayerIdentificationCampaign.TryReconcileCore", 1,
                "Assigns or keeps one name colour per admitted roster member. Player identification, not story " +
                "state."),
            new StoryRepairExclusion("PlayerParamSyncPatches.MorgueCountRepairPrimitiveWritePermitScope", 0,
                "A one-use scope for the explicit host morgue-count repair's exact GameRes target, key, old and " +
                "desired counts, and current-state predicate. It is generic primitive admission, not story repair."),
            new StoryRepairExclusion("PlayerParamSyncPatches.ReconcileKnownNpcRelationship", 1, RelationshipAliasReason),
            new StoryRepairExclusion("PlayerParamSyncPatches.ReconcileRelationshipAlias", 1, RelationshipAliasReason),
            new StoryRepairExclusion("PlayerParamSyncPatches.ReconcileRelationshipKeys", 1, RelationshipAliasReason),
            new StoryRepairExclusion("PlayerParamSyncPatches.TryBeginMorgueCountRepairPrimitiveWrite", 1,
                "Admits the debug-only morgue repair's one exact campaign-counter primitive after its current-state " +
                "predicate passes. This is generic mutation plumbing and applies no story effect."),
            new StoryRepairExclusion("PlayerParitySync.BlockRevisionRecovery", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.HasRevisionRecoveryBlockWaitingFor", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.IsRevisionRecoveryBlocked", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.ReapplyPendingCampaignMutations", 1,
                "Replays the local character's not yet acknowledged parameter changes over a newly installed host " +
                "baseline. Generic for every parameter; it names no quest and reads no catalogue."),
            new StoryRepairExclusion("PlayerParitySync.ReceiverBaselinePartialRecovery", 0, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.ResumeRevisionRecoveriesAfter", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.RetryPendingRevisionRecoveries", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.RevisionRecoveryBlock", 0, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.RevisionRecoveryResumeCondition", 0, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.SendRevisionRecoveryCheckpoint", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerParitySync.TrySendRevisionRecoveryCheckpoint", 1, RevisionGapReason),
            new StoryRepairExclusion("PlayerVisualSync.ReapplyCarryVisual", 1, VisualReassertReason),
            new StoryRepairExclusion("PresentationNativeApplier.Restore", 1, PresentationNativeRestoreReason),
            new StoryRepairExclusion("PresentationNativeApplier.RestoreDeclined", 1, PresentationNativeRestoreDiagnosticReason),
            new StoryRepairExclusion("PresentationNativeApplier.RestoreFade", 1, PresentationNativeRestoreReason),
            new StoryRepairExclusion("PresentationNativeApplier.RestoreLetterbox", 1, PresentationNativeRestoreReason),
            new StoryRepairExclusion("PresentationNativeApplier.RestoreThrew", 1, PresentationNativeRestoreDiagnosticReason),
            new StoryRepairExclusion("PresentationNativeScreenSink.RestoreFade", 1, PresentationNativeScreenSinkReason),
            new StoryRepairExclusion("PresentationNativeScreenSink.RestoreLetterbox", 1, PresentationNativeScreenSinkReason),
            new StoryRepairExclusion("QuestEventCodec.EnsureWireFieldCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("QuestMessageCodec.EnsureWireFieldCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("QuestSideEffectSync.AddStoryRecordStates", 1,
                "Adds the host's story record to the token states the quest-item reconciliation follows. The record " +
                "is the host's word on what the story holds; this decides nothing about the story."),
            new StoryRepairExclusion("QuestSideEffectSync.AdoptStoryItemsHeldByHost", 1,
                "This compatibility hook is retained but unsupported: possession in the host's inventory is not " +
                "producer evidence, so it returns -1 and records no story-item state."),
            new StoryRepairExclusion("QuestSideEffectSync.Capture", 1,
                "Captures a read-only proof of the exact online roots and receiver session for consumed-token cleanup. " +
                "It writes no story or inventory state."),
            new StoryRepairExclusion("QuestSideEffectSync.CaptureCurrentSessionCheck", 1, SessionAuthorityReason),
            new StoryRepairExclusion("QuestSideEffectSync.CaptureCutsceneMutationFence", 1,
                "Captures read-only save, world, actor, session and personal-target identity for a later mutation " +
                "guard. It performs no repair, item grant, receipt write or ledger append; those mutations remain " +
                "counted."),
            new StoryRepairExclusion("QuestSideEffectSync.CapturePersonalGrantReceipts", 2,
                "Reads the receipts a character holds so a profile can store them. It writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.CompareStoryState", 1,
                "Compares one parameter value with a catalogued threshold. A pure comparison."),
            new StoryRepairExclusion("QuestSideEffectSync.ContainsStoryReference", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.Current", 1, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.FindPersonalRewardSourceContainer", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.GetCatalogGrantItemCount", 1,
                "Sums the item counts of a catalogued grant list. A pure calculation."),
            new StoryRepairExclusion("QuestSideEffectSync.GetClaimedStarterCount", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.GetStarterItemsTakenHere", 1,
                "Names the starter items this player has already taken all of, so their own trunk window shows " +
                "them grayed. A read for the view; it changes no state."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCampaignStateWriteAuthority", 1, SessionAuthorityReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrent", 1,
                "Reauthenticates the exact game, campaign, enabled online manager, transport and receiver binding " +
                "before counted consumed-token cleanup mutates a target. This is a read-only authority guard."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryItemEvidenceOwner", 1, StoryItemEvidenceOwnerReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryItemProjection", 1, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryTokenDrop", 1,
                "Read-only drop guard: requires the exact current list, row, resource, token id, empty inventory " +
                "lists and game object after native callbacks; it changes no drop or story state."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryTokenDropList", 1,
                "Read-only drop-list guard: requires the exact current DropsList and list reference with the " +
                "expected row count; it removes no drops."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryTokenWorldSweep", 1,
                "Read-only sweep guard: requires the exact current game, campaign, online host, ready receiver, " +
                "drop list, registry snapshot and admitted local actor before cleanup proceeds."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryTokenWorldTarget", 1,
                "Read-only target guard: requires the exact passive target proof and current registry registration " +
                "or exact UID resolution before a counted cleanup may mutate it."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCurrentStoryTokenWorldTargetPassive", 1,
                "Read-only target guard: binds the captured snapshot index, object identity, UID, Item and inventory " +
                "list references to the current registry registration."),
            new StoryRepairExclusion("QuestSideEffectSync.IsCutscenePersonalGrantCompletionReached", 1,
                "Evaluates a cutscene's catalogued completion checks against the local character's parameters. A " +
                "predicate; it writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.IsExactUntouchedSeed", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsHostOwnedStarterContainer", 1,
                "A predicate: whether a container is a catalogued reward source. It writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.IsInLocalCharacterTree", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsItemListEmpty", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsLegacyStarterSource", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsOnlineHostAuthority", 1, SessionAuthorityReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsPassivelyCurrent", 1,
                "Checks the captured game, campaign, enabled online manager, transport and bound receiver session " +
                "without callback-capable reauthentication. It is read-only cleanup currentness."),
            new StoryRepairExclusion("QuestSideEffectSync.IsPersonalGrantReceipt", 1,
                "A predicate on a parameter name, used to keep receipts out of other parameter handling."),
            new StoryRepairExclusion("QuestSideEffectSync.IsPersonalRewardSourceResolved", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsStarterClaimContinuationCurrent", 1, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsStoryEpisodeSatisfied", 1,
                "Reads whether this session already gave the local character a copy of a held quest item in the " +
                "story's current episode. It changes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.IsStoryObserverReady", 1, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.IsStoryRecordSweepDue", 1,
                "Paces the host's look for stored copies of a used-up quest item to once a minute. It removes " +
                "nothing itself; the sweep it admits is the counted consumed-token sweep."),
            new StoryRepairExclusion("QuestSideEffectSync.IsTypedCampaignGame", 1,
                "A predicate: whether the running game was opened from a typed campaign checkpoint save, which " +
                "decides how much of a grant the counted passes give a character that holds no receipt. It reads " +
                "the save slot's stored receipt and writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.IsUnclaimedPersonalRewardSource", 1,
                "A predicate: whether a reward source still holds unclaimed grants. It writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.IsUntouchedSeedItem", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.MarkStoryEpisodeSatisfied", 1,
                "Remembers, for this session only, which episode of a held quest item the local character was given " +
                "or found. It changes no inventory."),
            new StoryRepairExclusion("QuestSideEffectSync.ObserveStoryItemAdded", 1,
                "Notes that the story added a reviewed quest item to the local character, to be checked against the " +
                "inventory and told to the host. It changes no inventory and repairs nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.ObserveStoryItemRemoved", 1,
                "Notes that the story removed a reviewed quest item from the local character, to be told to the host " +
                "only if it stays gone. It changes no inventory and repairs nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.ReportStoryItem", 1,
                "Hands one checked observation to the host's story record or to the member's outbox. It changes no " +
                "inventory."),
            new StoryRepairExclusion("QuestSideEffectSync.RequestStoryItemReconcile", 1,
                "Asks for the next quest-item pass to run at once instead of within the second. The pass it asks " +
                "for is the counted one."),
            new StoryRepairExclusion("QuestSideEffectSync.ResetSession", 1,
                "Clears the per-session memory and pacing of the passes. It applies nothing itself; the repeat it " +
                "causes is recorded on the global-scripts row."),
            new StoryRepairExclusion("QuestSideEffectSync.ResetStoryItemRecordSession", 1,
                "Clears the per-session memory of the story-item record and observer. It applies nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.ResetTypedCampaignCache", 1,
                "Forgets the answer of the typed-campaign predicate with the session. It applies nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.ResolveLocalPlayerData", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.RootsCurrent", 1, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.StarterClaimKey", 1,
                "Builds the parameter name under which a reward container counts the units taken of one item. It " +
                "writes nothing."),
            new StoryRepairExclusion("QuestSideEffectSync.StoryInventoryHolds", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSideEffectSync.TargetCurrent", 2, CurrencyGuardReason),
            new StoryRepairExclusion("QuestSideEffectSync.TickStoryItemObserver", 1,
                "Checks each noted quest-item change against the character's inventory and tells the host. It " +
                "changes no inventory."),
            new StoryRepairExclusion("QuestSideEffectSync.TryApplyLedgerGrant", 1,
                "The native application of one campaign-ledger grant event to the local character. It hands the " +
                "recorded item to the same counted grant leaf as every catalogued grant and answers whether the " +
                "character then holds that grant's receipt; it adds no repair of its own."),
            new StoryRepairExclusion("QuestSideEffectSync.TryRefillStarterSource", 1,
                "Host only: puts the catalogued starter set back, once, into a trunk emptied under the old " +
                "one-set-for-the-party rule, so each player can take their own (user decision 12-06). It writes " +
                "only untouched seed items to the trunk and delivers no grant."),
            new StoryRepairExclusion("QuestSideEffectSync.TryResolveLocalCampaignProjection", 1, SideEffectLookupReason),
            new StoryRepairExclusion("QuestSnapshotCodec.EnsureWireFieldCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("QuestSync.AdoptHostQuestLedgerAtEnable", 2,
                "The sync-enable hook that rebuilds the host's quest ledger from its own lists. It writes no native state and " +
                "repairs no story state."),
            new StoryRepairExclusion("QuestSync.EnsureQuestListCapacity", 1,
                "Reserves list capacity before a snapshot is built. It changes no content."),
            new StoryRepairExclusion("QuestSync.TryAdoptHostQuestLedger", 1,
                "Captures the host's native quest lists and adopts them into the host-local ledger. It writes no native state " +
                "and repairs no story state."),
            new StoryRepairExclusion("ReceivedSaveLoadCallbackBinding.InvokeRecoveryOwner", 1, InterruptedLoadReason),
            new StoryRepairExclusion("ReceivedSaveLoadCallbackBinding.IsNativeReadRecoveryOwnerAndTargetCurrent", 1, InterruptedLoadReason),
            new StoryRepairExclusion("ReceivedSaveLoadCallbackBinding.IsPostHandoffMapRecoveryOwnerAndTargetCurrent", 1, InterruptedLoadReason),
            new StoryRepairExclusion("ReceivedSaveNativeReadCoordinator.IsFinalCallbackRecoveryCurrent", 1, InterruptedLoadReason),
            new StoryRepairExclusion("RefugeeSnapshotState.EnsureRecordTypeCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("RetainedDialoguePresentationAdapter.Reconcile", 1, RetainedDialogueProjectionReason),
            new StoryRepairExclusion("RetainedDialoguePresentationAdapter.ReconcileOnce", 1, RetainedDialogueProjectionReason),
            new StoryRepairExclusion("RetainedDialogueSessionCoordinator.ReconcileAndProject", 1, RetainedDialogueProjectionReason),
            new StoryRepairExclusion("SaveTransferManager.AdoptNativeEntryPreparation", 1,
                "The entrant binding interface member through which native entry reports the prepared character " +
                "load it left behind. Load-lifecycle bookkeeping; it reads no catalogue and re-applies no story " +
                "effect."),
            new StoryRepairExclusion("SaveTransferManager.CaptureNativeRecoveryRootSnapshot", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.IsNativeMaterializationFailureRecoveryOwner", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.IsNativeMaterializationFailureRecoveryOwnerPassive", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.IsNativeRecoveryRootSnapshotCurrentPassive", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.IsRecoveryOwner", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.IsRecoveryTargetCurrent", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.NativeRecoveryRootSnapshot", 0, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SaveTransferManager.TryAdoptMaterialization", 1, ReceivedTypedEntryCustodyReason),
            new StoryRepairExclusion("SkipIntroCutscene.EnsureNetworkSubscriptions", 1, LazyBindingReason),
            new StoryRepairExclusion("SkipIntroCutscene.EnsureTextures", 1, LazyBindingReason),
            new StoryRepairExclusion("SleepRecoveryPolicy.PersonalRecoveryRate", 1, SleepRecoveryReason),
            new StoryRepairExclusion("SleepRecoveryPolicy.RecoveryRate", 0, SleepRecoveryReason),
            new StoryRepairExclusion("SleepRecoveryPolicy.SleepRecoveryLedger", 0, SleepRecoveryReason),
            new StoryRepairExclusion("SleepRecoveryPolicy.SleepRecoveryPolicy", 0, SleepRecoveryReason),
            new StoryRepairExclusion("StateBaselineMessage.TryCreatePartyHeadRecovery", 1,
                "Builds a party-head recovery request message; it is wire notification, not story repair state."),
            new StoryRepairExclusion("StateOwnershipPolicy.GetPlayerGameResKeysWithoutOverlayReconciliation", 1, PolicyTableReason),
            new StoryRepairExclusion("StateOwnershipPolicy.StateOverlayReconciliation", 0, PolicyTableReason),
            new StoryRepairExclusion("SteamP2PManager.IsPeerRevokedWorldEntryRecoveryOwner", 1, InterruptedLoadReason),
            new StoryRepairExclusion("SteamP2PManager.IsWorldEntryNativeReadRecoveryOwner", 1, InterruptedLoadReason),
            new StoryRepairExclusion("SteamP2PManager.IsWorldEntryNativeReadRecoveryOwnerPassive", 1, WorldEntryRecoveryReason),
            new StoryRepairExclusion("StoryCatalogRuntime.AddSharedCampaignReference", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.AddSharedCampaignRepairReferences", 1,
                "Load-time collection of the parameter keys the catalogue names, for the ownership check."),
            new StoryRepairExclusion("StoryCatalogRuntime.AddSharedCampaignRewardReferences", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.AddUnique", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.BuildPlayerParameterDefinition", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CollectCampaignOwnedPlayerParameterKey", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CollectCampaignOwnedPlayerParameters", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CollectReferencedCampaignPlayerParameters", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CollectTriggerPlayerParameterKeys", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.Compare", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CompareRewards", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CompareStartKeys", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CompareStoryState", 1,
                "Compares one catalogued parameter value with its threshold. A pure comparison."),
            new StoryRepairExclusion("StoryCatalogRuntime.CompareValue", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.CopyKeyOf", 1,
                "Start route policy: the copy key of a mixed cutscene's names (note GC). It reads the catalog and changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.CountRewardValues", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.EnsureInitialized", 1, LazyBindingReason),
            new StoryRepairExclusion("StoryCatalogRuntime.GetCampaignOwnedPlayerParameterKeys", 1,
                "Returns the campaign-owned parameter keys for the ownership policy. It delivers no effect."),
            new StoryRepairExclusion("StoryCatalogRuntime.GetCatalogQuestIds", 1,
                "A lookup of the catalogued quest ids, in ordinal order. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.GetCutscenePolicy", 1, CatalogLookupReason),
            new StoryRepairExclusion("StoryCatalogRuntime.GetObserverEffects", 1, CatalogLookupReason),
            new StoryRepairExclusion("StoryCatalogRuntime.GetObserverSuccess", 1, CatalogLookupReason),
            new StoryRepairExclusion("StoryCatalogRuntime.GetScriptBinding", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.HasDurableEffects", 1, CatalogLookupReason),
            new StoryRepairExclusion("StoryCatalogRuntime.Initialize", 1,
                "Loads and validates the embedded catalogue at startup."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsCutsceneLedgerReached", 1,
                "A lookup: whether the loaded story state has reached a catalogued cutscene's personal-grant " +
                "completion."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsGraphInSharedWriteReach", 1,
                "A lookup: whether a graph is in a scene's generated reach. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsKnownQuestId", 1,
                "A lookup: whether the catalogue declares a quest id."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsLedgerMilestoneReached", 1,
                "A lookup: whether the loaded save's task state has reached a catalogued milestone."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsOneOf", 4, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.IsOneTimeCatalogQuest", 1,
                "A lookup: whether the catalogue marks a quest as one-time. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsOpenStartScene", 1,
                "Start route policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsPersonalGrantReceiptId", 1,
                "A lookup: whether a name is a catalogued receipt id."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsReachGraphName", 1,
                "A check of a reach graph name against the identity rule. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsSharedStoryToken", 1,
                "A lookup: whether a catalog step declares an item a shared story token, which is never a " +
                "personal grant."),
            new StoryRepairExclusion("StoryCatalogRuntime.IsSharedWriteCovered", 1,
                "A lookup: whether a lobby-host cutscene's generated coverage says every shared write it reaches has a " +
                "host-checked lane. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.Join", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.LoadResource", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ObserveFlowScriptStarted", 1,
                "Records that a script started, for catalogue coverage reporting."),
            new StoryRepairExclusion("StoryCatalogRuntime.ObserveQuest", 1,
                "Records that a quest started or ended and audits its native definition, for catalogue coverage " +
                "reporting."),
            new StoryRepairExclusion("StoryCatalogRuntime.ObserveQuestEnded", 1,
                "Records that a quest ended, for catalogue coverage reporting."),
            new StoryRepairExclusion("StoryCatalogRuntime.ObserveQuestStarted", 1,
                "Records that a quest started, for catalogue coverage reporting."),
            new StoryRepairExclusion("StoryCatalogRuntime.Raw", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.RegisterCampaignOwnedPlayerParameterKeys", 1,
                "Registers the campaign-owned parameter keys with the ownership policy at startup."),
            new StoryRepairExclusion("StoryCatalogRuntime.RegisterCutsceneScript", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.RegisterFile", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.RegisterQuestScript", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.RegisterStepScript", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ReportSharedTokenGrants", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.RequiresLobbyHostDialogueOwner", 1,
                "Presentation ownership policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.RequiresLobbyHostExecution", 1,
                "Presentation ownership policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.RequiresLocalFlowScriptMirror", 1,
                "Presentation policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.ResetSession", 1,
                "Clears the per-session coverage observations."),
            new StoryRepairExclusion("StoryCatalogRuntime.ResolveKnownNpcId", 1,
                "A lookup from a catalogued NPC alias to the id the save uses."),
            new StoryRepairExclusion("StoryCatalogRuntime.StartRouteSummary", 1,
                "Start route policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.StoryCatalogPlayerParamRepair", 0, CatalogRecordReason),
            new StoryRepairExclusion("StoryCatalogRuntime.StoryCatalogTaskStateRepair", 0, CatalogRecordReason),
            new StoryRepairExclusion("StoryCatalogRuntime.StoryCatalogWgoParamRepair", 0, CatalogRecordReason),
            new StoryRepairExclusion("StoryCatalogRuntime.SummaryOf", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.TriggerRoutes", 1,
                "Start route policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetCutscene", 1,
                "A lookup: whether the catalogue declares a cutscene id."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetCutsceneForScript", 1,
                "A lookup: the catalogue cutscene a trigger script belongs to."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetLedgerCutsceneGrants", 1,
                "A lookup: the catalogued personal item grants of a cutscene that the campaign ledger records " +
                "as events."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetLedgerQuestGrants", 1,
                "A lookup: the catalogued personal item grants of a quest that the campaign ledger records as " +
                "events."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetParticipantFacing", 1,
                "Presentation data for a cutscene participant, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.TryGetQuestTriggerTexts", 1,
                "A lookup of a quest's catalogued trigger texts for the host's quest trigger reader. It changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.UsesFormationPolicy", 1,
                "Presentation policy for a cutscene, not a repair of durable state."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidCraftSupersessionId", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateAllQuestDefinitions", 1,
                "Startup audit of the native quest definitions against the catalogue."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateCompletionChecks", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateCraftSupersessions", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateFile", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateLinks", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateNonEmptyValues", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateObserverEffects", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidatePersonalItemGrants", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidatePlayerParamRepairs", 1,
                "Load-time validation of catalogue data."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidatePlayerParameterOwnership", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidatePlayerParameterPolicies", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateQuestDefinition", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateReachList", 1,
                "A loader check of a reach list, shared by a cutscene and a shared-write root. It refuses a bad list and changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateRepairGuardArray", 1,
                "Load-time validation of catalogue data."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateRepairGuardLinks", 1,
                "Load-time validation of catalogue data."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateRewards", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateSharedStoryTokenRules", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateSharedTokenOwnership", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateSharedWriteReach", 1,
                "A loader check of a cutscene's reach list. It refuses a bad list and changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateSharedWriteRoots", 1,
                "A loader check of the catalogue's shared-write script roots. It refuses a bad root and changes no state."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateStartRoutes", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateStateChecks", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateTaskStateRepairs", 1,
                "Load-time validation of catalogue data."),
            new StoryRepairExclusion("StoryCatalogRuntime.ValidateTriggerPlayerParameterOwnership", 1, CatalogLoadReason),
            new StoryRepairExclusion("StoryCraftReconciliation.Current", 1, CurrencyGuardReason),
            new StoryRepairExclusion("StoryCraftReconciliation.Superseded", 1,
                "A predicate: whether the catalogue says an unlocked craft supersedes this one. It writes nothing."),
            new StoryRepairExclusion("StoryQuestItemRuntime.EnsureHostBound", 1,
                "Binds the host's story record to the session, the campaign and the head it was opened from. It " +
                "changes no inventory and replays no catalogued story effect."),
            new StoryRepairExclusion("StoryQuestItemRuntime.EnsureOutbox", 1,
                "Starts a member's queue of reports for a session. It changes no inventory."),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.CanRepairMissingNpcTechnology", 1,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.IsCatalogRepairTechnology", 1,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.IsCatalogRepairUnlock", 1,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.RepairRow", 0,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.StoryTechnologyRepairFlow", 0,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.TryBeginCatalogRepair", 1,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlow.TryMarkUnavailableRepairWarning", 1,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("StoryTechnologyRepairFlowPatches.StoryTechnologyRepairFlowPatches", 0,
                StoryTechnologyRepairBoundaryReason),
            new StoryRepairExclusion("TavernSnapshotState.EnsureRecordTypeCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("TechSnapshotCodec.EnsureWireFieldCoverage", 1, WireCoverageReason),
            new StoryRepairExclusion("TechSync.EnsureSnapshotBinding", 1, LazyBindingReason),
            new StoryRepairExclusion("TechSync.RestoreStoredFishingRecipeUnlocks", 1,
                "Queues again a member's own pending fish recipe unlocks that its machine-local store kept for the same " +
                "campaign and host. It writes no story state and replays no catalogued story effect; the host snapshot " +
                "confirms each unlock."),
            new StoryRepairExclusion("WGOStateSync.ReconcileRecentDestroyWorldIdentity", 1,
                "Compares passive world/session identities and clears only the bounded recent-destroy cache when its " +
                "lifetime changes. It applies no world-object mutation and replays no catalogued story effect."),
            new StoryRepairExclusion("ZoneNavSync.ArmZoneRecoveryTest", 1, RecoveryTestHookReason),
            new StoryRepairExclusion("ZoneNavSync.CompleteZoneRecoveryTestIfRecovered", 1, RecoveryTestHookReason),
            new StoryRepairExclusion("ZoneNavSync.ResetZoneRecoveryTest", 1, RecoveryTestHookReason),
            new StoryRepairExclusion("ZoneNavSync.TryDropImmediateFullSnapshotForRecoveryTest", 1, RecoveryTestHookReason),
            new StoryRepairExclusion("ZoneNavSync.TryDropZoneDiscoveredForRecoveryTest", 1, RecoveryTestHookReason)
        };

        /// <summary>
        /// Libraries whose members the surface rules find and which this
        /// declaration describes in words instead of naming, each with the
        /// number of members excused and the reason. Every one is a
        /// dependency-free policy, ledger or route table that was added
        /// ahead of the code that will consult it, and whose own suite
        /// refuses a product file that writes its type names. When such a
        /// library is wired, its entry moves to the exclusion table above
        /// or becomes rows. Ordered by library (ordinal).
        /// </summary>
        private static readonly StoryRepairLibraryExclusion[] LibraryExclusionTable =
        {
            new StoryRepairLibraryExclusion("the host command pending tracker", 2,
                "A dependency-free tracker of the commands a peer has sent to the host: the table that maps a " +
                "refusal reason to what the sender does next, and the type of that table's answers. They touch " +
                "no game object and name no quest."),
            new StoryRepairLibraryExclusion("the host command route inventory", 1,
                "A declaration table of host command routes. The member found is the vocabulary of how far a " +
                "route has taken up the shared path: a status, not a repair."),
            new StoryRepairLibraryExclusion("the presentation checkpoint record", 1,
                "A dependency-free record of one presentation's replayable steps. The member found takes an " +
                "owner's summary into an empty record; it touches no game object and re-applies no story effect."),
            new StoryRepairLibraryExclusion("the quest lifecycle ledger", 2,
                "A dependency-free ledger of quest states that nothing in the running mod consults yet: a pure " +
                "mapping from a legacy outcome to a ledger state, and the ledger's own rebuild from stored rows."),
            new StoryRepairLibraryExclusion("the quest lifecycle legacy projection", 2,
                "Builds an unwired lifecycle ledger from legacy quest lists, and plans whether that ledger changes " +
                "what the lists say. Nothing calls it and it changes no game state."),
            new StoryRepairLibraryExclusion("the workstation lease policy", 1,
                "A dependency-free lease table for workstations. The member found raises the table's own " +
                "revision floor; it names no quest and re-applies no story effect.")
        };

        private static readonly StoryRepairRow[] Table =
        {
            // Hardcoded quest ids.
            Repair("reward.native-transition-table", StoryRepairKind.RewardIdempotence,
                RewardTransitions + "#TryGetTransition", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Two one-time quests map by id to the campaign flag their native additive reward moves, so a second " +
                "native completion can be recognised. The commit carries the absolute reward value in its result.",
                "case \"ghost_come_after_1st_burial\":",
                "case \"skull_talk_after_burial\":"),
            Repair("grant.first-burial-certificate.mark-created", StoryRepairKind.PersonalGrantReceipt,
                CertificateDrop + "#MarkCreated", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The first burial certificate is tagged with an owner only while one quest is unfinished. The grant " +
                "ledger keys the certificate by the operation that completed the burial.",
                "MainGame.me.save.quests.IsQuestSucced(\"skull_talk_after_burial\") ||"),
            Repair("grant.first-burial-certificate.unfinished-tutorial", StoryRepairKind.PersonalGrantReceipt,
                CertificateDrop + "#IsUnfinishedTutorial", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Collection of the certificate is restricted by the same quest id on the collecting peer.",
                "!MainGame.me.save.quests.IsQuestSucced(\"skull_talk_after_burial\") &&"),
            Repair("cutscene.first-burial-handoff", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#MarkRemoteFirstBurialCutsceneHandoff", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "A remote start of one quest opens a two-second window that hides the disabled-interaction refusal " +
                "while the follow-up cutscene is expected. A presentation checkpoint states the hand-off instead.",
                "private const string FIRST_BURIAL_FOLLOWUP_QUEST =",
                "\"ghost_come_after_1st_burial\";",
                "FIRST_BURIAL_CUTSCENE_HANDOFF_SECONDS = 2f"),
            Hosted("cutscene.first-burial-handoff.call", StoryRepairKind.HardcodedQuestTransition,
                Quest + "#HandleQuestStart", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "Every remote quest start is offered to the first-burial hand-off window.",
                "CutsceneSyncPatches.MarkRemoteFirstBurialCutsceneHandoff(questId);"),
            Repair("gerry.dig-up.progression", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#ApplyGerryDigUpProgression", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "An authorized retained cutscene binds this campaign-state writer through the exact actor/session " +
                "hooks; the shared policy consumes committed host evidence before applying the quest/task mutation " +
                "on activation or duplicate-receive retry.",
                "GERRY_DIG_QUEST_ID = \"dig_graved_skull\"",
                "MarkQuestSucceededWithoutScripts(GERRY_DIG_QUEST_ID);",
                "ApplyGerryCampaignSideEffects = session =>",
                "ApplyGerryDigUpProgression(",
                "TryAuthorizeGerryCampaignSideEffects ="),
            Repair("gerry.dig-up.mark-succeeded", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#MarkQuestSucceededWithoutScripts", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "Edits the current and succeeded quest lists directly, skipping the native success script and reward.",
                "private static void MarkQuestSucceededWithoutScripts(string questId)"),
            Repair("gerry.dig-up.donkey-progression", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#ApplyGerryDigUpDonkeyProgression", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "An observer starts the first donkey quest by id once the dig-up cutscene is over.",
                "DONKEY_FIRST_QUEST_ID = \"go_to_talk_with_donkey_first_time\"",
                "StartQuestIfNeeded(DONKEY_FIRST_QUEST_ID, reason);"),
            Repair("gerry.dig-up.start-quest", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#StartQuestIfNeeded", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Calls the native quest start on an observer. Unless the caller is inside a remote-apply scope this " +
                "can broadcast a start of its own; which case holds for each caller was not traced.",
                "private static void StartQuestIfNeeded(string questId, string reason)",
                "quests.StartQuest(quest);"),
            Repair("yorick.pending-param-reset", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#ApplyRemoteYorickCompletionState", StoryRepairReplacement.ScriptOperationReceipt,
                QuestLifecycle,
                "An observer clears the pending campaign flag that the first-sleep script would have cleared.",
                "player.SetParam(YORICK_PENDING_PLAYER_PARAM, 0f);"),
            Repair("npc.first-donkey-gate", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#FirstDonkeyQuestId", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "The first donkey interaction is recognised by a quest id and a parameter read on the acting peer.",
                "FirstDonkeyQuestId = \"go_to_talk_with_donkey_first_time\"",
                "IsQuestCurrent(FirstDonkeyQuestId)"),
            Repair("npc.first-cemetery-gate", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#FirstCemeteryQuestId", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "The cemetery tutorial hand-off is recognised by a quest id on the acting peer.",
                "private const string FirstCemeteryQuestId =",
                "\"go_to_graveyard_and_talk_with_skull\";",
                "IsQuestCurrent(FirstCemeteryQuestId)"),
            Repair("npc.grave-tools-gate", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#GraveToolsQuestId", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "Whether the grave-tools step was reached is read from local quest lists by id.",
                "private const string GraveToolsQuestId =",
                "\"take_tools_from_grave_chest\";",
                "IsQuestCurrent(GraveToolsQuestId)",
                "IsQuestSucced(GraveToolsQuestId)"),
            Repair("interaction.first-morgue-exit-gate", StoryRepairKind.HardcodedQuestTransition,
                OnlineInteraction + "#FirstMorgueExitQuest", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "The party morgue exit is allowed by a quest id read on the acting peer, and the party-aware " +
                "overhead check is opened for an inline one-second wall-clock window that no constant names.",
                "private const string FirstMorgueExitQuest =",
                "\"go_to_graveyard_and_talk_with_skull\";",
                "quests.IsQuestCurrent(FirstMorgueExitQuest)",
                "!quests.IsQuestSucced(FirstMorgueExitQuest)",
                "partyMorgueExitCheckUntil =",
                "Time.realtimeSinceStartup + 1f;"),
            Repair("intro.loaded-opening-fade-gate", StoryRepairKind.HardcodedQuestTransition,
                JoinerIntro + "#OpeningQuestId", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A joiner who loads a world saved before the opening scene finished holds one loading fade for " +
                "the host's opening scene. Whether that scene is still due is read by quest id from local quest " +
                "lists. A presentation checkpoint states it instead.",
                "private const string OpeningQuestId = \"start\";",
                "quests.IsQuestSucced(OpeningQuestId)"),

            // Catalogue-driven observer effects and personal grants.
            Repair("effects.reconcile-succeeded", StoryRepairKind.ReconciliationPass,
                SideEffects + "#ReconcileSucceededQuestEffects", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "Walks every succeeded quest and re-applies its catalogued success effects. An older name for the " +
                "same pass is kept as an alias that nothing calls.",
                "public static void ReconcileSucceededQuestEffects()",
                "public static void ReconcileSucceededQuestParameters()",
                "StoryCatalogRuntime.GetQuestIdsWithObserverSuccessEffects();"),
            Repair("effects.reconcile-current", StoryRepairKind.ReconciliationPass,
                SideEffects + "#ReconcileCurrentQuestEffects", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "Walks every current quest and re-applies its catalogued start effects.",
                "public static void ReconcileCurrentQuestEffects()",
                "StoryCatalogRuntime.GetQuestIdsWithObserverStartEffects();"),
            Repair("effects.succeeded-global-scripts", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplySucceededQuestGlobalScripts", StoryRepairReplacement.ScriptOperationReceipt,
                QuestLifecycle,
                "Runs catalogued global scripts for a succeeded quest, remembered per session only, so they run " +
                "again after every enable or rejoin.",
                "private static void ApplySucceededQuestGlobalScripts(string questId)",
                "!AppliedThisSession.Add(questId)",
                "StoryCatalogRuntime.GetObserverSuccessScripts(questId);"),
            Repair("effects.global-script-run", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#RunGlobalFlowScript", StoryRepairReplacement.ScriptOperationReceipt, QuestLifecycle,
                "Runs one native global script by name on a peer that did not run the quest's own success " +
                "script. Nothing records that it ran, which is why its caller remembers it per session only.",
                "private static void RunGlobalFlowScript(string scriptName)",
                "RunGlobalFlowScript(scripts[i]);"),
            Repair("effects.durable-effects", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplyDurableEffects", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Applies catalogued parameter repairs and minimums to a peer that did not run the native scripts. " +
                "Task milestones reach it through their own entry point, and a guard skips a repair whose " +
                "catalogued condition does not hold.",
                "private static void ApplyDurableEffects(",
                "internal static void ApplyTaskMilestoneDurableEffects(",
                "if (ShouldSkipRepair(repair))"),
            Repair("effects.body-capacity-minimum", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplyDurableEffects", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "One parameter key is special-cased inside the generic minimum loop because it is split between " +
                "campaign capacity and personal buffs.",
                "minimum.key == \"body_max\")",
                "PersonalBuffState.TryEnsureCampaignBodyCapacityMinimum("),
            Repair("effects.player-param-write", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#SetPlayerParam", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "The one place a catalogued parameter repair or minimum is written to the local character. It " +
                "takes a key only under the ownership the catalogue states for it and leaves a value that is " +
                "already there.",
                "private static bool SetPlayerParam(",
                "if (SetPlayerParam(player, repair.key, repair.value, repair.ownership))",
                "if (SetPlayerParam(player, minimum.key, minimum.value, minimum.ownership))"),
            Repair("effects.task-state-minimums", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplyTaskStateMinimums", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Raises NPC task states to catalogued minimums.",
                "private static int ApplyTaskStateMinimums("),
            Repair("effects.unlocks", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplyUnlocks", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Unlocks catalogued technologies, phrases and crafts on an observer.",
                "private static int ApplyUnlocks(",
                "changed += ApplyStoryCrafts(save, unlockedCrafts, completedOneTimeCrafts);"),
            Repair("effects.apply-new-succeeded", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#ApplyNewSucceededQuests", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Applies the catalogued success effects of every quest a merged snapshot newly reports as succeeded.",
                "public static void ApplyNewSucceededQuests("),
            Repair("grants.legacy-receipt-adoption", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#AdoptLegacyStoryGrantReceipts", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Converts older per-item grant markers into receipts so a personal grant is not repeated. It " +
                "walks succeeded quests and active task milestones and marks the character as adopted.",
                "public static int AdoptLegacyStoryGrantReceipts()",
                "StoryCatalogRuntime.LegacyReceiptAdoptionId,",
                "StoryCatalogRuntime.GetTaskMilestones();",
                "if (npc == null || !StoryCatalogRuntime.IsTaskMilestoneActive("),
            Hosted("grants.legacy-receipt-adoption.call.profile-install", StoryRepairKind.PersonalGrantReceipt,
                ProfileCharacter + "#ApplyPreparedStateToSavePlayer", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "A prepared character is run through the same legacy receipt adoption before it spawns.",
                "QuestSideEffectSync.AdoptLegacyStoryGrantReceipts(save, data, canMutate);"),
            Repair("grants.personal-reward-source", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#ReconcilePersonalRewardSourceContainer", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "A shared reward container is converted into per-character grants and marked with one of three " +
                "hand-kept states.",
                "PersonalRewardSourceConverted = 1f",
                "PersonalRewardSourceLegacyAmbiguous = 2f",
                "PersonalRewardSourceSanitized = 3f",
                "private static void ResolvePersonalRewardSourceContainer(",
                "private static int RemovePristineCatalogSeedItems(",
                "private static void ReconcilePersonalRewardSourceContainer(string questId)",
                "internal static void ReconcilePersonalRewardSourceAfterRemoteQuestState(",
                "internal static bool TryPreparePersonalRewardContainerForMove(",
                "!StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(",
                "StoryCatalogRuntime.GetPersonalRewardSource(questId);",
                "StoryCatalogRuntime.ConsumeExactUntouchedSeed,",
                "if (!CanDeliverPersonalRewardSource(questIds[i]))",
                "bool canDeliver = CanDeliverPersonalRewardSource(questId);"),
            Hosted("grants.personal-reward-source.call.remote-quest-end", StoryRepairKind.PersonalGrantReceipt,
                Quest + "#HandleQuestEnd", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "A remote quest end re-runs the reward container conversion on the receiving peer.",
                "QuestSideEffectSync.ReconcilePersonalRewardSourceAfterRemoteQuestState(questId);"),
            Repair("grants.cutscene-personal-item-recovery", StoryRepairKind.ReconciliationPass,
                SideEffects + "#ReconcileCompletedCutscenePersonalItemGrants", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Recovers catalogued cutscene rewards for late joiners and older profiles: a present item is " +
                "taken as the vanilla allocation, an absent one is delivered once and receipted.",
                "public static void ReconcileCompletedCutscenePersonalItemGrants()",
                "StoryCatalogRuntime.GetCutscenesWithPersonalItemGrants();"),

            // Delivery of personal items, the entry points that reach it, and the receipts that record it.
            Repair("grants.personal-item-delivery", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#ApplyPersonalItemGrants", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The one leaf that puts catalogued personal items into a character's inventory and receipts " +
                "them. Succeeded quests and task milestones reach it through the two entry points named here; " +
                "a quest with a reward container is handed to the starter delivery instead, and a delivered " +
                "tool is equipped into an empty slot.",
                "private static void ApplyPersonalItemGrants(",
                "private static void ApplySucceededQuestPersonalItemGrants(",
                "StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(",
                "ApplyClaimedStarterGrants(",
                "TryEquipPersonalGrant(player, grant.itemId);"),
            Repair("grants.task-milestone-ledger", StoryRepairKind.PersonalGrantReceipt,
                StoryGrantLedgerMilestones + "#CaptureMilestoneContext",
                StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "A live task milestone records to the campaign fence captured before delivery; the ledger " +
                "selects that retained binding and refuses a successor campaign.",
                "internal static StoryGrantCutsceneFence CaptureMilestoneContext()",
                "TryBind(out Binding bound)",
                "internal static void OnMilestoneReached(",
                "TryGetCapturedBinding(captured, out Binding bound)",
                "Record(bound, milestone.milestoneId,"),
            Repair("grants.task-milestone-personal-items", StoryRepairKind.PersonalGrantReceipt,
                SideEffectTaskMilestones + "#ApplyTaskMilestonePersonalItemGrants",
                StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "A live task milestone captures its campaign before native grant callbacks, delivers or records " +
                "personal receipts under the retained continuation, and records only against that captured " +
                "campaign binding.",
                "public static void ApplyTaskMilestonePersonalItemGrants(",
                "StoryGrantLedger.CaptureMilestoneContext()",
                "ApplyPersonalItemGrants(",
                "RecordPersonalItemGrantReceipts(",
                "private static bool IsMilestoneContinuationCurrent(Func<bool> isCurrent)",
                "StoryGrantLedger.OnMilestoneReached(milestone, ledgerContext);"),
            Repair("grants.personal-receipt-record", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#RecordPersonalItemGrantReceipts", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "On the peer whose native script already handed out the items, the catalogued receipts are " +
                "written without a delivery, so a later pass does not deliver a second copy.",
                "private static void RecordPersonalItemGrantReceipts(",
                "private static void RecordSucceededQuestPersonalItemGrantReceipts(",
                "data.SetParam(grant.receiptId, 1f);"),
            Repair("grants.cutscene-personal-items", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#ApplyRemoteCutscenePersonalItemGrants", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "A completed cutscene delivers its catalogued personal items: the initiating peer takes the " +
                "native allocation as delivered, an observer is given the items.",
                "public static void EnsureLocalCutscenePersonalItemGrantAllocation(",
                "public static void ApplyRemoteCutscenePersonalItemGrants(",
                "StoryCatalogRuntime.GetCutscenePersonalItemGrants(scriptName),"),
            Hosted("grants.cutscene-personal-items.call.remote-complete", StoryRepairKind.PersonalGrantReceipt,
                Cutscene + "#OnCutsceneCompleteReceived", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "A remote cutscene completion delivers the cutscene's personal items on the receiving peer.",
                "QuestSideEffectSync.ApplyRemoteCutscenePersonalItemGrants("),
            Hosted("grants.cutscene-personal-items.binding.local-completion", StoryRepairKind.PersonalGrantReceipt,
                Cutscene + "#CreateRemoteCutscenePresentationHooks", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Binds the local cutscene completion grant callback to the authoritative receipt allocator. The " +
                "controls-return dispatch is pinned in this file; its exact grant callers are listed separately.",
                "EnsureLocalPersonalItemGrantAllocation =",
                "EnsureLocalCutscenePersonalItemGrantAllocation,",
                "DispatchLocalPresentationRestored("),
            Repair("grants.cutscene-personal-items.dispatch.local-completion", StoryRepairKind.PersonalGrantReceipt,
                CutscenePresentation + "#DispatchLocalPresentationRestored", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Dispatches the exact actor-scoped completion callback and can reach the real local grant callers. " +
                "The callback binding and the two methods that allocate the personal grant are separately pinned.",
                "QueueOrInvokeLocalCompletionCallback(",
                "CompleteCoalescedLocalEngine(local, hooks);",
                "CompleteOrdinaryLocalFlowScript("),
            Hosted("grants.cutscene-personal-items.call.local-coalesced", StoryRepairKind.PersonalGrantReceipt,
                CutscenePresentation + "#CompleteCoalescedLocalEngine", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "The local engine coalesced with a remote mirror receipts its own native allocation through " +
                "the exact current actor/world grant callback before announcing completion.",
                "hooks.EnsureLocalPersonalItemGrantAllocation(",
                "grantConfirmed = true;"),
            Hosted("grants.cutscene-personal-items.call.local-complete", StoryRepairKind.PersonalGrantReceipt,
                CutscenePresentation + "#CompleteOrdinaryLocalFlowScript", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "An ordinary locally completed FlowScript receipts its native allocation through the exact " +
                "current actor/world grant callback before announcing completion.",
                "hooks.EnsureLocalPersonalItemGrantAllocation(",
                "grantConfirmed = true;"),
            Repair("grants.personal-receipt-install", StoryRepairKind.PersonalGrantReceipt,
                SideEffects + "#ApplyPersonalGrantReceipts", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Receipts are character parameters: a restored profile clears the catalogued receipt ids and " +
                "writes back the ones it stored.",
                "internal static bool ClearPersonalGrantReceipts(Item data, Func<bool> canMutate)",
                "internal static bool ApplyPersonalGrantReceipts(",
                "StoryCatalogRuntime.GetPersonalGrantReceiptIds();"),
            Hosted("grants.personal-receipt-install.call.profile-install", StoryRepairKind.PersonalGrantReceipt,
                ProfileCharacter + "#ApplyPreparedStateToSavePlayer", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "A prepared character has its receipts replaced by the stored set before it spawns.",
                "if (!QuestSideEffectSync.ClearPersonalGrantReceipts(data, canMutate)) return false;",
                "QuestSideEffectSync.ApplyPersonalGrantReceipts(data, personalGrantReceipts, canMutate)"),
            Hosted("grants.legacy-receipt-adoption.fresh-character", StoryRepairKind.PersonalGrantReceipt,
                ProfileManager + "#CreateFreshCharacter", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "A new character is marked as already adopted so legacy adoption never treats it as an older " +
                "profile.",
                "data.SetParam(StoryCatalogRuntime.LegacyReceiptAdoptionId, 1f);"),
            Repair("grants.starter-claim", StoryRepairKind.PersonalGrantReceipt,
                SideEffectStarterClaims + "#TryClaimPersonalRewardSource", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Taking an item from a catalogued reward container is turned into a claim kept on the taking " +
                "character, with one receipt per unit; the container keeps its set for every other player, and " +
                "the claim can deliver the quest's remaining personal grants.",
                "internal static bool TryClaimPersonalRewardSource(",
                "if (!StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(",
                "ApplySucceededQuestPersonalItemGrants(questId, true, TargetCurrent,",
                "ApplyPersonalItemGrants(grants,",
                "string receipt = StoryCatalogRuntime.GetStarterUnitReceiptId(grant, unit);"),
            Repair("grants.starter-claim.delivery", StoryRepairKind.PersonalGrantReceipt,
                SideEffectStarterClaims + "#DeliverClaimedStarterGrants", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Builds one event for every claimed unit before capacity-sensitive legacy delivery; the legacy " +
                "receipt adopts an item already delivered, and the campaign ledger remains owed units the " +
                "character could not receive.",
                "private static void ApplyClaimedStarterGrants(string questId, WorldGameObject player,",
                "private static void DeliverClaimedStarterGrants(string questId, WorldGameObject player,",
                "private static void TryEquipPersonalGrant(WorldGameObject player, string itemId)",
                "personal.SetParam(receipt, 1f);",
                "RecordStarterClaimLedger(questId, claimedUnitGrants,"),
            Repair("grants.starter-claim.ledger-dispatch", StoryRepairKind.PersonalGrantReceipt,
                SideEffectStarterLedger + "#RecordStarterClaimLedger", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Carries the live claim's captured actor, session, world and campaign context through the " +
                "partial-method seam to the ledger producer.",
                "static partial void RecordStarterClaimLedger(string questId,",
                "StoryGrantLedger.OnStarterClaimed(questId, grants,"),
            Repair("grants.starter-claim.ledger-producer", StoryRepairKind.PersonalGrantReceipt,
                StoryGrantLedger + "#OnStarterClaimed", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Appends every starter unit as a campaign event and delivers events owed to the local actor " +
                "under the captured host campaign fence; refused appends retry only under that same fence.",
                "internal static void OnStarterClaimed(string questId,",
                "Append(bound, declarations, captured);",
                "DeliverPass(bound);"),
            Repair("grants.starter-claim.capture-context", StoryRepairKind.PersonalGrantReceipt,
                StoryGrantLedger + "#CaptureStarterClaimContext", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Captures and revalidates the typed host actor, session, world and campaign before native " +
                "starter delivery; client and legacy claims retain their legacy path without rebinding.",
                "internal static StoryGrantCutsceneFence CaptureStarterClaimContext(",
                "TryResolveCurrentLocalWorldObject(",
                "TryCreateCurrentCutsceneFence(bound,",
                "TryGetCapturedBinding(fence, out Binding stillBound)"),
            Hosted("grants.shared-gerry.local-drop", StoryRepairKind.PersonalGrantReceipt,
                CombatSync + "#NotifyLocalDropCollected", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "A successful host-local Gerry shovel collection is recorded under the typed campaign " +
                "captured before network and drop-removal callbacks.",
                "StoryGrantLedger.CaptureSharedGerryShovelCollectionContext()",
                "TryRecordSharedProgressionCollectorReceipt(itemId);",
                "FinalizeDropRemoval(drop, removeFromDropsList: false);",
                "StoryGrantLedger.OnSharedGerryShovelCollected("),
            Hosted("grants.shared-gerry.remote-drop", StoryRepairKind.PersonalGrantReceipt,
                CombatSync + "#HandleDropCollect", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "The host records a remote Gerry shovel pickup only for the authenticated winning claimant " +
                "after settlement, using the campaign context captured before removal callbacks.",
                "TryCaptureCurrentDropCollectPeer(senderID,",
                "AdmitRemoteDropCollect(senderID, netId, itemId, value",
                "hostClaimState == DropCollectClaimState.HeldBySender",
                "StoryGrantLedger.CaptureSharedGerryShovelCollectionContext()",
                "string.Equals(itemId, SharedCemeteryShovelId, StringComparison.Ordinal)",
                "FinalizeDropRemoval(closest, removeFromDropsList: true);",
                "authenticatedRemoteCollectionSettled = bagAcquisitionSettled || hostArbiter &&",
                "IsRemoteDropCollectSettlementCurrent(",
                "if (authenticatedRemoteCollectionSettled &&",
                "sharedGerryCollectionContext != null)",
                "StoryGrantLedger.OnSharedGerryShovelCollected("),
            Repair("grants.shared-gerry.ledger-producer", StoryRepairKind.PersonalGrantReceipt,
                StoryGrantLedger + "#OnSharedGerryShovelCollected",
                StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Appends one deterministic campaign event for Gerry's shared progression tool under the " +
                "original host context, retaining the fence for refused-append retries.",
                "internal static void OnSharedGerryShovelCollected(",
                "Record(bound, SharedGerryShovelGrantPolicy.ProducerKey,",
                "Append(bound, declarations, captured);",
                "TryGetCapturedBinding(captured, out Binding bound)"),
            Repair("grants.shared-gerry.capture-context", StoryRepairKind.PersonalGrantReceipt,
                StoryGrantLedger + "#CaptureSharedGerryShovelCollectionContext",
                StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Captures the host actor, active session, loaded world and campaign before drop-removal " +
                "callbacks; clients and legacy saves have no typed context.",
                "internal static StoryGrantCutsceneFence CaptureSharedGerryShovelCollectionContext()",
                "TryResolveCurrentLocalWorldObject(",
                "handle.SteamId != bound.Actor",
                "TryCreateCurrentCutsceneFence(bound,",
                "TryGetCapturedBinding(fence, out Binding stillBound)"),
            Hosted("grants.starter-claim.call.host-chest-move", StoryRepairKind.PersonalGrantReceipt,
                InventoryHandlers + "#HandleChestMoveRequest", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The host's chest-move handler converts a reward container before a move; a member's starter " +
                "take is refused there, since each player takes their own set in their own game.",
                "QuestSideEffectSync.TryPreparePersonalRewardContainerForMove(",
                "each player takes their starter set in their own game"),
            Hosted("grants.starter-claim.call.local-chest-move", StoryRepairKind.PersonalGrantReceipt,
                InventoryProducers + "#TryBeginChestMove", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The acting player's chest move does the same conversion, or takes the starter set for their " +
                "own character in their own game.",
                "QuestSideEffectSync.TryPreparePersonalRewardContainerForMove(",
                "QuestSideEffectSync.TryClaimPersonalRewardSource("),

            // Story items, shared story tokens and craft supersession.
            Repair("items.reconcile-story-item-access", StoryRepairKind.ReconciliationPass,
                SideEffectStoryItems + "#ReconcileStoryItemAccess", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "At most once a second, re-applies story crafts, the personal grants of succeeded quests and " +
                "the shared story tokens of active task milestones; the host also clears consumed tokens from " +
                "the world every ten seconds. Both intervals are inline, named by no constant.",
                "internal static void ReconcileStoryItemAccess(bool force = false)",
                "nextStoryItemReconcileAt = now + 1f;",
                "int changedCrafts = ApplyStoryCrafts(campaign, null, null);",
                "foreach (string questId in StoryCatalogRuntime.GetQuestIdsWithObserverSuccessEffects())",
                "ApplySucceededQuestPersonalItemGrants(questId, true, grantCurrent);",
                "foreach (StoryCatalogTaskMilestone milestone in StoryCatalogRuntime.GetTaskMilestones())",
                "milestone.sharedStoryTokenGrants ??",
                "milestone.sharedStoryTokenConsumes ??",
                "if (npc == null || !StoryCatalogRuntime.IsTaskMilestoneActive(milestone,",
                "nextStoryTokenWorldCleanupAt = now + 10f;"),
            Repair("items.story-token.world-cleanup", StoryRepairKind.ReconciliationPass,
                SideEffectStoryItems + "#CleanupConsumedStoryTokens", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "On the host, a consumed story token is taken out of stored containers and its drops are " +
                "destroyed, one bounded sweep of the world at a time.",
                "private static void CleanupConsumedStoryTokens(Dictionary<string, int> states,",
                "CleanupConsumedStoryTokens(states, game, campaign, online, inventorySync,",
                "WorldMap.OnDropItemRemoved(resource);"),
            Repair("items.personal-reward-source-gates", StoryRepairKind.PersonalGrantReceipt,
                SideEffectStoryItems + "#CanDeliverPersonalRewardSource", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "Whether a reward source may deliver, and whether it is still unclaimed, is read from the " +
                "catalogue and the container on the peer that asks.",
                "StoryCatalogPersonalRewardSource source = StoryCatalogRuntime.GetPersonalRewardSource(questId);",
                "foreach (var grant in StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(questId))",
                "StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer("),
            Hosted("items.reconcile.call.inventory-tick", StoryRepairKind.ReconciliationPass,
                InventorySnapshotSend + "#Update", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Every inventory sync update runs the story item pass before it considers a snapshot.",
                "QuestSideEffectSync.ReconcileStoryItemAccess();"),
            Hosted("items.reconcile.call.blacksmith-open", StoryRepairKind.ReconciliationPass,
                StoryItemAccess + "#Prefix", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Opening one NPC forces the story item pass first, so the shared token is present when the " +
                "native item conditions are read. The NPC is recognised by a hardcoded object id.",
                "__instance?.obj_id != \"npc_blacksmith\"",
                "QuestSideEffectSync.ReconcileStoryItemAccess(force: true);"),
            Repair("crafts.apply-story-crafts", StoryRepairKind.CatalogObserverEffect,
                SideEffectCrafts + "#ApplyStoryCrafts", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Guards and runs the craft supersession pass for the local campaign projection.",
                "private static int ApplyStoryCrafts(GameSave save, string[] unlockedCrafts,",
                "!StoryCraftReconciliation.NeedsReconciliation(save, unlockedCrafts, completedOneTimeCrafts) ||",
                "return StoryCraftReconciliation.Apply(save, unlockedCrafts, completedOneTimeCrafts, Current);"),
            Repair("crafts.supersession", StoryRepairKind.CatalogObserverEffect,
                CraftReconciliation + "#Apply", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Unlocks crafts, marks one-time crafts complete and removes a craft the catalogue says another " +
                "one supersedes.",
                "internal static bool NeedsReconciliation(GameSave save, string[] grants, string[] finishes)",
                "internal static int Apply(GameSave save, string[] unlockedCrafts,",
                "var rules = StoryCatalogRuntime.GetCraftSupersessions();"),

            // The observer entry points and the catalogue accessors every catalogued repair is read through.
            Repair("effects.observer-entry.start", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#OnRemoteQuestStarted", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "A quest start, native or remote, applies the catalogued start effects on this peer.",
                "public static void OnLocalQuestStarted(string questId)",
                "public static void OnRemoteQuestStarted(string questId)",
                "private static void ApplyObserverStartEffects(string questId)",
                "StoryCatalogRuntime.GetObserverStartEffects(questId),"),
            Repair("effects.observer-entry.success", StoryRepairKind.CatalogObserverEffect,
                SideEffects + "#OnRemoteQuestSucceeded", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "A quest success, native or remote, applies the catalogued success effects, personal grants " +
                "and reward container conversion on this peer.",
                "public static void OnLocalQuestSucceeded(string questId)",
                "public static void OnRemoteQuestSucceeded(string questId)",
                "public static void ApplySucceededQuestParameterRepair(string questId)",
                "StoryCatalogRuntime.GetObserverSuccessEffects(questId),"),
            Hosted("effects.observer-entry.call.native-quest-start", StoryRepairKind.CatalogObserverEffect,
                QuestPatches + "#StartQuest_Postfix", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "The initiating peer applies the catalogued start effects after the native start.",
                ".OnLocalQuestStarted(quest.id);"),
            Hosted("effects.observer-entry.call.native-quest-end", StoryRepairKind.CatalogObserverEffect,
                QuestPatches + "#EndQuest_Postfix", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "The initiating peer applies the catalogued success effects after the native end.",
                ".OnLocalQuestSucceeded(q_to_end.definition.id);"),
            Hosted("effects.observer-entry.call.remote-quest-start", StoryRepairKind.CatalogObserverEffect,
                Quest + "#HandleQuestStart", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "A remote quest start is applied as durable state only when the catalogue says so, and then " +
                "runs the catalogued start effects.",
                "bool durableOnly = StoryCatalogRuntime.ShouldApplyRemoteQuestAsDurableStateOnly(questId);",
                "QuestSideEffectSync.OnRemoteQuestStarted(questId);"),
            Hosted("effects.observer-entry.call.remote-quest-end", StoryRepairKind.CatalogObserverEffect,
                Quest + "#HandleQuestEnd", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "A remote quest success runs the catalogued success effects on the receiving peer.",
                "QuestSideEffectSync.OnRemoteQuestSucceeded(questId);"),
            Repair("catalog.accessors.observer-effects", StoryRepairKind.CatalogObserverEffect,
                CatalogRuntime + "#GetObserverSuccessEffects", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "The accessors through which catalogued start and success effects are read. The two that had " +
                "no product caller were removed (decision 117).",
                "public static string[] GetObserverSuccessScripts(string questId)",
                "public static StoryCatalogObserverSuccess GetObserverStartEffects(",
                "public static StoryCatalogObserverSuccess GetObserverSuccessEffects(",
                "public static string[] GetQuestIdsWithObserverSuccessEffects()",
                "public static string[] GetQuestIdsWithObserverStartEffects()",
                "public static bool ShouldApplyRemoteQuestAsDurableStateOnly(string questId)"),
            Repair("catalog.accessors.task-milestones", StoryRepairKind.TaskMilestoneEffect,
                CatalogRuntime + "#GetTaskMilestones", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "The accessors through which catalogued task milestones are read.",
                "public static StoryCatalogTaskMilestone[] GetTaskMilestones()",
                "public static bool IsTaskMilestoneActive("),
            Repair("catalog.accessors.personal-grants", StoryRepairKind.PersonalGrantReceipt,
                CatalogRuntime + "#GetObserverSuccessPersonalItemGrants", StoryRepairReplacement.GrantLedger,
                QuestLifecycle,
                "The accessors and receipt names through which catalogued personal grants, reward sources and " +
                "receipts are read.",
                "public static StoryCatalogPersonalItemGrant[] GetObserverSuccessPersonalItemGrants(",
                "public static StoryCatalogPersonalItemGrant[] GetCutscenePersonalItemGrants(",
                "public static StoryCatalogCutscene[] GetCutscenesWithPersonalItemGrants()",
                "public static StoryCatalogPersonalRewardSource GetPersonalRewardSource(",
                "public static bool TryGetPersonalRewardSourceForContainer(",
                "public static string[] GetPersonalGrantReceiptIds()",
                "internal static string GetStarterUnitReceiptId(StoryCatalogPersonalItemGrant grant, int unit) =>",
                "internal const string ConsumeExactUntouchedSeed =",
                "internal const string LegacyReceiptAdoptionId ="),
            Repair("catalog.accessors.craft-supersessions", StoryRepairKind.CatalogObserverEffect,
                CatalogRuntime + "#GetCraftSupersessions", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "The accessor through which catalogued craft supersessions are read.",
                "internal static KeyValuePair<string, string>[] GetCraftSupersessions()"),

            // Task milestones and the passes that re-apply them.
            Repair("milestones.apply", StoryRepairKind.TaskMilestoneEffect,
                Quest + "#ApplyTaskMilestones", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Applies the catalogued effects of a task state as monotone minimums.",
                "internal static void ApplyTaskMilestones(",
                "QuestSideEffectSync.ApplyTaskMilestoneDurableEffects(milestone);",
                "StoryCatalogRuntime.GetTaskMilestones();",
                "!StoryCatalogRuntime.IsTaskMilestoneActive(milestone, state))",
                "QuestSideEffectSync.ApplyTaskMilestonePersonalItemGrants("),
            Repair("milestones.wgo-param-minimums", StoryRepairKind.TaskMilestoneEffect,
                Quest + "#ApplyTaskMilestones", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Raises world-object parameters to catalogued minimums when the object is loaded.",
                "milestone.wgoParamMinimums ??",
                "target.SetParam(minimum.key, minimum.value);"),
            Repair("milestones.reconcile-current", StoryRepairKind.ReconciliationPass,
                Quest + "#ReconcileCurrentTaskMilestones", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Walks every known task state and re-applies its milestone.",
                "internal static void ReconcileCurrentTaskMilestones()"),
            Hosted("milestones.call.native-task-state", StoryRepairKind.TaskMilestoneEffect,
                QuestPatches + "#SetTaskState_Prefix", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The initiating peer records personal receipts for a milestone before the native graph runs.",
                "GraveyardKeeperCoop.Multiplayer.QuestSync.ApplyTaskMilestones(",
                "recordPersonalReceiptsOnly: true);"),
            Hosted("reconcile.call.snapshot-send", StoryRepairKind.ReconciliationPass,
                QuestSnapshots + "#SendLocalSnapshot", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "Milestones are re-applied before each local snapshot is sent.",
                "ReconcileCurrentTaskMilestones();"),
            Repair("reconcile.call.snapshot-publish", StoryRepairKind.ReconciliationPass,
                QuestSnapshots + "#ReconcilePublishedQuestSnapshot", StoryRepairReplacement.CampaignRevisionOrdering,
                QuestMachine,
                "Start effects, newly succeeded quests, milestones and cutscene grants are re-applied after a " +
                "merged snapshot is published.",
                "QuestSideEffectSync.ReconcileCurrentQuestEffects();",
                "QuestSideEffectSync.ApplyNewSucceededQuests(previousSucceeded, native.Succeeded);",
                "ReconcileCurrentTaskMilestones();",
                "QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants();"),
            Hosted("reconcile.call.session-enable", StoryRepairKind.ReconciliationPass,
                Quest + "#OnPeriodicSyncEnabled", StoryRepairReplacement.QuestTransitionCommit, QuestMachine,
                "Every enable of quest sync adopts legacy receipts on the host and runs all four passes. This is " +
                "the site that re-runs the per-session global scripts after each enable or rejoin.",
                "QuestSideEffectSync.AdoptLegacyStoryGrantReceipts();",
                "QuestSideEffectSync.ReconcileCurrentQuestEffects();",
                "QuestSideEffectSync.ReconcileSucceededQuestEffects();",
                "ReconcileCurrentTaskMilestones();",
                "QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants();"),
            Hosted("reconcile.call.cutscene-session-tick", StoryRepairKind.ReconciliationPass,
                Cutscene + "#TickRemoteCutsceneSession", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "Both effect passes run when a remote cutscene session ends.",
                "QuestSideEffectSync.ReconcileCurrentQuestEffects();",
                "QuestSideEffectSync.ReconcileSucceededQuestEffects();"),
            Hosted("reconcile.call.profile-restore", StoryRepairKind.ReconciliationPass,
                ProfileRestore + "#ApplyAfterFreshPlayerReadyCore", StoryRepairReplacement.QuestTransitionCommit,
                QuestMachine,
                "A restored personal profile runs all four passes so personal state catches up with the campaign.",
                "QuestSideEffectSync.ReconcileCurrentQuestEffects,",
                "QuestSideEffectSync.ReconcileSucceededQuestEffects,",
                "QuestSync.ReconcileCurrentTaskMilestones,",
                "QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants,"),

            // Merge policies.
            Repair("merge.task-states", StoryRepairKind.MergePolicy,
                Quest + "#TryMergeTaskStates", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "Task states from two peers merge by rank, so the higher state wins whoever was first.",
                "private static bool TryMergeTaskStates("),
            Hosted("merge.task-states.call.full-snapshot", StoryRepairKind.MergePolicy,
                QuestSnapshots + "#ApplyFullSnapshot", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "A full snapshot from the host is merged into the local task states by the same rank rule.",
                "if (!TryMergeTaskStates(preparedNpcs, previousTasks)) return QuestBaselineApplyResult.Rejected;"),
            Repair("merge.terminal-quest-states", StoryRepairKind.MergePolicy,
                Quest + "#MergeTerminalQuestStates", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "Succeeded and failed lists from two peers are unioned, with success winning a conflict.",
                "private static void MergeTerminalQuestStates("),
            Hosted("merge.task-state-rank-regression", StoryRepairKind.MergePolicy,
                Quest + "#HandleTaskState", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "A remote task state lower than the local one is dropped and the local milestone re-applied.",
                "if (GetTaskStateRank(current) > GetTaskStateRank(state))",
                "Ignored regressive TaskState"),
            Hosted("merge.quest-end-success-wins", StoryRepairKind.MergePolicy,
                Quest + "#HandleQuestEnd", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "A remote failure of a quest that already succeeded locally is dropped.",
                "if (!succeeded && alreadySucceeded)",
                "success already wins locally"),
            Repair("merge.convergence-snapshot-interval", StoryRepairKind.ReconciliationPass,
                Quest + "#SyncIntervalSeconds", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "A full snapshot every ten seconds is the only cross-origin convergence there is.",
                "protected override float SyncIntervalSeconds => 10f;"),

            // Story repairs outside the quest lists: the tutorial Bishop, lost intro events, stalled routes.
            Repair("bishop.schedule-repair.departure", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#RepairDeparture", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "When online timing lets the first-burial Bishop miss his nightly departure, the host walks him " +
                "to his stock point by hand and fires the native events itself. A recorded script operation for " +
                "the tutorial arrival makes the departure part of that operation.",
                "private static IEnumerator RepairDeparture(",
                "RepairDeparture(bishop, bishop.unique_id, generation));",
                "bishop.GetComponent<CutsceneNpcPathRecovery>();",
                "\"gykmp_tutorial_bishop_departure_at\";"),
            Repair("bishop.schedule-repair.legacy-adoption", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#TryAdoptLegacyTutorialBishop", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "A Bishop left standing by an older save is recognised by position and parameters and marked for " +
                "the same repair.",
                "bishop = TryAdoptLegacyTutorialBishop(now);",
                "\"gykmp_tutorial_bishop_departure_pending\";",
                "private const float LegacyFinishRadius = 160f;"),
            Repair("bishop.schedule-repair.driver", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#Tick", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "Every frame on the host the driver looks for a marked or legacy Bishop, keeps the persisted " +
                "departure time current and queues the departure repair when its game time has passed. It is " +
                "a method of the repair class, so it is counted like the repair, not hosted.",
                "private static void Tick()",
                "\"[BishopScheduleRepair] MainGame.Update driver active\");",
                "private const float ScheduledRepairFraction = 0.88f;"),
            Repair("bishop.schedule-repair.entry.frame-update", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#MainGame_Update_Postfix", StoryRepairReplacement.ScriptOperationReceipt,
                StoryCoverage,
                "The patch on the game's frame update through which the driver runs. It is bound by attribute, " +
                "so nothing in source calls it.",
                "private static void MainGame_Update_Postfix()",
                "Tick();"),
            Repair("bishop.schedule-repair.entry.going-home-event", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#WorldGameObject_FireEvent_Prefix", StoryRepairReplacement.ScriptOperationReceipt,
                StoryCoverage,
                "The patch on every fired world-object event that offers the native going-home event to the " +
                "repair. It is bound by attribute, so nothing in source calls it.",
                "private static void WorldGameObject_FireEvent_Prefix(",
                "ObserveVanillaGoingHome(__instance);"),
            Repair("bishop.schedule-repair.going-home-observer", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#ObserveVanillaGoingHome", StoryRepairReplacement.ScriptOperationReceipt,
                StoryCoverage,
                "When the native schedule does send the tutorial Bishop home, the persisted marker is armed and " +
                "made due at once, so the repair checks that the native walk finishes.",
                "private static void ObserveVanillaGoingHome(",
                "bishop.SetParam(DepartureAtParam, now);"),
            Repair("bishop.schedule-repair.arrival-normalisation", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#NormalizeMissedTutorialArrival", StoryRepairReplacement.ScriptOperationReceipt,
                StoryCoverage,
                "A Bishop who stands at the graveyard without having arrived there by the game's own " +
                "bookkeeping is given the missing arrival by hand: the native arrival call and two of his " +
                "parameters, without replaying the intro event.",
                "private static bool NormalizeMissedTutorialArrival(",
                "bishop.OnCameToGDPoint(finish);",
                "bishop.SetParam(BishopInGraveyardParam, 1f);"),
            Repair("bishop.schedule-repair.stock-fallback", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#PlaceAtStock", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "The last resort of the departure repair: the Bishop is moved to his stock point, three of his " +
                "parameters are written and the native arrival is called by hand.",
                "private static bool PlaceAtStock(WorldGameObject bishop)",
                "completed = PlaceAtStock(bishop);",
                "bishop.transform.position = stock.transform.position;"),
            Repair("bishop.schedule-repair.arrival-observer", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#ObserveGdPointArrival", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "Every arrival at a named point is offered to the repair, which arms its persistent marker on the " +
                "tutorial arrival and reports the arrival at stock.",
                "internal static bool ObserveGdPointArrival("),
            Repair("bishop.schedule-repair.stock-confirmation", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#ConfirmStockPlacement", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "Reaching stock clears the persisted marker, which is how the repair knows it is done.",
                "internal static void ConfirmStockPlacement(",
                "private static void ClearPersistentMarker("),
            Repair("bishop.schedule-repair.route-predicate", StoryRepairKind.ReconciliationPass,
                BishopRepair + "#IsRepairDepartureRoute", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "Tells the path-failure handler that a failed route belongs to the repair, so it is replaced by a " +
                "direct walk.",
                "internal static bool IsRepairDepartureRoute("),
            Hosted("bishop.schedule-repair.call.local-arrival", StoryRepairKind.ReconciliationPass,
                SpawnPatches + "#OnCameToGDPoint_Postfix", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "The native arrival hook offers each arrival to the Bishop repair and broadcasts the stock " +
                "placement it reports.",
                "BishopScheduleRepairPatches.ObserveGdPointArrival(",
                "BishopScheduleRepairPatches.ConfirmStockPlacement("),
            Hosted("bishop.schedule-repair.call.remote-placement", StoryRepairKind.ReconciliationPass,
                Spawn + "#ApplyFlowPlacement", StoryRepairReplacement.ScriptOperationReceipt, StoryCoverage,
                "A placement received from another peer reaches the guarded native placement policy, which " +
                "offers the target to the Bishop repair with its original operation-current predicate.",
                "return SpawnSyncNativeTargetPolicy.ApplyFlowPlacement(",
                ".ObserveGdPointArrival,",
                ".ConfirmStockPlacement,",
                "operationCurrent);"),
            Hosted("path-failure.call.native-path-failed", StoryRepairKind.ReconciliationPass,
                PathFailure + "#Prefix", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The native path-failure callback is replaced for three story routes: the donkey leaving the " +
                "cemetery, the Bishop repair route and an enrolled cutscene actor.",
                "BishopScheduleRepairPatches.IsRepairDepartureRoute(",
                "recovery = wgo.gameObject.AddComponent<DonkeyExitRecovery>();",
                "private const float MaxCutsceneRecoveryDistance = 768f;",
                "private const float MaxBishopDepartureRecoveryDistance = 4096f;"),
            Repair("path-failure.cutscene-recovery.begin", StoryRepairKind.ReconciliationPass,
                PathFailure + "#TryBeginCutsceneRecovery", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "Starts the direct walk that finishes a failed cutscene or repair route and then calls the native " +
                "completion.",
                "private static bool TryBeginCutsceneRecovery("),
            Repair("path-failure.cutscene-recovery.component", StoryRepairKind.ReconciliationPass,
                PathFailure + "#CutsceneNpcPathRecovery", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The component that walks the actor straight to its target and gives up after a fixed time. Its " +
                "type name is counted, so a new place that attaches it is seen.",
                "internal sealed class CutsceneNpcPathRecovery",
                "private const float MaximumRecoverySeconds = 8f;"),
            Repair("path-failure.donkey-exit-recovery", StoryRepairKind.ReconciliationPass,
                PathFailure + "#DonkeyExitRecovery", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "When the donkey's first cemetery exit stalls, the component shows a straight walk-off for a " +
                "fixed time and then places the donkey at the intended target. Its type name is counted.",
                "internal sealed class DonkeyExitRecovery",
                "private const float VisibleWalkSeconds = 12f;"),
            Repair("cutscene.observed-route.recover-failed", StoryRepairKind.ReconciliationPass,
                ObservedMovement + "#RecoverFailedRoute", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "An observed cutscene actor whose route failed is retried with a growing delay instead of being " +
                "reported to the peer that owns the scene.",
                "lease.RecoverFailedRoute();",
                "retryAt = Time.realtimeSinceStartup + Mathf.Min(8f, failures * 2f);"),
            Repair("cutscene.observed-route.dispatch-recovery", StoryRepairKind.ReconciliationPass,
                ObservedMovement + "#DispatchRecovery", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The queued retry of an observed route is issued on the next physics step.",
                "lease.DispatchRecovery();"),
            Repair("cutscene.speed-floor-restore", StoryRepairKind.ReconciliationPass,
                CinematicState + "#RestoreLocalPlayerSpeedFloor", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "After a cinematic ends, a local character left with a speed below walking pace is put back to " +
                "the default by hand.",
                "private static void RestoreLocalPlayerSpeedFloor()",
                "if (currentSpeed > 1.25f)"),
            Repair("gerry.dig-up.ensure-gerry-visible", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#EnsureGerryVisible", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "An observer of the dig-up scene creates or reveals Gerry at his final point by hand.",
                "private static void EnsureGerryVisible(Vector3 worldPos, string reason = \"out-of-scope progression\")"),
            Repair("gerry.dig-up.ensure-donkey-visible", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#EnsureDonkeyVisibleForGerryDigUp", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "The same observer reveals the donkey that the scene leaves behind.",
                "private static void EnsureDonkeyVisibleForGerryDigUp(string reason)"),
            Repair("gerry.dig-up.speed-restore", StoryRepairKind.HardcodedQuestTransition,
                Cutscene + "#RestoreGerryDigUpPlayerSpeedIfNeeded", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "The player speed stored before the dig-up scene is put back when the scene ends or its wait " +
                "limit passes.",
                "private static void RestoreGerryDigUpPlayerSpeedIfNeeded(string reason)"),
            Repair("npc.intro-event.first-donkey", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#EnsureFirstDonkeyIntroEvent", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "While the first donkey quest is current and the character has not met the donkey, a lost " +
                "one-shot intro event is put back before the interaction runs.",
                "private static void EnsureFirstDonkeyIntroEvent(",
                "EnsureFirstDonkeyIntroEvent(__instance, \"local interaction\");"),
            Repair("npc.intro-event.first-cemetery-tutorial", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#EnsureFirstCemeteryTutorialEvent", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "The same repair for the first cemetery tutorial event.",
                "private static void EnsureFirstCemeteryTutorialEvent("),
            Repair("npc.intro-event.first-bishop", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#EnsureFirstBishopIntroEvent", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "The same repair for the Bishop's first intro event.",
                "private static void EnsureFirstBishopIntroEvent("),
            Repair("npc.intro-event.krezvold-letter", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#EnsureKrezvoldLetterIntroEvent", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "Decided by two NPC task states and one NPC parameter rather than a quest id, so the quest-id " +
                "gate does not see it: Krezvold's letter intro event is put back when Horadric's letter task is " +
                "visible.",
                "private static void EnsureKrezvoldLetterIntroEvent(",
                "horadric.GetQuestState(HoradricLetterTaskId) !=",
                "\"Krezvold letter intro\","),
            Repair("npc.intro-event.horadric-after-slime", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#EnsureHoradricAfterSlimeEvent", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "Also keyed by NPC task states: Horadric's after-slime event is put back when a lost transient " +
                "event would leave his task incomplete.",
                "private static void EnsureHoradricAfterSlimeEvent("),
            Repair("npc.intro-event.restore-first", StoryRepairKind.HardcodedQuestTransition,
                NpcInteraction + "#RestoreInteractionEventFirst", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "The shared delivery of the intro-event repairs: it moves or inserts the event at the head of the " +
                "NPC's list and broadcasts the changed list.",
                "private static void RestoreInteractionEventFirst(",
                "npc.custom_interaction_events.Insert(0, eventName);",
                "SpawnSync.Instance?.NotifyInteractionEventsChanged(npc);"),
            Repair("items.story-token.reconcile", StoryRepairKind.PersonalGrantReceipt,
                TokenInventory + "#TryReconcile", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Normalises how many of one catalogued story token a character holds: one while it is still " +
                "needed, none after it was consumed.",
                "internal static bool TryReconcile(Item root, string tokenId, bool retainOne,"),
            Repair("items.story-token.reconcile.call", StoryRepairKind.PersonalGrantReceipt,
                SideEffectStoryItems + "#ReconcileStoryItemAccess", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "The story item pass calls the token normaliser for the local character and for each stored " +
                "container.",
                "if (!StoryTokenInventory.TryReconcile(personal, token.Key, !consumed,",
                "if (!StoryTokenInventory.TryReconcile(data, token.Key, false,"),
            Hosted("grant.first-burial-certificate.call.local-drop-created", StoryRepairKind.PersonalGrantReceipt,
                Combat + "#NotifyLocalDropCreated", StoryRepairReplacement.GrantLedger, QuestLifecycle,
                "Every drop a peer creates is offered to the certificate tagging before it is broadcast.",
                "FirstBurialCertificateDrop.MarkCreated(drop.res);"),
            Hosted("path-failure.call.actors-moving", StoryRepairKind.ReconciliationPass,
                NpcVisual + "#AreLocalCutsceneActorsMoving", StoryRepairReplacement.PresentationCheckpoint,
                StoryCoverage,
                "An actor under a route recovery counts as still moving, so the scene waits for the recovery to end.",
                "actor.GetComponent<Patches.CutsceneNpcPathRecovery>();",
                "if (actor.GetComponent<Patches.DonkeyExitRecovery>()?.IsActive == true)"),
            Hosted("path-failure.call.schedule-walk-recovery-check", StoryRepairKind.ReconciliationPass,
                SpawnScheduleWalks + "#IsRouteTakenOver", StoryRepairReplacement.PresentationCheckpoint,
                StoryCoverage,
                "The host's schedule walk check only reads whether a route recovery runs for an NPC, so a walk " +
                "the recovery is finishing is not ended early. It starts, stops and restores nothing.",
                "npc.GetComponent<Patches.CutsceneNpcPathRecovery>();",
                "npc.GetComponent<Patches.DonkeyExitRecovery>();"),
            // Wait limits and retry budgets.
            Failover("retry.bishop.missing-route", StoryRepairKind.RetryPacing, BishopRepair,
                "MissingRouteRetrySeconds", "2f", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The Bishop repair asks for its route again after this long without one."),
            Failover("timeout.bishop.route-stall", StoryRepairKind.TimeoutFailover, BishopRepair,
                "RouteStallSeconds", "6f", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "A Bishop repair route that has not moved for this long is treated as failed."),
            Failover("timeout.bishop.departure", StoryRepairKind.TimeoutFailover, BishopRepair,
                "DepartureTimeoutSeconds", "42f", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The Bishop repair gives up waiting for the walk to stock after this long and places him there."),
            Failover("timeout.bishop.readiness", StoryRepairKind.TimeoutFailover, BishopRepair,
                "ReadinessTimeoutSeconds", "120f", StoryRepairReplacement.PresentationCheckpoint, StoryCoverage,
                "The Bishop repair gives up waiting for a world it may change after this long."),
            Failover("timeout.cutscene.deferred", StoryRepairKind.TimeoutFailover, Cutscene,
                "DEFERRED_CUTSCENE_TIMEOUT", "90f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A deferred remote cutscene is abandoned after this long."),
            Failover("timeout.cutscene.completed-deferred-ttl", StoryRepairKind.TimeoutFailover, Cutscene,
                "COMPLETED_DEFERRED_CUTSCENE_TTL", "180f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "A completed deferred cutscene is remembered this long to recognise a repeat."),
            Failover("timeout.cutscene.local-synced-ttl", StoryRepairKind.TimeoutFailover, Cutscene,
                "LOCAL_SYNCED_CUTSCENE_TTL", "180f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A locally synchronised cutscene is remembered this long to recognise a repeat."),
            Failover("timeout.cutscene.remote-session", StoryRepairKind.TimeoutFailover, Cutscene,
                "REMOTE_CUTSCENE_SESSION_TIMEOUT", "180f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "A remote cutscene session with no completion is ended after this long."),
            Failover("timeout.cutscene.retained-presentation", StoryRepairKind.TimeoutFailover,
                "Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs",
                "RemotePresentationSessionTimeoutSeconds", "180f",
                StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A retained remote presentation is detached after this long without a matching completion."),
            Failover("timeout.cutscene.visual-tail", StoryRepairKind.TimeoutFailover,
                "Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs",
                "RemotePresentationTailTimeoutSeconds", "12f",
                StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A completed remote visual tail is released after this short lifetime."),
            Failover("timeout.cutscene.fast-forward-step", StoryRepairKind.TimeoutFailover, Cutscene,
                "DEFERRED_FAST_FORWARD_STEP_TIMEOUT", "2f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "One fast-forward step of a deferred cutscene is given up after this long."),
            Failover("timeout.cutscene.cinematic-candidate-ttl", StoryRepairKind.TimeoutFailover, Cutscene,
                "CINEMATIC_CANDIDATE_TTL", "15f", StoryRepairReplacement.ScriptOperationReceipt, QuestLifecycle,
                "A script launch is attributed to a cinematic by a time window instead of an operation."),
            Failover("timeout.cutscene.local-actor-completion", StoryRepairKind.TimeoutFailover, Cutscene,
                "LOCAL_ACTOR_COMPLETION_MAX_WAIT_SECONDS", "12f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "The local actor's completion is forced after this long."),
            Failover("retry.cutscene.remote-engine-completion.count", StoryRepairKind.RetryPacing, CutscenePresentation,
                "MAX_REMOTE_ENGINE_COMPLETION_RETRIES", "8", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "Retry budget for completing a remote engine cutscene."),
            Failover("retry.cutscene.remote-engine-completion.spacing", StoryRepairKind.RetryPacing, CutscenePresentation,
                "REMOTE_ENGINE_COMPLETION_RETRY_SECONDS", "2f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "Spacing of those retries."),
            Failover("retry.cutscene.local-completion-callback.count", StoryRepairKind.RetryPacing, CutscenePresentation,
                "MAX_LOCAL_COMPLETION_CALLBACK_RETRIES", "8", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "Retry budget for the local completion callback."),
            Failover("retry.cutscene.local-completion-callback.spacing", StoryRepairKind.RetryPacing, CutscenePresentation,
                "LOCAL_COMPLETION_CALLBACK_RETRY_SECONDS", "2f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "Spacing of those retries."),
            Failover("retry.cutscene.late-join-camera.window", StoryRepairKind.RetryPacing,
                "Patches/Online/Progression/CutsceneSyncPatches.ObserverCamera.cs",
                "LateJoinCameraRetrySeconds", "10f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "A player who joins a running remote scene re-applies the sender's camera target for this long, " +
                "and takes the camera back once if the join's own teleport reset it."),
            Failover("retry.cutscene.late-join-camera.spacing", StoryRepairKind.RetryPacing,
                "Patches/Online/Progression/CutsceneSyncPatches.ObserverCamera.cs",
                "LateJoinCameraRetryInterval", "0.5f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "Spacing of those camera re-applications."),
            Failover("timeout.cutscene.gerry-dig-up-speed", StoryRepairKind.TimeoutFailover, Cutscene,
                "GERRY_DIG_UP_CUTSCENE_SPEED_TIMEOUT", "90f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "The dig-up cutscene's walk-speed override is dropped after this long."),
            Failover("retry.npc.approved-donkey-startup", StoryRepairKind.RetryPacing, NpcInteraction,
                "ApprovedDonkeyStartupRetrySeconds", "0.5f", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "Spacing of retries for starting an approved donkey interaction."),
            Failover("timeout.npc.pending-interaction", StoryRepairKind.TimeoutFailover, NpcInteraction,
                "PendingNpcInteractionTimeout", "20f", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "A pending remote NPC interaction is abandoned after this long."),
            Failover("timeout.npc.fast-forward-step", StoryRepairKind.TimeoutFailover, NpcInteraction,
                "DeferredFastForwardStepTimeout", "2f", StoryRepairReplacement.PresentationCheckpoint,
                QuestLifecycle,
                "One fast-forward step of a deferred NPC interaction is given up after this long."),
            Failover("timeout.npc.client-donkey-request", StoryRepairKind.TimeoutFailover, NpcInteraction,
                "ClientDonkeyRequestTimeout", "8f", StoryRepairReplacement.HostCommandResult, QuestMachine,
                "A client's donkey request with no answer is dropped after this long."),
            Failover("timeout.npc.animation-window", StoryRepairKind.TimeoutFailover, NpcInteraction,
                "NpcAnimationWindowTimeout", "120f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "An NPC animation window is closed after this long."),
            Failover("timeout.npc.completion-max-wait", StoryRepairKind.TimeoutFailover, NpcInteraction,
                "CompletionMaxWaitSeconds", "20f", StoryRepairReplacement.PresentationCheckpoint, QuestLifecycle,
                "Completion of an observed NPC interaction is forced after this long."),
            Failover("timeout.dialogue.pending-remote-choice", StoryRepairKind.TimeoutFailover, Dialogue,
                "PendingRemoteChoiceCandidateTimeout", "30f", StoryRepairReplacement.HostCommandResult,
                QuestLifecycle,
                "A remote dialogue choice that finds no local dialogue is dropped after this long."),
            Failover("retry.quest.snapshot-queue", StoryRepairKind.RetryPacing, QuestSnapshots,
                "SnapshotQueueRetrySeconds", "1f", StoryRepairReplacement.CampaignRevisionOrdering, QuestMachine,
                "Spacing of retries when a quest snapshot cannot be queued."),

            // Limits in the watched progression scope that are not quest-specific. They have rows because the
            // gate watches whole directories: leaving them out would mean an exception list beside the table.
            Failover("retry.presentation-skip.request", StoryRepairKind.RetryPacing, SkipArbiter,
                "RequestRetryIntervalSeconds", "0.5f", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "Spacing of repeated skip requests, owned by the skip arbiter (the intro handler no longer has one)."),
            Failover("timeout.presentation-skip.owner", StoryRepairKind.TimeoutFailover, SkipArbiter,
                "OwnerTimeoutSeconds", "1.5f", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "The skip arbiter releases an owner that is silent this long."),
            Failover("timeout.presentation-skip.client-owner-stale", StoryRepairKind.TimeoutFailover, SkipArbiter,
                "ClientOwnerStaleSeconds", "3f", StoryRepairReplacement.HostCommandResult, QuestLifecycle,
                "A client stops honouring a skip owner whose release from the host never comes."),
            Failover("retry.body-capacity.revision-reissue", StoryRepairKind.RetryPacing, BodyCapacityFlow,
                "MaxRevisionReissues", "3", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "Budget of reissues for a campaign body-capacity flow request. Not quest-specific."),
            Failover("retry.tech.snapshot", StoryRepairKind.RetryPacing, TechSnapshots,
                "SnapshotRetrySeconds", "1f", StoryRepairReplacement.CampaignRevisionOrdering, GameplayCoverage,
                "Spacing of retries when a technology snapshot cannot be sent. Not quest-specific."),
            Failover("retry.tech.fishing-recipe", StoryRepairKind.RetryPacing, TechFishingRecipes,
                "FishingRecipeRetrySeconds", "2f", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "Spacing of retries for a pending fishing recipe unlock. Not quest-specific."),
            Failover("retry.achievement-relay.recipient", StoryRepairKind.RetryPacing,
                "Multiplayer/Progression/AchievementRelayPolicy.cs", "RetrySeconds", "1f",
                StoryRepairReplacement.TransportAcceptedSend, GameplayCoverage,
                "Spacing between retries of a new host achievement for one recipient frozen at the earning event. " +
                "A later joiner is never added; the retry ends when that exact admitted-peer send is accepted."),
            Repair("tech.fishing-recipe.reconcile-known", StoryRepairKind.ReconciliationPass,
                TechFishingRecipes + "#ReconcileKnownFishingRecipes", StoryRepairReplacement.CampaignRevisionOrdering,
                GameplayCoverage,
                "On the host, once per save state, re-adds the missing home and tavern recipe pair of each known " +
                "fish that the canonical list lost. A pair in locked_crafts stays locked. Names only: no " +
                "inventory, loot, XP or achievement is read or granted.",
                "private void ReconcileKnownFishingRecipes()",
                "if (target.Save.locked_crafts.Contains(craftId) ||",
                "foreach (string craftId in missing) crafts.Add(craftId);"),
            Failover("retry.dungeon.snapshot", StoryRepairKind.RetryPacing, Dungeon,
                "RetryIntervalSeconds", "1f", StoryRepairReplacement.CampaignRevisionOrdering, GameplayCoverage,
                "Spacing of retries when a dungeon snapshot cannot be sent. Not quest-specific."),
            Failover("timeout.dungeon-entry.request", StoryRepairKind.TimeoutFailover, DungeonEntry,
                "RequestTimeoutSeconds", "10.0", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "A guest's entry request with no answer from the host is given up after this long. Not quest-specific."),
            Failover("timeout.dungeon-entry.preparation", StoryRepairKind.TimeoutFailover, DungeonEntry,
                "PreparationTimeoutSeconds", "15.0", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "An approved guest that does not reach its floor is given up after this long. Not quest-specific."),
            Failover("timeout.dungeon-entry.entered", StoryRepairKind.TimeoutFailover, DungeonEntry,
                "EnteredTimeoutSeconds", "30.0", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "The host releases an approved entry that is never confirmed as entered after this long. Not quest-specific."),
            Failover("retry.dungeon-entry.occupancy", StoryRepairKind.RetryPacing, DungeonEntryRuntime,
                "HostRetryIntervalSeconds", "1.0", StoryRepairReplacement.CampaignRevisionOrdering, GameplayCoverage,
                "Spacing of the host's occupancy resend while a change is unsent. Not quest-specific."),
            Failover("retry.dungeon-entry.death-leave", StoryRepairKind.RetryPacing, DungeonEntryRuntime,
                "DeathLeaveRetryIntervalSeconds", "0.25", StoryRepairReplacement.TransportAcceptedSend, GameplayCoverage,
                "Retains one guest death-leave tuple (lobby, epoch, actor, attempt, floor) and retries it on its " +
                "captured transport every 0.25 seconds. It ends when that transport admits the exact send, a newer " +
                "current-host occupancy snapshot proves the actor absent, or the binding, transport or session " +
                "changes. The saved floor row waits behind an admitted leave."),
            Failover("retry.body-capacity.flow-request", StoryRepairKind.RetryPacing, BodyCapacityFlow,
                "RetryIntervalFrames", "30", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "Frames between repeats of a campaign body-capacity flow request. Not quest-specific."),
            Failover("timeout.profile.apply-poll", StoryRepairKind.TimeoutFailover, ProfileRuntimeState,
                "ApplyPollTimeoutSeconds", "120f", StoryRepairReplacement.HostCommandResult, GameplayCoverage,
                "Profile application gives up waiting for the fresh player after this long. Not quest-specific; " +
                "listed because the profile manager calls the repair passes and is therefore watched."),

            // Player-parameter keys that happen to equal quest ids.
            Namesake("namesake.npc.grave-tools-player-param", NpcInteraction + "#GraveToolsPlayerParam",
                "A player-parameter key spelled like the quest it belongs to.",
                "private const string GraveToolsPlayerParam =",
                "\"take_tools_from_grave_chest\";"),
            Namesake("namesake.ownership.campaign-parameter-keys",
                OwnershipPolicy + "#KnownCampaignGameResParameterKeys",
                "Campaign player-parameter keys; five are spelled like quest ids.",
                "\"dig_graved_skull\",",
                "\"go_to_mortuary_after_skull\",",
                "\"go_to_talk_with_donkey_first_time\",",
                "\"goto_tavern\",",
                "\"take_tools_from_grave_chest\","),
            Namesake("namesake.ownership.audited-save-parameter-keys",
                OwnershipPolicy + "#AuditedDownloadedSaveGameResParameterKeys",
                "The audited save-file spelling of the same five parameter keys.",
                "\"dig_graved_skull\",",
                "\"go_to_mortuary_after_skull\",",
                "\"go_to_talk_with_donkey_first_time\",",
                "\"goto_tavern\",",
                "\"take_tools_from_grave_chest\","),
            Namesake("namesake.ownership.campaign-value-domains",
                OwnershipPolicy + "#CreateKnownCampaignValueDomains",
                "The value-domain table for the same five parameter keys.",
                "\"dig_graved_skull\",",
                "\"go_to_mortuary_after_skull\",",
                "\"go_to_talk_with_donkey_first_time\",",
                "\"goto_tavern\",",
                "\"take_tools_from_grave_chest\",")
        };

        /// <summary>Ordered by file, then quest id (ordinal), so a diff of this table reads as a diff of the source.</summary>
        private static readonly StoryRepairQuestLiteral[] QuestLiteralTable =
        {
            new StoryRepairQuestLiteral(OwnershipPolicy, "dig_graved_skull", 3),
            new StoryRepairQuestLiteral(OwnershipPolicy, "go_to_mortuary_after_skull", 3),
            new StoryRepairQuestLiteral(OwnershipPolicy, "go_to_talk_with_donkey_first_time", 3),
            new StoryRepairQuestLiteral(OwnershipPolicy, "goto_tavern", 3),
            new StoryRepairQuestLiteral(OwnershipPolicy, "take_tools_from_grave_chest", 3),
            new StoryRepairQuestLiteral(CertificateDrop, "skull_talk_after_burial", 2),
            new StoryRepairQuestLiteral(RewardTransitions, "ghost_come_after_1st_burial", 1),
            new StoryRepairQuestLiteral(RewardTransitions, "skull_talk_after_burial", 1),
            new StoryRepairQuestLiteral(Cutscene, "dig_graved_skull", 1),
            new StoryRepairQuestLiteral(Cutscene, "ghost_come_after_1st_burial", 1),
            new StoryRepairQuestLiteral(Cutscene, "go_to_talk_with_donkey_first_time", 1),
            new StoryRepairQuestLiteral(JoinerIntro, "start", 1),
            new StoryRepairQuestLiteral(NpcInteraction, "go_to_graveyard_and_talk_with_skull", 1),
            new StoryRepairQuestLiteral(NpcInteraction, "go_to_talk_with_donkey_first_time", 1),
            new StoryRepairQuestLiteral(NpcInteraction, "take_tools_from_grave_chest", 2),
            new StoryRepairQuestLiteral(OnlineInteraction, "go_to_graveyard_and_talk_with_skull", 1)
        };

        /// <summary>
        /// Every constant whose value is exactly one catalogued quest id,
        /// with the references to it per file, its declaration included. A
        /// constant is written with the class that declares it. One of them
        /// is the player-parameter namesake, which is counted like the rest
        /// so the table cannot be used to tell a quest id from a namesake by
        /// omission. Ordered by file, then constant (ordinal).
        /// </summary>
        private static readonly StoryRepairQuestConstant[] QuestConstantTable =
        {
            new StoryRepairQuestConstant(Cutscene, "CutsceneSyncPatches.DONKEY_FIRST_QUEST_ID",
                "go_to_talk_with_donkey_first_time", 3),
            new StoryRepairQuestConstant(Cutscene, "CutsceneSyncPatches.FIRST_BURIAL_FOLLOWUP_QUEST",
                "ghost_come_after_1st_burial", 2),
            new StoryRepairQuestConstant(Cutscene, "CutsceneSyncPatches.GERRY_DIG_QUEST_ID",
                "dig_graved_skull", 2),
            new StoryRepairQuestConstant(JoinerIntro, "IntroSyncPatch.OpeningQuestId", "start", 2),
            new StoryRepairQuestConstant(NpcInteraction, "NpcInteractionSyncPatches.FirstCemeteryQuestId",
                "go_to_graveyard_and_talk_with_skull", 2),
            new StoryRepairQuestConstant(NpcInteraction, "NpcInteractionSyncPatches.FirstDonkeyQuestId",
                "go_to_talk_with_donkey_first_time", 2),
            new StoryRepairQuestConstant(NpcInteraction, "NpcInteractionSyncPatches.GraveToolsPlayerParam",
                "take_tools_from_grave_chest", 3),
            new StoryRepairQuestConstant(NpcInteraction, "NpcInteractionSyncPatches.GraveToolsQuestId",
                "take_tools_from_grave_chest", 3),
            new StoryRepairQuestConstant(OnlineInteraction, "OnlineInteractionPatches.FirstMorgueExitQuest",
                "go_to_graveyard_and_talk_with_skull", 3)
        };

        /// <summary>
        /// Every code reference to a listed pass, per file, the declaration
        /// included. Ordered by file, then pass (ordinal).
        /// </summary>
        private static readonly StoryRepairPassReference[] PassReferenceTable =
        {
            new StoryRepairPassReference(Combat, "CaptureSharedGerryShovelCollectionContext", 2),
            new StoryRepairPassReference(Combat, "MarkCreated", 1),
            new StoryRepairPassReference(Combat, "OnSharedGerryShovelCollected", 2),
            new StoryRepairPassReference(InventoryHandlers, "TryPreparePersonalRewardContainerForMove", 1),
            new StoryRepairPassReference(InventoryProducers, "TryClaimPersonalRewardSource", 1),
            new StoryRepairPassReference(InventoryProducers, "TryPreparePersonalRewardContainerForMove", 1),
            new StoryRepairPassReference(InventorySnapshotSend, "ReconcileStoryItemAccess", 1),
            new StoryRepairPassReference(TokenInventory, "StoryTokenInventory.TryReconcile", 1),
            new StoryRepairPassReference(ProfileCharacter, "AdoptLegacyStoryGrantReceipts", 1),
            new StoryRepairPassReference(ProfileCharacter, "ApplyPersonalGrantReceipts", 1),
            new StoryRepairPassReference(ProfileCharacter, "ClearPersonalGrantReceipts", 1),
            new StoryRepairPassReference(ProfileRestore, "ReconcileCompletedCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(ProfileRestore, "ReconcileCurrentQuestEffects", 1),
            new StoryRepairPassReference(ProfileRestore, "ReconcileCurrentTaskMilestones", 1),
            new StoryRepairPassReference(ProfileRestore, "ReconcileSucceededQuestEffects", 1),
            new StoryRepairPassReference(ProfileManager, "LegacyReceiptAdoptionId", 1),
            new StoryRepairPassReference(ObservedMovement, "DispatchRecovery", 2),
            new StoryRepairPassReference(ObservedMovement, "RecoverFailedRoute", 2),
            new StoryRepairPassReference(CertificateDrop, "IsUnfinishedTutorial", 3),
            new StoryRepairPassReference(CertificateDrop, "MarkCreated", 1),
            new StoryRepairPassReference(RewardTransitions, "TryGetTransition", 2),
            new StoryRepairPassReference(SideEffectCrafts, "ApplyStoryCrafts", 1),
            new StoryRepairPassReference(SideEffectCrafts, "NeedsReconciliation", 1),
            new StoryRepairPassReference(SideEffectCrafts, "StoryCraftReconciliation.Apply", 1),
            new StoryRepairPassReference(SideEffectStarterClaims, "ApplyClaimedStarterGrants", 1),
            new StoryRepairPassReference(SideEffectStarterClaims, "ApplyPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectStarterClaims, "ApplySucceededQuestPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectStarterClaims, "DeliverClaimedStarterGrants", 2),
            new StoryRepairPassReference(SideEffectStarterClaims, "GetStarterUnitReceiptId", 2),
            new StoryRepairPassReference(SideEffectStarterClaims, "RecordStarterClaimLedger", 2),
            new StoryRepairPassReference(SideEffectStarterClaims, "TryClaimPersonalRewardSource", 3),
            new StoryRepairPassReference(SideEffectStarterClaims, "TryEquipPersonalGrant", 2),
            new StoryRepairPassReference(SideEffectStarterClaims, "TryGetPersonalRewardSourceForContainer", 3),
            new StoryRepairPassReference(SideEffectStarterLedger, "RecordStarterClaimLedger", 1),
            new StoryRepairPassReference(SideEffectStarterLedger, "StoryGrantLedger.OnStarterClaimed", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "ApplyStoryCrafts", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "ApplySucceededQuestPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "CanDeliverPersonalRewardSource", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "CleanupConsumedStoryTokens", 2),
            new StoryRepairPassReference(SideEffectStoryItems, "GetObserverSuccessPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "GetPersonalRewardSource", 2),
            new StoryRepairPassReference(SideEffectStoryItems, "GetQuestIdsWithObserverSuccessEffects", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "GetTaskMilestones", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "IsTaskMilestoneActive", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "ReconcileStoryItemAccess", 1),
            new StoryRepairPassReference(SideEffectStoryItems, "StoryTokenInventory.TryReconcile", 2),
            new StoryRepairPassReference(SideEffectStoryItems, "TryGetPersonalRewardSourceForContainer", 1),
            new StoryRepairPassReference(SideEffectTaskMilestones, "ApplyPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectTaskMilestones, "ApplyTaskMilestonePersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffectTaskMilestones, "CaptureMilestoneContext", 1),
            new StoryRepairPassReference(SideEffectTaskMilestones, "IsMilestoneContinuationCurrent", 3),
            new StoryRepairPassReference(SideEffectTaskMilestones, "OnMilestoneReached", 1),
            new StoryRepairPassReference(SideEffectTaskMilestones, "RecordPersonalItemGrantReceipts", 1),
            new StoryRepairPassReference(SideEffects, "AdoptLegacyStoryGrantReceipts", 3),
            new StoryRepairPassReference(SideEffects, "ApplyClaimedStarterGrants", 1),
            new StoryRepairPassReference(SideEffects, "ApplyDurableEffects", 6),
            new StoryRepairPassReference(SideEffects, "ApplyNewSucceededQuests", 1),
            new StoryRepairPassReference(SideEffects, "ApplyObserverStartEffects", 4),
            new StoryRepairPassReference(SideEffects, "ApplyPersonalGrantReceipts", 1),
            new StoryRepairPassReference(SideEffects, "ApplyPersonalItemGrants", 6),
            new StoryRepairPassReference(SideEffects, "ApplyRemoteCutscenePersonalItemGrants", 3),
            new StoryRepairPassReference(SideEffects, "ApplyStoryCrafts", 1),
            new StoryRepairPassReference(SideEffects, "ApplySucceededQuestGlobalScripts", 3),
            new StoryRepairPassReference(SideEffects, "ApplySucceededQuestParameterRepair", 4),
            new StoryRepairPassReference(SideEffects, "ApplySucceededQuestPersonalItemGrants", 4),
            new StoryRepairPassReference(SideEffects, "ApplyTaskMilestoneDurableEffects", 1),
            new StoryRepairPassReference(SideEffects, "ApplyTaskStateMinimums", 2),
            new StoryRepairPassReference(SideEffects, "ApplyUnlocks", 2),
            new StoryRepairPassReference(SideEffects, "CanDeliverPersonalRewardSource", 2),
            new StoryRepairPassReference(SideEffects, "ClearPersonalGrantReceipts", 1),
            new StoryRepairPassReference(SideEffects, "ConsumeExactUntouchedSeed", 1),
            new StoryRepairPassReference(SideEffects, "EnsureLocalCutscenePersonalItemGrantAllocation", 1),
            new StoryRepairPassReference(SideEffects, "GetCutscenePersonalItemGrants", 2),
            new StoryRepairPassReference(SideEffects, "GetCutscenesWithPersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffects, "GetObserverStartEffects", 1),
            new StoryRepairPassReference(SideEffects, "GetObserverSuccessEffects", 1),
            new StoryRepairPassReference(SideEffects, "GetObserverSuccessPersonalItemGrants", 5),
            new StoryRepairPassReference(SideEffects, "GetObserverSuccessScripts", 1),
            new StoryRepairPassReference(SideEffects, "GetPersonalGrantReceiptIds", 2),
            new StoryRepairPassReference(SideEffects, "GetPersonalRewardSource", 5),
            new StoryRepairPassReference(SideEffects, "GetQuestIdsWithObserverStartEffects", 1),
            new StoryRepairPassReference(SideEffects, "GetQuestIdsWithObserverSuccessEffects", 2),
            new StoryRepairPassReference(SideEffects, "GetTaskMilestones", 1),
            new StoryRepairPassReference(SideEffects, "IsTaskMilestoneActive", 1),
            new StoryRepairPassReference(SideEffects, "LegacyReceiptAdoptionId", 2),
            new StoryRepairPassReference(SideEffects, "OnLocalQuestStarted", 1),
            new StoryRepairPassReference(SideEffects, "OnLocalQuestSucceeded", 1),
            new StoryRepairPassReference(SideEffects, "OnRemoteQuestStarted", 1),
            new StoryRepairPassReference(SideEffects, "OnRemoteQuestSucceeded", 2),
            new StoryRepairPassReference(SideEffects, "QuestSideEffectSync.SetPlayerParam", 3),
            new StoryRepairPassReference(SideEffects, "ReconcileCompletedCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(SideEffects, "ReconcileCurrentQuestEffects", 1),
            new StoryRepairPassReference(SideEffects, "ReconcilePersonalRewardSourceAfterRemoteQuestState", 1),
            new StoryRepairPassReference(SideEffects, "ReconcilePersonalRewardSourceContainer", 5),
            new StoryRepairPassReference(SideEffects, "ReconcileSucceededQuestEffects", 2),
            new StoryRepairPassReference(SideEffects, "ReconcileSucceededQuestParameters", 1),
            new StoryRepairPassReference(SideEffects, "RecordPersonalItemGrantReceipts", 2),
            new StoryRepairPassReference(SideEffects, "RecordSucceededQuestPersonalItemGrantReceipts", 2),
            new StoryRepairPassReference(SideEffects, "RemovePristineCatalogSeedItems", 2),
            new StoryRepairPassReference(SideEffects, "ResolvePersonalRewardSourceContainer", 2),
            new StoryRepairPassReference(SideEffects, "RunGlobalFlowScript", 2),
            new StoryRepairPassReference(SideEffects, "ShouldSkipRepair", 3),
            new StoryRepairPassReference(SideEffects, "TryEquipPersonalGrant", 1),
            new StoryRepairPassReference(SideEffects, "TryGetPersonalRewardSourceForContainer", 1),
            new StoryRepairPassReference(SideEffects, "TryPreparePersonalRewardContainerForMove", 1),
            new StoryRepairPassReference(QuestSnapshots, "ApplyNewSucceededQuests", 1),
            new StoryRepairPassReference(QuestSnapshots, "ReconcileCompletedCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(QuestSnapshots, "ReconcileCurrentQuestEffects", 1),
            new StoryRepairPassReference(QuestSnapshots, "ReconcileCurrentTaskMilestones", 2),
            new StoryRepairPassReference(QuestSnapshots, "ReconcilePublishedQuestSnapshot", 2),
            new StoryRepairPassReference(QuestSnapshots, "TryMergeTaskStates", 1),
            new StoryRepairPassReference(Quest, "AdoptLegacyStoryGrantReceipts", 1),
            new StoryRepairPassReference(Quest, "ApplyTaskMilestoneDurableEffects", 1),
            new StoryRepairPassReference(Quest, "ApplyTaskMilestonePersonalItemGrants", 1),
            new StoryRepairPassReference(Quest, "ApplyTaskMilestones", 4),
            new StoryRepairPassReference(Quest, "GetTaskMilestones", 3),
            new StoryRepairPassReference(Quest, "IsTaskMilestoneActive", 1),
            new StoryRepairPassReference(Quest, "MarkRemoteFirstBurialCutsceneHandoff", 1),
            new StoryRepairPassReference(Quest, "MergeTerminalQuestStates", 2),
            new StoryRepairPassReference(Quest, "OnRemoteQuestStarted", 2),
            new StoryRepairPassReference(Quest, "OnRemoteQuestSucceeded", 1),
            new StoryRepairPassReference(Quest, "ReconcileCompletedCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(Quest, "ReconcileCurrentQuestEffects", 1),
            new StoryRepairPassReference(Quest, "ReconcileCurrentTaskMilestones", 2),
            new StoryRepairPassReference(Quest, "ReconcilePersonalRewardSourceAfterRemoteQuestState", 1),
            new StoryRepairPassReference(Quest, "ReconcileSucceededQuestEffects", 1),
            new StoryRepairPassReference(Quest, "ShouldApplyRemoteQuestAsDurableStateOnly", 2),
            new StoryRepairPassReference(Quest, "TryMergeTaskStates", 1),
            new StoryRepairPassReference(CatalogRuntime, "ConsumeExactUntouchedSeed", 2),
            new StoryRepairPassReference(CatalogRuntime, "GetCraftSupersessions", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetCutscenesWithPersonalItemGrants", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetObserverStartEffects", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetObserverSuccessEffects", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetObserverSuccessPersonalItemGrants", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetObserverSuccessScripts", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetPersonalGrantReceiptIds", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetPersonalRewardSource", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetQuestIdsWithObserverStartEffects", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetQuestIdsWithObserverSuccessEffects", 1),
            new StoryRepairPassReference(CatalogRuntime, "GetStarterUnitReceiptId", 2),
            new StoryRepairPassReference(CatalogRuntime, "GetTaskMilestones", 1),
            new StoryRepairPassReference(CatalogRuntime, "IsTaskMilestoneActive", 2),
            new StoryRepairPassReference(CatalogRuntime, "LegacyReceiptAdoptionId", 2),
            new StoryRepairPassReference(CatalogRuntime, "ShouldApplyRemoteQuestAsDurableStateOnly", 1),
            new StoryRepairPassReference(CatalogRuntime, "TryGetPersonalRewardSourceForContainer", 1),
            new StoryRepairPassReference(CraftReconciliation, "GetCraftSupersessions", 2),
            new StoryRepairPassReference(CraftReconciliation, "NeedsReconciliation", 1),
            new StoryRepairPassReference(CraftReconciliation, "StoryCraftReconciliation.Apply", 1),
            new StoryRepairPassReference(StoryGrantLedgerMilestones, "CaptureMilestoneContext", 1),
            new StoryRepairPassReference(StoryGrantLedgerMilestones, "OnMilestoneReached", 1),
            new StoryRepairPassReference(StoryGrantLedger, "CaptureSharedGerryShovelCollectionContext", 1),
            new StoryRepairPassReference(StoryGrantLedger, "CaptureStarterClaimContext", 1),
            new StoryRepairPassReference(StoryGrantLedger, "OnSharedGerryShovelCollected", 1),
            new StoryRepairPassReference(StoryGrantLedger, "StoryGrantLedger.OnStarterClaimed", 1),
            new StoryRepairPassReference(TechFishingRecipes, "ReconcileKnownFishingRecipes", 2),
            new StoryRepairPassReference(NpcVisual, "CutsceneNpcPathRecovery", 2),
            new StoryRepairPassReference(NpcVisual, "DonkeyExitRecovery", 1),
            new StoryRepairPassReference(SpawnScheduleWalks, "CutsceneNpcPathRecovery", 2),
            new StoryRepairPassReference(SpawnScheduleWalks, "DonkeyExitRecovery", 2),
            new StoryRepairPassReference(Spawn, "ConfirmStockPlacement", 1),
            new StoryRepairPassReference(Spawn, "ObserveGdPointArrival", 1),
            new StoryRepairPassReference(PathFailure, "CutsceneNpcPathRecovery", 5),
            new StoryRepairPassReference(PathFailure, "DonkeyExitRecovery", 4),
            new StoryRepairPassReference(PathFailure, "IsRepairDepartureRoute", 1),
            new StoryRepairPassReference(PathFailure, "TryBeginCutsceneRecovery", 3),
            new StoryRepairPassReference(CutscenePresentation, "DispatchLocalPresentationRestored", 2),
            new StoryRepairPassReference(Cutscene, "ApplyGerryDigUpDonkeyProgression", 2),
            new StoryRepairPassReference(Cutscene, "ApplyGerryDigUpProgression", 3),
            new StoryRepairPassReference(Cutscene, "ApplyRemoteCutscenePersonalItemGrants", 1),
            new StoryRepairPassReference(Cutscene, "ApplyRemoteYorickCompletionState", 2),
            new StoryRepairPassReference(Cutscene, "DispatchLocalPresentationRestored", 2),
            new StoryRepairPassReference(Cutscene, "EnsureDonkeyVisibleForGerryDigUp", 2),
            new StoryRepairPassReference(Cutscene, "EnsureGerryVisible", 3),
            new StoryRepairPassReference(Cutscene, "EnsureLocalCutscenePersonalItemGrantAllocation", 1),
            new StoryRepairPassReference(Cutscene, "MarkQuestSucceededWithoutScripts", 2),
            new StoryRepairPassReference(Cutscene, "MarkRemoteFirstBurialCutsceneHandoff", 1),
            new StoryRepairPassReference(Cutscene, "ReconcileCurrentQuestEffects", 1),
            new StoryRepairPassReference(Cutscene, "ReconcileSucceededQuestEffects", 1),
            new StoryRepairPassReference(Cutscene, "RestoreGerryDigUpPlayerSpeedIfNeeded", 2),
            new StoryRepairPassReference(Cutscene, "StartQuestIfNeeded", 2),
            new StoryRepairPassReference(CinematicState, "RestoreLocalPlayerSpeedFloor", 2),
            new StoryRepairPassReference(QuestPatches, "ApplyTaskMilestones", 1),
            new StoryRepairPassReference(QuestPatches, "OnLocalQuestStarted", 1),
            new StoryRepairPassReference(QuestPatches, "OnLocalQuestSucceeded", 1),
            new StoryRepairPassReference(StoryItemAccess, "ReconcileStoryItemAccess", 1),
            new StoryRepairPassReference(BishopRepair, "BishopScheduleRepairPatches.MainGame_Update_Postfix", 1),
            new StoryRepairPassReference(BishopRepair, "BishopScheduleRepairPatches.Tick", 2),
            new StoryRepairPassReference(BishopRepair,
                "BishopScheduleRepairPatches.WorldGameObject_FireEvent_Prefix", 1),
            new StoryRepairPassReference(BishopRepair, "ClearPersistentMarker", 2),
            new StoryRepairPassReference(BishopRepair, "ConfirmStockPlacement", 7),
            new StoryRepairPassReference(BishopRepair, "CutsceneNpcPathRecovery", 8),
            new StoryRepairPassReference(BishopRepair, "IsRepairDepartureRoute", 1),
            new StoryRepairPassReference(BishopRepair, "NormalizeMissedTutorialArrival", 5),
            new StoryRepairPassReference(BishopRepair, "ObserveGdPointArrival", 1),
            new StoryRepairPassReference(BishopRepair, "ObserveVanillaGoingHome", 2),
            new StoryRepairPassReference(BishopRepair, "PlaceAtStock", 2),
            new StoryRepairPassReference(BishopRepair, "RepairDeparture", 2),
            new StoryRepairPassReference(BishopRepair, "TryAdoptLegacyTutorialBishop", 2),
            new StoryRepairPassReference(NpcInteraction, "EnsureFirstBishopIntroEvent", 2),
            new StoryRepairPassReference(NpcInteraction, "EnsureFirstCemeteryTutorialEvent", 2),
            new StoryRepairPassReference(NpcInteraction, "EnsureFirstDonkeyIntroEvent", 3),
            new StoryRepairPassReference(NpcInteraction, "EnsureHoradricAfterSlimeEvent", 2),
            new StoryRepairPassReference(NpcInteraction, "EnsureKrezvoldLetterIntroEvent", 2),
            new StoryRepairPassReference(NpcInteraction, "RestoreInteractionEventFirst", 3),
            new StoryRepairPassReference(SpawnPatches, "ConfirmStockPlacement", 1),
            new StoryRepairPassReference(SpawnPatches, "ObserveGdPointArrival", 1)
        };

        /// <summary>
        /// Measured from <c>StoryCatalog/**/*.json</c>. Record counts are
        /// records; <c>policy.personalRewardSource</c> is the number of quests
        /// that carry that object; every other figure is the summed length of
        /// one array field across the records that carry it. Ordered by field
        /// (ordinal).
        /// </summary>
        private static readonly StoryRepairCatalogVolume[] CatalogVolumeTable =
        {
            new StoryRepairCatalogVolume("achievement-definitions.with-observer-effects", 0),
            new StoryRepairCatalogVolume("craftSupersessions", 1),
            new StoryRepairCatalogVolume("cutscenes", 625),
            new StoryRepairCatalogVolume("cutscenes.personalGrantPrerequisiteQuestIds", 1),
            new StoryRepairCatalogVolume("cutscenes.personalItemGrants", 1),
            new StoryRepairCatalogVolume("files", 38),
            new StoryRepairCatalogVolume("observerStart.blacklistedPhrases", 1),
            new StoryRepairCatalogVolume("observerStart.completedOneTimeCrafts", 1),
            new StoryRepairCatalogVolume("observerStart.globalScripts", 0),
            new StoryRepairCatalogVolume("observerStart.personalItemGrants", 0),
            new StoryRepairCatalogVolume("observerStart.playerParamMinimums", 5),
            new StoryRepairCatalogVolume("observerStart.playerParamRepairs", 21),
            new StoryRepairCatalogVolume("observerStart.taskStateMinimums", 7),
            new StoryRepairCatalogVolume("observerStart.unlockedCrafts", 4),
            new StoryRepairCatalogVolume("observerStart.unlockedPhrases", 2),
            new StoryRepairCatalogVolume("observerStart.unlockedTechs", 4),
            new StoryRepairCatalogVolume("observerSuccess.blacklistedPhrases", 0),
            new StoryRepairCatalogVolume("observerSuccess.completedOneTimeCrafts", 2),
            new StoryRepairCatalogVolume("observerSuccess.globalScripts", 1),
            new StoryRepairCatalogVolume("observerSuccess.personalItemGrants", 7),
            new StoryRepairCatalogVolume("observerSuccess.playerParamMinimums", 8),
            new StoryRepairCatalogVolume("observerSuccess.playerParamRepairs", 42),
            new StoryRepairCatalogVolume("observerSuccess.taskStateMinimums", 6),
            new StoryRepairCatalogVolume("observerSuccess.unlockedCrafts", 3),
            new StoryRepairCatalogVolume("observerSuccess.unlockedPhrases", 1),
            new StoryRepairCatalogVolume("observerSuccess.unlockedTechs", 5),
            new StoryRepairCatalogVolume("policy.personalRewardSource", 1),
            new StoryRepairCatalogVolume("quest-definitions.with-observer-effects", 27),
            new StoryRepairCatalogVolume("records", 88),
            new StoryRepairCatalogVolume("records.achievement-definitions", 56),
            new StoryRepairCatalogVolume("records.quest-definitions", 32),
            new StoryRepairCatalogVolume("taskMilestones", 662),
            new StoryRepairCatalogVolume("taskMilestones.activeStates", 688),
            new StoryRepairCatalogVolume("taskMilestones.blacklistedPhrases", 1710),
            new StoryRepairCatalogVolume("taskMilestones.completedOneTimeCrafts", 174),
            new StoryRepairCatalogVolume("taskMilestones.personalItemGrants", 11),
            new StoryRepairCatalogVolume("taskMilestones.playerParamMinimums", 980),
            new StoryRepairCatalogVolume("taskMilestones.playerParamRepairs", 72),
            new StoryRepairCatalogVolume("taskMilestones.sharedStoryTokenConsumes", 1),
            new StoryRepairCatalogVolume("taskMilestones.sharedStoryTokenGrants", 1),
            new StoryRepairCatalogVolume("taskMilestones.taskStateMinimums", 1353),
            new StoryRepairCatalogVolume("taskMilestones.unlockedCrafts", 1580),
            new StoryRepairCatalogVolume("taskMilestones.unlockedPhrases", 881),
            new StoryRepairCatalogVolume("taskMilestones.unlockedTechs", 461),
            new StoryRepairCatalogVolume("taskMilestones.wgoParamMinimums", 68)
        };

        /// <summary>Every reviewed repair, failover and namesake.</summary>
        internal static readonly IReadOnlyList<StoryRepairRow> Rows = Array.AsReadOnly(Table);

        /// <summary>Every quest id that appears as a whole string literal in source, per file.</summary>
        internal static readonly IReadOnlyList<StoryRepairQuestLiteral> QuestLiterals =
            Array.AsReadOnly(QuestLiteralTable);

        /// <summary>Every constant that holds a catalogued quest id, with its references per file.</summary>
        internal static readonly IReadOnlyList<StoryRepairQuestConstant> QuestConstants =
            Array.AsReadOnly(QuestConstantTable);

        /// <summary>The measured size of the catalogued repair surface.</summary>
        internal static readonly IReadOnlyList<StoryRepairCatalogVolume> CatalogVolumes =
            Array.AsReadOnly(CatalogVolumeTable);

        /// <summary>The directories and class stems the failover gate watches.</summary>
        internal static readonly IReadOnlyList<string> WatchedScopes = Array.AsReadOnly(WatchedScopeTable);

        /// <summary>The repair passes whose references are counted.</summary>
        internal static readonly IReadOnlyList<string> Passes = Array.AsReadOnly(PassTable);

        /// <summary>Every code reference to a listed pass, per file.</summary>
        internal static readonly IReadOnlyList<StoryRepairPassReference> PassReferences =
            Array.AsReadOnly(PassReferenceTable);

        /// <summary>The repair classes whose entry points the surface rules read, as class stems.</summary>
        internal static readonly IReadOnlyList<string> SurfaceClasses = Array.AsReadOnly(SurfaceClassTable);

        /// <summary>Members the surface rules find that are not repair passes, each with its reason.</summary>
        internal static readonly IReadOnlyList<StoryRepairExclusion> Exclusions =
            Array.AsReadOnly(ExclusionTable);

        /// <summary>Libraries whose found members are excused and described in words, not named.</summary>
        internal static readonly IReadOnlyList<StoryRepairLibraryExclusion> LibraryExclusions =
            Array.AsReadOnly(LibraryExclusionTable);

        /// <summary>The roadmap items a row may name.</summary>
        internal static readonly IReadOnlyList<string> BacklogIds = Array.AsReadOnly(BacklogTable);

        /// <summary>The name fragments the name rule reads in every source file.</summary>
        internal static readonly IReadOnlyList<string> RepairNameFragments = Array.AsReadOnly(PassNameFragments);

        /// <summary>The further name fragments the name rule reads in the watched scope only.</summary>
        internal static readonly IReadOnlyList<string> WatchedRepairNameFragments =
            Array.AsReadOnly(WatchedPassNameFragments);

        /// <summary>Finds a row by id. An unknown or empty id is refused and leaves <paramref name="row"/> null.</summary>
        internal static bool TryGet(string id, out StoryRepairRow row)
        {
            row = null;
            if (string.IsNullOrEmpty(id))
                return false;
            for (int i = 0; i < Table.Length; i++)
            {
                if (string.Equals(Table[i].Id, id, StringComparison.Ordinal))
                {
                    row = Table[i];
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The rows that are still open work. Namesake rows are never in this
        /// list: counting them would inflate the burn-down with entries that
        /// can never be closed.
        /// </summary>
        internal static IReadOnlyList<StoryRepairRow> FindOpen()
        {
            var open = new List<StoryRepairRow>();
            for (int i = 0; i < Table.Length; i++)
            {
                if (Table[i].Status == StoryRepairStatus.Open)
                    open.Add(Table[i]);
            }

            return open.AsReadOnly();
        }

        /// <summary>Number of rows of one kind. An undeclared kind counts zero.</summary>
        internal static int Count(StoryRepairKind kind)
        {
            int count = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                if (Table[i].Kind == kind)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Whether a declared name marks a wait limit or a retry budget. The
        /// rule lives here, next to the rows, so the declaration states what
        /// the failover gate looks for.
        /// </summary>
        internal static bool IsFailoverConstantName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            for (int i = 0; i < FailoverNameFragments.Length; i++)
            {
                if (name.IndexOf(FailoverNameFragments[i], StringComparison.Ordinal) >= 0)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether the failover gate looks at a source file: it lies below a
        /// watched directory, or it is a watched class's own file or one of
        /// its partials. A longer class name that merely starts with a stem
        /// does not match.
        /// </summary>
        internal static bool IsWatchedFile(string file)
        {
            return IsWatchedFile(file, WatchedScopeTable);
        }

        /// <summary>
        /// Whether a name says it repairs, wherever it is declared. The rule
        /// lives here, next to the pass list, so the declaration states what
        /// the surface gate looks for in every source file.
        /// </summary>
        internal static bool IsRepairPassName(string name)
        {
            return HoldsFragment(name, PassNameFragments);
        }

        /// <summary>
        /// Whether a name says it repairs when it is declared in the watched
        /// scope: the tree-wide fragments plus the watched-only ones.
        /// </summary>
        internal static bool IsWatchedRepairPassName(string name)
        {
            return HoldsFragment(name, PassNameFragments) || HoldsFragment(name, WatchedPassNameFragments);
        }

        /// <summary>Whether a type name is one of the listed repair classes.</summary>
        internal static bool IsSurfaceClassName(string type)
        {
            if (string.IsNullOrEmpty(type))
                return false;
            for (int i = 0; i < SurfaceClassTable.Length; i++)
            {
                string stem = SurfaceClassTable[i];
                if (string.Equals(stem.Substring(stem.LastIndexOf('/') + 1), type, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Whether a source file belongs to a repair class: the class's own
        /// file or one of its partials.
        /// </summary>
        internal static bool IsSurfaceClassFile(string file)
        {
            return IsWatchedFile(file, SurfaceClassTable);
        }

        /// <summary>
        /// The class a source file declares by the tree's naming rule: the
        /// file name up to its first dot, so every partial of a class answers
        /// with the same name. Null when the path is not a source file.
        /// </summary>
        internal static string TypeOfFile(string file)
        {
            if (!IsSourceFile(file))
                return null;
            int start = file.LastIndexOf('/') + 1;
            int dot = file.IndexOf('.', start);
            return file.Substring(start, dot - start);
        }

        /// <summary>
        /// What the declaration says about one member a surface rule found.
        /// A bare pass name covers the member in any class, because a bare
        /// name is counted everywhere; a dotted pass and an exclusion cover
        /// only the class they name. A type found under its own name is
        /// covered when it is a listed repair class. Anything else is
        /// refused.
        /// </summary>
        internal static StoryRepairSurface ClassifySurface(string type, string member)
        {
            return ClassifySurface(PassTable, ExclusionTable, type, member);
        }

        /// <summary>The same classification against any pass and exclusion lists, for the suite's seeded cases.</summary>
        internal static StoryRepairSurface ClassifySurface(
            IReadOnlyList<string> passes,
            IReadOnlyList<StoryRepairExclusion> exclusions,
            string type,
            string member)
        {
            if (passes == null || exclusions == null || !IsIdentifier(type) || !IsIdentifier(member))
                return StoryRepairSurface.None;
            string site = type + "." + member;
            if (Contains(passes, member) || Contains(passes, site))
                return StoryRepairSurface.CountedPass;
            if (string.Equals(type, member, StringComparison.Ordinal) && IsSurfaceClassName(type))
                return StoryRepairSurface.RepairClass;
            for (int i = 0; i < exclusions.Count; i++)
            {
                if (string.Equals(exclusions[i].Site, site, StringComparison.Ordinal))
                    return StoryRepairSurface.Excluded;
            }

            return StoryRepairSurface.None;
        }

        /// <summary>Checks the checked-in tables. False means the declaration itself is wrong.</summary>
        internal static bool Validate(out string firstViolation)
        {
            if (ValidateTables(Table, QuestLiteralTable, CatalogVolumeTable, WatchedScopeTable,
                    out StoryRepairFault fault, out int index) &&
                ValidateQuestConstants(Table, QuestLiteralTable, QuestConstantTable, out fault, out index) &&
                ValidatePasses(Table, PassTable, PassReferenceTable, out fault, out index) &&
                ValidateExclusions(PassTable, ExclusionTable, out fault, out index) &&
                ValidateLibraryExclusions(LibraryExclusionTable, out fault, out index) &&
                ValidateSurfaceClasses(SurfaceClassTable, out fault, out index))
            {
                firstViolation = null;
                return true;
            }

            firstViolation = "story repair inventory fault " + fault + " at index " + index;
            return false;
        }

        /// <summary>
        /// Checks any set of tables against the declaration's rules. Separate
        /// from <see cref="Validate"/> so the suite can prove that each rule
        /// refuses a seeded mistake.
        /// </summary>
        internal static bool ValidateTables(
            IReadOnlyList<StoryRepairRow> rows,
            IReadOnlyList<StoryRepairQuestLiteral> literals,
            IReadOnlyList<StoryRepairCatalogVolume> volumes,
            IReadOnlyList<string> watchedScopes,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (rows == null || literals == null || volumes == null || watchedScopes == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (rows.Count == 0 || watchedScopes.Count == 0)
                return Fail(StoryRepairFault.EmptyTable, -1, out fault, out index);
            if (rows.Count > MaxRows || literals.Count > MaxRows || volumes.Count > MaxRows ||
                watchedScopes.Count > MaxRows)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);

            for (int i = 0; i < watchedScopes.Count; i++)
            {
                // "Folder/" is a directory, anything else a class stem; either way the path part is a plain
                // relative path that names no file, so a scope can never be one file or leave the source root.
                string scope = watchedScopes[i];
                string path = IsDirectoryScope(scope) ? scope.Substring(0, scope.Length - 1) : scope;
                if (!IsRelativePath(path) || path.EndsWith(".cs", StringComparison.Ordinal))
                    return Fail(StoryRepairFault.MalformedWatchedScope, i, out fault, out index);
                for (int j = 0; j < i; j++)
                {
                    if (string.Equals(watchedScopes[j], scope, StringComparison.Ordinal))
                        return Fail(StoryRepairFault.DuplicateWatchedScope, i, out fault, out index);
                }
            }

            for (int i = 0; i < rows.Count; i++)
            {
                StoryRepairFault rowFault = ValidateRow(rows[i], watchedScopes);
                if (rowFault != StoryRepairFault.None)
                    return Fail(rowFault, i, out fault, out index);
                for (int j = 0; j < i; j++)
                {
                    if (string.Equals(rows[j].Id, rows[i].Id, StringComparison.Ordinal))
                        return Fail(StoryRepairFault.DuplicateId, i, out fault, out index);
                }
            }

            for (int i = 0; i < literals.Count; i++)
            {
                StoryRepairQuestLiteral literal = literals[i];
                if (!IsSourceFile(literal.File) || !IsBoundedText(literal.QuestId) ||
                    literal.QuestId.IndexOf('"') >= 0 || literal.Occurrences <= 0)
                    return Fail(StoryRepairFault.MalformedQuestLiteral, i, out fault, out index);
                if (i > 0)
                {
                    int order = CompareLiterals(literals[i - 1], literal);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicateQuestLiteral, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedQuestLiteral, i, out fault, out index);
                }

                if (!IsExplained(rows, literal))
                    return Fail(StoryRepairFault.UnexplainedQuestLiteral, i, out fault, out index);
            }

            for (int i = 0; i < volumes.Count; i++)
            {
                if (!IsBoundedText(volumes[i].Field) || volumes[i].Count < 0)
                    return Fail(StoryRepairFault.MalformedVolume, i, out fault, out index);
                if (i > 0)
                {
                    int order = string.CompareOrdinal(volumes[i - 1].Field, volumes[i].Field);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicateVolume, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedVolume, i, out fault, out index);
                }
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks the pass list and its reference table against the rows. A
        /// pass must be named by a row, and every file that references a pass
        /// must hold a row that names it there, as its member or in a token:
        /// a call site in a file with no such row is a repair nobody listed.
        /// </summary>
        internal static bool ValidatePasses(
            IReadOnlyList<StoryRepairRow> rows,
            IReadOnlyList<string> passes,
            IReadOnlyList<StoryRepairPassReference> references,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (rows == null || passes == null || references == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (passes.Count == 0 || references.Count == 0)
                return Fail(StoryRepairFault.EmptyTable, -1, out fault, out index);
            if (rows.Count > MaxRows || passes.Count > MaxRows || references.Count > MaxReferences)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);
            for (int i = 0; i < passes.Count; i++)
            {
                if (!IsPassName(passes[i]) || (i > 0 && string.CompareOrdinal(passes[i - 1], passes[i]) >= 0))
                    return Fail(StoryRepairFault.MalformedPass, i, out fault, out index);
                if (!IsNamedByRow(rows, null, passes[i]))
                    return Fail(StoryRepairFault.UnexplainedPass, i, out fault, out index);
            }

            for (int i = 0; i < rows.Count; i++)
            {
                // A host row excuses its member's callers from being counted, so the member may not be
                // something that is counted or that the name rule would ask about.
                StoryRepairRow row = rows[i];
                if (row == null || row.Role != StoryRepairRole.Host)
                    continue;
                if (Contains(passes, row.Member) || Contains(passes, TypeOfFile(row.File) + "." + row.Member) ||
                    IsWatchedRepairPassName(row.Member))
                    return Fail(StoryRepairFault.HostRowMismatch, i, out fault, out index);

                // A repair class exists for the repair: its frame tick and its patch entry points are part
                // of it, so each of its methods is counted or excused and none of them is a host.
                if (IsSurfaceClassFile(row.File))
                    return Fail(StoryRepairFault.HostRowMismatch, i, out fault, out index);
            }

            for (int i = 0; i < references.Count; i++)
            {
                StoryRepairPassReference reference = references[i];
                if (!IsSourceFile(reference.File) || !Contains(passes, reference.Member) ||
                    reference.Occurrences <= 0)
                    return Fail(StoryRepairFault.MalformedPassReference, i, out fault, out index);
                if (i > 0)
                {
                    int order = string.CompareOrdinal(references[i - 1].File, reference.File);
                    if (order == 0)
                        order = string.CompareOrdinal(references[i - 1].Member, reference.Member);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicatePassReference, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedPassReference, i, out fault, out index);
                }

                if (!IsNamedByRow(rows, reference.File, reference.Member))
                    return Fail(StoryRepairFault.UnexplainedPassReference, i, out fault, out index);
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks the exclusion list. An exclusion is a reviewed statement
        /// that a member is not a repair pass, so it must name a type and a
        /// member, give a reason, and never name something the pass list
        /// counts: a member cannot be both counted and excused.
        /// </summary>
        internal static bool ValidateExclusions(
            IReadOnlyList<string> passes,
            IReadOnlyList<StoryRepairExclusion> exclusions,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (passes == null || exclusions == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (exclusions.Count > MaxExclusions)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);

            for (int i = 0; i < exclusions.Count; i++)
            {
                string site = exclusions[i].Site;
                int dot = site == null ? -1 : site.IndexOf('.');
                if (dot <= 0 || !IsIdentifier(site.Substring(0, dot)) || !IsIdentifier(site.Substring(dot + 1)) ||
                    !IsBoundedText(exclusions[i].Reason) || exclusions[i].Declarations < 0 ||
                    exclusions[i].Reason.Trim().Length != exclusions[i].Reason.Length)
                    return Fail(StoryRepairFault.MalformedExclusion, i, out fault, out index);
                if (i > 0)
                {
                    int order = string.CompareOrdinal(exclusions[i - 1].Site, site);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicateExclusion, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedExclusion, i, out fault, out index);
                }

                if (Contains(passes, site) || Contains(passes, site.Substring(dot + 1)))
                    return Fail(StoryRepairFault.ExclusionIsPass, i, out fault, out index);
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks the list of libraries described in words. An entry must
        /// be plain lower-case words, so that it can never be a type name,
        /// excuse at least one member and give a reason; the list is
        /// ordered and names no library twice.
        /// </summary>
        internal static bool ValidateLibraryExclusions(
            IReadOnlyList<StoryRepairLibraryExclusion> libraries,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (libraries == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (libraries.Count > MaxRows)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);

            for (int i = 0; i < libraries.Count; i++)
            {
                StoryRepairLibraryExclusion library = libraries[i];
                if (!IsPlainWords(library.Library) || library.Members <= 0 || !IsBoundedText(library.Reason) ||
                    library.Reason.Trim().Length != library.Reason.Length)
                    return Fail(StoryRepairFault.MalformedLibraryExclusion, i, out fault, out index);
                if (i > 0)
                {
                    int order = string.CompareOrdinal(libraries[i - 1].Library, library.Library);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicateLibraryExclusion, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedLibraryExclusion, i, out fault, out index);
                }
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks the table of constants that hold a quest id. An entry
        /// names a source file, a constant with its declaring class, the
        /// quest id and a positive count; the table is ordered and has no
        /// pair twice. An entry is explained only when a row of its file
        /// names the constant, as its member or in a token, and when the
        /// literal table declares that quest id as a literal of the class
        /// that declares the constant: a reference in a file whose rows do
        /// not name the constant is quest-specific code nobody listed.
        /// </summary>
        internal static bool ValidateQuestConstants(
            IReadOnlyList<StoryRepairRow> rows,
            IReadOnlyList<StoryRepairQuestLiteral> literals,
            IReadOnlyList<StoryRepairQuestConstant> constants,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (rows == null || literals == null || constants == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (rows.Count > MaxRows || literals.Count > MaxRows || constants.Count > MaxRows)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);

            for (int i = 0; i < constants.Count; i++)
            {
                StoryRepairQuestConstant constant = constants[i];
                int dot = constant.Constant == null ? -1 : constant.Constant.IndexOf('.');
                if (!IsSourceFile(constant.File) || dot <= 0 || !IsPassName(constant.Constant) ||
                    !IsBoundedText(constant.QuestId) || constant.QuestId.IndexOf('"') >= 0 ||
                    constant.Occurrences <= 0)
                    return Fail(StoryRepairFault.MalformedQuestConstant, i, out fault, out index);
                if (i > 0)
                {
                    int order = string.CompareOrdinal(constants[i - 1].File, constant.File);
                    if (order == 0)
                        order = string.CompareOrdinal(constants[i - 1].Constant, constant.Constant);
                    if (order == 0)
                        return Fail(StoryRepairFault.DuplicateQuestConstant, i, out fault, out index);
                    if (order > 0)
                        return Fail(StoryRepairFault.UnorderedQuestConstant, i, out fault, out index);
                }

                string type = constant.Constant.Substring(0, dot);
                bool declared = false;
                for (int j = 0; j < literals.Count && !declared; j++)
                {
                    declared = string.Equals(literals[j].QuestId, constant.QuestId, StringComparison.Ordinal) &&
                               string.Equals(TypeOfFile(literals[j].File), type, StringComparison.Ordinal);
                }

                if (!declared || !IsNamedByRow(rows, constant.File, constant.Constant.Substring(dot + 1)))
                    return Fail(StoryRepairFault.UnexplainedQuestConstant, i, out fault, out index);
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks the repair class list: each entry is a class stem (a
        /// relative path that names no file and no directory), the list is
        /// ordered and no two entries share a class name, because the rules
        /// key what they find by class name alone.
        /// </summary>
        internal static bool ValidateSurfaceClasses(
            IReadOnlyList<string> surfaceClasses,
            out StoryRepairFault fault,
            out int index)
        {
            index = -1;
            if (surfaceClasses == null)
                return Fail(StoryRepairFault.MissingTable, -1, out fault, out index);
            if (surfaceClasses.Count == 0)
                return Fail(StoryRepairFault.EmptyTable, -1, out fault, out index);
            if (surfaceClasses.Count > MaxRows)
                return Fail(StoryRepairFault.CapacityExceeded, -1, out fault, out index);
            for (int i = 0; i < surfaceClasses.Count; i++)
            {
                string stem = surfaceClasses[i];
                if (!IsRelativePath(stem) || stem.EndsWith(".cs", StringComparison.Ordinal) ||
                    stem.IndexOf('.') >= 0 ||
                    (i > 0 && string.CompareOrdinal(surfaceClasses[i - 1], stem) >= 0))
                    return Fail(StoryRepairFault.MalformedSurfaceClass, i, out fault, out index);
                string name = stem.Substring(stem.LastIndexOf('/') + 1);
                for (int j = 0; j < i; j++)
                {
                    string other = surfaceClasses[j];
                    if (string.Equals(other.Substring(other.LastIndexOf('/') + 1), name, StringComparison.Ordinal))
                        return Fail(StoryRepairFault.MalformedSurfaceClass, i, out fault, out index);
                }
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>
        /// Checks one row against the text of its file. An open or namesake
        /// row must still be findable: its member and every token occur. A
        /// replaced row must be gone: none of its tokens may occur, so a row
        /// cannot be ticked off while the repair is still in source. The
        /// caller supplies the text; this class reads no file.
        /// </summary>
        internal static bool CheckAgainstSource(StoryRepairRow row, string source, out StoryRepairFault fault)
        {
            if (row == null || row.Tokens == null || row.Member == null)
            {
                fault = StoryRepairFault.MissingRow;
                return false;
            }

            if (source == null)
                source = string.Empty;
            if (row.Status == StoryRepairStatus.Replaced)
            {
                for (int i = 0; i < row.Tokens.Count; i++)
                {
                    if (source.IndexOf(row.Tokens[i], StringComparison.Ordinal) >= 0)
                    {
                        fault = StoryRepairFault.ReplacedTokenStillInSource;
                        return false;
                    }
                }

                fault = StoryRepairFault.None;
                return true;
            }

            if (!ContainsIdentifier(source, row.Member))
            {
                fault = StoryRepairFault.MemberMissingFromSource;
                return false;
            }

            for (int i = 0; i < row.Tokens.Count; i++)
            {
                if (source.IndexOf(row.Tokens[i], StringComparison.Ordinal) < 0)
                {
                    fault = StoryRepairFault.TokenMissingFromSource;
                    return false;
                }
            }

            fault = StoryRepairFault.None;
            return true;
        }

        /// <summary>One line for a startup log or a report: the burn-down at a glance.</summary>
        internal static string DescribeCoverage()
        {
            int open = 0;
            int replaced = 0;
            int notApplicable = 0;
            int hosts = 0;
            for (int i = 0; i < Table.Length; i++)
            {
                if (Table[i].Role == StoryRepairRole.Host)
                    hosts++;
                if (Table[i].Status == StoryRepairStatus.Open)
                    open++;
                else if (Table[i].Status == StoryRepairStatus.Replaced)
                    replaced++;
                else if (Table[i].Status == StoryRepairStatus.NotApplicable)
                    notApplicable++;
            }

            int occurrences = 0;
            for (int i = 0; i < QuestLiteralTable.Length; i++)
                occurrences += QuestLiteralTable[i].Occurrences;
            int passOccurrences = 0;
            for (int i = 0; i < PassReferenceTable.Length; i++)
                passOccurrences += PassReferenceTable[i].Occurrences;
            int constantOccurrences = 0;
            for (int i = 0; i < QuestConstantTable.Length; i++)
                constantOccurrences += QuestConstantTable[i].Occurrences;
            int libraryMembers = 0;
            for (int i = 0; i < LibraryExclusionTable.Length; i++)
                libraryMembers += LibraryExclusionTable[i].Members;

            return "story repairs: rows=" + Table.Length +
                   " open=" + open +
                   " hosts=" + hosts +
                   " replaced=" + replaced +
                   " namesakes=" + notApplicable +
                   " failovers=" + (Count(StoryRepairKind.TimeoutFailover) + Count(StoryRepairKind.RetryPacing)) +
                   " quest_literals=" + QuestLiteralTable.Length + "/" + occurrences +
                   " quest_constants=" + QuestConstantTable.Length + "/" + constantOccurrences +
                   " passes=" + PassTable.Length +
                   " pass_references=" + PassReferenceTable.Length + "/" + passOccurrences +
                   " exclusions=" + ExclusionTable.Length +
                   " library_exclusions=" + LibraryExclusionTable.Length + "/" + libraryMembers +
                   " catalog_volumes=" + CatalogVolumeTable.Length +
                   " (declaration only)";
        }

        private static StoryRepairFault ValidateRow(StoryRepairRow row, IReadOnlyList<string> watchedScopes)
        {
            if (row == null)
                return StoryRepairFault.MissingRow;
            if (!IsRowId(row.Id))
                return StoryRepairFault.MalformedId;
            if (row.Kind < StoryRepairKind.HardcodedQuestTransition || row.Kind > StoryRepairKind.ParameterNamesake)
                return StoryRepairFault.UndeclaredKind;
            if (row.Replacement < StoryRepairReplacement.QuestTransitionCommit ||
                row.Replacement > StoryRepairReplacement.TransportAcceptedSend)
                return StoryRepairFault.UndeclaredReplacement;
            if (row.Status < StoryRepairStatus.Open || row.Status > StoryRepairStatus.NotApplicable)
                return StoryRepairFault.UndeclaredStatus;
            if (!IsSourceFile(row.File) || !IsIdentifier(row.Member))
                return StoryRepairFault.MalformedSite;
            if (row.Role < StoryRepairRole.Member || row.Role > StoryRepairRole.Host)
                return StoryRepairFault.UndeclaredRole;

            IReadOnlyList<string> tokens = row.Tokens;
            if (tokens == null || tokens.Count == 0)
                return StoryRepairFault.MissingTokens;
            for (int i = 0; i < tokens.Count; i++)
            {
                if (!IsBoundedText(tokens[i]) || tokens[i].Trim().Length != tokens[i].Length)
                    return StoryRepairFault.MalformedToken;
                for (int j = 0; j < i; j++)
                {
                    if (string.Equals(tokens[j], tokens[i], StringComparison.Ordinal))
                        return StoryRepairFault.DuplicateToken;
                }
            }

            if (!Contains(BacklogTable, row.BacklogId))
                return StoryRepairFault.UnknownBacklogId;
            if (!IsBoundedText(row.Note))
                return StoryRepairFault.MissingNote;

            // A namesake is not a repair, is replaced by nothing and is never open work; each of the three
            // statements implies the other two, so a row cannot hide a repair behind "not a repair".
            bool namesake = row.Kind == StoryRepairKind.ParameterNamesake;
            if (namesake != (row.Replacement == StoryRepairReplacement.NotARepair) ||
                namesake != (row.Status == StoryRepairStatus.NotApplicable))
                return StoryRepairFault.NamesakeMismatch;

            // Only a repair can be hosted: a namesake is not a repair, and a failover row's member is the
            // constant that holds the limit.
            if (row.Role == StoryRepairRole.Host &&
                (namesake || row.Kind == StoryRepairKind.TimeoutFailover || row.Kind == StoryRepairKind.RetryPacing))
                return StoryRepairFault.HostRowMismatch;

            if (row.Kind == StoryRepairKind.TimeoutFailover || row.Kind == StoryRepairKind.RetryPacing)
            {
                // The single token is "NAME = value" (or "NAME => value" for an expression-bodied property):
                // the value is part of the row, and the name is what the gate looks for, so a renamed constant
                // cannot keep its row while leaving the gate's pattern.
                if (tokens.Count != 1 || !IsFailoverConstantName(row.Member) ||
                    (!tokens[0].StartsWith(row.Member + " = ", StringComparison.Ordinal) &&
                     !tokens[0].StartsWith(row.Member + " => ", StringComparison.Ordinal)))
                    return StoryRepairFault.FailoverConstantMismatch;
                if (!IsWatchedFile(row.File, watchedScopes))
                    return StoryRepairFault.FailoverFileNotWatched;
            }

            return StoryRepairFault.None;
        }

        private static StoryRepairRow Repair(
            string id,
            StoryRepairKind kind,
            string site,
            StoryRepairReplacement replacement,
            string backlogId,
            string note,
            params string[] tokens)
        {
            return new StoryRepairRow(id, kind, site, replacement, StoryRepairStatus.Open, backlogId, note, tokens);
        }

        /// <summary>A row whose member is a general method that calls the repair or holds it inline.</summary>
        private static StoryRepairRow Hosted(
            string id,
            StoryRepairKind kind,
            string site,
            StoryRepairReplacement replacement,
            string backlogId,
            string note,
            params string[] tokens)
        {
            return new StoryRepairRow(id, kind, StoryRepairRole.Host, site, replacement, StoryRepairStatus.Open,
                backlogId, note, tokens);
        }

        private static StoryRepairRow Failover(
            string id,
            StoryRepairKind kind,
            string file,
            string constant,
            string value,
            StoryRepairReplacement replacement,
            string backlogId,
            string note)
        {
            return new StoryRepairRow(id, kind, file + "#" + constant, replacement, StoryRepairStatus.Open,
                backlogId, note, new[] { constant + " = " + value });
        }

        private static StoryRepairRow Namesake(string id, string site, string note, params string[] tokens)
        {
            return new StoryRepairRow(id, StoryRepairKind.ParameterNamesake, site,
                StoryRepairReplacement.NotARepair, StoryRepairStatus.NotApplicable, StoryCoverage, note, tokens);
        }

        private static bool Fail(StoryRepairFault value, int at, out StoryRepairFault fault, out int index)
        {
            fault = value;
            index = at;
            return false;
        }

        private static bool IsExplained(IReadOnlyList<StoryRepairRow> rows, StoryRepairQuestLiteral literal)
        {
            string quoted = "\"" + literal.QuestId + "\"";
            for (int i = 0; i < rows.Count; i++)
            {
                if (!string.Equals(rows[i].File, literal.File, StringComparison.Ordinal))
                    continue;
                IReadOnlyList<string> tokens = rows[i].Tokens;
                for (int j = 0; j < tokens.Count; j++)
                {
                    if (tokens[j].IndexOf(quoted, StringComparison.Ordinal) >= 0)
                        return true;
                }
            }

            return false;
        }

        private static int CompareLiterals(StoryRepairQuestLiteral left, StoryRepairQuestLiteral right)
        {
            int byFile = string.CompareOrdinal(left.File, right.File);
            return byFile != 0 ? byFile : string.CompareOrdinal(left.QuestId, right.QuestId);
        }

        /// <summary>
        /// Whether some row names an identifier, as its member or inside a
        /// token. With a file, only that file's rows count.
        /// </summary>
        private static bool IsNamedByRow(IReadOnlyList<StoryRepairRow> rows, string file, string identifier)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                StoryRepairRow row = rows[i];
                if (row == null || row.Tokens == null ||
                    (file != null && !string.Equals(row.File, file, StringComparison.Ordinal)))
                    continue;
                if (string.Equals(row.Member, identifier, StringComparison.Ordinal) ||
                    string.Equals(TypeOfFile(row.File) + "." + row.Member, identifier, StringComparison.Ordinal))
                    return true;
                for (int j = 0; j < row.Tokens.Count; j++)
                {
                    if (row.Tokens[j] != null && ContainsIdentifier(row.Tokens[j], identifier))
                        return true;
                }
            }

            return false;
        }

        private static bool HoldsFragment(string name, string[] fragments)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            for (int i = 0; i < fragments.Length; i++)
            {
                if (name.IndexOf(fragments[i], StringComparison.Ordinal) >= 0)
                    return true;
            }

            return false;
        }

        private static bool IsDirectoryScope(string scope)
        {
            return !string.IsNullOrEmpty(scope) && scope[scope.Length - 1] == '/';
        }

        private static bool IsWatchedFile(string file, IReadOnlyList<string> scopes)
        {
            if (!IsSourceFile(file) || scopes == null)
                return false;
            for (int i = 0; i < scopes.Count; i++)
            {
                string stem = scopes[i];
                if (string.IsNullOrEmpty(stem) || file.Length <= stem.Length ||
                    !file.StartsWith(stem, StringComparison.Ordinal))
                    continue;
                if (IsDirectoryScope(stem))
                    return true;

                // "Stem.cs" or "Stem.Part.cs": the character after the stem is the dot of the same class.
                if (file[stem.Length] == '.' && file.IndexOf('/', stem.Length) < 0)
                    return true;
            }

            return false;
        }

        private static bool Contains(IReadOnlyList<string> values, string value)
        {
            if (value == null)
                return false;
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i], value, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool ContainsIdentifier(string source, string identifier)
        {
            int at = 0;
            while (at <= source.Length - identifier.Length)
            {
                int found = source.IndexOf(identifier, at, StringComparison.Ordinal);
                if (found < 0)
                    return false;
                int end = found + identifier.Length;
                bool startsWord = found == 0 || !IsIdentifierChar(source[found - 1]);
                bool endsWord = end == source.Length || !IsIdentifierChar(source[end]);
                if (startsWord && endsWord)
                    return true;
                at = found + 1;
            }

            return false;
        }

        private static bool IsRowId(string value)
        {
            if (!IsBoundedText(value) || value[0] == '.' || value[value.Length - 1] == '.')
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '-';
                if (!allowed)
                    return false;
            }

            return true;
        }

        private static bool IsBoundedText(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxTextLength)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < ' ')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Lower-case words separated by single spaces, at least two of
        /// them. A C# type name can never have this shape, which is the
        /// point: a library described this way is not named.
        /// </summary>
        private static bool IsPlainWords(string value)
        {
            if (!IsBoundedText(value) || value[0] == ' ' || value[value.Length - 1] == ' ' ||
                value.IndexOf(' ') < 0)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == ' ')
                {
                    if (value[i - 1] == ' ')
                        return false;
                }
                else if (c < 'a' || c > 'z')
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsSourceFile(string value)
        {
            return IsRelativePath(value) && value.EndsWith(".cs", StringComparison.Ordinal);
        }

        /// <summary>
        /// A forward-slash path below the source root. Parent segments, rooted
        /// paths and backslashes are refused so a row can never point outside
        /// the tree the suite scans.
        /// </summary>
        private static bool IsRelativePath(string value)
        {
            if (!IsBoundedText(value) || value[0] == '/' || value[value.Length - 1] == '/')
                return false;
            int segmentStart = 0;
            for (int i = 0; i <= value.Length; i++)
            {
                if (i < value.Length && value[i] != '/')
                {
                    char c = value[i];
                    if (!IsIdentifierChar(c) && c != '.')
                        return false;
                    continue;
                }

                int length = i - segmentStart;
                if (length == 0 || value[segmentStart] == '.')
                    return false;
                segmentStart = i + 1;
            }

            return true;
        }

        /// <summary>A pass is one identifier, or <c>Type.Member</c>: two identifiers and one dot.</summary>
        private static bool IsPassName(string value)
        {
            int dot = value == null ? -1 : value.IndexOf('.');
            if (dot < 0)
                return IsIdentifier(value);
            return IsIdentifier(value.Substring(0, dot)) && IsIdentifier(value.Substring(dot + 1));
        }

        private static bool IsIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxTextLength || (value[0] >= '0' && value[0] <= '9'))
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (!IsIdentifierChar(value[i]))
                    return false;
            }

            return true;
        }

        private static bool IsIdentifierChar(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
        }
    }
}
