using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How a field that identifies a peer stops identifying it. The class is the
    /// reviewed intent for the field; <see cref="PeerOwnedStore.ReleasedOn"/> says
    /// which triggers reach it today, and <see cref="PeerOwnedStore.KnownGap"/>
    /// marks the rows where today's behaviour falls short of the class.
    /// </summary>
    public enum PeerStoreReleaseClass : byte
    {
        /// <summary>Refused. A row without a reviewed class is not a classification.</summary>
        None = 0,

        /// <summary>
        /// The departing peer's entry must be removed when that peer is released,
        /// whether it left visibly or was declared lost.
        /// </summary>
        PerPeerRelease = 1,

        /// <summary>
        /// The field drops a stale peer by its own logic (expiry, validation against
        /// admission or the roster, the end of the flow that set it) and needs no
        /// release hook. The pinned statement is the one that prunes.
        /// </summary>
        SelfPruning = 2,

        /// <summary>
        /// The field is cleared or replaced with the session, the world-entry attempt
        /// or the session binding, and is deliberately not released per peer.
        /// </summary>
        SessionScoped = 3,

        /// <summary>
        /// The field keeps a departed peer's entry on purpose (a tombstone, a quota,
        /// a campaign-scoped record). The rationale says why forgetting it is unsafe.
        /// </summary>
        RetainedByDesign = 4,

        /// <summary>
        /// The declaration matches the audit by type or name but does not identify a
        /// session peer (a lobby id, an object key, a counter, a delegate).
        /// </summary>
        NotPeerKeyed = 5,

        /// <summary>
        /// The field is a member of a record (a message, key, lease or table entry).
        /// It has no lifetime of its own: whoever holds the record releases it. The
        /// catalog does not trace record instances; the rationale names the holder
        /// where one is known.
        /// </summary>
        CarriedByRecord = 6
    }

    /// <summary>
    /// The events that can end a peer's ownership of state. A row lists the triggers
    /// that reach its field today, so a missing flag is a statement, not an omission.
    /// </summary>
    [Flags]
    public enum PeerStoreTrigger : byte
    {
        None = 0,

        /// <summary>Steam reported the peer leaving, disconnecting or being kicked.</summary>
        VisibleLeave = 1,

        /// <summary>The liveness ladder or a terminal Steam failure declared the peer lost.</summary>
        SilentLoss = 2,

        /// <summary>The lobby session, the owning sync component or the owning screen was torn down or reset.</summary>
        SessionTeardown = 4,

        /// <summary>A world-entry or load attempt began, or the world context changed.</summary>
        WorldLoad = 8,

        /// <summary>A new lobby or session binding (a different session tuple) was observed.</summary>
        EpochChange = 16
    }

    /// <summary>Which of the two audited declaration shapes a row describes.</summary>
    public enum PeerStoreKind : byte
    {
        /// <summary>Refused.</summary>
        None = 0,

        /// <summary>A generic collection or array whose type arguments name a Steam identity.</summary>
        Collection = 1,

        /// <summary>A single Steam identity held in a field.</summary>
        Scalar = 2
    }

    /// <summary>
    /// One reviewed declaration. Rows are keyed by source file and qualified field
    /// name, never by line number, so unrelated edits do not invalidate them, and a
    /// renamed or removed field does.
    /// </summary>
    public sealed class PeerOwnedStore
    {
        internal PeerOwnedStore(
            PeerStoreKind kind,
            string sourceFile,
            string field,
            PeerStoreReleaseClass releaseClass,
            PeerStoreTrigger releasedOn,
            string releaseFile,
            string releaseMethodToken,
            string releaseStatementToken,
            string rationale,
            bool knownGap)
        {
            Kind = kind;
            SourceFile = sourceFile ?? string.Empty;
            Field = field ?? string.Empty;
            Class = releaseClass;
            ReleasedOn = releasedOn;
            ReleaseFile = releaseFile ?? string.Empty;
            ReleaseMethodToken = releaseMethodToken ?? string.Empty;
            ReleaseStatementToken = releaseStatementToken ?? string.Empty;
            Rationale = rationale ?? string.Empty;
            KnownGap = knownGap;
        }

        public PeerStoreKind Kind { get; }

        /// <summary>Declaring file, relative to the source root, with forward slashes.</summary>
        public string SourceFile { get; }

        /// <summary>
        /// <c>DeclaringType.member</c>, using the innermost declaring type. The type is
        /// part of the key because one file can declare the same member name twice.
        /// </summary>
        public string Field { get; }

        public PeerStoreReleaseClass Class { get; }

        /// <summary>The triggers that reach this field today.</summary>
        public PeerStoreTrigger ReleasedOn { get; }

        /// <summary>File that holds the pinned release statement; empty when no release exists.</summary>
        public string ReleaseFile { get; }

        /// <summary>Text that starts the method containing the release; unique in its file.</summary>
        public string ReleaseMethodToken { get; }

        /// <summary>Text of the statement inside that method which releases, prunes or replaces the field.</summary>
        public string ReleaseStatementToken { get; }

        /// <summary>Why the row has its class, and for a gap what is missing.</summary>
        public string Rationale { get; }

        /// <summary>
        /// Today's behaviour does not meet the class. A gap is recorded rather than
        /// hidden so the audit is green at the commit that introduced it and closing
        /// the gap is a deliberate edit.
        /// </summary>
        public bool KnownGap { get; }

        public bool HasReleaseSite => ReleaseFile.Length != 0;

        internal PeerOwnedStore WithKind(PeerStoreKind kind) =>
            new PeerOwnedStore(
                kind,
                SourceFile,
                Field,
                Class,
                ReleasedOn,
                ReleaseFile,
                ReleaseMethodToken,
                ReleaseStatementToken,
                Rationale,
                KnownGap);
    }

    /// <summary>
    /// The reviewed inventory of every field the source audit can recognise as able
    /// to hold a peer's identity: collections and arrays whose type names a Steam
    /// identity, Steam identity fields, and 64-bit fields with a peer-sounding name.
    /// An identity under another name or inside a wrapper record is not inventoried;
    /// in particular, it does not discover <c>CharacterActorContext</c> fields or
    /// a typed <c>List&lt;Record&gt;</c> whose record carries the actor.
    ///
    /// Releasing a peer used to be a hand-written step list with nothing that failed
    /// when a new peer-keyed store was added beside it, so each new store was one
    /// more thing a departed, kicked or lost peer could leave behind. This catalog
    /// turns that inventory into a contract: a source audit requires a row for every
    /// declaration it can see, requires each row to still resolve to a declaration,
    /// and requires each pinned release statement to still exist. A new store
    /// therefore cannot land without someone deciding how it is released.
    ///
    /// The catalog is data only. Nothing in the running mod reads it, so adding it
    /// changes no behaviour; it classifies what the code does today, including the
    /// places where that is not enough.
    /// </summary>
    public static class PeerOwnedStoreCatalog
    {
        /// <summary>Upper bound for a release token, so a row pins a statement and not a paragraph.</summary>
        public const int MaxTokenLength = 240;

        /// <summary>Upper bound for a rationale, so a row stays a reason and not a design document.</summary>
        public const int MaxRationaleLength = 400;

        private const PeerStoreTrigger Leave = PeerStoreTrigger.VisibleLeave;
        private const PeerStoreTrigger Loss = PeerStoreTrigger.SilentLoss;
        private const PeerStoreTrigger Teardown = PeerStoreTrigger.SessionTeardown;
        private const PeerStoreTrigger Load = PeerStoreTrigger.WorldLoad;
        private const PeerStoreTrigger Epoch = PeerStoreTrigger.EpochChange;

        /// <summary>Both ways a peer can go: a release that covers only one of them is a gap.</summary>
        private const PeerStoreTrigger Departure = Leave | Loss;

        private const PeerStoreTrigger AllTriggers = Leave | Loss | Teardown | Load | Epoch;

        private const string WireRecord =
            "Field of a wire record or decoded snapshot. It lives only as long as the frame or " +
            "snapshot instance that carries it.";
        private const string PersistedRecord =
            "Field of a persisted campaign record. It names a character owner in saved data " +
            "rather than a live session peer and must survive a departure.";
        private const string ValueRecord =
            "Field of a value record, key, scope or capability token. It has no lifetime of its " +
            "own and goes away when its holder drops the record.";
        private const string PlayerWidget =
            "Field of a UI row or widget bound to one player; destroyed with that widget.";
        private const string LobbyIdentity =
            "A lobby identity, not a lobby member.";
        private const string CallbackDelegate =
            "A callback delegate. It stores no peer identity of its own.";
        private const string ScratchBuffer =
            "Scratch buffer cleared at the start of every pass that fills it.";
        private const string GenerationCounter =
            "A generation counter that pairs with a peer field; it is not a peer identity.";
        private const string BrowserState =
            "Server-browser or invite-screen state about lobbies and friends that are not session " +
            "peers; it exists outside a session.";
        private const string SequenceRelease =
            "Forgotten for the released origin by the lane's release hook, which the shared " +
            "release calls on the live receiver, and replaced whole when the session tuple " +
            "or host-issued world generation changes. With no live receiver the entry stays " +
            "until one of those changes.";
        private const string CraftSequenceRelease =
            "Forgotten for the departed sender by CraftSync.OnPeerLeftLobby, and replaced whole " +
            "when the session tuple changes. Only the current receiver that has adopted the " +
            "retained state forgets it: with no CraftSync instance, or before its first context " +
            "capture, the entry stays until the tuple changes.";
        private const string DepartedMemberRecords =
            "Dropped by ForgetDepartedMember, which the visible leave calls directly and the silent-loss " +
            "path calls after the shared release; cleared when a lobby is left, created or entered. The " +
            "shared release does not drop it: an admission rollback reuses that release for a deferred member.";
        private const string SleepRelease =
            "Released by NotifySleepPeerLeft, which the visible leave and the silent-loss path both " +
            "call. The host's sleep quorum and wake barrier count only members whose session is not " +
            "released, so a lost member that Steam still lists no longer holds the vote.";
        private const string SleepFloorRelease =
            "Released by NotifySleepPeerLeft on the host, through Forget, when the member's session leaves. " +
            "A member that rejoins after a restart starts its sequence at 1 again and must not be refused by " +
            "its old floor. A member that rejoins without restarting keeps its own counter.";
        private const string WarningThrottle =
            "Warning throttle keyed by peer and packet kind. It is deliberately not released per " +
            "peer, so a flapping peer cannot flood the log; both transport session boundaries " +
            "clear it.";
        private const string NotWiredYet =
            "Phase B table that nothing in the running mod owns an instance of yet, so no trigger " +
            "reaches it. Whoever wires it must release the peer through the table's own removal " +
            "method and pin that call here.";

        private const string HeadLedgerSlot =
            "Slot of the interim per-epoch head ledger, which nothing in the running mod owns an " +
            "instance of yet. TryRevoke ends an actor's admission but keeps its slot on purpose, " +
            "so a rejoin in the same epoch cannot start below the head it left with. The table " +
            "is bounded by the roster size and dropped with the ledger.";
        private const string HeadsNoticeCopy =
            "Private copy inside a decoded heads notice, one entry per actor the host listed. It " +
            "lives only as long as the notice instance that carries it.";
        private const string SkipDecisionRecord =
            "Field of the decision value a skip arbiter or skip view returns for one input. It " +
            "has no lifetime of its own and goes away when the caller drops the decision. The skip " +
            "handler in SkipIntroCutscene.cs acts on them at once and keeps none of them.";

        private static readonly ReleaseSite NoSite = new ReleaseSite(string.Empty, string.Empty, string.Empty);

        private static readonly PeerOwnedStore[] collections =
            Stamp(PeerStoreKind.Collection, BuildCollections());

        private static readonly PeerOwnedStore[] scalars =
            Stamp(PeerStoreKind.Scalar, BuildScalars());

        private static readonly PeerOwnedStore[] all = Concat(collections, scalars);

        private static readonly Dictionary<string, PeerOwnedStore> byKey = Index(all);

        /// <summary>Generic collections and arrays whose type arguments name a Steam identity.</summary>
        public static IReadOnlyList<PeerOwnedStore> Collections { get; } = Array.AsReadOnly(collections);

        /// <summary>Single Steam identities held in a field.</summary>
        public static IReadOnlyList<PeerOwnedStore> Scalars { get; } = Array.AsReadOnly(scalars);

        /// <summary>Every row: the collections followed by the scalars.</summary>
        public static IReadOnlyList<PeerOwnedStore> All { get; } = Array.AsReadOnly(all);

        /// <summary>Number of rows whose behaviour is recorded as short of their class.</summary>
        public static int KnownGapCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].KnownGap)
                        count++;
                }

                return count;
            }
        }

        /// <summary>
        /// Looks a row up by its declaring file and qualified field name. An unknown
        /// declaration yields <c>false</c> and a null row; it is never classified by
        /// guessing.
        /// </summary>
        public static bool TryGet(string sourceFile, string field, out PeerOwnedStore store)
        {
            store = null;
            if (string.IsNullOrEmpty(sourceFile) || string.IsNullOrEmpty(field))
                return false;
            return byKey.TryGetValue(MakeKey(sourceFile, field), out store);
        }

        /// <summary>One line for diagnostics: how much is classified and how much is still open.</summary>
        public static string DescribeCoverage() =>
            "peer_stores collections=" + collections.Length +
            " scalars=" + scalars.Length +
            " known_gaps=" + KnownGapCount;

        /// <summary>
        /// Checks the shipped rows against the catalog's own rules. A failure names
        /// the first offending row so the edit that caused it is easy to find.
        /// </summary>
        public static bool Validate(out string error) => ValidateRows(all, out error);

        /// <summary>
        /// The rules a set of rows must satisfy. Separate from <see cref="Validate"/>
        /// so the rules themselves can be exercised with rows that must be refused.
        /// </summary>
        internal static bool ValidateRows(IReadOnlyList<PeerOwnedStore> rows, out string error)
        {
            error = null;
            if (rows == null)
            {
                error = "the row list is null";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                PeerOwnedStore row = rows[i];
                if (row == null)
                {
                    error = "row " + i + " is null";
                    return false;
                }

                string problem = DescribeProblem(row);
                if (problem != null)
                {
                    error = row.SourceFile + " " + row.Field + ": " + problem;
                    return false;
                }

                if (!seen.Add(MakeKey(row.SourceFile, row.Field)))
                {
                    error = row.SourceFile + " " + row.Field + ": declared more than once";
                    return false;
                }
            }

            return true;
        }

        private static string DescribeProblem(PeerOwnedStore row)
        {
            if (row.Kind != PeerStoreKind.Collection && row.Kind != PeerStoreKind.Scalar)
                return "the row has no kind";
            if (!IsRelativeSourcePath(row.SourceFile))
                return "the source file must be a forward-slash path relative to the source root";
            if (!IsQualifiedField(row.Field))
                return "the field must be written as DeclaringType.member";
            if ((row.ReleasedOn & ~AllTriggers) != 0)
                return "the triggers contain an undefined flag";

            bool hasSite = row.ReleaseFile.Length != 0 ||
                row.ReleaseMethodToken.Length != 0 ||
                row.ReleaseStatementToken.Length != 0;
            if (hasSite)
            {
                if (!IsRelativeSourcePath(row.ReleaseFile))
                    return "the release file must be a forward-slash path relative to the source root";
                if (!IsToken(row.ReleaseMethodToken))
                    return "the release method token must be one trimmed, bounded line";
                if (!IsToken(row.ReleaseStatementToken))
                    return "the release statement token must be one trimmed, bounded line";
            }

            if (row.Rationale.Length > MaxRationaleLength ||
                row.Rationale != row.Rationale.Trim() ||
                row.Rationale.IndexOf('\n') >= 0 ||
                row.Rationale.IndexOf('\r') >= 0)
            {
                return "the rationale must be one trimmed, bounded line";
            }

            bool claimsDeparture = (row.ReleasedOn & Departure) != 0;
            bool hasRationale = row.Rationale.Length != 0;
            if (row.KnownGap && !hasRationale)
                return "a known gap must say what is missing";

            switch (row.Class)
            {
                case PeerStoreReleaseClass.PerPeerRelease:
                    if (!row.KnownGap && (row.ReleasedOn & Departure) != Departure)
                        return "a per-peer release must cover both the visible leave and the silent loss, or be a known gap";
                    return RequireSiteWhenReleased(row, hasSite);

                case PeerStoreReleaseClass.SelfPruning:
                    if (!hasRationale)
                        return "a self-pruning row must say what prunes it";
                    if (!hasSite)
                        return "a self-pruning row must pin the statement that prunes";
                    return null;

                case PeerStoreReleaseClass.SessionScoped:
                    if (claimsDeparture)
                        return "a session-scoped row cannot claim a per-peer trigger";
                    if (!row.KnownGap && row.ReleasedOn == PeerStoreTrigger.None)
                        return "a session-scoped row must name the boundary that clears it, or be a known gap";
                    return RequireSiteWhenReleased(row, hasSite);

                case PeerStoreReleaseClass.RetainedByDesign:
                    if (!hasRationale)
                        return "a retained row must say why forgetting it is unsafe";
                    if (row.KnownGap)
                        return "a retained row is a decision, not a gap";
                    if (claimsDeparture)
                        return "a retained row cannot claim a per-peer trigger";
                    return RequireSiteWhenReleased(row, hasSite);

                case PeerStoreReleaseClass.NotPeerKeyed:
                case PeerStoreReleaseClass.CarriedByRecord:
                    if (!hasRationale)
                        return "the row must say why it is not a peer-owned store";
                    if (row.KnownGap)
                        return "a row that owns no release cannot be a gap";
                    if (row.ReleasedOn != PeerStoreTrigger.None || hasSite)
                        return "a row that owns no release cannot claim a trigger or a release site";
                    return null;

                default:
                    return "the row has no reviewed class";
            }
        }

        /// <summary>
        /// A claimed trigger without a pinned statement cannot be audited, and a
        /// pinned statement without a trigger claims nothing, so the two go together.
        /// </summary>
        private static string RequireSiteWhenReleased(PeerOwnedStore row, bool hasSite)
        {
            if (row.ReleasedOn != PeerStoreTrigger.None && !hasSite)
                return "a row that claims a trigger must pin the statement that releases";
            if (row.ReleasedOn == PeerStoreTrigger.None && hasSite)
                return "a row that pins a release statement must name the trigger that reaches it";
            return null;
        }

        private static bool IsRelativeSourcePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaxTokenLength)
                return false;
            if (!path.EndsWith(".cs", StringComparison.Ordinal))
                return false;
            if (path[0] == '/' || path.IndexOf('\\') >= 0 || path.IndexOf(':') >= 0)
                return false;
            string[] parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part == "." || part == ".." || part != part.Trim())
                    return false;
            }

            return true;
        }

        private static bool IsQualifiedField(string field)
        {
            if (string.IsNullOrEmpty(field))
                return false;
            int dot = field.IndexOf('.');
            if (dot <= 0 || dot != field.LastIndexOf('.') || dot == field.Length - 1)
                return false;
            return IsIdentifier(field, 0, dot) && IsIdentifier(field, dot + 1, field.Length);
        }

        private static bool IsIdentifier(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > start))
                    return false;
            }

            return end > start;
        }

        private static bool IsToken(string token)
        {
            return !string.IsNullOrEmpty(token) &&
                token.Length <= MaxTokenLength &&
                token == token.Trim() &&
                token.IndexOf('\n') < 0 &&
                token.IndexOf('\r') < 0;
        }

        private static string MakeKey(string sourceFile, string field) => sourceFile + "\n" + field;

        private static PeerOwnedStore[] Stamp(PeerStoreKind kind, PeerOwnedStore[] rows)
        {
            var stamped = new PeerOwnedStore[rows.Length];
            for (int i = 0; i < rows.Length; i++)
                stamped[i] = rows[i].WithKind(kind);
            return stamped;
        }

        private static PeerOwnedStore[] Concat(PeerOwnedStore[] first, PeerOwnedStore[] second)
        {
            var joined = new PeerOwnedStore[first.Length + second.Length];
            Array.Copy(first, 0, joined, 0, first.Length);
            Array.Copy(second, 0, joined, first.Length, second.Length);
            return joined;
        }

        /// <summary>
        /// A duplicate key keeps the first row. <see cref="Validate"/> reports the
        /// duplicate; the lookup must not throw while the type is initializing.
        /// </summary>
        private static Dictionary<string, PeerOwnedStore> Index(PeerOwnedStore[] rows)
        {
            var index = new Dictionary<string, PeerOwnedStore>(rows.Length, StringComparer.Ordinal);
            for (int i = 0; i < rows.Length; i++)
            {
                string key = MakeKey(rows[i].SourceFile, rows[i].Field);
                if (!index.ContainsKey(key))
                    index.Add(key, rows[i]);
            }

            return index;
        }

        /// <summary>The statement a row pins: where it is, which method holds it, and its text.</summary>
        private sealed class ReleaseSite
        {
            internal readonly string File;
            internal readonly string MethodToken;
            internal readonly string StatementToken;

            internal ReleaseSite(string file, string methodToken, string statementToken)
            {
                File = file;
                MethodToken = methodToken;
                StatementToken = statementToken;
            }
        }

        private static ReleaseSite Site(string file, string methodToken, string statementToken) =>
            new ReleaseSite(file, methodToken, statementToken);

        private static PeerOwnedStore Row(
            string sourceFile,
            string field,
            PeerStoreReleaseClass releaseClass,
            PeerStoreTrigger releasedOn,
            ReleaseSite site,
            string rationale,
            bool knownGap)
        {
            return new PeerOwnedStore(
                PeerStoreKind.None,
                sourceFile,
                field,
                releaseClass,
                releasedOn,
                site.File,
                site.MethodToken,
                site.StatementToken,
                rationale,
                knownGap);
        }

        /// <summary>The peer's entry is removed when the peer is released.</summary>
        private static PeerOwnedStore Released(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site) =>
            Row(sourceFile, field, PeerStoreReleaseClass.PerPeerRelease, releasedOn, site, string.Empty, false);

        private static PeerOwnedStore Released(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string note) =>
            Row(sourceFile, field, PeerStoreReleaseClass.PerPeerRelease, releasedOn, site, note, false);

        /// <summary>The peer's entry should be removed on release and today is not, or not on every path.</summary>
        private static PeerOwnedStore ReleasedGap(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string gap) =>
            Row(sourceFile, field, PeerStoreReleaseClass.PerPeerRelease, releasedOn, site, gap, true);

        /// <summary>The field prunes a stale peer by itself; the site is the pruning statement.</summary>
        private static PeerOwnedStore Pruned(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string rationale) =>
            Row(sourceFile, field, PeerStoreReleaseClass.SelfPruning, releasedOn, site, rationale, false);

        private static PeerOwnedStore PrunedGap(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string gap) =>
            Row(sourceFile, field, PeerStoreReleaseClass.SelfPruning, releasedOn, site, gap, true);

        /// <summary>The field is cleared or replaced at a session boundary, not per peer.</summary>
        private static PeerOwnedStore Scoped(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site) =>
            Row(sourceFile, field, PeerStoreReleaseClass.SessionScoped, releasedOn, site, string.Empty, false);

        private static PeerOwnedStore Scoped(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string note) =>
            Row(sourceFile, field, PeerStoreReleaseClass.SessionScoped, releasedOn, site, note, false);

        private static PeerOwnedStore ScopedGap(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string gap) =>
            Row(sourceFile, field, PeerStoreReleaseClass.SessionScoped, releasedOn, site, gap, true);

        /// <summary>The field keeps a departed peer's entry on purpose.</summary>
        private static PeerOwnedStore Retained(
            string sourceFile, string field, PeerStoreTrigger releasedOn, ReleaseSite site, string rationale) =>
            Row(sourceFile, field, PeerStoreReleaseClass.RetainedByDesign, releasedOn, site, rationale, false);

        /// <summary>The declaration does not identify a session peer.</summary>
        private static PeerOwnedStore NotPeer(string sourceFile, string field, string rationale) =>
            Row(sourceFile, field, PeerStoreReleaseClass.NotPeerKeyed, PeerStoreTrigger.None, NoSite, rationale, false);

        /// <summary>The field is a member of a record that its holder releases.</summary>
        private static PeerOwnedStore Carried(string sourceFile, string field, string rationale) =>
            Row(sourceFile, field, PeerStoreReleaseClass.CarriedByRecord, PeerStoreTrigger.None, NoSite, rationale, false);

        private static PeerOwnedStore[] BuildCollections() => new[]
        {
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.Materialization.cs",
                "WarmHostStartFacts.Roster",
                "Roster of the one-shot warmed host-start facts. The entry is used at most once, for exactly the " +
                "same receipt, roster and host, and is replaced by the next warm-up or dropped by its use."),
            Pruned("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.lastRelayedLines",
                PeerStoreTrigger.None,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "private void HandleRemoteSpeechBubble(CSteamID senderID, string speakerId, string bubbleText)",
                    "lastRelayedLines.Clear();"),
                "The last relayed ambient line each sender showed here, so its next line replaces it. A sender's " +
                "entry goes with its next line, and the table is cleared whenever it reaches 64 entries."),
            Scoped("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.relayedContextualCopies",
                PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "public void ResetState()",
                    "relayedContextualCopies.Clear();"),
                "The relayed copy of each sender's open contextual line, removed when that sender's bubble " +
                "closes and cleared with the dialogue state. A departed sender's copy stays until then: one per member."),
            Pruned("Multiplayer/Session/GameLoadSync.PartyLoadingHold.cs", "GameLoadSync.partyLoadingHoldPeers",
                PeerStoreTrigger.None,
                Site("Multiplayer/Session/GameLoadSync.PartyLoadingHold.cs",
                    "private void ClearPartyLoadingHold()",
                    "partyLoadingHoldPeers.Clear();"),
                "The members the host's opening hold waits for, taken when the hold begins. A member that left " +
                "is no longer waited for (the settle check reads the live lobby), and the list is cleared when the " +
                "hold ends or resets."),
            Scoped("Network/Session/PartyReload.cs", "PartyReload.expectedMembers",
                PeerStoreTrigger.WorldLoad,
                Site("Network/Session/PartyReload.cs",
                    "private static void StartHost(SaveSlotsMenuGUI menu, string file, string label)",
                    "expectedMembers.Clear();"),
                "The members the host's in-game load waits to come back, taken when that load starts and replaced " +
                "by the next one. A member that does not come back ends the wait at its deadline."),
            Released("Network/Steam/SteamFrameCache.cs", "SteamFrameCache.Members",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamLobbyManager.cs",
                    "private void OnLobbyChatUpdate(LobbyChatUpdate_t callback)",
                    "SteamFrameCache.InvalidateMembers();"),
                "A per-frame copy of Steam's own ordered member list for the queried lobby, rebuilt at most once per frame. " +
                "Steam's callback dispatch, its member-change callback, entering a lobby and leaving it clear it at once, so a " +
                "departed member is never reported current after the callback that reports the departure."),
            Carried("Multiplayer/Progression/SceneFollowPoint.cs", "SceneFollowPoint.participants",
                "The players the scene's follow point has moved or admitted, the runner included (decisions 87-88). It lives in " +
                "the scene's SceneTeleportState: a scene close (scene end, session reset, the runner leaving) clears it, and a " +
                "departing participant is removed (OnPlayerLeft). It holds one entry per member and only refuses a second move."),
            Carried("Multiplayer/Progression/SceneTeleportPolicy.cs", "SceneTeleportState.locks",
                "The last teleport lock each runner sent, keyed by runner, for the lock on joining (decision 86). It lives in the " +
                "scene's SceneTeleportState: a new scene keeps only its runner's entry and a close clears them all. It holds one " +
                "entry per member."),
            NotPeer("Multiplayer/World/ZoneNavSync.Events.cs", "ZoneNavSync.TeleportLockObserved",
                CallbackDelegate),
            NotPeer("Multiplayer/Progression/SceneTeleportSeams.cs", "SceneTeleportSeams.ParticipantJoinedHook",
                CallbackDelegate),
            NotPeer("Multiplayer/Progression/SceneTeleportSeams.cs", "SceneTeleportSeams.SceneEndedHook",
                CallbackDelegate),

            Carried("Multiplayer/Progression/QuestSync.Events.cs", "QuestSync.refusedQuestLifecycleFramesFrom",
                "The peers already logged for a refused member quest task, start or end frame, one line each. It lives with the " +
                "session's QuestSync and is cleared with the session; it holds one entry per peer and only suppresses a repeat log line."),
            Carried("Multiplayer/Progression/TechSync.EventAdmission.cs", "TechSync.peersRefusedAsAdvanceSender",
                "The peers already logged for a presentation-advance frame that was not the host's, one line each. It is " +
                "cleared with the session's observers and holds one entry per peer; it only suppresses a repeat log line."),
            Carried("Patches/Online/Progression/AchievementRelayPatches.cs",
                "UnlockInvocation.EligiblePeers",
                "The immutable recipients eligible for one newly completed host achievement. The invocation snapshots " +
                "them immediately before the native platform callback and is dropped by that callback's finalizer."),
            Retained("Multiplayer/Progression/AchievementRelayPolicy.cs", "AchievementRelayLedger.pending",
                PeerStoreTrigger.None, NoSite,
                "The host's retry deliveries for each platform achievement, frozen to accounts admitted when it " +
                "completed. A departure does not erase an undelivered entitlement: sending refuses until that exact " +
                "account is admitted again. Accepted sends remove it; Disable clears it at session teardown or epoch change."),
            Retained("Multiplayer/Gameplay/CombatSync.FloorDrops.cs", "CombatSync.floorDropReservations", PeerStoreTrigger.None, NoSite,
                "The reserved member of each floor drop (decision 104). It outlives the killer's departure from the floor or the lobby, " +
                "and it ends when the drop is removed. Session memory only; cleared when combat sync is enabled (ResetFloorDropState)."),
            Retained("Multiplayer/Progression/FloorDropRules.cs", "FloorKillRecord.killers", PeerStoreTrigger.None, NoSite,
                "The killer named by each relayed lethal verdict per floor slot (decision DX). It outlives the killer's departure, so a " +
                "reserved drop still matches its killer; bounded and cleared when combat sync is enabled (ResetFloorDropState)."),
            Retained("Multiplayer/Gameplay/DropClaimPolicy.cs", "DropClaimTable.reservedDrops", PeerStoreTrigger.None, NoSite,
                "The reserved member of a floor drop in the host's claim table (decision 104). A reservation is not a grant: it is " +
                "never offered at a bind, it outlives the killer's departure, and it ends when the drop is removed."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.FloorRegistryClaim",
                "The floor registry claim route (note DX), a delegate bound once when combat sync is enabled. It is not state, " +
                "and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.FloorRegistryPartialCollect",
                "The host's floor registry arbitration of a partial collect (d-wgo7c), a delegate bound once with the floor registry. " +
                "It is not state, and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.dropCollectReceipt",
                "The host's drop collect receipt hook, bound once by the campaign glue at install. It is a delegate, not " +
                "state, and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.tradeOverflowMatcher",
                "The host's question to its trade manager, whether a drop a member just created is an item a committed trade is " +
                "delivering to it, bound once by the trade manager. It is a delegate, not state, and holds no peer; the member it " +
                "is asked about is an argument. The commit window it reads is the trade manager's own commitInTransit, which a " +
                "departure releases."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.dropReservationReceipt",
                "The host's drop reservation hook (d-drop3), bound once by the campaign glue at install. It is a delegate, " +
                "not state, and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.dropReleaseReceipt",
                "The host's drop release hook (d-drop3), bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.dropPartialReceipt",
                "The host's partial drop receipt hook (d-wgo7b), bound once by the campaign glue at install. It is a delegate, " +
                "not state, and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.dropPartialReceiptCheck",
                "The host's partial drop receipt check hook (d-wgo7b), bound once by the campaign glue at install. It is a delegate, " +
                "not state, and holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.memberAwardWrite",
                "The member's applied-award write hook (d-drop3), bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.memberAwardRemove",
                "The member's applied-award removal hook (d-drop3), bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "CombatSync.memberAwardHeld",
                "The member's applied-award lookup hook (d-drop3), bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CraftSync.Autopsy.cs", "CraftSync.autopsyRunningReceipt",
                "The host's autopsy Running receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CraftSync.Autopsy.cs", "CraftSync.autopsyAppliedReceipt",
                "The host's autopsy Applied receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CraftSync.Autopsy.cs", "CraftSync.autopsyAbandonedReceipt",
                "The host's autopsy Abandoned receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/World/SpawnSync.cs", "SpawnSync.sceneSpawnOrigins",
                "Keyed by the unique id of an object that a guest's scene write spawned on this host, not by a peer; the value is " +
                "the Steam id of that guest (the origin), which the settled broadcast of the object leaves out. The entry is " +
                "removed when that broadcast is sent (SendWgoSpawned), and it is cleared with the session."),
            NotPeer("Multiplayer/World/SpawnSync.BuildingIntents.cs", "SpawnSync.placementReservedReceipt",
                "The host's placement Reserved receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/World/SpawnSync.BuildingIntents.cs", "SpawnSync.placementPlacedReceipt",
                "The host's placement Placed receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/World/SpawnSync.BuildingIntents.cs", "SpawnSync.placementRefusedReceipt",
                "The host's placement Refused receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/World/SpawnSync.BuildingIntents.cs", "SpawnSync.placementReleasedReceipt",
                "The host's placement release receipt hook, bound once by the campaign glue at install. It holds no peer."),
            NotPeer("Multiplayer/Gameplay/CombatSync.HitIntents.cs", "CombatSync.untrackedRevisions",
                "Keyed by the unique id of a mob the host answered as untracked, not by a peer; the value is that mob's " +
                "answer counter. Pruned in TickSharedHitState when the mob object is gone, and cleared by ResetSharedHitState."),
            NotPeer("Multiplayer/Gameplay/CombatSync.HitIntents.cs", "CombatSync.sharedKillers",
                "Keyed by the unique id of a shared mob, not by a peer; the value is the Steam id of the killer the " +
                "host named, or 0 when none could take the drops. One entry per shared mob that died, pruned in " +
                "TickSharedHitState when the mob object is gone, and cleared by ResetSharedHitState."),
            NotPeer("Multiplayer/Gameplay/DropIdentityLifetime.cs", "DropIdentityLifetimeState.RankOrdinalsByInstance",
                "Keyed by drop instance, not by peer: the host's drop rank ordinal for each drop object it binds in this " +
                "lifetime (decision AX). TryForgetDropInstance removes one entry when CombatSync forgets that drop, and the " +
                "whole map goes with the lifetime at session end. Bounded by the drops the lifetime binds."),
            NotPeer("Multiplayer/Progression/QuestSync.LifecycleRoute.cs", "QuestSync.knownQuestRevisions",
                "Keyed by quest id, not by peer: the quest revision the host last answered for each quest, held by a member " +
                "for its next request. Cleared with the session and bounded by MaximumKnownQuestRevisions."),
            NotPeer("Multiplayer/Progression/QuestSync.LifecycleRoute.cs", "QuestSync.knownTaskRevisions",
                "Keyed by NPC and task id, not by peer: the task revision the host last answered for each task, held by a " +
                "member for its next task request. Cleared with the session and bounded by MaximumKnownTaskRevisions."),
            Carried("Multiplayer/Gameplay/CraftSync.cs", "CraftSync.legacyLeaseFrameLoggedFrom",
                "The peers already logged for a refused legacy station lease frame, one line each. It lives with the session's CraftSync, so a new session starts empty; it holds one entry per peer."),
            Carried("Multiplayer/Operations/Handlers/GameLogicsRequestCommandHandler.cs", "GameLogicsRequestHostRoute.refusedPeers",
                "The peers already logged for a refused gamelogics.request:v1 frame, one line each. It lives with the " +
                "host route of the session's composition and is cleared when the session epoch changes; it holds one " +
                "entry per peer and only suppresses a repeat log line."),
            Carried("Multiplayer/Operations/HostCommandClientSender.cs", "HostCommandClientSender.completions",
                "The completion callbacks of the host command sends this client has in flight, keyed by the first operation id. " +
                "Each is removed when its send completes or fails, or when its retries run out (Tick); Close clears the rest with the session."),
            Carried("Multiplayer/Operations/HostCommandLeaseHold.cs", "HeldFrame.Reply",
                "The reply route of each craft lease request the host command route holds while the item hold is on, carried " +
                "by that entry of the hold queue. ReleaseSender (a peer left) answers or drops its entries; ReleaseAll drops the rest."),
            Released("Multiplayer/Progression/ObserverCameraLeaseOwner.cs", "ObserverCameraLeaseOwner.peerRecords",
                PeerStoreTrigger.VisibleLeave | PeerStoreTrigger.SilentLoss |
                    PeerStoreTrigger.SessionTeardown | PeerStoreTrigger.WorldLoad,
                Site("Multiplayer/Progression/ObserverCameraLeaseOwner.cs",
                    "private void ReleasePeerRecords(",
                    "peerRecords.Remove(steamId);"),
                "Camera presentations refused the native lease, one record per peer. A departure releases the " +
                "departed peer's record through the cutscene hub store (ReleaseSteamPeerRecords), and that " +
                "release also ends its native lease. A session boundary clears every record (ReleaseAllPeerRecords). " +
                "A record is never promoted to the native lease."),
            Pruned("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.deferredCatchUpDialogueOps",
                PeerStoreTrigger.None,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "private static void EndDeferredCutsceneCatchUp(string reason)",
                    "deferredCatchUpDialogueOps.Clear();"),
                "Singleton queue, not per peer yet: dialogue operations waiting on the deferred catch-up. " +
                "Cleared when that catch-up ends. This file has no departure hook for it."),

            Retained("Multiplayer/Characters/SteamIdCharacterHandle.cs", "SteamIdCharacterRegistry.canonicalHandles",
                PeerStoreTrigger.None,
                NoSite,
                "Canonical handle per Steam identity. It is never removed so a returning identity " +
                "resolves to the same handle; a release revokes the admission, not the handle."),
            Retained("Network/Protocol/HostCommandIngressRefusal.cs", "HostCommandIngressRefusal.loggedPeers",
                PeerStoreTrigger.None,
                NoSite,
                "Peers that sent a host-command frame before a receiver exists, kept so each peer is logged " +
                "once. Nothing removes an entry: the set is capped at 64 peers, and a peer past the cap is " +
                "still refused but not logged. It lives with the Steam manager instance and is never cleared " +
                "during a session."),

            Released("Multiplayer/Characters/SteamIdCharacterHandle.cs", "SteamIdCharacterRegistry.admissions",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Characters/SteamIdCharacterHandle.cs",
                    "public bool TryRevoke(",
                    "admissions.Remove(actorSteamId)")),

            Released("Multiplayer/Cosmetics/CosmeticsSync.Network.cs", "CosmeticsSync.remoteCosmeticsByPeer",
                Departure | Teardown,
                Site("Multiplayer/Cosmetics/CosmeticsSync.Network.cs",
                    "public void RemoveRemotePlayerDriver(CSteamID peer, PlayerCosmeticsDriver expectedDriver)",
                    "remoteCosmeticsByPeer.Remove(peer.m_SteamID);"),
                "Exact avatar cleanup removes a receipt only after its captured peer admission is " +
                "no longer current; generic session teardown clears all receipts."),
            Released("Multiplayer/Cosmetics/CosmeticsSync.Network.cs", "CosmeticsSync.remoteDriversByPeer",
                Departure | Teardown,
                Site("Multiplayer/Cosmetics/CosmeticsSync.Network.cs",
                    "public void RemoveRemotePlayerDriver(CSteamID peer, PlayerCosmeticsDriver expectedDriver)",
                    "remoteDriversByPeer.Remove(peer.m_SteamID);"),
                "Exact avatar cleanup removes only the driver instance held by that record, " +
                "leaving a same-peer successor driver intact."),

            Scoped("Multiplayer/Cosmetics/CosmeticsSync.cs", "CosmeticsSync.loadingExpectedPeers",
                Load,
                Site("Multiplayer/Cosmetics/CosmeticsSync.cs",
                    "public void BeginLoadingSynchronization()",
                    "loadingExpectedPeers.Clear();")),

            Scoped("UI/Lobby/LobbyGUI.HostStart.cs", "HostStartAuthority.RefusedNewcomers",
                Load,
                Site("UI/Lobby/LobbyGUI.HostStart.cs",
                    "private static void ReleaseHostStart(HostStartAuthority authority)",
                    "authority.RefusedNewcomers.Clear();"),
                "Newcomers refused before commit by a pre-commit departure. The set lives on one host " +
                "start's authority, so a later start never inherits it; it is cleared when that start " +
                "is released and again when the start reaches GAME_START."),

            NotPeer("Multiplayer/Cosmetics/DeferredPlayerVisualBuffer.cs", "DeferredPlayerVisualBuffer.deltas",
                "Keyed by a hash of a sprite or transform path inside one remote player's buffer, " +
                "not by a peer."),

            Pruned("Multiplayer/Cosmetics/NameTagManager.cs", "NameTagManager.tagsByOwner",
                PeerStoreTrigger.None,
                Site("Multiplayer/Cosmetics/NameTagManager.cs",
                    "private static void UnregisterNameTag(ulong steamId, GameObject nameTagObj)",
                    "tagsByOwner.Remove(steamId);"),
                "A name tag unregisters itself when its object is destroyed with the avatar, so " +
                "the table holds no owner without a live tag."),

            NotPeer("Multiplayer/Cosmetics/PlayerVisualDeltaCursor.cs", "PlayerVisualDeltaCursor.sequences",
                "Keyed by a hash of a sprite or transform path inside one remote player's ordering " +
                "cursor, not by a peer. The cursor is a member of that player's remote visual " +
                "state and goes with its PlayerVisualSync.remoteStates entry."),

            Released("Multiplayer/Cosmetics/PlayerVisualSync.cs", "PlayerVisualSync.remoteStates",
                Departure | Teardown,
                Site("Multiplayer/Cosmetics/PlayerVisualSync.cs",
                    "protected override void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "remoteStates.Remove(peerSteamId);"),
                "Dropped for the released peer by the release hook that the shared release calls " +
                "on the live component, and cleared whole when the sync resets."),
            Pruned("Multiplayer/Cosmetics/PlayerVisualSync.cs", "PlayerVisualSync.deferredDrainStates",
                PeerStoreTrigger.None,
                Site("Multiplayer/Cosmetics/PlayerVisualSync.cs",
                    "private void DrainDeferredVisualStates()",
                    "deferredDrainStates.Clear();"),
                ScratchBuffer),

            Released("Multiplayer/Environment/GameTimeSync.cs", "GameTimeSync.hostSleepStates",
                Departure | Teardown,
                Site("Multiplayer/Environment/GameTimeSync.cs",
                    "public void NotifySleepPeerLeft(CSteamID peer)",
                    "hostSleepStates.Remove(peer.m_SteamID)"),
                SleepRelease),
            Released("Multiplayer/Environment/GameTimeSync.cs", "GameTimeSync.sleepingPeerRoster",
                Departure | Teardown,
                Site("Multiplayer/Environment/GameTimeSync.cs",
                    "private void RemoveSleepingPeer(ulong steamId)",
                    "sleepingPeerRoster.Remove(steamId)"),
                SleepRelease),
            Released("Multiplayer/Environment/GameTimeSync.cs", "GameTimeSync.pendingWakeCompletionPeers",
                Departure | Teardown,
                Site("Multiplayer/Environment/GameTimeSync.cs",
                    "public void NotifySleepPeerLeft(CSteamID peer)",
                    "pendingWakeCompletionPeers.Remove(peer.m_SteamID)"),
                SleepRelease),
            Released("Multiplayer/Environment/GameTimeSync.cs", "GameTimeSync.remoteSleepRenderers",
                Departure | Teardown,
                Site("Multiplayer/Environment/GameTimeSync.cs",
                    "private void RestoreRemoteSleepPresentation(ulong steamId)",
                    "remoteSleepRenderers.Remove(steamId);"),
                SleepRelease),
            Released("Multiplayer/Environment/SleepSyncAdmissionPolicy.cs", "SleepSyncSequenceState.acceptedFloors",
                Departure | Teardown,
                Site("Multiplayer/Environment/GameTimeSync.cs",
                    "public void NotifySleepPeerLeft(CSteamID peer)",
                    "retainedSleepSequences?.Forget(peer.m_SteamID)"),
                SleepFloorRelease),

            Pruned("Multiplayer/Gameplay/CombatSync.MobTargets.cs", "CombatSync.mobCandidates",
                PeerStoreTrigger.None,
                Site("Multiplayer/Gameplay/CombatSync.MobTargets.cs",
                    "private void RefreshMobCandidates(float now)",
                    "mobCandidates.Clear();"),
                "Rebuilt from scratch on every candidate refresh."),

            Released("Multiplayer/Gameplay/CombatSync.Spawners.cs", "CombatSync.storySpawnerSequences",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/CombatSync.Spawners.cs",
                    "private void ForgetStorySpawnerOrigin(ulong peerSteamId)",
                    "entry.Value.Remove(peerSteamId)"),
                "Per-spawner, per-origin sequence fence. The release hook that the shared release " +
                "calls on the live component removes the released origin's mark from every " +
                "spawner, a spawner left without a mark gives its slot back, and the mob target " +
                "reset clears the table. With no live CombatSync the mark stays until that reset."),

            Released("Multiplayer/Gameplay/CraftSequenceState.cs", "CraftSequenceState.Received",
                Departure | Epoch,
                Site("Multiplayer/Gameplay/CraftSequenceState.cs",
                    "internal void ForgetPeer(ulong sender)",
                    "Received.Remove(sender);"),
                CraftSequenceRelease),
            Released("Multiplayer/Gameplay/CraftSequenceState.cs", "CraftSequenceState.receivedBaselineDigests",
                Departure | Epoch,
                Site("Multiplayer/Gameplay/CraftSequenceState.cs",
                    "internal void ForgetPeer(ulong sender)",
                    "receivedBaselineDigests.Remove(sender);"),
                CraftSequenceRelease),

            Scoped("Multiplayer/Gameplay/CraftStartOperationLedger.cs", "CraftStartOperationLedger.byPayer",
                Teardown | Epoch,
                Site("Multiplayer/Gameplay/CraftSync.Settlement.cs",
                    "private void ResetSettlementState()",
                    "startOperations.Clear();"),
                "Maps each payer's Steam identity to the operation ids its craft starts were bound to. A departed payer keeps its ids on purpose, so a rejoin cannot reuse one for another start. Cleared with the session by ResetSettlementState, which runs when the sync component is disabled or the session tuple changes. Bounded at 16384 bindings in all; a full ledger refuses a new id."),

            Scoped("Multiplayer/Gameplay/CraftStartOperationLedger.cs", "CraftStartOperationLedger.byId",
                Teardown | Epoch,
                Site("Multiplayer/Gameplay/CraftSync.Settlement.cs",
                    "private void ResetSettlementState()",
                    "startOperations.Clear();"),
                "Maps each start's operation id to its station and craft, for a completion that names the operation. Cleared with the session by ResetSettlementState, with the per-payer table it indexes."),

            Scoped("Multiplayer/Gameplay/CraftSync.JobOperations.cs", "CraftSync.completionIterations",
                Teardown | Epoch,
                Site("Multiplayer/Gameplay/CraftSync.Settlement.cs",
                    "private void ResetSettlementState()",
                    "completionIterations.Clear();"),
                "Counts the completions this game sent under each operation id, so each iteration is sent once. Cleared with the session by ResetSettlementState."),

            Released("Multiplayer/Gameplay/CraftSync.cs", "CraftSync.remoteCraftAuthority",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/CraftSync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "remoteCraftAuthority.Remove(uniqueId);")),

            Released("Multiplayer/Gameplay/FishingPresentationSync.cs", "FishingPresentationSync.remotes",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/FishingPresentationSync.cs",
                    "private void RemoveRemote(",
                    "remotes.Remove(id);")),
            Released("Multiplayer/Gameplay/FishingPresentationSync.cs", "FishingPresentationSync.lastSequences",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/FishingPresentationSync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "lastSequences.Remove(peer.m_SteamID);")),

            NotPeer("Multiplayer/Gameplay/FishingSync.cs", "FishingSync.SenderFacts",
                "Sender-facts lookup callback; it reads the lobby for the sender of one frame and stores no peer identity."),

            Released("Multiplayer/Gameplay/InventorySnapshotV2Codec.cs", "InventorySnapshotV2ReceiveLane.windows",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySnapshotV2Codec.cs",
                    "internal bool Forget(ulong originSteamId)",
                    "return windows.Remove(originSteamId);"),
                "Forgotten for the released origin by InventorySync.OnPeerLeftLobby, and cleared " +
                "whole with the receive sequence windows."),

            Released("Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs",
                "InventorySync.remotePersonalInventoryCheckpoints",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "remotePersonalInventoryCheckpoints.Remove(peer.m_SteamID);")),
            Released("Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs",
                "InventorySync.nestedChestCustodyByActor",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "nestedChestCustodyByActor.Remove(peer.m_SteamID);"),
                "Per-actor nested chest custody is removed with that peer; EnableSync and DisableSync also clear the session table."),
            Released("Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs",
                "InventorySync.personalUseReservations",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "personalUseReservations.Remove(peer.m_SteamID);")),

            Released("Multiplayer/Gameplay/InventorySync.cs", "InventorySync.lastReceivedSequenceByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "lastReceivedSequenceByOrigin.Remove(peer.m_SteamID);")),
            NotPeer("Multiplayer/Gameplay/InventorySync.cs", "InventorySync.locallyMutatedWgoKeyGenerations",
                "Keyed by world-object key; the value is a local mutation generation, not a peer."),
            Released("Multiplayer/Gameplay/InventorySync.cs", "InventorySync.reportedRejectedClientDropPeers",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "reportedRejectedClientDropPeers.Remove(peer.m_SteamID);")),
            Released("Multiplayer/Gameplay/InventorySync.ChestHold.cs", "InventorySync.outstandingChestRejects",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.ChestHold.cs",
                    "internal void ChestMovesReleasedFor(ulong peer)",
                    "outstandingChestRejects.Remove(peer);")),

            Retained("Multiplayer/Gameplay/PlayerTradeInvitationHistory.cs", "PlayerTradeInvitationHistory.sessions",
                PeerStoreTrigger.None,
                NoSite,
                "Keyed by trade session id rather than by peer, and kept on purpose until a new " +
                "verified binding so a finished trade cannot be replayed."),

            Released("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.hostTrades",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/PlayerTradeManager.cs",
                    "public void NotifyPeerLeft(CSteamID peer)",
                    "CancelHostTrade(trade, \"Trade ended because a player left.\");"),
                "Keyed by trade session id. A departure cancels the participant's open trade; a " +
                "committed trade is delivered first and then expires through the host tick."),
            Released("Multiplayer/Gameplay/PlayerTradeManager.Hold.cs", "PlayerTradeManager.commitInTransit",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/PlayerTradeManager.Hold.cs",
                    "internal void TradeHoldReleasedFor(ulong peer)",
                    "commitInTransit.Remove(peer);"),
                "Keyed by the member's SteamID, one window per member. A departure removes it with no frame sent; " +
                "the window is a heuristic bound on an unacknowledged commit (Phase A SAVECUT)."),
            Released("Multiplayer/Gameplay/PlayerTradeManager.Hold.cs", "PlayerTradeManager.terminalCancelInTransit",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/PlayerTradeManager.Hold.cs",
                    "internal void TradeHoldReleasedFor(ulong peer)",
                    "terminalCancelInTransit.Remove(peer);"),
                "Keyed by the member's SteamID, one window per member. A departure removes it with no frame sent; " +
                "the window is a heuristic bound on a cancelled trade's escrow return (Phase A SAVECUT)."),
            Pruned("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.expiredHostTrades",
                PeerStoreTrigger.None,
                Site("Multiplayer/Gameplay/PlayerTradeManager.cs",
                    "private void TickHostTrades(float now)",
                    "expiredHostTrades.Clear();"),
                ScratchBuffer),
            Pruned("Multiplayer/Players/RemoteFootsteps.cs", "RemoteFootsteps.lastStepAt",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/RemoteFootsteps.cs",
                    "private static void Step(OnlineCoopManager online)",
                    "lastStepAt.Remove(gone[i]);"),
                "Where each other player's avatar last made a footstep sound, by Steam id. Each check drops an id " +
                "whose avatar is gone, and the whole table is cleared whenever co-op is off; it only spaces sounds."),
            Pruned("Multiplayer/Players/RemoteFootsteps.cs", "RemoteFootsteps.seen",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/RemoteFootsteps.cs",
                    "private static void Step(OnlineCoopManager online)",
                    "seen.Clear();"),
                ScratchBuffer),
            Pruned("Multiplayer/Players/RemoteFootsteps.cs", "RemoteFootsteps.gone",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/RemoteFootsteps.cs",
                    "private static void Step(OnlineCoopManager online)",
                    "gone.Clear();"),
                ScratchBuffer),
            Pruned("Multiplayer/Players/RemoteDyingPresentation.cs", "RemoteDyingPresentation.dying",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/RemoteDyingPresentation.cs",
                    "internal static void Tick()",
                    "dying.Remove(left[i]);"),
                "Other players whose avatar's dying animation already played here, by Steam id, so it plays once " +
                "per death. An id leaves when its avatar stops dying or is gone, and the set is cleared whenever " +
                "co-op is off; it only gates a visual."),
            Pruned("Multiplayer/Players/RemoteDyingPresentation.cs", "RemoteDyingPresentation.left",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/RemoteDyingPresentation.cs",
                    "internal static void Tick()",
                    "left.Clear();"),
                ScratchBuffer),
            Retained("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.localCommitReceipts",
                PeerStoreTrigger.None,
                NoSite,
                "Keyed by trade session id rather than by peer, and kept on purpose until a new " +
                "verified binding so a finished trade cannot be replayed."),
            Retained("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.keptTrades",
                PeerStoreTrigger.None,
                NoSite,
                "Keyed by trade session id rather than by peer, and kept on purpose until a new " +
                "verified binding so a late host commit for a trade whose escrow was kept is " +
                "applied once and a finished trade cannot be replayed."),

            Retained("Multiplayer/Gameplay/PlayerTradeTerminalHistory.cs", "PlayerTradeTerminalHistory.entries",
                PeerStoreTrigger.None,
                NoSite,
                "Keyed by trade session id rather than by peer, and kept on purpose until a new " +
                "verified binding so a finished trade cannot be replayed."),

            Released("Multiplayer/Gameplay/WorkIndicatorSync.cs", "WorkIndicatorSync.remoteViews",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "ReleasePeerSessionRecords(peer, admission);"),
                "A bounded peer-session table, released by the shared hub bound to the departing " +
                "admission. A newer admission's view is kept. The epoch change and lobby exit clear " +
                "all views. A save load is covered by the per-update binding sweep, not by the hub."),
            Released("Multiplayer/Gameplay/WorkIndicatorSync.RemoteReceive.cs",
                "WorkIndicatorSync.acceptedRemoteIndicatorTickets",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Gameplay/WorkIndicatorSync.RemoteReceive.cs",
                    "public int ReleasePeer(",
                    "owner.acceptedRemoteIndicatorTickets.Remove(steamId)"),
                "Bounded per-peer acceptance tickets, released by the shared hub as a store of their own. " +
                "A departure releases the ticket of the admission it ended or an older one, with or " +
                "without a view; a newer admission's ticket stays. Teardown and epoch change clear all. " +
                "A load is no release site: a ticket goes with its view when the binding sweep releases it."),

            Retained("Multiplayer/Operations/ActorOperationHeadLedger.cs",
                "ActorOperationHeadLedger.slotActors",
                PeerStoreTrigger.None,
                NoSite,
                HeadLedgerSlot),
            Retained("Multiplayer/Operations/ActorOperationHeadLedger.cs",
                "ActorOperationHeadLedger.slotRevisions",
                PeerStoreTrigger.None,
                NoSite,
                HeadLedgerSlot),
            Carried("Multiplayer/Operations/ActorOperationHeadLedger.cs",
                "ActorOperationHeadsNotice.actors",
                HeadsNoticeCopy),
            Carried("Multiplayer/Operations/ActorOperationHeadLedger.cs",
                "ActorOperationHeadsNotice.characterRevisions",
                HeadsNoticeCopy),

            Retained("Multiplayer/Operations/ActorOperationReceiptGate.cs",
                "ActorOperationReceiptGate.actorReceiptCounts",
                PeerStoreTrigger.None,
                NoSite,
                "Per-actor receipt quota of the idempotency ledger. It is kept for the gate's " +
                "lifetime so leaving and rejoining cannot reset an actor's quota."),

            Retained("Multiplayer/Operations/HostCommandIntentLedger.cs",
                "HostCommandIntentLedger.entries",
                PeerStoreTrigger.None,
                NoSite,
                "Session intents of the host command path, keyed by session epoch, actor and intent ID. " +
                "It is bounded per actor and for the session, and the composition that owns it is dropped " +
                "at session end, so no entry outlives its session."),

            Retained("Multiplayer/Operations/HostCommandIntentLedger.cs",
                "HostCommandIntentTicket.Key",
                PeerStoreTrigger.None,
                NoSite,
                "The intent key of one ledger entry. It lives in the ledger's own table and goes with it."),

            Carried("Multiplayer/Operations/FrozenLobbyAdmissionRoster.cs", "FrozenLobbyAdmissionRoster.members",
                "Immutable roster frozen for one admission decision; dropped with the roster " +
                "object."),
            Carried("Multiplayer/Operations/FrozenLobbyAdmissionRoster.cs",
                "FrozenLobbyAdmissionRoster.orderedMembers",
                "Immutable roster frozen for one admission decision; dropped with the roster " +
                "object."),

            NotPeer("Multiplayer/Ownership/ItemProducerOperationAuthority.cs",
                "ItemProducerOperationAuthority.currentLobbyOwnerSteamId",
                "A delegate that reads the current lobby owner on demand. It stores no peer " +
                "identity."),
            NotPeer("Multiplayer/Ownership/LiveCampaignAuthorityReaders.cs",
                "LiveCampaignAuthorityReaders.readLobbyOwner",
                "Retains a caller-supplied owner-reader delegate rather than the returned lobby " +
                "owner ID. The caller must bind it to the active session and authenticated " +
                "lobby owner; this helper adds no session fence or peer custody. No production " +
                "caller currently consumes it."),
            Scoped("Multiplayer/Ownership/NativeProducerAttribution.cs",
                "NativeProducerAttribution.LastIdByActor",
                Epoch,
                Site("Multiplayer/Ownership/NativeProducerAttribution.cs",
                    "private static bool TryAllocateOperationId(",
                    "LastIdByActor.Clear();"),
                "Per-actor operation counter of the observe-only producer ledger. It is replaced " +
                "when the session epoch changes and is not released per peer, so a rejoining actor " +
                "continues its count instead of reusing an id inside one epoch. Bounded to sixteen " +
                "actors."),
            NotPeer("Multiplayer/Ownership/NativeProducerAuthorityBinder.cs",
                "NativeProducerAuthorityInputs.CurrentLobbyOwnerSteamId",
                "A delegate that reads the current lobby owner on demand and is handed to the " +
                "operation's authority. It stores no peer identity."),

            NotPeer("Multiplayer/Persistence/StoppedSaveCut.cs",
                "StoppedSaveCut.currentHostSteamId",
                "Reader delegate used to revalidate the current host; it returns the host ID on " +
                "demand rather than storing a peer identity in the callback field."),
            Carried("Multiplayer/Persistence/StoppedSaveCut.cs", "StoppedSaveCut.roster",
                "Exact active-roster set copied into one StoppedSaveCut attempt; it has no " +
                "independent lifetime and remains with its cut object."),
            Carried("Multiplayer/Persistence/StoppedSaveCut.cs", "StoppedSaveCut.records",
                "Fresh character references keyed by the exact attempt roster; they are carried " +
                "by one StoppedSaveCut and remain with its object when the cut becomes inert."),
            Carried("Multiplayer/Persistence/StoppedSaveCut.cs", "StoppedSaveCutSealed.roster",
                "Frozen active roster carried by one StoppedSaveCutSealed evidence value; it has " +
                "no lifetime apart from that exact value."),
            Carried("Multiplayer/Persistence/ReturningCharacterShadow.cs",
                "ReturningShadowObservation.actors",
                "The authenticated joining actors of one shadow observation, copied at " +
                "construction (at most four, distinct, non-zero) and read only by that " +
                "observation's Observe call; nothing retains it."),
            NotPeer("Multiplayer/Persistence/ReturningCharacterShadow.cs",
                "ReturningShadowObservation.ClaimOf",
                "Delegate that returns a recorded lineage for one actor on demand; it stores no " +
                "peer identity."),
            NotPeer("Multiplayer/Persistence/ReturningCharacterShadow.cs",
                "ReturningShadowObservation.IsNewcomer",
                "Delegate that answers whether one actor is a never-enrolled newcomer on demand; " +
                "it stores no peer identity."),

            NotPeer("Multiplayer/Persistence/CampaignProtectiveRecords.cs", "CampaignProtectiveRecords.memoryDropWrites",
                "Counter values keyed by drop id: when the ledger last wrote each in-memory pickup row, so the 4096-row bound " +
                "forgets the least recently written settled rows first. The values are a write count, not a peer identity; the " +
                "map is cleared with the ledger's binding (Bind and Unbind)."),

            Carried("Multiplayer/Persistence/CheckpointManifest.cs", "CheckpointManifest.activeRoster",
                "Immutable roster copy inside a checkpoint manifest. It records campaign " +
                "membership in saved data, not live session state."),
            Carried("Multiplayer/Persistence/CompleteCheckpointComposition.cs",
                "CompleteCheckpointCandidate.activeRoster",
                "Private roster copy frozen into one complete-checkpoint candidate; it binds that " +
                "operation's content and active character set. It remains with that candidate object " +
                "for the object's lifetime, not in a live session roster or peer-keyed runtime table."),
            Carried("Multiplayer/Persistence/HostCheckpointSeams.cs", "HostCheckpointCensus.roster",
                "Private roster copy frozen into one census reading of the authenticated admitted " +
                "actors. A checkpoint attempt holds it only to compare later readings against the " +
                "cut it opened; it is dropped with that attempt and is never a live session roster " +
                "or a peer-keyed runtime table."),
            Carried("Multiplayer/Persistence/HostCheckpointCompositeRecords.cs",
                "HostCheckpointRoundBodies.entries",
                "The exact bodies one record round collected, keyed by the asked members and carried " +
                "by one HostCheckpointRoundBodies value for the single coordinator request it is bound " +
                "to; it is dropped with that value and is never a live per-peer table."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs",
                "HostCheckpointRoundResult.missingMembers",
                "The asked members that had not answered when one record round ended, carried by that " +
                "immutable result so the host can be told who; it has no lifetime apart from the result."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs", "Open.Asked",
                "The clients one open record round asked, fixed when the round opened. The round owns " +
                "it until its exit; a client that leaves meanwhile changes the census, which ends the " +
                "round, so no per-peer release is needed."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs", "Open.Expected",
                "The revision each asked client's record will have, parallel to the asked list and " +
                "carried by the same open round until its exit."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs", "Open.Bodies",
                "The bodies the open round accepted from its asked clients. They are cleared at the " +
                "round's exit and never reused by another round, because an older copy of a player's " +
                "character is never used."),
            NotPeer("Network/Protocol/MultiplayerSaveReceiveGate.cs", "MultiplayerSaveReceiveContext.IsAdmittedMember",
                CallbackDelegate),
            NotPeer("Network/Protocol/MultiplayerSaveReceiveGate.cs", "MultiplayerSaveReceiveContext.IsExactLobbyOwner",
                CallbackDelegate),
            Carried("Network/Protocol/MultiplayerSaveMessageCodec.cs", "MultiplayerSaveResult.missing",
                "The members that had not answered when one save failed, carried by that immutable " +
                "result so the requester can be told who; it has no lifetime apart from the result."),
            Released("Network/Protocol/MultiplayerSaveRequestLedger.cs",
                "MultiplayerSaveRequestLedger.senders",
                Departure | Teardown,
                Site("Multiplayer/Persistence/MultiplayerSaveHostRuntime.cs",
                    "internal void OnPeerLeft(ulong steamId)",
                    "ledger.Forget(steamId);"),
                "The host runtime of the multiplayer save owns the one save-request ledger of a hosted " +
                "session. A released member's entries go in OnPeerLeft, which the peer-release path calls " +
                "for a visible leave and for a silent loss alike; the whole ledger is cleared when the " +
                "runtime is retired at the end or replacement of the session."),
            Carried("Multiplayer/Persistence/MultiplayerSaveHostRuntime.cs", "MultiplayerSaveRoundFreeze.roster",
                "The players one record round froze (the host and the members it asked), held by that " +
                "round's freeze from its entry to its release, where the thaw frame is sent to them. A " +
                "member that leaves ends the round through the census, which releases the freeze, so " +
                "no per-peer release is needed."),
            NotPeer("Multiplayer/Persistence/MultiplayerSaveHostRuntime.cs", "MultiplayerSaveRoundFreeze.thawOthers",
                CallbackDelegate),
            NotPeer("Multiplayer/Persistence/MultiplayerSaveHostIngress.cs", "MultiplayerSaveHostIngress.sendToMember",
                CallbackDelegate),
            Pruned("Multiplayer/Persistence/MultiplayerSaveHostIngress.cs", "MultiplayerSaveHostIngress.repliedAt",
                PeerStoreTrigger.None,
                Site("Multiplayer/Persistence/MultiplayerSaveHostIngress.cs",
                    "private void Refuse(",
                    "repliedAt.Remove(id);"),
                "When each member was last answered for a dropped save request, so the host answers one " +
                "member at most once per interval (slice NP4b). It holds at most 64 members; when it is " +
                "full, the entries whose interval has passed are removed before a new member is added, " +
                "and a member that still cannot be added is not answered."),

            Retained("Multiplayer/Persistence/DepartureCustody.cs", "DepartureCustodyTracker.guards",
                PeerStoreTrigger.None,
                NoSite,
                "Departure custody: the newest incarnation seen per member and whether it was frozen, so a late " +
                "frame cannot revive it; kept through a departure on purpose, at most 64, cleared with the " +
                "tracker. The tracker's live entries and the store's pending custodies are keyed by " +
                "PeerSessionKey, which the audit does not inventory: the one release freezes the admission."),

            Carried("Multiplayer/Persistence/NativeBootstrapH1Namespace.cs",
                "NativeBootstrapH1Namespace.acceptedRoster",
                "Owned roster copy in one exact H1 namespace record; used to bind that account-local " +
                "claim to its accepted actors and dropped with the namespace object."),
            Carried("Multiplayer/Persistence/LegacySlotParsers.cs", "LegacyRoster.ids",
                "Owned, sorted copy of the Steam IDs one legacy save's own position sidecar and " +
                "identification record name. The evidence, verdict or conversion claim that holds the " +
                "roster drops it with itself; it is saved-file content about past players, not a live " +
                "session roster or a peer-keyed runtime table."),
            Carried("Multiplayer/Persistence/NativeBootstrapH2Publication.cs", "H1Inputs.AcceptedRoster",
                "Accepted roster snapshot carried by one H1 publication-input value into its exact H2 " +
                "publication; it has no independent peer lifetime."),
            Carried("Multiplayer/Persistence/NativeBootstrapH2Publication.cs",
                "NativeBootstrapH1BootstrapFacts.roster",
                "Roster held by one validated H1 bootstrap-facts record; it is released with that exact " +
                "facts value, not kept in a per-peer table."),
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.cs",
                "BaseInputs.Capsules",
                "Capsules read from one exact committed base head for one newcomer enrollment " +
                "publication; dropped with that publication-input value, not kept in a live peer store."),

            Carried("Multiplayer/Persistence/DurableOperationRecords.cs", "ActorOperationIntent.affectedActors",
                "Immutable actor list inside a durable operation record; it must survive a " +
                "departure."),

            Retained("Multiplayer/Players/PlayerIdentificationCampaign.cs",
                "PlayerIdentificationCampaignState.lastActiveRoster",
                PeerStoreTrigger.None,
                NoSite,
                "Campaign-scoped colour reconciliation input. It is replaced on every reconcile " +
                "and must outlive a departure so a returning character keeps its colour."),

            Pruned("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                "PlayerIdentificationColorSync.negotiations",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "private void UpdateClaimNegotiations(float now)",
                    "negotiations.Remove(stale[i]);"),
                "Claims of peers that are no longer in the active roster are pruned on every " +
                "negotiation update."),
            Scoped("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                "PlayerIdentificationColorSync.campaignRecordIds",
                Teardown,
                Site("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "private void ResetSessionState()",
                    "campaignRecordIds.Clear();")),
            Pruned("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                "PlayerIdentificationColorSync.activeRoster",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "private void SoloLobbyTick(float now)",
                    "BuildActiveRoster(activeRoster);"),
                "Scratch roster rebuilt from current lobby membership on every tick."),
            Pruned("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                "PlayerIdentificationColorSync.deferredRoster",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "private void BuildAllocationInputs(float now)",
                    "deferredRoster.Clear();"),
                ScratchBuffer),
            Pruned("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                "PlayerIdentificationColorSync.claimsBuffer",
                PeerStoreTrigger.None,
                Site("Multiplayer/Players/PlayerIdentificationColorSync.cs",
                    "private void BuildAllocationInputs(float now)",
                    "claimsBuffer.Clear();"),
                ScratchBuffer),

            Retained("Multiplayer/Players/PlayerIdentificationColors.cs",
                "PlayerIdentificationColors.colorsBySteamId",
                PeerStoreTrigger.None,
                NoSite,
                "Campaign-scoped colour assignment replaced wholesale by the host snapshot. A " +
                "departed character keeps its colour for its return."),

            Released("Multiplayer/Players/PlayerParitySync.Baselines.cs",
                "PlayerParitySync.peerIncarnationAwaitingSnapshot",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "peerIncarnationAwaitingSnapshot.Remove(origin);")),

            Released("Multiplayer/Players/PlayerParitySync.cs", "PlayerParitySync.lastReceivedSequenceByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "lastReceivedSequenceByOrigin.Remove(origin);")),
            Released("Multiplayer/Players/PlayerParitySync.cs",
                "PlayerParitySync.lastAppliedActionReceiptByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "lastAppliedActionReceiptByOrigin.Remove(origin);")),
            Released("Multiplayer/Players/PlayerParitySync.cs", "PlayerParitySync.lastReceivedTransportNonceByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "lastReceivedTransportNonceByOrigin.Remove(origin);")),
            Released("Multiplayer/Players/PlayerParitySync.cs",
                "PlayerParitySync.lastRevisionRecoveryAttemptAtByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "lastRevisionRecoveryAttemptAtByOrigin.Remove(origin);")),
            Released("Multiplayer/Players/PlayerParitySync.cs",
                "PlayerParitySync.pendingRevisionRecoveryPeerByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "pendingRevisionRecoveryPeerByOrigin.Remove(origin);")),
            Released("Multiplayer/Players/PlayerParitySync.cs", "PlayerParitySync.revisionRecoveryBlockByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "revisionRecoveryBlockByOrigin.Remove(origin);")),
            // The guest presentation lane's per-origin floor (opcode 138): the newest sequence taken from each other
            // client under its transport nonce. A departure drops it here; DisableSync clears the whole table.
            Released("Multiplayer/Players/GuestPresentationReceiver.cs", "GuestPresentationReceiver.floorByOrigin",
                Departure | Teardown,
                Site("Multiplayer/Players/PlayerParitySync.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "guestPresentation.ReleasePeer(origin);")),

            Released("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.highestRemoteMenuGenerationByOwner",
                Departure | Teardown,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "private void PruneStaleRemoteMenuHighWater()",
                    "highestRemoteMenuGenerationByOwner.Remove(captured.Key);"),
                "A bounded menu-generation replay fence is pruned after its exact actor admission " +
                "is stale. The sequence-forget hook runs before revocation, so a still-current " +
                "entry is retained there; the lifecycle sweep removes it even if its dialogue " +
                "record already ended. The exact captured table value is rechecked after " +
                "currentness validation so a reentrant same-ID successor remains fenced."),
            Scoped("Multiplayer/Progression/DialogueSessionShadow.cs", "DialogueSessionShadow.loggedSessionByPeer",
                PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/DialogueSessionShadow.cs",
                    "public void ForgetDivergenceLog()",
                    "loggedSessionByPeer.Clear();"),
                "Divergence log lines already written: one per peer per shadow session, bounded by " +
                "MaxLoggedDivergencePeers. It holds no dialogue state and decides nothing. DialogueSync " +
                "clears it in ResetState, which runs at the sync enable and disable boundaries."),
            Scoped("Multiplayer/Progression/DialogueSessionShadow.cs", "DialogueSessionShadow.branchByOwner",
                PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/DialogueSessionShadow.cs",
                    "public void ForgetDivergenceLog()",
                    "branchByOwner.Clear();"),
                "Last accepted branch identity per menu owner, bounded by MaxBranchOwners. Record only: " +
                "nothing reads it to decide a choice, a grant or a charge. An entry for a departed owner " +
                "stays until the session boundary, which clears it in ResetState with the divergence log."),
            Released("Multiplayer/Progression/DialoguePaidChoiceLedger.cs", "DialoguePaidChoiceLedger.byOwner",
                Departure,
                Site("Multiplayer/Progression/DialoguePaidChoiceLedger.cs",
                    "public int ReleasePeer(",
                    "byOwner.Remove(steamId);"),
                "One session receipt per menu owner for a paid answer, keyed by Steam id and holding the owner's exact " +
                "key, so a newer admission replaces it and an older one cannot reach it. A departure releases the " +
                "owner's receipt, and the hub's ReleaseAll clears the rest at the session boundaries. " +
                "Bounded, never evicts, and nothing reads it to decide who pays."),
            NotPeer("Multiplayer/Progression/RetainedDialoguePresentationAdapter.cs",
                "RetainedDialoguePresentationAdapter.isWorldCurrent",
                "World-validation callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedDialogueSessionCoordinator.cs",
                "RetainedDialogueSessionCoordinator.isWorldCurrent",
                "World-validation callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedDialogueSessionCoordinator.cs",
                "RetainedDialogueSessionCoordinator.isOwnerHost",
                "Host-rank callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs",
                "RetainedCutsceneSessionCoordinator.isWorldCurrent",
                "World-validation callback; it stores no peer-keyed record."),
            NotPeer("Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs",
                "ObservedControlLeaseReleaseHooks.IsWorldCurrent",
                "World-validation callback for the exact local control lease namespace and generation; " +
                "it stores no peer identity or peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs",
                "RetainedCutsceneSessionReceiver.resolveActor",
                "Current actor resolver callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs",
                "RetainedCutsceneSessionReceiver.isLobbyHost",
                "Host-rank callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs",
                "RetainedCutsceneSessionReceiver.isPreviouslyCompleted",
                "Duplicate-completion lookup callback; it stores no peer-keyed record."),
            NotPeer("Multiplayer/Progression/PresentationNativeApplier.cs",
                "PresentationNativeApplier.isSelectedScene",
                "Scene question callback: it is asked, immediately before a write, whether the authenticated owner's " +
                "scene is the one selected on this machine, and it stores no peer-keyed record."),

            Released("Multiplayer/Progression/QuestSequenceState.cs", "QuestSequenceState.Received",
                Departure | Epoch,
                Site("Multiplayer/Progression/QuestSequenceState.cs",
                    "internal void Forget(ulong origin)",
                    "Received.Remove(origin);"),
                SequenceRelease),

            Scoped("Multiplayer/Session/CampaignNewcomerRunningJoinDecisions.cs",
                "CampaignNewcomerRunningJoinDecisions.outcomes",
                Teardown,
                Site("Multiplayer/Session/CampaignNewcomerRunningJoinDecisions.cs",
                    "internal object Clear()",
                    "outcomes.Clear();"),
                "One newcomer decision per joining peer, bound to that peer's exact running-join " +
                "attempt. The peer's next attempt replaces it, and session teardown clears the " +
                "table; a departed peer's entry names an attempt no request can bind again."),

            Scoped("Multiplayer/Session/GameLoadSync.WorldEntry.cs", "GameLoadSync.worldEntryRoster",
                Load,
                Site("Multiplayer/Session/GameLoadSync.WorldEntry.cs",
                    "private void ResetWorldEntryPreparation(",
                    "worldEntryRoster.Clear();"),
                "Roster state of one world-entry attempt. A required player leaving fails the " +
                "attempt instead of shrinking the roster, so it is cleared per attempt, not per " +
                "peer."),

            Scoped("Multiplayer/Session/GameLoadSync.cs", "GameLoadSync.readyPlayers",
                Load | Teardown,
                Site("Multiplayer/Session/GameLoadSync.cs",
                    "public void ResetSyncState()",
                    "readyPlayers.Clear();"),
                "Roster state of one world-entry attempt. A required player leaving fails the " +
                "attempt instead of shrinking the roster, so it is cleared per attempt, not per " +
                "peer."),
            Scoped("Multiplayer/Session/GameLoadSync.cs", "GameLoadSync.preparedPlayers",
                Load | Teardown,
                Site("Multiplayer/Session/GameLoadSync.cs",
                    "public void ResetSyncState()",
                    "preparedPlayers.Clear();"),
                "Roster state of one world-entry attempt. A required player leaving fails the " +
                "attempt instead of shrinking the roster, so it is cleared per attempt, not per " +
                "peer."),

            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "Attempt.nativeH1Roster",
                "Roster captured by one exact native H1 attempt and checked against its load and " +
                "namespace evidence; it has no peer lifetime separate from that attempt."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "NativeBootstrapH1CapturedStorageProof.acceptedRoster",
                "Owned roster copy held by one captured H1 storage-proof value; it is discarded " +
                "with that exact proof."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "NativeBootstrapH1StorageIdentitySnapshot.acceptedRoster",
                "Roster reference captured by one exact H1 storage-identity snapshot and validated " +
                "against its attempt; it is not an independent peer table."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "NativeBootstrapH1StorageIdentitySnapshot.loadRoster",
                "Load-attempt roster carried by one exact H1 storage-identity snapshot for comparison; " +
                "the snapshot has no peer lifetime of its own."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H2.cs",
                "Attempt.nativeH2Admissions",
                "Mutable entrant-admission preparation map held by one exact H2 attempt; it is " +
                "bounded by that attempt's frozen enrollment and dropped with the attempt, not a " +
                "standalone per-peer store."),

            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostEnrollment.IsRecipientCurrent",
                "A callback invoked with an entrant ID to test current transport membership; the " +
                "delegate stores no peer identity of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostRequest.DecideReturningRecord",
                "Host-owned classifier invoked with a candidate actor and lineage. It captures " +
                "the current checkpoint authority, not the actor ID supplied at invocation."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostEnrollment.DecideReturningRecord",
                "The exact enrollment copies its host-owned classifier callback once; the callback " +
                "receives each candidate actor when invoked and retains no peer ID of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostEnrollment.OnEntrantRefusedAfterAdmission",
                "A refusal-notification callback receives the entrant ID when invoked; the stored " +
                "delegate contains no peer identity."),
            Carried("Multiplayer/Session/CampaignNewcomerEntrantRecords.cs",
                "AttemptIdentity.roster",
                "The canonical roster of the one attempt a newcomer prepare named; it lives only as " +
                "long as this player's newcomer record and is never stored."),
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.cs",
                "NewcomerBaseFacts.roster",
                "The canonical session roster one host start's newcomer facts were minted for from the " +
                "committed head; it lives only as long as that start's enrollment and is never stored."),
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.cs",
                "NewcomerBaseFacts.newcomers",
                "The never-enrolled members of that one roster, computed from the committed manifest; " +
                "they bound that start's enrollment and are dropped with it."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs", "HostRequest.Entrants",
                "The newcomer IDs one host request names for a single enrollment; TryBeginHost checks " +
                "them against that attempt's frozen roster, and they live only as long as the request."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs", "HostEnrollment.slots",
                "Entrant slots are keyed from the exact attempt's frozen roster and bounded by that " +
                "one HostEnrollment; the map is dropped when that enrollment fails, retires or the " +
                "session resets, with no independent per-peer lifetime."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostRequest.IsRecipientCurrent",
                "A callback invoked with an entrant ID to test current transport membership; the " +
                "delegate stores no peer identity of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "HostRequest.OnEntrantRefusedAfterAdmission",
                "A refusal-notification callback receives the entrant ID when invoked; the stored " +
                "delegate contains no peer identity."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "EntrantRequest.IsHostRecipientCurrent",
                "A callback invoked with the host ID to test that the exact host is still the " +
                "current lobby owner and member; the delegate stores no peer identity of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "EntrantEnrollment.IsHostRecipientCurrent",
                "A callback invoked with the host ID to test that the exact host is still the " +
                "current lobby owner and member; the delegate stores no peer identity of its own."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "NativeBootstrapEnrollmentAttempt.roster",
                "Owned, sorted roster copy frozen for one exact enrollment attempt; the list is " +
                "dropped with that attempt record."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentReceiveGate.cs",
                "NativeBootstrapEnrollmentReceiveContext.IsCurrentLobbyMember",
                "A callback that checks current lobby membership for an actor argument; it stores no " +
                "peer identity of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentReceiveGate.cs",
                "NativeBootstrapEnrollmentReceiveContext.IsExactCurrentLobbyOwner",
                "A callback that checks the current lobby owner for an actor argument; it stores no " +
                "peer identity of its own."),
            NotPeer("Multiplayer/Session/NativeBootstrapEnrollmentReceiveGate.cs",
                "NativeBootstrapEnrollmentReceiveContext.IsPeerCompatibilityValidated",
                "A callback that checks compatibility for an actor argument; it stores no peer " +
                "identity of its own."),

            Released("Multiplayer/Session/LobbyReadySystem.cs", "LobbyReadySystem.playerReadyStates",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Session/LobbyReadySystem.cs",
                    "public static void RemovePlayer(CSteamID playerID)",
                    "playerReadyStates.Remove(playerID);"),
                "Removed by RemovePlayer, which the visible leave and the silent-loss path both call, and " +
                "cleared when the lobby screen resets and at both transport session boundaries. The " +
                "ready check still counts every member Steam lists, so a lost member that is still " +
                "listed reads as not ready and holds the start, as the world-entry roster does: it " +
                "refuses to start while a listed member's admission is released."),

            Released("Multiplayer/Session/ManualSaveIndicatorSync.cs", "ManualSaveIndicatorSync.RemoteSaveStartedAt",
                Departure | Teardown,
                Site("Multiplayer/Session/ManualSaveIndicatorSync.cs",
                    "public static void OnPeerLeftLobby(CSteamID peer)",
                    "RemoteSaveStartedAt.Remove(peer.m_SteamID)")),
            Pruned("Multiplayer/Session/ManualSaveIndicatorSync.cs", "ManualSaveIndicatorSync.ExpiredPeers",
                PeerStoreTrigger.None,
                Site("Multiplayer/Session/ManualSaveIndicatorSync.cs",
                    "public static void Update()",
                    "ExpiredPeers.Clear();"),
                ScratchBuffer),

            Released("Multiplayer/Session/OriginSequenceCursors.cs", "OriginSequenceCursors.cursors",
                Departure,
                Site("Multiplayer/Session/OriginSequenceCursors.cs",
                    "public void Forget(ulong originSteamId)",
                    "cursors.Remove(originSteamId)")),

            Released("Multiplayer/Session/PeerLivenessTracker.cs", "PeerLivenessTracker.peers",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Session/PeerLivenessTracker.cs",
                    "public void Forget(ulong peerId)",
                    "peers.Remove(peerId);")),

            Retained("Multiplayer/Session/PeerReleaseLedger.cs", "PeerReleaseLedger.released",
                Teardown | Epoch,
                Site("Multiplayer/Session/PeerReleaseLedger.cs",
                    "public void Clear()",
                    "released.Clear();"),
                "Tombstone of a released peer. It is kept on purpose until the peer re-enters the " +
                "lobby or the session ends, so the released peer's traffic stays refused."),

            Carried("Multiplayer/Session/WorldEntryLoadAttempt.cs", "WorldEntryLoadAttempt.members",
                "Immutable roster of one world-entry attempt; dropped with the attempt object."),
            Carried("Multiplayer/Session/WorldEntryLoadAttempt.cs", "WorldEntryLoadAttempt.roster",
                "Immutable roster of one world-entry attempt; dropped with the attempt object."),

            Scoped("Multiplayer/World/MemberWorldEditObserver.cs",
                "MemberWorldEditObserver.notedDestroyPeers",
                Teardown,
                Site("Multiplayer/World/MemberWorldEditObserver.cs",
                    "internal static void Reset()",
                    "notedDestroyPeers.Clear();")),

            Retained("Multiplayer/World/InteractionTerminalLedger.cs",
                "InteractionTerminalLedger.receiptCountsByActor",
                Teardown,
                Site("Multiplayer/World/InteractionTerminalLedger.cs",
                    "public void Reset()",
                    "receiptCountsByActor.Clear();"),
                "Per-actor terminal-receipt quota of the host's terminal ledger. It is kept for " +
                "the session so leaving and rejoining cannot reset it; " +
                "HostAuthorityInteractionSync.ResetSessionState resets the ledger. The same " +
                "Reset clears the ledger's receipt and claim tables, which hold the actor " +
                "inside their operation key and are likewise kept for the session."),
            Pruned("Multiplayer/World/InteractionAdmissionPolicy.cs", "InteractionRateWindow.entries",
                Teardown,
                Site("Multiplayer/World/InteractionAdmissionPolicy.cs",
                    "private void RemoveIdle(long nowMilliseconds)",
                    "entries.Remove(idle[index]);"),
                "Per-actor rate ring bounded at eight actors. A departed actor's entry goes idle " +
                "when its window passes and is removed once a new actor needs a slot; " +
                "HostAuthorityInteractionSync.ResetSessionState clears the table. Forget exists, " +
                "but no release path calls it."),

            Released("Multiplayer/World/SpawnSync.cs", "SpawnSync.remoteBuildingPreviews",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "remoteBuildingPreviews.Remove(peer.m_SteamID);")),

            Retained("Multiplayer/World/NpcStoryWalks.cs", "NpcStoryWalkHostTable.newestScene",
                Teardown,
                Site("Multiplayer/World/SpawnSync.StoryWalks.cs",
                    "private void ResetStoryWalks()",
                    "storyWalkHost.Clear();"),
                "A departed runner's walk entries end on its departure (ReleaseStoryWalksOfPeer), but its newest scene stays so a rejoining peer cannot replay an older walk (slice d-npc2). The table is cleared when SpawnSync is enabled or disabled."),

            Released("Multiplayer/World/NpcStoryWalks.cs", "NpcStoryWalkGuestRecords.stoppedScene",
                Departure | Teardown,
                Site("Multiplayer/World/NpcStoryWalks.cs",
                    "internal bool ForgetStops(ulong origin)",
                    "stoppedScene.Remove(origin);"),
                "A departed runner's applied-stop record is removed with its leases (slice d-npc2). Clear empties the record when SpawnSync is enabled or disabled."),

            Retained("Multiplayer/World/NpcStoryWalks.cs", "NpcStoryWalkGuestRecords.newestScene",
                Teardown,
                Site("Multiplayer/World/SpawnSync.StoryWalks.cs",
                    "private void ResetStoryWalks()",
                    "storyWalkGuest.Clear();"),
                "A departed runner's leases end on its departure (ReleaseStoryWalksOfPeer), but its newest scene stays for the same reason as the host table (slice d-npc2). The record is cleared when SpawnSync is enabled or disabled."),

            Released("Multiplayer/World/SpawnSyncBuildingIntents.cs", "SpawnSyncBuildingIntentLedger.bySender",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSyncBuildingIntents.cs",
                    "internal int ReleaseSender(ulong sender)",
                    "Remove(entry);"),
                "A departed sender's unplaced reservations are removed; its placed entries stay while the " +
                "host holds their objects (decision 75). Clear empties the table when SpawnSync is enabled or disabled."),
            Released("Multiplayer/World/SpawnSyncBuildingIntents.cs", "SpawnSyncBuildingIntentLedger.releasedUnplaced",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSyncBuildingIntents.cs",
                    "internal void TakeReleasedUnplaced(",
                    "releasedUnplaced.Clear();"),
                "The unplaced reservations released since the host last recorded them: a decline, an expiry or a " +
                "departed sender. Each one is recorded as released and taken once; Clear empties the list."),

            Released("Multiplayer/World/SpawnSyncRemovalRules.cs", "RemovalLedger.bySender",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSyncRemovalRules.cs",
                    "internal void ForgetSender(ulong sender)",
                    "bySender.Remove(sender)"),
                "A departed member's applied removals are forgotten (decision 95), so a member that joins again " +
                "numbers its operations afresh. Clear empties the table when SpawnSync is enabled or disabled."),
            Released("Multiplayer/World/SpawnSyncRemovalRules.cs", "RemovalLedger.order",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSyncRemovalRules.cs",
                    "internal void ForgetSender(ulong sender)",
                    "order.RemoveAll("),
                "The insertion order of the applied removals, kept in step with bySender: a departed member's entries " +
                "leave with it. Clear empties the list when SpawnSync is enabled or disabled."),
            Released("Multiplayer/World/RemovalTimedRules.cs", "Record.LastSequence",
                Departure | Teardown,
                Site("Multiplayer/World/RemovalTimedRules.cs",
                    "internal void ForgetSender(ulong sender)",
                    "LastSequence.Remove(sender)"),
                "The host's last summed work sequence per member, for each timed removal it runs (decision 107). A " +
                "departed member's sequences are forgotten, so a member that rejoins is summed afresh; a removal's " +
                "record leaves when it completes or is cancelled, and Clear empties the table when SpawnSync is " +
                "enabled or disabled."),

            Released("Multiplayer/World/SpawnSyncGuards.cs", "SpawnSyncPlacementBook.senders",
                Departure | Teardown,
                Site("Multiplayer/World/SpawnSyncGuards.cs",
                    "internal bool Forget(ulong sender)",
                    "senders.Remove(sender)"),
                "Each sender bucket holds both its bounded retry-to-canonical map and monotonic replay floor. " +
                "SpawnSync.OnPeerLeftLobby drops that whole bucket on departure, and OnSyncEnabled and " +
                "OnSyncDisabled clear all buckets."),

            NotPeer("Multiplayer/World/WGOStateSync.cs", "CaptureState.CurrentFingerprints",
                "Keyed by world-object key; the value is a state fingerprint, not a peer."),
            Released("Multiplayer/World/WGOStateSync.cs", "WGOStateSync.sequencerByOrigin",
                Departure | Epoch,
                Site("Multiplayer/World/WGOStateSync.cs",
                    "private void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "sequencerByOrigin.Remove(peerSteamId);"),
                "Each origin's receive cursor, an EpochDeltaSequencer in monotonic mode. Forgotten for the " +
                "released origin through the shared release notification the component subscribes to, and " +
                "cleared whole when the session tuple or the world generation changes."),
            Released("Multiplayer/World/WgoPeerRetryPolicy.cs", "WgoPeerRetryQueue.peers",
                Departure | Teardown,
                Site("Multiplayer/World/WgoPeerRetryPolicy.cs",
                    "public void Release(ulong peer)",
                    "peers.Remove(peer);"),
                "Keys a refused WGO publication still owes the peer. Released when the peer leaves (shared release " +
                "notification); cleared whole at teardown in ClearRecentDestroys. At most 256 keys per peer."),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoPublicationDelivery.Admitted",
                "The admitted peers of one publication, copied when the publication starts. The record lives for that " +
                "publication only and is dropped when its capture is released."),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoPublicationDelivery.Refused",
                "The peers one publication was refused by, recorded while it is sent. The record lives for that " +
                "publication only and is dropped when its capture is released."),
            NotPeer("Multiplayer/World/WGOStateSync.cs", "WGOStateSync.authoritativeFingerprints",
                "Keyed by world-object key; the value is a state fingerprint, not a peer."),
            NotPeer("Multiplayer/World/WGOStateSync.cs", "WGOStateSync.receiverSubscriptionHandler",
                CallbackDelegate),
            NotPeer("Multiplayer/World/WGOStateSync.cs", "WgoStateSnapshot.CompleteFingerprints",
                "Keyed by world-object key; the value is a state fingerprint, not a peer."),

            Released("Multiplayer/World/ZoneNavSequenceState.cs", "ZoneNavSequenceState.Received",
                Departure | Epoch,
                Site("Multiplayer/World/ZoneNavSequenceState.cs",
                    "internal void Forget(ulong origin)",
                    "Received.Remove(origin);"),
                SequenceRelease),

            Carried("Network/Diagnostics/NetworkTrafficCounters.cs", "NetworkTrafficSnapshot.peers",
                "Immutable copy inside one diagnostics snapshot."),
            Released("Network/Diagnostics/NetworkTrafficCounters.cs", "NetworkTrafficCounters.peers",
                Departure | Teardown,
                Site("Network/Diagnostics/NetworkTrafficCounters.cs",
                    "public void RemovePeer(ulong peer)",
                    "peers[i] = 0;")),

            Scoped("Network/Diagnostics/SessionLogContext.cs", "SessionLogContext.PeerAliases",
                Teardown,
                Site("Network/Diagnostics/SessionLogContext.cs",
                    "private static void ResetState()",
                    "PeerAliases.Clear();"),
                "Diagnostic alias per peer, kept for the whole session so log lines about a " +
                "departed peer stay readable."),

            Released("Network/Protocol/ReliableTransport.cs", "ReliableTransport.peers",
                Departure | Teardown | Epoch,
                Site("Network/Protocol/ReliableTransport.cs",
                    "public void RemovePeer(CSteamID peer)",
                    "peers.Remove(peer.m_SteamID);")),

            Carried("Network/Protocol/NativeBootstrapEnrollmentCodec.cs", "Frame.roster",
                "Decoded roster carried by one enrollment wire-frame value; it is not a live " +
                "peer-indexed table."),

            Released("Network/Protocol/ZoneNavEventOutbox.cs", "ZoneNavEventOutbox.streams",
                Departure | Teardown,
                Site("Network/Protocol/ZoneNavEventOutbox.cs",
                    "internal void RemovePeer(ulong peer)",
                    "streams.Remove(peer);")),

            Pruned("Network/Session/OnlineCoopManager.StateReadiness.cs", "OnlineCoopManager.pendingStateReceivers",
                Teardown,
                Site("Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "private bool PruneStateReceivers(ActorOperationSessionBinding session, Func<bool> recordGuard = null)",
                    "pendingStateReceivers.Remove(entry.Key);"),
                "Pruned against the peer's character admission, which the shared release revokes."),
            NotPeer("Network/Session/OnlineCoopManager.StateReadiness.cs",
                "PendingStateReceiver.ReportedNoticeSequences",
                "Contains convergence-notice sequence numbers for one active announcement episode, not peer IDs. " +
                "The set is cleared when the episode ends or its summary changes and goes with the pending " +
                "state-receiver record."),

            Scoped("Network/Session/OnlineCoopManager.ObservedMovement.cs", "OnlineCoopManager.refusedCutsceneWalkSenders",
                Teardown,
                Site("Network/Session/OnlineCoopManager.cs", "public void DisableOnlineCoop()",
                    "refusedCutsceneWalkSenders.Clear();"),
                "Senders whose CutsceneWalkTo was refused in this session, kept only so each refusal is " +
                "logged once. It grants no authority and changes no state; a departed peer's entry only " +
                "suppresses a repeated log line, so it is cleared with the session and not per peer."),
            Scoped("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                "OnlineCoopManager.partyExpectations", Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void ResetPartyCheckpointConvergence()",
                    "partyExpectations.Clear();"),
                "Exact actor entries bind a host selection to its authenticated session, load attempt " +
                "and accepted reference. A pending receiver may retire its matching actor entry, " +
                "but that prune is opportunistic; the whole map is cleared with readiness/session reset."),
            Scoped("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                "OnlineCoopManager.partyTransferOffers", Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void ResetPartyCheckpointConvergence()",
                    "partyTransferOffers.Clear();"),
                "Client-side offers are keyed by the local actor and carry the exact authenticated " +
                "session, load attempt and accepted reference; they are cleared when readiness " +
                "rebinds or the manager is torn down. This is not a connected-party roster."),
            Released("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                "OnlineCoopManager.partyTransactionAdmissions", Departure | Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void RetirePartyCheckpointExpectation(ulong actor,",
                    "partyTransactionAdmissions.Remove(actor);"),
                "One exact pending receiver admission per actor. Pruning releases the mapping only " +
                "for the same pending object; readiness/session reset clears the whole map."),
            Released("Multiplayer/Session/PartyHeadNoticeLinks.cs",
                "PartyHeadNoticeLinks.records", Departure | Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void RetirePartyCheckpointExpectation(ulong actor,",
                    "partyNoticeLinks.Release(actor, pending);"),
                "One host-side record per admitted recipient: the head revision last sent to it and the " +
                "link that notice carried. Retiring that same pending admission drops the record; " +
                "readiness/session reset clears the whole table."),
            Scoped("Multiplayer/Session/PartyDepartureHistory.cs",
                "PartyDepartureHistory.removedAt", Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void ResetPartyCheckpointConvergence()",
                    "partyHeadChain = null;"),
                "The host's first accepted departure head for each retained owner, kept when that owner " +
                "returns and through later checkpoints. It is deliberately session-scoped, not campaign " +
                "state: resetting or replacing the authenticated party head chain drops the whole table."),
            Scoped("Multiplayer/Session/PartyDepartureHistory.cs",
                "PartyDepartureHistory.lastInstalledRoster", Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void ResetPartyCheckpointConvergence()",
                    "partyHeadChain = null;"),
                "The last complete host roster accepted with the departure snapshot. It is needed to tell " +
                "a real later leave from a first-seen retained absentee; it is held only by the session's " +
                "published-head chain and drops with that chain on reset or epoch replacement."),
            Released("Multiplayer/Session/PartyBaselineDeliveryTracker.cs",
                "PartyBaselineDeliveryTracker.entries", Departure | Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void RetirePartyCheckpointExpectation(ulong actor,",
                    "partyBaselineDeliveries.Reset(actor);"),
                "A schedule is created only for a currently bound transaction admission. Its exact " +
                "retirement clears that actor's schedule; transaction/session replacement clears all."),
            Released("Multiplayer/Session/StateBaselineMessage.cs",
                "Limiter.answers", Departure | Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void RetirePartyCheckpointExpectation(ulong actor,",
                    "worldObjectResyncs.Reset(actor);"),
                "Host-side answer record for world-object resync requests (B6), one per member: the " +
                "time of its last answer and how many it has had. Retiring the member releases its " +
                "record; teardown and epoch change clear all of them (ResetPartyCheckpointConvergence)."),
            Released("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                "OnlineCoopManager.partySilentMembersReported", Departure | Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.PartyCheckpointConvergence.cs",
                    "partial void RetirePartyCheckpointExpectation(ulong actor,",
                    "partySilentMembersReported.Remove(actor);"),
                "Host-side marks, one per member of the current party, for members reported as not " +
                "confirming: the head the chat line was printed for and the transaction the log line " +
                "belongs to. Retiring or re-admitting the member clears its mark; a new transaction keeps " +
                "the marks of members that stay; readiness/session reset clears all."),

            Scoped("Multiplayer/Session/PartyConvergenceLane.cs",
                "PartyConvergenceLane.members", Teardown | Epoch,
                Site("Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "private void ResetStateReceiverReadiness()",
                    "nativeStateReadiness = null;"),
                "A client lane is owned by one native readiness record and carries that exact " +
                "attempt-roster baseline. Readiness reset drops the holder; this is not an " +
                "independent map of connected peers."),
            Retained("Multiplayer/Session/PartyConvergenceLane.cs",
                "PartyConvergenceLane.removals", PeerStoreTrigger.None, NoSite,
                "Lane-local membership tombstones deliberately survive a member's removal so a stale " +
                "delta cannot put that identity back. The portable lane has no production owner; its " +
                "tombstones are discarded with the lane instance, and no live session release is claimed."),
            NotPeer("Multiplayer/Session/PartyConvergenceLane.cs",
                "PartyLaterHeadObserver.pending",
                "Keys are host-head revisions, not Steam identities. The observer is held by one native " +
                "readiness state and its pending revision records go with that observer."),
            Carried("Multiplayer/Session/PartyConvergenceLane.cs", "PartyHeadDelta.removed",
                "Owned ascending member-ID snapshot in one immutable head-delta value; it is dropped " +
                "with that delta."),
            Carried("Multiplayer/Session/PartyConvergenceLane.cs",
                "PartyConvergenceSummary.removedSteamIds",
                "Canonical removed-member IDs carried by one parsed immutable convergence summary."),
            Carried("Multiplayer/Session/PartyConvergenceLane.cs",
                "PartyConvergenceSummary.removedRevisions",
                "Removal revisions paired with the IDs in one parsed immutable convergence summary."),

            Carried("Multiplayer/Session/PartyCheckpointConvergenceBridge.cs",
                "PartyCheckpointConvergenceBinding.roster",
                "Private copy of the exact authenticated load-invocation roster carried by one " +
                "checkpoint binding; it is not a live lobby-wide roster table."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs", "PartyCheckpointClaim.activeRoster",
                "Frozen active-roster copy carried by one accepted checkpoint-load claim."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs", "PartyCheckpointLoad.canonicalRemovals",
                "Canonical removal snapshot copied into one portable load plan; the plan owns it until " +
                "completion or discard."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs", "PartyCheckpointLoadReceipt.removedSteamIds",
                "Canonical removed-member IDs carried by one immutable load receipt."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs", "PartyCheckpointLoadReceipt.removedRevisions",
                "Removal revisions paired with the IDs in one immutable load receipt."),

            Carried("UI/Lobby/LobbyGUI.HostStart.LegacyConversion.cs",
                "LegacyHostStartConfirmation.LobbyRoster",
                "The frozen member roster held by one legacy host-start confirmation. It is dropped with that exact " +
                "confirmation when it is consumed, declined, retired as stale or its owning lobby is destroyed; it is " +
                "not a live peer table."),
            Carried("UI/Lobby/LobbyGUI.HostStart.LegacyConversion.cs",
                "LegacyManagedHandoffWait.LobbyRoster",
                "The confirmation roster copied into one managed-handoff wait. The exact wait is unsubscribed and cleared " +
                "when its selector callback runs or RetirePendingLegacyManagedHandoff retires it; a different lobby cannot " +
                "clear that successor wait."),
            Carried("UI/Lobby/LobbyGUI.HostStart.LegacyConversion.cs",
                "LegacyPrivateHostRead.LobbyRoster",
                "The frozen member roster carried by one private native-read state and copied into its handoff wait. The " +
                "active read is cleared only when that exact state completes, is cleaned up or aborts; its lobby teardown " +
                "aborts the owned continuation."),

            Carried("Network/Session/OnlineCoopManager.cs", "RedEyeIntroFormationState.DialogueAnchors",
                "Formation state of one intro cutscene; dropped with the formation object."),
            Carried("Network/Session/OnlineCoopManager.cs", "RedEyeIntroFormationState.SlotPositions",
                "Formation state of one intro cutscene; dropped with the formation object."),
            Pruned("Network/Session/OnlineCoopManager.cs", "OnlineCoopManager.staleSecondaryPeerIds",
                PeerStoreTrigger.None,
                Site("Network/Session/OnlineCoopManager.cs",
                    "private void DisableSecondaryRemotePeers()",
                    "staleSecondaryPeerIds.Clear();"),
                "Legacy scratch buffer for stale secondary IDs. The rewritten roster refresh " +
                "releases from an exact held-record snapshot and no longer populates this list; " +
                "DisableSecondaryRemotePeers still clears the buffer."),
            Pruned("Network/Session/OnlineCoopManager.cs", "OnlineCoopManager.dialogueNameTagBubbleOwners",
                PeerStoreTrigger.None,
                Site("Network/Session/OnlineCoopManager.cs",
                    "public void RestorePlayerNameTagForBubble(int bubbleInstanceId)",
                    "dialogueNameTagBubbleOwners.Remove(bubbleInstanceId);"),
                "Keyed by speech-bubble instance; the entry is removed when the bubble closes and " +
                "restores the name tag."),

            Released("Network/Steam/RunningWorldJoinAdmission.cs", "CompletedLobbyPeerAdmissions.completed",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "admittedLobbyPeers.Remove(peer.m_SteamID);")),

            Released("Network/Steam/SteamLobbyManager.PeerAdmission.cs",
                "SteamLobbyManager.deferredRunningLobbyMembers",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamLobbyManager.PeerAdmission.cs",
                    "internal void ForgetDepartedMember(CSteamID member)",
                    "deferredRunningLobbyMembers.Remove(member.m_SteamID);"),
                DepartedMemberRecords),

            Released("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.pendingMemberCompatibilityChecks",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamLobbyManager.PeerAdmission.cs",
                    "internal void ForgetDepartedMember(CSteamID member)",
                    "pendingMemberCompatibilityChecks.Remove(member.m_SteamID);"),
                DepartedMemberRecords),
            Released("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.validatedMemberCompatibility",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamLobbyManager.PeerAdmission.cs",
                    "internal void ForgetDepartedMember(CSteamID member)",
                    "validatedMemberCompatibility.Remove(member.m_SteamID);"),
                DepartedMemberRecords + " A lost member Steam still lists is no longer " +
                "compatibility-validated, even by the cached check."),

            Carried("Network/Steam/SteamP2PManager.InventoryEgress.cs", "InventorySyncEgressPin.ExpectedRecipients",
                "Roster captured for one inventory broadcast; dropped when that send completes."),
            Carried("Network/Steam/SteamP2PManager.InventoryEgress.cs", "InventorySyncEgressRoster.Members",
                "Roster captured for one inventory broadcast; dropped when that send completes."),
            Carried("Network/Steam/SteamP2PManager.InventoryEgress.cs", "InventorySyncEgressRoster.Recipients",
                "Roster captured for one inventory broadcast; dropped when that send completes."),

            Released("Network/Steam/SteamP2PManager.Movement.cs", "SteamP2PManager.latestMovement",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.Movement.cs",
                    "private void RemovePlayerMovementPeer(CSteamID peer)",
                    "latestMovement.Remove(peer.m_SteamID)")),

            Released("Network/Steam/SteamP2PManager.ReliableQueue.cs", "SteamP2PManager.reliableQueuesByPeer",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.ReliableQueue.cs",
                    "private void RemoveQueuedReliablePacketsFor(CSteamID peer)",
                    "CancelReliablePeerQueue(peerQueue);")),

            Released("Network/Steam/SteamP2PManager.HostSaveAdmission.cs", "SteamP2PManager.acceptedRunningGameJoins",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                    "internal void OnRunningJoinPeerLeft(CSteamID peer)",
                    "acceptedRunningGameJoins.Remove(peer.m_SteamID);")),
            Released("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                "SteamP2PManager.seenRunningGameJoinRequests",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                    "internal void OnRunningJoinPeerLeft(CSteamID peer)",
                    "seenRunningGameJoinRequests.Remove(peer.m_SteamID);")),
            Released("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                "SteamP2PManager.initialCohortAwaitingStateReceiverReady",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                    "internal void OnRunningJoinPeerLeft(CSteamID peer)",
                    "initialCohortAwaitingStateReceiverReady.Remove(peer.m_SteamID);")),

            Released("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs", "SteamP2PManager.zoneNavOutboxPeers",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                    "public void RemoveZoneNavEventOutboxPeer(CSteamID peer)",
                    "zoneNavOutboxPeers.Remove(peer.m_SteamID);")),
            Released("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs", "SteamP2PManager.zoneNavOutboxPeerAttempts",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                    "public void RemoveZoneNavEventOutboxPeer(CSteamID peer)",
                    "zoneNavOutboxPeerAttempts.Remove(peer.m_SteamID);")),

            Released("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.lastPacketRealtimeFrom",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "lastPacketRealtimeFrom.Remove(peer.m_SteamID);")),
            NotPeer("Network/Steam/SteamP2PManager.WorldGeneration.cs", "SteamP2PManager.WorldEnvelopeNonceSource",
                "Reads this player's own transport nonce when a world envelope is made; it names " +
                "no other peer."),
            Released("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.sessionPeers",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "sessionPeers.Remove(peer.m_SteamID);")),
            Released("Network/Steam/SteamP2PManager.cs", "SteamP2PManager._pendingPings",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void ReleasePeerBookkeeping(CSteamID peer)",
                    "_pendingPings.Remove(peer.m_SteamID);"),
                "Released with the peer. SendPing refuses a released recipient before it records " +
                "the ping, so no caller can re-create the entry for a released-but-listed peer."),
            Pruned("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.preLobbyAdmissionUntil",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private bool IsPreLobbyPeerAllowed(CSteamID peer)",
                    "preLobbyAdmissionUntil.Remove(peer.m_SteamID);"),
                "Short admission window for a peer that has not entered the lobby yet. It is " +
                "removed when the peer enters or the window expires, so it never holds a lobby " +
                "member."),
            Released("Network/Steam/SteamP2PManager.FaultInjection.cs", "SteamP2PManager.reliableFaultFloor",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.FaultInjection.cs",
                    "private void DiscardFaultPackets(CSteamID peer)",
                    "reliableFaultFloor.Remove(peer.m_SteamID);"),
                "Release time of the last Steam-reliable packet the developer fault plan holds for a " +
                "peer, so a later one never leaves first. Removed with the peer's held packets, and " +
                "cleared when either transport session boundary drops the plans."),
            Released("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.loggedUnvalidatedPeerPackets",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void OnPeerLeftLobby(CSteamID peer)",
                    "loggedUnvalidatedPeerPackets.Remove(peer.m_SteamID);")),
            Scoped("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.nextSendFailureWarningAt",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void ClearSendWarningThrottles()",
                    "nextSendFailureWarningAt.Clear();"),
                WarningThrottle),
            Scoped("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.suppressedSendFailureWarnings",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void ClearSendWarningThrottles()",
                    "suppressedSendFailureWarnings.Clear();"),
                WarningThrottle),
            Scoped("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.nextOversizedUnreliableWarningAt",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void ClearSendWarningThrottles()",
                    "nextOversizedUnreliableWarningAt.Clear();"),
                WarningThrottle),
            Scoped("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.suppressedOversizedUnreliableWarnings",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void ClearSendWarningThrottles()",
                    "suppressedOversizedUnreliableWarnings.Clear();"),
                WarningThrottle),

            Carried("Network/Steam/WorldParticipantRosterCodec.cs", "WorldParticipantRoster.Actors",
                "Actor list of one decoded world-participant roster frame."),

            Released("Network/Steam/WorldPresentationMembership.cs", "WorldPresentationMembership.peers",
                Departure | Teardown | Epoch,
                Site("Network/Steam/WorldPresentationMembership.cs",
                    "private void RemovePeer(ulong peerSteamId)",
                    "peers.Remove(peerSteamId)")),
            Released("Network/Steam/WorldPresentationMembership.cs", "WorldPresentationMembership.peerLifetimes",
                Departure | Teardown | Epoch,
                Site("Network/Steam/WorldPresentationMembership.cs",
                    "private void RemovePeer(ulong peerSteamId)",
                    "peerLifetimes.Remove(peerSteamId);")),
            Retained("Network/Steam/WorldPresentationMembership.cs",
                "WorldPresentationMembership.retiredPeerLifetimes",
                Teardown | Epoch,
                Site("Network/Steam/WorldPresentationMembership.cs",
                    "internal void Reset()",
                    "retiredPeerLifetimes.Clear();"),
                "Tombstone that permanently retires a departed peer's participation token for a " +
                "session whose roster revision is exhausted, so same-ID readmission cannot revive " +
                "an earlier capability."),

            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "OnlineDialoguePatches.remoteAnswerChoiceActors",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "internal static void PruneStaleRemoteAnswerPresentation()",
                    "remoteAnswerChoiceActors.Clear();"),
                "Presentation state of one remote answer menu. It is cleared when the menu closes " +
                "and pruned when the presentation is gone; there is no per-peer release hook."),
            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs", "OnlineDialoguePatches.remoteChoiceMenuActors",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "private static void ClearRemoteChoiceMenuOwnership()",
                    "remoteChoiceMenuActors.Clear();"),
                "Ownership state of one remote choice menu. It is cleared when that menu's " +
                "ownership is released; there is no per-peer release hook."),

            NotPeer("Multiplayer/Progression/QuestSideEffectSync.StoryItemRecord.cs",
                "QuestSideEffectSync.storyEpisodeSatisfied",
                "Keyed by a reviewed quest item id; the value is the ordinal of the episode of the story " +
                "holding it that this session already satisfied for the local character."),
            Retained("Multiplayer/Progression/StoryQuestItemHostRecorder.cs",
                "StoryQuestItemHostRecorder.lastSequence",
                Epoch,
                Site("Multiplayer/Progression/StoryQuestItemHost.cs",
                    "internal static void Bind(",
                    "recorder = new StoryQuestItemHostRecorder(lobbyId, hostSteamId, sessionEpoch, record);"),
                "Each sender's last processed report sequence, which refuses a copy or a replay of an " +
                "earlier report and is the acknowledgement the host returns. A departed sender's value " +
                "stays on purpose, because a replay of its old consumption must not be accepted later. " +
                "The only release is the recorder replacement in Bind, keyed to the session epoch, so " +
                "the trigger is the epoch change, not a world load."),

            NotPeer("Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                "CampaignBodyCapacityFlowProducerPatches.Pending",
                "Keyed by a locally generated request nonce, not by a peer."),
            Retained("Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                "CampaignBodyCapacityFlowProducerPatches.HostRequestNonces",
                Epoch,
                Site("Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                    "private static bool TryRetainOnlyCurrentHostSession(",
                    "HostRequestNonces.Clear();"),
                "Per-actor request nonces prevent replay within one host/world generation. The " +
                "table clears when the host session changes or a positively observed successor " +
                "world generation is accepted; unavailable generation proof preserves its custody."),

            Released("Patches/UI/MapGUIPatches.cs", "MapGUIPatches.circularAvatarTextures",
                Departure | Teardown,
                Site("Patches/UI/MapGUIPatches.cs",
                    "public static void RemoveRemotePlayerIndicator(string playerId)",
                    "circularAvatarTextures.Remove(steamId);"),
                "One avatar texture per Steam identity. A departed peer's texture is destroyed " +
                "with its map indicator, which the avatar teardown under HandlePeerLeftLobby " +
                "removes on both departure paths; the indicator cleanup destroys the rest. The " +
                "local player's entry lasts until that cleanup."),

            Scoped("UI/Chat/ChatBubble.cs", "ChatBubbleManager._remoteSpeechBubbleIds",
                Teardown,
                Site("UI/Chat/ChatBubble.cs",
                    "public static void Cleanup()",
                    "_remoteSpeechBubbleIds.Clear();"),
                "Speech-bubble speaker id per sender; a departed sender's id stays until the chat " +
                "bubbles are cleaned up."),

            NotPeer("UI/Lobby/FriendInviteGUI.cs", "FriendInviteGUI.friendSteamIDs",
                BrowserState),

            NotPeer("UI/Lobby/ServerBrowserGUI.cs", "ServerBrowserGUI.pingLabels",
                BrowserState),
            NotPeer("Multiplayer/World/ZoneNavSync.Events.cs", "ZoneNavSync.ScenePartyProbe",
                CallbackDelegate),

            NotPeer("UI/Lobby/ServerBrowserGUI.cs", "ServerBrowserGUI.activePingProbes",
                BrowserState),

            NotPeer("UI/Players/InGamePlayerListPanel.cs", "InGamePlayerListPanel.onKickRequested",
                CallbackDelegate),

            Pruned("UI/Players/PingIndicator.cs", "PingIndicator.peerStates",
                Teardown,
                Site("UI/Players/PingIndicator.cs",
                    "private void RemoveStalePeers()",
                    "peerStates.Remove(stalePeerKeys[i]);"),
                "Pruned on every roster refresh against the lobby roster without the released " +
                "peers: AddPeer leaves a released peer out of the active set, so its entry is " +
                "dropped at the next refresh even while Steam still lists it, and it is not " +
                "pinged in between."),
            Pruned("UI/Players/PingIndicator.cs", "PingIndicator.activePeers",
                PeerStoreTrigger.None,
                Site("UI/Players/PingIndicator.cs",
                    "private void RefreshActivePeers()",
                    "activePeers.Clear();"),
                "Scratch roster rebuilt from current lobby membership on every refresh."),
            Pruned("UI/Players/PingIndicator.cs", "PingIndicator.stalePeerKeys",
                PeerStoreTrigger.None,
                Site("UI/Players/PingIndicator.cs",
                    "private void RemoveStalePeers()",
                    "stalePeerKeys.Clear();"),
                ScratchBuffer),

            NotPeer("UI/Players/PlayerListPanel.cs", "PlayerListPanel.onKickRequested",
                CallbackDelegate),
            NotPeer("UI/Players/PlayerListPanel.cs", "PlayerAvatarKickClickHandler.onClicked",
                CallbackDelegate),

            Pruned("Multiplayer/Session/BaselineConvergenceTracker.cs", "BaselineConvergenceTracker.peers",
                Teardown,
                Site("Network/Session/OnlineCoopManager.StateReadiness.cs",
                    "private bool PruneStateReceivers(ActorOperationSessionBinding session, Func<bool> recordGuard = null)",
                    "baselineConvergence.Forget(entry.Key);"),
                "Owned by OnlineCoopManager and forgotten in the same step that prunes the peer's " +
                "pending state receiver, against the character admission the shared release " +
                "revokes. A repeated request forgets the entry before it begins again, and the " +
                "state-receiver reset clears the whole table."),

            Released("Multiplayer/Session/PeerSessionRecordTable.cs", "PeerSessionRecordTable.slots",
                Departure | Teardown,
                Site("Multiplayer/Session/PeerSessionRecordTable.cs",
                    "private int RemoveAndNotify(List<Slot> victims, PeerRecordReleaseReason reason)",
                    "slots.Remove(victim.Key.SteamId);"),
                "Slot storage of the generic record table; every release path removes the peer " +
                "here. Two production owners hold an instance: the work indicator's remote views, " +
                "whose own row pins the departure release, and OnlineCoopManager's avatar store " +
                "through PeerAvatarRecordStore, released by the leave path and the avatar " +
                "teardown. A new owner must release on the same boundaries."),

            ReleasedGap("Network/Protocol/ReliableSendScheduler.cs", "ReliableSendScheduler.peers",
                PeerStoreTrigger.None,
                NoSite,
                NotWiredYet),

            ReleasedGap("Network/Protocol/ReliableSendLanes.cs", "ReliableSendLanes.peers",
                PeerStoreTrigger.None,
                NoSite,
                NotWiredYet),

            Released("Multiplayer/Session/NativeFallbackProbeTracker.cs", "NativeFallbackProbeTracker.peers",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Session/NativeFallbackProbeTracker.cs",
                    "public void Forget(ulong peerId)",
                    "peers.Remove(peerId);"),
                "Native-route probe state, held by the transport's NativeRouteHealthMonitor. The shared " +
                "release forgets a released peer through ForgetPeerLiveness, and both transport session " +
                "boundaries clear it beside the liveness episodes."),

            Released("Multiplayer/Session/NativeRouteHealthMonitor.cs", "NativeRouteHealthMonitor.judged",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Session/NativeRouteHealthMonitor.cs",
                    "public void Forget(ulong peerId)",
                    "judged.Remove(peerId);"),
                "Which of the probe tracker's peers the transport's NativeRouteHealthMonitor judges. The " +
                "shared release forgets a released peer with the tracker's entry through ForgetPeerLiveness, " +
                "and both transport session boundaries clear it."),

            Released("Multiplayer/Progression/PresentationShadowReceiver.cs", "PresentationShadowReceiver.owners",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Progression/PresentationShadowReceiver.cs",
                    "public bool Forget(ulong ownerSteamId",
                    "owners[index] = 0UL;"),
                "The shadow presentation receiver's senders, at most four, each with the checkpoint of " +
                "its open presentation and that presentation's cleanup ledger, discharged by Let. The " +
                "shared release forgets a released sender through ForgetPresentationShadowPeer, and both " +
                "transport session boundaries clear the table."),

            Released("Multiplayer/Operations/HostCommandRateLimiter.cs", "HostCommandRateLimiter.windows",
                Departure,
                Site("Multiplayer/Operations/HostCommandComposition.cs",
                    "public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)",
                    "owner.limiter.Forget(steamId);"),
                "Per-actor command windows of the host command rate limiter, and the per-member windows of " +
                "the heads query answerer, which is a second instance of this table. The composition's peer " +
                "release forgets a departed peer's window in both. The composition is ended at lobby exit, " +
                "takes both limiters with it, and a new session epoch builds new ones."),

            NotPeer("Multiplayer/Operations/ScriptOperationLineage.cs",
                "ScriptAuthoritySnapshot.admissionGenerationOf",
                "A resolver delegate the caller supplies with one authority snapshot: asked for an " +
                "actor, it answers that actor's current admission generation. It stores no peer " +
                "identity and goes with the snapshot value. The host's script operations build the " +
                "only snapshot in the running mod (CaptureSnapshot)."),
            NotPeer("Multiplayer/Operations/ScriptOperationHost.cs", "ScriptOperationHost.worldGeneration",
                CallbackDelegate),
            NotPeer("Multiplayer/Operations/ScriptOperationHost.cs", "ScriptOperationHost.currentAdmission",
                CallbackDelegate),
            NotPeer("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.waitingFrames",
                "Keyed by the operation ID of one request still in flight, not by a peer. It holds the " +
                "bytes of the last waiting answer to that request, so an identical copy is refused. Its " +
                "entry is removed when the request ends, and the whole table is cleared when the sender closes."),
            Carried("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.admissionGuards",
                "The map keyed by a request's first operation ID carries each native-call admission predicate, which " +
                "may retain its exact target, save and session roots. The sender expires and removes that " +
                "predicate when the request completes; Close expires and clears remaining admissions before " +
                "the sender is left inactive. A re-entered session gets a new sender and fresh table."),
            NotPeer("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.admissionGuardOwners",
                "Maps each active or retry operation ID to its first operation ID, not to a peer. The sender " +
                "updates this index when a stale request receives a fresh ID, removes it when the request " +
                "ends, and closes the old sender on session replacement."),
            Carried("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.operationAdmissionGuards",
                "Maps an operation ID to the exact lease that carries its request's native-call predicate into " +
                "transport and retries. A fresh retry ID retires the old lease; terminal completion and Close " +
                "detach the predicate so a stale queued check cannot retain target, save or session roots. The " +
                "new sender created on re-entry starts empty."),
            NotPeer("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.retiredAdmissionGuards",
                "Bounded tombstones keyed by retired operation IDs, not peers. They let later callbacks in a " +
                "retry batch resolve the request's already-retired false guard; closures captured earlier keep " +
                "their own retired lease and remain false after eviction. The exact sender evicts tombstones " +
                "FIFO at its fixed capacity, and Close expires their shared admission state."),
            NotPeer("Multiplayer/Operations/HostCommandClientSender.cs",
                "HostCommandClientSender.retiredAdmissionGuardOrder",
                "FIFO order of retired operation IDs, not peers. It is bounded with the sender's tombstone map, " +
                "which lets later callbacks resolve a false guard for a retired retry while that batch drains. " +
                "Already-captured leases remain retired independently of eviction; session replacement creates " +
                "a new sender with an empty queue."),

            Released("Multiplayer/Operations/ScriptOperationLineage.cs", "ScriptOperationLedger.slots",
                Departure | Teardown,
                Site("Multiplayer/Operations/ScriptOperationHost.cs",
                    "internal int ReleaseActor(ulong actorSteamId)",
                    "ledger.InvalidateActor(actorSteamId)"),
                "The open scripts of the host session's ledger, keyed by script instance id, each fixed to the " +
                "player who started it. The composition registers the host's script operations with the hub: a " +
                "departure closes that player's scripts, and the session's end, a world change and a load close them all."),

            ReleasedGap("Multiplayer/Gameplay/HitArbitrationPolicy.cs", "HitArbitrationModel.cadence",
                PeerStoreTrigger.None,
                NoSite,
                "Phase D table that nothing in the running mod owns an instance of yet. It holds each attacker's " +
                "accepted hit times per target, keyed by Steam id and target, for the cadence window. The window " +
                "prunes the times, and ReleaseActor and RemoveTarget drop the keys, but no caller runs them yet, so " +
                "whoever wires the model must call ReleaseActor when that peer is released."),
            ReleasedGap("Multiplayer/Gameplay/HitArbitrationPolicy.cs", "HitArbitrationModel.operations",
                PeerStoreTrigger.None,
                NoSite,
                "Phase D table that nothing in the running mod owns an instance of yet. It holds each applied " +
                "operation keyed by attacker, target and operation id, bounded oldest-first. ReleaseActor and " +
                "RemoveTarget drop the entries, but no caller runs them yet, so whoever wires the model must call " +
                "ReleaseActor when that peer is released."),
            Released("Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "Record.LastSummed", Departure,
                Site("Multiplayer/Gameplay/SharedWorkSumPolicy.cs",
                    "internal void ForgetActor(ulong steamId)",
                    "record.LastSummed.Remove(steamId);"),
                "Each contributor's last summed work sequence for one shared ordinary object (decision 106), keyed by " +
                "Steam id. The combat sync's peer release calls ForgetSharedHitActor, which drops that peer's entries " +
                "from every record. At most four a record."),
            Released("Multiplayer/Gameplay/SermonStartBook.cs", "SermonStartBook.answers",
                Departure,
                Site("Multiplayer/Gameplay/SermonStartBook.cs",
                    "internal int ReleaseActor(",
                    "answers.Remove(operationId)")),

            // Decisions 89-92: the scene start book and approvals are session-only. Nothing here is saved.
            Released("Multiplayer/Gameplay/SceneStartBook.cs", "SceneStartBook.lastSequence",
                Departure,
                Site("Multiplayer/Gameplay/SceneStartBook.cs",
                    "public void ReleaseRunner(",
                    "lastSequence.Remove(runner)")),
            NotPeer("Multiplayer/Gameplay/SceneStartBook.cs", "SceneStartBook.running",
                "Keyed by the scene ID, not by a peer; the value is the one runner of the scene's copy. A runner who " +
                "leaves ends its copies (ReleaseRunner), a scene's end frees its copy (EndScene), and the book is " +
                "rebuilt for each session generation."),
            NotPeer("Multiplayer/Gameplay/SceneStartApprovals.cs", "SceneStartApprovals.currentHost",
                "A delegate that reads the current host's Steam ID. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartApprovals.cs", "SceneStartApprovals.currentGeneration",
                "A delegate that reads the current session generation. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartOpenAnnounce.cs", "SceneStartOpenAnnounce.nextSequence",
                "A delegate that hands out the guest's next scene.start sequence (d-cov3c). It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneObjectGraphAnnounce.cs", "SceneObjectGraphAnnounce.nextSequence",
                "A delegate that hands out the guest's next scene.start sequence (decision 116). It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartSend.cs", "SceneStartLiveFanOut.currentGeneration",
                "A delegate that reads the current session generation. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartSend.cs", "SceneStartLiveFanOut.hostSteamId",
                "A delegate that reads the host's Steam ID. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartSend.cs", "SceneStartLiveFanOut.admittedMembers",
                "A delegate that lists the lobby's members for one send. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartSend.cs", "SceneStartLiveFanOut.sendToMember",
                "A delegate that sends one approval notice on opcode 131. It holds no peer state."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs", "RetainedCutsceneSessionReceiver.isApprovedSceneRunner",
                "A delegate that reads the session-only approval store for one runner and scene. It holds no peer state."),
            NotPeer("Multiplayer/Gameplay/SceneStartApprovals.cs", "LobbyHostRunLedger.live",
                "Keyed by the scene ID; the values list the runners whose copy of the scene is live, for the host's log only " +
                "(decisions 93 and CI). Nothing admits, refuses or applies an effect from it. A runner's copy ends at its " +
                "completion frame, and the whole ledger is replaced at each session reset. A runner who leaves without a " +
                "completion stays listed until that reset, which can only add a log line."),
            NotPeer("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs", "RetainedCutsceneSessionReceiver.observeGuestLobbyHostAnnounce",
                "A delegate that tells the host's log about a guest's lobby-host announce. It only observes; it holds no peer state."),

            NotPeer("Multiplayer/Gameplay/SermonStartArbitration.cs", "SermonStartArbiter.seenOperations",
                "Keyed by the operation id of each sermon start, not by a peer. Every contender's operation id is " +
                "added in each round and never removed, so a repeated id stays refused for the arbiter's life. " +
                "One arbiter exists per session epoch and church, and nothing bounds the set."),
            Released("Multiplayer/Progression/DungeonEntryHandshake.cs", "DungeonEntryApprovalTable.records",
                Departure,
                Site("Multiplayer/Progression/DungeonEntrySync.cs",
                    "public int ReleasePeer(",
                    "owner.approvals.Remove(steamId)")),

            Released("Multiplayer/Progression/DungeonEntryHandshake.cs", "DungeonFloorRowRecords.leaves",
                Departure,
                Site("Multiplayer/Progression/DungeonEntrySync.cs",
                    "public int ReleasePeer(",
                    "owner.floorRows.ForgetLeave(steamId)")),

            Released("Multiplayer/Progression/DungeonOccupancyLedger.cs", "DungeonOccupancyLedger.admittedSessions",
                Departure,
                Site("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                    "internal bool Disconnect(",
                    "admittedSessions.Remove(actor.SteamId);")),

            Released("Multiplayer/Progression/DungeonOccupancyLedger.cs", "DungeonOccupancyLedger.arrivals",
                Departure,
                Site("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                    "public int ReleasePeer(",
                    "RemoveEverywhere(steamId);")),

            Released("Multiplayer/Progression/DungeonOccupancyLedger.cs", "DungeonOccupancyLedger.occupants",
                Departure,
                Site("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                    "public int ReleasePeer(",
                    "RemoveEverywhere(steamId);")),
            Scoped("Multiplayer/Progression/DungeonOccupancyLedger.cs", "DungeonOccupancyLedger.holderGenerations",
                Teardown,
                Site("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                    "public int ReleaseAll(",
                    "holderGenerations.Clear();"),
                "Host Steam id to per-floor holder tenure. It is retained across floor transitions so handoffs remain ordered, then cleared with the active session by ReleaseAll; starting a new host mirror also replaces it."),
            NotPeer("Multiplayer/Progression/DungeonFloorChestProtocol.cs",
                "DungeonFloorChestSnapshotOrder.sequences",
                "Monotonic snapshot order per floor key. The values are counters, while the string keys identify chests, not peers."),
            NotPeer("Multiplayer/Progression/DungeonFloorChestProtocol.cs",
                "DungeonFloorChestTakes.seenSnapshots",
                "The last host-assigned snapshot sequence per floor key. The string keys identify chests and the values are counters, not peers."),
            Released("Multiplayer/Progression/DungeonFloorChestProtocol.cs", "DungeonFloorChestForwards.byRequester",
                Departure | Teardown,
                Site("Multiplayer/Progression/DungeonFloorChestProtocol.cs",
                    "internal static void OnPeerLeft(",
                    "me.Forwards.ReleaseRequester(departed);"),
                "The host's open floor chest forwards, keyed by requester. A departed requester's entries are dropped, and a departed holder's are answered and removed by OnPeerLeft in the same call. Bounded, and cleared with the session by ResetFloorChestState."),

            Carried("Multiplayer/Progression/PresentationCommand.cs", "PresentationCommand.roster",
                "Private copy of the ordered party roster inside one immutable formation command, " +
                "at most four members. It lives as long as the command instance, which a " +
                "presentation checkpoint may keep until the checkpoint is dropped. The shadow " +
                "receiver's checkpoints keep decoded commands until each presentation is let go; " +
                "nothing in the running mod builds a formation command."),
            Released("Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                "DropClaimRuntimeState.RequesterLifetimes", Departure,
                Site("Multiplayer/Gameplay/CombatSync.DropClaims.cs",
                    "private void ForgetDropClaimRequester(ulong requester)",
                    "state.RequesterLifetimes.Remove(requester);"),
                "Current requester membership token. The explicit release hook removes only this peer's token and withdraws its unawarded work."),
            Released("Multiplayer/Gameplay/CombatSync.ReachObservation.cs",
                "CombatSync.combatReachLines", Departure | Teardown,
                Site("Multiplayer/Gameplay/CombatSync.Spawners.cs",
                    "protected override void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "ForgetCombatReachPeer(peerSteamId);"),
                "Lines the host wrote about one peer's combat receives, one count per peer, at most a few a session. " +
                "The peer's count is released when the peer leaves or is lost; the table is cleared when the sync is enabled or disabled."),
            Released("Multiplayer/Gameplay/CombatSync.ReachObservation.cs",
                "CombatSync.combatReachCalibration", Departure | Teardown,
                Site("Multiplayer/Gameplay/CombatSync.Spawners.cs",
                    "protected override void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "ForgetCombatReachPeer(peerSteamId);"),
                "The shared hits the host measured, one record per peer, at most eight peers, which nothing reads to " +
                "decide a hit. ForgetCombatReachPeer writes the peer's record as one line and removes it when the peer " +
                "leaves or is lost; the sync's enable and disable write and clear the rest."),
            Carried("Multiplayer/Gameplay/DeathClaimPolicy.cs", "IncomingDeathClaim.Claimants",
                "Member of the record IncomingDeathClaimStore keeps per object state. The store " +
                "releases it with the object, the sync and the world, not per peer, so a departed " +
                "claimant's claim on a state still down stays recorded. At most four a state."),
            Released("Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                "ObjectDeathCoordinator.actorLifetimes", Departure,
                Site("Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                    "internal void ReleaseActor(ulong actor)",
                    "actorLifetimes.Remove(actor);"),
                "Current membership token per claimant of a host-settled object death. The combat sync's " +
                "peer release calls ReleaseActor, which removes only this peer's token, withdraws its queued " +
                "claims and ends its unsettled grants."),
            Released("Multiplayer/Gameplay/ObjectDeathArbitration.cs",
                "ObjectDeathAnswerMemory.answers", Departure,
                Site("Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                    "internal void ReleaseActor(ulong actor)",
                    "answers.ForgetActor(actor);"),
                "The host's answers to a client's last 64 object-death attempts, at most 16 clients. The " +
                "combat sync's peer release forgets the released client's answers through ReleaseActor."),
            Released("Multiplayer/Gameplay/ObjectDeathArbitration.cs",
                "ObjectDeathAnswerMemory.actorOrder", Departure,
                Site("Multiplayer/Gameplay/ObjectDeathCoordinator.cs",
                    "internal void ReleaseActor(ulong actor)",
                    "answers.ForgetActor(actor);"),
                "The eviction order of the clients the answer memory holds. ForgetActor removes a released " +
                "client from it together with its answers."),
            Carried("Multiplayer/Persistence/ActorOperationIntervalRecords.cs",
                "ActorOperationIntervalBirth.eligibleActors",
                "Immutable eligible-actor census copied into the birth record; it is checkpoint metadata, not a live peer table."),
            NotPeer("Multiplayer/Persistence/ActorOperationIntervalStore.cs",
                "PhysicalCheckpoint.ComponentLengths",
                "Component byte lengths indexed by checkpoint component; the values describe storage, not peer identities."),
            Carried("Multiplayer/Persistence/CheckpointManifest.cs",
                "CheckpointBootstrapPurpose.acceptedRoster",
                PersistedRecord),
            Released("Multiplayer/World/WGOStateSync.cs", "WGOStateSync.originLifetimes", Departure,
                Site("Multiplayer/World/WGOStateSync.cs",
                    "private void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "originLifetimes.Remove(peerSteamId);"),
                "Exact origin-membership token removed on explicit peer release. This pins the per-origin removal and does not claim an epoch-wide clear."),
            Released("Multiplayer/Session/SaveTransferManager.cs", "SaveTransferManager.outgoingSaveTransfers",
                Departure | Teardown,
                Site("Multiplayer/Session/SaveTransferManager.cs",
                    "public static void OnPeerUnavailable(CSteamID peer, string reason)",
                    "ForgetOutgoingSaveTransfer(peer);"),
                "The legacy save transfers this host is still sending, one per client. The shared release " +
                "drops a released client's transfer first, Reset clears them all at the session boundary, and " +
                "a finished, cancelled or stalled transfer removes itself."),
            Released("Multiplayer/Gameplay/ZombieWorkerBook.cs", "ZombieWorkerBook.carriers",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/ZombieWorkerBook.cs",
                    "internal int ReleasePeer(ulong actorSteamId)",
                    "carriers.Remove(workerUniqueId);"),
                "The peer that last took a zombie worker from a workbench or mine, keyed by worker id. Host only. " +
                "A record ends when its peer leaves (ReleasePeer, from the composition's peer release) or when the " +
                "worker goes into stock by an applied removal, take or porter take (RetireCarrier). The host is never " +
                "recorded as a carrier. The book ends with its session."),
            Retained("Network/Diagnostics/ClientLogRelay.cs", "ClientLogRelay.relayedChars",
                Epoch,
                Site("Network/Diagnostics/ClientLogRelay.cs",
                    "internal static void WriteRelayedBatch(",
                    "relayedChars.Clear();"),
                "Host only: how much log text this host wrote for each sender in the current lobby, the cap on what " +
                "one member can make it write. A departed member keeps its count, so leaving and joining again does " +
                "not reset the cap. The table is cleared when a batch from another lobby arrives: one entry per sender."),
            Scoped("Network/Diagnostics/ClientLogRelay.cs", "ClientLogRelay.tags",
                Epoch,
                Site("Network/Diagnostics/ClientLogRelay.cs",
                    "internal static void WriteRelayedBatch(",
                    "tags.Clear();"),
                "Host only: each sender's resolved nametag for its relayed log lines, asked for again at the start " +
                "of each of its streams. A departed sender's tag stays until a batch from another lobby clears the " +
                "table: one short string per sender."),
        };

        private static PeerOwnedStore[] BuildScalars() => new[]
        {
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.Materialization.cs",
                "WarmHostStartFacts.HostSteamId",
                "Host of the one-shot warmed host-start facts. The entry is used at most once, for exactly the " +
                "same receipt, roster and host, and is replaced by the next warm-up or dropped by its use."),
            Pruned("Multiplayer/Gameplay/CraftSync.Baselines.cs", "CraftSync.craftBaselineMismatchSender",
                PeerStoreTrigger.EpochChange,
                Site("Multiplayer/Gameplay/CraftSync.Baselines.cs",
                    "private void NoteCraftBaselineMismatch(CSteamID sender, ulong epoch)",
                    "craftBaselineMismatchSender = sender.m_SteamID;"),
                "The host whose craft census grace period is running. It is read only together with the same " +
                "session epoch and an open grace mark, which an applied baseline clears, and the next mismatch " +
                "replaces it, so a departed host's value never applies to another session or offer."),
            Pruned("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.playerLineSpeaker",
                PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "private void ClearPlayerLineSpeaker()",
                    "playerLineSpeaker = CSteamID.Nil;"),
                "The participant whose click advanced the current player line, for one shared dialogue. It is " +
                "cleared when that dialogue ends, closes or resets, and read only while it still names that dialogue."),
            Pruned("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.playerLineSpeakerDialogue",
                PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "private void ClearPlayerLineSpeaker()",
                    "playerLineSpeakerDialogue = CSteamID.Nil;"),
                "The dialogue owner the line speaker was recorded for; cleared with the line speaker."),
            NotPeer("Network/Session/PartyReload.cs", "PartyReload.hostToken",
                "A random token naming one in-game load of the whole party; it is not a peer identity."),
            NotPeer("Network/Session/PartyReload.cs", "PartyReload.memberToken",
                "A random token naming the in-game load this member follows; it is not a peer identity."),
            NotPeer("Network/Session/PartyReload.cs", "PartyReload.memberLobby",
                LobbyIdentity),
            Pruned("Network/Session/PartyReload.cs", "PartyReload.memberHost",
                PeerStoreTrigger.None,
                Site("Network/Session/PartyReload.cs",
                    "private static void EndMember()",
                    "memberHost = CSteamID.Nil;"),
                "The host whose in-game load this member rejoins; cleared when that rejoin ends, succeeds, fails " +
                "or times out."),
            NotPeer("Network/Steam/SteamLobbyManager.ClientJoin.cs", "SteamLobbyManager.pendingClientLobbyOpenLobbyId",
                LobbyIdentity),
            Pruned("Network/Steam/SteamLobbyManager.ClientJoin.cs", "SteamLobbyManager.pendingClientLobbyOpenOwner",
                PeerStoreTrigger.None,
                Site("Network/Steam/SteamLobbyManager.ClientJoin.cs",
                    "private void CancelPendingClientLobbyOpen()",
                    "pendingClientLobbyOpenOwner = CSteamID.Nil;"),
                "The lobby owner a joining client waits on before it opens the lobby screen. A changed owner ends " +
                "the wait, and the field is cleared when the screen opens or the wait is cancelled."),
            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs", "OnlineDialoguePatches.lineSpeakerChooser",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "internal static void ResetRemoteDialogueState()",
                    "lineSpeakerChooser = CSteamID.Nil;"),
                "The remote player whose answer chose the line shown next. It is cleared once that line is shown " +
                "and when the remote dialogue state resets."),
            Carried("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "MultiAnswerPresentationState.LineSpeakerChooser",
                "Field of one answer-menu presentation state; dropped with that presentation."),
            Carried("Multiplayer/Operations/GraphOnBehalfRules.cs", "RequestKey.SenderSteamId",
                "The authenticated sender of one graph.onbehalf:v1 request, held only as part of the book's record key " +
                "(note GB). The book drops every record of a departed sender through ReleasePeer."),
            Carried("Multiplayer/Gameplay/CraftContainerDeltaPolicy.cs", "CraftContainerDeltaFacts.SenderSteamId",
                "The authenticated sender of one craft container delta, read by the host's admission check for that one " +
                "call. The facts object is built per call from the host's ledger and is never stored or sent."),
            Carried("Multiplayer/Gameplay/CraftSync.cs", "PayerAuthoritySnapshot.RemoteOwner",
                "The station's current remote owner captured for one admitted craft-start attempt. The method-local " +
                "snapshot is held only by that attempt's currentness checks, which re-read the host's live owner, " +
                "expiry and lease revision before and after callback-capable payer validation and after its own grant."),
            Carried("Multiplayer/Gameplay/SharedWorkSumPolicy.cs", "SharedWorkContext.HostSteamId",
                "The host's own Steam id, passed in for one sum call and never stored. The sum policy keeps no copy of it."),
            Carried("Multiplayer/Gameplay/ZombieWorkerBook.cs", "ZombieWorkerBook.hostActorSteamId",
                "The host actor fixed when HostCommandComposition creates this session's worker book. The book is immutable " +
                "for that actor and each zombie-worker route closes over that exact book; the identity goes away when the " +
                "composition drops the book."),
            Carried("Multiplayer/Operations/SceneWriteWire.cs", "SceneWriteRequest.SenderSteamId",
                "The authenticated sender of one scene write, set by the host before its applier runs (SceneWriteCommandHandler). " +
                "It lives in the request record of that one call and is never sent or stored."),
            Carried("Multiplayer/Operations/SceneWriteFamilyAppliers.cs", "SceneWriteSpawnCall.OriginSteamId",
                "The origin of one scene spawn, copied from the request's authenticated sender into the spawn call. It lives for " +
                "that applier call; the host keeps the origin only in its spawn origin entry (SpawnSync.sceneSpawnOrigins)."),
            Carried("Patches/Online/Progression/AchievementRelayPatches.cs",
                "HostAwardReceiveContext.Sender",
                "The authenticated current lobby owner carried in one exact member award context and dropped with " +
                "that native callback receipt."),
            Carried("Patches/Online/Progression/AchievementRelayPatches.cs",
                "HostAwardReceiveContext.Recipient",
                "The local member account carried in one exact host award context and dropped with that native callback receipt."),
            Retained("Multiplayer/Persistence/MemberLocalStateStore.cs",
                "MemberLocalStateRecord.FishHostSteamId",
                PeerStoreTrigger.None,
                NoSite,
                "The host that a member's pending fish outcomes were sent to. The member keeps the outcomes after its " +
                "host leaves, so a rejoin of the same campaign with the same host sends them again. Forgetting the host " +
                "would lose a completed catch. An outcome for another host drops the old list first."),
            Retained("Multiplayer/Persistence/HostCommandDurableIntentIndex.cs",
                "HostCommandDurableIntentRecord.SenderSteamId",
                PeerStoreTrigger.None,
                NoSite,
                "The authenticated sender of one durable host command intent. The record is kept after its player " +
                "leaves, so a rejoining player cannot apply the same intent again, which is the rule the session ledger " +
                "keeps. The index is not wired to play; a durable route must add its own release rule before it is wired."),
            Released("Multiplayer/Operations/HostCommandHeadsStore.cs", "HostCommandHeadsStore.hostSteamId",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Operations/HostCommandHeadsStore.cs",
                    "public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)",
                    "Release();"),
                "The host of the client's heads store. The store is begun for one lobby session. The host " +
                "leaving, lobby exit and an epoch change each release it, and a release clears its heads."),
            Released("Multiplayer/Operations/HostCommandClientSender.cs", "HostCommandClientSender.hostSteamId",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Operations/HostCommandClientSender.cs",
                    "public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)",
                    "Close(HostCommandTrackerCloseReason.Teardown);"),
                "The host of the client's request sender. The sender is begun with the heads store for one " +
                "lobby session. The host leaving closes it, lobby exit and an epoch change close it through " +
                "the release hub, and every request it still holds is failed, never sent again."),
            Scoped("Multiplayer/Progression/DungeonEntrySync.cs", "DungeonEntrySync.occupancyMirrorHost",
                Teardown | Epoch,
                Site("Multiplayer/Progression/DungeonEntrySync.cs",
                    "public void SessionStopped()",
                    "occupancyMirrorHost = 0UL;"),
                "The authenticated host whose occupancy mirror this receiver installed. SessionStopped ends the mirror and clears this id; EnsureHostOccupancyMirror replaces it when the session binding changes."),
            NotPeer("Multiplayer/Progression/DungeonEntrySync.cs", "PendingDeathLeave.HostOccupancyRevision",
                "Revision baseline held by DungeonEntrySync.pendingDeathLeave. HostConfirmsDeathLeave compares it with a " +
                "newer snapshot from the captured host and epoch, then proves the actor is absent from the captured floor. " +
                "This is a counter and floor-vacancy proof, not a host Steam ID; it disappears with the pending record " +
                "on admission, host proof, binding invalidation or session stop."),
            Scoped("Multiplayer/Progression/DungeonOccupancyLedger.cs", "DungeonOccupancyLedger.hostOccupancyAuthoritySteamId",
                Teardown | Epoch,
                Site("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                    "internal void EndHostOccupancyMirror(",
                    "hostOccupancyAuthoritySteamId = 0UL;"),
                "The authenticated host whose occupancy is mirrored by this ledger. EndHostOccupancyMirror clears it on session stop, while BeginHostOccupancyMirror replaces it for a new binding."),
            NotPeer("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                "DungeonOccupancyLedger.hostOccupancySessionEpoch",
                "The session epoch paired with the mirrored host id, reset when the mirror ends; it identifies a session boundary rather than a peer."),
            NotPeer("Multiplayer/Progression/DungeonOccupancyLedger.cs",
                "DungeonOccupancyLedger.lastHostOccupancyRevision",
                "The last accepted host snapshot revision. It is a replay counter for the active mirror, reset with that mirror, not a peer id."),
            Carried("Multiplayer/Persistence/NativeArtifactEvidenceProvider.cs", "NativeArtifactEvidenceBinding.expectedHost",
                "The saved host's Steam id that this binding compares, carried by an immutable binding " +
                "for one admission with no per-peer lifetime."),
            Carried("Multiplayer/Persistence/ReturningClaimDecisionGate.cs",
                "ReturningClaimDecisionGate.hostSteamId",
                "The host of one ordinary-return gate. The gate is one value per transfer attempt, holds " +
                "no peer store and is dropped with its attempt. The row holds it from the first local " +
                "candidate (PendingCheckpointTransferRequest.ReturningGate)."),
            NotPeer("Multiplayer/Chat/DebugCommandTargeting.cs",
                "DebugCommandTargetReceipt.LobbyId",
                "Captured by one command invocation to fence session replacement; this " +
                "lobby identity is not a peer-owned store."),
            Carried("Multiplayer/Chat/DebugCommandTargeting.cs",
                "DebugCommandTargetReceipt.LobbyOwner",
                "Captured in a stack-scoped debug-command receipt and discarded when " +
                "that one command returns."),

            Carried("Multiplayer/Gameplay/WorkIndicatorSync.RemotePresentation.cs",
                "RemoteIndicatorBinding.Actor", ValueRecord),
            NotPeer("Multiplayer/Gameplay/WorkIndicatorSync.RemotePresentation.cs",
                "RemoteIndicatorBinding.LobbyId", LobbyIdentity),

            Carried("Features/ManualSave/ManualSaveOperationBinding.cs",
                "ManualSaveOperationBinding.lobbyOwnerSteamId",
                ValueRecord),

            Carried("Multiplayer/Environment/GameTimeSync.Clock.cs", "ClockAuthority.expectedHost",
                ValueRecord),

            Carried("Multiplayer/Environment/SleepSessionAuthority.cs",
                "SleepSessionAuthority.hostSteamId", ValueRecord),
            Carried("Multiplayer/Environment/SleepSessionAuthority.cs",
                "SleepSessionObservation.HostSteamId", ValueRecord),

            Carried("Multiplayer/Progression/PresentationShadowReceiver.cs",
                "Entry.SenderNonce",
                "Proven sender-incarnation identity carried by one bounded receiver entry. It " +
                "survives reliable-transport object replacement with the same nonce and is " +
                "discarded with that entry on Forget or Clear; no separate persistence or " +
                "cleanup is claimed."),

            Carried("Multiplayer/Environment/WeatherSnapshotCodec.cs", "WeatherSnapshot.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Environment/WeatherSync.cs", "DeferredPresentation.Sender",
                ValueRecord),

            Carried("Multiplayer/Gameplay/CraftMessageCodec.cs", "CraftMessage.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Gameplay/CraftSync.CompletionAuthority.cs", "CraftCompletionAuthority.releasedOwner",
                ValueRecord),

            Carried("Multiplayer/Gameplay/CraftSync.Preparation.cs", "CraftSnapshotContext.Sender",
                ValueRecord),
            NotPeer("Multiplayer/Gameplay/CraftSync.Preparation.cs", "CraftSnapshotContext.LobbyId",
                LobbyIdentity),
            Carried("Multiplayer/Gameplay/CraftSync.Preparation.cs", "CraftSnapshotContext.HostId",
                ValueRecord),
            Carried("Multiplayer/Gameplay/CraftSync.Preparation.cs", "CraftPolicy.Owner",
                ValueRecord),

            Carried("Multiplayer/Gameplay/CraftSync.cs", "ReleasedRemoteLease.OwnerSteamId",
                ValueRecord),


            Carried("Multiplayer/Gameplay/DropIdentityLifetime.cs", "DropIdentityLifetimeScope.SessionHostSteamId",
                ValueRecord),

            NotPeer("Multiplayer/Gameplay/FishingPresentationSync.cs", "SessionTarget.LobbyId",
                LobbyIdentity),
            Carried("Multiplayer/Gameplay/FishingPresentationSync.cs", "RemoteCleanup.PeerId",
                ValueRecord),

            Carried("Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs", "FishingRecipeUnlockMessage.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Gameplay/InventorySnapshotV2Codec.cs", "Snapshot.OriginSteamId",
                WireRecord),
            Carried("Multiplayer/Gameplay/InventorySync.SnapshotSend.cs",
                "SnapshotReliableDispatchProof.OriginSteamId",
                "Exact origin carried by the proof attached to its payload in a ConditionalWeakTable; capture and deferred dispatch recheck the same session, sequence, payload bytes and decoded origin."),

            Released("Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs", "PendingPersonalUse.HostSteamId",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/InventorySync.cs",
                    "internal void OnPeerLeftLobby(CSteamID peer)",
                    "pending.HostSteamId == peer.m_SteamID"),
                "Field of the single pending personal-use request, which the inventory release " +
                "hook settles when its host is the departing peer."),

            Carried("Multiplayer/Gameplay/InventorySync.OperationV3Lifetime.cs", "OperationV3Lease.Sender",
                ValueRecord),

            Carried("Multiplayer/Gameplay/InventorySync.SnapshotReceiveLease.cs", "SnapshotReceiveLease.Sender",
                ValueRecord),

            Carried("Multiplayer/Gameplay/InventorySync.SnapshotSequence.cs", "RetainedSnapshotSequence.HostSteamId",
                ValueRecord),

            Carried("Multiplayer/Gameplay/PlayerTradeManager.cs", "HostTrade.Inviter",
                "Entry field of PlayerTradeManager.hostTrades; released with that entry."),
            Carried("Multiplayer/Gameplay/PlayerTradeManager.cs", "HostTrade.Invitee",
                "Entry field of PlayerTradeManager.hostTrades; released with that entry."),
            Released("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.localPartner",
                Departure | Teardown,
                Site("Multiplayer/Gameplay/PlayerTradeManager.cs",
                    "public void NotifyPeerLeft(CSteamID peer)",
                    "CancelLocalTrade(\"Trade ended because the other player left.\", askHost);")),
            Pruned("Multiplayer/Gameplay/PlayerTradeManager.cs", "PlayerTradeManager.promptTargetSteamId",
                PeerStoreTrigger.None,
                Site("Multiplayer/Gameplay/PlayerTradeManager.cs",
                    "public void ClearInteractionPrompt()",
                    "promptTargetSteamId = CSteamID.Nil;"),
                "Target of the trade interaction prompt; cleared whenever the prompt is " +
                "dismissed."),

            Carried("Multiplayer/Gameplay/PlayerTradeWireCodec.cs", "PlayerTradeWireHeader.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Operations/ActorOperationSession.cs", "ActorOperationSessionBinding.HostSteamId",
                ValueRecord),
            Carried("Multiplayer/Persistence/CampaignRecordsBinder.cs", "CampaignRecordsBinding.HostSteamId",
                "The host identity in one immutable six-field campaign-world binding. It has no independent lifetime; " +
                "CampaignRecordsBinder compares and drops the exact binding value."),
            Carried("Multiplayer/Operations/HostCommandPendingTracker.cs", "HostCommandPendingTracker.hostSteamId",
                "Host identity fixed when the sender-side pending tracker is created for one actor " +
                "and one epoch. It is never reassigned and goes away with the tracker. The client sender " +
                "owns the tracker and closes it; the sender's own host row is released through the hub."),

            Carried("Multiplayer/Persistence/ArtifactCustodyRecords.cs",
                "ArtifactProjectionBinding.OwnerActorSteamId",
                PersistedRecord),
            NotPeer("Multiplayer/Persistence/ArtifactCustodyRecords.cs",
                "ArtifactProjectionBinding.OwnerCharacterRevision",
                "A character revision counter, not a peer identity."),
            Carried("Multiplayer/Persistence/ArtifactCustodyRecords.cs",
                "RetiredArtifactProjectionRecord.OwnerActorSteamId",
                PersistedRecord),
            NotPeer("Multiplayer/Persistence/ArtifactCustodyRecords.cs",
                "RetiredArtifactProjectionRecord.OwnerCharacterRevision",
                "A character revision counter, not a peer identity."),
            Carried("Multiplayer/Persistence/ArtifactCustodyRecords.cs", "TurnInEscrowSource.OwnerActorSteamId",
                PersistedRecord),
            Carried("Multiplayer/Persistence/ArtifactCustodyRecords.cs", "TurnInEscrowRecord.OwnerActorSteamId",
                PersistedRecord),

            Carried("Multiplayer/Persistence/ArtifactProjectionClosure.cs",
                "ArtifactProjectionCapsuleSnapshot.OwnerActorSteamId",
                PersistedRecord),
            Carried("Multiplayer/Persistence/ArtifactProjectionClosure.cs",
                "ArtifactProjectionSavedHostShadowSnapshot.HostActorSteamId",
                PersistedRecord),

            Carried("Multiplayer/Persistence/CampaignCharacterCapsuleSidecars.cs",
                "CampaignCharacterArtifactProjectionSection.OwnerSteamId",
                PersistedRecord),

            Carried("Multiplayer/Persistence/CampaignCharacterProfileBodyCapture.cs",
                "CampaignCharacterProfileBodyCapture.OwnerSteamId",
                PersistedRecord),

            Carried("Multiplayer/Persistence/CheckpointNativeCapture.cs", "CheckpointNativeCapture.HostSteamId",
                PersistedRecord),
            NotPeer("Multiplayer/Persistence/DepartureCustody.cs", "DepartureCustodyTracker.hostSteamId",
                "The hosting player's own identity, fixed when the tracker is built. It is the one identity " +
                "the tracker refuses as a member, so it is never followed and has nothing to release."),
            Carried("Multiplayer/Persistence/CheckpointReplicaAckOwner.cs",
                "FailureOperation.peerSteamId",
                "Target peer carried by one immutable, owner-minted queued failure operation with its exact " +
                "session and pending entry incarnations; the operation is discarded with its worker item."),
            Carried("Multiplayer/Persistence/ReturningCharacterShadow.cs",
                "ReturningShadowObservation.HostSteamId",
                "Session host named by one shadow observation, used only to label its lines; it " +
                "is dropped with that observation and has no peer lifetime of its own."),
            Carried("Multiplayer/Persistence/StoppedSaveCut.cs", "StoppedSaveCut.hostSteamId",
                "Host identity bound to one exact stopped-save attempt; it is carried with the cut " +
                "object and checked against the current-host reader."),
            Carried("Multiplayer/Persistence/StoppedSaveCut.cs", "StoppedSaveCutSealed.HostSteamId",
                "Host identity frozen into one sealed stopped-save evidence value; it has no " +
                "independent peer lifetime apart from that exact value."),
            Carried("Multiplayer/Persistence/HostCheckpointSeams.cs", "HostCheckpointCensus.HostSteamId",
                "Host identity read with one census of the authenticated admitted actors; it is " +
                "carried by that immutable reading and compared with the next reading, and it has " +
                "no peer lifetime apart from the checkpoint attempt that holds it."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs",
                "HostCheckpointUploadedBody.SenderSteamId",
                "The authenticated sender the transport reported for one uploaded character body; it " +
                "is carried by that value, checked against the character's owner when the round " +
                "offers it, and dropped with the value."),
            Carried("Multiplayer/Persistence/HostCheckpointRecordRound.cs",
                "HostCheckpointUploadedBody.OwnerSteamId",
                "Whose character one uploaded body claims to be; carried by that value and checked " +
                "against the asked members and the sender, then dropped with the value."),
            Carried("Multiplayer/Persistence/SaveCutItemHold.cs", "SaveCutHeldEntry.Sender",
                "The sender one held frame was admitted from, carried by that entry of a lane's " +
                "SaveCutHeldQueue. The queue releases it: ForgetSender returns a leaving player's entries, " +
                "Clear returns every entry at the session's end, and it holds at most 128. Each lane " +
                "names its own queue in its own row."),
            Carried("Multiplayer/Gameplay/CraftSync.Settlement.cs", "HeldSettle.Sender",
                "The requester of each craft settlement request held while the item hold is on, carried by " +
                "that entry of the craft lane's SaveCutHeldQueue. ForgetSettlementsOf (a peer left) takes that " +
                "peer's entries with ForgetSender and drops or refuses them, and ResetSettlementState clears " +
                "the queue with the session. It holds at most 128."),
            Carried("Multiplayer/Operations/HostCommandLeaseHold.cs", "HeldFrame.Sender",
                "The sender of each craft lease request the host command route holds while the item hold is on, carried by " +
                "that entry of the hold queue. ReleaseSender (a peer left) takes that peer's entries and answers or drops " +
                "them; ReleaseAll (the session ended) drops the rest. It holds at most 32 per sender and 128 in all."),
            Carried("Multiplayer/Gameplay/InventorySync.ChestHold.cs", "HeldChestMove.Sender",
                "The sender of each chest deposit or starter claim held while the item hold is on, carried by that " +
                "entry of the chest lane's SaveCutHeldQueue. ChestMovesReleasedFor (a peer left) takes that peer's " +
                "entries with ForgetSender and drops them with no frame sent; ChestHoldDisabled (the session ended) " +
                "clears the queue. It holds at most 128."),
            Carried("Multiplayer/Gameplay/InventorySync.PersonalHold.cs", "HeldPersonalUse.Sender",
                "The sender of each personal-use request held while the item hold is on, carried by that entry " +
                "of the personal lane's SaveCutHeldQueue. ForgetSender (InventorySync.PersonalUseReleasedFor, a peer " +
                "left) takes that peer's entries and drops them with no frame sent; PersonalHoldDisabled (the session " +
                "ended) clears the queue. It holds at most 128."),
            Carried("Multiplayer/Gameplay/PlayerTradeManager.Hold.cs", "HeldTradeFrame.Sender",
                "The sender of each readiness request and uncommitted cancellation held while the item hold is on, " +
                "carried by that entry of the trade lane's SaveCutHeldQueue. ForgetTradeFramesOf (a peer left) takes " +
                "that peer's entries with ForgetSender and drops them with no frame sent; DropTradeFramesAtSessionEnd " +
                "(the session ended) clears the queue. It holds at most 128."),
            Carried("Multiplayer/Gameplay/CombatSync.DropClaims.cs", "HeldPickupRequest.Sender",
                "The requester of each pickup request held while the item hold is on, carried by that entry of the " +
                "drop-claim lane's SaveCutHeldQueue. ForgetDropClaimRequester (a peer left) takes that peer's entries " +
                "with ForgetSender, and PickupHoldDisabled (the session ended) clears the queue. It holds at most 128."),
            Carried("Network/Protocol/MultiplayerSaveMessageCodec.cs", "MultiplayerSaveSession.HostSteamId",
                "Host identity of the session tuple one multiplayer-save value names; it is carried by " +
                "that immutable value and compared with the receiver's own session, and it has no peer " +
                "lifetime apart from the value."),
            Carried("Network/Protocol/MultiplayerSaveMessageCodec.cs", "Frame.MemberSteamId", WireRecord),
            Carried("Network/Protocol/MultiplayerSaveUploadAssembler.cs",
                "MultiplayerSaveCompletedUpload.MemberSteamId",
                "Whose character one completed upload claims to be, equal to the authenticated sender; " +
                "carried by that value, handed to the round's offer and dropped with it."),
            Carried("Network/Protocol/MultiplayerSaveUploadAssembler.cs", "Slot.MemberSteamId",
                "The member one open round asked, held by the round's upload collector until the " +
                "collector is closed at the round's exit; a member that leaves ends the round through " +
                "the census, so no per-peer release is needed."),
            Carried("Network/Protocol/MultiplayerSaveFrameBudget.cs", "Key.SenderSteamId",
                "Sender half of a frame-budget window key. A budget is owned by the host runtime of the " +
                "multiplayer save and by the member's side of the lane; the host runtime calls Forget for " +
                "a released sender in OnPeerLeft and Clear when it is retired, and the member's side " +
                "clears its budget at the end of the session (both calls are pinned by source scans in " +
                "HostCheckpointCoordinatorTests)."),
            Carried("Network/Protocol/CraftSettlementFrameBudget.cs", "Key.SenderSteamId",
                "Sender half of a frame-budget window key of the craft settlement lane. The transport owns the " +
                "budget: CraftSync.OnPeerLeftLobby has it Forget a departed sender, it is Cleared when the " +
                "session binding changes, and it never holds more than its capacity of windows."),

            Carried("Multiplayer/Persistence/NativeBootstrapH1FreshProfileAdmission.cs",
                "NativeBootstrapH1FreshProfileAdmission.OwnerSteamId",
                "Owner ID carried by one exact H1 fresh-profile admission value; it is dropped with " +
                "that admission evidence, not kept in a live peer store."),
            Carried("Multiplayer/Persistence/NativeBootstrapH1Namespace.cs",
                "NativeBootstrapH1Namespace.HostSteamId",
                "Host identity of one durable account-local H1 namespace claim; it is carried by that " +
                "exact claim rather than keyed in a live per-peer table."),
            Carried("Multiplayer/Persistence/LegacySlotParsers.cs", "LegacySidecarFacts.FlaggedHost",
                "Host entry read from one legacy position sidecar; it is carried by that parsed value, " +
                "compared once with the local player and dropped with the value, and has no peer " +
                "lifetime."),
            Carried("Multiplayer/Persistence/LegacySlotClassifier.cs", "LegacySlotClassification.HostSteamId",
                "Host of one legacy-save verdict, always the local player; it is carried by that " +
                "immutable verdict and dropped with it, not kept in a live peer store."),
            Carried("Multiplayer/Persistence/LegacyConversionClaim.cs", "LegacyConversionClaim.HostSteamId",
                "Host identity of one durable legacy conversion claim; it is carried by that exact " +
                "claim record rather than keyed in a live per-peer table."),
            Carried("Multiplayer/Persistence/LegacyConversionCoordinator.cs",
                "LegacyConversionLiveCapture.HostSteamId",
                "Owner of the one character a live legacy-save capture returned; it is carried by that " +
                "immutable capture, compared once with the claimed host and dropped with it, and is " +
                "not kept in a live peer store."),
            Carried("Multiplayer/Persistence/LegacyConversionRecords.cs", "LegacyConversionCapture.HostSteamId",
                "Owner of the one character a durable legacy conversion capture record holds; it is " +
                "carried by that exact record and has no peer lifetime."),
            Carried("Multiplayer/Persistence/LegacyCampaignOriginEvidence.cs",
                "LegacyCampaignOriginEvidence.HostSteamId",
                "Host identity carried by one canonical legacy-origin evidence value. The encoded " +
                "evidence may be persisted or transported, but this decoded field is not an independent " +
                "mutable peer store."),
            Carried("Multiplayer/Persistence/CampaignCharacterOwnerHistory.cs",
                "CampaignCharacterOwnerHistory.OwnerSteamId",
                "The importing character's owner is immutable data in the durable GKCR owner-history section. It is " +
                "encoded and retained with that exact character record, not held in a peer/session table or cleared on leave."),
            Carried("Multiplayer/Session/LegacyConversionProduction.OfficialRead.cs",
                "ConfirmedOriginalSourceAdmission.expectedOwner",
                "Expected owner carried by the one-use confirmed-original-source admission passed to a single conversion " +
                "run. It is checked against the exact claim while the captured session/read is current and is dropped when " +
                "the coordinator call returns; no session table retains it."),
            Carried("Multiplayer/Persistence/NativeBootstrapH2EntrantAdmission.cs",
                "NativeBootstrapH2EntrantAdmission.OwnerSteamId",
                "Owner ID carried by one exact H2 entrant-admission evidence value; it is dropped " +
                "with that value, not kept in a live peer store."),
            Carried("Multiplayer/Persistence/CampaignNewcomerAdmission.cs",
                "CampaignNewcomerAdmission.OwnerSteamId",
                "Owner ID carried by one exact newcomer-admission evidence value; it is dropped " +
                "with that value, not kept in a live peer store."),
            Carried("Multiplayer/Persistence/NativeBootstrapH2Publication.cs", "H1Inputs.HostSteamId",
                "Host identity carried by one H1 publication-input value for the exact H2 operation; " +
                "it has no independent peer lifetime."),
            Carried("Multiplayer/Persistence/NativeBootstrapH2Publication.cs",
                "NativeBootstrapH1BootstrapFacts.HostSteamId",
                "Host identity carried by one validated H1 bootstrap-facts value; dropped with that " +
                "exact facts record."),

            Carried("Multiplayer/Players/JoinerProfileManager.CaptureCommit.cs", "ProfileCommitScope.host",
                ValueRecord),

            Carried("Multiplayer/Players/JoinerProfileManager.NativeBootstrapEntrant.cs",
                "NativeBootstrapH2DecodedEntrantEvidence.OwnerSteamId",
                "Owner ID carried by one decoded H2 entrant-evidence value and checked against the " +
                "admitted actor before its use."),
            Carried("Multiplayer/Session/CampaignNewcomerEntrantRecords.cs",
                "AttemptIdentity.HostSteamId",
                "The host of the one attempt a newcomer prepare named, compared with each started " +
                "attempt; content only, dropped with this player's newcomer record."),
            Carried("Multiplayer/Session/CampaignNewcomerRunningJoinEnrollment.cs",
                "CampaignNewcomerRunningJoinEnrollment.peer",
                "The joining peer of one running-join newcomer enrollment, captured from its " +
                "accepted request; dropped with that enrollment."),
            Carried("Multiplayer/Persistence/CampaignNewcomerEnrollmentPublication.cs",
                "NewcomerBaseFacts.SavedHostSteamId",
                "The ID on the saved-host row of the committed head the facts were read from, which " +
                "may be absent from the session and decides no newcomer's position; content only, " +
                "dropped with the facts."),
            Carried("Multiplayer/Players/JoinerProfileManager.CampaignNewcomer.cs",
                "CampaignNewcomerDecodedEvidence.OwnerSteamId",
                "Owner ID carried by one decoded newcomer-evidence value and checked against the " +
                "admitted newcomer before its use."),
            Carried("Multiplayer/Players/JoinerProfileManager.NativeBootstrapEntrant.cs",
                "NativeBootstrapVerifiedHostRecipe.HostSteamId",
                "Host ID carried by one exact verified host-recipe value; it is discarded with that " +
                "recipe evidence."),
            Carried("Multiplayer/Players/JoinerProfileManager.NativeBootstrapH1ProfileAdmission.cs",
                "NativeBootstrapH1DecodedProfileEvidence.OwnerSteamId",
                "Owner ID carried by one decoded H1 profile-evidence value and checked against the " +
                "admitted actor before its use."),
            Carried("Multiplayer/Players/JoinerProfileManager.Startup.cs",
                "NativeReceivedClientActivationToken.HostSteamId",
                "Host identity carried by one immutable client-activation token attached to its " +
                "exact startup entry. TryBegin checks the current actor session and lobby owner; " +
                "TryComplete rechecks the entry, activation phase and current lobby owner. The " +
                "token has no independent per-peer lifetime."),
            Carried("Multiplayer/Players/JoinerProfileManager.Startup.cs",
                "NativeStartupEntryAdmission.HostActivationPeerSteamId",
                "The authenticated nonlocal roster peer selected for one disabled-online typed " +
                "host startup. It is captured from the exact active world-entry attempt, checked " +
                "against the lobby and actor session at every activation phase, and carried only " +
                "by that startup entry until its receipt retires."),
            Carried("Multiplayer/Players/JoinerProfileManager.Startup.cs",
                "NativeTypedHostActivationToken.PeerSteamId",
                "The exact peer copied from one host startup entry into its private activation " +
                "token. Each guarded activation stage revalidates the source entry and authorized " +
                "roster peer; the identity has no lifetime apart from that token."),

            Released("Multiplayer/Players/LiveWgoTransformFrame.cs", "LiveWgoTransformScope.SenderSteamId",
                Departure | Teardown,
                Site("Multiplayer/Players/LiveWGOTransformSync.cs",
                    "protected override void OnPeerSequencesForgotten(ulong peerSteamId)",
                    "RetireScopedTargets(releasedScope);"),
                "Sender carried by the authenticated transform scope retained with a client's marks " +
                "and live targets. The release hook resets those marks and removes that sender's " +
                "exact scoped targets; a changed wire replay key retires marks, while a same-key " +
                "peer-lifetime replacement retires only its old targets."),
            Carried("Multiplayer/Players/LiveWgoTransformFrame.cs", "LiveWgoTransformScope.SenderNonce",
                "The envelope's numeric sender nonce carried by one authenticated live-transform scope; " +
                "the scope and its targets are retired with the sender or world."),
            Carried("Network/Steam/SteamP2PManager.cs", "LiveWgoTransformReceiveProof.Sender",
                "The authenticated sender value carried by one receive proof. The proof is retained only " +
                "by its live-transform scope, which is dropped on sender or world retirement."),
            Carried("Network/Steam/SteamP2PManager.cs", "LiveWgoTransformReceiveProof.SenderNonce",
                "The envelope nonce carried by one live-transform receive proof; the retained peer-lifetime " +
                "token and scope are discarded when the sender or world retires."),

            Carried("Multiplayer/Players/ObservedCutsceneMovement.cs", "ObservedCutsceneMovement.peer",
                ValueRecord),

            Carried("Multiplayer/Players/PlayerCampaignBaselineCodec.cs",
                "PlayerCampaignBaselineSnapshot.OriginSteamId",
                WireRecord),

            Carried("Multiplayer/Players/PlayerParitySync.Baselines.cs",
                "CampaignSequenceAcknowledgement.OriginSteamId",
                WireRecord),
            Carried("Multiplayer/Players/PlayerParitySync.Baselines.cs",
                "CampaignSequenceAcknowledgement.OriginTransportSessionNonce",
                WireRecord),
            Carried("Multiplayer/Players/PlayerParitySync.Baselines.cs", "PlayerParitySnapshot.OriginSteamId",
                WireRecord),
            Carried("Multiplayer/Players/RemotePlayerParityPresentation.cs",
                "RemotePlayerParityPresentation.OriginSteamId",
                "Authenticated origin carried by one immutable presentation value and checked against " +
                "its captured admission; the value has no peer lifetime of its own."),
            Carried("Multiplayer/Players/PlayerParitySync.Baselines.cs", "LocalCampaignScope.HostSteamId",
                ValueRecord),
            Carried("Multiplayer/Players/PlayerParitySync.Baselines.cs",
                "ReceiverBaselineLifetime.RemoteHostTransportNonce",
                ValueRecord),
            Carried("Patches/Online/Players/PlayerParamSyncPatches.cs",
                "HostCampaignCheckpointAdmission.authenticatedHostSteamId",
                "Authenticated host identity captured in one exact receive-admission object and " +
                "carried through that invocation's campaign-parameter application and one-use write scopes."),

            Carried("Multiplayer/Progression/CampaignBodyCapacityIntentMessage.cs",
                "CampaignBodyCapacityIntentMessage.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Progression/StoryQuestItemMessage.cs",
                "StoryQuestItemMessage.HostSteamId",
                WireRecord),
            Carried("Multiplayer/Progression/StoryQuestItemHost.cs", "PendingEvent.Sender",
                "Sender on a member-report event in the bounded FIFO shared with host observations. The event " +
                "is removed when processed or discarded, Bind, Unbind and DiscardPending drop the queue, and " +
                "sender admission is rechecked when the report reaches the head."),
            Carried("Multiplayer/Progression/StoryQuestItemHostRecorder.cs",
                "StoryQuestItemHostEvidence.HostSteamId",
                "Session host identity captured in one host-owned observation evidence value and checked against " +
                "the recorder binding; the evidence is dropped with its queued event or observation call."),
            Carried("Multiplayer/Progression/StoryQuestItemHostRecorder.cs",
                "StoryQuestItemHostRecorder.hostSteamId",
                "The host of the session the judge is bound to; the recorder is replaced with the session."),

            Carried("Multiplayer/Progression/DLCSync.RefugeeReceiving.cs", "RefugeeReceiveScope.sender",
                ValueRecord),

            Carried("Multiplayer/Progression/DLCSync.TavernReceiving.cs", "TavernReceiveScope.sender",
                ValueRecord),

            Carried("Multiplayer/Progression/DLCSync.cs", "DlcSnapshotIdentity.HostSteamId",
                "Host of one snapshot's identity block, read from the frame and compared with the receiver's bound " +
                "host before the body is read; the identity is a transient value and is never stored."),

            Carried("Multiplayer/Progression/ObserverCameraLeaseOwner.cs",
                "ObserverCameraPresentationToken.SenderSteamId",
                "Sender of the exact camera-lease presentation token. The token is carried only by " +
                "the matching remote cutscene session and lease; it is not an independently keyed peer store."),
            Carried("Multiplayer/Progression/ObserverCameraPresentationAuthority.cs",
                "ObserverCameraPresentationState.SenderSteamId",
                "Sender copied into one transient camera-authority comparison record; the record is " +
                "discarded with that validation call and is not a peer store."),

            Carried("Multiplayer/Progression/DialogueBranchChoice.cs", "DialogueBranchChoice.MenuOwnerSteamId",
                WireRecord),

            NotPeer("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.dialogueInitiator",
                "Single compatibility owner slot for the local dialogue or selected remote record; the exact remote owner is held by its retained record, not by a per-peer table."),
            NotPeer("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.LastDialogueAdvancer",
                "Single visual anchor for the current dialogue, updated by local advances or selected-owner projection; it is not an independent per-peer record."),
            Pruned("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.pendingRemoteOptionSender",
                PeerStoreTrigger.None,
                Site("Multiplayer/Progression/DialogueSync.cs",
                    "internal void ClearPendingRemoteOptions(CSteamID senderID)",
                    "pendingRemoteOptionSender = CSteamID.Nil;"),
                "Sender of remote dialogue options that are waiting to be shown; cleared when " +
                "they are shown or discarded."),
            NotPeer("Multiplayer/Progression/DialogueSync.cs", "DialogueSync.pendingRemoteOptionGeneration",
                GenerationCounter),
            Carried("Multiplayer/Progression/DialogueSessionShadow.cs", "DialogueBranchIdentity.MenuOwnerSteamId",
                "Member of a branch identity held by the shadow's branch map, which is cleared at the session boundary."),
            Carried("Multiplayer/Progression/DialogueSync.cs", "RemoteMenuGrant.OwnerSender",
                "Field of the active remote menu grant; the grant is dropped when the menu closes " +
                "or its owner's actor admission stops being current."),
            Carried("Multiplayer/Progression/RemoteDialoguePresentationLifetime.cs",
                "RemoteDialoguePresentationLease.OwnerSteamId",
                "Owner identity carried by one exact native-menu presentation lifetime; discarded " +
                "when that lease is retired."),
            Carried("Multiplayer/Progression/DialogueSync.cs", "PendingRemoteChoiceCandidate.SenderID",
                "Field of a pending remote dialogue record; dropped when that record is consumed " +
                "or discarded."),
            Carried("Multiplayer/Progression/DialogueSync.cs", "PendingRemoteChoiceCandidate.MenuOwnerSteamId",
                "Field of a pending remote dialogue record; dropped when that record is consumed " +
                "or discarded."),

            Carried("Multiplayer/Progression/DungeonSnapshotCodec.cs", "DungeonRegistrySnapshot.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Progression/DungeonSync.cs", "PendingSnapshot.Sender",
                ValueRecord),

            Carried("Multiplayer/Progression/QuestMessageCodec.cs", "QuestMessage.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Progression/TechSnapshotCodec.cs", "TechSnapshot.HostSteamId",
                WireRecord),

            NotPeer("Multiplayer/Session/GameLoadSync.WorldEntry.cs", "GameLoadSync.worldEntryLobby",
                LobbyIdentity),
            Scoped("Multiplayer/Session/GameLoadSync.WorldEntry.cs", "GameLoadSync.worldEntryHost",
                Load,
                Site("Multiplayer/Session/GameLoadSync.WorldEntry.cs",
                    "private bool BeginWorldEntryPreparation(WorldEntryLoadAttempt attempt,",
                    "worldEntryHost = new CSteamID(attempt.HostSteamId);"),
                "Host of the current world-entry attempt; replaced when the next attempt begins."),
            NotPeer("Multiplayer/Session/GameLoadSync.WorldEntry.cs", "GameLoadSync.worldEntryLocal",
                "The local player's own identity for the attempt, not a remote peer."),

            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "NativeBootstrapEnrollmentAttempt.HostSteamId",
                "Host ID held by one exact frozen enrollment-attempt tuple and dropped with that " +
                "attempt record."),
            Carried("Multiplayer/Persistence/LegacyNativeImportWitness.cs",
                "LegacyNativeImportWitness.LocalOwner",
                "Immutable owner ID in one exact native-import witness. The encoded copy is content; " +
                "a decoded witness remains inert until bound to that live import, and the ID has no " +
                "lifetime apart from its witness record."),
            Carried("Multiplayer/Persistence/ReturningPeerClaimTransport.cs",
                "Key.Peer",
                "Authenticated peer component of one immutable replay key. The key is held only by " +
                "a returning-claim entry table: the newcomer lane's, inside its exact HostEnrollment " +
                "(including any bounded publication redelivery lifetime) and dropped with that " +
                "enrollment, and the ordinary-return lane's own table inside the host's per-attempt " +
                "claim state, dropped with that attempt, that peer or that session."),
            Carried("Multiplayer/Session/PartyCheckpointConvergenceBridge.cs",
                "PartyCheckpointConvergenceBinding.HostSteamId",
                "Authenticated host identity carried by one immutable checkpoint binding and checked " +
                "against its exact session; it has no peer lifetime apart from that binding."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs",
                "PartyCheckpointClaim.HostSteamId",
                "Saved host identity carried by one accepted checkpoint-load claim."),
            Carried("Multiplayer/Session/PartyCheckpointLoad.cs",
                "PartyCheckpointLoadReceipt.HostSteamId",
                "Saved host identity carried by one immutable checkpoint-load receipt."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "UndecodableFrameTarget.Sender",
                "Sender paired with an exact enrollment and session snapshot for undecodable-frame accounting. " +
                "It is captured before callback-capable role checks, then currentness is revalidated before any " +
                "budget mutation and the target is dropped with the receive attempt."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentCoordinator.cs",
                "UndecodableFrameTarget.SessionHostSteamId",
                "Session-host identity in the exact enrollment snapshot for undecodable-frame accounting. It is " +
                "captured before callback-capable role checks and revalidated against the active enrollment " +
                "before any budget mutation, then dropped with the receive attempt."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H2Serve.cs",
                "ReleasedH2CheckpointTransferAdmission.peer",
                "Entrant ID bound into one checkpoint-transfer proof minted for that exact " +
                "authenticated request; the proof lives and is dropped with its host transfer row."),
            Carried("Multiplayer/Session/NativeBootstrapEnrollmentReceiveGate.cs",
                "NativeBootstrapEnrollmentReceiveContext.SessionHostSteamId",
                "Session host ID captured in one exact receive context and dropped with that context."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "NativeBootstrapH1CapturedStorageProof.hostSteamId",
                "Host identity carried by one captured H1 storage-proof value and tied to its exact " +
                "attempt; it has no independent peer lifetime."),
            Carried("Multiplayer/Session/NativeCampaignBootstrapCoordinator.H1.cs",
                "NativeBootstrapH1StorageIdentitySnapshot.hostSteamId",
                "Host identity captured by one exact H1 storage-identity snapshot and checked against " +
                "its current attempt."),

            Carried("Multiplayer/Session/SaveHashCache.cs", "Entry.hostId",
                ValueRecord),

            Released("Multiplayer/Session/ServedCheckpointReceiptLedger.cs", "Entry.Peer",
                Departure | Teardown | Epoch,
                Site("Multiplayer/Session/ServedCheckpointReceiptLedger.cs",
                    "internal static int RetirePeer(ulong peer)",
                    "Entries.RemoveAll(entry => entry.Peer == peer)"),
                "Receipt the host served one peer in one attempt. A departed peer's entries go in " +
                "every attempt, and RetireSession and the transport shutdown empty the table too."),

            Released("Network/Steam/SteamP2PManager.ReturningClaim.cs", "ReturningClaimAgreement.Peer",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.ReturningClaim.cs",
                    "internal void RetirePeer(ulong peer)",
                    "Agreements.RemoveAll(agreement => agreement.Peer == peer);"),
                "The head one peer agreed in one attempt, kept so its returning claim can be bound to " +
                "it after the transfer row is gone. A departed peer's agreement goes in every attempt; " +
                "the attempt's state, and with it every agreement, goes with its attempt or its session."),
            Released("Network/Steam/SteamP2PManager.ReturningClaim.cs", "ReturningClaimUnreadable.Peer",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.ReturningClaim.cs",
                    "internal void RetirePeer(ulong peer)",
                    "Unreadable.RemoveAll(entry => entry.Peer == peer);"),
                "How often the host could not read its history evidence for one peer in one attempt. A " +
                "departed peer's count goes in every attempt, and it goes with its attempt or its session."),
            Released("Network/Steam/SteamP2PManager.ReturningClaim.cs", "ReturningClaimWindow.Sender",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.ReturningClaim.cs",
                    "partial void RetireReturningClaimsForPeer(CSteamID peer)",
                    "returningClaimWindows.RemoveAll(window => window.Sender == id);"),
                "One sender's returning-claim frame window. A departed peer's window goes, a lapsed window " +
                "is replaced when the table needs room (the table holds at most sixteen senders), and the " +
                "session's retirement empties it."),

            Released("Multiplayer/Session/SaveTransferManager.cs", "SaveTransferManager.pendingRequestHost",
                Departure | Teardown,
                Site("Multiplayer/Session/SaveTransferManager.cs",
                    "public static void OnPeerUnavailable(CSteamID peer, string reason)",
                    "Reset();")),
            Scoped("Multiplayer/Session/SaveTransferManager.cs", "SaveTransferManager.lastInvalidatedPeer",
                Teardown,
                Site("Multiplayer/Session/SaveTransferManager.cs",
                    "public static void Reset()",
                    "lastInvalidatedPeer = CSteamID.Nil;"),
                "Remembers the peer whose reliable channel last resynchronised; cleared when the " +
                "transfer state resets."),
            Released("Multiplayer/Session/SaveTransferManager.cs", "SaveTransferManager.pendingSenderHost",
                Departure | Teardown,
                Site("Multiplayer/Session/SaveTransferManager.cs",
                    "public static void OnPeerUnavailable(CSteamID peer, string reason)",
                    "Reset();")),
            Carried("Multiplayer/Session/SaveTransferManager.cs", "ReceivedSaveRequestContext.Host",
                ValueRecord),
            Carried("Multiplayer/Session/SaveTransferManager.cs", "ReceivedSaveRequestContext.Actor",
                ValueRecord),
            NotPeer("Multiplayer/Session/SaveTransferManager.cs", "ReceivedSaveRequestContext.LobbyId",
                LobbyIdentity),
            Carried("Multiplayer/Session/SaveTransferManager.cs", "ReceivedSaveCacheClaim.Host",
                ValueRecord),
            Carried("Multiplayer/Session/SaveTransferManager.cs", "OutgoingSaveTransfer.Client",
                ValueRecord),
            Carried("Multiplayer/Session/SaveTransferManager.cs", "ReceivedSavePayloadTarget.Host",
                ValueRecord),

            Carried("Multiplayer/Session/StateReceiverReady.cs", "StateReceiverReady.HostSteamId",
                WireRecord),

            Carried("Multiplayer/Session/SyncBehaviour.cs", "SequenceAcceptanceCandidate.Sender",
                ValueRecord),

            Carried("Multiplayer/Session/WorldEntryLoadAttempt.cs", "WorldEntryLoadAttempt.HostSteamId",
                ValueRecord),

            Scoped("Multiplayer/World/NpcVisualSync.cs", "NpcVisualSync.receivedVisualSource",
                Teardown,
                Site("Multiplayer/World/NpcVisualSync.cs",
                    "private void ResetState()",
                    "receivedVisualSource = CSteamID.Nil;"),
                "Source of the last accepted NPC visual frame; replaced by the next frame and " +
                "cleared when the sync resets."),
            Carried("Multiplayer/World/NpcVisualCacheOwnership.cs",
                "NpcVisualCacheOwnerReceipt.SenderSteamId",
                "Selected NPC owner carried by the exact cache-owner receipt. The receipt is " +
                "retired only against its expected presentation identity or replaced after an " +
                "authenticated lane/world transition; it has no independent peer lifetime."),
            Carried("Multiplayer/World/NpcVisualCacheOwnership.cs",
                "NpcVisualCacheNonNpcReceipt.SenderSteamId",
                "Authenticated host or cutscene source carried by the exact non-NPC cache " +
                "receipt. The receipt is replaced when that source, authority lane or world " +
                "context changes; it has no independent peer lifetime."),
            Carried("Multiplayer/World/NpcVisualSync.CacheOwnership.cs",
                "ReceivedPacketAdmission.Sender",
                "Authenticated sender captured for one received NPC visual packet. The exact " +
                "admission also carries the source, cache transition, world/save and packet " +
                "generation guards, and is dropped when that receive attempt ends."),
            Carried("Multiplayer/World/RetainedNpcObservationCoordinator.cs",
                "RetainedNpcObservationRecord.AuthenticatedSenderSteamId",
                "Authenticated transport sender carried by one retained NPC observation; a " +
                "host relay sender may differ from the NPC owner. The coordinator drops the " +
                "exact record on terminal or departed-peer cleanup, expiry, or stale " +
                "admission/world/save/target validation."),

            Pruned("Multiplayer/World/SpawnSync.cs", "SpawnSync.presentedRemoteBuilder",
                PeerStoreTrigger.None,
                Site("Multiplayer/World/SpawnSync.cs",
                    "private void HideRemoteBuildGridPresentation()",
                    "presentedRemoteBuilder = 0UL;"),
                "Derived from the remote building previews on every refresh and cleared when no " +
                "remote preview remains to present."),
            Carried("Multiplayer/World/SpawnSync.cs", "PuffFxState.OriginSteamId",
                ValueRecord),
            Carried("Multiplayer/World/SpawnSync.cs", "InteractionEventState.OriginSteamId",
                ValueRecord),
            Carried("Multiplayer/World/NpcStoryWalks.cs", "NpcStoryWalkStart.Origin",
                ValueRecord),
            Carried("Multiplayer/World/NpcStoryWalks.cs", "NpcStoryWalkStop.Origin",
                ValueRecord),
            Carried("Multiplayer/World/NpcStoryWalks.cs", "Walk.Origin",
                ValueRecord),
            Carried("Multiplayer/World/NpcStoryWalks.cs", "Active.Origin",
                ValueRecord),
            Carried("Multiplayer/World/SpawnSyncBuildingIntents.cs", "Entry.Sender",
                "Entry field of SpawnSyncBuildingIntentLedger.bySender; released with that entry."),

            Carried("Multiplayer/World/WGOStateSync.cs", "ReceiveState.OriginSteamId",
                ValueRecord),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoStateSnapshot.OriginSteamId",
                WireRecord),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoStateSnapshot.HostSteamId",
                WireRecord),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoEnvelopeHeader.HostSteamId",
                WireRecord),
            Carried("Multiplayer/World/WGOStateSync.cs", "WgoBeginEnvelopeBody.OriginSteamId",
                WireRecord),

            Carried("Multiplayer/World/WorkerRegistryCodec.cs", "WorkerRegistrySnapshot.HostSteamId",
                WireRecord),

            Carried("Multiplayer/World/ZoneNavMessageCodec.cs", "ZoneNavMessage.HostSteamId",
                WireRecord),

            NotPeer("Network/Diagnostics/SessionLogContext.cs", "SessionLogContext.currentLobby",
                LobbyIdentity),

            NotPeer("Network/Discovery/LanDiscoveryPolicy.cs", "LanAdvertisement.HostSteamId",
                BrowserState),
            NotPeer("Network/Discovery/LanDiscoveryService.cs", "LanServerInfo.LobbyID",
                BrowserState),
            NotPeer("Network/Discovery/LanDiscoveryService.cs", "LanServerInfo.HostSteamID",
                BrowserState),

            Carried("Network/Protocol/IncompleteReceivePolicy.cs", "IncompleteReceiveEntry.OwnerSteamId",
                ValueRecord),
            Carried("Network/Protocol/IncompleteReceivePolicy.cs", "TransferKey.OwnerSteamId",
                ValueRecord),

            Carried("Network/Protocol/NativeBootstrapEnrollmentCodec.cs", "Frame.HostSteamId",
                "Host identity carried by one enrollment wire-frame value; it is not a live " +
                "peer-indexed store."),

            Carried("Multiplayer/Players/GuestPresentationFrame.cs", "Frame.Origin", WireRecord),
            Carried("Multiplayer/Players/GuestPresentationReceiver.cs", "GuestPresentationSession.HostSteamId",
                "The host of the bound session, read from the session binding for one frame and handed to the receiver " +
                "(decisions B3, D2). It is never stored: the receiver refuses a frame from it and keeps only the floor."),

            Carried("Network/Protocol/PlayerMovementMessage.cs", "PlayerMovementMessage.HostSteamId",
                WireRecord),
            Carried("Network/Protocol/PlayerMovementMessage.cs", "PlayerMovementMessage.SenderNonce",
                WireRecord),

            Carried("Network/Protocol/ReceiveFaultThrottle.cs", "FaultKey.SenderSteamId",
                ValueRecord),

            Carried("Network/Protocol/ReliableTransport.NativeFragments.cs", "NativeFragmentSendToken.Peer",
                ValueRecord),
            NotPeer("Network/Protocol/ReliableTransport.NativeFragments.cs", "NativeFragmentSendToken.Lobby",
                LobbyIdentity),
            Carried("Network/Protocol/ReliableTransport.NativeFragments.cs", "NativeFragmentSendToken.RemoteNonce",
                ValueRecord),

            Carried("Network/Protocol/ReliableTransport.cs", "PeerState.Peer",
                "Entry field of ReliableTransport.peers; released with that entry."),
            Carried("Network/Protocol/ReliableTransport.cs", "PeerState.RemoteNonce",
                "Entry field of ReliableTransport.peers; released with that entry."),
            Carried("Network/Protocol/ReliableTransport.cs", "PeerState.RemoteChallenge",
                "Entry field of ReliableTransport.peers; released with that entry."),
            Carried("Network/Protocol/ReliableTransport.cs", "PeerState.RemoteFallbackChallenge",
                "Entry field of ReliableTransport.peers; released with that entry."),
            NotPeer("Network/Protocol/ReliableTransport.cs", "ReliableTransport.lobbyID",
                LobbyIdentity),
            Carried("Network/Protocol/ReliableTransport.cs", "RemoteNonceLifetime.Peer",
                ValueRecord),
            Carried("Network/Protocol/ReliableTransport.cs", "GuardedQueue.remoteNonce",
                ValueRecord),
            Carried("Network/Protocol/ReliableTransport.cs", "GuardedQueue.remoteChallenge",
                ValueRecord),
            Retained("Network/Protocol/ReliableTransport.cs", "RetiredNonce.Peer",
                Teardown | Epoch,
                Site("Network/Protocol/ReliableTransport.cs",
                    "private void ClearRetiredNonces()",
                    "retiredNonces.Clear();"),
                "Names the peer of a released incarnation's nonce in ReliableTransport.retiredNonces: a " +
                "tombstone kept on purpose after the peer left, so a late frame of that incarnation cannot " +
                "stand for its next one. The table holds at most 64 (the oldest goes first), and both " +
                "lobby session boundaries, BeginLobby and Clear, clear it."),

            Carried("Network/Protocol/TimeSyncMessage.cs", "TimeSyncMessage.HostSteamId",
                WireRecord),

            Carried("Network/Protocol/WorldGenerationEnvelope.cs", "WorldGenerationEnvelope.HostSteamId",
                WireRecord),
            Carried("Network/Protocol/WorldGenerationEnvelope.cs", "WorldGenerationEnvelope.SenderNonce",
                WireRecord),

            Carried("Network/Protocol/ZoneNavEventOutbox.cs", "Stream.Peer",
                "Entry field of ZoneNavEventOutbox.streams; released with that entry."),
            Carried("Network/Protocol/ZoneNavEventOutbox.cs", "Entry.Peer",
                "Entry field of ZoneNavEventOutbox.streams; released with that entry."),

            Carried("Network/Session/OnlineCoopManager.Animation.cs", "OrderedPoseRecord.Sender",
                ValueRecord),

            Carried("Network/Session/OnlineCoopManager.Movement.cs", "MovementPlaybackSource.SenderNonce",
                ValueRecord),

            NotPeer("Network/Session/OnlineCoopManager.RemoteRuntimeContext.cs",
                "OnlineCoopManager.activeRemotePresentationGeneration",
                "Nested callback lease ticket paired with activeRemotePresentationRecord and " +
                "saved/restored by the IDisposable presentation scope; it invalidates stale " +
                "continuations but does not itself identify a peer."),
            Carried("Network/Session/OnlineCoopManager.RemoteRuntimeContext.cs",
                "RemotePlayerPresentationTarget.Actor",
                "Actor of one exact target captured for a parity receive; it is checked against the " +
                "admitted record and discarded with that transient target value."),

            NotPeer("Network/Session/OnlineCoopManager.cs", "SecondaryRemotePeer.LobbyID",
                "The lobby identifier pinned to one remote avatar's admission; it is not a peer ID."),
            NotPeer("Network/Session/OnlineCoopManager.NativeStartupHostSecondaryActivation.cs",
                "SecondaryRosterRefreshLease.LobbyId", LobbyIdentity),
            Carried("Network/Session/OnlineCoopManager.NativeStartupHostSecondaryActivation.cs",
                "SecondaryRosterRefreshLease.LocalSteamId",
                "Local actor captured by one secondary-roster refresh lease and rechecked with " +
                "that invocation's session snapshot; it is discarded with the lease, not held " +
                "in a durable peer table."),
            Scoped("Network/Session/OnlineCoopManager.cs", "OnlineCoopManager.pendingHostID",
                Load,
                Site("Network/Session/OnlineCoopManager.cs",
                    "private void OnGameStartReceivedFromHost(CSteamID hostID, Multiplayer.WorldEntryLoadAttempt attempt)",
                    "pendingHostID = hostID;"),
                "Host that announced the current game start; replaced by the next announcement."),
            Carried("Multiplayer/Players/ObservedCutsceneMovement.cs", "CreationBindings.Peer",
                "Remote peer supplied to TryCaptureBindings and held only in its temporary creation snapshot; " +
                "the snapshot rechecks admission and avatar identity, then TryCreate drops it."),
            NotPeer("Multiplayer/Players/ObservedCutsceneMovement.cs", "CreationBindings.LobbyId",
                "The lobby identity captured in the temporary creation snapshot and compared during revalidation; " +
                "it scopes the session but does not identify a lobby member."),
            Carried("Multiplayer/Players/ObservedCutsceneMovement.cs", "CreationBindings.LobbyOwner",
                "The lobby owner captured in the temporary creation snapshot and checked against current lobby " +
                "authority; it has no lifetime outside that snapshot."),
            Carried("Multiplayer/Players/ObservedMovementPresentation.cs", "ObservedMovementPresentation.SenderID",
                "Sender held by the manager's single selected local movement record; " +
                "EndObservedMovementPresentation detaches only that exact record, so the field has no independent " +
                "or per-peer-table lifetime."),

            Carried("Network/Steam/RunningGameJoinCodec.cs", "RunningGameJoinResponse.HostSteamId",
                WireRecord),

            NotPeer("Network/Steam/SteamFrameCache.cs", "SteamFrameCache.membersLobby",
                "Names the lobby whose member list the per-frame cache holds; it identifies no peer."),
            NotPeer("Network/Steam/SteamFrameCache.cs", "SteamFrameCache.localSteamId",
                "This player's own Steam ID, cached for one frame; it names no other peer."),
            NotPeer("Network/Steam/SteamFrameCache.cs", "SteamFrameCache.lobbyOwner",
                "Steam's answer for the queried lobby's owner, cached for one frame and cleared with the member list; " +
                "it grants nothing and is never kept for a departed peer."),
            NotPeer("Network/Steam/SteamLobbyDiscoveryPolicy.cs", "LobbySearchResult.LobbyID",
                BrowserState),
            NotPeer("Network/Steam/SteamLobbyDiscoveryPolicy.cs", "LobbySearchResult.HostSteamID",
                BrowserState),

            NotPeer("Network/Steam/SteamLobbyManager.Joining.cs", "PendingLobbyJoin.LobbyId",
                LobbyIdentity),

            NotPeer("Network/Steam/SteamLobbyManager.PeerAdmission.cs", "LobbyMemberAdmissionContext.LobbyId",
                LobbyIdentity),

            NotPeer("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.currentLobbyID",
                LobbyIdentity),
            Scoped("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.originalHostID",
                Teardown,
                Site("Network/Steam/SteamLobbyManager.cs",
                    "public void LeaveLobby(string reason = \"local_leave\")",
                    "originalHostID = CSteamID.Nil;"),
                "Host observed when this client joined, kept for the whole lobby so a later host " +
                "departure can be recognised."),
            NotPeer("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.reliableTransportLobbyID",
                LobbyIdentity),
            NotPeer("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.pendingInviteLobbyID",
                LobbyIdentity),
            NotPeer("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.pendingClientLobbyID",
                LobbyIdentity),
            Pruned("Network/Steam/SteamLobbyManager.cs", "SteamLobbyManager.pendingClientLobbyOwner",
                PeerStoreTrigger.None,
                Site("Network/Steam/SteamLobbyManager.cs",
                    "private void ClearPendingClientLobbyAdmission()",
                    "pendingClientLobbyOwner = CSteamID.Nil;"),
                "Expected owner of a lobby join that is still being admitted; cleared when that " +
                "pending admission resolves."),

            Carried("Network/Steam/SteamP2PManager.Cosmetics.cs", "CosmeticsPeerAdmission.Peer",
                ValueRecord),

            Carried("Network/Steam/SteamP2PManager.InventoryEgress.cs", "InventorySyncEgressPin.Except",
                "Roster captured for one inventory broadcast; dropped when that send completes."),

            Carried("Network/Steam/SteamP2PManager.Movement.cs", "MovementAdmission.Sender",
                "Entry field of SteamP2PManager.latestMovement; released with that entry."),

            Carried("Network/Steam/SteamP2PManager.ReliableQueue.cs", "QueuedReliablePacket.Recipient",
                "Entry field of SteamP2PManager.reliableQueuesByPeer; released with that entry."),
            Carried("Network/Steam/SteamP2PManager.ReliableQueue.cs", "ReliablePeerQueue.Recipient",
                "Entry field of SteamP2PManager.reliableQueuesByPeer; released with that entry."),

            Carried("Network/Steam/SteamP2PManager.RunningGameJoin.cs", "PendingRunningGameJoinRequest.Host",
                "Field of the client's single pending running-game join request; dropped when the " +
                "request resolves or the binding changes."),
            Carried("Network/Steam/SteamP2PManager.RunningGameJoin.cs",
                "RunningGameJoinCancelObligation.Host",
                "Destination host stored only in a queued cancellation obligation; capture binds it to the admitted session host and queue/flush recheck the exact current session, lobby and peer before sending."),
            Carried("Network/Steam/SteamP2PManager.HostSaveAdmission.cs", "AcceptedRunningGameJoin.Peer",
                "Entry field of SteamP2PManager.acceptedRunningGameJoins; released with that " +
                "entry."),

            Released("Network/Steam/SteamP2PManager.Time.cs", "TimeAdmission.Sender",
                Departure | Teardown,
                Site("Network/Steam/SteamP2PManager.Time.cs",
                    "private void RemoveTimeSyncPeer(CSteamID peer)",
                    "if (latestTimeSync?.Sender == peer) latestTimeSync = null;"),
                "Field of the pending and latest time-sync admissions, which the shared release " +
                "drops when their sender is the departing peer."),

            Scoped("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs", "SteamP2PManager.lastZoneNavOutboxPeer",
                Teardown,
                Site("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs",
                    "public void ClearZoneNavEventOutbox()",
                    "lastZoneNavOutboxPeer = 0;"),
                "Round-robin cursor of the outbox retry loop; it selects the next peer and holds " +
                "no peer-owned resource."),
            Carried("Network/Steam/SteamP2PManager.ZoneNavSnapshots.cs", "ZoneNavOutboxPeer.Peer",
                "Entry field of SteamP2PManager.zoneNavOutboxPeers; released with that entry."),

            Released("Network/Steam/SteamP2PManager.cs", "DeferredNpcVisualPacket.Sender",
                Departure | Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "private void RemoveDeferredNpcVisualPacketsFor(CSteamID peer)",
                    "if (packet.Sender != peer)"),
                "Field of the deferred NPC-visual queue entries, which the shared release filters " +
                "by sender."),
            NotPeer("Network/Steam/SteamP2PManager.cs", "SteamP2PManager.actorOperationSessionLobbyID",
                LobbyIdentity),
            Scoped("Network/Steam/LobbyLookupCorrelator.cs", "LobbyLookupCorrelator.host",
                Teardown | Epoch,
                Site("Network/Steam/SteamP2PManager.cs",
                    "public void ClearLobbySession()",
                    "lobbyLookup.Cancel();"),
                "Host of the one pre-lobby lobby lookup. It is retired when its reply matches, " +
                "when it expires, is cancelled or is superseded, and at both session boundaries."),

            Carried("Network/Steam/WorldParticipantRosterCodec.cs", "WorldParticipantRoster.HostSteamId",
                WireRecord),

            Carried("Network/Steam/WorldPresentationMembership.cs", "PeerParticipationToken.peerSteamId",
                ValueRecord),

            Carried("Patches/Online/Dialogue/DeferredDialogueOp.cs", "DeferredDialogueOp.MenuOwnerSteamId",
                ValueRecord),

            Carried("Patches/Online/Dialogue/OnlineDialoguePatches.SpeechBubbles.cs",
                "SpeechBubblePresentationState.NameTagOwner",
                ValueRecord),

            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs", "OnlineDialoguePatches.remoteAnswerSender",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "internal static void PruneStaleRemoteAnswerPresentation()",
                    "remoteAnswerSender = CSteamID.Nil;"),
                "Presentation state of one remote answer menu. It is cleared when the menu closes " +
                "and pruned when the presentation is gone; there is no per-peer release hook."),
            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "OnlineDialoguePatches.remoteAnswerMenuOwnerSteamId",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "internal static void PruneStaleRemoteAnswerPresentation()",
                    "remoteAnswerMenuOwnerSteamId = 0UL;"),
                "Presentation state of one remote answer menu. It is cleared when the menu closes " +
                "and pruned when the presentation is gone; there is no per-peer release hook."),
            NotPeer("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "OnlineDialoguePatches.remoteAnswerGeneration",
                GenerationCounter),
            Pruned("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "OnlineDialoguePatches.locallyClaimedRemoteChoiceOwnerSteamId",
                PeerStoreTrigger.None,
                Site("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                    "private static void ClearLocallyClaimedRemoteChoice()",
                    "locallyClaimedRemoteChoiceOwnerSteamId = 0UL;"),
                "Owner of the remote choice this player just claimed locally; cleared when the " +
                "claim is resolved or the remote dialogue state resets."),
            NotPeer("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "OnlineDialoguePatches.locallyClaimedRemoteChoiceGeneration",
                GenerationCounter),
            Carried("Multiplayer/Progression/RetainedDialogueNativeMenuPolicy.cs",
                "Lifetime.OwnerSteamId",
                "Owner identity in RetainedDialogueNativeMenuPolicy.Lifetime, carried by the exact immutable native-menu lifetime alongside its generation; dropped with that lifetime on exact retirement or reset."),
            Carried("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "MultiAnswerPresentationState.RemoteChoiceSender",
                "Field of one answer-menu presentation state; dropped with that presentation."),
            Carried("Patches/Online/Dialogue/OnlineDialoguePatches.cs",
                "MultiAnswerPresentationState.MenuOwnerSteamId",
                "Field of one answer-menu presentation state; dropped with that presentation."),

            Carried("Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                "AuthenticatedSenderAdmission.sender",
                ValueRecord),
            NotPeer("Patches/Online/Progression/CampaignBodyCapacityFlowProducerPatches.cs",
                "CampaignBodyCapacityFlowProducerPatches.acceptedHostWorldGenerationId",
                "Positive native-world generation paired with acceptedHostSession to fence host " +
                "custody; the generation is not a peer identity."),

            Scoped("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.pendingRemoteCutscene",
                Teardown,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "public static void Disable()",
                    "pendingRemoteCutscene = null;"),
                "Singleton slot for one sender's deferred replay. No product path assigns it a non-null " +
                "value, so it stays empty and its readers take the empty branch. Left as is and not " +
                "converted; see PEER_SESSION_RECORDS.md."),
            Scoped("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.gerryWriteGuard",
                Teardown,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "public static void Disable()",
                    "gerryWriteGuard = null;"),
                "Singleton, not per peer yet: the Gerry dig-up chain whose write helpers are running. " +
                "Restored when the chain exits and cleared when the feature is disabled."),
            Scoped("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.remoteCutsceneSession",
                Teardown,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "public static void Disable()",
                    "remoteCutsceneSession = null;"),
                "Singleton, not per peer yet: the retained remote cutscene of one sender. Its completion, " +
                "termination and stale-admission paths clear it too; those sites are not pinned here."),
            Pruned("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.deferredCatchUpActor",
                PeerStoreTrigger.None,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "private static void EndDeferredCutsceneCatchUp(string reason)",
                    "deferredCatchUpActor = null;"),
                "Singleton, not per peer yet: the actor of the deferred catch-up in progress. Cleared when " +
                "that catch-up ends."),
            Scoped("Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs",
                "CutsceneSyncPatches.remoteNpcVisualTail",
                Teardown,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "public static void Disable()",
                    "remoteNpcVisualTail = null;"),
                "Singleton, not per peer yet: the short NPC visual tail after one sender's cutscene. Its " +
                "completion sites clear it too; this file has no departure hook for it."),
            Carried("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.observerCameraLeaseOwner",
                "Singleton owner for remote camera presentations. It holds one native lease and a per-peer " +
                "record table (ObserverCameraLeaseOwner.peerRecords). Its lease and token carry a sender's " +
                "identity, and those fields have their own rows."),
            NotPeer("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.approvedDonkeyInteractionToken",
                "The local player's own actor and player for an approved donkey interaction. The local " +
                "player is not a session peer that can leave; the host is held by clientDonkeyRequestHost."),
            NotPeer("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.localNpcInteractionActor",
                "The local player's own character actor for the interaction in progress. The local player " +
                "is not a session peer that can leave."),
            Pruned("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.observedNpcInteractionActor",
                PeerStoreTrigger.None,
                Site("Patches/Online/World/NpcInteractionSyncPatches.DeferredActivation.cs",
                    "private static void ResetObservedNpcInteractionFields()",
                    "observedNpcInteractionActor = null;"),
                "The actor of the one selected observed NPC interaction, the only native holder (P2). Other " +
                "remote owners keep a RetainedNpcObservationRecord with their own actor. Cleared when that " +
                "interaction is reset. The departure postfix ends a departing selected sender's interaction " +
                "first, through the bound-actor cleanup."),
            Pruned("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.observedNpcMovementPresentation",
                PeerStoreTrigger.None,
                Site("Patches/Online/World/NpcInteractionSyncPatches.DeferredActivation.cs",
                    "private static void ResetObservedNpcInteractionFields()",
                    "observedNpcMovementPresentation = null;"),
                "The movement presentation of the one selected observed NPC interaction (P2). It is the " +
                "native route for that owner only and is cleared when that interaction is reset. On a " +
                "departure of that owner, the bound-actor cleanup detaches it (DetachObservedNpcMovementPresentation)."),
            Pruned("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.pendingRemoteNpcInteraction",
                PeerStoreTrigger.None,
                Site("Patches/Online/World/NpcInteractionSyncPatches.DeferredActivation.cs",
                    "private static void CleanupRemoteNpcInteractionCore(",
                    "pendingRemoteNpcInteraction = null;"),
                "The pending activation of the selected owner only (P2); other owners wait in their own " +
                "RetainedNpcObservationRecord. The departure postfix calls the bound-actor cleanup, which " +
                "reaches the CSteamID cleanup overload and then CleanupRemoteNpcInteractionCore; that core " +
                "clears this slot for a departed sender."),
            NotPeer("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.clientDonkeyRequestActor",
                "The local player's own character actor for the donkey request this client sent. The host " +
                "is held by clientDonkeyRequestHost, which has its own row."),
            NotPeer("Patches/Online/World/NpcInteractionSyncPatches.cs", "NpcInteractionSyncPatches.pendingLocalCompletionActor",
                "The local player's own character actor for a completion waiting to publish. The local " +
                "player is not a session peer that can leave."),
            Carried("Multiplayer/Progression/ObserverCameraLeaseOwner.cs", "ObserverCameraLeaseOwner.currentLease",
                "The one current camera lease. It carries a presentation token whose sender identity has its own row."),

            Pruned("Patches/Online/Progression/CutsceneSyncPatches.cs", "CutsceneSyncPatches.deferredCatchUpSenderID",
                PeerStoreTrigger.None,
                Site("Patches/Online/Progression/CutsceneSyncPatches.cs",
                    "private static void EndDeferredCutsceneCatchUp(string reason)",
                    "deferredCatchUpSenderID = CSteamID.Nil;"),
                "Sender of the deferred cutscene catch-up in progress; cleared when the catch-up " +
                "ends. No per-peer release hook exists and a departure in the middle of a " +
                "catch-up was not traced."),
            Carried("Patches/Online/Progression/CutsceneSyncPatches.cs", "DeferredMenuLifetime.OwnerSteamId",
                ValueRecord),
            Carried("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs",
                "RetainedCutsceneCompletionTicket.AuthenticatedSenderSteamId",
                "Authenticated sender identity captured by a deferred completion ticket; it is carried by that exact ticket and removed with the ticket after completion or pruning."),
            Carried("Patches/Online/Progression/CutsceneSyncPatches.cs", "PendingRemoteCutscene.SenderID",
                "Field of a cutscene replay record. Those records have no per-peer release hook, " +
                "and a sender departing in the middle of a cutscene was not traced for this " +
                "catalog."),
            Carried("Patches/Online/Progression/CutsceneSyncPatches.RemoteSessionState.cs", "RemoteCutsceneSession.SenderID",
                "Owner field of a retained remote cutscene presentation. Admission and world " +
                "identity are revalidated before selection and actor-scoped effects; the exact " +
                "record is detached on completion, termination, timeout or stale admission."),
            Carried("Patches/Online/Progression/CutsceneSyncPatches.RemotePresentation.cs", "RemoteNpcVisualTail.SenderID",
                "Owner field of the short post-completion NPC visual tail. Only the selected " +
                "presentation or its bounded current tail feeds the existing SpawnSync and " +
                "CombatSync.Spawners authority checks; a retained nonselected competitor gains " +
                "no authority."),
            Carried("Multiplayer/Progression/RetainedCutsceneSessionCoordinator.cs", "RetainedCutsceneCompletionRecord.OwnerSteamId",
                "Owner of one completed deferred cutscene record, kept per exact owner admission. The " +
                "shared hub releases it on departure, on a stale admission, on the epoch change and on a " +
                "world-root load; session end clears every record."),

            Pruned("Patches/Online/Progression/SkipIntroCutscene.cs", "IntroSkipHandler.activeSkipperID",
                PeerStoreTrigger.None,
                Site("Patches/Online/Progression/SkipIntroCutscene.cs",
                    "private void ApplyRelease(CSteamID ownerID, uint attemptID, PresentationEndCause cause)",
                    "activeSkipperID = CSteamID.Nil;"),
                "Owner of the intro-skip grant; cleared when the grant is released or the skip " +
                "state resets."),

            Released("Patches/Online/World/NpcInteractionSyncPatches.cs",
                "NpcInteractionSyncPatches.observedNpcInteractionSender",
                Departure,
                Site("Patches/Online/World/NpcInteractionSyncPatches.cs",
                    "private static void OnPeerLeftLobby_Postfix(CSteamID peer)",
                    "observedNpcInteractionSender == peer"),
                "Released by a Harmony postfix on the shared release rather than by a step inside " +
                "it; the postfix also runs when the ledger refuses a repeated release."),
            Released("Patches/Online/World/NpcInteractionSyncPatches.cs",
                "NpcInteractionSyncPatches.clientDonkeyRequestHost",
                Departure,
                Site("Patches/Online/World/NpcInteractionSyncPatches.cs",
                    "private static void OnPeerLeftLobby_Postfix(CSteamID peer)",
                    "clientDonkeyRequestHost == peer"),
                "Released by a Harmony postfix on the shared release rather than by a step inside " +
                "it; the postfix also runs when the ledger refuses a repeated release."),
            Released("Patches/Online/World/NpcInteractionSyncPatches.cs", "PendingRemoteNpcInteraction.SenderID",
                Departure,
                Site("Patches/Online/World/NpcInteractionSyncPatches.cs",
                    "private static void OnPeerLeftLobby_Postfix(CSteamID peer)",
                    "pendingRemoteNpcInteraction.SenderID == peer"),
                "Released by a Harmony postfix on the shared release rather than by a step inside " +
                "it; the postfix also runs when the ledger refuses a repeated release."),

            Pruned("UI/Chat/ChatGUI.cs", "ChatGUI.pendingKickTarget",
                PeerStoreTrigger.None,
                Site("UI/Chat/ChatGUI.cs",
                    "private void ClearPendingKick()",
                    "pendingKickTarget = CSteamID.Nil;"),
                "Target of an open kick confirmation; cleared when the dialog is answered or " +
                "dismissed."),

            NotPeer("UI/Lobby/FriendInviteGUI.cs", "FriendInviteGUI.selectedFriendID",
                BrowserState),
            NotPeer("UI/Lobby/FriendInviteGUI.cs", "FriendItemClickHandler.friendID",
                BrowserState),

            Pruned("UI/Lobby/LobbyGUI.cs", "LobbyGUI.pendingKickTarget",
                PeerStoreTrigger.None,
                Site("UI/Lobby/LobbyGUI.cs",
                    "private void ClearPendingKick()",
                    "pendingKickTarget = CSteamID.Nil;"),
                "Target of an open kick confirmation; cleared when the dialog is answered or " +
                "dismissed."),
            Scoped("UI/Lobby/LobbyGUI.GameStart.cs", "LobbyGUI.pendingHostID",
                Load,
                Site("UI/Lobby/LobbyGUI.GameStart.cs",
                    "private void OnGameStartReceived(CSteamID hostID, Multiplayer.WorldEntryLoadAttempt attempt)",
                    "pendingHostID = hostID;"),
                "Host that announced the current game start; replaced by the next announcement."),

            NotPeer("UI/Lobby/ServerBrowserGUI.cs", "ServerEntry.HostSteamID",
                BrowserState),
            NotPeer("UI/Lobby/ServerBrowserGUI.cs", "PingProbeState.HostID",
                BrowserState),

            Carried("UI/Players/InGamePlayerListPanel.cs", "PlayerEntry.SteamID",
                PlayerWidget),

            Carried("UI/Players/PingIndicator.cs", "PeerPingState.SteamID",
                "Entry field of PingIndicator.peerStates; released with that entry."),

            Carried("UI/Players/PlayerListPanel.cs", "PlayerAvatarWidget.steamID",
                PlayerWidget),
            Carried("UI/Players/PlayerListPanel.cs", "PlayerAvatarKickClickHandler.steamID",
                PlayerWidget),

            Carried("UI/Players/PlayerNameTag.cs", "PlayerNameTag.OwnerSteamID",
                PlayerWidget),

            Carried("Multiplayer/Session/BaselineConvergenceTracker.cs", "Entry.Host",
                "Entry field of BaselineConvergenceTracker.peers; released with that entry."),

            Carried("Network/Protocol/ReliableSendScheduler.cs", "PeerState.Peer",
                "Entry field of ReliableSendScheduler.peers; released with that entry."),

            Carried("Network/Protocol/ReliableSendLanes.cs", "LanePeer.Peer",
                "Entry field of ReliableSendLanes.peers; released with that entry."),

            Carried("Network/Protocol/PeerHealthProbeCodec.cs", "PeerHealthProbeFrame.SenderTransportNonce",
                WireRecord),

            Carried("Multiplayer/Players/PlayerPresentationArbiter.cs", "PlayerPresentationArbiter.boundHost",
                "Host identity in the session binding of one avatar's presentation arbiter. The " +
                "arbiter sits in that avatar's ordered-pose slot and goes with it; Rebind " +
                "replaces the binding and Unbind zeroes it."),
            Carried("Multiplayer/Players/PlayerPresentationArbiter.cs", "PoseStamp.SenderNonce",
                ValueRecord),

            Carried("Utils/Chat/ChatMessageRecord.cs", "ChatMessageRecord.SenderSteamId",
                "Sender of one retained chat line. ChatManager's bounded ChatHistoryStore and " +
                "the chat panels hold the lines and keep a departed sender's on purpose; a " +
                "line is dropped when the full store evicts its oldest or the history is " +
                "cleared."),

            NotPeer("Multiplayer/Progression/PresentationArbitrationPolicy.cs", "PresentationClaim.HostOrder",
                "A sequence number the host issues to order presentation claims, zero when there " +
                "is none. It ranks a claim and names no peer."),

            Released("Network/Protocol/OperationRateLimiter.cs", "BucketKey.SenderSteamId",
                Departure | Teardown | Epoch,
                Site("Network/Protocol/OperationRateLimiter.cs",
                    "public int ForgetSender(ulong senderSteamId)",
                    "buckets.Remove(owned[i]);"),
                "The receive funnel's operation-rate buckets by sender and opcode, in a members' and an " +
                "outsiders' table (OperationRateTables). The shared release forgets a released member in " +
                "both through ForgetSender, and both session boundaries clear them. An outsider is never " +
                "released: its buckets leave by eviction once refilled, or at a session boundary."),

            Released("Network/Diagnostics/NetworkFaultPlan.cs", "HeldPacket.Peer",
                Departure | Teardown | Epoch,
                Site("Network/Diagnostics/NetworkFaultPlan.cs",
                    "public int DiscardPeer(ulong peer)",
                    "held.RemoveAt(i);"),
                "The developer fault plans' queues of delayed packets, which exist only while a fault " +
                "profile is configured. The shared release calls DiscardPeer on both plans through " +
                "DiscardFaultPackets, and both transport session boundaries drop the plans, so nothing " +
                "held for a released peer or an earlier session leaves."),

            ReleasedGap("Multiplayer/Operations/HostCommandArbiter.cs", "ResourceRecord.HoldOwnerSteamId",
                PeerStoreTrigger.None,
                NoSite,
                "Phase B table that nothing in the running mod owns an instance of yet: the host " +
                "command arbiter's hold on one resource. ReleaseActor ends a departed actor's holds, " +
                "except one left by an unknown outcome, but no release path calls it, so whoever " +
                "wires the arbiter must call it when a peer is released."),

            Carried("Multiplayer/Progression/PresentationCheckpoint.cs",
                "PresentationCheckpointState.ownerSteamId",
                "Owner identity fixed when the checkpoint for one presentation is created; only that " +
                "sender's commands are folded in. It is never reassigned and goes away with the " +
                "checkpoint. The shadow receiver lets a checkpoint go at its end, on its owner's " +
                "release and at a session boundary, and the shadow emitter at its end or a boundary."),

            Carried("Multiplayer/Progression/PresentationCommand.cs", "PresentationCommand.memberId",
                "The session member one immutable command names as its target. It lives as long as " +
                "the command, which a checkpoint keeps until its presentation is let go, so a member " +
                "who leaves stays named in another owner's open presentation until then. Nothing " +
                "applies a command yet."),

            Carried("Multiplayer/Progression/PresentationShadowReceiver.cs", "PresentationShadowSummary.OwnerSteamId",
                "The sender named in the account of one received presentation: a value the receiver " +
                "hands back once, when it lets the presentation go, and the transport logs and drops."),

            Carried("Multiplayer/Progression/PresentationSkipArbiter.cs", "HostSkipDecision.OwnerSteamId",
                SkipDecisionRecord),
            Carried("Multiplayer/Progression/PresentationSkipArbiter.cs", "ClientSkipDecision.OwnerSteamId",
                SkipDecisionRecord),

            Released("Multiplayer/Progression/PresentationSkipArbiter.cs", "HostSkipArbiter.ownerSteamId",
                PeerStoreTrigger.VisibleLeave | PeerStoreTrigger.SilentLoss | PeerStoreTrigger.SessionTeardown,
                Site("Multiplayer/Progression/PresentationSkipArbiter.cs",
                    "public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)",
                    "arbiter.OnPeerLeft(steamId)"),
                "The host skip arbiter's one current owner, held by the arbiter that " +
                "SkipIntroCutscene.cs creates and registers with the release hub. A departed owner " +
                "ends through OnPeerLeft, and the session end resets the arbiter. Each release the " +
                "arbiter decides is announced to the peers by the handler."),

            Pruned("Multiplayer/Progression/PresentationSkipArbiter.cs", "ClientSkipView.activeOwner",
                PeerStoreTrigger.None,
                Site("Multiplayer/Progression/PresentationSkipArbiter.cs",
                    "public ClientSkipDecision Tick(float now)",
                    "ClearActiveOwner();"),
                "The skip owner the host announced, in the view that SkipIntroCutscene.cs " +
                "creates. The view takes no peer-left input: a host release clears it, and " +
                "Tick drops an owner it has heard nothing from for longer than " +
                "ClientOwnerStaleSeconds, so a departed owner cannot block the player for good."),
            Carried("Multiplayer/Persistence/CheckpointManifest.cs",
                "CheckpointBootstrapPurpose.HostSteamId", PersistedRecord),
            Carried("Multiplayer/Persistence/NativeBootstrapProfileBodyContent.cs",
                "NativeBootstrapProfileBodyContent.OwnerSteamId",
                "Immutable, unrevisioned content owner ID held by " +
                "NativeCampaignBootstrapCoordinator.Attempt.freshProfileContent; " +
                "it has no release lifetime or authority of its own."),
            NotPeer("Multiplayer/Session/LocalHostNativeReadCoordinator.CheckpointTransfer.cs",
                "CheckpointTransferAttemptSourceAdmission.transportLobby", LobbyIdentity),
            Carried("Multiplayer/Session/SaveTransferManager.CheckpointTransfer.cs",
                "AuthenticatedOfferAdmission.HostSteamId", ValueRecord),
            NotPeer("Multiplayer/Session/SaveTransferManager.CheckpointTransfer.cs",
                "PendingCheckpointTransferRequest.HostNonce",
                "A checkpoint-transfer freshness nonce, not a peer identity."),
            NotPeer("Multiplayer/Session/SaveTransferManager.ReceivedEntry.cs",
                "ReceivedCheckpointEntryOwner.hostNonce",
                "A checkpoint-transfer freshness nonce, not a peer identity."),
            NotPeer("Multiplayer/Session/SaveTransferManager.ReceivedEntry.cs",
                "ReceivedCheckpointEntryOwner.transportLobby", LobbyIdentity),
            Carried("Network/Protocol/CheckpointTransferMessageCodec.cs",
                "Frame.HostSteamId", WireRecord),
            NotPeer("Network/Steam/SteamP2PManager.CheckpointTransfer.cs",
                "AcceptedCheckpointTransferAttemptAdmission.lobby", LobbyIdentity),
            Carried("Network/Steam/SteamP2PManager.CheckpointTransfer.cs",
                "AcceptedCheckpointTransferRequest.peer", ValueRecord),
            NotPeer("Network/Steam/SteamP2PManager.CheckpointTransfer.cs",
                "AcceptedCheckpointTransferRequest.remoteNonce",
                "A remote checkpoint-transfer freshness nonce, not a peer identity."),
            NotPeer("Network/Steam/SteamP2PManager.CheckpointTransfer.cs",
                "AcceptedCheckpointTransferRequest.transportLobby", LobbyIdentity),
            NotPeer("Network/Diagnostics/ClientLogRelay.cs", "ClientLogRelay.hostLobby", LobbyIdentity),
            Pruned("Network/Diagnostics/ClientLogRelay.cs", "ClientLogRelay.streamHost",
                PeerStoreTrigger.None,
                Site("Network/Diagnostics/ClientLogRelay.cs",
                    "private static void EndStream()",
                    "streamHost = 0UL;"),
                "Client only: the host this game's log stream goes to. The relay's tick ends the stream, which clears " +
                "this, as soon as that host is no longer the compatible, unreleased owner of the current lobby with a " +
                "live session; the next stream sets it again."),
        };
    }
}
