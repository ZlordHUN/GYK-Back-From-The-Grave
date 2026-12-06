using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>The host's live reads for scene.start:v1. The tests supply a fake; the game supplies the catalog and campaign.</summary>
    internal interface ISceneStartHostFacts
    {
        /// <summary>
        /// The scene is in the catalog. Reports whether the lobby host executes it, and its start kind: a
        /// <see cref="SceneStartWire.NamedKind"/> value for a named-route start, <see cref="SceneStartWire.OpenKind"/> when every
        /// trigger is an open route (d-cov3c), or 0 when it is neither.
        /// </summary>
        bool TryReadScene(string sceneId, out bool lobbyHostScene, out byte startKind);

        /// <summary>
        /// Whether the request may start this scene's object event: a scene that is not an object event start is
        /// admitted as before. An object event start (decision 106, note ET) needs the event object the request names, and
        /// the death of that object granted to the requester.
        /// </summary>
        bool ObjectEventAdmitted(string sceneId, ulong runner, long eventUniqueId, string eventObjId);

        /// <summary>
        /// The host's live view of the guest's character: its position and zone. False when the host has no live position
        /// for that guest (the anti-spoof check then answers NotInScope).
        /// </summary>
        bool TryReadLivePosition(ulong runner, out float x, out float y, out float z, out string zoneId);

        /// <summary>Every personal-grant prerequisite of the scene has succeeded on the host. Passes when the catalog gives none.</summary>
        bool PreconditionsMet(string sceneId, ulong runner);

        /// <summary>The scene's one-shot record is done on the host: a one-time linked quest has succeeded.</summary>
        bool AlreadyDone(string sceneId);

        /// <summary>
        /// A craft-end start (decision 113, note FX): the sender's completion at the station names the scene's craft end
        /// script, proven by its completion token or its station craft lease. Read-only.
        /// </summary>
        bool CraftEndHolds(string sceneId, ulong runner, long stationUniqueId);

        /// <summary>The host's own game is running this scene now (its own copy, which the book does not record).</summary>
        bool HostRunsScene(string sceneId);

        /// <summary>
        /// The one copy key of the scene (note GC): a mixed scene's named and open names share its cutscene id, and every
        /// other scene keeps its name. The book and the run log are keyed by it.
        /// </summary>
        string CopyKey(string sceneId);

        /// <summary>
        /// The host's game is in a cutscene the lobby-host run ledger does not record, so it may be running this scene.
        /// Unknown counts as possibly running: a covered start is then refused Busy (decision 90, fail closed).
        /// </summary>
        bool HostActivityUnseen();
    }

    /// <summary>
    /// The host's live reads for an object-graph start (decision 116, note GG, kind <see cref="SceneStartWire.ObjectGraphKind"/>).
    /// Read-only. Without them the host answers nothing to such a request (fail closed).
    /// </summary>
    internal interface ISceneObjectGraphHostFacts
    {
        /// <summary>
        /// The object with this shared identity on the host: its object ID (WorldGameObject.obj_id), its position and its zone.
        /// False when no such object exists on the host.
        /// </summary>
        bool TryReadObject(long objectUniqueId, out string objId, out float x, out float y, out string zoneId);

        /// <summary>
        /// The host's clock in seconds, read when a minted object token or an open copy record is set and when its backstop is checked
        /// (slice s-body3b; slice g-life1 for the open copy records).
        /// </summary>
        float ClockSeconds();
    }

    /// <summary>Sends the approval notice to every member (host to each member on opcode 131). Fail-closed when absent.</summary>
    internal interface ISceneStartApprovalFanOut
    {
        void SendApproval(ulong runner, string sceneId, byte[] nonce, ulong sessionGeneration, ulong hostSequence);
    }

    /// <summary>
    /// The host's live inputs for scene.start:v1. The composition reads <see cref="Current"/> when it registers the
    /// route. Without them the host refuses every request by not answering (fail closed).
    /// </summary>
    internal sealed class SceneStartHostSeams
    {
        public static readonly SceneStartHostSeams Unavailable = new SceneStartHostSeams(null, null, SceneStartCoverage.Empty);

        private static SceneStartHostSeams installed = Unavailable;

        public SceneStartHostSeams(ISceneStartHostFacts facts, ISceneStartApprovalFanOut fanOut, SceneStartCoverage coverage)
            : this(facts, fanOut, coverage, null)
        {
        }

        public SceneStartHostSeams(ISceneStartHostFacts facts, ISceneStartApprovalFanOut fanOut, SceneStartCoverage coverage,
            ISceneObjectGraphHostFacts objectGraphs)
        {
            Facts = facts;
            FanOut = fanOut;
            Coverage = coverage ?? SceneStartCoverage.Empty;
            ObjectGraphs = objectGraphs;
        }

        public ISceneStartHostFacts Facts { get; }
        public ISceneStartApprovalFanOut FanOut { get; }
        public SceneStartCoverage Coverage { get; }

        /// <summary>The object-graph reads (decision 116). Null until the game installs them: such a request is then not answered.</summary>
        public ISceneObjectGraphHostFacts ObjectGraphs { get; }

        public static SceneStartHostSeams Current => installed;

        public static void Install(SceneStartHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
