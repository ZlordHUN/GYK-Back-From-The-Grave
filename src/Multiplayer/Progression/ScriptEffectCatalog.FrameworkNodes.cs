using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One reviewed row for a node class of the graph framework itself: the
    /// node rule every Flow node row has, plus the decompiled file its evidence
    /// line is in. Immutable once parsed.
    /// </summary>
    internal sealed class ScriptFrameworkNodeRule
    {
        internal ScriptFrameworkNodeRule(ScriptFlowNodeRule node, string evidenceFile)
        {
            Node = node;
            EvidenceFile = evidenceFile ?? string.Empty;
        }

        /// <summary>
        /// The shared columns, the evidence line and token and the review
        /// state, held to the rules of a Flow node row. Its direct-write
        /// column is always empty: no framework node writes the save.
        /// </summary>
        internal ScriptFlowNodeRule Node { get; }

        internal ScriptEffectRule Rule => Node.Rule;

        /// <summary>The bare class name, without namespace or type arguments.</summary>
        internal string Name => Node.Name;

        /// <summary>
        /// The decompiled file that holds the evidence line, relative to
        /// <c>Graveyard Keeper Decompiled/Assembly-CSharp-firstpass</c>.
        /// </summary>
        internal string EvidenceFile { get; }

        internal int EvidenceLine => Node.EvidenceLine;

        internal string EvidenceToken => Node.EvidenceToken;

        internal ScriptNodeReview Review => Node.Review;

        internal bool IsDecided => Node.IsDecided;

        internal bool StartsOtherExecution => Node.StartsOtherExecution;

        /// <summary>The same answer a Flow node row gives.</summary>
        internal bool MayMutate => Node.MayMutate;
    }

    /// <summary>
    /// The node classes of the graph framework (FlowCanvas) that the game's
    /// story graphs use. They carry no game logic of their own, but a graph is
    /// built from them as much as from the game's nodes: events start its
    /// flow, variables hold its state, switches and loops steer it, macros and
    /// custom functions nest it, and the reflection wrappers call whatever
    /// member the graph names.
    /// </summary>
    internal static partial class ScriptEffectCatalog
    {
        /// <summary>
        /// The most framework node rows the table may hold. The dump's graphs
        /// use 69 families; the headroom is for new graphs, and a larger table
        /// is refused whole.
        /// </summary>
        internal const int MaxFrameworkNodes = 256;

        /// <summary>The shared six columns plus Evidence and Review.</summary>
        internal const int FrameworkNodeColumnCount = 8;

        /// <summary>The longest evidence file path a row may name.</summary>
        internal const int MaxEvidenceFileLength = 128;

        private const int FrameworkEvidenceColumn = 6;
        private const int FrameworkReviewColumn = 7;

        /// <summary>
        /// One row per framework node family that a FlowScript or Macro graph
        /// of the checked-in dump uses, in ordinal name order:
        /// <c>Name|Effects|PlayerBinding|Continuation|Status|CoverageSite|Evidence|Review</c>.
        /// <para>
        /// The name is the bare class name, without namespace or type
        /// arguments, as the story graph coverage join reduces a node kind;
        /// <c>GetVariable&lt;Single&gt;</c> and <c>GetVariable&lt;String&gt;</c> share
        /// the <c>GetVariable</c> row, and the generic and plain forms of
        /// <c>CustomEvent</c>, <c>ForEach</c> and <c>SendEvent</c>, declared in
        /// one file, share a row. The six relay classes the game declares
        /// (<c>RelayItemInput</c>, <c>RelayItemOutput</c>, <c>RelayWGOInput</c>,
        /// <c>RelayWGOOutput</c>, <c>RelayWGOsListInput</c>, <c>RelayWGOsListOutput</c>)
        /// are not in it: they are game classes, which the Flow node table
        /// leaves out on purpose, and they only inherit the framework relays'
        /// behaviour. <see cref="GameRelayTable"/> joins each one to its base.
        /// </para>
        /// <para>
        /// Evidence is <c>Path.cs:Line:Token</c>: a file under
        /// <c>Graveyard Keeper Decompiled/Assembly-CSharp-firstpass</c>, the
        /// 1-based line in it that justifies the effect class and text that
        /// occurs on that line. A row is held to every rule of a Flow node row.
        /// </para>
        /// <para>
        /// How the vocabulary is applied. A value node, and a flow node that
        /// calls its one output once in the same call, is a query: arithmetic,
        /// comparisons, logging, list edits and graph variables. A write to a
        /// graph variable counts as a query because a blackboard is runtime
        /// state of the graph's agent on the peer that runs it, and the save
        /// holds no blackboard. A list edit counts as one for the same reason
        /// the game's list nodes do: the list is the graph's own. A node that
        /// starts, ends, merges, fans out or hands over a flow declares control
        /// flow. It is also a query when it reads a value, a key, the time or a
        /// random draw to choose whether, which or how often an output runs:
        /// the three merges read the frame count, as <c>Wait</c> reads the
        /// frame time. Every event node is latent except
        /// <c>CustomFunctionEvent</c>, which only runs inside the call that
        /// invokes it. No row binds the player or a world object and none
        /// uses the native timer: the framework source names neither the
        /// game's player nor its timer.
        /// </para>
        /// <para>
        /// The review read each class, the base classes that register its
        /// ports and the framework code that starts graphs, dispatches events
        /// and resolves variables. Three rows are <c>Undecided</c>: the
        /// reflection wrappers call the member, field or property a graph
        /// names, which only the graph data shows. The members the dump's
        /// graphs call through the method and field wrappers are classified in
        /// <c>StoryInventory/reflected-members.json</c>.
        /// </para>
        /// <para>
        /// The status column has the Flow node criterion: a row is
        /// <c>Partial</c> exactly when a patch file under <c>Patches</c> names
        /// the class in a <c>typeof</c>, and its coverage site is that file and
        /// that expression. One row is; no row is <c>Enforced</c>.
        /// </para>
        /// <para>
        /// Keep this initializer free of comments and of quotes inside rows: a
        /// source audit reads it with a regular expression.
        /// </para>
        /// </summary>
        private static readonly string[] FrameworkNodeTable =
        {
            "AND|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/AND.cs:8:Invoke(bool|Decided",
            "ANDMerge|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ANDMerge.cs:48:Time.frameCount;|Decided",
            "ANDMergeCont|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ANDMergeCont.cs:54:Time.frameCount|Decided",
            "AddListItem|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/AddListItem.cs:12:list.Add(item);|Decided",
            "AnyNotEqual|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/AnyNotEqual.cs:11:!object.Equals(a,|Decided",
            "CSharpAutoCallbackEvent|ControlFlow|NoPlayer|LatentOutput|Open||FlowCanvas/Nodes/CSharpAutoCallbackEvent.cs:128:callback.Call(default(Flow));|Decided",
            "Chance|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Chance.cs:18:Random.Range(0f,|Decided",
            "CreateCollection|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/CreateCollection.cs:40:ins.Select((ValueInput<T>|Decided",
            "CustomEvent|ControlFlow|NoPlayer|LatentOutput|Open||FlowCanvas/Nodes/CustomEvent.cs:40:onReceived.Call(default(Flow));|Decided",
            "CustomFunctionCall|ControlFlow|NoPlayer|Synchronous+LatentOutput|Open||FlowCanvas/Nodes/CustomFunctionCall.cs:114:sourceFunction.InvokeAsync(f,|Decided",
            "CustomFunctionEvent|ControlFlow|NoPlayer|Synchronous|Partial|Patches/Online/Progression/DialogueBranchSyncPatches.cs#typeof(CustomFunctionEvent)|FlowCanvas/Nodes/CustomFunctionEvent.cs:94:onInvoke.Call(f);|Decided",
            "Dummy|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Dummy.cs:16:fOut.Call(f);|Decided",
            "EnableEvent|ControlFlow|NoPlayer|LatentOutput|Open||FlowCanvas/Nodes/EnableEvent.cs:14:enable.Call(default(Flow));|Decided",
            "Finish|ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Finish.cs:13:base.graph.Stop(c.value);|Decided",
            "FloatAdd|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatAdd.cs:9:Invoke(float|Decided",
            "FloatDivide|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatDivide.cs:9:Invoke(float|Decided",
            "FloatGreaterEqualThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatGreaterEqualThan.cs:9:Invoke(float|Decided",
            "FloatGreaterThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatGreaterThan.cs:9:Invoke(float|Decided",
            "FloatLessEqualThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatLessEqualThan.cs:9:Invoke(float|Decided",
            "FloatLessThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatLessThan.cs:9:Invoke(float|Decided",
            "FloatMultiply|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatMultiply.cs:9:Invoke(float|Decided",
            "FloatSubtract|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/FloatSubtract.cs:9:Invoke(float|Decided",
            "ForEach|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ForEach.cs:48:fCurrent.Call(f);|Decided",
            "ForLoop|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ForLoop.cs:37:fCurrent.Call(f);|Decided",
            "GetListItem|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/GetListItem.cs:14:list[index];|Decided",
            "GetOtherVariable|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/GetOtherVariable.cs:19:bb.value.GetValue<T>(varName.value));|Decided",
            "GetRandomListItem|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/GetRandomListItem.cs:17:Random.Range(0,|Decided",
            "GetVariable|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/GetVariable.cs:18:value.value);|Decided",
            "Identity|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Identity.cs:13:Invoke(T|Decided",
            "IntegerAdd|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerAdd.cs:9:Invoke(int|Decided",
            "IntegerDivide|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerDivide.cs:9:Invoke(int|Decided",
            "IntegerEqual|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerEqual.cs:9:Invoke(int|Decided",
            "IntegerGreaterEqualThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerGreaterEqualThan.cs:9:Invoke(int|Decided",
            "IntegerGreaterThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerGreaterThan.cs:9:Invoke(int|Decided",
            "IntegerLessEqualThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerLessEqualThan.cs:9:Invoke(int|Decided",
            "IntegerLessThan|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerLessThan.cs:9:Invoke(int|Decided",
            "IntegerModulo|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerModulo.cs:9:Invoke(int|Decided",
            "IntegerMultiply|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerMultiply.cs:9:Invoke(int|Decided",
            "IntegerNotEqual|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerNotEqual.cs:9:Invoke(int|Decided",
            "IntegerSubtract|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/IntegerSubtract.cs:9:Invoke(int|Decided",
            "KeyboardEvents|Query+ControlFlow|NoPlayer|LatentOutput|Open||FlowCanvas/Nodes/KeyboardEvents.cs:32:Input.GetKeyDown(value))|Decided",
            "LogText|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/LogText.cs:12:Debug.Log(text);|Decided",
            "LogValue|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/LogValue.cs:12:Debug.Log(obj);|Decided",
            "MacroInputNode|ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Macros/MacroInputNode.cs:23:macro.entryActionMap[def.ID]|Decided",
            "MacroNodeWrapper|ControlFlow|NoPlayer|Synchronous+LatentOutput+NestedScript|Open||FlowCanvas/Macros/MacroNodeWrapper.cs:99:macro.entryActionMap[defIn.ID](f);|Decided",
            "MacroOutputNode|ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Macros/MacroOutputNode.cs:25:macro.exitActionMap[def.ID](f);|Decided",
            "OR|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/OR.cs:8:Invoke(bool|Decided",
            "ORMerge|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ORMerge.cs:45:Time.frameCount|Decided",
            "OwnerVariable|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/OwnerVariable.cs:16:base.graphAgent.gameObject);|Decided",
            "Random|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Random.cs:42:Random.Range(0,|Decided",
            "ReflectedExtractorNodeWrapper|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ReflectedExtractorNodeWrapper.cs:108:BaseReflectedExtractorNode.GetExtractorNode(typeof(T),|Undecided",
            "ReflectedFieldNodeWrapper|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ReflectedFieldNodeWrapper.cs:100:BaseReflectedFieldNode.GetFieldNode(field);|Undecided",
            "ReflectedMethodNodeWrapper|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ReflectedMethodNodeWrapper.cs:112:BaseReflectedMethodNode.GetMethodNode(method,|Undecided",
            "RelayValueInput|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/RelayValueInput.cs:20:AddValueInput<T>(|Decided",
            "RelayValueOutput|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/RelayValueOutput.cs:56:sourceInput.port.value);|Decided",
            "RemoveListItem|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/RemoveListItem.cs:12:list.Remove(item);|Decided",
            "Return|ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Return.cs:17:f.Return(returnPort.value);|Decided",
            "SendEvent|ControlFlow|NoPlayer|Synchronous+WgoEvent|Open||FlowCanvas/Nodes/SendEvent.cs:13:target.SendEvent(new|Decided",
            "SetOtherVariable|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SetOtherVariable.cs:34:DoSet(bb.value,|Decided",
            "SetVariable|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SetVariable.cs:61:targetVariable.value|Decided",
            "ShuffleList|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ShuffleList.cs:17:list[num]|Decided",
            "Split|ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/Split.cs:40:outs[j].Call(f);|Decided",
            "StartEvent|ControlFlow|NoPlayer|LatentOutput|Open||FlowCanvas/Nodes/StartEvent.cs:19:start.Call(default(Flow));|Decided",
            "SwitchBool|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SwitchBool.cs:19:Call(c.value|Decided",
            "SwitchEnum|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SwitchEnum.cs:55:outs[index].Call(f);|Decided",
            "SwitchInt|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SwitchInt.cs:43:outs[value].Call(f);|Decided",
            "SwitchString|Query+ControlFlow|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/SwitchString.cs:40:comparisonOutputs[j].Trim().ToLower()|Decided",
            "ToList|Query|NoPlayer|Synchronous|Open||FlowCanvas/Nodes/ToList.cs:14:list.ToList();|Decided",
            "Wait|Query+ControlFlow|NoPlayer|Synchronous+LatentOutput|Open||FlowCanvas/Nodes/Wait.cs:18:Time.deltaTime;|Decided"
        };

        // Declared after the table it parses: within one part of a class the
        // field initializers run in textual order.
        private static readonly FrameworkNodeSet FrameworkNodes = BuildFrameworkNodes(FrameworkNodeTable);

        /// <summary>
        /// The game relay classes that inherit a framework relay, in ordinal
        /// name order: <c>Name|BaseFamily|Evidence</c>. The evidence names the
        /// line of the decompiled <c>FlowCanvas/Nodes</c> file that declares
        /// the class and the base token on it. A relay takes the framework row
        /// of its base family, as the framework table's comment says the game
        /// relays only inherit that behaviour (note EW, decision 98). A class
        /// with no row here, or a base outside the framework relay families,
        /// has no row (fail closed).
        /// <para>
        /// Keep this initializer free of comments and of quotes inside rows: a
        /// source audit reads it with a regular expression.
        /// </para>
        /// </summary>
        private static readonly string[] GameRelayTable =
        {
            "RelayItemInput|RelayValueInput|FlowCanvas/Nodes/RelayItemInput.cs:10:RelayValueInput<Item>",
            "RelayItemOutput|RelayValueOutput|FlowCanvas/Nodes/RelayItemOutput.cs:10:RelayValueOutput<Item>",
            "RelayWGOInput|RelayValueInput|FlowCanvas/Nodes/RelayWGOInput.cs:10:RelayValueInput<WorldGameObject>",
            "RelayWGOOutput|RelayValueOutput|FlowCanvas/Nodes/RelayWGOOutput.cs:10:RelayValueOutput<WorldGameObject>",
            "RelayWGOsListInput|RelayValueInput|FlowCanvas/Nodes/RelayWGOsListInput.cs:11:RelayValueInput<List<WorldGameObject>>",
            "RelayWGOsListOutput|RelayValueOutput|FlowCanvas/Nodes/RelayWGOsListOutput.cs:11:RelayValueOutput<List<WorldGameObject>>"
        };

        /// <summary>
        /// Looks one game relay class up and returns the framework row it
        /// joins: the row of its base family, read from the framework table.
        /// An unknown class, a base outside the framework relay families, and
        /// a family with no framework row are all refused.
        /// </summary>
        internal static bool TryGetGameRelayFramework(string name, out ScriptFrameworkNodeRule rule)
        {
            return TryGetGameRelayFramework(GameRelayTable, name, out rule);
        }

        /// <summary>
        /// The same join against a supplied relay table, so a row with an
        /// unknown base can be exercised. The framework rows are the production
        /// ones.
        /// </summary>
        internal static bool TryGetGameRelayFramework(string[] rows, string name,
            out ScriptFrameworkNodeRule rule)
        {
            rule = null;
            string family;
            return TryFindGameRelayBase(rows, name, out family) && TryGetFrameworkNode(family, out rule);
        }

        /// <summary>Checks a supplied game relay table: three columns, ordinal names, framework relay bases, and no name that a node table already holds.</summary>
        internal static bool ValidateGameRelays(string[] rows, out string firstViolation)
        {
            firstViolation = null;
            if (rows == null || rows.Length == 0)
            {
                firstViolation = "the game relay table is empty";
                return false;
            }
            string previous = string.Empty;
            foreach (string row in rows)
            {
                string[] parts = row == null ? new string[0] : row.Split('|');
                if (parts.Length != 3)
                {
                    firstViolation = "a game relay row does not have three columns";
                    return false;
                }
                if (string.CompareOrdinal(parts[0], previous) <= 0)
                {
                    firstViolation = parts[0] + " breaks the ordinal name order";
                    return false;
                }
                previous = parts[0];
                if (!IsFrameworkRelayFamily(parts[1]))
                {
                    firstViolation = parts[0] + " inherits " + parts[1] + ", which is outside the framework relay families";
                    return false;
                }
                ScriptFlowNodeRule flowRule;
                ScriptFrameworkNodeRule frameworkRule;
                if (TryGetFlowNode(parts[0], out flowRule) || TryGetFrameworkNode(parts[0], out frameworkRule))
                {
                    firstViolation = parts[0] + " already has a node table row";
                    return false;
                }
            }
            return true;
        }

        private static bool TryFindGameRelayBase(string[] rows, string name, out string family)
        {
            family = null;
            if (rows == null || string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                return false;
            foreach (string row in rows)
            {
                string[] parts = row == null ? new string[0] : row.Split('|');
                if (parts.Length != 3 || parts[0] != name)
                    continue;
                if (!IsFrameworkRelayFamily(parts[1]))
                    return false;
                family = parts[1];
                return true;
            }
            return false;
        }

        private static bool IsFrameworkRelayFamily(string family)
        {
            return family == "RelayValueInput" || family == "RelayValueOutput";
        }

        /// <summary>The declared game relay rows as text, for a comparison with the source.</summary>
        internal static string[] GetGameRelayTable()
            => (string[])GameRelayTable.Clone();

        /// <summary>
        /// One parsed framework node table. Like every table of the catalog,
        /// one with any violation holds no rows at all.
        /// </summary>
        private sealed class FrameworkNodeSet
        {
            internal FrameworkNodeSet(ScriptFrameworkNodeRule[] rules,
                Dictionary<string, ScriptFrameworkNodeRule> index, string violation)
            {
                Rules = rules;
                Index = index;
                Violation = violation;
            }

            internal ScriptFrameworkNodeRule[] Rules { get; }
            internal Dictionary<string, ScriptFrameworkNodeRule> Index { get; }
            internal string Violation { get; }
        }

        /// <summary>
        /// Looks one framework node up by its bare class name. An unknown name,
        /// and every name while the table fails review, is refused: the caller
        /// must treat an unclassified node as undecided, never as harmless.
        /// </summary>
        internal static bool TryGetFrameworkNode(string name, out ScriptFrameworkNodeRule rule)
        {
            return TryFindFrameworkNode(FrameworkNodes, name, out rule);
        }

        /// <summary>
        /// The same lookup against a supplied table, so the claim that a table
        /// with any violation answers nothing can be exercised.
        /// </summary>
        internal static bool TryGetFrameworkNode(string[] rows, string name, out ScriptFrameworkNodeRule rule)
        {
            return TryFindFrameworkNode(BuildFrameworkNodes(rows), name, out rule);
        }

        private static bool TryFindFrameworkNode(FrameworkNodeSet set, string name,
            out ScriptFrameworkNodeRule rule)
        {
            rule = null;
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                return false;
            return set.Index.TryGetValue(name, out rule);
        }

        /// <summary>Every classified framework node, in ordinal name order.</summary>
        internal static ScriptFrameworkNodeRule[] GetFrameworkNodes()
            => (ScriptFrameworkNodeRule[])FrameworkNodes.Rules.Clone();

        /// <summary>The declared rows as text, for a comparison with the source.</summary>
        internal static string[] GetFrameworkNodeTable()
            => (string[])FrameworkNodeTable.Clone();

        /// <summary>
        /// Checks a table of framework node rows. The production table is
        /// checked through <see cref="Validate"/>; this overload exists so the
        /// refusal of each malformed row class can be exercised.
        /// </summary>
        internal static bool ValidateFrameworkNodes(string[] rows, out string firstViolation)
        {
            ScriptFrameworkNodeRule[] rules;
            return TryReadFrameworkNodes(rows, out rules, out firstViolation);
        }

        /// <summary>
        /// Parses a table of framework node rows and hands back what a caller
        /// of that table would be able to see. On any violation that is an
        /// empty array, never the rows that parsed before the bad one.
        /// </summary>
        internal static bool TryReadFrameworkNodes(string[] rows, out ScriptFrameworkNodeRule[] rules,
            out string firstViolation)
        {
            FrameworkNodeSet set = BuildFrameworkNodes(rows);
            rules = (ScriptFrameworkNodeRule[])set.Rules.Clone();
            firstViolation = set.Violation;
            return firstViolation == null;
        }

        /// <summary>
        /// Parses and checks one framework node row: the shared columns and
        /// rules first, then the evidence and review columns and every rule a
        /// Flow node row must satisfy.
        /// </summary>
        internal static bool TryParseFrameworkNode(string row, out ScriptFrameworkNodeRule node,
            out string violation)
        {
            node = null;
            ScriptEffectRule rule;
            string[] columns;
            if (!TryParseRule(row, FrameworkNodeColumnCount, out rule, out columns, out violation))
                return false;
            string file;
            int evidenceLine;
            string evidenceToken;
            if (!TryParseFrameworkEvidence(columns[FrameworkEvidenceColumn], out file, out evidenceLine,
                    out evidenceToken))
            {
                violation = rule.Name + " names malformed evidence '" + columns[FrameworkEvidenceColumn] +
                    "'; the form is Path.cs:Line:Token";
                return false;
            }
            ScriptNodeReview review;
            if (!TryParseReview(columns[FrameworkReviewColumn], out review))
            {
                violation = rule.Name + " declares unknown review state '" + columns[FrameworkReviewColumn] + "'";
                return false;
            }
            var parsed = new ScriptFrameworkNodeRule(
                new ScriptFlowNodeRule(rule, string.Empty, evidenceLine, evidenceToken, review), file);
            if (!ValidateFrameworkNode(parsed, out violation))
                return false;
            node = parsed;
            return true;
        }

        /// <summary>
        /// The rules a framework node row must satisfy: every rule of a Flow
        /// node row, no direct write, and a well-formed evidence file.
        /// </summary>
        internal static bool ValidateFrameworkNode(ScriptFrameworkNodeRule node, out string violation)
        {
            if (node == null || node.Node == null || node.Node.Rule == null)
            {
                violation = "a framework node rule is missing";
                return false;
            }
            if (!ValidateFlowNode(node.Node, out violation))
                return false;
            if (node.Node.DirectWrite.Length > 0)
            {
                violation = node.Name + " is a framework node and names a direct write";
                return false;
            }
            if (!IsWellFormedEvidenceFile(node.EvidenceFile))
            {
                violation = node.Name + " names a malformed evidence file '" + node.EvidenceFile + "'";
                return false;
            }
            violation = null;
            return true;
        }

        /// <summary>
        /// Evidence is <c>Path.cs:Line:Token</c>. The path cannot hold the
        /// separator, so the first one ends it, and the rest is read as the
        /// <c>Line:Token</c> evidence of a Flow node row.
        /// </summary>
        internal static bool TryParseFrameworkEvidence(string text, out string file, out int line,
            out string token)
        {
            file = null;
            line = 0;
            token = null;
            if (string.IsNullOrEmpty(text))
                return false;
            int separator = text.IndexOf(EvidenceSeparator);
            if (separator < 1 || separator == text.Length - 1)
                return false;
            string candidate = text.Substring(0, separator);
            int candidateLine;
            string candidateToken;
            if (!IsWellFormedEvidenceFile(candidate) ||
                !TryParseEvidence(text.Substring(separator + 1), out candidateLine, out candidateToken))
            {
                return false;
            }
            file = candidate;
            line = candidateLine;
            token = candidateToken;
            return true;
        }

        /// <summary>
        /// A forward-slash path to a C# file below the decompiled root: letters,
        /// digits, dash, underscore and inner dots, with no empty segment and no
        /// segment that starts with a dot, so it cannot leave the tree.
        /// </summary>
        internal static bool IsWellFormedEvidenceFile(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > MaxEvidenceFileLength ||
                path.Length <= SourceFileSuffix.Length ||
                !path.EndsWith(SourceFileSuffix, StringComparison.Ordinal))
            {
                return false;
            }
            char previous = '/';
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.' || c == '/';
                if (!allowed)
                    return false;
                if (previous == '/' && (c == '/' || c == '.'))
                    return false;
                previous = c;
            }
            return true;
        }

        /// <summary>
        /// The two node tables are looked up by bare class name, so no name may
        /// have a row in both. Both tables are parsed again here, and one that
        /// fails review is reported as such.
        /// </summary>
        internal static bool ValidateNodeTablesDisjoint(string[] flowRows, string[] frameworkRows,
            out string violation)
        {
            ScriptFlowNodeRule[] flow;
            ScriptFrameworkNodeRule[] framework;
            if (!TryReadFlowNodes(flowRows, out flow, out violation) ||
                !TryReadFrameworkNodes(frameworkRows, out framework, out violation))
            {
                return false;
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < flow.Length; i++)
                names.Add(flow[i].Name);
            for (int i = 0; i < framework.Length; i++)
            {
                if (names.Contains(framework[i].Name))
                {
                    violation = framework[i].Name + " has a row in both the flow node and the framework node table";
                    return false;
                }
            }
            violation = null;
            return true;
        }

        /// <summary>
        /// Parses a whole framework node table. Any violation empties it. The
        /// rows must be in strict ordinal name order.
        /// </summary>
        private static FrameworkNodeSet BuildFrameworkNodes(string[] rows)
        {
            string violation;
            ScriptFrameworkNodeRule[] rules;
            Dictionary<string, ScriptFrameworkNodeRule> index;
            if (!TryBuildFrameworkNodes(rows, out rules, out index, out violation))
            {
                return new FrameworkNodeSet(new ScriptFrameworkNodeRule[0],
                    new Dictionary<string, ScriptFrameworkNodeRule>(StringComparer.Ordinal), violation);
            }
            return new FrameworkNodeSet(rules, index, null);
        }

        private static bool TryBuildFrameworkNodes(string[] rows, out ScriptFrameworkNodeRule[] rules,
            out Dictionary<string, ScriptFrameworkNodeRule> index, out string violation)
        {
            rules = null;
            index = null;
            if (rows == null || rows.Length == 0)
            {
                violation = "the framework node table is empty";
                return false;
            }
            if (rows.Length > MaxFrameworkNodes)
            {
                violation = "the framework node table holds " + rows.Length + " rows; its capacity is " +
                    MaxFrameworkNodes;
                return false;
            }
            var parsedRules = new ScriptFrameworkNodeRule[rows.Length];
            var parsedIndex = new Dictionary<string, ScriptFrameworkNodeRule>(rows.Length, StringComparer.Ordinal);
            string previous = null;
            for (int i = 0; i < rows.Length; i++)
            {
                ScriptFrameworkNodeRule node;
                if (!TryParseFrameworkNode(rows[i], out node, out violation))
                    return false;
                if (previous != null && string.CompareOrdinal(previous, node.Name) >= 0)
                {
                    violation = node.Name + " is declared twice or out of ordinal order in the framework node table";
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

        private static string DescribeFrameworkNodes()
        {
            ScriptFrameworkNodeRule[] nodes = FrameworkNodes.Rules;
            int query = 0, campaign = 0, character = 0, presentation = 0, ui = 0, controlFlow = 0;
            int playerRead = 0, playerWrite = 0, deferred = 0, undecided = 0;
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
                if (nodes[i].Review == ScriptNodeReview.Undecided) undecided++;
                switch (rule.Status)
                {
                    case ScriptCoverageStatus.Open: open++; break;
                    case ScriptCoverageStatus.Partial: partial++; break;
                    case ScriptCoverageStatus.Enforced: enforced++; break;
                }
            }
            return "framework nodes=" + nodes.Length +
                " query=" + query +
                " campaign=" + campaign +
                " character=" + character +
                " presentation=" + presentation +
                " ui=" + ui +
                " control-flow=" + controlFlow +
                " local-player-read=" + playerRead +
                " local-player-write=" + playerWrite +
                " deferred=" + deferred +
                " undecided=" + undecided +
                " open=" + open +
                " partial=" + partial +
                " enforced=" + enforced;
        }
    }
}
