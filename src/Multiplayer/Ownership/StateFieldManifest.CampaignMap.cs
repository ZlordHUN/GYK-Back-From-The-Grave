using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string MapBoundaryFile = "Multiplayer/Ownership/CampaignMapStateBoundary.cs";
        private const string MapPatchFile = "Patches/Saves/CampaignMapManifestPatches.cs";

        private static PayloadDefinition[] CreateCampaignMapPayloads()
        {
            return new[]
            {
                MapPayload(CampaignMapPayloadId, "SerializableGameMap", "SerializableGameMap.cs",
                    new[] { "_wgos", "_spawners", "_tech_drops" }),
                MapPayload(CampaignMapSpawnerPayloadId, "MobSpawner.SerializableSpawner", "MobSpawner.cs",
                    new[] { "unique_id", "custom_tag", "spawner_id", "chance_to_spawn", "mobs", "coords" }),
                MapPayload(CampaignMapTechDropPayloadId, "SerializedTechPointDrop", "SerializedTechPointDrop.cs",
                    new[] { "pos", "type" }),
                MapPayload(CampaignMapCoordinatesPayloadId, "IntVector2", "DungeonGenerator/IntVector2.cs",
                    new[] { "x", "y" })
            };
        }

        private static PayloadDefinition MapPayload(string id, string memberType, string nativeFile, string[] names)
        {
            return new PayloadDefinition
            {
                Id = id, MemberTypeName = memberType, PrimaryFile = MapBoundaryFile,
                RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                BuildRules = () =>
                {
                    var rows = new List<StateFieldRule>();
                    foreach (string name in names)
                        rows.Add(Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                            StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.RecordMember, name,
                            "SaveSceneToMe_Prefix(", " " + name + (name.StartsWith("_") ? " =" : ";"),
                            "TryPrepareForRestore(", MapPatchFile,
                            "Graveyard Keeper Decompiled/Assembly-CSharp/" + nativeFile, MapBoundaryFile));
                    return rows.ToArray();
                }
            };
        }

        private static void ValidateCampaignMapAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            string[] names;
            switch (payload)
            {
                case CampaignMapPayloadId: names = new[] { "_wgos", "_spawners", "_tech_drops" }; break;
                case CampaignMapSpawnerPayloadId: names = new[] { "unique_id", "custom_tag", "spawner_id", "chance_to_spawn", "mobs", "coords" }; break;
                case CampaignMapTechDropPayloadId: names = new[] { "pos", "type" }; break;
                case CampaignMapCoordinatesPayloadId: names = new[] { "x", "y" }; break;
                default: return;
            }
            if (Array.IndexOf(names, rule.FieldName) < 0)
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload, rule.FieldName,
                    "the field is outside the native campaign-map vocabulary"));
            else if (rule.Ownership != StateOwnershipPolicy.ClassifyCampaignSaveField("map").Ownership)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                    "a native campaign-map field cannot claim another ownership lane"));
        }
    }
}
