using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's decision for sermon.start:v1 (decision 78). The host decides
    /// only who may preach: one winner per church, one sermon per bishop week,
    /// from the host's own prayed_this_week. A winning start sets that flag, then
    /// advances the campaign head, then answers. An abandon gives the start back
    /// when the winner's hold is still open and the winner's sermon has not run:
    /// the host clears the flag and advances the head. A request that fails the
    /// actor, session or head checks gets no answer. A refused one changes nothing.
    /// </summary>
    internal sealed class SermonStartCommandHandler : IHostCommandHandler
    {
        private readonly Func<SermonStartBook> currentBook;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<ISermonStartHostFlag> currentFlag;
        private readonly Func<float> clockSeconds;
        private readonly Func<SceneStartBook> currentScenes;

        public SermonStartCommandHandler(
            Func<SermonStartBook> currentBook,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<ISermonStartHostFlag> currentFlag,
            Func<float> clockSeconds,
            Func<SceneStartBook> currentScenes)
        {
            this.currentBook = currentBook ?? throw new ArgumentNullException(nameof(currentBook));
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentFlag = currentFlag ?? throw new ArgumentNullException(nameof(currentFlag));
            this.clockSeconds = clockSeconds ?? throw new ArgumentNullException(nameof(clockSeconds));
            this.currentScenes = currentScenes ?? throw new ArgumentNullException(nameof(currentScenes));
        }

        public string HandlerToken => SermonStartWire.Token;

        public int MaximumPayloadBytes => SermonStartWire.MaximumPayloadBytes;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return SermonStartWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null ||
                !SermonStartWire.TryDecodePayload(canonicalPayload, out byte kind, out long altarId,
                    out byte[] nonce, out string zoneId, out string prayerCraftId) ||
                !SermonStartWire.TryDeriveOperationId(canonicalPayload, out ulong operationId) ||
                !SermonStartArbiter.TryCreateChurchKey((ulong)altarId, zoneId, out HostCommandResourceKey church))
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

            SermonStartBook book = currentBook();
            ISermonStartHostFlag flag = currentFlag();
            SceneStartBook scenes = currentScenes();
            if (book == null || flag == null || scenes == null || !flag.TryReadPrayedThisWeek(out bool weekSpent))
                return null;

            ulong actor = context.AuthenticatedActorSteamId;
            float now = clockSeconds();
            switch (kind)
            {
                case SermonStartWire.StartKind:
                    return ExecuteStart(context, heads, book, flag, scenes, actor, operationId, church,
                        prayerCraftId, nonce, weekSpent, now);
                case SermonStartWire.AbandonKind:
                    return ExecuteAbandon(context, heads, book, flag, scenes, actor, operationId, church, nonce, now);
                case SermonStartWire.BegunKind:
                    return ExecuteBegun(context, book, actor, operationId, church, now);
                default:
                    return null;
            }
        }

        private static ActorOperationTerminalResult ExecuteStart(ActorOperationContext context,
            ActorOperationHeadLedger heads, SermonStartBook book, ISermonStartHostFlag flag, SceneStartBook scenes,
            ulong actor, ulong operationId, HostCommandResourceKey church, string prayerCraftId, byte[] nonce,
            bool weekSpent, float now)
        {
            if (!book.WouldAccept(actor, context.SessionEpoch, operationId, church, weekSpent, now))
            {
                // A resend gets its recorded answer; a refused press records its refusal.
                byte refusal = book.Decide(actor, context.SessionEpoch, operationId, church,
                    prayerCraftId, weekSpent, now, out bool won);
                // A win here would have skipped its campaign advance and flag write, so it is never answered.
                if (won || refusal == SermonStartWire.AcceptedCode)
                    return null;
                return Reject(context, refusal);
            }

            // A win sets the host's own flag, then advances the campaign head, then records and answers.
            // A failed flag write changes nothing: no head moves and nothing is recorded. The starter's pray token is
            // checked first, so a win never leaves the flag and head moved without its token (decision 96, note CY).
            if (!scenes.WouldRegisterSermon(actor, nonce))
                return null;
            if (!flag.TryMarkPrayedThisWeek())
                return null;

            if (!heads.TryAdvance(context, ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision, out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
                return null;

            byte code = book.Decide(actor, context.SessionEpoch, operationId, church, prayerCraftId,
                weekSpent, now, out bool accepted);
            if (!accepted || code != SermonStartWire.AcceptedCode)
                return null;
            if (!scenes.TryRegisterSermon(actor, SceneStartBook.SermonScene, nonce))
                return null;

            return Committed(advancedCampaignRevision, unchangedCharacterRevision, SermonStartWire.AcceptedCode);
        }

        private static ActorOperationTerminalResult ExecuteAbandon(ActorOperationContext context,
            ActorOperationHeadLedger heads, SermonStartBook book, ISermonStartHostFlag flag, SceneStartBook scenes,
            ulong actor, ulong operationId, HostCommandResourceKey church, byte[] nonce, float now)
        {
            // Only the winner's own open hold, before its run is reported, can be given back.
            if (!book.WouldRestore(actor, context.SessionEpoch, operationId, church, now))
                return Reject(context, SermonStartWire.IgnoredCode);

            // The flag is cleared first. A failed clear changes nothing: the hold stays and no head moves.
            if (!flag.TryClearPrayedThisWeek())
                return null;

            if (!heads.TryAdvance(context, ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision, out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
                return null;

            if (!book.Restore(actor, context.SessionEpoch, operationId, church, now))
                return null;

            // The given-back sermon's pray token ends with it, so the starter's copy cannot write after the give-back (decision 96).
            scenes.ReleaseSermon(actor, SceneStartBook.SermonScene, nonce);

            return Committed(advancedCampaignRevision, unchangedCharacterRevision, SermonStartWire.RestoredCode);
        }

        private static ActorOperationTerminalResult ExecuteBegun(ActorOperationContext context,
            SermonStartBook book, ulong actor, ulong operationId, HostCommandResourceKey church, float now)
        {
            if (!book.MarkRan(actor, context.SessionEpoch, operationId, church, now))
                return Reject(context, SermonStartWire.IgnoredCode);

            // The run is noted and no state changes, so both heads stay as they were authorized.
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                SermonStartWire.EncodeAnswer(SermonStartWire.RecordedCode),
                out ActorOperationTerminalResult recorded)
                ? recorded
                : null;
        }

        private static ActorOperationTerminalResult Committed(ulong campaignRevision, ulong characterRevision, byte code)
        {
            return ActorOperationTerminalResult.TryCreateCommittedCampaignOnly(
                campaignRevision,
                characterRevision,
                SermonStartWire.EncodeAnswer(code),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Reject(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                SermonStartWire.EncodeAnswer(code),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
