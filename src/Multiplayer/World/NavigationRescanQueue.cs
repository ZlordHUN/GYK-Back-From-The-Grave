using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NavigationRescanAdmission
    {
        Accepted,
        InvalidBounds,
        RequestTooLarge,
        CapacityExceeded,
        RevisionExhausted
    }

    internal readonly struct NavigationRescanTile
    {
        public int TileX { get; }
        public int TileY { get; }
        public float MinZ { get; }
        public float MaxZ { get; }
        public ulong Version { get; }

        internal NavigationRescanTile(int tileX, int tileY, float minZ, float maxZ, ulong version)
        {
            TileX = tileX;
            TileY = tileY;
            MinZ = minZ;
            MaxZ = maxZ;
            Version = version;
        }
    }

    /// <summary>
    /// Detached immutable work snapshot. Peeking does not consume queue entries;
    /// only Commit can remove entries that still have the captured revision.
    /// </summary>
    internal sealed class NavigationRescanBatch
    {
        private readonly NavigationRescanTile[] tiles;
        internal object Generation { get; }
        public int Count => tiles.Length;
        public NavigationRescanTile this[int index] => tiles[index];

        internal NavigationRescanBatch(object generation, NavigationRescanTile[] source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            Generation = generation;
            tiles = (NavigationRescanTile[])source.Clone();
        }
    }

    /// <summary>
    /// Main-thread numeric FIFO for bounded navigation dirty regions. Separate XY
    /// tiles never expand into a large rectangle between distant players. Each
    /// accepted request assigns fresh revisions even when its Z extent is already
    /// covered, so dirt arriving during a native rescan cannot be acknowledged by
    /// an older batch. World/session ownership remains the caller's responsibility.
    /// </summary>
    internal sealed class NavigationRescanQueue
    {
        public const float TileSize = 384f;
        public const int MaxTiles = 2048;
        public const int MaxTilesPerRequest = 256;
        public const float CoordinateLimit = 96000000f;

        private readonly struct TileKey : IEquatable<TileKey>
        {
            internal readonly int X, Y;
            internal TileKey(int x, int y) { X = x; Y = y; }
            public bool Equals(TileKey other) => X == other.X && Y == other.Y;
            public override bool Equals(object obj) => obj is TileKey other && Equals(other);
            public override int GetHashCode() => unchecked((X * 397) ^ Y);
        }

        private sealed class Entry
        {
            internal TileKey Key;
            internal float MinZ, MaxZ;
            internal ulong Version, CreatedVersion, LastYieldedVersion;
            internal LinkedListNode<Entry> Node;
        }

        private readonly Dictionary<TileKey, Entry> entries = new Dictionary<TileKey, Entry>(MaxTiles);
        private readonly LinkedList<Entry> fifo = new LinkedList<Entry>();
        private object generation = new object();
        private ulong revision;

        public int Count => entries.Count;

        public NavigationRescanAdmission TryEnqueue(float minX, float maxX, float minY, float maxY,
            float minZ, float maxZ)
        {
            if (!ValidRange(minX, maxX) || !ValidRange(minY, maxY) || !ValidRange(minZ, maxZ))
                return NavigationRescanAdmission.InvalidBounds;

            // Promote before division: float division near a tile boundary could
            // round into the adjacent tile. Inclusive endpoints deliberately
            // retain point requests and the tile touched by an exact max edge.
            int firstX = (int)Math.Floor((double)minX / TileSize);
            int lastX = (int)Math.Floor((double)maxX / TileSize);
            int firstY = (int)Math.Floor((double)minY / TileSize);
            int lastY = (int)Math.Floor((double)maxY / TileSize);
            long touched = ((long)lastX - firstX + 1) * ((long)lastY - firstY + 1);
            if (touched > MaxTilesPerRequest) return NavigationRescanAdmission.RequestTooLarge;

            int missing = 0;
            for (int x = firstX; x <= lastX; x++)
                for (int y = firstY; y <= lastY; y++)
                    if (!entries.ContainsKey(new TileKey(x, y))) missing++;
            if (entries.Count > MaxTiles - missing) return NavigationRescanAdmission.CapacityExceeded;
            if (revision > ulong.MaxValue - (ulong)touched) return NavigationRescanAdmission.RevisionExhausted;

            // Every refusal above is read-only: no existing Z range, version or
            // FIFO position changes unless the entire request can be admitted.
            for (int x = firstX; x <= lastX; x++)
            {
                for (int y = firstY; y <= lastY; y++)
                {
                    var key = new TileKey(x, y);
                    ulong version = ++revision;
                    if (entries.TryGetValue(key, out Entry entry))
                    {
                        entry.MinZ = Math.Min(entry.MinZ, minZ);
                        entry.MaxZ = Math.Max(entry.MaxZ, maxZ);
                        entry.Version = version;
                    }
                    else
                    {
                        entry = new Entry
                        {
                            Key = key, MinZ = minZ, MaxZ = maxZ,
                            Version = version, CreatedVersion = version
                        };
                        entry.Node = fifo.AddLast(entry);
                        entries.Add(key, entry);
                    }
                }
            }
            return NavigationRescanAdmission.Accepted;
        }

        private static bool ValidRange(float min, float max) =>
            !float.IsNaN(min) && !float.IsNaN(max) &&
            !float.IsInfinity(min) && !float.IsInfinity(max) &&
            min >= -CoordinateLimit && max <= CoordinateLimit && min <= max;

        public bool TryPeek(out NavigationRescanBatch batch) => TryPeek(2, out batch);

        public bool TryPeek(int maximumTiles, out NavigationRescanBatch batch)
        {
            batch = null;
            if (maximumTiles < 1 || maximumTiles > 2 || fifo.Count == 0) return false;
            int count = Math.Min(maximumTiles, fifo.Count);
            var tiles = new NavigationRescanTile[count];
            LinkedListNode<Entry> node = fifo.First;
            for (int i = 0; i < count; i++)
            {
                Entry entry = node.Value;
                tiles[i] = new NavigationRescanTile(entry.Key.X, entry.Key.Y, entry.MinZ, entry.MaxZ, entry.Version);
                node = node.Next;
            }
            batch = new NavigationRescanBatch(generation, tiles);
            return true;
        }

        public void Commit(NavigationRescanBatch batch)
        {
            if (batch == null || !ReferenceEquals(batch.Generation, generation)) return;
            for (int i = 0; i < batch.Count; i++)
            {
                NavigationRescanTile tile = batch[i];
                var key = new TileKey(tile.TileX, tile.TileY);
                if (!entries.TryGetValue(key, out Entry entry)) continue;
                if (entry.Version == tile.Version)
                {
                    entries.Remove(key);
                    fifo.Remove(entry.Node);
                }
                else if (entry.CreatedVersion <= tile.Version && entry.LastYieldedVersion < tile.Version)
                {
                    // Reentrant dirty work survives the old rescan and yields to
                    // untouched FIFO entries. Repeating an old Commit must not
                    // repeatedly push it back, nor move a newly recreated tile.
                    entry.LastYieldedVersion = tile.Version;
                    fifo.Remove(entry.Node);
                    fifo.AddLast(entry.Node);
                }
            }
        }

        public void Clear()
        {
            entries.Clear();
            fifo.Clear();
            revision = 0;
            generation = new object();
        }
    }
}
