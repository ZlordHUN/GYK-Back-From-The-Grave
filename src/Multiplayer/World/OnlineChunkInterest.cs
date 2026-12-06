using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Plain numeric chunk coordinates; never contains a Unity object or session reference.</summary>
    internal readonly struct ChunkInterestRegion
    {
        internal readonly int CenterX;
        internal readonly int CenterY;
        internal readonly int RadiusX;
        internal readonly int RadiusY;

        internal ChunkInterestRegion(int centerX, int centerY, int radiusX, int radiusY)
        {
            CenterX = centerX;
            CenterY = centerY;
            RadiusX = radiusX;
            RadiusY = radiusY;
        }
    }

    /// <summary>
    /// Immutable, bounded union of remote-player activation regions. Admission, lifetime and
    /// native activation ownership belong to the caller; geometry alone grants no authority.
    /// The native camera predicate stays outside this policy and is never narrowed by it.
    /// </summary>
    internal sealed class OnlineChunkInterestSnapshot
    {
        internal const int MaxRegions = 3;
        internal const int MaxRadius = 30;
        internal const int MaxChunkCoordinate = 1000000;
        private const float ChunkSize = 96f;

        internal static readonly OnlineChunkInterestSnapshot Empty =
            new OnlineChunkInterestSnapshot(new ChunkInterestRegion[0]);

        private readonly ChunkInterestRegion[] regions;

        private OnlineChunkInterestSnapshot(ChunkInterestRegion[] ownedRegions)
        {
            regions = ownedRegions;
        }

        internal int Count => regions.Length;

        internal static bool TryCreate(ChunkInterestRegion[] requestedRegions,
            out OnlineChunkInterestSnapshot snapshot)
        {
            snapshot = null;
            if (requestedRegions == null || requestedRegions.Length > MaxRegions)
                return false;

            for (int i = 0; i < requestedRegions.Length; i++)
            {
                ChunkInterestRegion region = requestedRegions[i];
                if (!ValidCoordinate(region.CenterX) || !ValidCoordinate(region.CenterY) ||
                    region.RadiusX < 1 || region.RadiusX > MaxRadius ||
                    region.RadiusY < 1 || region.RadiusY > MaxRadius)
                    return false;
            }

            // Duplicate centers are harmless union members. Keep the original per-region radii;
            // merging them could activate corner areas that belong to neither input rectangle.
            snapshot = requestedRegions.Length == 0 ? Empty :
                new OnlineChunkInterestSnapshot((ChunkInterestRegion[])requestedRegions.Clone());
            return true;
        }

        internal static bool TryRegion(float x, float y, int radiusX, int radiusY,
            out ChunkInterestRegion region)
        {
            region = default(ChunkInterestRegion);
            if (!Finite(x) || !Finite(y) || radiusX < 1 || radiusY < 1)
                return false;

            // Native ChunkManager divides in float before Mathf.RoundToInt (ties to even).
            // Validate the rounded double before casting; unchecked float-to-int overflow
            // would otherwise manufacture an unrelated activation center.
            double chunkX = Math.Round((double)(x / ChunkSize), MidpointRounding.ToEven);
            double chunkY = Math.Round((double)(y / ChunkSize), MidpointRounding.ToEven);
            if (chunkX < -MaxChunkCoordinate || chunkX > MaxChunkCoordinate ||
                chunkY < -MaxChunkCoordinate || chunkY > MaxChunkCoordinate)
                return false;

            region = new ChunkInterestRegion((int)chunkX, (int)chunkY,
                Math.Min(radiusX, MaxRadius), Math.Min(radiusY, MaxRadius));
            return true;
        }

        internal bool Contains(int minX, int maxX, int minY, int maxY)
        {
            if (minX > maxX || minY > maxY)
                return false;

            for (int i = 0; i < regions.Length; i++)
            {
                ChunkInterestRegion region = regions[i];
                // Native visibility uses strict overlap, not inclusive edge contact. Widen
                // subtraction first so extreme object bounds cannot wrap across the world.
                if ((long)maxX - region.CenterX > -(long)region.RadiusX &&
                    (long)minX - region.CenterX < region.RadiusX &&
                    (long)maxY - region.CenterY > -(long)region.RadiusY &&
                    (long)minY - region.CenterY < region.RadiusY)
                    return true;
            }
            return false;
        }

        private static bool ValidCoordinate(int coordinate) =>
            coordinate >= -MaxChunkCoordinate && coordinate <= MaxChunkCoordinate;

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
