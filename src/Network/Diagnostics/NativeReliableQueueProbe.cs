using System;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Measures how the native reliable queue behaves while a pair uses it, class
    /// by class. It exists because nothing measured the native route: whether
    /// players ever reach it, and whether its one first-in-first-out line stalls
    /// play, decides whether the ordered lanes are ever wired into it.
    ///
    /// It is a counter bank and nothing else. It is pure (every time is passed
    /// in, it reads no clock, no Steam and no queue), bounded (three classes, ten
    /// wait buckets, saturating counters, no collection that grows) and holds no
    /// peer key, so it adds no peer-owned store. It never decides anything and
    /// never calls back: no frame's order, timing, admission or content depends on
    /// it, and an event it is not told about only makes a counter low.
    ///
    /// A frame's class is read once, when the queue admits it, from the same table
    /// the traffic classes are defined by. That is a diagnostic read: no send path
    /// schedules through the classes.
    /// </summary>
    internal sealed class NativeReliableQueueProbe
    {
        /// <summary>Control, gameplay, bulk; class value minus one is the index.</summary>
        internal const int ClassCount = 3;

        /// <summary>The wait buckets: up to each bound in seconds, then everything above the last.</summary>
        internal static readonly float[] WaitBoundsSeconds =
            { 0.1f, 0.5f, 1f, 2f, 5f, 10f, 20f, 30f, 60f };

        internal const int WaitBucketCount = 10;

        private static readonly string[] ClassNames = { "control", "gameplay", "bulk" };

        /// <summary>One class's counters. A copy of it is a snapshot.</summary>
        internal struct ClassStats
        {
            /// <summary>Frames and bytes the queue admitted.</summary>
            public long AdmittedFrames, AdmittedBytes;
            /// <summary>Frames that left the queue after a complete handover to Steam, and their bytes.</summary>
            public long HandedOverFrames, HandedOverBytes;
            /// <summary>Frames that left the queue without one: stale, revoked, aborted, cancelled with their peer or cleared with the queue.</summary>
            public long CancelledFrames, CancelledBytes;
            /// <summary>Frames the queue refused to admit (a bound, a stale caller, no membership) and their bytes.</summary>
            public long RefusedFrames, RefusedBytes;
            /// <summary>Steam handovers (each native fragment is one) and the bytes they carried.</summary>
            public long Sends, SendBytes;
            /// <summary>The most handovers in one second, counted in windows that start at a handover.</summary>
            public long PeakSendsPerSecond;
            /// <summary>Handovers Steam refused (each is retried after a pause), the bytes they carried and the largest one.</summary>
            public long SendRefusals, SendRefusedBytes, LargestRefusedBytes;
            /// <summary>What is queued now and the most that was queued at once.</summary>
            public long DepthFrames, DepthBytes, PeakDepthFrames, PeakDepthBytes;
            /// <summary>Frames in each wait bucket: queue entry to the first Steam handover of the frame's data.</summary>
            public long[] WaitCounts;
            /// <summary>Frames that were waited for, and the longest wait.</summary>
            public long WaitSamples;
            public float MaxWaitSeconds;
            // Window state of PeakSendsPerSecond.
            internal float SendWindowStart;
            internal long SendWindowCount;
            internal bool SendWindowOpen;
        }

        private readonly ClassStats[] classes = new ClassStats[ClassCount];

        private long peakTotalFrames, peakTotalBytes, peakPeerFrames, peakPeerBytes;
        private long capStoppedDrains, capStoppedWindows;
        private long unclassifiedEvents;
        private long steamSamples, steamUnavailable, steamRelayed, steamProblems;
        private long steamPeakBytesHeld, steamPeakPacketsHeld;
        private long events;

        internal NativeReliableQueueProbe()
        {
            for (int i = 0; i < ClassCount; i++)
                classes[i].WaitCounts = new long[WaitBucketCount];
        }

        /// <summary>
        /// The class index of one frame about to be queued, 1 to 3 (control,
        /// gameplay, bulk). Anything the class table cannot name is gameplay, as
        /// it is there.
        /// </summary>
        internal static int ClassOf(int lane, byte[] data)
        {
            ReliableTrafficClass cls = OpcodeTrafficClassPolicy.ClassifyFrame(
                lane, data, data == null ? 0 : data.Length);
            int value = (int)cls;
            return value >= 1 && value <= ClassCount ? value : (int)ReliableTrafficClass.Gameplay;
        }

        /// <summary>The wait bucket of a wait: the first bound it does not pass, or the last bucket.</summary>
        internal static int WaitBucket(float seconds)
        {
            if (!(seconds > 0f))
                return 0;
            for (int i = 0; i < WaitBoundsSeconds.Length; i++)
                if (seconds <= WaitBoundsSeconds[i])
                    return i;
            return WaitBoundsSeconds.Length;
        }

        /// <summary>True when anything was counted since the last reset.</summary>
        internal bool HasActivity
        {
            get
            {
                if (capStoppedDrains > 0 || unclassifiedEvents > 0 || steamSamples > 0 || steamUnavailable > 0)
                    return true;
                for (int i = 0; i < ClassCount; i++)
                {
                    ClassStats c = classes[i];
                    if (c.AdmittedFrames > 0 || c.RefusedFrames > 0 || c.Sends > 0 ||
                        c.SendRefusals > 0 || c.CancelledFrames > 0)
                        return true;
                }
                return false;
            }
        }

        /// <summary>A copy of one class's counters, by class value (1 to 3).</summary>
        internal ClassStats Snapshot(int cls)
        {
            ClassStats copy = classes[Slot(cls)];
            copy.WaitCounts = (long[])copy.WaitCounts.Clone();
            return copy;
        }

        internal long PeakTotalFrames => peakTotalFrames;
        internal long PeakTotalBytes => peakTotalBytes;
        internal long PeakPeerFrames => peakPeerFrames;
        internal long PeakPeerBytes => peakPeerBytes;
        internal long CapStoppedDrains => capStoppedDrains;
        internal long CapStoppedWindows => capStoppedWindows;
        internal long UnclassifiedEvents => unclassifiedEvents;
        internal long SteamSamples => steamSamples;
        internal long SteamUnavailableSamples => steamUnavailable;
        internal long SteamRelayedSamples => steamRelayed;
        internal long SteamProblemSamples => steamProblems;
        internal long SteamPeakBytesHeld => steamPeakBytesHeld;
        internal long SteamPeakPacketsHeld => steamPeakPacketsHeld;

        /// <summary>
        /// How many times anything was counted since the last reset. A caller that
        /// writes the line periodically uses it to write only when something is new.
        /// </summary>
        internal long Events => events;

        /// <summary>The queue admitted a frame. The totals are the queue's own, after the admission.</summary>
        internal void OnAdmitted(int cls, long bytes, long totalFrames, long totalBytes,
            long peerFrames, long peerBytes)
        {
            Add(ref events, 1L);
            int i = Index(cls, out bool known);
            if (!known)
                return;
            bytes = Math.Max(0L, bytes);
            Add(ref classes[i].AdmittedFrames, 1L);
            Add(ref classes[i].AdmittedBytes, bytes);
            Add(ref classes[i].DepthFrames, 1L);
            Add(ref classes[i].DepthBytes, bytes);
            if (classes[i].DepthFrames > classes[i].PeakDepthFrames)
                classes[i].PeakDepthFrames = classes[i].DepthFrames;
            if (classes[i].DepthBytes > classes[i].PeakDepthBytes)
                classes[i].PeakDepthBytes = classes[i].DepthBytes;
            peakTotalFrames = Math.Max(peakTotalFrames, totalFrames);
            peakTotalBytes = Math.Max(peakTotalBytes, totalBytes);
            peakPeerFrames = Math.Max(peakPeerFrames, peerFrames);
            peakPeerBytes = Math.Max(peakPeerBytes, peerBytes);
        }

        /// <summary>The queue refused to admit a frame.</summary>
        internal void OnRefused(int cls, long bytes)
        {
            Add(ref events, 1L);
            int i = Index(cls, out bool known);
            if (!known)
                return;
            Add(ref classes[i].RefusedFrames, 1L);
            Add(ref classes[i].RefusedBytes, Math.Max(0L, bytes));
        }

        /// <summary>
        /// Steam accepted one send of a queued frame (one native fragment is one
        /// send). <paramref name="firstDataWaitSeconds"/> is the frame's wait when
        /// this is the first send of its data, and negative otherwise.
        /// </summary>
        internal void OnSent(int cls, long wireBytes, float now, float firstDataWaitSeconds)
        {
            Add(ref events, 1L);
            int i = Index(cls, out bool known);
            if (!known)
                return;
            ref ClassStats c = ref classes[i];
            Add(ref c.Sends, 1L);
            Add(ref c.SendBytes, Math.Max(0L, wireBytes));
            if (!c.SendWindowOpen || !(now - c.SendWindowStart < 1f) || now < c.SendWindowStart)
            {
                c.SendWindowOpen = true;
                c.SendWindowStart = now;
                c.SendWindowCount = 0L;
            }
            Add(ref c.SendWindowCount, 1L);
            if (c.SendWindowCount > c.PeakSendsPerSecond)
                c.PeakSendsPerSecond = c.SendWindowCount;

            if (firstDataWaitSeconds >= 0f)
            {
                Add(ref c.WaitSamples, 1L);
                Add(ref c.WaitCounts[WaitBucket(firstDataWaitSeconds)], 1L);
                if (firstDataWaitSeconds > c.MaxWaitSeconds)
                    c.MaxWaitSeconds = firstDataWaitSeconds;
            }
        }

        /// <summary>Steam refused one send of a queued frame; the queue retries it after a pause.</summary>
        internal void OnSendRefused(int cls, long wireBytes)
        {
            Add(ref events, 1L);
            int i = Index(cls, out bool known);
            if (!known)
                return;
            wireBytes = Math.Max(0L, wireBytes);
            Add(ref classes[i].SendRefusals, 1L);
            Add(ref classes[i].SendRefusedBytes, wireBytes);
            if (wireBytes > classes[i].LargestRefusedBytes)
                classes[i].LargestRefusedBytes = wireBytes;
        }

        /// <summary>
        /// A frame left the queue. <paramref name="completed"/> is true when all of
        /// it had been handed to Steam, false for every other way out.
        /// </summary>
        internal void OnLeft(int cls, long bytes, bool completed)
        {
            Add(ref events, 1L);
            int i = Index(cls, out bool known);
            if (!known)
                return;
            bytes = Math.Max(0L, bytes);
            if (completed)
            {
                Add(ref classes[i].HandedOverFrames, 1L);
                Add(ref classes[i].HandedOverBytes, bytes);
            }
            else
            {
                Add(ref classes[i].CancelledFrames, 1L);
                Add(ref classes[i].CancelledBytes, bytes);
            }
            classes[i].DepthFrames = Math.Max(0L, classes[i].DepthFrames - 1L);
            classes[i].DepthBytes = Math.Max(0L, classes[i].DepthBytes - bytes);
        }

        /// <summary>The 30 sends a second cap held back queued frames in a drain.</summary>
        internal void OnDrainStoppedByCap(bool firstInWindow)
        {
            Add(ref events, 1L);
            Add(ref capStoppedDrains, 1L);
            if (firstInWindow)
                Add(ref capStoppedWindows, 1L);
        }

        /// <summary>One reading of what Steam itself holds for a queued peer.</summary>
        internal void OnSteamSample(long bytesHeld, long packetsHeld, bool usingRelay, bool connectionProblem)
        {
            Add(ref events, 1L);
            Add(ref steamSamples, 1L);
            steamPeakBytesHeld = Math.Max(steamPeakBytesHeld, Math.Max(0L, bytesHeld));
            steamPeakPacketsHeld = Math.Max(steamPeakPacketsHeld, Math.Max(0L, packetsHeld));
            if (usingRelay)
                Add(ref steamRelayed, 1L);
            if (connectionProblem)
                Add(ref steamProblems, 1L);
        }

        /// <summary>Steam had no session state to report for a queued peer.</summary>
        internal void OnSteamSampleUnavailable()
        {
            Add(ref events, 1L);
            Add(ref steamUnavailable, 1L);
        }

        /// <summary>An event named a class that is not one; counted, not attributed.</summary>
        internal long CountUnclassified() => Add(ref unclassifiedEvents, 1L);

        internal void Reset()
        {
            for (int i = 0; i < ClassCount; i++)
            {
                classes[i] = default(ClassStats);
                classes[i].WaitCounts = new long[WaitBucketCount];
            }
            peakTotalFrames = peakTotalBytes = peakPeerFrames = peakPeerBytes = 0L;
            capStoppedDrains = capStoppedWindows = unclassifiedEvents = 0L;
            steamSamples = steamUnavailable = steamRelayed = steamProblems = 0L;
            steamPeakBytesHeld = steamPeakPacketsHeld = 0L;
            events = 0L;
        }

        /// <summary>
        /// The upper bound, in seconds, of the wait that the given share (percent)
        /// of the class's waited frames stayed within, never above the longest
        /// wait seen. Zero when nothing was waited for.
        /// </summary>
        internal float WaitQuantileBoundSeconds(int cls, int percent)
        {
            ClassStats c = classes[Slot(cls)];
            if (c.WaitSamples <= 0L)
                return 0f;
            percent = Math.Max(1, Math.Min(100, percent));
            long needed = (c.WaitSamples * percent + 99L) / 100L;
            long seen = 0L;
            for (int b = 0; b < WaitBucketCount; b++)
            {
                seen += c.WaitCounts[b];
                if (seen >= needed)
                {
                    float bound = b < WaitBoundsSeconds.Length ? WaitBoundsSeconds[b] : c.MaxWaitSeconds;
                    return Math.Min(bound, c.MaxWaitSeconds);
                }
            }
            return c.MaxWaitSeconds;
        }

        /// <summary>The counters as one line of text.</summary>
        internal string Describe()
        {
            var text = new StringBuilder(512);
            text.Append("native reliable queue: peak total ")
                .Append(Num(peakTotalFrames)).Append(" frames/").Append(Num(peakTotalBytes))
                .Append(" B, peak per peer ")
                .Append(Num(peakPeerFrames)).Append(" frames/").Append(Num(peakPeerBytes))
                .Append(" B, cap stopped ").Append(Num(capStoppedDrains)).Append(" drains in ")
                .Append(Num(capStoppedWindows)).Append(" seconds");
            if (steamSamples > 0L || steamUnavailable > 0L)
            {
                text.Append(", steam samples ").Append(Num(steamSamples))
                    .Append(" (peak held ").Append(Num(steamPeakBytesHeld)).Append(" B/")
                    .Append(Num(steamPeakPacketsHeld)).Append(" packets, relayed ")
                    .Append(Num(steamRelayed)).Append(", connection problem ")
                    .Append(Num(steamProblems)).Append(", no state ")
                    .Append(Num(steamUnavailable)).Append(')');
            }
            if (unclassifiedEvents > 0L)
                text.Append(", unclassified events ").Append(Num(unclassifiedEvents));

            for (int i = 0; i < ClassCount; i++)
            {
                ClassStats c = classes[i];
                text.Append("; ").Append(ClassNames[i])
                    .Append(" queued ").Append(Num(c.AdmittedFrames)).Append('/').Append(Num(c.AdmittedBytes))
                    .Append(" B, handed over ").Append(Num(c.HandedOverFrames)).Append('/').Append(Num(c.HandedOverBytes))
                    .Append(" B, cancelled ").Append(Num(c.CancelledFrames)).Append('/').Append(Num(c.CancelledBytes))
                    .Append(" B, refused ").Append(Num(c.RefusedFrames)).Append('/').Append(Num(c.RefusedBytes))
                    .Append(" B, sends ").Append(Num(c.Sends)).Append('/').Append(Num(c.SendBytes))
                    .Append(" B (peak ").Append(Num(c.PeakSendsPerSecond)).Append("/s)")
                    .Append(", steam refusals ").Append(Num(c.SendRefusals)).Append('/')
                    .Append(Num(c.SendRefusedBytes)).Append(" B (largest ")
                    .Append(Num(c.LargestRefusedBytes)).Append(" B)")
                    .Append(", peak depth ").Append(Num(c.PeakDepthFrames)).Append('/')
                    .Append(Num(c.PeakDepthBytes)).Append(" B, depth now ")
                    .Append(Num(c.DepthFrames)).Append('/').Append(Num(c.DepthBytes)).Append(" B");
                if (c.WaitSamples > 0L)
                {
                    text.Append(", wait p50<=").Append(Seconds(WaitQuantileBoundSeconds(i + 1, 50)))
                        .Append("s p95<=").Append(Seconds(WaitQuantileBoundSeconds(i + 1, 95)))
                        .Append("s max ").Append(Seconds(c.MaxWaitSeconds)).Append("s (");
                    bool first = true;
                    for (int b = 0; b < WaitBucketCount; b++)
                    {
                        if (c.WaitCounts[b] == 0L)
                            continue;
                        if (!first)
                            text.Append(' ');
                        first = false;
                        text.Append(b < WaitBoundsSeconds.Length
                                ? "<=" + Seconds(WaitBoundsSeconds[b]) + "s:"
                                : ">" + Seconds(WaitBoundsSeconds[WaitBoundsSeconds.Length - 1]) + "s:")
                            .Append(Num(c.WaitCounts[b]));
                    }
                    text.Append(')');
                }
            }
            return text.ToString();
        }

        /// <summary>The slot a read uses: out-of-range values read the nearest class and are never counted.</summary>
        private static int Slot(int cls) => Math.Max(0, Math.Min(ClassCount - 1, cls - 1));

        private int Index(int cls, out bool known)
        {
            known = cls >= 1 && cls <= ClassCount;
            if (!known)
            {
                CountUnclassified();
                return 0;
            }
            return cls - 1;
        }

        private static long Add(ref long counter, long amount)
        {
            counter = counter > long.MaxValue - amount ? long.MaxValue : counter + amount;
            return counter;
        }

        private static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);

        private static string Seconds(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
