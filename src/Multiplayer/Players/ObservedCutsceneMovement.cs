using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A local observer has no Flow_GoTo to complete. This lease owns only the
    // presentation walk/follow we issued, never arbitrary local script movement.
    internal sealed class ObservedCutsceneMovement
    {
        private static readonly ConditionalWeakTable<MovementComponent, ObservedCutsceneMovement> leases =
            new ConditionalWeakTable<MovementComponent, ObservedCutsceneMovement>();
        private static readonly FieldInfo completionField = AccessTools.Field(typeof(MovementComponent), "on_complete");
        private static readonly MethodInfo updateBodyPhysics = AccessTools.Method(typeof(MovementComponent), "UpdateBodyPhysics");
        private readonly OnlineCoopManager online;
        private readonly CSteamID peer;
        private readonly WorldGameObject local, remote;
        private readonly object data, world;
        private readonly SteamP2PManager transport;
        private readonly GameSave save;
        private readonly object worldGenerationNamespace;
        private readonly ulong worldGenerationId;
        private readonly CharacterActorContext localActor, remoteActor;
        private readonly ActorOperationSessionBinding session;
        private readonly Func<bool> observed;
        private readonly object presentationToken;
        private readonly MovementComponent movement;
        private readonly bool originalScriptControl;
        private ObservedNativeMovementLeaseReceipt commandReceipt;
        private ObservedNativeMovementCommandScope lastCommandScope;
        // Keep the exact command admitted for a dispatch until its native call
        // returns and the route/command state is recorded. Native code can throw
        // after the fence entry but before it installs any callback; that
        // interval still belongs to this lease and must be retired exactly.
        private ObservedNativeMovementCommandScope pendingCommandScope;
        private ObservedNativeMovementCommandScope releaseCommandScope;
        private readonly RaycastHit2D[] hits = new RaycastHit2D[32];
        private GJCommons.VoidDelegate completion;
        private GJCommons.VoidDelegate recoveryCompletion;
        private bool active = true, detachedForRelease, route, routeDispatchPending, setupPending, recovery, paused, recoveryPending;
        private int failures;
        private float retryAt, recoveryStarted;
        private Vector2 failedTarget, recoveryTarget;

        private ObservedCutsceneMovement(OnlineCoopManager online, CSteamID peer,
            WorldGameObject local, WorldGameObject remote, CharacterActorContext localActor,
            CharacterActorContext remoteActor, ActorOperationSessionBinding session,
            SteamP2PManager transport, object worldGenerationNamespace,
            ulong worldGenerationId, Func<bool> observed,
            object presentationToken)
        {
            this.online = online; this.peer = peer; this.local = local; this.remote = remote;
            this.localActor = localActor; this.remoteActor = remoteActor; this.session = session;
            this.transport = transport;
            this.worldGenerationNamespace = worldGenerationNamespace;
            this.worldGenerationId = worldGenerationId;
            this.observed = observed;
            this.presentationToken = presentationToken ?? new object();
            movement = local.components.character;
            originalScriptControl = movement.player_controlled_by_script;
            data = local.data; save = MainGame.me.save; world = WorldMap.objs;
            leases.Add(movement, this);
        }

        internal static bool CanCreate(
            CSteamID peer,
            CharacterActorContext expectedActor)
        {
            return TryCaptureBindings(peer, expectedActor, out _);
        }

        internal static ObservedCutsceneMovement TryCreate(
            CSteamID peer,
            Func<bool> observed,
            CharacterActorContext expectedActor = null,
            object presentationToken = null)
        {
            if (!TryCaptureBindings(peer, expectedActor, out CreationBindings bindings) ||
                observed == null || !observed())
                return null;

            // Resolution and the manager callback may both re-enter presentation
            // setup. Reconfirm the same native/session/admission bindings before
            // installing this exact lease.
            if (!bindings.IsCurrent() ||
                leases.TryGetValue(bindings.Local.components.character, out _))
                return null;

            var lease = new ObservedCutsceneMovement(
                bindings.Online,
                peer,
                bindings.Local,
                bindings.Remote,
                bindings.LocalActor,
                bindings.RemoteActor,
                bindings.Session,
                bindings.Transport,
                bindings.WorldGenerationNamespace,
                bindings.WorldGenerationId,
                observed,
                presentationToken);
            if (!lease.TryRegisterCommandOwnership() || !lease.IsBindingCurrent)
            {
                lease.DiscardUnregisteredLease();
                return null;
            }
            return lease;
        }

        private sealed class CreationBindings
        {
            internal OnlineCoopManager Online;
            internal SteamLobbyManager Lobby;
            internal CSteamID Peer;
            internal CSteamID LobbyId;
            internal CSteamID LobbyOwner;
            internal MainGame MainGameInstance;
            internal WorldGameObject Local;
            internal WorldGameObject Remote;
            internal CharacterActorContext LocalActor;
            internal CharacterActorContext RemoteActor;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal object WorldGenerationNamespace;
            internal ulong WorldGenerationId;
            internal GameSave Save;
            internal object World;
            internal object LocalData;
            internal MovementComponent Movement;

            internal bool IsCurrent()
            {
                if (Transport == null ||
                    !Transport.TryGetActiveWorldGenerationNamespace(
                        out object currentWorldNamespace,
                        out ulong currentWorldGeneration) ||
                    !ReferenceEquals(currentWorldNamespace, WorldGenerationNamespace) ||
                    currentWorldGeneration == 0UL ||
                    currentWorldGeneration != WorldGenerationId)
                    return false;

                if (!ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !Online.IsOnlineCoopEnabled ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    Lobby?.IsInLobby != true || Lobby.CurrentLobbyID != LobbyId ||
                    Lobby.GetLobbyOwner() != LobbyOwner ||
                    !MainGame.game_started || MainGame.game_starting ||
                    GameLoadSync.Instance?.IsWaitingForSync == true ||
                    !ReferenceEquals(MainGame.me, MainGameInstance) ||
                    !ReferenceEquals(MainGame.me?.player, Local) ||
                    !ReferenceEquals(MainGame.me?.save, Save) ||
                    !ReferenceEquals(WorldMap.objs, World) ||
                    !ReferenceEquals(Local?.data, LocalData) ||
                    !ReferenceEquals(Local?.components?.character, Movement) ||
                    !LocalActor.TryResume(out _, out _) ||
                    !RemoteActor.TryResume(out _, out _) ||
                    !Online.IsRemotePlayer(Peer) ||
                    !ReferenceEquals(Online.GetRemotePlayer(Peer), Remote) ||
                    !ActorOperationSession.TryGetCurrent(
                        LobbyId.m_SteamID,
                        LocalActor.SteamId,
                        LobbyOwner.m_SteamID,
                        out ActorOperationSessionBinding currentSession,
                        out _) ||
                    !ReferenceEquals(currentSession, Session))
                    return false;

                return true;
            }
        }

        private static bool TryCaptureBindings(
            CSteamID peer,
            CharacterActorContext expectedActor,
            out CreationBindings bindings)
        {
            bindings = null;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            var transport = SteamP2PManager.Instance;
            if (transport == null ||
                !transport.TryGetActiveWorldGenerationNamespace(
                    out object worldGenerationNamespace,
                    out ulong worldGenerationId) ||
                worldGenerationId == 0UL)
                return false;

            if (online?.IsOnlineCoopEnabled != true || lobby?.IsInLobby != true ||
                !MainGame.game_started || MainGame.game_starting || GameLoadSync.Instance?.IsWaitingForSync == true ||
                MainGame.me?.save == null || WorldMap.objs == null ||
                !online.IsRemotePlayer(peer) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out SteamIdCharacterHandle handle,
                    out WorldGameObject local, out _) || local?.components?.character == null ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out CharacterActorContext localActor, out _) ||
                !SteamIdCharacterResolver.TryResolve(peer, out SteamIdCharacterHandle remoteHandle, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(remoteHandle, out CharacterActorContext remoteActor, out _) ||
                !ActorOperationSession.TryGetCurrent(lobby.CurrentLobbyID.m_SteamID, handle.SteamId,
                    lobby.GetLobbyOwner().m_SteamID, out ActorOperationSessionBinding session, out _)) return false;
            WorldGameObject remote = online.GetRemotePlayer(peer);
            // Decision B4: the two players must stand in the same real area as the scene starts. The
            // game never fills the local player's cur_zone and parity fills only a remote's, so the live
            // read is the one comparison that means anything; a read that fails refuses the walk. The
            // area is not a binding after this point: a border crossed during the scene keeps the lease.
            if (remote == null ||
                !TryReadSameRealArea(local, remote) ||
                expectedActor != null &&
                    !expectedActor.IsSameCurrentAdmissionAs(remoteActor) ||
                !localActor.TryResume(out _, out _) ||
                !remoteActor.TryResume(out _, out _) ||
                !ActorOperationSession.TryGetCurrent(
                    lobby.CurrentLobbyID.m_SteamID,
                    localActor.SteamId,
                    lobby.GetLobbyOwner().m_SteamID,
                    out ActorOperationSessionBinding currentSession,
                    out _) ||
                !ReferenceEquals(currentSession, session))
                return false;

            bindings = new CreationBindings
            {
                Online = online,
                Lobby = lobby,
                Peer = peer,
                LobbyId = lobby.CurrentLobbyID,
                LobbyOwner = lobby.GetLobbyOwner(),
                MainGameInstance = MainGame.me,
                Local = local,
                Remote = remote,
                LocalActor = localActor,
                RemoteActor = remoteActor,
                Session = session,
                Transport = transport,
                WorldGenerationNamespace = worldGenerationNamespace,
                WorldGenerationId = worldGenerationId,
                Save = MainGame.me.save,
                World = WorldMap.objs,
                LocalData = local.data,
                Movement = local.components.character
            };
            return bindings.IsCurrent();
        }

        // The live area each player stands in (the zone collider under the avatar, the read the mob and
        // parity code already use), not cur_zone. The scene runner's area decides, as in every other
        // scene-scope check: a runner in a named area needs the follower in the same one; a runner outside
        // every named area has no area to match, and the join scope already bounds the distance. Both
        // reads are always made, and a read that throws is not an answer: the walk is refused.
        private static bool TryReadSameRealArea(WorldGameObject local, WorldGameObject remote)
        {
            try
            {
                string localArea = local.GetMyWorldZoneId() ?? string.Empty;
                string remoteArea = remote.GetMyWorldZoneId() ?? string.Empty;
                return remoteArea.Length == 0 ||
                    string.Equals(localArea, remoteArea, StringComparison.Ordinal);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Real-area read failed; walk-along refused: {ex.Message}");
                return false;
            }
        }

        private bool LocalWorldBindingCurrent => transport != null &&
            transport.TryGetActiveWorldGenerationNamespace(
                out object currentWorldNamespace,
                out ulong currentWorldGeneration) &&
            ReferenceEquals(currentWorldNamespace, worldGenerationNamespace) &&
            currentWorldGeneration != 0UL &&
            currentWorldGeneration == worldGenerationId &&
            ReferenceEquals(online, OnlineCoopManager.Instance) &&
            ReferenceEquals(transport, SteamP2PManager.Instance) &&
            MainGame.game_started && !MainGame.game_starting &&
            GameLoadSync.Instance?.IsWaitingForSync != true &&
            ReferenceEquals(MainGame.me?.player, local) && ReferenceEquals(MainGame.me?.save, save) &&
            ReferenceEquals(WorldMap.objs, world) && ReferenceEquals(local.data, data) &&
            ReferenceEquals(local.components?.character, movement) && !local.is_dead && local.hp > 0f &&
            localActor.TryResume(out _, out _) &&
            ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId, session.HostSteamId,
                out ActorOperationSessionBinding current, out _) && ReferenceEquals(current, session);

        private bool HasCurrentLease =>
            leases.TryGetValue(movement, out ObservedCutsceneMovement current) &&
            ReferenceEquals(current, this);

        private bool LocalBindingCurrent => active && online.IsOnlineCoopEnabled &&
            LocalWorldBindingCurrent && HasCurrentLease;

        private bool IsBindingCurrent => LocalBindingCurrent && observed() &&
            ReferenceEquals(online.GetRemotePlayer(peer), remote) && remoteActor.TryResume(out _, out _);
        internal bool IsCurrent => IsBindingCurrent &&
            (commandReceipt == null || commandReceipt.IsCurrent);
        private bool TryRegisterCommandOwnership() =>
            ObservedNativeMovementCommandFence.TryRegisterLease(
                movement,
                this,
                presentationToken,
                () => IsBindingCurrent,
                () => detachedForRelease && !active && !HasCurrentLease,
                out commandReceipt);

        private void DiscardUnregisteredLease()
        {
            bool detachedExactLease = HasCurrentLease;
            if (detachedExactLease)
                leases.Remove(movement);
            active = false;
            detachedForRelease = detachedExactLease;
            try
            {
                commandReceipt?.ReleaseOwnership();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Failed to retire an unregistered command receipt: {ex.Message}");
            }
            commandReceipt = null;
            pendingCommandScope = null;
        }

        internal object PresentationToken => presentationToken;
        internal CharacterActorContext RemoteActor => remoteActor;
        internal WorldGameObject LocalPlayer => LocalBindingCurrent ? local : null;
        internal WorldGameObject RemotePlayer => IsCurrent ? remote : null;
        internal bool IsLocalTargetCurrent(
            WorldGameObject expectedLocal,
            MovementComponent expectedMovement) =>
            LocalWorldBindingCurrent && HasCurrentLease &&
            ReferenceEquals(local, expectedLocal) &&
            ReferenceEquals(movement, expectedMovement);
        private bool HasOwnedCallback => route && completion != null &&
            ReferenceEquals(completionField?.GetValue(movement), completion);
        internal bool OwnsRoute => IsCurrent && IsNativeRouteOperationCurrentWithoutAdmission();
        internal bool RecoveryPending => IsCurrent && recoveryPending &&
            movement.movement_state == MovementComponent.MovementState.None && completionField?.GetValue(movement) == null;

        internal bool RecordRoute(ObservedNativeMovementCommandScope commandScope)
        {
            routeDispatchPending = false;
            if (commandScope == null || !commandScope.IsCurrent ||
                commandReceipt?.IsCurrent != true || !IsCurrent)
                return false;

            completion = completionField?.GetValue(movement) as GJCommons.VoidDelegate;
            // A successful native entry may complete synchronously or install
            // its callback after other callback-capable work. Retain the exact
            // operation interval even when OnComplete has already nulled the
            // native callback before this method resumes.
            route = commandScope.Kind == ObservedNativeMovementCommandKind.GoTo ||
                commandScope.Kind == ObservedNativeMovementCommandKind.FollowTarget;
            recovery = recoveryPending = false;
            paused = route && movement.movement_state == MovementComponent.MovementState.None &&
                completion == null;
            setupPending = false;
            if (ReferenceEquals(pendingCommandScope, commandScope))
                pendingCommandScope = null;
            lastCommandScope = commandScope;
            return true;
        }

        internal bool RecordCommandScope(
            ObservedNativeMovementCommandScope commandScope,
            ObservedNativeMovementCommandKind kind)
        {
            if (commandScope == null || !commandScope.IsCurrent ||
                commandReceipt?.IsCurrent != true || !IsCurrent)
                return false;

            if (ReferenceEquals(pendingCommandScope, commandScope))
                pendingCommandScope = null;
            lastCommandScope = commandScope;
            if (kind == ObservedNativeMovementCommandKind.StopMovement)
            {
                completion = null;
                route = recovery = recoveryPending = false;
                paused = true;
            }
            return true;
        }

        internal bool TryBeginCommand(
            ObservedNativeMovementCommandKind kind,
            out ObservedNativeMovementCommandScope scope)
        {
            scope = null;
            if (commandReceipt == null || !IsCurrent ||
                !ObservedNativeMovementCommandFence.TryBegin(
                    movement,
                    this,
                    presentationToken,
                    commandReceipt,
                    () => IsBindingCurrent,
                    kind,
                    out scope))
                return false;

            pendingCommandScope = scope;
            return true;
        }

        internal bool TryBeginCleanupCommand(
            ObservedNativeMovementCommandKind kind,
            Func<bool> exactRouteStillOwned,
            out ObservedNativeMovementCommandScope scope)
        {
            scope = null;
            return detachedForRelease && !active && !HasCurrentLease &&
                commandReceipt != null && exactRouteStillOwned != null &&
                ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(commandReceipt) &&
                ObservedNativeMovementCommandFence.TryBeginCleanup(
                    movement,
                    this,
                    presentationToken,
                    commandReceipt,
                    exactRouteStillOwned,
                    () => LocalWorldBindingCurrent,
                    kind,
                    out scope);
        }

        private bool IsNativeRouteOperationCurrentWithoutAdmission(
            ObservedNativeMovementEntryKind? continuationKind = null)
        {
            ObservedNativeMovementCommandScope operation = lastCommandScope;
            ObservedNativeMovementLeaseReceipt receipt = commandReceipt;
            if (receipt == null || operation == null ||
                !ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt) ||
                !ReferenceEquals(operation.LeaseReceipt, receipt) ||
                !ObservedNativeMovementCommandFence.IsCommandScopeCurrent(
                    operation,
                    () => true,
                    receipt.State,
                    operation.Epoch,
                    operation.Operation) ||
                !ReferenceEquals(local?.components?.character, movement))
                return false;

            MovementComponent.MovementState state = movement.movement_state;
            GJCommons.VoidDelegate nativeCompletion =
                completionField?.GetValue(movement) as GJCommons.VoidDelegate;
            bool exactCompletion = completion != null &&
                ReferenceEquals(nativeCompletion, completion);
            bool routeStateMatches = route && state != MovementComponent.MovementState.None &&
                (exactCompletion || nativeCompletion == null &&
                    (operation.Kind == ObservedNativeMovementCommandKind.GoTo &&
                     state == MovementComponent.MovementState.GoTo ||
                     operation.Kind == ObservedNativeMovementCommandKind.FollowTarget &&
                     state == MovementComponent.MovementState.Following &&
                     ReferenceEquals(movement.following_target, remote?.transform)));
            bool completedOwnedInterval = (route || paused) &&
                state == MovementComponent.MovementState.None && nativeCompletion == null;
            bool completionCallbackEntry = route && exactCompletion &&
                state == MovementComponent.MovementState.None &&
                (continuationKind == ObservedNativeMovementEntryKind.OnCameToLastPoint ||
                 continuationKind == ObservedNativeMovementEntryKind.OnComplete);
            bool owned = routeStateMatches || completedOwnedInterval || completionCallbackEntry;

            // Native call/property reads can re-enter. Do not return a positive
            // answer based on a callback/operation that changed while checked.
            return owned && ReferenceEquals(commandReceipt, receipt) &&
                ReferenceEquals(lastCommandScope, operation) &&
                ReferenceEquals(completionField?.GetValue(movement), nativeCompletion) &&
                movement.movement_state == state &&
                ObservedNativeMovementCommandFence.IsCommandScopeCurrent(
                    operation,
                    () => true,
                    receipt.State,
                    operation.Epoch,
                    operation.Operation);
        }

        internal static bool TryEnterNativeRouteContinuation(
            MovementComponent expectedMovement,
            ObservedNativeMovementEntryKind kind,
            out ObservedNativeMovementCallCookie cookie)
        {
            cookie = null;
            if (expectedMovement == null ||
                !leases.TryGetValue(expectedMovement, out ObservedCutsceneMovement lease))
                return true;

            ObservedNativeMovementLeaseReceipt receipt = lease.commandReceipt;
            if (receipt == null ||
                !ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt))
            {
                // A fenced native takeover owns its own continuation. Let it
                // proceed; any older in-flight observer call is independently
                // denied by the fence's exact operation cookie.
                return true;
            }

            if (!lease.IsNativeRouteOperationCurrentWithoutAdmission(kind))
            {
                // No exact route remains under this receipt, so it is no longer
                // an observer continuation. Vanilla/native takeover must not be
                // suppressed just because the weak table still has a lease.
                return true;
            }

            if (!lease.IsBindingCurrent)
            {
                // Remote revocation or presentation end removes permission to
                // continue the observer route, but not this exact local cleanup
                // receipt. End will detach and clean it using the cleanup lane.
                return false;
            }

            bool runOriginal = ObservedNativeMovementCommandFence.TryEnterRouteContinuation(
                expectedMovement,
                kind,
                () => lease.IsNativeRouteOperationCurrentWithoutAdmission(kind),
                () => lease.IsBindingCurrent,
                out cookie);
            if (!runOriginal)
                return false;

            if (!ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt))
                return true;

            // A callback may revoke the remote admission while the fence
            // evaluates its predicate. Suppress this observer continuation but
            // preserve its local cleanup receipt for the exact manager End.
            return lease.IsBindingCurrent;
        }

        internal bool BeginOwnedSetup()
        {
            if (!IsCurrent || commandReceipt?.IsCurrent != true)
                return false;
            setupPending = true;
            return IsCurrent && commandReceipt.IsCurrent;
        }

        internal bool IsReleaseAuthorizationCurrent
        {
            get
            {
                ObservedNativeMovementCommandScope exactScope =
                    releaseCommandScope ?? lastCommandScope;
                return IsDetachedLocalBindingCurrent &&
                    (exactScope != null
                        ? IsDetachedCommandScopeCurrent(exactScope)
                        : IsUntouchedAdmissionCurrent);
            }
        }

        internal bool IsReleaseTargetCurrent(
            WorldGameObject expectedLocal,
            MovementComponent expectedMovement) =>
            IsReleaseAuthorizationCurrent &&
            ReferenceEquals(local, expectedLocal) &&
            ReferenceEquals(movement, expectedMovement);

        private bool IsDetachedLocalBindingCurrent =>
            commandReceipt != null &&
            ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(commandReceipt) &&
            detachedForRelease && !active && LocalWorldBindingCurrent &&
            !leases.TryGetValue(movement, out ObservedCutsceneMovement current) &&
            CapturedNativeReferencesCurrent &&
            ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(commandReceipt);

        private bool CapturedNativeReferencesCurrent => transport != null &&
            transport.TryGetActiveWorldGenerationNamespace(
                out object currentWorldNamespace,
                out ulong currentWorldGeneration) &&
            ReferenceEquals(currentWorldNamespace, worldGenerationNamespace) &&
            currentWorldGeneration == worldGenerationId && currentWorldGeneration != 0UL &&
            ReferenceEquals(online, OnlineCoopManager.Instance) &&
            ReferenceEquals(transport, SteamP2PManager.Instance) &&
            MainGame.game_started && !MainGame.game_starting &&
            ReferenceEquals(MainGame.me?.player, local) &&
            ReferenceEquals(MainGame.me?.save, save) &&
            ReferenceEquals(WorldMap.objs, world) &&
            ReferenceEquals(local?.data, data) &&
            ReferenceEquals(local?.components?.character, movement);

        // Detached cleanup may continue only under the exact last native
        // operation. Checking the durable lease receipt alone would also accept
        // a newer same-token command and let old cleanup restore over it.
        private bool IsDetachedCommandScopeCurrent(ObservedNativeMovementCommandScope scope)
        {
            ObservedNativeMovementLeaseReceipt receipt = commandReceipt;
            if (receipt == null || scope == null ||
                !ReferenceEquals(scope.LeaseReceipt, receipt) ||
                !ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt) ||
                !ObservedNativeMovementCommandFence.IsCommandScopeCurrent(
                    scope,
                    () => true,
                    receipt.State,
                    scope.Epoch,
                    scope.Operation) ||
                !detachedForRelease || active || !LocalWorldBindingCurrent ||
                leases.TryGetValue(movement, out ObservedCutsceneMovement _) ||
                !CapturedNativeReferencesCurrent)
                return false;

            return ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt) &&
                ObservedNativeMovementCommandFence.IsCommandScopeCurrent(
                    scope,
                    () => true,
                    receipt.State,
                    scope.Epoch,
                    scope.Operation);
        }

        // A presentation which never entered any native command can still
        // retire its untouched admission and restore setup-only local fields.
        // Once a command scope owns an operation, only that exact scope grants
        // detached restoration authority.
        private bool IsUntouchedAdmissionCurrent
        {
            get
            {
                ObservedNativeMovementLeaseReceipt receipt = commandReceipt;
                if (receipt == null ||
                    !ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt) ||
                    receipt.State.HasNativeCommandEntry || receipt.State.CurrentOperation != 0L)
                    return false;

                return detachedForRelease && !active && LocalWorldBindingCurrent &&
                    !leases.TryGetValue(movement, out ObservedCutsceneMovement _) &&
                    CapturedNativeReferencesCurrent &&
                    ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(receipt) &&
                    !receipt.State.HasNativeCommandEntry && receipt.State.CurrentOperation == 0L;
            }
        }

        internal void CompleteRelease()
        {
            try
            {
                if (releaseCommandScope != null)
                    releaseCommandScope.ReleaseOwnershipAfterDetach();
                else if (lastCommandScope != null)
                    lastCommandScope.ReleaseOwnershipAfterDetach();
                else
                    commandReceipt?.ReleaseOwnership();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Failed to retire observed movement command receipt: {ex.Message}");
            }
            releaseCommandScope = null;
            lastCommandScope = null;
            pendingCommandScope = null;
            commandReceipt = null;
        }

        internal bool BeginRouteDispatch()
        {
            if (!IsCurrent || commandReceipt?.IsCurrent != true)
                return false;
            routeDispatchPending = true;
            return IsCurrent && commandReceipt.IsCurrent;
        }

        internal bool CanIssueRoute(Vector2 target)
        {
            if (!IsCurrent) return false;
            if (RecoveryPending || recovery && OwnsRoute) return false;
            if (movement.movement_state != MovementComponent.MovementState.None && !OwnsRoute) return false;
            if (failures == 0) return true;
            if ((target - failedTarget).sqrMagnitude >= 96f * 96f)
            {
                failures = 0; retryAt = 0f;
            }
            return failures < 3 && Time.realtimeSinceStartup >= retryAt;
        }

        // Returns whether the caller may restore its captured speed too. Local
        // identity alone is insufficient if a native script replaced our route.
        internal bool Release(bool retainCommandOwnership = false)
        {
            ObservedNativeMovementCommandScope enteredPendingCommand = pendingCommandScope;
            bool pendingCommandStillCurrent = enteredPendingCommand != null &&
                enteredPendingCommand.NativeEntryObserved && commandReceipt != null &&
                ReferenceEquals(enteredPendingCommand.LeaseReceipt, commandReceipt) &&
                ObservedNativeMovementCommandFence.IsCommandScopeCurrent(
                    enteredPendingCommand,
                    () => true,
                    commandReceipt.State,
                    enteredPendingCommand.Epoch,
                    enteredPendingCommand.Operation);
            if (pendingCommandStillCurrent)
                releaseCommandScope = enteredPendingCommand;
            pendingCommandScope = null;

            bool dispatchWasPending = routeDispatchPending;
            bool dispatchInstalledCallback = routeDispatchPending &&
                completionField?.GetValue(movement) != null;
            bool exactOwnedCallback = HasOwnedCallback || dispatchInstalledCallback;
            bool stoppedOwnedInterval = (setupPending || paused || route) &&
                movement.movement_state == MovementComponent.MovementState.None &&
                completionField?.GetValue(movement) == null;
            bool restoreOwnedState = commandReceipt != null &&
                ObservedNativeMovementCommandFence.IsLeaseReceiptCurrentNoCallbacks(commandReceipt) &&
                LocalWorldBindingCurrent && HasCurrentLease &&
                (exactOwnedCallback || dispatchWasPending || stoppedOwnedInterval || setupPending);

            // Detach the exact lease before callback-capable native cleanup. The
            // release lane is bound to this old lease's receipt and local world,
            // and also rejects a replacement CWT lease installed re-entrantly.
            bool detachedExactLease = HasCurrentLease;
            if (detachedExactLease)
                leases.Remove(movement);
            active = false;
            detachedForRelease = detachedExactLease;
            routeDispatchPending = false;
            setupPending = false;
            recoveryPending = false;
            recoveryCompletion = null;

            if (!restoreOwnedState)
            {
                if (!retainCommandOwnership)
                    CompleteRelease();
                return false;
            }

            bool mayContinue = LocalWorldBindingCurrent &&
                !leases.TryGetValue(movement, out ObservedCutsceneMovement _);
            // A route already stopped by native completion or our failure
            // handler still owns script/physics restoration, but needs no new
            // StopMovement command. Starting one would create a later native
            // operation and unnecessarily replace the completed route receipt.
            bool hasRouteOwnership = exactOwnedCallback ||
                dispatchInstalledCallback ||
                dispatchWasPending && movement.movement_state != MovementComponent.MovementState.None ||
                route && movement.movement_state != MovementComponent.MovementState.None;
            if (mayContinue && hasRouteOwnership)
            {
                bool routeStillOwned = exactOwnedCallback &&
                    ReferenceEquals(completionField?.GetValue(movement), completion) ||
                    dispatchInstalledCallback && completionField?.GetValue(movement) != null ||
                    dispatchWasPending &&
                        movement.movement_state != MovementComponent.MovementState.None ||
                    stoppedOwnedInterval && movement.movement_state == MovementComponent.MovementState.None &&
                        completionField?.GetValue(movement) == null;
                bool cleanupCallCompleted = false;
                if (routeStillOwned && TryBeginCleanupCommand(
                        ObservedNativeMovementCommandKind.StopMovement,
                        () => !leases.TryGetValue(movement, out ObservedCutsceneMovement _) &&
                              (exactOwnedCallback &&
                                   ReferenceEquals(completionField?.GetValue(movement), completion) ||
                               dispatchInstalledCallback && completionField?.GetValue(movement) != null ||
                               dispatchWasPending &&
                                   movement.movement_state != MovementComponent.MovementState.None ||
                               stoppedOwnedInterval &&
                                   movement.movement_state == MovementComponent.MovementState.None &&
                                   completionField?.GetValue(movement) == null ||
                               cleanupCallCompleted &&
                                   movement.movement_state == MovementComponent.MovementState.None &&
                                   completionField?.GetValue(movement) == null),
                        out ObservedNativeMovementCommandScope cleanupScope))
                {
                    releaseCommandScope = cleanupScope;
                    try
                    {
                        using (cleanupScope)
                            movement.StopMovement();
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogWarning(
                            $"[CutsceneFollow] Native route cleanup threw: {ex.Message}");
                    }
                    finally
                    {
                        cleanupCallCompleted = true;
                    }
                mayContinue = IsReleaseAuthorizationCurrent;
                }
                else
                {
                    mayContinue = false;
                }
            }

            if (mayContinue)
            {
                mayContinue = IsReleaseAuthorizationCurrent &&
                    movement.movement_state == MovementComponent.MovementState.None &&
                    completionField?.GetValue(movement) == null;
            }

            if (mayContinue && IsReleaseAuthorizationCurrent &&
                movement.player_controlled_by_script != originalScriptControl)
                movement.player_controlled_by_script = originalScriptControl;

            // Recalculate physics only for the exact detached owner. Its callback
            // may install a foreign native command, so all callback-sensitive
            // checks run again afterward before the manager restores its speeds.
            if (mayContinue && IsReleaseAuthorizationCurrent)
            {
                try
                {
                    updateBodyPhysics?.Invoke(movement, null);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneFollow] Body physics restoration threw: {ex.Message}");
                }
                mayContinue = IsReleaseAuthorizationCurrent;
            }

            if (!retainCommandOwnership)
                CompleteRelease();
            return mayContinue;
        }

        internal static bool OnPathFailed(MovementComponent movement)
        {
            if (movement == null || !leases.TryGetValue(movement, out ObservedCutsceneMovement lease) || !lease.OwnsRoute)
                return true;
            lease.RecoverFailedRoute();
            return false;
        }

        private void RecoverFailedRoute()
        {
            GJCommons.VoidDelegate originalCompletion = completion;
            failedTarget = remote.pos;
            failures++;
            retryAt = Time.realtimeSinceStartup + Mathf.Min(8f, failures * 2f);
            Vector2 destination = movement.astar != null ? (Vector2)movement.astar.destination : remote.pos;
            if (movement.movement_state == MovementComponent.MovementState.Following)
            {
                Vector2 away = local.pos - remote.pos;
                if (away.magnitude > 67.2f) destination = remote.pos + away / away.magnitude * 67.2f;
            }
            bool wasRecovery = recovery;
            if (!TryBeginCommand(
                    ObservedNativeMovementCommandKind.StopMovement,
                    out ObservedNativeMovementCommandScope stopScope))
                return;
            try
            {
                using (stopScope)
                    movement.StopMovement();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Failed to stop a blocked route: {ex.Message}");
                return;
            }
            if (!RecordCommandScope(
                    stopScope,
                    ObservedNativeMovementCommandKind.StopMovement))
                return;
            // StopMovement does not clear AStar when leaving Following. Native
            // GoTo otherwise sees its previous destination and returns early,
            // before installing the Direct route or completion callback.
            movement.astar?.Clear();
            if (!stopScope.IsCurrent || !IsCurrent)
                return;
            route = recovery = false; paused = true;
            // Never invoke native failure callbacks or Flow nodes. For a short
            // clear route use native Direct walking with the original presentation
            // completion. Otherwise stay put and wait for a changed/available route.
            if (!IsCurrent || wasRecovery || failures >= 3 || !ClearRoute(destination))
            {
                CoopMod.Logger.LogInfo("[CutsceneFollow] Observer route blocked; bounded retry waits for a reachable target");
                return;
            }
            // AStarSearcher invokes this failure callback and THEN calls Clear.
            // Starting Direct here would have its destination erased by that
            // outer stack frame. Dispatch only at the next owned physics tick.
            recoveryCompletion = originalCompletion;
            recoveryTarget = destination;
            recoveryPending = true;
        }

        private void DispatchRecovery()
        {
            if (!RecoveryPending) return;
            GJCommons.VoidDelegate originalCompletion = recoveryCompletion;
            if (!ClearRoute(recoveryTarget)) return;
            if (!TryBeginCommand(
                    ObservedNativeMovementCommandKind.GoTo,
                    out ObservedNativeMovementCommandScope commandScope))
                return;
            if (!BeginRouteDispatch())
            {
                commandScope.Dispose();
                return;
            }
            recoveryPending = false;
            recoveryCompletion = null;
            try
            {
                using (commandScope)
                {
                    movement.GoTo(recoveryTarget, false, () =>
                    {
                        if (!IsCurrent) return;
                        route = recovery = false; paused = true;
                        originalCompletion?.Invoke();
                    }, null, false, MovementComponent.GoToMethod.Direct, "", null, true, null);
                }
                if (!RecordRoute(commandScope))
                    return;
                recovery = route;
                recoveryStarted = Time.realtimeSinceStartup;
                CoopMod.Logger.LogInfo("[CutsceneFollow] Recovering short observer walk along a collision-checked direct route");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[CutsceneFollow] Native recovery dispatch failed: {ex.Message}");
            }
        }

        internal static void BeforeMovementStateChange(MovementComponent movement)
        {
            if (movement != null && leases.TryGetValue(movement, out ObservedCutsceneMovement lease) && lease.recoveryPending)
            {
                // A new native command, even GoTo followed by StopMovement in
                // the same frame, retires the queued callback. Our dispatch
                // clears the marker before entering native GoTo itself.
                lease.recoveryPending = lease.paused = false;
                lease.recoveryCompletion = null;
            }
        }

        private bool ClearRoute(Vector2 destination)
        {
            Vector2 delta = destination - local.pos;
            float distance = delta.magnitude;
            if (float.IsNaN(distance) || float.IsInfinity(distance) || distance > 768f) return false;
            if (distance <= 1f) return true;
            Collider2D bodyCollider = local.GetComponent<Collider2D>();
            float radius = bodyCollider == null ? 16f : Mathf.Max(8f,
                Mathf.Max(bodyCollider.bounds.extents.x, bodyCollider.bounds.extents.y));
            if (radius > 64f) return false;
            int count = Physics2D.CircleCastNonAlloc(local.pos, radius, delta / distance, hits, distance, 1);
            if (count >= hits.Length) return false;
            for (int i = 0; i < count; i++)
            {
                Collider2D collider = hits[i].collider;
                if (collider != null && !collider.isTrigger &&
                    !collider.transform.IsChildOf(local.transform) && !collider.transform.IsChildOf(remote.transform)) return false;
            }
            return true;
        }

        internal static bool BeforeFixedUpdate(MovementComponent movement)
        {
            if (movement == null || !leases.TryGetValue(movement, out ObservedCutsceneMovement lease) || !lease.IsCurrent)
                return true;
            lease.DispatchRecovery();
            if (!lease.IsCurrent)
                return true;
            if (lease.route && movement.movement_state == MovementComponent.MovementState.None &&
                completionField?.GetValue(movement) == null)
            {
                lease.route = lease.recovery = false;
                lease.paused = true;
            }
            if (lease.recovery && lease.OwnsRoute &&
                (Time.realtimeSinceStartup - lease.recoveryStarted > 8f ||
                 !lease.ClearRoute(lease.recoveryTarget)))
            {
                if (!lease.TryBeginCommand(
                        ObservedNativeMovementCommandKind.StopMovement,
                        out ObservedNativeMovementCommandScope stopScope))
                    return true;
                try
                {
                    using (stopScope)
                        movement.StopMovement();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        $"[CutsceneFollow] Recovery timeout cleanup failed: {ex.Message}");
                    return true;
                }
                if (!lease.RecordCommandScope(
                        stopScope,
                        ObservedNativeMovementCommandKind.StopMovement))
                    return true;
                lease.route = lease.recovery = false; lease.paused = true;
                lease.retryAt = Time.realtimeSinceStartup + 4f;
            }
            // Vanilla attempts a zero MovePosition even for a stopped, locked
            // static player. Skip only this observer's own stopped interval.
            if (lease.paused && movement.movement_state == MovementComponent.MovementState.None) return false;
            if (lease.OwnsRoute && movement.body != null && movement.body.bodyType == RigidbodyType2D.Static)
                movement.body.bodyType = RigidbodyType2D.Kinematic;
            return true;
        }
    }
}
