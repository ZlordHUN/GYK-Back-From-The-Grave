using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Send diagnostics: rate limits and the last stage a send reached.
        private float nextStaleSendTicketLogAt;
        private float nextForcedSendFailureLogAt;
        private string snapshotSendStage;

        partial void TryResumeDeferredNestedChestDepositFromUpdate();

        private const float SnapshotRetryDelaySeconds = 0.5f;

        private SnapshotSendTicket latestSnapshotSendTicket = new SnapshotSendTicket();
        private SnapshotSendTicket pendingSnapshotSendTicket;
        private object latestSnapshotUpdateTick;
        private float nextSnapshotAttemptAt;
        private bool snapshotSequenceExhaustionReported;

        private sealed class SnapshotUpdateTick
        {
            internal object Identity;
            internal object Lifecycle;
            internal object SubscriptionCycle;
            internal OnlineCoopManager Online;
            internal bool OnlineIsHost;
            internal bool OnlineEnabled;
            internal SteamP2PManager Transport;
            internal ReliableTransport Reliable;
            internal SteamLobbyManager Lobby;
            internal ActorOperationSessionBinding Session;
            internal bool HasSession;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject Player;
            internal bool SyncEnabled;
            internal bool ApplyingRemote;
            internal bool GameStarted;
            internal ulong CharacterSessionGeneration;
        }

        private sealed class SnapshotSendTicket
        {
            internal SnapshotUpdateTick OwnerContext;
            internal bool ForceSend;
            internal bool ForceFullSnapshot;
        }

        private sealed class SnapshotReliableDispatchProof
        {
            internal byte[] Payload;
            internal byte[] PayloadBytes;
            internal uint Sequence;
            internal ulong OriginSteamId;
            internal ActorOperationSessionBinding Session;
            internal LocalOperationAuthority LocalAuthority;
            internal SnapshotReceiveLease ReceiveLease;
        }

        // A v2 snapshot can wait behind route negotiation after its producer
        // invocation and update tick have ended. Retain one immutable proof per
        // exact payload so deferred dispatch still checks the original session,
        // world and character while preserving reliable snapshot order.
        private readonly ConditionalWeakTable<byte[], SnapshotReliableDispatchProof>
            snapshotReliableDispatchProofs =
                new ConditionalWeakTable<byte[], SnapshotReliableDispatchProof>();

        private sealed class SnapshotMutationWgoPin
        {
            internal WorldGameObject Target;
            internal long UniqueId;
            internal string ObjId;
            internal string CustomTag;
            internal bool IsRemoved;
            internal bool IsPlayer;
            internal Item Data;
            internal List<Item> Inventory;
            internal List<Item> SecondaryInventory;
            internal bool UsesPosition;
            internal Transform Transform;
            internal Vector3 Position;
            internal bool RequireRegistration;
        }

        private sealed class SnapshotMutationItemMembershipPin
        {
            internal Item Root;
            internal Item Target;
            internal readonly List<SnapshotMutationItemMembershipStep> Steps =
                new List<SnapshotMutationItemMembershipStep>();
        }

        private sealed class SnapshotMutationItemMembershipStep
        {
            internal Item Parent;
            internal List<Item> Items;
            internal bool Secondary;
            internal Item Child;
        }

        private sealed class SnapshotMutationItemReferenceComparer :
            IEqualityComparer<Item>
        {
            internal static readonly SnapshotMutationItemReferenceComparer Instance =
                new SnapshotMutationItemReferenceComparer();

            public bool Equals(Item left, Item right) => ReferenceEquals(left, right);

            public int GetHashCode(Item value) => ReferenceEquals(value, null)
                ? 0
                : RuntimeHelpers.GetHashCode(value);
        }

        private sealed class SnapshotMutationContext
        {
            internal SnapshotUpdateTick Tick;
            internal bool Invalid;
            internal bool RegistryCaptured;
            internal WGORegistry Registry;
            internal long RegistryRevision;
            internal List<WorldGameObject> RegistrySnapshot;
            internal Item ArgumentData;
            internal List<Item> ArgumentInventory;
            internal List<Item> ArgumentSecondaryInventory;
            internal Item PlayerData;
            internal List<Item> PlayerInventory;
            internal List<Item> PlayerSecondaryInventory;
            internal SnapshotMutationWgoPin ArgumentWgo;
            internal SnapshotMutationWgoPin ResolvedOwner;
            internal SnapshotMutationItemMembershipPin PersonalItemMembership;
            internal SnapshotMutationItemMembershipPin ResolvedOwnerMembership;
            internal bool PersonalOwnershipAtEntry;
        }

        private SnapshotUpdateTick BeginSnapshotUpdateTick()
        {
            SnapshotUpdateTick tick = CaptureSnapshotUpdateContext();
            latestSnapshotUpdateTick = tick.Identity;
            return tick;
        }

        private SnapshotUpdateTick CaptureSnapshotUpdateContext()
        {
            var tick = new SnapshotUpdateTick
            {
                Identity = new object(),
                Lifecycle = inventorySyncLifecycleIncarnation,
                SubscriptionCycle = receiverSubscriptionCycle,
                Online = OnlineCoopManager.Instance,
                Transport = SteamP2PManager.Instance,
                Lobby = SteamLobbyManager.Instance,
                Game = MainGame.me,
                SyncEnabled = isSyncEnabled,
                ApplyingRemote = isApplyingRemote,
                GameStarted = MainGame.game_started,
                CharacterSessionGeneration = SteamIdCharacterResolver.SessionGeneration
            };
            tick.OnlineIsHost = tick.Online != null && tick.Online.IsHost;
            tick.OnlineEnabled = tick.Online != null && tick.Online.IsOnlineCoopEnabled;
            tick.Reliable = tick.Transport?.Reliable;
            tick.Save = tick.Game?.save;
            tick.WorldRoot = tick.Game?.world_root;
            tick.Player = tick.Game?.player;
            if (tick.Transport != null)
                tick.HasSession = tick.Transport.TryCaptureStateReceiverSessionBinding(
                    out tick.Session);
            return tick;
        }

        private bool IsSnapshotUpdateTickCurrent(
            SnapshotUpdateTick tick,
            bool requireLatest = true)
        {
            if (tick == null ||
                (requireLatest &&
                 !ReferenceEquals(latestSnapshotUpdateTick, tick.Identity)) ||
                !ReferenceEquals(inventorySyncLifecycleIncarnation, tick.Lifecycle) ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                !isActiveAndEnabled ||
                isSyncEnabled != tick.SyncEnabled ||
                isApplyingRemote != tick.ApplyingRemote ||
                MainGame.game_started != tick.GameStarted ||
                !ReferenceEquals(OnlineCoopManager.Instance, tick.Online) ||
                (tick.Online != null &&
                    (tick.Online.IsHost != tick.OnlineIsHost ||
                     tick.Online.IsOnlineCoopEnabled != tick.OnlineEnabled)) ||
                !ReferenceEquals(SteamP2PManager.Instance, tick.Transport) ||
                !ReferenceEquals(tick.Transport?.Reliable, tick.Reliable) ||
                !ReferenceEquals(SteamLobbyManager.Instance, tick.Lobby) ||
                !ReferenceEquals(receiverSubscriptionCycle, tick.SubscriptionCycle) ||
                !ReferenceEquals(receiverSubscriptionTransport, tick.Transport) ||
                !ReferenceEquals(MainGame.me, tick.Game) ||
                !ReferenceEquals(MainGame.me?.save, tick.Save) ||
                !ReferenceEquals(MainGame.me?.world_root, tick.WorldRoot) ||
                !ReferenceEquals(MainGame.me?.player, tick.Player) ||
                SteamIdCharacterResolver.SessionGeneration !=
                    tick.CharacterSessionGeneration)
                return false;

            if (tick.Transport == null)
                return !tick.HasSession;

            bool hasCurrentSession =
                tick.Transport.TryCaptureStateReceiverSessionBinding(
                    out ActorOperationSessionBinding currentSession);
            return tick.HasSession
                ? hasCurrentSession && ReferenceEquals(currentSession, tick.Session)
                : !hasCurrentSession;
        }

        private SnapshotMutationContext CaptureSnapshotMutationContext(
            WorldGameObject wgo,
            Item data)
        {
            SnapshotUpdateTick tick = CaptureSnapshotUpdateContext();
            var context = new SnapshotMutationContext
            {
                Tick = tick,
                ArgumentData = data,
                ArgumentInventory = data?.inventory,
                ArgumentSecondaryInventory = data?.secondary_inventory,
                PlayerData = tick.Player?.data,
                PlayerInventory = tick.Player?.data?.inventory,
                PlayerSecondaryInventory = tick.Player?.data?.secondary_inventory
            };
            if (data != null)
            {
                context.PersonalOwnershipAtEntry = TryCaptureSnapshotMutationItemMembership(
                    context.PlayerData, data, out context.PersonalItemMembership);
            }
            if (!ReferenceEquals(wgo, null))
            {
                if (wgo == null)
                    context.Invalid = true;
                else
                {
                    context.ArgumentWgo = CaptureSnapshotMutationWgoPin(wgo);
                    if (context.ArgumentWgo == null)
                        context.Invalid = true;
                }
            }

            WGORegistry registry = WGORegistry.Instance;
            context.Registry = registry;
            context.RegistryCaptured = true;
            if (registry != null)
            {
                List<WorldGameObject> snapshot = registry.SnapshotAll();
                long revision = registry.Revision;
                context.RegistrySnapshot = snapshot;
                context.RegistryRevision = revision;
                if (!ReferenceEquals(WGORegistry.Instance, registry) ||
                    !registry.IsCurrentRevision(revision) ||
                    !registry.IsCurrentSnapshot(snapshot))
                    context.Invalid = true;
                if (context.ArgumentWgo != null)
                    context.ArgumentWgo.RequireRegistration =
                        registry.IsCurrentRegistration(
                            context.ArgumentWgo.Target,
                            context.ArgumentWgo.UniqueId);
            }

            if (data != null && !context.PersonalOwnershipAtEntry &&
                context.Registry != null && context.RegistrySnapshot != null &&
                !TryFindSnapshotMutationOwner(context, data, out _))
                context.Invalid = true;

            if (!IsSnapshotMutationContextPassiveCurrent(context))
                context.Invalid = true;
            return context;
        }

        private static SnapshotMutationWgoPin CaptureSnapshotMutationWgoPin(
            WorldGameObject wgo)
        {
            if (ReferenceEquals(wgo, null) || wgo == null) return null;
            // Pin managed identity and the Item/list roots before any Unity
            // transform/position access, so a callback cannot make this hook
            // adopt a replacement target tree.
            long uniqueId = wgo.unique_id;
            string objId = wgo.obj_id ?? string.Empty;
            string customTag = wgo.custom_tag ?? string.Empty;
            bool isRemoved = wgo.is_removed;
            bool isPlayer = wgo.is_player;
            Item data = wgo.data;
            List<Item> inventory = data?.inventory;
            List<Item> secondaryInventory = data?.secondary_inventory;
            bool usesPosition = uniqueId <= 0L && string.IsNullOrEmpty(customTag);
            Transform transform = usesPosition ? wgo.transform : null;
            Vector3 position = usesPosition && !ReferenceEquals(transform, null)
                ? transform.position
                : default;
            var pin = new SnapshotMutationWgoPin
            {
                Target = wgo,
                UniqueId = uniqueId,
                ObjId = objId,
                CustomTag = customTag,
                IsRemoved = isRemoved,
                IsPlayer = isPlayer,
                Data = data,
                Inventory = inventory,
                SecondaryInventory = secondaryInventory,
                UsesPosition = usesPosition,
                Transform = usesPosition ? transform : null,
                Position = position
            };
            return IsSnapshotMutationWgoPinRootsCurrent(null, pin) ? pin : null;
        }

        private bool IsSnapshotMutationWgoPinCurrent(
            SnapshotMutationContext context,
            SnapshotMutationWgoPin pin)
        {
            if (pin == null) return true;
            if (!IsSnapshotMutationWgoPinRootsCurrent(context, pin))
                return false;
            if (!pin.UsesPosition) return true;
            Transform transform = pin.Target.transform;
            return ReferenceEquals(transform, pin.Transform) &&
                !ReferenceEquals(transform, null) && transform.position == pin.Position;
        }

        private static bool IsSnapshotMutationWgoPinRootsCurrent(
            SnapshotMutationContext context,
            SnapshotMutationWgoPin pin)
        {
            if (pin == null) return true;
            WorldGameObject target = pin.Target;
            if (ReferenceEquals(target, null) || target == null ||
                target.unique_id != pin.UniqueId ||
                !string.Equals(target.obj_id ?? string.Empty, pin.ObjId,
                    StringComparison.Ordinal) ||
                !string.Equals(target.custom_tag ?? string.Empty, pin.CustomTag,
                    StringComparison.Ordinal) ||
                target.is_removed != pin.IsRemoved ||
                target.is_player != pin.IsPlayer ||
                !ReferenceEquals(target.data, pin.Data) ||
                !ReferenceEquals(pin.Data?.inventory, pin.Inventory) ||
                !ReferenceEquals(pin.Data?.secondary_inventory,
                    pin.SecondaryInventory))
                return false;
            if (pin.RequireRegistration &&
                (context.Registry == null ||
                 !context.Registry.IsCurrentRegistration(target, pin.UniqueId)))
                return false;
            return true;
        }

        private bool IsSnapshotMutationContextPassiveCurrent(
            SnapshotMutationContext context)
        {
            if (context == null || context.Invalid ||
                !IsSnapshotUpdateTickCurrent(context.Tick, requireLatest: false) ||
                !ReferenceEquals(context.Tick.Player?.data, context.PlayerData) ||
                !ReferenceEquals(context.PlayerData?.inventory, context.PlayerInventory) ||
                !ReferenceEquals(context.PlayerData?.secondary_inventory,
                    context.PlayerSecondaryInventory) ||
                !ReferenceEquals(context.ArgumentData?.inventory,
                    context.ArgumentInventory) ||
                !ReferenceEquals(context.ArgumentData?.secondary_inventory,
                    context.ArgumentSecondaryInventory) ||
                (context.PersonalItemMembership != null &&
                 !IsSnapshotMutationItemMembershipCurrent(
                     context.PersonalItemMembership)) ||
                (context.ResolvedOwnerMembership != null &&
                 !IsSnapshotMutationItemMembershipCurrent(
                     context.ResolvedOwnerMembership)) ||
                (context.ResolvedOwnerMembership != null &&
                 (context.ResolvedOwner == null ||
                  !ReferenceEquals(context.ResolvedOwner.Data,
                      context.ResolvedOwnerMembership.Root))) ||
                !ReferenceEquals(WGORegistry.Instance, context.Registry))
                return false;
            if (context.RegistryCaptured && context.Registry != null &&
                (context.Registry.Revision != context.RegistryRevision ||
                 !context.Registry.IsCurrentRevision(context.RegistryRevision) ||
                 !context.Registry.IsCurrentSnapshot(context.RegistrySnapshot)))
                return false;
            if (!IsSnapshotMutationWgoPinCurrent(context, context.ArgumentWgo) ||
                !IsSnapshotMutationWgoPinCurrent(context, context.ResolvedOwner))
                return false;
            // Recheck lifecycle and original managed roots after positional
            // Unity reads before permitting dirty-key or ticket publication.
            return IsSnapshotUpdateTickCurrent(context.Tick, requireLatest: false) &&
                ReferenceEquals(context.Tick.Player?.data, context.PlayerData) &&
                ReferenceEquals(context.PlayerData?.inventory, context.PlayerInventory) &&
                ReferenceEquals(context.PlayerData?.secondary_inventory,
                    context.PlayerSecondaryInventory) &&
                ReferenceEquals(context.ArgumentData?.inventory,
                    context.ArgumentInventory) &&
                ReferenceEquals(context.ArgumentData?.secondary_inventory,
                    context.ArgumentSecondaryInventory) &&
                (context.PersonalItemMembership == null ||
                 IsSnapshotMutationItemMembershipCurrent(
                     context.PersonalItemMembership)) &&
                (context.ResolvedOwnerMembership == null ||
                 IsSnapshotMutationItemMembershipCurrent(
                     context.ResolvedOwnerMembership)) &&
                (context.ResolvedOwnerMembership == null ||
                 (context.ResolvedOwner != null &&
                  ReferenceEquals(context.ResolvedOwner.Data,
                      context.ResolvedOwnerMembership.Root))) &&
                ReferenceEquals(WGORegistry.Instance, context.Registry) &&
                (!context.RegistryCaptured || context.Registry == null ||
                 (context.Registry.Revision == context.RegistryRevision &&
                  context.Registry.IsCurrentRevision(context.RegistryRevision) &&
                  context.Registry.IsCurrentSnapshot(context.RegistrySnapshot))) &&
                IsSnapshotMutationWgoPinRootsCurrent(context, context.ArgumentWgo) &&
                IsSnapshotMutationWgoPinRootsCurrent(context, context.ResolvedOwner);
        }

        private bool TryFindSnapshotMutationOwner(
            SnapshotMutationContext context,
            Item data,
            out SnapshotMutationWgoPin ownerPin)
        {
            ownerPin = null;
            if (context?.Registry == null || context.RegistrySnapshot == null ||
                !IsSnapshotMutationContextPassiveCurrent(context))
                return false;

            SnapshotMutationWgoPin capturedOwner = null;
            SnapshotMutationItemMembershipPin capturedMembership = null;
            List<WorldGameObject> snapshot = context.RegistrySnapshot;
            for (int index = 0; index < snapshot.Count; index++)
            {
                WorldGameObject candidate = snapshot[index];
                if (ReferenceEquals(candidate, null)) continue;
                Item root = candidate.data;
                List<Item> inventory = root?.inventory;
                List<Item> secondary = root?.secondary_inventory;
                if (!ReferenceEquals(candidate.data, root) ||
                    !ReferenceEquals(root?.inventory, inventory) ||
                    !ReferenceEquals(root?.secondary_inventory, secondary) ||
                    !IsSnapshotMutationContextPassiveCurrent(context))
                    return false;

                bool foundMembership = TryCaptureSnapshotMutationItemMembership(
                    root, data, out SnapshotMutationItemMembershipPin membership);
                if (!IsSnapshotMutationContextPassiveCurrent(context) ||
                    !ReferenceEquals(candidate.data, root) ||
                    !ReferenceEquals(root?.inventory, inventory) ||
                    !ReferenceEquals(root?.secondary_inventory, secondary))
                    return false;
                if (!foundMembership)
                {
                    continue;
                }
                if (!IsSnapshotMutationItemMembershipCurrent(membership) ||
                    !IsSnapshotMutationContextPassiveCurrent(context))
                    return false;

                SnapshotMutationWgoPin pin = CaptureSnapshotMutationWgoPin(candidate);
                if (pin == null || !ReferenceEquals(pin.Data, membership.Root) ||
                    !ReferenceEquals(candidate.data, root) ||
                    !ReferenceEquals(root?.inventory, inventory) ||
                    !ReferenceEquals(root?.secondary_inventory, secondary))
                    return false;
                pin.RequireRegistration = true;
                if (!IsSnapshotMutationWgoPinCurrent(context, pin) ||
                    !context.Registry.IsCurrentRegistration(candidate, pin.UniqueId) ||
                    !IsSnapshotMutationItemMembershipCurrent(membership) ||
                    !IsSnapshotMutationWgoPinCurrent(context, pin) ||
                    !IsSnapshotMutationContextPassiveCurrent(context))
                    return false;
                if (capturedOwner != null &&
                    !ReferenceEquals(capturedOwner.Target, candidate))
                    return false;
                capturedOwner = pin;
                capturedMembership = membership;
            }
            context.ResolvedOwner = capturedOwner;
            context.ResolvedOwnerMembership = capturedMembership;
            ownerPin = capturedOwner;
            return IsSnapshotMutationContextPassiveCurrent(context);
        }

        private static bool TryCaptureSnapshotMutationItemMembership(
            Item root,
            Item target,
            out SnapshotMutationItemMembershipPin pin)
        {
            pin = null;
            if (root == null || target == null)
                return false;
            var candidate = new SnapshotMutationItemMembershipPin
            {
                Root = root,
                Target = target
            };
            if (ReferenceEquals(root, target))
            {
                pin = candidate;
                return true;
            }

            var visited = new HashSet<Item>(SnapshotMutationItemReferenceComparer.Instance);
            if (!CaptureSnapshotMutationItemPath(
                    root, target, 0, visited, candidate.Steps))
                return false;
            pin = candidate;
            return true;
        }

        private static bool CaptureSnapshotMutationItemPath(
            Item parent,
            Item target,
            int depth,
            HashSet<Item> visited,
            List<SnapshotMutationItemMembershipStep> steps)
        {
            if (parent == null || target == null || depth > 4 ||
                !visited.Add(parent))
                return false;
            return CaptureSnapshotMutationItemPathInList(
                       parent, parent.inventory, secondary: false,
                       target, depth, visited, steps) ||
                CaptureSnapshotMutationItemPathInList(
                       parent, parent.secondary_inventory, secondary: true,
                       target, depth, visited, steps);
        }

        private static bool CaptureSnapshotMutationItemPathInList(
            Item parent,
            List<Item> items,
            bool secondary,
            Item target,
            int depth,
            HashSet<Item> visited,
            List<SnapshotMutationItemMembershipStep> steps)
        {
            if (items == null)
                return false;
            for (int index = 0; index < items.Count; index++)
            {
                Item child = items[index];
                if (child == null)
                    continue;
                steps.Add(new SnapshotMutationItemMembershipStep
                {
                    Parent = parent,
                    Items = items,
                    Secondary = secondary,
                    Child = child
                });
                if (ReferenceEquals(child, target) ||
                    CaptureSnapshotMutationItemPath(
                        child, target, depth + 1, visited, steps))
                    return true;
                steps.RemoveAt(steps.Count - 1);
            }
            return false;
        }

        private static bool IsSnapshotMutationItemMembershipCurrent(
            SnapshotMutationItemMembershipPin pin)
        {
            if (pin == null || pin.Root == null || pin.Target == null)
                return false;
            Item parent = pin.Root;
            for (int index = 0; index < pin.Steps.Count; index++)
            {
                SnapshotMutationItemMembershipStep step = pin.Steps[index];
                if (!ReferenceEquals(step.Parent, parent))
                    return false;
                List<Item> currentItems = step.Secondary
                    ? parent.secondary_inventory
                    : parent.inventory;
                if (!ReferenceEquals(currentItems, step.Items) || currentItems == null)
                    return false;
                bool foundChild = false;
                for (int childIndex = 0; childIndex < currentItems.Count; childIndex++)
                    if (ReferenceEquals(currentItems[childIndex], step.Child))
                    {
                        foundChild = true;
                        break;
                    }
                if (!foundChild)
                    return false;
                parent = step.Child;
            }
            return ReferenceEquals(parent, pin.Target);
        }

        internal void NotifyInventoryMutated(WorldGameObject wgo, bool force = false)
        {
            if (!isSyncEnabled || isApplyingRemote)
                return;
            SnapshotMutationContext context = CaptureSnapshotMutationContext(wgo, null);
            Func<bool> isCurrent = () => IsSnapshotMutationContextPassiveCurrent(context);
            if (!isCurrent() || !CanUseInventoryState() || !isCurrent())
                return;

            bool isLocalPlayer = IsLocalPlayerWgo(wgo);
            if (!isCurrent()) return;
            if (isLocalPlayer)
            {
                MarkPersonalInventoryCheckpointDirty(isCurrent: isCurrent);
                if (isCurrent())
                    QueueLocalChestPanelRefresh(context.Tick);
                return;
            }

            SnapshotMutationWgoPin pin = context.ArgumentWgo;
            if (!ReferenceEquals(wgo, null))
            {
                if (pin == null || !pin.RequireRegistration ||
                    context.Registry == null ||
                    !context.Registry.IsCurrentRegistration(wgo, pin.UniqueId) ||
                    !isCurrent() || !ShouldSyncWgo(wgo) || !isCurrent())
                    return;
                pin.RequireRegistration = true;
                if (!IsSnapshotMutationWgoPinCurrent(context, pin)) return;
            }

            bool shouldSendV2 = MarkSnapshotMutationKey(
                context, pin, isLocalPlayer: false);
            if (!isCurrent() || !shouldSendV2) return;
            // A forced notice sends now, but only what changed. A full
            // snapshot here put every container in the world on the wire
            // (about 155 KB with bodies in the graves) each time a body went
            // onto or off a table or a craft started on one, and the other
            // games stalled for over half a second applying it.
            SendImmediateSnapshot(
                force,
                forceFullSnapshot: false,
                updateTick: context.Tick,
                allowNonLatestUpdateTick: true,
                callerIsCurrent: isCurrent);
        }

        internal void NotifyInventoryDataMutated(Item data, bool force = false)
        {
            if (!isSyncEnabled || isApplyingRemote || data == null)
                return;
            SnapshotMutationContext context = CaptureSnapshotMutationContext(null, data);
            Func<bool> isCurrent = () => IsSnapshotMutationContextPassiveCurrent(context);
            if (!isCurrent() || !CanUseInventoryState() || !isCurrent())
                return;

            bool isPersonal = JoinerProfileManager.IsOwnedByLocalPlayer(data);
            if (!isCurrent() || isPersonal != context.PersonalOwnershipAtEntry)
                return;
            if (isPersonal)
            {
                MarkPersonalInventoryCheckpointDirty(isCurrent: isCurrent);
                if (isCurrent())
                    QueueLocalChestPanelRefresh(context.Tick);
                return;
            }

            SnapshotMutationWgoPin ownerPin = context.ResolvedOwner;
            if (ownerPin != null &&
                (!ShouldSyncWgo(ownerPin.Target) ||
                 !isCurrent() ||
                 !IsSnapshotMutationWgoPinCurrent(context, ownerPin)))
                return;

            bool shouldSendV2 = MarkSnapshotMutationKey(
                context, ownerPin, isLocalPlayer: false);
            if (!isCurrent() || !shouldSendV2) return;
            // Sends now, only what changed (see NotifyInventoryMutated).
            SendImmediateSnapshot(
                force,
                forceFullSnapshot: false,
                updateTick: context.Tick,
                allowNonLatestUpdateTick: true,
                callerIsCurrent: isCurrent);
        }

        private bool MarkSnapshotMutationKey(
            SnapshotMutationContext context,
            SnapshotMutationWgoPin pin,
            bool isLocalPlayer)
        {
            OnlineCoopManager online = context?.Tick?.Online;
            if (context == null || pin == null || online == null || online.IsHost ||
                !pin.RequireRegistration ||
                !IsSnapshotMutationContextPassiveCurrent(context) ||
                !IsSnapshotMutationWgoPinCurrent(context, pin))
                return true;

            // The native/local-character resolver is callback-capable. Use its
            // answer only after the original hook-entry context is revalidated.
            bool currentLocalPlayer = IsLocalPlayerWgo(pin.Target);
            if (!IsSnapshotMutationContextPassiveCurrent(context) || currentLocalPlayer)
                return true;
            string key = BuildWgoKey(
                isLocalPlayer,
                pin.UniqueId,
                pin.ObjId,
                pin.CustomTag,
                pin.Position);
            if (string.IsNullOrEmpty(key) ||
                !IsSnapshotMutationContextPassiveCurrent(context))
                return true;

            ulong pendingGeneration = 0UL;
            bool hadPendingGeneration = locallyMutatedWgoKeys.Contains(key) &&
                locallyMutatedWgoKeyGenerations.TryGetValue(
                    key, out pendingGeneration);
            Func<bool> targetCurrent = () =>
                IsSnapshotMutationContextPassiveCurrent(context) &&
                IsSnapshotMutationWgoPinCurrent(context, pin);
            OrdinaryChestTargetClassification chestClassification =
                ClassifyHostOwnedOrdinaryCampaignChestTarget(
                    pin.Target, targetCurrent,
                    out NativeWgoIdResolver.Binding chestTargetBinding);
            if (!targetCurrent())
                return true;

            if (chestClassification ==
                OrdinaryChestTargetClassification.HostOwnedOrdinaryChest)
            {
                // Retire only the exact outstanding generation observed before
                // the callback-capable classification. A reentrant unrelated
                // edit or same-key replacement gets a newer generation and is
                // left intact for the normal send/baseline path.
                if (hadPendingGeneration && targetCurrent() &&
                    NativeWgoIdResolver.IsCurrentTarget(
                        chestTargetBinding, pin.Target) &&
                    targetCurrent() &&
                    locallyMutatedWgoKeyGenerations.TryGetValue(
                        key, out ulong currentGeneration) &&
                    currentGeneration == pendingGeneration)
                {
                    locallyMutatedWgoKeys.Remove(key);
                    locallyMutatedWgoKeyGenerations.Remove(key);
                }
                return false;
            }
            if (chestClassification ==
                OrdinaryChestTargetClassification.Uncertain)
                return false;

            MarkLocallyMutatedKey(key);
            return true;
        }

        private void MarkLocallyMutatedKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return;
            locallyMutatedWgoKeys.Add(key);
            nextLocalMutationGeneration++;
            if (nextLocalMutationGeneration == 0UL)
                nextLocalMutationGeneration++;
            locallyMutatedWgoKeyGenerations[key] = nextLocalMutationGeneration;
        }

        private SnapshotSendTicket SetPendingSnapshotSendTicket(
            SnapshotUpdateTick ownerContext = null,
            bool forceSend = false,
            bool forceFullSnapshot = false,
            Func<bool> isCurrent = null)
        {
            SnapshotSendTicket prior = pendingSnapshotSendTicket;
            if (IsSnapshotSendTicketCurrent(prior))
            {
                forceSend |= prior.ForceSend;
                forceFullSnapshot |= prior.ForceFullSnapshot;
            }
            forceSend |= forceFullSnapshot;
            SnapshotUpdateTick capturedOwner = ownerContext ?? CaptureSnapshotUpdateContext();
            if (isCurrent != null && !isCurrent())
                return null;
            var ticket = new SnapshotSendTicket
            {
                OwnerContext = capturedOwner,
                ForceSend = forceSend,
                ForceFullSnapshot = forceFullSnapshot
            };
            latestSnapshotSendTicket = ticket;
            pendingSnapshotSendTicket = ticket;
            hasPendingImmediateSend = true;
            return ticket;
        }

        private bool IsSnapshotSendTicketCurrent(SnapshotSendTicket ticket)
        {
            return ticket != null &&
                ReferenceEquals(latestSnapshotSendTicket, ticket) &&
                IsSnapshotUpdateTickCurrent(ticket.OwnerContext, requireLatest: false);
        }

        private bool CanReissueSnapshotSendTicketAfterSubscriptionRenewal(
            SnapshotSendTicket staleTicket,
            SnapshotUpdateTick currentTick)
        {
            SnapshotUpdateTick stale = staleTicket?.OwnerContext;
            return staleTicket != null && stale != null && currentTick != null &&
                stale.SubscriptionCycle != null && currentTick.SubscriptionCycle != null &&
                !ReferenceEquals(stale.SubscriptionCycle, currentTick.SubscriptionCycle) &&
                ReferenceEquals(stale.Lifecycle, currentTick.Lifecycle) &&
                ReferenceEquals(stale.Online, currentTick.Online) &&
                stale.OnlineIsHost == currentTick.OnlineIsHost &&
                stale.OnlineEnabled == currentTick.OnlineEnabled &&
                ReferenceEquals(stale.Transport, currentTick.Transport) &&
                ReferenceEquals(stale.Reliable, currentTick.Reliable) &&
                ReferenceEquals(stale.Lobby, currentTick.Lobby) &&
                stale.HasSession == currentTick.HasSession &&
                (!stale.HasSession || ReferenceEquals(stale.Session, currentTick.Session)) &&
                ReferenceEquals(stale.Game, currentTick.Game) &&
                ReferenceEquals(stale.Save, currentTick.Save) &&
                ReferenceEquals(stale.WorldRoot, currentTick.WorldRoot) &&
                ReferenceEquals(stale.Player, currentTick.Player) &&
                stale.SyncEnabled && currentTick.SyncEnabled &&
                stale.ApplyingRemote == currentTick.ApplyingRemote &&
                stale.GameStarted == currentTick.GameStarted &&
                stale.CharacterSessionGeneration == currentTick.CharacterSessionGeneration &&
                IsSnapshotUpdateTickCurrent(currentTick);
        }

        private SnapshotSendTicket ReissueSnapshotSendTicket(
            SnapshotSendTicket staleTicket,
            SnapshotUpdateTick currentTick)
        {
            if (!CanReissueSnapshotSendTicketAfterSubscriptionRenewal(
                    staleTicket,
                    currentTick))
                return null;

            // The old ticket is stale and is never resumed. Carry only its user
            // intent into a distinct ticket owned by the renewed subscription.
            return SetPendingSnapshotSendTicket(
                currentTick,
                staleTicket.ForceSend,
                staleTicket.ForceFullSnapshot);
        }

        // A ticket whose owner context changed can never become current again.
        // Left pending, it blocked every later send for the session, and on a
        // client it also held every host snapshot behind a "pending local
        // change" (live 12-03: a body put on the autopsy table never reached
        // the other player). Carry its intent to a ticket owned by this tick
        // when the role and session are unchanged (and a client already has
        // the host baseline); otherwise drop it. Dirty keys and fingerprints
        // still drive the next periodic send.
        private SnapshotSendTicket ReplaceStaleSnapshotSendTicket(
            SnapshotSendTicket staleTicket,
            SnapshotUpdateTick currentTick)
        {
            if (staleTicket == null || currentTick == null ||
                !IsSnapshotUpdateTickCurrent(currentTick))
                return null;
            SnapshotUpdateTick owner = staleTicket.OwnerContext;
            float now = Time.realtimeSinceStartup;
            if (now >= nextStaleSendTicketLogAt)
            {
                nextStaleSendTicketLogAt = now + 10f;
                CoopMod.Logger.LogWarning(
                    "[InventorySync] A pending inventory send went stale (" +
                    DescribeStaleSnapshotUpdateTick(owner) + "); replacing it.");
            }
            bool carry = owner != null &&
                ReferenceEquals(owner.Online, currentTick.Online) &&
                owner.OnlineIsHost == currentTick.OnlineIsHost &&
                owner.HasSession == currentTick.HasSession &&
                ReferenceEquals(owner.Session, currentTick.Session) &&
                (currentTick.OnlineIsHost || hasHostBaseline);
            if (carry)
                return SetPendingSnapshotSendTicket(
                    currentTick, staleTicket.ForceSend, staleTicket.ForceFullSnapshot);
            pendingSnapshotSendTicket = null;
            hasPendingImmediateSend = false;
            return null;
        }

        private string DescribeStaleSnapshotUpdateTick(SnapshotUpdateTick tick)
        {
            if (tick == null) return "no owner";
            if (!ReferenceEquals(inventorySyncLifecycleIncarnation, tick.Lifecycle)) return "sync lifecycle";
            if (isSyncEnabled != tick.SyncEnabled) return "sync enabled";
            if (isApplyingRemote != tick.ApplyingRemote) return "remote apply";
            if (MainGame.game_started != tick.GameStarted) return "game started";
            if (!ReferenceEquals(OnlineCoopManager.Instance, tick.Online)) return "online manager";
            if (tick.Online != null && tick.Online.IsHost != tick.OnlineIsHost) return "host role";
            if (tick.Online != null && tick.Online.IsOnlineCoopEnabled != tick.OnlineEnabled) return "online enabled";
            if (!ReferenceEquals(SteamP2PManager.Instance, tick.Transport)) return "transport";
            if (!ReferenceEquals(tick.Transport?.Reliable, tick.Reliable)) return "reliable channel";
            if (!ReferenceEquals(SteamLobbyManager.Instance, tick.Lobby)) return "lobby manager";
            if (!ReferenceEquals(receiverSubscriptionCycle, tick.SubscriptionCycle)) return "receiver subscription";
            if (!ReferenceEquals(receiverSubscriptionTransport, tick.Transport)) return "receiver transport";
            if (!ReferenceEquals(MainGame.me, tick.Game)) return "game";
            if (!ReferenceEquals(MainGame.me?.save, tick.Save)) return "save";
            if (!ReferenceEquals(MainGame.me?.world_root, tick.WorldRoot)) return "world root";
            if (!ReferenceEquals(MainGame.me?.player, tick.Player)) return "player";
            if (SteamIdCharacterResolver.SessionGeneration != tick.CharacterSessionGeneration) return "character session";
            return "session binding";
        }

        private void CompleteSnapshotSendTicket(SnapshotSendTicket ticket)
        {
            if (!IsSnapshotSendTicketCurrent(ticket))
                return;
            hasPendingImmediateSend = false;
            pendingSnapshotSendTicket = null;
            nextSnapshotAttemptAt = 0f;
        }

        private void ResetSnapshotSendState()
        {
            latestSnapshotSendTicket = new SnapshotSendTicket();
            pendingSnapshotSendTicket = null;
            hasPendingImmediateSend = false;
            latestSnapshotUpdateTick = new object();
            ClearLocalChestPanelRefresh();
            nextSnapshotAttemptAt = 0f;
            snapshotSequenceExhaustionReported = false;
        }

        internal void FlushNow()
        {
            SnapshotUpdateTick tick = BeginSnapshotUpdateTick();
            if (!isSyncEnabled || isApplyingRemote || !CanUseInventoryState() ||
                !IsSnapshotUpdateTickCurrent(tick))
                return;

            // Closing inventory UI still flushes immediately and bypasses the
            // duplicate fingerprint guard, but it is not a resync request. Keep
            // initial/join/critical forced snapshots full while sending only the
            // changed WGO/drop entries for this routine UI close.
            SendImmediateSnapshot(
                forceSend: true,
                forceFullSnapshot: false,
                updateTick: tick);
        }

        private void SendImmediateSnapshot(bool force)
        {
            SendImmediateSnapshot(force, forceFullSnapshot: force);
        }

        private void SendImmediateSnapshot(
            bool forceSend,
            bool forceFullSnapshot,
            SnapshotUpdateTick updateTick = null,
            bool allowNonLatestUpdateTick = false,
            Func<bool> callerIsCurrent = null)
        {
            if (capturingReceiverBaseline)
                return;
            if (updateTick != null && !IsSnapshotUpdateTickCurrent(
                    updateTick, requireLatest: !allowNonLatestUpdateTick) ||
                (callerIsCurrent != null && !callerIsCurrent()))
                return;

            float now = Time.realtimeSinceStartup;
            if (!forceSend && now - lastImmediateSendTime < 0.15f)
            {
                // A newer mutation owns the retry ticket; an older in-flight send
                // cannot clear it after a callback returns.
                if (hasPendingImmediateSend &&
                    pendingSnapshotSendTicket != null &&
                    !IsSnapshotSendTicketCurrent(pendingSnapshotSendTicket))
                    return;
                SetPendingSnapshotSendTicket(
                    updateTick ?? CaptureSnapshotUpdateContext(),
                    forceSend,
                    forceFullSnapshot,
                    callerIsCurrent);
                return;
            }

            if (hasPendingImmediateSend && pendingSnapshotSendTicket != null &&
                !IsSnapshotSendTicketCurrent(pendingSnapshotSendTicket))
                return;
            SnapshotSendTicket ticket = SetPendingSnapshotSendTicket(
                updateTick ?? CaptureSnapshotUpdateContext(),
                forceSend,
                forceFullSnapshot,
                callerIsCurrent);
            if (ticket == null ||
                (callerIsCurrent != null && !callerIsCurrent()))
                return;
            lastImmediateSendTime = now;
            SendLocalSnapshot(
                forceSend,
                forceFullSnapshot,
                sendTicket: ticket,
                updateTick: updateTick,
                allowNonLatestUpdateTick: allowNonLatestUpdateTick,
                callerIsCurrent: callerIsCurrent);
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                // Every remote apply scope opens and closes inside one call, so
                // none can still be open when a new frame starts. One that is
                // was leaked by an early return; left in place it silently
                // stopped every inventory send for the rest of the session.
                if (isApplyingRemote)
                    RecoverLeakedRemoteApplyScope();
                SnapshotUpdateTick tick = BeginSnapshotUpdateTick();
                ExpirePersonalUseState();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                ObserveLocalChestPanelBinding(tick);
                FlushLocalChestPanelRefresh(tick);
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                FlushAffectedViews();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                if (!tick.SyncEnabled || tick.ApplyingRemote)
                    return;
    
                // Phase A SAVECUT: held chest moves replay before any host-local chest move can start in
                // this frame; host-local moves are refused while the queue has entries (see the producer).
                DrainHeldChestMoves();
                DrainHeldPersonalUses();
    
                OnlineCoopManager onlineCoop = tick.Online;
                if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                    !CanUseInventoryState() || !IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                RetryAcceptedFloorChestWithdrawals();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                QuestSideEffectSync.ReconcileStoryItemAccess();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                TrySendPersonalInventoryCheckpoint();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                TryResumeDeferredNestedChestDepositFromUpdate();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                RetryPersonalInventoryCheckpointIfNeeded();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                TrySendPendingPersonalUseRequest();
                if (!IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                float now = Time.realtimeSinceStartup;
                if (hasPendingImmediateSend &&
                    now - lastImmediateSendTime >= 0.15f &&
                    now >= nextSnapshotAttemptAt)
                {
                    SnapshotSendTicket ticket = pendingSnapshotSendTicket;
                    if (ticket == null)
                        ticket = SetPendingSnapshotSendTicket(tick);
                    else if (!IsSnapshotSendTicketCurrent(ticket))
                    {
                        ticket = CanReissueSnapshotSendTicketAfterSubscriptionRenewal(ticket, tick)
                            ? ReissueSnapshotSendTicket(ticket, tick)
                            : ReplaceStaleSnapshotSendTicket(ticket, tick);
                        if (ticket == null)
                            return;
                    }
                    lastImmediateSendTime = now;
                    SendLocalSnapshot(
                        forceSend: ticket.ForceSend,
                        forceFullSnapshot: ticket.ForceFullSnapshot,
                        sendTicket: ticket,
                        updateTick: tick);
                    return;
                }
    
                if (now - lastSendTime < SyncIntervalSeconds ||
                    now < suppressSendUntil || now < nextSnapshotAttemptAt ||
                    !IsSnapshotUpdateTickCurrent(tick))
                    return;
    
                // A returning guest can be waiting for its first host baseline.
                // Do not turn a housekeeping timer tick into a pending local send:
                // the receiver treats pending sends as explicit user changes and
                // would defer that baseline forever. Keep a periodic send when a
                // real mutation or a previously requested send is already pending.
                if (!tick.OnlineIsHost && !hasHostBaseline &&
                    !hasPendingImmediateSend && locallyMutatedWgoKeys.Count == 0)
                    return;
    
                SnapshotSendTicket periodicTicket = SetPendingSnapshotSendTicket(tick);
                lastImmediateSendTime = now;
                SendLocalSnapshot(
                    forceSend: false,
                    forceFullSnapshot: false,
                    sendTicket: periodicTicket,
                    updateTick: tick);
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.InventorySync", __hotSection); }
        }

        public void SendLocalSnapshot(bool force)
        {
            SendLocalSnapshot(force, forceFullSnapshot: force);
        }

        private bool SendLocalSnapshot(
            bool forceSend,
            bool forceFullSnapshot,
            SnapshotReceiveLease receiveLease = null,
            InventorySnapshot receiveSnapshot = null,
            ISet<string> extraDirtyWgoKeys = null,
            object sendTicket = null,
            SnapshotUpdateTick updateTick = null,
            bool allowNonLatestUpdateTick = false,
            Func<bool> callerIsCurrent = null)
        {
            if (capturingReceiverBaseline && receiveLease == null)
                return false;
            if (receiveLease != null)
            {
                return SendLocalSnapshotCore(
                    forceSend,
                    forceFullSnapshot,
                    receiveLease,
                    receiveSnapshot,
                    extraDirtyWgoKeys,
                    null,
                    null,
                    null,
                    updateTick,
                    allowNonLatestUpdateTick: false,
                    callerIsCurrent: callerIsCurrent);
            }

            SnapshotSendTicket ticket = sendTicket as SnapshotSendTicket;
            if (ticket == null)
            {
                if (hasPendingImmediateSend && pendingSnapshotSendTicket != null &&
                    !IsSnapshotSendTicketCurrent(pendingSnapshotSendTicket))
                    return false;
                ticket = SetPendingSnapshotSendTicket(
                    updateTick ?? CaptureSnapshotUpdateContext(),
                    forceSend,
                    forceFullSnapshot,
                    callerIsCurrent);
                if (ticket == null)
                    return false;
            }
            else
            {
                ticket.ForceSend |= forceSend || forceFullSnapshot;
                ticket.ForceFullSnapshot |= forceFullSnapshot;
            }
            // A non-forced direct retry can replace a still-pending forced
            // ticket. The replacement carries the old intent; the core must
            // consume that merged intent too, not just retain it on the ticket.
            forceSend |= ticket.ForceSend;
            forceFullSnapshot |= ticket.ForceFullSnapshot;
            if (!IsSnapshotSendTicketCurrent(ticket) ||
                (updateTick != null && !IsSnapshotUpdateTickCurrent(
                    updateTick, requireLatest: !allowNonLatestUpdateTick)) ||
                (callerIsCurrent != null && !callerIsCurrent()))
                return false;

            LocalOperationAuthority authority;
            LocalOperationInvocation invocation = null;
            bool result = false;
            snapshotSendStage = "operation authority";
            try
            {
                if (!TryCaptureLocalOperationAuthority(
                        LocalOperationAuthorityKind.InventorySnapshot,
                    out authority) ||
                    !IsSnapshotSendTicketCurrent(ticket) ||
                    (updateTick != null && !IsSnapshotUpdateTickCurrent(
                        updateTick, requireLatest: !allowNonLatestUpdateTick)) ||
                    (callerIsCurrent != null && !callerIsCurrent()) ||
                    !TryBeginLocalOperationInvocation(
                        authority,
                        ticket,
                        out invocation))
                    return false;

                result = SendLocalSnapshotCore(
                    forceSend,
                    forceFullSnapshot,
                    null,
                    null,
                    extraDirtyWgoKeys,
                    authority,
                    invocation,
                    ticket,
                    updateTick,
                    allowNonLatestUpdateTick,
                    callerIsCurrent);
                return result;
            }
            finally
            {
                bool retryOwnerCurrent = invocation != null
                    ? IsLocalOperationInvocationPassiveCurrent(invocation)
                    : updateTick != null && IsSnapshotUpdateTickCurrent(
                        updateTick, requireLatest: !allowNonLatestUpdateTick);
                if (retryOwnerCurrent && callerIsCurrent != null)
                    retryOwnerCurrent = callerIsCurrent();
                if (!result && retryOwnerCurrent &&
                    IsSnapshotSendTicketCurrent(ticket))
                    nextSnapshotAttemptAt = Math.Max(
                        nextSnapshotAttemptAt,
                        Time.realtimeSinceStartup + SnapshotRetryDelaySeconds);
                if (!result && forceSend &&
                    Time.realtimeSinceStartup >= nextForcedSendFailureLogAt)
                {
                    nextForcedSendFailureLogAt = Time.realtimeSinceStartup + 10f;
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] A forced inventory send did not go out (stopped at: " +
                        (snapshotSendStage ?? "unknown") + "); it will be retried.");
                }
                EndLocalOperationInvocation(invocation);
            }
        }

        private bool SendLocalSnapshotCore(
            bool forceSend,
            bool forceFullSnapshot,
            SnapshotReceiveLease receiveLease,
            InventorySnapshot receiveSnapshot,
            ISet<string> extraDirtyWgoKeys,
            LocalOperationAuthority authority,
            LocalOperationInvocation invocation,
            SnapshotSendTicket sendTicket,
            SnapshotUpdateTick updateTick,
            bool allowNonLatestUpdateTick,
            Func<bool> callerIsCurrent)
        {
            var onlineCoop = receiveLease?.Online ?? authority?.Online ?? OnlineCoopManager.Instance;
            var transport = receiveLease?.Transport ?? authority?.Transport ?? SteamP2PManager.Instance;
            bool localIsHost = authority != null
                ? authority.Session.Role == ActorOperationSessionRole.Host
                : onlineCoop != null && onlineCoop.IsHost;
            var captureProof = new SnapshotCaptureProof();

            Func<bool> isCurrent = receiveLease != null
                ? (Func<bool>)(() => InventorySnapshotV2Codec.EnsureFieldCoverage() &&
                    IsSnapshotReceiveOperationCurrent(receiveSnapshot, receiveLease) &&
                    (callerIsCurrent == null || callerIsCurrent()) &&
                    IsSnapshotCaptureProofCurrentForPhase(captureProof) &&
                    IsSnapshotReceiveLeasePassiveCurrent(receiveLease) &&
                    IsSnapshotReceiveOperationPassiveCurrent(
                        receiveSnapshot, receiveLease))
                : authority != null
                    ? () => InventorySnapshotV2Codec.EnsureFieldCoverage() &&
                        IsLocalOperationInvocationCurrent(invocation) &&
                        IsSnapshotSendTicketCurrent(sendTicket) &&
                        (updateTick == null || IsSnapshotUpdateTickCurrent(
                            updateTick, requireLatest: !allowNonLatestUpdateTick)) &&
                        (callerIsCurrent == null || callerIsCurrent()) &&
                        IsSnapshotCaptureProofCurrentForPhase(captureProof)
                    : () => false;
            Func<bool> isCaptureCurrent = receiveLease != null
                ? () => InventorySnapshotV2Codec.EnsureFieldCoverage() &&
                    IsSnapshotReceiveOperationPassiveCurrent(receiveSnapshot, receiveLease) &&
                    (callerIsCurrent == null || callerIsCurrent()) &&
                    IsSnapshotCaptureProofCurrentForPhase(captureProof) &&
                    IsSnapshotReceiveLeasePassiveCurrent(receiveLease) &&
                    IsSnapshotReceiveOperationPassiveCurrent(
                        receiveSnapshot, receiveLease)
                : authority != null
                    ? () => InventorySnapshotV2Codec.EnsureFieldCoverage() &&
                        IsLocalOperationInvocationPassiveCurrent(invocation) &&
                        IsSnapshotSendTicketCurrent(sendTicket) &&
                        (updateTick == null || IsSnapshotUpdateTickCurrent(
                            updateTick, requireLatest: !allowNonLatestUpdateTick)) &&
                        (callerIsCurrent == null || callerIsCurrent()) &&
                        IsSnapshotCaptureProofCurrentForPhase(captureProof)
                    : () => false;

            snapshotSendStage = "send scope";
            if ((receiveLease == null &&
                 (authority == null || invocation == null)) ||
                onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                transport == null || (authority == null && !CanUseInventoryState()) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            ActorOperationSessionBinding sequenceSession =
                receiveLease?.Session ?? authority?.Session;
            snapshotSendStage = "sequence adoption";
            if (!TryAdoptOutgoingSnapshotSequence(sequenceSession) ||
                !IsCurrentOrUnscoped(isCurrent))
                return false;

            bool fullSnapshot = localIsHost &&
                                (forceFullSnapshot || !hasHostBaseline);
            snapshotSendStage = "host baseline";
            if (!localIsHost && !hasHostBaseline)
            {
                if (receiveLease == null &&
                    IsCurrentOrUnscoped(isCaptureCurrent))
                    nextSnapshotAttemptAt = Time.realtimeSinceStartup + SyncIntervalSeconds;
                return false;
            }

            InventorySnapshot snapshot;
            var dirtyGenerationsAtCapture = new Dictionary<string, ulong>();
            foreach (string key in locallyMutatedWgoKeys)
            {
                if (locallyMutatedWgoKeyGenerations.TryGetValue(
                        key,
                        out ulong generation))
                    dirtyGenerationsAtCapture[key] = generation;
            }

            long captureStartedAt = Stopwatch.GetTimestamp();
            snapshotSendStage = "capture";
            try
            {
                snapshot = CaptureOutgoingSnapshot(
                    fullSnapshot,
                    localIsHost,
                    isCaptureCurrent,
                    extraDirtyWgoKeys,
                    captureProof);
            }
            catch (Exception ex)
            {
                if (!IsCurrentOrUnscoped(isCurrent))
                    return false;
                bool logCaptureFailure =
                    Time.realtimeSinceStartup >= nextCaptureFailureLogAt;
                if (logCaptureFailure)
                {
                    CoopMod.Logger.LogWarning(
                        $"[InventorySync] Failed to capture inventory snapshot " +
                        $"({ex.GetType().Name}): {ex}");
                    if (!IsCurrentOrUnscoped(isCaptureCurrent))
                        return false;
                    nextCaptureFailureLogAt = Time.realtimeSinceStartup + 5f;
                }
                else if (!IsCurrentOrUnscoped(isCaptureCurrent))
                {
                    return false;
                }

                InvalidateEligibleWgoCache();
                if (receiveLease != null)
                {
                    hasPendingImmediateSend = false;
                }
                // Keep the exact local ticket (including forced-full intent)
                // alive. SendLocalSnapshot's owner-current finally block adds
                // retry backoff; a later capture retries the same intent.
                lastSendTime = Time.realtimeSinceStartup;
                return false;
            }

            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            double captureMilliseconds =
                (Stopwatch.GetTimestamp() - captureStartedAt) * 1000.0 / Stopwatch.Frequency;
            if (GraveyardKeeperCoop.Utils.FrameProfiler.Enabled)
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "Inventory.Capture",
                    Stopwatch.GetTimestamp() - captureStartedAt);
                if (!IsCurrentOrUnscoped(isCaptureCurrent))
                    return false;
            }
            if (captureMilliseconds >= CaptureWarningMilliseconds)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] CaptureSnapshot took {captureMilliseconds:F1}ms " +
                    $"full={fullSnapshot} changes={snapshot.HasChanges} wgo_entries={snapshot.WgoEntries.Count} " +
                    $"drops={snapshot.Drops.Count} toolbar={snapshot.ToolbarItems.Count}");
            }

            if (!IsCurrentOrUnscoped(isCaptureCurrent))
                return false;

            if (!snapshot.HasChanges)
            {
                if (!IsCurrentOrUnscoped(isCaptureCurrent))
                    return false;
                lastSendTime = Time.realtimeSinceStartup;
                if (receiveLease == null)
                    CompleteSnapshotSendTicket(sendTicket);
                return true;
            }

            if (InventorySnapshotV2ReceiveFlow.ShouldSuppressDuplicateSnapshot(
                    forceSend,
                    snapshot.Fingerprint,
                    lastSentFingerprint,
                    snapshot,
                    locallyMutatedWgoKeys,
                    extraDirtyWgoKeys))
            {
                if (!IsCurrentOrUnscoped(isCaptureCurrent))
                    return false;
                lastSendTime = Time.realtimeSinceStartup;
                if (receiveLease == null)
                    CompleteSnapshotSendTicket(sendTicket);
                return true;
            }

            if (!IsCurrentOrUnscoped(isCaptureCurrent))
                return false;
            if (nextSequence == uint.MaxValue)
            {
                if (!snapshotSequenceExhaustionReported)
                {
                    snapshotSequenceExhaustionReported = true;
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Snapshot sequence space is exhausted; refusing to wrap");
                }
                return false;
            }
            snapshotSendStage = "sequence commit";
            uint sequenceBeforeCapture = nextSequence;
            uint reservedSequence = sequenceBeforeCapture + 1U;
            if (!TryCommitOutgoingSnapshotSequence(
                    sequenceSession, sequenceBeforeCapture, reservedSequence))
                return false;
            snapshot.Sequence = reservedSequence;

            byte[] payload;
            long serializationStartedAt =
                GraveyardKeeperCoop.Utils.FrameProfiler.Enabled
                    ? Stopwatch.GetTimestamp()
                    : 0L;
            try
            {
                payload = SerializeSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Failed to serialize inventory snapshot: {ex.Message}");
                return false;
            }
            long serializationTicks = serializationStartedAt != 0L
                ? Stopwatch.GetTimestamp() - serializationStartedAt
                : 0L;
            if (serializationStartedAt != 0L)
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "Inventory.Serialize",
                    serializationTicks);
                if (!IsCurrentOrUnscoped(isCaptureCurrent))
                    return false;
            }

            if (payload.Length > MaxPayloadBytes)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Snapshot too large ({payload.Length} bytes); not sending");
                return false;
            }

            if (!IsCurrentOrUnscoped(isCurrent) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport))
                return false;

            long sendStartedAt =
                GraveyardKeeperCoop.Utils.FrameProfiler.Enabled
                    ? Stopwatch.GetTimestamp()
                    : 0L;
            snapshotSendStage = "dispatch proof";
            if (!TryCreateSnapshotReliableDispatchProof(
                    payload, snapshot, sequenceSession, authority, receiveLease,
                    out SnapshotReliableDispatchProof dispatchProof))
                return false;
            snapshotSendStage = "transport queue";

            bool queued = false;
            if (receiveLease != null)
            {
                // Receive-triggered sends retain their inbound lease and must not
                // manufacture a competing local-operation scope. The guarded
                // queue path carries that exact session and the caller's
                // continuation through peer-route checks and queue admission.
                if (localIsHost)
                    queued = transport.TryBroadcastInventorySyncGuarded(
                        payload, receiveLease.Session, isCaptureCurrent,
                        () => IsSnapshotReliableDispatchProofCurrent(dispatchProof));
                else
                    queued = transport.TrySendInventorySyncToHostGuarded(
                        payload, receiveLease.Session, isCaptureCurrent,
                        () => IsSnapshotReliableDispatchProofCurrent(dispatchProof));
            }
            else if (localIsHost)
            {
                queued = authority.Transport.TryBroadcastInventorySyncGuarded(
                    payload,
                    authority.Session,
                    isCaptureCurrent,
                    () => IsSnapshotReliableDispatchProofCurrent(dispatchProof));
            }
            else
            {
                queued = authority.Transport.TrySendInventorySyncToHostGuarded(
                    payload,
                    authority.Session,
                    isCaptureCurrent,
                    () => IsSnapshotReliableDispatchProofCurrent(dispatchProof));
            }
            if (!queued)
            {
                RetireSnapshotReliableDispatchProof(dispatchProof);
                return false;
            }

            // Queue admission is not delivery. The exact local invocation remains
            // pinned through all diagnostic callbacks and baseline publication.
            if (!IsCurrentOrUnscoped(isCaptureCurrent) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport))
                return false;
            long sendTicks = sendStartedAt != 0L
                ? Stopwatch.GetTimestamp() - sendStartedAt
                : 0L;
            if (sendStartedAt != 0L)
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.Record(
                    "Inventory.Send",
                    sendTicks);
                if (!IsCurrentOrUnscoped(isCaptureCurrent))
                    return false;
                LogSnapshotDiagnostics(
                    snapshot,
                    localIsHost,
                    forceSend,
                    payload.Length,
                    captureMilliseconds,
                    serializationTicks,
                    sendTicks);
            }

            if (!IsCurrentOrUnscoped(isCaptureCurrent) ||
                !ReferenceEquals(SteamP2PManager.Instance, transport))
                return false;

            for (int i = 0; i < snapshot.WgoEntries.Count; i++)
            {
                InventoryWgoEntry entry = snapshot.WgoEntries[i];
                if (entry != null &&
                    dirtyGenerationsAtCapture.TryGetValue(
                        entry.Key,
                        out ulong capturedGeneration) &&
                    locallyMutatedWgoKeyGenerations.TryGetValue(
                        entry.Key,
                        out ulong currentGeneration) &&
                    currentGeneration == capturedGeneration)
                {
                    locallyMutatedWgoKeys.Remove(entry.Key);
                    locallyMutatedWgoKeyGenerations.Remove(entry.Key);
                }
            }

            lastSentFingerprint = snapshot.Fingerprint;
            lastSendTime = Time.realtimeSinceStartup;
            ApplySnapshotToBaseline(snapshot);
            if (receiveLease == null)
                CompleteSnapshotSendTicket(sendTicket);
            return true;
        }

        private bool TryCreateSnapshotReliableDispatchProof(
            byte[] payload,
            InventorySnapshot snapshot,
            ActorOperationSessionBinding session,
            LocalOperationAuthority authority,
            SnapshotReceiveLease receiveLease,
            out SnapshotReliableDispatchProof proof)
        {
            proof = null;
            if (payload == null || payload.Length == 0 || snapshot == null ||
                session == null || (authority == null && receiveLease == null) ||
                (authority != null && !ReferenceEquals(authority.Session, session)) ||
                (receiveLease != null && !ReferenceEquals(receiveLease.Session, session)))
                return false;

            byte[] ownedBytes = (byte[])payload.Clone();
            if (!InventorySnapshotV2Codec.TryDecode(
                    ownedBytes, out InventorySnapshot decoded) ||
                decoded.Sequence != snapshot.Sequence ||
                decoded.OriginSteamId != session.LocalActorSteamId ||
                snapshot.Sequence == 0U)
                return false;

            var candidate = new SnapshotReliableDispatchProof
            {
                Payload = payload,
                PayloadBytes = ownedBytes,
                Sequence = snapshot.Sequence,
                OriginSteamId = session.LocalActorSteamId,
                Session = session,
                LocalAuthority = authority,
                ReceiveLease = receiveLease
            };
            snapshotReliableDispatchProofs.Remove(payload);
            snapshotReliableDispatchProofs.Add(payload, candidate);
            if (!IsSnapshotReliableDispatchProofCurrent(candidate))
            {
                RetireSnapshotReliableDispatchProof(candidate);
                return false;
            }
            proof = candidate;
            return true;
        }

        private bool IsSnapshotReliableDispatchProofCurrent(
            SnapshotReliableDispatchProof proof)
        {
            if (proof == null || proof.Payload == null || proof.PayloadBytes == null ||
                proof.Session == null || proof.Sequence == 0U ||
                proof.OriginSteamId != proof.Session.LocalActorSteamId ||
                !snapshotReliableDispatchProofs.TryGetValue(
                    proof.Payload,
                    out SnapshotReliableDispatchProof registered) ||
                !ReferenceEquals(registered, proof) ||
                proof.Payload.Length != proof.PayloadBytes.Length)
                return false;

            for (int index = 0; index < proof.Payload.Length; index++)
                if (proof.Payload[index] != proof.PayloadBytes[index])
                    return false;

            if (!InventorySnapshotV2Codec.TryDecode(
                    proof.Payload, out InventorySnapshot snapshot) ||
                snapshot.Sequence != proof.Sequence ||
                snapshot.OriginSteamId != proof.OriginSteamId)
                return false;

            return proof.LocalAuthority != null
                ? ReferenceEquals(proof.LocalAuthority.Session, proof.Session) &&
                  IsLocalOperationAuthorityPassiveCurrent(proof.LocalAuthority)
                : proof.ReceiveLease != null &&
                  ReferenceEquals(proof.ReceiveLease.Session, proof.Session) &&
                  IsSnapshotReceiveLeasePassiveCurrent(proof.ReceiveLease);
        }

        private void RetireSnapshotReliableDispatchProof(
            SnapshotReliableDispatchProof proof)
        {
            if (proof?.Payload != null &&
                snapshotReliableDispatchProofs.TryGetValue(
                    proof.Payload,
                    out SnapshotReliableDispatchProof current) &&
                ReferenceEquals(current, proof))
                snapshotReliableDispatchProofs.Remove(proof.Payload);
        }
    }
}
