using System;
using System.Collections.Generic;
using System.Reflection;
using DungeonGenerator;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Recursive admission of the native map, not a binary-wire validator or a
    /// sender-authority decision. Never use map.wgos: that vanilla property is
    /// recursive. The exact three private lists are the native save contract.
    /// </summary>
    internal static class CampaignMapStateBoundary
    {
        internal const int MaxWgos = 131072;
        internal const int MaxSpawners = 32768;
        internal const int MaxTechDrops = 65536;
        internal const int MaxMobsPerSpawner = 4096;
        internal const int MaxTotalItemNodes = 1048576;
        internal const int MaxTotalTextCharacters = 64 * 1024 * 1024;
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo Wgos = typeof(SerializableGameMap).GetField("_wgos", Fields);
        private static readonly FieldInfo Spawners = typeof(SerializableGameMap).GetField("_spawners", Fields);
        private static readonly FieldInfo TechDrops = typeof(SerializableGameMap).GetField("_tech_drops", Fields);
        private static readonly FieldInfo ResourceKeys = typeof(GameRes).GetField("_res_type", Fields);
        private static readonly FieldInfo ResourceValues = typeof(GameRes).GetField("_res_v", Fields);
        private static readonly FieldInfo SerializedItemData = typeof(Item).GetField("_serialized_data", Fields);

        internal static bool CanUseNativeType(out string error) => CampaignMapStateSchema.EnsureCoverage(out error);

        internal static bool EnsureCoverage(SerializableGameMap map, out string error)
        {
            error = "native campaign map is absent";
            return map != null && CanUseNativeType(out error) &&
                CampaignMapStateSchema.ValidateNativeType(typeof(SerializableGameMap), map.GetType(), out error);
        }

        internal static bool TryValidateWgo(SerializableWGO value, out string error)
        {
            return TryValidateWgo(value, new ItemBudget(), out error);
        }

        private static bool TryValidateWgo(SerializableWGO value, ItemBudget budget,
            out string error, bool allowEmptyIdentity = false)
        {
            // Old JSON maps carry item_data instead of a binary native Item.
            // Admit the entire representation without executing Unity callbacks.
            string legacy = value.item_data;
            value.item_data = null;
            bool valid = allowEmptyIdentity
                ? NativeSerializableWgoBoundary.TryValidateColdTemplatePlaceholder(value, out error)
                : NativeSerializableWgoBoundary.TryValidateForInstall(value, out error);
            if (!valid) return false;
            if (!string.IsNullOrEmpty(legacy) && !BoundedItemJson.TryValidate(legacy,
                    ItemOwnershipContext.CampaignWorldState, out error)) return false;
            value.item_data = legacy;
            return budget.AddWgo(value, out error);
        }

        internal static bool TryCaptureInitialTemplateLists(SerializableGameMap map,
            out List<SerializableWGO> wgos,
            out List<MobSpawner.SerializableSpawner> spawners,
            out List<SerializedTechPointDrop> drops, out string error)
        {
            wgos = null;
            spawners = null;
            drops = null;
            if (!EnsureCoverage(map, out error)) return false;
            try
            {
                wgos = (List<SerializableWGO>)Wgos.GetValue(map);
                spawners = (List<MobSpawner.SerializableSpawner>)Spawners.GetValue(map);
                drops = (List<SerializedTechPointDrop>)TechDrops.GetValue(map);
                if (wgos == null || spawners == null)
                { error = "cold initial-template WGO or spawner list is missing"; return false; }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                wgos = null;
                spawners = null;
                drops = null;
                error = "cold initial-template map lists could not be pinned";
                return false;
            }
        }

        internal static bool TryCaptureRestoreLists(SerializableGameMap map,
            out List<SerializableWGO> wgos,
            out List<MobSpawner.SerializableSpawner> spawners, out string error)
        {
            wgos = null;
            spawners = null;
            if (!EnsureCoverage(map, out error)) return false;
            try
            {
                wgos = (List<SerializableWGO>)Wgos.GetValue(map);
                spawners = (List<MobSpawner.SerializableSpawner>)Spawners.GetValue(map);
                if (wgos == null || spawners == null)
                { error = "native restore WGO or spawner list is missing"; return false; }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                wgos = null;
                spawners = null;
                error = "native restore lists could not be pinned";
                return false;
            }
        }

        /// <summary>
        /// Removes only null/empty identities from one authorized cold native
        /// capture. Every source row, including discarded placeholders, is
        /// validated and charged to the same whole-map budgets first.
        /// </summary>
        internal static bool TryNormalizeColdInitialTemplateWgos(
            SerializableGameMap map, List<SerializableWGO> expectedWgos,
            List<MobSpawner.SerializableSpawner> expectedSpawners,
            List<SerializedTechPointDrop> expectedDrops, Func<bool> canPublish,
            out string error)
        {
            error = "cold initial-template continuation is unavailable";
            try
            {
                if (canPublish == null || !canPublish()) return false;
                if (!TryCaptureInitialTemplateLists(map, out var wgos,
                        out var spawners, out var drops, out error)) return false;
                if (!ReferenceEquals(wgos, expectedWgos) ||
                    !ReferenceEquals(spawners, expectedSpawners) ||
                    !ReferenceEquals(drops, expectedDrops))
                { error = "native SaveSceneToMe replaced a pinned campaign map list"; return false; }
                if (wgos.Count > MaxWgos || spawners.Count > MaxSpawners ||
                    (drops?.Count ?? 0) > MaxTechDrops)
                { error = "cold initial-template map lists exceed their bounds"; return false; }

                SerializableWGO[] originalWgos = wgos.ToArray();
                MobSpawner.SerializableSpawner[] originalSpawners = spawners.ToArray();
                SerializedTechPointDrop[] originalDrops = drops?.ToArray();
                var retained = new List<SerializableWGO>(originalWgos.Length);
                var budget = new ItemBudget();
                for (int i = 0; i < originalWgos.Length; i++)
                {
                    SerializableWGO value = originalWgos[i];
                    bool placeholder = value.obj_id == null || value.obj_id.Length == 0;
                    if (!TryValidateWgo(value, budget, out error,
                            allowEmptyIdentity: placeholder))
                    { error = "cold initial-template WGO[" + i + "]: " + error; return false; }
                    if (!placeholder) retained.Add(value);
                }
                for (int i = 0; i < originalSpawners.Length; i++)
                {
                    MobSpawner.SerializableSpawner value = originalSpawners[i];
                    if (!TryValidateSpawner(value, out error) ||
                        !budget.AddText(value.custom_tag) || !budget.AddText(value.spawner_id))
                    { error = "cold initial-template spawner[" + i + "]: " + error; return false; }
                }
                if (originalDrops != null)
                    for (int i = 0; i < originalDrops.Length; i++)
                        if (!TryValidateTechDrop(originalDrops[i], out error))
                        { error = "cold initial-template technology drop[" + i + "]: " + error; return false; }

                // The predicate is passive and runs after full validation but
                // immediately before the sole list-reference publication.
                if (!canPublish())
                { error = "cold initial-template context changed before publication"; return false; }
                if (!ReferenceEquals(Wgos.GetValue(map), expectedWgos) ||
                    !ReferenceEquals(Spawners.GetValue(map), expectedSpawners) ||
                    !ReferenceEquals(TechDrops.GetValue(map), expectedDrops) ||
                    !Same(wgos, originalWgos) || !Same(spawners, originalSpawners) ||
                    !Same(drops, originalDrops))
                { error = "native initial-map capture changed during passive validation"; return false; }
                Wgos.SetValue(map, retained);
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "cold initial-template map could not be normalized safely";
                return false;
            }
        }

        internal static bool TryValidate(SerializableGameMap map, out string error)
        {
            try
            {
                if (!EnsureCoverage(map, out error)) return false;
                return ValidateLists((List<SerializableWGO>)Wgos.GetValue(map),
                    (List<MobSpawner.SerializableSpawner>)Spawners.GetValue(map),
                    (List<SerializedTechPointDrop>)TechDrops.GetValue(map), out error);
            }
            catch (Exception) { error = "native campaign map could not be admitted safely"; return false; }
        }

        internal static bool TryValidateSpawner(MobSpawner.SerializableSpawner spawner, out string error)
        {
            error = string.Empty;
            if (!CampaignMapStateSchema.ValidateNativeType(typeof(MobSpawner.SerializableSpawner),
                    spawner.GetType(), out error) || spawner.coords == null ||
                !CampaignMapStateSchema.ValidateNativeType(typeof(IntVector2), spawner.coords.GetType(), out error) ||
                spawner.mobs == null || spawner.mobs.Count > MaxMobsPerSpawner || !Finite(spawner.chance_to_spawn) ||
                (spawner.custom_tag?.Length ?? 0) > WgoStateSchema.MaxBytes ||
                (spawner.spawner_id?.Length ?? 0) > WgoStateSchema.MaxBytes)
            { if (string.IsNullOrEmpty(error)) error = "native spawner has missing or invalid state"; return false; }
            return true;
        }

        internal static bool TryValidateTechDrop(SerializedTechPointDrop drop, out string error)
        {
            error = string.Empty;
            if (drop == null || !CampaignMapStateSchema.ValidateNativeType(
                    typeof(SerializedTechPointDrop), drop.GetType(), out error) ||
                !Finite(drop.pos.x) || !Finite(drop.pos.y) || !Enum.IsDefined(typeof(TechPointsSpawner.Type), drop.type))
            {
                if (string.IsNullOrEmpty(error)) error = "native technology drop has missing, unclassified or invalid state";
                return false;
            }
            return true;
        }

        private static bool ValidateLists(List<SerializableWGO> wgos,
            List<MobSpawner.SerializableSpawner> spawners, List<SerializedTechPointDrop> drops,
            out string error)
        {
            error = string.Empty;
            if (wgos == null || spawners == null || wgos.Count > MaxWgos ||
                spawners.Count > MaxSpawners || (drops?.Count ?? 0) > MaxTechDrops)
            { error = "native campaign map lists are missing or exceed their bounds"; return false; }
            var budget = new ItemBudget();
            for (int i = 0; i < wgos.Count; i++)
            {
                SerializableWGO wgo = wgos[i];
                if (!TryValidateWgo(wgo, budget, out error))
                { error = "map WGO[" + i + "]: " + error; return false; }
            }
            for (int i = 0; i < spawners.Count; i++)
            {
                var spawner = spawners[i];
                if (!TryValidateSpawner(spawner, out error) || !budget.AddText(spawner.custom_tag) ||
                    !budget.AddText(spawner.spawner_id))
                { error = "map spawner[" + i + "] has unclassified, missing or invalid state: " + error; return false; }
                // Do not invent positive-ID or probability domains: native
                // initial maps use -1 and zero identity/default values.
            }
            if (drops != null)
                for (int i = 0; i < drops.Count; i++)
                {
                    var drop = drops[i];
                    if (!TryValidateTechDrop(drop, out error))
                    { error = "map technology drop[" + i + "] has unclassified or invalid state: " + error; return false; }
                }
            return true;
        }

        // Legacy preparation never edits individual entries as it proceeds: one
        // late corrupt entry or a native callback failure leaves all lists intact.
        internal static bool TryPrepareForRestore(SerializableGameMap map, out string error,
            Func<bool> canPublish = null)
        {
            error = "native campaign map preparation lost its continuation";
            try
            {
                if (canPublish != null && !canPublish()) return false;
                if (!TryValidate(map, out error)) return false;
                var wgos = (List<SerializableWGO>)Wgos.GetValue(map);
                var spawners = (List<MobSpawner.SerializableSpawner>)Spawners.GetValue(map);
                var drops = (List<SerializedTechPointDrop>)TechDrops.GetValue(map);
                var originalWgos = wgos.ToArray();
                var originalSpawners = spawners.ToArray();
                var originalDrops = drops?.ToArray();
                var prepared = new List<SerializableWGO>(originalWgos.Length);
                bool changed = drops == null;
                foreach (var source in originalWgos)
                {
                    var candidate = source;
                    if (!string.IsNullOrEmpty(candidate.item_data))
                    {
                        if (!BoundedItemJson.TryDeserialize(candidate.item_data, false,
                                ItemOwnershipContext.CampaignWorldState, out var item, out error)) return false;
                        candidate.item = item;
                        candidate.item_data = null;
                        changed = true;
                    }
                    prepared.Add(candidate);
                }
                if (!ReferenceEquals(Wgos.GetValue(map), wgos) || !ReferenceEquals(Spawners.GetValue(map), spawners) ||
                    !ReferenceEquals(TechDrops.GetValue(map), drops) || !Same(wgos, originalWgos) ||
                    !Same(spawners, originalSpawners) || !Same(drops, originalDrops))
                { error = "native campaign map was replaced during preparation"; return false; }
                // Repeat pure recursive admission after possible Unity callbacks;
                // nested reference state is not assumed immutable.
                if (canPublish != null && !canPublish())
                { error = "native campaign map preparation was superseded"; return false; }
                if (!ReferenceEquals(Wgos.GetValue(map), wgos) || !ReferenceEquals(Spawners.GetValue(map), spawners) ||
                    !ReferenceEquals(TechDrops.GetValue(map), drops) || !Same(wgos, originalWgos) ||
                    !Same(spawners, originalSpawners) || !Same(drops, originalDrops))
                { error = "native campaign map was replaced at preparation publication"; return false; }
                if (!TryValidate(map, out error) || !ValidateLists(prepared, spawners, drops, out error)) return false;
                if (changed)
                {
                    Wgos.SetValue(map, prepared);
                    if (drops == null) TechDrops.SetValue(map, new List<SerializedTechPointDrop>());
                }
                return true;
            }
            catch (Exception) { error = "native campaign map preparation failed"; return false; }
        }

        // Used by native capture/decode wrappers: the target is not cleared by
        // an unverified native operation. Field writes below invoke no callbacks.
        internal static bool TryPublishCandidate(SerializableGameMap target, SerializableGameMap staged,
            Func<bool> canPublish, out string error)
        {
            return TryPublishCandidate(target, staged, canPublish, canPublish,
                out error);
        }

        internal static bool TryPublishCandidate(SerializableGameMap target,
            SerializableGameMap staged, Func<bool> canPublish,
            Func<bool> canPublishAfterCandidateValidation, out string error)
        {
            return TryPublishCandidateCore(target, staged, canPublish,
                canPublishAfterCandidateValidation, null, out error);
        }

        internal static bool TryPublishCandidate(SerializableGameMap target,
            SerializableGameMap staged, Func<bool> canPublish,
            Func<bool> canPublishAfterFullAdmission,
            Func<bool> canPublishCallbackFreeImmediatelyBeforePublication,
            out string error)
        {
            if (canPublishCallbackFreeImmediatelyBeforePublication == null)
            {
                error = "native campaign map publication has no callback-free final continuation";
                return false;
            }
            return TryPublishCandidateCore(target, staged, canPublish,
                canPublishAfterFullAdmission,
                canPublishCallbackFreeImmediatelyBeforePublication, out error);
        }

        private static bool TryPublishCandidateCore(SerializableGameMap target,
            SerializableGameMap staged, Func<bool> canPublish,
            Func<bool> canPublishAfterFullAdmission,
            Func<bool> canPublishCallbackFreeImmediatelyBeforePublication,
            out string error)
        {
            error = "native campaign map publication lost its continuation";
            try
            {
                if (ReferenceEquals(target, staged) || canPublish == null ||
                    canPublishAfterFullAdmission == null || !canPublish()) return false;
                if (!EnsureCoverage(target, out error) || !TryValidate(staged, out error)) return false;
                var wgos = new List<SerializableWGO>((List<SerializableWGO>)Wgos.GetValue(staged));
                var spawners = new List<MobSpawner.SerializableSpawner>((List<MobSpawner.SerializableSpawner>)Spawners.GetValue(staged));
                var originalDrops = (List<SerializedTechPointDrop>)TechDrops.GetValue(staged);
                var drops = originalDrops == null ? null : new List<SerializedTechPointDrop>(originalDrops);
                if (!EnsureCoverage(target, out error) ||
                    !ValidateListsForPublication(wgos, spawners, drops, out error)) return false;
                if (!canPublishAfterFullAdmission()) { error = "native campaign map publication was superseded"; return false; }
                // Full admission may inspect callback-capable native state. It
                // can also expose shared nested Item references to mutation, so
                // validate those references again after the callback returns.
                if (!EnsureCoverage(target, out error) ||
                    !ValidateListsForPublication(wgos, spawners, drops, out error)) return false;
                // The H1 capture path supplies a passive exact-scope predicate
                // after nested validation. It must not repeat full admission or
                // mutate the records that were just validated.
                if (canPublishCallbackFreeImmediatelyBeforePublication != null &&
                    !canPublishCallbackFreeImmediatelyBeforePublication())
                { error = "native campaign map publication was superseded"; return false; }
                Wgos.SetValue(target, wgos);
                Spawners.SetValue(target, spawners);
                TechDrops.SetValue(target, drops);
                return true;
            }
            catch (Exception) { error = "native campaign map publication failed"; return false; }
        }

        // Diagnostics only: how often map publication validated its candidate
        // lists and how long those validations took in total.
        internal static long PublicationListValidationCalls;
        internal static long PublicationListValidationElapsedStopwatchTicks;

        /// <summary>
        /// Validates the candidate lists again before publication. The native
        /// capture handed over objects that admission already inspected, but
        /// nested references were reachable in between, so nothing is
        /// published on the earlier verdict alone.
        /// </summary>
        private static bool ValidateListsForPublication(List<SerializableWGO> wgos,
            List<MobSpawner.SerializableSpawner> spawners,
            List<SerializedTechPointDrop> drops, out string error)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try { return ValidateLists(wgos, spawners, drops, out error); }
            finally
            {
                System.Threading.Interlocked.Increment(
                    ref PublicationListValidationCalls);
                System.Threading.Interlocked.Add(
                    ref PublicationListValidationElapsedStopwatchTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - started);
            }
        }

        private static bool Same<T>(List<T> current, T[] original)
        {
            if (current == null || original == null) return current == null && original == null;
            if (current.Count != original.Length) return false;
            for (int i = 0; i < original.Length; i++)
                if (!EqualityComparer<T>.Default.Equals(current[i], original[i])) return false;
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class ItemBudget
        {
            private int nodes;
            private long text;
            internal bool AddText(string value)
            {
                if ((value?.Length ?? 0) > WgoStateSchema.MaxBytes) return false;
                text += value?.Length ?? 0;
                return text <= MaxTotalTextCharacters;
            }
            internal bool AddWgo(SerializableWGO wgo, out string error)
            {
                error = "map item or text budget exceeded";
                if (!WgoStateSchema.VisitNativeText(wgo, typeof(SerializableWGO), AddText)) return false;
                if (!AddItem(wgo.item, out error)) return false;
                if (wgo.craft.cur_craft_items_used != null)
                    foreach (var item in wgo.craft.cur_craft_items_used)
                        if (!AddItem(item, out error)) return false;
                return true;
            }
            private bool AddItem(Item root, out string error)
            {
                error = string.Empty;
                if (root == null) return true;
                var pending = new Stack<Item>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    Item item = pending.Pop();
                    if (++nodes > MaxTotalItemNodes || !AddText(item.id) || !AddText(item.sub_name) ||
                        !AddText(item.drop_zone_id) || !AddText((string)SerializedItemData.GetValue(item)))
                    { error = "map item or text budget exceeded"; return false; }
                    if (item.multiquality_items != null)
                    {
                        if (item.multiquality_items.Count > MaxMobsPerSpawner)
                        { error = "map item multiquality list exceeds its bound"; return false; }
                        foreach (string id in item.multiquality_items)
                            if (!AddText(id)) { error = "map item text budget exceeded"; return false; }
                    }
                    GameRes bag = item.GetParams();
                    var keys = (List<string>)ResourceKeys.GetValue(bag);
                    var values = (List<float>)ResourceValues.GetValue(bag);
                    if (keys == null || values == null || keys.Count != values.Count || keys.Count > ItemParameterAtomPolicy.MaxParameterAtoms ||
                        !Finite(bag.hp) || !Finite(bag.money) || !Finite(bag.progress) || !Finite(bag.durability))
                    { error = "map item resource vectors or dedicated scalars are invalid"; return false; }
                    var distinct = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < keys.Count; i++)
                        if (string.IsNullOrWhiteSpace(keys[i]) || !distinct.Add(keys[i]) || !AddText(keys[i]) || !Finite(values[i]))
                        { error = "map item resource atom is empty, duplicated or non-finite"; return false; }
                    // The existing native Item gate has already bounded depth,
                    // children and cycles. Count every occurrence, including
                    // vanilla repeated empty slot references, across the map.
                    if (item.inventory != null) foreach (Item child in item.inventory) pending.Push(child);
                    if (item.secondary_inventory != null) foreach (Item child in item.secondary_inventory) if (child != null) pending.Push(child);
                }
                return true;
            }
        }
    }
}
