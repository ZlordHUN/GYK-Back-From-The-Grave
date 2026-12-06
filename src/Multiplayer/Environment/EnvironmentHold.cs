using System;
using System.Collections.Generic;
using System.Linq;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Identity. A hold is keyed by the running graph's name (the FlowGraph the store node runs in), and the graph's end
    /// releases it under its script name. Every shipped script name is its graph's name (CustomFlowScript.Create passes the
    /// requested name, and the duplicated-name assets are looked up by that name), so the two agree for every shipped graph.
    /// A graph whose custom script name differs would release by its script name at its end and be caught by the stale check.
    /// The temporary environment that a running scene holds on this machine (slice d-cov5w, notes CS and DW).
    /// A scene that stores its preset or its weather engine state, changes it, and restores it later makes a
    /// change that lasts only while the scene runs. While a hold is open, the change stays on this machine:
    /// the scene's own writes are not sent to the host, and the host's weather stream does not apply on this
    /// machine, so the held look is not undone. The native store is a single slot, so a restore clears the
    /// kind's hold whichever graph runs it. A hold is also released when the graph that opened it ends, so a
    /// scene that never restores cannot block the stream for good.
    /// Kinds: <see cref="PresetKind"/> (GameSave's stored environment preset) and <see cref="EngineKind"/>
    /// (EnvironmentEngine's stored engine state). Calls come from the main game thread and from the weather
    /// receive callback, so each call takes the lock.
    /// </summary>
    internal static class EnvironmentHold
    {
        internal const string PresetKind = "preset";
        internal const string EngineKind = "engine";

        /// <summary>
        /// The clock hold of Flow_WaitDay (slice d-cov5j, note EM). While the node's time-lapse runs on a guest, the host's clock
        /// broadcast does not apply here, so the lapse is local presentation. Released at the node's Finished output, at the graph's
        /// end, at a session reset, and by the stale check on a clock receive.
        /// </summary>
        internal const string ClockKind = "clock";

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, string> Owners = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// The names of the graphs running on this machine, read by the stale check. Null when the game has not set it or cannot
        /// read every running graph: then nothing is released, because a running scene's hold must never be released by mistake.
        /// The game sets it when the guest's scene code starts (SceneWriteGuestLive), from EnvironmentHoldLiveness.
        /// </summary>
        internal static Func<IEnumerable<string>> RunningGraphNames = null;

        /// <summary>True while any hold is open on this machine.</summary>
        internal static bool IsHeld
        {
            get
            {
                lock (Gate)
                    return Owners.Count > 0;
            }
        }

        /// <summary>True while the given kind's hold is open.</summary>
        internal static bool IsHeldFor(string kind)
        {
            lock (Gate)
                return kind != null && Owners.ContainsKey(kind);
        }

        /// <summary>
        /// True while a weather or environment hold is open (the preset or the engine kind). The clock hold of a time-lapse does not
        /// count: it stops the host's clock, not the weather, so the weather stream and the environment writes keep their behaviour.
        /// </summary>
        internal static bool IsWeatherHeld
        {
            get
            {
                lock (Gate)
                    return Owners.ContainsKey(PresetKind) || Owners.ContainsKey(EngineKind);
            }
        }

        /// <summary>True when the host's weather stream may apply on this machine. False while a weather or environment hold is open.</summary>
        internal static bool StreamMayApply() => !IsWeatherHeld;

        /// <summary>The store of a scene: the kind is held until its restore or until the owner ends.</summary>
        internal static void Store(string kind, string owner)
        {
            if (kind == null)
                return;
            lock (Gate)
                Owners[kind] = owner ?? string.Empty;
        }

        /// <summary>The restore of a scene: the kind's stored slot is consumed, so its hold ends.</summary>
        internal static void Restore(string kind)
        {
            if (kind == null)
                return;
            lock (Gate)
                Owners.Remove(kind);
        }

        /// <summary>The end of a graph run: every hold it opened ends.</summary>
        internal static void ReleaseOwner(string owner)
        {
            if (owner == null)
                return;
            lock (Gate)
            {
                var ended = new List<string>();
                foreach (KeyValuePair<string, string> pair in Owners)
                    if (string.Equals(pair.Value, owner, StringComparison.Ordinal))
                        ended.Add(pair.Key);
                foreach (string kind in ended)
                    Owners.Remove(kind);
            }
        }

        /// <summary>
        /// The safety net (slice d-cov5w, fix round). Releases every hold whose owner graph is not in <paramref name="running"/>, and
        /// logs each release through <paramref name="log"/>. Returns the number released.
        /// </summary>
        internal static int ReleaseStale(IEnumerable<string> running, Action<string> log)
        {
            if (running == null)
                return 0;
            var live = new HashSet<string>(running.Where(name => name != null), StringComparer.Ordinal);
            var released = new List<KeyValuePair<string, string>>();
            lock (Gate)
            {
                foreach (KeyValuePair<string, string> pair in Owners)
                    if (!live.Contains(pair.Value))
                        released.Add(pair);
                foreach (KeyValuePair<string, string> pair in released)
                    Owners.Remove(pair.Key);
            }
            if (log != null)
                foreach (KeyValuePair<string, string> pair in released)
                    log("Released stale environment hold '" + pair.Key + "' of graph '" + pair.Value + "': the graph is not running.");
            return released.Count;
        }

        /// <summary>
        /// Runs the stale check when a hold is open. If the running-graph list cannot be read, nothing is released.
        /// </summary>
        internal static int ReleaseStaleHolds(Action<string> log)
        {
            if (!IsHeld)
                return 0;
            Func<IEnumerable<string>> source = RunningGraphNames;
            if (source == null)
                return 0;
            IEnumerable<string> running;
            try
            {
                running = source();
                if (running != null)
                    running = running.ToList();
            }
            catch (Exception)
            {
                return 0;
            }
            return ReleaseStale(running, log);
        }

        /// <summary>A new session or a leave: no hold survives.</summary>
        internal static void Clear()
        {
            lock (Gate)
                Owners.Clear();
        }
    }
}
