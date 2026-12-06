using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The member's hold of a worker's removal to stock (notes FU, GD; decision 111). A guest's own removal, from
    /// CraftComponent.StartRemovalCraft or a Flow_RemoveZombieWorkerToStock node, is decided by the host: the member sends one
    /// worker.zombie:v1 Remove and runs nothing locally. The request names the workbench that links the worker, or no target
    /// (0) for a worker that no bench links (flow nodes only). The craft start of StartRemovalCraft stays local (the craft
    /// lane's). The host's own call and a replayed native call run under the current session's worker lease.
    /// </summary>
    internal static class ZombieWorkerRemovalHold
    {
        [ThreadStatic] private static NativeStockMutationCall activeNativeEntry;
        [ThreadStatic] private static NativeStockPermit pendingNativePermit;
        [ThreadStatic] private static bool nativeStockCallActive;

        internal sealed class NativeStockMutationCall
        {
            private readonly ZombieWorkerBook.WorkerMutationLease lease;
            private readonly ZombieWorkerBook book;
            private bool completed;
            private bool nativeCallSeen;
            private ZombieWorkerRemovalOutcome nativeOutcome;
            internal readonly WorldGameObject WorkerObject;
            internal readonly WorldGameObject TargetObject;
            internal readonly string PointTag;
            internal readonly long WorkerUniqueId;
            internal readonly long TargetUniqueId;
            internal readonly bool CompleteAtNativeStockReturn;
            internal readonly byte Operation;

            internal NativeStockMutationCall(ZombieWorkerBook.WorkerMutationLease mutation, WorldGameObject worker,
                WorldGameObject target, string pointTag, long workerId, long targetId, bool completeAtStockReturn,
                ZombieWorkerBook sessionBook, byte operation)
            {
                lease = mutation;
                book = sessionBook;
                Operation = operation;
                WorkerObject = worker;
                TargetObject = target;
                PointTag = pointTag ?? string.Empty;
                WorkerUniqueId = workerId;
                TargetUniqueId = targetId;
                CompleteAtNativeStockReturn = completeAtStockReturn;
            }

            internal void RecordNativeOutcome(ZombieWorkerRemovalOutcome outcome)
            {
                nativeCallSeen = true;
                nativeOutcome = outcome;
            }

            internal void CompleteFromNativeEntry(bool interrupted)
            {
                if (completed) return;
                completed = true;
                if (ReferenceEquals(activeNativeEntry, this)) activeNativeEntry = null;
                ZombieWorkerRemovalOutcome outcome = interrupted
                    ? ZombieWorkerRemovalOutcome.Interrupted
                    : nativeCallSeen ? nativeOutcome : ZombieWorkerRemovalOutcome.Refused;
                lease?.Complete(outcome);
                // The native move is over and the lease is released. The host announces it once and ends the worker's carrier
                // record (it is in stock now), under the book this call began with.
                ZombieWorkerHostMoves.AfterNativeMove(book, Operation, TargetUniqueId, WorkerUniqueId, outcome);
            }
        }

        internal sealed class NativeStockPatchCall
        {
            private readonly NativeStockPermit permit;
            private bool completed;
            internal bool ReusedExistingLease => permit?.ReusedExistingLease ?? false;
            internal NativeStockPatchCall(NativeStockPermit consumed) { permit = consumed; }
            internal void Complete(ZombieWorkerRemovalOutcome outcome)
            {
                if (completed) return;
                completed = true;
                nativeStockCallActive = false;
                NativeStockMutationCall entry = permit?.Entry;
                entry?.RecordNativeOutcome(outcome);
                if (entry != null && entry.CompleteAtNativeStockReturn)
                    entry.CompleteFromNativeEntry(false);
            }
        }

        internal sealed class NativeStockPermit
        {
            internal WorldGameObject Worker;
            internal WorldGameObject Target;
            internal string PointTag;
            internal NativeStockMutationCall Entry;
            internal bool ReusedExistingLease;
        }

        /// <summary>True when a guest's removal is held here (the rule of ZombieWorkerRemovalRoutePolicy).</summary>
        internal static bool IsHeld()
        {
            return ZombieWorkerRemovalRoutePolicy.Decide(SceneWriteLive.IsGuestRun(), ObserverReplayMarks.ReplayCausedNow()) ==
                ZombieWorkerRemovalRoute.Request;
        }

        /// <summary>
        /// Acquires the session worker book at the native call body's entry, before it can write overhead or mine state.
        /// The exact native stock call must then consume a one-use permit from its transpiled callsite.
        /// </summary>
        internal static bool TryBeginNativeStockMutation(WorldGameObject worker, string gdPointTag,
            out NativeStockMutationCall call)
        {
            call = null;
            if (worker == null)
                return true;
            WorldGameObject target = worker.linked_workbench;
            if (target != null && target.linked_worker != worker)
                return false;
            return TryBeginNativeStockMutation(target, worker, ZombieWorkerWire.FlowRemoveOperation,
                gdPointTag, out call);
        }

        internal static bool TryBeginNativeStockTake(WorldGameObject target, WorldGameObject worker,
            byte operation, out NativeStockMutationCall call)
            => TryBeginNativeStockMutation(target, worker, operation, string.Empty, out call);

        private static bool TryBeginNativeStockMutation(WorldGameObject target, WorldGameObject worker,
            byte operation, string gdPointTag, out NativeStockMutationCall call)
        {
            call = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost)
                return true;
            // These native bodies treat an empty take/flow input as a no-op. There is no worker state to lease.
            if (worker == null)
                return true;
            if (activeNativeEntry != null || nativeStockCallActive || pendingNativePermit != null)
                return false;

            Worker workerData = worker.worker;
            long workerId = workerData == null ? 0L : workerData.worker_unique_id;
            if (workerId <= 0L)
                return false;

            HostCommandComposition composition = HostCommandComposition.Current;
            ActorOperationSessionBinding session = SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession;
            if (composition == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId || !composition.IsCurrentFor(session))
                return false;

            Worker registered = ZombieWorkerLinkTakeHold.RegistryWorker(workerId);
            if (!ReferenceEquals(registered, workerData) || !ReferenceEquals(workerData.worker_wgo, worker) ||
                worker.is_removed || !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker))
                return false;

            long targetId = target == null ? ZombieWorkerWire.NoTarget : target.unique_id;
            if (target != null)
            {
                if (targetId <= 0L || target.is_removed ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(target.unique_id, false), target))
                    return false;
            }
            else if (operation != ZombieWorkerWire.FlowRemoveOperation)
                return false;
            if (operation != ZombieWorkerWire.FlowRemoveOperation &&
                (target == null || !ReferenceEquals(target.linked_worker, worker)))
                return false;

            string pointTag = string.IsNullOrEmpty(gdPointTag) ? "default_destroy_point" : gdPointTag;
            GDPoint stockPoint = WorldMap.GetGDPointByGDTag(pointTag, false, true);
            if (stockPoint == null || stockPoint.transform == null)
                return false;

            ZombieWorkerBook book = composition.ZombieWorkers;
            if (book.IsWorkerRemovalUncertain(workerId) ||
                target != null && book.HasUnresolvedWorkerRemovalForTarget(targetId, target))
                return false;

            if (!book.TryBeginWorkerMutation(composition.LocalActorSteamId, targetId, workerId,
                    operation, target, out ZombieWorkerBook.WorkerMutationLease mutation))
                return false;

            call = new NativeStockMutationCall(mutation, worker, target, gdPointTag, workerId, targetId,
                operation == ZombieWorkerWire.FlowRemoveOperation, book, operation);
            activeNativeEntry = call;
            return true;
        }

        /// <summary>Arms a single exact native stock call for its callsite shim.</summary>
        internal static bool TryIssueNativeStockPermit(WorldGameObject worker, string gdPointTag)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost)
                return true;
            if (worker == null || activeNativeEntry == null || nativeStockCallActive || pendingNativePermit != null ||
                !ReferenceEquals(activeNativeEntry.WorkerObject, worker) ||
                !string.Equals(activeNativeEntry.PointTag, gdPointTag ?? string.Empty, StringComparison.Ordinal))
                return false;

            pendingNativePermit = new NativeStockPermit
            {
                Worker = worker,
                Target = activeNativeEntry.TargetObject,
                PointTag = gdPointTag ?? string.Empty,
                Entry = activeNativeEntry
            };
            return true;
        }

        /// <summary>Reuses an exact active direct-command/station lease around its one native call.</summary>
        internal static bool TryIssueExistingWorkerStockPermit(WorldGameObject worker, string gdPointTag)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost)
                return true;
            if (worker == null || activeNativeEntry != null || nativeStockCallActive || pendingNativePermit != null)
                return false;

            HostCommandComposition composition = HostCommandComposition.Current;
            ActorOperationSessionBinding session = SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession;
            Worker workerData = worker.worker;
            long workerId = workerData == null ? 0L : workerData.worker_unique_id;
            WorldGameObject target = worker.linked_workbench;
            long targetId = target == null ? ZombieWorkerWire.NoTarget : target.unique_id;
            if (composition == null || session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId || !composition.IsCurrentFor(session) || workerId <= 0L ||
                !ReferenceEquals(ZombieWorkerLinkTakeHold.RegistryWorker(workerId), workerData) ||
                !ReferenceEquals(workerData.worker_wgo, worker) || worker.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker) ||
                target != null && (target.is_removed ||
                    !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(targetId, false), target)) ||
                !composition.ZombieWorkers.HasActiveWorkerMutationForTarget(targetId, workerId, target))
                return false;

            pendingNativePermit = new NativeStockPermit
            {
                Worker = worker,
                Target = target,
                PointTag = gdPointTag ?? string.Empty,
                ReusedExistingLease = true
            };
            return true;
        }

        internal static bool TryConsumeNativeStockPermit(WorldGameObject worker, string gdPointTag,
            out NativeStockPatchCall call)
        {
            call = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost)
                return true;
            NativeStockPermit permit = pendingNativePermit;
            if (permit == null || nativeStockCallActive || !ReferenceEquals(permit.Worker, worker) ||
                !string.Equals(permit.PointTag, gdPointTag ?? string.Empty, StringComparison.Ordinal))
                return false;

            if (!PermitStillOwnsCurrentMutation(permit))
            {
                pendingNativePermit = null;
                return false;
            }

            pendingNativePermit = null;
            nativeStockCallActive = true;
            call = new NativeStockPatchCall(permit);
            return true;
        }

        private static bool PermitStillOwnsCurrentMutation(NativeStockPermit permit)
        {
            if (permit == null || permit.Worker == null || permit.Worker.worker == null)
                return false;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            HostCommandComposition composition = HostCommandComposition.Current;
            Worker workerData = permit.Worker.worker;
            long workerId = workerData.worker_unique_id;
            long targetId = permit.Target == null ? ZombieWorkerWire.NoTarget : permit.Target.unique_id;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost || workerId <= 0L ||
                session == null || session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId || composition == null ||
                !composition.IsCurrentFor(session) ||
                !ReferenceEquals(ZombieWorkerLinkTakeHold.RegistryWorker(workerId), workerData) ||
                !ReferenceEquals(workerData.worker_wgo, permit.Worker) || permit.Worker.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(permit.Worker.unique_id, false), permit.Worker))
                return false;

            if (permit.Target != null && (permit.Target.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(targetId, false), permit.Target) ||
                !ReferenceEquals(permit.Target.linked_worker, permit.Worker)))
                return false;

            if (permit.Entry != null)
                return ReferenceEquals(activeNativeEntry, permit.Entry) &&
                    permit.Entry.WorkerUniqueId == workerId && permit.Entry.TargetUniqueId == targetId;

            return composition.ZombieWorkers.HasActiveWorkerMutationForTarget(targetId, workerId, permit.Target);
        }

        internal static void ClearUnusedNativeStockPermit(WorldGameObject worker, string gdPointTag)
        {
            NativeStockPermit permit = pendingNativePermit;
            if (permit != null && ReferenceEquals(permit.Worker, worker) &&
                string.Equals(permit.PointTag, gdPointTag ?? string.Empty, StringComparison.Ordinal))
                pendingNativePermit = null;
        }

        internal static void CompleteFlowEntryAtNativeStockBoundary()
        {
            NativeStockMutationCall entry = activeNativeEntry;
            if (entry != null && entry.CompleteAtNativeStockReturn && !nativeStockCallActive)
                entry.CompleteFromNativeEntry(false);
        }

        internal static bool IsOnlineHostWorkerSession
        {
            get
            {
                OnlineCoopManager online = OnlineCoopManager.Instance;
                return online != null && online.IsHost && online.IsOnlineCoopEnabled;
            }
        }

        /// <summary>True when the current host book has an active or interrupted removal for this exact station object.</summary>
        internal static bool HasUnresolvedRemovalForStation(WorldGameObject station)
        {
            if (station == null) return false;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || !online.IsHost)
                return false;

            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            HostCommandComposition composition = HostCommandComposition.Current;
            if (station.unique_id <= 0L || station.is_removed || transport == null || session == null ||
                session.Role != ActorOperationSessionRole.Host || session.LocalActorSteamId != session.HostSteamId ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(station.unique_id, false), station) ||
                composition == null || !composition.IsCurrentFor(session))
                return true;

            return composition.ZombieWorkers.HasUnresolvedWorkerRemovalForTarget(station.unique_id, station);
        }

        /// <summary>
        /// The held craft removal of the worker that the bench links: one request to the host. True when the request was sent. The
        /// caller runs nothing locally either way, so a failed send leaves the worker where it is.
        /// </summary>
        internal static bool TrySendRemoval(WorldGameObject bench)
        {
            WorldGameObject worker = bench == null ? null : bench.linked_worker;
            if (worker == null || worker.worker == null)
                return false;

            return SendRemoval(ZombieWorkerWire.RemoveOperation, bench.unique_id, worker.worker.worker_unique_id);
        }

        /// <summary>
        /// The flow-node entry (Flow_RemoveZombieWorkerToStock, the native WorldMap.RemoveZombieWorkerToStock). True when the
        /// call is held, so the native removal must not run; the flow then continues out. The request names the worker's
        /// workbench when that bench links the worker, and no target otherwise (notes GD). The host decides either way.
        /// </summary>
        internal static bool TryHoldFlowRemoval(WorldGameObject worker)
        {
            if (worker == null)
                return false;
            if (ZombieWorkerRemovalRoutePolicy.Decide(SceneWriteLive.IsGuestRun(), ObserverReplayMarks.ReplayCausedNow()) !=
                ZombieWorkerRemovalRoute.Request)
                return false;

            WorldGameObject bench = worker.linked_workbench;
            long target = bench != null && bench.linked_worker == worker ? bench.unique_id : ZombieWorkerWire.NoTarget;
            long workerId = worker.worker == null ? 0L : worker.worker.worker_unique_id;
            SendRemoval(ZombieWorkerWire.FlowRemoveOperation, target, workerId);
            return true;
        }

        /// <summary>Sends one removal request (operation 5 or 6). False when it is not sendable or the send fails; nothing runs locally either way.</summary>
        private static bool SendRemoval(byte operation, long targetId, long workerId)
        {
            if (!ZombieWorkerLinkTakeHoldPolicy.RemovalRequestIsSendable(targetId, workerId))
                return false;

            ulong nonce = ZombieWorkerSend.NewNonce();
            if (!ZombieWorkerSend.TrySendLinkOrTake(operation, targetId, workerId, nonce,
                    code => OnAnswer(workerId, code), out string reason))
            {
                CoopMod.Logger.LogWarning("[ZombieWorker] Removal of worker " + workerId + " was not sent: " + reason);
                return false;
            }

            return true;
        }

        private static void OnAnswer(long workerId, byte code)
        {
            if (code != ZombieWorkerWire.GrantedCode)
                CoopMod.Logger.LogWarning("[ZombieWorker] The host did not grant the removal of worker " + workerId + ": code " + code);
        }
    }

    /// <summary>
    /// The worker and recipe-drop boundary for CraftComponent.StartRemovalCraft. Its prefix prepares stock removal before
    /// native recipe mutation, and the transpiler routes the worker drop, recipe-needs drop and stock removal through these
    /// shims. A receipt-owned invocation suppresses only the duplicate native recipe-needs drop. Guest-held calls request
    /// host authority and run no local stock mutation.
    /// </summary>
    internal static class ZombieWorkerRemovalShims
    {
        /// <summary>
        /// Removes a linked worker before native StartRemovalCraft is allowed to drop the running recipe. This is called at
        /// the StartRemovalCraft prefix, which can still cancel the whole demolition and restore MarkForRemoval's flag when
        /// stock refuses. On the host, the live station path detaches porter cargo and returns it to the bench only after
        /// stock removal succeeds. Solo keeps the game's native stock/cargo route, with its refusal checked before the worker
        /// item is issued. The native body then sees no linked worker and cannot repeat either mutation.
        /// </summary>
        internal static NativeStationRemovalStartOutcome PrepareLinkedWorkerForNativeCraftRemoval(CraftComponent craft)
        {
            WorldGameObject bench = craft == null ? null : craft.wgo;
            if (bench == null)
                return NativeStationRemovalStartOutcome.NotHandled;

            if (ZombieWorkerRemovalHold.HasUnresolvedRemovalForStation(bench))
                return NativeStationRemovalStartOutcome.Interrupted;

            if (bench.linked_worker == null)
                return NativeStationRemovalStartOutcome.NotHandled;

            if (ZombieWorkerRemovalHold.IsHeld())
            {
                ZombieWorkerRemovalHold.TrySendRemoval(bench);
                return NativeStationRemovalStartOutcome.Refused;
            }

            WorldGameObject worker = bench.linked_worker;
            long workerUniqueId = worker.worker == null ? 0L : worker.worker.worker_unique_id;
            if (worker.worker == null || worker.worker.worker_unique_id <= 0L ||
                bench.is_removed || worker.is_removed ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(bench.unique_id, false), bench) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker) ||
                !ReferenceEquals(bench.linked_worker, worker))
                return NativeStationRemovalStartOutcome.Refused;

            Item workerItem;
            try { workerItem = worker.worker.GetOnGroundItem(); }
            catch (Exception) { return NativeStationRemovalStartOutcome.Refused; }
            if (workerItem == null)
                return NativeStationRemovalStartOutcome.Refused;

            bool hostOnline = OnlineCoopManager.Instance != null && OnlineCoopManager.Instance.IsHost &&
                OnlineCoopManager.Instance.IsOnlineCoopEnabled;
            HostCommandComposition composition = null;
            ZombieWorkerBook.WorkerMutationLease mutation = null;
            if (hostOnline)
            {
                composition = HostCommandComposition.Current;
                ActorOperationSessionBinding session = SteamP2PManager.ExistingInstance?.WorldEntryAdmissionSession;
                if (composition == null || !composition.IsCurrentFor(session) ||
                    !composition.ZombieWorkers.TryBeginWorkerMutation(composition.LocalActorSteamId, bench.unique_id,
                        worker.worker.worker_unique_id, ZombieWorkerWire.RemoveOperation, bench, out mutation))
                    return NativeStationRemovalStartOutcome.Refused;
            }

            bool removed;
            ZombieWorkerRemovalOutcome hostOutcome = ZombieWorkerRemovalOutcome.Refused;
            if (hostOnline)
            {
                try
                {
                    hostOutcome = ZombieWorkerLiveStations.Instance.TryRemoveOnHostOutcome(bench.unique_id,
                        worker.worker.worker_unique_id);
                }
                catch (Exception)
                {
                    hostOutcome = ZombieWorkerRemovalOutcome.Interrupted;
                }
                if (hostOutcome == ZombieWorkerRemovalOutcome.Interrupted)
                {
                    mutation.Complete(hostOutcome);
                    return NativeStationRemovalStartOutcome.Interrupted;
                }
                removed = hostOutcome == ZombieWorkerRemovalOutcome.Removed;
            }
            else
            {
                // In solo/offline play preserve the game's stock and porter drop behavior. The native error return is
                // known to occur before mutation when the destination is absent; checking it first lets this prefix keep
                // the old craft and linked worker instead of letting MarkForRemoval continue after a failed stock move.
                GDPoint stock = WorldMap.GetGDPointByGDTag("default_destroy_point", false, true);
                if (stock == null || stock.transform == null)
                    return NativeStationRemovalStartOutcome.Refused;
                string refusal;
                try { refusal = WorldMap.RemoveZombieWorkerToStock(worker, ""); }
                catch (Exception) { return NativeStationRemovalStartOutcome.Interrupted; }
                removed = string.IsNullOrEmpty(refusal);
            }

            if (!removed)
            {
                mutation?.Complete(hostOutcome);
                return NativeStationRemovalStartOutcome.Refused;
            }

            // The host's TryRemoveOnHost owns both stock removal and its exact ground-item drop. Solo's native stock route
            // does not issue that item, so this prefix supplies it once after successful removal. Keep the exact target check
            // so an intervening replacement cannot receive an item belonging to the old worker.
            if (!hostOnline && ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(bench.unique_id, false), bench) &&
                !bench.is_removed && bench.is_removing)
                bench.DropItem(workerItem, Direction.None, default(Vector3), 1f, true);
            mutation?.Complete(hostOutcome);
            // The host ran the worker's move to stock natively (its own dismantle, or a member's, which runs here): announce it
            // once and end the worker's carrier record. The member's request route never reaches this prefix.
            if (hostOnline)
                ZombieWorkerHostMoves.AfterNativeMove(composition.ZombieWorkers, ZombieWorkerWire.RemoveOperation,
                    bench.unique_id, workerUniqueId, hostOutcome);
            return NativeStationRemovalStartOutcome.Started;
        }

        [ThreadStatic] private static WorldGameObject recipeDropSuppressedFor;

        /// <summary>Runs one native removal start while suppressing only its duplicate recipe-needs DropItems call.</summary>
        internal static void RunWithRemovalRecipeDropSuppressed(WorldGameObject station, Action action)
        {
            WorldGameObject previous = recipeDropSuppressedFor;
            recipeDropSuppressedFor = station;
            try { action?.Invoke(); }
            finally { recipeDropSuppressedFor = previous; }
        }

        /// <summary>The StartRemovalCraft transpiler routes its recipe DropItems through this one exact suppression gate.</summary>
        public static void DropRemovalRecipeMaterials(WorldGameObject station, List<Item> items, Direction direction)
        {
            if (ReferenceEquals(recipeDropSuppressedFor, station)) return;
            station.DropItems(items, direction);
        }

        /// <summary>Replaces WorldGameObject.DropItem of the worker's ground item. The bench is the call's own object.</summary>
        public static void DropWorkerGroundItem(WorldGameObject bench, Item item, Direction direction, Vector3 pos, float force,
            bool checkWalls)
        {
            if (ZombieWorkerRemovalHold.IsHeld())
            {
                ZombieWorkerRemovalHold.TrySendRemoval(bench);
                return;
            }

            bench.DropItem(item, direction, pos, force, checkWalls);
        }

        /// <summary>Replaces WorldMap.RemoveZombieWorkerToStock of the bench's linked worker. Its result is the native text.</summary>
        public static string RemoveWorkerToStock(WorldGameObject worker, string gdPointTag)
        {
            if (ZombieWorkerRemovalHold.IsHeld())
                return string.Empty;

            if (ZombieWorkerRemovalHold.IsOnlineHostWorkerSession)
            {
                bool permitted = ZombieWorkerRemovalHold.TryIssueNativeStockPermit(worker, gdPointTag) ||
                    ZombieWorkerRemovalHold.TryIssueExistingWorkerStockPermit(worker, gdPointTag);
                if (!permitted)
                {
                    ZombieWorkerRemovalHold.CompleteFlowEntryAtNativeStockBoundary();
                    return "worker removal is held by the session authority";
                }
                try
                {
                    string result = WorldMap.RemoveZombieWorkerToStock(worker, gdPointTag);
                    ZombieWorkerRemovalHold.CompleteFlowEntryAtNativeStockBoundary();
                    return result;
                }
                finally { ZombieWorkerRemovalHold.ClearUnusedNativeStockPermit(worker, gdPointTag); }
            }

            return WorldMap.RemoveZombieWorkerToStock(worker, gdPointTag);
        }

        /// <summary>Whether the no-receipt route may continue into native recipe refund and station destruction.</summary>
        internal static bool ShouldAllowNativeDemolitionFallback(CraftComponent craft)
            => craft?.wgo == null || !ZombieWorkerRemovalHold.HasUnresolvedRemovalForStation(craft.wgo);
    }
}
