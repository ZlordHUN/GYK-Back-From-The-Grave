using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        // Invocation stacks, not recipe/UID lookup tables. An excluded nested
        // call still shadows its parent. Native game callbacks run synchronously;
        // thread-local stacks also prevent unrelated threads borrowing evidence.
        [ThreadStatic] private static NativeCraftCompletionScope activeNativeCraftCompletion;
        [ThreadStatic] private static NativeCraftBookkeepingScope activeNativeCraftBookkeeping;

        internal sealed class NativeCraftCompletionScope
        {
            internal NativeCraftCompletionScope Parent;
            internal CraftSync Receiver;
            internal CraftComponent Component;
            internal LocalCraftCompletion Completion;
            internal bool Invalid, Closed;
            // Observe-only producer attribution of the same native call. It is
            // opened and closed beside the scope but never read by the completion
            // logic: a missing or failed attribution changes nothing here.
            internal NativeProducerScope Attribution;
            internal bool CraftFinished;
            internal string ContainerDeltaKey;
            internal List<long> ContainerDeltaUids;
            internal Dictionary<long, CraftContainerSnapshot> ContainerDeltaBefore;
        }

        internal sealed class NativeCraftBookkeepingScope
        {
            internal NativeCraftBookkeepingScope Parent;
            internal NativeCraftCompletionScope Frame;
            internal GameSave Save;
            internal CraftDefinition Craft;
            internal bool Eligible, Closed;
        }

        internal static NativeCraftCompletionScope BeginNativeCraftCompletion(CraftComponent component)
        {
            var scope = new NativeCraftCompletionScope
            {
                Parent = activeNativeCraftCompletion, Receiver = Instance, Component = component
            };
            // Install the barrier before fallible capture/Steam callbacks.
            activeNativeCraftCompletion = scope;
            try
            {
                scope.Completion = scope.Receiver?.CaptureLocalCraftCompletion(component);
                if (scope.Completion != null) scope.Completion.NativeScope = scope;
            }
            catch (Exception)
            {
                // Failure to observe must not replace the native game operation.
                scope.Invalid = true;
            }
            // Separate from the guarded capture above: an attribution that cannot
            // start must not invalidate the completion scope it observes.
            scope.Attribution = BeginNativeCraftAttribution(scope.Receiver, component, scope.Completion);
            scope.Receiver?.BeginContainerDeltaFinish(scope);
            return scope;
        }

        // Notes FM (decision 111): the innermost open native craft completion, and whether it runs on a member's game. A
        // member's hold reads it; it writes nothing.
        internal static bool TryGetActiveNativeCraftStation(out CraftComponent station, out bool memberSession)
        {
            station = null;
            memberSession = false;
            NativeCraftCompletionScope scope = activeNativeCraftCompletion;
            while (scope != null && scope.Closed)
                scope = scope.Parent;
            if (scope == null || scope.Component == null)
                return false;
            station = scope.Component;
            memberSession = scope.Receiver != null && !scope.Receiver.IsHost;
            return true;
        }

        private static void LeaveNativeCraftCompletion(NativeCraftCompletionScope scope)
        {
            if (scope == null) return;
            scope.Closed = true;
            if (!ReferenceEquals(activeNativeCraftCompletion, scope)) return;
            var parent = scope.Parent;
            while (parent != null && parent.Closed) parent = parent.Parent;
            activeNativeCraftCompletion = parent;
        }

        internal static void FinishNativeCraftCompletion(CraftComponent component,
            NativeCraftCompletionScope scope, bool ranOriginal)
        {
            if (scope == null || scope.Closed) return;
            try
            {
                if (!ranOriginal || scope.Invalid || !ReferenceEquals(activeNativeCraftCompletion, scope) ||
                    !ReferenceEquals(component, scope.Component)) return;
                scope.Receiver?.NotifyLocalCraftFinished(component, scope.Completion);
            }
            finally
            {
                scope.Receiver?.FinishContainerDeltaFinish(scope, ranOriginal);
                CloseNativeCraftAttribution(scope, ranOriginal ? NativeProducerOutcome.Completed : NativeProducerOutcome.Open);
                LeaveNativeCraftCompletion(scope);
            }
        }

        internal static void AbortNativeCraftCompletion(NativeCraftCompletionScope scope)
        {
            if (scope == null || scope.Closed) return;
            scope.Invalid = true;
            if (scope.Completion != null) scope.Completion.Consumed = true;
            scope.Receiver?.ReleaseContainerDeltaFinish(scope);
            CloseNativeCraftAttribution(scope, NativeProducerOutcome.Aborted);
            LeaveNativeCraftCompletion(scope);
        }

        private void InvalidateNativeCraftCompletions(CraftComponent restarted = null)
        {
            if (restarted != null && (isApplyingRemoteCraftState ||
                isApplyingRemoteCraftCompletion || GlobalRemoteApplyActive)) return;
            for (var frame = activeNativeCraftCompletion; frame != null; frame = frame.Parent)
            {
                if (!ReferenceEquals(frame.Receiver, this) || frame.Closed) continue;
                // A queued next start after witnessed bookkeeping is expected.
                // Starts during/before bookkeeping cannot certify old work,
                // including a restart with identical visible values.
                if (restarted == null || (ReferenceEquals(frame.Component, restarted) &&
                    frame.Completion?.NativeBookkeepingSucceeded != true)) frame.Invalid = true;
            }
        }

        private static bool IsNativeCraftBookkeepingCurrent(NativeCraftBookkeepingScope probe)
        {
            var frame = probe?.Frame;
            var completion = frame?.Completion;
            var context = completion?.Context as CraftSnapshotContext;
            var target = completion?.Target as CraftEventTarget;
            var receiver = frame?.Receiver;
            return probe != null && !probe.Closed && frame != null && !frame.Closed && !frame.Invalid &&
                ReferenceEquals(activeNativeCraftCompletion, frame) &&
                completion != null && !completion.Consumed && !completion.NativeBookkeepingSucceeded &&
                ReferenceEquals(completion.NativeScope, frame) &&
                context != null && target != null && receiver != null &&
                ReferenceEquals(context.Receiver, receiver) && context.IsCurrent() &&
                !context.Host && receiver.IsSyncEnabled && receiver.IsOnline &&
                !receiver.isApplyingRemoteCraftState && !receiver.isApplyingRemoteCraftCompletion && !GlobalRemoteApplyActive &&
                ReferenceEquals(context.Save, probe.Save) && ReferenceEquals(completion.Craft, probe.Craft) &&
                probe.Craft != null && probe.Craft.id == completion.CraftId && !probe.Craft.is_auto &&
                ReferenceEquals(target.Craft, frame.Component) &&
                ReferenceEquals(frame.Component.current_craft, probe.Craft) &&
                // change_wgo happens before native bookkeeping. This passive
                // owner check allows that boundary; the existing completion
                // transition resolves/validates the exact replacement afterward.
                target.IsCompletionOwnerCurrent();
        }

        internal static NativeCraftBookkeepingScope BeginNativeCraftBookkeeping(GameSave save, CraftDefinition craft)
        {
            var probe = new NativeCraftBookkeepingScope
            {
                Parent = activeNativeCraftBookkeeping, Frame = activeNativeCraftCompletion, Save = save, Craft = craft
            };
            activeNativeCraftBookkeeping = probe;
            // A recursive direct Save call cannot stand in for its enclosing
            // call. A genuinely nested Process frame may witness its own Save.
            bool borrowed = false;
            for (var parent = probe.Parent; parent != null; parent = parent.Parent)
                if (!parent.Closed && ReferenceEquals(parent.Frame, probe.Frame)) { borrowed = true; break; }
            probe.Eligible = !borrowed && IsNativeCraftBookkeepingCurrent(probe);
            NoteNativeCraftBookkeeping(probe.Frame, craft);
            return probe;
        }

        private static void LeaveNativeCraftBookkeeping(NativeCraftBookkeepingScope probe)
        {
            if (probe == null) return;
            probe.Closed = true;
            if (!ReferenceEquals(activeNativeCraftBookkeeping, probe)) return;
            var parent = probe.Parent;
            while (parent != null && parent.Closed) parent = parent.Parent;
            activeNativeCraftBookkeeping = parent;
        }

        internal static void FinishNativeCraftBookkeeping(NativeCraftBookkeepingScope probe, bool ranOriginal)
        {
            if (probe == null || probe.Closed) return;
            try
            {
                if (ranOriginal && probe.Eligible && ReferenceEquals(activeNativeCraftBookkeeping, probe) &&
                    IsNativeCraftBookkeepingCurrent(probe))
                    probe.Frame.Completion.NativeBookkeepingSucceeded = true;
            }
            finally { LeaveNativeCraftBookkeeping(probe); }
        }

        /// <summary>
        /// Captures the one reviewed event graph created inside this native craft completion. The accepted start remains
        /// unconsumed here: a graph can run its report node either now or after ProcessFinishedCraft returns.
        /// </summary>
        internal static bool TryCaptureActiveTavernEventGraphClaim(string graphName,
            out TavernEventReportGraphClaim claim)
        {
            claim = null;
            NativeCraftCompletionScope frame = activeNativeCraftCompletion;
            CraftSync sync = frame?.Receiver;
            CraftComponent station = frame?.Component;
            CraftDefinition recipe = station?.current_craft;
            WorldGameObject stationWgo = station?.wgo;
            if (frame == null || frame.Closed || frame.Invalid || !ReferenceEquals(activeNativeCraftCompletion, frame) ||
                sync == null || !ReferenceEquals(sync, Instance) || !sync.IsHost || !sync.IsOnline || !sync.IsSyncEnabled ||
                recipe == null || !recipe.is_auto ||
                !TavernEventReportPolicy.TryGetCraftId(graphName, out string expectedCraft) || recipe.id != expectedCraft ||
                stationWgo == null || stationWgo.unique_id <= 0L ||
                !TavernSettlementLive.IsCanonicalEventCraftStation(stationWgo.unique_id) ||
                !ReferenceEquals(stationWgo.components?.craft, station) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(stationWgo.unique_id, false), stationWgo) ||
                MainGame.me == null || MainGame.me.save == null)
                return false;

            HostCommandComposition host = HostCommandComposition.Current;
            if (host == null || host.TavernSettlements.SessionEpoch == 0UL ||
                !TryRecordImmediateHostEventStart(sync, station, recipe, stationWgo.unique_id))
                return false;

            if (!sync.jobPayers.TryGetValue(stationWgo.unique_id, out JobPayer job) || job == null ||
                job.Payer == 0UL || job.OperationId == 0UL || job.RecipeId != recipe.id ||
                !sync.startOperations.IsBoundTo(job.Payer, job.OperationId, stationWgo.unique_id, recipe.id) ||
                !host.Heads.IsAdmittedActor(job.Payer) ||
                !GraveyardKeeperCoop.Multiplayer.Characters.SteamIdCharacterResolver
                    .TryResolveWorkstationHolder(job.Payer, out _))
                return false;

            float now = TavernSettlementLive.HostCommandNowSeconds();
            if (!host.TavernSettlements.TryReadEventCraftStart(host.TavernSettlements.SessionEpoch,
                    stationWgo.unique_id, recipe.id, job.OperationId, now, out ulong startActor) ||
                startActor != job.Payer || !TavernSettlementLive.TryGetCanonicalBarmen(out WorldGameObject barmen))
                return false;

            claim = new TavernEventReportGraphClaim(host.TavernSettlements.SessionEpoch, job.Payer, stationWgo.unique_id,
                barmen.unique_id, graphName, recipe.id, job.OperationId);
            return true;
        }

        /// <summary>Completes the exact graph claim at its report node, before or after native save bookkeeping.</summary>
        internal static bool TryWitnessTavernEventGraphReport(TavernEventReportGraphClaim claim)
        {
            HostCommandComposition host = HostCommandComposition.Current;
            if (claim == null || host == null || claim.Epoch != host.TavernSettlements.SessionEpoch ||
                !host.Heads.IsAdmittedActor(claim.ActorSteamId) ||
                !GraveyardKeeperCoop.Multiplayer.Characters.SteamIdCharacterResolver
                    .TryResolveWorkstationHolder(claim.ActorSteamId, out _) ||
                !TavernEventReportPolicy.IsReviewedAutomaticCraft(claim.CraftId, true) ||
                !TavernEventReportPolicy.TryGetEventId(claim.CraftId, out string eventId) ||
                !string.Equals(eventId, claim.EventId, StringComparison.Ordinal) ||
                !TavernSettlementLive.IsCanonicalEventCraftStation(claim.StationUniqueId) ||
                !TavernSettlementLive.TryGetCanonicalBarmen(out WorldGameObject barmen) ||
                barmen.unique_id != claim.TargetUniqueId)
                return false;

            float now = TavernSettlementLive.HostCommandNowSeconds();
            TavernSettlementBook book = host.TavernSettlements;
            if (book.TryTakeEventCraftStart(claim.Epoch, claim.StationUniqueId, claim.CraftId,
                    claim.OperationId, now, out ulong actorSteamId))
            {
                if (actorSteamId != claim.ActorSteamId ||
                    !TavernSettlementLive.ObserveNativeEventCompletion(claim.ActorSteamId, claim.StationUniqueId,
                        claim.CraftId, claim.OperationId, now))
                    return false;

                CraftSync sync = Instance;
                if (sync != null && sync.jobPayers.TryGetValue(claim.StationUniqueId, out JobPayer job) &&
                    job != null && job.OperationId == claim.OperationId && job.Payer == claim.ActorSteamId)
                    sync.jobPayers.Remove(claim.StationUniqueId);
                return true;
            }

            // Native OnFinishedCraft may have already consumed the start and minted this exact operation's witness.
            return book.HasEventReportWitness(claim.Epoch, claim.ActorSteamId, claim.TargetUniqueId,
                claim.EventId, now, claim.StationUniqueId, claim.OperationId);
        }

        private static bool TryRecordImmediateHostEventStart(CraftSync sync, CraftComponent station,
            CraftDefinition recipe, long stationUniqueId)
        {
            NativeStartCustody nativeStart = activeNativeStartCustody;
            if (nativeStart == null || !ReferenceEquals(nativeStart.Craft, station) ||
                !ReferenceEquals(nativeStart.Recipe, recipe) || nativeStart.EventStartRecorded)
                return true;

            nativeStart.EventStartRecorded = true;
            if (!nativeStart.StartByPlayer || !ReferenceEquals(nativeStart.Receiver, sync) ||
                nativeStart.ActorSteamId != sync.LocalSteamId || !nativeStart.IsSessionTargetCurrent(station))
                return false;

            ulong operationId = sync.MintHostJobOperation(stationUniqueId, recipe.id);
            if (operationId == 0UL)
                return false;
            sync.stationLeaseRevisions.TryGetValue(stationUniqueId, out uint revision);
            sync.RecordJobPayer(stationUniqueId, nativeStart.ActorSteamId, recipe.id, revision, operationId);
            if (TavernSettlementLive.NoteAcceptedEventStart(nativeStart.ActorSteamId, stationUniqueId, recipe.id,
                    operationId, TavernSettlementLive.HostCommandNowSeconds()))
                return true;
            sync.jobPayers.Remove(stationUniqueId);
            return false;
        }

        // K-Q4: GameSave.OnFinishedCraft ran for the craft a station is finishing. The host's station-held record ends with
        // its last unit here. Tavern witnesses are also minted here, after native completion, from the actor/operation
        // recorded by an accepted start; the remote completion report is not itself proof that the event graph completed.
        internal static void NoteHostNativeCraftFinished(NativeCraftBookkeepingScope probe)
        {
            CraftComponent station = probe?.Frame?.Component;
            CraftSync sync = Instance;
            if (station == null || sync == null || probe.Craft == null) return;
            sync.RetireStationRecordOnUnitCompleted(station, probe.Craft);

            NativeCraftCompletionScope frame = probe.Frame;
            CraftDefinition recipe = probe.Craft;
            WorldGameObject stationWgo = station.wgo;
            if (probe.Closed || frame == null || frame.Closed || frame.Invalid ||
                !ReferenceEquals(frame.Receiver, sync) || !ReferenceEquals(frame.Component, station) ||
                !sync.IsSyncEnabled || !sync.IsOnline || !sync.IsHost ||
                MainGame.me == null || MainGame.me.save == null || !ReferenceEquals(probe.Save, MainGame.me.save) ||
                !TavernEventReportPolicy.IsReviewedAutomaticCraft(recipe.id, recipe.is_auto) ||
                stationWgo == null || stationWgo.unique_id <= 0L || station.components == null ||
                !ReferenceEquals(stationWgo.components?.craft, station) ||
                !TavernSettlementLive.IsCanonicalEventCraftStation(stationWgo.unique_id) ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(stationWgo.unique_id, false), stationWgo))
                return;

            float now = TavernSettlementLive.HostCommandNowSeconds();
            NativeStartCustody immediateStart = activeNativeStartCustody;
            if (immediateStart != null && ReferenceEquals(immediateStart.Craft, station) &&
                ReferenceEquals(immediateStart.Recipe, recipe) && !immediateStart.EventStartRecorded)
            {
                if (!TryRecordImmediateHostEventStart(sync, station, recipe, stationWgo.unique_id))
                    return;
            }

            if (!sync.jobPayers.TryGetValue(stationWgo.unique_id, out JobPayer job) || job == null ||
                job.Payer == 0UL || job.OperationId == 0UL || job.RecipeId != recipe.id ||
                !sync.startOperations.IsBoundTo(job.Payer, job.OperationId, stationWgo.unique_id, recipe.id))
                return;

            HostCommandComposition host = HostCommandComposition.Current;
            if (host == null || !host.TavernSettlements.TryTakeEventCraftStart(host.TavernSettlements.SessionEpoch,
                    stationWgo.unique_id, recipe.id, job.OperationId, now, out ulong actorSteamId) ||
                actorSteamId != job.Payer)
                return;

            // A native duplicate is ignored after this consume. A later legitimate run gets a new accepted operation.
            sync.jobPayers.Remove(stationWgo.unique_id);
            TavernSettlementLive.ObserveNativeEventCompletion(actorSteamId, stationWgo.unique_id, recipe.id,
                job.OperationId, now);
        }

        internal static void AbortNativeCraftBookkeeping(NativeCraftBookkeepingScope probe)
        {
            if (probe == null || probe.Closed) return;
            LeaveNativeCraftBookkeeping(probe);
        }

        private bool HasNativeCraftCompletionEvidence(LocalCraftCompletion completion) =>
            completion?.NativeScope is NativeCraftCompletionScope frame && !frame.Closed && !frame.Invalid &&
            ReferenceEquals(frame.Receiver, this) &&
            ReferenceEquals(activeNativeCraftCompletion, frame) && ReferenceEquals(frame.Completion, completion) &&
            completion.NativeBookkeepingSucceeded;
    }
}
