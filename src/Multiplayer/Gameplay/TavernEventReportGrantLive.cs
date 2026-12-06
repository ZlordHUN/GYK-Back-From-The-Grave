using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Host delivery for the personal portion of a guest-funded native tavern event report.</summary>
    internal static class TavernEventReportGrantHost
    {
        private const long RetryIntervalTicks = 2L * 10000000L;
        private static ulong pumpEpoch;
        private static long pumpAgainAt;

        internal static bool StoreAndSend(TavernEventReportGraphClaim claim, uint revision, float amount,
            WorkstationHolder holder, ulong characterRevision)
        {
            HostCommandComposition host = HostCommandComposition.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (claim == null || revision == 0U || host == null || transport == null ||
                claim.Epoch != host.TavernSettlements.SessionEpoch || claim.ActorSteamId == SteamIdCharacterResolver.LocalSteamId ||
                !host.Heads.IsAdmittedActor(claim.ActorSteamId) ||
                !SteamIdCharacterResolver.TryResolveWorkstationHolder(claim.ActorSteamId, out WorkstationHolder currentHolder) ||
                currentHolder != holder || holder.ActorSteamId != claim.ActorSteamId ||
                !host.Heads.TryGetHeads(claim.ActorSteamId, out ulong _, out ulong currentCharacterRevision) ||
                currentCharacterRevision != characterRevision)
                return false;

            var grant = new TavernEventReportGrantWire.Grant(claim.Epoch, claim.ActorSteamId, characterRevision,
                claim.StationUniqueId, claim.TargetUniqueId, claim.OperationId, revision, claim.EventId, amount);
            if (!host.TavernSettlements.TryStoreEventReportGrant(grant, holder, characterRevision))
                return false;
            return Send(grant, transport);
        }

        internal static void PumpPending()
        {
            HostCommandComposition host = HostCommandComposition.Current;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (host == null || transport == null)
                return;

            TavernSettlementBook book = host.TavernSettlements;
            ulong epoch = book.SessionEpoch;
            long now = SteamP2PManager.HostCommandNowTicks();
            if (pumpEpoch != epoch)
            {
                pumpEpoch = epoch;
                pumpAgainAt = 0L;
            }
            if (now < pumpAgainAt)
                return;
            pumpAgainAt = now + RetryIntervalTicks;

            book.PumpPendingEventReportGrants(epoch,
                (grant, expectedHolder, expectedCharacterRevision) => grant != null &&
                    host.Heads.IsAdmittedActor(grant.ActorSteamId) &&
                    SteamIdCharacterResolver.TryResolveWorkstationHolder(grant.ActorSteamId, out WorkstationHolder currentHolder) &&
                    currentHolder == expectedHolder &&
                    host.Heads.TryGetHeads(grant.ActorSteamId, out ulong _, out ulong currentCharacterRevision) &&
                    currentCharacterRevision == expectedCharacterRevision &&
                    grant.CharacterRevision == expectedCharacterRevision,
                grant => Send(grant, transport));
        }

        private static bool Send(TavernEventReportGrantWire.Grant grant, SteamP2PManager transport)
        {
            if (grant == null || transport == null ||
                !TavernEventReportGrantWire.TryEncode(grant, out byte[] record) ||
                !HostCommandMessageCodec.TryEncodeTavernEventReportGrant(record, out byte[] message))
                return false;
            return transport.SendHostCommandTavernReportGrant(grant.ActorSteamId, message);
        }
    }

    /// <summary>Member acceptance for one reliable report notice from its current host.</summary>
    internal static class TavernEventReportGrantReceiver
    {
        private static readonly TavernEventReportGrantGate gate = new TavernEventReportGrantGate();

        internal static bool TryAccept(ulong senderSteamId, byte[] record)
        {
            HostCommandClientSender sender = HostCommandClientSender.Current;
            if (sender == null || sender.IsClosed || senderSteamId == 0UL ||
                MainGame.me == null || MainGame.me.save == null || MainGame.me.player == null ||
                GameBalance.me == null ||
                !HostCommandHeadsStoreMatches(sender, out ulong epoch, out ulong actorSteamId,
                    out ulong characterRevision))
                return false;

            bool senderIsHost = senderSteamId == sender.HostSteamId;
            if (gate.TryAccept(senderIsHost, epoch, actorSteamId, characterRevision, record, Apply,
                    out TavernEventReportGrantWire.Grant accepted))
                return SendAcknowledgement(sender, accepted);
            if (gate.IsApplied(senderIsHost, epoch, actorSteamId, characterRevision, record,
                    out TavernEventReportGrantWire.Grant duplicate))
                return SendAcknowledgement(sender, duplicate);
            return false;
        }

        private static bool HostCommandHeadsStoreMatches(HostCommandClientSender sender,
            out ulong epoch, out ulong actorSteamId, out ulong characterRevision)
        {
            epoch = 0UL;
            actorSteamId = 0UL;
            characterRevision = 0UL;
            HostCommandHeadsStore heads = HostCommandHeadsStore.Current;
            if (heads == null || heads.IsReleased || heads.HostSteamId != sender.HostSteamId ||
                heads.LocalActorSteamId != sender.ActorSteamId || heads.SessionEpoch != sender.SessionEpoch ||
                !heads.TryGetHeads(out ulong _, out ulong _, out characterRevision) || characterRevision == 0UL)
                return false;
            epoch = heads.SessionEpoch;
            actorSteamId = heads.LocalActorSteamId;
            return true;
        }

        private static bool Apply(TavernEventReportGrantWire.Grant grant)
        {
            TavernEventDefinition tavernEvent = GameBalance.me.GetData<TavernEventDefinition>(grant.EventId);
            if (tavernEvent == null || tavernEvent.id != grant.EventId ||
                !TavernEventReportPolicy.TryGetCraftId(grant.EventId, out string _))
                return false;

            if (!TavernSettlementLive.TryCreditReport(tavernEvent, grant.Amount,
                    out float sum, out bool doubled))
                return false;
            try
            {
                Patches.TavernSettlementPatches.ShowHostGraphReportToMember(
                    grant.TargetUniqueId, grant.Revision, tavernEvent, sum, doubled);
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[TavernSettlement] Personal event credit was applied; " +
                    "the report window could not be shown: " + exception.GetType().Name);
            }
            return true;
        }

        private static bool SendAcknowledgement(HostCommandClientSender sender,
            TavernEventReportGrantWire.Grant grant)
        {
            if (sender == null || grant == null || grant.Epoch != sender.SessionEpoch ||
                grant.ActorSteamId != sender.ActorSteamId)
                return false;
            var acknowledgement = new TavernEventReportGrantWire.Acknowledgement(grant.Epoch,
                grant.ActorSteamId, grant.CharacterRevision, grant.StationUniqueId, grant.TargetUniqueId, grant.OperationId,
                grant.Revision, grant.EventId);
            return TavernEventReportGrantWire.TryEncodeAcknowledgement(acknowledgement, out byte[] record) &&
                HostCommandMessageCodec.TryEncodeTavernEventReportGrantAcknowledgement(record, out byte[] message) &&
                SteamP2PManager.Instance != null &&
                SteamP2PManager.Instance.SendHostCommandTavernReportGrantAcknowledgement(sender.HostSteamId, message);
        }
    }
}
