using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Passive observations, not delivery receipts or queue admissions. WireSent
    /// means Steam accepted an actual send call; WireRefused means it returned
    /// false. Repeat metrics are separately recorded subsets of the wire metrics
    /// for RNET data attempts after a previous raw-send attempt, not Steam's
    /// internal retries. ApplicationDispatched counts handler attempts, including
    /// rejected/throwing handlers; SimulatedDrop never represents a Steam call.
    /// </summary>
    internal enum NetworkTrafficMetric
    {
        WireSent,
        WireRefused,
        WireReceived,
        RepeatSent,
        RepeatRefused,
        ApplicationDispatched,
        SimulatedDrop
    }

    internal readonly struct NetworkTrafficTally
    {
        public long Count { get; }
        public long Bytes { get; }

        internal NetworkTrafficTally(long count, long bytes)
        {
            Count = count;
            Bytes = bytes;
        }
    }

    internal sealed class NetworkTrafficRow
    {
        private readonly NetworkTrafficTally[] metrics;
        public int Kind { get; }

        internal NetworkTrafficRow(int kind, NetworkTrafficTally[] ownedMetrics)
        {
            Kind = kind;
            metrics = ownedMetrics;
        }

        public NetworkTrafficTally Get(NetworkTrafficMetric metric)
        {
            int index = (int)metric;
            return index >= 0 && index < metrics.Length ? metrics[index] : default(NetworkTrafficTally);
        }

        internal long WireBytes => NetworkTrafficCounters.SaturatingAdd(
            NetworkTrafficCounters.SaturatingAdd(Get(NetworkTrafficMetric.WireSent).Bytes,
                Get(NetworkTrafficMetric.WireRefused).Bytes),
            Get(NetworkTrafficMetric.WireReceived).Bytes);
    }

    /// <summary>
    /// Immutable completed-window view. Rates use ElapsedSeconds, not an assumed
    /// one-second frame. Group zero is All; registered peers follow; Other is last.
    /// Peer IDs are zero for All/Other. Totals use Kind -1. Empty/invalid lookups
    /// return empty values. No payloads or Steam display names are retained.
    /// </summary>
    internal sealed class NetworkTrafficSnapshot
    {
        private static readonly IReadOnlyList<NetworkTrafficRow> EmptyRows =
            Array.AsReadOnly(new NetworkTrafficRow[0]);
        private static readonly NetworkTrafficRow EmptyTotals =
            new NetworkTrafficRow(-1, new NetworkTrafficTally[NetworkTrafficCounters.MetricCount]);
        private readonly string[] names;
        private readonly ulong[] peers;
        private readonly IReadOnlyList<NetworkTrafficRow>[] rows;
        private readonly NetworkTrafficRow[] totals;

        public long Version { get; }
        public double ElapsedSeconds { get; }
        public int GroupCount => names.Length;

        internal NetworkTrafficSnapshot(long version, double elapsedSeconds, string[] ownedNames,
            ulong[] ownedPeers, IReadOnlyList<NetworkTrafficRow>[] ownedRows, NetworkTrafficRow[] ownedTotals)
        {
            Version = version;
            ElapsedSeconds = elapsedSeconds;
            names = ownedNames;
            peers = ownedPeers;
            rows = ownedRows;
            totals = ownedTotals;
        }

        public string GetGroupName(int group) => group >= 0 && group < names.Length ? names[group] : "Unknown group";
        public ulong GetPeerId(int group) => group >= 0 && group < peers.Length ? peers[group] : 0UL;
        public IReadOnlyList<NetworkTrafficRow> GetRows(int group) =>
            group >= 0 && group < rows.Length ? rows[group] : EmptyRows;
        public NetworkTrafficRow GetTotals(int group) =>
            group >= 0 && group < totals.Length ? totals[group] : EmptyTotals;
    }

    /// <summary>
    /// Main-thread-only diagnostics with fixed counter storage. Record, Advance
    /// and classification neither allocate nor call external code. Traffic never
    /// creates peer slots: only explicit lifecycle registration does. The caller
    /// records Repeat* in addition to its corresponding Wire* observation; this
    /// class deliberately does not infer either metric from another.
    /// </summary>
    internal sealed class NetworkTrafficCounters
    {
        public const int MaxPeers = 3;
        public const int UnknownKind = 256;
        public const int LobbyTextKind = 257;
        public const int RnetEnvelopeKind = 258;
        public const int RnetAckKind = 259;
        public const int KindCount = 260;
        internal const int MetricCount = 7;
        private const int OtherGroup = MaxPeers + 1;
        private const int StorageGroups = MaxPeers + 2;
        private const int KindStride = MetricCount * 2;
        private const int GroupStride = KindCount * KindStride;
        private static readonly bool[] KnownOps = new bool[256];
        private static readonly string[] KindNames = CreateKindNames();
        private static readonly Comparison<NetworkTrafficRow> RowComparison = CompareRows;

        private readonly ulong[] peers = new ulong[MaxPeers];
        private readonly string[] peerLabels = new string[MaxPeers];
        private long[] current = new long[StorageGroups * GroupStride];
        private long[] completed = new long[StorageGroups * GroupStride];
        private double windowStartedAt;
        private double lastObservedAt;
        private double completedElapsedSeconds;
        private bool hasClock;
        private NetworkTrafficSnapshot cachedSnapshot;

        public long SnapshotVersion { get; private set; }

        public NetworkTrafficCounters(double now)
        {
            if (IsValidTime(now))
            {
                hasClock = true;
                windowStartedAt = lastObservedAt = now;
            }
        }

        private static string[] CreateKindNames()
        {
            var names = new string[KindCount];
            for (int i = 0; i < names.Length; i++) names[i] = "Unknown";
            foreach (Op op in Enum.GetValues(typeof(Op)))
            {
                int kind = (byte)op;
                // Reserved transport tags must never become application kinds.
                if (kind == 0xFE || kind == 0xFF) continue;
                KnownOps[kind] = true;
                names[kind] = op.ToString();
            }
            names[LobbyTextKind] = "Lobby text";
            names[RnetEnvelopeKind] = "RNET envelope";
            names[RnetAckKind] = "RNET ACK";
            return names;
        }

        // Classification inspects only the framing tag and is not validation of
        // payload structure, admission, authority or successful application.
        public static int ClassifyApplication(int lane, byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length) return UnknownKind;
            if (lane == 1) return LobbyTextKind;
            if (lane != 0) return UnknownKind;
            return KnownOps[data[0]] ? data[0] : UnknownKind;
        }

        public static int ClassifyWire(int lane, byte[] data, int length)
        {
            if (data == null || length < 1 || length > data.Length) return UnknownKind;
            if (lane == 0 && data[0] == 0xFE) return RnetEnvelopeKind;
            if (lane == 0 && data[0] == 0xFF) return RnetAckKind;
            return ClassifyApplication(lane, data, length);
        }

        public static string GetKindName(int kind) =>
            kind >= 0 && kind < KindNames.Length ? KindNames[kind] : KindNames[UnknownKind];

        public bool RegisterPeer(ulong peer)
        {
            if (peer == 0) return false;
            for (int i = 0; i < peers.Length; i++) if (peers[i] == peer) return true;
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i] != 0) continue;
                peers[i] = peer;
                peerLabels[i] = "Peer " + peer.ToString(CultureInfo.InvariantCulture);
                InvalidateSnapshot();
                return true;
            }
            return false;
        }

        public void RemovePeer(ulong peer)
        {
            if (peer == 0) return;
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i] != peer) continue;
                MergeIntoOther(current, i + 1);
                MergeIntoOther(completed, i + 1);
                peers[i] = 0;
                peerLabels[i] = null;
                InvalidateSnapshot();
                return;
            }
        }

        private static void MergeIntoOther(long[] counters, int group)
        {
            int source = group * GroupStride;
            int target = OtherGroup * GroupStride;
            for (int i = 0; i < GroupStride; i++)
            {
                counters[target + i] = SaturatingAdd(counters[target + i], counters[source + i]);
                counters[source + i] = 0;
            }
        }

        public void Record(ulong peer, int kind, NetworkTrafficMetric metric, int bytes)
        {
            int metricIndex = (int)metric;
            if (metricIndex < 0 || metricIndex >= MetricCount) return;
            if (kind < 0 || kind >= KindCount || (kind < 256 && !KnownOps[kind])) kind = UnknownKind;
            int group = OtherGroup;
            if (peer != 0)
            {
                for (int i = 0; i < peers.Length; i++)
                    if (peers[i] == peer) { group = i + 1; break; }
            }
            int offset = kind * KindStride + metricIndex * 2;
            AddObservation(offset, bytes);
            AddObservation(group * GroupStride + offset, bytes);
        }

        private void AddObservation(int offset, int bytes)
        {
            current[offset] = SaturatingAdd(current[offset], 1);
            current[offset + 1] = SaturatingAdd(current[offset + 1], bytes < 0 ? 0L : bytes);
        }

        public bool Advance(double now)
        {
            if (!IsValidTime(now)) return false;
            if (!hasClock)
            {
                hasClock = true;
                windowStartedAt = lastObservedAt = now;
                return false;
            }
            if (now < lastObservedAt) return false;
            lastObservedAt = now;
            double elapsed = now - windowStartedAt;
            if (elapsed < 1.0) return false;
            long[] previous = completed;
            completed = current;
            current = previous;
            Array.Clear(current, 0, current.Length);
            completedElapsedSeconds = elapsed;
            windowStartedAt = now;
            InvalidateSnapshot();
            return true;
        }

        private static bool IsValidTime(double now) =>
            now >= 0.0 && !double.IsNaN(now) && !double.IsInfinity(now);

        private void InvalidateSnapshot()
        {
            SnapshotVersion = SaturatingAdd(SnapshotVersion, 1);
            cachedSnapshot = null;
        }

        public NetworkTrafficSnapshot CaptureSnapshot()
        {
            if (cachedSnapshot != null) return cachedSnapshot;
            int groupCount = 2;
            for (int i = 0; i < peers.Length; i++) if (peers[i] != 0) groupCount++;
            var names = new string[groupCount];
            var peerIds = new ulong[groupCount];
            var rows = new IReadOnlyList<NetworkTrafficRow>[groupCount];
            var totals = new NetworkTrafficRow[groupCount];
            names[0] = "All";
            CaptureGroup(0, out rows[0], out totals[0]);
            int output = 1;
            for (int i = 0; i < peers.Length; i++)
            {
                if (peers[i] == 0) continue;
                names[output] = peerLabels[i];
                peerIds[output] = peers[i];
                CaptureGroup(i + 1, out rows[output], out totals[output]);
                output++;
            }
            names[output] = "Other";
            CaptureGroup(OtherGroup, out rows[output], out totals[output]);
            cachedSnapshot = new NetworkTrafficSnapshot(SnapshotVersion, completedElapsedSeconds,
                names, peerIds, rows, totals);
            return cachedSnapshot;
        }

        private void CaptureGroup(int group, out IReadOnlyList<NetworkTrafficRow> rows, out NetworkTrafficRow totals)
        {
            var found = new List<NetworkTrafficRow>();
            var totalTallies = new NetworkTrafficTally[MetricCount];
            int groupOffset = group * GroupStride;
            for (int kind = 0; kind < KindCount; kind++)
            {
                int offset = groupOffset + kind * KindStride;
                bool hasData = false;
                for (int metric = 0; metric < MetricCount; metric++)
                    if (completed[offset + metric * 2] != 0 || completed[offset + metric * 2 + 1] != 0)
                    { hasData = true; break; }
                if (!hasData) continue;
                var tallies = new NetworkTrafficTally[MetricCount];
                for (int metric = 0; metric < MetricCount; metric++)
                {
                    long count = completed[offset + metric * 2];
                    long bytes = completed[offset + metric * 2 + 1];
                    tallies[metric] = new NetworkTrafficTally(count, bytes);
                    totalTallies[metric] = new NetworkTrafficTally(
                        SaturatingAdd(totalTallies[metric].Count, count),
                        SaturatingAdd(totalTallies[metric].Bytes, bytes));
                }
                found.Add(new NetworkTrafficRow(kind, tallies));
            }
            found.Sort(RowComparison);
            rows = new ReadOnlyCollection<NetworkTrafficRow>(found);
            totals = new NetworkTrafficRow(-1, totalTallies);
        }

        private static int CompareRows(NetworkTrafficRow first, NetworkTrafficRow second)
        {
            int order = second.WireBytes.CompareTo(first.WireBytes);
            if (order != 0) return order;
            order = second.Get(NetworkTrafficMetric.ApplicationDispatched).Bytes.CompareTo(
                first.Get(NetworkTrafficMetric.ApplicationDispatched).Bytes);
            return order != 0 ? order : first.Kind.CompareTo(second.Kind);
        }

        internal static long SaturatingAdd(long first, long second)
        {
            if (first < 0) first = 0;
            if (second < 0) second = 0;
            return first > long.MaxValue - second ? long.MaxValue : first + second;
        }
    }
}
