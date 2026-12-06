using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Observe-only producer attribution of the native craft operations that run on
    // this machine: a craft completion (including the completion of an autopsy
    // extraction craft) and a craft cancellation. Each seam opens a
    // NativeProducerScope before the native call and closes it after, so the
    // concrete drops the call creates are bound to the operation that ran
    // (CombatSync's drop seam adds them) and the ledger builds the operation's
    // producer authority. Nothing here refuses, delays or alters a craft: every
    // read is guarded, every failure is a null scope, and the callers ignore it.
    //
    // Every craft-family record also names its station (the objs_data id and unique
    // id). When this machine started the job, a completion or a cancel the local
    // player runs links that start (its lease revision) too, but only on an exact
    // match of recipe and lease revision against the machine's own startedHere
    // record, which is read and never written here. A completion or a cancel a
    // worker, an automatic recipe or a gratitude job runs carries no link.
    //
    // Who works the station now says nothing about who started the job (the game
    // keeps only the last working object), so the payer of a link is never judged by
    // it. A link names a payer only when the start itself recorded one: on the host,
    // when its own payer table names this player for the same recipe and start
    // revision, so a job a worker or an automatic recipe started links its start and
    // names no payer; on a client, whose start record is its own player's paid
    // start. The payer is taken from the one identity the record is bound to.
    //
    // One start is linked by at most one completed completion and at most one
    // completed cancel: a completion or a cancel observed again for the same start
    // names its station only. The link is captured when the scope opens and kept as
    // plain numbers. A record with no exact match carries no link; the ledger is
    // local, so a link says nothing about another machine.
    public partial class CraftSync
    {
        private static readonly BindingFlags AttributionFields =
            BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo AttributionUsedItems =
            typeof(CraftComponent).GetField("_cur_craft_items_used", AttributionFields);
        private static readonly FieldInfo AttributionResourceTypes =
            typeof(GameRes).GetField("_res_type", AttributionFields);

        /// <summary>
        /// The state one patch invocation of <c>CraftComponent.Cancel</c> carries from
        /// its prefix to its postfix and finalizer.
        /// </summary>
        internal sealed class NativeCraftCancelAttribution
        {
            internal NativeProducerScope Scope;
        }

        // The records that carry the link of one start this machine recorded. It is
        // kept beside the settlement lane's start record, never in it, and goes when
        // that record goes (a new start, a consumed record, a session reset).
        private sealed class StartLinkUse
        {
            internal NativeProducerOperation Completion;
            internal NativeProducerOperation Cancel;
        }

        private readonly ConditionalWeakTable<StartedJob, StartLinkUse> startLinkUses =
            new ConditionalWeakTable<StartedJob, StartLinkUse>();

        // What this machine's own records say about the start of the job a completion
        // or a cancel is about to end: the lease revision the start held and, on the
        // host, the payer the start itself recorded. It is read once, before the
        // native call, and holds numbers only, apart from the start record that keys
        // the one-link rule.
        private sealed class LocalStartEvidence
        {
            internal StartedJob Start;
            internal bool Cancel;
            internal bool Host;
            internal uint LeaseRevision;
            internal ulong RecordedPayer;

            // The link for the actor the record is bound to. Nothing here reads an
            // identity: the ledger hands in the one it resolved for the record.
            internal NativeProducerStartLink LinkFor(ulong actorSteamId)
            {
                // A client records only its own player's start (workers and automatic
                // production never start a job on a client) and links it only under
                // a lease the host granted, where the host records the payer of the
                // job from the same start's claim.
                if (!Host) return new NativeProducerStartLink(LeaseRevision, actorSteamId);
                // The host's start recorded no personal payer: a worker or an
                // automatic recipe started the job, or the lane does not arbitrate
                // the station. The start is linked and nobody is named.
                if (RecordedPayer == 0UL) return new NativeProducerStartLink(LeaseRevision, 0UL);
                // The host's start recorded its own player. A table that names another
                // player for the same recipe and revision says the job is not the one
                // this machine started, so nothing is linked.
                return RecordedPayer == actorSteamId
                    ? new NativeProducerStartLink(LeaseRevision, actorSteamId)
                    : default(NativeProducerStartLink);
            }
        }

        private static NativeProducerScope BeginNativeCraftAttribution(CraftSync receiver,
            CraftComponent component, LocalCraftCompletion completion)
        {
            try
            {
                // A remote completion applied here is a replica of work another
                // game ran, not an operation this machine produced.
                if (receiver == null || component == null ||
                    receiver.isApplyingRemoteCraftCompletion ||
                    receiver.isApplyingRemoteCraftState || GlobalRemoteApplyActive)
                    return null;
                CraftDefinition recipe = component.current_craft;
                if (recipe == null || string.IsNullOrEmpty(recipe.id)) return null;

                bool extraction = IsAutopsyExtractionCraft(component, recipe);
                NativeProducerStack[] consumed = extraction
                    ? ReadAutopsyConsumedItems(component)
                    : ReadConsumedItems(component);
                // The game keeps the last working object on the component, so an
                // automatic or gratitude recipe is the campaign's work however
                // recently a player stood at the station.
                bool playerRun = !HasAutonomousProduction(component) && IsLocalPlayerCraft(component);
                // The station is always named. The start is linked only for a
                // run by the local player, and only when this machine's record of
                // that start is the very job that completes now: both are read
                // here, before the native call, so a callback that later replaces
                // the record cannot change them.
                LocalStartEvidence start =
                    StartOfCompletion(receiver, component, recipe.id, completion, playerRun);
                return BeginWithLocalStart(receiver, start,
                    extraction ? NativeProducerKind.AutopsyOutput : NativeProducerKind.CraftOutput,
                    recipe.id, playerRun, consumed, null, SourceOfStation(component.wgo));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void CloseNativeCraftAttribution(NativeCraftCompletionScope scope,
            NativeProducerOutcome outcome)
        {
            NativeProducerScope attribution = scope?.Attribution;
            if (attribution == null) return;
            scope.Attribution = null;
            try
            {
                if (outcome == NativeProducerOutcome.Open)
                {
                    // The patch skipped the native call: no operation ran.
                    attribution.Discard();
                    return;
                }
                // ProcessFinishedCraft also returns normally after merely pausing a
                // blocked worker. Only a run that reached the game's own craft
                // bookkeeping finished a craft.
                if (outcome == NativeProducerOutcome.Completed && !scope.CraftFinished)
                    outcome = NativeProducerOutcome.Incomplete;
                attribution.Close(outcome);
            }
            catch (Exception)
            {
                // Observation only: the completion scope's own cleanup must run.
            }
        }

        // The game records a finished craft with GameSave.OnFinishedCraft, at the end
        // of ProcessFinishedCraft. Seeing it inside the completion's scope is the
        // evidence that this run completed the craft, not merely paused it.
        private static void NoteNativeCraftBookkeeping(NativeCraftCompletionScope frame,
            CraftDefinition craft)
        {
            try
            {
                if (frame != null && !frame.Closed && craft != null &&
                    ReferenceEquals(frame.Component?.current_craft, craft))
                    frame.CraftFinished = true;
            }
            catch (Exception)
            {
                // Attribution evidence only.
            }
        }

        internal static NativeCraftCancelAttribution BeginNativeCancelAttribution(
            CraftComponent craft)
        {
            try
            {
                CraftSync receiver = Instance;
                if (receiver == null || craft == null ||
                    receiver.isApplyingRemoteCraftCompletion ||
                    receiver.isApplyingRemoteCraftState || GlobalRemoteApplyActive)
                    return null;
                CraftDefinition recipe = craft.current_craft;
                if (recipe == null || string.IsNullOrEmpty(recipe.id)) return null;

                // The refund (the used items) and the cancellation's resource
                // parameter effects are different things: the first is read from
                // the craft's own list of used items, the second from the recipe's
                // set_when_cancelled resource list, and they are never merged.
                // The cancel names its station and, when the local player cancels a
                // job this machine started, links the start it recorded: the same
                // recipe and the station's current lease revision.
                LocalStartEvidence start = StartOfCancel(receiver, craft, recipe.id);
                NativeProducerScope scope = BeginWithLocalStart(receiver, start,
                    NativeProducerKind.CraftCancel, recipe.id, true, ReadConsumedItems(craft),
                    ReadCancellationEffects(recipe), SourceOfStation(craft.wgo));
                return scope == null ? null : new NativeCraftCancelAttribution { Scope = scope };
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal static void FinishNativeCancelAttribution(NativeCraftCancelAttribution state,
            bool ranOriginal)
        {
            NativeProducerScope scope = state?.Scope;
            if (scope == null) return;
            state.Scope = null;
            try
            {
                if (!ranOriginal) scope.Discard();
                else scope.Close(NativeProducerOutcome.Completed);
            }
            catch (Exception)
            {
                // Observation only.
            }
        }

        internal static void AbortNativeCancelAttribution(NativeCraftCancelAttribution state)
        {
            NativeProducerScope scope = state?.Scope;
            if (scope == null) return;
            state.Scope = null;
            try
            {
                scope.Close(NativeProducerOutcome.Aborted);
            }
            catch (Exception)
            {
                // Observation only: the game's exception is what must propagate.
            }
        }

        // The station an operation ran at, as ids. A read that fails names no
        // source: the record keeps everything else it would have had.
        internal static NativeProducerOperationSource SourceOfStation(WorldGameObject station)
        {
            try
            {
                return station == null
                    ? default(NativeProducerOperationSource)
                    : new NativeProducerOperationSource(station.obj_id, station.unique_id);
            }
            catch (Exception)
            {
                return default(NativeProducerOperationSource);
            }
        }

        // Opens the record of a completion or a cancel. With evidence of a start this
        // machine recorded, the ledger builds the link from the one identity it binds
        // the record to, and the record that carries the link is remembered for that
        // start. Nothing after the ledger call can throw, so an opened scope is
        // always returned to the seam that must close it.
        private static NativeProducerScope BeginWithLocalStart(CraftSync receiver,
            LocalStartEvidence start, NativeProducerKind kind, string recipeId, bool playerInitiated,
            NativeProducerStack[] consumed, string[] parameterEffects,
            NativeProducerOperationSource source)
        {
            if (start == null)
                return NativeProducerAttribution.Begin(kind, recipeId, playerInitiated, consumed,
                    parameterEffects, source, default(NativeProducerStartLink));
            NativeProducerScope scope = NativeProducerAttribution.Begin(kind, recipeId,
                playerInitiated, consumed, parameterEffects, source, start.LinkFor);
            receiver?.RememberStartLinkUse(start, scope);
            return scope;
        }

        // The start of a completion: only for a run by the local player, and only
        // against the revision the completion is judged by. Any failure to read
        // leaves no evidence and therefore no link.
        private static LocalStartEvidence StartOfCompletion(CraftSync receiver,
            CraftComponent component, string recipeId, LocalCraftCompletion completion, bool playerRun)
        {
            try
            {
                if (!playerRun ||
                    !TryReadCompletionLeaseRevision(receiver, component, recipeId, completion,
                        out uint revision))
                    return null;
                return receiver.EvidenceOfLocalStart(component.wgo.unique_id, recipeId, revision,
                    cancel: false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The start of a cancel: only when the local player cancels (not a worker or
        // an automatic recipe), against the station's current lease revision.
        private static LocalStartEvidence StartOfCancel(CraftSync receiver, CraftComponent craft,
            string recipeId)
        {
            try
            {
                long uniqueId = craft?.wgo?.unique_id ?? 0L;
                if (receiver == null || uniqueId <= 0L || HasAutonomousProduction(craft) ||
                    !IsLocalPlayerCraft(craft))
                    return null;
                return receiver.EvidenceOfLocalStart(uniqueId, recipeId,
                    receiver.CurrentStationLeaseRevision(uniqueId), cancel: true);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The lease revision a completion is judged against. A client's completion
        // record holds the revision of the lease it held when the native call began,
        // and only for the same station and recipe. The host captures no completion
        // record, so its own station revision is read, as the cancel reads it. Any
        // other case has no revision to compare and therefore no link.
        private static bool TryReadCompletionLeaseRevision(CraftSync receiver, CraftComponent component,
            string recipeId, LocalCraftCompletion completion, out uint revision)
        {
            revision = 0U;
            long uniqueId = component?.wgo?.unique_id ?? 0L;
            if (receiver == null || uniqueId <= 0L || string.IsNullOrEmpty(recipeId)) return false;
            if (completion != null)
            {
                if (completion.UniqueId != uniqueId || completion.CraftId != recipeId) return false;
                revision = completion.LeaseRevision;
                return true;
            }
            if (!receiver.IsHost) return false;
            revision = receiver.CurrentStationLeaseRevision(uniqueId);
            return true;
        }

        // The lease revision the station holds on this machine right now, read the
        // way RecordLocalStart reads it when it records a start: the host's own
        // counter, or the revision of the lease the client holds. Zero when none.
        private uint CurrentStationLeaseRevision(long uniqueId)
        {
            if (IsHost)
                return stationLeaseRevisions.TryGetValue(uniqueId, out uint hostRevision) ? hostRevision : 0U;
            return clientStationLeases.TryGetValue(uniqueId, out ClientLease lease) && lease != null
                ? lease.Revision : 0U;
        }

        // This machine's own record of the start (startedHere), exact or absent: the
        // record must exist, name the same recipe and hold the same lease revision,
        // and no earlier record of the same kind may already carry its link. The
        // payer is what the start recorded, never who works the station now: on the
        // host, the entry RecordLocalStart wrote in the payer table for the same
        // recipe and start revision (a worker's or an automatic start removes it).
        // Both tables are only read: they belong to the settlement lane.
        private LocalStartEvidence EvidenceOfLocalStart(long uniqueId, string recipeId, uint revision,
            bool cancel)
        {
            if (uniqueId <= 0L || !startedHere.TryGetValue(uniqueId, out StartedJob started) ||
                !IsExactStart(started, recipeId, revision, IsHost) || IsStartLinkUsed(started, cancel))
                return null;
            ulong recordedPayer = 0UL;
            if (IsHost && jobPayers.TryGetValue(uniqueId, out JobPayer job) && job != null &&
                job.RecipeId == recipeId && job.StartLeaseRevision == started.LeaseRevision)
                recordedPayer = job.Payer;
            return new LocalStartEvidence
            {
                Start = started, Cancel = cancel, Host = IsHost,
                LeaseRevision = started.LeaseRevision, RecordedPayer = recordedPayer
            };
        }

        // True only when the recorded start is of this recipe and this revision. A
        // client's revision of zero means it held no lease, which the craft lane
        // treats as unversioned and never as proof of a job (see the completion
        // resend), so it links nothing. The host's counter starts at zero: its own
        // work at a station no other player has touched is a real revision zero.
        private static bool IsExactStart(StartedJob started, string recipeId, uint revision,
            bool zeroIsARealRevision)
        {
            return started != null && !string.IsNullOrEmpty(recipeId) && started.RecipeId == recipeId &&
                started.LeaseRevision == revision && (revision != 0U || zeroIsARealRevision);
        }

        // One start, one linked completion and one linked cancel. The link of a start
        // is taken while a record of the same kind that carries it is still open, and
        // for good once such a record completed. A record that did not complete (the
        // native call threw, only paused a blocked worker, or never ran) frees it, so
        // the attempt that does complete is the one linked. A completion or a cancel
        // seen again for the same start (a replay, a later item of a job with an
        // amount above one) therefore names its station only.
        private bool IsStartLinkUsed(StartedJob started, bool cancel)
        {
            if (!startLinkUses.TryGetValue(started, out StartLinkUse use) || use == null) return false;
            NativeProducerOperation holder = cancel ? use.Cancel : use.Completion;
            return holder != null && (holder.Outcome == NativeProducerOutcome.Open ||
                holder.Outcome == NativeProducerOutcome.Completed);
        }

        // Never throws: the scope is already open and must reach its seam.
        private void RememberStartLinkUse(LocalStartEvidence start, NativeProducerScope scope)
        {
            try
            {
                NativeProducerOperation operation = scope?.Operation;
                if (start?.Start == null || operation == null || !operation.StartLink.IsPresent) return;
                StartLinkUse use = startLinkUses.GetValue(start.Start, _ => new StartLinkUse());
                if (start.Cancel) use.Cancel = operation;
                else use.Completion = operation;
            }
            catch (Exception)
            {
                // Observation only: the record keeps its link, and a later record of
                // the same start may then link again.
            }
        }

        // The attribution of the cancellation the game's own cancel would have made
        // for a payer whose materials another player's cancel returned: the credit
        // proof has already shown the very start and lease it links. The payer is the
        // proof's payer.
        private NativeProducerScope BeginNativePayerCreditAttribution(string recipeId,
            List<Item> used, WorldGameObject station, StartedJob started, uint jobLeaseRevision,
            ulong payerSteamId)
        {
            NativeProducerStartLink link;
            try
            {
                link = IsExactStart(started, recipeId, jobLeaseRevision, IsHost)
                    ? new NativeProducerStartLink(started.LeaseRevision, payerSteamId)
                    : default(NativeProducerStartLink);
            }
            catch (Exception) { link = default(NativeProducerStartLink); }
            return NativeProducerAttribution.Begin(NativeProducerKind.CraftCancel, recipeId,
                playerInitiated: true, consumed: StacksOf(used), parameterEffects: null,
                source: SourceOfStation(station), startLink: link);
        }

        // The refund of a start that failed. It names its station. The start never
        // became a job, so there is no start to link, and the record of an earlier job
        // at the station is not this refund's start.
        private static NativeProducerScope BeginNativeFailedStartAttribution(string recipeId,
            List<Item> refund, WorldGameObject station)
        {
            return NativeProducerAttribution.Begin(NativeProducerKind.CraftCancel, recipeId,
                playerInitiated: true, consumed: StacksOf(refund), parameterEffects: null,
                source: SourceOfStation(station), startLink: default(NativeProducerStartLink));
        }

        // Whether the local player, not a worker or an automatic recipe, ran the
        // craft. The game keeps the working object on the component.
        private static bool IsLocalPlayerCraft(CraftComponent craft)
        {
            WorldGameObject actor = craft?.GetOtherObj();
            return actor != null && ReferenceEquals(actor, MainGame.me?.player);
        }

        // The craft's own list of the items it took when it started. It holds only
        // items: the recipe's resource parameter effects are not in it.
        private static NativeProducerStack[] ReadConsumedItems(CraftComponent craft)
            => StacksOf(AttributionUsedItems?.GetValue(craft) as List<Item>);

        internal static NativeProducerStack[] StacksOf(List<Item> items)
        {
            if (items == null || items.Count == 0) return null;
            var stacks = new List<NativeProducerStack>(
                Math.Min(items.Count, NativeProducerAttribution.MaxConsumedStacks));
            for (int i = 0; i < items.Count &&
                    stacks.Count < NativeProducerAttribution.MaxConsumedStacks; i++)
            {
                Item item = items[i];
                if (item == null || string.IsNullOrEmpty(item.id)) continue;
                stacks.Add(new NativeProducerStack(item.id, item.value));
            }
            return stacks.ToArray();
        }

        // The resource parameters a cancellation changes, by name. A parameter is
        // not an item and never becomes one here.
        internal static string[] ReadCancellationEffects(CraftDefinition recipe)
        {
            GameRes effects = recipe?.set_when_cancelled;
            var names = effects == null ? null : AttributionResourceTypes?.GetValue(effects) as List<string>;
            if (names == null || names.Count == 0) return null;
            var kept = new List<string>(
                Math.Min(names.Count, NativeProducerAttribution.MaxParameterEffects));
            for (int i = 0; i < names.Count && kept.Count < NativeProducerAttribution.MaxParameterEffects; i++)
                if (!string.IsNullOrEmpty(names[i])) kept.Add(names[i]);
            return kept.ToArray();
        }
    }
}
