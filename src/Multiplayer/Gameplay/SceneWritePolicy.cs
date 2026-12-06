using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's live facts about one scene.write:v1 request (decisions 87, 90 and CS). The host reads them, so the
    /// policy stays pure and testable with modeled parties of two to four.
    /// </summary>
    internal sealed class SceneWriteFacts
    {
        /// <summary>The sender is an admitted member of this session (checked before this policy runs).</summary>
        public bool SenderAdmitted;
        /// <summary>The request's session generation is the host's current generation.</summary>
        public bool SessionCurrent;
        /// <summary>The sender holds the live copy of the scene under the request's token (the press nonce it was approved with).</summary>
        public bool TokenLive;
        /// <summary>The graph is in the scene's generated reach.</summary>
        public bool GraphInReach;
        /// <summary>The host's loaded graph has a node at the request's index.</summary>
        public bool NodeFound;
        /// <summary>The request's node kind, and the kind the host's graph gives that node.</summary>
        public string RequestKind;
        public string NodeKind;
        /// <summary>The request's literal arguments, and the arguments the host's graph gives that node.</summary>
        public SceneWriteLiteral[] RequestLiterals;
        public SceneWriteLiteral[] NodeLiterals;
        /// <summary>The request's target object ID; 0 when the request names none.</summary>
        public long RequestTargetId;
        /// <summary>
        /// The number of objects the request names (the target list). 0 means the request names no list, and the single
        /// <see cref="RequestTargetId"/> alone decides, as before.
        /// </summary>
        public int TargetCount;
        /// <summary>The request names one object more than once (ignored when none is named).</summary>
        public bool DuplicateTargets;
        /// <summary>The kind's applier takes a list of targets, so a request may name more than one object.</summary>
        public bool MultiTargetKind;
        /// <summary>The named target exists on the host (ignored when none is named). Every named object, for a list.</summary>
        public bool TargetFound;
        /// <summary>The named target is within the runner's reach (ignored when none is named).</summary>
        public bool TargetInReach;
        /// <summary>The named target is a player character's object, the host's own or a guest's (ignored when none is named).</summary>
        public bool TargetPersonal;
        /// <summary>
        /// The GD point the request names by tag, or null when it names none. A GD point is named by its tag, not by an object ID.
        /// </summary>
        public string GDPointTag;
        /// <summary>The named GD point resolves on the host to one point (ignored when none is named).</summary>
        public bool GDPointFound;
        /// <summary>The named GD point is within the runner's reach (ignored when none is named).</summary>
        public bool GDPointInReach;
        /// <summary>
        /// The write creates an object at a point the request names by its coordinates (a spawn). True when it names one.
        /// </summary>
        public bool SpawnPointNamed;
        /// <summary>The named spawn point is within the runner's reach (ignored when none is named).</summary>
        public bool SpawnPointInReach;
        /// <summary>This token already recorded this node and firing.</summary>
        public bool WriteRecorded;
        /// <summary>This token is at its bound of recorded writes.</summary>
        public bool TokenAtBound;
        /// <summary>An applier is registered for the node's kind.</summary>
        public bool ApplierRegistered;
        /// <summary>
        /// The names the node's applier reads from the request (its computed parameters, a port fed by a connection). A request
        /// literal under one of these names is allowed when the node index does not list it. Null or empty when none.
        /// </summary>
        public string[] ComputedNames;
        /// <summary>
        /// The token is an object-graph token (decision 116, note GG) and the node is not one of its reviewed nodes: the graph, the
        /// kind or the creation chain is not allowed under it.
        /// </summary>
        public bool ObjectGraphNodeRefused;
        /// <summary>
        /// The token is an object-graph token and the request does not name exactly its one object: another object is refused.
        /// </summary>
        public bool ObjectGraphTargetRefused;
    }

    /// <summary>
    /// The host's decision for scene.write:v1 (decisions 87, 90 and CS). Checks run in this order, and the first failure
    /// answers: the sender and the session (no answer for an unadmitted sender, Stale otherwise), the live token for the
    /// scene, the graph's reach, the node (its existence, its kind, then its literal arguments), the target when one is
    /// named (its existence, then its reach), one write per token, node and firing, the token's bound, and then the
    /// applier. A player character's object is refused as a missing target. <see cref="SceneWriteWire.AppliedCode"/> from
    /// <see cref="Decide"/> means the write may be applied.
    /// A literal the node index lists must be sent with the same value. A literal the index does not list is refused,
    /// unless the applier names it as a computed parameter (its value is then validated by the applier).
    /// </summary>
    internal static class SceneWritePolicy
    {
        /// <summary>
        /// Returns the answer code, or <c>null</c> when no answer is sent (an unadmitted sender). A returned
        /// <see cref="SceneWriteWire.AppliedCode"/> is not yet an answer: the host applies the write and then answers it.
        /// </summary>
        public static byte? Decide(SceneWriteFacts facts)
        {
            if (facts == null || !facts.SenderAdmitted)
                return null;
            if (!facts.SessionCurrent)
                return SceneWriteWire.SessionStaleCode;
            if (!facts.TokenLive)
                return SceneWriteWire.NoTokenCode;
            if (!facts.GraphInReach)
                return SceneWriteWire.GraphOutOfReachCode;
            if (!facts.NodeFound)
                return SceneWriteWire.NodeMissingCode;
            if (!string.Equals(facts.RequestKind, facts.NodeKind, StringComparison.Ordinal))
                return SceneWriteWire.KindMismatchCode;
            if (!LiteralsMatch(facts.RequestLiterals, facts.NodeLiterals, facts.ComputedNames))
                return SceneWriteWire.LiteralMismatchCode;
            // An object-graph token writes only its reviewed nodes, and only its own object (decision 116, note GG).
            if (facts.ObjectGraphNodeRefused)
                return SceneWriteWire.NodeMissingCode;
            if (facts.ObjectGraphTargetRefused)
                return SceneWriteWire.TargetMissingCode;
            // A list of more than one object is only for a kind whose applier takes one (note d-cov5b2). Every other kind refuses it.
            int named = facts.TargetCount > 0 ? facts.TargetCount : (facts.RequestTargetId != 0L ? 1 : 0);
            if (named > 1 && !facts.MultiTargetKind)
                return SceneWriteWire.ApplierRefusedCode;
            if (named > 0)
            {
                if (!facts.TargetFound)
                    return SceneWriteWire.TargetMissingCode;
                // A player character's state is personal (note CS). It is refused as a missing target: no write names it.
                if (facts.TargetPersonal)
                    return SceneWriteWire.TargetMissingCode;
                // A list names each object once: a repeated object is refused whole, before any reach or apply check.
                if (facts.DuplicateTargets)
                    return SceneWriteWire.DuplicateTargetCode;
                if (!facts.TargetInReach)
                    return SceneWriteWire.TargetOutOfReachCode;
            }

            // A GD point named by its tag is checked the same way: it must resolve to one point, and be within reach.
            if (facts.GDPointTag != null)
            {
                if (!facts.GDPointFound)
                    return SceneWriteWire.TargetMissingCode;
                if (!facts.GDPointInReach)
                    return SceneWriteWire.TargetOutOfReachCode;
            }

            // A spawn point is checked as a GD point is: it must be within the runner's reach (a point carries no zone).
            if (facts.SpawnPointNamed && !facts.SpawnPointInReach)
                return SceneWriteWire.TargetOutOfReachCode;

            if (facts.WriteRecorded)
                return SceneWriteWire.DuplicateWriteCode;
            if (facts.TokenAtBound)
                return SceneWriteWire.TokenBoundCode;
            if (!facts.ApplierRegistered)
                return SceneWriteWire.NotCoveredCode;
            return SceneWriteWire.AppliedCode;
        }

        /// <summary>
        /// Reads the named node from the node index, and only when the graph is in the scene's reach. A graph outside the reach
        /// is never asked of the index: no read, so no graph is loaded and nothing is logged. The answer for it is
        /// <see cref="SceneWriteWire.GraphOutOfReachCode"/> from <see cref="Decide"/>. False when no node is read.
        /// </summary>
        public static bool ReadNode(bool graphInReach, ISceneWriteNodeIndex index, string graph, uint nodeIndex,
            out string kind, out SceneWriteLiteral[] literals)
        {
            kind = null;
            literals = null;
            if (!graphInReach || index == null)
                return false;
            return index.TryReadNode(graph, nodeIndex, out kind, out literals);
        }

        /// <summary>
        /// True when the two literal lists hold the same names with the same values, each name once on either side. Order
        /// does not matter. An absent list is empty.
        /// </summary>
        public static bool SameLiterals(SceneWriteLiteral[] requested, SceneWriteLiteral[] node)
        {
            return LiteralsMatch(requested, node, null);
        }

        /// <summary>
        /// True when every literal the node lists is sent once with the same value, and every other requested literal is one of
        /// the computed names. A computed name is one the node does not list, so the request is its only source. Order does not
        /// matter. An absent list is empty.
        /// </summary>
        public static bool LiteralsMatch(SceneWriteLiteral[] requested, SceneWriteLiteral[] node, string[] computedNames)
        {
            requested = requested ?? new SceneWriteLiteral[0];
            node = node ?? new SceneWriteLiteral[0];
            foreach (SceneWriteLiteral literal in node)
            {
                if (literal == null || !HasLiteral(requested, literal))
                    return false;
            }

            foreach (SceneWriteLiteral literal in requested)
            {
                if (literal == null)
                    return false;
                if (HasName(node, literal.Name))
                {
                    if (!HasLiteral(node, literal))
                        return false;
                }
                else if (!IsComputed(computedNames, literal.Name))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsComputed(string[] computedNames, string name)
        {
            if (computedNames == null)
                return false;
            foreach (string computed in computedNames)
            {
                if (string.Equals(computed, name, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool HasName(SceneWriteLiteral[] list, string name)
        {
            foreach (SceneWriteLiteral literal in list)
            {
                if (literal != null && literal.Name == name)
                    return true;
            }

            return false;
        }

        private static bool HasLiteral(SceneWriteLiteral[] list, SceneWriteLiteral wanted)
        {
            int matches = 0;
            foreach (SceneWriteLiteral literal in list)
            {
                if (literal != null && literal.Name == wanted.Name)
                {
                    if (literal.Value != wanted.Value)
                        return false;
                    matches++;
                }
            }

            return matches == 1;
        }
    }
}
