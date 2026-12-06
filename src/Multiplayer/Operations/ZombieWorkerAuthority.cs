using System;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live reads and its one write for worker.zombie:v1 (notes FI, FL, FM). Production reads the station and
    /// the craft lease from CraftSync and the craft definitions, and starts the script on the host's copy. The tests
    /// supply a fake.
    /// </summary>
    internal interface IZombieWorkerStations
    {
        /// <summary>True while the sender holds the station's craft lease on the host.</summary>
        bool HoldsCraftLease(ulong senderSteamId, long stationUniqueId, float now);

        /// <summary>
        /// Reads the station's current craft ID on the host's copy (null when it runs no craft). False when the object
        /// does not resolve as a craft station.
        /// </summary>
        bool TryReadStationCraft(long stationUniqueId, out string currentCraftId);

        /// <summary>The end script a craft definition names. False when the craft does not resolve.</summary>
        bool TryReadEndScript(string craftId, out string endScript);

        /// <summary>
        /// Starts the script with the station as owner, once, on the host's copy, in the on-behalf scope. True only
        /// when the host's copy started it. The native script is asynchronous; <paramref name="onCreated"/> runs from that
        /// exact script's native completion callback, after its worker-creation nodes have finished. The immediate result is
        /// empty for the live implementation.
        /// </summary>
        bool TryRunOnBehalf(long stationUniqueId, string scriptName, Action<ZombieWorkerCreated> onCreated,
            out ZombieWorkerCreated created);
    }

    /// <summary>
    /// The host's live reads and its shared-part writes for worker.zombie:v1 Link and Take (notes FI, FL; decision 111).
    /// The host's copy runs only the shared steps (the worker's place in the workbench or mine, its craft start and the
    /// mine's counter for a link; the worker's removal to stock and the bench's craft completion for a take). The
    /// requester's overhead item and inventory are never touched by these seams. A composition whose stations do not
    /// implement this interface refuses every link and take.
    /// </summary>
    internal interface IZombieWorkerLinkStations
    {
        /// <summary>
        /// Reads a workbench or mine on the host's copy: whether it takes a zombie, and its linked worker's unique ID
        /// (0 when it has none). False when the object does not resolve.
        /// </summary>
        bool TryReadTarget(long targetUniqueId, out bool takesZombie, out long linkedWorkerUniqueId);

        /// <summary>
        /// Reads a worker on the host's copy: whether it is in stock (disabled) and linked nowhere. False when the worker
        /// does not resolve.
        /// </summary>
        bool TryReadWorker(long workerUniqueId, out bool inStock, out bool linkedNowhere);

        /// <summary>Runs a link's shared steps once on the host's copy. True only when the host's copy did them.</summary>
        bool TryLinkOnHost(long targetUniqueId, long workerUniqueId);

        /// <summary>Runs a take's shared steps once on the host's copy. True only when the host's copy did them.</summary>
        bool TryTakeOnHost(long targetUniqueId, long workerUniqueId);

        /// <summary>
        /// Reads a porter station on the host's copy: its linked worker's unique ID (0 when it has none). False when the object
        /// does not resolve as a porter station (notes FU).
        /// </summary>
        bool TryReadPorterStation(long stationUniqueId, out long linkedWorkerUniqueId);

        /// <summary>
        /// Runs a porter take's shared steps once on the host's copy: the backpack is emptied first, the worker goes to stock,
        /// and the backpack's items drop at the station (notes FU). True only when the host's copy did them.
        /// </summary>
        bool TryPorterTakeOnHost(long stationUniqueId, long workerUniqueId);

        /// <summary>
        /// Runs a removal's shared steps once on the host's copy, as the native StartRemovalCraft orders them: the worker's
        /// ground item drops at the target, then the worker goes to stock (RemoveZombieWorkerToStock, with the backpack rule
        /// of notes FU). True only when the host's copy did them (notes FU).
        /// </summary>
        bool TryRemoveOnHost(long targetUniqueId, long workerUniqueId);

        /// <summary>
        /// Reads a worker for an unlinked removal on the host's copy: whether it is a zombie worker, whether it is enabled
        /// (is_disabled not set) and whether it links no bench. False when the worker does not resolve (notes GD).
        /// </summary>
        bool TryReadUnlinkedWorker(long workerUniqueId, out bool isZombieWorker, out bool enabled, out bool linksNoBench);

        /// <summary>
        /// Runs an unlinked removal once on the host's copy: the native removal with no bench, to the default destroy point
        /// (decision 111; notes GD). True only when the host's copy did it.
        /// </summary>
        bool TryRemoveUnlinkedOnHost(long workerUniqueId);

        /// <summary>
        /// Runs a flow node's removal of a linked worker once on the host's copy: the native removal semantics only, with the
        /// porter-only backpack rule and no ground drop (notes GD). True only when the host's copy did it.
        /// </summary>
        bool TryFlowRemoveOnHost(long targetUniqueId, long workerUniqueId);

        /// <summary>
        /// Reads the worker's root active flag and position on the host's copy, after its shared steps (the host's notice
        /// carries them). False when the worker does not resolve.
        /// </summary>
        bool TryReadPlacement(long workerUniqueId, out ZombieWorkerPlacement placement);
    }

    /// <summary>
    /// Optional richer result for native removals to stock. Implementations that can distinguish a post-entry exception from
    /// a clean refusal let the authority retain a session-bound uncertainty marker instead of issuing a retryable rejection.
    /// </summary>
    internal interface IZombieWorkerRemovalOutcomeStations
    {
        ZombieWorkerRemovalOutcome TryTakeOnHostOutcome(long targetUniqueId, long workerUniqueId);
        ZombieWorkerRemovalOutcome TryPorterTakeOnHostOutcome(long stationUniqueId, long workerUniqueId);
        ZombieWorkerRemovalOutcome TryRemoveOnHostOutcome(long targetUniqueId, long workerUniqueId);
        ZombieWorkerRemovalOutcome TryRemoveUnlinkedOnHostOutcome(long workerUniqueId);
        ZombieWorkerRemovalOutcome TryFlowRemoveOnHostOutcome(long targetUniqueId, long workerUniqueId);
    }

    /// <summary>Optional live identity seam for binding interrupted native removals to one exact station lifetime.</summary>
    internal interface IZombieWorkerRemovalTargetIdentity
    {
        bool TryReadRemovalTargetIdentity(long targetUniqueId, out object targetIdentity);
    }

    /// <summary>
    /// The graphs that create a crafted zombie (the ones that hold Flow_SpawnNewWorker, StoryInventory/graph-manifest.json).
    /// Only on_new_zombie_crafted is started by a craft's end script (zombie_craft). on_craft_finished_steep_yellow_bl_R
    /// is started by an object's script_after_hp_0 and body_spawn by an object's interaction_1.script, so no craft
    /// completion starts them. Their personal parts are listed here from the graph assets.
    /// </summary>
    internal static class ZombieWorkerCreationGraphs
    {
        public const string NewZombieCrafted = "on_new_zombie_crafted";
        public const string BodySpawn = "body_spawn";
        public const string SteepYellowBlockageR = "on_craft_finished_steep_yellow_bl_R";

        public static bool IsCreationGraph(string scriptName)
        {
            return scriptName == NewZombieCrafted || scriptName == BodySpawn || scriptName == SteepYellowBlockageR;
        }

        /// <summary>
        /// True when the member's hold may hold this script: the member applies the personal part itself and sends the
        /// creation. body_spawn is held out: its personal part (dialogue rewards and prices on the player) runs from an
        /// object's interaction, which this slice does not hold.
        /// </summary>
        public static bool IsHoldable(string scriptName)
        {
            return scriptName == NewZombieCrafted || scriptName == SteepYellowBlockageR;
        }

        /// <summary>
        /// on_new_zombie_crafted's only personal node is Flow_PlayerEnable(true) on the crafter's own player. Every other
        /// step writes shared state (cur_bodies_count is a campaign key) and runs on the host.
        /// </summary>
        public static bool HasPlayerEnable(string scriptName)
        {
            return scriptName == NewZombieCrafted;
        }
    }

    /// <summary>The pure rules of the member's hold (notes FM and its correction).</summary>
    internal static class ZombieWorkerHoldPolicy
    {
        /// <summary>
        /// The member holds a native start only inside an active native craft completion on a member's game, when the
        /// start names the station's own end script in the form it is written (plain, or "g:" for a global start), and
        /// the script is a holdable creation graph.
        /// </summary>
        public static bool ShouldHold(
            bool memberSession,
            bool completionActive,
            string currentEndScript,
            string writtenEndScript,
            string scriptName)
        {
            if (!memberSession || !completionActive || string.IsNullOrEmpty(currentEndScript) || string.IsNullOrEmpty(writtenEndScript))
                return false;
            if (currentEndScript != writtenEndScript)
                return false;
            return ZombieWorkerCreationGraphs.IsHoldable(scriptName);
        }
    }

    /// <summary>The pure rule of the host's on-behalf scope: a personal node is skipped only inside an on-behalf run (notes FM).</summary>
    internal static class ZombieWorkerOnBehalfPolicy
    {
        /// <summary>
        /// True when the native player-enable write is caused by a marked on-behalf instance: in an on-behalf run the
        /// host never enables or disables its own player. Every other caller runs as it does.
        /// </summary>
        public static bool SkipsPersonalNode(bool onBehalfCaused)
        {
            return onBehalfCaused;
        }
    }

    /// <summary>
    /// The host's decision for one creation (notes FI, FL, FM). The sender must hold the station's craft lease and have a
    /// craft running that names the script, or the host must have a live completion token for the sender's craft at
    /// that station that names the script. The script must be a creation graph. A granted creation runs once on the
    /// host's copy, and its answer is recorded: a resend is answered from the record. A refusal changes nothing.
    /// </summary>
    internal static class ZombieWorkerAuthority
    {
        /// <summary>
        /// Decides one Create. True when the creation is granted now or was granted before (answered from its record).
        /// False, with nothing changed, when it is refused.
        /// </summary>
        internal static bool TryCreate(
            ZombieWorkerBook book,
            IZombieWorkerStations stations,
            ulong senderSteamId,
            long stationUniqueId,
            string scriptName,
            ulong nonce,
            float now)
        {
            return TryCreate(book, stations, senderSteamId, stationUniqueId, scriptName, nonce, now,
                out bool _, out ZombieWorkerCreated _, null);
        }

        /// <summary>
        /// The same decision as <see cref="TryCreate(ZombieWorkerBook, IZombieWorkerStations, ulong, long, string, ulong, float)"/>,
        /// and it reports whether the answer came from the record (<paramref name="replay"/>) and, for a granted creation that ran
        /// now, the worker it created (<paramref name="created"/>). A replay creates nothing and reports an empty creation.
        /// </summary>
        internal static bool TryCreate(
            ZombieWorkerBook book,
            IZombieWorkerStations stations,
            ulong senderSteamId,
            long stationUniqueId,
            string scriptName,
            ulong nonce,
            float now,
            out bool replay,
            out ZombieWorkerCreated created)
        {
            return TryCreate(book, stations, senderSteamId, stationUniqueId, scriptName, nonce, now,
                out replay, out created, null);
        }

        /// <summary>
        /// Same as the result-reporting overload, but binds the eventual native worker to the exact admitted actor, station and
        /// operation through <paramref name="onCreated"/>.
        /// </summary>
        internal static bool TryCreate(
            ZombieWorkerBook book,
            IZombieWorkerStations stations,
            ulong senderSteamId,
            long stationUniqueId,
            string scriptName,
            ulong nonce,
            float now,
            out bool replay,
            out ZombieWorkerCreated created,
            Action<ZombieWorkerCreated> onCreated)
        {
            replay = false;
            created = default(ZombieWorkerCreated);
            if (book == null || stations == null || senderSteamId == 0UL || stationUniqueId <= 0L || nonce == 0UL ||
                !ZombieWorkerCreationGraphs.IsCreationGraph(scriptName))
                return false;

            // A resend of a granted creation is answered from its record: nothing runs again.
            if (book.TryGetRecord(senderSteamId, stationUniqueId, nonce, out byte _))
            {
                replay = true;
                return true;
            }

            if (!ProvesCraftEnd(book, stations, senderSteamId, stationUniqueId, scriptName, now, out bool viaToken))
                return false;
            bool viaLease = !viaToken;

            if (!stations.TryRunOnBehalf(stationUniqueId, scriptName, onCreated, out created))
                return false;

            if (viaToken)
            {
                book.TakeToken(senderSteamId, stationUniqueId, now);
            }
            else
            {
                book.OpenCreation(senderSteamId, stationUniqueId, now);
            }

            book.TryRecord(senderSteamId, stationUniqueId, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Read-only proof that the sender's craft completion at the station names the script (notes FM, FW; decision 113).
        /// Either the book holds the sender's just-finished completion token that names it (viaToken is true), or the sender
        /// holds the station's craft lease while the station's current craft names it and the book has room for one more
        /// completion. Nothing is written here.
        /// </summary>
        internal static bool ProvesCraftEnd(
            ZombieWorkerBook book,
            IZombieWorkerStations stations,
            ulong senderSteamId,
            long stationUniqueId,
            string scriptName,
            float now,
            out bool viaToken)
        {
            viaToken = false;
            if (book == null || stations == null || string.IsNullOrEmpty(scriptName) ||
                !stations.TryReadStationCraft(stationUniqueId, out string currentCraftId))
                return false;

            viaToken = book.TryPeekToken(senderSteamId, stationUniqueId, now, out string finishedCraftId) &&
                stations.TryReadEndScript(finishedCraftId, out string finishedScript) && finishedScript == scriptName;
            if (viaToken)
                return true;

            return !string.IsNullOrEmpty(currentCraftId) &&
                stations.HoldsCraftLease(senderSteamId, stationUniqueId, now) &&
                stations.TryReadEndScript(currentCraftId, out string currentScript) && currentScript == scriptName &&
                book.CanOpenCreation(senderSteamId, stationUniqueId, now);
        }

        /// <summary>The record key of a link or take on a target: negated, so it never meets a create's record.</summary>
        internal static long LinkRecordKey(long targetUniqueId)
        {
            return -targetUniqueId;
        }

        /// <summary>
        /// The record key of an unlinked removal. It is zero: a target is above zero, so its key is below zero, and a station
        /// (a create's key) is above zero. The nonce tells the requests apart.
        /// </summary>
        internal const long UnlinkedRemovalRecordKey = 0L;

        /// <summary>
        /// Decides one Link: a member's overhead worker goes into a workbench or mine that takes a zombie and has none. The
        /// worker must be in stock and linked nowhere, and when the host holds a carrier record for it, only that carrier
        /// may link it. A granted link runs once on the host's copy; a resend is answered from its record.
        /// </summary>
        internal static bool TryLink(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            if (!ValidLinkRequest(book, stations, senderSteamId, targetUniqueId, workerUniqueId, nonce))
                return false;

            // Link and take records share one book; the target's ID is negated so they never meet a create's record.
            long recordKey = LinkRecordKey(targetUniqueId);
            if (book.TryGetRecord(senderSteamId, recordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadTarget(targetUniqueId, out bool takesZombie, out long linkedWorker) ||
                !takesZombie || linkedWorker != 0L)
                return false;
            if (!stations.TryReadWorker(workerUniqueId, out bool inStock, out bool linkedNowhere) ||
                !inStock || !linkedNowhere)
                return false;
            if (book.TryGetCarrier(workerUniqueId, out ulong carrier) && carrier != senderSteamId)
                return false;

            if (!stations.TryLinkOnHost(targetUniqueId, workerUniqueId))
                return false;

            book.TryRecord(senderSteamId, recordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Decides one Take: the named worker must be the target's linked worker. A granted take runs once on the host's
        /// copy, records the requester as the worker's carrier, and is answered from its record on a resend.
        /// </summary>
        internal static bool TryTake(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            if (!ValidLinkRequest(book, stations, senderSteamId, targetUniqueId, workerUniqueId, nonce))
                return false;

            long recordKey = LinkRecordKey(targetUniqueId);
            if (book.TryGetRecord(senderSteamId, recordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadTarget(targetUniqueId, out bool _, out long linkedWorker) || linkedWorker != workerUniqueId)
                return false;

            IZombieWorkerRemovalOutcomeStations outcomeStations = stations as IZombieWorkerRemovalOutcomeStations;
            if (!TryRunNativeRemoval(book, stations, senderSteamId, targetUniqueId, workerUniqueId,
                    ZombieWorkerWire.TakeOperation,
                    outcomeStations == null ? null : (Func<ZombieWorkerRemovalOutcome>)(() =>
                        outcomeStations.TryTakeOnHostOutcome(targetUniqueId, workerUniqueId)),
                    () => stations.TryTakeOnHost(targetUniqueId, workerUniqueId)))
                return false;

            book.SetCarrier(workerUniqueId, senderSteamId);
            book.TryRecord(senderSteamId, recordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Decides one porter take (notes FU): the target must be a porter station whose linked worker is the named one. A
        /// granted take runs once on the host's copy, records the requester as the worker's carrier, and is answered from its
        /// record on a resend. The carrier record is written as a take writes it; a link still needs its carrier.
        /// </summary>
        internal static bool TryPorterTake(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long stationUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            if (!ValidLinkRequest(book, stations, senderSteamId, stationUniqueId, workerUniqueId, nonce))
                return false;

            long recordKey = LinkRecordKey(stationUniqueId);
            if (book.TryGetRecord(senderSteamId, recordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadPorterStation(stationUniqueId, out long linkedWorker) || linkedWorker != workerUniqueId)
                return false;

            IZombieWorkerRemovalOutcomeStations outcomeStations = stations as IZombieWorkerRemovalOutcomeStations;
            if (!TryRunNativeRemoval(book, stations, senderSteamId, stationUniqueId, workerUniqueId,
                    ZombieWorkerWire.PorterTakeOperation,
                    outcomeStations == null ? null : (Func<ZombieWorkerRemovalOutcome>)(() =>
                        outcomeStations.TryPorterTakeOnHostOutcome(stationUniqueId, workerUniqueId)),
                    () => stations.TryPorterTakeOnHost(stationUniqueId, workerUniqueId)))
                return false;

            book.SetCarrier(workerUniqueId, senderSteamId);
            book.TryRecord(senderSteamId, recordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Decides one craft removal (notes FU, operation 5): the named worker must be the target's linked worker. A granted
        /// removal runs once on the host's copy, with the craft's ground drop, ends the worker's carrier record (the worker is in
        /// stock again, so the next player to pick it up may link it) and is answered from its record on a resend. A resend, a
        /// refusal and an interrupted removal end no record.
        /// </summary>
        internal static bool TryRemove(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            if (!ValidLinkRequest(book, stations, senderSteamId, targetUniqueId, workerUniqueId, nonce))
                return false;

            long recordKey = LinkRecordKey(targetUniqueId);
            if (book.TryGetRecord(senderSteamId, recordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadTarget(targetUniqueId, out bool _, out long linkedWorker) || linkedWorker != workerUniqueId)
                return false;

            IZombieWorkerRemovalOutcomeStations outcomeStations = stations as IZombieWorkerRemovalOutcomeStations;
            if (!TryRunNativeRemoval(book, stations, senderSteamId, targetUniqueId, workerUniqueId,
                    ZombieWorkerWire.RemoveOperation,
                    outcomeStations == null ? null : (Func<ZombieWorkerRemovalOutcome>)(() =>
                        outcomeStations.TryRemoveOnHostOutcome(targetUniqueId, workerUniqueId)),
                    () => stations.TryRemoveOnHost(targetUniqueId, workerUniqueId)))
                return false;

            book.RetireCarrier(workerUniqueId);
            book.TryRecord(senderSteamId, recordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Decides one flow removal of a linked worker (notes GD; decision 111; operation 6). Like the craft removal it runs once
        /// and is answered from its record, but it runs the native removal only, with no ground drop.
        /// </summary>
        internal static bool TryFlowRemove(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            if (!ValidLinkRequest(book, stations, senderSteamId, targetUniqueId, workerUniqueId, nonce))
                return false;

            long recordKey = LinkRecordKey(targetUniqueId);
            if (book.TryGetRecord(senderSteamId, recordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadTarget(targetUniqueId, out bool _, out long linkedWorker) || linkedWorker != workerUniqueId)
                return false;

            IZombieWorkerRemovalOutcomeStations outcomeStations = stations as IZombieWorkerRemovalOutcomeStations;
            if (!TryRunNativeRemoval(book, stations, senderSteamId, targetUniqueId, workerUniqueId,
                    ZombieWorkerWire.FlowRemoveOperation,
                    outcomeStations == null ? null : (Func<ZombieWorkerRemovalOutcome>)(() =>
                        outcomeStations.TryFlowRemoveOnHostOutcome(targetUniqueId, workerUniqueId)),
                    () => stations.TryFlowRemoveOnHost(targetUniqueId, workerUniqueId)))
                return false;

            book.RetireCarrier(workerUniqueId);
            book.TryRecord(senderSteamId, recordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        /// <summary>
        /// Decides one unlinked removal (notes GD; decision 111): a guest's flow node removed a worker that no bench links. The
        /// host checks the worker: it is a zombie worker, it is enabled (is_disabled not set) and it links no bench. A granted
        /// removal runs once, with the default destroy point; a resend is answered from its record, and a second request for a
        /// worker already in stock runs nothing.
        /// </summary>
        internal static bool TryRemoveUnlinked(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long workerUniqueId,
            ulong nonce)
        {
            if (book == null || stations == null || senderSteamId == 0UL || workerUniqueId <= 0L || nonce == 0UL)
                return false;

            if (book.TryGetRecord(senderSteamId, UnlinkedRemovalRecordKey, nonce, out byte _))
                return true;
            if (book.IsWorkerRemovalUncertain(workerUniqueId))
                return false;

            if (!stations.TryReadUnlinkedWorker(workerUniqueId, out bool isZombieWorker, out bool enabled, out bool linksNoBench) ||
                !ZombieWorkerLinkTakeMutationPolicy.UnlinkedRemovalMayRun(isZombieWorker, enabled, linksNoBench))
                return false;

            IZombieWorkerRemovalOutcomeStations outcomeStations = stations as IZombieWorkerRemovalOutcomeStations;
            if (!TryRunNativeRemoval(book, stations, senderSteamId, UnlinkedRemovalRecordKey, workerUniqueId,
                    ZombieWorkerWire.FlowRemoveOperation,
                    outcomeStations == null ? null : (Func<ZombieWorkerRemovalOutcome>)(() =>
                        outcomeStations.TryRemoveUnlinkedOnHostOutcome(workerUniqueId)),
                    () => stations.TryRemoveUnlinkedOnHost(workerUniqueId)))
                return false;

            book.RetireCarrier(workerUniqueId);
            book.TryRecord(senderSteamId, UnlinkedRemovalRecordKey, nonce, ZombieWorkerWire.GrantedCode);
            return true;
        }

        private static bool ValidLinkRequest(
            ZombieWorkerBook book,
            IZombieWorkerLinkStations stations,
            ulong senderSteamId,
            long targetUniqueId,
            long workerUniqueId,
            ulong nonce)
        {
            return book != null && stations != null && senderSteamId != 0UL && targetUniqueId > 0L &&
                workerUniqueId > 0L && nonce != 0UL;
        }

        private static bool TryRunNativeRemoval(ZombieWorkerBook book, IZombieWorkerLinkStations stations,
            ulong actorSteamId, long targetUniqueId,
            long workerUniqueId, byte operation, Func<ZombieWorkerRemovalOutcome> runWithOutcome, Func<bool> runLegacy)
        {
            object targetIdentity = null;
            if (targetUniqueId > 0L && stations is IZombieWorkerRemovalTargetIdentity identityReader &&
                !identityReader.TryReadRemovalTargetIdentity(targetUniqueId, out targetIdentity))
                return false;
            if (book == null || !book.TryBeginWorkerMutation(actorSteamId, targetUniqueId, workerUniqueId,
                    operation, targetIdentity, out ZombieWorkerBook.WorkerMutationLease mutation))
                return false;

            ZombieWorkerRemovalOutcome outcome;
            using (mutation)
            {
                try
                {
                    outcome = runWithOutcome != null
                        ? runWithOutcome()
                        : runLegacy != null && runLegacy()
                            ? ZombieWorkerRemovalOutcome.Removed
                            : ZombieWorkerRemovalOutcome.Refused;
                }
                catch (Exception)
                {
                    outcome = ZombieWorkerRemovalOutcome.Interrupted;
                }
                mutation.Complete(outcome);
            }

            if (outcome == ZombieWorkerRemovalOutcome.Interrupted)
            {
                return false;
            }
            return outcome == ZombieWorkerRemovalOutcome.Removed;
        }
    }
}
