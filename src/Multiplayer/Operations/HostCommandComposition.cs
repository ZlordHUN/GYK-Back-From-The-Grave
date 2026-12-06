using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Why a host command composition was not built. Zero is not a value.
    /// </summary>
    public enum HostCommandCompositionFailure : byte
    {
        None = 0,
        InvalidSessionEpoch = 1,
        InvalidLocalActor = 2,
        HeadLedgerRefused = 3,
        LocalActorRefused = 4,

        /// <summary>A registered route has no catalog row, so the table would not describe what runs.</summary>
        RouteRowMissing = 5,

        /// <summary>The registry refused a route, or it was not registered before the table froze.</summary>
        RouteRegistrationRefused = 6
    }

    /// <summary>
    /// The one place that builds the host-command path in the running mod: the
    /// route registry, the session head ledger, the rate limiter and the
    /// dispatcher. The host begins a composition when its session binding is
    /// created and ends it when the lobby session is cleared. Each admitted
    /// peer is added to the head ledger, and a departed peer is released
    /// through the shared peer-record hub.
    ///
    /// Ten routes are registered: the station lease (craft.station:lease:v1),
    /// which decides on the live lane's facts and holds no writer, the two
    /// quest lifecycle routes (quest.start:v1 and quest.end:v1), the quest task
    /// update (quest.task-state:v1), the technology purchase
    /// (technology.purchase:v1), which decides on the host's technology facts
    /// and applies a committed unlock once, the confirmation of a shared
    /// technology popup (technology.popup:confirm:v1), which decides against the
    /// popups the host holds open, and the GameLogics request
    /// (gamelogics.request:v1), which applies a member's logic call once on the
    /// host, the vendor trade lease (vendor.trade:lease:v1), the ordinary-death
    /// penalty receipt (death.penalty-receipt:v1), which the host records once per
    /// death in an in-session ledger, and the ordinary sermon start
    /// (sermon.start:v1), which the host decides once per church and week. The quest routes decide against the
    /// host-local quest ledger, which is rebuilt from the host's quest lists
    /// (QuestLifecycleLegacyProjection), and a committed command is applied to
    /// the host's game once through the route's effects. Every other frame is
    /// refused as an unknown handler. Clients build no composition. A departed
    /// peer's started or ending quest is aborted. The composition also owns the
    /// session's script operations (<see cref="ScriptOperations"/>): one script
    /// ledger whose scripts close when their player's admission departs, the
    /// world is replaced or the session ends. Nothing opens a script yet.
    /// Nothing here is sent on the wire.
    /// </summary>
    public sealed class HostCommandComposition
    {
        /// <summary>
        /// The seed of every per-session head: the campaign head and each
        /// admitted actor's character head start at this value (decision D1).
        /// </summary>
        public const ulong SeedRevision = 1UL;

        private static HostCommandComposition current
        {
            get { return HostCommandSingletons.Active.Composition; }
            set { HostCommandSingletons.Active.Composition = value; }
        }
        private static bool startupLineReported;

        private readonly HostCommandHandlerRegistry registry;
        private readonly ActorOperationHeadLedger heads;
        private readonly HostCommandRateLimiter limiter;
        private readonly HostCommandHeadsQueryAnswerer headsQueries;
        private readonly HostCommandDispatcher dispatcher;
        private readonly HostCommandLeaseHold leaseHold;
        private readonly HostCommandHostReceiver receiver;
        private readonly PeerRecords records;
        private readonly QuestLedgerSlot quests;
        private readonly PlayerDeathLedger deaths;

        // Decision 77: the host's vendor trade leases. Their clock is the host's
        // tick, in seconds, so a departed peer's leases end on the same clock.
        private readonly VendorTradeLeaseBook vendorLeases;
        private float vendorClockSeconds;

        // Decision 78: the host's ordinary sermon starts of this session (sermon.start:v1).
        private readonly SermonStartBook sermonStarts;

        // Notes FG: the host's tavern settlements of this session (tavern.settlement:v1), and the campaign part they run.
        private readonly TavernSettlementBook tavernSettlements;
        private readonly ITavernSettlementEffects tavernEffects;

        // Notes FI, FL, FM (decision 111): the host's crafted-zombie creations of this session (worker.zombie:v1).
        private readonly ZombieWorkerBook zombieWorkers;

        // Note GB (decisions 106, 111, 113): the host's book of reviewed object-graph runs (graph.onbehalf:v1).
        private readonly GraphOnBehalfBook graphOnBehalves;

        // Decisions 89-92: the host's session-only book for guest-started scenes (scene.start:v1).
        private readonly SceneStartBook sceneStarts;

        // Decisions 90 and CS: the host's session-only ledger of accepted scene writes (scene.write:v1).
        private readonly SceneWriteLedger sceneWrites;

        // Phase C script operations: the host session's script ledger, its authority snapshot and its release hooks.
        // Nothing opens a root on it yet.
        private readonly ScriptOperationHost scriptOperations;

        private HostCommandComposition(
            HostCommandHandlerRegistry registry,
            ActorOperationHeadLedger heads,
            HostCommandRateLimiter limiter,
            HostCommandHeadsQueryAnswerer headsQueries,
            HostCommandDispatcher dispatcher,
            HostCommandLeaseHold leaseHold,
            QuestLedgerSlot quests,
            VendorTradeLeaseBook vendorBook,
            PlayerDeathLedger deaths,
            SermonStartBook sermonBook,
            SceneStartBook sceneBook,
            SceneWriteLedger sceneWriteLedger,
            TavernSettlementBook tavernBook,
            ITavernSettlementEffects tavernEffectsSource,
            ZombieWorkerBook zombieBook,
            GraphOnBehalfBook graphBook,
            ScriptOperationHost scriptHost)
        {
            this.registry = registry;
            this.heads = heads;
            this.limiter = limiter;
            this.headsQueries = headsQueries;
            this.dispatcher = dispatcher;
            this.leaseHold = leaseHold;
            this.quests = quests;
            vendorLeases = vendorBook ?? throw new ArgumentNullException(nameof(vendorBook));
            this.deaths = deaths ?? throw new ArgumentNullException(nameof(deaths));
            sermonStarts = sermonBook ?? throw new ArgumentNullException(nameof(sermonBook));
            sceneStarts = sceneBook ?? throw new ArgumentNullException(nameof(sceneBook));
            sceneWrites = sceneWriteLedger ?? throw new ArgumentNullException(nameof(sceneWriteLedger));
            tavernSettlements = tavernBook ?? throw new ArgumentNullException(nameof(tavernBook));
            tavernEffects = tavernEffectsSource;
            zombieWorkers = zombieBook ?? throw new ArgumentNullException(nameof(zombieBook));
            graphOnBehalves = graphBook ?? throw new ArgumentNullException(nameof(graphBook));
            scriptOperations = scriptHost ?? throw new ArgumentNullException(nameof(scriptHost));
            receiver =new HostCommandHostReceiver(dispatcher, heads, headsQueries, leaseHold);
            records = new PeerRecords(this);
        }

        /// <summary>The composition of the current host session, or null.</summary>
        public static HostCommandComposition Current => current;

        public HostCommandDispatcher Dispatcher => dispatcher;

        /// <summary>
        /// The host's receive side for opcode 130: admission, decode, dispatch
        /// and the one reply. Only the host holds a composition, so a client
        /// has no receiver to call.
        /// </summary>
        public HostCommandHostReceiver Receiver => receiver;

        public HostCommandHandlerRegistry Registry => registry;

        /// <summary>
        /// The station lease's save-cut hold of this session (decision AK). It
        /// is internal: the composition's receiver and its tick use it.
        /// </summary>
        internal HostCommandLeaseHold LeaseHold => leaseHold;

        /// <summary>
        /// Dispatch the lease frames held for the item hold, once the hold is off.
        /// The host calls it once per frame. Nothing is sent while the hold is on.
        /// </summary>
        public void TickLeaseHold(long nowTicks)
        {
            vendorClockSeconds = nowTicks / 10000000f;
            leaseHold.Drain(nowTicks);
        }

        /// <summary>The host's vendor trade leases of this session (decision 77).</summary>
        internal VendorTradeLeaseBook VendorLeases => vendorLeases;

        /// <summary>The host's record of ordinary deaths in this session (owner decision 82).</summary>
        internal PlayerDeathLedger Deaths => deaths;

        // Campaign restoration borrows the death ledger only from the active composition of this exact host epoch.
        internal bool IsCurrentFor(ActorOperationSessionBinding session) =>
            session != null && ReferenceEquals(Current, this) &&
            session.Role == ActorOperationSessionRole.Host && session.LocalActorSteamId != 0UL &&
            session.LocalActorSteamId == session.HostSteamId &&
            heads.CurrentSessionEpoch == session.Epoch &&
            heads.TryGetHeads(session.LocalActorSteamId, out _, out _);

        /// <summary>The host's ordinary sermon starts of this session (decision 78).</summary>
        internal SermonStartBook SermonStarts => sermonStarts;

        /// <summary>The host's guest-started scene book of this session (decisions 89-92).</summary>
        internal SceneStartBook SceneStarts => sceneStarts;

        internal SceneWriteLedger SceneWrites => sceneWrites;

        /// <summary>The host's tavern settlements of this session (notes FG).</summary>
        internal TavernSettlementBook TavernSettlements => tavernSettlements;

        /// <summary>The campaign part of a tavern settlement, run once on the host's copy (notes FG).</summary>
        internal ITavernSettlementEffects TavernEffects => tavernEffects;

        /// <summary>The host's crafted-zombie creations of this session (notes FI, FL, FM).</summary>
        internal ZombieWorkerBook ZombieWorkers => zombieWorkers;

        internal ulong SessionEpoch => zombieWorkers.SessionEpoch;

        internal ulong LocalActorSteamId => zombieWorkers.HostActorSteamId;

        internal GraphOnBehalfBook GraphOnBehalves => graphOnBehalves;

        /// <summary>The host session's script ledger and its release hooks (Phase C). Nothing opens a root yet.</summary>
        internal ScriptOperationHost ScriptOperations => scriptOperations;

        public ActorOperationHeadLedger Heads => heads;

        /// <summary>The host-local quest ledger the quest routes decide against.</summary>
        internal QuestLifecycleLedger Quests => quests.Ledger;

        /// <summary>
        /// Records a task state the host's game set natively, in the host-local ledger, as host-originated. The NPC is
        /// met first when the ledger does not hold it as met (native SetTaskState does the same). Idempotent: a state
        /// the ledger already holds is answered unchanged. False when no composition is current, or the ledger refuses.
        /// </summary>
        internal static bool RecordHostNativeQuestTask(string npcId, string taskId, QuestTaskState state)
        {
            HostCommandComposition composition = current;
            return composition != null && composition.RecordHostNativeTask(npcId, taskId, state);
        }

        private bool RecordHostNativeTask(string npcId, string taskId, QuestTaskState state)
        {
            QuestLifecycleLedger ledger = quests.Ledger;
            if (!ledger.TryGetNpc(npcId, out QuestNpcRecord npc) || npc.Membership != QuestNpcMembership.Met)
            {
                QuestTaskResult meeting = ledger.ApplyMembership(
                    npcId,
                    QuestNpcMembership.Met,
                    npc == null ? 0UL : npc.Revision,
                    QuestOperationRef.Absent,
                    out QuestNpcRecord _);
                if (meeting != QuestTaskResult.Applied)
                    return false;
            }

            ulong taskRevision = ledger.TryGetTask(npcId, taskId, out QuestTaskRecord task) ? task.Revision : 0UL;
            QuestTaskResult answer = ledger.ApplyTaskState(
                npcId,
                taskId,
                state,
                taskRevision,
                QuestOperationRef.Absent,
                out QuestTaskRecord _);
            return answer == QuestTaskResult.Applied || answer == QuestTaskResult.Unchanged;
        }

        /// <summary>
        /// Build the path for one session epoch with the local actor admitted.
        /// Nothing is registered in the shared hub and no composition becomes
        /// current; <see cref="Begin"/> does both. The station lease reads
        /// nothing until a live reader is supplied, so it refuses every request.
        /// </summary>
        public static bool TryCompose(
            ulong sessionEpoch,
            ulong localActorSteamId,
            out HostCommandComposition composition,
            out HostCommandCompositionFailure failure)
        {
            return TryComposeWithSources(
                sessionEpoch,
                localActorSteamId,
                CraftLeaseStations.Unavailable,
                NoSaveCutHold,
                QuestLifecycleRouteSources.Unavailable,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                out composition,
                out failure);
        }

        private static bool NoSaveCutHold()
        {
            return false;
        }

        /// <summary>
        /// The composition with a given station source for the lease route.
        /// The live lane supplies its reader here; the tests supply a fake.
        /// </summary>
        internal static bool TryComposeWithStations(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            out HostCommandComposition composition,
            out HostCommandCompositionFailure failure)
        {
            return TryComposeWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                QuestLifecycleRouteSources.Unavailable,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                out composition,
                out failure);
        }

        /// <summary>
        /// The composition with the station source and the quest route sources.
        /// The lobby passes the live readers; the tests pass fakes.
        /// </summary>
        internal static bool TryComposeWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            QuestLifecycleRouteSources questSources,
            out HostCommandComposition composition,
            out HostCommandCompositionFailure failure)
        {
            return TryComposeWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                NoSaveCutHold,
                questSources,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                out composition,
                out failure);
        }

        /// <summary>The same, with the save-cut hold that the station lease's held frames wait for.</summary>
        internal static bool TryComposeWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            TechPopupConfirmRouteSources popupSources,
            GameLogicsRequestRouteSources gameLogicsSources,
            out HostCommandComposition composition,
            out HostCommandCompositionFailure failure)
        {
            composition = null;
            if (sessionEpoch == 0UL)
            {
                failure = HostCommandCompositionFailure.InvalidSessionEpoch;
                return false;
            }

            if (localActorSteamId == 0UL)
            {
                failure = HostCommandCompositionFailure.InvalidLocalActor;
                return false;
            }

            // The closed table of routes. Each route is registered before the
            // table is frozen, and only a route with a catalog row may be
            // registered: the row is what the dispatcher checks first.
            var registry = new HostCommandHandlerRegistry();
            var leaseRoute = new CraftLeaseCommandHandler(stations ?? CraftLeaseStations.Unavailable);
            if (HostCommandRouteCatalog.Find(leaseRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(leaseRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // The quest routes share one host-local ledger and one reading of
            // the game's conditions. Each committed command reaches the native
            // side once, through the tally, which also counts the commits.
            QuestLifecycleRouteSources sources = questSources ?? QuestLifecycleRouteSources.Unavailable;
            var quests = new QuestLedgerSlot();
            ActorOperationHeadLedger heads = null;
            var conditions = QuestNativeConditionSource.Create(
                sources.Catalog,
                sources.Parameters,
                sources.HostCharacterId);
            var tally = new CommitTally(quests, sources.Effects);
            var taskTally = new TaskStateCommitTally(quests, sources.TaskEffects);
            foreach (QuestLifecycleCommandRoute questRoute in new[]
                     {
                         QuestLifecycleCommandRoute.Start,
                         QuestLifecycleCommandRoute.End
                     })
            {
                var route = new QuestLifecycleHostRoute(
                    new QuestLifecycleCommandHandler(questRoute, () => quests.Ledger, () => heads, conditions),
                    tally);
                if (HostCommandRouteCatalog.Find(route.HandlerToken) == null)
                {
                    failure = HostCommandCompositionFailure.RouteRowMissing;
                    return false;
                }

                if (!registry.TryRegister(route, out HostCommandRegistryFailure _))
                {
                    failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                    return false;
                }
            }

            // The task-state route decides a task update against the same ledger, and its
            // committed update is counted in the same slot, so the ledger cannot be replaced
            // after it has committed anything.
            var taskRoute = new QuestTaskStateHostRoute(
                new QuestTaskStateCommandHandler(() => quests.Ledger, () => heads),
                taskTally);
            if (HostCommandRouteCatalog.Find(taskRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(taskRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // The purchase route decides against the host's technology facts and
            // applies a committed unlock once through the native side. It reads
            // the same head ledger as the quest routes.
            TechPurchaseRouteSources purchases = techSources ?? TechPurchaseRouteSources.Unavailable;
            var purchaseRoute = new TechPurchaseHostRoute(
                new TechPurchaseCommandHandler(() => purchases.Facts, () => heads),
                purchases.Effects);
            if (HostCommandRouteCatalog.Find(purchaseRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(purchaseRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // The confirmation route decides a shared popup the host has open. A
            // confirmation it commits is applied to the host's presentation state
            // once, and every machine is told by the host's announcement.
            TechPopupConfirmRouteSources popups = popupSources ?? TechPopupConfirmRouteSources.Unavailable;
            var popupRoute = new TechPopupConfirmHostRoute(
                new TechPopupConfirmCommandHandler(() => popups.Host, () => heads),
                popups.Effects);
            if (HostCommandRouteCatalog.Find(popupRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            // The GameLogics request route applies a logic call once on the host. It
            // reads the same head ledger, and its live seam reads the host's logic table.
            GameLogicsRequestRouteSources logicSources = gameLogicsSources ?? GameLogicsRequestRouteSources.Unavailable;
            var logicRoute = new GameLogicsRequestHostRoute(
                new GameLogicsRequestCommandHandler(() => logicSources.Facts, () => heads),
                logicSources.Effects,
                logicSources.Log);
            if (HostCommandRouteCatalog.Find(logicRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(popupRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            if (!registry.TryRegister(logicRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            var vendorBook = new VendorTradeLeaseBook(sessionEpoch);
            // Decision 77: a member's vendor trade lease is decided against the host's book of this session.
            VendorTradeHostSeams vendorSeams = VendorTradeHostSeams.Current;
            var vendorRoute = new VendorTradeLeaseCommandHandler(
                () => vendorBook,
                () => heads,
                (ulong actorSteamId, out WorkstationHolder holder) =>
                {
                    holder = default(WorkstationHolder);
                    return vendorSeams.Resolver != null && vendorSeams.Resolver(actorSteamId, out holder);
                },
                () => vendorSeams.ClockSeconds == null ? 0f : vendorSeams.ClockSeconds());
            if (HostCommandRouteCatalog.Find(vendorRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(vendorRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Note FK: a guest's phrase node that no scene token covers asks the host to apply its campaign part once.
            var phraseRoute = new PhraseWriteCommandHandler(() => heads, () => PhraseWriteHostSeams.Current.Host);
            if (HostCommandRouteCatalog.Find(phraseRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(phraseRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Note FG part 3: a guest's talk to a tavern visitor locks an idle point on the host once (tavern.idle-lock:v1).
            var idleLockRoute = new TavernIdleLockCommandHandler(() => heads, () => TavernIdleLockHostSeams.Current.Host);
            if (HostCommandRouteCatalog.Find(idleLockRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(idleLockRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Notes FG: a member's tavern cashbox or event report is settled by the host once, under a lease.
            var tavernBook = new TavernSettlementBook(sessionEpoch);
            TavernSettlementHostSeams tavernSeams = TavernSettlementHostSeams.Current;
            var tavernRoute = new TavernSettlementCommandHandler(
                () => tavernBook,
                () => heads,
                (ulong actorSteamId, out WorkstationHolder holder) =>
                {
                    holder = default(WorkstationHolder);
                    return tavernSeams.Resolver != null && tavernSeams.Resolver(actorSteamId, out holder);
                },
                () => tavernSeams.ClockSeconds == null ? 0f : tavernSeams.ClockSeconds(),
                () => tavernSeams.Effects);
            if (HostCommandRouteCatalog.Find(tavernRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(tavernRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Notes FI, FL, FM (decision 111): a member's completed zombie craft asks the host to create the worker once.
            var zombieBook = new ZombieWorkerBook(sessionEpoch, localActorSteamId);
            ZombieWorkerHostSeams zombieSeams = ZombieWorkerHostSeams.Current;
            var zombieRoute = new ZombieWorkerCommandHandler(
                () => zombieBook,
                () => heads,
                () => zombieSeams.Stations,
                () => zombieSeams.ClockSeconds == null ? 0f : zombieSeams.ClockSeconds(),
                zombieSeams.AnnounceNotice);
            if (HostCommandRouteCatalog.Find(zombieRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(zombieRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Note GB (decisions 106, 111, 113): a member's start of a reviewed object graph asks the host to run it once.
            var graphBook = new GraphOnBehalfBook(sessionEpoch);
            var graphRoute = new GraphOnBehalfCommandHandler(
                () => graphBook,
                () => heads,
                () => GraphOnBehalfHostSeams.Current);
            if (HostCommandRouteCatalog.Find(graphRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(graphRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Owner decision 82 and D10: the host records a victim's death once and relays one notice.
            // The ledger lives as long as this session epoch, so a new session may record again.
            var deathLedger = new PlayerDeathLedger();
            var deathRoute = new PlayerDeathReceiptCommandHandler(
                () => heads,
                () => deathLedger,
                () => PlayerDeathNoticeSeams.Current);
            if (HostCommandRouteCatalog.Find(deathRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(deathRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // The host's session-only scene start book (decisions 89-92). It is made before the sermon route, because an
            // accepted sermon registers the starter's pray token in it (decision 96, note CY).
            var sceneBook = new SceneStartBook(sessionEpoch);

            // Decision 78: the host decides who may preach. The live flag seam is read at each press.
            var sermonBook = new SermonStartBook(sessionEpoch);
            SermonStartHostSeams sermonSeams = SermonStartHostSeams.Current;
            var sermonRoute = new SermonStartCommandHandler(
                () => sermonBook,
                () => heads,
                () => sermonSeams.Flag,
                () => sermonSeams.ClockSeconds == null ? 0f : sermonSeams.ClockSeconds(),
                () => sceneBook);
            if (HostCommandRouteCatalog.Find(sermonRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(sermonRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Decisions 89-92: the guest's name-started scene start. The host's session-only book is per epoch. Coverage
            // is the catalog's generated sharedWriteCoverage status: one lobby-host scene is covered, and a request for
            // any other scene is answered NotCovered once the earlier checks pass.
            var sceneRoute = new SceneStartCommandHandler(
                () => sceneBook,
                () => heads,
                () => SceneStartHostSeams.Current);
            if (HostCommandRouteCatalog.Find(sceneRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(sceneRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            // Decision 90 and CS: the guest's scene write. Its ledger is session-only and released when a copy of the
            // scene ends, which the book raises for a scene's end and for a runner who leaves.
            var sceneWrites = new SceneWriteLedger();
            sceneBook.SceneEnded += (scene, runner, token) => sceneWrites.ReleaseToken(scene, token);
            var sceneWriteRoute = new SceneWriteCommandHandler(
                () => sceneBook,
                () => sceneWrites,
                () => heads,
                () => SceneWriteHostSeams.Current);
            if (HostCommandRouteCatalog.Find(sceneWriteRoute.HandlerToken) == null)
            {
                failure = HostCommandCompositionFailure.RouteRowMissing;
                return false;
            }

            if (!registry.TryRegister(sceneWriteRoute, out HostCommandRegistryFailure _))
            {
                failure = HostCommandCompositionFailure.RouteRegistrationRefused;
                return false;
            }

            registry.Freeze();

            if (!ActorOperationHeadLedger.TryCreate(
                    sessionEpoch,
                    SeedRevision,
                    out heads,
                    out ActorOperationHeadLedgerFailure _))
            {
                failure = HostCommandCompositionFailure.HeadLedgerRefused;
                return false;
            }

            if (!heads.TryAdmit(localActorSteamId, SeedRevision, out ActorOperationHeadLedgerFailure _))
            {
                failure = HostCommandCompositionFailure.LocalActorRefused;
                return false;
            }

            var limiter = new HostCommandRateLimiter();
            var headsQueryWindow = new HostCommandRateLimiter(
                HostCommandHeadsQuery.MaximumAnswersPerWindow,
                HostCommandHeadsQuery.AnswerWindowTicks);
            var headsQueries = new HostCommandHeadsQueryAnswerer(heads.EncodeHeadsNotice, headsQueryWindow);
            var gate = new ActorOperationReceiptGate();
            var dispatcher = new HostCommandDispatcher(gate, registry, heads, limiter);
            var leaseHold = new HostCommandLeaseHold(heads, dispatcher, saveCutHolding ?? NoSaveCutHold, null);

            // The script ledger binds to the thread that builds it, which is the thread that begins the session. Its
            // readers come from the installed authority: the live world generation and the admission a player holds now.
            IScriptOperationAuthority scriptAuthority = ScriptOperationHostSeams.Current;
            var scriptHost = new ScriptOperationHost(
                sessionEpoch,
                scriptAuthority.GetWorldGeneration,
                scriptAuthority.GetCurrentAdmission);
            composition = new HostCommandComposition(registry, heads, limiter, headsQueries, dispatcher, leaseHold, quests,
                vendorBook, deathLedger, sermonBook, sceneBook, sceneWrites, tavernBook, tavernSeams.Effects, zombieBook,
                graphBook, scriptHost);
            failure = HostCommandCompositionFailure.None;
            return true;
        }

        /// <summary>The composition with the technology purchase source; no popup or GameLogics source.</summary>
        internal static bool TryComposeWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            out HostCommandComposition composition,
            out HostCommandCompositionFailure failure)
        {
            return TryComposeWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                questSources,
                techSources,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                out composition,
                out failure);
        }

        /// <summary>The same, with the technology purchase source; no popup or GameLogics source.</summary>
        internal static bool BeginWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                questSources,
                techSources,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                log);
        }

        /// <summary>The same, with the technology popup source; no GameLogics source.</summary>
        internal static bool BeginWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            TechPopupConfirmRouteSources popupSources,
            Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                questSources,
                techSources,
                popupSources,
                GameLogicsRequestRouteSources.Unavailable,
                log);
        }

        /// <summary>The same, with the GameLogics request source; no popup source.</summary>
        internal static bool BeginWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            GameLogicsRequestRouteSources gameLogicsSources,
            Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                questSources,
                techSources,
                TechPopupConfirmRouteSources.Unavailable,
                gameLogicsSources,
                log);
        }

        /// <summary>
        /// Replace any current composition with one for this session, register
        /// it with the shared peer-record hub and make it current. The log sink
        /// receives one coverage line for the process and a line for a refusal.
        /// It never throws: a failure leaves no composition current, so the
        /// path refuses everything, and the lobby flow goes on.
        /// </summary>
        public static bool Begin(ulong sessionEpoch, ulong localActorSteamId, Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                CraftLeaseStations.Unavailable,
                NoSaveCutHold,
                QuestLifecycleRouteSources.Unavailable,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                log);
        }

        /// <summary>
        /// <see cref="Begin"/> with the station source for the lease route.
        /// </summary>
        internal static bool BeginWithStations(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                saveCutHolding,
                QuestLifecycleRouteSources.Unavailable,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                log);
        }

        /// <summary>
        /// <see cref="Begin"/> with the station source and the quest route sources.
        /// The lobby passes the live readers.
        /// </summary>
        internal static bool BeginWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            QuestLifecycleRouteSources questSources,
            Action<string> log)
        {
            return BeginWithSources(
                sessionEpoch,
                localActorSteamId,
                stations,
                NoSaveCutHold,
                questSources,
                TechPurchaseRouteSources.Unavailable,
                TechPopupConfirmRouteSources.Unavailable,
                GameLogicsRequestRouteSources.Unavailable,
                log);
        }

        /// <summary>The same, with the save-cut hold that the station lease's held frames wait for.</summary>
        internal static bool BeginWithSources(
            ulong sessionEpoch,
            ulong localActorSteamId,
            ICraftLeaseStations stations,
            Func<bool> saveCutHolding,
            QuestLifecycleRouteSources questSources,
            TechPurchaseRouteSources techSources,
            TechPopupConfirmRouteSources popupSources,
            GameLogicsRequestRouteSources gameLogicsSources,
            Action<string> log)
        {
            End();
            try
            {
                if (!TryComposeWithSources(
                        sessionEpoch,
                        localActorSteamId,
                        stations,
                        saveCutHolding,
                        questSources,
                        techSources,
                        popupSources,
                        gameLogicsSources,
                        out HostCommandComposition composition,
                        out HostCommandCompositionFailure failure))
                {
                    log?.Invoke("[HostCommandRoutes] composition refused: " + failure);
                    return false;
                }

                if (!PeerSessionReleaseHub.Shared.Register(composition.records))
                {
                    log?.Invoke("[HostCommandRoutes] composition refused: release hub full");
                    return false;
                }

                // The script operations release with the same hub, right after the composition's own records. A full
                // hub refuses the composition as a whole: the records registered a moment ago come out again.
                if (!PeerSessionReleaseHub.Shared.Register(composition.scriptOperations.Records))
                {
                    PeerSessionReleaseHub.Shared.Unregister(composition.records);
                    composition.scriptOperations.End();
                    log?.Invoke("[HostCommandRoutes] composition refused: release hub full");
                    return false;
                }

                composition.leaseHold.AttachLog(log);
                current = composition;
                ZombieWorkerFinishHook.Install(composition.zombieWorkers);
                if (!startupLineReported)
                {
                    startupLineReported = true;
                    log?.Invoke(composition.DescribeStartupLine());
                }

                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("[HostCommandRoutes] composition failed: " + ex.GetType().Name);
                return false;
            }
        }

        /// <summary>
        /// Drop the current composition and take it out of the shared hub. Its
        /// entries go with it; a later session builds a new one.
        /// </summary>
        public static void End()
        {
            HostCommandComposition ended = current;
            current = null;
            ZombieWorkerFinishHook.Clear();
            if (ended != null)
            {
                // Its scripts end with it: every open script is closed and the hub no longer reaches the ledger. This
                // comes first so that a failure in the steps below cannot leave a script open.
                PeerSessionReleaseHub.Shared.Unregister(ended.scriptOperations.Records);
                ended.scriptOperations.End();
                // The session ended: its held lease frames are answered with code 7 (decision AK).
                ended.leaseHold.ReleaseAll();
                ended.sceneWrites.Clear();
                PeerSessionReleaseHub.Shared.Unregister(ended.records);
            }
        }

        /// <summary>
        /// Admit a peer whose lobby admission completed on the host. False when
        /// no composition is current, the peer is already admitted in this
        /// session, or the ledger is full. A peer who is not admitted cannot
        /// send a command, so a refused admission only leaves the path closed.
        /// On a successful admission the member's heads notice is sent to that
        /// member alone, exactly once, through <paramref name="sendHeadsNotice"/>
        /// (the transport's reliable send). A refused admission sends nothing.
        /// A new session epoch is a new composition, so a member's heads change
        /// by an epoch change through this same admission.
        /// </summary>
        public static bool TryAdmitMember(ulong steamId, Action<ulong, byte[]> sendHeadsNotice)
        {
            if (sendHeadsNotice == null)
                throw new ArgumentNullException(nameof(sendHeadsNotice));

            HostCommandComposition composition = current;
            if (composition == null)
                return false;

            if (!composition.heads.TryAdmit(steamId, SeedRevision, out ActorOperationHeadLedgerFailure _))
                return false;

            composition.SendHeadsNotice(steamId, sendHeadsNotice);
            return true;
        }

        /// <summary>
        /// Encode the heads as they stand, after the admission, and hand the
        /// opcode 131 message to the sink once. The record lists every admitted
        /// actor; the member picks its own entry. An encoding that fails sends
        /// nothing, so a member is left unstamped rather than given a bad notice.
        /// </summary>
        private void SendHeadsNotice(ulong steamId, Action<ulong, byte[]> sendHeadsNotice)
        {
            byte[] record = heads.EncodeHeadsNotice();
            if (!HostCommandMessageCodec.TryEncodeHeadsNotice(record, out byte[] message,
                    out ActorOperationHeadsNoticeFailure _))
            {
                return;
            }

            sendHeadsNotice(steamId, message);
        }

        /// <summary>
        /// The one line that reports route coverage: the catalog's counts, the
        /// routes registered here, the unrouted-lane counts and whether the
        /// catalog validates.
        /// </summary>
        public string DescribeStartupLine()
        {
            string table = HostCommandRouteCatalog.Validate(out string violation)
                ? "ok"
                : violation;
            return "[HostCommandRoutes] " + HostCommandRouteCatalog.DescribeCoverage() +
                " registered=" + registry.Count +
                " " + HostCommandRouteCatalog.DescribeUnrouted() +
                " uncovered_families=" + HostCommandRouteCatalog.FindUncovered().Length +
                " table=" + table;
        }

        /// <summary>
        /// Withdraws a released peer's unfinished quest start or end in the
        /// current composition. The caller is the one release of the peer. Returns
        /// the number withdrawn, or 0 when no composition is current.
        /// </summary>
        internal static int AbortReleasedPeerQuests(ulong steamId)
        {
            HostCommandComposition composition = current;
            return composition == null ? 0 : composition.AbortQuestsOf(steamId);
        }

        /// <summary>
        /// Rebuilds the host-local quest ledger from the host's five quest
        /// lists (the legacy projection's rules), then declares every catalogued
        /// quest the lists do not name, so each one can be decided. The ledger
        /// is replaced only before the first committed quest command of this
        /// composition. A later replacement would change what the gate's
        /// receipts were decided against, so it is refused.
        /// </summary>
        internal bool TryAdoptQuestLists(
            IReadOnlyList<QuestLegacyActiveQuest> active,
            IReadOnlyList<string> succeeded,
            IReadOnlyList<string> failed,
            IReadOnlyList<string> executed,
            IReadOnlyList<QuestLegacyNpc> npcTasks,
            IReadOnlyList<string> catalogQuestIds,
            Func<string, bool> isOneTime,
            out bool changed)
        {
            changed = false;
            if (catalogQuestIds == null || isOneTime == null || quests.Commits > 0)
                return false;

            if (!QuestLifecycleLegacyProjection.TryPlanAdoption(
                    active, succeeded, failed, executed, npcTasks, isOneTime,
                    quests.Ledger, out QuestLifecycleLedger adopted, out changed))
                return false;

            for (int index = 0; index < catalogQuestIds.Count; index++)
            {
                string questId = catalogQuestIds[index];
                QuestLifecycleResult declared = adopted.Declare(questId, isOneTime(questId), out QuestLifecycleRecord _);
                if (declared != QuestLifecycleResult.Applied && declared != QuestLifecycleResult.AttachedToExisting)
                    return false;
            }

            quests.Ledger = adopted;
            return true;
        }

        /// <summary>
        /// Records a quest start or end that ran natively on the host outside the quest routes (the host's own
        /// scripts, keys and the dig-up path) in the host-local ledger, as host-originated. It moves the quest to
        /// the state the outcome names, through the legacy adoption transition with no operation, so it is
        /// idempotent: a quest already in that state is answered as attached and changes nothing. A quest the
        /// ledger is mid-way through (Starting or Ending) is left alone. False when no composition is current, the
        /// quest is unknown, or the ledger refuses the move.
        /// </summary>
        internal static bool RecordHostNativeQuest(string questId, QuestLifecycleOutcome outcome)
        {
            HostCommandComposition composition = current;
            return composition != null && composition.RecordHostNative(questId, outcome);
        }

        private bool RecordHostNative(string questId, QuestLifecycleOutcome outcome)
        {
            if (!quests.Ledger.TryGet(questId, out QuestLifecycleRecord record) ||
                record.State == QuestLifecycleState.Starting || record.State == QuestLifecycleState.Ending)
                return false;

            QuestLifecycleResult answer = quests.Ledger.Apply(
                questId,
                QuestLifecycleTransition.AdoptLegacy,
                record.Revision,
                QuestOperationRef.Absent,
                outcome,
                0L,
                out QuestLifecycleRecord _);
            return answer == QuestLifecycleResult.Applied || answer == QuestLifecycleResult.AttachedToExisting;
        }

        /// <summary>
        /// Withdraws every start and every end the departed peer began and did
        /// not commit: Starting to Unstarted, and Ending to Unstarted (decision
        /// Q5). A committed quest keeps its state. Native never saw these
        /// moves, so nothing is undone natively. Returns the number withdrawn.
        /// </summary>
        internal int AbortQuestsOf(ulong steamId)
        {
            if (steamId == 0UL)
                return 0;

            int withdrawn = 0;
            QuestLifecycleRecord[] records = quests.Ledger.CopyRecords();
            foreach (QuestLifecycleRecord record in records)
            {
                QuestLifecycleTransition transition;
                QuestOperationRef operation;
                if (record.State == QuestLifecycleState.Starting && record.StartOperation.ActorSteamId == steamId)
                {
                    transition = QuestLifecycleTransition.AbortStart;
                    operation = record.StartOperation;
                }
                else if (record.State == QuestLifecycleState.Ending && record.CompletionOperation.ActorSteamId == steamId)
                {
                    transition = QuestLifecycleTransition.AbortEnd;
                    operation = record.CompletionOperation;
                }
                else
                {
                    continue;
                }

                if (quests.Ledger.Apply(
                        record.QuestId,
                        transition,
                        record.Revision,
                        operation,
                        QuestLifecycleOutcome.None,
                        0L,
                        out QuestLifecycleRecord _) == QuestLifecycleResult.Applied)
                {
                    withdrawn++;
                }
            }

            return withdrawn;
        }

        /// <summary>
        /// The composition's entries in the shared hub. A departed peer loses
        /// its admission and its limiter window; its last head is kept for a
        /// rejoin in this epoch, as the head ledger describes.
        /// </summary>
        private sealed class PeerRecords : IPeerSessionRecords
        {
            private readonly HostCommandComposition owner;

            public PeerRecords(HostCommandComposition owner)
            {
                this.owner = owner;
            }

            public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
            {
                if (steamId == 0UL)
                    return 0;

                // Each step runs on its own: one that throws is collected and the
                // steps after it still run, and the head is revoked last whatever
                // happened before, so a fault cannot leave the leaver admitted (its
                // rejoin would be refused as a duplicate actor and get no heads
                // notice). The faults are thrown together after the last step; the
                // hub unwraps them.
                List<Exception> faults = null;
                try { owner.limiter.Forget(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.headsQueries.Forget(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.leaseHold.ReleaseSender(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.AbortQuestsOf(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.vendorLeases.ReleasePeer(steamId, owner.vendorClockSeconds); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.tavernSettlements.ReleasePeer(steamId, owner.vendorClockSeconds); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.zombieWorkers.ReleasePeer(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.graphOnBehalves.ReleasePeer(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.sermonStarts.ReleaseActor(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { owner.sceneStarts.ReleaseRunner(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }
                try { SceneStartApprovalGate.NoteRunnerLeft(steamId); }
                catch (Exception fault) { Collect(ref faults, fault); }

                int revoked = 0;
                try
                {
                    revoked = owner.heads.TryRevoke(steamId, out ActorOperationHeadLedgerFailure _) ? 1 : 0;
                }
                catch (Exception fault)
                {
                    Collect(ref faults, fault);
                }

                if (faults != null)
                    throw new AggregateException("A departed peer's release failed in " + faults.Count + " step(s).", faults);
                return revoked;
            }

            private static void Collect(ref List<Exception> faults, Exception fault)
            {
                if (faults == null)
                    faults = new List<Exception>();

                // A book that reports its own per-record faults as one aggregate is
                // unwrapped, so the hub's caller sees every failing cleanup at one level.
                if (fault is AggregateException aggregate && aggregate.InnerExceptions.Count > 0)
                {
                    faults.AddRange(aggregate.InnerExceptions);
                    return;
                }

                faults.Add(fault);
            }

            /// <summary>
            /// An epoch-change or lobby-exit sweep leaves the admitted set alone.
            /// The composition belongs to one session binding and is ended at
            /// the lobby-exit boundary, so the sweep has nothing to release.
            /// </summary>
            public int ReleaseAll(PeerRecordReleaseReason reason)
            {
                return 0;
            }

            /// <summary>
            /// The head ledger keeps no admission generation, so it cannot judge
            /// a key a caller brings. It is released by peer and by ending the
            /// composition, and this sweep releases nothing.
            /// </summary>
            public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
            {
                return 0;
            }
        }
        /// <summary>The host-local quest ledger and the commits it has made.</summary>
        private sealed class QuestLedgerSlot
        {
            public QuestLifecycleLedger Ledger = new QuestLifecycleLedger();
            public int Commits;
        }

        /// <summary>Counts each committed task update, then hands it to the native side.</summary>
        private sealed class TaskStateCommitTally : IQuestTaskStateEffects
        {
            private readonly QuestLedgerSlot slot;
            private readonly IQuestTaskStateEffects effects;

            public TaskStateCommitTally(QuestLedgerSlot slot, IQuestTaskStateEffects effects)
            {
                this.slot = slot;
                this.effects = effects;
            }

            public void ApplyCommitted(string npcId, string taskId, QuestTaskState state)
            {
                slot.Commits++;
                effects.ApplyCommitted(npcId, taskId, state);
            }
        }

        /// <summary>Counts each committed quest command, then hands it to the native side.</summary>
        private sealed class CommitTally : IQuestLifecycleEffects
        {
            private readonly QuestLedgerSlot slot;
            private readonly IQuestLifecycleEffects effects;

            public CommitTally(QuestLedgerSlot slot, IQuestLifecycleEffects effects)
            {
                this.slot = slot;
                this.effects = effects;
            }

            public void ApplyCommitted(QuestLifecycleCommandRoute route, string questId, QuestLifecycleOutcome outcome)
            {
                slot.Commits++;
                effects.ApplyCommitted(route, questId, outcome);
            }
        }
    }
}
