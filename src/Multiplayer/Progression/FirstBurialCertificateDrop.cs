using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The first certificate has one native collector and receipted observer
    /// allocations. Its visible replicas must not also enter observer inventories.
    /// Keep the reservation in the ground item's existing serialized parameters
    /// so a save/reload cannot turn a visual replica into an extra reward.
    /// </summary>
    internal static class FirstBurialCertificateDrop
    {
        private const string Marker = "gykmp_first_burial_drop_v1";
        private const string OwnerPrefix = "gykmp_first_burial_owner_";
        private static readonly FieldInfo DropsInstance = typeof(DropsList).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
        private static object CurrentDrops => DropsInstance?.GetValue(null);

        // CombatSync wraps the native CollectDrop call in an authenticated
        // placement scope. The certificate bridge may replace Drop.res with a
        // marker-free copy while that exact native call runs. Keep this scope
        // thread-local and one-shot so the replacement cannot be mistaken for
        // an arbitrary same-valued item or a later collection.
        [ThreadStatic]
        private static PlacementScope activePlacementScope;

        internal sealed class PlacementScope
        {
            internal DropResGameObject Drop;
            internal WorldGameObject Player;
            internal Item Original;
            internal Collection Collection;
            internal PlacementScope Previous;
            internal bool Ended;
        }

        internal sealed class Collection
        {
            internal DropResGameObject Drop;
            internal Item Original, NativeItem;
            internal MainGame Game;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal CharacterHandleContinuation Character;
            internal OnlineCoopManager Coop;
            internal object WorldObjects, Drops;
            internal bool WasOnline, Finished;
            internal bool PlacementSucceeded;
            internal PlacementScope Placement;
            internal int BeforeCount, Amount;
        }

        internal static PlacementScope BeginPlacementScope(DropResGameObject drop, WorldGameObject player, Item original)
        {
            var scope = new PlacementScope
            {
                Drop = drop,
                Player = player,
                Original = original,
                Previous = activePlacementScope
            };
            activePlacementScope = scope;
            return scope;
        }

        internal static void EndPlacementScope(PlacementScope scope)
        {
            if (scope == null) return;
            scope.Ended = true;
            if (ReferenceEquals(activePlacementScope, scope))
                activePlacementScope = scope.Previous;
        }

        internal static bool IsAuthorizedNativeReplacement(
            DropResGameObject drop, WorldGameObject player, Item original, Item candidate)
        {
            PlacementScope scope = activePlacementScope;
            Collection state = scope?.Collection;
            return scope != null && !scope.Ended && state != null &&
                ReferenceEquals(scope.Drop, drop) && ReferenceEquals(scope.Player, player) &&
                ReferenceEquals(scope.Original, original) && ReferenceEquals(state.Drop, drop) &&
                ReferenceEquals(state.Player, player) && ReferenceEquals(state.Original, original) &&
                ReferenceEquals(state.NativeItem, candidate) && ReferenceEquals(state.Placement, scope) &&
                (!state.Finished || state.PlacementSucceeded);
        }

        private static bool Online => OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;

        // Native ground merging compares only item ID/count, not parameters.
        // Either an ordinary source or a reserved target can erase the marker.
        // Keep online certificates separate on the ground; inventory stacking is
        // unchanged. This avoids a new per-frame scene/physics search.
        internal static bool MayMerge(DropResGameObject drop) => !Online || drop?.res?.id != "scroll_2";

        internal static void MarkCreated(Item item)
        {
            if (!Online || item == null || item.id != "scroll_2" || item.value != 1 ||
                item.HasParam(Marker) || MainGame.me?.save?.quests == null ||
                MainGame.me.save.quests.IsQuestSucced("skull_talk_after_burial") ||
                MainGame.me.player?.data?.GetParam("waiting_for_first_bureal") != 1f ||
                !TryResolveCollector(MainGame.me.player, out ulong actor)) return;
            // Four 16-bit limbs are exactly representable in native float params.
            // A Steam ID must never be rounded through a single float/double.
            for (int i = 0; i < 4; i++) item.SetParam(OwnerPrefix + i, (ushort)(actor >> (i * 16)));
            item.SetParam(Marker, 1f);
        }

        internal static bool CanCollect(Item item, WorldGameObject player)
        {
            if (item == null || item.id != "scroll_2" || !item.HasParam(Marker) || !Online) return true;
            if (!TryReadOwner(item, out ulong owner) || !TryResolveCollector(player, out ulong actor)) return false;
            // QuestEnd can arrive before DropCollect. A saved/rejoined leftover
            // projection must not become a second reward, even for its creator.
            if (!IsUnfinishedTutorial(player)) return false;
            if (actor == owner) return true;
            // A departed creator must not strand the shared tutorial. Only the
            // current host can collect their remaining physical reward; other
            // observers still cannot race that collection with personal grants.
            var transport = SteamP2PManager.Instance;
            return transport != null && transport.TryGetStateReceiverSession(out var session) &&
                session.Role == ActorOperationSessionRole.Host && session.LocalActorSteamId == actor &&
                !transport.IsCurrentLobbyMember(new CSteamID(owner)) &&
                transport.IsStateReceiverSessionBound(session) && IsUnfinishedTutorial(player);
        }

        private static bool IsUnfinishedTutorial(WorldGameObject player) =>
            MainGame.me?.save?.quests != null &&
            !MainGame.me.save.quests.IsQuestSucced("skull_talk_after_burial") &&
            player?.data?.GetParam("waiting_for_first_bureal") == 1f;

        private static bool TryResolveCollector(WorldGameObject candidate, out ulong actor)
        {
            actor = 0;
            var transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetStateReceiverSession(out var session) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out var handle, out var player, out _) ||
                !ReferenceEquals(candidate, player) || handle.SteamId != session.LocalActorSteamId ||
                !transport.IsStateReceiverSessionBound(session)) return false;
            actor = handle.SteamId;
            return actor != 0;
        }

        private static bool TryReadOwner(Item item, out ulong owner)
        {
            owner = 0;
            if (item.GetParam(Marker) != 1f) return false;
            for (int i = 0; i < 4; i++)
            {
                float limb = item.GetParam(OwnerPrefix + i, -1f);
                if (float.IsNaN(limb) || float.IsInfinity(limb) || limb < 0 || limb > ushort.MaxValue || limb != (ushort)limb)
                    return false;
                owner |= (ulong)(ushort)limb << (i * 16);
            }
            return owner != 0;
        }

        internal static bool BeginCollection(DropResGameObject drop, WorldGameObject player, out Collection state)
        {
            state = null;
            Item original = drop?.res;
            if (!CanCollect(original, player)) return false;
            if (original == null || original.id != "scroll_2" || !original.HasParam(Marker)) return true;
            if (drop.is_collected || original.value <= 0 || original.value > 50) return false;
            var captured = new Collection
            {
                Drop = drop, Original = original, Game = MainGame.me, Save = MainGame.me?.save,
                Player = player, PlayerData = player?.data, Coop = OnlineCoopManager.Instance,
                WasOnline = Online, Transport = SteamP2PManager.Instance, Amount = original.value,
                WorldObjects = WorldMap.objs, Drops = CurrentDrops
            };
            if (captured.Game == null || captured.Save == null || captured.PlayerData == null ||
                !ReferenceEquals(captured.Game.player, player)) return false;
            if (captured.WasOnline)
            {
                if (captured.Transport == null || !captured.Transport.TryGetStateReceiverSession(out captured.Session) ||
                    !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out var handle, out var resolved, out _) ||
                    !ReferenceEquals(resolved, player) || handle.SteamId != captured.Session.LocalActorSteamId ||
                    !SteamIdCharacterResolver.TryCapture(handle, out captured.Character, out _)) return false;
            }
            if (!CollectionCurrent(captured)) return false;
            // Native inventory insertion may copy this item. Strip reservation
            // only from that copy, leaving a failed collection's ground item intact.
            var nativeItem = new Item(original);
            nativeItem.SetParam(Marker, 0f);
            for (int i = 0; i < 4; i++) nativeItem.SetParam(OwnerPrefix + i, 0f);
            nativeItem.RemoveZeroParams();
            if (!CollectionCurrent(captured) || !ReferenceEquals(drop.res, original) || drop.is_collected ||
                original.value != captured.Amount || !CanCollect(original, player) || !CollectionCurrent(captured) ||
                !TryCountCertificates(captured.PlayerData, out captured.BeforeCount)) return false;
            captured.NativeItem = nativeItem;
            PlacementScope placement = activePlacementScope;
            if (placement != null && ReferenceEquals(placement.Drop, drop) &&
                ReferenceEquals(placement.Player, player) && ReferenceEquals(placement.Original, original))
            {
                captured.Placement = placement;
                placement.Collection = captured;
            }
            state = captured;
            drop.res = nativeItem;
            return true;
        }

        internal static void EndCollection(Collection state, Exception exception = null)
        {
            if (state == null || state.Finished) return;
            state.Finished = true;
            if (!CollectionCurrent(state) || state.Drop == null || !ReferenceEquals(state.Drop.res, state.NativeItem) ||
                !TryCountCertificates(state.PlayerData, out int after)) return;
            // Native CollectDrop sets is_collected BEFORE inserting the item and
            // runs quest/UI callbacks AFTER insertion. The flag is not a receipt.
            if (after >= (long)state.BeforeCount + state.Amount)
            {
                state.PlacementSucceeded = true;
                state.Drop.is_collected = true;
                // The native first certificate is this quest's catalogue personal
                // grant. Record its per-grant receipt now, so the campaign event
                // recorded at quest success adopts it for this character instead of
                // recreating a certificate the burial consumed.
                state.PlayerData.SetParam(
                    FirstBurialCertificateGrantPolicy.ReceiptId, 1f);
                if (!CollectionCurrent(state)) return;
                float receiptValue = state.PlayerData.GetParam(
                    FirstBurialCertificateGrantPolicy.ReceiptId, 0f);
                if (!CollectionCurrent(state) || receiptValue != 1f) return;
                PlayerParamSync.Instance?.MarkDirty();
                // Native removed the temporary copy, but WorldMap tracks the
                // original Item by reference. Retire that exact old map entry.
                WorldMap.OnDropItemRemoved(state.Original);
                if (exception != null && CollectionCurrent(state) && !IsOwnedByActivePlacementScope(state))
                    CombatSync.Instance?.NotifyLocalDropCollected(state.Drop);
                return;
            }
            if (after != state.BeforeCount)
            {
                // The authenticated source still belongs to this current
                // world. Preserve it when the native callback only placed an
                // incomplete amount; A1-S3 accepts a rare duplicate over an
                // unrecoverable source item.
                if (CollectionCurrent(state) && ReferenceEquals(state.Drop.res, state.NativeItem))
                {
                    state.Drop.res = state.Original;
                    state.Drop.is_collected = false;
                }
                return;
            }
            state.Drop.res = state.Original;
            state.Drop.is_collected = false;
        }

        private static bool CollectionCurrent(Collection state)
        {
            if (!CollectionRootsCurrent(state)) return false;
            if (!state.WasOnline) return true;
            return state.Transport.IsStateReceiverSessionBound(state.Session) &&
                SteamIdCharacterResolver.TryResume(state.Character, out var handle, out _) &&
                handle.SteamId == state.Session.LocalActorSteamId &&
                SteamIdCharacterResolver.TryResolveLocalWorldObject(handle, out var player, out _) &&
                ReferenceEquals(player, state.Player) && CollectionRootsCurrent(state) &&
                state.Transport.IsStateReceiverSessionBound(state.Session) &&
                SteamIdCharacterResolver.TryResume(state.Character, out _, out _);
        }

        private static bool IsOwnedByActivePlacementScope(Collection state)
        {
            PlacementScope scope = activePlacementScope;
            return state != null && scope != null && !scope.Ended &&
                ReferenceEquals(state.Placement, scope) && ReferenceEquals(scope.Collection, state) &&
                ReferenceEquals(scope.Drop, state.Drop) && ReferenceEquals(scope.Player, state.Player) &&
                ReferenceEquals(scope.Original, state.Original);
        }

        private static bool CollectionRootsCurrent(Collection state) =>
            state != null && ReferenceEquals(MainGame.me, state.Game) &&
            ReferenceEquals(state.Game?.save, state.Save) && ReferenceEquals(state.Game?.player, state.Player) &&
            ReferenceEquals(state.Player?.data, state.PlayerData) &&
            ReferenceEquals(WorldMap.objs, state.WorldObjects) && ReferenceEquals(CurrentDrops, state.Drops) &&
            (!state.WasOnline || (MainGame.game_started && !MainGame.game_starting)) &&
            ReferenceEquals(OnlineCoopManager.Instance, state.Coop) && Online == state.WasOnline &&
            (!state.WasOnline || (state.Session != null && ReferenceEquals(SteamP2PManager.Instance, state.Transport)));

        private static bool TryCountCertificates(Item root, out int count)
        {
            count = 0;
            var seen = new HashSet<Item>();
            return CountCertificates(root, 0, seen, ref count);
        }

        private static bool CountCertificates(Item item, int depth, HashSet<Item> seen, ref int count)
        {
            if (item == null || depth > 6 || seen.Count >= 512 || !seen.Add(item)) return false;
            if (item.id == "scroll_2")
            {
                if (item.value < 0 || count > int.MaxValue - item.value) return false;
                count += item.value;
            }
            foreach (var list in new[] { item.inventory, item.secondary_inventory })
            {
                if (list == null || list.Count > 512) return false;
                foreach (var child in list)
                    if (!CountCertificates(child, depth + 1, seen, ref count)) return false;
            }
            return true;
        }
    }
}
