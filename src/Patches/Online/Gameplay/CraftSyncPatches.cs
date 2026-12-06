using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(CraftComponent), "CraftAsPlayer")]
    internal static class CraftAsPlayerLeasePatch
    {
        private static readonly MethodInfo CraftAsPlayerMethod = AccessTools.DeclaredMethod(
            typeof(CraftComponent),
            "CraftAsPlayer",
            new[]
            {
                typeof(CraftDefinition),
                typeof(Item),
                typeof(List<string>),
                typeof(List<Item>),
                typeof(bool),
                typeof(int),
                typeof(WorldGameObject)
            });

        static bool Prefix(
            CraftComponent __instance,
            CraftDefinition craft,
            Item try_use_particular_item,
            List<string> multiquality_ids,
            List<Item> override_needs,
            bool ignore_crafts_list,
            int amount,
            WorldGameObject other_obj_override,
            ref bool __result,
            out GraveyardKeeperCoop.Multiplayer.CraftSync.NativeCraftAsPlayerStart __state)
        {
            __state = null;
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null)
                return true;

            bool proceed = sync.TryAcquireStationLease(
                __instance,
                craft,
                () => CraftAsPlayerMethod?.Invoke(
                    __instance,
                    new object[]
                    {
                        craft,
                        try_use_particular_item,
                        multiquality_ids,
                        override_needs,
                        ignore_crafts_list,
                        amount,
                        other_obj_override
                    }));
            if (proceed)
            {
                __state = GraveyardKeeperCoop.Multiplayer.CraftSync.BeginNativeCraftAsPlayer(
                    __instance, craft, amount);
                return true;
            }

            // The UI may finish closing while the reliable grant is in flight. No
            // queue or material state has changed yet; a rejection simply leaves the
            // station idle.
            __result = true;
            return false;
        }

        static void Postfix(
            CraftComponent __instance,
            bool __result,
            GraveyardKeeperCoop.Multiplayer.CraftSync.NativeCraftAsPlayerStart __state)
        {
            if (__state != null && !__result)
                __state.Receiver?.NotifyLocalCraftStartFailed(__instance, __state);
        }
    }

    [HarmonyPatch(typeof(CraftComponent), "CraftReally")]
    internal static class CraftReallyPatch
    {
        private static readonly MethodInfo CraftReallyMethod = AccessTools.DeclaredMethod(
            typeof(CraftComponent),
            "CraftReally",
            new[]
            {
                typeof(CraftDefinition),
                typeof(Item),
                typeof(List<string>),
                typeof(List<Item>),
                typeof(bool),
                typeof(int),
                typeof(bool),
                typeof(bool),
                typeof(bool)
            });

        static bool Prefix(
            CraftComponent __instance,
            CraftDefinition craft,
            Item try_use_particular_item,
            List<string> multiquality_ids,
            List<Item> override_needs,
            bool ignore_crafts_list,
            int amount,
            bool for_gratitude_points,
            bool use_player_inv,
            bool start_by_player,
            ref bool __result,
            out GraveyardKeeperCoop.Multiplayer.CraftSync.NativeStartCustody __state)
        {
            __state = null;
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null)
                return true;

            if (!sync.PrepareStationCustodyBeforeNativeStart(__instance))
            {
                __result = false;
                return false;
            }

            bool proceed = sync.TryAcquireStationLease(
                __instance,
                craft,
                () => ReplayCraftReally(
                    __instance,
                    craft,
                    try_use_particular_item,
                    multiquality_ids,
                    override_needs,
                    ignore_crafts_list,
                    amount,
                    for_gratitude_points,
                    use_player_inv,
                    start_by_player));
            if (proceed)
            {
                // Observe only: what the native call takes is judged afterwards.
                __state = GraveyardKeeperCoop.Multiplayer.CraftSync.BeginNativeStart(
                    __instance, craft, amount, start_by_player);
                return true;
            }

            __result = false;
            return false;
        }

        static void Postfix(
            CraftComponent __instance,
            bool __result,
            bool ___is_crafting,
            GraveyardKeeperCoop.Multiplayer.CraftSync.NativeStartCustody __state)
        {
            if (__state == null)
                return;
            GraveyardKeeperCoop.Multiplayer.CraftSync.CompleteNativeStart(
                __instance, __state, __result, error: null);
            if (__result && ___is_crafting && __state.IsCommittedJobCurrent(__instance))
                MarkDirty(__instance);
        }

        // Harmony runs finalizers on success too and skips the postfix after a
        // throw. A throw after the job committed is claimed and published as a
        // start; a call that did not start returns the materials it took. The
        // game's own exception propagates unchanged.
        static Exception Finalizer(
            Exception __exception,
            CraftComponent __instance,
            bool __result,
            GraveyardKeeperCoop.Multiplayer.CraftSync.NativeStartCustody __state)
        {
            GraveyardKeeperCoop.Multiplayer.CraftSync.FinishNativeStart(
                __instance, __state, __result, __exception);
            return __exception;
        }

        private static void ReplayCraftReally(
            CraftComponent craftComponent,
            CraftDefinition craft,
            Item particularItem,
            List<string> multiqualityIds,
            List<Item> overrideNeeds,
            bool ignoreCraftsList,
            int amount,
            bool forGratitudePoints,
            bool usePlayerInventory,
            bool startByPlayer)
        {
            if (CraftReallyMethod == null || craftComponent == null)
                return;

            CraftReallyMethod.Invoke(
                craftComponent,
                new object[]
                {
                    craft,
                    particularItem,
                    multiqualityIds,
                    overrideNeeds,
                    ignoreCraftsList,
                    amount,
                    forGratitudePoints,
                    usePlayerInventory,
                    startByPlayer
                });
        }

        internal static void MarkDirty(CraftComponent craft)
        {
            if (craft?.wgo == null) return;
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null) return;
            sync.MarkDirty(craft.wgo.unique_id);
        }
    }

    [HarmonyPatch(typeof(CraftComponent), "TryStartCraftFromQueue")]
    internal static class TryStartCraftFromQueueLeasePatch
    {
        private static readonly MethodInfo TryStartMethod = AccessTools.DeclaredMethod(
            typeof(CraftComponent),
            "TryStartCraftFromQueue",
            new[] { typeof(bool), typeof(bool) });

        static bool Prefix(
            CraftComponent __instance,
            bool can_use_player_inventory,
            bool start_by_player)
        {
            if (__instance == null || __instance.is_crafting)
                return true;

            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null)
                return true;

            CraftDefinition intendedCraft = null;
            if (__instance.craft_queue != null)
            {
                for (int i = 0; i < __instance.craft_queue.Count; i++)
                {
                    if (__instance.craft_queue[i]?.craft != null)
                    {
                        intendedCraft = __instance.craft_queue[i].craft;
                        break;
                    }
                }
            }
            // With no queued recipe the game starts nothing, so there is no
            // start to gate. The game's End probes the queue after every
            // craft, including on a client that does not hold the station.
            if (intendedCraft == null)
                return true;

            // Vanilla decrements/removes its queue entry before entering CraftReally. Resolve prior station custody here
            // too, so a refused or interrupted refund leaves the exact next job queued for a later retry.
            if (!sync.PrepareStationCustodyBeforeNativeStart(__instance))
                return false;

            return sync.TryAcquireStationLease(
                __instance,
                intendedCraft,
                () =>
                {
                    TryStartMethod?.Invoke(
                        __instance,
                        new object[] { can_use_player_inventory, start_by_player });
                    if (!__instance.is_crafting)
                        sync.NotifyLocalCraftStartFailed(__instance);
                });
        }

        static void Postfix(CraftComponent __instance)
        {
            if (__instance != null && !__instance.is_crafting)
            {
                GraveyardKeeperCoop.Multiplayer.CraftSync.Instance
                    ?.NotifyLocalCraftStartFailed(__instance);
            }
        }
    }



    // The game's cancel drops the craft's used items at the station as a
    // refund, then ends the craft. The player holding the station, or the
    // host while no client holds it, cancels at once. A client without the
    // station asks the host for it and cancels on the grant if it holds the
    // station and the same craft is still running; otherwise the grant is
    // released unused.
    [HarmonyPatch(typeof(CraftComponent), "Cancel")]
    internal static class CraftCancelGatePatch
    {
        // Harmony gives a patch class one __state: the attribution of the native cancel and, in an online session, the
        // whole-batch cancel that makes the game's End end the job (CraftSync.BatchCancel.cs).
        internal sealed class CancelState
        {
            internal GraveyardKeeperCoop.Multiplayer.CraftSync.NativeCraftCancelAttribution Attribution;
            internal GraveyardKeeperCoop.Multiplayer.CraftSync.WholeBatchCancel Batch;
        }

        static bool Prefix(CraftComponent __instance, out CancelState __state)
        {
            __state = null;
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null || __instance == null)
                return true;

            string recipeId = __instance.current_craft?.id;
            int amount = __instance.craft_amount;
            bool runsNative = sync.MayCancelStationWork(__instance, () =>
            {
                if (sync.HoldsStation(__instance) && __instance.is_crafting && recipeId != null &&
                    __instance.current_craft?.id == recipeId && __instance.craft_amount == amount)
                {
                    if (!sync.RefundStationRecordBeforeCancel(__instance))
                    {
                        sync.HandBackStation(__instance);
                        return;
                    }
                    __instance.Cancel();
                    sync.HandBackStation(__instance);
                }
                else
                {
                    sync.ReleaseUnusedStationLease(__instance);
                }
            });
            // A station-held receipt must refund completely before native cancel clears its job. A refusal or an
            // ambiguous partial refund keeps the job and its receipt intact for retry/restart instead of giving both
            // the native cancel and the custody record authority to return the same inputs.
            if (runsNative && !sync.RefundStationRecordBeforeCancel(__instance))
                return false;

            // Observe only: the attribution opens for the invocation whose native
            // cancel is about to run, never for one the gate deferred or refused.
            // Then, in an online session, a running batch is cancelled as a whole: the
            // game's End counts one unit down, so the amount is set to one first and
            // the finalizer settles what the native cancel really did.
            if (runsNative)
                __state = new CancelState
                {
                    Attribution = GraveyardKeeperCoop.Multiplayer.CraftSync.BeginNativeCancelAttribution(__instance),
                    Batch = GraveyardKeeperCoop.Multiplayer.CraftSync.BeginWholeBatchCancel(__instance)
                };
            return runsNative;
        }

        static void Postfix(CancelState __state, bool __runOriginal)
        {
            GraveyardKeeperCoop.Multiplayer.CraftSync.FinishNativeCancelAttribution(__state?.Attribution, __runOriginal);
            if (!__runOriginal) GraveyardKeeperCoop.Multiplayer.CraftSync.NoteWholeBatchCancelSkipped(__state?.Batch);
        }

        static Exception Finalizer(Exception __exception, CancelState __state)
        {
            // Harmony runs finalizers on success too; a closed attribution and a closed
            // whole-batch cancel are inert.
            GraveyardKeeperCoop.Multiplayer.CraftSync.AbortNativeCancelAttribution(__state?.Attribution);
            GraveyardKeeperCoop.Multiplayer.CraftSync.CompleteWholeBatchCancel(__state?.Batch, __exception);
            return __exception;
        }
    }

    // The queue panel removes the entry and refunds a gratitude entry's
    // points before it cancels a running entry. A client without the station
    // asks for it, and on the grant the panel's three steps run on the
    // station that was pressed, not on whatever the shared panel shows now,
    // if the client holds the station and that entry is still there. The
    // station is then handed back. Deleting the running entry cancels the
    // craft, so it is refused on a game that holds no record of the craft's
    // materials; a queued entry's delete cancels nothing.
    [HarmonyPatch(typeof(CraftQueueGUI), "OnDeleteItemPressed")]
    internal static class CraftQueueDeleteGatePatch
    {
        static bool Prefix(
            CraftComponent.CraftQueueItem ci,
            bool is_current_craft,
            CraftComponent ____craft_component)
        {
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            CraftComponent craft = ____craft_component;
            if (sync == null || craft == null)
                return true;

            string recipeId = craft.current_craft?.id;
            int amount = craft.craft_amount;
            return sync.MayCancelStationWork(craft, () =>
            {
                bool stillThere = ci != null && sync.HoldsStation(craft) && (is_current_craft
                    ? craft.is_crafting && recipeId != null && craft.current_craft?.id == recipeId &&
                        craft.craft_amount == amount
                    : craft.craft_queue != null && craft.craft_queue.Contains(ci));
                if (!stillThere)
                {
                    sync.ReleaseUnusedStationLease(craft);
                    return;
                }
                // The record of the craft's materials may have been replaced while the request was out;
                // the steps below must not run without their cancel.
                if (is_current_craft && !sync.MayRunCancelSteps(craft))
                {
                    sync.ReleaseUnusedStationLease(craft);
                    return;
                }
                craft.craft_queue?.Remove(ci);
                // The points of a running gratitude entry that another player paid for go back to that player's
                // game with the rest of its refund, not to the player who deleted it.
                if (ci.is_gratitude_points_craft && !(is_current_craft && sync.HoldsSettlementLease(craft)))
                    craft.ReturnPlayerGratitudePoints();
                if (is_current_craft) craft.Cancel();
                sync.HandBackStation(craft);
            }, is_current_craft, ci != null && ci.is_gratitude_points_craft);
        }

        // A delete the game ran changed the station's queue, which marks no
        // state change of its own; marking it lets the host send the queue
        // before it grants the station to another player.
        static void Postfix(CraftComponent ____craft_component, bool __runOriginal)
        {
            if (__runOriginal) CraftReallyPatch.MarkDirty(____craft_component);
        }
    }

    // The cancel dialog clears the queue, cancels and then continues the
    // player's press at once, so it is offered only to the player holding the
    // station, or to the host while no client holds it: a client that had to
    // ask would be prompted again before its grant arrived.
    [HarmonyPatch(typeof(CraftGUI), "NeedToCancelCraftsDialog")]
    internal static class CraftCancelDialogGatePatch
    {
        static bool Prefix(CraftComponent craft, Action on_confirmed)
        {
            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            if (sync == null) return true;

            var disposition = sync.PrepareStationCancelDialog(craft, on_confirmed, out Action confirmation);
            if (disposition == GraveyardKeeperCoop.Multiplayer.CraftSync.CancelDialogDisposition.RunNative)
                return true;
            if (disposition == GraveyardKeeperCoop.Multiplayer.CraftSync.CancelDialogDisposition.Refused)
                return false;

            DialogGUI dialog = GUIElements.me?.dialog;
            if (dialog == null) return false;
            dialog.Open(
                "need_cancel_craft",
                "OK",
                delegate { confirmation(); },
                "Cancel",
                null,
                null,
                GameKey.Select,
                GameKey.Back,
                "",
                false,
                "");
            return false;
        }
    }

    [HarmonyPatch(typeof(CraftComponent), "EnqueueCraft")]
    internal static class CraftEnqueuePatch
    {
        static void Postfix(CraftComponent __instance)
        {
            CraftReallyPatch.MarkDirty(__instance);
        }
    }

    [HarmonyPatch(typeof(CraftComponent), "StartRemovalCraft")]
    internal static class CraftStartRemovalPatch
    {
        private static readonly MethodInfo StartRemovalCraftMethod = AccessTools.DeclaredMethod(
            typeof(CraftComponent), "StartRemovalCraft", new[] { typeof(CraftDefinition) });

        [ThreadStatic] private static bool replayingNativeStart;

        static bool Prefix(CraftComponent __instance, CraftDefinition craft, out bool __state)
        {
            __state = false;
            if (replayingNativeStart)
                return true;

            // MarkForRemoval sets this flag immediately before it calls StartRemovalCraft. A failed stock preflight must
            // undo that write and stop the native body before it drops recipe inputs or replaces the job.
            NativeStationRemovalStartOutcome PrepareWorker()
            {
                if (StartRemovalCraftMethod == null)
                    return NativeStationRemovalStartOutcome.Refused;
                try { return ZombieWorkerRemovalShims.PrepareLinkedWorkerForNativeCraftRemoval(__instance); }
                catch (Exception) { return NativeStationRemovalStartOutcome.Interrupted; }
            }

            void StartNative()
            {
                if (StartRemovalCraftMethod == null)
                    throw new InvalidOperationException("CraftComponent.StartRemovalCraft did not resolve.");
                replayingNativeStart = true;
                try
                {
                    ZombieWorkerRemovalShims.RunWithRemovalRecipeDropSuppressed(__instance?.wgo, () =>
                        StartRemovalCraftMethod.Invoke(__instance, new object[] { craft }));
                }
                catch (TargetInvocationException error) when (error.InnerException != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                    throw;
                }
                finally
                {
                    replayingNativeStart = false;
                }
            }

            var sync = GraveyardKeeperCoop.Multiplayer.CraftSync.Instance;
            NativeStationRemovalStartOutcome outcome = sync == null
                ? NativeStationRemovalStartOutcome.NotHandled
                : sync.RunNativeStationRemovalStartWithReceipt(__instance, PrepareWorker, StartNative);
            if (outcome == NativeStationRemovalStartOutcome.NotHandled)
            {
                if (!ZombieWorkerRemovalShims.ShouldAllowNativeDemolitionFallback(__instance))
                {
                    __instance.wgo.is_removing = false;
                    __state = true;
                    return false;
                }

                // With no station-held receipt, vanilla remains the source of recipe refunds. The worker still moves to stock
                // before its ground item is dropped; failure leaves the original job and worker linked.
                NativeStationRemovalStartOutcome worker = PrepareWorker();
                if (worker == NativeStationRemovalStartOutcome.Refused ||
                    worker == NativeStationRemovalStartOutcome.Interrupted)
                {
                    __instance.wgo.is_removing = false;
                    __state = true;
                    return false;
                }
                return true;
            }

            if (outcome != NativeStationRemovalStartOutcome.Started)
            {
                if (__instance?.wgo != null)
                    __instance.wgo.is_removing = false;
                __state = true;
                return false;
            }

            // The native method has already run under the custody reservation. Its drop is the sole refund owner; skip the
            // outer postfix because the replayed inner invocation already observed/published the new removal craft.
            __state = true;
            return false;
        }

        static void Postfix(CraftComponent __instance, bool __state)
        {
            if (__state) return;
            GraveyardKeeperCoop.Multiplayer.CraftSync.Instance
                ?.NotifyLocalCraftStarted(__instance);
            CraftReallyPatch.MarkDirty(__instance);
        }
    }


    [HarmonyPatch(typeof(WorldGameObject), "OnCraftStateChanged")]
    internal static class CraftStateChangedPatch
    {
        static void Postfix(WorldGameObject __instance)
        {
            var craft = __instance.components?.craft;
            if (craft == null) return;
            CraftReallyPatch.MarkDirty(craft);
        }
    }

    [HarmonyPatch(typeof(QuestSystem), "CheckKeyQuests")]
    internal static class RemoteCraftCompletionQuestPresentationPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(ref bool __result)
        {
            if (!GraveyardKeeperCoop.Multiplayer.CraftSync
                    .IsApplyingRemoteCraftCompletion)
            {
                return true;
            }

            // The worker already ran these quest checks and sends the resulting
            // canonical quest/cutscene events. Repeating them while the host records
            // craft completion can start the same reward script a second time.
            __result = false;
            return false;
        }
    }
}
