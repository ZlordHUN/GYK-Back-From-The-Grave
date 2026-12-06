using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>What one native expression body does with a stock worker (notes FI, FL; decision 111).</summary>
    internal enum ZombieWorkerHeldKind
    {
        /// <summary>The body calls neither WorldMap call: it is not one of the four expressions.</summary>
        Ignored = 0,

        /// <summary>The body calls WorldMap.SpawnZombieWorkerFromStock: a link.</summary>
        Link = 1,

        /// <summary>The body calls WorldMap.RemoveZombieWorkerToStock: a take.</summary>
        Take = 2,

        /// <summary>The body calls both: a shape the hold does not know, so nothing is selected.</summary>
        Ambiguous = 3
    }

    /// <summary>
    /// The rule that picks the four native bodies the member's hold patches (notes FI, FL, FM; decision 111). The bodies
    /// are found by scanning the IL of SmartExpression and its nested types. The rule accepts exactly two links and two
    /// takes, and nothing else; any other count, or a body that calls both calls, selects nothing and nothing is patched.
    /// </summary>
    internal static class ZombieWorkerLinkTakeSelection
    {
        /// <summary>The number of link bodies the rule requires: LinkOverheadZombieWorker and LinkOverheadWorkerToMine.</summary>
        public const int RequiredLinks = 2;

        /// <summary>The number of take bodies the rule requires: TakeLinkedZombieWorker and TakeLinkedWorkerFromMine.</summary>
        public const int RequiredTakes = 2;

        /// <summary>Classifies one body by the two WorldMap calls its IL makes.</summary>
        public static ZombieWorkerHeldKind Classify(bool callsSpawnFromStock, bool callsRemoveToStock)
        {
            if (callsSpawnFromStock && callsRemoveToStock)
                return ZombieWorkerHeldKind.Ambiguous;
            if (callsSpawnFromStock)
                return ZombieWorkerHeldKind.Link;
            return callsRemoveToStock ? ZombieWorkerHeldKind.Take : ZombieWorkerHeldKind.Ignored;
        }

        /// <summary>
        /// Selects the link and take bodies from the classified candidates. Ignored candidates are passed over. Returns
        /// true only when exactly <see cref="RequiredLinks"/> links and <see cref="RequiredTakes"/> takes are found and no
        /// candidate is ambiguous. On false, <paramref name="selected"/> is empty.
        /// </summary>
        public static bool TrySelect<T>(
            IEnumerable<KeyValuePair<T, ZombieWorkerHeldKind>> candidates,
            List<KeyValuePair<T, ZombieWorkerHeldKind>> selected)
        {
            if (candidates == null || selected == null)
                return false;

            selected.Clear();
            int links = 0;
            int takes = 0;
            foreach (KeyValuePair<T, ZombieWorkerHeldKind> candidate in candidates)
            {
                switch (candidate.Value)
                {
                    case ZombieWorkerHeldKind.Ignored:
                        break;
                    case ZombieWorkerHeldKind.Link:
                        links++;
                        selected.Add(candidate);
                        break;
                    case ZombieWorkerHeldKind.Take:
                        takes++;
                        selected.Add(candidate);
                        break;
                    default:
                        selected.Clear();
                        return false;
                }
            }

            if (links == RequiredLinks && takes == RequiredTakes)
                return true;
            selected.Clear();
            return false;
        }
    }

    /// <summary>
    /// The host's last check before a link or take changes its copy (notes FI, FL, FQ; decision 111). The seam reads the state
    /// again right before it writes, so a change since the decision refuses the write.
    /// </summary>
    internal static class ZombieWorkerLinkTakeMutationPolicy
    {
        /// <summary>A link places the worker only at a free dock, into a target with no worker, from stock, linked nowhere.</summary>
        public static bool LinkMayPlace(bool dockFree, bool targetHasNoWorker, bool workerInStock, bool workerLinkedNowhere)
        {
            return dockFree && targetHasNoWorker && workerInStock && workerLinkedNowhere;
        }

        /// <summary>A take removes the worker only from a crafting bench that links exactly that worker.</summary>
        public static bool TakeMayRemove(bool benchCrafting, bool benchLinksThisWorker)
        {
            return benchCrafting && benchLinksThisWorker;
        }

        /// <summary>
        /// A removal to stock runs only from an object that links exactly this worker (notes FU). The host's helper checks this
        /// before it empties the backpack, so a refused removal writes nothing.
        /// </summary>
        public static bool RemovalMayRun(bool targetLinksThisWorker)
        {
            return targetLinksThisWorker;
        }

        /// <summary>
        /// The backpack rule of a removal to stock (WorldMap.RemoveZombieWorkerToStock, WorldMap.cs:810-818; notes FU, GD). The
        /// worker's backpack is emptied, and its items drop at the target, only when the target is a porter station. At any other
        /// bench the backpack stays with the worker. The take, the porter take and the removal all share this rule.
        /// </summary>
        public static bool EmptiesBackpack(bool targetIsPorterStation)
        {
            return targetIsPorterStation;
        }

        /// <summary>The number of backpack items that drop at the target in one removal: all of them at a porter station, none elsewhere.</summary>
        public static int ItemsDroppedAtTarget(bool targetIsPorterStation, int backpackItems)
        {
            return EmptiesBackpack(targetIsPorterStation) && backpackItems > 0 ? backpackItems : 0;
        }

        /// <summary>
        /// An unlinked worker's removal (a guest's flow node with no bench, decision 111; notes GD) runs only for a zombie worker
        /// that is enabled (is_disabled not set, so a worker already in stock is refused) and that links no bench.
        /// </summary>
        public static bool UnlinkedRemovalMayRun(bool isZombieWorker, bool enabled, bool linksNoBench)
        {
            return isZombieWorker && enabled && linksNoBench;
        }

        /// <summary>True for a worker definition id of the zombie family (worker_zombie...), the family the journal also keys on.</summary>
        public static bool IsZombieWorkerId(string workerId)
        {
            return workerId != null && workerId.StartsWith("worker_zombie", StringComparison.Ordinal);
        }

        /// <summary>The mine's zombie counter moves by one step only, and only when the mine was found.</summary>
        public static bool MineCounterMayMove(bool mineFound, float delta)
        {
            return mineFound && (delta == 1f || delta == -1f);
        }

        /// <summary>
        /// The world objects that bind LinkOverheadWorkerToMine or TakeLinkedWorkerFromMine (StoryInventory/graph-manifest.json,
        /// objs_data). A link or take on one of these moves the mine's counter; the bench also starts its craft on a link.
        /// </summary>
        public static bool IsMineObject(string objectId)
        {
            return objectId == MineBenchId || objectId == MineTableId;
        }

        /// <summary>The mine bench: the only mine object whose link also starts its craft.</summary>
        public const string MineBenchId = "mine_zombie_bench";

        /// <summary>The mine table: a mine object that moves the counter and starts no craft.</summary>
        public const string MineTableId = "mine_zombie_table";
    }

    /// <summary>
    /// The member's hold rules (notes FI, FL; decision 111). A guest's native link or take is held: the body is not run,
    /// the request goes to the host, and the native body's no-op value is returned. Nothing is held on the host, with no
    /// session, or inside an observer replay (note FD).
    /// </summary>
    internal static class ZombieWorkerLinkTakeHoldPolicy
    {
        /// <summary>True when the native link or take is held: a guest's own call, and not a replayed node.</summary>
        public static bool ShouldHold(bool guestRun, bool replayCaused)
        {
            return guestRun && !replayCaused;
        }

        /// <summary>A request is sent only when both unique IDs name something (above zero).</summary>
        public static bool RequestIsSendable(long targetUniqueId, long workerUniqueId)
        {
            return targetUniqueId > 0L && workerUniqueId > 0L;
        }

        /// <summary>
        /// A removal request is sendable when the worker is named. Its target is named, or 0 for an unlinked worker (notes GD).
        /// </summary>
        public static bool RemovalRequestIsSendable(long targetUniqueId, long workerUniqueId)
        {
            return targetUniqueId >= 0L && workerUniqueId > 0L;
        }
    }

    /// <summary>Where one removal call goes on this game (notes FU; decision 111).</summary>
    internal enum ZombieWorkerRemovalRoute
    {
        /// <summary>The native removal runs here: the host's own call, a replayed node, or a worker its workbench does not link.</summary>
        Native = 0,

        /// <summary>The guest's removal is held: one request to the host, and nothing runs here.</summary>
        Request = 1
    }

    /// <summary>
    /// The rule for one removal call (notes FU, GD; decision 111). A guest's own call is held and sent to the host, whether or not a
    /// workbench links the worker: the host names the bench, or runs an unlinked worker's removal with no target. The host's own
    /// call and a replayed node run natively.
    /// </summary>
    internal static class ZombieWorkerRemovalRoutePolicy
    {
        public static ZombieWorkerRemovalRoute Decide(bool guestRun, bool replayCaused)
        {
            return ZombieWorkerLinkTakeHoldPolicy.ShouldHold(guestRun, replayCaused)
                ? ZombieWorkerRemovalRoute.Request
                : ZombieWorkerRemovalRoute.Native;
        }
    }

    /// <summary>What a host-run worker move does to the worker's carrier record (slice P2EH-S7).</summary>
    internal enum ZombieWorkerCarrierEffect
    {
        /// <summary>The record is left as it is.</summary>
        None = 0,

        /// <summary>
        /// The record ends: the worker went into stock, so any record is stale. The next player to pick it up is its carrier
        /// and may link it. A host take ends the record too and writes none for the host, because a record for the host would
        /// never end (the host never leaves its own session) and would stop a member from linking a worker the host dropped.
        /// </summary>
        Retire = 1
    }

    /// <summary>What the host does after one worker move it ran itself: whether it announces the move and what happens to the carrier record.</summary>
    internal readonly struct ZombieWorkerHostMoveDecision
    {
        internal ZombieWorkerHostMoveDecision(bool announce, ZombieWorkerCarrierEffect carrier)
        {
            Announce = announce;
            Carrier = carrier;
        }

        /// <summary>True when the host sends the zombie notice for this move, once.</summary>
        internal bool Announce { get; }

        internal ZombieWorkerCarrierEffect Carrier { get; }
    }

    /// <summary>
    /// The pure rule for a worker move the host ran on its own copy (slice P2EH-S7): its own take, porter take, flow removal,
    /// link and dismantle, and a member's dismantle, which runs on the host. The handler route announces its own moves and is not
    /// asked. Nothing is announced or recorded offline, on a member, for a replay-caused call, for a stale session, or for a
    /// move that was refused or interrupted. Members cannot read the host's worker state, so every other applied move sends the
    /// one notice. The carrier follows the worker: any move of a worker into stock (a removal, take or porter take) ends its
    /// record, and a link leaves it. A replay-caused call ends the record too, whatever its personal part did.
    /// </summary>
    internal static class ZombieWorkerHostMovePolicy
    {
        /// <param name="onlineHost">This game hosts an online session.</param>
        /// <param name="sessionCurrent">The session the move was captured under is still the host's current one, with the same book.</param>
        /// <param name="replayCaused">The call came from an observer replay: its personal part did not run here.</param>
        /// <param name="operation">The wire operation of the move: Link, Take, PorterTake, Remove or FlowRemove.</param>
        /// <param name="outcome">
        /// The native result. <see cref="ZombieWorkerRemovalOutcome.Removed"/> means the native move completed cleanly, which is also
        /// how a successful link is passed in.
        /// </param>
        public static ZombieWorkerHostMoveDecision Decide(bool onlineHost, bool sessionCurrent, bool replayCaused, byte operation,
            ZombieWorkerRemovalOutcome outcome, long workerUniqueId, long targetUniqueId)
        {
            var none = new ZombieWorkerHostMoveDecision(false, ZombieWorkerCarrierEffect.None);
            if (!onlineHost || !sessionCurrent || outcome != ZombieWorkerRemovalOutcome.Removed || workerUniqueId <= 0L)
                return none;

            bool targetNamed = targetUniqueId > 0L ||
                targetUniqueId == ZombieWorkerWire.NoTarget && operation == ZombieWorkerWire.FlowRemoveOperation;
            if (!targetNamed)
                return none;

            ZombieWorkerCarrierEffect carrier;
            if (operation == ZombieWorkerWire.TakeOperation || operation == ZombieWorkerWire.PorterTakeOperation ||
                operation == ZombieWorkerWire.RemoveOperation || operation == ZombieWorkerWire.FlowRemoveOperation)
                carrier = ZombieWorkerCarrierEffect.Retire;
            else if (operation == ZombieWorkerWire.LinkOperation)
                carrier = ZombieWorkerCarrierEffect.None;
            else
                return none;

            return new ZombieWorkerHostMoveDecision(!replayCaused, carrier);
        }
    }

    /// <summary>What a member does with one host notice (notes FI, FL, FQ; decision 111). Anything but Apply changes nothing.</summary>
    internal enum ZombieWorkerNoticeVerdict
    {
        Apply = 0,

        /// <summary>The notice is not from the session's host.</summary>
        RefuseSender = 1,

        /// <summary>The notice names another session epoch, or this member is in no session.</summary>
        RefuseSession = 2,

        /// <summary>The notice is not newer than the last one applied in this session.</summary>
        RefuseStale = 3
    }

    /// <summary>
    /// The member's checks on a host notice (notes FI, FL, FQ; decision 111). The sender must be the session's host, the
    /// session epoch must be the member's current one, and the sequence must be above the last applied one in that session.
    /// </summary>
    internal static class ZombieWorkerMemberNoticePolicy
    {
        public static ZombieWorkerNoticeVerdict Decide(
            bool senderIsHost,
            ulong noticeSessionEpoch,
            ulong currentSessionEpoch,
            ulong noticeSequence,
            ulong lastAppliedSequence)
        {
            if (!senderIsHost)
                return ZombieWorkerNoticeVerdict.RefuseSender;
            if (currentSessionEpoch == 0UL || noticeSessionEpoch != currentSessionEpoch)
                return ZombieWorkerNoticeVerdict.RefuseSession;
            if (noticeSequence == 0UL || noticeSequence <= lastAppliedSequence)
                return ZombieWorkerNoticeVerdict.RefuseStale;
            return ZombieWorkerNoticeVerdict.Apply;
        }
    }

    /// <summary>
    /// One object or presentation step a member applies for a host notice (notes FI, FL, FQ; decision 111). The steps are the
    /// native ones of the link and take, minus every shared step: no craft starts or finishes, no counter moves, nothing is
    /// dropped. The worker's position and root active flag come from the notice itself.
    /// </summary>
    internal enum ZombieWorkerMemberStep
    {
        /// <summary>Move the worker to the notice's position.</summary>
        MoveToPlacement = 0,

        /// <summary>Set the worker's root active flag to the notice's flag.</summary>
        SetActiveFromNotice = 1,

        /// <summary>Link the worker to the workbench or mine (its link object, as DeserializeAllLinkedWorkers does).</summary>
        LinkWorkbench = 2,

        /// <summary>Clear the workbench's link object.</summary>
        UnlinkWorkbench = 3,

        /// <summary>A porter station is waiting for its worker.</summary>
        PorterWaiting = 4,

        /// <summary>A porter station has no worker.</summary>
        PorterNone = 5,

        /// <summary>The worker's is_disabled param is 0 (linked).</summary>
        ClearIsDisabled = 6,

        /// <summary>The worker's is_disabled param is 1 (in stock).</summary>
        SetIsDisabled = 7,

        /// <summary>The worker's is_disabled param is the notice's stock flag (a creation notice carries the host's copy).</summary>
        SetIsDisabledFromNotice = 8
    }

    /// <summary>The member's step list for one notice, in the native order of the link or take.</summary>
    internal static class ZombieWorkerMemberApplyPlan
    {
        private static readonly ZombieWorkerMemberStep[] LinkSteps =
        {
            ZombieWorkerMemberStep.MoveToPlacement,
            ZombieWorkerMemberStep.SetActiveFromNotice,
            ZombieWorkerMemberStep.LinkWorkbench,
            ZombieWorkerMemberStep.PorterWaiting,
            ZombieWorkerMemberStep.ClearIsDisabled
        };

        private static readonly ZombieWorkerMemberStep[] TakeSteps =
        {
            ZombieWorkerMemberStep.MoveToPlacement,
            ZombieWorkerMemberStep.SetActiveFromNotice,
            ZombieWorkerMemberStep.UnlinkWorkbench,
            ZombieWorkerMemberStep.PorterNone,
            ZombieWorkerMemberStep.SetIsDisabled
        };

        /// <summary>
        /// A creation notice: the worker's place, its root active flag and the stock flag the host's copy holds. The station
        /// takes no step: a creation links nothing.
        /// </summary>
        private static readonly ZombieWorkerMemberStep[] CreateSteps =
        {
            ZombieWorkerMemberStep.MoveToPlacement,
            ZombieWorkerMemberStep.SetActiveFromNotice,
            ZombieWorkerMemberStep.SetIsDisabledFromNotice
        };

        /// <summary>The steps for a creation, link, take, porter take or removal notice. Null for any other operation.</summary>
        public static ZombieWorkerMemberStep[] For(byte operation)
        {
            if (operation == ZombieWorkerWire.CreateOperation)
                return (ZombieWorkerMemberStep[])CreateSteps.Clone();
            if (operation == ZombieWorkerWire.LinkOperation)
                return (ZombieWorkerMemberStep[])LinkSteps.Clone();
            // A porter take has the take's steps: the station is a porter station, so PorterNone applies to it (notes FU).
            // A removal unlinks the workbench and sets the worker to stock, as the take does (notes FU).
            if (operation == ZombieWorkerWire.TakeOperation || operation == ZombieWorkerWire.PorterTakeOperation ||
                operation == ZombieWorkerWire.RemoveOperation || operation == ZombieWorkerWire.FlowRemoveOperation)
                return (ZombieWorkerMemberStep[])TakeSteps.Clone();
            return null;
        }
    }

    /// <summary>
    /// The member's waiting rules for a host notice or a join state whose worker or object does not resolve yet (slice
    /// f-zombie-z4a). The host's spawn, its registry snapshot and the notice travel on separate lanes, so a creation notice can
    /// arrive first. Such a notice waits, and nothing else is ever held: a link or take notice that does not resolve is skipped.
    /// </summary>
    internal static class ZombieWorkerWaitPolicy
    {
        /// <summary>Seconds a waiting creation notice or join state is kept before it is dropped.</summary>
        public const float MaxWaitSeconds = 60f;

        /// <summary>Only a creation notice waits. Its worker is spawned by the host before the notice is sent.</summary>
        public static bool MayWait(byte operation)
        {
            return operation == ZombieWorkerWire.CreateOperation;
        }

        /// <summary>True while a waiting entry queued at <paramref name="queuedAt"/> is still inside its window.</summary>
        public static bool StillWaiting(float queuedAt, float now)
        {
            return now >= queuedAt && now - queuedAt <= MaxWaitSeconds;
        }

        /// <summary>
        /// The worker-side link of a join state. The worker names the bench the host links it to (0 for none). The worker's
        /// linked-bench reference is set only when that bench already links this worker, so nothing new is invented on a joiner.
        /// </summary>
        public static bool WorkerLinksBench(long benchUniqueId, long benchLinkedWorkerUniqueId, long workerUniqueId)
        {
            return benchUniqueId > 0L && workerUniqueId > 0L && benchLinkedWorkerUniqueId == workerUniqueId;
        }
    }

    /// <summary>
    /// The requester's part after the host's answer (notes FI, FL; decision 111). The host applies the shared steps once;
    /// the requester applies only its own overhead slot, and only when the host granted the request.
    /// </summary>
    internal static class ZombieWorkerRequesterPolicy
    {
        /// <summary>True when the answer is the grant. A refusal, or no answer, changes nothing on the requester.</summary>
        public static bool GrantApplies(byte code)
        {
            return code == ZombieWorkerWire.GrantedCode;
        }

        /// <summary>
        /// A granted link clears the requester's overhead item only when that item still holds the granted worker. A
        /// different or empty overhead item is left as it is.
        /// </summary>
        public static bool LinkClearsOverhead(bool overheadIsWorkingZombie, long overheadWorkerId, long grantedWorkerId)
        {
            return overheadIsWorkingZombie && grantedWorkerId > 0L && overheadWorkerId == grantedWorkerId;
        }

        /// <summary>A granted take builds the requester's overhead item only when the worker's item can be built.</summary>
        public static bool TakeBuildsOverhead(long grantedWorkerId, bool itemBuilt)
        {
            return grantedWorkerId > 0L && itemBuilt;
        }
    }
}
