using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The observers' record of host approvals (decision 89-92, the fan-out of the approval). A notice is
    /// accepted only from the current host, in the current session generation, with a sequence above the last
    /// one. The runner's lobby-host session is admitted only for the approved (runner, scene, nonce). The
    /// approval closes at the scene's end, the runner leaving, or a session reset.
    /// </summary>
    internal sealed class SceneStartApprovals
    {
        private readonly Func<ulong> currentHost;
        private readonly Func<ulong> currentGeneration;
        private readonly Dictionary<string, bool> open = new Dictionary<string, bool>(StringComparer.Ordinal);
        private ulong lastSequence;

        public SceneStartApprovals(Func<ulong> currentHost, Func<ulong> currentGeneration)
        {
            this.currentHost = currentHost ?? throw new ArgumentNullException(nameof(currentHost));
            this.currentGeneration = currentGeneration ?? throw new ArgumentNullException(nameof(currentGeneration));
        }

        public int OpenCount => open.Count;

        /// <summary>Accepts one approval notice. Anything but the current host's current notice is ignored.</summary>
        public bool TryAccept(ulong sender, byte[] record)
        {
            if (sender == 0UL || sender != currentHost())
                return false;
            if (!SceneStartWire.TryDecodeNotice(record, out ulong runner, out string scene, out byte[] nonce,
                    out ulong generation, out ulong sequence))
                return false;
            if (generation != currentGeneration() || sequence <= lastSequence)
                return false;
            lastSequence = sequence;
            open[Key(runner, scene, nonce)] = true;
            return true;
        }

        /// <summary>True when the runner's start of this scene with this nonce was approved and is still open.</summary>
        public bool IsApproved(ulong runner, string scene, byte[] nonce)
        {
            return nonce != null && open.ContainsKey(Key(runner, scene, nonce));
        }

        /// <summary>True when the runner has an open approval for the scene, whatever its nonce (the cutscene frame carries no nonce).</summary>
        public bool IsApprovedRunner(ulong runner, string scene)
        {
            string prefix = runner.ToString() + "|" + scene + "|";
            foreach (string key in open.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>The scene's run ended: its approvals close.</summary>
        public void CloseScene(string scene)
        {
            var closing = new List<string>();
            foreach (string key in open.Keys)
            {
                if (key.Contains("|" + scene + "|"))
                    closing.Add(key);
            }

            foreach (string key in closing)
                open.Remove(key);
        }

        /// <summary>The runner left the session: its approvals close.</summary>
        public void CloseRunner(ulong runner)
        {
            string prefix = runner.ToString() + "|";
            var closing = new List<string>();
            foreach (string key in open.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    closing.Add(key);
            }

            foreach (string key in closing)
                open.Remove(key);
        }

        /// <summary>A session reset clears every approval and the sequence.</summary>
        public void Reset()
        {
            open.Clear();
            lastSequence = 0UL;
        }

        private static string Key(ulong runner, string scene, byte[] nonce)
        {
            return runner.ToString() + "|" + scene + "|" + BitConverter.ToString(nonce);
        }
    }

    /// <summary>
    /// The one approval store of this process, read by the retained cutscene receiver's gate (decisions 89-92). Null
    /// until the guest or the host first asks for it; a null store admits no member runner.
    /// </summary>
    internal static class SceneStartApprovalGate
    {
        public static SceneStartApprovals Store { get; set; }

        /// <summary>
        /// The host's session-only log state for lobby-host scenes that guests run (decisions 93 and CI). It is
        /// replaced at each session reset. Until then the coverage table is empty, so every scene is "not covered".
        /// </summary>
        public static LobbyHostRunLedger RunLedger { get; set; } = new LobbyHostRunLedger(scene => false);

        public static bool IsApprovedSceneRunner(ulong runner, string sceneId)
        {
            return Store != null && Store.IsApprovedRunner(runner, sceneId);
        }

        /// <summary>
        /// The host records one guest's lobby-host session announce and logs what the host cannot check. Only the
        /// lobby host logs; a guest and a single-player session record nothing. It changes no admission and no effect.
        /// </summary>
        public static void NoteGuestAnnounce(ulong runner, string scene, bool admitted, bool localIsHost,
            Action<string> log)
        {
            LobbyHostRunLedger ledger = RunLedger;
            if (!localIsHost || ledger == null)
                return;
            WriteLine(ledger.Start(runner, scene), log);
            if (!admitted)
                WriteLine(ledger.NoteRefused(runner, scene), log);
        }

        /// <summary>The host's own copy of a lobby-host scene starts. Only the lobby host records it.</summary>
        public static void NoteHostRunStarted(ulong hostSteamId, string scene, bool localIsHost, Action<string> log)
        {
            LobbyHostRunLedger ledger = RunLedger;
            if (!localIsHost || ledger == null)
                return;
            WriteLine(ledger.Start(hostSteamId, scene), log);
        }

        /// <summary>A copy of a lobby-host scene ended on the runner (its completion frame or the host's own end).</summary>
        public static void NoteRunEnded(ulong runner, string scene)
        {
            LobbyHostRunLedger ledger = RunLedger;
            if (ledger != null)
                ledger.End(runner, scene);
        }

        /// <summary>A member left: its live copies are released in the host's log (note GC).</summary>
        public static void NoteRunnerLeft(ulong runner)
        {
            LobbyHostRunLedger ledger = RunLedger;
            if (ledger != null)
                ledger.EndRunner(runner);
        }

        /// <summary>A session reset: both ledgers start empty, with the current coverage answer.</summary>
        public static void ResetRunLedger(Func<string, bool> isCovered)
        {
            RunLedger = new LobbyHostRunLedger(isCovered);
        }

        private static void WriteLine(string line, Action<string> log)
        {
            if (line != null && log != null)
                log(line);
        }
    }

    /// <summary>
    /// The host's log of lobby-host scenes that guests run (decisions 93 and CI). Log only: it never changes an
    /// admission, a refusal or an effect. It keeps two once-per-scene logs (an unapproved guest announce, and two
    /// copies running at once) and the live copies by runner, so a second copy can be seen. A runner's copy ends
    /// at its completion frame. A copy whose completion never arrives stays live until the session resets, so a
    /// later duplicate log can be a false alarm; the log says only what the host saw.
    /// </summary>
    internal sealed class LobbyHostRunLedger
    {
        private readonly Func<string, bool> isCovered;
        private readonly Dictionary<string, List<ulong>> live = new Dictionary<string, List<ulong>>(StringComparer.Ordinal);
        private readonly HashSet<string> refusalLogged = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> duplicateLogged = new HashSet<string>(StringComparer.Ordinal);

        public LobbyHostRunLedger(Func<string, bool> isCovered)
        {
            this.isCovered = isCovered ?? (scene => false);
        }

        public int LiveScenes => live.Count;

        /// <summary>True when the runner's copy of the scene started and has not ended (this session).</summary>
        public bool IsLive(ulong runner, string scene)
        {
            List<ulong> runners;
            return runner != 0UL && !string.IsNullOrEmpty(scene) && live.TryGetValue(scene, out runners) &&
                runners.Contains(runner);
        }

        /// <summary>The first refused guest announce of the scene returns its log line; later ones return null.</summary>
        public string NoteRefused(ulong runner, string scene)
        {
            if (runner == 0UL || string.IsNullOrEmpty(scene) || !refusalLogged.Add(scene))
                return null;
            return "[LobbyHostRun] Refused an unapproved guest lobby-host scene \"" + scene + "\" from " + runner +
                "; coverage: " + (isCovered(scene) ? "covered" : "not covered") +
                ". Its shared changes are not host-checked; the guest's own copy runs.";
        }

        /// <summary>
        /// Records a copy starting. When another runner's copy of the scene is live, the first such duplicate of the
        /// scene returns its log line; later ones return null.
        /// </summary>
        public string Start(ulong runner, string scene)
        {
            if (runner == 0UL || string.IsNullOrEmpty(scene))
                return null;
            List<ulong> runners;
            if (!live.TryGetValue(scene, out runners))
            {
                runners = new List<ulong>();
                live[scene] = runners;
            }

            bool otherRunnerLive = runners.Exists(other => other != runner);
            if (!runners.Contains(runner))
                runners.Add(runner);
            if (!otherRunnerLive || !duplicateLogged.Add(scene))
                return null;
            return "[LobbyHostRun] Two copies of lobby-host scene \"" + scene + "\" run at once (runner " + runner +
                " is one). Each copy applies its own effects; logged once per scene.";
        }

        /// <summary>A member left: every copy it had live ends in the log.</summary>
        public void EndRunner(ulong runner)
        {
            var emptied = new List<string>();
            foreach (KeyValuePair<string, List<ulong>> pair in live)
            {
                pair.Value.Remove(runner);
                if (pair.Value.Count == 0)
                    emptied.Add(pair.Key);
            }

            foreach (string scene in emptied)
                live.Remove(scene);
        }

        public void End(ulong runner, string scene)
        {
            List<ulong> runners;
            if (string.IsNullOrEmpty(scene) || !live.TryGetValue(scene, out runners))
                return;
            runners.Remove(runner);
            if (runners.Count == 0)
                live.Remove(scene);
        }

        public void Clear()
        {
            live.Clear();
            refusalLogged.Clear();
            duplicateLogged.Clear();
        }
    }
}
