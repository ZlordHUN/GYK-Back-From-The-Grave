using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;

namespace GraveyardKeeperCoop.Utils
{
    public static class FrameProfiler
    {
        private static readonly Dictionary<string, long> _sectionTicks = new Dictionary<string, long>();
        private static float _nextReport;
        private const float Interval = 5f;

        // One frame's sections, for the slow-frame line. The five-second totals
        // above hide a single long frame (a hitch) inside an average.
        private static readonly Dictionary<string, long> _frameTicks = new Dictionary<string, long>();
        private const float SlowFrameMilliseconds = 30f;
        private const int MaxSlowFramesPerWindow = 6;
        private const int SlowFrameSectionsShown = 8;
        private static float _slowFrameWindowEnds;
        private static int _slowFramesLogged;
        private static int _slowFramesSkipped;

        public static bool Enabled => ModConfig.EnablePerformanceProfiling?.Value == true;

        public static long BeginSection()
        {
            return Enabled ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void EndSection(string section, long startedAt)
        {
            if (startedAt == 0L || !Enabled)
                return;

            Record(section, Stopwatch.GetTimestamp() - startedAt);
        }

        public static void Record(string section, long elapsedTicks)
        {
            if (!Enabled)
                return;

            _sectionTicks.TryGetValue(section, out long acc);
            _sectionTicks[section] = acc + elapsedTicks;
            _frameTicks.TryGetValue(section, out long frameAcc);
            _frameTicks[section] = frameAcc + elapsedTicks;
            MaybeReport();
        }

        /// <summary>
        /// Counts toward this frame's slow-frame line only, not the five-second
        /// totals: for fine-grained names (one per received message type).
        /// </summary>
        public static void RecordFrameOnly(string section, long elapsedTicks)
        {
            if (!Enabled)
                return;

            _frameTicks.TryGetValue(section, out long acc);
            _frameTicks[section] = acc + elapsedTicks;
        }

        /// <summary>
        /// Called once per frame with the frame that just ended. A frame at or
        /// over <see cref="SlowFrameMilliseconds"/> is logged with its largest
        /// sections and whether a garbage collection ran in it.
        /// </summary>
        internal static void CloseFrame(float frameSeconds, float managedSeconds, int collections)
        {
            float frameMilliseconds = frameSeconds * 1000f;
            if (frameMilliseconds >= SlowFrameMilliseconds)
            {
                float now = Time.realtimeSinceStartup;
                if (now >= _slowFrameWindowEnds)
                {
                    if (_slowFramesSkipped > 0)
                        CoopMod.Logger.LogWarning(
                            $"[PROFILER] {_slowFramesSkipped} more slow frame(s) not listed in the last window");
                    _slowFrameWindowEnds = now + Interval;
                    _slowFramesLogged = 0;
                    _slowFramesSkipped = 0;
                }
                if (_slowFramesLogged < MaxSlowFramesPerWindow)
                {
                    _slowFramesLogged++;
                    var sb = new StringBuilder();
                    var sections = new List<KeyValuePair<string, long>>(_frameTicks);
                    sections.Sort((a, b) => b.Value.CompareTo(a.Value));
                    int shown = Math.Min(sections.Count, SlowFrameSectionsShown);
                    for (int i = 0; i < shown; i++)
                    {
                        double ms = sections[i].Value * 1000.0 / Stopwatch.Frequency;
                        if (ms < 0.5)
                            break;
                        sb.Append(sections[i].Key).Append('=').Append(ms.ToString("F1")).Append("ms ");
                    }
                    CoopMod.Logger.LogWarning(
                        $"[PROFILER] slow frame {frameMilliseconds:F1}ms " +
                        $"(managed {managedSeconds * 1000f:F1}ms, gc {collections}): {sb}");
                }
                else
                {
                    _slowFramesSkipped++;
                }
            }
            _frameTicks.Clear();
        }

        private static void MaybeReport()
        {
            if (Time.realtimeSinceStartup < _nextReport) return;
            _nextReport = Time.realtimeSinceStartup + Interval;
            if (_sectionTicks.Count == 0) return;
            var sb = new StringBuilder();
            // Largest first, at most 25 sections, so per-method hot-path timing stays readable.
            var sections = new List<KeyValuePair<string, long>>(_sectionTicks);
            sections.Sort((a, b) => b.Value.CompareTo(a.Value));
            int shown = Math.Min(sections.Count, 25);
            for (int i = 0; i < shown; i++)
                sb.Append(sections[i].Key).Append('=')
                    .Append((sections[i].Value * 1000.0 / Stopwatch.Frequency).ToString("F1")).Append("ms ");
            CoopMod.Logger.LogWarning($"[PROFILER] {sb}");
            _sectionTicks.Clear();
        }
    }

