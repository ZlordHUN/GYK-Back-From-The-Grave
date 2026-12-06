using System.Collections.Generic;
using DungeonGenerator;
using GraveyardKeeperCoop.Network;
using NodeCanvas.BehaviourTrees;
using NodeCanvas.Framework;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Game half of the mirrored floor (decision 97, slice d-floor2b3). An occupant of a floor
    // creates no native mob there. It creates a mirror for each live mob of the holder's latest
    // snapshot, with its species, its hit points and its AI off. A machine that becomes the holder
    // converts its mirrors into live mobs. Rules: DungeonMirror.cs. Nothing here saves, loads or
    // changes the floor, its tiles, its spawners, its stairs or its doors.
    internal static class DungeonMirrorSync
    {
        // The shown position of a mirror closes at most this many units per second on its latest target.
        private const float MoveUnitsPerSecond = 12f;

        private sealed class MirrorBody
        {
            internal WorldGameObject Wgo;
            internal int TargetX;
            internal int TargetY;
            internal float X;
            internal float Y;
        }

        private static readonly Dictionary<DungeonFloorObjectKey, MirrorBody> Mirrors = new Dictionary<DungeonFloorObjectKey, MirrorBody>();
        private static int mirrorLevel;

        // True only while the holder's snapshot writes a mirror. A native write to a mirror is otherwise a
        // hit claim, never a change (decision 101, d-floor2b5).
        private static bool writing;

        internal static bool IsMirror(WorldGameObject wgo) => DungeonMirrorMarks.IsMirror(wgo);

        /// <summary>
        /// True when this machine is the holder of the loaded floor and wgo is one of its native mobs. The
        /// holder judges hits on those itself (d-floor2b5), so the shared-hit window stays closed for them.
        /// </summary>
        internal static bool HoldsFloorMob(WorldGameObject wgo)
        {
            int level;
            if (wgo == null || IsMirror(wgo) ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                floor.spawned_mobs == null ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out level) || DungeonEntrySync.Instance == null)
                return false;
            if (!DungeonEntrySync.Instance.TryGetFloorRole(level, out DungeonFloorRole role, out _) ||
                role != DungeonFloorRole.Holder)
                return false;
            return floor.spawned_mobs.Contains(wgo);
        }

        /// <summary>
        /// The holder's native mob at a floor key (spawner coordinates and slot), alive, or null. The slot is the
        /// slot book's index for the mob, so a native death does not shift the others.
        /// </summary>
        internal static WorldGameObject FindHeldFloorMob(int level, int spawnerX, int spawnerY, int slot)
        {
            int loaded;
            if (!DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out loaded) || loaded != level)
                return null;
            MobSpawner spawner = FindSpawner(floor, spawnerX, spawnerY);
            if (spawner == null || spawner.spawned_mobs == null)
                return null;
            foreach (WorldGameObject mob in spawner.spawned_mobs)
            {
                if (mob == null || mob.is_dead || IsMirror(mob)) continue;
                if (DungeonSlotBook.Shared.TryGet(spawner, mob, out int known) && known == slot) return mob;
            }
            return null;
        }

        /// <summary>
        /// The floor key (spawner coordinates and slot) of a native mob this machine holds on the loaded floor, found
        /// from the spawner that lists it. The key must map back to the same mob through <see cref="FindHeldFloorMob"/>,
        /// so a mob this machine cannot name in the holder's floor is refused.
        /// </summary>
        internal static bool TryFloorMobAddress(WorldGameObject wgo, int level, out int spawnerX, out int spawnerY, out int slot)
        {
            spawnerX = 0;
            spawnerY = 0;
            slot = 0;
            if (wgo == null || IsMirror(wgo) ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                floor.spawned_mobs == null)
                return false;
            foreach (MobSpawner spawner in floor.GetComponentsInChildren<MobSpawner>(true))
            {
                if (spawner.spawned_mobs == null || !spawner.spawned_mobs.Contains(wgo)) continue;
                if (!DungeonSlotBook.Shared.TryGet(spawner, wgo, out int known)) return false;
                IntVector2 at = new IntVector2(spawner.transform.position);
                if (!ReferenceEquals(FindHeldFloorMob(level, at.x, at.y, known), wgo)) return false;
                spawnerX = at.x;
                spawnerY = at.y;
                slot = known;
                return true;
            }
            return false;
        }

        // The key of a mirror this machine holds, if it is one.
        private static bool TryKeyOf(WorldGameObject wgo, out DungeonFloorObjectKey key)
        {
            foreach (KeyValuePair<DungeonFloorObjectKey, MirrorBody> pair in Mirrors)
            {
                if (ReferenceEquals(pair.Value.Wgo, wgo))
                {
                    key = pair.Key;
                    return true;
                }
            }
            key = default(DungeonFloorObjectKey);
            return false;
        }

        /// <summary>
        /// The native hit-point write of a mirror. The mirror keeps its hit points, whatever the write asks for. A
        /// lowering write from a native hit is sent as a claim to the holder, unless it came from remote state.
        /// </summary>
        internal static void TakeMirrorHpWrite(WorldGameObject mirror, ref float value, bool fromRemoteState)
        {
            if (mirror == null || writing) return;
            float current = mirror.hp;
            DungeonFloorObjectKey key;
            float claim;
            float maximumHp = 0f;
            try
            {
                maximumHp = mirror.obj_def?.hp?.EvaluateFloat(mirror, null) ?? 0f;
            }
            catch
            {
                // No well-defined maximum means no native floor-hit claim can be sent.
            }
            if (!fromRemoteState && DungeonFloorHitClaim.TryClaim(current, value, maximumHp, out claim) &&
                TryKeyOf(mirror, out key))
            {
                CombatSync.Instance?.SendFloorHitIntent(key.Level, key.First, key.Second, key.Third, mirror.obj_id, claim);
            }
            value = current;
        }

        // The native gate for one spawner call. The role comes from the session and the ledger.
        internal static bool SuppressNativeMobs(MobSpawner spawner, int level, bool spawnerOnFloor)
        {
            DungeonFloorRole role;
            ulong holder;
            if (!DungeonEntrySync.Instance.TryGetFloorRole(level, out role, out holder)) role = DungeonFloorRole.None;
            return DungeonMirrorGate.SkipsNativeMobs(role, spawnerOnFloor && spawner != null);
        }

        // The native gate for a spawner call that names no level (story spawners). Only a spawner under the
        // loaded floor is gated, and only at that floor's level.
        internal static bool SuppressStoryMobs(MobSpawner spawner)
        {
            int level;
            if (spawner == null ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor) ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out level)) return false;
            if (!spawner.transform.IsChildOf(floor.transform)) return false;
            return SuppressNativeMobs(spawner, level, true);
        }

        // Once per frame, from DungeonEntrySync. An occupant keeps its mirrors matched to the holder's latest
        // snapshot. A new holder converts them. Any other state drops them.
        internal static void Tick(DungeonEntrySync entry, float deltaTime)
        {
            int level;
            bool loaded = DungeonFloorLiveSync.TryLoadedFloorLevel(out level);
            DungeonFloorRole role = DungeonFloorRole.None;
            ulong holder = 0;
            if (loaded) entry.TryGetFloorRole(level, out role, out holder);
            DungeonFloorRootAccess.TryGetCurrentRoot(out _, out TextureDrawer floor);
            if (Mirrors.Count > 0 && (!loaded || level != mirrorLevel || role == DungeonFloorRole.None))
            {
                DropAll();
            }
            else if (Mirrors.Count > 0 && role == DungeonFloorRole.Holder && floor != null)
            {
                TakeOver(floor, level);
            }
            if (role != DungeonFloorRole.Occupant || floor == null) return;

            RemoveNativeMobs(floor);
            DungeonFloorLiveSnapshot snapshot;
            ulong latestHolder;
            if (entry.TryGetLiveSnapshot(level, out latestHolder, out snapshot) && latestHolder == holder)
            {
                List<DungeonMirrorOp> ops;
                if (DungeonMirrorPlan.TryBuild(level, snapshot, CurrentMirrors(), out ops))
                {
                    mirrorLevel = level;
                    writing = true;
                    try
                    {
                        foreach (DungeonMirrorOp op in ops) Apply(floor, op, snapshot, holder);
                    }
                    finally
                    {
                        writing = false;
                    }
                }
            }
            Move(deltaTime);
        }

        private static List<DungeonMirrorMob> CurrentMirrors()
        {
            var list = new List<DungeonMirrorMob>();
            foreach (KeyValuePair<DungeonFloorObjectKey, MirrorBody> pair in Mirrors)
                list.Add(new DungeonMirrorMob(pair.Key, pair.Value.Wgo == null ? null : pair.Value.Wgo.obj_id,
                    pair.Value.TargetX, pair.Value.TargetY, pair.Value.Wgo == null ? 0f : pair.Value.Wgo.hp));
            return list;
        }

        private static bool IsCurrentOccupantSnapshot(
            TextureDrawer floor,
            DungeonFloorObjectKey key,
            DungeonFloorLiveSnapshot snapshot,
            ulong holder)
        {
            MainGame game = MainGame.me;
            if (game == null || floor == null ||
                !DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer currentFloor) ||
                !ReferenceEquals(currentFloor, floor) ||
                snapshot == null || key.Level != snapshot.Level || key.Level != mirrorLevel ||
                !DungeonMirrorPlan.IsSlotKey(key))
                return false;

            int loadedLevel;
            if (!DungeonFloorLiveSync.TryLoadedFloorLevel(out loadedLevel) || loadedLevel != key.Level)
                return false;
            DungeonEntrySync entry = DungeonEntrySync.Instance;
            if (entry == null ||
                !entry.TryGetFloorRole(loadedLevel, out DungeonFloorRole role, out ulong currentHolder) ||
                role != DungeonFloorRole.Occupant || currentHolder != holder)
                return false;
            return entry.TryGetLiveSnapshot(
                    loadedLevel,
                    out ulong snapshotHolder,
                    out DungeonFloorLiveSnapshot currentSnapshot) &&
                snapshotHolder == holder && ReferenceEquals(snapshot, currentSnapshot);
        }

        private static void Apply(
            TextureDrawer floor,
            DungeonMirrorOp op,
            DungeonFloorLiveSnapshot snapshot,
            ulong holder)
        {
            if (op == null || !IsCurrentOccupantSnapshot(floor, op.Key, snapshot, holder))
                return;
            switch (op.Kind)
            {
                case DungeonMirrorOpKind.Spawn:
                    Spawn(floor, op);
                    break;
                case DungeonMirrorOpKind.Update:
                    MirrorBody body;
                    if (!Mirrors.TryGetValue(op.Key, out body) || body.Wgo == null) break;
                    body.TargetX = op.X;
                    body.TargetY = op.Y;
                    if (body.Wgo.hp != op.Hp) body.Wgo.hp = op.Hp;
                    break;
                case DungeonMirrorOpKind.Remove:
                    Remove(op.Key);
                    break;
            }
        }

        // Creates one mirror at the snapshot's place, with its species and hit points. Its AI is off before it
        // is kept, and a mob whose AI cannot be turned off is destroyed rather than kept.
        private static void Spawn(TextureDrawer floor, DungeonMirrorOp op)
        {
            // A spawn without its slot key, species or finite state is refused before anything is created.
            DungeonMirrorOp checkedOp;
            if (!DungeonMirrorPlan.TrySpawnOp(op.Key, op.ObjId, op.X, op.Y, op.Hp, out checkedOp) || checkedOp == null) return;
            MobSpawner spawner = FindSpawner(floor, op.Key.First, op.Key.Second);
            if (spawner == null || Mirrors.ContainsKey(op.Key)) return;
            WorldGameObject wgo = WorldMap.SpawnWGO(spawner.transform.parent, op.ObjId, null);
            if (wgo == null) return;
            DungeonMirrorMarks.Mark(wgo);
            wgo.transform.localPosition = new Vector2(op.X, op.Y);
            if (!SetBrain(wgo, false))
            {
                DungeonMirrorMarks.Unmark(wgo);
                wgo.DestroyMe();
                return;
            }
            wgo.hp = op.Hp;
            Mirrors[op.Key] = new MirrorBody { Wgo = wgo, TargetX = op.X, TargetY = op.Y, X = op.X, Y = op.Y };
        }

        private static void Remove(DungeonFloorObjectKey key)
        {
            MirrorBody body;
            if (!Mirrors.TryGetValue(key, out body)) return;
            Mirrors.Remove(key);
            if (body.Wgo != null)
            {
                DungeonMirrorMarks.Unmark(body.Wgo);
                body.Wgo.DestroyMe();
            }
        }

        // The holder's takeover: each mirror becomes a live mob, linked to its spawner at its slot, with AI on and
        // the craft its spawn would have started. A mirror that cannot be linked is removed.
        private static void TakeOver(TextureDrawer floor, int level)
        {
            var ordered = new List<DungeonMirrorMob>();
            List<DungeonMirrorMob> sorted;
            foreach (KeyValuePair<DungeonFloorObjectKey, MirrorBody> pair in Mirrors)
                ordered.Add(new DungeonMirrorMob(pair.Key, pair.Value.Wgo == null ? null : pair.Value.Wgo.obj_id,
                    pair.Value.TargetX, pair.Value.TargetY, pair.Value.Wgo == null ? 0f : pair.Value.Wgo.hp));
            if (!DungeonMirrorTakeover.TryOrder(level, ordered, out sorted))
            {
                DropAll();
                return;
            }
            foreach (DungeonMirrorMob mob in sorted)
            {
                MirrorBody body = Mirrors[mob.Key];
                WorldGameObject wgo = body.Wgo;
                MobSpawner spawner = FindSpawner(floor, mob.Key.First, mob.Key.Second);
                if (wgo == null || spawner == null || spawner.spawned_mobs == null || wgo.components == null ||
                    wgo.components.character == null)
                {
                    Remove(mob.Key);
                    continue;
                }
                // The link is by slot key, recorded in the slot book. A gap in the slots does not drop the mob.
                var listed = new List<object>();
                foreach (WorldGameObject linked in spawner.spawned_mobs) listed.Add(linked);
                if (!DungeonMirrorTakeover.TryLink(DungeonSlotBook.Shared, spawner, listed, wgo, mob.Key.Third, DungeonFloorKeys.MaxSlot))
                {
                    Remove(mob.Key);
                    continue;
                }
                DungeonMirrorMarks.Unmark(wgo);
                wgo.transform.localPosition = new Vector2(body.TargetX, body.TargetY);
                wgo.components.character.spawner_coords = spawner.transform.localPosition;
                wgo.components.character.spawner = spawner;
                spawner.spawned_mobs.Add(wgo);
                if (floor.spawned_mobs != null) floor.spawned_mobs.Add(wgo);
                SetBrain(wgo, true);
                string craft = CraftFor(spawner, level, wgo.obj_id);
                if (!string.IsNullOrEmpty(craft)) GJTimer.AddTimer(0.01f, delegate { wgo.TryStartCraft(craft); });
            }
            Mirrors.Clear();
            mirrorLevel = 0;
        }

        // Ends the mirror set: every mirror leaves the floor.
        private static void DropAll()
        {
            var keys = new List<DungeonFloorObjectKey>(Mirrors.Keys);
            foreach (DungeonFloorObjectKey key in keys) Remove(key);
            Mirrors.Clear();
            mirrorLevel = 0;
        }

        // An occupant creates no native mob on its floor. A native mob that slipped in before the gate is removed here.
        private static void RemoveNativeMobs(TextureDrawer floor)
        {
            if (floor.spawned_mobs == null) return;
            var native = new List<WorldGameObject>();
            foreach (WorldGameObject mob in floor.spawned_mobs)
                if (mob != null && !IsMirror(mob)) native.Add(mob);
            foreach (WorldGameObject mob in native) mob.DestroyMe();
            floor.spawned_mobs.RemoveAll(mob => mob == null || native.Contains(mob));
        }

        // The spawner whose coordinates match a key (the same quantization as DungeonFloorLiveSync).
        private static MobSpawner FindSpawner(TextureDrawer floor, int x, int y)
        {
            foreach (MobSpawner spawner in floor.GetComponentsInChildren<MobSpawner>(true))
            {
                IntVector2 at = new IntVector2(spawner.transform.position);
                if (at.x == x && at.y == y) return spawner;
            }
            return null;
        }

        // Native AI control: the same BehaviourTreeOwner that WorldGameObject disables on death (WorldGameObject.cs, DoPreZeroHPActivity).
        private static bool SetBrain(WorldGameObject wgo, bool on)
        {
            BehaviourTreeOwner brain = wgo.wop == null ? null : wgo.wop.GetComponent<BehaviourTreeOwner>();
            if (brain == null) return false;
            brain.enabled = on;
            return true;
        }

        // The craft a spawn starts for this species, from the spawner's definition at the floor's level (MobSpawner.cs, SpawnMob).
        private static string CraftFor(MobSpawner spawner, int level, string objId)
        {
            SpawnerDefinition definition = null;
            int step = 0;
            while (level - step >= 1)
            {
                definition = GameBalance.me.GetDataOrNull<SpawnerDefinition>(spawner.spawner_id + "_" + (level - step).ToString());
                step++;
                if (definition != null) break;
            }
            if (definition == null || definition.mobs == null) return null;
            foreach (SpawnerDefinition.MobDefinition mob in definition.mobs)
                if (mob != null && mob.mob_name == objId) return mob.craft_name;
            return null;
        }

        // Moves each mirror toward its latest target, never past it.
        private static void Move(float deltaTime)
        {
            float step = MoveUnitsPerSecond * (deltaTime > 0f ? deltaTime : 0f);
            foreach (KeyValuePair<DungeonFloorObjectKey, MirrorBody> pair in Mirrors)
            {
                MirrorBody body = pair.Value;
                if (body.Wgo == null) continue;
                body.X = DungeonMirrorMotion.Step(body.X, body.TargetX, step);
                body.Y = DungeonMirrorMotion.Step(body.Y, body.TargetY, step);
                body.Wgo.transform.localPosition = new Vector2(body.X, body.Y);
            }
        }
    }
}
