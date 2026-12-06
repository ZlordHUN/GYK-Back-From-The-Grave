using System.Collections.Generic;
using DungeonGenerator;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Game half of a floor row's party copy. A holder reads its own saved row for a
    // floor, and the host writes one adopted or updated row into its own registry.
    // The rules are in DungeonEntryHandshake.cs (DungeonFloorRowHostRule); the wire is
    // DungeonEntryCodec.cs (kind FloorRow). Nothing here loads, saves or unloads a floor.
    internal static class DungeonFloorRowSync
    {
        // The holder's own row, as the native registry holds it now. False when the
        // floor has no drawn row yet or the registry is not a complete capture.
        internal static bool TryCaptureOwnRow(GameSave save, int level, out DungeonEntryFloorRow row)
        {
            row = null;
            DungeonRegistryCapture capture;
            if (!DungeonRegistryState.TryCapture(save, out capture)) return false;
            int index = level - 1;
            if (index < 0 || index >= capture.Floors.Count) return false;
            DungeonFloorSnapshot floor = capture.Floors[index];
            if (floor.Seed < 0) return false;
            var facts = new List<DungeonEntryObjectFact>(floor.Count);
            for (int i = 0; i < floor.Count; i++)
            {
                DungeonObjectSnapshot item = floor.GetObject(i);
                facts.Add(new DungeonEntryObjectFact(item.Name, item.X, item.Y, item.Type, item.MobAlive));
            }
            return DungeonEntryFloorRow.TryCreate(level, floor.PresetName, floor.Seed, floor.RandomCallsCount,
                floor.IsCompleted, facts, out row);
        }

        // The host's row for the floor: empty when it holds no drawn row (native default: seed -1),
        // else its seed and random-call position. False when the registry is not a complete capture.
        internal static bool TryReadHostRow(GameSave save, int level, out bool empty, out int seed, out int randomCalls)
        {
            empty = true; seed = -1; randomCalls = 0;
            DungeonRegistryCapture capture;
            int index = level - 1;
            if (index < 0 || !DungeonRegistryState.TryCapture(save, out capture)) return false;
            if (index < capture.Floors.Count)
            {
                DungeonFloorSnapshot floor = capture.Floors[index];
                seed = floor.Seed;
                randomCalls = floor.RandomCallsCount;
                empty = floor.Seed == -1;
            }
            return true;
        }

        // Writes one row into the host's registry, and only that row. Refused while the host
        // stands on the floor, because the native row is then the live alias.
        internal static bool TryWriteHostRow(GameSave save, DungeonEntryFloorRow row)
        {
            MainGame game = MainGame.me;
            if (row == null || save == null ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer floor) ||
                !ReferenceEquals(game.save, save)) return false;
            if (floor.dungeon_is_loaded_now && floor.cur_dungeon_preset != null &&
                floor.cur_dungeon_preset.dungeon_level == row.Level) return false;
            DungeonRegistryCapture before;
            if (!DungeonRegistryState.TryCapture(save, out before) || !before.IsStillCurrent()) return false;
            SavedDungeonsList registry = save.dungeons;
            SavedDungeon target = registry.GetSavedDungeon(row.Level);
            if (target == null) return false;
            var objects = new List<SavedDungeonObject>(row.ObjectCount);
            for (int i = 0; i < row.ObjectCount; i++)
            {
                DungeonEntryObjectFact item = row.GetObject(i);
                var native = new SavedDungeonObject();
                native.name = item.Name;
                native.local_position = new Vector2(item.X, item.Y);
                native.type = (SavedDungeonObject.SavedDungeonObjectType)item.Type;
                // Only a mob carries an alive state. A WGO row keeps the native default.
                if (item.Type == 0) native.mob_is_alive = item.Alive;
                objects.Add(native);
            }
            target.is_empty = row.IsEmpty;
            target.dungeon_preset_name = row.PresetName;
            target.seed = row.Seed;
            target.random_calls_count = row.RandomCalls;
            target.is_completed = row.IsCompleted;
            target.objects = objects;
            DungeonSync.Instance?.MarkRegistryDirty();
            return DungeonRegistryState.TryCapture(save, out _);
        }
    }
}
