using System;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-settled deaths of ordinary objects (protocol revision 62): the
    /// combat sync's side of <see cref="ObjectDeathCoordinator"/>. A local hit
    /// that brings a tree or a stone to zero does not run its zero-health
    /// activity at once; the claim goes to the host's round (sub-type 14 from
    /// a client), the host answers the claimant (sub-type 15), and only the
    /// winner runs the activity, once, from its next update, where the
    /// pre-zero prefix lets that one call through and the revision-60 claim
    /// announces it as the death animation.
    /// </summary>
    public partial class CombatSync
    {
        internal const byte SubObjectDeathRequest = 14;
        internal const byte SubObjectDeathDecision = 15;

        // Never reset on a sync restart: an old reply must not name a fresh
        // attempt.
        private static ulong nextObjectDeathAttempt;

        // The object whose granted zero-health activity runs now. The
        // pre-zero prefix lets exactly that call through, once.
        private static WorldGameObject objectDeathBypass;

        // The granted run in progress: its object, and the attempt and host
        // revision that its death frame binds to. Set only for that run.
        private static WorldGameObject objectDeathRunTarget;
        private static CombatDeathBinding objectDeathRunBinding;

        // Inside a script's own zero-health action (Action_DoZeroHP), which is
        // never deferred.
        private static int objectDeathScriptDepth;

        private ObjectDeathCoordinator ObjectDeaths =>
            objectDeaths ?? (objectDeaths = new ObjectDeathCoordinator(new ObjectDeathPort(this)));

        internal static void EnterObjectDeathScript()
        {
            objectDeathScriptDepth++;
        }

        internal static void ExitObjectDeathScript()
        {
            if (objectDeathScriptDepth > 0)
                objectDeathScriptDepth--;
        }

        // The object of a claim and the world it was made in.
        private sealed class ObjectDeathTarget
        {
            internal WorldGameObject Wgo;
            internal long UniqueId;
            internal string ObjId;
            internal MainGame Game;
            internal GameSave Save;
            internal Transform WorldRoot;
            internal object WorldObjects;
            internal object WorldToken;
            internal object GameObject;
            internal object StateLifetime;
        }

        /// <summary>
        /// The pre-zero prefix, for a local hit: true when the hit's claim on
        /// an ordinary object is deferred and the native activity must not run
        /// now. False for the granted run itself, a script's zero, an object
        /// that is not ordinary, and while the sync cannot arbitrate.
        /// </summary>
        internal bool TryDeferLocalObjectDeath(WorldGameObject wgo)
        {
            if (wgo == null)
                return false;
            if (ReferenceEquals(objectDeathBypass, wgo))
            {
                objectDeathBypass = null;
                return false;
            }
            if (objectDeathScriptDepth > 0 || !CanArbitrateObjectDeaths() || !IsOrdinaryObjectDeath(wgo))
                return false;
            RefreshRemoteDeathWorld();
            ObjectDeathCoordinator deaths = ObjectDeaths;
            ObjectDeathTarget target = CaptureObjectDeathTarget(wgo);
            if (target == null || nextObjectDeathAttempt == ulong.MaxValue)
                return false;
            return deaths.TryDefer(target.UniqueId, target.ObjId, target,
                ++nextObjectDeathAttempt, Time.realtimeSinceStartup);
        }

        // Tool work on an object whose claim is pending is refused: it would
        // spend energy and durability on an object standing at zero.
        internal bool IsObjectDeathPending(WorldGameObject wgo)
        {
            ObjectDeathCoordinator deaths = objectDeaths;
            return wgo != null && deaths != null && deaths.PendingCount > 0 &&
                deaths.IsPending(wgo.unique_id, wgo.obj_id);
        }

        /// <summary>
        /// A local player's hit that the game's tool and craft checks let
        /// through, on an ordinary object already standing at zero with its
        /// latch spent: claim it again when this game's own claim on it was
        /// refused, went unanswered, or lost to a winner that showed nothing
        /// for twenty seconds, or when this game holds nothing of it (a save
        /// loaded with the object at zero). Never while its disappear
        /// animation plays (its activity ran, however it ran, and the
        /// replacement is pending), nor for a state this game saw die.
        /// </summary>
        internal bool TryClaimObjectDeathAgain(WorldGameObject wgo)
        {
            if (wgo == null || objectDeathScriptDepth > 0 || wgo.playing_disappearing_anim ||
                !CanArbitrateObjectDeaths() || !IsOrdinaryObjectDeath(wgo))
                return false;
            RefreshRemoteDeathWorld();
            ObjectDeathCoordinator deaths = ObjectDeaths;
            float now = Time.realtimeSinceStartup;
            if (!deaths.MayClaimAgain(wgo.unique_id, wgo.obj_id, now))
                return false;
            ObjectDeathTarget target = CaptureObjectDeathTarget(wgo);
            if (target == null || nextObjectDeathAttempt == ulong.MaxValue)
                return false;
            return deaths.TryClaimAgain(target.UniqueId, target.ObjId, target,
                ++nextObjectDeathAttempt, now);
        }

        private bool CanArbitrateObjectDeaths() =>
            IsSyncEnabled && IsOnline && ReferenceEquals(Instance, this) && LocalSteamId() != 0UL;

        // The game's own test for running the activity at once: a non-player
        // object of type Default that is not dead. It must have health in its
        // definition, and its interaction must not be one the host runs
        // itself.
        private static bool IsOrdinaryObjectDeath(WorldGameObject wgo)
        {
            try
            {
                if (wgo == null || wgo.is_player || wgo.is_dead || wgo.is_removed ||
                    wgo.obj_def == null || wgo.obj_def.type != ObjectDefinition.ObjType.Default ||
                    !DeathClaimPolicy.IsValidObjectState(wgo.unique_id, wgo.obj_id))
                    return false;
                HPActionComponent hp = wgo.components?.hp;
                return hp != null && hp.HasHPInDefinition() &&
                    !HostAuthorityInteractionSync.ShouldRelay(wgo);
            }
            catch
            {
                return false;
            }
        }

        private static ObjectDeathTarget CaptureObjectDeathTarget(WorldGameObject wgo)
        {
            try
            {
                MainGame game = MainGame.me;
                GameSave save = game?.save;
                Transform root = game?.world_root;
                var objects = WorldMap.objs;
                object token = DungeonFloorCallbacks.GetWorldLifetimeToken();
                ObjectDeathCoordinator coordinator = Instance?.ObjectDeaths;
                coordinator?.PrepareSession();
                if (wgo == null || game == null || save == null || root == null || objects == null ||
                    wgo.is_removed || wgo.gameObject == null || !objects.Contains(wgo))
                    return null;
                return new ObjectDeathTarget
                {
                    Wgo = wgo,
                    UniqueId = wgo.unique_id,
                    ObjId = wgo.obj_id,
                    Game = game,
                    Save = save,
                    WorldRoot = root,
                    WorldObjects = objects,
                    WorldToken = token,
                    GameObject = wgo.gameObject,
                    StateLifetime = coordinator?.CaptureTargetLifetime(wgo.unique_id, wgo.obj_id),
                };
            }
            catch
            {
                return null;
            }
        }

        // The same live object state in the same world: never a comparison of
        // ids alone, so a replacement under the same ids is not the captured
        // object.
        private static bool IsObjectDeathTargetCurrent(ObjectDeathTarget target)
        {
            try
            {
                if (target == null || target.Wgo == null)
                    return false;
                WorldGameObject wgo = target.Wgo;
                MainGame game = MainGame.me;
                var objects = WorldMap.objs;
                CombatSync sync = Instance;
                return !wgo.is_removed && wgo.gameObject != null &&
                    ReferenceEquals(wgo.gameObject, target.GameObject) &&
                    wgo.unique_id == target.UniqueId &&
                    string.Equals(wgo.obj_id, target.ObjId, StringComparison.Ordinal) &&
                    ReferenceEquals(game, target.Game) &&
                    ReferenceEquals(game?.save, target.Save) &&
                    ReferenceEquals(game?.world_root, target.WorldRoot) &&
                    ReferenceEquals(objects, target.WorldObjects) &&
                    ReferenceEquals(DungeonFloorCallbacks.GetWorldLifetimeToken(), target.WorldToken) &&
                    sync != null && sync.ObjectDeaths.IsTargetLifetimeCurrent(
                        target.UniqueId, target.ObjId, target.StateLifetime) &&
                    objects != null && objects.Contains(wgo) &&
                    IsOrdinaryObjectDeath(wgo);
            }
            catch
            {
                return false;
            }
        }

        // Only a local claim requires its copy to remain at zero: a host
        // validating a client's hit may still have positive health locally.
        private static bool IsObjectDeathTargetDown(object value)
        {
            ObjectDeathTarget target = value as ObjectDeathTarget;
            return IsObjectDeathTargetCurrent(target) && target.Wgo.hp <= 0f &&
                !target.Wgo.playing_disappearing_anim;
        }

        // The update: decide the host's round, run granted claims and drop
        // the ones past their deadline. A world change clears everything
        // first.
        private void TickObjectDeaths(float now)
        {
            ObjectDeathCoordinator deaths = objectDeaths;
            if (deaths == null ||
                (deaths.PendingCount == 0 && deaths.RoundCount == 0 && deaths.GrantCount == 0))
                return;
            RefreshRemoteDeathWorld();
            deaths.Tick(now);
        }

        // The combat sync's peer release.
        private void ForgetObjectDeathActor(ulong peerSteamId)
        {
            objectDeaths?.ReleaseActor(peerSteamId);
        }

        private void HandleObjectDeathRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!IsHost || !CheckSequence(reader, senderID))
                return;
            if (!ObjectDeathClaimCodec.TryReadRequest(reader, out ulong attempt, out long uniqueId, out string objId))
                return;
            RefreshRemoteDeathWorld();
            ObjectDeaths.OnRequest(senderID.m_SteamID, attempt, uniqueId, objId, Time.realtimeSinceStartup);
        }

        private void HandleObjectDeathDecision(BinaryReader reader, CSteamID senderID)
        {
            if (IsHost || !SteamP2PManager.IsExactCurrentLobbyOwner(senderID) ||
                !CheckSequence(reader, senderID))
                return;
            if (!ObjectDeathClaimCodec.TryReadDecision(reader, out ulong attempt, out long uniqueId,
                    out string objId, out ObjectDeathOutcome outcome, out ulong winner, out ulong revision))
                return;
            RefreshRemoteDeathWorld();
            ObjectDeaths.OnDecision(attempt, uniqueId, objId, outcome, winner, revision,
                Time.realtimeSinceStartup);
        }

        private void SendObjectDeathRequest(object expectedSession, ulong attempt, long uniqueId, string objId)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null ||
                !IsObjectDeathSessionCurrent(expectedSession))
                return;
            // The member's pending work for this object goes first, so the host has summed it before this request.
            if (!FlushSharedWorkBeforeRequest(uniqueId))
                return;
            byte[] frame = ObjectDeathFrame(SubObjectDeathRequest, sequenceOperation,
                writer => ObjectDeathClaimCodec.TryWriteRequest(writer, attempt, uniqueId, objId));
            if (frame != null)
                transport.SendCombatSyncToHost(frame, () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    IsObjectDeathSessionCurrent(expectedSession));
        }

        private bool SendObjectDeathDecision(object expectedSession, ulong actor, ulong attempt,
            long uniqueId, string objId, ObjectDeathOutcome outcome, ulong winner, ulong revision,
            Func<bool> isStillCurrent)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (transport == null || sequenceOperation == null || actor == 0UL || isStillCurrent == null ||
                !IsObjectDeathSessionCurrent(expectedSession) || !isStillCurrent())
                return false;
            byte[] frame = ObjectDeathFrame(SubObjectDeathDecision, sequenceOperation,
                writer => ObjectDeathClaimCodec.TryWriteDecision(writer, attempt, uniqueId, objId, outcome, winner,
                    revision));
            return frame != null &&
                transport.SendCombatSyncToPeer(new CSteamID(actor), frame,
                    () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                        IsObjectDeathSessionCurrent(expectedSession) && isStillCurrent());
        }

        // The body is written and checked before a sequence is reserved, so a
        // refused body never consumes one.
        private byte[] ObjectDeathFrame(byte subType, object sequenceOperation, Func<BinaryWriter, bool> writeBody)
        {
            byte[] body;
            using (var bodyStream = new MemoryStream(64))
            using (var bodyWriter = new BinaryWriter(bodyStream, Encoding.UTF8))
            {
                if (!writeBody(bodyWriter))
                    return null;
                bodyWriter.Flush();
                body = bodyStream.ToArray();
            }
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence))
                return null;
            using (var stream = new MemoryStream(body.Length + 8))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writer.Write(body);
                writer.Flush();
                return stream.ToArray();
            }
        }

        // The attempt and host revision of the granted run now in progress on
        // this object. Every other death, a mob's or a script's, is unbound.
        internal static CombatDeathBinding DeathBindingOf(WorldGameObject wgo) =>
            wgo != null && ReferenceEquals(objectDeathRunTarget, wgo)
                ? objectDeathRunBinding
                : CombatDeathBinding.None;

        // The winner's run, from the update and outside every remote-apply
        // scope: the pre-zero prefix lets this one call through, claims the
        // death and announces it, and the native activity runs once.
        private bool RunGrantedObjectDeath(ObjectDeathTarget target, object expectedSession,
            CombatDeathBinding binding)
        {
            if (!IsObjectDeathSessionCurrent(expectedSession) || !IsObjectDeathTargetDown(target))
                return false;
            if (IsApplyingRemoteState || SyncBehaviour.GlobalRemoteApplyActive)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Granted zero-health activity of uid={target.UniqueId} not run inside a remote apply");
                return false;
            }
            WorldGameObject wgo = target.Wgo;
            WorldGameObject previous = objectDeathBypass;
            WorldGameObject previousRunTarget = objectDeathRunTarget;
            CombatDeathBinding previousRunBinding = objectDeathRunBinding;
            objectDeathBypass = wgo;
            objectDeathRunTarget = wgo;
            objectDeathRunBinding = binding;
            // The event object of this native start (decision 106, note ET), for the guest's start request.
            SceneStartObjectEventContext.State previousEvent = SceneStartObjectEventContext.Begin(wgo.unique_id, wgo.obj_id);
            try
            {
                if (!IsObjectDeathSessionCurrent(expectedSession) || !IsObjectDeathTargetDown(target))
                    return false;
                wgo.DoPreZeroHPActivity();
                // The prefix consumes the bypass at its deferral step. Still
                // set, the prefix returned before it: the activity was skipped,
                // or ran without the claim, and counts as not run.
                if (ReferenceEquals(objectDeathBypass, wgo))
                {
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Granted zero-health activity of uid={target.UniqueId} did not reach its claim");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} Granted zero-health activity of uid={target.UniqueId} failed: {ex.Message}");
                return false;
            }
            finally
            {
                SceneStartObjectEventContext.End(previousEvent);
                objectDeathBypass = previous;
                objectDeathRunTarget = previousRunTarget;
                objectDeathRunBinding = previousRunBinding;
            }
        }

        // The member the host granted one object state's death to, while the grant stands (live or settled, not expired).
        internal static bool TryReadObjectDeathWinner(long uniqueId, string objId, out ulong winner)
        {
            winner = 0UL;
            ObjectDeathCoordinator deaths = Instance?.objectDeaths;
            return deaths != null && deaths.TryGetGrantWinner(uniqueId, objId, Time.realtimeSinceStartup, out winner);
        }

        // A claim that lost: the copy keeps zero health with its latch
        // cleared, as a receiver of another game's death; the winner's
        // destroy, replacement or health update follows.
        private void ApplyObjectDeathLoss(ObjectDeathTarget target, object expectedSession)
        {
            if (!IsObjectDeathSessionCurrent(expectedSession) || !IsObjectDeathTargetCurrent(target) ||
                target.Wgo.playing_disappearing_anim)
                return;
            WorldGameObject wgo = target.Wgo;
            ApplyRemoteState(() =>
            {
                wgo.hp = 0f;
                TryClearZeroHpLatch(wgo);
            });
        }

        private bool IsObjectDeathSessionCurrent(object expectedSession)
        {
            try
            {
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (!ReferenceEquals(Instance, this) || !IsSyncEnabled || !IsOnline ||
                    !(expectedSession is ActorOperationSessionBinding expected) || transport == null ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding current) ||
                    !ReferenceEquals(current, expected) || expected.HostSteamId == 0UL)
                    return false;
                // These native identity and ownership reads can reenter the
                // session owner. Finish with passive binding and sync checks.
                ulong localSteamId = LocalSteamId();
                bool ownerCurrent = SteamP2PManager.IsExactCurrentLobbyOwner(new CSteamID(expected.HostSteamId));
                return localSteamId != 0UL && expected.LocalActorSteamId == localSteamId && ownerCurrent &&
                    expected.Role == (IsHost ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
                    (expected.Role != ActorOperationSessionRole.Host ||
                     expected.HostSteamId == expected.LocalActorSteamId) &&
                    ReferenceEquals(Instance, this) && IsSyncEnabled && IsOnline &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    transport.IsStateReceiverSessionBound(expected);
            }
            catch
            {
                return false;
            }
        }

        private sealed class ObjectDeathPort : IObjectDeathPort
        {
            private readonly CombatSync sync;

            internal ObjectDeathPort(CombatSync sync)
            {
                this.sync = sync;
            }

            public ulong LocalSteamId => CombatSync.LocalSteamId();

            public bool IsHost => sync.IsHost;

            public bool TryGetSession(out object session, out ulong epoch)
            {
                session = null;
                epoch = 0UL;
                SteamP2PManager transport = SteamP2PManager.Instance;
                if (transport == null ||
                    !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding binding) ||
                    binding == null || !sync.IsObjectDeathSessionCurrent(binding))
                    return false;
                session = binding;
                epoch = binding.Epoch;
                return true;
            }

            public bool IsSessionCurrent(object session) => sync.IsObjectDeathSessionCurrent(session);

            public bool IsActorPresent(ulong actor) =>
                actor != 0UL && SteamP2PManager.Instance?.IsCurrentLobbyMember(new CSteamID(actor)) == true;

            public object ResolveTarget(long uniqueId, string objId)
            {
                WorldGameObject wgo = FindWgoByUniqueId(uniqueId);
                if (wgo == null || !string.Equals(wgo.obj_id, objId, StringComparison.Ordinal) ||
                    !IsOrdinaryObjectDeath(wgo))
                    return null;
                return CaptureObjectDeathTarget(wgo);
            }

            public bool IsTargetCurrent(object target) =>
                IsObjectDeathTargetCurrent(target as ObjectDeathTarget);

            public bool IsLocalTargetDown(object target) => IsObjectDeathTargetDown(target);

            public void SendRequest(object session, ulong attempt, long uniqueId, string objId) =>
                sync.SendObjectDeathRequest(session, attempt, uniqueId, objId);

            public bool SendDecision(ulong actor, ulong attempt, long uniqueId, string objId,
                ObjectDeathOutcome outcome, ulong winner, object session, ulong revision,
                Func<bool> isStillCurrent) =>
                sync.SendObjectDeathDecision(session, actor, attempt, uniqueId, objId, outcome, winner, revision,
                    isStillCurrent);

            public bool RunGranted(object target, object session, CombatDeathBinding binding) =>
                sync.RunGrantedObjectDeath(target as ObjectDeathTarget, session, binding);

            public void ApplyLoss(object target, object session) =>
                sync.ApplyObjectDeathLoss(target as ObjectDeathTarget, session);

            public bool MayAdmitSharedWorkFinish(long uniqueId, string objId, ulong actor) =>
                sync.MayAdmitSharedWorkFinish(uniqueId, objId, actor);

            public void Log(string message) =>
                CoopMod.Logger.LogInfo("[CombatSync] " + message);
        }
    }
}
