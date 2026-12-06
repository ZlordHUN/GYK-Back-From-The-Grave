using System;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Stable scene identity shared by native world records and wire entries.
    /// Runtime unique IDs remain a separate incarnation signal.
    /// </summary>
    internal readonly struct WorldObjectAssetIdentity : IEquatable<WorldObjectAssetIdentity>
    {
        internal readonly string ObjectId;
        internal readonly string CustomTag;
        internal readonly int XBits, YBits, ZBits;

        private WorldObjectAssetIdentity(string objectId, string customTag,
            int xBits, int yBits, int zBits)
        {
            ObjectId = objectId ?? string.Empty;
            CustomTag = customTag ?? string.Empty;
            XBits = xBits;
            YBits = yBits;
            ZBits = zBits;
        }

        internal static bool TryCreate(string objectId, string customTag, Vector3 position,
            out WorldObjectAssetIdentity identity)
        {
            identity = default(WorldObjectAssetIdentity);
            if (!Finite(position.x) || !Finite(position.y) || !Finite(position.z)) return false;
            identity = new WorldObjectAssetIdentity(objectId, customTag,
                Bits(position.x), Bits(position.y), Bits(position.z));
            return true;
        }

        internal static bool TryCreate(string objectId, string customTag,
            float x, float y, float z, out WorldObjectAssetIdentity identity) =>
            TryCreate(objectId, customTag, new Vector3(x, y, z), out identity);

        public bool Equals(WorldObjectAssetIdentity other) =>
            string.Equals(ObjectId, other.ObjectId, StringComparison.Ordinal) &&
            string.Equals(CustomTag, other.CustomTag, StringComparison.Ordinal) &&
            XBits == other.XBits && YBits == other.YBits && ZBits == other.ZBits;

        public override bool Equals(object other) =>
            other is WorldObjectAssetIdentity identity && Equals(identity);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.Ordinal.GetHashCode(ObjectId ?? string.Empty);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(CustomTag ?? string.Empty);
                hash = (hash * 397) ^ XBits;
                hash = (hash * 397) ^ YBits;
                return (hash * 397) ^ ZBits;
            }
        }

        public override string ToString() =>
            (ObjectId ?? string.Empty) + "|" + (CustomTag ?? string.Empty) + "|" +
            FloatFromBits(XBits).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" +
            FloatFromBits(YBits).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" +
            FloatFromBits(ZBits).ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        private static int Bits(float value) => BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
        private static float FloatFromBits(int value) => BitConverter.ToSingle(BitConverter.GetBytes(value), 0);
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
