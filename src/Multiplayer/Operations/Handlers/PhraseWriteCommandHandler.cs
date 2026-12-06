using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>The host's campaign lists for the phrase lane, read and written on the host's save (note FK).</summary>
    internal interface IPhraseWriteCampaign
    {
        bool IsUnlocked(string phrase);

        bool IsBlacklisted(string phrase);

        void UnlockPhrase(string phrase);

        void AddPhraseToBlackList(string phrase);

        void RemovePhraseFromBlackList(string phrase);
    }

    /// <summary>The host's graph manifest and campaign lists for the phrase lane (note FK).</summary>
    internal interface IPhraseWriteHost
    {
        /// <summary>Reads one node of a named graph from the host's manifest, as the scene-write appliers do.</summary>
        bool TryReadNode(string graph, uint nodeIndex, out string kind, out SceneWriteLiteral[] literals);

        IPhraseWriteCampaign Campaign { get; }
    }

    /// <summary>
    /// The host's decision for phrase.write:v1 (note FK). A guest's run of a phrase node with no scene token asks the
    /// host to apply the campaign part once. The host checks the actor, the session and the heads, then that the named
    /// graph holds a node of the named kind, and that a static phrase literal of that node is the requested phrase. A
    /// state the host already holds (a phrase already unlocked, an id already blacklisted, an absent removal) answers
    /// Unchanged and changes nothing. A request that fails the actor, session or head checks gets no answer.
    /// </summary>
    internal sealed class PhraseWriteCommandHandler : IHostCommandHandler
    {
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<IPhraseWriteHost> currentHost;

        public PhraseWriteCommandHandler(Func<ActorOperationHeadLedger> currentHeads, Func<IPhraseWriteHost> currentHost)
        {
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentHost = currentHost ?? throw new ArgumentNullException(nameof(currentHost));
        }

        public string HandlerToken => PhraseWriteWire.Token;

        public int MaximumPayloadBytes => PhraseWriteWire.PayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return PhraseWriteWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !PhraseWriteWire.TryDecodePayload(canonicalPayload, out byte node, out bool remove, out uint nodeIndex,
                    out string graph, out string phrase, out ulong _))
            {
                return null;
            }

            // Fail closed: the actor must be admitted in this epoch, hold heads, and present the revisions the ledger holds.
            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.IsAdmittedActor(context.AuthenticatedActorSteamId) ||
                !heads.TryGetHeads(context.AuthenticatedActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
            {
                return null;
            }

            byte code = Decide(currentHost(), node, remove, nodeIndex, graph, phrase, apply: true);
            return code == PhraseWriteWire.RefusedCode ? Refuse(context) : Commit(context, code);
        }

        /// <summary>
        /// The host's decision after the actor, session and head checks. It reads the named node from the host's manifest and
        /// checks its kind and static literals, then applies the campaign change once (when <paramref name="apply"/> is set).
        /// It returns <see cref="PhraseWriteWire.AppliedCode"/>, <see cref="PhraseWriteWire.UnchangedCode"/> or
        /// <see cref="PhraseWriteWire.RefusedCode"/>. Refused and Unchanged write nothing.
        /// </summary>
        internal static byte Decide(IPhraseWriteHost host, byte node, bool remove, uint nodeIndex, string graph, string phrase,
            bool apply)
        {
            if (host == null || host.Campaign == null)
                return PhraseWriteWire.RefusedCode;

            if (!host.TryReadNode(graph, nodeIndex, out string kind, out SceneWriteLiteral[] literals) ||
                !string.Equals(kind, PhraseWriteWire.NodeName(node), StringComparison.Ordinal) ||
                !LiteralsAgree(literals, node, phrase, remove))
            {
                return PhraseWriteWire.RefusedCode;
            }

            IPhraseWriteCampaign campaign = host.Campaign;
            if (node == PhraseWriteWire.UnlockPhraseNode)
            {
                if (campaign.IsUnlocked(phrase))
                    return PhraseWriteWire.UnchangedCode;
                if (apply)
                    campaign.UnlockPhrase(phrase);
                return PhraseWriteWire.AppliedCode;
            }

            if (remove)
            {
                if (!campaign.IsBlacklisted(phrase))
                    return PhraseWriteWire.UnchangedCode;
                if (apply)
                    campaign.RemovePhraseFromBlackList(phrase);
                return PhraseWriteWire.AppliedCode;
            }

            if (campaign.IsBlacklisted(phrase))
                return PhraseWriteWire.UnchangedCode;
            if (apply)
                campaign.AddPhraseToBlackList(phrase);
            return PhraseWriteWire.AppliedCode;
        }

        /// <summary>
        /// True when every static literal the node lists for the phrase input (and for the removal flag) carries the requested
        /// value. A phrase input the node does not list as a literal is wired, and the guest's value stands for it.
        /// </summary>
        internal static bool LiteralsAgree(SceneWriteLiteral[] literals, byte node, string phrase, bool remove)
        {
            if (literals == null)
                return true;
            string phraseName = PhraseWriteWire.PhraseLiteralName(node);
            foreach (SceneWriteLiteral literal in literals)
            {
                if (literal == null)
                    continue;
                if (literal.Name == phraseName && literal.Value != phrase)
                    return false;
                if (node == PhraseWriteWire.AddBlacklistNode && literal.Name == "remove" &&
                    literal.Value != (remove ? "true" : "false"))
                    return false;
            }

            return true;
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                PhraseWriteWire.EncodeAnswer(code),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                PhraseWriteWire.EncodeAnswer(PhraseWriteWire.RefusedCode),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
