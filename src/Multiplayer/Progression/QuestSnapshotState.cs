using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Read-only capture of the saved quest projection and its native owners.
    /// Capturing never resolves NPC aliases, initializes balance data, reconciles
    /// milestones, runs quest scripts, grants items or refreshes presentation.
    /// This is not a proof that those separate story effects have completed.
    /// </summary>
    internal sealed class QuestSnapshotState
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo CurrentField = typeof(QuestSystem).GetField("_currnet_quests", PrivateInstance);
        private static readonly FieldInfo SucceededField = typeof(QuestSystem).GetField("_succed_quests", PrivateInstance);
        private static readonly FieldInfo FailedField = typeof(QuestSystem).GetField("_failed_quests", PrivateInstance);
        private static readonly FieldInfo ExecutedField = typeof(QuestSystem).GetField("_executed_quests", PrivateInstance);
        private static readonly FieldInfo BalanceInstance = typeof(GameBalance).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);

        private readonly MainGame game;
        private readonly WorldGameObject player;
        private readonly Item playerData;
        private readonly object map, logics, root;
        private readonly GameBalance balance;
        private readonly List<QuestDefinition> questDefinitions;
        private readonly QuestDefinition[] definitionItems;
        private readonly string[] definitionIds;
        private readonly Dictionary<string, QuestDefinition> definitionsById;
        private readonly KnownNPC[] npcItems;
        private readonly List<KnownNPC.TaskState>[] taskLists;
        private readonly KnownNPC.TaskState[][] taskItems;
        private readonly QuestState[] activeItems;
        private readonly QuestDefinition[] activeDefinitions;
        private readonly string[] succeededItems, failedItems, executedItems;

        public QuestSnapshot Snapshot { get; }
        public GameSave Save { get; }
        public QuestSystem Quests { get; }
        public KnownNPCList KnownNpcs { get; }
        public List<KnownNPC> Npcs { get; }
        public List<QuestState> Active { get; }
        public List<string> Succeeded { get; }
        public List<string> Failed { get; }
        public List<string> Executed { get; }

        private QuestSnapshotState(uint sequence)
        {
            if (CurrentField == null || SucceededField == null || FailedField == null ||
                ExecutedField == null || BalanceInstance == null)
                throw new InvalidOperationException("Native quest fields are unavailable.");

            game = MainGame.me;
            Save = game?.save;
            player = game?.player;
            playerData = player?.data;
            map = Save?.map;
            logics = Save?.game_logics;
            root = game?.world_root;
            // GameBalance.me can load assets and initialize caches. Only an
            // already loaded balance is eligible for a read-only snapshot.
            balance = BalanceInstance.GetValue(null) as GameBalance;
            questDefinitions = balance?.quests_data;
            Quests = Save?.quests;
            KnownNpcs = Save?.known_npcs;
            Npcs = KnownNpcs?.npcs;
            if (!Alive(game) || Save == null || !Alive(player) || playerData == null ||
                !Alive(map) || !Alive(logics) || !Alive(root) || !Alive(balance) ||
                questDefinitions == null || Quests == null || KnownNpcs == null || Npcs == null)
                throw new InvalidOperationException("Native quest state is incomplete.");

            if (!NativeQuestRecordBoundary.TryValidate(Quests, KnownNpcs, out var admissionError))
                throw new InvalidOperationException("Native quest records failed admission: " + admissionError);

            // The public accessor is simple in the supported game, but using
            // the saved field also keeps all later proofs passive under patches.
            Active = CurrentField.GetValue(Quests) as List<QuestState>;
            Succeeded = SucceededField.GetValue(Quests) as List<string>;
            Failed = FailedField.GetValue(Quests) as List<string>;
            Executed = ExecutedField.GetValue(Quests) as List<string>;
            RequireBound(Npcs, QuestSnapshotCodec.MaxNpcs);
            RequireBound(Active, QuestSnapshotCodec.MaxActiveQuests);
            RequireBound(Succeeded, QuestSnapshotCodec.MaxStringsPerList);
            RequireBound(Failed, QuestSnapshotCodec.MaxStringsPerList);
            RequireBound(Executed, QuestSnapshotCodec.MaxStringsPerList);

            definitionItems = questDefinitions.ToArray();
            definitionIds = new string[definitionItems.Length];
            definitionsById = new Dictionary<string, QuestDefinition>(StringComparer.Ordinal);
            for (int i = 0; i < definitionItems.Length; i++)
            {
                QuestDefinition definition = definitionItems[i];
                if (definition == null || string.IsNullOrEmpty(definition.id) || definitionsById.ContainsKey(definition.id))
                    throw new InvalidOperationException("Native quest definition registry is incomplete or ambiguous.");
                definitionIds[i] = definition.id;
                definitionsById.Add(definition.id, definition);
            }

            npcItems = Npcs.ToArray();
            taskLists = new List<KnownNPC.TaskState>[npcItems.Length];
            taskItems = new KnownNPC.TaskState[npcItems.Length][];
            var npcs = new List<QuestNpcSnapshot>(npcItems.Length);
            for (int i = 0; i < npcItems.Length; i++)
            {
                KnownNPC npc = npcItems[i];
                if (npc == null) throw new InvalidOperationException("Null native known NPC.");
                taskLists[i] = npc.tasks;
                RequireBound(taskLists[i], QuestSnapshotCodec.MaxTasksPerNpc);
                taskItems[i] = taskLists[i].ToArray();
                var tasks = new List<QuestTaskSnapshot>(taskItems[i].Length);
                foreach (KnownNPC.TaskState task in taskItems[i])
                {
                    if (task == null) throw new InvalidOperationException("Null native task.");
                    tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));
                }
                npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));
            }

            activeItems = Active.ToArray();
            activeDefinitions = new QuestDefinition[activeItems.Length];
            var active = new List<QuestActiveSnapshot>(activeItems.Length);
            for (int i = 0; i < activeItems.Length; i++)
            {
                QuestState quest = activeItems[i];
                if (quest == null || quest.definition == null)
                    throw new InvalidOperationException("Native current quest is missing its definition.");
                activeDefinitions[i] = quest.definition;
                active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));
            }

            // Repeatable native quests append terminal IDs more than once.
            // Canonicalize only the detached set projection, never the save;
            // retain the complete raw arrays for exact mutation detection.
            succeededItems = Succeeded.ToArray();
            failedItems = Failed.ToArray();
            executedItems = Executed.ToArray();
            if (!QuestSnapshotCodec.TryCreate(sequence, npcs, active,
                Unique(succeededItems), Unique(failedItems), Unique(executedItems), out var snapshot))
                throw new InvalidOperationException("Native quests exceed the complete snapshot grammar.");
            Snapshot = snapshot;
        }

        public static bool TryCapture(uint sequence, out QuestSnapshotState capture)
        {
            capture = null;
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || !MainGame.game_started) return false;
            try
            {
                var candidate = new QuestSnapshotState(sequence);
                if (!candidate.IsStillCurrent()) return false;
                capture = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Passive owner/container proof, independent of saved values.</summary>
        public bool IsLifetimeCurrent()
        {
            if (!IsOwnerLifetimeCurrent()) return false;
            // Preparation also pins the old child containers. Historical ACK
            // evidence must not: normal refreshes replace these NPC/task objects.
            for (int i = 0; i < npcItems.Length; i++)
                if (!ReferenceEquals(npcItems[i].tasks, taskLists[i])) return false;
            return true;
        }

        /// <summary>Historical shared-record scope, independent of entries and values.</summary>
        internal bool IsOwnerLifetimeCurrent()
        {
            try
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage() || !MainGame.game_started ||
                    !Alive(game) || !Alive(player) || !Alive(root) ||
                    !Alive(map) || !Alive(logics) || !Alive(balance) ||
                    !ReferenceEquals(MainGame.me, game) || !ReferenceEquals(game.save, Save) ||
                    !ReferenceEquals(game.player, player) || !ReferenceEquals(player.data, playerData) ||
                    !ReferenceEquals(Save.map, map) || !ReferenceEquals(Save.game_logics, logics) ||
                    !ReferenceEquals(game.world_root, root) || !ReferenceEquals(Save.quests, Quests) ||
                    !ReferenceEquals(Save.known_npcs, KnownNpcs) || !ReferenceEquals(KnownNpcs.npcs, Npcs) ||
                    !ReferenceEquals(CurrentField.GetValue(Quests), Active) ||
                    !ReferenceEquals(SucceededField.GetValue(Quests), Succeeded) ||
                    !ReferenceEquals(FailedField.GetValue(Quests), Failed) ||
                    !ReferenceEquals(ExecutedField.GetValue(Quests), Executed) ||
                    !ReferenceEquals(BalanceInstance.GetValue(null), balance) ||
                    !ReferenceEquals(balance.quests_data, questDefinitions)) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        public bool IsStillCurrent()
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || !IsLifetimeCurrent() ||
                !NativeQuestRecordBoundary.TryValidate(Quests, KnownNpcs, out _) || !DefinitionRegistryCurrent() ||
                !SameItems(Npcs, npcItems) || !SameItems(Active, activeItems) ||
                !SameStrings(Succeeded, succeededItems) || !SameStrings(Failed, failedItems) ||
                !SameStrings(Executed, executedItems)) return false;
            for (int i = 0; i < npcItems.Length; i++)
            {
                QuestNpcSnapshot npc = Snapshot.Npcs[i];
                if (!Same(npcItems[i].npc_id, npc.NpcId) || !SameItems(taskLists[i], taskItems[i])) return false;
                for (int j = 0; j < taskItems[i].Length; j++)
                    if (!Same(taskItems[i][j].id, npc.Tasks[j].Id) || (int)taskItems[i][j].state != npc.Tasks[j].State) return false;
            }
            for (int i = 0; i < activeItems.Length; i++)
                if (!ReferenceEquals(activeItems[i].definition, activeDefinitions[i]) ||
                    !Same(activeDefinitions[i].id, Snapshot.ActiveQuests[i].QuestId) ||
                    (int)activeItems[i].state != Snapshot.ActiveQuests[i].State ||
                    activeItems[i].start_time != Snapshot.ActiveQuests[i].StartTime) return false;
            return IsLifetimeCurrent();
        }

        /// <summary>Resolve the whole incoming active set before any native write.</summary>
        public bool TryPrepareDefinitions(QuestSnapshot incoming, out QuestDefinition[] definitions)
        {
            definitions = null;
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || incoming == null || !IsStillCurrent()) return false;
            try
            {
                var prepared = new QuestDefinition[incoming.ActiveQuests.Count];
                for (int i = 0; i < prepared.Length; i++)
                {
                    string id = incoming.ActiveQuests[i].QuestId;
                    prepared[i] = balance.GetDataOrNull<QuestDefinition>(id);
                    // Lookup may be patched or hydrate native lookup caches.
                    // All captured saved state and every earlier resolved
                    // definition must still match after each such callback.
                    if (!IsStillCurrent() || !DefinitionMatches(id, prepared[i])) return false;
                    for (int j = 0; j < i; j++)
                        if (!DefinitionMatches(incoming.ActiveQuests[j].QuestId, prepared[j])) return false;
                }
                if (!IsStillCurrent() || !AreDefinitionsCurrent(incoming, prepared)) return false;
                definitions = prepared;
                return true;
            }
            catch (Exception) { return false; }
        }

        // May be used after the caller's known saved-list writes: checks only
        // captured owners and definition registry, not the pre-write quest data.
        public bool AreDefinitionsCurrent(QuestSnapshot incoming, QuestDefinition[] definitions)
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || incoming == null || definitions == null || incoming.ActiveQuests == null ||
                definitions.Length != incoming.ActiveQuests.Count || !IsLifetimeCurrent() || !DefinitionRegistryCurrent()) return false;
            for (int i = 0; i < definitions.Length; i++)
                if (!DefinitionMatches(incoming.ActiveQuests[i].QuestId, definitions[i])) return false;
            return IsLifetimeCurrent();
        }

        private bool DefinitionRegistryCurrent()
        {
            if (!SameItems(questDefinitions, definitionItems)) return false;
            for (int i = 0; i < definitionItems.Length; i++)
                if (!Same(definitionItems[i].id, definitionIds[i])) return false;
            return true;
        }

        private bool DefinitionMatches(string id, QuestDefinition definition) =>
            definition != null && Same(definition.id, id) &&
            definitionsById.TryGetValue(id, out var expected) && ReferenceEquals(definition, expected) &&
            NativeQuestRecordBoundary.TryValidateDefinition(definition, out _);

        private static bool Alive(object value) => !ReferenceEquals(value, null) &&
            (!(value is UnityEngine.Object native) || native != null);

        private static void RequireBound<T>(List<T> source, int maximum)
        {
            if (source == null || source.Count > maximum)
                throw new InvalidOperationException("Native quest list is absent or exceeds the full snapshot bound.");
        }

        private static List<string> Unique(string[] raw)
        {
            var result = new List<string>(raw.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in raw) if (seen.Add(id)) result.Add(id);
            return result;
        }

        private static bool SameItems<T>(List<T> current, T[] expected) where T : class
        {
            if (current == null || current.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++) if (!ReferenceEquals(current[i], expected[i])) return false;
            return true;
        }

        private static bool SameStrings(List<string> current, string[] expected)
        {
            if (current == null || current.Count != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++) if (!Same(current[i], expected[i])) return false;
            return true;
        }

        private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.Ordinal);
    }
}
