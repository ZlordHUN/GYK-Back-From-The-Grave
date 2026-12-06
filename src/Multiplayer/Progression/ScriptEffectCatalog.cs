using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a script-visible native entry point does when it runs. A set, not
    /// a single class, because one native function routinely does several of
    /// these at once (it moves an item out of a world object, puts it on the
    /// acting character and redraws the object), and collapsing that to one
    /// label would hide whichever half a co-op session gets wrong.
    /// </summary>
    [Flags]
    internal enum ScriptEffects : byte
    {
        /// <summary>No reviewed effect. Refused: a row must say what it does.</summary>
        None = 0,

        /// <summary>
        /// Computes or reads a value and changes nothing. A query still
        /// matters in co-op when it reads the local player, because every peer
        /// then answers for a different character.
        /// </summary>
        Query = 1,

        /// <summary>
        /// Changes state the whole campaign shares: a world object, a world
        /// drop, the unlock lists, the logic black list.
        /// </summary>
        CampaignMutation = 2,

        /// <summary>
        /// Changes state that belongs to one character: its parameters,
        /// inventory, carried item or buffs.
        /// </summary>
        CharacterMutation = 4,

        /// <summary>
        /// Plays presentation every peer should observe, such as a redraw or
        /// an animation of a world object.
        /// </summary>
        SharedPresentation = 8,

        /// <summary>
        /// Opens a window that only the player who triggered the script should
        /// see.
        /// </summary>
        InitiatorOnlyUi = 16,

        /// <summary>
        /// Starts or gates other script execution: forces a logic entry, fires
        /// an object event, runs another script.
        /// </summary>
        ControlFlow = 32
    }

    /// <summary>
    /// Which subject the entry point binds to when it runs. The native code has
    /// one player, so "the player" always means the local one on whichever
    /// peer evaluates the script; this column records where that substitution
    /// can change an outcome.
    /// </summary>
    internal enum ScriptPlayerBinding : byte
    {
        /// <summary>Not reviewed. Refused.</summary>
        None = 0,

        /// <summary>Uses only its arguments and global state.</summary>
        NoPlayer,

        /// <summary>Reads the local player and does not write it.</summary>
        LocalPlayerRead,

        /// <summary>Writes state through the local player.</summary>
        LocalPlayerWrite,

        /// <summary>Uses the context world object and never the player.</summary>
        ContextWgoOnly,

        /// <summary>Uses only the item list the caller supplied.</summary>
        ItemListOnly
    }

    /// <summary>
    /// How the entry point's work can outlive its own call. Every flag other
    /// than <see cref="Synchronous"/> is a place where the acting player is no
    /// longer on the call stack, which is exactly where actor attribution is
    /// lost today.
    /// </summary>
    [Flags]
    internal enum ScriptContinuation : byte
    {
        /// <summary>Not reviewed. Refused.</summary>
        None = 0,

        /// <summary>The entry returns its result to the caller in the same call.</summary>
        Synchronous = 1,

        /// <summary>
        /// Part of the effect, or the flow output, completes after the entry
        /// returned: a later frame, a window callback, the end of an animation.
        /// </summary>
        LatentOutput = 2,

        /// <summary>Starts another flow script.</summary>
        NestedScript = 4,

        /// <summary>Attaches a flow script to a world object.</summary>
        AttachedScript = 8,

        /// <summary>Fires an event at a world object.</summary>
        WgoEvent = 16,

        /// <summary>Sends an event to every listening script.</summary>
        GlobalEvent = 32,

        /// <summary>Schedules work on the native timer.</summary>
        NativeTimer = 64
    }

    /// <summary>
    /// How far the mod's handling of one entry point has got. This is a
    /// declaration about the source, not a runtime measurement, and each
    /// table states the criterion it was surveyed with. The statuses are
    /// deliberately weak claims: the useful reading is "which patch should I
    /// read first", never "this entry point is safe".
    /// </summary>
    internal enum ScriptCoverageStatus : byte
    {
        /// <summary>No decision recorded. Refused.</summary>
        None = 0,

        /// <summary>
        /// The survey found no online patch on a native method this entry
        /// point calls directly. Patches further down the call chain and the
        /// state lanes that replicate what the entry point leaves behind are
        /// outside the survey, so this status never claims that no mod code
        /// is reached.
        /// </summary>
        Open,

        /// <summary>
        /// A named online patch sits on a native method this entry point calls
        /// directly and can act for the receiver it uses. That patch observes,
        /// repairs or replaces part of the effect; it does not decide which
        /// player the script acted for.
        /// </summary>
        Partial,

        /// <summary>
        /// A named site decides which player the script acted for and owns
        /// the effect.
        /// </summary>
        Enforced
    }

    /// <summary>One reviewed row of the catalog. Immutable once parsed.</summary>
    internal sealed class ScriptEffectRule
    {
        internal ScriptEffectRule(string name, ScriptEffects effects, ScriptPlayerBinding playerBinding,
            ScriptContinuation continuation, ScriptCoverageStatus status, string coverageSite)
        {
            Name = name;
            Effects = effects;
            PlayerBinding = playerBinding;
            Continuation = continuation;
            Status = status;
            CoverageSite = coverageSite ?? string.Empty;
        }

        internal string Name { get; }
        internal ScriptEffects Effects { get; }
        internal ScriptPlayerBinding PlayerBinding { get; }
        internal ScriptContinuation Continuation { get; }
        internal ScriptCoverageStatus Status { get; }

        /// <summary>Empty, or <c>Path.cs#Token</c> relative to the product source root.</summary>
        internal string CoverageSite { get; }

        internal bool Has(ScriptEffects effect) => (Effects & effect) != 0;

        internal bool Has(ScriptContinuation continuation) => (Continuation & continuation) != 0;

        /// <summary>True when the row changes campaign or character state.</summary>
        internal bool IsMutation
            => (Effects & (ScriptEffects.CampaignMutation | ScriptEffects.CharacterMutation)) != 0;

        /// <summary>True when the row reads or writes the local player.</summary>
        internal bool ReachesLocalPlayer
            => PlayerBinding == ScriptPlayerBinding.LocalPlayerRead ||
               PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite;
    }

    /// <summary>
    /// A reviewed classification of the native entry points a story script can
    /// reach: what each one changes, whose player it binds to, how its work
    /// can outlive the call, and whether anything in the mod handles it.
    /// <para>
    /// The native script runtime executes on whichever peer triggered it,
    /// against that peer's local player, and nothing in the mod decided per
    /// entry point whether that is right. Without a table the question "is
    /// this function safe to run on a member" has no recorded answer, and a
    /// game update that adds a function goes unnoticed. This catalog records
    /// one decision per entry point so a portable suite can fail when the
    /// native source registers something that has no row.
    /// </para>
    /// <para>
    /// It is a declaration, not enforcement. Nothing consults it at runtime,
    /// no packet carries it, and a row marked
    /// <see cref="ScriptCoverageStatus.Enforced"/> only promises that the named
    /// source site exists. Rows are pipe-delimited text so a source audit can
    /// read them without compiling the mod:
    /// <c>Name|Effects|PlayerBinding|Continuation|Status|CoverageSite</c>, with
    /// flag sets written in declaration order and joined by <c>+</c>.
    /// </para>
    /// </summary>
    internal static partial class ScriptEffectCatalog
    {
        /// <summary>The columns every table shares. A table may append its own.</summary>
        internal const int RuleColumnCount = 6;

        /// <summary>
        /// The most columns any table may declare. It bounds the split of a
        /// row so a malformed row cannot allocate without limit.
        /// </summary>
        internal const int MaxColumnCount = 12;

        internal const int MaxRowLength = 320;
        internal const int MaxNameLength = 64;
        internal const int MaxCoverageSiteLength = 192;

        /// <summary>
        /// The most rows any one table may hold. Tables are compiled in, never
        /// built from peer input; the bound exists so a table that is somehow
        /// larger is refused whole instead of trusted in part.
        /// </summary>
        internal const int MaxTableRows = 1024;

        private const char ColumnSeparator = '|';
        private const char FlagSeparator = '+';
        private const char CoverageSiteSeparator = '#';
        private const string SourceFileSuffix = ".cs";

        private const ScriptEffects KnownEffects =
            ScriptEffects.Query | ScriptEffects.CampaignMutation | ScriptEffects.CharacterMutation |
            ScriptEffects.SharedPresentation | ScriptEffects.InitiatorOnlyUi | ScriptEffects.ControlFlow;

        private const ScriptEffects MutationEffects =
            ScriptEffects.CampaignMutation | ScriptEffects.CharacterMutation;

        private const ScriptContinuation KnownContinuations =
            ScriptContinuation.Synchronous | ScriptContinuation.LatentOutput |
            ScriptContinuation.NestedScript | ScriptContinuation.AttachedScript |
            ScriptContinuation.WgoEvent | ScriptContinuation.GlobalEvent |
            ScriptContinuation.NativeTimer;

        // This file deliberately declares no static field. The tables live in
        // the other parts of this class and are parsed by their own field
        // initializers; C# does not define the order in which the initializers
        // of different parts run, so a parser that read a static array declared
        // here could observe it as null. Everything the parser needs is a
        // constant or a switch.

        /// <summary>
        /// One parsed table. A table with any violation holds no rows at all:
        /// a lookup must never succeed against a table that failed review.
        /// </summary>
        private sealed class Table
        {
            internal Table(ScriptEffectRule[] rules, Dictionary<string, ScriptEffectRule> index,
                string violation)
            {
                Rules = rules;
                Index = index;
                Violation = violation;
            }

            internal ScriptEffectRule[] Rules { get; }
            internal Dictionary<string, ScriptEffectRule> Index { get; }
            internal string Violation { get; }
        }

        /// <summary>
        /// Checks every table and reports the first violation. A violation is
        /// a defect in the compiled-in declaration, never something a peer
        /// can cause.
        /// </summary>
        internal static bool Validate(out string firstViolation)
        {
            return ValidateExpressionFunctions(GetExpressionFunctionTable(), out firstViolation) &&
                ValidateFlowNodes(GetFlowNodeTable(), out firstViolation) &&
                ValidateFrameworkNodes(GetFrameworkNodeTable(), out firstViolation) &&
                ValidateNodeTablesDisjoint(GetFlowNodeTable(), GetFrameworkNodeTable(), out firstViolation);
        }

        /// <summary>
        /// One line a reader can compare between builds: how many entry points
        /// each table classifies, how they split, and how the status column
        /// divides them. The last three numbers of each table count
        /// declarations in that column; they do not measure how much is safe.
        /// </summary>
        internal static string DescribeCoverage()
        {
            string violation;
            if (!Validate(out violation))
                return "script-effects: INVALID " + violation;
            return "script-effects: " + DescribeExpressionFunctions() + "; " + DescribeFlowNodes() + "; " +
                DescribeFrameworkNodes();
        }

        /// <summary>
        /// Parses and checks one row. <paramref name="columnCount"/> is the
        /// exact number of columns the calling table declares; the first six
        /// are always the shared ones and any others are returned untouched
        /// for the table to interpret.
        /// </summary>
        internal static bool TryParseRule(string row, int columnCount, out ScriptEffectRule rule,
            out string[] columns, out string violation)
        {
            rule = null;
            columns = null;
            if (columnCount < RuleColumnCount || columnCount > MaxColumnCount)
            {
                violation = "a table declares " + columnCount + " columns; the allowed range is " +
                    RuleColumnCount + " to " + MaxColumnCount;
                return false;
            }
            if (string.IsNullOrEmpty(row))
            {
                violation = "a row is empty";
                return false;
            }
            if (row.Length > MaxRowLength)
            {
                violation = "a row is longer than " + MaxRowLength + " characters";
                return false;
            }
            string[] parts = row.Split(new[] { ColumnSeparator }, MaxColumnCount + 1);
            if (parts.Length != columnCount)
            {
                violation = "row '" + row + "' has " +
                    (parts.Length > MaxColumnCount ? "more than " + MaxColumnCount : parts.Length.ToString()) +
                    " columns; " + columnCount + " are required";
                return false;
            }
            string name = parts[0];
            if (!IsWellFormedName(name))
            {
                violation = "row '" + row + "' has a malformed name";
                return false;
            }
            ScriptEffects effects;
            if (!TryParseEffects(parts[1], out effects))
            {
                violation = name + " declares unknown, repeated or out-of-order effects '" + parts[1] + "'";
                return false;
            }
            ScriptPlayerBinding binding;
            if (!TryParsePlayerBinding(parts[2], out binding))
            {
                violation = name + " declares unknown player binding '" + parts[2] + "'";
                return false;
            }
            ScriptContinuation continuation;
            if (!TryParseContinuation(parts[3], out continuation))
            {
                violation = name + " declares unknown, repeated or out-of-order continuation '" +
                    parts[3] + "'";
                return false;
            }
            ScriptCoverageStatus status;
            if (!TryParseStatus(parts[4], out status))
            {
                violation = name + " declares unknown coverage status '" + parts[4] + "'";
                return false;
            }
            var parsed = new ScriptEffectRule(name, effects, binding, continuation, status, parts[5]);
            if (!ValidateRule(parsed, out violation))
                return false;
            rule = parsed;
            columns = parts;
            violation = null;
            return true;
        }

        /// <summary>
        /// The rules a row must satisfy whatever table it is in. They are the
        /// combinations that would make a row self-contradictory, so that a
        /// reviewer cannot record one by accident.
        /// </summary>
        internal static bool ValidateRule(ScriptEffectRule rule, out string violation)
        {
            if (rule == null)
            {
                violation = "a rule is missing";
                return false;
            }
            if (!IsWellFormedName(rule.Name))
            {
                violation = "a rule has a malformed name";
                return false;
            }
            if (rule.Effects == ScriptEffects.None || (rule.Effects & ~KnownEffects) != 0)
            {
                violation = rule.Name + " declares no effect or an undefined one";
                return false;
            }
            if ((rule.Effects & ScriptEffects.Query) != 0 && (rule.Effects & MutationEffects) != 0)
            {
                violation = rule.Name + " is declared both a query and a mutation";
                return false;
            }
            if (!IsDefined(rule.PlayerBinding))
            {
                violation = rule.Name + " declares no player binding or an undefined one";
                return false;
            }
            if (rule.Continuation == ScriptContinuation.None ||
                (rule.Continuation & ~KnownContinuations) != 0)
            {
                violation = rule.Name + " declares no continuation or an undefined one";
                return false;
            }
            if (!IsDefined(rule.Status))
            {
                violation = rule.Name + " declares no coverage status or an undefined one";
                return false;
            }
            // Writing through the player and changing nothing is a
            // contradiction; it is the usual sign that the effect column was
            // left at its reviewed-as-harmless value.
            if (rule.PlayerBinding == ScriptPlayerBinding.LocalPlayerWrite &&
                (rule.Effects & MutationEffects) == 0)
            {
                violation = rule.Name + " writes through the local player and declares no mutation";
                return false;
            }
            bool hasSite = !string.IsNullOrEmpty(rule.CoverageSite);
            if (hasSite && !IsWellFormedCoverageSite(rule.CoverageSite))
            {
                violation = rule.Name + " names a malformed coverage site '" + rule.CoverageSite +
                    "'; the form is Path.cs#Token";
                return false;
            }
            if (rule.Status == ScriptCoverageStatus.Open && hasSite)
            {
                violation = rule.Name + " is open and still names a coverage site";
                return false;
            }
            // Covers the stated rule (an enforced mutation must name the site
            // that enforces it) and its neighbours: a status that claims any
            // coverage has to point at the code that provides it.
            if (rule.Status != ScriptCoverageStatus.Open && !hasSite)
            {
                violation = rule.Name + " claims " + rule.Status + " coverage and names no coverage site";
                return false;
            }
            violation = null;
            return true;
        }

        /// <summary>
        /// A name is the native identifier exactly as scripts spell it, so it
        /// is restricted to identifier characters and bounded.
        /// </summary>
        internal static bool IsWellFormedName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
                bool digit = c >= '0' && c <= '9';
                if (!letter && !(digit && i > 0))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// A coverage site is <c>Path.cs#Token</c>: a forward-slash path under
        /// the product source root and a token that must occur in that file.
        /// The shape is strict so the suite that opens the file cannot be
        /// pointed outside the source tree.
        /// </summary>
        internal static bool IsWellFormedCoverageSite(string site)
        {
            string path;
            string token;
            return TrySplitCoverageSite(site, out path, out token);
        }

        internal static bool TrySplitCoverageSite(string site, out string path, out string token)
        {
            path = null;
            token = null;
            if (string.IsNullOrEmpty(site) || site.Length > MaxCoverageSiteLength)
                return false;
            int separator = site.IndexOf(CoverageSiteSeparator);
            if (separator <= 0 || separator != site.LastIndexOf(CoverageSiteSeparator) ||
                separator == site.Length - 1)
            {
                return false;
            }
            string candidatePath = site.Substring(0, separator);
            string candidateToken = site.Substring(separator + 1);
            if (candidatePath.Length <= SourceFileSuffix.Length ||
                !candidatePath.EndsWith(SourceFileSuffix, StringComparison.Ordinal) ||
                candidatePath[0] == '/' || candidatePath[0] == '.')
            {
                return false;
            }
            char previous = '/';
            for (int i = 0; i < candidatePath.Length; i++)
            {
                char c = candidatePath[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.' || c == '/';
                if (!allowed)
                    return false;
                // No empty segment and no segment that starts with a dot, so
                // neither "//" nor "../" can appear.
                if (previous == '/' && (c == '/' || c == '.'))
                    return false;
                previous = c;
            }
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
        /// Parses a flag set written as names joined by <c>+</c>. The names
        /// must be in declaration order with no repeats, so each value has one
        /// spelling and a text comparison of two rows is a value comparison.
        /// </summary>
        internal static bool TryParseEffects(string text, out ScriptEffects effects)
        {
            effects = ScriptEffects.None;
            if (string.IsNullOrEmpty(text))
                return false;
            string[] names = text.Split(FlagSeparator);
            ScriptEffects result = ScriptEffects.None;
            for (int i = 0; i < names.Length; i++)
            {
                ScriptEffects flag = EffectFromName(names[i]);
                // A later flag must have a higher bit than everything before
                // it; that single test refuses unknown names (None), repeats
                // and out-of-order spellings.
                if (flag == ScriptEffects.None || (byte)flag <= (byte)result)
                    return false;
                result |= flag;
            }
            effects = result;
            return true;
        }

        /// <summary>Same grammar as <see cref="TryParseEffects"/>.</summary>
        internal static bool TryParseContinuation(string text, out ScriptContinuation continuation)
        {
            continuation = ScriptContinuation.None;
            if (string.IsNullOrEmpty(text))
                return false;
            string[] names = text.Split(FlagSeparator);
            ScriptContinuation result = ScriptContinuation.None;
            for (int i = 0; i < names.Length; i++)
            {
                ScriptContinuation flag = ContinuationFromName(names[i]);
                if (flag == ScriptContinuation.None || (byte)flag <= (byte)result)
                    return false;
                result |= flag;
            }
            continuation = result;
            return true;
        }

        internal static bool TryParsePlayerBinding(string text, out ScriptPlayerBinding binding)
        {
            switch (text)
            {
                case "NoPlayer": binding = ScriptPlayerBinding.NoPlayer; return true;
                case "LocalPlayerRead": binding = ScriptPlayerBinding.LocalPlayerRead; return true;
                case "LocalPlayerWrite": binding = ScriptPlayerBinding.LocalPlayerWrite; return true;
                case "ContextWgoOnly": binding = ScriptPlayerBinding.ContextWgoOnly; return true;
                case "ItemListOnly": binding = ScriptPlayerBinding.ItemListOnly; return true;
                default: binding = ScriptPlayerBinding.None; return false;
            }
        }

        internal static bool TryParseStatus(string text, out ScriptCoverageStatus status)
        {
            switch (text)
            {
                case "Open": status = ScriptCoverageStatus.Open; return true;
                case "Partial": status = ScriptCoverageStatus.Partial; return true;
                case "Enforced": status = ScriptCoverageStatus.Enforced; return true;
                default: status = ScriptCoverageStatus.None; return false;
            }
        }

        /// <summary>The one spelling <see cref="TryParseEffects"/> accepts for a value.</summary>
        internal static string FormatEffects(ScriptEffects effects)
        {
            if (effects == ScriptEffects.None || (effects & ~KnownEffects) != 0)
                return string.Empty;
            string text = string.Empty;
            for (int bit = 1; bit <= (int)ScriptEffects.ControlFlow; bit <<= 1)
            {
                if (((int)effects & bit) == 0)
                    continue;
                if (text.Length > 0)
                    text += FlagSeparator;
                text += EffectName((ScriptEffects)bit);
            }
            return text;
        }

        /// <summary>The one spelling <see cref="TryParseContinuation"/> accepts for a value.</summary>
        internal static string FormatContinuation(ScriptContinuation continuation)
        {
            if (continuation == ScriptContinuation.None || (continuation & ~KnownContinuations) != 0)
                return string.Empty;
            string text = string.Empty;
            for (int bit = 1; bit <= (int)ScriptContinuation.NativeTimer; bit <<= 1)
            {
                if (((int)continuation & bit) == 0)
                    continue;
                if (text.Length > 0)
                    text += FlagSeparator;
                text += ContinuationName((ScriptContinuation)bit);
            }
            return text;
        }

        private static ScriptEffects EffectFromName(string name)
        {
            switch (name)
            {
                case "Query": return ScriptEffects.Query;
                case "CampaignMutation": return ScriptEffects.CampaignMutation;
                case "CharacterMutation": return ScriptEffects.CharacterMutation;
                case "SharedPresentation": return ScriptEffects.SharedPresentation;
                case "InitiatorOnlyUi": return ScriptEffects.InitiatorOnlyUi;
                case "ControlFlow": return ScriptEffects.ControlFlow;
                default: return ScriptEffects.None;
            }
        }

        private static string EffectName(ScriptEffects effect)
        {
            switch (effect)
            {
                case ScriptEffects.Query: return "Query";
                case ScriptEffects.CampaignMutation: return "CampaignMutation";
                case ScriptEffects.CharacterMutation: return "CharacterMutation";
                case ScriptEffects.SharedPresentation: return "SharedPresentation";
                case ScriptEffects.InitiatorOnlyUi: return "InitiatorOnlyUi";
                case ScriptEffects.ControlFlow: return "ControlFlow";
                default: return string.Empty;
            }
        }

        private static ScriptContinuation ContinuationFromName(string name)
        {
            switch (name)
            {
                case "Synchronous": return ScriptContinuation.Synchronous;
                case "LatentOutput": return ScriptContinuation.LatentOutput;
                case "NestedScript": return ScriptContinuation.NestedScript;
                case "AttachedScript": return ScriptContinuation.AttachedScript;
                case "WgoEvent": return ScriptContinuation.WgoEvent;
                case "GlobalEvent": return ScriptContinuation.GlobalEvent;
                case "NativeTimer": return ScriptContinuation.NativeTimer;
                default: return ScriptContinuation.None;
            }
        }

        private static string ContinuationName(ScriptContinuation continuation)
        {
            switch (continuation)
            {
                case ScriptContinuation.Synchronous: return "Synchronous";
                case ScriptContinuation.LatentOutput: return "LatentOutput";
                case ScriptContinuation.NestedScript: return "NestedScript";
                case ScriptContinuation.AttachedScript: return "AttachedScript";
                case ScriptContinuation.WgoEvent: return "WgoEvent";
                case ScriptContinuation.GlobalEvent: return "GlobalEvent";
                case ScriptContinuation.NativeTimer: return "NativeTimer";
                default: return string.Empty;
            }
        }

        private static bool IsDefined(ScriptPlayerBinding binding)
        {
            switch (binding)
            {
                case ScriptPlayerBinding.NoPlayer:
                case ScriptPlayerBinding.LocalPlayerRead:
                case ScriptPlayerBinding.LocalPlayerWrite:
                case ScriptPlayerBinding.ContextWgoOnly:
                case ScriptPlayerBinding.ItemListOnly:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDefined(ScriptCoverageStatus status)
        {
            switch (status)
            {
                case ScriptCoverageStatus.Open:
                case ScriptCoverageStatus.Partial:
                case ScriptCoverageStatus.Enforced:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Parses a whole table. Any violation empties it: the caller gets the
        /// first violation and no rows, never the rows that happened to parse.
        /// <paramref name="requiredContinuation"/> lets a table state a fact
        /// that holds for every one of its rows.
        /// </summary>
        private static Table BuildTable(string[] rows, int columnCount, int capacity,
            ScriptContinuation requiredContinuation, string subject)
        {
            string violation;
            ScriptEffectRule[] rules;
            Dictionary<string, ScriptEffectRule> index;
            if (!TryBuildRules(rows, columnCount, capacity, requiredContinuation, subject,
                    out rules, out index, out violation))
            {
                return new Table(new ScriptEffectRule[0],
                    new Dictionary<string, ScriptEffectRule>(StringComparer.Ordinal), violation);
            }
            return new Table(rules, index, null);
        }

        private static bool TryBuildRules(string[] rows, int columnCount, int capacity,
            ScriptContinuation requiredContinuation, string subject, out ScriptEffectRule[] rules,
            out Dictionary<string, ScriptEffectRule> index, out string violation)
        {
            rules = null;
            index = null;
            if (rows == null || rows.Length == 0)
            {
                violation = "the " + subject + " table is empty";
                return false;
            }
            if (capacity < 1 || capacity > MaxTableRows || rows.Length > capacity)
            {
                violation = "the " + subject + " table holds " + rows.Length +
                    " rows; its capacity is " + capacity;
                return false;
            }
            var parsedRules = new ScriptEffectRule[rows.Length];
            var parsedIndex = new Dictionary<string, ScriptEffectRule>(rows.Length, StringComparer.Ordinal);
            for (int i = 0; i < rows.Length; i++)
            {
                ScriptEffectRule rule;
                string[] columns;
                if (!TryParseRule(rows[i], columnCount, out rule, out columns, out violation))
                    return false;
                if ((rule.Continuation & requiredContinuation) != requiredContinuation)
                {
                    violation = rule.Name + " does not declare the continuation every " + subject +
                        " has (" + FormatContinuation(requiredContinuation) + ")";
                    return false;
                }
                if (parsedIndex.ContainsKey(rule.Name))
                {
                    violation = rule.Name + " is declared twice in the " + subject + " table";
                    return false;
                }
                parsedIndex.Add(rule.Name, rule);
                parsedRules[i] = rule;
            }
            rules = parsedRules;
            index = parsedIndex;
            violation = null;
            return true;
        }
    }
}
