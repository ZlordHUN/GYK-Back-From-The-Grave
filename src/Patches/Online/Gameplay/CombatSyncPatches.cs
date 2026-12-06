using System;
using HarmonyLib;
using UnityEngine;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class CombatSyncPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.hp), MethodType.Setter)]
        [HarmonyPrefix]
        internal static void HpSet_Prefix(WorldGameObject __instance, ref float value)
        {
            if (__instance == null || __instance.is_player) return;
            if (MainGame.me?.player == __instance) return;
            // A mirror keeps its hit points: its native write is a claim to the holder, never a change (d-floor2b5).
            if (GraveyardKeeperCoop.Multiplayer.DungeonMirrorMarks.IsMirror(__instance))
            {
                GraveyardKeeperCoop.Multiplayer.DungeonMirrorSync.TakeMirrorHpWrite(__instance, ref value, IsApplyingRemoteState());
                return;
            }
            if (!IsSyncEnabled()) return;
            if (IsApplyingRemoteState()) return;

            float currentHp = __instance.hp;
            if (Mathf.Approximately(currentHp, value)) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            // A shared mob's write is a hit claim or a canonical write, never a queued absolute value.
            if (sync.TryTakeSharedMobHpWrite(__instance, ref value)) return;
            // A shared ordinary object's work is summed by the host, not queued as an absolute HP (decision 106).
            if (sync.TryTakeSharedWorkWrite(__instance, ref value)) return;
            sync.QueueWgoHpChange(__instance.unique_id, value);
        }

        [HarmonyPatch(typeof(WorldGameObject), "DoPreZeroHPActivity")]
        [HarmonyPrefix]
        internal static bool DoPreZeroHPActivity_Prefix(WorldGameObject __instance)
        {
            if (__instance == null) return true;
            // Another game claimed this death; this game plays its
            // presentation only and neither runs the activity nor claims it.
            if (!GraveyardKeeperCoop.Multiplayer.RemoteDeathDropPolicy.MayRunPreZeroActivity(
                    GraveyardKeeperCoop.Multiplayer.CombatSync.IsRemoteDeath(__instance)))
                return false;
            if (__instance.is_player) return true;
            if (!IsSyncEnabled()) return true;
            if (IsApplyingRemoteState()) return true;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return true;

            // A member's local zero on a shared mob waits for the host's answer.
            if (sync.TryDeferSharedMobDeath(__instance))
                return false;

            // An ordinary object runs its whole activity at once, so a local
            // hit's claim on one waits for the host's round instead (protocol
            // revision 62); only the winner's granted run comes through here.
            if (sync.TryDeferLocalObjectDeath(__instance))
                return false;

            // Claim before the activity runs and send the claim as the death
            // animation, so a peer whose hit also brought the object to zero
            // settles the tie before its own dying animation ends. A repeated
            // call for an object state this game already claimed sends
            // nothing.
            if (sync.TryBeginLocalDeathClaim(__instance))
                sync.SendWgoDeathAnimationEvent(__instance.unique_id, __instance.obj_id,
                    GraveyardKeeperCoop.Multiplayer.CombatSync.DeathBindingOf(__instance));
            return true;
        }

        // The native hit on a mob is bracketed by the shared-hit hooks: the
        // window of its HP writes, then the claim (or the host's own hit).
        [HarmonyPatch(typeof(CombatComponent), nameof(CombatComponent.HitOther))]
        [HarmonyPrefix]
        internal static void HitOther_SharedPrefix(CombatComponent other_combat_component)
        {
            GraveyardKeeperCoop.Multiplayer.CombatSync sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            // A member holder judges a hit on its own floor mob natively (d-floor2b5): no shared window.
            if (sync.IsNativeFloorHitJudgedHere(other_combat_component?.wgo)) return;
            sync.BeginSharedMobNativeHit(other_combat_component?.wgo);
        }

        [HarmonyPatch(typeof(CombatComponent), nameof(CombatComponent.HitOther))]
        [HarmonyPostfix]
        internal static void HitOther_SharedPostfix(CombatComponent other_combat_component, bool __result)
        {
            GraveyardKeeperCoop.Multiplayer.CombatSync.Instance?.EndSharedMobNativeHit(other_combat_component?.wgo, __result);
        }

        // A script's own zero-health action is not a hit and is never
        // deferred.
        [HarmonyPatch(typeof(NodeCanvas.Tasks.Actions.Action_DoZeroHP), "OnExecute")]
        [HarmonyPrefix]
        internal static void DoZeroHpAction_Prefix(out bool __state)
        {
            GraveyardKeeperCoop.Multiplayer.CombatSync.EnterObjectDeathScript();
            __state = true;
        }

        [HarmonyPatch(typeof(NodeCanvas.Tasks.Actions.Action_DoZeroHP), "OnExecute")]
        [HarmonyFinalizer]
        internal static Exception DoZeroHpAction_Finalizer(Exception __exception, bool __state)
        {
            if (__state)
                GraveyardKeeperCoop.Multiplayer.CombatSync.ExitObjectDeathScript();
            return __exception;
        }

        // Tool work on an object whose death claim is pending is refused, so a
        // tool driven by its animation spends no energy or durability on an
        // object standing at zero. The health before the hit tells the
        // postfix whether the game's tool and craft checks let the hit through.
        [HarmonyPatch(typeof(HPActionComponent), nameof(HPActionComponent.DoAction),
            new[] { typeof(WorldGameObject), typeof(float), typeof(bool) })]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool HpDoAction_ObjectDeath_Prefix(
            HPActionComponent __instance,
            ref bool __result,
            out float __state)
        {
            WorldGameObject wgo = __instance?.wgo;
            __state = wgo != null ? wgo.hp : float.NaN;
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (wgo == null || sync == null || !sync.IsObjectDeathPending(wgo))
                return true;
            __result = false;
            __state = float.NaN;
            return false;
        }

        // A local player's hit that took health from an ordinary object
        // already standing at zero with its latch spent may claim it again.
        [HarmonyPatch(typeof(HPActionComponent), nameof(HPActionComponent.DoAction),
            new[] { typeof(WorldGameObject), typeof(float), typeof(bool) })]
        [HarmonyPostfix]
        internal static void HpDoAction_ObjectDeath_Postfix(
            HPActionComponent __instance,
            WorldGameObject player_wgo,
            bool __runOriginal,
            float __state,
            bool ____hp_was_positive)
        {
            WorldGameObject wgo = __instance?.wgo;
            if (!__runOriginal || wgo == null || float.IsNaN(__state) || __state > 0f ||
                !(wgo.hp < __state) || ____hp_was_positive || !IsAcceptedLocalCollector(player_wgo))
                return;
            GraveyardKeeperCoop.Multiplayer.CombatSync.Instance?.TryClaimObjectDeathAgain(wgo);
        }

        // The dying animation's end runs the object's zero-health activity on
        // every game. For a recorded remote death that call keeps its drop
        // and player-reward suppression; the record outlives the call when a
        // disappear animation defers the replacement.
        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void RemoteDeath_DoZeroHPActivity_Prefix(
            WorldGameObject __instance,
            out bool __state)
        {
            __state = GraveyardKeeperCoop.Multiplayer.CombatSync
                .BeginRemoteDeathZeroHpActivity(__instance);
        }

        // A floor mob this machine holds dies here: its drops are reserved to the killer of record (note DX). A separate
        // prefix, so the remote-death prefix above keeps its single-statement body.
        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyPrefix]
        internal static void FloorHolderDeath_DoZeroHPActivity_Prefix(WorldGameObject __instance)
        {
            GraveyardKeeperCoop.Multiplayer.CombatSync.FloorHolderDeathNote?.Invoke(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyFinalizer]
        internal static Exception RemoteDeath_DoZeroHPActivity_Finalizer(
            Exception __exception,
            bool __state)
        {
            if (__state)
                GraveyardKeeperCoop.Multiplayer.CombatSync.EndRemoteDeathZeroHpActivity();
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.RewardForWork))]
        [HarmonyPrefix]
        internal static bool RewardForWork_Prefix(WorldGameObject __instance)
        {
            return GraveyardKeeperCoop.Multiplayer.RemoteDeathDropPolicy.MayAwardWork(
                GraveyardKeeperCoop.Multiplayer.CombatSync.IsRemoteDeath(__instance));
        }

        // add_player_param_after_hp_0 is applied to MainGame.me.player inline,
        // so the local player's parameter awards are refused while a recorded
        // object's activity runs: they belong to the claimant's player.
        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(GameRes))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static bool AddToParams_GameRes_RemoteDeath_Prefix(WorldGameObject __instance)
        {
            return GraveyardKeeperCoop.Multiplayer.RemoteDeathDropPolicy.MayApplyPlayerReward(
                GraveyardKeeperCoop.Multiplayer.CombatSync.IsRemoteDeathPlayerRewardSuppressed,
                __instance != null && ReferenceEquals(__instance, MainGame.me?.player));
        }

        // The claimant's drops reach every game through the drop channel, so
        // this game's copy of a recorded object drops nothing: the activity's
        // drop blocks, the destroy's inventory drop and a script's drop alike.
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItems))]
        [HarmonyPrefix]
        internal static bool DropItems_RemoteDeath_Prefix(WorldGameObject __instance)
        {
            return GraveyardKeeperCoop.Multiplayer.RemoteDeathDropPolicy.MayDrop(
                GraveyardKeeperCoop.Multiplayer.CombatSync.IsRemoteDeath(__instance));
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItem))]
        [HarmonyPrefix]
        internal static bool DropItem_RemoteDeath_Prefix(WorldGameObject __instance)
        {
            return GraveyardKeeperCoop.Multiplayer.RemoteDeathDropPolicy.MayDrop(
                GraveyardKeeperCoop.Multiplayer.CombatSync.IsRemoteDeath(__instance));
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItem))]
        [HarmonyPrefix]
        internal static void DropItem_Source_Prefix(WorldGameObject __instance,
            out GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            __state = GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .BeginDropSource(__instance?.obj_id, __instance?.unique_id ?? 0L);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItem))]
        [HarmonyPostfix]
        internal static void DropItem_Source_Postfix(
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .EndDropSource(__state);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItem))]
        [HarmonyFinalizer]
        internal static Exception DropItem_Source_Finalizer(Exception __exception,
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .EndDropSource(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItemAndFly))]
        [HarmonyPrefix]
        internal static void DropItemAndFly_Source_Prefix(WorldGameObject __instance,
            out GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            __state = GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .BeginDropSource(__instance?.obj_id, __instance?.unique_id ?? 0L);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItemAndFly))]
        [HarmonyPostfix]
        internal static void DropItemAndFly_Source_Postfix(
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .EndDropSource(__state);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DropItemAndFly))]
        [HarmonyFinalizer]
        internal static Exception DropItemAndFly_Source_Finalizer(Exception __exception,
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution.NativeProducerDropSourceFrame __state)
        {
            GraveyardKeeperCoop.Multiplayer.Ownership.NativeProducerAttribution
                .EndDropSource(__state);
            return __exception;
        }

        // Capture the exact sync, world and record entries before vanilla
        // drops inventory. The postfix releases those entries only after a
        // successful destroy; exceptions leave suppression in place.
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DestroyMe))]
        [HarmonyPrefix]
        internal static void DestroyMe_CaptureDeathRecords_Prefix(
            WorldGameObject __instance,
            out GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupScope __state)
        {
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            __state = sync?.CaptureDeathRecordCleanup(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.DestroyMe))]
        [HarmonyPostfix]
        internal static void DestroyMe_RetireDeathRecords_Postfix(
            WorldGameObject __instance,
            bool __runOriginal,
            GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupScope __state)
        {
            if (!__runOriginal || __state == null || ReferenceEquals(__instance, null) || !__instance.is_removed)
                return;
            GraveyardKeeperCoop.Multiplayer.CombatSync.CompleteDeathRecordCleanup(
                __state, __instance,
                GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupKind.Destroyed,
                nativeRan: true);
        }

        // Zero means SetObject delegates to DestroyMe. Leave the record in
        // place for that nested hook; ordinary replacements retire the exact
        // captured records only after SetObject completes.
        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.ReplaceWithObject))]
        [HarmonyPrefix]
        internal static void ReplaceWithObject_CaptureDeathRecords_Prefix(
            WorldGameObject __instance,
            string new_obj_id,
            out GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupScope __state)
        {
            __state = null;
            if (string.Equals(new_obj_id, "0", StringComparison.Ordinal))
                return;
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            __state = sync?.CaptureDeathRecordCleanup(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.ReplaceWithObject))]
        [HarmonyPostfix]
        internal static void ReplaceWithObject_RetireDeathRecords_Postfix(
            WorldGameObject __instance,
            string new_obj_id,
            bool __runOriginal,
            GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupScope __state)
        {
            if (!__runOriginal || __state == null ||
                string.Equals(new_obj_id, "0", StringComparison.Ordinal) ||
                ReferenceEquals(__instance, null) || __instance.is_removed || __instance.gameObject == null)
                return;
            GraveyardKeeperCoop.Multiplayer.CombatSync.CompleteDeathRecordCleanup(
                __state, __instance,
                GraveyardKeeperCoop.Multiplayer.CombatSync.DeathRecordCleanupKind.Replaced,
                nativeRan: true);
        }

        // Ordinary local online pickups require an exclusive host claim.
        // Offline/technology-point paths keep their existing behavior. The
        // replay permit is exact-target and one-shot, never a global bypass.
        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        internal static bool CollectDrop_Prefix(DropResGameObject __instance, WorldGameObject player)
        {
            if (__instance == null || __instance.res == null) return true;
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            bool runVanilla = GraveyardKeeperCoop.Multiplayer.DropCollectionPrefixPolicy.CanRunVanilla(
                __instance,
                player,
                () => IsSyncEnabled(),
                () => IsApplyingRemoteState(),
                () => GraveyardKeeperCoop.Multiplayer.CombatSync.ConsumeAcceptedDropAward(
                    __instance, player),
                () => IsAcceptedLocalCollector(player),
                () => GraveyardKeeperCoop.Network.OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true,
                sync == null ? null : (Func<bool>)(() => sync.TryLocalDropCollectionClaim(__instance, player)));
            // d-cov5k: a member's granted collect of the refugee happiness item skips the camp progress object's native add and
            // update. The host applies that once, in its own native collect of the same award (CombatSync.DropClaims.cs).
            CampHappinessCollectGuard.Set(runVanilla && IsSyncEnabled() && !IsHostOnline() &&
                __instance.res.id == CampHappinessCollectGuard.ItemId);
            return runVanilla;
        }

        private static bool IsHostOnline()
        {
            var online = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            return online == null || online.IsHost;
        }

        /// <summary>
        /// The member side of a granted refugee happiness collect (note d-cov5k). While the native collect runs on a member, the camp progress
        /// object does not take the item, and the camp's happiness update does not run. Both are host-only effects; a member gets them from the
        /// host's camp snapshot. Set by the collect prefix and cleared by its postfix.
        /// </summary>
        internal static class CampHappinessCollectGuard
        {
            public const string ItemId = "refugee_happiness_item";
            public const string CampProgressTag = "refugee_camp_progress_obj";

            [ThreadStatic]
            private static bool active;

            internal static bool Active => active;

            internal static void Set(bool value)
            {
                active = value;
            }
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new[] { typeof(Item) })]
        [HarmonyPrefix]
        internal static bool CampHappinessAddToInventory_Prefix(WorldGameObject __instance, Item item, ref bool __result)
        {
            if (!CampHappinessCollectGuard.Active || __instance == null || item == null ||
                __instance.custom_tag != CampHappinessCollectGuard.CampProgressTag || item.id != CampHappinessCollectGuard.ItemId)
                return true;
            DropPlacementFrame.NoteCampInsertionSuppressed(__instance, item);
            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(DLCRefugees.RefugeesCampEngine), "UpdateRefugeeCampValues")]
        [HarmonyPrefix]
        internal static bool CampHappinessUpdate_Prefix(float happiness_delta, DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode mode)
        {
            return !(CampHappinessCollectGuard.Active && happiness_delta == 0f &&
                mode == DLCRefugees.RefugeesCampEngine.UpdateHappinessItemsMode.ItemUpdatesGameRes);
        }

        // Native merges change quantities and remove IDs without a network
        // decision. Keep online stacks distinct until merges have authority.
        [HarmonyPatch(typeof(DropResGameObject), "DoTryMerging")]
        [HarmonyPrefix]
        internal static bool DropMerge_Prefix() => !IsSyncEnabled();

        // d-wgo7c: set while the intercept reads the native room for a drop, so the whole-stack cap below does not hide it.
        [ThreadStatic]
        private static bool probingNativeCollect;

        [HarmonyPatch(typeof(WorldGameObject), "CanCollectDrop")]
        [HarmonyPostfix]
        internal static void CanCollectDrop_Postfix(WorldGameObject __instance, DropResGameObject drop, ref int __result)
        {
            bool acceptedCollector = !probingNativeCollect && IsSyncEnabled() && IsAcceptedLocalCollector(__instance);
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            // A drop the host reserves to another member (a traded item that did not fit its receiver) is not
            // collectable by the host's own collector: see DropCollectionPrefixPolicy.CollectableCount.
            __result = GraveyardKeeperCoop.Multiplayer.DropCollectionPrefixPolicy.CollectableCount(
                __result, drop, probingNativeCollect, IsSyncEnabled(), acceptedCollector,
                sync == null ? null : (Func<DropResGameObject, bool>)sync.IsDropReservedToAnotherMemberForLocalCollector);
        }

        // d-wgo7c: the native partial branch (DropCollectorComponent.CheckDrop, 0 < available < value) is intercepted online.
        // The claimant asks for the count it can take (Count = available) and takes nothing natively until the grant. A whole
        // stack, an empty pickup and an offline session keep the native path.
        [HarmonyPatch(typeof(DropCollectorComponent), "CheckDrop")]
        [HarmonyPrefix]
        internal static bool CheckDrop_Prefix(DropCollectorComponent __instance, DropResGameObject drop)
        {
            if (__instance == null || drop == null || drop.res == null || drop.is_collected) return true;
            WorldGameObject collector = __instance.wgo;
            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null || !sync.PartialPickupIntercepts || !IsAcceptedLocalCollector(collector)) return true;
            // A drop reserved to another member takes the native path, where the collectable count above is zero
            // and the game releases the collector's target. No claim is asked for it.
            if (sync.IsDropReservedToAnotherMemberForLocalCollector(drop)) return true;
            int available = ProbeNativeCollectable(collector, drop);
            return sync.NativePartialPickupMayRun(drop, collector, available);
        }

        private static int ProbeNativeCollectable(WorldGameObject collector, DropResGameObject drop)
        {
            probingNativeCollect = true;
            try
            {
                return collector.CanCollectDrop(drop);
            }
            finally
            {
                probingNativeCollect = false;
            }
        }

        // Online drop sync is an observer of accepted local collections: with
        // the claim prefix above, the vanilla body only runs for collections
        // the arbiter already accepted (or ones that deliberately fell back
        // to vanilla). Local co-op may handle some collections itself; those
        // paths call NotifyLocalDropCollectedFromLocalPath.
        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        internal static void CollectDrop_Postfix(DropResGameObject __instance, WorldGameObject player)
        {
            CampHappinessCollectGuard.Set(false);
            if (DropPlacementFrame.SuppressCollectNotification(__instance, player)) return;
            if (__instance == null || __instance.res == null) return;
            if (!IsSyncEnabled()) return;
            if (!__instance.is_collected) return;
            if (!IsAcceptedLocalCollector(player)) return;

            NotifyLocalDropCollectedFromLocalPath(__instance);
        }

        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyFinalizer]
        internal static Exception CollectDrop_Finalizer(Exception __exception)
        {
            // A native exception skips the postfix; do not leave the member-only camp suppression active for a later pickup.
            CampHappinessCollectGuard.Set(false);
            return __exception;
        }

        // Phase D decision 76: an online member's overhead carry asks the host first. The press is held (the native
        // carry does not run) unless the native carry is the one a granted claim issued. Host, offline and local
        // split-screen presses run the native carry as before.
        [HarmonyPatch(typeof(BaseCharacterComponent), "TryOtherInteractions")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        internal static bool TryOtherInteractions_Prefix(BaseCharacterComponent __instance, out DropResGameObject __state, ref bool __result)
        {
            __state = null;
            if (!IsAcceptedLocalCollector(__instance?.wgo)) return true;

            DropResGameObject highlighted = DropResGameObject.currently_higlighted_obj;
            if (highlighted != null && __instance != null && highlighted.CanPickupWithInteraction(__instance))
            {
                __state = highlighted;
                GraveyardKeeperCoop.Multiplayer.CombatSync.Instance?.GetSnapshotDropNetId(highlighted);
                if (CarryPickupNative.TryConsumeAcceptedCarry(__instance, highlighted)) return true;
                if (CarryPickupNative.TryHoldCarryPress(__instance, highlighted))
                {
                    __result = false;
                    return false;
                }
            }
            return true;
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), "TryOtherInteractions")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Low)]
        internal static void TryOtherInteractions_Postfix(BaseCharacterComponent __instance, bool __result, DropResGameObject __state)
        {
            if (!__result || __state == null || !IsSyncEnabled())
                return;
            if (!IsAcceptedLocalCollector(__instance?.wgo))
                return;

            if (!__state.is_collected) return;
            GraveyardKeeperCoop.Multiplayer.CombatSync.Instance?.RecordLocalCarryDrop(__instance, __state);
            NotifyLocalDropCollectedFromLocalPath(__state);
        }

        [HarmonyPatch(typeof(DropResHint), "LateUpdate")]
        [HarmonyPrefix]
        internal static bool DropResHint_LateUpdate_Prefix(DropResHint __instance)
        {
            return __instance != null && __instance.transform != null;
        }

        // A remote DestroyMe() application reruns the destroyed object's
        // inventory drop cascade locally. The initiator already spawned and
        // broadcast each of those drops, so replica-side spawns are skipped
        // outright; the replicated DropCreate events deliver the canonical set.
        [HarmonyPatch(typeof(DropResGameObject), "Drop", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Direction),
            typeof(float),
            typeof(int),
            typeof(bool),
            typeof(bool)
        })]
        [HarmonyPrefix]
        internal static bool Drop_Prefix(ref DropResGameObject __result)
        {
            if (GraveyardKeeperCoop.Multiplayer.CombatSync.IsApplyingRemoteDestroyApplication)
            {
                __result = null;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(DropResGameObject), "Drop", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Direction),
            typeof(float),
            typeof(int),
            typeof(bool),
            typeof(bool)
        })]
        [HarmonyPostfix]
        internal static void Drop_Postfix(DropResGameObject __result)
        {
            OnLocalDropCreated(__result);
        }

        [HarmonyPatch(typeof(DropResGameObject), "DropAndFly", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Vector2),
            typeof(bool)
        })]
        [HarmonyPrefix]
        internal static bool DropAndFly_Prefix(ref DropResGameObject __result)
        {
            if (GraveyardKeeperCoop.Multiplayer.CombatSync.IsApplyingRemoteDestroyApplication)
            {
                __result = null;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(DropResGameObject), "DropAndFly", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Vector2),
            typeof(bool)
        })]
        [HarmonyPostfix]
        internal static void DropAndFly_Postfix(DropResGameObject __result)
        {
            OnLocalDropCreated(__result);
        }

        [HarmonyPatch(typeof(DropResGameObject), "DoDrop", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Direction),
            typeof(float),
            typeof(int),
            typeof(bool)
        })]
        [HarmonyPrefix]
        internal static bool DoDrop_Prefix(ref DropResGameObject __result)
        {
            if (GraveyardKeeperCoop.Multiplayer.CombatSync.IsApplyingRemoteDestroyApplication)
            {
                __result = null;
                return false;
            }
            return true;
        }

        [HarmonyPatch(typeof(DropResGameObject), "DoDrop", new Type[]
        {
            typeof(Vector3),
            typeof(Item),
            typeof(Transform),
            typeof(Direction),
            typeof(float),
            typeof(int),
            typeof(bool)
        })]
        [HarmonyPostfix]
        internal static void DoDrop_Postfix(DropResGameObject __result)
        {
            OnLocalDropCreated(__result);
        }

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.progress), MethodType.Setter)]
        [HarmonyPrefix]
        internal static void ProgressSet_Prefix(WorldGameObject __instance, float value)
        {
            if (__instance == null || __instance.is_player) return;
            if (MainGame.me?.player == __instance) return;
            if (!IsSyncEnabled()) return;
            if (IsApplyingRemoteState()) return;

            float currentProgress = __instance.progress;
            if (Mathf.Approximately(currentProgress, value)) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            sync.QueueWgoProgressChange(__instance.unique_id, value);
        }

        [HarmonyPatch(typeof(Item), nameof(Item.durability), MethodType.Setter)]
        [HarmonyPrefix]
        internal static void ItemDurabilitySet_Prefix(Item __instance, float value)
        {
            if (__instance == null) return;
            if (!IsSyncEnabled()) return;
            if (IsApplyingRemoteState()) return;

            var wgo = FindWgoByItem(__instance);
            if (wgo == null || wgo.is_player) return;

            float currentDurability = __instance.durability;
            if (Mathf.Approximately(currentDurability, value)) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            sync.QueueWgoDurabilityChange(wgo.unique_id, Mathf.Clamp01(value));
        }

        [HarmonyPatch(typeof(BaseCharacterComponent), "OnWasDamaged")]
        [HarmonyPostfix]
        internal static void OnWasDamaged_Postfix(BaseCharacterComponent __instance, float damage_direction)
        {
            if (__instance == null) return;
            if (!IsSyncEnabled()) return;
            if (IsApplyingRemoteState()) return;

            var wgo = __instance.wgo;
            if (wgo == null || wgo.is_player) return;
            if (MainGame.me?.player == wgo) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            sync.SendWgoHitReactionEvent(wgo.unique_id, damage_direction);
        }

        private static WorldGameObject FindWgoByItem(Item item)
        {
            if (MainGame.me?.player?.data == item) return MainGame.me.player;
            if (WorldMap.objs == null) return null;

            for (int i = 0; i < WorldMap.objs.Count; i++)
            {
                var wgo = WorldMap.objs[i];
                if (wgo != null && wgo.data == item)
                    return wgo;
            }
            return null;
        }

        private static void OnLocalDropCreated(DropResGameObject drop)
        {
            if (drop == null || !IsSyncEnabled()) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            sync.NotifyLocalDropCreated(drop);
            // Observe only, after the broadcast: bind this drop to the native
            // operation that created it. It cannot refuse or change the drop.
            sync.AttributeLocalDropOutput(drop);
        }

        internal static void NotifyLocalDropCollectedFromLocalPath(DropResGameObject drop)
        {
            if (drop == null || drop.res == null || !IsSyncEnabled()) return;

            var sync = GraveyardKeeperCoop.Multiplayer.CombatSync.Instance;
            if (sync == null) return;
            sync.NotifyLocalDropCollected(drop);
        }

        private static bool IsAcceptedLocalCollector(WorldGameObject player)
        {
            if (player == null)
                return false;

            if (player == MainGame.me?.player)
                return true;

            var localCoop = LocalCoopManager.Instance;
            return localCoop != null
                && localCoop.IsLocalCoopEnabled
                && (player == localCoop.Player1?.wgo || player == localCoop.Player2?.wgo);
        }

        private static bool IsSyncEnabled()
        {
            var onlineCoop = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled;
        }

        private static bool IsApplyingRemoteState()
        {
            return GraveyardKeeperCoop.Multiplayer.CombatSync.IsApplyingRemoteState ||
                   GraveyardKeeperCoop.Multiplayer.WGOStateSync.IsProcessingRemote ||
                   GraveyardKeeperCoop.Multiplayer.SyncBehaviour.GlobalRemoteApplyActive ||
                   // Destroying a WGO dirties fields (hp, durability) as a side
                   // effect; a remote-applied destroy must not queue those back
                   // as field updates.
                   GraveyardKeeperCoop.Multiplayer.WGODestructionSync.IsProcessingRemote ||
                   // A craft snapshot writes the station's progress; that write
                   // is the applied state, not a new local field update.
                   GraveyardKeeperCoop.Multiplayer.CraftSync.Instance?.IsApplyingRemoteCraftState == true ||
                   GraveyardKeeperCoop.Multiplayer.CraftSync.IsApplyingRemoteCraftCompletion;
        }
    }
}
