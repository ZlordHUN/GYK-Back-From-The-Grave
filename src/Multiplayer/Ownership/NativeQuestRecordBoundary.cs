using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Passive native quest/NPC record admission at capture and publication.
    /// This class never resolves assets, evaluates expressions, grants rewards,
    /// calls native getters or treats a field manifest as sender authority.
    /// </summary>
    internal static class NativeQuestRecordBoundary
    {
        internal const int MaxRecordsPerList = 65536;
        internal const int MaxTotalRecords = 262144;
        internal const int MaxTextCharacters = 64 * 1024 * 1024;
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly Dictionary<Type, Dictionary<string, Type>> Shapes = new Dictionary<Type, Dictionary<string, Type>>
        {
            [typeof(QuestSystem)] = new Dictionary<string, Type>
            {
                ["_failed_quests"] = typeof(List<string>), ["_succed_quests"] = typeof(List<string>),
                ["_currnet_quests"] = typeof(List<QuestState>), ["_executed_quests"] = typeof(List<string>),
                ["ending_quests_in_progress"] = typeof(bool), ["starting_quests_in_progress"] = typeof(bool),
                ["_quests_by_staring_key"] = typeof(Dictionary<string, List<QuestDefinition>>),
                ["_ending_quests"] = typeof(List<QuestState>), ["_quest_ready_to_start"] = typeof(List<QuestDefinition>)
            },
            [typeof(QuestState)] = new Dictionary<string, Type>
            { ["definition"] = typeof(QuestDefinition), ["start_time"] = typeof(long), ["state"] = typeof(QuestState.State) },
            [typeof(QuestDefinition)] = new Dictionary<string, Type>
            {
                ["id"] = typeof(string), ["start_trigger"] = typeof(SmartExpression), ["success_trigger"] = typeof(SmartExpression),
                ["fail_trigger"] = typeof(SmartExpression), ["start_key"] = typeof(List<string>),
                ["rew_on_success_params"] = typeof(GameRes), ["rew_on_fail_params"] = typeof(GameRes),
                ["one_time_quest"] = typeof(bool), ["start_script"] = typeof(string), ["success_script"] = typeof(string),
                ["fail_script"] = typeof(string), ["quest_visible"] = typeof(bool), ["arrow_wgo_custom_tag"] = typeof(string),
                ["arrow_wgo_obj_id"] = typeof(string), ["success_expressions"] = typeof(List<SmartExpression>),
                ["fail_expressions"] = typeof(List<SmartExpression>)
            },
            [typeof(KnownNPCList)] = new Dictionary<string, Type> { ["npcs"] = typeof(List<KnownNPC>) },
            [typeof(KnownNPC)] = new Dictionary<string, Type> { ["npc_id"] = typeof(string), ["tasks"] = typeof(List<KnownNPC.TaskState>) },
            [typeof(KnownNPC.TaskState)] = new Dictionary<string, Type> { ["id"] = typeof(string), ["state"] = typeof(KnownNPC.TaskState.State) },
            [typeof(GameRes)] = new Dictionary<string, Type>
            { ["_res_type"] = typeof(List<string>), ["_res_v"] = typeof(List<float>), ["_hp"] = typeof(float),
                ["_money"] = typeof(float), ["_progress"] = typeof(float), ["_durability"] = typeof(float) }
        };
        private static readonly Dictionary<Type, string> Payloads = new Dictionary<Type, string>
        {
            [typeof(QuestSystem)] = StateFieldManifest.QuestSystemPayloadId,
            [typeof(QuestState)] = StateFieldManifest.QuestStatePayloadId,
            [typeof(QuestDefinition)] = StateFieldManifest.QuestDefinitionPayloadId,
            [typeof(KnownNPCList)] = StateFieldManifest.KnownNpcListPayloadId,
            [typeof(KnownNPC)] = StateFieldManifest.KnownNpcPayloadId,
            [typeof(KnownNPC.TaskState)] = StateFieldManifest.KnownNpcTaskPayloadId,
            [typeof(GameRes)] = StateFieldManifest.QuestRewardResourcesPayloadId
        };
        private static readonly Dictionary<Type, bool> Checked = new Dictionary<Type, bool>();
        private static FieldInfo Field(Type type, string name)
        {
            for (var current = type; current != null; current = current.BaseType)
            { var field = current.GetField(name, Fields); if (field != null) return field; }
            return null;
        }
        private static T Read<T>(object value, string name) => (T)Field(value.GetType(), name).GetValue(value);

        internal static bool CanUseNativeTypes(out string error)
        {
            foreach (var type in Shapes.Keys)
                if (!ValidateType(type, type, out error)) return false;
            error = "native quest expression fields are unclassified or changed their saved shape";
            if (!Expression(new SmartExpression(), new Budget())) return false;
            error = string.Empty; return true;
        }

        private static bool ValidateType(Type declared, Type actual, out string error)
        {
            error = "native quest record has new, missing, shadowed, retyped or wrongly owned fields";
            if (actual == null || !declared.IsAssignableFrom(actual) || !Shapes.TryGetValue(declared, out var expected)) return false;
            bool valid;
            lock (Checked)
            {
                if (!Checked.TryGetValue(actual, out valid))
                {
                    valid = true;
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    for (var current = actual; current != null && current != typeof(object); current = current.BaseType)
                        foreach (var field in current.GetFields(Fields))
                        {
                            if (!names.Add(field.Name) || !expected.TryGetValue(field.Name, out var type) || field.FieldType != type)
                            { valid = false; continue; }
                            // Moving a saved member to scratch (or vice versa)
                            // changes the codec contract even if its name stays.
                            bool serialized = !field.IsDefined(typeof(NonSerializedAttribute), false) &&
                                (field.IsPublic || field.IsDefined(typeof(UnityEngine.SerializeField), false));
                            bool expectedSaved = declared != typeof(QuestSystem) || !IsQuestScratch(field.Name);
                            if (serialized != expectedSaved) valid = false;
                        }
                    valid &= names.Count == expected.Count;
                    Checked[actual] = valid;
                }
            }
            if (!valid || !StateFieldRecordGuard.EnsureCoverage(Payloads[declared], actual)) return false;
            error = string.Empty;
            return true;
        }

        private static bool IsQuestScratch(string name) => name == "_quests_by_staring_key" || name == "_ending_quests" || name == "_quest_ready_to_start";

        internal static bool TryValidate(QuestSystem quests, KnownNPCList npcs, out string error)
        {
            try
            {
                var budget = new Budget();
                return ValidateQuests(quests, budget, out error) && ValidateNpcs(npcs, budget, out error);
            }
            catch (Exception) { error = "native quest/NPC record could not be admitted safely"; return false; }
        }

        internal static bool TryValidatePrepared(KnownNPCList npcs, IList<QuestState> active, out string error)
        {
            try
            {
                var budget = new Budget();
                return ValidateNpcs(npcs, budget, out error) && ValidateActive(active, budget, out error);
            }
            catch (Exception) { error = "prepared quest/NPC records could not be admitted safely"; return false; }
        }

        internal static bool TryValidateQuests(QuestSystem quests, out string error)
        {
            try { return ValidateQuests(quests, new Budget(), out error); }
            catch (Exception) { error = "native quest records could not be admitted safely"; return false; }
        }

        internal static bool TryValidateKnownNpcs(KnownNPCList npcs, out string error)
        {
            try { return ValidateNpcs(npcs, new Budget(), out error); }
            catch (Exception) { error = "native NPC records could not be admitted safely"; return false; }
        }

        internal static bool TryValidateDefinition(QuestDefinition definition, out string error)
        {
            try { return ValidateDefinition(definition, new Budget(), out error); }
            catch (Exception) { error = "native quest definition could not be admitted safely"; return false; }
        }

        private static bool ValidateQuests(QuestSystem quests, Budget budget, out string error)
        {
            error = "native quest system is absent or exceeds its bounds";
            return quests != null && ValidateType(typeof(QuestSystem), quests.GetType(), out error) &&
                Strings(Read<List<string>>(quests, "_failed_quests"), budget, false) &&
                Strings(Read<List<string>>(quests, "_succed_quests"), budget, false) &&
                Strings(Read<List<string>>(quests, "_executed_quests"), budget, false) &&
                ValidateActive(Read<List<QuestState>>(quests, "_currnet_quests"), budget, out error);
        }

        private static bool ValidateActive(IList<QuestState> active, Budget budget, out string error)
        {
            error = "native active quest record is absent, invalid or exceeds its bounds";
            if (active == null || !budget.List(active.Count)) return false;
            foreach (var quest in active)
            {
                if (quest == null || !ValidateType(typeof(QuestState), quest.GetType(), out error) ||
                    !Enum.IsDefined(typeof(QuestState.State), quest.state) || !ValidateDefinition(quest.definition, budget, out error)) return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool ValidateNpcs(KnownNPCList list, Budget budget, out string error)
        {
            error = "native NPC/task record is absent, duplicated, invalid or exceeds its bounds";
            if (list == null || !ValidateType(typeof(KnownNPCList), list.GetType(), out error) ||
                list.npcs == null || !budget.List(list.npcs.Count)) return false;
            var seenNpcs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var npc in list.npcs)
            {
                if (npc == null || !ValidateType(typeof(KnownNPC), npc.GetType(), out error) ||
                    string.IsNullOrEmpty(npc.npc_id) || !budget.Text(npc.npc_id) || !seenNpcs.Add(npc.npc_id) ||
                    npc.tasks == null || !budget.List(npc.tasks.Count)) return false;
                var seenTasks = new HashSet<string>(StringComparer.Ordinal);
                foreach (var task in npc.tasks)
                    if (task == null || !ValidateType(typeof(KnownNPC.TaskState), task.GetType(), out error) ||
                        string.IsNullOrEmpty(task.id) || !budget.Text(task.id) || !seenTasks.Add(task.id) ||
                        !Enum.IsDefined(typeof(KnownNPC.TaskState.State), task.state)) return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool ValidateDefinition(QuestDefinition definition, Budget budget, out string error)
        {
            error = "native quest definition has invalid nested fields or exceeds its bounds";
            if (definition == null || !ValidateType(typeof(QuestDefinition), definition.GetType(), out error) ||
                !budget.Text(definition.id) || !budget.Text(definition.start_script) || !budget.Text(definition.success_script) ||
                !budget.Text(definition.fail_script) || !budget.Text(definition.arrow_wgo_custom_tag) || !budget.Text(definition.arrow_wgo_obj_id) ||
                !Strings(definition.start_key, budget, true) ||
                !Expression(definition.start_trigger, budget) || !Expression(definition.success_trigger, budget) ||
                !Expression(definition.fail_trigger, budget) || !Expressions(definition.success_expressions, budget) ||
                !Expressions(definition.fail_expressions, budget) ||
                !Resources(definition.rew_on_success_params, budget, out error) || !Resources(definition.rew_on_fail_params, budget, out error)) return false;
            error = string.Empty;
            return true;
        }

        private static bool Resources(GameRes value, Budget budget, out string error)
        {
            error = "native quest reward resource vectors are missing or invalid";
            if (value == null) return true; // Nullable native definition defaults are not installed as player values.
            if (!ValidateType(typeof(GameRes), value.GetType(), out error)) return false;
            var keys = Read<List<string>>(value, "_res_type");
            var values = Read<List<float>>(value, "_res_v");
            if (keys == null || values == null || keys.Count != values.Count || !budget.List(keys.Count)) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
                if (string.IsNullOrEmpty(keys[i]) || !seen.Add(keys[i]) || !budget.Text(keys[i]) || !Finite(values[i])) return false;
            foreach (string scalar in new[] { "_hp", "_money", "_progress", "_durability" })
                if (!Finite(Read<float>(value, scalar))) return false;
            error = string.Empty;
            return true;
        }

        private static bool Expressions(List<SmartExpression> list, Budget budget)
        {
            if (list == null) return true;
            if (!budget.List(list.Count)) return false;
            foreach (var value in list) if (!Expression(value, budget)) return false;
            return true;
        }

        private static bool Expression(SmartExpression value, Budget budget)
        {
            if (value == null) return true;
            if (!StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestExpressionPayloadId, value.GetType()) ||
                !ItemExpressionAdmission.TryRead(value, out var snapshot, out _, out _, out _) || !budget.Text(snapshot.Text)) return false;
            foreach (var field in typeof(SmartExpression).GetFields(Fields))
            {
                bool serialized = !field.IsDefined(typeof(NonSerializedAttribute), false) &&
                    (field.IsPublic || field.IsDefined(typeof(UnityEngine.SerializeField), false));
                bool expectedSaved = Array.IndexOf(ItemExpressionAdmission.GetSerializedFieldNames(), field.Name) >= 0;
                if (serialized != expectedSaved) return false;
            }
            return true;
        }

        private static bool Strings(List<string> values, Budget budget, bool nullable)
        {
            if (values == null) return nullable;
            if (!budget.List(values.Count)) return false;
            foreach (var value in values) if (!budget.Text(value)) return false;
            return true;
        }
        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private sealed class Budget
        {
            private int records;
            private long text;
            internal bool List(int count) { records += count; return count <= MaxRecordsPerList && records <= MaxTotalRecords; }
            internal bool Text(string value)
            { int count = value?.Length ?? 0; text += count; return count <= 4 * 1024 * 1024 && text <= MaxTextCharacters; }
        }
    }
}
