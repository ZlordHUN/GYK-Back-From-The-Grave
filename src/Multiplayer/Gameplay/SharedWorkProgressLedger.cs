using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What kind of progress a record carries. The values mirror the work
    /// indicator lane's kinds so an adopter can map one to the other without a
    /// translation table; zero stays the refused value.
    /// </summary>
    internal enum SharedWorkKind : byte
    {
        None = 0,

        /// <summary>
        /// Durability work such as digging, where progress is the consumed
        /// share of the target's health.
        /// </summary>
        HpProgress = 1,

        /// <summary>Station work such as an autopsy, where progress belongs to one craft.</summary>
        CraftingProgress = 2
    }

    /// <summary>
    /// Answer of one progress record. Zero is the refusal. Only
    /// <see cref="Recorded"/>, <see cref="Advanced"/> and <see cref="Replaced"/>
    /// change the ledger.
    /// </summary>
    internal enum SharedWorkRecordOutcome
    {
        /// <summary>
        /// Malformed call: null station, unknown kind, oversized work id,
        /// non-finite value or time, incomplete contributor.
        /// </summary>
        Invalid = 0,

        /// <summary>First progress remembered for the station.</summary>
        Recorded,

        /// <summary>The same work moved forward.</summary>
        Advanced,

        /// <summary>The same work was reported at or below what is already remembered; nothing changed.</summary>
        Unchanged,

        /// <summary>The station now carries different work; the previous progress no longer applies.</summary>
        Replaced,

        /// <summary>The ledger is full and the station is not in it.</summary>
        AtCapacity
    }

    /// <summary>A copy of what the ledger remembers for one station.</summary>
    internal readonly struct SharedWorkProgress
    {
        internal SharedWorkProgress(
            long stationUniqueId,
            SharedWorkKind kind,
            string workId,
            float progress,
            WorkstationHolder lastContributor,
            float updatedAt)
        {
            StationUniqueId = stationUniqueId;
            Kind = kind;
            WorkId = workId;
            Progress = progress;
            LastContributor = lastContributor;
            UpdatedAt = updatedAt;
        }

        internal long StationUniqueId { get; }
        internal SharedWorkKind Kind { get; }
        internal string WorkId { get; }

        /// <summary>Always inside [0, 1].</summary>
        internal float Progress { get; }

        /// <summary>The incarnation that set the current value. Informational: it owns nothing.</summary>
        internal WorkstationHolder LastContributor { get; }

        internal float UpdatedAt { get; }
    }

    /// <summary>
    /// The host's memory of how far shared work on a station has come, kept
    /// apart from who is allowed to work on it. A lease answers "who may
    /// operate this station now" and ends with its holder; progress answers
    /// "how much of the work is done" and must outlive the worker, so that a
    /// second player continues a half-finished dig or autopsy instead of
    /// restarting it.
    ///
    /// For that reason the ledger has no per-peer forget: releasing a peer
    /// leaves every record in place. A record ends only when the work does
    /// (<see cref="Forget"/> on completion or removal) or when the world it
    /// belongs to is replaced (<see cref="Clear"/> on scene change, load or a
    /// new session epoch).
    ///
    /// Pure state: no Unity, no sockets, no clock of its own. The owner
    /// validates the contributor and the target before recording; the ledger
    /// only guarantees bounds, finite clamped values and that the same work
    /// never moves backwards.
    /// </summary>
    internal sealed class SharedWorkProgressLedger
    {
        // A full ledger refuses new stations. It never evicts remembered
        // progress, which would silently restart someone's work.
        internal const int MaxTrackedStations = 1024;

        // The longest craft id a record may carry.
        internal const int MaxWorkIdLength = 128;

        private sealed class Entry
        {
            internal SharedWorkKind Kind;
            internal string WorkId;
            internal float Progress;
            internal WorkstationHolder LastContributor;
            internal float UpdatedAt;
        }

        private readonly Dictionary<long, Entry> entries = new Dictionary<long, Entry>();

        internal int Count => entries.Count;

        /// <summary>Closed list of recordable kinds; an unlisted value is refused.</summary>
        internal static bool IsRecordableKind(SharedWorkKind kind)
        {
            switch (kind)
            {
                case SharedWorkKind.HpProgress:
                case SharedWorkKind.CraftingProgress:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>
        /// Remember progress for a station. The value is clamped to [0, 1].
        /// The same kind and work id only ever move forward, so a late or
        /// lower report from another player cannot undo work; a different kind
        /// or work id means the station carries other work now and replaces
        /// the record. A missing work id is the empty id, which is what work
        /// without a craft uses.
        /// </summary>
        internal SharedWorkRecordOutcome TryRecord(
            long stationUniqueId,
            SharedWorkKind kind,
            string workId,
            float progress,
            WorkstationHolder contributor,
            float now)
        {
            string id = workId ?? string.Empty;
            if (stationUniqueId <= 0L || !IsRecordableKind(kind) || id.Length > MaxWorkIdLength ||
                !IsFinite(progress) || !IsFinite(now) || !contributor.IsValid)
            {
                return SharedWorkRecordOutcome.Invalid;
            }

            float clamped = progress < 0f ? 0f : (progress > 1f ? 1f : progress);
            if (entries.TryGetValue(stationUniqueId, out Entry entry))
            {
                if (entry.Kind == kind && string.Equals(entry.WorkId, id, StringComparison.Ordinal))
                {
                    if (!(clamped > entry.Progress))
                        return SharedWorkRecordOutcome.Unchanged;

                    entry.Progress = clamped;
                    entry.LastContributor = contributor;
                    entry.UpdatedAt = now;
                    return SharedWorkRecordOutcome.Advanced;
                }

                entry.Kind = kind;
                entry.WorkId = id;
                entry.Progress = clamped;
                entry.LastContributor = contributor;
                entry.UpdatedAt = now;
                return SharedWorkRecordOutcome.Replaced;
            }

            if (entries.Count >= MaxTrackedStations)
                return SharedWorkRecordOutcome.AtCapacity;

            entries.Add(stationUniqueId, new Entry
            {
                Kind = kind,
                WorkId = id,
                Progress = clamped,
                LastContributor = contributor,
                UpdatedAt = now
            });
            return SharedWorkRecordOutcome.Recorded;
        }

        /// <summary>Everything remembered for the station, whoever asks.</summary>
        internal bool TryGet(long stationUniqueId, out SharedWorkProgress progress)
        {
            if (stationUniqueId > 0L && entries.TryGetValue(stationUniqueId, out Entry entry))
            {
                progress = new SharedWorkProgress(
                    stationUniqueId,
                    entry.Kind,
                    entry.WorkId,
                    entry.Progress,
                    entry.LastContributor,
                    entry.UpdatedAt);
                return true;
            }

            progress = default(SharedWorkProgress);
            return false;
        }

        /// <summary>
        /// The progress a player taking over may continue from: only when the
        /// remembered work is the same kind and the same work id as the work
        /// being resumed. Progress of other work is never offered.
        /// </summary>
        internal bool TryGetResumable(
            long stationUniqueId,
            SharedWorkKind kind,
            string workId,
            out float progress)
        {
            progress = 0f;
            if (stationUniqueId <= 0L || !IsRecordableKind(kind) ||
                !entries.TryGetValue(stationUniqueId, out Entry entry) ||
                entry.Kind != kind ||
                !string.Equals(entry.WorkId, workId ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }

            progress = entry.Progress;
            return true;
        }

        /// <summary>The work finished or its station is gone. True when a record was dropped.</summary>
        internal bool Forget(long stationUniqueId)
        {
            return stationUniqueId > 0L && entries.Remove(stationUniqueId);
        }

        /// <summary>The scene, world or session epoch was replaced; nothing carries over.</summary>
        internal void Clear()
        {
            entries.Clear();
        }
    }
}
