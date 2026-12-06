using System;
using System.Collections.Generic;
using System.Reflection;
using DungeonGenerator;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    // Independent native member/type vocabulary. Reflection is only the thing
    // being checked, never the source of implicitly accepted fields.
    internal static class CampaignMapStateSchema
    {
        private static readonly Dictionary<Type, Dictionary<string, Type>> Shapes =
            new Dictionary<Type, Dictionary<string, Type>>
            {
                [typeof(SerializableGameMap)] = new Dictionary<string, Type>
                {
                    ["_wgos"] = typeof(List<SerializableWGO>),
                    ["_spawners"] = typeof(List<MobSpawner.SerializableSpawner>),
                    ["_tech_drops"] = typeof(List<SerializedTechPointDrop>)
                },
                [typeof(MobSpawner.SerializableSpawner)] = new Dictionary<string, Type>
                {
                    ["unique_id"] = typeof(long), ["custom_tag"] = typeof(string),
                    ["spawner_id"] = typeof(string), ["chance_to_spawn"] = typeof(float),
                    ["mobs"] = typeof(List<long>), ["coords"] = typeof(IntVector2)
                },
                [typeof(SerializedTechPointDrop)] = new Dictionary<string, Type>
                { ["pos"] = typeof(Vector2), ["type"] = typeof(TechPointsSpawner.Type) },
                [typeof(IntVector2)] = new Dictionary<string, Type>
                { ["x"] = typeof(int), ["y"] = typeof(int) }
            };
        private static readonly Dictionary<Type, string> Payloads = new Dictionary<Type, string>
        {
            [typeof(SerializableGameMap)] = StateFieldManifest.CampaignMapPayloadId,
            [typeof(MobSpawner.SerializableSpawner)] = StateFieldManifest.CampaignMapSpawnerPayloadId,
            [typeof(SerializedTechPointDrop)] = StateFieldManifest.CampaignMapTechDropPayloadId,
            [typeof(IntVector2)] = StateFieldManifest.CampaignMapCoordinatesPayloadId
        };
        private static readonly Dictionary<Type, bool> Checked = new Dictionary<Type, bool>();

        internal static bool EnsureCoverage(out string error)
        {
            foreach (Type type in Shapes.Keys)
                if (!ValidateNativeType(type, type, out error)) return false;
            return WgoStateSchema.EnsureCoverage(out error);
        }

        internal static bool ValidateNativeType(Type declared, Type actual, out string error)
        {
            error = string.Empty;
            if (declared == null || actual == null || !declared.IsAssignableFrom(actual) ||
                !Shapes.TryGetValue(declared, out var expected))
            { error = "unclassified native campaign-map record type"; return false; }
            bool valid;
            lock (Checked)
            {
                if (!Checked.TryGetValue(actual, out valid))
                {
                    var fields = new Dictionary<string, Type>(StringComparer.Ordinal);
                    valid = true;
                    for (Type at = actual; at != null && at != typeof(object) && at != typeof(ValueType); at = at.BaseType)
                        foreach (var field in at.GetFields(BindingFlags.Instance | BindingFlags.Public |
                                     BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        {
                            if (fields.ContainsKey(field.Name)) { valid = false; continue; }
                            fields.Add(field.Name, field.FieldType);
                        }
                    if (fields.Count != expected.Count) valid = false;
                    foreach (var member in expected)
                        if (!fields.TryGetValue(member.Key, out var type) || type != member.Value) valid = false;
                    Checked[actual] = valid;
                }
            }
            if (!valid || !StateFieldRecordGuard.EnsureCoverage(Payloads[declared], actual))
            { error = "native campaign-map fields are new, missing, shadowed, retyped or wrongly owned: " + actual.Name; return false; }
            return true;
        }
    }
}
