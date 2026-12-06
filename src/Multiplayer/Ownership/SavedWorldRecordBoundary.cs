using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Native saved-drop/GD-point records, including nested Item backing fields.
    /// This admits structure; it does not grant producer or campaign authority.</summary>
    internal static class SavedWorldRecordBoundary
    {
        internal const int MaxRecords = 65536;
        private const int MaxText = 65536;
        private const int MaxItemNodes = 1048576;

        internal static bool CanUseNativeTypes(out string error)
        {
            return Shape(typeof(GameSave.SavedDropItem), typeof(GameSave.SavedDropItem),
                       StateFieldManifest.SavedDropItemPayloadId, out error) &&
                   Shape(typeof(GameSave.SavedGDPoint), typeof(GameSave.SavedGDPoint),
                       StateFieldManifest.SavedGDPointPayloadId, out error) &&
                   NativeItemStateBoundary.EnsureCoverage(ItemOwnershipContext.CampaignWorldState,
                       typeof(Item), typeof(GameRes), out error);
        }

        private static bool Shape(Type expected, Type actual, string payload, out string error)
        {
            error = "saved world record has new, missing, shadowed or retyped fields";
            if (!expected.IsAssignableFrom(actual) || !StateFieldRecordGuard.EnsureCoverage(payload, actual)) return false;
            var fields = new Dictionary<string, Type>(StringComparer.Ordinal);
            for (Type type = actual; type != null && type != typeof(object) && type != typeof(ValueType); type = type.BaseType)
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                             BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (fields.ContainsKey(field.Name)) return false;
                    if (field.IsDefined(typeof(NonSerializedAttribute), false) ||
                        (!field.IsPublic && !field.IsDefined(typeof(SerializeField), false))) return false;
                    fields.Add(field.Name, field.FieldType);
                }
            bool valid = expected == typeof(GameSave.SavedDropItem)
                ? fields.Count == 3 && Has(fields, "res", typeof(Item)) && Has(fields, "pos", typeof(Vector3)) &&
                  Has(fields, "zone_id", typeof(string))
                : fields.Count == 2 && Has(fields, "gd_tag", typeof(string)) && Has(fields, "enabled", typeof(bool));
            if (valid) error = string.Empty;
            return valid;
        }

        private static bool Has(Dictionary<string, Type> fields, string name, Type expected)
            => fields.TryGetValue(name, out Type actual) && actual == expected;

        internal static bool TryValidateDrops(IList<GameSave.SavedDropItem> drops, out string error)
        {
            if (!CanUseNativeTypes(out error)) return false;
            if (drops == null) return true; // Vanilla explicitly treats a missing legacy list as empty.
            if (drops.Count > MaxRecords) { error = "saved drop count exceeds its bound"; return false; }
            int nodes = 0;
            long text = 0;
            for (int i = 0; i < drops.Count; i++)
            {
                var drop = drops[i];
                if (!Finite(drop.pos.x) || !Finite(drop.pos.y) || !Finite(drop.pos.z) ||
                    (drop.zone_id?.Length ?? 0) > MaxText || (text += drop.zone_id?.Length ?? 0) > 64 * 1024 * 1024)
                { error = "saved drop contains invalid position or excessive text"; return false; }
                if (!NativeItemStateBoundary.TryValidateForInstall(drop.res, ItemOwnershipContext.CampaignWorldState, out error) ||
                    !NativeItemStateBoundary.TryClaim(drop.res, out ItemProducerClaim claim, out error)) return false;
                if ((nodes += claim.Nodes) > MaxItemNodes)
                { error = "saved drops exceed the aggregate item budget"; return false; }
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryValidatePoints(IList<GameSave.SavedGDPoint> points, out string error)
        {
            if (!CanUseNativeTypes(out error)) return false;
            if (points == null) return true; // PrepareAfterLoad supports pre-GD-point save formats.
            if (points.Count > MaxRecords) { error = "saved GD-point count exceeds its bound"; return false; }
            long text = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var point = points[i];
                if (point == null) { error = "saved GD-point record is absent"; return false; }
                if (!Shape(typeof(GameSave.SavedGDPoint), point.GetType(), StateFieldManifest.SavedGDPointPayloadId, out error)) return false;
                if ((point.gd_tag?.Length ?? 0) > MaxText || (text += point.gd_tag?.Length ?? 0) > 64 * 1024 * 1024)
                { error = "saved GD-point text exceeds its bound"; return false; }
            }
            error = string.Empty;
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
