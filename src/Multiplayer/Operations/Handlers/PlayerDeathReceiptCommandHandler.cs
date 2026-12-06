using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The death notice the host relays after it records a death. Production
    /// sends one line to the other admitted players, with the victim's name and
    /// the words that the player died. It never names the victim as a recipient
    /// and never carries a penalty number.
    /// </summary>
    internal interface IPlayerDeathNotice
    {
        void Announce(ulong victimSteamId, ulong[] recipients);
    }

    /// <summary>
    /// The host's live notice seam. The default announces nothing, so a host
    /// without the lobby lane still records deaths.
    /// </summary>
    internal static class PlayerDeathNoticeSeams
    {
        public static readonly IPlayerDeathNotice Unavailable = new NoNotice();

        private static IPlayerDeathNotice installed = Unavailable;

        public static IPlayerDeathNotice Current => installed;

        public static void Install(IPlayerDeathNotice notice)
        {
            installed = notice ?? Unavailable;
        }

        private sealed class NoNotice : IPlayerDeathNotice
        {
            public void Announce(ulong victimSteamId, ulong[] recipients)
            {
            }
        }
    }

    /// <summary>What the host decided about one death receipt.</summary>
    internal enum PlayerDeathReceiptVerdict : byte
    {
        /// <summary>The checks failed (actor, session, head, or foreign victim). No answer is sent.</summary>
        NoAnswer = 0,
        Applied = 1,
        Duplicate = 2,
        Refused = 3
    }

    /// <summary>
    /// The host's decision for death.penalty-receipt:v1 (owner decision 82, and
    /// the D10 default). The host records the victim's death in its in-process
    /// ledger. It writes nothing to the victim: the penalty and the health are
    /// the victim's own. A first record relays the death notice to the other
    /// admitted players. A duplicate relays nothing. The penalty is never
    /// gated on this answer, so the victim does not wait for it.
    /// </summary>
    internal sealed class PlayerDeathReceiptCommandHandler : IHostCommandHandler
    {
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<PlayerDeathLedger> currentLedger;
        private readonly Func<IPlayerDeathNotice> currentNotice;

        public PlayerDeathReceiptCommandHandler(
            Func<ActorOperationHeadLedger> currentHeads,
            Func<PlayerDeathLedger> currentLedger,
            Func<IPlayerDeathNotice> currentNotice)
        {
            this.currentHeads = currentHeads ?? throw new ArgumentNullException(nameof(currentHeads));
            this.currentLedger = currentLedger ?? throw new ArgumentNullException(nameof(currentLedger));
            this.currentNotice = currentNotice ?? throw new ArgumentNullException(nameof(currentNotice));
        }

        public string HandlerToken => PlayerDeathReceiptWire.Token;

        public int MaximumPayloadBytes => PlayerDeathReceiptWire.PayloadBytes;

        /// <summary>No intent: the death's nonce is its identity, so no action ID is needed.</summary>
        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Forbidden;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            return PlayerDeathReceiptWire.TryDeriveTriggerIdentity(canonicalPayload, out expected);
        }

        public ActorOperationTerminalResult Execute(ActorOperationContext context, byte[] canonicalPayload)
        {
            if (context == null || !PlayerDeathReceiptWire.TryDecodePayload(canonicalPayload, out PlayerDeathReceipt receipt))
                return null;

            PlayerDeathReceiptVerdict verdict = Judge(
                currentHeads(),
                currentLedger(),
                currentNotice(),
                context.AuthenticatedActorSteamId,
                context.SessionEpoch,
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                receipt);
            switch (verdict)
            {
                case PlayerDeathReceiptVerdict.Applied:
                    return Commit(context, PlayerDeathReceiptWire.AppliedCode);
                case PlayerDeathReceiptVerdict.Duplicate:
                    return Commit(context, PlayerDeathReceiptWire.DuplicateCode);
                case PlayerDeathReceiptVerdict.Refused:
                    return Refuse(context);
                default:
                    return null;
            }
        }

        /// <summary>
        /// The host's own death: the same record and the same notice, made in
        /// process without a frame. The receipt must name the local host, and the
        /// host must be admitted in the current session.
        /// </summary>
        internal static PlayerDeathReceiptVerdict RecordLocal(
            ActorOperationHeadLedger heads,
            PlayerDeathLedger ledger,
            IPlayerDeathNotice notice,
            ulong hostSteamId,
            PlayerDeathReceipt receipt)
        {
            if (heads == null || receipt == null || hostSteamId == 0UL || receipt.VictimSteamId != hostSteamId)
                return PlayerDeathReceiptVerdict.NoAnswer;
            if (!heads.TryGetHeads(receipt.VictimSteamId, out ulong campaign, out ulong character))
                return PlayerDeathReceiptVerdict.NoAnswer;
            return Judge(heads, ledger, notice, receipt.VictimSteamId, heads.CurrentSessionEpoch,
                campaign, character, receipt);
        }

        /// <summary>
        /// The decision itself, without any game or transport type. It fails
        /// closed: an unadmitted actor, another session, a stale head or a
        /// receipt that names another player gets no answer and changes nothing.
        /// </summary>
        internal static PlayerDeathReceiptVerdict Judge(
            ActorOperationHeadLedger heads,
            PlayerDeathLedger ledger,
            IPlayerDeathNotice notice,
            ulong authenticatedActorSteamId,
            ulong sessionEpoch,
            ulong expectedCampaignRevision,
            ulong expectedCharacterRevision,
            PlayerDeathReceipt receipt)
        {
            if (heads == null || ledger == null || receipt == null || !PlayerDeathReceiptWire.IsWellFormed(receipt))
                return PlayerDeathReceiptVerdict.NoAnswer;
            if (heads.CurrentSessionEpoch != sessionEpoch || !heads.IsAdmittedActor(authenticatedActorSteamId))
                return PlayerDeathReceiptVerdict.NoAnswer;
            if (!heads.TryGetHeads(authenticatedActorSteamId, out ulong campaignRevision, out ulong characterRevision) ||
                campaignRevision != expectedCampaignRevision || characterRevision != expectedCharacterRevision)
                return PlayerDeathReceiptVerdict.NoAnswer;
            if (receipt.VictimSteamId != authenticatedActorSteamId)
                return PlayerDeathReceiptVerdict.NoAnswer;

            PlayerDeathLedgerVerdict recorded = ledger.Record(
                true,
                authenticatedActorSteamId,
                sessionEpoch,
                sessionEpoch,
                receipt.VictimSteamId,
                (int)receipt.DeathNumber,
                receipt.Nonce);
            switch (recorded)
            {
                case PlayerDeathLedgerVerdict.Applied:
                    Announce(heads, notice, receipt.VictimSteamId);
                    return PlayerDeathReceiptVerdict.Applied;
                case PlayerDeathLedgerVerdict.Duplicate:
                    return PlayerDeathReceiptVerdict.Duplicate;
                default:
                    return PlayerDeathReceiptVerdict.Refused;
            }
        }

        private static void Announce(ActorOperationHeadLedger heads, IPlayerDeathNotice notice, ulong victimSteamId)
        {
            var recipients = new List<ulong>();
            foreach (ulong actor in heads.GetAdmittedActors())
            {
                if (actor != victimSteamId)
                    recipients.Add(actor);
            }

            if (recipients.Count == 0 || notice == null)
                return;
            notice.Announce(victimSteamId, recipients.ToArray());
        }

        private static ActorOperationTerminalResult Commit(ActorOperationContext context, byte code)
        {
            return ActorOperationTerminalResult.TryCreateCommittedNoMutation(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                PlayerDeathReceiptWire.EncodeAnswer(code),
                out ActorOperationTerminalResult committed)
                ? committed
                : null;
        }

        private static ActorOperationTerminalResult Refuse(ActorOperationContext context)
        {
            return ActorOperationTerminalResult.TryCreateDeterministicRejection(
                context.ExpectedCampaignRevision,
                context.ExpectedCharacterRevision,
                PlayerDeathReceiptWire.EncodeAnswer(PlayerDeathReceiptWire.RefusedCode),
                out ActorOperationTerminalResult refused)
                ? refused
                : null;
        }
    }
}
