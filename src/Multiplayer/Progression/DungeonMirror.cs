using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for a mirrored floor (decision 97, slice d-floor2b3): who is an occupant, the
    // native mob gate, the mirror plan that turns the holder's latest snapshot into spawn, update
    // and remove operations by mob slot key, the smooth step between snapshots, and the order in
    // which a new holder converts its mirrors. No game, Unity or Steam types live here. The glue is
    // in DungeonMirrorSync.cs, and the Harmony hooks are in DungeonMirrorPatches.cs.

    /// <summary>What this machine is on one floor. None: not on it, single-player, or offline.</summary>
    internal enum DungeonFloorRole : byte
    {
        None = 0,
        Holder = 1,
        Occupant = 2
    }

    /// <summary>
    /// The occupant rule. A machine is an occupant of a floor when it is in a session, stands on the
    /// floor, and the ledger names another machine as that floor's holder. The holder itself is not an
    /// occupant, and nothing else is.
    /// </summary>
    internal static class DungeonMirrorRole
    {
        internal static DungeonFloorRole Decide(bool inSession, bool localOnFloor, bool hasHolder, ulong holder, ulong local)
        {
            if (!inSession || !localOnFloor || local == 0 || !hasHolder || holder == 0) return DungeonFloorRole.None;
            return holder == local ? DungeonFloorRole.Holder : DungeonFloorRole.Occupant;
        }
    }

    /// <summary>The native mob gate. An occupant creates no native mob on a spawner that belongs to its floor.</summary>
    internal static class DungeonMirrorGate
    {
        internal static bool SkipsNativeMobs(DungeonFloorRole role, bool spawnerOnFloor) =>
            role == DungeonFloorRole.Occupant && spawnerOnFloor;
    }

    /// <summary>One mirror mob this machine holds: its slot key, its species, its quantized target, and its hit points.</summary>
    internal sealed class DungeonMirrorMob
    {
        internal DungeonMirrorMob(DungeonFloorObjectKey key, string objId, int x, int y, float hp)
        {
            Key = key; ObjId = objId; X = x; Y = y; Hp = hp;
        }

        internal DungeonFloorObjectKey Key { get; }
        internal string ObjId { get; }
        internal int X { get; }
        internal int Y { get; }
        internal float Hp { get; }
    }

    internal enum DungeonMirrorOpKind : byte
    {
        Spawn = 1,
        Update = 2,
        Remove = 3
    }

    /// <summary>One operation on the mirror set, by slot key. A spawn carries the species and the state to create.</summary>
    internal sealed class DungeonMirrorOp
    {
        internal DungeonMirrorOp(DungeonMirrorOpKind kind, DungeonFloorObjectKey key, string objId, int x, int y, float hp)
        {
            Kind = kind; Key = key; ObjId = objId; X = x; Y = y; Hp = hp;
        }

        internal DungeonMirrorOpKind Kind { get; }
        internal DungeonFloorObjectKey Key { get; }
        internal string ObjId { get; }
        internal int X { get; }
        internal int Y { get; }
        internal float Hp { get; }
    }

    /// <summary>
    /// The mirror plan. Given the occupant's latest snapshot for its floor and the mirrors it already
    /// holds, it names the operations that make the mirrors match the snapshot. A mob that is alive in
    /// the snapshot is spawned when missing, updated when its species, position or hit points differ,
    /// and removed and spawned again when its species changed. A mob that is dead in the snapshot, or
    /// missing from it, is removed. Applying the plan and planning again gives no operations.
    /// </summary>
    internal static class DungeonMirrorPlan
    {
        /// <summary>A key a mirror may hold: a mob slot on a valid floor, with the slot in range.</summary>
        internal static bool IsSlotKey(DungeonFloorObjectKey key) =>
            key.Kind == DungeonFloorObjectKey.MobSlotKind && DungeonFloorReference.IsLevelValid(key.Level) &&
            key.Third >= 0 && key.Third <= DungeonFloorKeys.MaxSlot;

        /// <summary>A spawn is refused without its slot key, a species, or finite state. Nothing else is created.</summary>
        internal static bool TrySpawnOp(DungeonFloorObjectKey key, string objId, int x, int y, float hp, out DungeonMirrorOp op)
        {
            op = null;
            if (!IsSlotKey(key) || string.IsNullOrEmpty(objId) || float.IsNaN(hp) || float.IsInfinity(hp) || hp < 0f) return false;
            op = new DungeonMirrorOp(DungeonMirrorOpKind.Spawn, key, objId, x, y, hp);
            return true;
        }

        internal static bool TryBuild(int level, DungeonFloorLiveSnapshot snapshot, IList<DungeonMirrorMob> current,
            out List<DungeonMirrorOp> ops)
        {
            ops = null;
            if (snapshot == null || current == null || snapshot.Level != level || !DungeonFloorReference.IsLevelValid(level)) return false;

            var have = new Dictionary<DungeonFloorObjectKey, DungeonMirrorMob>();
            for (int i = 0; i < current.Count; i++)
            {
                DungeonMirrorMob mirror = current[i];
                if (mirror == null || !IsSlotKey(mirror.Key) || mirror.Key.Level != level || have.ContainsKey(mirror.Key)) return false;
                have.Add(mirror.Key, mirror);
            }

            var wanted = new HashSet<DungeonFloorObjectKey>();
            var result = new List<DungeonMirrorOp>();
            for (int i = 0; i < snapshot.MobCount; i++)
            {
                DungeonLiveMob mob = snapshot.GetMob(i);
                DungeonFloorObjectKey spawner, key;
                if (mob == null || !DungeonFloorKeys.TrySpawner(level, mob.SpawnerX, mob.SpawnerY, out spawner) ||
                    !DungeonFloorKeys.TryMobSlot(spawner, mob.Slot, out key)) return false;
                wanted.Add(key);
                DungeonMirrorMob before;
                bool exists = have.TryGetValue(key, out before);
                if (!mob.Alive)
                {
                    if (exists) result.Add(new DungeonMirrorOp(DungeonMirrorOpKind.Remove, key, null, 0, 0, 0f));
                    continue;
                }
                if (!exists)
                {
                    DungeonMirrorOp spawn;
                    if (!TrySpawnOp(key, mob.ObjId, mob.X, mob.Y, mob.Hp, out spawn)) return false;
                    result.Add(spawn);
                    continue;
                }
                if (before.ObjId != mob.ObjId)
                {
                    DungeonMirrorOp spawn;
                    if (!TrySpawnOp(key, mob.ObjId, mob.X, mob.Y, mob.Hp, out spawn)) return false;
                    result.Add(new DungeonMirrorOp(DungeonMirrorOpKind.Remove, key, null, 0, 0, 0f));
                    result.Add(spawn);
                    continue;
                }
                if (before.X != mob.X || before.Y != mob.Y || before.Hp != mob.Hp)
                    result.Add(new DungeonMirrorOp(DungeonMirrorOpKind.Update, key, mob.ObjId, mob.X, mob.Y, mob.Hp));
            }
            for (int i = 0; i < current.Count; i++)
            {
                if (!wanted.Contains(current[i].Key))
                    result.Add(new DungeonMirrorOp(DungeonMirrorOpKind.Remove, current[i].Key, null, 0, 0, 0f));
            }
            ops = result;
            return true;
        }
    }

    /// <summary>
    /// The smooth move between snapshots. A mirror's shown position moves toward its latest target by at
    /// most a fixed step, and never past the target.
    /// </summary>
    internal static class DungeonMirrorMotion
    {
        internal static float Step(float from, float target, float maxStep)
        {
            if (float.IsNaN(from) || float.IsNaN(target) || float.IsInfinity(from) || float.IsInfinity(target)) return target;
            if (float.IsNaN(maxStep) || maxStep <= 0f) return from == target ? target : from;
            float delta = target - from;
            if (Math.Abs(delta) <= maxStep) return target;
            return delta > 0f ? from + maxStep : from - maxStep;
        }
    }

    /// <summary>
    /// The handoff order. A machine that becomes the holder converts each mirror once, in slot order
    /// per spawner, so each spawner's list gets its mobs at the slot indices the holder's own
    /// snapshots name. A mirror with no hit points left is not converted.
    /// </summary>
    internal static class DungeonMirrorTakeover
    {
        /// <summary>
        /// Links one converted mirror to its spawner at its slot key. The slot is recorded in the slot book
        /// and must be free there and within the bound. A gap in the slots is not a reason to refuse: the
        /// slot is kept as the holder named it. The caller appends the mob to the spawner's list after this.
        /// </summary>
        internal static bool TryLink(DungeonSlotBook book, object spawner, IList<object> listed, object mob, int slot, int maxSlot)
        {
            if (book == null) return false;
            return book.TryRecord(spawner, listed, mob, slot, maxSlot);
        }

        internal static bool TryOrder(int level, IList<DungeonMirrorMob> mirrors, out List<DungeonMirrorMob> ordered)
        {
            ordered = null;
            if (mirrors == null) return false;
            var seen = new HashSet<DungeonFloorObjectKey>();
            var alive = new List<DungeonMirrorMob>();
            for (int i = 0; i < mirrors.Count; i++)
            {
                DungeonMirrorMob mirror = mirrors[i];
                if (mirror == null || !DungeonMirrorPlan.IsSlotKey(mirror.Key) || mirror.Key.Level != level ||
                    !seen.Add(mirror.Key)) return false;
                if (mirror.Hp > 0f) alive.Add(mirror);
            }
            alive.Sort((a, b) =>
            {
                int c = a.Key.First.CompareTo(b.Key.First);
                if (c != 0) return c;
                c = a.Key.Second.CompareTo(b.Key.Second);
                return c != 0 ? c : a.Key.Third.CompareTo(b.Key.Third);
            });
            ordered = alive;
            return true;
        }
    }
}
