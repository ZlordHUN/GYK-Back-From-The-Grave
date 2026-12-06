using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Worker-mutation admission shared by the host's typed save and the local host freeze of a save round.
    /// Kept in its own partial so the real boundary can run in a portable composition harness.
    /// </summary>
    internal static partial class HostCheckpointProduction
    {
        internal delegate bool HostCheckpointServiceResolver(out HostCheckpointService service,
            out string refusal);

        /// <summary>
        /// The shared host-save path: claim the exact session's worker book, resolve its bound service, and
        /// release the claim for every service answer. RunPlainSave and the portable composition tests both
        /// enter here, so a missing admission cannot be hidden by a test-only wrapper.
        /// </summary>
        internal static TypedHostSaveAnswer RunPlainSaveThroughWorkerCheckpoint(
            ActorOperationSessionBinding session, HostCheckpointServiceResolver resolveService,
            out bool admitted, out string refusal)
            => RunPlainSaveThroughWorkerCheckpoint(session, resolveService, Guid.Empty,
                out admitted, out refusal);

        /// <summary>
        /// As above; a non-empty <paramref name="newCampaignId"/> saves the running game as that
        /// separate new campaign instead of continuing the running one.
        /// </summary>
        internal static TypedHostSaveAnswer RunPlainSaveThroughWorkerCheckpoint(
            ActorOperationSessionBinding session, HostCheckpointServiceResolver resolveService,
            Guid newCampaignId, out bool admitted, out string refusal)
        {
            admitted = TryBeginWorkerCheckpoint(session,
                out ZombieWorkerBook.CheckpointLease workerCheckpoint, out refusal);
            if (!admitted) return TypedHostSaveAnswer.NotSaved(refusal);
            try
            {
                if (resolveService == null || !resolveService(out HostCheckpointService service,
                        out refusal) || service == null)
                    return TypedHostSaveAnswer.NotSaved(string.IsNullOrEmpty(refusal)
                        ? "the checkpoint service is unavailable" : refusal);
                return newCampaignId == Guid.Empty ? service.RunForPlainSave()
                    : service.RunForPlainSaveAsNewCampaign(newCampaignId);
            }
            finally { workerCheckpoint?.Dispose(); }
        }

        internal static bool TryBeginWorkerCheckpoint(ActorOperationSessionBinding session,
            out ZombieWorkerBook.CheckpointLease lease, out string refusal)
        {
            lease = null;
            refusal = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled)
                return true;

            HostCommandComposition composition = HostCommandComposition.Current;
            if (session == null || composition == null || !composition.IsCurrentFor(session))
            {
                refusal = "the active worker session gate is unavailable";
                return false;
            }
            if (session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId)
            {
                refusal = "the active worker session is not hosted by this actor";
                return false;
            }
            if (!composition.ZombieWorkers.TryBeginCheckpoint(out lease))
            {
                refusal = "a zombie worker removal is in progress or its outcome is uncertain";
                return false;
            }
            return true;
        }

        internal static bool HasCurrentWorkerCheckpointLease(ActorOperationSessionBinding session)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled)
                return true;
            HostCommandComposition composition = HostCommandComposition.Current;
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId == session.HostSteamId && composition != null &&
                composition.IsCurrentFor(session) && composition.ZombieWorkers.CheckpointLeaseActive;
        }
    }
}
