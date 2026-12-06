using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private sealed class CarryDrop
        {
            internal Item Item;
            internal string NetId;
            internal GameSave Save;
            internal object World;
            internal ActorOperationSessionBinding Session;
        }
        private ConditionalWeakTable<BaseCharacterComponent, CarryDrop> carryDrops =
            new ConditionalWeakTable<BaseCharacterComponent, CarryDrop>();

        private void ResetCarryDropBindings() => carryDrops = new ConditionalWeakTable<BaseCharacterComponent, CarryDrop>();

        private bool TryAcquireDropIdentityLifetime(bool allowDisabled = false)
        {
            if ((!IsSyncEnabled && !allowDisabled) || !ReferenceEquals(CombatSync.Instance, this))
                return false;
            DropIdentityLifetimeState<DropResGameObject> previousLifetime = dropIdentityLifetime;
            object previousLease = dropIdentityLease;
            if (!TryCaptureDropIdentityScope(out DropIdentityLifetimeScope scope))
            {
                ReleaseDropIdentityLifetime();
                return false;
            }

            // Steam/session validation can synchronously reenter DisableSync
            // or EnableSync. Do not let the outer acquisition attach a fresh
            // lease after that lifecycle callback has revoked its ownership.
            if ((!IsSyncEnabled && !allowDisabled) || !ReferenceEquals(CombatSync.Instance, this) ||
                !ReferenceEquals(dropIdentityLifetime, previousLifetime) ||
                !ReferenceEquals(dropIdentityLease, previousLease) ||
                !IsDropIdentityOperationPinsCurrent(scope))
                return false;

            if (dropIdentityLifetime != null &&
                dropIdentityLifetime.IsCurrentScope(scope) &&
                dropIdentityLifetime.IsCurrentLease(this, dropIdentityLease))
            {
                // The lease returns able to allocate, so the serial mark this
                // session was admitted with is applied first. Applied already,
                // it is a no-op.
                dropIdentityLifetime.TryContinueFromAdmittedSerial(scope.Session, this, dropIdentityLease);
                return true;
            }

            DropIdentityLifetimeState<DropResGameObject> next =
                DropIdentityLifetimeState<DropResGameObject>.Acquire(scope);
            object lease = next?.Attach(this);
            if (next == null || lease == null)
            {
                ReleaseDropIdentityLifetime();
                return false;
            }

            if ((!IsSyncEnabled && !allowDisabled) || !ReferenceEquals(CombatSync.Instance, this) ||
                !next.IsCurrentLease(this, lease) ||
                !IsDropIdentityOperationPinsCurrent(scope))
            {
                next.Release(this, lease);
                return false;
            }

            dropIdentityLifetime = next;
            dropIdentityLease = lease;
            dropsByNetId = next.DropsByNetId;
            removedDropNetIds = next.RemovedNetIds;

            dropIdentitySessionState = next.GetSessionData() as DropIdentitySessionState;
            if (dropIdentitySessionState == null)
            {
                var created = new DropIdentitySessionState();
                if (!next.SetSessionDataIfEmpty(created))
                    dropIdentitySessionState = next.GetSessionData() as DropIdentitySessionState;
                else
                    dropIdentitySessionState = created;
            }
            if (dropIdentitySessionState == null)
            {
                next.Release(this, lease);
                dropIdentityLease = null;
                return false;
            }
            authenticatedHostDropCreates = dropIdentitySessionState.HostCreates;
            BindDropClaimRuntimeState(dropIdentitySessionState.Claims);
            if ((IsSyncEnabled || allowDisabled) && ReferenceEquals(CombatSync.Instance, this) &&
                next.IsCurrentLease(this, lease) &&
                IsDropIdentityOperationPinsCurrent(scope))
            {
                // Acquire already continued a new lifetime from its session's
                // admitted mark. This repeats it for a lifetime that was
                // acquired before that admission arrived.
                next.TryContinueFromAdmittedSerial(scope.Session, this, lease);
                return true;
            }
            ReleaseDropIdentityLifetime();
            return false;
        }

        private bool EnsureDropIdentityLifetimeCurrent() =>
            TryAcquireDropIdentityLifetime();

        /// <summary>
        /// The highest drop serial this host's live ledger knows for
        /// <paramref name="accountSteamId"/>: seen, retired, or still bound. It
        /// is read for an account about to be readmitted to the running world,
        /// so the serial the account continues from lies past every id this
        /// host would otherwise refuse as known. False without a current ledger.
        /// </summary>
        internal bool TryGetDropSerialHighWater(ulong accountSteamId, out uint highWaterSerial)
        {
            highWaterSerial = 0U;
            if (accountSteamId == 0UL ||
                !EnsureDropIdentityLifetimeCurrent() ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope scope))
                return false;

            DropIdentityLifetimeState<DropResGameObject> lifetime = dropIdentityLifetime;
            object lease = dropIdentityLease;
            if (!IsCapturedDropIdentityOperationCurrent(lifetime, lease, scope))
                return false;
            highWaterSerial = lifetime.GetKnownSerialHighWater(accountSteamId);
            return true;
        }

        private void ReleaseDropIdentityLifetime()
        {
            if (dropIdentityLifetime != null && dropIdentityLease != null)
                dropIdentityLifetime.Release(this, dropIdentityLease);
            dropIdentityLease = null;
        }

        private bool IsCapturedDropIdentityLifetimeCurrent(
            DropIdentityLifetimeState<DropResGameObject> state,
            object lease)
        {
            if (state == null || lease == null ||
                !ReferenceEquals(dropIdentityLifetime, state) ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !state.IsCurrentLease(this, lease) ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope currentScope))
                return false;
            return state.IsCurrentScope(currentScope) &&
                state.IsCurrentLease(this, lease) &&
                ReferenceEquals(CombatSync.Instance, this);
        }

        private bool IsCapturedDropIdentityOperationCurrent(
            DropIdentityLifetimeState<DropResGameObject> state,
            object lease,
            DropIdentityLifetimeScope expectedScope)
        {
            return IsCapturedDropIdentityLifetimeCurrent(state, lease) &&
                expectedScope != null &&
                TryCaptureDropIdentityScope(out DropIdentityLifetimeScope currentScope) &&
                expectedScope.MatchesOperationContext(currentScope) &&
                IsDropIdentityOperationCurrent(state, lease, expectedScope);
        }

        private bool TryCaptureDropIdentityScope(out DropIdentityLifetimeScope scope)
        {
            scope = null;
            if (!SteamManager.Initialized || !ReferenceEquals(CombatSync.Instance, this))
                return false;

            try
            {
                MainGame game = MainGame.me;
                GameSave save = game?.save;
                object worldRoot = game?.world_root;
                object worldObjects = WorldMap.objs;
                DropsList dropList = DropsList.me;
                List<DropResGameObject> dropObjects = dropList?.drops;
                if (game == null || save == null || worldRoot == null ||
                    worldObjects == null || dropList == null || dropObjects == null)
                    return false;

                SteamP2PManager transport = SteamP2PManager.Instance;
                ActorOperationSessionBinding binding =
                    transport?.WorldEntryAdmissionSession;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                bool onlineEnabled = online?.IsOnlineCoopEnabled == true;

                CSteamID account = SteamUser.GetSteamID();
                ulong actorSteamId = account.m_SteamID;
                if (account == CSteamID.Nil || actorSteamId == 0UL)
                    return false;

                object session = binding;
                ulong sessionLobbyId = binding?.LobbyId ?? 0UL;
                ulong sessionLocalActorSteamId = binding?.LocalActorSteamId ?? 0UL;
                ulong sessionHostSteamId = binding?.HostSteamId ?? 0UL;
                ulong sessionEpoch = binding?.Epoch ?? 0UL;
                ActorOperationSessionRole sessionRole = binding?.Role ??
                    ActorOperationSessionRole.Client;
                if (binding != null)
                {
                    if (!ReferenceEquals(SteamP2PManager.Instance, transport) ||
                        binding.LocalActorSteamId != actorSteamId ||
                        !transport.IsCurrentWorldEntryAdmissionSession(binding))
                        return false;
                }
                else if (onlineEnabled)
                    return false;

                // Steam identity and session validation above can reenter game
                // lifecycle code. Finish with passive comparisons only so a
                // callback cannot replace a world root after its pin was read.
                if (!ReferenceEquals(MainGame.me, game) ||
                    !ReferenceEquals(game.save, save) ||
                    !ReferenceEquals(game.world_root, worldRoot) ||
                    !ReferenceEquals(WorldMap.objs, worldObjects) ||
                    !ReferenceEquals(DropsList.me, dropList) ||
                    !ReferenceEquals(dropList.drops, dropObjects) ||
                    !ReferenceEquals(SteamP2PManager.Instance, transport) ||
                    !ReferenceEquals(transport?.WorldEntryAdmissionSession, binding) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                    (binding != null &&
                     (binding.LobbyId != sessionLobbyId ||
                      binding.LocalActorSteamId != sessionLocalActorSteamId ||
                      binding.HostSteamId != sessionHostSteamId ||
                      binding.Epoch != sessionEpoch || binding.Role != sessionRole)) ||
                    (binding == null && online?.IsOnlineCoopEnabled == true) ||
                    !ReferenceEquals(CombatSync.Instance, this))
                    return false;

                scope = new DropIdentityLifetimeScope(
                    game, save, worldRoot, worldObjects, dropList, dropObjects,
                    session, actorSteamId, transport, online, onlineEnabled,
                    sessionLobbyId, sessionLocalActorSteamId, sessionHostSteamId,
                    sessionEpoch, (int)sessionRole);
                return scope.IsUsable;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // This is the callback-free terminal fence used after the caller's
        // current-snapshot callback. Active Steam/session validation belongs
        // before that callback; afterward only exact references and immutable
        // captured fields may be read.
        private bool IsDropIdentityOperationCurrent(
            DropIdentityLifetimeState<DropResGameObject> lifetime,
            object lease,
            DropIdentityLifetimeScope expected)
        {
            if (lifetime == null || expected == null ||
                !ReferenceEquals(dropIdentityLifetime, lifetime) ||
                !ReferenceEquals(CombatSync.Instance, this) ||
                !lifetime.IsCurrentScope(expected) ||
                !lifetime.IsCurrentLease(this, lease))
                return false;

            return IsDropIdentityOperationPinsCurrent(expected);
        }

        private bool IsDropIdentityOperationPinsCurrent(DropIdentityLifetimeScope expected)
        {
            if (expected == null)
                return false;
            MainGame game = expected.Application as MainGame;
            DropsList dropList = expected.DropList as DropsList;
            SteamP2PManager transport = expected.SessionTransport as SteamP2PManager;
            OnlineCoopManager online = expected.OnlineManager as OnlineCoopManager;
            ActorOperationSessionBinding binding =
                expected.Session as ActorOperationSessionBinding;
            return ReferenceEquals(MainGame.me, game) && game != null &&
                ReferenceEquals(game.save, expected.Save) &&
                ReferenceEquals(game.world_root, expected.WorldRoot) &&
                ReferenceEquals(WorldMap.objs, expected.WorldObjects) &&
                ReferenceEquals(DropsList.me, dropList) && dropList != null &&
                ReferenceEquals(dropList.drops, expected.DropObjects) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport?.WorldEntryAdmissionSession, binding) &&
                ReferenceEquals(OnlineCoopManager.Instance, online) &&
                (online?.IsOnlineCoopEnabled == true) == expected.OnlineEnabled &&
                (binding == null ||
                    (binding.LobbyId == expected.SessionLobbyId &&
                     binding.LocalActorSteamId == expected.SessionLocalActorSteamId &&
                     binding.HostSteamId == expected.SessionHostSteamId &&
                     binding.Epoch == expected.SessionEpoch &&
                     (int)binding.Role == expected.SessionRole));
        }

        private static bool MatchesDropContentPin(
            DropResGameObject drop,
            Item expectedItem,
            string expectedItemId,
            int expectedItemValue,
            bool expectedCollected,
            Vector3 expectedPosition)
        {
            return drop != null && ReferenceEquals(drop.res, expectedItem) &&
                expectedItem != null && string.Equals(expectedItem.id, expectedItemId,
                    StringComparison.Ordinal) &&
                expectedItem.value == expectedItemValue &&
                drop.is_collected == expectedCollected &&
                drop.pos.x == expectedPosition.x && drop.pos.y == expectedPosition.y &&
                drop.pos.z == expectedPosition.z;
        }

        internal static bool IsValidDropNetId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 32) return false;
            int colon = id.IndexOf(':');
            return colon > 0 && colon < id.Length - 1 &&
                ulong.TryParse(id.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out ulong owner) && owner != 0 &&
                uint.TryParse(id.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out uint serial) && serial != 0 &&
                id == owner.ToString(CultureInfo.InvariantCulture) + ":" + serial.ToString(CultureInfo.InvariantCulture);
        }

        internal void RecordLocalCarryDrop(BaseCharacterComponent character, DropResGameObject drop)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsOnline || character?.has_overhead != true ||
                drop == null || !drop.is_collected || drop.res == null) return;
            Item carried = character.GetOverheadItem();
            if (carried == null || carried.IsEmpty() || carried.id != drop.res.id) return;
            // The pickup is already collected, so EnsureDropNetId cannot create an
            // identity now. It was assigned before native collection/capture.
            if (!dropIdentityLifetime.TryGetDropNetId(
                    drop.GetInstanceID(), drop, out string id) || !IsValidDropNetId(id)) return;
            var save = MainGame.me?.save;
            var world = WorldMap.objs;
            if (SteamP2PManager.Instance?.TryGetStateReceiverSession(out var session) != true ||
                !ReferenceEquals(save, MainGame.me?.save) || !ReferenceEquals(world, WorldMap.objs) ||
                !ReferenceEquals(carried, character.GetOverheadItem())) return;
            carryDrops.Remove(character);
            carryDrops.Add(character, new CarryDrop { Item = carried, NetId = id,
                Save = save, World = world, Session = session });
        }

        internal string GetCarryDropNetId(BaseCharacterComponent character, Item carried, ActorOperationSessionBinding session)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsOnline || character == null || carried == null ||
                !carryDrops.TryGetValue(character, out CarryDrop pickup) ||
                !ReferenceEquals(pickup.Item, carried) || !ReferenceEquals(pickup.Save, MainGame.me?.save) ||
                !ReferenceEquals(pickup.World, WorldMap.objs) || !ReferenceEquals(pickup.Session, session)) return string.Empty;
            return pickup.NetId;
        }

        internal string GetSnapshotDropNetId(DropResGameObject drop) => EnsureDropNetId(drop);

        /// <summary>
        /// Resolve a snapshot drop selector without allowing Steam or native
        /// object callbacks to publish a stale registration. All callback-capable
        /// reads happen before the caller-current fence and before any ID counter
        /// or map write. A refusal leaves this instance's ID state unchanged.
        /// </summary>
        internal string GetSnapshotDropNetId(
            DropResGameObject drop,
            ulong expectedLocalSteamId,
            Func<bool> isCurrent)
        {
            if (drop == null || expectedLocalSteamId == 0 || isCurrent == null ||
                !EnsureDropIdentityLifetimeCurrent() ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope initialScope))
                return string.Empty;

            DropIdentityLifetimeState<DropResGameObject> capturedLifetime = dropIdentityLifetime;
            object capturedLease = dropIdentityLease;
            if (capturedLifetime.LocalActorSteamId != expectedLocalSteamId ||
                !capturedLifetime.IsCurrentLease(this, capturedLease) ||
                !capturedLifetime.IsCurrentScope(initialScope))
                return string.Empty;

            Item expectedItem = drop.res;
            if (expectedItem == null)
                return string.Empty;
            string expectedItemId = expectedItem.id;
            int expectedItemValue = expectedItem.value;
            bool expectedCollected = drop.is_collected;
            Vector3 expectedPosition = drop.pos;
            if (expectedCollected)
                return string.Empty;

            int instanceId;
            try { instanceId = drop.GetInstanceID(); }
            catch (Exception) { return string.Empty; }

            Vector3 position;
            try { position = GetDropPosition(drop); }
            catch (Exception) { return string.Empty; }
            if (position.x != expectedPosition.x || position.y != expectedPosition.y ||
                position.z != expectedPosition.z ||
                !MatchesDropContentPin(drop, expectedItem, expectedItemId,
                    expectedItemValue, expectedCollected, expectedPosition))
                return string.Empty;

            uint capturedCounter = capturedLifetime.NextLocalSerial;
            bool hadInstanceId = capturedLifetime.TryGetDropNetId(
                instanceId, drop, out string priorNetId) && !string.IsNullOrEmpty(priorNetId);
            ulong owner = 0;
            string netId;
            if (hadInstanceId)
            {
                netId = priorNetId;
            }
            else
            {
                if (!SteamManager.Initialized)
                    return string.Empty;
                CSteamID account;
                try { account = SteamUser.GetSteamID(); }
                catch (Exception) { return string.Empty; }
                if (account == CSteamID.Nil || account.m_SteamID != expectedLocalSteamId ||
                    capturedCounter == uint.MaxValue)
                    return string.Empty;
                owner = account.m_SteamID;
                if (owner != capturedLifetime.LocalActorSteamId)
                    return string.Empty;
                netId = owner.ToString(CultureInfo.InvariantCulture) + ":" +
                    (capturedCounter + 1U).ToString(CultureInfo.InvariantCulture);
            }

            if (!IsValidDropNetId(netId) || !IsUsableDrop(drop) ||
                !MatchesDropContentPin(drop, expectedItem, expectedItemId,
                    expectedItemValue, expectedCollected, expectedPosition) ||
                !IsCapturedDropIdentityLifetimeCurrent(capturedLifetime, capturedLease) ||
                !TryCaptureDropIdentityScope(out DropIdentityLifetimeScope currentScope) ||
                !initialScope.MatchesOperationContext(currentScope) ||
                !capturedLifetime.IsCurrentScope(currentScope))
                return string.Empty;

            // This is intentionally the last active callback. In particular,
            // do not run Steam/session validation after caller content checks.
            if (!IsSnapshotDropScopeCurrent(isCurrent) ||
                !IsDropIdentityOperationCurrent(
                    capturedLifetime, capturedLease, currentScope) ||
                !MatchesDropContentPin(drop, expectedItem, expectedItemId,
                    expectedItemValue, expectedCollected, expectedPosition))
                return string.Empty;

            // Recheck the exact pre-read ID state after both terminal fences.
            // These map reads are passive, and no native/Steam query follows.
            bool hasCurrentInstanceId = capturedLifetime.TryGetDropNetId(
                instanceId, drop, out string currentNetId);
            if (hasCurrentInstanceId != hadInstanceId ||
                (hadInstanceId && !string.Equals(currentNetId, priorNetId,
                    StringComparison.Ordinal)))
                return string.Empty;
            if (capturedLifetime.NextLocalSerial != capturedCounter ||
                (capturedLifetime.DropsByNetId.TryGetValue(netId, out DropResGameObject existing) &&
                 !ReferenceEquals(existing, drop)) ||
                capturedLifetime.RemovedNetIds.Contains(netId))
                return string.Empty;

            if (!hadInstanceId)
            {
                if (!capturedLifetime.TryCommitNext(
                        capturedCounter, owner, this, capturedLease, out string committedId) ||
                    !string.Equals(committedId, netId, StringComparison.Ordinal))
                    return string.Empty;
            }
            if (!capturedLifetime.TryRegisterDrop(
                    instanceId, netId, drop, this, capturedLease,
                    out _, out _))
                return string.Empty;
            lastDropPositions[instanceId] = position;
            return netId;
        }

        internal bool IsSnapshotDropRegistrationCurrent(
            DropResGameObject drop,
            string netId)
        {
            return EnsureDropIdentityLifetimeCurrent() &&
                !ReferenceEquals(drop, null) && IsValidDropNetId(netId) &&
                dropIdentityLifetime.TryGetBinding(netId, out DropResGameObject tracked, out _) &&
                ReferenceEquals(tracked, drop);
        }

        internal object GetSnapshotDropRegistrationToken(
            DropResGameObject drop,
            string netId)
        {
            return IsSnapshotDropRegistrationCurrent(drop, netId) &&
                dropIdentityLifetime.TryGetBinding(netId, out _, out object token)
                ? token : null;
        }

        internal bool TryGetSnapshotDropRegistration(
            string netId,
            out DropResGameObject drop,
            out object registrationToken)
        {
            drop = null;
            registrationToken = null;
            if (!EnsureDropIdentityLifetimeCurrent() || !IsValidDropNetId(netId) ||
                !dropIdentityLifetime.TryGetBinding(netId, out DropResGameObject current, out object token))
                return false;
            drop = current;
            registrationToken = token;
            return IsSnapshotDropRegistrationCurrent(drop, netId) &&
                ReferenceEquals(CombatSync.Instance, this);
        }

        private bool IsSnapshotDropScopeCurrent(Func<bool> isCurrent)
        {
            try
            {
                return isCurrent != null && isCurrent() &&
                    ReferenceEquals(CombatSync.Instance, this) &&
                    dropIdentityLifetime != null &&
                    dropIdentityLifetime.IsCurrentLease(this, dropIdentityLease);
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal string GetKnownDropNetId(DropResGameObject drop) =>
            EnsureDropIdentityLifetimeCurrent() && drop != null &&
            dropIdentityLifetime.TryGetDropNetId(drop.GetInstanceID(), drop, out string id)
                ? id : string.Empty;
        internal bool IsCollectedDropNetId(string id) => EnsureDropIdentityLifetimeCurrent() &&
            !string.IsNullOrEmpty(id) && removedDropNetIds.Contains(id);
        internal DropResGameObject GetSnapshotDrop(string id) =>
            EnsureDropIdentityLifetimeCurrent() && IsValidDropNetId(id) &&
            dropIdentityLifetime.TryGetBinding(id, out DropResGameObject drop, out _) &&
            IsUsableDrop(drop) ? drop : null;
        internal void RegisterSnapshotDrop(string id, DropResGameObject drop)
        {
            if (EnsureDropIdentityLifetimeCurrent() && IsValidDropNetId(id) &&
                !IsCollectedDropNetId(id)) RegisterDrop(id, drop);
        }

        // Only the accepted, current PVS epoch/sequence calls this. Never guess
        // by position/item kind: a second corpse beside this one is unrelated.
        internal void ApplyCarryDropRemoval(string id, string itemId)
        {
            if (!EnsureDropIdentityLifetimeCurrent() || !IsOnline ||
                !IsValidDropNetId(id) || string.IsNullOrEmpty(itemId)) return;
            DropResGameObject drop = GetSnapshotDrop(id);
            if (drop != null && drop.res?.id != itemId) return;
            RemoveTrackedDrop(id, drop); // retain tombstone even if create arrives later
            if (drop != null) FinalizeDropRemoval(drop, removeFromDropsList: true);
        }
    }
}
