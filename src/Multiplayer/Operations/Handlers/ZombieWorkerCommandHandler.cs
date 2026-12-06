using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for worker.zombie:v1 (notes FI, FL, FM). A member's completed zombie craft asks the host to
    /// create the worker once. The host checks the sender, the session, and the sender's admission and heads, then
    /// decides the creation with <see cref="ZombieWorkerAuthority"/>. A granted creation is committed; a refusal gets a
    /// deterministic rejection and changes nothing.
    /// </summary>
    internal sealed class ZombieWorkerCommandHandler : IHostCommandHandler
    {
        private readonly Func<ZombieWorkerBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<IZombieWorkerStations> currentStations;
        private readonly Func<float> clockSeconds;
        private readonly Action<byte[]> announce;

        /// <param name="announce">
        /// Receives one encoded notice (<see cref="ZombieWorkerWire.TryEncodeNotice"/>) after each applied creation, link or take,
        /// for the host to send to the members (notes FI, FL, FQ; slice f-zombie-z4a). Null sends nothing.
        /// </param>
        public ZombieWorkerCommandHandler(
            Func<ZombieWorkerBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<IZombieWorkerStations> currentStations,
            Func<float> clockSeconds,
            Action<byte[]> announce = null)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentStations = currentStations ?? throw new ArgumentNullException(nameof(currentStations));
            this.clockSeconds = clockSeconds ?? throw new ArgumentNullException(nameof(clockSeconds));
            this.announce = announce;
        }

        public string HandlerToken => ZombieWorkerWire.Token;

        public int MaximumPayloadBytes => ZombieWorkerWire.PayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return ZombieWorkerWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !ZombieWorkerWire.TryReadOperation(canonicalPayload, out byte operation))
                return null;

            return operation == ZombieWorkerWire.CreateOperation
                ? ExecuteCreate(context, canonicalPayload)
                : ExecuteLinkOrTake(context, operation, canonicalPayload);
        }

        /// <summary>
        /// Fail closed: the actor must be admitted in this epoch, hold heads, present the revisions the ledger holds, and the
        /// book must belong to this epoch. Returns the book, or null.
        /// </summary>
        private ZombieWorkerBook Admit(ActorOperationContext context)
        {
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

            ZombieWorkerBook book = currentBook();
            return book != null && book.SessionEpoch == context.SessionEpoch ? book : null;
        }

        private ActorOperationTerminalResult ExecuteCreate(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (!ZombieWorkerWire.TryDecodeCreatePayload(canonicalPayload, out byte _, out long station, out string script,
                    out ulong nonce))
            {
                return null;
            }

            ZombieWorkerBook book = Admit(context);
            if (book == null)
                return null;

            // The request's nonce and admitted actor bind the eventual native-flow callback to this one operation. The callback
            // can arrive before the handler returns in a test seam, so hold that result until the grant record is committed.
            bool operationReturned = false;
            bool announceGranted = false;
            bool noticeSent = false;
            ZombieWorkerCreated callbackCreated = default(ZombieWorkerCreated);
            void OnWorkerCreated(ZombieWorkerCreated completed)
            {
                if (completed.WorkerUniqueId <= 0L)
                    return;
                if (!operationReturned)
                {
                    callbackCreated = completed;
                    return;
                }
                if (!announceGranted || noticeSent || !ReferenceEquals(currentBook(), book) ||
                    book.SessionEpoch != context.SessionEpoch ||
                    !book.TryGetRecord(context.AuthenticatedActorSteamId, station, nonce, out byte code) ||
                    code != ZombieWorkerWire.GrantedCode)
                    return;

                noticeSent = true;
                Announce(book, ZombieWorkerWire.CreateOperation, station, completed.WorkerUniqueId,
                    completed.Placement);
            }

            // A replay is answered from its record and starts no flow or notice. The live station reports the worker later,
            // when the attached native graph finishes; a synchronous seam can still return one through created.
            bool granted = ZombieWorkerAuthority.TryCreate(book, currentStations(), context.AuthenticatedActorSteamId,
                station, script, nonce, clockSeconds(), out bool replay, out ZombieWorkerCreated created, OnWorkerCreated);
            operationReturned = true;
            announceGranted = granted && !replay;
            if (announceGranted)
                OnWorkerCreated(created.WorkerUniqueId > 0L ? created : callbackCreated);
            return granted ? Commit(context) : Refuse(context);
        }

        private ActorOperationTerminalResult ExecuteLinkOrTake(ActorOperationContext context, byte operation,
            byte[] canonicalPayload)
        {
            if (!ZombieWorkerWire.TryDecodeLinkOrTakePayload(canonicalPayload, out byte _, out long target, out long worker,
                    out ulong nonce))
            {
                return null;
            }

            ZombieWorkerBook book = Admit(context);
            if (book == null)
                return null;

            // A composition whose stations do not implement the link seams refuses every link and take.
            var links = currentStations() as IZombieWorkerLinkStations;
            ulong sender = context.AuthenticatedActorSteamId;
            // A resend of a granted request is answered from its record and applies nothing, so it sends no notice. An unlinked
            // removal has no target, so its key is the unlinked removal's key (the target key of zero, notes GD).
            long recordTarget = operation == ZombieWorkerWire.FlowRemoveOperation && target == ZombieWorkerWire.NoTarget
                ? ZombieWorkerAuthority.UnlinkedRemovalRecordKey
                : ZombieWorkerAuthority.LinkRecordKey(target);
            bool replay = book.TryGetRecord(sender, recordTarget, nonce, out byte _);
            if (!replay && book.IsWorkerRemovalUncertain(worker))
                return null;
            bool granted = links != null && Decide(book, links, operation, sender, target, worker, nonce);
            // A native removal may have partially changed the worker before throwing. An indeterminate result makes the
            // actor-operation gate retain a tombstone for this request; the session book also blocks replacement nonces.
            if (!granted && book.IsWorkerRemovalUncertain(worker))
                return null;
            if (granted && !replay && links.TryReadPlacement(worker, out ZombieWorkerPlacement placement))
                Announce(book, operation, target, worker, placement);
            return granted ? Commit(context) : Refuse(context);
        }

        private static bool Decide(ZombieWorkerBook book, IZombieWorkerLinkStations links, byte operation, ulong sender,
            long target, long worker, ulong nonce)
        {
            if (operation == ZombieWorkerWire.LinkOperation)
                return ZombieWorkerAuthority.TryLink(book, links, sender, target, worker, nonce);
            if (operation == ZombieWorkerWire.PorterTakeOperation)
                return ZombieWorkerAuthority.TryPorterTake(book, links, sender, target, worker, nonce);
            if (operation == ZombieWorkerWire.RemoveOperation)
                return ZombieWorkerAuthority.TryRemove(book, links, sender, target, worker, nonce);
            if (operation == ZombieWorkerWire.FlowRemoveOperation)
            {
                return target == ZombieWorkerWire.NoTarget
                    ? ZombieWorkerAuthority.TryRemoveUnlinked(book, links, sender, worker, nonce)
                    : ZombieWorkerAuthority.TryFlowRemove(book, links, sender, target, worker, nonce);
            }

            return ZombieWorkerAuthority.TryTake(book, links, sender, target, worker, nonce);
        }

        /// <summary>Sends the host's notice for one applied link or take to the members, once.</summary>
        private void Announce(ZombieWorkerBook book, byte operation, long target, long worker, ZombieWorkerPlacement placement)
        {
            if (announce == null || !book.TryNextNoticeSequence(out ulong sequence))
                return;
            if (!ZombieWorkerWire.TryEncodeNotice(operation, target, worker, book.SessionEpoch, sequence, placement,
                    out byte[] record))
                return;
            announce(record);
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                ZombieWorkerWire.EncodeAnswer(ZombieWorkerWire.GrantedCode),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                ZombieWorkerWire.EncodeAnswer(ZombieWorkerWire.RefusedCode),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
