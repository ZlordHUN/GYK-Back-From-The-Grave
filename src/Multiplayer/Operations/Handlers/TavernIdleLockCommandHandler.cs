using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>The host's tavern idle-point locks and visitors, read and written on the host's save (note FG part 3).</summary>
    internal interface ITavernIdleLockBook
    {
        /// <summary>True when a tavern visitor with this unique id is present on the host.</summary>
        bool VisitorPresent(long visitorUniqueId);

        /// <summary>The locker of one idle point row, or false when the host holds no row with this number.</summary>
        bool TryGetLocker(int pointNumber, out long lockerUniqueId);

        /// <summary>Locks one idle point for a visitor and frees that visitor's other rows, as TryGetAvailablePoint does.</summary>
        void Lock(int pointNumber, long visitorUniqueId);
    }

    /// <summary>The host's graph manifest and tavern locks for tavern.idle-lock:v1 (note FG part 3).</summary>
    internal interface ITavernIdleLockHost
    {
        /// <summary>Reads the kind of one node of a named graph from the host's manifest.</summary>
        bool TryReadNodeKind(string graph, uint nodeIndex, out string kind);

        /// <summary>The host's tavern locks, or null when the host has no campaign loaded.</summary>
        ITavernIdleLockBook Book { get; }
    }

    /// <summary>
    /// The host's decision for tavern.idle-lock:v1 (note FG part 3). A guest's talk to a tavern visitor locks an idle point
    /// on the guest's copy. The host checks the actor, the session and the heads, then that the named graph holds a
    /// Flow_TavernEngineGetIdlePoint node, that the visitor is present, and that the point is free. The host locks the point
    /// once for the visitor. A point the visitor already holds answers Unchanged. A point another visitor holds answers
    /// Refused and changes nothing. Members get the result through the tavern snapshot.
    /// </summary>
    internal sealed class TavernIdleLockCommandHandler : IHostCommandHandler
    {
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<ITavernIdleLockHost> currentHost;

        public TavernIdleLockCommandHandler(Func<ActorOperationHeadLedger> currentHeads, Func<ITavernIdleLockHost> currentHost)
        {
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentHost = currentHost ?? throw new ArgumentNullException(nameof(currentHost));
        }

        public string HandlerToken => TavernIdleLockWire.Token;

        public int MaximumPayloadBytes => TavernIdleLockWire.PayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return TavernIdleLockWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !TavernIdleLockWire.TryDecodePayload(canonicalPayload, out string graph, out uint nodeIndex, out int pointNumber,
                    out long visitor, out ulong _))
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

            byte code = Decide(currentHost(), graph, nodeIndex, pointNumber, visitor, apply: true);
            return code == TavernIdleLockWire.RefusedCode ? Refuse(context) : Commit(context, code);
        }

        /// <summary>
        /// The host's decision after the actor, session and head checks. It checks the node kind, the visitor and the point,
        /// then locks the point once (when <paramref name="apply"/> is set). It returns <see cref="TavernIdleLockWire.AppliedCode"/>,
        /// <see cref="TavernIdleLockWire.UnchangedCode"/> or <see cref="TavernIdleLockWire.RefusedCode"/>. Refused and Unchanged
        /// write nothing.
        /// </summary>
        internal static byte Decide(ITavernIdleLockHost host, string graph, uint nodeIndex, int pointNumber, long visitor, bool apply)
        {
            if (host == null || host.Book == null)
                return TavernIdleLockWire.RefusedCode;

            if (!host.TryReadNodeKind(graph, nodeIndex, out string kind) ||
                !string.Equals(kind, TavernIdleLockWire.NodeName, StringComparison.Ordinal))
            {
                return TavernIdleLockWire.RefusedCode;
            }

            ITavernIdleLockBook book = host.Book;
            if (visitor <= 0L || !book.VisitorPresent(visitor) ||
                !book.TryGetLocker(pointNumber, out long locker))
            {
                return TavernIdleLockWire.RefusedCode;
            }

            if (locker == visitor)
                return TavernIdleLockWire.UnchangedCode;
            if (locker != -1L)
                return TavernIdleLockWire.RefusedCode;
            if (apply)
                book.Lock(pointNumber, visitor);
            return TavernIdleLockWire.AppliedCode;
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                TavernIdleLockWire.EncodeAnswer(code),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                TavernIdleLockWire.EncodeAnswer(TavernIdleLockWire.RefusedCode),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
