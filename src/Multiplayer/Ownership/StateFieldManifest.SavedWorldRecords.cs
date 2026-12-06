using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        public const string SavedDropItemPayloadId = "saved-drop-item";
        public const string SavedGDPointPayloadId = "saved-gd-point";
        private const string SavedWorldPatchFile = "Patches/Saves/SavedWorldRecordPatches.cs";

        private static PayloadDefinition[] CreateSavedWorldRecordPayloads()
        {
            return new[]
            {
                SavedWorldPayload(SavedDropItemPayloadId, "GameSave.SavedDropItem",
                    new[] { "res", "pos", "zone_id" }, "CaptureDrops_Prefix(", "RestoreDrops_Prefix("),
                SavedWorldPayload(SavedGDPointPayloadId, "GameSave.SavedGDPoint",
                    new[] { "gd_tag", "enabled" }, "PrepareForSave_Prefix(", "InstallGDPoint(")
            };
        }

        private static PayloadDefinition SavedWorldPayload(string id, string type, string[] fields,
            string capture, string install)
        {
            return new PayloadDefinition
            {
                Id = id, MemberTypeName = type, PrimaryFile = SavedWorldPatchFile,
                RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                BuildRules = () =>
                {
                    var rules = new List<StateFieldRule>();
                    foreach (string field in fields)
                        rules.Add(Rule(field, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                            true, StateFieldDisposition.InstallAuthoritative,
                            StateFieldAnchor.RecordMember, field, capture, " " + field + ";", install,
                            SavedWorldPatchFile, GameSaveReferenceFile, SavedWorldPatchFile));
                    return rules.ToArray();
                }
            };
        }

        private static void ValidateSavedWorldRecordAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            string[] names = payload == SavedDropItemPayloadId ? new[] { "res", "pos", "zone_id" } :
                payload == SavedGDPointPayloadId ? new[] { "gd_tag", "enabled" } : null;
            if (names == null) return;
            if (Array.IndexOf(names, rule.FieldName) < 0)
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload, rule.FieldName,
                    "field is outside the reviewed saved-world record vocabulary"));
            else if (rule.Ownership != StateOwnershipKind.Campaign)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                    "saved world records belong to the shared campaign"));
        }
    }
}
