using System;
using System.Collections.Generic;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class InventoryMutationSyncPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyPrefix]
        private static void WorldGameObject_AddToInventory_Prefix(
            WorldGameObject __instance,
            out NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            // Each native call owns one observation frame. Inner Item.AddItem
            // argument observations register with this frame; another call cannot
            // relabel them. A false result or throw does not establish what the
            // native inventory ultimately retained.
            __state = NativeProducerAttribution.BeginInventoryInsertion(
                __instance, __instance?.data);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyPostfix]
        private static void WorldGameObject_AddToInventory_Postfix(
            WorldGameObject __instance,
            Item item,
            bool __result,
            NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            // Observe-only: attach this exact call's outer-owner description to
            // argument observations owned by this object's data inventory. The
            // return value is not a witness of the copied/merged item result.
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state, __instance, __instance?.data);
            if (!__result) return;
            // The scene lane took this add (SceneWriteFamilyPatches.AddItemToWGO_Prefix): the host applies it, so no member notice here.
            if (SceneWriteFamilyPatches.IsNativeWriteSkipped) return;
            if (InventorySync.IsSuppressingMutationCapture)
                return;

            StoryItemObservation.Added(__instance?.data, item);
            bool isBody =
                item?.definition?.type == ItemDefinition.ItemType.Body;
            if (isBody)
            {
                CoopMod.Logger.LogInfo(
                    $"[InventorySync] Body inserted into {__instance?.obj_id ?? "unknown"}; sending authoritative inventory immediately");
            }
            InventorySync.Instance?.NotifyInventoryMutated(
                __instance,
                force: isBody);
            if (__instance == MainGame.me?.player)
            {
                JoinerProfileManager.NotifyPersonalInventoryChanged(
                    $"picked up {item?.id ?? "item"}");
            }
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", new Type[] { typeof(Item) })]
        [HarmonyFinalizer]
        private static Exception WorldGameObject_AddToInventory_Finalizer(
            WorldGameObject __instance,
            Exception __exception,
            NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            // A throw may follow a partial native mutation, so retain the argument
            // observations while closing the frame. They are not result witnesses.
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state, __instance, __instance?.data);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "TryPutToInventory")]
        [HarmonyPrefix]
        private static void WorldGameObject_TryPutToInventory_Prefix(
            WorldGameObject __instance,
            out NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            // The barman and settlement paths call data.AddItem directly. This
            // frame supplies the observed outer WGO owner for those Item arguments;
            // it does not capture the final inventory result.
            __state = NativeProducerAttribution.BeginInventoryInsertion(
                __instance, __instance?.data);
        }

        [HarmonyPatch(typeof(WorldGameObject), "TryPutToInventory")]
        [HarmonyPostfix]
        private static void WorldGameObject_TryPutToInventory_Postfix(
            WorldGameObject __instance,
            NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state, __instance, __instance?.data);
        }

        [HarmonyPatch(typeof(WorldGameObject), "TryPutToInventory")]
        [HarmonyFinalizer]
        private static Exception WorldGameObject_TryPutToInventory_Finalizer(
            WorldGameObject __instance,
            Exception __exception,
            NativeProducerAttribution.NativeProducerInventoryInsertion __state)
        {
            NativeProducerAttribution.CompleteInventoryInsertion(
                __state, __instance, __instance?.data);
            return __exception;
        }

        [HarmonyPatch(typeof(WorldGameObject), "GiveItemToPlayersHands", new Type[] { typeof(Item) })]
        [HarmonyPostfix]
        private static void WorldGameObject_GiveItemToPlayersHands_Postfix(
            WorldGameObject __instance,
            Item item)
        {
            if (InventorySync.IsSuppressingMutationCapture ||
                item?.definition?.type != ItemDefinition.ItemType.Body)
            {
                return;
            }

            int duplicateBodiesRemoved = 0;
            int distinctBodiesKept = 0;
            try
            {
                CleanAutopsyTableReplicas(
                    __instance, item,
                    ref duplicateBodiesRemoved, ref distinctBodiesKept);
            }
            catch (Exception exception)
            {
                // The native handoff already happened. A failed cleanup keeps
                // whatever it had not yet removed and must never block the
                // publication below or surface in the game's own call.
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Autopsy body cleanup failed and kept the table: " +
                    exception.GetType().Name);
            }

            CoopMod.Logger.LogInfo(
                $"[InventorySync] Body removed from {__instance?.obj_id ?? "unknown"}; " +
                $"cleared_duplicate_bodies={duplicateBodiesRemoved}, " +
                $"kept_distinct_bodies={distinctBodiesKept}, sending authoritative inventory immediately");
            InventorySync.Instance?.NotifyInventoryMutated(
                __instance,
                force: true);
        }

        /// <summary>
        /// Removes a leftover exact replica of the handed-off body from the autopsy
        /// table, and only on the game that made the handoff: the local actor must
        /// be the current character of the bound session, the native call must have
        /// put <paramref name="item"/> in that player's hands, and the table must be
        /// the live single-body autopsy table (<c>autopsi_table</c>; a preparation
        /// table that may hold several real bodies is never cleaned). Anything else
        /// keeps every body on the table.
        /// </summary>
        private static void CleanAutopsyTableReplicas(
            WorldGameObject table,
            Item item,
            ref int removed,
            ref int keptDistinct)
        {
            // Expected handoffs are quiet: a body taken from a morgue bed, a
            // resurrection or soul-extractor table is not this cleanup's business,
            // and a flagged table that may hold several real bodies (a preparation
            // table) keeps every body. Neither reads the session, logs or counts as
            // a refusal, so a body-heavy run cannot use up the log budget that a
            // real refusal or a kept body needs.
            var kind = AutopsyBodyHandoffCleanup.Classify(
                table != null && table.is_autopsy_table, table?.obj_id);
            if (kind == AutopsyBodyHandoffCleanup.TableKind.NotAutopsyTable) return;
            if (kind == AutopsyBodyHandoffCleanup.TableKind.SharedTable)
            {
                AutopsyBodyHandoffCleanup.CountSharedTable();
                return;
            }

            var game = MainGame.me;
            var save = game?.save;
            var tableData = table.data;
            var rows = tableData?.inventory;
            OnlineCoopManager onlineRuntime = OnlineCoopManager.Instance;
            bool online = onlineRuntime?.IsOnlineCoopEnabled == true;
            if (!online) return;
            bool hostAtCapture = onlineRuntime.IsHost;

            var transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = null;
            bool sessionBound = transport != null &&
                transport.TryGetStateReceiverSession(out session) &&
                transport.IsStateReceiverSessionBound(session);
            WorldGameObject player = null;
            WorldGameObject registeredPlayer = onlineRuntime.LocalPlayerComponent?.wgo;
            SteamIdCharacterHandle handle = null;
            CharacterHandleContinuation continuation = null;
            bool actorMatches = sessionBound &&
                SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out handle, out player, out _) && handle != null &&
                ReferenceEquals(player, game?.player) &&
                ReferenceEquals(registeredPlayer, player) &&
                handle.SteamId == session.LocalActorSteamId &&
                SteamIdCharacterResolver.TryCapture(handle, out continuation, out _) &&
                continuation != null &&
                SteamIdCharacterResolver.IsPassivelyCurrent(
                    handle, continuation, continuation.SessionGeneration);
            var character = actorMatches ? player.components?.character : null;
            bool itemInHands = character != null &&
                ReferenceEquals(character.GetOverheadItem(), item);
            bool tableLive = !table.is_removed &&
                kind == AutopsyBodyHandoffCleanup.TableKind.SingleBodyTable &&
                game != null && save != null && tableData != null && rows != null;
            var actorFence = new AutopsyBodyHandoffActorFence(
                onlineRuntime, transport, session, player, registeredPlayer,
                character, handle, hostAtCapture);

            if (!AutopsyBodyHandoffCleanup.MayClean(
                    online, sessionBound, actorMatches, itemInHands, tableLive))
            {
                AutopsyBodyHandoffCleanup.CountRefused();
                if (AutopsyBodyHandoffCleanup.TryTakeLogLine(session))
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Autopsy body cleanup skipped on {table?.obj_id ?? "unknown"}: " +
                        AutopsyBodyHandoffCleanup.Refusal(
                            online, sessionBound, actorMatches, itemInHands, tableLive));
                }
                return;
            }

            // Native serialization inside the walk can run game callbacks; the
            // walk stops as soon as the game, save, table, its inventory list,
            // the session, the local player or the held body is no longer the one
            // captured above.
            Func<bool> isCurrent = () =>
            {
                OnlineCoopManager currentOnline = OnlineCoopManager.Instance;
                SteamP2PManager currentTransport = SteamP2PManager.ExistingInstance;
                return ReferenceEquals(MainGame.me, game) &&
                    ReferenceEquals(game.save, save) &&
                    ReferenceEquals(game.player, player) &&
                    !table.is_removed &&
                    AutopsyBodyHandoffCleanup.Classify(table.is_autopsy_table, table.obj_id) ==
                        AutopsyBodyHandoffCleanup.TableKind.SingleBodyTable &&
                    ReferenceEquals(table.data, tableData) &&
                    ReferenceEquals(tableData.inventory, rows) &&
                    ReferenceEquals(currentTransport, transport) &&
                    ReferenceEquals(currentTransport?.WorldEntryAdmissionSession, session) &&
                    transport.IsStateReceiverSessionBound(session) &&
                    actorFence.IsCurrent(
                        currentOnline,
                        currentOnline?.IsOnlineCoopEnabled == true,
                        currentOnline?.IsHost == true,
                        currentTransport,
                        currentTransport?.WorldEntryAdmissionSession,
                        game.player,
                        currentOnline?.LocalPlayerComponent?.wgo,
                        player.components?.character,
                        handle,
                        SteamIdCharacterResolver.IsPassivelyCurrent(
                            handle, continuation, continuation?.SessionGeneration ?? 0UL)) &&
                    ReferenceEquals(character.GetOverheadItem(), item);
            };

            removed = AutopsyBodyHandoffCleanup.RemoveReplicas(
                rows, item, AutopsyBodyHandoffCleanup.Canonical, isCurrent,
                out keptDistinct);
            AutopsyBodyHandoffCleanup.CountKept(keptDistinct);
            if (keptDistinct > 0 && AutopsyBodyHandoffCleanup.TryTakeLogLine(session))
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Autopsy table {table.obj_id} keeps {keptDistinct} body row(s) " +
                    "that are not exact replicas of the handed-off body; those were kept");
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveItem", new Type[] { typeof(string), typeof(int), typeof(Item) })]
        [HarmonyPostfix]
        private static void Item_RemoveItemById_Postfix(Item __instance, string item_id, bool __result)
        {
            if (__result && !InventorySync.IsSuppressingMutationCapture)
            {
                StoryItemObservation.Removed(__instance, item_id);
                InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
                NotifyPersonalRemoval(__instance);
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveItem", new Type[] { typeof(Item), typeof(int), typeof(Item) })]
        [HarmonyPostfix]
        private static void Item_RemoveItemByItem_Postfix(Item __instance, Item item, bool __result)
        {
            if (__result && !InventorySync.IsSuppressingMutationCapture)
            {
                StoryItemObservation.Removed(__instance, item?.id);
                InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
                NotifyPersonalRemoval(__instance);
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveItems", new Type[] { typeof(List<Item>), typeof(int) })]
        [HarmonyPostfix]
        private static void Item_RemoveItems_Postfix(Item __instance, List<Item> items, bool __result)
        {
            if (__result && !InventorySync.IsSuppressingMutationCapture)
            {
                if (items != null)
                    for (int i = 0; i < items.Count; i++)
                        StoryItemObservation.Removed(__instance, items[i]?.id);
                InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
                NotifyPersonalRemoval(__instance);
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveItemByIndex", new Type[] { typeof(int) })]
        [HarmonyPostfix]
        private static void Item_RemoveItemByIndex_Postfix(Item __instance, bool __result)
        {
            if (__result && !InventorySync.IsSuppressingMutationCapture)
            {
                InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
                NotifyPersonalRemoval(__instance);
            }
        }

        [HarmonyPatch(typeof(Item), "RemoveNotFoldedItem", new Type[] { typeof(Item) })]
        [HarmonyPostfix]
        private static void Item_RemoveNotFoldedItem_Postfix(Item __instance, Item i)
        {
            if (!InventorySync.IsSuppressingMutationCapture)
            {
                StoryItemObservation.Removed(__instance, i?.id);
                InventorySync.Instance?.NotifyInventoryDataMutated(__instance);
                NotifyPersonalRemoval(__instance);
            }
        }

        private static void NotifyPersonalRemoval(Item owner)
        {
            if (JoinerProfileManager.IsOwnedByLocalPlayer(owner))
            {
                JoinerProfileManager.NotifyPersonalInventoryChanged(
                    "removed personal inventory item");
            }
        }

        [HarmonyPatch(typeof(InventoryPanelGUI), "Hide")]
        [HarmonyPrefix]
        private static void InventoryPanelGUI_Hide_Prefix()
        {
            InventorySync.Instance?.FlushNow();
        }
    }


}
