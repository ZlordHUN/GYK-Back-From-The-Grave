using System;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Progression;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        internal enum DeathRecordCleanupKind : byte
        {
            Destroyed = 0,
            Replaced = 1,
        }

        internal sealed class DeathRecordCleanupScope
        {
            internal readonly CombatSync Owner;
            internal readonly WorldGameObject Target;
            internal readonly long UniqueId;
            internal readonly string ObjId;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly Transform WorldRoot;
            internal readonly object WorldObjects;
            internal readonly object WorldToken;
            internal readonly object TargetGameObject;
            internal readonly object LocalClaimIdentity;
            internal readonly object RemoteDeathIdentity;
            internal readonly object IncomingClaimIdentity;
            internal readonly ObjectDeathCoordinator.RetireScope ObjectDeath;

            internal DeathRecordCleanupScope(
                CombatSync owner,
                WorldGameObject target,
                MainGame game,
                GameSave save,
                Transform worldRoot,
                object worldObjects,
                object worldToken,
                object targetGameObject,
                object localClaimIdentity,
                object remoteDeathIdentity,
                object incomingClaimIdentity,
                ObjectDeathCoordinator.RetireScope objectDeath)
            {
                Owner = owner;
                Target = target;
                UniqueId = target.unique_id;
                ObjId = target.obj_id ?? string.Empty;
                Game = game;
                Save = save;
                WorldRoot = worldRoot;
                WorldObjects = worldObjects;
                WorldToken = worldToken;
                TargetGameObject = targetGameObject;
                LocalClaimIdentity = localClaimIdentity;
                RemoteDeathIdentity = remoteDeathIdentity;
                IncomingClaimIdentity = incomingClaimIdentity;
                ObjectDeath = objectDeath;
            }
        }

        private readonly RemoteDeathRecordStore remoteDeaths =
            new RemoteDeathRecordStore(DeathClaimPolicy.MaxRecords);

        // Host-settled deaths of ordinary objects; made on first use by the
        // combat sync's object-death side.
        private ObjectDeathCoordinator objectDeaths;
        private static int remoteDeathPlayerRewardDepth;

        private MainGame remoteDeathGame;
        private GameSave remoteDeathSave;
        private Transform remoteDeathWorldRoot;
        private object remoteDeathWorldObjects;
        private object remoteDeathWorldToken;

        private static readonly FieldInfo AlreadyDroppedDropField =
            typeof(WorldGameObject).GetField(
                "_already_dropped_drop",
                BindingFlags.Instance | BindingFlags.NonPublic);

        internal static bool IsRemoteDeathPlayerRewardSuppressed =>
            remoteDeathPlayerRewardDepth > 0;

        // A death another game claimed, identified by unique id and object id.
        // A replacement with another object id is not covered; this identity
        // cannot distinguish a later same-id object state.
        internal static bool IsRemoteDeath(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_player)
                return false;
            CombatSync sync = Instance;
            return sync != null && sync.ContainsRemoteDeath(wgo.unique_id, wgo.obj_id);
        }

        // Bound by CombatSync when sync is enabled (CombatSync.FloorDrops.cs). Null where only the remote death path is linked.
        internal static Action<WorldGameObject> FloorHolderDeathNote = null;

        internal static bool BeginRemoteDeathZeroHpActivity(WorldGameObject wgo)
        {
            if (!IsRemoteDeath(wgo))
                return false;
            TryMarkAlreadyDropped(wgo);
            remoteDeathPlayerRewardDepth++;
            return true;
        }

        internal static void EndRemoteDeathZeroHpActivity()
        {
            if (remoteDeathPlayerRewardDepth > 0)
                remoteDeathPlayerRewardDepth--;
        }

        // Only the claimant runs a death's zero-health activity. A record is
        // made when this game presents another game's death through the dying
        // animation, or when its own claim loses a tie; the object's dying
        // animation then runs the activity here at its end, and the record
        // suppresses that activity's drops and awards. It is released when the
        // object is destroyed or replaced.
        private void NoteRemoteDeath(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_player)
                return;
            RefreshRemoteDeathWorld();
            remoteDeaths.Add(wgo.unique_id, wgo.obj_id);
            TryMarkAlreadyDropped(wgo);
        }

        // Capture the exact owner, passive world and store entries before a
        // native destroy/replacement. The Harmony hooks retire only these
        // captured records after the native operation succeeds.
        internal DeathRecordCleanupScope CaptureDeathRecordCleanup(WorldGameObject wgo)
        {
            if (wgo == null || wgo.is_player || !ReferenceEquals(Instance, this))
                return null;

            try
            {
                RefreshRemoteDeathWorld();
                localDeathClaims.TryCaptureIdentity(
                    wgo.unique_id, wgo.obj_id, out object localIdentity);
                remoteDeaths.TryCaptureIdentity(
                    wgo.unique_id, wgo.obj_id, out object remoteIdentity);
                incomingDeathClaims.TryCaptureIdentity(
                    wgo.unique_id, wgo.obj_id, out object incomingIdentity);
                ObjectDeathCoordinator.RetireScope objectDeath =
                    objectDeaths?.Capture(wgo.unique_id, wgo.obj_id);
                if (localIdentity == null && remoteIdentity == null && incomingIdentity == null && objectDeath == null)
                    return null;

                MainGame game = MainGame.me;
                GameSave save = game?.save;
                Transform root = game?.world_root;
                var objects = WorldMap.objs;
                object token = DungeonFloorCallbacks.GetWorldLifetimeToken();
                if (game == null || save == null || root == null || objects == null ||
                    wgo.is_removed || wgo.gameObject == null || !objects.Contains(wgo))
                    return null;

                return new DeathRecordCleanupScope(
                    this, wgo, game, save, root, objects, token, wgo.gameObject,
                    localIdentity, remoteIdentity, incomingIdentity, objectDeath);
            }
            catch
            {
                return null;
            }
        }

        internal static bool CompleteDeathRecordCleanup(
            DeathRecordCleanupScope scope,
            WorldGameObject target,
            DeathRecordCleanupKind kind,
            bool nativeRan)
        {
            if (scope == null || !nativeRan || scope.Owner == null)
                return false;
            return scope.Owner.TryRetireCapturedDeathRecords(scope, target, kind);
        }

        private bool TryRetireCapturedDeathRecords(
            DeathRecordCleanupScope scope,
            WorldGameObject target,
            DeathRecordCleanupKind kind)
        {
            if (!ReferenceEquals(scope.Owner, this) ||
                !ReferenceEquals(Instance, this) ||
                !ReferenceEquals(scope.Target, target) ||
                !IsDeathCleanupWorldCurrent(scope) ||
                scope.Target.unique_id != scope.UniqueId)
                return false;

            if (kind == DeathRecordCleanupKind.Destroyed)
            {
                if (!scope.Target.is_removed)
                    return false;
            }
            else if (kind == DeathRecordCleanupKind.Replaced)
            {
                if (scope.Target.is_removed || scope.Target.gameObject == null ||
                    !ReferenceEquals(scope.Target.gameObject, scope.TargetGameObject) ||
                    WorldMap.objs == null || !WorldMap.objs.Contains(scope.Target))
                    return false;
            }
            else
            {
                return false;
            }

            bool removed = remoteDeaths.RemoveIfCurrent(
                scope.UniqueId, scope.ObjId, scope.RemoteDeathIdentity);
            removed |= localDeathClaims.RemoveIfCurrent(
                scope.UniqueId, scope.ObjId, scope.LocalClaimIdentity);
            removed |= incomingDeathClaims.RemoveIfCurrent(
                scope.UniqueId, scope.ObjId, scope.IncomingClaimIdentity);
            if (objectDeaths != null)
                removed |= objectDeaths.Retire(scope.ObjectDeath, Time.realtimeSinceStartup);
            return removed;
        }

        private static bool IsDeathCleanupWorldCurrent(DeathRecordCleanupScope scope)
        {
            try
            {
                MainGame game = MainGame.me;
                return ReferenceEquals(game, scope.Game) &&
                    ReferenceEquals(game?.save, scope.Save) &&
                    ReferenceEquals(game?.world_root, scope.WorldRoot) &&
                    ReferenceEquals(WorldMap.objs, scope.WorldObjects) &&
                    ReferenceEquals(DungeonFloorCallbacks.GetWorldLifetimeToken(), scope.WorldToken);
            }
            catch
            {
                return false;
            }
        }

        private bool ContainsRemoteDeath(long uniqueId, string objId)
        {
            if (remoteDeaths.Count == 0)
                return false;
            RefreshRemoteDeathWorld();
            return remoteDeaths.Contains(uniqueId, objId);
        }

        private void ClearRemoteDeaths()
        {
            remoteDeaths.Clear();
            localDeathClaims.Clear();
            incomingDeathClaims.Clear();
            ResetDeathClaimAdmissionWarnings();
            objectDeaths?.Clear();
            // The prefix and finalizer keep the depth balanced; a clear also
            // ends any suppression a broken pairing could leave open.
            remoteDeathPlayerRewardDepth = 0;
            remoteDeathGame = null;
            remoteDeathSave = null;
            remoteDeathWorldRoot = null;
            remoteDeathWorldObjects = null;
            remoteDeathWorldToken = null;
        }

        private static bool TryMarkAlreadyDropped(WorldGameObject wgo)
        {
            try
            {
                if (wgo == null || AlreadyDroppedDropField == null)
                    return false;
                AlreadyDroppedDropField.SetValue(wgo, true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // A new game, save, world root, object list or world lifetime owns a
        // new set of unique ids. The capture is passive: it never asks Steam
        // or the lobby owner for proof.
        private void RefreshRemoteDeathWorld()
        {
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            Transform root = game?.world_root;
            object objects = WorldMap.objs;
            object token = DungeonFloorCallbacks.GetWorldLifetimeToken();

            if (remoteDeathGame != null &&
                (!ReferenceEquals(game, remoteDeathGame) ||
                 !ReferenceEquals(save, remoteDeathSave) ||
                 !ReferenceEquals(root, remoteDeathWorldRoot) ||
                 !ReferenceEquals(objects, remoteDeathWorldObjects) ||
                 !ReferenceEquals(token, remoteDeathWorldToken)))
            {
                ClearRemoteDeaths();
            }

            remoteDeathGame = game;
            remoteDeathSave = save;
            remoteDeathWorldRoot = root;
            remoteDeathWorldObjects = objects;
            remoteDeathWorldToken = token;
        }
    }
}
