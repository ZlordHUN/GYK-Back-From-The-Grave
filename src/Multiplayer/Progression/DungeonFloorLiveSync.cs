using System.Collections.Generic;
using DungeonGenerator;
using Steamworks;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Game half of the live floor state (decision 97). The holder of a floor captures the
    // floor's mobs and ground drops into the pure model. A mob's slot is its index in its
    // spawner's spawned list. Spawner coordinates and positions are quantized as IntVector2
    // does, the same as MobSpawner.ToSerializable. Drops are keyed by the mod's drop net id.
    // The rules are in DungeonFloorLive.cs and the wire is DungeonEntryCodec.cs (kind FloorLive).
    // Nothing here loads, saves, unloads or changes a native floor.
    internal static class DungeonFloorLiveSync
    {
        // The level of the floor this machine has loaded now, or false when none is loaded.
        internal static bool TryLoadedFloorLevel(out int level)
        {
            level = 0;
            if (!DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                !floor.dungeon_is_loaded_now || floor.cur_dungeon_preset == null) return false;
            level = floor.cur_dungeon_preset.dungeon_level;
            return DungeonFloorReference.IsLevelValid(level);
        }

        // The spawner's list as objects, in list order, for the slot book.
        private static List<object> ListedMobs(MobSpawner spawner)
        {
            var listed = new List<object>();
            foreach (WorldGameObject mob in spawner.spawned_mobs) listed.Add(mob);
            return listed;
        }

        // A complete capture of one loaded floor. False when the floor is not loaded at that level,
        // when the registry is not a complete capture, or when any mob or drop cannot be keyed. A
        // partial snapshot is never returned, so the holder sends nothing it cannot key.
        internal static bool TryCapture(int level, ulong sequence, out DungeonFloorLiveSnapshot live)
        {
            live = null;
            MainGame game = MainGame.me;
            if (!DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer floor) || game.save == null ||
                !floor.dungeon_is_loaded_now || floor.cur_dungeon_preset == null ||
                floor.cur_dungeon_preset.dungeon_level != level) return false;
            DungeonFloorReference reference;
            if (!DungeonRegistryState.TryCaptureFloorReference(game.save, level, out reference)) return false;

            var mobs = new List<DungeonLiveMob>();
            if (floor.spawned_mobs != null)
            {
                foreach (WorldGameObject mob in floor.spawned_mobs)
                {
                    if (mob == null || mob.components == null) return false;
                    BaseCharacterComponent character = mob.components.character;
                    if (character == null || character.spawner == null) return false;
                    MobSpawner spawner = character.spawner;
                    if (spawner.spawned_mobs == null) return false;
                    // The slot is the book's index for this mob, never its list position: a native death removes
                    // a mob from the list and must not shift the later mobs' keys (DungeonSlotBook.cs).
                    int slot;
                    if (!DungeonSlotBook.Shared.TrySlot(spawner, ListedMobs(spawner), mob, DungeonFloorLiveSnapshot.MaxSlotIndex, out slot)) return false;
                    IntVector2 spawnerAt = new IntVector2(spawner.transform.position);
                    IntVector2 at = new IntVector2(mob.transform.localPosition);
                    mobs.Add(new DungeonLiveMob(spawnerAt.x, spawnerAt.y, slot, mob.obj_id, at.x, at.y,
                        mob.hp, !mob.is_dead));
                }
            }

            var drops = new List<DungeonLiveDrop>();
            CombatSync combat = CombatSync.Instance;
            if (combat == null) return false;
            DropResGameObject[] floorDrops = floor.GetComponentsInChildren<DropResGameObject>(true);
            for (int i = 0; i < floorDrops.Length; i++)
            {
                DropResGameObject drop = floorDrops[i];
                if (drop == null || drop.res == null) return false;
                string key = combat.GetSnapshotDropNetId(drop);
                if (string.IsNullOrEmpty(key)) return false;
                combat.NoteFloorDropLevel(key, level);
                IntVector2 at = new IntVector2(drop.transform.localPosition);
                // The killer's reservation (decision 102), or 0 for a shared drop.
                combat.TryGetFloorDropReservation(key, out ulong reservedTo);
                drops.Add(new DungeonLiveDrop(key, drop.res.id, drop.res.value, at.x, at.y, reservedTo));
            }

            // Each occupant's avatar as this holder sees it, in the floor's own coordinates (decision DX). An occupant
            // whose avatar this machine cannot place is left out: the host then refuses that occupant's floor claims.
            var occupants = new List<DungeonLiveOccupant>();
            foreach (ulong steamId in DungeonOccupancyLedger.Shared.OccupantsOf(level))
            {
                if (TryOccupantFloorPosition(floor, steamId, out int ox, out int oy))
                    occupants.Add(new DungeonLiveOccupant(steamId, ox, oy));
            }

            return DungeonFloorLiveSnapshot.TryCreate(level, sequence, reference, mobs, drops, occupants, out live);
        }

        // The avatar's place on the floor: the local player's or a remote player's, measured from the floor's root.
        internal static bool TryOccupantFloorPosition(TextureDrawer floor, ulong steamId, out int x, out int y)
        {
            x = 0;
            y = 0;
            if (floor == null || steamId == 0UL) return false;
            WorldGameObject avatar = steamId == LocalSteamIdOrZero()
                ? MainGame.me?.player
                : OnlineCoopManager.Instance?.GetRemotePlayerComponent(new CSteamID(steamId))?.wgo;
            if (avatar == null) return false;
            IntVector2 at = new IntVector2(floor.transform.InverseTransformPoint(avatar.transform.position));
            x = at.x;
            y = at.y;
            return true;
        }

        private static ulong LocalSteamIdOrZero()
        {
            return CombatSync.LocalSteamIdForFloor();
        }
    }
}
