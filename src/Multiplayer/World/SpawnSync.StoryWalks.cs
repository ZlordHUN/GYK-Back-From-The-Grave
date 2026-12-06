using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Story and cutscene NPC walks (decisions 84 and 85, slice d-npc2, note CD). The machine that runs
    /// the scene's Flow_GoTo announces the route start: a member to the host, the host directly. The
    /// host validates a member's announcement, runs the same route on its own copy and relays it. A
    /// guest walks the route under the d-npc1 lease. The arrival uses the existing canonical placement
    /// lane. The decisions are in NpcStoryWalks.cs; this file holds the game and transport calls.
    /// </summary>
    public partial class SpawnSync
    {
        // A member announces its own walk (21, 22) to the host; the host relays the same
        // bodies to the guests (23, 24). The route of each sub-type is pinned by the dispatch.
        private const byte SubStoryNpcWalkStart = 21;
        private const byte SubStoryNpcWalkStop = 22;
        private const byte SubStoryNpcWalkRelayStart = 23;
        private const byte SubStoryNpcWalkRelayStop = 24;

        /// <summary>A Flow_GoTo the runner started, waiting for its speed (Flow_GoTo sets speed after the GoTo call).</summary>
        private sealed class PendingStoryWalk
        {
            public long UniqueId;
            public NativeWgoIdResolver.Binding Identity;
            public MovementComponent Movement;
            public NpcStoryWalkDestinationKind Kind;
            public string Destination;
            public float X;
            public float Y;
            public byte Method;
            public uint SceneId;
            public object SequenceOperation;
        }

        /// <summary>The runner's own walks in progress, by NPC: the scene each one belongs to.</summary>
        private sealed class RunnerStoryWalk
        {
            public uint SceneId;
            public NpcStoryWalkDestinationKind Kind;
            public NativeWgoIdResolver.Binding Identity;
            public object SequenceOperation;
        }

        /// <summary>
        /// Per-invocation proof for a scripted native GoTo that may replace a guest
        /// story route. The Harmony state is scoped to this exact call, including
        /// nested calls, and never uses a process-wide handoff slot.
        /// </summary>
        internal sealed class StoryGuestGoToHandoff
        {
            internal SpawnSync Owner;
            internal MovementComponent Movement;
            internal WorldGameObject Target;
            internal long UniqueId;
            internal object WalkOwner;
            internal NativeWgoIdResolver.Binding Identity;
            internal Delegate PreviousCompletion;
            internal object SequenceOperation;
        }

        private readonly NpcStoryWalkHostTable storyWalkHost = new NpcStoryWalkHostTable();
        private readonly NpcStoryWalkGuestRecords storyWalkGuest = new NpcStoryWalkGuestRecords();
        private readonly NpcWalkChunkOwnership storyWalkChunks = new NpcWalkChunkOwnership();
        private readonly Dictionary<long, RunnerStoryWalk> storyWalkRunnerWalks =
            new Dictionary<long, RunnerStoryWalk>();
        private PendingStoryWalk pendingStoryWalk;
        private uint storyWalkSceneCounter;

        /// <summary>Builds the story walk records at session start.</summary>
        private void ResetStoryWalks()
        {
            List<ChunkedGameObject> ownedChunks = storyWalkChunks.DrainOwnedChunks();
            foreach (ChunkedGameObject chunk in ownedChunks)
                chunk.active_now_because_of_movement = false;
            storyWalkHost.Clear();
            storyWalkGuest.Clear();
            storyWalkRunnerWalks.Clear();
            pendingStoryWalk = null;
            storyWalkSceneCounter = unchecked((uint)Environment.TickCount) | 1U;
        }

        private static ulong LocalSteamId()
        {
            return SteamUser.GetSteamID().m_SteamID;
        }

        /// <summary>Captures the exact guest lease and native completion callback before a scripted GoTo.</summary>
        internal StoryGuestGoToHandoff CaptureStoryGuestGoToHandoff(
            MovementComponent movement, Delegate previousCompletion)
        {
            if (movement == null || movement.wgo == null ||
                !IsOnline || !IsSyncEnabled || IsHost) return null;

            WorldGameObject npc = movement.wgo;
            long uniqueId = npc.unique_id;
            if (!storyWalkGuest.IsLeased(uniqueId) ||
                !storyWalkChunks.TryGetCurrentToken(uniqueId, npc, out object walkOwner) ||
                !NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding identity) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return null;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation))
                return null;

            return new StoryGuestGoToHandoff
            {
                Owner = this,
                Movement = movement,
                Target = npc,
                UniqueId = uniqueId,
                WalkOwner = walkOwner,
                Identity = identity,
                PreviousCompletion = previousCompletion,
                SequenceOperation = sequenceOperation
            };
        }

        /// <summary>
        /// Transfers the guest lease only after native GoTo replaced its completion
        /// callback. A same-destination early return or a failed install leaves the
        /// original guest callback and chunk owner intact.
        /// </summary>
        internal void CompleteStoryGuestGoToHandoff(
            StoryGuestGoToHandoff handoff, Delegate currentCompletion)
        {
            if (handoff == null || !ReferenceEquals(handoff.Owner, this) ||
                handoff.Movement == null || !ReferenceEquals(handoff.Movement.wgo, handoff.Target) ||
                currentCompletion == null ||
                ReferenceEquals(currentCompletion, handoff.PreviousCompletion) ||
                !IsOnline || !IsSyncEnabled || IsHost ||
                !IsSyncSequenceOperationCurrent(handoff.SequenceOperation) ||
                !storyWalkGuest.IsLeased(handoff.UniqueId) ||
                !storyWalkChunks.IsCurrent(handoff.UniqueId, handoff.WalkOwner, handoff.Target) ||
                !NativeWgoIdResolver.TryRefreshBinding(handoff.Identity,
                    out NativeWgoIdResolver.Binding currentIdentity) ||
                !ReferenceEquals(currentIdentity.Target, handoff.Target)) return;

            if (!storyWalkChunks.TryRetire(handoff.UniqueId, handoff.WalkOwner,
                    handoff.Target, out _)) return;
            storyWalkGuest.EndAny(handoff.UniqueId);
        }

        /// <summary>
        /// Runs after a scene's GoTo call. A walk to a GD point is announced by its tag. Any other walk (to a
        /// game object or a position, with AStar or Direct) is announced by its position and GoToMethod.
        /// </summary>
        internal void BeginStoryWalkGoTo(MovementComponent movement, GameObject dest, MovementComponent.GoToMethod method,
            bool fromScript, GDPoint target)
        {
            if (!fromScript || movement == null || movement.wgo == null) return;
            if (!IsOnline || !IsSyncEnabled) return;
            WorldGameObject npc = movement.wgo;
            if (npc.is_player || npc.obj_def == null || !npc.obj_def.IsNPC()) return;
            if (!NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding identity)) return;
            pendingStoryWalk = null;
            if (movement.movement_state != MovementComponent.MovementState.GoTo) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation)) return;
            var pending = new PendingStoryWalk
            {
                UniqueId = npc.unique_id,
                Identity = identity,
                Movement = movement,
                SequenceOperation = sequenceOperation
            };
            if (method == MovementComponent.GoToMethod.GDGraph)
            {
                // A GD graph walk without its GD point has no route to share (the native call logs an error for it).
                if (target == null || string.IsNullOrEmpty(target.gd_tag)) return;
                pending.Kind = NpcStoryWalkDestinationKind.GdTag;
                pending.Destination = target.gd_tag;
            }
            else
            {
                if (dest == null || dest.transform == null) return;
                pending.Kind = NpcStoryWalkDestinationKind.Position;
                pending.X = dest.transform.position.x;
                pending.Y = dest.transform.position.y;
                pending.Method = (byte)method;
                pending.Destination = string.Empty;
            }
            if (!NpcStoryWalkRules.CanAnnounce(IsOnline, IsSyncEnabled,
                    OnlineCoopManager.Instance?.RemotePlayerCount ?? 0,
                    Patches.CutsceneSyncPatches.HasActiveMirroredLocalCutscene() ||
                    Patches.NpcInteractionSyncPatches.HasActiveMirroredLocalInteraction()))
                return;
            storyWalkSceneCounter = storyWalkSceneCounter == uint.MaxValue ? 1U : storyWalkSceneCounter + 1U;
            pending.SceneId = storyWalkSceneCounter;
            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            pendingStoryWalk = pending;
        }

        /// <summary>Runs after Flow_GoTo sets the speed. The route start is announced with that speed.</summary>
        internal void CompleteStoryWalkStart(MovementComponent movement, float speed)
        {
            PendingStoryWalk pending = pendingStoryWalk;
            if (pending == null || movement == null || !ReferenceEquals(pending.Movement, movement)) return;
            pendingStoryWalk = null;
            if (!NpcScheduleWalkRules.IsWalkSpeed(speed) || movement.wgo == null ||
                movement.wgo.unique_id != pending.UniqueId ||
                !IsSyncSequenceOperationCurrent(pending.SequenceOperation) ||
                !EnsureCurrentFlowTarget(ref pending.Identity, movement.wgo))
                return;
            var own = new RunnerStoryWalk
            {
                SceneId = pending.SceneId,
                Kind = pending.Kind,
                Identity = pending.Identity,
                SequenceOperation = pending.SequenceOperation
            };
            storyWalkRunnerWalks[pending.UniqueId] = own;
            var start = new NpcStoryWalkStart
            {
                Origin = LocalSteamId(),
                SceneId = pending.SceneId,
                UniqueId = pending.UniqueId,
                ObjId = movement.wgo.obj_id ?? string.Empty,
                CustomTag = movement.wgo.custom_tag ?? string.Empty,
                Kind = pending.Kind,
                Destination = pending.Destination ?? string.Empty,
                X = pending.X,
                Y = pending.Y,
                Method = pending.Method,
                Speed = speed
            };
            if (!EnsureCurrentFlowTarget(ref pending.Identity, movement.wgo))
            {
                RemoveRunnerStoryWalk(pending.UniqueId, own);
                return;
            }
            if (!IsSyncSequenceOperationCurrent(pending.SequenceOperation))
            {
                RemoveRunnerStoryWalk(pending.UniqueId, own);
                return;
            }
            if (IsHost)
            {
                storyWalkHost.Admit(start, true, true, true);
                if (IsSyncSequenceOperationCurrent(pending.SequenceOperation) &&
                    ReferenceEquals(GetRunnerStoryWalk(pending.UniqueId), own))
                    BroadcastStoryWalkStart(start, LocalSteamId(), pending.Identity, movement.wgo,
                        pending.SequenceOperation);
            }
            else
            {
                if (IsSyncSequenceOperationCurrent(pending.SequenceOperation) &&
                    ReferenceEquals(GetRunnerStoryWalk(pending.UniqueId), own))
                    SendStoryWalkStartToHost(start, pending.Identity, movement.wgo,
                        pending.SequenceOperation);
            }
            if (IsSyncSequenceOperationCurrent(pending.SequenceOperation) &&
                NativeWgoIdResolver.IsCurrentTarget(pending.Identity, movement.wgo))
                CoopMod.Logger.LogInfo($"{LogPrefix} Announced story walk: obj_id={start.ObjId}, kind={start.Kind}, " +
                    $"gd_point={start.Destination}, scene={start.SceneId}, host={IsHost}");
        }

        /// <summary>
        /// Runs when a walk completes (OnComplete) or reaches its GD point. The runner's record ends. A position walk has
        /// no GD point arrival, so its runner announces where it stopped; a GD point walk sends nothing more, because its
        /// canonical placement carries the arrival. The host's entry for a GD point walk ends here.
        /// </summary>
        internal void ObserveStoryWalkArrival(WorldGameObject npc)
        {
            if (npc == null) return;
            RunnerStoryWalk own;
            if (storyWalkRunnerWalks.TryGetValue(npc.unique_id, out own))
            {
                if (!ReferenceEquals(own.Identity.Target, npc))
                {
                    if (!IsCurrentRunnerStoryWalk(own))
                        RemoveRunnerStoryWalk(npc.unique_id, own);
                }
                else
                {
                    if (!IsCurrentRunnerStoryWalk(own))
                    {
                        RemoveRunnerStoryWalk(npc.unique_id, own);
                        return;
                    }
                    RemoveRunnerStoryWalk(npc.unique_id, own);
                    if (own.Kind == NpcStoryWalkDestinationKind.Position)
                        AnnounceWalkEnd(npc, own.SceneId, own.Identity, own.SequenceOperation);
                }
            }
            if (IsHost && NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding currentIdentity) &&
                storyWalkHost.MatchesTarget(npc.unique_id, npc.obj_id, npc.custom_tag))
                storyWalkHost.EndAtArrival(npc.unique_id);
        }

        /// <summary>
        /// The runner's completion stop for a position walk: the point it reached and its active flag. It takes the same
        /// host check and relay as an interrupted walk. A guest places the NPC there, even when its own lease has ended.
        /// </summary>
        private void AnnounceWalkEnd(WorldGameObject npc, uint sceneId,
            NativeWgoIdResolver.Binding identity, object sequenceOperation)
        {
            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            var stop = new NpcStoryWalkStop
            {
                Origin = LocalSteamId(),
                SceneId = sceneId,
                UniqueId = npc.unique_id,
                ObjId = npc.obj_id ?? string.Empty,
                CustomTag = npc.custom_tag ?? string.Empty,
                X = npc.pos.x,
                Y = npc.pos.y,
                Active = npc.gameObject.activeSelf
            };
            if (!IsSyncSequenceOperationCurrent(sequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            if (IsHost)
            {
                storyWalkHost.End(stop.UniqueId, stop.Origin, stop.SceneId);
                BroadcastStoryWalkStop(stop, LocalSteamId(), identity, npc, sequenceOperation);
            }
            else
            {
                SendStoryWalkStopToHost(stop, identity, npc, sequenceOperation);
            }
            if (NativeWgoIdResolver.IsCurrentTarget(identity, npc))
                CoopMod.Logger.LogInfo($"{LogPrefix} Announced end of position walk: obj_id={stop.ObjId}, scene={stop.SceneId}");
        }

        /// <summary>
        /// Runs before the runner's movement stops, or before its native path failure ends the walk (the
        /// OnPathFailed prefix: the state is still GoTo there). A walk the runner interrupts publishes its stop
        /// point and active flag; a walk that reached its point has no record and sends nothing.
        /// </summary>
        internal void NoteStoryWalkInterrupted(MovementComponent movement)
        {
            if (movement == null || movement.wgo == null || !IsOnline || !IsSyncEnabled) return;
            RunnerStoryWalk own;
            if (!storyWalkRunnerWalks.TryGetValue(movement.wgo.unique_id, out own)) return;
            if (!ReferenceEquals(own.Identity.Target, movement.wgo))
            {
                if (!IsCurrentRunnerStoryWalk(own))
                    RemoveRunnerStoryWalk(movement.wgo.unique_id, own);
                return;
            }
            if (!IsCurrentRunnerStoryWalk(own))
            {
                RemoveRunnerStoryWalk(movement.wgo.unique_id, own);
                return;
            }
            if (movement.movement_state != MovementComponent.MovementState.GoTo) return;
            RemoveRunnerStoryWalk(movement.wgo.unique_id, own);
            var stop = new NpcStoryWalkStop
            {
                Origin = LocalSteamId(),
                SceneId = own.SceneId,
                UniqueId = movement.wgo.unique_id,
                ObjId = movement.wgo.obj_id ?? string.Empty,
                CustomTag = movement.wgo.custom_tag ?? string.Empty,
                X = movement.wgo.pos.x,
                Y = movement.wgo.pos.y,
                Active = movement.wgo.gameObject.activeSelf
            };
            if (!IsSyncSequenceOperationCurrent(own.SequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(own.Identity, movement.wgo)) return;
            if (IsHost)
            {
                storyWalkHost.End(stop.UniqueId, stop.Origin, stop.SceneId);
                BroadcastStoryWalkStop(stop, LocalSteamId(), own.Identity, movement.wgo, own.SequenceOperation);
            }
            else
            {
                SendStoryWalkStopToHost(stop, own.Identity, movement.wgo, own.SequenceOperation);
            }
        }

        /// <summary>Host: a member's route start (21). The host validates it, runs its copy and relays it.</summary>
        private void HandleStoryWalkStart(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            NpcStoryWalkStart start;
            if (!NpcStoryWalkWireCodec.TryReadStart(reader, out start))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused malformed story walk start from {senderID}");
                return;
            }
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (operationCurrent()) AdmitStoryWalkFromMember(start, senderID, operation, operationCurrent);
        }

        /// <summary>Guest: a route start relayed by the lobby owner (23). The walk runs under the lease.</summary>
        private void HandleStoryWalkRelayStart(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            NpcStoryWalkStart start;
            if (!NpcStoryWalkWireCodec.TryReadStart(reader, out start))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused malformed relayed story walk start from {senderID}");
                return;
            }
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (!operationCurrent() || start.Origin == LocalSteamId()) return;
            WorldGameObject npc = ResolveScheduleNpc(start.UniqueId, start.ObjId,
                start.CustomTag, out NativeWgoIdResolver.Binding npcIdentity);
            GDPoint gdPoint = npc == null || start.Kind != NpcStoryWalkDestinationKind.GdTag ? null :
                WorldMap.GetGDPointByGDTag(start.Destination, false, true);
            if (npc == null || (start.Kind == NpcStoryWalkDestinationKind.GdTag && gdPoint == null) ||
                !IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent) ||
                !storyWalkGuest.CanAcceptStart(start))
                return;
            if (!ReleaseStoryWalkLease(start.UniqueId, npc, ref npcIdentity,
                    stopMovement: true, operationCurrent: operationCurrent) ||
                !IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent) ||
                !storyWalkGuest.AcceptStart(start)) return;
            if (!StartStoryWalkCopy(npc, ref npcIdentity, gdPoint, start, guest: true,
                    operationCurrent, storyLeasePrepared: true))
                storyWalkGuest.EndScene(start.UniqueId, start.Origin, start.SceneId);
        }

        /// <summary>Host: validates a member's route start, runs it on the host copy and relays it to the other guests.</summary>
        private void AdmitStoryWalkFromMember(NpcStoryWalkStart start, CSteamID senderID,
            object sequenceOperation, Func<bool> operationCurrent)
        {
            if (!operationCurrent() || !NpcStoryWalkRules.OriginIsSender(start.Origin, senderID.m_SteamID))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused story walk from {senderID}: origin {start.Origin} is not the sender");
                return;
            }
            WorldGameObject npc = ResolveScheduleNpc(start.UniqueId, start.ObjId,
                start.CustomTag, out NativeWgoIdResolver.Binding npcIdentity);
            bool byTag = start.Kind == NpcStoryWalkDestinationKind.GdTag;
            GDPoint gdPoint = byTag ? WorldMap.GetGDPointByGDTag(start.Destination, false, true) : null;
            bool reachOk = byTag || (npc != null &&
                NpcStoryWalkRules.IsWithinReach(npc.pos.x, npc.pos.y, start.X, start.Y));
            bool npcCurrent = npc != null && EnsureCurrentFlowTarget(ref npcIdentity, npc);
            NpcStoryWalkAdmission admission = storyWalkHost.Admit(start, npcCurrent, !byTag || gdPoint != null, reachOk);
            if (admission != NpcStoryWalkAdmission.Admitted)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused story walk from {senderID}: obj_id={start.ObjId}, " +
                    $"gd_point={start.Destination}, scene={start.SceneId}, reason={admission}");
                return;
            }
            if (!IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent) ||
                !StartStoryWalkCopy(npc, ref npcIdentity, gdPoint, start, guest: false, operationCurrent))
            {
                storyWalkHost.End(start.UniqueId, start.Origin, start.SceneId);
                return;
            }
            if (IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent))
                BroadcastStoryWalkStart(start, senderID.m_SteamID, npcIdentity, npc,
                    sequenceOperation, operationCurrent);
        }

        /// <summary>Host: a member's stop (22). It must name the member's own walk; the host stops its copy and relays it.</summary>
        private void HandleStoryWalkStop(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            NpcStoryWalkStop stop;
            if (!NpcStoryWalkWireCodec.TryReadStop(reader, out stop))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused malformed story walk stop from {senderID}");
                return;
            }
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (!operationCurrent()) return;
            WorldGameObject npc = ResolveScheduleNpc(stop.UniqueId, stop.ObjId,
                stop.CustomTag, out NativeWgoIdResolver.Binding npcIdentity);
            if (!operationCurrent() || !NpcStoryWalkRules.OriginIsSender(stop.Origin, senderID.m_SteamID) ||
                !storyWalkHost.MatchesStop(stop) ||
                !storyWalkHost.MatchesTarget(stop.UniqueId, stop.ObjId, stop.CustomTag) ||
                npc == null || !IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused story walk stop from {senderID}: obj_id={stop.ObjId}, scene={stop.SceneId}");
                return;
            }
            storyWalkHost.End(stop.UniqueId, stop.Origin, stop.SceneId);
            if (!operationCurrent()) return;
            StopStoryWalkCopy(stop, operationCurrent);
            if (IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent))
                BroadcastStoryWalkStop(stop, senderID.m_SteamID, npcIdentity, npc,
                    operation, operationCurrent);
        }

        /// <summary>Guest: a stop relayed by the lobby owner (24). It ends only the walk it names.</summary>
        private void HandleStoryWalkRelayStop(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            NpcStoryWalkStop stop;
            if (!NpcStoryWalkWireCodec.TryReadStop(reader, out stop))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused malformed relayed story walk stop from {senderID}");
                return;
            }
            object operation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, operation);
            Func<bool> operationCurrent = () => operation != null && admitted() == null;
            if (!operationCurrent()) return;
            if (stop.Origin == LocalSteamId())
            {
                // The host ended this runner's walk (a placement, as the bishop repair does). Stop the native route.
                if (storyWalkRunnerWalks.TryGetValue(stop.UniqueId,
                        out RunnerStoryWalk own) &&
                    own.SceneId == stop.SceneId &&
                    IsSyncSequenceOperationCurrent(own.SequenceOperation) &&
                    NativeWgoIdResolver.TryResolveExact(stop.UniqueId,
                        stop.ObjId, stop.CustomTag, out WorldGameObject runner,
                        out NativeWgoIdResolver.Binding runnerIdentity) &&
                    NativeWgoIdResolver.IsCurrentTarget(own.Identity, runner))
                {
                    RemoveRunnerStoryWalk(stop.UniqueId, own);
                    StopStoryWalkCopy(stop, operationCurrent);
                }
                else if (storyWalkRunnerWalks.TryGetValue(stop.UniqueId, out own) && own.SceneId == stop.SceneId)
                    RemoveRunnerStoryWalk(stop.UniqueId, own);
                return;
            }
            if (!operationCurrent() || !storyWalkGuest.AcceptStopForScene(stop)) return;
            StopStoryWalkCopy(stop, operationCurrent);
        }

        /// <summary>
        /// Host: a placement of a tracked NPC (the bishop's stock placement) ends its story walk first, so no guest
        /// keeps walking under a lease the placement's position frames cannot end. The stop carries the placement point.
        /// </summary>
        internal void EndStoryWalkForPlacement(WorldGameObject npc, Vector2 point)
        {
            if (npc == null || !IsHost || !IsOnline || !IsSyncEnabled ||
                !NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding identity)) return;
            object operation = CaptureSyncSequenceOperation();
            Func<bool> operationCurrent = () => operation != null && IsHost &&
                IsSyncSequenceOperationCurrent(operation);
            if (!operationCurrent()) return;
            NpcStoryWalkHostTable.Walk walk;
            if (!storyWalkHost.TryGet(npc.unique_id, out walk) ||
                !storyWalkHost.MatchesTarget(npc.unique_id, npc.obj_id, npc.custom_tag)) return;
            if (storyWalkRunnerWalks.TryGetValue(npc.unique_id, out RunnerStoryWalk runner) &&
                NativeWgoIdResolver.IsCurrentTarget(runner.Identity, npc))
                RemoveRunnerStoryWalk(npc.unique_id, runner);
            storyWalkHost.End(npc.unique_id, walk.Origin, walk.SceneId);
            var stop = new NpcStoryWalkStop
            {
                Origin = walk.Origin,
                SceneId = walk.SceneId,
                UniqueId = npc.unique_id,
                ObjId = npc.obj_id ?? string.Empty,
                CustomTag = npc.custom_tag ?? string.Empty,
                X = point.x,
                Y = point.y,
                Active = npc.gameObject.activeSelf
            };
            if (!IsCurrentFlowOperation(ref identity, npc, operationCurrent)) return;
            StopStoryWalkCopy(stop, operationCurrent);
            if (!IsCurrentFlowOperation(ref identity, npc, operationCurrent)) return;
            BroadcastStoryWalkStop(stop, LocalSteamId(), identity, npc, operation);
            if (operationCurrent() && NativeWgoIdResolver.IsCurrentTarget(identity, npc))
                CoopMod.Logger.LogInfo($"{LogPrefix} Placement ended story walk: obj_id={stop.ObjId}, scene={stop.SceneId}");
        }

        /// <summary>
        /// Runs the route on this machine's copy of the NPC: a host copy, or a guest walk under the lease. A GD tag
        /// walks the GD graph route; a position walks with its GoToMethod. Both set the speed after the GoTo call.
        /// </summary>
        private bool StartStoryWalkCopy(WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, GDPoint gdPoint,
            NpcStoryWalkStart start, bool guest, Func<bool> operationCurrent = null,
            bool storyLeasePrepared = false)
        {
            MovementComponent movement = npc?.components?.character;
            if (movement == null || !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            bool byTag = start.Kind == NpcStoryWalkDestinationKind.GdTag;
            if (byTag && (gdPoint == null || gdPoint.gameObject == null)) return false;
            long uid = npc.unique_id;
            if (!storyLeasePrepared &&
                !ReleaseStoryWalkLease(uid, npc, ref binding, stopMovement: true,
                    operationCurrent: operationCurrent)) return false;
            if (!ReleaseScheduleLease(uid, npc, ref binding, operationCurrent)) return false;
            if (guest && !storyWalkGuest.IsCurrentScene(uid, start.Origin, start.SceneId)) return false;
            ChunkedGameObject chunk = npc.GetComponent<ChunkedGameObject>();
            bool lockChunk = guest && chunk != null && !chunk.always_active;
            object walkOwner = guest ? storyWalkChunks.Register(uid, npc, lockChunk ? chunk : null) : null;
            if (guest && walkOwner == null) return false;
            if (lockChunk) chunk.active_now_because_of_movement = true;
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent))
            {
                if (guest) RetireStoryGuestWalk(uid, start.Origin, start.SceneId, walkOwner, npc, clearChunk: true);
                return false;
            }
            GJCommons.VoidDelegate done = () =>
                EndStoryGuestWalk(uid, start.Origin, start.SceneId, walkOwner, npc);
            if (byTag)
            {
                movement.GoTo(gdPoint.gameObject, false, done,
                    null, false, MovementComponent.GoToMethod.GDGraph, string.Empty, null, false, gdPoint);
            }
            else
            {
                movement.GoTo(new Vector2(start.X, start.Y), false, done,
                    null, false, (MovementComponent.GoToMethod)start.Method, string.Empty, null, false, null);
            }
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent) ||
                (guest && (!storyWalkChunks.IsCurrent(uid, walkOwner, npc) ||
                    !storyWalkGuest.IsCurrentScene(uid, start.Origin, start.SceneId))))
            {
                if (guest) RetireStoryGuestWalk(uid, start.Origin, start.SceneId, walkOwner, npc, clearChunk: true);
                return false;
            }
            movement.SetSpeed(start.Speed);
            bool current = IsCurrentFlowOperation(ref binding, npc, operationCurrent);
            if (!current && guest)
                RetireStoryGuestWalk(uid, start.Origin, start.SceneId, walkOwner, npc, clearChunk: true);
            return current;
        }

        private void EndStoryGuestWalk(long uid, ulong origin, uint sceneId,
            object walkOwner, WorldGameObject npc)
        {
            RetireStoryGuestWalk(uid, origin, sceneId, walkOwner, npc, clearChunk: true);
        }

        private void RetireStoryGuestWalk(long uid, ulong origin, uint sceneId,
            object walkOwner, WorldGameObject npc, bool clearChunk)
        {
            if (!storyWalkChunks.TryRetire(uid, walkOwner, npc, out ChunkedGameObject chunk)) return;
            storyWalkGuest.EndScene(uid, origin, sceneId);
            if (clearChunk && chunk != null) chunk.active_now_because_of_movement = false;
        }

        /// <summary>Stops the copy of an interrupted walk and places the NPC at the stop point with its active flag.</summary>
        private void StopStoryWalkCopy(NpcStoryWalkStop stop, Func<bool> operationCurrent = null)
        {
            WorldGameObject npc = ResolveScheduleNpc(stop.UniqueId, stop.ObjId,
                stop.CustomTag, out NativeWgoIdResolver.Binding npcIdentity);
            if (npc == null || !IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
            if (!ReleaseStoryWalkLease(stop.UniqueId, npc, ref npcIdentity,
                    stopMovement: false, operationCurrent: operationCurrent)) return;
            if (!IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
            npc.components?.character?.StopMovement();
            SnapScheduleNpc(npc, ref npcIdentity, stop.X, stop.Y, stop.Active, operationCurrent);
        }

        /// <summary>A canonical placement ends a guest's story lease: the placement is final.</summary>
        private bool ReleaseStoryWalkLeaseForPlacement(WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, Func<bool> operationCurrent = null)
        {
            if (npc == null || !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            return ReleaseStoryWalkLease(npc.unique_id, npc, ref binding,
                stopMovement: true, operationCurrent: operationCurrent);
        }

        private bool ReleaseStoryWalkLease(long uid, WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, bool stopMovement,
            Func<bool> operationCurrent = null)
        {
            if (npc == null || uid != npc.unique_id ||
                !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            if (storyWalkChunks.IsOwnedByDifferentTarget(uid, npc))
            {
                storyWalkGuest.EndAny(uid);
                if (storyWalkChunks.TryRetireAny(uid, out _, out ChunkedGameObject retiredChunk) &&
                    retiredChunk != null &&
                    !ReferenceEquals(retiredChunk, npc.GetComponent<ChunkedGameObject>()))
                    retiredChunk.active_now_because_of_movement = false;
                return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
            }
            bool ended = storyWalkGuest.EndAny(uid);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            if (storyWalkChunks.TryRetireCurrent(uid, npc,
                    out _, out ChunkedGameObject chunk) && chunk != null)
                chunk.active_now_because_of_movement = false;
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            if (ended && stopMovement) npc?.components?.character?.StopMovement();
            return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
        }

        private RunnerStoryWalk GetRunnerStoryWalk(long uniqueId) =>
            storyWalkRunnerWalks.TryGetValue(uniqueId, out RunnerStoryWalk own) ? own : null;

        private bool RemoveRunnerStoryWalk(long uniqueId, RunnerStoryWalk expected)
        {
            if (expected == null || !storyWalkRunnerWalks.TryGetValue(uniqueId, out RunnerStoryWalk current) ||
                !ReferenceEquals(current, expected)) return false;
            storyWalkRunnerWalks.Remove(uniqueId);
            return true;
        }

        private bool IsCurrentRunnerStoryWalk(RunnerStoryWalk runner) =>
            runner != null &&
            NativeWgoIdResolver.IsCurrentTarget(runner.Identity, runner.Identity.Target) &&
            IsSyncSequenceOperationCurrent(runner.SequenceOperation);

        /// <summary>
        /// A peer left the lobby. Its walks end on the host and on every guest: the host forgets its entries, and a
        /// guest releases the lease of each NPC it walks for that peer. The NPC then finishes its native route.
        /// </summary>
        internal void ReleaseStoryWalksOfPeer(CSteamID peer)
        {
            if (peer == CSteamID.Nil) return;
            if (IsHost) storyWalkHost.ReleaseOrigin(peer.m_SteamID);
            foreach (long uid in storyWalkGuest.ReleaseOrigin(peer.m_SteamID))
            {
                if (storyWalkChunks.TryRetireAny(uid, out _, out ChunkedGameObject chunk) && chunk != null)
                    chunk.active_now_because_of_movement = false;
            }
        }

        /// <summary>True while a guest walks this NPC for a story walk: its position frames are not applied.</summary>
        internal bool IsStoryWalkLeased(WorldGameObject npc) =>
            npc != null && !IsHost && storyWalkGuest.IsLeased(npc.unique_id) &&
            storyWalkChunks.IsOwnedBy(npc.unique_id, npc);

        /// <summary>
        /// True when the runner holds this NPC's story walk right now: its stop already goes through the story walk stop lane
        /// (NoteStoryWalkInterrupted), so the scene lane does not send it again (Flow_StopAnyMovement).
        /// </summary>
        internal bool RunnerHoldsStoryWalk(WorldGameObject npc)
        {
            if (npc == null || !IsOnline || !IsSyncEnabled ||
                !storyWalkRunnerWalks.TryGetValue(npc.unique_id, out RunnerStoryWalk own))
                return false;
            if (ReferenceEquals(own.Identity.Target, npc) && IsCurrentRunnerStoryWalk(own))
                return true;
            if (!IsCurrentRunnerStoryWalk(own))
                RemoveRunnerStoryWalk(npc.unique_id, own);
            return false;
        }

        /// <summary>
        /// True when a walk lease is held on this NPC by any machine: a story walk the host admitted (of any origin), or a schedule walk
        /// in progress. The host reads it before it stops the NPC for a scene-lane stop (note DC, Flow_StopAnyMovement).
        /// </summary>
        internal bool HoldsWalkLease(long uniqueId)
        {
            if (storyWalkHost.TryGet(uniqueId, out _))
                return true;
            return scheduleHostTable.TryGet(uniqueId, out NpcScheduleHostTable.Entry entry) && entry.Walking;
        }

        private void SendStoryWalkStartToHost(NpcStoryWalkStart start,
            NativeWgoIdResolver.Binding identity, WorldGameObject npc, object capturedOperation = null)
        {
            if (!NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            object operation = capturedOperation ?? CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            byte[] payload = BuildStoryWalkFrame(SubStoryNpcWalkStart, sequence, w => NpcStoryWalkWireCodec.WriteStart(w, start));
            SteamP2PManager.Instance?.SendSpawnSyncToHost(payload,
                () => IsSyncSequenceOperationCurrent(operation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc));
        }

        private void SendStoryWalkStopToHost(NpcStoryWalkStop stop,
            NativeWgoIdResolver.Binding identity, WorldGameObject npc, object capturedOperation = null)
        {
            if (!NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            object operation = capturedOperation ?? CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            byte[] payload = BuildStoryWalkFrame(SubStoryNpcWalkStop, sequence, w => NpcStoryWalkWireCodec.WriteStop(w, stop));
            SteamP2PManager.Instance?.SendSpawnSyncToHost(payload,
                () => IsSyncSequenceOperationCurrent(operation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc));
        }

        /// <summary>Sends a route start to every guest except its runner (decision 84; presentation stays scoped).</summary>
        private void BroadcastStoryWalkStart(NpcStoryWalkStart start, ulong runner,
            NativeWgoIdResolver.Binding identity, WorldGameObject npc,
            object capturedOperation = null, Func<bool> requesterCurrent = null)
        {
            if ((requesterCurrent != null && !requesterCurrent()) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            object operation = capturedOperation ?? CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence) ||
                (requesterCurrent != null && !requesterCurrent()) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            byte[] payload = BuildStoryWalkFrame(SubStoryNpcWalkRelayStart, sequence, w => NpcStoryWalkWireCodec.WriteStart(w, start));
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => (requesterCurrent == null || requesterCurrent()) &&
                    IsSyncSequenceOperationCurrent(operation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc),
                new CSteamID(runner));
        }

        private void BroadcastStoryWalkStop(NpcStoryWalkStop stop, ulong runner,
            NativeWgoIdResolver.Binding identity, WorldGameObject npc,
            object capturedOperation = null, Func<bool> requesterCurrent = null)
        {
            if ((requesterCurrent != null && !requesterCurrent()) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            object operation = capturedOperation ?? CaptureSyncSequenceOperation();
            if (operation == null || !TryReserveNextSequence(operation, out uint sequence) ||
                (requesterCurrent != null && !requesterCurrent()) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            byte[] payload = BuildStoryWalkFrame(SubStoryNpcWalkRelayStop, sequence, w => NpcStoryWalkWireCodec.WriteStop(w, stop));
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => (requesterCurrent == null || requesterCurrent()) &&
                    IsSyncSequenceOperationCurrent(operation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc),
                new CSteamID(runner));
        }

        private byte[] BuildStoryWalkFrame(byte subType, uint sequence, Action<BinaryWriter> writeBody)
        {
            using (var stream = new MemoryStream(192))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writeBody(writer);
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
