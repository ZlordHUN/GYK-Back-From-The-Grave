using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using DungeonGenerator;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Managed save data only: no floor generation, save/unload, scene lookup or teleport.
    internal static class DungeonRegistryState
    {
        private static readonly FieldInfo FloorsField = FindField(typeof(SavedDungeonsList),
            "_saved_dungeons", typeof(List<SavedDungeon>));
        private static readonly FieldInfo SeedField = FindField(typeof(SavedDungeonsList),
            "_global_seed", typeof(int));
        private static readonly FieldInfo AliveField = FindField(typeof(SavedDungeonObject),
            "_mob_is_alive", typeof(bool));

        internal static bool TryCapture(GameSave save, out DungeonRegistryCapture capture)
        {
            capture = null;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || save == null ||
                FloorsField == null || SeedField == null || AliveField == null)
                return false;
            try
            {
                SavedDungeonsList registry = save.dungeons;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || registry == null ||
                    !DungeonLogicStateBoundary.TryValidateDungeons(registry, out _)) return false;
                var rows = FloorsField.GetValue(registry) as List<SavedDungeon>;
                int globalSeed = save.dungeon_seed;
                int savedGlobalSeed = (int)SeedField.GetValue(registry);
                if (rows == null || rows.Count > DungeonSnapshotCodec.MaxFloors ||
                    globalSeed < -1 || savedGlobalSeed < -1) return false;

                // Check the entire native shape before allocating per-object copies.
                int count = rows.Count;
                int totalObjects = 0;
                for (int i = 0; i < count; i++)
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    SavedDungeon row = rows[i];
                    if (row == null || !ValidFloor(row.is_empty, row.dungeon_preset_name,
                        row.seed, row.random_calls_count) || row.objects == null ||
                        row.objects.Count > DungeonSnapshotCodec.MaxObjectsPerFloor) return false;
                    totalObjects += row.objects.Count;
                    if (totalObjects > DungeonSnapshotCodec.MaxObjectsTotal) return false;
                    for (int j = 0; j < row.objects.Count; j++)
                    {
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        SavedDungeonObject item = row.objects[j];
                        if (item == null || !ValidObject(item.name, item.local_position.x,
                            item.local_position.y, (int)item.type)) return false;
                    }
                }

                var floors = new DungeonFloorSnapshot[count];
                var receipts = new FloorReceipt[count];
                for (int i = 0; i < count; i++)
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    SavedDungeon row = rows[i];
                    List<SavedDungeonObject> items = row.objects;
                    var objects = new DungeonObjectSnapshot[items.Count];
                    var objectReceipts = new ObjectReceipt[items.Count];
                    for (int j = 0; j < items.Count; j++)
                    {
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        SavedDungeonObject item = items[j];
                        bool alive = (bool)AliveField.GetValue(item);
                        var value = new DungeonObjectSnapshot(item.name, item.local_position.x,
                            item.local_position.y, (byte)item.type, alive);
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        objects[j] = value;
                        objectReceipts[j] = new ObjectReceipt(item, value, alive);
                    }
                    var floor = new DungeonFloorSnapshot(row.is_empty, row.dungeon_preset_name,
                        row.seed, row.random_calls_count, row.is_completed, objects);
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    floors[i] = floor;
                    receipts[i] = new FloorReceipt(row, items, floor, objectReceipts);
                }

                var result = new DungeonRegistryCapture(save, registry, rows, globalSeed,
                    savedGlobalSeed, floors, receipts);
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || !result.IsStillCurrent()) return false;
                capture = result;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// The canonical reference of one floor, read from a complete capture of
        /// the host's registry (seed, random-call position and every saved object).
        /// A floor row that does not exist yet is the native default, which the
        /// game would create on first lookup. The mutating GetSavedDungeon is not used.
        /// </summary>
        internal static bool TryCaptureFloorReference(GameSave save, int level, out DungeonFloorReference reference)
        {
            reference = null;
            DungeonRegistryCapture capture;
            return TryCapture(save, out capture) && capture.TryFloorReference(level, out reference);
        }

        internal static bool TryMaterialize(DungeonRegistrySnapshot snapshot, out SavedDungeonsList registry)
            => TryMaterialize(snapshot, out registry, out _);

        internal static bool TryMaterialize(DungeonRegistrySnapshot snapshot, out SavedDungeonsList registry,
            out PreparedRegistryReceipt receipt)
        {
            registry = null;
            receipt = null;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || snapshot == null ||
                !DungeonLogicStateBoundary.EnsureCoverage(out _) ||
                FloorsField == null || SeedField == null || AliveField == null ||
                snapshot.GlobalSeed < -1 || snapshot.SavedGlobalSeed < -1 ||
                snapshot.Count > DungeonSnapshotCodec.MaxFloors) return false;
            try
            {
                int totalObjects = 0;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    DungeonFloorSnapshot floor = snapshot.GetFloor(i);
                    if (floor == null || !ValidFloor(floor.IsEmpty, floor.PresetName, floor.Seed,
                        floor.RandomCallsCount) || floor.Count > DungeonSnapshotCodec.MaxObjectsPerFloor)
                        return false;
                    totalObjects += floor.Count;
                    if (totalObjects > DungeonSnapshotCodec.MaxObjectsTotal) return false;
                    for (int j = 0; j < floor.Count; j++)
                    {
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        DungeonObjectSnapshot item = floor.GetObject(j);
                        if (item == null || !ValidObject(item.Name, item.X, item.Y, item.Type))
                            return false;
                    }
                }

                var rows = new List<SavedDungeon>(snapshot.Count);
                var receipts = new FloorReceipt[snapshot.Count];
                for (int i = 0; i < snapshot.Count; i++)
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    DungeonFloorSnapshot floor = snapshot.GetFloor(i);
                    var items = new List<SavedDungeonObject>(floor.Count);
                    var objectReceipts = new ObjectReceipt[floor.Count];
                    for (int j = 0; j < floor.Count; j++)
                    {
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        DungeonObjectSnapshot item = floor.GetObject(j);
                        var native = new SavedDungeonObject();
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        native.name = item.Name;
                        native.local_position = new Vector2(item.X, item.Y);
                        native.type = (SavedDungeonObject.SavedDungeonObjectType)item.Type;
                        // Vanilla's WGO alive accessor logs an error; its default backing
                        // field is true and is not a meaningful WGO state.
                        if (item.Type == 0)
                        {
                            native.mob_is_alive = item.MobAlive;
                            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        }
                        items.Add(native);
                        objectReceipts[j] = new ObjectReceipt(native, item, item.MobAlive);
                    }
                    var row = new SavedDungeon();
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    row.is_empty = floor.IsEmpty;
                    row.dungeon_preset_name = floor.PresetName;
                    row.seed = floor.Seed;
                    row.random_calls_count = floor.RandomCallsCount;
                    row.is_completed = floor.IsCompleted;
                    row.objects = items;
                    rows.Add(row);
                    receipts[i] = new FloorReceipt(row, items, floor, objectReceipts);
                }
                var result = new SavedDungeonsList();
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                FloorsField.SetValue(result, rows);
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                SeedField.SetValue(result, snapshot.SavedGlobalSeed);
                var prepared = new PreparedRegistryReceipt(result, rows, snapshot.SavedGlobalSeed, receipts);
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || !prepared.IsStillCurrent()) return false;
                registry = result;
                receipt = prepared;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool ValidFloor(bool isEmpty, string name, int seed, int calls)
        {
            return DungeonSnapshotCodec.IsValidName(name) && seed >= -1 && calls >= 0 &&
                (isEmpty || (seed >= 0 && name.Length != 0));
        }

        // Constant-time historical receiver identity, not a fresh deep snapshot.
        internal static object RegistryIdentity(SavedDungeonsList registry)
        {
            try { return registry == null ? null : FloorsField?.GetValue(registry) as List<SavedDungeon>; }
            catch (Exception) { return null; }
        }

        // Native renderer teardown can leave one detached constructor-default
        // SavedDungeon in TextureDrawer.cur_saved_dungeon. Inspect the private
        // backing list without calling GetSavedDungeon (which grows it).
        internal static bool TryContainsFloorReference(SavedDungeonsList registry,
            SavedDungeon floor, out object rowsIdentity, out bool contains)
        {
            rowsIdentity = null;
            contains = false;
            if (registry == null || floor == null || FloorsField == null) return false;
            try
            {
                var rows = FloorsField.GetValue(registry) as List<SavedDungeon>;
                if (rows == null || rows.Count > DungeonSnapshotCodec.MaxFloors) return false;
                rowsIdentity = rows;
                for (int i = 0; i < rows.Count; i++)
                    if (ReferenceEquals(rows[i], floor)) { contains = true; break; }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal sealed class PreparedRegistryReceipt
        {
            private readonly SavedDungeonsList registry;
            private readonly List<SavedDungeon> rows;
            private readonly int seed;
            private readonly FloorReceipt[] receipts;
            internal PreparedRegistryReceipt(SavedDungeonsList registry, List<SavedDungeon> rows,
                int seed, FloorReceipt[] receipts)
            { this.registry = registry; this.rows = rows; this.seed = seed; this.receipts = receipts; }
            internal object Identity => rows;
            internal bool IsStillCurrent()
            {
                try
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                        !DungeonLogicStateBoundary.TryValidateDungeons(registry, out _) ||
                        !ReferenceEquals(RegistryIdentity(registry), rows) ||
                        (int)SeedField.GetValue(registry) != seed || rows.Count != receipts.Length) return false;
                    for (int i = 0; i < receipts.Length; i++)
                    {
                        if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                        if (!receipts[i].Matches(rows[i])) return false;
                    }
                    return DungeonSnapshotCodec.EnsureWireFieldCoverage();
                }
                catch (Exception) { return false; }
            }
        }

        private static bool ValidObject(string name, float x, float y, int type)
        {
            return DungeonSnapshotCodec.IsValidName(name) && !float.IsNaN(x) && !float.IsInfinity(x) &&
                !float.IsNaN(y) && !float.IsInfinity(y) && (type == 0 || type == 1);
        }

        private static FieldInfo FindField(Type owner, string name, Type fieldType)
        {
            FieldInfo field = owner.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            return field != null && !field.IsStatic && !field.IsInitOnly && field.FieldType == fieldType
                ? field : null;
        }

        internal sealed class ObjectReceipt
        {
            private readonly SavedDungeonObject source;
            private readonly DungeonObjectSnapshot value;
            private readonly bool alive;
            internal ObjectReceipt(SavedDungeonObject source, DungeonObjectSnapshot value, bool alive)
            {
                this.source = source; this.value = value; this.alive = alive;
            }
            internal bool Matches(SavedDungeonObject current)
            {
                return ReferenceEquals(source, current) &&
                    ReferenceEquals(current.name, value.Name) &&
                    current.local_position.x.Equals(value.X) && current.local_position.y.Equals(value.Y) &&
                    (int)current.type == value.Type && (bool)AliveField.GetValue(current) == alive;
            }
        }

        internal sealed class FloorReceipt
        {
            private readonly SavedDungeon source;
            private readonly List<SavedDungeonObject> items;
            private readonly DungeonFloorSnapshot value;
            private readonly ObjectReceipt[] objects;
            internal FloorReceipt(SavedDungeon source, List<SavedDungeonObject> items,
                DungeonFloorSnapshot value, ObjectReceipt[] objects)
            {
                this.source = source; this.items = items; this.value = value; this.objects = objects;
            }
            internal bool Matches(SavedDungeon current)
            {
                if (!ReferenceEquals(source, current) || !ReferenceEquals(current.objects, items) ||
                    items.Count != objects.Length || current.is_empty != value.IsEmpty ||
                    !ReferenceEquals(current.dungeon_preset_name, value.PresetName) ||
                    current.seed != value.Seed || current.random_calls_count != value.RandomCallsCount ||
                    current.is_completed != value.IsCompleted) return false;
                for (int i = 0; i < objects.Length; i++)
                    if (!objects[i].Matches(items[i])) return false;
                return true;
            }
        }

        internal static bool IsCurrent(GameSave save, SavedDungeonsList registry,
            List<SavedDungeon> rows, int globalSeed, int savedGlobalSeed, FloorReceipt[] receipts)
        {
            try
            {
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                    !DungeonLogicStateBoundary.TryValidateDungeons(registry, out _) ||
                    !ReferenceEquals(save.dungeons, registry) || save.dungeon_seed != globalSeed ||
                    !ReferenceEquals(FloorsField.GetValue(registry), rows) ||
                    (int)SeedField.GetValue(registry) != savedGlobalSeed || rows.Count != receipts.Length)
                    return false;
                for (int i = 0; i < receipts.Length; i++)
                {
                    if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                    if (!receipts[i].Matches(rows[i])) return false;
                }
                return DungeonSnapshotCodec.EnsureWireFieldCoverage();
            }
            catch (Exception) { return false; }
        }
    }

    internal sealed class DungeonRegistryCapture
    {
        private readonly GameSave save;
        private readonly SavedDungeonsList registry;
        private readonly List<SavedDungeon> rows;
        private readonly DungeonRegistryState.FloorReceipt[] receipts;

        internal DungeonRegistryCapture(GameSave save, SavedDungeonsList registry,
            List<SavedDungeon> rows, int globalSeed, int savedGlobalSeed,
            DungeonFloorSnapshot[] floors, DungeonRegistryState.FloorReceipt[] receipts)
        {
            this.save = save; this.registry = registry; this.rows = rows; this.receipts = receipts;
            GlobalSeed = globalSeed; SavedGlobalSeed = savedGlobalSeed;
            Floors = new ReadOnlyCollection<DungeonFloorSnapshot>(floors);
        }
        internal int GlobalSeed { get; private set; }
        internal int SavedGlobalSeed { get; private set; }
        internal IList<DungeonFloorSnapshot> Floors { get; private set; }
        internal bool TryFloorReference(int level, out DungeonFloorReference reference)
        {
            reference = null;
            if (!DungeonFloorReference.IsLevelValid(level)) return false;
            int index = level - 1;
            if (index >= Floors.Count)
                return DungeonFloorReference.TryCreate(level, -1, 0, new DungeonEntryObjectFact[0], out reference);
            DungeonFloorSnapshot floor = Floors[index];
            var facts = new DungeonEntryObjectFact[floor.Count];
            for (int i = 0; i < facts.Length; i++)
            {
                DungeonObjectSnapshot item = floor.GetObject(i);
                facts[i] = new DungeonEntryObjectFact(item.Name, item.X, item.Y, item.Type, item.MobAlive);
            }
            return DungeonFloorReference.TryCreate(level, floor.Seed, floor.RandomCallsCount, facts, out reference);
        }

        internal bool IsFloorCompleted(int level)
        {
            int index = level - 1;
            return index >= 0 && index < Floors.Count && Floors[index].IsCompleted;
        }

        internal bool IsStillCurrent()
        {
            return DungeonRegistryState.IsCurrent(save, registry, rows, GlobalSeed, SavedGlobalSeed, receipts);
        }
    }
}
