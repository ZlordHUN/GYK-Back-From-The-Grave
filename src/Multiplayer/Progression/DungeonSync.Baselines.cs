using System;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum DungeonBaselineApplyResult { Rejected, Applied, Stale }

    public partial class DungeonSync
    {
        private object receiverCycle = new object();
        private ReceiverBaselineLifetime receiverBaselineLifetime;

        private sealed class ReceiverBaselineLifetime
        {
            internal WorldPin World;
            internal GameSave Save;
            internal SavedDungeonsList Registry;
            internal object RegistryIdentity, Cycle, Subscription;
            internal ActorOperationSessionBinding Session;
            internal SteamP2PManager Transport;
            internal DungeonNativeReleasePin NativeRelease;

            internal bool IsCurrent(DungeonSync owner) =>
                DungeonSnapshotCodec.EnsureWireFieldCoverage() &&
                owner.IsReceiverCycleCurrent(Cycle, Subscription) && World.IsCurrent() &&
                owner.WorldIsCurrent() && owner.IsPassiveSessionBound(Session) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(Save.dungeons, Registry) && RegistryIdentity != null &&
                ReferenceEquals(DungeonRegistryState.RegistryIdentity(Registry), RegistryIdentity) &&
                (Session.Role == ActorOperationSessionRole.Host ||
                    NativeRelease != null && NativeRelease.IsCurrent(Save, Registry, World.Dungeon, true));

            internal void RetainPublication(SavedDungeonsList registry, object identity,
                DungeonNativeReleasePin nativeRelease = null)
            {
                Registry = registry;
                RegistryIdentity = identity;
                if (nativeRelease != null) NativeRelease = nativeRelease;
            }
        }

        // Historical installation evidence, not a hash of current gameplay.
        // Constant-time native identity checks; no Steam queries or deep scans.
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                if (receiverBaselineLifetime != null && !receiverBaselineLifetime.IsCurrent(this))
                    receiverBaselineLifetime = null;
                return receiverBaselineLifetime;
            }
        }

        private bool IsReceiverCycleCurrent(object cycle, object subscription) =>
            cycle != null && ReferenceEquals(receiverCycle, cycle) &&
            ReferenceEquals(StateReceiverSubscriptionCycle, subscription) &&
            ReferenceEquals(Instance, this) && IsStateReceiverReady && MainGame.game_started;

        // Pins the rendered floor and either the vanilla null alias or the
        // exact detached constructor-default alias observed in native teardown.
        // Registry membership is checked on capture and commit boundaries, not
        // on every pending-snapshot frame poll.
        internal sealed class DungeonNativeReleasePin
        {
            private readonly TextureDrawer floor;
            private readonly SavedDungeonsList registry;
            private readonly SavedDungeon savedFloor;
            private readonly object floorRows;
            private readonly System.Collections.Generic.List<SavedDungeonObject> objects;
            private readonly object currentLayout;
            private readonly bool detachedPlaceholder;

            private DungeonNativeReleasePin(TextureDrawer floor, SavedDungeonsList registry,
                SavedDungeon savedFloor, object floorRows, object currentLayout, bool detachedPlaceholder)
            {
                this.floor = floor;
                this.registry = registry;
                this.savedFloor = savedFloor;
                this.floorRows = floorRows;
                objects = savedFloor?.objects;
                this.currentLayout = currentLayout;
                this.detachedPlaceholder = detachedPlaceholder;
            }

            internal static bool TryCapture(GameSave save, SavedDungeonsList registry,
                TextureDrawer floor, out DungeonNativeReleasePin pin)
            {
                pin = null;
                if (save == null || registry == null || floor == null ||
                    !ReferenceEquals(save.dungeons, registry) || floor.dungeon_is_loaded_now ||
                    floor.cur_dungeon_preset != null) return false;
                var saved = floor.cur_saved_dungeon;
                object rowsIdentity = DungeonRegistryState.RegistryIdentity(registry);
                if (rowsIdentity == null) return false;
                bool placeholder = saved != null;
                if (placeholder)
                {
                    if (floor.cur_dungeon != null || !IsVanillaPlaceholder(saved) ||
                        !DungeonRegistryState.TryContainsFloorReference(registry, saved,
                            out object observedRows, out bool contains) || contains ||
                        !ReferenceEquals(rowsIdentity, observedRows)) return false;
                }
                pin = new DungeonNativeReleasePin(floor, registry, saved, rowsIdentity,
                    floor.cur_dungeon, placeholder);
                return true;
            }

            internal bool IsCurrent(GameSave save, SavedDungeonsList registry,
                TextureDrawer currentFloor, bool verifyRegistryMembership)
            {
                if (save == null || registry == null || currentFloor == null ||
                    !ReferenceEquals(save.dungeons, registry) || !ReferenceEquals(registry, this.registry) ||
                    !ReferenceEquals(currentFloor, floor) ||
                    !ReferenceEquals(DungeonRegistryState.RegistryIdentity(registry), floorRows) ||
                    floor.dungeon_is_loaded_now || floor.cur_dungeon_preset != null ||
                    !ReferenceEquals(floor.cur_dungeon, currentLayout) ||
                    !ReferenceEquals(floor.cur_saved_dungeon, savedFloor)) return false;
                if (!detachedPlaceholder) return savedFloor == null;
                if (currentLayout != null || !IsVanillaPlaceholder(savedFloor) ||
                    !ReferenceEquals(savedFloor.objects, objects)) return false;
                if (!verifyRegistryMembership) return true;
                return DungeonRegistryState.TryContainsFloorReference(registry, savedFloor,
                    out object observedRows, out bool contains) && !contains &&
                    ReferenceEquals(observedRows, floorRows);
            }

            internal bool TryPreparePublication(GameSave save, SavedDungeonsList currentRegistry,
                SavedDungeonsList publicationRegistry, object publicationRows,
                out DungeonNativeReleasePin prepared)
            {
                prepared = null;
                if (publicationRegistry == null || publicationRows == null ||
                    !IsCurrent(save, currentRegistry, floor, true) ||
                    !ReferenceEquals(DungeonRegistryState.RegistryIdentity(publicationRegistry), publicationRows))
                    return false;
                if (detachedPlaceholder &&
                    (!DungeonRegistryState.TryContainsFloorReference(publicationRegistry, savedFloor,
                        out object observedRows, out bool contains) || contains ||
                     !ReferenceEquals(observedRows, publicationRows))) return false;
                prepared = new DungeonNativeReleasePin(floor, publicationRegistry, savedFloor,
                    publicationRows, currentLayout, detachedPlaceholder);
                return true;
            }

            private static bool IsVanillaPlaceholder(SavedDungeon floor) => floor != null &&
                floor.is_empty && !floor.is_completed && floor.seed == -1 &&
                floor.random_calls_count == 0 && floor.dungeon_preset_name == string.Empty &&
                floor.objects != null && floor.objects.Count == 0;
        }

        private ReceiverBaselineLifetime PrepareBaselineLifetime(WorldTarget target,
            ActorOperationSessionBinding binding, object cycle, object subscription,
            out DungeonNativeReleasePin preparedNativeRelease,
            SavedDungeonsList publicationRegistry = null, object publicationIdentity = null)
        {
            preparedNativeRelease = null;
            var previous = ReceiverBaselineLifetimeToken as ReceiverBaselineLifetime;
            var lifetime = previous ?? new ReceiverBaselineLifetime
            {
                World = new WorldPin(target), Save = target.Save, Registry = target.Save.dungeons,
                RegistryIdentity = DungeonRegistryState.RegistryIdentity(target.Save.dungeons),
                Cycle = cycle, Subscription = subscription, Session = binding, Transport = target.Transport,
                NativeRelease = binding.Role == ActorOperationSessionRole.Host ? null : target.NativeReleasePin
            };
            if (binding.Role != ActorOperationSessionRole.Host && publicationRegistry != null)
            {
                if (target.NativeReleasePin == null || publicationIdentity == null ||
                    !target.NativeReleasePin.TryPreparePublication(target.Save, target.Save.dungeons,
                        publicationRegistry, publicationIdentity, out preparedNativeRelease)) return null;
            }
            return lifetime;
        }

        private bool IsBaselineContextCurrent(WorldTarget target, ActorOperationSessionBinding binding,
            object cycle, object subscription) =>
            IsReceiverCycleCurrent(cycle, subscription) && !GlobalRemoteApplyActive &&
            target.IsCurrent() && IsPassiveSessionBound(binding) && WorldIsCurrent();

        /// <summary>One exact offer; the coordinator owns targeted delivery and immutable retries.</summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || isStillReady == null ||
                sendingRegistry || applyingRegistry || !IsStateReceiverReady ||
                !IsOnline || !IsHost || !MainGame.game_started || GlobalRemoteApplyActive) return false;
            sendingRegistry = true;
            object cycle = receiverCycle, subscription = StateReceiverSubscriptionCycle;
            try
            {
                var target = new WorldTarget();
                if (!target.IsCurrent() || !DungeonRegistryState.TryCapture(target.Save, out var capture) ||
                    !TryGetSession(ActorOperationSessionRole.Host, out var binding)) return false;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                EnsureSequenceBinding(binding);
                if (!BindWorld(target) || lastSentSequence == ulong.MaxValue || !isStillReady() ||
                    !capture.IsStillCurrent() || !IsBaselineContextCurrent(target, binding, cycle, subscription)) return false;
                ulong sequence = lastSentSequence + 1;
                if (!DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        sequence, capture.GlobalSeed, capture.SavedGlobalSeed, capture.Floors, out var frozen)) return false;
                var previous = ReceiverBaselineLifetimeToken;
                var lifetime = PrepareBaselineLifetime(target, binding, cycle, subscription, out _);
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || !IsCurrentSession(binding) ||
                    !isStillReady() || !IsCurrentSession(binding) || !DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                    !capture.IsStillCurrent() ||
                    !IsBaselineContextCurrent(target, binding, cycle, subscription) ||
                    lastSentSequence != sequence - 1 || !lifetime.IsCurrent(this) ||
                    (previous != null && !ReferenceEquals(receiverBaselineLifetime, previous))) return false;
                // No callbacks between reserving the shared sequence and offer
                // publication. Targeted capture does not consume periodic dirt.
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return false;
                lastSentSequence = sequence;
                receiverBaselineLifetime = lifetime;
                payload = frozen;
                return true;
            }
            catch (Exception ex) { Warn("Dungeon receiver baseline capture deferred: " + ex.Message); return false; }
            finally { sendingRegistry = false; }
        }

        /// <summary>
        /// Certifies only immediate, complete saved-registry publication. Loaded
        /// floors and failed readiness stay pending at the coordinator, not here.
        /// </summary>
        internal DungeonBaselineApplyResult TryApplyReceiverBaseline(CSteamID sender, byte[] payload,
            Func<bool> isStillReady)
        {
            if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() || isStillReady == null || payload == null ||
                payload.Length < DungeonSnapshotCodec.HeaderBytes ||
                payload.Length > DungeonSnapshotCodec.MaxPayloadBytes ||
                applyingRegistry || sendingRegistry || !IsStateReceiverReady ||
                !IsOnline || IsHost || !MainGame.game_started || GlobalRemoteApplyActive)
                return DungeonBaselineApplyResult.Rejected;
            applyingRegistry = true;
            object cycle = receiverCycle, subscription = StateReceiverSubscriptionCycle;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                var target = new WorldTarget();
                if (!target.CanPublish() || !DungeonRegistryState.TryCapture(target.Save, out var original) ||
                    !TryGetAuthorizedSender(sender, out var binding) ||
                    !DungeonSnapshotCodec.TryDecode(frozen, binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        out var snapshot)) return DungeonBaselineApplyResult.Rejected;
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return DungeonBaselineApplyResult.Rejected;
                EnsureSequenceBinding(binding);
                if (!BindWorld(target) || !isStillReady() || !original.IsStillCurrent() ||
                    !DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                    !IsBaselineContextCurrent(target, binding, cycle, subscription) || !target.CanPublish())
                    return DungeonBaselineApplyResult.Rejected;
                if (IsBaselineOvertaken(snapshot.Sequence))
                {
                    // A stale receipt only asks for a fresh offer. It is never
                    // installation evidence, including after a receiver reset.
                    if (!TryGetAuthorizedSender(sender, out var current) || !SameSession(current, binding) ||
                        !isStillReady() || !TryGetAuthorizedSender(sender, out current) || !SameSession(current, binding) ||
                        !DungeonSnapshotCodec.EnsureWireFieldCoverage() || !original.IsStillCurrent() || !target.CanPublish() ||
                        !IsBaselineContextCurrent(target, binding, cycle, subscription) ||
                        !IsBaselineOvertaken(snapshot.Sequence)) return DungeonBaselineApplyResult.Rejected;
                    return DungeonBaselineApplyResult.Stale;
                }
                if (!DungeonRegistryState.TryMaterialize(snapshot, out var replacement, out var prepared))
                    return DungeonBaselineApplyResult.Rejected;
                var previous = ReceiverBaselineLifetimeToken;
                var lifetime = PrepareBaselineLifetime(target, binding, cycle, subscription,
                    out var preparedNativeRelease, replacement, prepared.Identity);
                if (lifetime == null) return DungeonBaselineApplyResult.Rejected;
                var story = PrepareStoryProjection(target, binding, snapshot, replacement, prepared.Identity);
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage() ||
                    !TryGetAuthorizedSender(sender, out var authorized) || !SameSession(authorized, binding) ||
                    !isStillReady() || !TryGetAuthorizedSender(sender, out authorized) || !SameSession(authorized, binding) ||
                    !DungeonSnapshotCodec.EnsureWireFieldCoverage() || !original.IsStillCurrent() || !prepared.IsStillCurrent() ||
                    !IsBaselineContextCurrent(target, binding, cycle, subscription) || !target.CanPublish() ||
                    IsBaselineOvertaken(snapshot.Sequence) || !lifetime.IsCurrent(this) ||
                    (previous != null && !ReferenceEquals(receiverBaselineLifetime, previous)))
                    return DungeonBaselineApplyResult.Rejected;
                // Detached identities and complete values are rechecked after
                // constructors, authentication and caller readiness callbacks.
                if (!DungeonSnapshotCodec.EnsureWireFieldCoverage()) return DungeonBaselineApplyResult.Rejected;
                target.Save.dungeons = replacement;
                target.Save.dungeon_seed = snapshot.GlobalSeed;
                lastAppliedSequence = snapshot.Sequence;
                installedStoryProjection = story;
                pending = null;
                lifetime.RetainPublication(replacement, prepared.Identity, preparedNativeRelease);
                receiverBaselineLifetime = lifetime;
                return DungeonBaselineApplyResult.Applied;
            }
            catch (Exception ex)
            {
                Warn("Dungeon receiver baseline publication deferred: " + ex.Message);
                return DungeonBaselineApplyResult.Rejected;
            }
            finally { applyingRegistry = false; }
        }

        private bool IsBaselineOvertaken(ulong sequence) => sequence <= lastAppliedSequence ||
            (pending != null && pending.Target.IsCurrent() && SameSession(pending.Binding, sequenceBinding) &&
             sequence <= pending.Snapshot.Sequence);
    }
}
