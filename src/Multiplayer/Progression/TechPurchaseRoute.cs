using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The buyer's side of technology.purchase:v1. A member who is online with
    /// sync enabled buys through here instead of the native BuyTech. The native
    /// CanBuyTech runs first and checks the buyer's own points. Then one request
    /// is sent with a fresh intent. Nothing is debited and nothing is unlocked
    /// locally. The accepting answer debits the buyer's own character once, and
    /// never below zero. A refusal, a failed send or a closed session changes
    /// nothing. The unlock itself arrives with the host's broadcast.
    /// </summary>
    internal static class TechPurchaseRoute
    {
        private static readonly TechPurchaseBuyerLedger ledger = new TechPurchaseBuyerLedger();
        private static HostCommandClientSender ledgerOwner;

        /// <summary>
        /// The member's purchase. Returns true only when a request was sent. The
        /// native caller gets false in both cases, because the points and the
        /// unlock change later, on the answer.
        /// </summary>
        internal static bool TryBuy(GameSave save, string technologyId)
        {
            if (save == null || string.IsNullOrEmpty(technologyId) || !save.CanBuyTech(technologyId))
                return false;

            HostCommandClientSender sender = HostCommandClientSender.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (sender == null || transport == null)
            {
                CoopMod.Logger.LogWarning("[TechPurchase] Purchase refused: the host command path is not open.");
                return false;
            }

            // A pending purchase belongs to one sender. A new session starts with none.
            if (!ReferenceEquals(ledgerOwner, sender))
            {
                ledger.Clear();
                ledgerOwner = sender;
            }

            if (ledger.IsPending(technologyId))
                return false;

            TechDefinition data = GameBalance.me?.GetDataOrNull<TechDefinition>(technologyId);
            TechnologyPrice price = data == null ? null : NativeTechPurchaseFacts.PriceOf(data);
            if (price == null ||
                !TechPurchaseCodec.TryEncodePayload(technologyId, price, out byte[] payload) ||
                !TechPurchaseCodec.TryDeriveTrigger(payload, out ActorOperationTriggerIdentity trigger))
                return false;

            byte[] intent = Guid.NewGuid().ToByteArray();
            if (!ledger.TryBegin(technologyId, intent, price))
                return false;

            if (!sender.TrySend(trigger, payload, intent, SteamP2PManager.HostCommandNowTicks(),
                    outcome => ApplyAnswer(save, technologyId, intent, outcome),
                    out byte[] message, out HostCommandClientFailure failure))
            {
                ledger.Cancel(technologyId);
                CoopMod.Logger.LogWarning("[TechPurchase] Purchase not sent: " + failure);
                return false;
            }

            transport.SendHostCommandRequestFromClient(sender.HostSteamId, message);
            return true;
        }

        private static void ApplyAnswer(GameSave save, string technologyId, byte[] intent, HostCommandOutcome outcome)
        {
            bool accepted = outcome != null &&
                outcome.Kind == HostCommandOutcomeKind.Completed &&
                outcome.Result != null &&
                outcome.Result.Disposition == HostCommandDisposition.Committed &&
                TechPurchaseCodec.TryReadAnswer(outcome.Result.GetCanonicalResult(), out byte code) &&
                code == TechPurchaseCodec.AcceptedCode;

            if (!ledger.TryComplete(technologyId, intent, accepted, out TechnologyPrice debit) || debit == null)
                return;

            // The buyer's game moved on before the answer: the technology stays
            // unlocked for the others and the buyer keeps its points.
            if (!ReferenceEquals(MainGame.me?.save, save))
                return;

            Item points = MainGame.me?.player?.data;
            if (points == null)
                return;

            for (int index = 0; index < debit.Count; index++)
            {
                TechnologyPriceEntry entry = debit[index];
                float balance = points.GetParam(entry.Key, 0f);
                points.SetParam(entry.Key, Math.Max(0f, balance - entry.Value));
            }
        }
    }

    /// <summary>
    /// Whether this member buys through the host command route: online, sync
    /// enabled and not the host. The host and offline play keep the native BuyTech.
    /// </summary>
    public partial class TechSync
    {
        internal bool RoutesMemberPurchases => !IsHost && IsSyncEnabled && IsOnline;
    }
}