    internal static class ProfilerState
    {
        public static float ManagedStart;
        public static float FrameSum;
        public static float ManagedSum;
        public static int Frames;
        public static float LastFrame;
        public static float LastManaged;
        public static int GcAtFrameStart;
        public static float NextReport;
        public static int GcGen0Start;
        public static int GcGen1Start;
    }

    // Runs FIRST in the Update phase — marks the start of managed work for the frame.
    [DefaultExecutionOrder(-30000)]
    public class FrameProfilerStart : MonoBehaviour
    {
        private void Update()
        {
            if (!FrameProfiler.Enabled)
                return;

            float now = Time.realtimeSinceStartup;
            ProfilerState.ManagedStart = now;
            int collections = System.GC.CollectionCount(0);
            if (ProfilerState.LastFrame > 0f)
            {
                float frame = now - ProfilerState.LastFrame;
                ProfilerState.FrameSum += frame;
                ProfilerState.Frames++;
                FrameProfiler.CloseFrame(frame, ProfilerState.LastManaged,
                    collections - ProfilerState.GcAtFrameStart);
            }
            ProfilerState.LastFrame = now;
            ProfilerState.LastManaged = 0f;
            ProfilerState.GcAtFrameStart = collections;

            if (now < ProfilerState.NextReport) return;
            ProfilerState.NextReport = now + 5f;
            if (ProfilerState.Frames == 0) return;
            float avgFrame = ProfilerState.FrameSum / ProfilerState.Frames;
            float fps = ProfilerState.Frames / ProfilerState.FrameSum;
            float avgManaged = ProfilerState.ManagedSum / ProfilerState.Frames;
            float avgNative = avgFrame - avgManaged;
            int gcGen0 = System.GC.CollectionCount(0) - ProfilerState.GcGen0Start;
            int gcGen1 = System.GC.CollectionCount(1) - ProfilerState.GcGen1Start;
            ProfilerState.GcGen0Start = System.GC.CollectionCount(0);
            ProfilerState.GcGen1Start = System.GC.CollectionCount(1);
            long mem = System.GC.GetTotalMemory(false);
            CoopMod.Logger.LogWarning($"[PROFILER] fps={fps:F1} frame={avgFrame * 1000f:F1}ms managed-all={avgManaged * 1000f:F1}ms native={avgNative * 1000f:F1}ms gc0={gcGen0} gc1={gcGen1} heap={mem / 1048576}mb frames={ProfilerState.Frames}");
            ProfilerState.FrameSum = 0f;
            ProfilerState.Frames = 0;
            ProfilerState.ManagedSum = 0f;
        }
    }

    // Runs LAST in the LateUpdate phase — marks the end of managed work for the frame.
    [DefaultExecutionOrder(30000)]
    public class FrameProfilerEnd : MonoBehaviour
    {
        private void LateUpdate()
        {
            if (!FrameProfiler.Enabled)
                return;

            float managed = Time.realtimeSinceStartup - ProfilerState.ManagedStart;
            ProfilerState.ManagedSum += managed;
            ProfilerState.LastManaged = managed;
        }
    }
}
