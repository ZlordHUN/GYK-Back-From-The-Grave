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
    /// Day-schedule NPC walks (decisions 84 and 85, slice d-npc1). The host's native timers start the
    /// walks; this partial publishes each walk's start and arrival, and sends the table baseline. A
    /// guest runs the same native walk. The decisions are in NpcScheduleWalks.cs; this file holds only
    /// the game and transport calls.
    /// </summary>
    public partial class SpawnSync
    {
        private const byte SubScheduleNpc = 20;

        /// <summary>One schedule timer firing on the host, with the walk it may start.</summary>
        private sealed class ScheduleEventContext
        {
            public long UniqueId;
            public NativeWgoIdResolver.Binding Identity;
            public object SequenceOperation;
            public string EventId;
            public bool HasWalk;
            public string Destination;
            public string FinishEvent;
        }

        private readonly NpcScheduleHostTable scheduleHostTable = new NpcScheduleHostTable();
        private readonly NpcScheduleGuestRecords scheduleGuestRecords = new NpcScheduleGuestRecords();
        private readonly HashSet<string> scheduleTags = new HashSet<string>(StringComparer.Ordinal);
        private readonly NpcScheduleEventContextStack<ScheduleEventContext> scheduleContexts =
            new NpcScheduleEventContextStack<ScheduleEventContext>();
        private readonly NpcWalkChunkOwnership scheduleWalkChunks = new NpcWalkChunkOwnership();
        private uint scheduleWalkCounter;
        private float scheduleBaselineSentAt = float.NegativeInfinity;
        private float scheduleEarlyEndCheckedAt = float.NegativeInfinity;
        private bool scheduleTableFullLogged;
        private readonly NpcScheduleMissedCaptureLog scheduleMissedCaptures = new NpcScheduleMissedCaptureLog();

        /// <summary>Builds the host's table at session start and clears the guest's records.</summary>
        private void ResetScheduleWalks()
        {
            List<ChunkedGameObject> ownedChunks = scheduleWalkChunks.DrainOwnedChunks();
            foreach (ChunkedGameObject chunk in ownedChunks)
                chunk.active_now_because_of_movement = false;
            scheduleHostTable.Clear();
            scheduleGuestRecords.Clear();
            scheduleContexts.Clear();
            scheduleWalkCounter = 0U;
            scheduleBaselineSentAt = float.NegativeInfinity;
            scheduleEarlyEndCheckedAt = float.NegativeInfinity;
            scheduleTableFullLogged = false;
            scheduleMissedCaptures.Clear();
            if (!IsHost || !IsOnline) return;
            RebuildScheduleTags();
            TrackScheduleNpcsInWorld();
        }

        /// <summary>Tags of the NPCs the day schedule fires at, from the balance rows' executable events.</summary>
        private void RebuildScheduleTags()
        {
            scheduleTags.Clear();
            List<LogicDefinition> rows = GameBalance.me?.logics_data;
            if (rows == null) return;
            foreach (LogicDefinition row in rows)
            {
                if (row?.execute_events == null) continue;
                foreach (LogicDefinition.ExecutableEvent ev in row.execute_events)
                {
                    if (NpcScheduleWalkRules.IsScheduleEvent(ev.event_name) &&
                        !string.IsNullOrEmpty(ev.custom_tag))
                        scheduleTags.Add(ev.custom_tag);
                }
            }
        }

        private void TrackScheduleNpcsInWorld()
        {
            foreach (string tag in scheduleTags)
            {
                List<WorldGameObject> found = WorldMap.GetWorldGameObjectsByCustomTag(tag, false);
                if (found == null) continue;
                foreach (WorldGameObject npc in found) TrackScheduleNpc(npc);
            }
        }

        /// <summary>Adds an NPC on a schedule tag to the host table. Bishop stays under his own repair.</summary>
        private bool TrackScheduleNpc(WorldGameObject npc)
        {
            if (npc == null || !scheduleTags.Contains(npc.custom_tag) ||
                string.Equals(npc.obj_id, "npc_bishop", StringComparison.Ordinal) ||
                npc.obj_def == null || !npc.obj_def.IsNPC() ||
                !NativeWgoIdResolver.TryBindCurrentTarget(npc, out _))
                return false;
            NpcScheduleHostTable.TrackResult result =
                scheduleHostTable.Track(npc.unique_id, npc.obj_id, npc.custom_tag);
            if (result == NpcScheduleHostTable.TrackResult.Full && !scheduleTableFullLogged)
            {
                scheduleTableFullLogged = true;
                CoopMod.Logger.LogWarning($"{LogPrefix} Schedule NPC table is full ({NpcScheduleWalkRules.MaxTrackedNpcs}); " +
                    $"walks of obj_id={npc.obj_id} are not shared");
            }
            return result == NpcScheduleHostTable.TrackResult.Tracked ||
                   result == NpcScheduleHostTable.TrackResult.AlreadyTracked;
        }

        /// <summary>Flow_GoTo runs inside a schedule timer. The FireEvent prefix marks that window for the host.</summary>
        internal object BeginScheduleEvent(WorldGameObject npc, string eventId, float delay)
        {
            if (!IsHost || !IsOnline || !IsSyncEnabled || npc == null ||
                !NpcScheduleWalkRules.IsImmediateDelay(delay) ||
                !NpcScheduleWalkRules.IsScheduleEvent(eventId) || !TrackScheduleNpc(npc) ||
                !NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding identity))
                return null;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !IsSyncSequenceOperationCurrent(sequenceOperation))
                return null;
            var context = new ScheduleEventContext
            {
                UniqueId = npc.unique_id,
                Identity = identity,
                SequenceOperation = sequenceOperation,
                EventId = eventId
            };
            scheduleContexts.Push(context);
            return context;
        }

        /// <summary>
        /// The native walk a schedule timer started. Only the first walk of the window counts. A host walk
        /// by a tracked NPC outside its window is logged once per NPC and not shared.
        /// </summary>
        internal void RecordScheduleGoTo(MovementComponent movement, GDPoint target, string finishEvent)
        {
            if (movement == null || movement.wgo == null || !IsHost || !IsOnline || !IsSyncEnabled) return;
            if (movement.movement_state != MovementComponent.MovementState.GoTo) return;
            long uid = movement.wgo.unique_id;
            ScheduleEventContext top = scheduleContexts.Top;
            if (top == null || top.UniqueId != uid ||
                !IsSyncSequenceOperationCurrent(top.SequenceOperation) ||
                !NativeWgoIdResolver.IsCurrentTarget(top.Identity, movement.wgo))
            {
                NpcScheduleHostTable.Entry tracked;
                if (scheduleHostTable.TryGet(uid, out tracked) && scheduleMissedCaptures.TryMark(uid))
                    CoopMod.Logger.LogWarning($"{LogPrefix} obj_id={movement.wgo.obj_id} walked outside a schedule timer window; this walk is not shared");
                return;
            }
            if (top.HasWalk || target == null || string.IsNullOrEmpty(target.gd_tag)) return;
            top.HasWalk = true;
            top.Destination = target.gd_tag;
            top.FinishEvent = finishEvent ?? string.Empty;
        }

        /// <summary>
        /// Runs after every FireEvent. Closes a schedule window (the walk starts here, after the graph
        /// set the speed), and publishes an arrival whose finish event has just run.
        /// </summary>
        internal void EndScheduleEvent(WorldGameObject npc, string eventId, object pushedContext)
        {
            ScheduleEventContext context = pushedContext as ScheduleEventContext;
            bool removedContext = context != null && scheduleContexts.RemoveExact(context);
            if (npc == null || !IsHost || !IsOnline || !IsSyncEnabled) return;
            object currentOperation = CaptureSyncSequenceOperation();
            if (currentOperation == null || !IsSyncSequenceOperationCurrent(currentOperation)) return;
            if (!NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding currentIdentity)) return;
            if (removedContext && context.HasWalk && context.UniqueId == npc.unique_id &&
                string.Equals(context.EventId, eventId, StringComparison.Ordinal) &&
                IsSyncSequenceOperationCurrent(context.SequenceOperation) &&
                NativeWgoIdResolver.IsCurrentTarget(context.Identity, npc) &&
                NativeWgoIdResolver.IsCurrentTarget(currentIdentity, npc))
            {
                StartScheduleWalkOnHost(npc, context.Destination, context.FinishEvent);
            }
            NpcScheduleHostTable.Entry entry;
            if (TryGetCurrentScheduleEntry(npc, out entry, out currentIdentity) &&
                IsSyncSequenceOperationCurrent(currentOperation) && entry.ArrivalPending &&
                !string.IsNullOrEmpty(entry.FinishEvent) &&
                string.Equals(entry.FinishEvent, eventId, StringComparison.Ordinal) &&
                scheduleHostTable.TakeArrival(npc.unique_id))
            {
                PublishScheduleArrival(npc, entry.Destination);
            }
        }

        /// <summary>
        /// Harmony does not run a postfix when Flow's FireEvent throws. The finalizer uses this exact-token
        /// removal so a failed outer event cannot remain above a later schedule walk or remove a nested owner.
        /// </summary>
        internal void CancelScheduleEvent(object pushedContext)
        {
            ScheduleEventContext context = pushedContext as ScheduleEventContext;
            if (context != null) scheduleContexts.RemoveExact(context);
        }

        private void StartScheduleWalkOnHost(WorldGameObject npc, string destination, string finishEvent)
        {
            if (!TryGetCurrentScheduleEntry(npc, out NpcScheduleHostTable.Entry entry,
                    out NativeWgoIdResolver.Binding identity)) return;
            float speed = npc.data == null ? 0f : npc.data.GetParam("speed", 0f);
            if (!EnsureCurrentFlowTarget(ref identity, npc)) return;
            uint walkSequence = NextScheduleWalkSequence();
            if (!scheduleHostTable.BeginWalk(npc.unique_id, destination, walkSequence, speed, finishEvent))
                return;
            if (!EnsureCurrentFlowTarget(ref identity, npc)) return;
            SendScheduleEntry(npc, walking: true, destination, speed, walkSequence);
        }

        private uint NextScheduleWalkSequence()
        {
            scheduleWalkCounter = scheduleWalkCounter == uint.MaxValue ? 1U : scheduleWalkCounter + 1U;
            return scheduleWalkCounter;
        }

        /// <summary>Host hook from the arrival postfix. The walk ends; the placement waits for its finish event.</summary>
        internal void ObserveScheduleArrival(WorldGameObject npc, GDPoint gdPoint)
        {
            if (npc == null || gdPoint == null || !IsHost || !IsOnline || !IsSyncEnabled) return;
            NpcScheduleHostTable.Entry entry;
            if (!TryGetCurrentScheduleEntry(npc, out entry,
                    out NativeWgoIdResolver.Binding identity) || !entry.CanArrive) return;
            if (!scheduleHostTable.EndWalk(npc.unique_id, gdPoint.gd_tag, Time.realtimeSinceStartup)) return;
            if (!EnsureCurrentFlowTarget(ref identity, npc)) return;
            if (string.IsNullOrEmpty(entry.FinishEvent) && scheduleHostTable.TakeArrival(npc.unique_id))
                PublishScheduleArrival(npc, gdPoint.gd_tag);
        }

        /// <summary>Publishes an arrival through the existing canonical Flow placement lane, as a completed route.</summary>
        private void PublishScheduleArrival(WorldGameObject npc, string destination)
        {
            if (!NpcScheduleWalkRules.CanSend(IsOnline, IsSyncEnabled, IsHost,
                    OnlineCoopManager.Instance?.RemotePlayerCount ?? 0))
                return;
            if (!TryGetCurrentScheduleEntry(npc, out _,
                    out NativeWgoIdResolver.Binding identity)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !EnsureCurrentFlowTarget(ref identity, npc) ||
                !TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                !EnsureCurrentFlowTarget(ref identity, npc) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
                return;
            byte[] payload = SerializeFlowPlacement(
                SubCanonicalFlowPlacement,
                sequence,
                npc,
                destination,
                npc.gameObject.activeSelf,
                routeCompleted: true);
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc));
        }

        /// <summary>Sends one schedule NPC's entry to the members.</summary>
        private void SendScheduleEntry(WorldGameObject npc, bool walking, string destination, float speed, uint walkSequence)
        {
            if (!NpcScheduleWalkRules.CanSend(IsOnline, IsSyncEnabled, IsHost,
                    OnlineCoopManager.Instance?.RemotePlayerCount ?? 0))
                return;
            if (!TryGetCurrentScheduleEntry(npc, out NpcScheduleHostTable.Entry tracked,
                    out NativeWgoIdResolver.Binding identity)) return;
            var entry = new NpcScheduleEntry
            {
                UniqueId = tracked.UniqueId,
                ObjId = tracked.ObjId,
                CustomTag = tracked.CustomTag,
                Active = npc.gameObject.activeSelf,
                X = npc.pos.x,
                Y = npc.pos.y,
                Walking = walking,
                Destination = walking ? destination : string.Empty,
                WalkSequence = walking ? walkSequence : 0U,
                Speed = walking ? speed : 0f
            };
            if (EnsureCurrentFlowTarget(ref identity, npc))
                BroadcastScheduleEntry(entry, identity, npc);
        }

        /// <summary>
        /// Ends each host walk that stopped without arriving (a failed path, a stuck NPC, a stop, another
        /// movement taking over) and tells the members at once, so every guest stands where the NPC stands on
        /// the host. The table follows the NPC even with no member present. An NPC that does not resolve, or
        /// resolves to another object, changes nothing. An NPC the mod's own path recovery is finishing is left
        /// alone: the recovery parks it out of the walking state and then runs the native arrival. The ended
        /// walk keeps its destination, so a later arrival there still publishes its placement.
        /// </summary>
        private void EndScheduleWalksThatStoppedEarly()
        {
            foreach (NpcScheduleHostTable.Entry entry in scheduleHostTable.WalkingSnapshot())
            {
                WorldGameObject npc = ResolveScheduleNpc(entry.UniqueId, entry.ObjId,
                    entry.CustomTag, out NativeWgoIdResolver.Binding identity);
                MovementComponent movement = npc?.components?.character;
                bool resolved = movement != null && EnsureCurrentFlowTarget(ref identity, npc);
                bool inGoTo = movement != null &&
                    movement.movement_state == MovementComponent.MovementState.GoTo;
                bool takenOver = IsRouteTakenOver(npc);
                if (npc != null && !EnsureCurrentFlowTarget(ref identity, npc)) continue;
                if (!NpcScheduleWalkRules.WalkEndedEarly(entry.Walking, resolved, inGoTo, takenOver))
                    continue;
                string destination = entry.Destination;
                if (!scheduleHostTable.TryEndWalkEarly(entry.UniqueId)) continue;
                SendScheduleEntry(npc, walking: false, string.Empty, 0f, 0U);
                if (NativeWgoIdResolver.IsCurrentTarget(identity, npc))
                    CoopMod.Logger.LogInfo($"{LogPrefix} Schedule walk ended early: obj_id={entry.ObjId}, " +
                        $"destination={destination}");
            }
        }

        /// <summary>
        /// True while the mod's own path-failure recovery (MovementPathFailureDiagnostic) finishes this NPC's
        /// route: it sets the movement state to none, keeps the walk's callbacks, and runs the native completion
        /// when it is done.
        /// </summary>
        private static bool IsRouteTakenOver(WorldGameObject npc)
        {
            if (npc == null) return false;
            Patches.CutsceneNpcPathRecovery cutscene = npc.GetComponent<Patches.CutsceneNpcPathRecovery>();
            if (cutscene != null && cutscene.IsActive) return true;
            Patches.DonkeyExitRecovery donkey = npc.GetComponent<Patches.DonkeyExitRecovery>();
            return donkey != null && donkey.IsActive;
        }

        /// <summary>
        /// Ends early host walks, then sends the table to the members, one entry per tracked NPC, and publishes
        /// overdue arrivals.
        /// </summary>
        private void TickScheduleWalks(float now)
        {
            if (!IsSyncEnabled || !IsOnline || !IsHost) return;
            if (NpcScheduleWalkRules.EarlyEndCheckDue(now, scheduleEarlyEndCheckedAt))
            {
                scheduleEarlyEndCheckedAt = now;
                EndScheduleWalksThatStoppedEarly();
            }
            foreach (NpcScheduleHostTable.Entry entry in scheduleHostTable.PendingArrivalsOverdue(now))
            {
                WorldGameObject npc = ResolveScheduleNpc(entry.UniqueId, entry.ObjId,
                    entry.CustomTag, out NativeWgoIdResolver.Binding identity);
                if (npc != null && EnsureCurrentFlowTarget(ref identity, npc) &&
                    scheduleHostTable.TakeArrival(entry.UniqueId) &&
                    EnsureCurrentFlowTarget(ref identity, npc))
                    PublishScheduleArrival(npc, entry.Destination);
            }
            if (!NpcScheduleWalkRules.CanSend(IsOnline, IsSyncEnabled, IsHost,
                    OnlineCoopManager.Instance?.RemotePlayerCount ?? 0) ||
                !NpcScheduleWalkRules.BaselineDue(now, scheduleBaselineSentAt, scheduleHostTable.Count))
                return;
            scheduleBaselineSentAt = now;
            foreach (NpcScheduleHostTable.Entry entry in scheduleHostTable.BaselineSnapshot())
            {
                WorldGameObject npc = ResolveScheduleNpc(entry.UniqueId, entry.ObjId,
                    entry.CustomTag, out NativeWgoIdResolver.Binding identity);
                if (npc == null || !EnsureCurrentFlowTarget(ref identity, npc)) continue;
                bool walking = entry.Walking && npc.components?.character != null &&
                    npc.components.character.movement_state == MovementComponent.MovementState.GoTo;
                SendScheduleEntry(npc, walking, entry.Destination, entry.Speed, entry.WalkSequence);
            }
        }

        private void BroadcastScheduleEntry(NpcScheduleEntry entry,
            NativeWgoIdResolver.Binding identity, WorldGameObject npc)
        {
            if (!NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (sequenceOperation == null || !TryReserveNextSequence(sequenceOperation, out uint sequence) ||
                !NativeWgoIdResolver.IsCurrentTarget(identity, npc) ||
                !IsSyncSequenceOperationCurrent(sequenceOperation))
                return;
            byte[] payload;
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubScheduleNpc);
                writer.Write(sequence);
                NpcScheduleWireCodec.WriteEntry(writer, entry);
                writer.Flush();
                payload = stream.ToArray();
            }
            SteamP2PManager.Instance?.BroadcastSpawnSync(payload,
                () => IsSyncSequenceOperationCurrent(sequenceOperation) &&
                    NativeWgoIdResolver.IsCurrentTarget(identity, npc));
        }

        /// <summary>Member: a host entry (a walk start or a table row). Sender, session and sequence are checked first.</summary>
        private void HandleScheduleNpc(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            NpcScheduleEntry entry;
            if (!NpcScheduleWireCodec.TryReadEntry(reader, out entry))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused malformed schedule entry from {senderID}");
                return;
            }
            object sequenceOperation = CaptureSyncSequenceOperation();
            Func<string> admitted = CaptureSenderSessionGuard(senderID, true, sequenceOperation);
            Func<bool> operationCurrent = () => sequenceOperation != null && admitted() == null;
            if (!operationCurrent()) return;
            WorldGameObject npc = ResolveScheduleNpc(entry.UniqueId, entry.ObjId,
                entry.CustomTag, out NativeWgoIdResolver.Binding npcIdentity);
            GDPoint gdPoint = npc == null || !entry.Walking ? null :
                WorldMap.GetGDPointByGDTag(entry.Destination, false, true);
            bool resolved = npc != null &&
                EnsureCurrentFlowTarget(ref npcIdentity, npc) &&
                (!entry.Walking || gdPoint != null);
            NpcScheduleGuestAction action = scheduleGuestRecords.DecideEntry(entry, resolved);
            if (action == NpcScheduleGuestAction.RefuseFull)
                CoopMod.Logger.LogInfo($"{LogPrefix} Schedule NPC not tracked (table full): obj_id={entry.ObjId}");
            if (!operationCurrent()) return;
            ApplyScheduleGuestAction(action, npc, gdPoint, entry, ref npcIdentity, operationCurrent);
        }

        private void ApplyScheduleGuestAction(NpcScheduleGuestAction action, WorldGameObject npc, GDPoint gdPoint,
            NpcScheduleEntry entry, ref NativeWgoIdResolver.Binding npcIdentity,
            Func<bool> operationCurrent)
        {
            if (action == NpcScheduleGuestAction.Ignore || action == NpcScheduleGuestAction.RefuseFull) return;
            if (npc == null || !IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
            if (action == NpcScheduleGuestAction.StopWalk)
            {
                ApplyScheduleStop(npc, entry, ref npcIdentity, operationCurrent);
                return;
            }
            if (action == NpcScheduleGuestAction.SnapOnly || action == NpcScheduleGuestAction.SnapAndWalk)
                SnapScheduleNpc(npc, ref npcIdentity, entry.X, entry.Y, entry.Active, operationCurrent);
            if (action == NpcScheduleGuestAction.SnapAndWalk || action == NpcScheduleGuestAction.WalkOnly)
                StartGuestScheduleWalk(npc, ref npcIdentity, gdPoint, entry.Speed,
                    entry.WalkSequence, operationCurrent);
        }

        /// <summary>
        /// The host's walk ended early and this guest holds a lease for the NPC. The row names no walk, so the guest
        /// acts on its movement only when the NPC still runs the leased walk (GoTo) and no local scene owns it:
        /// then it ends the walk (lease, chunk lock, native route) and stands where the host stands. A lease the
        /// NPC no longer backs (its own curve move, follow or stop took the callback) is only dropped, and a
        /// mirrored scene's NPC is left alone.
        /// </summary>
        private void ApplyScheduleStop(WorldGameObject npc, NpcScheduleEntry entry,
            ref NativeWgoIdResolver.Binding npcIdentity, Func<bool> operationCurrent)
        {
            if (npc == null) return;
            MovementComponent movement = npc.components?.character;
            bool inGoTo = movement != null && movement.movement_state == MovementComponent.MovementState.GoTo;
            bool localOwns = GameLoadSync.Instance?.IsInIntroPhase == true ||
                Patches.CutsceneSyncPatches.HasActiveMirroredLocalCutscene() ||
                Patches.NpcInteractionSyncPatches.HasActiveMirroredLocalInteraction();
            if (!IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
            switch (NpcScheduleWalkRules.DecideStop(inGoTo, localOwns))
            {
                case NpcScheduleStopOutcome.StopAndPlace:
                    if (!IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
                    if (!ReleaseScheduleLease(npc.unique_id, npc, ref npcIdentity, operationCurrent)) return;
                    SnapScheduleNpc(npc, ref npcIdentity, entry.X, entry.Y, entry.Active, operationCurrent);
                    break;
                case NpcScheduleStopOutcome.DropStaleLease:
                    // The chunk flag is left as whatever moves the NPC now has set it.
                    if (!IsCurrentFlowOperation(ref npcIdentity, npc, operationCurrent)) return;
                    scheduleGuestRecords.TryEndAnyLease(npc.unique_id);
                    RetireCurrentScheduleChunkOwner(npc.unique_id, npc, clearChunk: false);
                    break;
            }
        }

        private static WorldGameObject ResolveScheduleNpc(long uniqueId, string objId,
            string customTag, out NativeWgoIdResolver.Binding binding)
        {
            WorldGameObject npc = ResolveFlowPlacementWgo(uniqueId, objId,
                customTag, out binding);
            return npc != null && npc.obj_def != null && npc.obj_def.IsNPC() &&
                   string.Equals(npc.obj_id, objId, StringComparison.Ordinal) && !npc.is_removed &&
                   !npc.is_player
                ? npc : null;
        }

        private bool TryGetCurrentScheduleEntry(WorldGameObject npc,
            out NpcScheduleHostTable.Entry entry,
            out NativeWgoIdResolver.Binding binding)
        {
            entry = null;
            binding = default(NativeWgoIdResolver.Binding);
            if (npc == null ||
                !scheduleHostTable.TryGet(npc.unique_id, out entry) ||
                entry == null)
                return false;

            WorldGameObject resolved = ResolveScheduleNpc(
                entry.UniqueId, entry.ObjId, entry.CustomTag, out binding);
            return ReferenceEquals(resolved, npc) &&
                EnsureCurrentFlowTarget(ref binding, npc);
        }

        /// <summary>Places a guest's NPC at the host's position without a walk (a first sighting).</summary>
        private static void SnapScheduleNpc(WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, float x, float y, bool active,
            Func<bool> operationCurrent = null)
        {
            if (npc == null || !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return;
            bool wasApplying = IsApplyingCanonicalFlowPlacement;
            IsApplyingCanonicalFlowPlacement = true;
            try
            {
                Vector3 position = npc.transform.position;
                position.x = x;
                position.y = y;
                npc.transform.position = position;
                if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return;
                npc.RefreshPositionCache();
                if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return;
                npc.gameObject.SetActive(active);
                if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return;
                npc.GetComponent<ChunkedGameObject>()?.RecalculateChunk();
            }
            finally
            {
                IsApplyingCanonicalFlowPlacement = wasApplying;
            }
        }

        /// <summary>
        /// Starts the native walk a guest runs for a host walk: the GD graph route of Flow_GoTo, with no
        /// finish event (the host publishes the arrival) and the chunk lock Flow_GoTo sets.
        /// </summary>
        private void StartGuestScheduleWalk(WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, GDPoint gdPoint, float speed,
            uint walkSequence, Func<bool> operationCurrent = null)
        {
            MovementComponent movement = npc?.components?.character;
            if (movement == null || gdPoint == null || gdPoint.gameObject == null ||
                !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return;
            long uid = npc.unique_id;
            if (!ReleaseScheduleLease(uid, npc, ref binding, operationCurrent)) return;
            ChunkedGameObject chunk = npc.GetComponent<ChunkedGameObject>();
            bool lockChunk = chunk != null && !chunk.always_active;
            object walkOwner = scheduleWalkChunks.Register(uid, npc, lockChunk ? chunk : null);
            if (walkOwner == null) return;
            if (lockChunk) chunk.active_now_because_of_movement = true;
            // The lease is recorded after the native call: the GoTo prefix would otherwise
            // read this walk's own lease as a guest route and yield it.
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent))
            {
                RetireScheduleGuestWalk(uid, walkSequence, walkOwner, npc, clearChunk: true);
                return;
            }
            NativeWgoIdResolver.Binding leaseIdentity = binding;
            movement.GoTo(gdPoint.gameObject, false,
                () => EndGuestScheduleWalk(uid, walkSequence, walkOwner, leaseIdentity, npc),
                null, false, MovementComponent.GoToMethod.GDGraph, string.Empty, null, false, gdPoint);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent) ||
                !scheduleWalkChunks.IsCurrent(uid, walkOwner, npc) ||
                !scheduleGuestRecords.IsCurrentWalkSequence(uid, walkSequence))
            {
                RetireScheduleGuestWalk(uid, walkSequence, walkOwner, npc, clearChunk: true);
                return;
            }
            scheduleGuestRecords.BeginLease(uid, gdPoint.gd_tag, walkSequence);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent) ||
                !scheduleGuestRecords.HasLease(uid))
            {
                RetireScheduleGuestWalk(uid, walkSequence, walkOwner, npc, clearChunk: true);
                return;
            }
            movement.SetSpeed(speed);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent))
                RetireScheduleGuestWalk(uid, walkSequence, walkOwner, npc, clearChunk: true);
        }

        private void EndGuestScheduleWalk(long uid, uint walkSequence,
            object walkOwner, NativeWgoIdResolver.Binding identity, WorldGameObject npc)
        {
            if (!scheduleWalkChunks.IsCurrent(uid, walkOwner, npc)) return;
            if (!scheduleGuestRecords.TryEndLease(uid, walkSequence) &&
                scheduleGuestRecords.HasLease(uid)) return;
            RetireScheduleGuestWalk(uid, walkSequence, walkOwner, npc, clearChunk: true);
        }

        private void RetireScheduleGuestWalk(long uid, uint walkSequence, object walkOwner,
            WorldGameObject npc, bool clearChunk)
        {
            if (!scheduleWalkChunks.TryRetire(uid, walkOwner, npc, out ChunkedGameObject chunk)) return;
            scheduleGuestRecords.TryEndLease(uid, walkSequence);
            if (clearChunk && chunk != null) chunk.active_now_because_of_movement = false;
        }

        private void RetireCurrentScheduleChunkOwner(long uid, WorldGameObject npc, bool clearChunk)
        {
            ChunkedGameObject chunk;
            bool retired = scheduleWalkChunks.TryRetireCurrent(uid, npc, out _, out chunk);
            bool staleOwner = false;
            if (!retired && scheduleWalkChunks.IsOwnedByDifferentTarget(uid, npc))
            {
                retired = scheduleWalkChunks.TryRetireAny(uid, out _, out chunk);
                staleOwner = retired;
            }
            bool belongsToOtherNativeTarget = staleOwner &&
                !ReferenceEquals(chunk, npc?.GetComponent<ChunkedGameObject>());
            if (retired && chunk != null && (clearChunk || belongsToOtherNativeTarget))
                chunk.active_now_because_of_movement = false;
        }

        /// <summary>
        /// Releases a guest's lease when the guest's own route starts a walk for the NPC (a native GoTo
        /// replaces the walk). The chunk lock is left as the new route set it.
        /// </summary>
        internal void YieldScheduleGuestWalkToNativeGoTo(WorldGameObject npc)
        {
            if (npc == null || IsHost || !scheduleGuestRecords.HasLease(npc.unique_id) ||
                !NativeWgoIdResolver.TryBindCurrentTarget(npc,
                    out NativeWgoIdResolver.Binding identity)) return;
            if (scheduleWalkChunks.IsOwnedByDifferentTarget(npc.unique_id, npc))
            {
                scheduleGuestRecords.TryEndAnyLease(npc.unique_id);
                RetireCurrentScheduleChunkOwner(npc.unique_id, npc, clearChunk: true);
                return;
            }
            if (!scheduleWalkChunks.TryRetireCurrent(npc.unique_id, npc, out _, out _)) return;
            scheduleGuestRecords.TryEndAnyLease(npc.unique_id);
            if (!NativeWgoIdResolver.IsCurrentTarget(identity, npc)) return;
        }

        /// <summary>
        /// Before a host's canonical placement moves a guest's NPC, the guest's own walk for it stops,
        /// so the placement is final.
        /// </summary>
        private bool ReleaseScheduleLeaseForPlacement(WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, Func<bool> operationCurrent = null)
        {
            if (npc == null || !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            if (scheduleWalkChunks.IsOwnedByDifferentTarget(npc.unique_id, npc))
            {
                scheduleGuestRecords.TryEndAnyLease(npc.unique_id);
                RetireCurrentScheduleChunkOwner(npc.unique_id, npc, clearChunk: true);
                return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
            }
            if (!scheduleGuestRecords.TryEndAnyLease(npc.unique_id)) return true;
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            RetireCurrentScheduleChunkOwner(npc.unique_id, npc, clearChunk: true);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            npc.components?.character?.StopMovement();
            return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
        }

        private bool ReleaseScheduleLease(long uid, WorldGameObject npc,
            ref NativeWgoIdResolver.Binding binding, Func<bool> operationCurrent = null)
        {
            if (npc == null || uid != npc.unique_id ||
                !IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            if (scheduleWalkChunks.IsOwnedByDifferentTarget(uid, npc))
            {
                scheduleGuestRecords.TryEndAnyLease(uid);
                RetireCurrentScheduleChunkOwner(uid, npc, clearChunk: true);
                return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
            }
            if (!scheduleGuestRecords.TryEndAnyLease(uid)) return true;
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            RetireCurrentScheduleChunkOwner(uid, npc, clearChunk: true);
            if (!IsCurrentFlowOperation(ref binding, npc, operationCurrent)) return false;
            npc?.components?.character?.StopMovement();
            return IsCurrentFlowOperation(ref binding, npc, operationCurrent);
        }
    }
}
