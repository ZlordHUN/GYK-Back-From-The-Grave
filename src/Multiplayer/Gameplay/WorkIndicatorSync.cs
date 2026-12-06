using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Mirrors the progress indicator owned by a player who is actively working.
    ///
    /// Graveyard Keeper stores work progress on the target WGO, but renders its
    /// HintPos.AbovePlayer bubble against MainGame.me.player. A remote ghost also
    /// has interaction updates disabled, so vanilla never creates an independently
    /// anchored indicator for it. This component sends explicit ownership/lifecycle
    /// and renders a separate bubble linked to the remote player's bubble transform.
    /// </summary>
    public sealed partial class WorkIndicatorSync : SyncBehaviour
    {
        public static WorkIndicatorSync Instance => GetInstance<WorkIndicatorSync>();

        private const byte PayloadVersion = RemoteWorkIndicatorFrameCodec.CurrentVersion;
        private const byte LegacyPayloadVersion = RemoteWorkIndicatorFrameCodec.LegacyVersion;
        private const float KeepAliveSeconds = 0.1f;
        private const float RemoteTimeoutSeconds = 3f;
        private const int MaxRemoteIndicatorRecords = WorldEntryLoadAttempt.MaxRosterCount - 1;
        private const int MaxPayloadBytes = RemoteWorkIndicatorFrameCodec.MaxPayloadBytes;

        internal enum IndicatorKind : byte
        {
            None = 0,
            HpProgress = 1,
            CraftingProgress = 2
        }

        private sealed class IndicatorState
        {
            public uint Sequence;
            public ulong ActorSteamId;
            public bool Active;
            public long TargetUniqueId;
            public string TargetObjId = string.Empty;
            public string TargetCustomTag = string.Empty;
            public Vector3 TargetPosition;
            public IndicatorKind Kind;
            public float Progress;
            public string WorkId = string.Empty;
            public bool Resumable;
        }

        private sealed class SharedProgressState
        {
            public IndicatorKind Kind;
            public string ObjId = string.Empty;
            public string WorkId = string.Empty;
            public float Progress;
        }

        private IndicatorState localState;
        private WorldGameObject localTarget;
        private CraftComponent localCraftTarget;
        private PeerSessionRecordTable<RemoteIndicatorView> remoteViews;
        private RemoteIndicatorTicketRecords remoteIndicatorTickets;
        // The one progress truth for shared work, kept by the ledger. The
        // object id a record was made for lives beside it, because the ledger
        // keys only on station, kind and work id.
        private readonly SharedWorkProgressLedger sharedProgress = new SharedWorkProgressLedger();
        private readonly Dictionary<long, string> sharedProgressObjIds = new Dictionary<long, string>();
        private float nextKeepAliveAt;

        private PeerSessionRecordTable<RemoteIndicatorView> RemoteViews =>
            remoteViews ?? (remoteViews = new PeerSessionRecordTable<RemoteIndicatorView>(
                MaxRemoteIndicatorRecords,
                ReleaseRemoteIndicatorRecord));

        // The acceptance tickets, as a hub store of their own: a departure releases the
        // ticket of the admission it ended, including one whose view never installed.
        private RemoteIndicatorTicketRecords RemoteIndicatorTickets =>
            remoteIndicatorTickets ?? (remoteIndicatorTickets =
                new RemoteIndicatorTicketRecords(this));

        protected override string LogPrefix => "[WorkIndicatorSync]";

        protected override void SubscribeEvents()
        {
            EnsureRemoteBubbleDisposalPump();
            // The views hold bubbles and bindings to world objects of the
            // current world root, so a Single-mode scene load releases them.
            PeerSessionReleaseHub.Shared.Register(RemoteViews, PeerRecordScope.WorldRoot);
            PeerSessionReleaseHub.Shared.Register(RemoteIndicatorTickets, PeerRecordScope.WorldRoot);
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWorkIndicatorSyncReceived -= OnWorkIndicatorSyncReceived;
                SteamP2PManager.Instance.OnWorkIndicatorSyncReceived += OnWorkIndicatorSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnWorkIndicatorSyncReceived -= OnWorkIndicatorSyncReceived;
            }

            ClearAllRemoteStates(PeerRecordReleaseReason.LobbyExit);
            // The shared hub outlives this component. Its records are released
            // above; a disabled or destroyed component's table must not stay
            // registered, or each new component would take another of the
            // hub's bounded slots. Enabling registers the table again.
            if (remoteViews != null)
                PeerSessionReleaseHub.Shared.Unregister(remoteViews);
            if (remoteIndicatorTickets != null)
                PeerSessionReleaseHub.Shared.Unregister(remoteIndicatorTickets);
        }

        protected override void OnSyncEnabled()
        {
            localState = null;
            localTarget = null;
            localCraftTarget = null;
            nextKeepAliveAt = 0f;
            ClearSharedProgress();
            ClearAllRemoteStates(PeerRecordReleaseReason.LobbyExit);
        }

        protected override void OnSyncDisabled()
        {
            localState = null;
            localTarget = null;
            localCraftTarget = null;
            ClearSharedProgress();
            ClearAllRemoteStates(PeerRecordReleaseReason.LobbyExit);
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!IsSyncEnabled || !IsOnline || !isActiveAndEnabled ||
                    !IsStateReceiverReady || !MainGame.game_started)
                {
                    ClearAllRemoteStates(PeerRecordReleaseReason.LobbyExit);
                    return;
                }
    
                float now = Time.realtimeSinceStartup;
                if (localState != null && !IsLocalStateStillActive())
                {
                    ClearLocalState();
                }
                else if (localState != null && now >= nextKeepAliveAt)
                {
                    localState.Progress =
                        GetTargetProgress(localTarget, localState.Kind);
                    localState.WorkId = GetWorkId(localTarget, localState.Kind);
                    localState.Resumable = IsTargetResumable(
                        localTarget,
                        localState.Kind,
                        localState.WorkId);
                    RememberSharedProgress(localState, localTarget, localReport: true, contributor: ResolveLocalHolder());
                    SendState(localState, true, reliable: false);
                    nextKeepAliveAt = now + KeepAliveSeconds;
                }
    
                UpdateRemoteIndicators(now);
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.WorkIndicator", __hotSection); }
        }

        internal static void NotifyLocalToolStarted(ToolComponent tool, WorldGameObject target)
        {
            var instance = Instance;
            if (instance == null || tool?.wgo == null || target == null)
                return;
            if (tool.wgo != MainGame.me?.player)
                return;

            Item equippedTool = tool.wgo.GetEquippedTool();
            if (equippedTool?.definition?.type == ItemDefinition.ItemType.Sword)
                return;

            IndicatorKind kind = GetIndicatorKind(target);
            if (kind == IndicatorKind.None)
                return;

            bool isNewWorkAction = instance.localState == null ||
                instance.localState.TargetUniqueId != target.unique_id ||
                instance.localState.Kind != kind ||
                !string.Equals(instance.localState.TargetObjId, target.obj_id ?? string.Empty,
                    System.StringComparison.Ordinal) ||
                !ReferenceEquals(instance.localTarget, target) ||
                (kind == IndicatorKind.CraftingProgress &&
                 (!ReferenceEquals(instance.localCraftTarget, target.components?.craft) ||
                  !string.Equals(instance.localState.WorkId, GetWorkId(target, kind),
                      System.StringComparison.Ordinal)));
            if (kind == IndicatorKind.CraftingProgress && isNewWorkAction)
            {
                CraftSync.Instance?.NotifyLocalCraftWorkStarted(
                    target.components?.craft);
            }

            instance.SetLocalState(target, kind);
        }

        /// <summary>
        /// Identify active workstation work that requires authority before
        /// ToolComponent starts its animation or advances progress. HP work such as
        /// digging remains resumable without an exclusive station lease.
        /// </summary>
        internal static CraftComponent GetExclusiveLocalCraftTarget(
            ToolComponent tool,
            WorldGameObject target)
        {
            if (tool?.wgo == null || target == null || tool.wgo != MainGame.me?.player)
                return null;

            Item equippedTool = tool.wgo.GetEquippedTool();
            if (equippedTool?.definition?.type == ItemDefinition.ItemType.Sword)
                return null;

            if (GetIndicatorKind(target) != IndicatorKind.CraftingProgress)
                return null;

            return target.components?.craft;
        }

        internal static void NotifyLocalToolStopped(ToolComponent tool)
        {
            var instance = Instance;
            if (instance == null || tool?.wgo == null)
                return;
            if (tool.wgo != MainGame.me?.player)
                return;
            if (instance.localState == null)
                return;

            instance.ClearLocalState();
        }

        private static IndicatorKind GetIndicatorKind(WorldGameObject target)
        {
            CraftComponent craft = target.components?.craft;
            if (craft != null &&
                craft.enabled &&
                craft.is_crafting &&
                craft.current_craft != null &&
                !craft.current_craft.is_auto)
            {
                return IndicatorKind.CraftingProgress;
            }

            HPActionComponent hp = target.components?.hp;
            // A completed HP target can remain interactable for a frame while its
            // zero-HP activity replaces it. Reopening the indicator in that window
            // produces an active/inactive packet pair every frame and can flood the
            // reliable queue if the replacement is delayed.
            if (hp != null &&
                hp.enabled &&
                hp.HasHPInDefinition() &&
                target.hp > 0f)
            {
                return IndicatorKind.HpProgress;
            }

            return IndicatorKind.None;
        }

        private void SetLocalState(WorldGameObject target, IndicatorKind kind)
        {
            if (!IsSyncEnabled || !IsOnline || target == null || target.unique_id <= 0)
                return;

            if (localState != null &&
                localState.TargetUniqueId == target.unique_id &&
                localState.Kind == kind &&
                ReferenceEquals(localTarget, target) &&
                string.Equals(localState.TargetObjId, target.obj_id ?? string.Empty,
                    System.StringComparison.Ordinal) &&
                (kind != IndicatorKind.CraftingProgress ||
                 (ReferenceEquals(localCraftTarget, target.components?.craft) &&
                  string.Equals(localState.WorkId, GetWorkId(target, kind),
                      System.StringComparison.Ordinal))) &&
                IsLocalStateStillActive())
            {
                return;
            }

            if (localState != null)
                ClearLocalState();

            string workId = GetWorkId(target, kind);
            RestoreSharedProgress(target, kind, workId);
            localState = CaptureState(target, kind);
            localTarget = target;
            localCraftTarget = kind == IndicatorKind.CraftingProgress
                ? target.components?.craft
                : null;
            RememberSharedProgress(localState, localTarget, localReport: true, contributor: ResolveLocalHolder());
            SendState(localState, true, reliable: true);
            nextKeepAliveAt = Time.realtimeSinceStartup + KeepAliveSeconds;

            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Local indicator started: kind={kind}, " +
                $"uid={target.unique_id}, obj={target.obj_id}");
        }

        private void ClearLocalState()
        {
            if (localState == null)
                return;

            bool capturedWorkIsCurrent = IsLocalStateTargetCurrent();
            if (capturedWorkIsCurrent)
            {
                localState.Progress = GetTargetProgress(localTarget, localState.Kind);
                localState.WorkId = GetWorkId(localTarget, localState.Kind);
                localState.Resumable = IsTargetResumable(
                    localTarget,
                    localState.Kind,
                    localState.WorkId);
                RememberSharedProgress(localState, localTarget, localReport: true, contributor: ResolveLocalHolder());
            }
            else if (localState.Kind == IndicatorKind.CraftingProgress)
            {
                // The craft this indicator followed has ended or been replaced
                // (the game clears the station's craft at its End before the
                // tool stops), so the last keep-alive's values are stale. The
                // work is finished, not paused: say so, so other players drop
                // the station's record instead of keeping it nearly full.
                localState.Progress = 1f;
                localState.Resumable = false;
                RememberSharedProgress(localState, localTarget, localReport: true, contributor: ResolveLocalHolder());
            }

            if (localState.Kind == IndicatorKind.CraftingProgress && capturedWorkIsCurrent)
            {
                CraftSync.Instance?.NotifyLocalCraftWorkStopped(
                    localCraftTarget);
            }

            SendState(localState, false, reliable: true);
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} Local indicator stopped: kind={localState.Kind}, " +
                $"uid={localState.TargetUniqueId}, obj={localState.TargetObjId}, " +
                $"progress={localState.Progress:F3}, resumable={localState.Resumable}");
            localState = null;
            localTarget = null;
            localCraftTarget = null;
            nextKeepAliveAt = 0f;
            // Indicator cleanup is not an actor animation stop. The native
            // StopUsingTool hook owns that transition, including work without UI.
        }

        private bool IsLocalStateStillActive()
        {
            if (!IsLocalStateTargetCurrent()) return false;

            if (localState.Kind == IndicatorKind.CraftingProgress)
            {
                CraftComponent craft = localCraftTarget;
                return craft != null && craft.is_crafting;
            }

            HPActionComponent hp = localTarget.components?.hp;
            return hp != null && localTarget.hp > 0f;
        }

        private bool IsLocalStateTargetCurrent()
        {
            if (localState == null || localTarget == null ||
                localState.TargetUniqueId != localTarget.unique_id ||
                !string.Equals(localTarget.obj_id ?? string.Empty,
                    localState.TargetObjId ?? string.Empty, System.StringComparison.Ordinal))
                return false;

            if (localState.Kind != IndicatorKind.CraftingProgress) return true;
            return localCraftTarget != null &&
                ReferenceEquals(localTarget.components?.craft, localCraftTarget) &&
                string.Equals(localState.WorkId ?? string.Empty,
                    GetWorkId(localTarget, localState.Kind), System.StringComparison.Ordinal);
        }

        private static IndicatorState CaptureState(WorldGameObject target, IndicatorKind kind)
        {
            ulong actorSteamId = SteamManager.Initialized
                ? SteamUser.GetSteamID().m_SteamID
                : 0UL;

            return new IndicatorState
            {
                ActorSteamId = actorSteamId,
                TargetUniqueId = target.unique_id,
                TargetObjId = target.obj_id ?? string.Empty,
                TargetCustomTag = target.custom_tag ?? string.Empty,
                TargetPosition = target.transform != null
                    ? target.transform.position
                    : Vector3.zero,
                Kind = kind,
                Progress = GetTargetProgress(target, kind),
                WorkId = GetWorkId(target, kind),
                Resumable = IsTargetResumable(
                    target,
                    kind,
                    GetWorkId(target, kind))
            };
        }

        private static string GetWorkId(
            WorldGameObject target,
            IndicatorKind kind)
        {
            if (target == null || kind != IndicatorKind.CraftingProgress)
                return string.Empty;

            return target.components?.craft?.current_craft?.id ?? string.Empty;
        }

        private static bool IsTargetResumable(
            WorldGameObject target,
            IndicatorKind kind,
            string workId)
        {
            if (target == null || target.is_removed)
                return false;

            if (kind == IndicatorKind.CraftingProgress)
            {
                CraftComponent craft = target.components?.craft;
                return craft != null &&
                    craft.is_crafting &&
                    craft.current_craft != null &&
                    craft.current_craft.id == workId &&
                    target.progress < 1f;
            }

            HPActionComponent hp = target.components?.hp;
            return hp != null && hp.enabled && target.hp > 0f;
        }

        private static float GetTargetProgress(
            WorldGameObject target,
            IndicatorKind kind)
        {
            if (target == null)
                return 0f;

            if (kind == IndicatorKind.CraftingProgress)
                return Mathf.Clamp01(target.progress);

            HPActionComponent hp = target.components?.hp;
            return hp != null
                ? Mathf.Clamp01(hp.GetHPProgress())
                : 0f;
        }

        private void SendState(
            IndicatorState state,
            bool active,
            bool reliable)
        {
            if (!IsSyncEnabled || !IsOnline || state == null || state.ActorSteamId == 0UL)
                return;
            object sequenceOperation = CaptureSyncSequenceOperation();
            if (!TryReserveNextSequence(sequenceOperation, out uint sequence)) return;

            using (var stream = new MemoryStream(160))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(sequence);
                writer.Write(state.ActorSteamId);
                writer.Write(active);
                writer.Write((byte)state.Kind);
                writer.Write(state.TargetUniqueId);
                writer.Write(state.TargetObjId ?? string.Empty);
                writer.Write(state.TargetCustomTag ?? string.Empty);
                writer.Write(state.TargetPosition.x);
                writer.Write(state.TargetPosition.y);
                writer.Write(state.TargetPosition.z);
                writer.Write(Mathf.Clamp01(state.Progress));
                writer.Write(state.WorkId ?? string.Empty);
                writer.Write(state.Resumable);
                writer.Flush();
                SteamP2PManager.Instance?.BroadcastWorkIndicatorSync(
                    stream.ToArray(),
                    reliable: reliable,
                    isStillCurrent: () => IsSyncSequenceOperationCurrent(sequenceOperation));
            }
        }

        private void OnWorkIndicatorSyncReceived(CSteamID senderID, byte[] payload)
        {
            ReceiveRemoteIndicator(senderID, payload);
        }

        private WorldGameObject ResolveTarget(IndicatorState state)
        {
            if (state == null)
                return null;

            if (state.TargetUniqueId > 0)
            {
                if (WGORegistry.Instance != null &&
                    WGORegistry.Instance.TryGet(state.TargetUniqueId, out WorldGameObject indexed) &&
                    indexed != null)
                {
                    return indexed;
                }

                WorldGameObject byId =
                    WorldMap.GetWorldGameObjectByUniqueId(state.TargetUniqueId, false);
                if (byId != null)
                    return byId;
            }

            if (!string.IsNullOrEmpty(state.TargetCustomTag))
            {
                WorldGameObject byTag =
                    WorldMap.GetWorldGameObjectByCustomTag(state.TargetCustomTag, true);
                if (byTag != null)
                    return byTag;
            }

            if (string.IsNullOrEmpty(state.TargetObjId))
                return null;

            var objects = WGORegistry.Instance?.SnapshotAll() ??
                MainGame.me?.GetListOfWorldObjects();
            if (objects == null)
                return null;

            WorldGameObject nearest = null;
            float nearestDistance = 96f * 96f;
            for (int i = 0; i < objects.Count; i++)
            {
                WorldGameObject candidate = objects[i];
                if (candidate == null ||
                    candidate.obj_id != state.TargetObjId ||
                    candidate.transform == null)
                {
                    continue;
                }

                float distance =
                    (candidate.transform.position - state.TargetPosition).sqrMagnitude;
                if (distance < nearestDistance)
                {
                    nearest = candidate;
                    nearestDistance = distance;
                }
            }

            return nearest;
        }

        /// <summary>
        /// Records a work report for its target, keeping the largest progress for
        /// the same kind and work id. This game's own work at a station that
        /// takes a lease is the exception: it replaces the record, so the record
        /// follows its items.
        /// </summary>
        private void RememberSharedProgress(
            IndicatorState state,
            WorldGameObject target,
            bool localReport,
            WorkstationHolder contributor,
            Func<bool> leaseIsCurrent = null)
        {
            if (state == null)
                return;

            if (leaseIsCurrent != null && !leaseIsCurrent())
                return;

            long targetId = target != null && target.unique_id > 0
                ? target.unique_id
                : state.TargetUniqueId;
            if (targetId <= 0)
                return;

            // The report names the object the work was done on. A replacement
            // in place keeps the unique id but changes this id, so the old
            // record cannot apply to the new object.
            string targetObjId = state.TargetObjId ?? string.Empty;
            if (targetObjId.Length == 0 && target != null)
                targetObjId = target.obj_id ?? string.Empty;

            if (!state.Resumable)
            {
                if (leaseIsCurrent != null && !leaseIsCurrent())
                    return;
                ForgetSharedProgress(targetId);
                return;
            }

            if (target != null)
            {
                float current = GetTargetProgress(target, state.Kind);
                if (leaseIsCurrent != null && !leaseIsCurrent())
                    return;
                state.Progress = Mathf.Max(state.Progress, current);
            }

            if (leaseIsCurrent != null && !leaseIsCurrent())
                return;

            string workId = state.WorkId ?? string.Empty;
            if (TryGetSharedProgress(targetId, out SharedProgressState existing) &&
                existing.Kind == state.Kind &&
                existing.ObjId == targetObjId &&
                existing.WorkId == workId)
            {
                // The game restarts progress at zero for each item of a multi-item
                // or queued craft of the same recipe, so for this game's own work
                // at its station a larger earlier value belongs to an item that is
                // already finished. Other players' reports only raise the record:
                // nothing here proves which of them works the station.
                if (localReport && state.Kind == IndicatorKind.CraftingProgress &&
                    IsExclusiveCraftStation(target))
                {
                    StoreSharedProgress(targetId, state.Kind, targetObjId, workId,
                        state.Progress, replace: true, contributor: contributor);
                    return;
                }

                state.Progress = Mathf.Max(state.Progress, existing.Progress);
                StoreSharedProgress(targetId, state.Kind, targetObjId, workId,
                    state.Progress, replace: false, contributor: contributor);
                return;
            }

            StoreSharedProgress(targetId, state.Kind, targetObjId, workId,
                state.Progress, replace: true, contributor: contributor);
        }

        /// <summary>
        /// Reads the ledger's record for a station as this component's copy,
        /// with the object id it was made for. The copy is read only: changes
        /// go through <see cref="StoreSharedProgress"/>.
        /// </summary>
        private bool TryGetSharedProgress(long targetId, out SharedProgressState shared)
        {
            shared = null;
            if (!sharedProgress.TryGet(targetId, out SharedWorkProgress entry))
                return false;

            shared = new SharedProgressState
            {
                Kind = ToIndicatorKind(entry.Kind),
                ObjId = sharedProgressObjIds.TryGetValue(targetId, out string objId)
                    ? objId
                    : string.Empty,
                WorkId = entry.WorkId ?? string.Empty,
                Progress = entry.Progress
            };
            return true;
        }

        /// <summary>
        /// Writes progress for a station into the ledger. Unless the write
        /// replaces the record, the ledger keeps the larger value of the same
        /// kind, object and work. A different kind, object or work id, or a
        /// replacement, drops the old record first. A refused write leaves no
        /// record behind rather than a stale one.
        /// </summary>
        private void StoreSharedProgress(
            long targetId,
            IndicatorKind kind,
            string objId,
            string workId,
            float progress,
            bool replace,
            WorkstationHolder contributor)
        {
            if (!SharedWorkProgressLedger.IsFinite(progress))
            {
                ForgetSharedProgress(targetId);
                return;
            }

            if (replace ||
                !TryGetSharedProgress(targetId, out SharedProgressState current) ||
                current.Kind != kind ||
                current.ObjId != objId ||
                current.WorkId != workId)
            {
                ForgetSharedProgress(targetId);
            }

            SharedWorkRecordOutcome outcome = sharedProgress.TryRecord(
                targetId,
                ToSharedWorkKind(kind),
                workId,
                Mathf.Clamp01(progress),
                contributor,
                Time.realtimeSinceStartup);
            switch (outcome)
            {
                case SharedWorkRecordOutcome.Recorded:
                case SharedWorkRecordOutcome.Advanced:
                case SharedWorkRecordOutcome.Unchanged:
                case SharedWorkRecordOutcome.Replaced:
                    sharedProgressObjIds[targetId] = objId ?? string.Empty;
                    break;
                default:
                    ForgetSharedProgress(targetId);
                    break;
            }
        }

        private void ForgetSharedProgress(long targetId)
        {
            sharedProgress.Forget(targetId);
            sharedProgressObjIds.Remove(targetId);
        }

        private void ClearSharedProgress()
        {
            sharedProgress.Clear();
            sharedProgressObjIds.Clear();
        }

        private static SharedWorkKind ToSharedWorkKind(IndicatorKind kind)
        {
            switch (kind)
            {
                case IndicatorKind.HpProgress:
                    return SharedWorkKind.HpProgress;
                case IndicatorKind.CraftingProgress:
                    return SharedWorkKind.CraftingProgress;
                default:
                    return SharedWorkKind.None;
            }
        }

        private static IndicatorKind ToIndicatorKind(SharedWorkKind kind)
        {
            switch (kind)
            {
                case SharedWorkKind.HpProgress:
                    return IndicatorKind.HpProgress;
                case SharedWorkKind.CraftingProgress:
                    return IndicatorKind.CraftingProgress;
                default:
                    return IndicatorKind.None;
            }
        }

        /// <summary>
        /// The holder of this game's own character, for records this game
        /// writes. Unresolved identity gives an invalid holder, which the
        /// ledger refuses, so nothing is recorded for an unknown actor.
        /// </summary>
        private static WorkstationHolder ResolveLocalHolder()
        {
            if (!SteamIdCharacterResolver.TryResolveLocal(out SteamIdCharacterHandle handle, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out CharacterActorContext context, out _) ||
                !PeerSessionKeyActorExtensions.TryFromActor(context, out PeerSessionKey key))
            {
                return default(WorkstationHolder);
            }

            return new WorkstationHolder(key.SteamId, key.SessionGeneration, key.AdmissionGeneration);
        }

        private void RestoreSharedProgress(
            WorldGameObject target,
            IndicatorKind kind,
            string workId,
            Func<bool> leaseIsCurrent = null)
        {
            if (leaseIsCurrent != null && !leaseIsCurrent())
                return;
            if (target == null || target.unique_id <= 0 ||
                !TryGetSharedProgress(target.unique_id, out SharedProgressState shared))
            {
                return;
            }
            string targetObjId = target.obj_id ?? string.Empty;
            if (shared.Kind != kind ||
                shared.ObjId != targetObjId ||
                shared.WorkId != (workId ?? string.Empty))
            {
                if (shared.ObjId != targetObjId)
                    ForgetSharedProgress(target.unique_id);
                return;
            }

            float currentProgress = GetTargetProgress(target, kind);
            if (leaseIsCurrent != null && !leaseIsCurrent())
                return;
            if (shared.Progress <= currentProgress + 0.0001f)
                return;

            if (kind == IndicatorKind.CraftingProgress)
            {
                CraftComponent craft = target.components?.craft;
                CraftDefinition currentCraft = craft?.current_craft;
                string currentCraftId = currentCraft?.id ?? string.Empty;
                bool isCrafting = craft?.is_crafting ?? false;
                long targetUniqueId = target.unique_id;
                if (craft != null &&
                    isCrafting && currentCraft != null &&
                    currentCraftId == shared.WorkId)
                {
                    CombatSync.ApplyRemoteState(() =>
                    {
                        if (leaseIsCurrent != null && !leaseIsCurrent())
                            return;
                        // The lease predicate can run callback-capable actor and
                        // world checks. Recheck the exact work item afterward so
                        // stale progress cannot reach a replacement recipe.
                        if (target == null || target.is_removed ||
                            target.unique_id != targetUniqueId ||
                            (target.obj_id ?? string.Empty) != targetObjId ||
                            !ReferenceEquals(target.components?.craft, craft) ||
                            !craft.is_crafting ||
                            !ReferenceEquals(craft.current_craft, currentCraft) ||
                            (craft.current_craft?.id ?? string.Empty) !=
                                currentCraftId ||
                            currentCraft.id != shared.WorkId)
                        {
                            return;
                        }

                        target.progress = Mathf.Clamp01(shared.Progress);
                    });
                }
                return;
            }

            long hpTargetUniqueId = target.unique_id;
            object hpTargetDefinition = target.obj_def;
            float maxHp = GetTargetMaxHp(target);
            if (leaseIsCurrent != null && !leaseIsCurrent())
                return;
            if (target == null || target.is_removed ||
                target.unique_id != hpTargetUniqueId ||
                !ReferenceEquals(target.obj_def, hpTargetDefinition) ||
                maxHp <= 0f)
                return;

            float remainingHp = maxHp * (1f - shared.Progress);
            if (remainingHp < target.hp)
            {
                CombatSync.ApplyRemoteState(() =>
                {
                    if (leaseIsCurrent != null && !leaseIsCurrent())
                        return;
                    // Max HP evaluation and the lease check may call out into
                    // mutable native/session state. Pin the exact target
                    // definition and identity again at the write boundary.
                    if (target == null || target.is_removed ||
                        target.unique_id != hpTargetUniqueId ||
                        (target.obj_id ?? string.Empty) != targetObjId ||
                        !ReferenceEquals(target.obj_def, hpTargetDefinition))
                    {
                        return;
                    }

                    // A zero from shared progress is written only where
                    // CombatSync.MayWriteRemoteZeroHp allows it: a stale progress
                    // record can reach the end on an object that was replaced,
                    // and the zero-health transition arrives with the death
                    // animation.
                    float nextHp = Mathf.Max(0f, remainingHp);
                    if (nextHp <= 0f && !CombatSync.MayWriteRemoteZeroHp(target))
                        return;
                    target.hp = nextHp;
                });
            }
        }

        /// <summary>
        /// Called by the craft lane after validated craft state replaced this
        /// game's progress for a station instead of keeping the larger value:
        /// an item boundary, a completion, or another or a newly seen
        /// operation. Validated means a host snapshot on a client, or the
        /// holder's own snapshot or completion on the host. The station's
        /// craft record then holds the applied progress, so other players'
        /// later reports, which only raise the record, go on from it rather
        /// than from a finished item's progress, and so do the clamp and a
        /// player who takes over. With no running recipe the craft record is
        /// removed. Remote work reports never call this.
        /// </summary>
        internal void ResetCraftProgressRecord(
            WorldGameObject station,
            string workId,
            float progress)
        {
            if (!IsSyncEnabled || station == null || station.unique_id <= 0)
                return;

            long targetId = station.unique_id;
            if (string.IsNullOrEmpty(workId) ||
                float.IsNaN(progress) || float.IsInfinity(progress))
            {
                if (TryGetSharedProgress(targetId, out SharedProgressState existing) &&
                    existing.Kind == IndicatorKind.CraftingProgress)
                {
                    ForgetSharedProgress(targetId);
                }
                return;
            }

            StoreSharedProgress(
                targetId,
                IndicatorKind.CraftingProgress,
                station.obj_id ?? string.Empty,
                workId,
                progress,
                replace: true,
                contributor: ResolveLocalHolder());
        }

        internal float ClampIncomingHp(
            WorldGameObject target,
            float incomingHp)
        {
            if (target == null || target.unique_id <= 0 ||
                !TryGetSharedProgress(target.unique_id, out SharedProgressState shared) ||
                shared.Kind != IndicatorKind.HpProgress)
            {
                return incomingHp;
            }
            if (shared.ObjId != (target.obj_id ?? string.Empty))
            {
                ForgetSharedProgress(target.unique_id);
                return incomingHp;
            }

            float maxHp = GetTargetMaxHp(target);
            if (maxHp <= 0f)
                return incomingHp;

            float sharedRemainingHp = maxHp * (1f - shared.Progress);
            return Mathf.Min(
                incomingHp,
                target.hp,
                Mathf.Max(0f, sharedRemainingHp));
        }

        internal float ClampIncomingProgress(
            WorldGameObject target,
            float incomingProgress)
        {
            // While this player works a station that takes a lease, its progress
            // comes from this game alone. Another player's update for it is
            // stale, or an echo of an older craft snapshot, and keeps the value.
            if (IsLocalCraftWork(target))
                return target.progress;

            if (target == null || target.unique_id <= 0)
                return incomingProgress;
            if (!TryGetSharedProgress(target.unique_id, out SharedProgressState shared))
                return incomingProgress;

            string targetObjId = target.obj_id ?? string.Empty;
            if (shared.Kind != IndicatorKind.CraftingProgress ||
                shared.ObjId != targetObjId ||
                shared.WorkId != GetWorkId(target, IndicatorKind.CraftingProgress))
            {
                if (shared.ObjId != targetObjId)
                    ForgetSharedProgress(target.unique_id);
                return incomingProgress;
            }

            return Mathf.Max(incomingProgress, target.progress, shared.Progress);
        }

        /// <summary>
        /// Whether this player is working this exact station, and the station
        /// takes a lease, so that nobody else works it at the same time.
        /// </summary>
        private bool IsLocalCraftWork(WorldGameObject target)
        {
            return target != null &&
                localState != null &&
                localState.Kind == IndicatorKind.CraftingProgress &&
                localState.TargetUniqueId == target.unique_id &&
                ReferenceEquals(localTarget, target) &&
                IsLocalStateStillActive() &&
                IsExclusiveCraftStation(target);
        }

        // Graves and removal recipes take no lease: several players may work
        // them at once, and their progress keeps the largest report.
        private static bool IsExclusiveCraftStation(WorldGameObject target)
        {
            CraftComponent craft = target?.components?.craft;
            return craft != null &&
                CraftSync.IsExclusiveStationWork(craft, craft.current_craft);
        }

        private static float GetTargetMaxHp(WorldGameObject target)
        {
            try
            {
                return target?.obj_def?.hp?.EvaluateFloat(target, null) ?? 0f;
            }
            catch
            {
                return 0f;
            }
        }


    }
}
