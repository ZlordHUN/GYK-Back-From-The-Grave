using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Complete saved-floor projection, not entry or live-floor authority.</summary>
    public partial class DungeonSync : SyncBehaviour
    {
        public static DungeonSync Instance => GetInstance<DungeonSync>();
        private const float SnapshotIntervalSeconds = 10f;
        private const float RetryIntervalSeconds = 1f;
        private ActorOperationSessionBinding sequenceBinding;
        private ulong lastSentSequence, lastAppliedSequence;
        private WorldPin worldPin;
        private bool worldInvalidated;
        private bool registryDirty, sendingRegistry, applyingRegistry;
        private float nextSnapshotAt, retryNotBefore, nextWarningAt;
        private PendingSnapshot pending;
        protected override string LogPrefix => "[DungeonSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance == null) return;
            SteamP2PManager.Instance.OnDungeonSyncReceived -= OnDungeonSyncReceived;
            SteamP2PManager.Instance.OnDungeonSyncReceived += OnDungeonSyncReceived;
            DungeonEntryRelay.SessionStarted();
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
                SteamP2PManager.Instance.OnDungeonSyncReceived -= OnDungeonSyncReceived;
            DungeonEntryRelay.SessionStopped();
        }

        protected override void OnSyncEnabled()
        {
            receiverCycle = new object();
            receiverBaselineLifetime = null;
            installedStoryProjection = null;
            registryDirty = true;
            nextSnapshotAt = retryNotBefore = 0f;
            pending = null;
            // Re-enabling one component cannot reset application replay guards.
        }

        protected override void OnSyncDisabled()
        {
            receiverCycle = new object();
            receiverBaselineLifetime = null;
            installedStoryProjection = null;
            registryDirty = false;
            pending = null;
            DungeonEntryRelay.SessionStopped();
        }

        internal void MarkRegistryDirty()
        {
            if (IsSyncEnabled && IsOnline && IsHost && !GlobalRemoteApplyActive)
                registryDirty = true;
        }

        internal void SendDungeonSeedSync() => MarkRegistryDirty();
        internal void SendDungeonLevelState(int level) => MarkRegistryDirty();
        internal void SendDungeonLevelCompleted(int level) => MarkRegistryDirty();

        // No same-epoch world rebinding until synchronized loading supplies a
        // fresh wire identity. Greater sequence alone cannot prove a new world.
        internal void InvalidateWorld()
        {
            receiverCycle = new object();
            receiverBaselineLifetime = null;
            installedStoryProjection = null;
            if (worldPin != null) worldInvalidated = true;
            pending = null;
        }

        private void LateUpdate()
        {
            DungeonEntryRelay.Tick();
            PlayerDeathTransition.TickFloorWait();
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || !IsSyncEnabled || !IsOnline ||
                !MainGame.game_started || GlobalRemoteApplyActive) return;
            if (!IsHost) { TryApplyPending(); return; }
            if (sendingRegistry) return;
            float now = Time.realtimeSinceStartup;
            if (now < retryNotBefore || (!registryDirty && now < nextSnapshotAt)) return;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
            bool dirtyBeforeAttempt = registryDirty;
            float retryBeforeAttempt = retryNotBefore, nextSnapshotBeforeAttempt = nextSnapshotAt;
            registryDirty = false;
            retryNotBefore = now + RetryIntervalSeconds;
            nextSnapshotAt = now;
            sendingRegistry = true;
            object cycle = receiverCycle;
            try
            {
                var target = new WorldTarget();
                if (!target.IsCurrent() || !TryGetSession(ActorOperationSessionRole.Host, out var binding)) return;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage())
                {
                    registryDirty |= dirtyBeforeAttempt;
                    retryNotBefore = retryBeforeAttempt;
                    nextSnapshotAt = nextSnapshotBeforeAttempt;
                    return;
                }
                EnsureSequenceBinding(binding);
                if (!BindWorld(target) || !target.IsCurrent() || lastSentSequence == ulong.MaxValue ||
                    !DungeonRegistryState.TryCapture(target.Save, out var capture) ||
                    !DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        lastSentSequence + 1, capture.GlobalSeed, capture.SavedGlobalSeed,
                        capture.Floors, out byte[] payload))
                {
                    Warn("Could not capture a complete dungeon registry; no truncated snapshot was sent.");
                    return;
                }
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                    !IsCurrentSession(binding) || !ReferenceEquals(receiverCycle, cycle) ||
                    GlobalRemoteApplyActive || !target.IsCurrent() || !capture.IsStillCurrent() ||
                    !IsPassiveSessionBound(binding) || !WorldIsCurrent()) return;
                // Reserve before transport callbacks, including failed/partial
                // broadcasts. Reentrant producer hints remain dirty.
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
                lastSentSequence++;
                if (target.Transport.BroadcastDungeonSync(payload) &&
                    IsPassiveSessionBound(binding) && target.IsCurrent() && WorldIsCurrent())
                {
                    nextSnapshotAt = now + SnapshotIntervalSeconds;
                    retryNotBefore = 0f;
                }
            }
            catch (Exception ex) { Warn("Dungeon snapshot remains due for retry: " + ex.Message); }
            finally { sendingRegistry = false; }
        }

        // Called by the outer reader before the declared length can allocate.
        internal bool CanReceiveFrom(CSteamID sender) => TryGetAuthorizedSender(sender, out _);

        private bool TryGetAuthorizedSender(CSteamID sender, out ActorOperationSessionBinding binding)
        {
            binding = null;
            return IsSyncEnabled && IsOnline && !IsHost && MainGame.game_started &&
                TryGetSession(ActorOperationSessionRole.Client, out binding) &&
                sender.m_SteamID == binding.HostSteamId &&
                SteamP2PManager.Instance?.IsCurrentLobbyMember(sender) == true;
        }

        private void OnDungeonSyncReceived(CSteamID sender, byte[] payload)
        {
            // A transport callback can precede the first live scene update. Do
            // not let WorldTarget's root pin become the first native lookup.
            if (!MainGame.game_started || applyingRegistry ||
                !DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
            applyingRegistry = true;
            object cycle = receiverCycle;
            try
            {
                // Pin before Steam callbacks so delivery cannot be silently
                // retargeted into a replacement world by a callback.
                var target = new WorldTarget();
                if (!target.IsCurrent() || !TryGetAuthorizedSender(sender, out var binding) ||
                    !target.IsCurrent() || !DungeonSnapshotCodec.TryDecode(payload,
                        binding.LobbyId, binding.HostSteamId, binding.Epoch, out var snapshot)) return;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
                EnsureSequenceBinding(binding);
                if (!BindWorld(target) || snapshot.Sequence <= lastAppliedSequence) return;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
                if (pending != null && !pending.Target.IsCurrent()) pending = null;
                if (pending != null && snapshot.Sequence <= pending.Snapshot.Sequence) return;
                if (!IsCurrentSession(binding) || !ReferenceEquals(receiverCycle, cycle) || !target.IsCurrent() ||
                    !IsPassiveSessionBound(binding) || !WorldIsCurrent()) return;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
                // One immutable complete candidate; invalid packets cannot
                // displace it. Never accumulate a per-floor delta backlog.
                pending = new PendingSnapshot(sender, binding, target, snapshot);
            }
            catch (Exception ex) { Warn("Rejected dungeon snapshot without changing the save: " + ex.Message); }
            finally { applyingRegistry = false; }
            TryApplyPending();
        }

        private void TryApplyPending()
        {
            if (applyingRegistry || pending == null || GlobalRemoteApplyActive ||
                !DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
            applyingRegistry = true;
            PendingSnapshot offer = pending;
            try
            {
                if (!offer.Target.IsCurrent() || !IsPassiveSessionBound(offer.Binding) || !WorldIsCurrent())
                {
                    if (ReferenceEquals(pending, offer)) pending = null;
                    return;
                }
                // TextureDrawer retains and mutates its SavedDungeon alias.
                // Wait for native teardown; do not rebind live actors or run
                // DrawTexture, teleport, callbacks or UpdateDungeonState here.
                // Pending offers are polled while a floor is active. Use only
                // the pinned cheap shape check here; registry membership is
                // rescanned at the actual prepare and publish boundaries below.
                if (!offer.Target.CanPublish(verifyRegistryMembership: false)) return;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return;
                float now = Time.realtimeSinceStartup;
                if (now < offer.RetryNotBefore) return;
                offer.RetryNotBefore = now + RetryIntervalSeconds;
                if (!TryGetAuthorizedSender(offer.Sender, out var current) ||
                    !SameSession(current, offer.Binding) || !offer.Target.IsCurrent() ||
                    !offer.Target.CanPublish() ||
                    !DungeonRegistryState.TryCapture(offer.Target.Save, out var original) ||
                    !DungeonRegistryState.TryMaterialize(offer.Snapshot, out var replacement, out var prepared)) return;
                var lifetime = ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime;
                DungeonNativeReleasePin preparedNativeRelease = null;
                if (lifetime != null && (offer.Target.NativeReleasePin == null ||
                    !offer.Target.NativeReleasePin.TryPreparePublication(offer.Target.Save,
                        offer.Target.Save.dungeons, replacement, prepared.Identity,
                        out preparedNativeRelease))) return;
                if (!TryGetAuthorizedSender(offer.Sender, out current) ||
                    !SameSession(current, offer.Binding)) return;
                var story = PrepareStoryProjection(offer.Target, offer.Binding, offer.Snapshot,
                    replacement, prepared.Identity);
                // All potentially reentrant native calls are finished. The
                // publication consists only of plain field assignments.
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || GlobalRemoteApplyActive ||
                    !ReferenceEquals(pending, offer) || !offer.Target.IsCurrent() ||
                    !offer.Target.CanPublish() || !original.IsStillCurrent() || !prepared.IsStillCurrent() ||
                    !IsPassiveSessionBound(offer.Binding) || !WorldIsCurrent() ||
                    offer.Snapshot.Sequence <= lastAppliedSequence) return;
                offer.Target.Save.dungeons = replacement;
                offer.Target.Save.dungeon_seed = offer.Snapshot.GlobalSeed;
                lastAppliedSequence = offer.Snapshot.Sequence;
                installedStoryProjection = story;
                lifetime?.RetainPublication(replacement, prepared.Identity, preparedNativeRelease);
                pending = null;
            }
            catch (Exception ex) { Warn("Dungeon snapshot is waiting for safe publication: " + ex.Message); }
            finally { applyingRegistry = false; }
        }

        private sealed class PendingSnapshot
        {
            internal readonly CSteamID Sender;
            internal readonly ActorOperationSessionBinding Binding;
            internal readonly WorldTarget Target;
            internal readonly DungeonRegistrySnapshot Snapshot;
            internal float RetryNotBefore;
            internal PendingSnapshot(CSteamID sender, ActorOperationSessionBinding binding,
                WorldTarget target, DungeonRegistrySnapshot snapshot)
            { Sender = sender; Binding = binding; Target = target; Snapshot = snapshot; }
        }

        private sealed class WorldPin
        {
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly object map, objects;
            private readonly Transform root;
            private readonly TextureDrawer dungeon;
            internal WorldPin(WorldTarget target)
            {
                game = target.Game; save = target.Save; map = save?.map;
                objects = WorldMap.objs; root = game?.world_root;
                DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer currentDungeon);
                dungeon = currentDungeon;
            }
            internal TextureDrawer Dungeon => dungeon;
            internal GameSave Save => save;
            internal bool IsCurrent() => game != null && save != null && root != null && dungeon != null &&
                map != null && objects != null && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) && ReferenceEquals(save.map, map) &&
                ReferenceEquals(WorldMap.objs, objects) && ReferenceEquals(game.world_root, root) &&
                DungeonFloorRootAccess.TryGetCurrentRoot(game, out TextureDrawer currentDungeon) &&
                ReferenceEquals(currentDungeon, dungeon);
        }

        private sealed class WorldTarget
        {
            internal readonly MainGame Game = MainGame.me;
            internal readonly GameSave Save;
            internal readonly SteamP2PManager Transport = SteamP2PManager.Instance;
            private readonly SavedDungeonsList registry;
            private readonly WorldPin pin;
            private DungeonNativeReleasePin releasePin;
            private bool releaseInvalidated;
            internal WorldTarget()
            {
                Save = Game?.save;
                registry = Save?.dungeons;
                pin = new WorldPin(this);
            }
            internal bool IsCurrent() => MainGame.game_started && pin.IsCurrent() && registry != null &&
                ReferenceEquals(Save.dungeons, registry) && Transport != null &&
                ReferenceEquals(SteamP2PManager.Instance, Transport);
            internal DungeonNativeReleasePin NativeReleasePin => releasePin;
            internal bool CanPublish(bool verifyRegistryMembership = true)
            {
                if (!IsCurrent() || Dungeon == null || releaseInvalidated) return false;
                if (releasePin == null)
                {
                    if (!DungeonNativeReleasePin.TryCapture(Save, registry, Dungeon, out releasePin)) return false;
                    return true;
                }
                if (releasePin.IsCurrent(Save, registry, Dungeon, verifyRegistryMembership)) return true;
                releasePin = null;
                releaseInvalidated = true;
                return false;
            }
            private TextureDrawer Dungeon => pin.Dungeon;
        }

        private bool BindWorld(WorldTarget target)
        {
            if (!target.IsCurrent() || worldInvalidated) return false;
            if (worldPin == null) worldPin = new WorldPin(target);
            if (!worldPin.IsCurrent()) worldInvalidated = true;
            return !worldInvalidated;
        }

        private bool WorldIsCurrent()
        {
            if (worldPin != null && !worldPin.IsCurrent()) worldInvalidated = true;
            return worldPin != null && !worldInvalidated;
        }

        private void EnsureSequenceBinding(ActorOperationSessionBinding binding)
        {
            if (SameSession(sequenceBinding, binding)) return;
            sequenceBinding = binding;
            lastSentSequence = lastAppliedSequence = 0;
            pending = null;
            worldPin = null;
            worldInvalidated = false;
            receiverBaselineLifetime = null;
            installedStoryProjection = null;
        }

        private bool IsCurrentSession(ActorOperationSessionBinding expected) =>
            IsSyncEnabled && IsOnline && TryGetSession(expected.Role, out var current) &&
            SameSession(current, expected) && IsHost == (expected.Role == ActorOperationSessionRole.Host);

        private bool IsPassiveSessionBound(ActorOperationSessionBinding expected) =>
            IsSyncEnabled && IsOnline && SteamManager.Initialized && expected != null &&
            SteamLobbyManager.Instance?.IsInLobby == true &&
            SteamLobbyManager.Instance.CurrentLobbyID.m_SteamID == expected.LobbyId &&
            IsHost == (expected.Role == ActorOperationSessionRole.Host) &&
            SameSession(sequenceBinding, expected) &&
            ActorOperationSession.TryGetCurrent(expected.LobbyId, expected.LocalActorSteamId,
                expected.HostSteamId, out var current, out _) && SameSession(current, expected);

        private static bool SameSession(ActorOperationSessionBinding a, ActorOperationSessionBinding b) =>
            a != null && b != null && a.LobbyId == b.LobbyId && a.HostSteamId == b.HostSteamId &&
            a.Epoch == b.Epoch && a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;

        private static bool TryGetSession(ActorOperationSessionRole role,
            out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!SteamManager.Initialized) return false;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil) return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyId);
            if (!SteamManager.Initialized || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID != lobbyId || SteamUser.GetSteamID() != actor) return false;
            return ActorOperationSession.TryGetCurrent(lobbyId.m_SteamID, actor.m_SteamID,
                owner.m_SteamID, out binding, out _) && binding != null && binding.Epoch != 0 && binding.Role == role;
        }

        private void Warn(string message)
        {
            if (Time.realtimeSinceStartup < nextWarningAt) return;
            nextWarningAt = Time.realtimeSinceStartup + SnapshotIntervalSeconds;
            CoopMod.Logger.LogWarning(LogPrefix + " " + message);
        }
    }
}
