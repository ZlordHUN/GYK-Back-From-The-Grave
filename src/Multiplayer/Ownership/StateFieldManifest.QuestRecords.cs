using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        public const string QuestSystemPayloadId = "native-quest-system";
        public const string QuestStatePayloadId = "native-quest-state";
        public const string QuestDefinitionPayloadId = "native-quest-definition";
        public const string KnownNpcListPayloadId = "native-known-npc-list";
        public const string KnownNpcPayloadId = "native-known-npc";
        public const string KnownNpcTaskPayloadId = "native-known-npc-task";
        public const string QuestRewardResourcesPayloadId = "native-quest-reward-resources";
        public const string QuestExpressionPayloadId = "native-quest-expression";

        private const string QuestBoundaryFile = "Multiplayer/Ownership/NativeQuestRecordBoundary.cs";

        private static PayloadDefinition[] CreateQuestRecordPayloads() => new[]
        {
            QuestPayload(QuestSystemPayloadId, "QuestSystem", "QuestSystem.cs",
                new[] { "_failed_quests", "_succed_quests", "_currnet_quests", "_executed_quests",
                    "ending_quests_in_progress", "starting_quests_in_progress" },
                new[]
                {
                    new StateFieldIgnoredMember("_quests_by_staring_key", "Unannotated private native lookup cache, rebuilt from balance definitions; never transferred by the quest projection."),
                    new StateFieldIgnoredMember("_ending_quests", "Unannotated private native execution queue; retained locally, not installed by the quest projection."),
                    new StateFieldIgnoredMember("_quest_ready_to_start", "Unannotated private native execution queue; retained locally, not installed by the quest projection.")
                }),
            QuestPayload(QuestStatePayloadId, "QuestState", "QuestState.cs", new[] { "definition", "start_time", "state" }),
            QuestPayload(QuestDefinitionPayloadId, "QuestDefinition", "QuestDefinition.cs",
                new[] { "id", "start_trigger", "success_trigger", "fail_trigger", "start_key", "rew_on_success_params",
                    "rew_on_fail_params", "one_time_quest", "start_script", "success_script", "fail_script", "quest_visible",
                    "arrow_wgo_custom_tag", "arrow_wgo_obj_id", "success_expressions", "fail_expressions" }),
            QuestPayload(KnownNpcListPayloadId, "KnownNPCList", "KnownNPCList.cs", new[] { "npcs" }),
            QuestPayload(KnownNpcPayloadId, "KnownNPC", "KnownNPC.cs", new[] { "npc_id", "tasks" }),
            QuestPayload(KnownNpcTaskPayloadId, "KnownNPC.TaskState", "KnownNPC.cs", new[] { "state", "id" }),
            // These values are definition data, not an installed player's mixed
            // parameter bag. Admitting their shape does not authorize execution
            // of reward atoms or expressions on a character.
            QuestPayload(QuestRewardResourcesPayloadId, "GameRes", "GameRes.cs",
                new[] { "_res_type", "_res_v", "_hp", "_progress", "_money", "_durability" }),
            QuestPayload(QuestExpressionPayloadId, "SmartExpression", "SmartExpression.cs",
                new[] { "_expression", "_simplified", "_simpified_float", "default_value" },
                new[]
                {
                    new StateFieldIgnoredMember("_exp", "Unannotated private parsed-expression cache; this boundary never evaluates expressions."),
                    new StateFieldIgnoredMember("_wgo", "Unannotated private evaluator operand; not persisted definition data."),
                    new StateFieldIgnoredMember("_character", "Unannotated private evaluator operand; not persisted definition data."),
                    new StateFieldIgnoredMember("_items", "Unannotated private evaluator operand; not persisted definition data.")
                })
        };

        private static PayloadDefinition QuestPayload(string id, string memberType, string nativeFile,
            string[] names, StateFieldIgnoredMember[] ignored = null) => new PayloadDefinition
        {
            Id = id, MemberTypeName = memberType, PrimaryFile = QuestBoundaryFile,
            RequiresMemberCoverage = false, IgnoredMembers = ignored,
            RequiredLanes = new[] { StateFieldLane.SharedCampaign },
            BuildRules = () =>
            {
                var rows = new List<StateFieldRule>();
                foreach (string name in names)
                {
                    string file = id == QuestDefinitionPayloadId && name == "id" ? "BalanceBaseObject.cs" : nativeFile;
                    rows.Add(Rule(name, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, true,
                        StateFieldDisposition.InstallAuthoritative, StateFieldAnchor.RecordMember, name,
                        "NativeInstanceBoundary_Prefix(", " " + name, "PrepareAfterLoad_Prefix(",
                        "Patches/Saves/CampaignSaveManifestPatches.cs",
                        "Graveyard Keeper Decompiled/Assembly-CSharp/" + file, "Patches/Saves/CampaignSaveManifestPatches.cs"));
                }
                return rows.ToArray();
            }
        };

        private static void ValidateQuestRecordAnchor(string payload, StateFieldRule rule,
            List<StateFieldDiagnostic> diagnostics)
        {
            PayloadDefinition definition = null;
            foreach (var candidate in CreateQuestRecordPayloads())
                if (candidate.Id == payload) { definition = candidate; break; }
            if (definition == null) return;
            bool found = false;
            foreach (var candidate in definition.BuildRules()) if (candidate.FieldName == rule.FieldName) found = true;
            if (!found)
                diagnostics.Add(Create(StateFieldDiagnosticCode.UnresolvedAnchor, payload, rule.FieldName,
                    "the field is outside the reviewed native quest/NPC vocabulary"));
            else if (rule.Ownership != StateOwnershipKind.Campaign)
                diagnostics.Add(Create(StateFieldDiagnosticCode.AnchorMismatch, payload, rule.FieldName,
                    "native quest/NPC definition and progress records cannot claim a character owner"));
        }
    }
}
