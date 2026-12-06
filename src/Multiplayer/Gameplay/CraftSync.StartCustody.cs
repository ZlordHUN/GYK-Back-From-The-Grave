using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The start stage of a craft, seen from the machine that runs it. The game's
    // CraftReally takes the materials out of the player's and the nearby shared
    // inventories first and starts the job last, and it is not atomic: a recipe
    // that spends a durability item or a particular item takes it before the
    // other materials are checked, and one that draws on the station's own items
    // checks them only after the player's materials are gone. A false result
    // leaves what it took in the craft's list of used items (or in its two
    // item fields), and a throw after the job committed skips the start patch's
    // postfix, so the paid job is never claimed or published.
    //
    // Nothing here changes what a successful start does. The finalizer acts only
    // when the call did not leave a running job of the requested recipe, and then
    // returns exactly the custody that call recorded, the way the game's own
    // Cancel does; or, when the job did commit, finishes the bookkeeping the
    // postfix would have done. No wire byte is involved.
    public partial class CraftSync
    {
        private static readonly FieldInfo StartUsedItemsField =
            typeof(CraftComponent).GetField("_cur_craft_items_used", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo StartDurabilityItemField =
            typeof(CraftComponent).GetField("_dur_item", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo StartParticularItemField =
            typeof(CraftComponent).GetField("_current_item", BindingFlags.Instance | BindingFlags.NonPublic);
        private const int MaxStartRefundItems = 64;
        private const float StationFeedbackSeconds = 2f;
        [ThreadStatic] private static NativeStartCustody activeNativeStartCustody;

        internal sealed class NativeCraftAsPlayerStart
        {
            internal CraftSync Receiver;
            internal CraftComponent Craft;
            internal CraftSnapshotContext Context;
            internal CraftEventTarget Target;
            internal WorldGameObject Actor, PreviousWorkingActor, WorkingActor;
            internal ulong ActorSteamId;
            internal long UniqueId;
            internal CraftDefinition RequestedRecipe, PreviousRecipe;
            internal int RequestedAmount, PreviousAmount;
            internal bool PreviousIsCrafting, HadClientLease, HadLocalOwnership;
            internal object ClientLease;

            internal bool IsCurrent(CraftComponent craft, bool requireOwnedLease)
            {
                try
                {
                    if (Receiver == null || !ReferenceEquals(Receiver, Instance) ||
                        !ReferenceEquals(Craft, craft) || Context == null || Target == null ||
                        !ReferenceEquals(Context.Player, Actor) || ActorSteamId == 0UL ||
                        !ReferenceEquals(Context.Session, Target.Context?.Session) ||
                        Context.Session?.LocalActorSteamId != ActorSteamId ||
                        !Context.IsCurrent() || !Context.Authorize(outgoing: true) ||
                        !Context.IsCurrent() || !Target.IsCurrent() ||
                        !ReferenceEquals(Target.Wgo, craft?.wgo) || Target.UniqueId != UniqueId ||
                        !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(UniqueId, false), Target.Wgo) ||
                        craft == null || craft.is_crafting || PreviousIsCrafting ||
                        !ReferenceEquals(craft.current_craft, PreviousRecipe) ||
                        (craft.craft_amount != PreviousAmount && craft.craft_amount != RequestedAmount))
                        return false;
                    WorldGameObject workingActor = craft.GetOtherObj();
                    if (!ReferenceEquals(workingActor, WorkingActor) &&
                        !(PreviousWorkingActor == null && workingActor == null)) return false;

                    bool hasClientLease = Receiver.clientStationLeases.TryGetValue(
                        UniqueId, out ClientLease currentClientLease);
                    bool hasLocalOwnership = Receiver.locallyOwnedCrafts.Contains(UniqueId);
                    if (requireOwnedLease)
                    {
                        if (HadClientLease != hasClientLease || HadLocalOwnership != hasLocalOwnership ||
                            (HadClientLease && !ReferenceEquals(currentClientLease, ClientLease))) return false;
                    }
                    else if (hasClientLease || hasLocalOwnership) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        internal static NativeCraftAsPlayerStart BeginNativeCraftAsPlayer(
            CraftComponent craft, CraftDefinition recipe, int amount)
        {
            CraftSync receiver = Instance;
            receiver?.ClearPayerStartPrefix();
            if (receiver == null || !receiver.IsSyncEnabled || !receiver.IsOnline || craft == null ||
                !receiver.ShouldArbitrateStation(craft, recipe) ||
                !receiver.TryCaptureCraftSessionContext(CSteamID.Nil,
                    out CraftSnapshotContext context, authenticate: false) ||
                !context.IsCurrent() || !context.Authorize(outgoing: true) || !context.IsCurrent() ||
                !CraftEventTarget.TryCapture(context, craft.wgo, craft, out CraftEventTarget target) ||
                !context.IsCurrent() || !target.IsCurrent() ||
                !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(target.UniqueId, false), target.Wgo))
                return null;

            WorldGameObject previousWorkingActor = craft.GetOtherObj();
            ulong actorSteamId = context.Session?.LocalActorSteamId ?? 0UL;
            var state = new NativeCraftAsPlayerStart
            {
                Receiver = receiver, Craft = craft, Context = context, Target = target,
                Actor = context.Player, ActorSteamId = actorSteamId, UniqueId = target.UniqueId,
                PreviousWorkingActor = previousWorkingActor,
                WorkingActor = previousWorkingActor ?? context.Player,
                RequestedRecipe = recipe, RequestedAmount = amount,
                PreviousIsCrafting = craft.is_crafting,
                PreviousRecipe = craft.current_craft, PreviousAmount = craft.craft_amount,
                HadClientLease = receiver.clientStationLeases.TryGetValue(
                    target.UniqueId, out ClientLease clientLease),
                ClientLease = clientLease,
                HadLocalOwnership = receiver.locallyOwnedCrafts.Contains(target.UniqueId)
            };
            if (actorSteamId == 0UL || (!state.HadClientLease && !state.HadLocalOwnership) ||
                !state.IsCurrent(craft, requireOwnedLease: true)) return null;
            receiver.CapturePayerStartPrefix(craft);
            return state;
        }

        internal void NotifyLocalCraftStartFailed(CraftComponent craft, NativeCraftAsPlayerStart state)
        {
            ClearPayerStartPrefix();
            if (state == null || !ReferenceEquals(state.Receiver, this) ||
                SuppressCleanupDuringLocalCraftEnd(craft) || !state.IsCurrent(craft, requireOwnedLease: true))
                return;

            long uniqueId = state.UniqueId;
            CancelPendingCraftWorkRelease(uniqueId);
            if (!state.IsCurrent(craft, requireOwnedLease: true)) return;
            if (state.HadClientLease)
            {
                if (!clientStationLeases.TryGetValue(uniqueId, out ClientLease current) ||
                    !ReferenceEquals(current, state.ClientLease)) return;
                clientStationLeases.Remove(uniqueId);
            }
            if (state.HadLocalOwnership) locallyOwnedCrafts.Remove(uniqueId);
            localAuthorityReleaseAt.Remove(uniqueId);
            if (!state.IsCurrent(craft, requireOwnedLease: false)) return;
            if (!IsHost)
            {
                if (!state.IsCurrent(craft, requireOwnedLease: false)) return;
                SendAuthorityRelease(craft, state.Target,
                    () => state.IsCurrent(craft, requireOwnedLease: false));
            }
        }

        // Why the last station lease decision on this receiver was Blocked, so that a
        // caller whose player pressed something can tell a refusal nobody has reported
        // (the station or session was not ready) from one that already spoke (in use) or
        // is only waiting for an answer (waiting, retry delay).
        private enum StationBlock : byte { None, NotReady, Busy, Waiting, RetryDelay }
        private StationBlock lastStationBlock;

        /// <summary>
        /// What one patched invocation of <c>CraftComponent.CraftReally</c> carries from its prefix
        /// to its postfix and finalizer: the receiver that admitted the call, the recipe it was asked
        /// to start and the custody fields as they were before the call.
        /// </summary>
        internal sealed class NativeStartCustody
        {
            internal CraftSync Receiver;
            internal CraftComponent Craft;
            internal CraftSnapshotContext Context;
            internal CraftEventTarget Target;
            internal WorldGameObject Actor;
            internal WorldGameObject PreviousWorkingActor;
            internal WorldGameObject WorkingActor;
            internal ulong ActorSteamId;
            internal long UniqueId;
            internal CraftDefinition Recipe;
            internal string RecipeId;
            internal int RequestedAmount;
            internal bool StartByPlayer;
            internal bool PreviousIsCrafting;
            internal CraftDefinition PreviousRecipe;
            internal int PreviousAmount;
            internal StartedJob PreviousStartedJob;
            internal bool HadPreviousStartedJob;
            internal bool HadClientLease, HadLocalOwnership;
            internal object ClientLease;
            internal uint ClientLeaseRevision;
            internal bool Admitted;
            internal bool Settled;
            internal bool EventStartRecorded;
            internal bool Invalid;
            internal bool Closed;
            internal NativeStartCustody Parent;
            internal object PreviousUsed;
            internal Item PreviousDurability, PreviousParticular;
            internal string ContainerDeltaKey;
            internal List<long> ContainerDeltaUids;
            internal Dictionary<long, CraftContainerSnapshot> ContainerDeltaBefore;

            internal bool IsSessionTargetCurrent(CraftComponent craft)
            {
                if (Invalid || Closed || !ReferenceEquals(activeNativeStartCustody, this) ||
                    Receiver == null || !ReferenceEquals(Receiver, Instance) ||
                    !ReferenceEquals(Craft, craft) || Context == null || Target == null ||
                    !ReferenceEquals(Context.Player, Actor) || ActorSteamId == 0UL ||
                    Context.Session?.LocalActorSteamId != ActorSteamId ||
                    !ReferenceEquals(craft?.wgo, Target.Wgo) || Target.UniqueId != UniqueId)
                    return false;
                try
                {
                    if (!Context.IsCurrent() || !Context.Authorize(outgoing: true) ||
                        !Context.IsCurrent() || !Target.IsCurrent() ||
                        !ReferenceEquals(craft.wgo, Target.Wgo) || Target.Wgo.unique_id != UniqueId ||
                        !ReferenceEquals(WorldMap.GetWorldGameObjectByUniqueId(UniqueId, false), Target.Wgo))
                        return false;
                    WorldGameObject currentWorkingActor = craft.GetOtherObj();
                    if (!ReferenceEquals(currentWorkingActor, WorkingActor) &&
                        !(PreviousWorkingActor == null && currentWorkingActor == null)) return false;
                    return true;
                }
                catch (Exception) { return false; }
            }

            internal bool IsOriginalStartedHereCurrent()
            {
                return HadPreviousStartedJob
                    ? Receiver.startedHere.TryGetValue(UniqueId, out StartedJob current) &&
                        ReferenceEquals(current, PreviousStartedJob)
                    : !Receiver.startedHere.ContainsKey(UniqueId);
            }

            internal bool IsOriginalLeaseCurrent()
            {
                if (Receiver == null) return false;
                bool hasLease = Receiver.clientStationLeases.TryGetValue(
                    UniqueId, out ClientLease currentLease);
                if (hasLease != HadClientLease ||
                    (HadClientLease && (!ReferenceEquals(currentLease, ClientLease) ||
                        currentLease.Revision != ClientLeaseRevision)))
                    return false;
                return Receiver.locallyOwnedCrafts.Contains(UniqueId) == HadLocalOwnership;
            }

            internal bool IsFailedInvocationCurrent(CraftComponent craft, List<Item> used,
                Item durability, Item particular)
            {
                return IsFailedContextAndJobCurrent(craft) &&
                    ReferenceEquals(StartUsedItemsField?.GetValue(craft), used) &&
                    ReferenceEquals(StartDurabilityItemField?.GetValue(craft), durability) &&
                    ReferenceEquals(StartParticularItemField?.GetValue(craft), particular);
            }

            internal bool IsFailedContextAndJobCurrent(CraftComponent craft) =>
                IsSessionTargetCurrent(craft) && !craft.is_crafting &&
                ReferenceEquals(craft.current_craft, PreviousRecipe) &&
                (craft.craft_amount == PreviousAmount || craft.craft_amount == RequestedAmount) &&
                IsOriginalStartedHereCurrent();

            internal bool IsCommittedInvocationCurrent(CraftComponent craft)
            {
                return IsSessionTargetCurrent(craft) && !PreviousIsCrafting && craft.is_crafting &&
                    ReferenceEquals(craft.current_craft, Recipe) && craft.craft_amount == RequestedAmount &&
                    IsOriginalStartedHereCurrent();
            }

            internal bool IsCommittedJobCurrent(CraftComponent craft) =>
                IsSessionTargetCurrent(craft) && craft.is_crafting &&
                ReferenceEquals(craft.current_craft, Recipe) && craft.craft_amount == RequestedAmount;

            internal void Close()
            {
                Closed = true;
                if (!ReferenceEquals(activeNativeStartCustody, this)) return;
                NativeStartCustody parent = Parent;
                while (parent != null && parent.Closed) parent = parent.Parent;
                activeNativeStartCustody = parent;
            }
        }

        /// <summary>
        /// Called by the start patch's prefix once the lease gate let the native call run. It only
        /// reads: a failure to observe leaves the call exactly as the game would run it.
        /// </summary>
        internal static NativeStartCustody BeginNativeStart(
            CraftComponent craft, CraftDefinition recipe, int amount, bool startByPlayer)
        {
            // Online play only: offline and with the lane disabled the game's own start stands.
            CraftSync receiver = Instance;
            var state = new NativeStartCustody
            {
                Parent = activeNativeStartCustody,
                Craft = craft,
                Receiver = receiver != null && receiver.IsSyncEnabled && receiver.IsOnline ? receiver : null,
                Recipe = recipe, RecipeId = recipe?.id ?? string.Empty,
                RequestedAmount = amount, StartByPlayer = startByPlayer,
                Admitted = true
            };
            if (state.Parent != null && ReferenceEquals(state.Parent.Craft, craft))
                state.Parent.Invalid = true;
            activeNativeStartCustody = state;
            try
            {
                if (craft == null || state.Receiver == null) return state;
                if (!state.Receiver.TryCaptureCraftSessionContext(
                        CSteamID.Nil, out CraftSnapshotContext context, authenticate: false) ||
                    !context.IsCurrent() || !context.Authorize(outgoing: true) || !context.IsCurrent() ||
                    !CraftEventTarget.TryCapture(context, craft.wgo, craft, out CraftEventTarget target) ||
                    !context.IsCurrent() || !target.IsCurrent())
                {
                    state.Receiver = null;
                    return state;
                }
                state.Context = context;
                state.Target = target;
                state.Actor = context.Player;
                state.ActorSteamId = context.Session?.LocalActorSteamId ?? 0UL;
                state.UniqueId = target.UniqueId;
                state.PreviousWorkingActor = craft.GetOtherObj();
                state.WorkingActor = state.PreviousWorkingActor ?? context.Player;
                if (!state.IsSessionTargetCurrent(craft))
                {
                    state.Receiver = null;
                    return state;
                }
                state.PreviousIsCrafting = craft.is_crafting;
                state.PreviousRecipe = craft.current_craft;
                state.PreviousAmount = craft.craft_amount;
                state.HadPreviousStartedJob = state.Receiver.startedHere.TryGetValue(
                    state.UniqueId, out state.PreviousStartedJob);
                state.HadClientLease = state.Receiver.clientStationLeases.TryGetValue(
                    state.UniqueId, out ClientLease clientLease);
                state.ClientLease = clientLease;
                state.ClientLeaseRevision = clientLease?.Revision ?? 0U;
                state.HadLocalOwnership = state.Receiver.locallyOwnedCrafts.Contains(state.UniqueId);
                state.PreviousUsed = StartUsedItemsField?.GetValue(craft);
                state.PreviousDurability = StartDurabilityItemField?.GetValue(craft) as Item;
                state.PreviousParticular = StartParticularItemField?.GetValue(craft) as Item;
                if (!state.IsSessionTargetCurrent(craft) || !state.IsOriginalLeaseCurrent() ||
                    !state.IsOriginalStartedHereCurrent())
                    state.Receiver = null;
                if (state.Receiver != null) state.Receiver.BeginContainerDeltaStart(state);
            }
            catch (Exception)
            {
                // Observation only. Without a baseline nothing is judged stranded.
                state.Receiver = null;
            }
            return state;
        }

        /// <summary>
        /// Called by the start patch's finalizer, which Harmony runs on success too. A call that left a
        /// running job of the requested recipe is a start; one that threw after committing it gets the
        /// bookkeeping the skipped postfix would have done; one that did not start returns what it took.
        /// Never throws, and never replaces the game's own exception.
        /// </summary>
        internal static void FinishNativeStart(CraftComponent craft, NativeStartCustody state, bool result,
            Exception error)
        {
            CompleteNativeStart(craft, state, result, error);
            state?.Close();
        }

        internal static void CompleteNativeStart(CraftComponent craft, NativeStartCustody state,
            bool result, Exception error)
        {
            if (state == null || !state.Admitted || state.Settled) return;
            state.Settled = true;
            try
            {
                CraftSync receiver = state.Receiver;
                if (receiver == null || craft == null || state.Recipe == null ||
                    !state.IsSessionTargetCurrent(craft))
                {
                    receiver?.ReleaseContainerDeltaStart(state);
                    return;
                }
                if (craft.is_crafting)
                {
                    // A job is attributable only when this invocation began idle
                    // and the exact requested recipe and amount now run on its
                    // original station in its original actor/session.
                    if (state.IsCommittedInvocationCurrent(craft))
                    {
                        if (error != null) receiver.ClaimCommittedStart(craft, state);
                        else if (result) receiver.NotifyLocalCraftStarted(craft, state);
                        receiver.FinishContainerDeltaStart(state);
                    }
                    else receiver.ReleaseContainerDeltaStart(state);
                    return;
                }
                // A normal return that left no job is judged by the patch's postfix (an instant craft
                // ends inside the call and also leaves none); only a false result or a throw before
                // the job committed can have stranded what was taken.
                if (error == null && result)
                {
                    receiver.ReleaseContainerDeltaStart(state);
                    return;
                }
                if (!state.IsFailedInvocationCurrent(craft,
                        StartUsedItemsField?.GetValue(craft) as List<Item>,
                        StartDurabilityItemField?.GetValue(craft) as Item,
                        StartParticularItemField?.GetValue(craft) as Item)) return;
                receiver.ReleaseContainerDeltaStart(state);
                receiver.NotifyLocalCraftStartFailed(craft, state);
                receiver.ReturnStrandedStartCustody(craft, state, failedWithoutThrow: error == null);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CraftSync] The start custody check failed: " + ex.GetType().Name);
            }
        }

        // The native call threw after it had committed the job, so the patch's postfix never ran. The
        // job and the materials it holds exist on this game only until the host hears of them; do what
        // the postfix does for a start.
        private void ClaimCommittedStart(CraftComponent craft, NativeStartCustody state)
        {
            if (state == null || !state.IsCommittedInvocationCurrent(craft)) return;
            NotifyLocalCraftStarted(craft, state);
            if (state.IsSessionTargetCurrent(craft) && state.IsCommittedJobCurrent(craft))
                MarkDirty(craft.wgo.unique_id);
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} A native start callback failed after the craft committed on {craft?.wgo?.obj_id}; " +
                "the running job was claimed and published as a normal start.");
        }

        // What the failed call recorded as taken: the fresh list of used items the game builds at the top
        // of CraftReally, a durability item it removed, and a particular item it removed. Items a body
        // part craft handles (the autopsy transaction owns its own rollback) are never judged here.
        private void ReturnStrandedStartCustody(CraftComponent craft, NativeStartCustody state, bool failedWithoutThrow)
        {
            CraftDefinition recipe = state.Recipe;
            if (craft == null || recipe == null || state.Target == null ||
                recipe.IsBodyPartExtractionCraft() || recipe.IsBodyPartInsertionCraft() ||
                !state.IsFailedContextAndJobCurrent(craft)) return;
            WorldGameObject station = state.Target.Wgo;

            // The game starts with a fresh list of used items and no particular item, so a list that
            // is still the one from before the call proves the call never reached the point where it
            // takes anything: nothing is stranded, and a particular item that is still set is stale.
            var refund = new List<Item>();
            var used = StartUsedItemsField?.GetValue(craft) as List<Item>;
            if (used == null || ReferenceEquals(used, state.PreviousUsed)) return;
            for (int i = 0; i < used.Count && refund.Count < MaxStartRefundItems; i++)
                AddRefundItem(refund, used[i]);

            // The durability item is not reset by a start (a craft of several items keeps it), so it
            // is this call's only when it is not the one held before.
            var durability = StartDurabilityItemField?.GetValue(craft) as Item;
            bool tookDurability = recipe.takes_item_durability && durability != null &&
                !ReferenceEquals(durability, state.PreviousDurability);
            if (tookDurability && refund.Count < MaxStartRefundItems) AddRefundItem(refund, durability);

            var particular = StartParticularItemField?.GetValue(craft) as Item;
            bool tookParticular = particular != null && particular.definition != null &&
                particular.definition.stack_count == 1;
            if (tookParticular && refund.Count < MaxStartRefundItems) AddRefundItem(refund, particular);
            if (refund.Count == 0) return;
            if (!state.IsFailedInvocationCurrent(craft, used, durability, particular)) return;

            // The refund is attributed like the game's own cancel refund: the same registry site, the
            // stacks it returns as the operation's consumed items.
            NativeProducerScope scope = null;
            try
            {
                scope = BeginNativeFailedStartAttribution(recipe.id, refund, station);
            }
            catch (Exception) { scope = null; }

            // The durability the start charged is part of what the game's cancel gives back.
            bool restoredDurability = failedWithoutThrow && tookDurability;
            bool dropped = false;
            try
            {
                if (!state.IsFailedInvocationCurrent(craft, used, durability, particular)) return;
                if (restoredDurability) durability.durability += recipe.dur_needs_item;
                if (!state.IsFailedInvocationCurrent(craft, used, durability, particular)) return;
                station.DropItems(refund, Direction.None);
                dropped = true;
            }
            catch (Exception ex)
            {
                if (restoredDurability &&
                    state.IsFailedInvocationCurrent(craft, used, durability, particular))
                    durability.durability -= recipe.dur_needs_item;
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Returning the ingredients of a failed start on {station.obj_id} failed: {ex.GetType().Name}");
            }
            finally
            {
                try { scope?.Close(dropped ? NativeProducerOutcome.Completed : NativeProducerOutcome.Aborted); }
                catch (Exception) { }
            }
            // A drop that failed leaves the records in place: a later cancel still refunds them.
            if (!dropped || !state.IsFailedInvocationCurrent(craft, used, durability, particular)) return;

            // What was returned must not be returned again by a later native cancel.
            var emptyUsed = new List<Item>();
            if (!state.IsFailedInvocationCurrent(craft, used, durability, particular)) return;
            StartUsedItemsField?.SetValue(craft, emptyUsed);
            if (!state.IsFailedContextAndJobCurrent(craft) ||
                !ReferenceEquals(StartUsedItemsField?.GetValue(craft), emptyUsed)) return;
            if (tookDurability)
            {
                if (!ReferenceEquals(StartDurabilityItemField?.GetValue(craft), durability)) return;
                StartDurabilityItemField?.SetValue(craft, state.PreviousDurability);
            }
            if (!state.IsFailedContextAndJobCurrent(craft) ||
                !ReferenceEquals(StartUsedItemsField?.GetValue(craft), emptyUsed) ||
                (tookDurability && !ReferenceEquals(
                    StartDurabilityItemField?.GetValue(craft), state.PreviousDurability))) return;
            if (tookParticular)
            {
                if (!ReferenceEquals(StartParticularItemField?.GetValue(craft), particular)) return;
                StartParticularItemField?.SetValue(craft, null);
            }
            if (!state.IsFailedContextAndJobCurrent(craft)) return;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} A craft start on {station.obj_id} (uid={station.unique_id}) failed after taking " +
                $"{refund.Count} item stack(s); they were dropped at the station.");
            if (state.IsFailedContextAndJobCurrent(craft))
                ShowStationRefusal(
                    "The craft could not start, so its ingredients were returned at the workstation.",
                    "Not started");
        }

        private static void AddRefundItem(List<Item> refund, Item item)
        {
            if (item == null || string.IsNullOrEmpty(item.id)) return;
            for (int i = 0; i < refund.Count; i++)
                if (ReferenceEquals(refund[i], item)) return;
            refund.Add(item);
        }

        /// <summary>
        /// The game's feedback for a refused interaction: the red bubble over the local character plus one
        /// chat line. It never decides anything and never throws; callers rate-limit it.
        /// </summary>
        private void ShowStationRefusal(string chatLine, string bubbleText)
        {
            try
            {
                WorldGameObject player = MainGame.me?.player;
                if (player != null)
                    EffectBubblesManager.ShowImmediately(
                        player.bubble_pos,
                        bubbleText,
                        EffectBubblesManager.BubbleColor.Red,
                        true,
                        -1f,
                        false);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} The workstation refusal bubble could not be shown: {ex.Message}");
            }

            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage("[System] " + chatLine);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogDebug($"{LogPrefix} The workstation refusal chat line could not be shown: {ex.Message}");
            }
        }

        // The station or the session was not ready when the player acted, so nothing was asked
        // of the host and nothing happened.
        private void ReportStationNotReady(CraftComponent craft)
        {
            TryShowStationRefusal(craft?.wgo?.unique_id ?? 0L,
                "That workstation is not ready yet. Try again in a moment.", "Not ready");
        }

        /// <summary>
        /// A refusal for a station: shown at most once every two seconds per station, sharing the window
        /// of the in-use and cancel lines, so one cause never produces a burst.
        /// </summary>
        private bool TryShowStationRefusal(long uniqueId, string chatLine, string bubbleText)
        {
            float now = Time.realtimeSinceStartup;
            if (stationBusyMessageAt.TryGetValue(uniqueId, out float lastAt) && now - lastAt < StationFeedbackSeconds)
                return false;
            stationBusyMessageAt[uniqueId] = now;
            ShowStationRefusal(chatLine, bubbleText);
            return true;
        }
    }
}
