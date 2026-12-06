using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class QuestSideEffectSync
    {
        private static float nextStoryItemReconcileAt;
        private static float nextStoryTokenWorldCleanupAt;
        private static bool reconcilingStoryItems;
        private static readonly Dictionary<string, int> storyTokenWorldCursors = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> storyTokenDropCursors = new Dictionary<string, int>(StringComparer.Ordinal);

        private sealed class StorySessionProof
        {
            private readonly MainGame game;
            private readonly GameSave campaign;
            private readonly OnlineCoopManager online;
            private readonly SteamP2PManager transport;
            private readonly ActorOperationSessionBinding binding;

            private StorySessionProof(MainGame capturedGame, GameSave capturedCampaign,
                OnlineCoopManager capturedOnline, SteamP2PManager capturedTransport,
                ActorOperationSessionBinding capturedBinding)
            {
                game = capturedGame;
                campaign = capturedCampaign;
                online = capturedOnline;
                transport = capturedTransport;
                binding = capturedBinding;
            }

            internal static StorySessionProof Capture(MainGame game, GameSave campaign,
                OnlineCoopManager online)
            {
                if (game == null || campaign == null || online == null || !online.IsOnlineCoopEnabled)
                    return null;
                try
                {
                    SteamP2PManager transport = SteamP2PManager.ExistingInstance;
                    if (transport == null ||
                        !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding binding) ||
                        binding == null)
                        return null;
                    var captured = new StorySessionProof(game, campaign, online, transport, binding);
                    return captured.IsPassivelyCurrent() ? captured : null;
                }
                catch (Exception)
                {
                    return null;
                }
            }

            internal bool IsCurrent()
            {
                try
                {
                    return ReferenceEquals(MainGame.me, game) && ReferenceEquals(game?.save, campaign) &&
                        ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
                        ReferenceEquals(SteamP2PManager.ExistingInstance, transport) &&
                        transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) &&
                        ReferenceEquals(current, binding);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool IsPassivelyCurrent()
            {
                try
                {
                    return ReferenceEquals(MainGame.me, game) && ReferenceEquals(game?.save, campaign) &&
                        ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
                        ReferenceEquals(SteamP2PManager.ExistingInstance, transport) &&
                        transport.IsStateReceiverSessionBound(binding);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        private static bool CanDeliverPersonalRewardSource(string questId)
        {
            StoryCatalogPersonalRewardSource source = StoryCatalogRuntime.GetPersonalRewardSource(questId);
            if (source == null) return true;
            var chest = FindPersonalRewardSourceContainer(source);
            if (IsPersonalRewardSourceResolved(chest, source)) return true;
            // Each player's own claims (user decision 12-06): what this game's
            // character took from the trunk.
            Item personal = TryResolveLocalCampaignProjection(out WorldGameObject player) ? player?.data : null;
            foreach (var grant in StoryCatalogRuntime.GetObserverSuccessPersonalItemGrants(questId))
                if (GetClaimedStarterCount(chest, personal, source, grant) > 0) return true;
            return false;
        }

        internal static bool IsUnclaimedPersonalRewardSource(WorldGameObject chest)
        {
            return chest?.data != null && StoryCatalogRuntime.TryGetPersonalRewardSourceForContainer(
                chest.custom_tag, out _, out StoryCatalogPersonalRewardSource source, out _) &&
                !IsPersonalRewardSourceResolved(chest, source);
        }

        internal static void ReconcileStoryItemAccess(bool force = false)
        {
            // What the story did this frame is told to the host before anything is projected.
            TickStoryItemObserver(Time.realtimeSinceStartup);
            StoryQuestItemRuntime.Tick(Time.realtimeSinceStartup);
            MainGame game = MainGame.me;
            GameSave campaign = game?.save;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            InventorySync inventorySync = InventorySync.Instance;
            if (reconcilingStoryItems || InventorySync.IsSuppressingMutationCapture ||
                inventorySync?.IsStateReceiverReady != true || online?.IsOnlineCoopEnabled != true ||
                MainGame.game_starting || !MainGame.game_started || campaign == null)
                return;
            float now = Time.realtimeSinceStartup;
            if (!force && now < nextStoryItemReconcileAt) return;
            nextStoryItemReconcileAt = now + 1f;
            StorySessionProof sessionProof = StorySessionProof.Capture(game, campaign, online);
            if (sessionProof == null) return;
            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle localHandle, out WorldGameObject player, out _) ||
                player?.data == null || !SteamIdCharacterResolver.TryCapture(localHandle,
                    out CharacterHandleContinuation localContinuation, out _))
                return;
            ulong localSessionGeneration = SteamIdCharacterResolver.SessionGeneration;
            Item personal = player.data;
            PlayerComponent localPlayerComponent = online.LocalPlayerComponent;
            Func<bool> personalPassiveCurrent = () => sessionProof.IsPassivelyCurrent() &&
                ReferenceEquals(InventorySync.Instance, inventorySync) && inventorySync.IsStateReceiverReady &&
                !InventorySync.IsSuppressingMutationCapture && !MainGame.game_starting && MainGame.game_started &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, personal) &&
                ReferenceEquals(online.LocalPlayerComponent, localPlayerComponent) &&
                (localPlayerComponent == null || ReferenceEquals(localPlayerComponent.wgo, player)) &&
                SteamIdCharacterResolver.IsPassivelyCurrent(localHandle, localContinuation,
                    localSessionGeneration);
            Func<bool> personalCurrent = () => sessionProof.IsCurrent() &&
                IsCurrentStoryItemProjection(campaign, player, personal) && personalPassiveCurrent();
            if (!personalPassiveCurrent()) return;
            reconcilingStoryItems = true;
            try
            {
                // Outside the exact technology snapshot/readback transaction,
                // also repair a late legacy unlock or an older loaded recipe list.
                // Check the projection before the campaign craft write, not after it.
                if (!personalPassiveCurrent()) return;
                int changedCrafts = ApplyStoryCrafts(campaign, null, null);
                if (!personalPassiveCurrent()) return;
                if (changedCrafts > 0) TechSync.Instance?.MarkDirty();

                // The source's saved selected-item counts are collection claims.
                // Merely completing its hidden on-open quest cannot release tools.
                // A grant refused by a session or projection change is not receipted,
                // so the next story reconcile delivers it.
                Func<bool> grantCurrent = personalCurrent;
                foreach (string questId in StoryCatalogRuntime.GetQuestIdsWithObserverSuccessEffects())
                {
                    if (!personalPassiveCurrent()) return;
                    if (StoryCatalogRuntime.GetPersonalRewardSource(questId) != null &&
                        campaign.quests?.IsQuestSucced(questId) == true)
                        ApplySucceededQuestPersonalItemGrants(questId, true, grantCurrent);
                }

                var states = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (StoryCatalogTaskMilestone milestone in StoryCatalogRuntime.GetTaskMilestones())
                {
                    string[] grants = milestone.sharedStoryTokenGrants ?? new string[0];
                    string[] consumes = milestone.sharedStoryTokenConsumes ?? new string[0];
                    if (grants.Length == 0 && consumes.Length == 0) continue;
                    KnownNPC npc = campaign.known_npcs?.GetNPC(
                        StoryCatalogRuntime.ResolveKnownNpcId(milestone.npcId));
                    if (npc == null || !StoryCatalogRuntime.IsTaskMilestoneActive(milestone,
                            npc.GetQuestState(milestone.taskId))) continue;
                    foreach (string id in grants) { states.TryGetValue(id, out int state); states[id] = state | 1; }
                    foreach (string id in consumes) { states.TryGetValue(id, out int state); states[id] = state | 2; }
                }
                // The host's record of what the story holds and has used up, for the quest items no
                // task milestone governs.
                Dictionary<string, ulong> episodes = AddStoryRecordStates(states);
                bool changed = false;
                foreach (KeyValuePair<string, int> token in states)
                {
                    if (!personalPassiveCurrent()) return;
                    bool consumed = (token.Value & 2) != 0;
                    bool recorded = (token.Value & StoryRecordFlag) != 0;
                    if (!StoryTokenInventory.TryReconcile(personal, token.Key, !consumed,
                            personalPassiveCurrent, personalCurrent, out bool normalized, out bool present)) continue;
                    changed |= normalized;
                    if (!consumed && present && recorded) MarkStoryEpisodeSatisfied(token.Key, episodes);
                    if (!consumed && !present && !(recorded && IsStoryEpisodeSatisfied(token.Key, episodes)))
                    {
                        var item = new Item(token.Key, 1);
                        // Never turn a failed/full-inventory grant into repeated
                        // world drops. Reconciliation retries after space is freed.
                        if (!personalCurrent()) return;
                        if (personal.CanAddItem(item, true, true) && personalCurrent())
                        {
                            bool added = player.AddToInventory(item);
                            changed |= added;
                            if (!personalCurrent()) return;
                            if (added && recorded) MarkStoryEpisodeSatisfied(token.Key, episodes);
                        }
                    }
                }
                if (!personalPassiveCurrent()) return;
                if (changed)
                {
                    inventorySync.NotifyInventoryMutated(player);
                    // Native inventory notification can synchronously replace
                    // the campaign, actor, or session. Do not notify the profile
                    // or carry this campaign's token state into a successor.
                    if (!personalPassiveCurrent()) return;
                    JoinerProfileManager.NotifyPersonalInventoryChanged("shared quest-token reconciliation");
                    if (!personalPassiveCurrent()) return;
                }
                if (personalPassiveCurrent() && online.IsHost && now >= nextStoryTokenWorldCleanupAt)
                {
                    nextStoryTokenWorldCleanupAt = now + 10f;
                    CleanupConsumedStoryTokens(states, game, campaign, online, inventorySync,
                        sessionProof, personalPassiveCurrent, personalCurrent);
                }
            }
            finally { reconcilingStoryItems = false; }
        }

        private static bool IsCurrentStoryItemProjection(GameSave campaign, WorldGameObject player, Item personal)
        {
            MainGame game = MainGame.me;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            InventorySync inventorySync = InventorySync.Instance;
            PlayerComponent localPlayerComponent = online?.LocalPlayerComponent;
            if (game == null || campaign == null || player == null || personal == null ||
                online?.IsOnlineCoopEnabled != true || inventorySync?.IsStateReceiverReady != true ||
                InventorySync.IsSuppressingMutationCapture || MainGame.game_starting || !MainGame.game_started ||
                !ReferenceEquals(game.save, campaign) || !ReferenceEquals(game.player, player))
                return false;

            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(
                    out SteamIdCharacterHandle _, out WorldGameObject resolved, out _) ||
                !ReferenceEquals(resolved, player) || !ReferenceEquals(resolved?.data, personal))
                return false;

            // ResolveLocalCampaignProjection performs callback-capable native
            // admission checks. Close over the exact roots after those queries.
            return ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, campaign) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
                ReferenceEquals(InventorySync.Instance, inventorySync) && inventorySync.IsStateReceiverReady &&
                !InventorySync.IsSuppressingMutationCapture && !MainGame.game_starting && MainGame.game_started &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, personal) &&
                ReferenceEquals(online.LocalPlayerComponent, localPlayerComponent) &&
                (localPlayerComponent == null || ReferenceEquals(localPlayerComponent.wgo, player));
        }

        private static void CleanupConsumedStoryTokens(Dictionary<string, int> states,
            MainGame game, GameSave campaign, OnlineCoopManager online, InventorySync inventorySync,
            StorySessionProof sessionProof, Func<bool> originPassiveCurrent,
            Func<bool> originActiveCurrent)
        {
            if (states == null || game == null || campaign == null || online == null ||
                inventorySync == null || sessionProof == null || originPassiveCurrent == null ||
                originActiveCurrent == null)
                return;
            if (!originPassiveCurrent()) return;
            // This callback-capable session reauthentication belongs to the
            // original reconcile. Close it with the captured roots before any
            // world registry or drop list is captured.
            if (!sessionProof.IsCurrent() || !originPassiveCurrent()) return;
            if (!originActiveCurrent() || !originPassiveCurrent()) return;

            DropsList dropList = DropsList.me;
            List<DropResGameObject> drops = dropList?.drops;
            if (!ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, campaign) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) || !online.IsOnlineCoopEnabled ||
                !online.IsHost || !ReferenceEquals(InventorySync.Instance, inventorySync) ||
                !inventorySync.IsStateReceiverReady)
                return;

            // The same admitted actor and Item tree remain the boundary for this
            // sweep. Never recapture a successor player's root after a callback.
            WorldGameObject localPlayer = game.player;
            Item localPersonal = localPlayer?.data;
            if (!originPassiveCurrent() || localPersonal == null ||
                !StoryTokenInventory.TryCaptureIdentitySet(localPersonal,
                    out StoryTokenInventory.IdentitySet localPersonalIdentities))
                return;
            Func<bool> localActorCurrent = () => originPassiveCurrent() &&
                ReferenceEquals(game.player, localPlayer) &&
                ReferenceEquals(localPlayer?.data, localPersonal);

            WGORegistry registry = WGORegistry.Instance;
            List<WorldGameObject> objects;
            long registryRevision = registry?.Revision ?? 0L;
            try
            {
                objects = registry != null ? registry.SnapshotAll() : game.GetListOfWorldObjects();
                if (registry != null) registryRevision = registry.Revision;
                if (!IsCurrentStoryTokenWorldSweep(game, campaign, online, inventorySync,
                        dropList, drops, registry, objects, registryRevision, localActorCurrent))
                    return;
            }
            catch (Exception)
            {
                return;
            }

            Func<bool> sweepCurrent = () => IsCurrentStoryTokenWorldSweep(game, campaign, online,
                inventorySync, dropList, drops, registry, objects, registryRevision, localActorCurrent);
            if (!sweepCurrent() || !sessionProof.IsCurrent() || !sweepCurrent() || objects == null) return;
            int worldCount = objects.Count;
            foreach (KeyValuePair<string, int> token in states)
            {
                if (!sweepCurrent() || !sessionProof.IsPassivelyCurrent() || objects.Count != worldCount) return;
                if ((token.Value & 2) == 0) continue;
                if ((token.Value & StoryRecordFlag) != 0 && !IsStoryRecordSweepDue(token.Key, Time.realtimeSinceStartup))
                    continue;
                if (objects != null && objects.Count > 0)
                {
                    storyTokenWorldCursors.TryGetValue(token.Key, out int cursor);
                    cursor %= objects.Count;
                    int budget = Math.Min(objects.Count, 4096);
                    // Rotate the bounded sweep: a large registry must not make
                    // chests past the first page permanently retain old tokens.
                    for (int scanned = 0; scanned < budget; scanned++)
                    {
                        if (!sweepCurrent() || objects.Count != worldCount) return;
                        int index = (cursor + scanned) % objects.Count;
                        WorldGameObject target = objects[index];
                        if (target?.data == null || target.is_removed || target.is_player ||
                            target.GetComponent<PlayerComponent>() != null ||
                            ReferenceEquals(target, game.player) ||
                            ((target.data.inventory?.Count ?? 0) == 0 && (target.data.secondary_inventory?.Count ?? 0) == 0))
                            continue;

                        Item data = target.data;
                        List<Item> inventory = data.inventory;
                        List<Item> secondaryInventory = data.secondary_inventory;
                        long uniqueId = target.unique_id;
                        Func<bool> targetPassive = () => IsCurrentStoryTokenWorldTargetPassive(sweepCurrent,
                            game, registry, objects, worldCount, index, target, uniqueId, data,
                            inventory, secondaryInventory);
                        if (!targetPassive()) return;
                        if (!InventorySync.ShouldSyncWgo(target, sweepCurrent))
                        {
                            // A disabled container or transient preview is not a
                            // mutation target. Skip it if the captured ownership
                            // roots remain current; a stale snapshot still aborts.
                            if (!targetPassive()) return;
                            continue;
                        }
                        if (!StoryTokenInventory.ContainsToken(data, token.Key)) continue;
                        Func<bool> targetIdentityCurrent = () => localActorCurrent() &&
                            StoryTokenInventory.IsIdentitySetCurrent(localPersonal, localPersonalIdentities) &&
                            StoryTokenInventory.IsTreeDisjointFrom(data, localPersonalIdentities) &&
                            IsCurrentStoryTokenWorldTarget(sweepCurrent, targetPassive, registry,
                                target, uniqueId);
                        if (!targetIdentityCurrent()) return;
                        if (!InventorySync.ShouldSyncWgo(target, sweepCurrent))
                        {
                            if (!targetIdentityCurrent()) return;
                            continue;
                        }
                        Func<bool> targetCurrent = () => originActiveCurrent() &&
                            targetIdentityCurrent() &&
                            InventorySync.ShouldSyncWgo(target, sweepCurrent);
                        if (!StoryTokenInventory.TryReconcile(data, token.Key, false,
                                targetIdentityCurrent, targetCurrent, out bool changed, out _))
                        {
                            if (!targetIdentityCurrent()) return;
                            continue;
                        }
                        if (!targetIdentityCurrent()) return;
                        if (changed)
                        {
                            if (!targetIdentityCurrent()) return;
                            inventorySync.PublishAuthoritativeContainerState(target, "consumed shared quest token");
                            // Publication can synchronously switch the session, save, registry,
                            // target or Item lists. Do not continue from a stale world snapshot.
                            if (!targetIdentityCurrent()) return;
                        }
                    }
                    if (!sweepCurrent() || !sessionProof.IsPassivelyCurrent() || objects.Count != worldCount) return;
                    storyTokenWorldCursors[token.Key] = (cursor + budget) % objects.Count;
                }

                bool dropsChanged = false;
                if (drops != null && drops.Count > 0)
                {
                    int expectedDropCount = drops.Count;
                    if (!storyTokenDropCursors.TryGetValue(token.Key, out int cursor)) cursor = drops.Count - 1;
                    int budget = Math.Min(drops.Count, 4096);
                    bool dropListStable = true;
                    for (int scanned = 0; scanned < budget && drops.Count > 0 && dropListStable; scanned++)
                    {
                        if (!IsCurrentStoryTokenDropList(sweepCurrent, dropList, drops, expectedDropCount))
                            return;
                        int i = Math.Min(cursor, drops.Count - 1);
                        cursor = i == 0 ? drops.Count - 1 : i - 1;
                        DropResGameObject drop = drops[i];
                        if (drop?.res?.id != token.Key || drop.is_collected ||
                            (drop.res.inventory?.Count ?? 0) != 0 ||
                            (drop.res.secondary_inventory?.Count ?? 0) != 0) continue;

                        Item resource = drop.res;
                        List<Item> dropInventory = resource.inventory;
                        List<Item> dropSecondaryInventory = resource.secondary_inventory;
                        GameObject dropGameObject = drop.gameObject;
                        Func<bool> dropCurrent = () => sessionProof.IsCurrent() && IsCurrentStoryTokenDrop(
                            sweepCurrent, dropList, drops, expectedDropCount, i, drop,
                            resource, dropInventory, dropSecondaryInventory, dropGameObject, token.Key);
                        if (!dropCurrent()) return;
                        WorldMap.OnDropItemRemoved(resource);
                        if (!dropCurrent())
                        {
                            dropListStable = false;
                            break;
                        }
                        drop.DestroyLinkedHint();
                        if (!dropCurrent())
                        {
                            dropListStable = false;
                            break;
                        }

                        // The native callbacks above can replace or reorder the
                        // global list. The exact list/index/drop proof is closed
                        // again immediately before removing this one row.
                        drop.is_collected = true;
                        drops.RemoveAt(i);
                        expectedDropCount--;
                        if (!IsCurrentStoryTokenDropList(sweepCurrent, dropList, drops, expectedDropCount) ||
                            drops.Contains(drop) || !ReferenceEquals(drop.gameObject, dropGameObject))
                        {
                            dropListStable = false;
                            break;
                        }
                        UnityEngine.Object.Destroy(dropGameObject);
                        dropsChanged = true;
                    }
                    if (dropsChanged && sweepCurrent() && sessionProof.IsPassivelyCurrent())
                        inventorySync.NotifyInventoryMutated(null);
                    if (!sweepCurrent() || !sessionProof.IsPassivelyCurrent()) return;
                    if (!dropListStable) return;
                    if (dropListStable && IsCurrentStoryTokenDropList(sweepCurrent, dropList, drops, expectedDropCount))
                        storyTokenDropCursors[token.Key] = cursor;
                }
            }
        }

        private static bool IsCurrentStoryTokenWorldSweep(MainGame game, GameSave campaign,
            OnlineCoopManager online, InventorySync inventorySync, DropsList dropList,
            List<DropResGameObject> drops, WGORegistry registry,
            List<WorldGameObject> objects, long registryRevision, Func<bool> localActorCurrent)
        {
            try
            {
                if (!ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game?.save, campaign) ||
                    !MainGame.game_started || MainGame.game_starting ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    !online.IsOnlineCoopEnabled || !online.IsHost ||
                    !ReferenceEquals(InventorySync.Instance, inventorySync) ||
                    !inventorySync.IsStateReceiverReady || InventorySync.IsSuppressingMutationCapture ||
                    !ReferenceEquals(DropsList.me, dropList) ||
                    !ReferenceEquals(dropList?.drops, drops) ||
                    !ReferenceEquals(WGORegistry.Instance, registry) || objects == null ||
                    localActorCurrent == null || !localActorCurrent())
                    return false;

                if (registry != null)
                    return registry.IsCurrentRevision(registryRevision) &&
                        registry.IsCurrentSnapshot(objects);
                // The fallback scene enumeration is captured once. Re-enumerating
                // here would scan the entire native scene for every target; exact
                // current UID resolution is performed only for an item-bearing
                // candidate that is about to mutate.
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsCurrentStoryTokenWorldTargetPassive(Func<bool> sweepCurrent,
            MainGame game,
            WGORegistry registry, List<WorldGameObject> objects, int worldCount, int index,
            WorldGameObject target, long uniqueId, Item data, List<Item> inventory,
            List<Item> secondaryInventory)
        {
            try
            {
                if (sweepCurrent == null || !sweepCurrent() || objects == null ||
                    objects.Count != worldCount || index < 0 || index >= objects.Count ||
                    !ReferenceEquals(objects[index], target) || target == null ||
                    target.unique_id != uniqueId || target.is_removed || target.is_player ||
                    target.GetComponent<PlayerComponent>() != null ||
                    ReferenceEquals(target, game?.player) ||
                    !ReferenceEquals(target.data, data) ||
                    !ReferenceEquals(data?.inventory, inventory) ||
                    !ReferenceEquals(data?.secondary_inventory, secondaryInventory))
                    return false;

                return registry == null || registry.IsCurrentRegistration(target, uniqueId);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsCurrentStoryTokenWorldTarget(Func<bool> sweepCurrent,
            Func<bool> targetPassive, WGORegistry registry, WorldGameObject target, long uniqueId)
        {
            try
            {
                if (sweepCurrent == null || !sweepCurrent() || targetPassive == null || !targetPassive())
                    return false;
                if (registry != null) return registry.IsCurrentRegistration(target, uniqueId);
                return uniqueId > 0L && ReferenceEquals(
                    WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false), target);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsCurrentStoryTokenDropList(Func<bool> sweepCurrent,
            DropsList dropList, List<DropResGameObject> drops, int expectedCount) =>
            sweepCurrent != null && sweepCurrent() &&
            ReferenceEquals(DropsList.me, dropList) &&
            ReferenceEquals(dropList?.drops, drops) && drops != null && drops.Count == expectedCount;

        private static bool IsCurrentStoryTokenDrop(Func<bool> sweepCurrent,
            DropsList dropList, List<DropResGameObject> drops, int expectedCount, int index,
            DropResGameObject drop, Item resource, List<Item> inventory,
            List<Item> secondaryInventory, GameObject dropGameObject, string tokenId)
        {
            try
            {
                return IsCurrentStoryTokenDropList(sweepCurrent, dropList, drops, expectedCount) &&
                    index >= 0 && index < drops.Count && ReferenceEquals(drops[index], drop) &&
                    drop != null && !drop.is_collected && ReferenceEquals(drop.res, resource) &&
                    string.Equals(resource?.id, tokenId, StringComparison.Ordinal) &&
                    ReferenceEquals(resource?.inventory, inventory) &&
                    ReferenceEquals(resource?.secondary_inventory, secondaryInventory) &&
                    (inventory?.Count ?? 0) == 0 && (secondaryInventory?.Count ?? 0) == 0 &&
                    ReferenceEquals(drop.gameObject, dropGameObject);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
