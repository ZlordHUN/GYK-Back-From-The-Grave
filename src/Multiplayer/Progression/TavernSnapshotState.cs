using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Detached current-wire tavern subtype tail; no authority is inferred here.</summary>
    internal sealed class TavernEngineSnapshot
    {
        internal const int MaximumEntries = 16;
        private readonly int[] points;
        private readonly long[] visitors;
        private readonly LockEntry[] locks;

        private struct LockEntry
        {
            internal int Number;
            internal long Owner;
        }

        private TavernEngineSnapshot(uint sequence, bool removed, int[] points, long[] visitors, LockEntry[] locks)
        {
            Sequence = sequence; TemporarilyRemoved = removed;
            this.points = points; this.visitors = visitors; this.locks = locks;
        }

        internal uint Sequence { get; }
        internal bool TemporarilyRemoved { get; }
        internal int PointCount => points.Length;
        internal int VisitorCount => visitors.Length;
        internal int LockCount => locks.Length;

        internal static bool EnsureRecordTypeCoverage() =>
            TavernSnapshotWireProtocolVocabulary.EnsureAllCoverage();

        internal static bool TryRead(BinaryReader reader, out TavernEngineSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureRecordTypeCoverage() || reader == null) return false;
            try
            {
                uint sequence = reader.ReadUInt32();
                byte removed = reader.ReadByte();
                if (removed > 1) return false;
                int pointCount = reader.ReadUInt16();
                if (pointCount > MaximumEntries) return false;
                var points = new int[pointCount];
                for (int i = 0; i < points.Length; i++) points[i] = reader.ReadInt32();
                int visitorCount = reader.ReadUInt16();
                if (visitorCount > MaximumEntries) return false;
                var visitors = new long[visitorCount];
                for (int i = 0; i < visitors.Length; i++) visitors[i] = reader.ReadInt64();
                int lockCount = reader.ReadUInt16();
                if (lockCount > MaximumEntries) return false;
                var locks = new LockEntry[lockCount];
                for (int i = 0; i < locks.Length; i++)
                    locks[i] = new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() };
                if (reader.BaseStream.ReadByte() != -1) return false;
                snapshot = new TavernEngineSnapshot(sequence, removed == 1, points, visitors, locks);
                return true;
            }
            catch (Exception) { return false; }
        }

        internal void Prepare(out List<int> preparedPoints, out List<long> preparedVisitors,
            out List<PlayersTavernEngine.GDPointLock> preparedLocks)
        {
            if (!EnsureRecordTypeCoverage())
            {
                preparedPoints = null;
                preparedVisitors = null;
                preparedLocks = null;
                return;
            }
            preparedPoints = new List<int>(points);
            preparedVisitors = new List<long>(visitors);
            preparedLocks = new List<PlayersTavernEngine.GDPointLock>(locks.Length);
            for (int i = 0; i < locks.Length; i++)
                preparedLocks.Add(new PlayersTavernEngine.GDPointLock { num = locks[i].Number, locker_unique_id = locks[i].Owner });
        }

        internal bool Matches(List<int> preparedPoints, List<long> preparedVisitors,
            List<PlayersTavernEngine.GDPointLock> preparedLocks)
        {
            if (!EnsureRecordTypeCoverage() || preparedPoints == null || preparedVisitors == null || preparedLocks == null ||
                preparedPoints.Count != points.Length || preparedVisitors.Count != visitors.Length || preparedLocks.Count != locks.Length) return false;
            for (int i = 0; i < points.Length; i++) if (preparedPoints[i] != points[i]) return false;
            for (int i = 0; i < visitors.Length; i++) if (preparedVisitors[i] != visitors[i]) return false;
            for (int i = 0; i < locks.Length; i++)
                if (preparedLocks[i] == null || preparedLocks[i].num != locks[i].Number || preparedLocks[i].locker_unique_id != locks[i].Owner) return false;
            return true;
        }
    }

    /// <summary>
    /// Hydrates only a detached native engine: live Init would reset the received
    /// removal flag and could overwrite a newer snapshot during native callbacks.
    /// </summary>
    internal static class TavernSnapshotApplication
    {
        private static readonly FieldInfo Points = Field(typeof(PlayersTavernEngine), "available_idle_points", typeof(List<int>));
        private static readonly FieldInfo VisitorIds = Field(typeof(PlayersTavernEngine), "visitors_unique_ids", typeof(List<long>));
        private static readonly FieldInfo Locker = Field(typeof(PlayersTavernEngine.GDPointLock), "_locker", typeof(WorldGameObject));

        private static int applyDepth;

        /// <summary>
        /// True while a snapshot apply runs between its first native read and its last publication. A late visitor arrival
        /// leaves the engine's visitor list alone then, since the apply proves that list unchanged (Original.Matches).
        /// </summary>
        internal static bool ApplyInFlight => applyDepth > 0;

        internal static bool TryApply(PlayersTavernEngine engine, TavernEngineSnapshot snapshot,
            Func<bool> isCurrent, out string error)
        {
            error = null;
            if (engine == null || snapshot == null || isCurrent == null)
            { error = "Missing tavern snapshot application target."; return false; }
            if (!TavernEngineSnapshot.EnsureRecordTypeCoverage())
            { error = "Tavern snapshot record coverage is unavailable."; return false; }
            applyDepth++;
            try
            {
                // Freeze the live objects AND their represented contents before
                // any host/session callback can change the application lifetime.
                var original = Original.Capture(engine);
                if (original == null)
                { error = "Native tavern state is unavailable, uninitialized, or exceeds the snapshot limit."; return false; }
                if (!isCurrent() || !original.Matches())
                { error = "Tavern snapshot target changed before preparation."; return false; }

                // Native Init's own receiver writes affect only the detached
                // engine. External callbacks may change live state; the frozen
                // original proof and caller lifetime must still match afterwards.
                var prepared = new Prepared(snapshot);
                if (!prepared.Initialize() || !isCurrent() || !original.Matches() || !prepared.Current())
                { error = "Tavern snapshot target changed during native initialization."; return false; }

                // This is a passive last-moment schema check, not another
                // session/authority traversal; preserve the established callback schedule.
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage())
                { error = "Tavern snapshot record coverage changed before publication."; return false; }

                // All allocations/native callbacks precede these exact field
                // publications. Do not call movement, events, or Init on live state.
                Points.SetValue(engine, prepared.PointsList);
                VisitorIds.SetValue(engine, prepared.VisitorList);
                engine.locks = prepared.LockList;
                engine.visitors = prepared.Cache;
                engine.visitors_temporarily_removed = snapshot.TemporarilyRemoved;
                return true;
            }
            catch (Exception ex)
            {
                error = "Could not prepare native tavern snapshot: " + ex.Message;
                return false;
            }
            finally { applyDepth--; }
        }

        // Internal so native-boundary tests can inspect the actual detached
        // proof without modifying or instrumenting the linked native class.
        internal sealed class Prepared
        {
            private readonly TavernEngineSnapshot snapshot;
            private readonly PlayersTavernEngine.GDPointLock[] lockRows;
            private WorldGameObject[] cachedVisitors;
            private bool attempted, initialized;
            internal readonly PlayersTavernEngine Engine;
            internal readonly List<int> PointsList;
            internal readonly List<long> VisitorList;
            internal readonly List<PlayersTavernEngine.GDPointLock> LockList;
            internal List<WorldGameObject> Cache { get; private set; }

            internal Prepared(TavernEngineSnapshot snapshot)
            {
                this.snapshot = snapshot;
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage() || snapshot == null)
                {
                    PointsList = null;
                    VisitorList = null;
                    LockList = null;
                    lockRows = Array.Empty<PlayersTavernEngine.GDPointLock>();
                    Engine = null;
                    return;
                }
                snapshot.Prepare(out PointsList, out VisitorList, out LockList);
                if (PointsList == null || VisitorList == null || LockList == null)
                {
                    lockRows = Array.Empty<PlayersTavernEngine.GDPointLock>();
                    Engine = null;
                    return;
                }
                lockRows = LockList.ToArray();
                Engine = new PlayersTavernEngine();
                Points.SetValue(Engine, PointsList);
                VisitorIds.SetValue(Engine, VisitorList);
                Engine.locks = LockList;
            }

            internal bool Initialize()
            {
                if (attempted || !TavernEngineSnapshot.EnsureRecordTypeCoverage() || Engine == null ||
                    !DlcWorkerRecordStateBoundary.TryValidateTavern(Engine, out _)) return false;
                attempted = true;
                Engine.Init();
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return false;
                Engine.visitors_temporarily_removed = snapshot.TemporarilyRemoved;
                Cache = Engine.visitors;
                if (Cache == null || Cache.Count > TavernEngineSnapshot.MaximumEntries) return false;
                cachedVisitors = Cache.ToArray();
                initialized = true;
                return Current();
            }

            internal bool Current()
            {
                if (!initialized || !TavernEngineSnapshot.EnsureRecordTypeCoverage() || Engine == null ||
                    !DlcWorkerRecordStateBoundary.TryValidateTavern(Engine, out _) || !ReferenceEquals(Points.GetValue(Engine), PointsList) ||
                    !ReferenceEquals(VisitorIds.GetValue(Engine), VisitorList) || !ReferenceEquals(Engine.locks, LockList) ||
                    !ReferenceEquals(Engine.visitors, Cache) || Engine.visitors_temporarily_removed != snapshot.TemporarilyRemoved ||
                    !snapshot.Matches(PointsList, VisitorList, LockList) || Cache.Count != cachedVisitors.Length) return false;
                for (int i = 0; i < lockRows.Length; i++)
                    if (!ReferenceEquals(LockList[i], lockRows[i]) || Locker.GetValue(lockRows[i]) != null) return false;
                for (int i = 0; i < cachedVisitors.Length; i++) if (!ReferenceEquals(Cache[i], cachedVisitors[i])) return false;
                return true;
            }
        }

        private sealed class Original
        {
            private PlayersTavernEngine engine;
            private List<int> pointList;
            private List<long> visitorList;
            private List<PlayersTavernEngine.GDPointLock> lockList;
            private List<WorldGameObject> cache;
            private int[] points, lockNumbers;
            private long[] visitors, lockOwners;
            private PlayersTavernEngine.GDPointLock[] locks;
            private WorldGameObject[] cachedVisitors, cachedLockers;
            private bool removed;

            internal static Original Capture(PlayersTavernEngine engine)
            {
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage() || Points == null || VisitorIds == null || Locker == null ||
                    !DlcWorkerRecordStateBoundary.TryValidateTavern(engine, out _)) return null;
                var value = new Original
                {
                    engine = engine,
                    pointList = Points.GetValue(engine) as List<int>,
                    visitorList = VisitorIds.GetValue(engine) as List<long>,
                    lockList = engine.locks,
                    cache = engine.visitors,
                    removed = engine.visitors_temporarily_removed
                };
                if (!Bounded(value.pointList) || !Bounded(value.visitorList) || !Bounded(value.lockList) || !Bounded(value.cache)) return null;
                value.points = value.pointList.ToArray();
                value.visitors = value.visitorList.ToArray();
                value.locks = value.lockList.ToArray();
                value.cachedVisitors = value.cache.ToArray();
                value.lockNumbers = new int[value.locks.Length];
                value.lockOwners = new long[value.locks.Length];
                value.cachedLockers = new WorldGameObject[value.locks.Length];
                for (int i = 0; i < value.locks.Length; i++)
                {
                    var row = value.locks[i];
                    if (row == null) continue;
                    value.lockNumbers[i] = row.num;
                    value.lockOwners[i] = row.locker_unique_id;
                    value.cachedLockers[i] = Locker.GetValue(row) as WorldGameObject;
                }
                return value.Matches() ? value : null;
            }

            internal bool Matches()
            {
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage() || !DlcWorkerRecordStateBoundary.TryValidateTavern(engine, out _) ||
                    !ReferenceEquals(Points.GetValue(engine), pointList) || !ReferenceEquals(VisitorIds.GetValue(engine), visitorList) ||
                    !ReferenceEquals(engine.locks, lockList) || !ReferenceEquals(engine.visitors, cache) ||
                    engine.visitors_temporarily_removed != removed || pointList.Count != points.Length ||
                    visitorList.Count != visitors.Length || lockList.Count != locks.Length || cache.Count != cachedVisitors.Length) return false;
                for (int i = 0; i < points.Length; i++) if (pointList[i] != points[i]) return false;
                for (int i = 0; i < visitors.Length; i++) if (visitorList[i] != visitors[i]) return false;
                for (int i = 0; i < cachedVisitors.Length; i++) if (!ReferenceEquals(cache[i], cachedVisitors[i])) return false;
                for (int i = 0; i < locks.Length; i++)
                {
                    var row = locks[i];
                    if (!ReferenceEquals(lockList[i], row)) return false;
                    if (row != null && (row.num != lockNumbers[i] || row.locker_unique_id != lockOwners[i] ||
                        !ReferenceEquals(Locker.GetValue(row), cachedLockers[i]))) return false;
                }
                return true;
            }

            private static bool Bounded<T>(List<T> list) => list != null && list.Count <= TavernEngineSnapshot.MaximumEntries;
        }

        private static FieldInfo Field(Type type, string name, Type expected)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field != null && field.FieldType == expected && !field.IsInitOnly ? field : null;
        }
    }
}
