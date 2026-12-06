using System;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What the guest's sender did with one write (decision CS). Only <see cref="Sent"/> reached the host.</summary>
    internal enum SceneWriteSendOutcome : byte
    {
        /// <summary>The request went to the host through the transport.</summary>
        Sent = 1,
        /// <summary>The write waits in the queue of an open start that has no answer yet.</summary>
        Queued = 2,
        /// <summary>This is not a guest session (the host, or offline play). Nothing is sent.</summary>
        NotGuest = 3,
        /// <summary>No node is running on this guest's current-node context.</summary>
        NoNode = 4,
        /// <summary>The family's kind is not the kind of the running node.</summary>
        KindMismatch = 5,
        /// <summary>The node's literals cannot be read from the guest's own graph, or the graph has another kind there.</summary>
        NodeUnreadable = 6,
        /// <summary>No live or pending token covers this node's graph (decision CS: no token, no send).</summary>
        NoLiveToken = 7,
        /// <summary>More than one token's scene holds this graph in reach, so the write has no single owner. Nothing is sent.</summary>
        AmbiguousScene = 8,
        /// <summary>The open start's queue is at its bound. The write is counted as dropped.</summary>
        QueueFull = 9,
        /// <summary>The request could not be encoded or its trigger identity could not be derived.</summary>
        EncodeRefused = 10,
        /// <summary>The transport did not take the request (no client sender, or the send failed).</summary>
        TransportRefused = 11,
        /// <summary>A value the native write used differs from the literal the node index gives that parameter. Nothing is sent.</summary>
        WrittenValueMismatch = 12,
    }

    /// <summary>The guest's live facts for the sender. The game reads them; the tests model them.</summary>
    internal interface ISceneWriteGuestFacts
    {
        /// <summary>True on a guest's game in a session. False for the host, a single player game and offline play.</summary>
        bool IsGuestSession { get; }

        /// <summary>The graph is in the scene's shared-write reach (the same committed reach the host checks).</summary>
        bool GraphInScene(string scene, string graph);
    }

    /// <summary>Sends one prepared scene.write:v1 request. The game binds it to the client sender; the tests use the host's dispatcher.</summary>
    internal interface ISceneWriteTransport
    {
        /// <summary>
        /// Sends the request. <paramref name="onAnswer"/> gets the host's answer code and the canonical ID of an applied spawn (0
        /// otherwise), once, when one is readable.
        /// </summary>
        bool Send(ActorOperationTriggerIdentity trigger, byte[] payload, Action<byte, long> onAnswer);
    }

    /// <summary>
    /// Sends one phrase.write:v1 request for a phrase node that no scene.write token covers (note FK). The game binds it to
    /// the client sender; the tests model it.
    /// </summary>
    internal interface IPhraseWriteTransport
    {
        bool Send(byte node, bool remove, uint nodeIndex, string graph, string phrase);
    }

    /// <summary>
    /// The guest's sender for scene.write:v1 (decisions 90, 93 and CS). A family hook calls <see cref="Write"/> after its
    /// own native write has run, with the kind it writes and the target it touches. The sender takes the running node from
    /// the current-node context, the node's literal arguments from the guest's own node index, the scene from the one live
    /// token whose scene holds that graph in reach, and the next firing of that token. It sends nothing outside a guest
    /// session or without a token, and it never rolls back the local write. A pending open start holds the write in its queue.
    /// </summary>
    internal sealed class SceneWriteGuestSender
    {
        private readonly SceneWriteNodeContext context;
        private readonly SceneWriteGuestTokens tokens;
        private readonly ISceneWriteNodeIndex nodeIndex;
        private readonly ISceneWriteGuestFacts facts;
        private readonly ISceneWriteTransport transport;
        private readonly SceneWriteAnswerLog log;
        private readonly IPhraseWriteTransport phrases;
        private readonly Func<bool> replayCaused;

        public SceneWriteGuestSender(SceneWriteNodeContext context, SceneWriteGuestTokens tokens, ISceneWriteNodeIndex nodeIndex,
            ISceneWriteGuestFacts facts, ISceneWriteTransport transport, SceneWriteAnswerLog log)
            : this(context, tokens, nodeIndex, facts, transport, log, null, null)
        {
        }

        /// <summary>
        /// The phrase lane (note FK). With no phrase transport or no replay check, the sender takes no phrase fallback: a missing
        /// replay check fails closed, so a phrase node with no token sends nothing.
        /// </summary>
        public SceneWriteGuestSender(SceneWriteNodeContext context, SceneWriteGuestTokens tokens, ISceneWriteNodeIndex nodeIndex,
            ISceneWriteGuestFacts facts, ISceneWriteTransport transport, SceneWriteAnswerLog log,
            IPhraseWriteTransport phraseTransport, Func<bool> replayCausedNow)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            this.tokens = tokens ?? throw new ArgumentNullException(nameof(tokens));
            this.nodeIndex = nodeIndex ?? throw new ArgumentNullException(nameof(nodeIndex));
            this.facts = facts ?? throw new ArgumentNullException(nameof(facts));
            this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
            this.phrases = phraseTransport;
            this.replayCaused = replayCausedNow;
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>
        /// True when the running node is covered by exactly one live token, so <see cref="Write(string, long, SceneWriteLiteral[])"/>
        /// takes it. Nothing is sent. A caller keeps its member path for every other case (no token, no node, or an ambiguous scene).
        /// </summary>
        public bool CoversNode()
        {
            if (facts == null || !facts.IsGuestSession || !context.HasCurrent)
                return false;
            string graph = context.Current.Graph;
            SceneWriteGuestToken owner = null;
            int owners = 0;
            foreach (SceneWriteGuestToken candidate in tokens.Snapshot())
            {
                if (facts.GraphInScene(candidate.Scene, graph))
                {
                    owner = candidate;
                    owners++;
                }
            }

            return owners == 1 && ObjectGraphAllows(owner, context.Current.Graph, context.Current.NodeIndex, context.Current.Kind);
        }

        /// <summary>
        /// An object-graph token (decision 116, note GG) covers only its reviewed nodes. A node outside them (the creation chain, a
        /// drop, any other kind) is not sent under it, so it keeps its native path. Every other token is unchanged.
        /// </summary>
        private static bool ObjectGraphAllows(SceneWriteGuestToken owner, string graph, uint nodeIndex, string kind)
        {
            return owner == null || !SceneObjectGraphs.IsObjectKey(owner.Scene) ||
                SceneObjectGraphs.NodeReviewed(graph, nodeIndex, kind);
        }

        /// <summary>
        /// True when <see cref="Write(string, long, SceneWriteLiteral[], Action{byte, long})"/> would take this write now: the same
        /// checks as the write, up to the transmit, with nothing sent. A capture asks it before the native call (note DC).
        /// </summary>
        public bool WouldTake(string kind, long targetId, SceneWriteLiteral[] written)
        {
            if (facts == null || !facts.IsGuestSession || !context.HasCurrent || targetId <= 0L)
                return false;
            SceneWriteNodeFrame frame = context.Current;
            if (!string.Equals(frame.Kind, kind, StringComparison.Ordinal))
                return false;
            if (!nodeIndex.TryReadNode(frame.Graph, frame.NodeIndex, out string nodeKind, out SceneWriteLiteral[] nodeLiterals) ||
                !string.Equals(nodeKind, kind, StringComparison.Ordinal))
                return false;
            if (!ComposeLiterals(nodeLiterals, written, out _, out _))
                return false;
            SceneWriteGuestToken owner = null;
            int owners = 0;
            foreach (SceneWriteGuestToken candidate in tokens.Snapshot())
            {
                if (facts.GraphInScene(candidate.Scene, frame.Graph))
                {
                    owner = candidate;
                    owners++;
                }
            }

            return owners == 1 && ObjectGraphAllows(owner, frame.Graph, frame.NodeIndex, kind);
        }

        /// <summary>
        /// One write of the running node, with no computed value. <paramref name="kind"/> must be the running node's kind, and
        /// the target is 0 when the write names none. Nothing here changes the local game.
        /// </summary>
        public SceneWriteSendOutcome Write(string kind, long targetId)
        {
            return Write(kind, targetId, null);
        }

        /// <summary>
        /// One write of the running node. <paramref name="written"/> are the values the native write used, by parameter name. A
        /// name the node index lists as a literal must carry that literal's value; any other name is sent as a computed value
        /// that the host's applier validates. Nothing here changes the local game.
        /// </summary>
        public SceneWriteSendOutcome Write(string kind, long targetId, SceneWriteLiteral[] written)
        {
            return Write(kind, targetId, written, null);
        }

        /// <summary>
        /// One write of the running node, as <see cref="Write(string, long, SceneWriteLiteral[])"/>, with an answer callback. The
        /// callback gets the host's answer code and the canonical ID of an applied spawn (0 otherwise), when the answer is readable.
        /// A write the sender does not take never calls it.
        /// </summary>
        public SceneWriteSendOutcome Write(string kind, long targetId, SceneWriteLiteral[] written, Action<byte, long> onAnswer)
        {
            // A negative target is refused after the same checks as before (not a guest, no node, another kind).
            return WriteTargets(kind, targetId == 0L ? null : new[] { targetId }, written, onAnswer);
        }

        /// <summary>
        /// One write of the running node that names a bounded list of objects for one firing (note d-cov5b2). The list is sent as one
        /// request, so the host applies it whole or refuses it whole. A null or empty list names none. Nothing here changes the local game.
        /// </summary>
        public SceneWriteSendOutcome WriteTargets(string kind, long[] targetIds, SceneWriteLiteral[] written, Action<byte, long> onAnswer)
        {
            if (facts == null || !facts.IsGuestSession)
                return SceneWriteSendOutcome.NotGuest;
            if (!context.HasCurrent)
                return SceneWriteSendOutcome.NoNode;
            SceneWriteNodeFrame frame = context.Current;
            if (!string.Equals(frame.Kind, kind, StringComparison.Ordinal))
                return SceneWriteSendOutcome.KindMismatch;
            if (targetIds != null && targetIds.Length == 0)
                targetIds = null;
            if (!SceneWriteWire.TargetsAreCanonical(targetIds))
                return SceneWriteSendOutcome.EncodeRefused;
            if (!nodeIndex.TryReadNode(frame.Graph, frame.NodeIndex, out string nodeKind, out SceneWriteLiteral[] nodeLiterals) ||
                !string.Equals(nodeKind, kind, StringComparison.Ordinal))
                return SceneWriteSendOutcome.NodeUnreadable;
            if (!ComposeLiterals(nodeLiterals, written, out SceneWriteLiteral[] literals, out SceneWriteSendOutcome refusal))
                return refusal;

            SceneWriteGuestToken token = null;
            int owners = 0;
            foreach (SceneWriteGuestToken candidate in tokens.Snapshot())
            {
                if (facts.GraphInScene(candidate.Scene, frame.Graph))
                {
                    token = candidate;
                    owners++;
                }
            }

            if (owners == 0)
                return PhraseFallback(kind, frame, literals);
            if (owners > 1)
                return SceneWriteSendOutcome.AmbiguousScene;
            if (!ObjectGraphAllows(token, frame.Graph, frame.NodeIndex, kind))
                return SceneWriteSendOutcome.NoLiveToken;

            var request = new SceneWriteRequest
            {
                Token = token.Nonce,
                Scene = token.Scene,
                Graph = frame.Graph,
                NodeIndex = frame.NodeIndex,
                Kind = kind,
                Literals = literals,
                TargetIds = targetIds,
                Firing = token.NextFiring(),
                OnAnswer = onAnswer,
            };
            if (!token.IsOpen)
                return token.Queue.TryEnqueue(request) ? SceneWriteSendOutcome.Queued : SceneWriteSendOutcome.QueueFull;
            return Transmit(request);
        }

        /// <summary>
        /// The request's literals: the node index's literals, plus each written name the index does not list, sorted by name.
        /// A written name the index lists must carry the same value. False with the reason when the list cannot be sent.
        /// </summary>
        /// <summary>
        /// The phrase lane (note FK). A phrase node that no live token covers sends its request to the host, once, as
        /// phrase.write:v1. Only a guest's real node run sends: a replayed run (note FD) sends nothing, and so does a run with no
        /// phrase transport. Every other kind keeps the NoLiveToken refusal.
        /// </summary>
        private SceneWriteSendOutcome PhraseFallback(string kind, SceneWriteNodeFrame frame, SceneWriteLiteral[] literals)
        {
            byte node = PhraseNodeOf(kind);
            if (node == 0 || phrases == null || replayCaused == null || replayCaused())
                return SceneWriteSendOutcome.NoLiveToken;

            string phraseName = PhraseWriteWire.PhraseLiteralName(node);
            string phrase = null;
            bool remove = false;
            foreach (SceneWriteLiteral literal in literals ?? new SceneWriteLiteral[0])
            {
                if (literal == null)
                    continue;
                if (literal.Name == phraseName)
                    phrase = literal.Value;
                else if (node == PhraseWriteWire.AddBlacklistNode && literal.Name == "remove")
                    remove = literal.Value == "true";
            }

            if (string.IsNullOrEmpty(phrase))
                return SceneWriteSendOutcome.NoLiveToken;
            return phrases.Send(node, remove, frame.NodeIndex, frame.Graph, phrase)
                ? SceneWriteSendOutcome.Sent
                : SceneWriteSendOutcome.TransportRefused;
        }

        /// <summary>The phrase.write:v1 node kind byte of a flow node kind, or 0 for a kind the phrase lane does not carry.</summary>
        internal static byte PhraseNodeOf(string kind)
        {
            if (string.Equals(kind, SceneWriteFamilyAppliers.UnlockPhraseKind, StringComparison.Ordinal))
                return PhraseWriteWire.UnlockPhraseNode;
            if (string.Equals(kind, SceneWriteFamilyAppliers.AddPhraseToBlacklistKind, StringComparison.Ordinal))
                return PhraseWriteWire.AddBlacklistNode;
            if (string.Equals(kind, SceneWriteFamilyAppliers.BlackListPhraseKind, StringComparison.Ordinal))
                return PhraseWriteWire.BlackListNode;
            return 0;
        }

        private static bool ComposeLiterals(SceneWriteLiteral[] nodeLiterals, SceneWriteLiteral[] written,
            out SceneWriteLiteral[] literals, out SceneWriteSendOutcome refusal)
        {
            literals = null;
            refusal = SceneWriteSendOutcome.EncodeRefused;
            var list = new System.Collections.Generic.List<SceneWriteLiteral>(nodeLiterals ?? new SceneWriteLiteral[0]);
            foreach (SceneWriteLiteral value in written ?? new SceneWriteLiteral[0])
            {
                if (value == null || value.Value == null)
                    return false;
                SceneWriteLiteral listed = null;
                foreach (SceneWriteLiteral literal in list)
                {
                    if (literal.Name == value.Name)
                        listed = literal;
                }

                if (listed == null)
                {
                    list.Add(value);
                }
                else if (listed.Value != value.Value)
                {
                    refusal = SceneWriteSendOutcome.WrittenValueMismatch;
                    return false;
                }
            }

            list.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));
            literals = list.ToArray();
            if (!SceneWriteWire.LiteralsAreCanonical(literals))
                return false;
            return true;
        }

        /// <summary>
        /// The host answered an open start. Accepted: the queued writes are sent in order. Refused: they are dropped, and one
        /// line says how many. A start that is not pending, or whose nonce does not match, changes nothing.
        /// </summary>
        public void ResolveOpenStart(string scene, byte[] nonce, bool accepted)
        {
            int dropped = 0;
            if (tokens.TryGet(scene, out SceneWriteGuestToken pending))
                dropped = pending.Queue.Dropped;
            if (!tokens.TryResolveOpenStart(scene, nonce, accepted, out SceneWriteRequest[] toSend, out int discarded))
                return;
            if (!accepted)
            {
                log.NoteDropped(scene, discarded + dropped, "the host refused the open start");
                return;
            }

            foreach (SceneWriteRequest request in toSend)
                Transmit(request);
            log.NoteDropped(scene, dropped, "the queue was full");
        }

        private SceneWriteSendOutcome Transmit(SceneWriteRequest request)
        {
            if (!SceneWriteWire.TryEncodePayload(request, out byte[] payload) ||
                !SceneWriteWire.TryDeriveRequestDigest(payload, out byte[] digest) ||
                !ActorOperationTriggerIdentity.TryCreate(SceneWriteWire.Token, digest, out ActorOperationTriggerIdentity trigger,
                    out ActorOperationFailure _))
                return SceneWriteSendOutcome.EncodeRefused;

            string scene = request.Scene;
            string graph = request.Graph;
            uint node = request.NodeIndex;
            string kind = request.Kind;
            Action<byte, long> onAnswer = request.OnAnswer;
            bool taken = transport.Send(trigger, payload, (code, spawnedId) =>
            {
                log.Note(code, scene, graph, node, kind);
                onAnswer?.Invoke(code, spawnedId);
            });
            return taken ? SceneWriteSendOutcome.Sent : SceneWriteSendOutcome.TransportRefused;
        }
    }
}
