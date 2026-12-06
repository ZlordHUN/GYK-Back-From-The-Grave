using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's live station source for worker.zombie:v1 (notes FI, FL, FM). It reads the station and the craft lease
    /// from the host's copy, reads craft definitions, and starts a creation's script once on the host's copy with the
    /// station as owner, as CraftComponent starts a plain end script. The started script is marked as an on-behalf run,
    /// so its personal node (Flow_PlayerEnable) is skipped on the host. For a link and a take (notes FI, FL, FQ), it runs
    /// only the shared steps of the native bodies on the host's copy. The host player's overhead slot and inventory are
    /// never touched here: the requester's part is applied on the requester's game.
    /// </summary>
    internal sealed partial class ZombieWorkerLiveStations : IZombieWorkerStations, IZombieWorkerLinkStations,
        IZombieWorkerRemovalOutcomeStations, IZombieWorkerRemovalTargetIdentity
    {
        private const string MineZombieTag = "mine_zombie";
        /// <summary>The seams the lobby installs before the composition begins.</summary>
        internal static ZombieWorkerHostSeams LiveSeams()
        {
            return new ZombieWorkerHostSeams(Instance, () => Time.realtimeSinceStartup, ZombieWorkerNoticeFanOut.Announce);
        }

        public bool HoldsCraftLease(ulong senderSteamId, long stationUniqueId, float now)
        {
            CraftSync sync = CraftSync.Instance;
            return sync != null && sync.TryReadRemoteCraftHolder(stationUniqueId, now, out ulong holder) &&
                holder == senderSteamId;
        }

        public bool TryReadStationCraft(long stationUniqueId, out string currentCraftId)
        {
            currentCraftId = null;
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            CraftComponent craft = station == null || station.components == null ? null : station.components.craft;
            if (craft == null)
                return false;
            currentCraftId = craft.current_craft == null ? null : craft.current_craft.id;
            return true;
        }

        public bool TryReadEndScript(string craftId, out string endScript)
        {
            endScript = null;
            CraftDefinition craft = GameBalance.me == null || string.IsNullOrEmpty(craftId)
                ? null
                : GameBalance.me.GetDataOrNull<CraftDefinition>(craftId);
            if (craft == null)
                return false;
            endScript = craft.end_script;
            return true;
        }

        public bool TryRunOnBehalf(long stationUniqueId, string scriptName,
            Action<ZombieWorkerCreated> onCreated, out ZombieWorkerCreated created)
        {
            created = default(ZombieWorkerCreated);
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            if (station == null || station.components == null || station.components.craft == null)
                return false;

            // The reviewed graphs start after AttachFlowScript returns. Their Flow_SpawnNewWorker node is captured by
            // script identity; the finished callback reads that same Worker after the graph has completed its placement.
            CustomFlowScript started = null;
            CustomFlowScript.OnFinishedDelegate finished = finishedScript =>
            {
                if (!string.Equals(finishedScript, scriptName, StringComparison.Ordinal) || started == null ||
                    !ZombieWorkerFlowSpawnPatches.TryFinish(started, out Action<ZombieWorkerCreated> callback,
                        out object capturedWorker, out bool ready) || !ready)
                    return;
                ZombieWorkerFlowSpawnPatches.Deliver(callback, capturedWorker);
            };
            started = station.AttachFlowScript(scriptName, null, finished);
            if (started == null)
                return false;
            if (!ZombieWorkerFlowSpawnPatches.Register(started, onCreated))
            {
                ZombieWorkerFlowSpawnPatches.EndWithoutDelivery(started);
                return false;
            }
            ObserverReplayMarks.RegisterOnBehalf(started);
            return true;
        }

        /// <summary>The exact Worker captured from a reviewed flow node, still present in the host registry.</summary>
        internal static bool TryDescribeCreatedWorker(Worker worker, out ZombieWorkerCreated created)
        {
            created = default(ZombieWorkerCreated);
            if (worker == null || worker.worker_unique_id <= 0L ||
                !ReferenceEquals(ZombieWorkerLinkTakeHold.RegistryWorker(worker.worker_unique_id), worker))
                return false;
            WorldGameObject wgo = worker == null ? null : worker.worker_wgo;
            if (wgo == null || wgo.transform == null || wgo.unique_id <= 0L ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(wgo.unique_id, false), wgo))
                return false;

            Vector3 at = wgo.transform.position;
            var placement = new ZombieWorkerPlacement(wgo.gameObject.activeSelf, at.x, at.y, at.z,
                wgo.GetParamInt("is_disabled") != 0);
            created = new ZombieWorkerCreated(worker.worker_unique_id, placement);
            return true;
        }

        public bool TryReadTarget(long targetUniqueId, out bool takesZombie, out long linkedWorkerUniqueId)
        {
            takesZombie = false;
            linkedWorkerUniqueId = 0L;
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            if (target == null)
                return false;

            takesZombie = target.GetAvailableDockPointForZombie() != null;
            WorldGameObject linked = target.linked_worker;
            if (linked == null)
                return true;
            Worker worker = linked.worker;
            if (worker == null)
                return false;
            linkedWorkerUniqueId = worker.worker_unique_id;
            return true;
        }

        public bool TryReadWorker(long workerUniqueId, out bool inStock, out bool linkedNowhere)
        {
            inStock = false;
            linkedNowhere = false;
            WorldGameObject worker = StockObject(workerUniqueId);
            if (worker == null)
                return false;

            inStock = worker.GetParamInt("is_disabled") != 0;
            linkedNowhere = worker.linked_workbench == null;
            return true;
        }

        /// <summary>
        /// The link's shared steps on the host's copy, in the native order of SpawnZombieWorkerFromStock: the dock point, the
        /// move, the active flag, the workbench link, the porter state and is_disabled. Then the bench's craft start, or the
        /// mine's zombie counter and the mine bench's craft start. Nothing here reads or writes the host player.
        /// </summary>
        public bool TryLinkOnHost(long targetUniqueId, long workerUniqueId)
        {
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (target == null || worker == null || target.components == null || target.components.craft == null)
                return false;

            DockPoint dock = target.GetAvailableDockPointForZombie();
            bool dockFree = dock != null && dock.transform != null;
            bool inStock = worker.GetParamInt("is_disabled") != 0;
            if (!ZombieWorkerLinkTakeMutationPolicy.LinkMayPlace(dockFree, target.linked_worker == null, inStock,
                    worker.linked_workbench == null))
                return false;

            worker.transform.position = dock.transform.position;
            worker.RefreshPositionCache();
            worker.gameObject.SetActive(true);
            worker.components.character.LookAt(dock.action_dir);
            target.linked_worker = worker;
            if (target.obj_def.type == ObjectDefinition.ObjType.PorterStation)
                target.porter_station.state = PorterStation.PorterState.Waiting;
            worker.SetParam("is_disabled", 0f);

            if (ZombieWorkerLinkTakeMutationPolicy.IsMineObject(target.obj_id))
            {
                AddToMineCounter(1f);
                if (target.obj_id == ZombieWorkerLinkTakeMutationPolicy.MineBenchId && !target.components.craft.is_crafting)
                    target.TryStartCraft("mine_zombie_bench_iron_production");
                return true;
            }

            string craft = WorkbenchCraftFor(target);
            if (craft != null && !target.components.craft.is_crafting)
                target.TryStartCraft(craft);
            return true;
        }

        /// <summary>
        /// The take's shared steps on the host's copy: the worker's removal to stock (the native RemoveZombieWorkerToStock,
        /// with the backpack rule of notes FU and GD), then the mine's zombie counter for a mine. The bench must be crafting, as
        /// the native take requires; otherwise nothing changes.
        /// </summary>
        public bool TryTakeOnHost(long targetUniqueId, long workerUniqueId)
        {
            return TryTakeOnHostOutcome(targetUniqueId, workerUniqueId) == ZombieWorkerRemovalOutcome.Removed;
        }

        public ZombieWorkerRemovalOutcome TryTakeOnHostOutcome(long targetUniqueId, long workerUniqueId)
        {
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (target == null || worker == null || target.components == null || target.components.craft == null)
                return ZombieWorkerRemovalOutcome.Refused;
            if (!ZombieWorkerLinkTakeMutationPolicy.TakeMayRemove(target.components.craft.is_crafting,
                    ReferenceEquals(target.linked_worker, worker)))
                return ZombieWorkerRemovalOutcome.Refused;

            ZombieWorkerRemovalOutcome removal = RemoveToStockOnHost(target, worker);
            if (removal != ZombieWorkerRemovalOutcome.Removed)
                return removal;
            try
            {
                if (ReferenceEquals(target.linked_worker, worker))
                    target.linked_worker = null;
                if (ZombieWorkerLinkTakeMutationPolicy.IsMineObject(target.obj_id))
                    AddToMineCounter(-1f);
                return ZombieWorkerRemovalOutcome.Removed;
            }
            catch (Exception)
            {
                return ZombieWorkerRemovalOutcome.Interrupted;
            }
        }

        /// <summary>
        /// The porter station's linked worker on the host's copy (notes FU). False when the object does not resolve, or does
        /// not carry the porter station component.
        /// </summary>
        public bool TryReadPorterStation(long stationUniqueId, out long linkedWorkerUniqueId)
        {
            linkedWorkerUniqueId = 0L;
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            if (!IsPorterStation(station))
                return false;

            WorldGameObject linked = station.linked_worker;
            if (linked == null)
                return true;
            Worker worker = linked.worker;
            if (worker == null)
                return false;
            linkedWorkerUniqueId = worker.worker_unique_id;
            return true;
        }

        /// <summary>
        /// A porter take's shared steps on the host's copy (notes FU): the station must be a porter station that links exactly
        /// this worker. The removal to stock runs through the same backpack rule as a take. Nothing here reads or writes the
        /// host player.
        /// </summary>
        public bool TryPorterTakeOnHost(long stationUniqueId, long workerUniqueId)
        {
            return TryPorterTakeOnHostOutcome(stationUniqueId, workerUniqueId) == ZombieWorkerRemovalOutcome.Removed;
        }

        public ZombieWorkerRemovalOutcome TryPorterTakeOnHostOutcome(long stationUniqueId, long workerUniqueId)
        {
            WorldGameObject station = WorldMap.GetWorldGameObjectByUniqueId(stationUniqueId, false);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (!IsPorterStation(station) || worker == null || !ReferenceEquals(station.linked_worker, worker))
                return ZombieWorkerRemovalOutcome.Refused;

            ZombieWorkerRemovalOutcome removal = RemoveToStockOnHost(station, worker);
            if (removal != ZombieWorkerRemovalOutcome.Removed)
                return removal;
            try
            {
                if (ReferenceEquals(station.linked_worker, worker))
                    station.linked_worker = null;
                return ZombieWorkerRemovalOutcome.Removed;
            }
            catch (Exception)
            {
                return ZombieWorkerRemovalOutcome.Interrupted;
            }
        }

        /// <summary>
        /// A removal of an unlinked worker on the host's copy (notes GD; decision 111): the native removal with no bench, to the
        /// default destroy point, once. The worker must be a zombie worker, enabled, and linked to no bench; the check is read
        /// again here before the write. The backpack stays with the worker, as the native call leaves it without a porter station.
        /// </summary>
        public bool TryRemoveUnlinkedOnHost(long workerUniqueId)
        {
            return TryRemoveUnlinkedOnHostOutcome(workerUniqueId) == ZombieWorkerRemovalOutcome.Removed;
        }

        public ZombieWorkerRemovalOutcome TryRemoveUnlinkedOnHostOutcome(long workerUniqueId)
        {
            WorldGameObject worker = StockObject(workerUniqueId);
            if (worker == null || worker.worker == null || worker.components == null || worker.components.character == null)
                return ZombieWorkerRemovalOutcome.Refused;
            if (!ZombieWorkerLinkTakeMutationPolicy.UnlinkedRemovalMayRun(
                    ZombieWorkerLinkTakeMutationPolicy.IsZombieWorkerId(worker.worker.id), worker.GetParamInt("is_disabled") == 0,
                    worker.linked_workbench == null))
                return ZombieWorkerRemovalOutcome.Refused;

            return RemoveWorkerToStockOnHost(worker, "Unlinked removal on host: ");
        }

        public bool TryReadUnlinkedWorker(long workerUniqueId, out bool isZombieWorker, out bool enabled, out bool linksNoBench)
        {
            isZombieWorker = false;
            enabled = false;
            linksNoBench = false;
            WorldGameObject worker = StockObject(workerUniqueId);
            if (worker == null || worker.worker == null || worker.components == null || worker.components.character == null)
                return false;

            isZombieWorker = ZombieWorkerLinkTakeMutationPolicy.IsZombieWorkerId(worker.worker.id);
            enabled = worker.GetParamInt("is_disabled") == 0;
            linksNoBench = worker.linked_workbench == null;
            return true;
        }

        private static bool IsPorterStation(WorldGameObject station)
        {
            return station != null && station.obj_def != null && station.obj_def.type == ObjectDefinition.ObjType.PorterStation &&
                station.porter_station != null;
        }

        private static ZombieWorkerRemovalOutcome RemoveWorkerToStockOnHost(WorldGameObject worker, string logPrefix)
        {
            if (worker == null || worker.worker == null || worker.components == null || worker.components.character == null ||
                worker.is_removed || !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker) ||
                !CanRemoveWorkerToStock(worker))
                return ZombieWorkerRemovalOutcome.Refused;
            string refusal = null;
            ZombieWorkerRemovalOutcome outcome = ZombieWorkerRemovalGate.TryRun(
                () => worker != null && !worker.is_removed &&
                    ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(worker.unique_id, false), worker),
                () => CanRemoveWorkerToStock(worker),
                () =>
                {
                    refusal = ZombieWorkerRemovalShims.RemoveWorkerToStock(worker, "");
                    return refusal;
                }, null, null);
            if (outcome != ZombieWorkerRemovalOutcome.Removed && !string.IsNullOrEmpty(refusal))
                CoopMod.Logger.LogWarning("[ZombieWorker] " + logPrefix + refusal);
            return outcome;
        }

        /// <summary>
        /// The worker's root active flag and position on the host's copy, read after the shared steps. The host's notice sends
        /// them to the members, whose copies cannot read the host's worker state (notes FI, FL, FQ).
        /// </summary>
        public bool TryReadPlacement(long workerUniqueId, out ZombieWorkerPlacement placement)
        {
            placement = default(ZombieWorkerPlacement);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (worker == null || worker.transform == null)
                return false;

            Vector3 at = worker.transform.position;
            placement = new ZombieWorkerPlacement(worker.gameObject.activeSelf, at.x, at.y, at.z,
                worker.GetParamInt("is_disabled") != 0);
            return true;
        }

        /// <summary>
        /// A flow node's removal of a linked worker on the host's copy (notes GD; operation 6). The native removal semantics only:
        /// the worker goes to stock through the porter-only backpack rule, and no ground item drops, because the native
        /// Flow_RemoveZombieWorkerToStock calls only WorldMap.RemoveZombieWorkerToStock. The target must link exactly this worker.
        /// </summary>
        public bool TryFlowRemoveOnHost(long targetUniqueId, long workerUniqueId)
        {
            return TryFlowRemoveOnHostOutcome(targetUniqueId, workerUniqueId) == ZombieWorkerRemovalOutcome.Removed;
        }

        public ZombieWorkerRemovalOutcome TryFlowRemoveOnHostOutcome(long targetUniqueId, long workerUniqueId)
        {
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(targetUniqueId, false);
            WorldGameObject worker = StockObject(workerUniqueId);
            if (target == null || worker == null || worker.worker == null)
                return ZombieWorkerRemovalOutcome.Refused;
            return RemoveToStockOnHost(target, worker);
        }

        /// <summary>The craft a workbench starts when a zombie is linked, as the native link body names it. Null for none.</summary>
        private static string WorkbenchCraftFor(WorldGameObject target)
        {
            switch (target.obj_id)
            {
                case "zombie_sawmill_completed":
                    return "zombie_sawmill_wood_production";
                case "zombie_mine_fence_left_front":
                    return "zombie_mine_stone_production";
                case "zombie_mine_fence_front":
                    try
                    {
                        if ((target.transform.position - new Vector3(-3932f, 6622f, 0f)).sqrMagnitude < 10f)
                            return "zombie_mine_stone_production";
                    }
                    catch (System.Exception)
                    {
                    }
                    return "zombie_mine_marble_production";
                default:
                    return null;
            }
        }

        private static void AddToMineCounter(float delta)
        {
            WorldGameObject mine = WorldMap.GetWorldGameObjectByCustomTag(MineZombieTag, false);
            if (mine == null)
                CoopMod.Logger.LogWarning("[ZombieWorker] mine_zombie not found on the host's map.");
            if (!ZombieWorkerLinkTakeMutationPolicy.MineCounterMayMove(mine != null, delta))
                return;

            mine.data.AddToParams("zombies_inside", delta);
        }
    }

    /// <summary>
    /// The host's send of one zombie notice to every other admitted member, after an applied link or take (notes FI, FL,
    /// FQ; decision 111). The record is encoded here and sent on opcode 131; nothing is sent when the transport is closed.
    /// </summary>
    internal static class ZombieWorkerNoticeFanOut
    {
        public static void Announce(byte[] record)
        {
            if (!HostCommandMessageCodec.TryEncodeZombieWorkerNotice(record, out byte[] message))
                return;

            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null)
                return;
            ulong host = SteamUser.GetSteamID().m_SteamID;
            foreach (ulong member in SceneStartLive.AdmittedMembers())
            {
                if (member != 0UL && member != host)
                    transport.SendHostCommandZombieNotice(member, message);
            }
        }
    }

    /// <summary>
    /// The member's apply of one host notice (notes FI, FL, FQ; decision 111). The notice must pass the member policy (sender,
    /// session epoch, sequence). Then the member runs the plan's object and presentation steps on its own copy. The host
    /// already ran the shared steps, so nothing here starts a craft, moves a counter or drops an item.
    /// </summary>
    internal static class ZombieWorkerNoticeReceiver
    {
        private static ulong lastEpoch;
        private static ulong lastSequence;
        private static readonly System.Collections.Generic.HashSet<string> loggedSkips =
            new System.Collections.Generic.HashSet<string>();

        /// <summary>The most entries either waiting list keeps. A full list drops the newcomer, logged once.</summary>
        private const int MaxWaiting = 64;

        /// <summary>The worker's wgo unique ID, read by reflection from the registry entry (it has no public getter).</summary>
        private static readonly FieldInfo WgoUniqueIdField = typeof(Worker).GetField(
            "_wgo_unique_id", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class WaitingNotice
        {
            public byte Operation;
            public long Worker;
            public ulong Epoch;
            public ulong Sequence;
            public ZombieWorkerPlacement Placement;
            public float QueuedAt;
        }

        private sealed class WaitingJoin
        {
            public long Worker;
            public long WgoUniqueId;
            public bool Active;
            public long LinkedBench;
            public ulong Epoch;
            public float QueuedAt;
        }

        private static readonly List<WaitingNotice> waitingNotices = new List<WaitingNotice>();
        private static readonly List<WaitingJoin> waitingJoins = new List<WaitingJoin>();
        private static readonly ZombieWorkerJoinBaselineGate joinBaselineGate =
            new ZombieWorkerJoinBaselineGate(WorkerRegistryCodec.MaxWorkers);

        /// <summary>
        /// Accepts one notice record from opcode 131. True when the notice is applied, or kept to apply when its worker resolves
        /// (a creation). False when it is refused or skipped; nothing changes then.
        /// </summary>
        public static bool TryAccept(ulong sender, byte[] record)
        {
            if (!ZombieWorkerWire.TryDecodeNotice(record, out byte operation, out long target, out long worker,
                    out ulong epoch, out ulong sequence, out ZombieWorkerPlacement placement))
                return false;

            HostCommandClientSender client = HostCommandClientSender.Current;
            bool senderIsHost = client != null && sender != 0UL && sender == client.HostSteamId;
            ulong currentEpoch = client == null ? 0UL : client.SessionEpoch;
            ObserveJoinStateEpoch(currentEpoch);
            ulong last = epoch == lastEpoch ? lastSequence : 0UL;
            ZombieWorkerNoticeVerdict verdict = ZombieWorkerMemberNoticePolicy.Decide(senderIsHost, epoch, currentEpoch,
                sequence, last);
            if (verdict != ZombieWorkerNoticeVerdict.Apply)
                return false;

            ZombieWorkerMemberStep[] steps = ZombieWorkerMemberApplyPlan.For(operation);
            if (steps == null)
                return false;

            // A creation names its station but moves no object of it, so the station is not resolved. A flow removal of an
            // unlinked worker names no target (notes GD): its object steps are skipped, and the worker's steps run.
            bool creation = operation == ZombieWorkerWire.CreateOperation;
            bool noTarget = creation || (operation == ZombieWorkerWire.FlowRemoveOperation && target == ZombieWorkerWire.NoTarget);
            WorldGameObject targetWgo = noTarget ? null : WorldMap.GetWorldGameObjectByUniqueId(target, false);
            if (!noTarget && (targetWgo == null || targetWgo.components == null))
            {
                LogSkipOnce(operation, target, worker);
                return false;
            }

            Worker registry = ZombieWorkerLinkTakeHold.RegistryWorker(worker);
            WorldGameObject workerWgo = creation ? ResolveStockObject(registry) : (registry == null ? null : registry.worker_wgo);
            if (workerWgo == null)
            {
                // A creation notice can outrun the worker's spawn and registry snapshot: it waits, bounded, and is retried. The
                // frame is taken over here, so the caller does not treat it as a refused ingress.
                if (ZombieWorkerWaitPolicy.MayWait(operation))
                {
                    ObserveLiveWorkerNotice(epoch, worker, sequence);
                    QueueWaiting(operation, worker, epoch, sequence, placement);
                    return true;
                }

                LogSkipOnce(operation, target, worker);
                return false;
            }

            foreach (ZombieWorkerMemberStep step in steps)
                Apply(verdict, step, targetWgo, workerWgo, placement);
            ObserveLiveWorkerNotice(epoch, worker, sequence);
            return true;
        }

        /// <summary>
        /// Retries the waiting creation notices and join states of this member, once per frame (the spawn lane's update calls it).
        /// An entry that is older than its window, or that belongs to another session epoch, is dropped and logged once. A
        /// creation applies its place, active flag and stock flag; a join state applies its active flag and the worker-side
        /// link. Neither moves a sequence: the notice stream stays as it was.
        /// </summary>
        public static void RetryWaiting(float now)
        {
            if (waitingNotices.Count == 0 && waitingJoins.Count == 0)
                return;

            HostCommandClientSender client = HostCommandClientSender.Current;
            ulong currentEpoch = client == null ? 0UL : client.SessionEpoch;
            var keptNotices = new List<WaitingNotice>(waitingNotices.Count);
            foreach (WaitingNotice waiting in waitingNotices)
            {
                if (waiting.Epoch != currentEpoch || !ZombieWorkerWaitPolicy.StillWaiting(waiting.QueuedAt, now))
                {
                    LogOnce("expired|" + waiting.Operation + "|" + waiting.Worker,
                        "[ZombieWorker] A waiting creation notice expired before its worker resolved on this copy.");
                    continue;
                }

                WorldGameObject stock = ResolveStockObject(ZombieWorkerLinkTakeHold.RegistryWorker(waiting.Worker));
                if (stock == null)
                {
                    keptNotices.Add(waiting);
                    continue;
                }

                foreach (ZombieWorkerMemberStep step in ZombieWorkerMemberApplyPlan.For(waiting.Operation))
                    Apply(ZombieWorkerNoticeVerdict.Apply, step, null, stock, waiting.Placement);
            }
            waitingNotices.Clear();
            waitingNotices.AddRange(keptNotices);

            var keptJoins = new List<WaitingJoin>(waitingJoins.Count);
            foreach (WaitingJoin join in waitingJoins)
            {
                if (join.Epoch != currentEpoch || !ZombieWorkerWaitPolicy.StillWaiting(join.QueuedAt, now))
                {
                    LogOnce("join-expired|" + join.Worker, "[ZombieWorker] A waiting join state expired before its worker resolved.");
                    continue;
                }

                WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(join.WgoUniqueId, false);
                if (wgo == null)
                {
                    keptJoins.Add(join);
                    continue;
                }

                ApplyJoinState(join, wgo);
            }
            waitingJoins.Clear();
            waitingJoins.AddRange(keptJoins);
        }

        /// <summary>
        /// Queues the join states of a complete registry snapshot that the baseline of a joining member carries (slice
        /// f-zombie-z4a). Only the baseline path calls it, once per join; the periodic registry snapshot never does, so the
        /// active flag and links are not a periodic lane. An entry whose state the host could not read carries no flag.
        /// </summary>
        internal static void QueueJoinStates(WorkerRegistrySnapshot snapshot)
        {
            if (snapshot == null)
                return;

            ObserveJoinStateEpoch(snapshot.Epoch);

            float now = Time.realtimeSinceStartup;
            for (int index = 0; index < snapshot.Count; index++)
            {
                WorkerRegistryEntry entry = snapshot.GetEntry(index);
                if (entry == null || !entry.JoinStateKnown)
                    continue;

                waitingJoins.RemoveAll(join => join.Worker == entry.WorkerUniqueId && join.Epoch == snapshot.Epoch);
                bool hasWaitingLiveNotice = waitingNotices.Exists(notice =>
                    notice.Worker == entry.WorkerUniqueId && notice.Epoch == snapshot.Epoch);
                if (!joinBaselineGate.MayQueueBaseline(snapshot.Epoch, entry.WorkerUniqueId, hasWaitingLiveNotice))
                    continue;
                if (waitingJoins.Count >= MaxWaiting)
                {
                    LogOnce("join-full", "[ZombieWorker] The join state queue is full; a worker's state was not queued.");
                    break;
                }

                waitingJoins.Add(new WaitingJoin
                {
                    Worker = entry.WorkerUniqueId,
                    WgoUniqueId = entry.WgoUniqueId,
                    Active = entry.Active,
                    LinkedBench = entry.LinkedWorkbenchUniqueId,
                    Epoch = snapshot.Epoch,
                    QueuedAt = now
                });
            }
            joinBaselineGate.CompleteBaseline(snapshot.Epoch);
        }

        private static void ObserveJoinStateEpoch(ulong epoch)
        {
            if (!joinBaselineGate.ObserveEpoch(epoch)) return;
            waitingNotices.RemoveAll(notice => notice.Epoch != epoch);
            waitingJoins.RemoveAll(join => join.Epoch != epoch);
        }

        private static void ObserveLiveWorkerNotice(ulong epoch, long worker, ulong sequence)
        {
            ObserveJoinStateEpoch(epoch);
            lastEpoch = epoch;
            lastSequence = sequence;
            DropWaiting(worker, sequence);
            // The gate removes only this worker's baseline for this epoch and bounds remembered ids to the registry size.
            joinBaselineGate.ObserveLiveUpdate(epoch, worker, waitingJoins,
                join => join.Worker, join => join.Epoch,
                id => ZombieWorkerLinkTakeHold.RegistryWorker(id) != null);
        }

        private static void ApplyJoinState(WaitingJoin join, WorldGameObject wgo)
        {
            wgo.gameObject.SetActive(join.Active);
            WorldGameObject bench = join.LinkedBench > 0L ? WorldMap.GetWorldGameObjectByUniqueId(join.LinkedBench, false) : null;
            long benchLinked = bench == null || bench.linked_worker == null ? 0L : bench.linked_worker.unique_id;
            if (ZombieWorkerWaitPolicy.WorkerLinksBench(join.LinkedBench, benchLinked, wgo.unique_id))
                wgo.linked_workbench = bench;
            else if (join.LinkedBench == ZombieWorkerWire.NoTarget)
                wgo.linked_workbench = null;
        }

        /// <summary>The stock object of a registry worker, read from its WGO unique ID. Null when it does not resolve.</summary>
        private static WorldGameObject ResolveStockObject(Worker registry)
        {
            if (registry == null || WgoUniqueIdField == null)
                return null;
            long wgoUniqueId = WgoUniqueIdField.GetValue(registry) is long value ? value : 0L;
            return wgoUniqueId <= 0L ? null : WorldMap.GetWorldGameObjectByUniqueId(wgoUniqueId, false);
        }

        private static void QueueWaiting(byte operation, long worker, ulong epoch, ulong sequence, ZombieWorkerPlacement placement)
        {
            if (waitingNotices.Exists(waiting => waiting.Worker == worker && waiting.Sequence >= sequence))
                return;
            waitingNotices.RemoveAll(waiting => waiting.Worker == worker);
            if (waitingNotices.Count >= MaxWaiting)
            {
                LogOnce("notice-full", "[ZombieWorker] The waiting creation queue is full; a creation notice was not kept.");
                return;
            }

            waitingNotices.Add(new WaitingNotice
            {
                Operation = operation,
                Worker = worker,
                Epoch = epoch,
                Sequence = sequence,
                Placement = placement,
                QueuedAt = Time.realtimeSinceStartup
            });
        }

        /// <summary>A notice applied for a worker makes the older waiting notices for that worker obsolete.</summary>
        private static void DropWaiting(long worker, ulong sequence)
        {
            waitingNotices.RemoveAll(waiting => waiting.Worker == worker && waiting.Sequence <= sequence);
        }

        private static void LogOnce(string key, string message)
        {
            if (loggedSkips.Add(key))
                CoopMod.Logger.LogWarning(message);
        }

        private static void Apply(ZombieWorkerNoticeVerdict verdict, ZombieWorkerMemberStep step, WorldGameObject target,
            WorldGameObject worker, ZombieWorkerPlacement placement)
        {
            if (verdict != ZombieWorkerNoticeVerdict.Apply)
                return;
            // A notice with no target (an unlinked removal) has no object steps: target is null then.
            bool porter = target != null && target.obj_def != null && target.obj_def.type == ObjectDefinition.ObjType.PorterStation;
            switch (step)
            {
                case ZombieWorkerMemberStep.MoveToPlacement:
                    worker.transform.position = new Vector3(placement.X, placement.Y, placement.Z);
                    worker.RefreshPositionCache();
                    break;
                case ZombieWorkerMemberStep.SetActiveFromNotice:
                    worker.gameObject.SetActive(placement.Active);
                    break;
                case ZombieWorkerMemberStep.LinkWorkbench:
                    if (target != null)
                        target.linked_worker = worker;
                    break;
                case ZombieWorkerMemberStep.UnlinkWorkbench:
                    if (target != null)
                        target.linked_worker = null;
                    break;
                case ZombieWorkerMemberStep.PorterWaiting:
                    if (porter)
                        target.porter_station.state = PorterStation.PorterState.Waiting;
                    break;
                case ZombieWorkerMemberStep.PorterNone:
                    if (porter)
                        target.porter_station.state = PorterStation.PorterState.None;
                    break;
                case ZombieWorkerMemberStep.ClearIsDisabled:
                    worker.SetParam("is_disabled", 0f);
                    break;
                case ZombieWorkerMemberStep.SetIsDisabled:
                    worker.SetParam("is_disabled", 1f);
                    break;
                case ZombieWorkerMemberStep.SetIsDisabledFromNotice:
                    worker.SetParam("is_disabled", placement.InStock ? 1f : 0f);
                    break;
            }
        }

        private static void LogSkipOnce(byte operation, long target, long worker)
        {
            string key = operation + "|" + target + "|" + worker;
            if (!loggedSkips.Add(key))
                return;
            CoopMod.Logger.LogWarning("[ZombieWorker] Notice skipped: an object did not resolve on this copy (operation " +
                operation + ").");
        }
    }
}
