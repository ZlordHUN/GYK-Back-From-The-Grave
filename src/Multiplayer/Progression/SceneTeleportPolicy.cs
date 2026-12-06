using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>What a receiver decided for one authenticated scene-teleport frame. Values are pinned.</summary>
    internal enum SceneTeleportAcceptance : byte
    {
        Accepted = 0,
        /// <summary>The frame could not be decoded or was absent.</summary>
        Invalid = 1,
        /// <summary>The authenticated sender is not the frame's runner.</summary>
        NotFromRunner = 2,
        /// <summary>The frame's session epoch is not this session's epoch.</summary>
        StaleSession = 3,
        /// <summary>No cutscene of a runner is running on this machine.</summary>
        NoRunningScene = 4,
        /// <summary>The frame names another runner or another scene than the running one.</summary>
        OtherScene = 5,
        /// <summary>The same teleport of the running scene was already applied; it is not applied again.</summary>
        Duplicate = 6
    }

    /// <summary>
    /// The pure decisions of decision 87-88. Native glue supplies every fact (the running scene, the local
    /// participation, the session epoch, the online state); the rules here are the ones the suites execute.
    /// </summary>
    internal static class SceneTeleportPolicy
    {
        /// <summary>
        /// Judges one frame against the running scene. Only the runner's own frame, in this session, for the scene
        /// that is running here, counts.
        /// </summary>
        internal static SceneTeleportAcceptance Judge(ulong sender, ulong localEpoch, bool sceneRunning,
            ulong runningRunner, string runningScene, SceneTeleportFrame.Frame frame)
        {
            if (frame == null) return SceneTeleportAcceptance.Invalid;
            if (sender == 0UL || frame.Runner != sender) return SceneTeleportAcceptance.NotFromRunner;
            if (localEpoch == 0UL || frame.SessionEpoch != localEpoch) return SceneTeleportAcceptance.StaleSession;
            if (!sceneRunning) return SceneTeleportAcceptance.NoRunningScene;
            if (runningRunner != frame.Runner || !string.Equals(runningScene, frame.Scene, StringComparison.Ordinal))
                return SceneTeleportAcceptance.OtherScene;
            return SceneTeleportAcceptance.Accepted;
        }

        /// <summary>A receiving machine moves its own player only for an accepted frame and only when that player participates.</summary>
        internal static bool MovesLocalPlayer(SceneTeleportAcceptance judged, bool localIsParticipant)
        {
            return judged == SceneTeleportAcceptance.Accepted && localIsParticipant;
        }

        /// <summary>
        /// A story cutscene that cannot show where it is admits no remote participant (decision 87). A cutscene that
        /// is not a story cutscene keeps the old rule: every machine admits it.
        /// </summary>
        internal static bool AdmitsUnscopedStart(bool storyCutscene, bool hasScope)
        {
            return hasScope || !storyCutscene;
        }

        /// <summary>The catalog id of the owner's prologue (StoryCatalog/BaseGame/Prologue.json, catalogId).</summary>
        internal const string PrologueCatalogId = "base-game.prologue";

        /// <summary>
        /// Whether a remote cutscene start is admitted on this machine. A mirrored cutscene keeps today's path (its own
        /// mirror rule decides). A scoped cutscene, or one that is not a story cutscene, keeps today's path. An unscoped
        /// live-observation story cutscene uses the runner's live position as its scope: nobody is admitted while that
        /// position is unknown, and a receiver is admitted only within the activation distance of it (decision 87).
        /// </summary>
        internal static bool AdmitsRemoteStart(bool storyCutscene, bool hasScope, bool mirrored, bool runnerPositionKnown,
            float distanceToRunner, float activationDistance, bool prologue)
        {
            if (mirrored) return true;
            // The owner's prologue keeps today's admission in every case: the unscoped rule never reaches it.
            if (prologue) return true;
            if (AdmitsUnscopedStart(storyCutscene, hasScope)) return true;
            if (!runnerPositionKnown) return false;
            return distanceToRunner <= activationDistance;
        }

        /// <summary>
        /// A player moves for the follow point only when nothing holds it: no window open, not asleep, not under script
        /// control, not in a cutscene (its own or a remote one), and not already teleporting. A player who is not free
        /// stays armed and is checked again on the next tick.
        /// </summary>
        internal static bool IsFreeToFollow(bool windowOpen, bool sleeping, bool scriptControlled, bool inCutscene,
            bool teleporting)
        {
            return !windowOpen && !sleeping && !scriptControlled && !inCutscene && !teleporting;
        }

        /// <summary>The follow point's own admission conditions, checked before the admission itself.</summary>
        internal static bool MayFollow(bool free, bool inRange, bool zoneMatches, bool alreadyParticipant)
        {
            return free && inRange && zoneMatches && !alreadyParticipant;
        }

        /// <summary>
        /// The checks the observed join runs, made before the follow point moves the player: the sender is still a
        /// remote player, the scene is still the selected one, and the actor is still admitted. A refused check means no move.
        /// </summary>
        internal static bool MayMoveForJoin(bool senderCurrent, bool sceneCurrent, bool actorAdmitted)
        {
            return senderCurrent && sceneCurrent && actorAdmitted;
        }

        /// <summary>
        /// The runner sends its teleport only in an online session, inside its own open shadow presentation, for its
        /// own player, outside the intro and never while it applies a remote presentation. Single-player sends nothing.
        /// </summary>
        internal static bool EmitsTeleport(bool onlineCoop, bool shadowOpen, bool ownPlayer, bool introPhase,
            bool applyingRemote)
        {
            return onlineCoop && shadowOpen && ownPlayer && !introPhase && !applyingRemote;
        }

        /// <summary>A player who becomes a participant of a running scene takes the runner's current lock at once.</summary>
        internal static bool TakesLockOnJoin(bool joined, bool runnerLockKnown)
        {
            return joined && runnerLockKnown;
        }
    }

    /// <summary>
    /// The state one running scene keeps on a machine: its follow point (decision 88), the origin and destination of
    /// the teleport that opened it, and the last teleport lock each runner sent (decision 86, lock on join). Closing
    /// the state drops everything, so nothing outlives the scene.
    /// </summary>
    internal sealed class SceneTeleportState
    {
        private readonly SceneFollowPoint follow = new SceneFollowPoint();
        private readonly Dictionary<ulong, RunnerLock> locks = new Dictionary<ulong, RunnerLock>();
        private string scene = string.Empty;
        private string originZone = string.Empty;
        private float originX;
        private float originY;
        private float destinationX;
        private float destinationY;

        internal struct RunnerLock
        {
            internal RunnerLock(bool locked, int param)
            {
                Locked = locked;
                Param = param;
            }

            internal bool Locked { get; }
            internal int Param { get; }
        }

        private bool joinWarned;

        internal bool IsOpen => follow.IsOpen;
        internal ulong Runner => follow.Runner;
        internal string Scene => scene;
        internal string OriginZone => originZone;
        internal float OriginX => originX;
        internal float OriginY => originY;
        internal float DestinationX => destinationX;
        internal float DestinationY => destinationY;
        internal int ParticipantCount => follow.ParticipantCount;
        internal bool IsParticipant(ulong player) => follow.IsParticipant(player);

        /// <summary>
        /// Applies one authenticated frame. An accepted frame opens the follow point for the running scene, or moves
        /// it to the new origin when the same scene teleports again. A duplicate of the applied teleport changes
        /// nothing, so a participant already moved is not moved twice.
        /// </summary>
        internal SceneTeleportAcceptance Accept(ulong sender, ulong localEpoch, bool sceneRunning, ulong runningRunner,
            string runningScene, SceneTeleportFrame.Frame frame)
        {
            SceneTeleportAcceptance judged = SceneTeleportPolicy.Judge(
                sender, localEpoch, sceneRunning, runningRunner, runningScene, frame);
            if (judged != SceneTeleportAcceptance.Accepted) return judged;

            bool sameScene = follow.IsOpen && follow.Runner == frame.Runner &&
                             string.Equals(scene, frame.Scene, StringComparison.Ordinal);
            if (sameScene)
            {
                if (originX == frame.OriginX && originY == frame.OriginY &&
                    destinationX == frame.DestinationX && destinationY == frame.DestinationY &&
                    string.Equals(originZone, frame.OriginZone, StringComparison.Ordinal))
                {
                    return SceneTeleportAcceptance.Duplicate;
                }

                if (!follow.Relocate(frame.SessionEpoch, frame.OriginZone)) return SceneTeleportAcceptance.Invalid;
            }
            else
            {
                if (!follow.TryOpen(frame.Runner, frame.SessionEpoch, frame.Scene, frame.OriginZone))
                    return SceneTeleportAcceptance.Invalid;
                scene = frame.Scene;
                joinWarned = false;
                // A new scene starts with the runner's lock as this machine last heard it, and no other runner's.
                RemoveLocksExcept(frame.Runner);
            }

            follow.MarkParticipant(frame.Runner);
            originX = frame.OriginX;
            originY = frame.OriginY;
            originZone = frame.OriginZone;
            destinationX = frame.DestinationX;
            destinationY = frame.DestinationY;
            return SceneTeleportAcceptance.Accepted;
        }

        /// <summary>True once per scene: the first time a follow-point join fails after its move, so it is logged once.</summary>
        internal bool TakeJoinWarning()
        {
            if (joinWarned) return false;
            joinWarned = true;
            return true;
        }

        /// <summary>Records the teleport lock a runner sent, for the join that may come later.</summary>
        internal void RecordLock(ulong runner, bool locked, int param)
        {
            if (runner == 0UL) return;
            locks[runner] = new RunnerLock(locked, param);
        }

        /// <summary>The runner's last lock, when this machine has heard one.</summary>
        internal bool TryGetLock(ulong runner, out RunnerLock runnerLock)
        {
            return locks.TryGetValue(runner, out runnerLock);
        }

        /// <summary>The follow point's admission (decision 88), with the caller's zone and range facts.</summary>
        internal SceneFollowPoint.Outcome AdmitAtOrigin(ulong player, ulong localEpoch, string zone,
            bool inActivationRange, bool atDestination)
        {
            return follow.TryAdmit(player, localEpoch, zone, inActivationRange, atDestination);
        }

        /// <summary>A participant moved by the scene's own teleport is recorded, so the follow point never moves it again.</summary>
        internal void MarkMovedParticipant(ulong player)
        {
            follow.MarkParticipant(player);
        }

        /// <summary>A departure: the runner leaving closes the scene, any other player is only removed.</summary>
        internal void OnPlayerLeft(ulong player)
        {
            follow.OnPlayerLeft(player);
            if (!follow.IsOpen) Close();
        }

        /// <summary>The scene ended or the session reset: the follow point, its origin and every lock are dropped.</summary>
        internal void Close()
        {
            follow.Close();
            scene = string.Empty;
            originZone = string.Empty;
            originX = 0f;
            originY = 0f;
            destinationX = 0f;
            destinationY = 0f;
            locks.Clear();
            joinWarned = false;
        }

        private void RemoveLocksExcept(ulong runner)
        {
            if (locks.Count == 0) return;
            var stale = new List<ulong>();
            foreach (ulong key in locks.Keys)
            {
                if (key != runner) stale.Add(key);
            }

            foreach (ulong key in stale) locks.Remove(key);
        }
    }
}
