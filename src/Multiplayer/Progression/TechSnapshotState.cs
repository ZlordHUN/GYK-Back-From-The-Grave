using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Captures exact native progression targets and publishes only a fully
    /// detached replacement. Session authority belongs to the caller; this
    /// adapter never unlocks a technology or runs a script. Audited mixed perk
    /// deltas publish with membership while preserving non-perk resources.
    /// </summary>
    internal sealed class TechSnapshotState
    {
        private static readonly FieldInfo BlacklistField = typeof(GameLogics)
            .GetField("_black_list", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly AccessTools.FieldRef<GameLogics, List<string>> BlacklistAccess =
            CreateBlacklistAccess();
        private static readonly FieldInfo LogicsField = typeof(GameLogics)
            .GetField("_logics", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo LogicIdField = typeof(LogicData)
            .GetField("id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo NextExecutionField = typeof(LogicData)
            .GetField("_next_execution_time", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo StartedField = typeof(LogicData)
            .GetField("_started", BindingFlags.Instance |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly GameSave save;
        private readonly GameLogics gameLogics;
        private readonly List<string>[] sourceLists;
        private readonly List<int> sourceBranches;
        private readonly List<LogicData> sourceLogics;
        private readonly string[][] strings;
        private readonly int[] branches;
        private readonly TechSnapshotTimer[] timers;
        private readonly bool timersOmitted;
        private readonly bool globalCraftControl;

        private TechSnapshotState(
            GameSave save, GameLogics gameLogics, List<string>[] sourceLists,
            List<int> sourceBranches, List<LogicData> sourceLogics,
            string[][] strings, int[] branches, TechSnapshotTimer[] timers, bool timersOmitted,
            bool globalCraftControl)
        {
            this.globalCraftControl = globalCraftControl;
            this.timersOmitted = timersOmitted;
            this.save = save;
            this.gameLogics = gameLogics;
            this.sourceLists = sourceLists;
            this.sourceBranches = sourceBranches;
            this.sourceLogics = sourceLogics;
            this.strings = strings;
            this.branches = branches;
            this.timers = timers;
        }

        /// <summary>One timer row a member may update: the local row and the host's values.</summary>
        private readonly struct TimerWrite
        {
            public TimerWrite(LogicData row, float nextExecutionTime, bool started)
            {
                Row = row;
                NextExecutionTime = nextExecutionTime;
                Started = started;
            }

            public LogicData Row { get; }
            public float NextExecutionTime { get; }
            public bool Started { get; }
        }

        public static bool TryCapture(
            GameSave save, out TechSnapshotState capture, out string error)
        {
            capture = null;
            try
            {
                if (!TechSnapshotCodec.EnsureWireFieldCoverage())
                {
                    error = "technology snapshot record fields are not fully classified";
                    return false;
                }
                if (!CampaignSaveFieldBoundary.EnsureCoverage(save))
                {
                    error = "campaign save fields are not fully classified";
                    return false;
                }
                if (save == null || save.game_logics == null ||
                    !HasBlacklistField())
                {
                    error = "technology state or its native blacklist field is unavailable";
                    return false;
                }

                GameLogics gameLogics = save.game_logics;
                if (!DungeonLogicStateBoundary.TryValidateLogics(gameLogics, out error))
                    return false;
                List<string>[] sourceLists = GetLists(save, gameLogics);
                List<int> sourceBranches = save.unlocked_tech_branches;
                if (!TryFreeze(sourceLists, sourceBranches,
                        out string[][] strings, out int[] branches))
                {
                    error = "technology state is incomplete or exceeds its bounds";
                    return false;
                }
                List<LogicData> sourceLogics = LogicsField.GetValue(gameLogics) as List<LogicData>;
                if (!TryFreezeTimers(gameLogics, out TechSnapshotTimer[] timers, out bool timersOmitted))
                {
                    error = "native timer list is absent";
                    return false;
                }

                var candidate = new TechSnapshotState(save, gameLogics,
                    sourceLists, sourceBranches, sourceLogics, strings, branches, timers, timersOmitted,
                    save.has_global_craft_control);
                if (!candidate.IsStillCurrent(save))
                {
                    error = "technology state changed during capture";
                    return false;
                }
                capture = candidate;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "technology state could not be captured completely";
                return false;
            }
        }

        public IList<string>[] CopyStringLists()
        {
            var copies = new IList<string>[strings.Length];
            for (int index = 0; index < copies.Length; index++)
                copies[index] = new List<string>(strings[index]);
            return copies;
        }

        public IList<int> CopyBranches() => new List<int>(branches);

        public TechSnapshotTimer[] CopyTimers() => (TechSnapshotTimer[])timers.Clone();

        /// <summary>True when the timer rows did not fit the slot and the slot is captured empty.</summary>
        public bool TimersOmitted => timersOmitted;

        /// <summary>The save's global craft control flag at capture; sent as frame version 4.</summary>
        public bool GlobalCraftControl => globalCraftControl;

        public bool IsStillCurrent(GameSave candidate)
        {
            try
            {
                if (!TechSnapshotCodec.EnsureWireFieldCoverage() ||
                    !CampaignSaveFieldBoundary.EnsureCoverage(candidate) ||
                    !DungeonLogicStateBoundary.TryValidateLogics(gameLogics, out _) ||
                    !ReferenceEquals(candidate, save) ||
                    !ReferenceEquals(candidate.game_logics, gameLogics) ||
                    !ReferenceEquals(candidate.unlocked_tech_branches, sourceBranches))
                    return false;

                List<string>[] currentLists = GetLists(candidate, gameLogics);
                for (int listIndex = 0; listIndex < sourceLists.Length; listIndex++)
                {
                    List<string> current = currentLists[listIndex];
                    string[] captured = strings[listIndex];
                    if (!ReferenceEquals(current, sourceLists[listIndex]) ||
                        current.Count != captured.Length)
                        return false;
                    for (int index = 0; index < captured.Length; index++)
                        if (!string.Equals(current[index], captured[index],
                                StringComparison.Ordinal))
                            return false;
                }
                if (sourceBranches.Count != branches.Length)
                    return false;
                for (int index = 0; index < branches.Length; index++)
                    if (sourceBranches[index] != branches[index])
                        return false;
                if (!HasSameTimers(timers) || candidate.has_global_craft_control != globalCraftControl)
                    return false;
                return TechSnapshotCodec.EnsureWireFieldCoverage();
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool TryInstall(
            GameSave save, TechSnapshot snapshot, Func<bool> isCurrent,
            out string error)
        {
            return TryInstall(save, snapshot, isCurrent, out _, out error);
        }

        public static bool TryInstall(
            GameSave save, TechSnapshot snapshot, Func<bool> isCurrent,
            out bool changed, out string error)
        {
            // Membership-only callers cannot silently discard a mixed delta.
            return TryInstall(save, snapshot, null, isCurrent, out changed, out error);
        }

        public static bool TryInstall(
            GameSave save, TechSnapshot snapshot, Item characterItem, Func<bool> isCurrent,
            out bool changed, out string error)
        {
            return TryInstallSnapshot(save, snapshot, characterItem, isCurrent,
                out changed, out _, out error);
        }

        /// <summary>
        /// Publishes a technology snapshot and its timer slot together. A timer
        /// row is written only when the local save already holds the same id; an
        /// unknown id is counted in <paramref name="unknownTimerRows"/> and skipped.
        /// Rows are never created, and process-local fields are never touched.
        /// </summary>
        public static bool TryInstallSnapshot(
            GameSave save, TechSnapshot snapshot, Item characterItem, Func<bool> isCurrent,
            out bool changed, out int unknownTimerRows, out string error)
        {
            changed = false;
            unknownTimerRows = 0;
            if (snapshot == null || isCurrent == null)
            {
                error = "technology snapshot or its authorization check is unavailable";
                return false;
            }
            if (!TechSnapshotCodec.EnsureWireFieldCoverage())
            {
                error = "technology snapshot record fields are not fully classified";
                return false;
            }
            if (!TryCapture(save, out TechSnapshotState baseline, out error))
                return false;
            if (!baseline.TryPlanTimerWrites(snapshot.CopyTimers(), out List<TimerWrite> timerWrites,
                    out unknownTimerRows, out error))
                return false;

            try
            {
                var replacements = new List<string>[TechSnapshotCodec.StringListCount];
                for (int index = 0; index < replacements.Length; index++)
                    replacements[index] = snapshot.CopyStrings(index);
                List<int> replacementBranches = snapshot.CopyBranches();
                if (!TryFreeze(replacements, replacementBranches, out _, out _))
                {
                    error = "technology snapshot is incomplete or exceeds its bounds";
                    return false;
                }

                if (!CampaignPerkDelta.TryCreate(baseline.strings[TechSnapshotCodec.UnlockedPerks],
                        replacements[TechSnapshotCodec.UnlockedPerks], out var delta, out error))
                    return false;
                GameRes characterResources = delta.HasMixedChange ? characterItem?.GetParams() : null;
                if (!PerkBonusProjection.TryPrepare(characterResources, delta,
                        out var projection, out error))
                    return false;

                // Resolve every potentially failing field-ref operation before
                // authorization or publication. Keep the GameRes object itself:
                // other game systems may retain references to this mixed root.
                ref List<string> blacklist = ref BlacklistAccess(baseline.gameLogics);
                List<string> unusedTypes = null;
                List<float> unusedValues = null;
                ref List<string> resourceTypes = ref (projection.HasResourceChanges
                    ? ref PerkBonusProjection.TypesField(characterResources) : ref unusedTypes);
                ref List<float> resourceValues = ref (projection.HasResourceChanges
                    ? ref PerkBonusProjection.ValuesField(characterResources) : ref unusedValues);

                // The caller may consult native session state here. It must
                // authorize this exact save, actor, host, epoch and sequence.
                // Check targets and contents again after that callback so a
                // reentrant replacement cannot be overwritten by this attempt.
                if (!projection.IsStillCurrent() || !isCurrent() ||
                    !TechSnapshotCodec.EnsureWireFieldCoverage() ||
                    !baseline.IsStillCurrent(save) || !projection.IsStillCurrent(false) ||
                    (projection.HasResourceChanges &&
                        !ReferenceEquals(characterItem.GetParams(), characterResources)) ||
                    !TechSnapshotCodec.EnsureWireFieldCoverage())
                {
                    error = "technology snapshot no longer targets the current state";
                    return false;
                }

                // Periodic complete refreshes still pass every authority and
                // baseline check, but identical values need no native writes or
                // expensive dependent-state rebuild by the caller.
                bool techChanged = !baseline.HasSameContents(replacements, replacementBranches);
                bool timersChanged = HasChangedTimers(timerWrites);
                // A version 3 frame carries no flag: the local value is kept.
                bool? flag = snapshot.GetGlobalCraftControl();
                bool flagChanged = flag.HasValue && flag.Value != baseline.GlobalCraftControl;
                if (!techChanged && !timersChanged && !flagChanged)
                {
                    error = string.Empty;
                    return true;
                }

                // All preparation, lookups and callbacks are finished. Only
                // already-acquired field refs and plain fields are assigned in
                // this synchronous Unity-thread publication block.
                if (techChanged)
                {
                    if (projection.HasResourceChanges)
                    {
                        resourceTypes = projection.ReplacementTypes;
                        resourceValues = projection.ReplacementValues;
                    }
                    blacklist = replacements[TechSnapshotCodec.GameLogicBlacklist];
                    save.unlocked_techs = replacements[TechSnapshotCodec.UnlockedTechs];
                    save.unlocked_crafts = replacements[TechSnapshotCodec.UnlockedCrafts];
                    save.locked_crafts = replacements[TechSnapshotCodec.LockedCrafts];
                    save.unlocked_works = replacements[TechSnapshotCodec.UnlockedWorks];
                    save.unlocked_phrases = replacements[TechSnapshotCodec.UnlockedPhrases];
                    // The local character's stat custody is pinned to this exact
                    // list. Keep it when the perks themselves did not change; a
                    // changed list is handed to the custody by the caller.
                    if (!baseline.HasSameList(TechSnapshotCodec.UnlockedPerks,
                            replacements[TechSnapshotCodec.UnlockedPerks]))
                        save.unlocked_perks = replacements[TechSnapshotCodec.UnlockedPerks];
                    save.black_list_of_phrases = replacements[TechSnapshotCodec.BlacklistedPhrases];
                    save.completed_one_time_crafts = replacements[TechSnapshotCodec.CompletedOneTimeCrafts];
                    save.revealed_techs = replacements[TechSnapshotCodec.RevealedTechs];
                    save.visible_techs = replacements[TechSnapshotCodec.VisibleTechs];
                    save.unlocked_tech_branches = replacementBranches;
                    changed = true;
                }
                if (flagChanged)
                {
                    save.has_global_craft_control = flag.Value;
                    changed = true;
                }
                foreach (TimerWrite write in timerWrites)
                {
                    NextExecutionField.SetValue(write.Row, write.NextExecutionTime);
                    StartedField.SetValue(write.Row, write.Started);
                }
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "technology snapshot was rejected before progression publication";
                return false;
            }
        }

        /// <summary>
        /// Encodes a capture. When the timer rows do not fit the frame budget, the
        /// slot is sent empty and every other slot is kept.
        /// <paramref name="timersOmitted"/> is true when that happened, or when the
        /// capture itself omitted the rows.
        /// </summary>
        internal static bool TryEncodeCapture(ulong lobby, ulong host, ulong epoch, ulong sequence,
            TechSnapshotState capture, out byte[] payload, out bool timersOmitted)
        {
            payload = null;
            timersOmitted = capture.TimersOmitted;
            TechSnapshotTimer[] timers = capture.CopyTimers();
            if (TechSnapshotCodec.TryEncode(lobby, host, epoch, sequence, capture.CopyStringLists(),
                    capture.CopyBranches(), timers, capture.GlobalCraftControl, out payload))
                return true;
            if (timers.Length == 0 || !TechSnapshotCodec.TryEncode(lobby, host, epoch, sequence,
                    capture.CopyStringLists(), capture.CopyBranches(), new TechSnapshotTimer[0],
                    capture.GlobalCraftControl, out payload))
            {
                payload = null;
                return false;
            }
            timersOmitted = true;
            return true;
        }

        /// <summary>
        /// Matches the host's timer rows to this save's rows by id. Only a row
        /// this save already holds can be written; an unknown id is counted and
        /// skipped. Runs before any callback, so it touches no native state.
        /// </summary>
        private bool TryPlanTimerWrites(TechSnapshotTimer[] source, out List<TimerWrite> writes,
            out int unknown, out string error)
        {
            writes = null;
            unknown = 0;
            error = "native timer rows are unavailable";
            try
            {
                if (!ReferenceEquals(LogicsField.GetValue(gameLogics), sourceLogics) || sourceLogics == null)
                    return false;
                var rows = new Dictionary<string, LogicData>(StringComparer.Ordinal);
                foreach (LogicData row in sourceLogics)
                {
                    string id = LogicIdField.GetValue(row) as string;
                    if (id == null || rows.ContainsKey(id))
                    {
                        // Rows this save cannot match get no write: the member keeps
                        // its own timers, and the rest of the snapshot still installs.
                        writes = new List<TimerWrite>();
                        unknown = 0;
                        error = string.Empty;
                        return true;
                    }
                    rows.Add(id, row);
                }
                var planned = new List<TimerWrite>(source.Length);
                foreach (TechSnapshotTimer timer in source)
                {
                    if (rows.TryGetValue(timer.Id, out LogicData row))
                        planned.Add(new TimerWrite(row, timer.NextExecutionTime, timer.Started));
                    else
                        unknown++;
                }
                writes = planned;
                error = string.Empty;
                return true;
            }
            catch (Exception)
            {
                error = "native timer rows could not be matched safely";
                return false;
            }
        }

        private static bool HasChangedTimers(List<TimerWrite> writes)
        {
            foreach (TimerWrite write in writes)
            {
                float current = (float)NextExecutionField.GetValue(write.Row);
                bool started = (bool)StartedField.GetValue(write.Row);
                if (TechSnapshotCodec.SingleBits(current) != TechSnapshotCodec.SingleBits(write.NextExecutionTime) ||
                    started != write.Started)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Reads the native timer rows. A table the slot cannot carry (more rows
        /// than the bound, or an unusable or repeated id) does not fail the
        /// capture: the slot is captured empty and <paramref name="omitted"/> is
        /// true. Only a missing native list fails.
        /// </summary>
        private static bool TryFreezeTimers(GameLogics gameLogics, out TechSnapshotTimer[] timers, out bool omitted)
        {
            timers = null;
            omitted = false;
            List<LogicData> logics = LogicsField.GetValue(gameLogics) as List<LogicData>;
            if (logics == null)
                return false;
            if (logics.Count > TechSnapshotCodec.MaxTimerRows)
                return Omit(out timers, out omitted);
            try
            {
                var frozen = new TechSnapshotTimer[logics.Count];
                var ids = new HashSet<string>(StringComparer.Ordinal);
                for (int index = 0; index < logics.Count; index++)
                {
                    LogicData row = logics[index];
                    string id = row == null ? null : LogicIdField.GetValue(row) as string;
                    if (id == null || StrictUtf8.GetByteCount(id) > TechSnapshotCodec.MaxTimerIdBytes ||
                        !ids.Add(id))
                        return Omit(out timers, out omitted);
                    frozen[index] = new TechSnapshotTimer(id,
                        (float)NextExecutionField.GetValue(row), (bool)StartedField.GetValue(row));
                }
                timers = frozen;
                return true;
            }
            catch (Exception)
            {
                return Omit(out timers, out omitted);
            }
        }

        private static bool Omit(out TechSnapshotTimer[] timers, out bool omitted)
        {
            timers = new TechSnapshotTimer[0];
            omitted = true;
            return true;
        }

        private bool HasSameTimers(TechSnapshotTimer[] captured)
        {
            if (!ReferenceEquals(LogicsField.GetValue(gameLogics), sourceLogics) ||
                !TryFreezeTimers(gameLogics, out TechSnapshotTimer[] live, out _) || live.Length != captured.Length)
                return false;
            for (int index = 0; index < live.Length; index++)
            {
                if (!string.Equals(live[index].Id, captured[index].Id, StringComparison.Ordinal) ||
                    TechSnapshotCodec.SingleBits(live[index].NextExecutionTime) !=
                        TechSnapshotCodec.SingleBits(captured[index].NextExecutionTime) ||
                    live[index].Started != captured[index].Started)
                    return false;
            }
            return true;
        }

        private bool HasSameList(int listIndex, List<string> candidate)
        {
            string[] captured = strings[listIndex];
            if (candidate == null || candidate.Count != captured.Length)
                return false;
            for (int index = 0; index < captured.Length; index++)
                if (!string.Equals(candidate[index], captured[index], StringComparison.Ordinal))
                    return false;
            return true;
        }

        private bool HasSameContents(List<string>[] lists, List<int> candidateBranches)
        {
            for (int listIndex = 0; listIndex < strings.Length; listIndex++)
            {
                string[] captured = strings[listIndex];
                List<string> candidate = lists[listIndex];
                if (candidate.Count != captured.Length)
                    return false;
                for (int index = 0; index < captured.Length; index++)
                    if (!string.Equals(candidate[index], captured[index], StringComparison.Ordinal))
                        return false;
            }
            if (candidateBranches.Count != branches.Length)
                return false;
            for (int index = 0; index < branches.Length; index++)
                if (candidateBranches[index] != branches[index])
                    return false;
            return true;
        }

        private static bool HasBlacklistField()
        {
            return BlacklistField != null &&
                BlacklistField.FieldType == typeof(List<string>) &&
                !BlacklistField.IsStatic && !BlacklistField.IsInitOnly && BlacklistAccess != null;
        }

        private static AccessTools.FieldRef<GameLogics, List<string>> CreateBlacklistAccess()
        {
            try
            {
                if (BlacklistField == null || BlacklistField.FieldType != typeof(List<string>) ||
                    BlacklistField.IsStatic || BlacklistField.IsInitOnly) return null;
                return AccessTools.FieldRefAccess<GameLogics, List<string>>(BlacklistField);
            }
            catch (Exception) { return null; }
        }

        private static List<string>[] GetLists(GameSave save, GameLogics gameLogics)
        {
            return new[]
            {
                save.unlocked_techs,
                save.unlocked_crafts,
                save.locked_crafts,
                save.unlocked_works,
                save.unlocked_phrases,
                save.unlocked_perks,
                save.black_list_of_phrases,
                save.completed_one_time_crafts,
                save.revealed_techs,
                save.visible_techs,
                BlacklistField.GetValue(gameLogics) as List<string>
            };
        }

        private static bool TryFreeze(
            List<string>[] lists, List<int> sourceBranches,
            out string[][] strings, out int[] branches)
        {
            strings = null;
            branches = null;
            if (lists == null || lists.Length != TechSnapshotCodec.StringListCount ||
                sourceBranches == null ||
                sourceBranches.Count > TechSnapshotCodec.MaxBranches)
                return false;
            branches = sourceBranches.ToArray();
            if (branches.Length > TechSnapshotCodec.MaxBranches)
                return false;
            int totalBytes = TechSnapshotCodec.MinimumPayloadBytes +
                branches.Length * sizeof(int);
            strings = new string[lists.Length][];
            for (int listIndex = 0; listIndex < lists.Length; listIndex++)
            {
                List<string> source = lists[listIndex];
                if (source == null || source.Count > TechSnapshotCodec.MaxStringsPerList)
                    return false;
                string[] copy = source.ToArray();
                if (copy.Length > TechSnapshotCodec.MaxStringsPerList)
                    return false;
                for (int index = 0; index < copy.Length; index++)
                {
                    string value = copy[index];
                    if (value == null || value.Length > TechSnapshotCodec.MaxStringBytes)
                        return false;
                    int byteCount = StrictUtf8.GetByteCount(value);
                    if (byteCount > TechSnapshotCodec.MaxStringBytes ||
                        byteCount + sizeof(ushort) >
                            TechSnapshotCodec.MaxPayloadBytes - totalBytes)
                        return false;
                    totalBytes += byteCount + sizeof(ushort);
                }
                strings[listIndex] = copy;
            }
            return true;
        }
    }
}
