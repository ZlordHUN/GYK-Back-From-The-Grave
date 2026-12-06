using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        public const string SavedDungeonsPayloadId = "campaign-dungeon-registry";
        public const string SavedDungeonPayloadId = "campaign-dungeon-floor";
        public const string SavedDungeonObjectPayloadId = "campaign-dungeon-object";
        public const string GameLogicsPayloadId = "campaign-game-logics";
        public const string LogicDataPayloadId = "campaign-logic-data";
        private const string DungeonLogicPatchFile = "Patches/Saves/DungeonLogicManifestPatches.cs";

        private static PayloadDefinition[] CreateDungeonLogicPayloads()
        {
            return new[]
            {
                DungeonLogicPayload(SavedDungeonsPayloadId, "SavedDungeonsList", "SavedDungeonsList.cs",
                    new[] { "_saved_dungeons", "_global_seed" }, false),
                DungeonLogicPayload(SavedDungeonPayloadId, "SavedDungeon", "DungeonGenerator/SavedDungeon.cs",
                    new[] { "is_empty", "dungeon_preset_name", "seed", "random_calls_count", "objects", "is_completed" }, false),
                DungeonLogicPayload(SavedDungeonObjectPayloadId, "SavedDungeonObject", "DungeonGenerator/SavedDungeonObject.cs",
                    new[] { "name", "local_position", "type", "_mob_is_alive" }, false),
                DungeonLogicPayload(GameLogicsPayloadId, "GameLogics", "GameLogics.cs",
                    new[] { "_logics", "_black_list", "_initialized" }, true),
                DungeonLogicPayload(LogicDataPayloadId, "LogicData", "LogicData.cs",
                    new[] { "id", "_next_execution_time", "_started" }, true,
                    new[]
                    {
                        new StateFieldIgnoredMember("_executing", "nonserialized local execution flag; never restored from a saved record"),
                        new StateFieldIgnoredMember("_running_scripts", "nonserialized local callback bookkeeping; never restored from a saved record"),
                        new StateFieldIgnoredMember("_waiting_finish_scripts", "nonserialized local callback bookkeeping; never restored from a saved record"),
                        new StateFieldIgnoredMember("_definition", "nonserialized game-balance cache; resolved locally and never installed from a saved record")
                    })
            };
        }

        private static PayloadDefinition DungeonLogicPayload(string id, string nativeType, string nativeFile,
            string[] members, bool logic, StateFieldIgnoredMember[] ignored = null)
        {
            return new PayloadDefinition
            {
                Id = id, MemberTypeName = nativeType,
                PrimaryFile = "Multiplayer/Ownership/DungeonLogicStateBoundary.cs",
                RequiresMemberCoverage = false,
                RequiredLanes = new[] { StateFieldLane.SharedCampaign },
                IgnoredMembers = ignored ?? new StateFieldIgnoredMember[0],
                BuildRules = () =>
                {
                    var rows = new List<StateFieldRule>();
                    foreach (string member in members)
                    {
                        bool blacklist = id == GameLogicsPayloadId && member == "_black_list";
                        rows.Add(Rule(member, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                            StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.RecordMember, member,
                            logic ? (blacklist ? "TryCapture(" : "NativeInstanceBoundary_Prefix(") : "TryCapture(",
                            " " + member + (member == "_next_execution_time" || member == "_started" || member == "_initialized" || member == "id" || member == "random_calls_count" || member == "is_completed" ? ";" : " ="),
                            logic ? (blacklist ? "TryInstall(" : "GameLogics_Init_Prefix(") : "offer.Target.Save.dungeons = replacement;",
                            logic && !blacklist ? "Patches/Saves/CampaignSaveManifestPatches.cs" : "Multiplayer/Progression/" + (logic ? "TechSnapshotState.cs" : "DungeonRegistryState.cs"),
                            "Graveyard Keeper Decompiled/Assembly-CSharp/" + nativeFile,
                            logic && !blacklist ? DungeonLogicPatchFile : "Multiplayer/Progression/" + (logic ? "TechSnapshotState.cs" : "DungeonSync.cs")));
                    }
                    return rows.ToArray();
                }
            };
        }

        private static void ValidateDungeonLogicAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            string[] fields;
            switch (payload)
            {
                case SavedDungeonsPayloadId: fields = new[] { "_saved_dungeons", "_global_seed" }; break;
                case SavedDungeonPayloadId: fields = new[] { "is_empty", "dungeon_preset_name", "seed", "random_calls_count", "objects", "is_completed" }; break;
                case SavedDungeonObjectPayloadId: fields = new[] { "name", "local_position", "type", "_mob_is_alive" }; break;
                case GameLogicsPayloadId: fields = new[] { "_logics", "_black_list", "_initialized" }; break;
                case LogicDataPayloadId: fields = new[] { "id", "_next_execution_time", "_started" }; break;
                default: return;
            }
            if (Array.IndexOf(fields, rule.FieldName) < 0)
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload, rule.FieldName,
                    "field is outside the reviewed native dungeon/logic vocabulary"));
            else if (rule.Ownership != StateOwnershipKind.Campaign)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                    "dungeon and logic backing fields belong to the shared campaign"));
        }
    }
}
