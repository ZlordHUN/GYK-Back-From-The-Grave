using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using DLCRefugees;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Immutable current-wire refugee subtype tail, without inferred authority.</summary>
    internal sealed class RefugeeCampSnapshot
    {
        internal const int MaximumEntries = 32;
        internal const int MaximumStringBytes = 1024;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly ActiveEntry[] active;
        private readonly InfoEntry[] spawned, queued;
        private readonly RefugeeCampMusic music;
        private readonly RefugeeCampMusicAlarich alarich;

        private struct ActiveEntry { internal long Id; internal string Home; }
        private struct InfoEntry { internal string Id, Tag; }

        private RefugeeCampSnapshot(uint sequence, bool living, bool started, byte music, byte alarich,
            ActiveEntry[] active, InfoEntry[] spawned, InfoEntry[] queued)
        {
            Sequence = sequence; IsCampLiving = living; CampWasStarted = started;
            this.music = (RefugeeCampMusic)music; this.alarich = (RefugeeCampMusicAlarich)alarich;
            this.active = active; this.spawned = spawned; this.queued = queued;
        }

        internal uint Sequence { get; }
        internal bool IsCampLiving { get; }
        internal bool CampWasStarted { get; }
        internal int ActiveCount => active.Length;
        internal int SpawnedCount => spawned.Length;
        internal int QueuedCount => queued.Length;

        internal static bool EnsureRecordTypeCoverage() =>
            RefugeeSnapshotWireProtocolVocabulary.EnsureAllCoverage();

        internal static bool IsValidMusic(byte normal, byte alarich) =>
            Enum.IsDefined(typeof(RefugeeCampMusic), (int)normal) &&
            Enum.IsDefined(typeof(RefugeeCampMusicAlarich), (int)alarich);

        internal static bool IsValidString(string value)
        {
            if (value != null && value.Length > MaximumStringBytes) return false;
            try { return StrictUtf8.GetByteCount(value ?? "") <= MaximumStringBytes; }
            catch (EncoderFallbackException) { return false; }
        }

        internal static bool TryRead(BinaryReader reader, out RefugeeCampSnapshot snapshot)
        {
            snapshot = null;
            if (!EnsureRecordTypeCoverage() || reader == null) return false;
            try
            {
                uint sequence = reader.ReadUInt32();
                byte living = reader.ReadByte(), started = reader.ReadByte();
                byte music = reader.ReadByte(), alarich = reader.ReadByte();
                if (living > 1 || started > 1 || !IsValidMusic(music, alarich)) return false;
                int count = ReadCount(reader);
                var active = new ActiveEntry[count];
                for (int i = 0; i < count; i++)
                    active[i] = new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) };
                var spawned = ReadInfos(reader);
                var queued = ReadInfos(reader);
                if (reader.BaseStream.ReadByte() != -1) return false;
                snapshot = new RefugeeCampSnapshot(sequence, living == 1, started == 1, music, alarich, active, spawned, queued);
                return true;
            }
            catch (Exception) { return false; }
        }

        private static int ReadCount(BinaryReader reader)
        {
            int count = reader.ReadUInt16();
            if (count > MaximumEntries) throw new InvalidDataException("Refugee list exceeds the snapshot limit.");
            return count;
        }

        private static InfoEntry[] ReadInfos(BinaryReader reader)
        {
            var rows = new InfoEntry[ReadCount(reader)];
            for (int i = 0; i < rows.Length; i++) rows[i] = new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) };
            return rows;
        }

        private static string ReadString(BinaryReader reader)
        {
            // BinaryWriter emits a canonical 7-bit UTF-8 BYTE length. At this
            // bound at most two bytes are valid; never allocate an advertised
            // unbounded payload or accept replacement-decoded invalid UTF-8.
            int first = reader.ReadByte(), length = first;
            if ((first & 128) != 0)
            {
                int second = reader.ReadByte();
                if (second == 0 || (second & 128) != 0) throw new InvalidDataException("Invalid refugee string length.");
                length = (first & 127) | (second << 7);
            }
            if (length > MaximumStringBytes) throw new InvalidDataException("Refugee string exceeds the snapshot limit.");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return StrictUtf8.GetString(bytes);
        }

        internal RefugeeCampData Prepare(FieldInfo idField, FieldInfo homeField)
        {
            if (!EnsureRecordTypeCoverage() || idField == null || homeField == null) return null;
            var candidate = new RefugeeCampData
            {
                is_camp_living = IsCampLiving, camp_was_started_at_once = CampWasStarted,
                camp_music = music, camp_music_alarich = alarich,
                active_refugee_list = new List<Refugee>(active.Length),
                refugee_already_spawned_list = PrepareInfos(spawned),
                refugee_to_spawn_ordered_list = PrepareInfos(queued)
            };
            foreach (var entry in active)
            {
                var row = new Refugee();
                idField.SetValue(row, entry.Id); homeField.SetValue(row, entry.Home);
                candidate.active_refugee_list.Add(row);
            }
            return candidate;
        }

        private static List<RefugeeInfo> PrepareInfos(InfoEntry[] entries)
        {
            var rows = new List<RefugeeInfo>(entries.Length);
            foreach (var entry in entries) rows.Add(new RefugeeInfo(entry.Id, entry.Tag));
            return rows;
        }

        internal bool Matches(RefugeeCampData candidate)
        {
            if (!EnsureRecordTypeCoverage() || candidate == null ||
                candidate.is_camp_living != IsCampLiving || candidate.camp_was_started_at_once != CampWasStarted ||
                candidate.camp_music != music || candidate.camp_music_alarich != alarich ||
                candidate.active_refugee_list == null || candidate.active_refugee_list.Count != active.Length ||
                !MatchesInfos(candidate.refugee_already_spawned_list, spawned) ||
                !MatchesInfos(candidate.refugee_to_spawn_ordered_list, queued)) return false;
            for (int i = 0; i < active.Length; i++)
            {
                var row = candidate.active_refugee_list[i];
                if (row == null || row.unique_id != active[i].Id || row.home_gd_point_tag != active[i].Home) return false;
            }
            return true;
        }

        private static bool MatchesInfos(List<RefugeeInfo> rows, InfoEntry[] expected)
        {
            if (rows == null || rows.Count != expected.Length) return false;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i] == null || rows[i].obj_id != expected[i].Id || rows[i].custom_tag != expected[i].Tag) return false;
            return true;
        }
    }

    /// <summary>Prepare native caches off-live, then publish only after exact caller and native-state validation.</summary>
    internal static class RefugeeSnapshotApplication
    {
        private static readonly FieldInfo Id = Field("_unique_id", typeof(long));
        private static readonly FieldInfo Home = Field("_home_gd_point_tag", typeof(string));
        private static readonly FieldInfo Cache = Field("_world_game_object", typeof(WorldGameObject));

        internal static bool TryApply(RefugeeCampData data, RefugeeCampSnapshot snapshot, Func<bool> isCurrent, out string error)
        {
            error = null;
            if (data == null || snapshot == null || isCurrent == null)
            { error = "Missing refugee snapshot application target."; return false; }
            if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage())
            { error = "Refugee snapshot record schema is not covered; no state was installed."; return false; }
            try
            {
                // This capture is passive and precedes the first Steam/session
                // callback, including all live row identities and cached actors.
                var original = State.Capture(data);
                if (original == null)
                { error = "Native refugee fields/lists are unavailable, uninitialized, or exceed the snapshot limit."; return false; }
                if (!isCurrent() || !original.Matches())
                { error = "Refugee snapshot target changed before preparation."; return false; }
                var prepared = new Prepared(snapshot);
                if (!prepared.Initialize() || !isCurrent() || !original.Matches() || !prepared.Current())
                { error = "Refugee snapshot target changed during native initialization."; return false; }

                // The preceding barrier includes the caller/session and native
                // state revalidation. This passive final guard adds no callback
                // before publishing the complete native projection.
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage())
                { error = "Refugee snapshot record schema is not covered; no state was installed."; return false; }

                // No native callbacks, actor movement, spawn, music playback or
                // events: publish complete state only to the same live data.
                data.active_refugee_list = prepared.Data.active_refugee_list;
                data.refugee_already_spawned_list = prepared.Data.refugee_already_spawned_list;
                data.refugee_to_spawn_ordered_list = prepared.Data.refugee_to_spawn_ordered_list;
                data.is_camp_living = snapshot.IsCampLiving;
                data.camp_was_started_at_once = snapshot.CampWasStarted;
                data.camp_music = prepared.Data.camp_music;
                data.camp_music_alarich = prepared.Data.camp_music_alarich;
                return true;
            }
            catch (Exception ex) { error = "Could not prepare native refugee snapshot: " + ex.Message; return false; }
        }

        // Exposed internally for testing the actual native preparation proof,
        // without replacing the linked native Init with a behavioral imitation.
        internal sealed class Prepared
        {
            internal readonly RefugeeCampData Data;
            private readonly RefugeeCampSnapshot snapshot;
            private readonly State before;
            private State after;
            private bool attempted;

            internal Prepared(RefugeeCampSnapshot snapshot)
            {
                this.snapshot = snapshot;
                Data = snapshot.Prepare(Id, Home);
                before = State.Capture(Data);
            }

            internal bool Initialize()
            {
                if (attempted || before == null || !RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return false;
                attempted = true;
                // Only detached Refugee rows receive native cache writes.
                // External lookup callbacks can still alter arbitrary live
                // state; the caller's original proof is checked afterwards.
                Data.Init();
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() ||
                    !before.Matches(includeCaches: false) || !snapshot.Matches(Data)) return false;
                after = State.Capture(Data);
                return Current();
            }

            internal bool Current() => RefugeeCampSnapshot.EnsureRecordTypeCoverage() &&
                after != null && after.Matches() && snapshot.Matches(Data);
        }

        private sealed class State
        {
            private RefugeeCampData data;
            private List<Refugee> activeList;
            private List<RefugeeInfo> spawnedList, queuedList;
            private Refugee[] active;
            private RefugeeInfo[] spawned, queued;
            private long[] ids;
            private string[] homes, spawnedIds, spawnedTags, queuedIds, queuedTags;
            private WorldGameObject[] caches;
            private bool living, started;
            private RefugeeCampMusic music;
            private RefugeeCampMusicAlarich alarich;

            internal static State Capture(RefugeeCampData data)
            {
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() ||
                    Id == null || Home == null || Cache == null || data == null ||
                    !DlcWorkerRecordStateBoundary.TryValidateRefugee(data, out _) ||
                    !Bounded(data.active_refugee_list) || !Bounded(data.refugee_already_spawned_list) ||
                    !Bounded(data.refugee_to_spawn_ordered_list)) return null;
                var state = new State
                {
                    data = data, living = data.is_camp_living, started = data.camp_was_started_at_once,
                    music = data.camp_music, alarich = data.camp_music_alarich,
                    activeList = data.active_refugee_list, spawnedList = data.refugee_already_spawned_list,
                    queuedList = data.refugee_to_spawn_ordered_list
                };
                state.active = state.activeList.ToArray();
                state.spawned = state.spawnedList.ToArray(); state.queued = state.queuedList.ToArray();
                state.ids = new long[state.active.Length]; state.homes = new string[state.active.Length];
                state.caches = new WorldGameObject[state.active.Length];
                for (int i = 0; i < state.active.Length; i++)
                {
                    var row = state.active[i]; if (row == null) return null;
                    state.ids[i] = row.unique_id; state.homes[i] = row.home_gd_point_tag;
                    state.caches[i] = (WorldGameObject)Cache.GetValue(row);
                }
                if (!CaptureInfos(state.spawned, out state.spawnedIds, out state.spawnedTags) ||
                    !CaptureInfos(state.queued, out state.queuedIds, out state.queuedTags)) return null;
                return state.Matches() ? state : null;
            }

            internal bool Matches(bool includeCaches = true)
            {
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage() ||
                    !DlcWorkerRecordStateBoundary.TryValidateRefugee(data, out _) ||
                    data.is_camp_living != living || data.camp_was_started_at_once != started ||
                    data.camp_music != music || data.camp_music_alarich != alarich ||
                    !ReferenceEquals(data.active_refugee_list, activeList) || activeList.Count != active.Length ||
                    !ReferenceEquals(data.refugee_already_spawned_list, spawnedList) ||
                    !ReferenceEquals(data.refugee_to_spawn_ordered_list, queuedList) ||
                    !MatchesInfos(spawnedList, spawned, spawnedIds, spawnedTags) ||
                    !MatchesInfos(queuedList, queued, queuedIds, queuedTags)) return false;
                for (int i = 0; i < active.Length; i++)
                    if (!ReferenceEquals(activeList[i], active[i]) || active[i].unique_id != ids[i] ||
                        active[i].home_gd_point_tag != homes[i] ||
                        (includeCaches && !ReferenceEquals(Cache.GetValue(active[i]), caches[i]))) return false;
                return true;
            }

            private static bool CaptureInfos(RefugeeInfo[] rows, out string[] ids, out string[] tags)
            {
                ids = new string[rows.Length]; tags = new string[rows.Length];
                for (int i = 0; i < rows.Length; i++)
                { if (rows[i] == null) return false; ids[i] = rows[i].obj_id; tags[i] = rows[i].custom_tag; }
                return true;
            }

            private static bool MatchesInfos(List<RefugeeInfo> list, RefugeeInfo[] rows, string[] ids, string[] tags)
            {
                if (list.Count != rows.Length) return false;
                for (int i = 0; i < rows.Length; i++)
                    if (!ReferenceEquals(list[i], rows[i]) || rows[i].obj_id != ids[i] || rows[i].custom_tag != tags[i]) return false;
                return true;
            }

            private static bool Bounded<T>(List<T> list) => list != null && list.Count <= RefugeeCampSnapshot.MaximumEntries;
        }

        private static FieldInfo Field(string name, Type expected)
        {
            var field = typeof(Refugee).GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field != null && field.FieldType == expected && !field.IsInitOnly ? field : null;
        }
    }
}
