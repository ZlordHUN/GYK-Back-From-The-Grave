using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What the host does right after a worker move it ran natively on its own copy (slice P2EH-S7): its own take, porter take,
    /// flow removal and link, and a dismantle (its own or a member's, which runs on the host). The move changed the worker on the
    /// host only, and members cannot read the host's worker state, so the host sends the one zombie notice (opcode 131, record
    /// version 2) that a member's request would have produced, and a worker that goes into stock ends its carrier record. The handler
    /// route (<c>ZombieWorkerCommandHandler</c>) announces its own moves and never comes here: its stock call reuses its
    /// lease and has no native entry.
    /// </summary>
    internal static class ZombieWorkerHostMoves
    {
        /// <summary>
        /// A host link captured at its prefix: the book of the session it began under, the bench and the worker in the host
        /// player's overhead slot. The native body reports only a boolean, so the postfix reads the bench again.
        /// </summary>
        internal sealed class LinkCapture
        {
            internal LinkCapture(ZombieWorkerBook book, WorldGameObject bench, long workerUniqueId)
            {
                Book = book;
                Bench = bench;
                WorkerUniqueId = workerUniqueId;
            }

            internal ZombieWorkerBook Book { get; }

            internal WorldGameObject Bench { get; }

            internal long WorkerUniqueId { get; }
        }

        /// <summary>
        /// Captures the host's own link before the native body runs. Null when this game is not hosting an online session, the
        /// session is not the host's current one, or the bench or the worker is not named.
        /// </summary>
        internal static LinkCapture BeginLink(WorldGameObject bench, long overheadWorkerUniqueId)
        {
            if (!IsOnlineHost() || bench == null || bench.unique_id <= 0L || overheadWorkerUniqueId <= 0L)
                return null;

            HostCommandComposition composition = HostCommandComposition.Current;
            ActorOperationSessionBinding session = SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession;
            if (composition == null || session == null || !composition.IsCurrentFor(session))
                return null;
            return new LinkCapture(composition.ZombieWorkers, bench, overheadWorkerUniqueId);
        }

        /// <summary>
        /// The host's own link finished. Only a true native result with the same bench still linking the same worker counts as
        /// an applied link; any other result changes nothing.
        /// </summary>
        internal static void AfterLink(LinkCapture capture, bool nativeResult)
        {
            if (capture == null || !nativeResult)
                return;

            try
            {
                WorldGameObject bench = capture.Bench;
                WorldGameObject linked = bench == null ? null : bench.linked_worker;
                if (bench == null || bench.is_removed || bench.unique_id <= 0L || linked == null || linked.worker == null ||
                    linked.worker.worker_unique_id != capture.WorkerUniqueId ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(bench.unique_id, false), bench))
                    return;

                AfterNativeMove(capture.Book, ZombieWorkerWire.LinkOperation, bench.unique_id, capture.WorkerUniqueId,
                    ZombieWorkerRemovalOutcome.Removed);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The host's link was not announced: " + ex.GetType().Name);
            }
        }

        /// <summary>
        /// Runs after one host-native worker move. The session it began under (<paramref name="capturedBook"/>) is checked against
        /// the host's current composition first; then the carrier effect is written, the placement is read, and the notice takes
        /// the next host sequence and goes to the members, in the order of the object-graph chain's announcement. A failure here
        /// is logged and never reaches the native call: no item is touched.
        /// </summary>
        internal static void AfterNativeMove(ZombieWorkerBook capturedBook, byte operation, long targetUniqueId,
            long workerUniqueId, ZombieWorkerRemovalOutcome outcome)
        {
            try
            {
                HostCommandComposition composition = HostCommandComposition.Current;
                ActorOperationSessionBinding session = SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession;
                bool sessionCurrent = capturedBook != null && composition != null &&
                    ReferenceEquals(composition.ZombieWorkers, capturedBook) && session != null &&
                    composition.IsCurrentFor(session);

                ZombieWorkerHostMoveDecision decision = ZombieWorkerHostMovePolicy.Decide(IsOnlineHost(), sessionCurrent,
                    ObserverReplayMarks.ReplayCausedNow(), operation, outcome, workerUniqueId, targetUniqueId);

                if (decision.Carrier == ZombieWorkerCarrierEffect.Retire)
                    capturedBook.RetireCarrier(workerUniqueId);

                if (!decision.Announce)
                    return;

                if (!ZombieWorkerLiveStations.Instance.TryReadPlacement(workerUniqueId, out ZombieWorkerPlacement placement) ||
                    !capturedBook.TryNextNoticeSequence(out ulong sequence) ||
                    !ZombieWorkerWire.TryEncodeNotice(operation, targetUniqueId, workerUniqueId, capturedBook.SessionEpoch,
                        sequence, placement, out byte[] record))
                    return;

                ZombieWorkerNoticeFanOut.Announce(record);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] The host's worker move was not announced: " + ex.GetType().Name);
            }
        }

        private static bool IsOnlineHost()
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled && online.IsHost;
        }
    }
}
