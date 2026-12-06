using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's live facts about one scene.start:v1 request (decision 89-92). The host reads them, so the
    /// policy stays pure and testable with modeled parties of two to four.
    /// </summary>
    internal sealed class SceneStartFacts
    {
        /// <summary>The sender is an admitted member of this session (checked before this policy runs).</summary>
        public bool SenderAdmitted;
        /// <summary>The request's session generation is the host's current generation.</summary>
        public bool SessionCurrent;
        /// <summary>The nonce has not been seen for this sender in this generation.</summary>
        public bool NonceFresh;
        /// <summary>The sequence is above the last one the host saw from this sender.</summary>
        public bool SequenceAdvances;
        /// <summary>The scene exists in the catalog and is executed by the lobby host.</summary>
        public bool LobbyHostScene;
        /// <summary>The scene's start kind (from the catalog), as <see cref="SceneStartWire"/> kind values.</summary>
        public byte SceneStartKind;
        /// <summary>
        /// The guest's reported position is within <see cref="SceneStartPolicy.LiveTolerance"/> of the host's live view of
        /// that guest's character, in the same zone. False when the host has no live position for the guest.
        /// </summary>
        public bool GuestAtLivePosition;
        /// <summary>Every catalog gate (task state, player and object parameter minimums, linked quests) holds on the host's state.</summary>
        public bool PreconditionsMet;
        /// <summary>A one-shot scene already recorded as done on the host.</summary>
        public bool AlreadyDone;
        /// <summary>This scene already runs for this campaign: on the host or for another guest.</summary>
        public bool AlreadyUnderWay;
        /// <summary>The scene's shared writes all have a host-checked lane.</summary>
        public bool Covered;
        /// <summary>
        /// A craft-end request's completion is proven on the host: the sender's just-finished completion token or its station
        /// craft lease names the script (decision 113). Only read for <see cref="SceneStartWire.CraftEndKind"/>.
        /// </summary>
        public bool CraftEndProven;
        /// <summary>
        /// The host's game is in a cutscene that the lobby-host run ledger does not record for this scene, so the host may be
        /// running it. Unknown is not idle: a covered start is refused Busy (decision 90, fail closed).
        /// </summary>
        public bool HostActivityUnseen;
    }

    /// <summary>
    /// The coverage answer (decision 90, decision 92). A scene is covered only when its list entry or the catalog
    /// lookup says so. <see cref="Empty"/> covers nothing, so every name-started scene is NotCovered. The game passes
    /// the generated lookup (<c>StoryCatalogRuntime.IsSharedWriteCovered</c>); the tests pass a list.
    /// </summary>
    internal sealed class SceneStartCoverage
    {
        public static readonly SceneStartCoverage Empty = new SceneStartCoverage(new string[0]);

        private readonly HashSet<string> covered;
        private readonly Func<string, bool> lookup;

        public SceneStartCoverage(IEnumerable<string> coveredScenes)
        {
            covered = new HashSet<string>(StringComparer.Ordinal);
            if (coveredScenes == null) return;
            foreach (string scene in coveredScenes)
            {
                if (!string.IsNullOrEmpty(scene))
                    covered.Add(scene);
            }
        }

        /// <summary>A coverage answer read from a lookup (the generated catalog field in the game). Null covers nothing.</summary>
        public SceneStartCoverage(Func<string, bool> isCovered)
            : this(new string[0])
        {
            lookup = isCovered;
        }

        public int Count => covered.Count;

        public bool IsCovered(string sceneId)
        {
            if (string.IsNullOrEmpty(sceneId))
                return false;
            return covered.Contains(sceneId) || (lookup != null && lookup(sceneId));
        }
    }

    /// <summary>
    /// The host's decision for scene.start:v1 (decisions 87 and 89-92). Checks run in this order, and the first
    /// failure answers: sender and session (no answer for an unadmitted sender, Stale otherwise), scope (the
    /// scene is a lobby-host scene), trigger kind, the anti-spoof position check, preconditions, one-shot, one copy
    /// at a time, coverage, and then Busy when the host may be running an unseen copy. Accepted is the only answer
    /// that lets the guest run the scene.
    /// </summary>
    internal static class SceneStartPolicy
    {
        /// <summary>
        /// The anti-spoof tolerance, in world units, between the guest's reported position and the host's live view of
        /// that guest's character. It equals <c>WALK_ARRIVAL_DIST</c> in
        /// <c>src/Multiplayer/Players/ObservedMovementPresentation.cs</c>: the distance at which the movement sync
        /// already treats a remote walk as arrived. A reported position outside it is a spoof or a stale report.
        /// </summary>
        public const float LiveTolerance = 24f;

        /// <summary>
        /// Returns the answer code, or <c>null</c> when no answer is sent (an unadmitted sender).
        /// </summary>
        public static byte? Decide(SceneStartFacts facts, byte requestKind)
        {
            if (facts == null || !facts.SenderAdmitted)
                return null;
            if (!facts.SessionCurrent || !facts.NonceFresh || !facts.SequenceAdvances)
                return SceneStartWire.StaleCode;
            if (!facts.LobbyHostScene)
                return SceneStartWire.NotInScopeCode;
            if (requestKind != facts.SceneStartKind)
                return SceneStartWire.WrongTriggerCode;
            // A craft-end start with no proven completion of its station is out of scope (decision 113). No new answer code.
            if (requestKind == SceneStartWire.CraftEndKind && !facts.CraftEndProven)
                return SceneStartWire.NotInScopeCode;
            if (!facts.GuestAtLivePosition)
                return SceneStartWire.NotInScopeCode;
            if (!facts.PreconditionsMet)
                return SceneStartWire.PreconditionCode;
            if (facts.AlreadyDone)
                return SceneStartWire.AlreadyDoneCode;
            if (facts.AlreadyUnderWay)
                return SceneStartWire.UnderWayCode;
            // An open start is not refused for its scene's coverage (decision 93, d-cov3c): the guest runs the scene anyway, so
            // its token is worth more than a refusal. Each covered write applies, and each uncovered write is answered NotCovered.
            if (!facts.Covered && requestKind != SceneStartWire.OpenKind)
                return SceneStartWire.NotCoveredCode;
            if (facts.HostActivityUnseen)
                return SceneStartWire.BusyCode;
            return SceneStartWire.AcceptedCode;
        }

        /// <summary>
        /// The anti-spoof check: the guest's reported position is in the same zone as the host's live view of that
        /// guest's character, and within <see cref="LiveTolerance"/> of it, measured in 2D over x and y as the existing
        /// cutscene distance check does (Distance2D). The approved scene's origin for decision 87's participants is
        /// this reported position, which the runner's cutscene frame already carries.
        /// </summary>
        public static bool IsWithinLiveTolerance(float reportedX, float reportedY, string reportedZone,
            float liveX, float liveY, string liveZone)
        {
            if (string.IsNullOrEmpty(reportedZone) || !string.Equals(reportedZone, liveZone, StringComparison.Ordinal))
                return false;
            float dx = reportedX - liveX, dy = reportedY - liveY;
            return dx * dx + dy * dy <= LiveTolerance * LiveTolerance;
        }
    }
}
