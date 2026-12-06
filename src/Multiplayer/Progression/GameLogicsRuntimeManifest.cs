using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a native <c>GameLogics</c> or <c>LogicData</c> member is. The kind
    /// decides which of the other columns may be filled in, so a row cannot
    /// describe a method as saved state or a cache as replicated. Zero is the
    /// value a forgotten assignment produces and is refused everywhere.
    /// </summary>
    internal enum GameLogicsMemberKind : byte
    {
        /// <summary>No kind recorded. Refused.</summary>
        None = 0,

        /// <summary>A field Unity serializes: public or marked <c>[SerializeField]</c>. It is part of the save.</summary>
        SerializedField = 1,

        /// <summary>A field that exists only while the process runs and is never saved.</summary>
        RuntimeField = 2,

        /// <summary>A field rebuilt on demand from game balance data; it carries no state of its own.</summary>
        DerivedCache = 3,

        /// <summary>A method, constructor or property accessor.</summary>
        Method = 4
    }

    /// <summary>
    /// How a member's state reaches another peer today. This is a statement
    /// about the checked-in source, not a measurement of a running session.
    /// </summary>
    internal enum GameLogicsReplication : byte
    {
        /// <summary>No answer recorded. Refused.</summary>
        None = 0,

        /// <summary>Carried in a slot of the periodic technology snapshot as well as in the save.</summary>
        TechnologySnapshotSlot = 1,

        /// <summary>Carried only when a whole save is transferred; nothing keeps it current afterwards.</summary>
        FullSaveTransferOnly = 2,

        /// <summary>Never leaves the process that holds it.</summary>
        NotReplicated = 3,

        /// <summary>The member is a method and holds no state to replicate.</summary>
        NotApplicable = 4
    }

    /// <summary>
    /// Who writes a field, or runs a method, in a session today.
    /// </summary>
    internal enum GameLogicsWriter : byte
    {
        /// <summary>No answer recorded. Refused.</summary>
        None = 0,

        /// <summary>
        /// Every peer runs the native code on its own copy with no coordination,
        /// so two peers can disagree about the result.
        /// </summary>
        EveryPeerIndependently = 1,

        /// <summary>The host's value replaces every member's value through a named product site.</summary>
        HostCanonical = 2,

        /// <summary>The member only has meaning inside one process; peers do not need to agree on it.</summary>
        LocalProcessOnly = 3
    }

    /// <summary>
    /// Who should own the member once the campaign has one writer. This column
    /// records the design decision; <see cref="GameLogicsWriter"/> records the
    /// present, and the difference between the two is the open work.
    /// </summary>
    internal enum GameLogicsTargetAuthority : byte
    {
        /// <summary>No decision recorded. Refused.</summary>
        None = 0,

        /// <summary>Shared campaign state: one authority must decide it for every player.</summary>
        CampaignAuthority = 1,

        /// <summary>Process-local bookkeeping that each peer legitimately keeps for itself.</summary>
        LocalRuntime = 2,

        /// <summary>Recomputed locally from data every peer already has.</summary>
        DerivedLocally = 3
    }

    /// <summary>
    /// What the mod does with the member today. The meanings match the script
    /// inventories in this folder so a reader can compare rows across tables.
    /// </summary>
    internal enum GameLogicsCoverageStatus : byte
    {
        /// <summary>No status recorded. Refused.</summary>
        None = 0,

        /// <summary>No product site handles the member as such.</summary>
        Open = 1,

        /// <summary>
        /// A named site observes, admits or republishes part of the member
        /// without deciding who was allowed to change it.
        /// </summary>
        Partial = 2,

        /// <summary>A named site validates the actor and owns the effect.</summary>
        Enforced = 3
    }

    /// <summary>
    /// How the decompiled game source uses <c>GameSave.game_logics</c> at one
    /// pinned place.
    /// </summary>
    internal enum GameLogicsNativeUse : byte
    {
        /// <summary>No use recorded. Refused.</summary>
        None = 0,

        /// <summary>A call of a <c>GameLogics</c> method through the save's field.</summary>
        Call = 1,

        /// <summary>The declaration of the field itself.</summary>
        FieldDeclaration = 2
    }

    /// <summary>
    /// Why a table was refused. Each value names exactly one rule so a suite
    /// can prove that every rule is able to reject; zero means accepted.
    /// </summary>
    internal enum GameLogicsManifestFault : byte
    {
        /// <summary>The tables are accepted.</summary>
        None = 0,

        /// <summary>A table reference is missing.</summary>
        MissingTable = 1,

        /// <summary>A table holds no row or more rows than its fixed capacity.</summary>
        CapacityExceeded = 2,

        /// <summary>A member row is missing, over-long or does not have exactly eight columns.</summary>
        MalformedRow = 3,

        /// <summary>The native type is not one of the two this manifest covers.</summary>
        UnknownNativeType = 4,

        /// <summary>The member name is not a native identifier with an optional arity.</summary>
        MalformedMember = 5,

        /// <summary>The kind column is not a declared name.</summary>
        UnknownKind = 6,

        /// <summary>The replication column is not a declared name.</summary>
        UnknownReplication = 7,

        /// <summary>The writer column is not a declared name.</summary>
        UnknownWriter = 8,

        /// <summary>The target-authority column is not a declared name.</summary>
        UnknownTargetAuthority = 9,

        /// <summary>The status column is not a declared name.</summary>
        UnknownStatus = 10,

        /// <summary>The watch site is neither <c>-</c> nor <c>relative/path.cs#token</c>.</summary>
        MalformedWatchSite = 11,

        /// <summary>Two rows classify the same member of the same type.</summary>
        DuplicateMember = 12,

        /// <summary>A method row has no arity, or a field row has one.</summary>
        KindContradictsMember = 13,

        /// <summary>The replication column contradicts the kind.</summary>
        ReplicationContradictsKind = 14,

        /// <summary>The target authority contradicts the kind.</summary>
        TargetContradictsKind = 15,

        /// <summary>A member only one process writes is declared campaign state, or one that peers write is declared process-local.</summary>
        WriterContradictsTarget = 16,

        /// <summary>An open row still names a watch site.</summary>
        OpenRowNamesWatchSite = 17,

        /// <summary>A row that claims coverage names no watch site.</summary>
        CoveredRowMissingWatchSite = 18,

        /// <summary>A host-canonical writer or a snapshot slot is claimed by an open row.</summary>
        CanonicalClaimWithoutSite = 19,

        /// <summary>A row is declared enforced while every peer still writes the member independently.</summary>
        EnforcedWithoutCanonicalWriter = 20,

        /// <summary>A process-local or derived member claims coverage it does not need.</summary>
        LocalMemberClaimsCoverage = 21,

        /// <summary>A call-site row is missing, over-long or does not have exactly three columns.</summary>
        MalformedCallSite = 22,

        /// <summary>The use column of a call site is not a declared name.</summary>
        UnknownCallSiteUse = 23,

        /// <summary>Two call-site rows are identical.</summary>
        DuplicateCallSite = 24,

        /// <summary>A call names a member that has no <c>GameLogics</c> method row, or a declaration names a member.</summary>
        CallSiteMemberUnclassified = 25
    }

    /// <summary>
    /// One reviewed member of <c>GameLogics</c> or <c>LogicData</c>. Immutable;
    /// the default value carries no decision and no null text, so a failed
    /// lookup can never be mistaken for a classified member.
    /// </summary>
    internal readonly struct GameLogicsMemberRow
    {
        private readonly string nativeType;
        private readonly string member;
        private readonly string watchSite;

        internal GameLogicsMemberRow(string nativeType, string member, GameLogicsMemberKind kind,
            GameLogicsReplication replication, GameLogicsWriter writerToday,
            GameLogicsTargetAuthority targetAuthority, GameLogicsCoverageStatus status, string watchSite)
        {
            this.nativeType = nativeType;
            this.member = member;
            Kind = kind;
            Replication = replication;
            WriterToday = writerToday;
            TargetAuthority = targetAuthority;
            Status = status;
            this.watchSite = watchSite;
        }

        /// <summary>The declaring native type, <c>GameLogics</c> or <c>LogicData</c>.</summary>
        internal string NativeType => nativeType ?? string.Empty;

        /// <summary>The field name, or <c>Name/arity</c> for a method, constructor or accessor.</summary>
        internal string Member => member ?? string.Empty;

        internal GameLogicsMemberKind Kind { get; }

        internal GameLogicsReplication Replication { get; }

        internal GameLogicsWriter WriterToday { get; }

        internal GameLogicsTargetAuthority TargetAuthority { get; }

        internal GameLogicsCoverageStatus Status { get; }

        /// <summary>The product site as <c>relative/path.cs#token</c>, or empty when the row names none.</summary>
        internal string WatchSite => watchSite ?? string.Empty;

        internal bool HasWatchSite => !string.IsNullOrEmpty(watchSite);

        /// <summary>The lookup key, <c>NativeType|Member</c>.</summary>
        internal string Key => GameLogicsRuntimeManifest.Key(NativeType, Member);
    }

    /// <summary>
    /// One pinned use of <c>game_logics</c> in the decompiled game source.
    /// </summary>
    internal readonly struct GameLogicsNativeCallSite
    {
        private readonly string nativeFile;
        private readonly string member;

        internal GameLogicsNativeCallSite(string nativeFile, GameLogicsNativeUse use, string member)
        {
            this.nativeFile = nativeFile;
            Use = use;
            this.member = member;
        }

        /// <summary>The decompiled file, by name relative to the native source root.</summary>
        internal string NativeFile => nativeFile ?? string.Empty;

        internal GameLogicsNativeUse Use { get; }

        /// <summary>The called <c>GameLogics</c> member as <c>Name/arity</c>, or empty for the declaration.</summary>
        internal string Member => member ?? string.Empty;
    }

    /// <summary>
    /// The reviewed inventory of every field and method of the native
    /// <c>GameLogics</c> and <c>LogicData</c> classes, and of every place the
    /// game itself reaches them.
    ///
    /// <c>GameLogics</c> is the game's timer table: each <c>LogicData</c> row
    /// decides from the game clock when a logic definition fires, and firing
    /// evaluates expressions, launches FlowScripts and sends events to world
    /// objects. The game calls <c>GameLogics.Update</c> from its own frame
    /// loop on every peer, so today each peer keeps its own timers. Deciding
    /// who should own that state needs an answer per member, because the two
    /// classes mix saved campaign state, process-local bookkeeping and a
    /// cache. This table records one answer per member and makes an
    /// unclassified member, or a new native call into the timer table, fail a
    /// suite instead of going unnoticed.
    ///
    /// It is a declaration, not enforcement. Nothing consults it at run time,
    /// it is carried by no message, and a row's status describes the source as
    /// reviewed, not the behaviour of a session.
    /// </summary>
    internal static class GameLogicsRuntimeManifest
    {
        internal const string GameLogicsType = "GameLogics";
        internal const string LogicDataType = "LogicData";

        /// <summary>The column value for a row that names no watch site, and for a declaration that names no member.</summary>
        internal const string NoValue = "-";

        internal const char ColumnSeparator = '|';
        internal const char WatchSiteSeparator = '#';

        internal const int MemberColumnCount = 8;
        internal const int CallSiteColumnCount = 3;

        // Fixed bounds. The tables are compiled in, so the bounds exist to
        // keep a mistaken edit or a test table from growing a structure
        // without limit, and to make "too many" a named refusal.
        internal const int MaxMemberRows = 64;
        internal const int MaxCallSiteRows = 32;
        internal const int MaxRowLength = 256;
        internal const int MaxMemberLength = 64;
        internal const int MaxWatchSiteLength = 160;

        private const string SourceFileSuffix = ".cs";

        // NativeType|Member/arity|Kind|Replication|WriterToday|TargetAuthority|Status|WatchSite
        //
        // Fields come first, then methods in native declaration order. A
        // property accessor is listed by its CLR name (get_definition/0), so
        // every method row has an arity and no field row has one.
        private static readonly string[] MemberTable =
        {
            // The timer rows. The list is rebuilt by Init on every peer and
            // each row advances on that peer's own clock. The only product
            // site is admission: it checks the native shape when the list is
            // installed and decides nothing about who may advance a timer.
            "GameLogics|_logics|SerializedField|FullSaveTransferOnly|EveryPeerIndependently|CampaignAuthority|Partial|Patches/Saves/DungeonLogicManifestPatches.cs#GameLogics_Init_Prefix",
            // The one member with a live lane: slot 10 of the technology
            // snapshot. The host's list replaces a member's list; the sender
            // of the change is not authenticated, hence Partial.
            "GameLogics|_black_list|SerializedField|TechnologySnapshotSlot|HostCanonical|CampaignAuthority|Partial|Multiplayer/Progression/TechSnapshotState.cs#BlacklistField",
            // Saved, but only says that Init ran in this process's save.
            "GameLogics|_initialized|SerializedField|FullSaveTransferOnly|LocalProcessOnly|LocalRuntime|Open|-",
            "GameLogics|Init/0|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "GameLogics|GetLogicByID/1|Method|NotApplicable|LocalProcessOnly|LocalRuntime|Open|-",
            // The native frame loop calls this on every peer. The prefix holds
            // it back on a member of a synchronized online session, so the host
            // is the only peer whose timers fire for the campaign.
            "GameLogics|Update/0|Method|NotApplicable|HostCanonical|CampaignAuthority|Enforced|Patches/Online/Progression/GameLogicsFiringPatches.cs#GameLogics_Update_Prefix",
            "GameLogics|AddToBlackList/1|Method|NotApplicable|HostCanonical|CampaignAuthority|Enforced|Patches/Online/Progression/TechSyncPatches.cs#GameLogics_AddToBlackList_Prefix",
            // The postfixes republish campaign parameters after the forced
            // run; they do not stop a member from running it.
            "GameLogics|ForceExecute/1|Method|NotApplicable|HostCanonical|CampaignAuthority|Enforced|Patches/Online/Players/PlayerParamSyncPatches.cs#ForceExecute_Prefix",
            "GameLogics|ForceExecuteCond/1|Method|NotApplicable|HostCanonical|CampaignAuthority|Enforced|Patches/Online/Players/PlayerParamSyncPatches.cs#ForceExecuteCond_Prefix",
            "GameLogics|ForceExecute/2|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",

            "LogicData|id|SerializedField|FullSaveTransferOnly|EveryPeerIndependently|CampaignAuthority|Open|-",
            // Slot 11 of the technology snapshot. The host's values are written
            // to a member's rows only from the current host's snapshot, and only
            // to rows the member already holds.
            "LogicData|_next_execution_time|SerializedField|TechnologySnapshotSlot|HostCanonical|CampaignAuthority|Enforced|Multiplayer/Progression/TechSnapshotState.cs#NextExecutionField.SetValue",
            "LogicData|_started|SerializedField|TechnologySnapshotSlot|HostCanonical|CampaignAuthority|Enforced|Multiplayer/Progression/TechSnapshotState.cs#StartedField.SetValue",
            // Bookkeeping for the scripts one process launched. It is not
            // saved, so it cannot be made canonical as stored state.
            "LogicData|_executing|RuntimeField|NotReplicated|LocalProcessOnly|LocalRuntime|Open|-",
            "LogicData|_running_scripts|RuntimeField|NotReplicated|LocalProcessOnly|LocalRuntime|Open|-",
            "LogicData|_waiting_finish_scripts|RuntimeField|NotReplicated|LocalProcessOnly|LocalRuntime|Open|-",
            "LogicData|_definition|DerivedCache|NotReplicated|LocalProcessOnly|DerivedLocally|Open|-",
            // The parameterless constructor is the deserializer's; the other
            // one creates a timer row and computes its first execution time
            // from the local clock.
            "LogicData|.ctor/0|Method|NotApplicable|LocalProcessOnly|LocalRuntime|Open|-",
            "LogicData|get_definition/0|Method|NotApplicable|LocalProcessOnly|DerivedLocally|Open|-",
            "LogicData|.ctor/1|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|GetNextExecutionTime/0|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|Update/1|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|ForceExecute/1|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|Execute/0|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|CheckPeriod/1|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|RunScripts/1|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|OnScriptFinished/2|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-",
            "LogicData|RunScript/2|Method|NotApplicable|EveryPeerIndependently|CampaignAuthority|Open|-"
        };

        // NativeFile|Use|Member/arity
        //
        // Every place the decompiled game touches GameSave.game_logics. A new
        // caller is a new way to start, force or silence a timer, so it must
        // be reviewed here before a suite passes again.
        private static readonly string[] CallSiteTable =
        {
            "GameSave.cs|FieldDeclaration|-",
            "MainGame.cs|Call|Update/0",
            "SaveSlotsMenuGUI.cs|Call|Init/0",
            "SmartExpression.cs|Call|AddToBlackList/1",
            "SmartExpression.cs|Call|ForceExecute/1",
            "SmartExpression.cs|Call|ForceExecuteCond/1"
        };

        private static readonly GameLogicsMemberRow[] ParsedRows;
        private static readonly GameLogicsNativeCallSite[] ParsedCallSites;
        private static readonly GameLogicsManifestFault BuiltInFault;
        private static readonly string BuiltInFaultDetail;

        /// <summary>Every reviewed member, in table order. Empty when the built-in table is refused.</summary>
        internal static readonly IReadOnlyList<GameLogicsMemberRow> Rows;

        /// <summary>Every pinned native use of <c>game_logics</c>. Empty when the built-in table is refused.</summary>
        internal static readonly IReadOnlyList<GameLogicsNativeCallSite> NativeCallSites;

        // Parsed once. A refused table must not throw out of a type
        // initializer, which would take down whatever first touched this
        // class; it leaves both lists empty so every lookup fails closed, and
        // Validate reports why.
        static GameLogicsRuntimeManifest()
        {
            GameLogicsMemberRow[] rows;
            GameLogicsNativeCallSite[] sites;
            string detail;
            BuiltInFault = TryParseTables(MemberTable, CallSiteTable, out rows, out sites, out detail);
            BuiltInFaultDetail = detail;
            if (BuiltInFault != GameLogicsManifestFault.None)
            {
                rows = new GameLogicsMemberRow[0];
                sites = new GameLogicsNativeCallSite[0];
            }
            ParsedRows = rows;
            ParsedCallSites = sites;
            Rows = Array.AsReadOnly(ParsedRows);
            NativeCallSites = Array.AsReadOnly(ParsedCallSites);
        }

        /// <summary>The built-in member rows as written, for literal comparison by a suite.</summary>
        internal static string[] CopyMemberTable()
        {
            return (string[])MemberTable.Clone();
        }

        /// <summary>The built-in call-site rows as written, for literal comparison by a suite.</summary>
        internal static string[] CopyCallSiteTable()
        {
            return (string[])CallSiteTable.Clone();
        }

        /// <summary>The key two rows may not share: <c>NativeType|Member</c>.</summary>
        internal static string Key(string nativeType, string member)
        {
            return (nativeType ?? string.Empty) + ColumnSeparator + (member ?? string.Empty);
        }

        /// <summary>
        /// Looks up one member. A miss leaves the default row, whose every
        /// column is the refused value.
        /// </summary>
        internal static bool Find(string nativeType, string member, out GameLogicsMemberRow row)
        {
            return Find(ParsedRows, nativeType, member, out row);
        }

        /// <summary>Checks the built-in tables. Zero means accepted.</summary>
        internal static GameLogicsManifestFault Validate()
        {
            return BuiltInFault;
        }

        /// <summary>Checks the built-in tables and names the offending row.</summary>
        internal static GameLogicsManifestFault Validate(out string detail)
        {
            detail = BuiltInFaultDetail;
            return BuiltInFault;
        }

        /// <summary>
        /// Checks arbitrary tables with the rules the built-in ones must meet.
        /// It exists so a suite can prove that each rule rejects.
        /// </summary>
        internal static GameLogicsManifestFault ValidateTables(string[] memberRows, string[] callSiteRows,
            out string detail)
        {
            GameLogicsMemberRow[] rows;
            GameLogicsNativeCallSite[] sites;
            return TryParseTables(memberRows, callSiteRows, out rows, out sites, out detail);
        }

        /// <summary>
        /// Returns every native member key (<c>NativeType|Member</c>) that has
        /// no row, in input order. A null or empty entry is reported too:
        /// input this method cannot read is never treated as classified.
        /// </summary>
        internal static IReadOnlyList<string> FindUnclassified(IEnumerable<string> nativeMembers)
        {
            return FindUnclassified(ParsedRows, nativeMembers);
        }

        /// <summary>The same check against rows parsed from another table.</summary>
        internal static IReadOnlyList<string> FindUnclassified(IReadOnlyList<GameLogicsMemberRow> rows,
            IEnumerable<string> nativeMembers)
        {
            var missing = new List<string>();
            if (nativeMembers == null)
            {
                missing.Add("<no native member list>");
                return missing;
            }
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                    known.Add(rows[i].Key);
            }
            var reported = new HashSet<string>(StringComparer.Ordinal);
            foreach (string nativeMember in nativeMembers)
            {
                string key = string.IsNullOrEmpty(nativeMember) ? "<empty native member>" : nativeMember;
                if (!known.Contains(key) && reported.Add(key))
                    missing.Add(key);
            }
            return missing;
        }

        /// <summary>
        /// Returns the key of every row whose member is not in the native
        /// list: a row that outlived the member it described.
        /// </summary>
        internal static IReadOnlyList<string> FindStale(IReadOnlyList<GameLogicsMemberRow> rows,
            IEnumerable<string> nativeMembers)
        {
            var stale = new List<string>();
            var native = new HashSet<string>(StringComparer.Ordinal);
            if (nativeMembers != null)
            {
                foreach (string nativeMember in nativeMembers)
                {
                    if (!string.IsNullOrEmpty(nativeMember))
                        native.Add(nativeMember);
                }
            }
            if (rows != null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    if (!native.Contains(rows[i].Key))
                        stale.Add(rows[i].Key);
                }
            }
            return stale;
        }

        /// <summary>The number of built-in rows with the given status.</summary>
        internal static int Count(GameLogicsCoverageStatus status)
        {
            int count = 0;
            for (int i = 0; i < ParsedRows.Length; i++)
            {
                if (ParsedRows[i].Status == status)
                    count++;
            }
            return count;
        }

        /// <summary>
        /// The number of open rows that are campaign state: the members that
        /// still need an authority. Open process-local rows need none.
        /// </summary>
        internal static int CountOpenCampaignAuthority()
        {
            int count = 0;
            for (int i = 0; i < ParsedRows.Length; i++)
            {
                if (ParsedRows[i].Status == GameLogicsCoverageStatus.Open &&
                    ParsedRows[i].TargetAuthority == GameLogicsTargetAuthority.CampaignAuthority)
                {
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// One line with the size of each class of row, so a change of the
        /// table is visible wherever the line is pinned or logged.
        /// </summary>
        internal static string DescribeCoverage()
        {
            if (BuiltInFault != GameLogicsManifestFault.None)
                return "INVALID " + BuiltInFault + " " + (BuiltInFaultDetail ?? string.Empty);
            return "members=" + ParsedRows.Length +
                " open=" + Count(GameLogicsCoverageStatus.Open) +
                " partial=" + Count(GameLogicsCoverageStatus.Partial) +
                " enforced=" + Count(GameLogicsCoverageStatus.Enforced);
        }

        /// <summary>
        /// Splits a watch site into its file, relative to the product source
        /// root, and the literal token expected in that file. The path may not
        /// be absolute or climb out of the root, because a suite opens it.
        /// </summary>
        internal static bool TrySplitWatchSite(string site, out string path, out string token)
        {
            path = null;
            token = null;
            if (string.IsNullOrEmpty(site) || site.Length > MaxWatchSiteLength)
                return false;
            int separator = site.IndexOf(WatchSiteSeparator);
            if (separator <= 0 || separator != site.LastIndexOf(WatchSiteSeparator) ||
                separator == site.Length - 1)
            {
                return false;
            }
            string candidatePath = site.Substring(0, separator);
            string candidateToken = site.Substring(separator + 1);
            if (!IsSourceFilePath(candidatePath, true))
                return false;
            for (int i = 0; i < candidateToken.Length; i++)
            {
                char c = candidateToken[i];
                if (c <= ' ' || c > '~' || c == '"' || c == ColumnSeparator)
                    return false;
            }
            path = candidatePath;
            token = candidateToken;
            return true;
        }

        /// <summary>
        /// Parses and checks both tables. Nothing is returned unless every row
        /// of both tables is accepted.
        /// </summary>
        internal static GameLogicsManifestFault TryParseTables(string[] memberRows, string[] callSiteRows,
            out GameLogicsMemberRow[] rows, out GameLogicsNativeCallSite[] callSites, out string detail)
        {
            rows = null;
            callSites = null;
            detail = null;
            if (memberRows == null || callSiteRows == null)
            {
                detail = memberRows == null ? "member table" : "call-site table";
                return GameLogicsManifestFault.MissingTable;
            }
            if (memberRows.Length == 0 || memberRows.Length > MaxMemberRows)
            {
                detail = "member table has " + memberRows.Length + " rows";
                return GameLogicsManifestFault.CapacityExceeded;
            }
            if (callSiteRows.Length == 0 || callSiteRows.Length > MaxCallSiteRows)
            {
                detail = "call-site table has " + callSiteRows.Length + " rows";
                return GameLogicsManifestFault.CapacityExceeded;
            }

            var parsedRows = new GameLogicsMemberRow[memberRows.Length];
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < memberRows.Length; i++)
            {
                GameLogicsMemberRow row;
                GameLogicsManifestFault fault = TryParseMemberRow(memberRows[i], out row);
                if (fault == GameLogicsManifestFault.None)
                    fault = ValidateRow(row);
                if (fault == GameLogicsManifestFault.None && !keys.Add(row.Key))
                    fault = GameLogicsManifestFault.DuplicateMember;
                if (fault != GameLogicsManifestFault.None)
                {
                    detail = "member row " + i + ": " + (memberRows[i] ?? "<null>");
                    return fault;
                }
                parsedRows[i] = row;
            }

            var parsedSites = new GameLogicsNativeCallSite[callSiteRows.Length];
            var siteKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < callSiteRows.Length; i++)
            {
                GameLogicsNativeCallSite site;
                GameLogicsManifestFault fault = TryParseCallSite(callSiteRows[i], out site);
                if (fault == GameLogicsManifestFault.None)
                    fault = ValidateCallSite(parsedRows, site);
                if (fault == GameLogicsManifestFault.None && !siteKeys.Add(callSiteRows[i]))
                    fault = GameLogicsManifestFault.DuplicateCallSite;
                if (fault != GameLogicsManifestFault.None)
                {
                    detail = "call-site row " + i + ": " + (callSiteRows[i] ?? "<null>");
                    return fault;
                }
                parsedSites[i] = site;
            }

            rows = parsedRows;
            callSites = parsedSites;
            return GameLogicsManifestFault.None;
        }

        private static bool Find(GameLogicsMemberRow[] rows, string nativeType, string member,
            out GameLogicsMemberRow row)
        {
            row = default(GameLogicsMemberRow);
            if (rows == null || string.IsNullOrEmpty(nativeType) || string.IsNullOrEmpty(member))
                return false;
            for (int i = 0; i < rows.Length; i++)
            {
                if (string.Equals(rows[i].NativeType, nativeType, StringComparison.Ordinal) &&
                    string.Equals(rows[i].Member, member, StringComparison.Ordinal))
                {
                    row = rows[i];
                    return true;
                }
            }
            return false;
        }

        private static GameLogicsManifestFault TryParseMemberRow(string text, out GameLogicsMemberRow row)
        {
            row = default(GameLogicsMemberRow);
            if (string.IsNullOrEmpty(text) || text.Length > MaxRowLength)
                return GameLogicsManifestFault.MalformedRow;
            string[] columns = text.Split(ColumnSeparator);
            if (columns.Length != MemberColumnCount)
                return GameLogicsManifestFault.MalformedRow;

            if (!IsKnownNativeType(columns[0]))
                return GameLogicsManifestFault.UnknownNativeType;
            bool hasArity;
            if (!IsWellFormedMember(columns[1], out hasArity))
                return GameLogicsManifestFault.MalformedMember;
            GameLogicsMemberKind kind;
            if (!TryParseKind(columns[2], out kind))
                return GameLogicsManifestFault.UnknownKind;
            GameLogicsReplication replication;
            if (!TryParseReplication(columns[3], out replication))
                return GameLogicsManifestFault.UnknownReplication;
            GameLogicsWriter writer;
            if (!TryParseWriter(columns[4], out writer))
                return GameLogicsManifestFault.UnknownWriter;
            GameLogicsTargetAuthority target;
            if (!TryParseTargetAuthority(columns[5], out target))
                return GameLogicsManifestFault.UnknownTargetAuthority;
            GameLogicsCoverageStatus status;
            if (!TryParseStatus(columns[6], out status))
                return GameLogicsManifestFault.UnknownStatus;

            string site = null;
            if (!string.Equals(columns[7], NoValue, StringComparison.Ordinal))
            {
                string path;
                string token;
                if (!TrySplitWatchSite(columns[7], out path, out token))
                    return GameLogicsManifestFault.MalformedWatchSite;
                site = columns[7];
            }

            row = new GameLogicsMemberRow(columns[0], columns[1], kind, replication, writer, target, status, site);
            return GameLogicsManifestFault.None;
        }

        // The rules that tie the columns together. They are ordered from the
        // shape of the member outwards, and each one returns its own fault so
        // that no rule can hide behind another.
        private static GameLogicsManifestFault ValidateRow(GameLogicsMemberRow row)
        {
            bool isMethod = row.Kind == GameLogicsMemberKind.Method;
            if (isMethod != (row.Member.IndexOf('/') >= 0))
                return GameLogicsManifestFault.KindContradictsMember;

            // What can travel follows from what the member is: a method holds
            // nothing, a saved field is at least in the save, and unsaved
            // fields go nowhere.
            bool replicationFits;
            switch (row.Kind)
            {
                case GameLogicsMemberKind.Method:
                    replicationFits = row.Replication == GameLogicsReplication.NotApplicable;
                    break;
                case GameLogicsMemberKind.SerializedField:
                    replicationFits = row.Replication == GameLogicsReplication.TechnologySnapshotSlot ||
                        row.Replication == GameLogicsReplication.FullSaveTransferOnly;
                    break;
                case GameLogicsMemberKind.RuntimeField:
                case GameLogicsMemberKind.DerivedCache:
                    replicationFits = row.Replication == GameLogicsReplication.NotReplicated;
                    break;
                default:
                    replicationFits = false;
                    break;
            }
            if (!replicationFits)
                return GameLogicsManifestFault.ReplicationContradictsKind;

            // A cache is derived and nothing else; state that is never saved
            // cannot be campaign state; saved state is never merely derived.
            bool targetFits;
            switch (row.Kind)
            {
                case GameLogicsMemberKind.DerivedCache:
                    targetFits = row.TargetAuthority == GameLogicsTargetAuthority.DerivedLocally;
                    break;
                case GameLogicsMemberKind.RuntimeField:
                    targetFits = row.TargetAuthority == GameLogicsTargetAuthority.LocalRuntime;
                    break;
                case GameLogicsMemberKind.SerializedField:
                    targetFits = row.TargetAuthority != GameLogicsTargetAuthority.DerivedLocally;
                    break;
                default:
                    targetFits = true;
                    break;
            }
            if (!targetFits)
                return GameLogicsManifestFault.TargetContradictsKind;

            // "Only one process cares" and "the campaign must agree" cannot
            // both be true of one member, in either direction.
            bool localWriter = row.WriterToday == GameLogicsWriter.LocalProcessOnly;
            bool campaignTarget = row.TargetAuthority == GameLogicsTargetAuthority.CampaignAuthority;
            if (localWriter == campaignTarget)
                return GameLogicsManifestFault.WriterContradictsTarget;

            if (row.Status == GameLogicsCoverageStatus.Open && row.HasWatchSite)
                return GameLogicsManifestFault.OpenRowNamesWatchSite;
            if (row.Status != GameLogicsCoverageStatus.Open && !row.HasWatchSite)
                return GameLogicsManifestFault.CoveredRowMissingWatchSite;

            // Saying that the host's value wins, or that a snapshot carries
            // the member, is a claim about product code and must point at it.
            if (row.Status == GameLogicsCoverageStatus.Open &&
                (row.WriterToday == GameLogicsWriter.HostCanonical ||
                 row.Replication == GameLogicsReplication.TechnologySnapshotSlot))
            {
                return GameLogicsManifestFault.CanonicalClaimWithoutSite;
            }

            if (!campaignTarget && row.Status != GameLogicsCoverageStatus.Open)
                return GameLogicsManifestFault.LocalMemberClaimsCoverage;

            if (row.Status == GameLogicsCoverageStatus.Enforced &&
                row.WriterToday != GameLogicsWriter.HostCanonical)
            {
                return GameLogicsManifestFault.EnforcedWithoutCanonicalWriter;
            }

            return GameLogicsManifestFault.None;
        }

        private static GameLogicsManifestFault TryParseCallSite(string text, out GameLogicsNativeCallSite site)
        {
            site = default(GameLogicsNativeCallSite);
            if (string.IsNullOrEmpty(text) || text.Length > MaxRowLength)
                return GameLogicsManifestFault.MalformedCallSite;
            string[] columns = text.Split(ColumnSeparator);
            if (columns.Length != CallSiteColumnCount || !IsSourceFilePath(columns[0], false))
                return GameLogicsManifestFault.MalformedCallSite;
            GameLogicsNativeUse use;
            if (!TryParseUse(columns[1], out use))
                return GameLogicsManifestFault.UnknownCallSiteUse;
            string member = null;
            if (!string.Equals(columns[2], NoValue, StringComparison.Ordinal))
            {
                bool hasArity;
                if (!IsWellFormedMember(columns[2], out hasArity))
                    return GameLogicsManifestFault.MalformedCallSite;
                member = columns[2];
            }
            site = new GameLogicsNativeCallSite(columns[0], use, member);
            return GameLogicsManifestFault.None;
        }

        // A pinned call is only useful if the method it reaches has been
        // classified, so each call must resolve to a GameLogics method row.
        private static GameLogicsManifestFault ValidateCallSite(GameLogicsMemberRow[] rows,
            GameLogicsNativeCallSite site)
        {
            if (site.Use == GameLogicsNativeUse.FieldDeclaration)
            {
                return site.Member.Length == 0
                    ? GameLogicsManifestFault.None
                    : GameLogicsManifestFault.CallSiteMemberUnclassified;
            }
            GameLogicsMemberRow row;
            if (!Find(rows, GameLogicsType, site.Member, out row) || row.Kind != GameLogicsMemberKind.Method)
                return GameLogicsManifestFault.CallSiteMemberUnclassified;
            return GameLogicsManifestFault.None;
        }

        private static bool IsKnownNativeType(string value)
        {
            return string.Equals(value, GameLogicsType, StringComparison.Ordinal) ||
                string.Equals(value, LogicDataType, StringComparison.Ordinal);
        }

        // A native identifier, or ".ctor", optionally followed by "/" and a
        // one-digit parameter count.
        private static bool IsWellFormedMember(string value, out bool hasArity)
        {
            hasArity = false;
            if (string.IsNullOrEmpty(value) || value.Length > MaxMemberLength)
                return false;
            int slash = value.IndexOf('/');
            string name = value;
            if (slash >= 0)
            {
                if (slash != value.Length - 2 || value[slash + 1] < '0' || value[slash + 1] > '9')
                    return false;
                name = value.Substring(0, slash);
                hasArity = true;
            }
            if (string.Equals(name, ".ctor", StringComparison.Ordinal))
                return hasArity;
            if (name.Length == 0 || (name[0] >= '0' && name[0] <= '9'))
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_';
                if (!allowed)
                    return false;
            }
            return true;
        }

        private static bool IsSourceFilePath(string value, bool allowDirectories)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= SourceFileSuffix.Length ||
                !value.EndsWith(SourceFileSuffix, StringComparison.Ordinal))
            {
                return false;
            }
            char previous = '/';
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.' ||
                    (allowDirectories && c == '/');
                if (!allowed)
                    return false;
                // No empty segment and no segment that starts with a dot, so
                // neither a leading "/", "//" nor "../" can appear.
                if (previous == '/' && (c == '/' || c == '.'))
                    return false;
                previous = c;
            }
            return true;
        }

        // The column vocabularies are spelled out. The framework's generic
        // enum parser would also accept numbers and the refused name.
        private static bool TryParseKind(string text, out GameLogicsMemberKind kind)
        {
            switch (text)
            {
                case "SerializedField": kind = GameLogicsMemberKind.SerializedField; return true;
                case "RuntimeField": kind = GameLogicsMemberKind.RuntimeField; return true;
                case "DerivedCache": kind = GameLogicsMemberKind.DerivedCache; return true;
                case "Method": kind = GameLogicsMemberKind.Method; return true;
                default: kind = GameLogicsMemberKind.None; return false;
            }
        }

        private static bool TryParseReplication(string text, out GameLogicsReplication replication)
        {
            switch (text)
            {
                case "TechnologySnapshotSlot": replication = GameLogicsReplication.TechnologySnapshotSlot; return true;
                case "FullSaveTransferOnly": replication = GameLogicsReplication.FullSaveTransferOnly; return true;
                case "NotReplicated": replication = GameLogicsReplication.NotReplicated; return true;
                case "NotApplicable": replication = GameLogicsReplication.NotApplicable; return true;
                default: replication = GameLogicsReplication.None; return false;
            }
        }

        private static bool TryParseWriter(string text, out GameLogicsWriter writer)
        {
            switch (text)
            {
                case "EveryPeerIndependently": writer = GameLogicsWriter.EveryPeerIndependently; return true;
                case "HostCanonical": writer = GameLogicsWriter.HostCanonical; return true;
                case "LocalProcessOnly": writer = GameLogicsWriter.LocalProcessOnly; return true;
                default: writer = GameLogicsWriter.None; return false;
            }
        }

        private static bool TryParseTargetAuthority(string text, out GameLogicsTargetAuthority target)
        {
            switch (text)
            {
                case "CampaignAuthority": target = GameLogicsTargetAuthority.CampaignAuthority; return true;
                case "LocalRuntime": target = GameLogicsTargetAuthority.LocalRuntime; return true;
                case "DerivedLocally": target = GameLogicsTargetAuthority.DerivedLocally; return true;
                default: target = GameLogicsTargetAuthority.None; return false;
            }
        }

        private static bool TryParseStatus(string text, out GameLogicsCoverageStatus status)
        {
            switch (text)
            {
                case "Open": status = GameLogicsCoverageStatus.Open; return true;
                case "Partial": status = GameLogicsCoverageStatus.Partial; return true;
                case "Enforced": status = GameLogicsCoverageStatus.Enforced; return true;
                default: status = GameLogicsCoverageStatus.None; return false;
            }
        }

        private static bool TryParseUse(string text, out GameLogicsNativeUse use)
        {
            switch (text)
            {
                case "Call": use = GameLogicsNativeUse.Call; return true;
                case "FieldDeclaration": use = GameLogicsNativeUse.FieldDeclaration; return true;
                default: use = GameLogicsNativeUse.None; return false;
            }
        }
    }
}
