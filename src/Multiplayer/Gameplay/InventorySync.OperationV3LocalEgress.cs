using System;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        internal enum LocalOperationAuthorityKind
        {
            InventorySnapshot,
            ChestMove,
            PersonalUse
        }

        // Authority is durable for the lifetime of the exact application session
        // and roots. It is deliberately separate from an invocation: a valid
        // inbound ACK/decision may retire callbacks already on the stack without
        // making an otherwise-current pending payload lose its retry authority.
        internal sealed class LocalOperationAuthority
        {
            internal LocalOperationAuthorityKind Kind;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal ReliableTransport Reliable;
            internal SteamLobbyManager Lobby;
            internal object SubscriptionCycle;
            internal ActorOperationSessionBinding CapturedSession;
            internal ActorOperationSessionBinding Session;
            internal SteamIdCharacterHandle LocalHandle;
            internal CharacterHandleContinuation LocalContinuation;
            internal SteamIdCharacterHandle HostHandle;
            internal CharacterHandleContinuation HostContinuation;
            internal ulong CharacterSessionGeneration;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject LocalPlayer;
            internal WorldGameObject RegisteredLocalPlayer;
            internal object SyncLifecycleIncarnation;
            internal Item LocalPlayerData;
            internal System.Collections.Generic.List<Item> LocalPrimaryItems;
            internal System.Collections.Generic.List<Item> LocalSecondaryItems;
            internal string[] EquippedItems;
            internal object CaptureInventoryIncarnation;
            internal object CaptureLocalInvocationIncarnation;
            internal object Identity;
        }

        // One synchronous chain owns this token. Beginning another local chain
        // requires the first to finish; receiving a newer operation or resetting
        // the component invalidates the owner but never restores an older token.
        internal sealed class LocalOperationInvocation
        {
            internal LocalOperationAuthority Authority;
            internal object OperationPin;
            internal object Identity;
            internal object ResetIncarnation;
            internal object PriorInventoryIncarnation;
            internal object PriorLocalInvocationIncarnation;
            internal bool Ended;
        }

        private object latestLocalOperationInvocationIncarnation = new object();
        private object currentLocalOperationInvocationIncarnation;
        private object localOperationInvocationResetIncarnation = new object();
        private object inventorySyncLifecycleIncarnation = new object();
        private LocalOperationInvocation currentLocalOperationInvocation;

        private bool TryCaptureLocalOperationAuthority(
            LocalOperationAuthorityKind kind,
            out LocalOperationAuthority authority)
        {
            authority = null;
            if (kind != LocalOperationAuthorityKind.InventorySnapshot &&
                kind != LocalOperationAuthorityKind.ChestMove &&
                kind != LocalOperationAuthorityKind.PersonalUse)
                return false;

            object inventoryIncarnation = latestInventoryOperationV3Incarnation;
            object localInvocationIncarnation =
                latestLocalOperationInvocationIncarnation;
            var online = OnlineCoopManager.Instance;
            var transport = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            object subscriptionCycle = receiverSubscriptionCycle;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            object worldRoot = game?.world_root;
            WorldGameObject localPlayer = game?.player;
            WorldGameObject registeredPlayer = online?.LocalPlayerComponent?.wgo;
            Item playerData = localPlayer?.data;
            var primaryItems = playerData?.inventory;
            var secondaryItems = playerData?.secondary_inventory;
            string[] equippedItems = save?.equipped_items;

            var candidate = new LocalOperationAuthority
            {
                Kind = kind,
                Online = online,
                Transport = transport,
                Reliable = transport?.Reliable,
                Lobby = lobby,
                SubscriptionCycle = subscriptionCycle,
                CharacterSessionGeneration =
                    SteamIdCharacterResolver.SessionGeneration,
                Game = game,
                Save = save,
                WorldRoot = worldRoot,
                LocalPlayer = localPlayer,
                RegisteredLocalPlayer = registeredPlayer,
                SyncLifecycleIncarnation = inventorySyncLifecycleIncarnation,
                LocalPlayerData = playerData,
                LocalPrimaryItems = primaryItems,
                LocalSecondaryItems = secondaryItems,
                EquippedItems = equippedItems,
                CaptureInventoryIncarnation = inventoryIncarnation,
                CaptureLocalInvocationIncarnation = localInvocationIncarnation,
                Identity = new object()
            };

            if (!IsLocalOperationCaptureRootsCurrent(candidate) ||
                online == null || transport == null || transport.Reliable == null ||
                lobby == null || game == null || save == null || worldRoot == null ||
                localPlayer == null || playerData == null ||
                (registeredPlayer != null && !ReferenceEquals(registeredPlayer, localPlayer)) ||
                !SteamManager.Initialized ||
                !transport.TryCaptureStateReceiverSessionBinding(
                    out ActorOperationSessionBinding capturedSession) ||
                !IsLocalOperationCaptureRootsCurrent(candidate) ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                !IsLocalOperationCaptureRootsCurrent(candidate) ||
                session == null || session.LobbyId == 0UL ||
                session.LocalActorSteamId == 0UL || session.HostSteamId == 0UL ||
                !ReferenceEquals(session, capturedSession))
                return false;

            candidate.CapturedSession = capturedSession;
            candidate.Session = session;
            bool localIsHost = session.Role == ActorOperationSessionRole.Host;
            if ((session.Role != ActorOperationSessionRole.Host &&
                 session.Role != ActorOperationSessionRole.Client) ||
                online.IsHost != localIsHost ||
                (localIsHost && session.LocalActorSteamId != session.HostSteamId) ||
                (!localIsHost && session.LocalActorSteamId == session.HostSteamId) ||
                (kind == LocalOperationAuthorityKind.PersonalUse && localIsHost) ||
                !IsLocalOperationCaptureRootsCurrent(candidate) ||
                !transport.IsStateReceiverSessionBound(session) ||
                !IsLocalOperationCaptureRootsCurrent(candidate) ||
                !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsLocalOperationCaptureRootsCurrent(candidate))
                return false;

            if (!SteamIdCharacterResolver.TryResolve(
                    session.LocalActorSteamId,
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                localHandle == null ||
                localHandle.SteamId != session.LocalActorSteamId ||
                !IsLocalOperationCaptureRootsCurrent(candidate))
                return false;
            candidate.LocalHandle = localHandle;
            if (!SteamIdCharacterResolver.TryCapture(
                    localHandle,
                    out CharacterHandleContinuation localContinuation,
                    out CharacterHandleFailure _) ||
                localContinuation == null ||
                !IsLocalOperationCaptureRootsCurrent(candidate))
                return false;
            candidate.LocalContinuation = localContinuation;

            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    localHandle,
                    out WorldGameObject resolvedLocalPlayer,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resolvedLocalPlayer, localPlayer) ||
                !IsLocalOperationCaptureRootsCurrent(candidate))
                return false;

            CSteamID host = new CSteamID(session.HostSteamId);
            if (session.Role == ActorOperationSessionRole.Client)
            {
                // A member-list hit alone is not admission. Require transport
                // membership, validated compatibility, the completed world-entry
                // admission, and the exact current owner before capturing the
                // host's registry continuation.
                bool member = transport.IsCurrentLobbyMember(host);
                if (!IsLocalOperationCaptureRootsCurrent(candidate) || !member)
                    return false;
                bool compatible = lobby.IsPeerCompatibilityValidated(host);
                if (!IsLocalOperationCaptureRootsCurrent(candidate) || !compatible)
                    return false;
                bool admitted = transport.HasCompletedLobbyPeerAdmission(host);
                if (!IsLocalOperationCaptureRootsCurrent(candidate) || !admitted)
                    return false;
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (!IsLocalOperationCaptureRootsCurrent(candidate) || owner != host)
                    return false;

                if (!SteamIdCharacterResolver.TryResolve(
                        host,
                        out SteamIdCharacterHandle hostHandle,
                        out CharacterHandleFailure _) ||
                    hostHandle == null || hostHandle.SteamId != host.m_SteamID ||
                    !IsLocalOperationCaptureRootsCurrent(candidate))
                    return false;
                candidate.HostHandle = hostHandle;
                if (!SteamIdCharacterResolver.TryCapture(
                        hostHandle,
                        out CharacterHandleContinuation hostContinuation,
                        out CharacterHandleFailure _) ||
                    hostContinuation == null ||
                    !IsLocalOperationCaptureRootsCurrent(candidate))
                    return false;
                candidate.HostContinuation = hostContinuation;

                if (kind == LocalOperationAuthorityKind.PersonalUse)
                {
                    bool capability = PeerSupportsPersonalUseValidation(host);
                    if (!IsLocalOperationCaptureRootsCurrent(candidate) ||
                        !capability)
                        return false;
                }
            }
            else
            {
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
                if (!IsLocalOperationCaptureRootsCurrent(candidate) || owner != host)
                    return false;
            }

            ulong localAccount = SteamUser.GetSteamID().m_SteamID;
            if (!IsLocalOperationCaptureRootsCurrent(candidate) ||
                localAccount != session.LocalActorSteamId ||
                !IsLocalOperationAuthorityPassiveCurrent(candidate))
                return false;

            authority = candidate;
            return true;
        }

        private bool TryCaptureLocalOperationAuthorityFromReceiveLease(
            OperationV3Lease lease,
            WorldGameObject player,
            Item playerData,
            System.Collections.Generic.List<Item> primaryItems,
            System.Collections.Generic.List<Item> secondaryItems,
            out LocalOperationAuthority authority)
        {
            authority = null;
            if (lease == null || lease.LocalIsHost ||
                lease.Session?.Role != ActorOperationSessionRole.Client ||
                player == null || playerData == null ||
                !IsOperationV3LeasePassiveCurrent(lease) ||
                !ReferenceEquals(player, lease.LocalPlayer) ||
                !ReferenceEquals(player?.data, playerData) ||
                !ReferenceEquals(playerData.inventory, primaryItems) ||
                !ReferenceEquals(playerData.secondary_inventory, secondaryItems))
                return false;

            var candidate = new LocalOperationAuthority
            {
                Kind = LocalOperationAuthorityKind.PersonalUse,
                Online = lease.Online,
                Transport = lease.Transport,
                Reliable = lease.Transport?.Reliable,
                Lobby = lease.Lobby,
                SubscriptionCycle = lease.SubscriptionCycle,
                CapturedSession = lease.Session,
                Session = lease.Session,
                LocalHandle = lease.LocalHandle,
                LocalContinuation = lease.LocalContinuation,
                HostHandle = lease.SenderHandle,
                HostContinuation = lease.SenderContinuation,
                CharacterSessionGeneration = lease.CharacterSessionGeneration,
                Game = lease.Game,
                Save = lease.Save,
                WorldRoot = lease.WorldRoot,
                LocalPlayer = player,
                RegisteredLocalPlayer = lease.RegisteredLocalPlayer,
                SyncLifecycleIncarnation = inventorySyncLifecycleIncarnation,
                LocalPlayerData = playerData,
                LocalPrimaryItems = primaryItems,
                LocalSecondaryItems = secondaryItems,
                EquippedItems = lease.Save?.equipped_items,
                CaptureInventoryIncarnation = latestInventoryOperationV3Incarnation,
                CaptureLocalInvocationIncarnation =
                    latestLocalOperationInvocationIncarnation,
                Identity = new object()
            };
            if (!IsOperationV3LeasePassiveCurrent(lease) ||
                !IsLocalOperationAuthorityPassiveCurrent(candidate) ||
                !ReferenceEquals(candidate.Session, lease.Session) ||
                !ReferenceEquals(candidate.Transport, lease.Transport) ||
                !ReferenceEquals(candidate.LocalContinuation, lease.LocalContinuation) ||
                !ReferenceEquals(candidate.LocalPlayerData, playerData))
                return false;
            authority = candidate;
            return true;
        }

        private bool IsLocalOperationCaptureRootsCurrent(
            LocalOperationAuthority authority)
        {
            return authority != null &&
                ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    authority.CaptureInventoryIncarnation) &&
                ReferenceEquals(
                    latestLocalOperationInvocationIncarnation,
                    authority.CaptureLocalInvocationIncarnation) &&
                currentLocalOperationInvocation == null &&
                isSyncEnabled && isActiveAndEnabled &&
                ReferenceEquals(InventorySync.Instance, this) &&
                ReferenceEquals(inventorySyncLifecycleIncarnation,
                    authority.SyncLifecycleIncarnation) &&
                ReferenceEquals(OnlineCoopManager.Instance, authority.Online) &&
                ReferenceEquals(SteamP2PManager.Instance, authority.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, authority.Lobby) &&
                ReferenceEquals(receiverSubscriptionCycle, authority.SubscriptionCycle) &&
                ReferenceEquals(receiverSubscriptionTransport, authority.Transport) &&
                ReferenceEquals(authority.Transport?.Reliable, authority.Reliable) &&
                authority.Online?.IsOnlineCoopEnabled == true &&
                authority.Lobby?.IsInLobby == true &&
                MainGame.game_started &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                ReferenceEquals(MainGame.me?.save, authority.Save) &&
                ReferenceEquals(MainGame.me?.world_root, authority.WorldRoot) &&
                ReferenceEquals(MainGame.me?.player, authority.LocalPlayer) &&
                ReferenceEquals(authority.LocalPlayer?.data, authority.LocalPlayerData) &&
                ReferenceEquals(authority.LocalPlayerData?.inventory,
                    authority.LocalPrimaryItems) &&
                ReferenceEquals(authority.LocalPlayerData?.secondary_inventory,
                    authority.LocalSecondaryItems) &&
                ReferenceEquals(authority.Save?.equipped_items,
                    authority.EquippedItems) &&
                ReferenceEquals(authority.Online?.LocalPlayerComponent?.wgo,
                    authority.RegisteredLocalPlayer) &&
                SteamIdCharacterResolver.SessionGeneration ==
                    authority.CharacterSessionGeneration;
        }

        private bool IsLocalOperationAuthorityPassiveCurrent(
            LocalOperationAuthority authority)
        {
            if (authority == null || authority.Identity == null ||
                !IsLocalOperationCaptureReferencesCurrent(authority) ||
                authority.Session == null || authority.LocalHandle == null ||
                authority.LocalContinuation == null ||
                authority.Reliable == null ||
                !InventoryOperationV3Codec.EnsureFieldCoverage() ||
                (authority.Kind == LocalOperationAuthorityKind.InventorySnapshot &&
                 !InventorySnapshotV2Codec.EnsureFieldCoverage()) ||
                !SteamIdCharacterResolver.TryResume(
                    authority.LocalContinuation,
                    out SteamIdCharacterHandle resumedLocal,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resumedLocal, authority.LocalHandle) ||
                resumedLocal.SteamId != authority.Session.LocalActorSteamId)
                return false;

            if (authority.Session.Role == ActorOperationSessionRole.Client)
            {
                if (authority.HostHandle == null || authority.HostContinuation == null ||
                    !authority.Lobby.HasCachedPeerCompatibility(
                        authority.Session.HostSteamId) ||
                    !authority.Transport.HasCompletedLobbyPeerAdmission(
                        new CSteamID(authority.Session.HostSteamId)) ||
                    !SteamIdCharacterResolver.TryResume(
                        authority.HostContinuation,
                        out SteamIdCharacterHandle resumedHost,
                        out CharacterHandleFailure _) ||
                    !ReferenceEquals(resumedHost, authority.HostHandle) ||
                    resumedHost.SteamId != authority.Session.HostSteamId)
                    return false;
            }

            return authority.Transport.IsStateReceiverSessionBound(authority.Session) &&
                IsLocalOperationCaptureReferencesCurrent(authority);
        }

        private bool IsLocalOperationCaptureReferencesCurrent(
            LocalOperationAuthority authority)
        {
            return authority != null && authority.Session != null &&
                isSyncEnabled && isActiveAndEnabled &&
                ReferenceEquals(InventorySync.Instance, this) &&
                ReferenceEquals(inventorySyncLifecycleIncarnation,
                    authority.SyncLifecycleIncarnation) &&
                ReferenceEquals(OnlineCoopManager.Instance, authority.Online) &&
                ReferenceEquals(SteamP2PManager.Instance, authority.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, authority.Lobby) &&
                ReferenceEquals(receiverSubscriptionCycle, authority.SubscriptionCycle) &&
                ReferenceEquals(receiverSubscriptionTransport, authority.Transport) &&
                ReferenceEquals(authority.Transport?.Reliable, authority.Reliable) &&
                authority.Online?.IsOnlineCoopEnabled == true &&
                authority.Online.IsHost ==
                    (authority.Session.Role == ActorOperationSessionRole.Host) &&
                authority.Lobby?.IsInLobby == true &&
                authority.Lobby.CurrentLobbyID.m_SteamID ==
                    authority.Session.LobbyId &&
                MainGame.game_started &&
                ReferenceEquals(MainGame.me, authority.Game) &&
                ReferenceEquals(MainGame.me?.save, authority.Save) &&
                ReferenceEquals(MainGame.me?.world_root, authority.WorldRoot) &&
                ReferenceEquals(MainGame.me?.player, authority.LocalPlayer) &&
                ReferenceEquals(authority.LocalPlayer?.data,
                    authority.LocalPlayerData) &&
                ReferenceEquals(authority.LocalPlayerData?.inventory,
                    authority.LocalPrimaryItems) &&
                ReferenceEquals(authority.LocalPlayerData?.secondary_inventory,
                    authority.LocalSecondaryItems) &&
                ReferenceEquals(authority.Save?.equipped_items,
                    authority.EquippedItems) &&
                ReferenceEquals(authority.Online.LocalPlayerComponent?.wgo,
                    authority.RegisteredLocalPlayer) &&
                SteamIdCharacterResolver.SessionGeneration ==
                    authority.CharacterSessionGeneration;
        }

        private bool IsLocalOperationAuthorityCurrent(
            LocalOperationAuthority authority)
        {
            if (!IsLocalOperationAuthorityPassiveCurrent(authority))
                return false;
            try
            {
                if (!SteamManager.Initialized)
                    return false;
                if (!authority.Transport.TryGetStateReceiverSession(
                        out ActorOperationSessionBinding currentSession) ||
                    !IsLocalOperationAuthorityPassiveCurrent(authority) ||
                    !ReferenceEquals(currentSession, authority.Session) ||
                    !authority.Transport.IsStateReceiverSessionBound(
                        authority.Session) ||
                    !IsLocalOperationAuthorityPassiveCurrent(authority))
                    return false;

                CSteamID owner = SteamMatchmaking.GetLobbyOwner(
                    authority.Lobby.CurrentLobbyID);
                if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                    owner.m_SteamID != authority.Session.HostSteamId)
                    return false;

                if (authority.Session.Role == ActorOperationSessionRole.Client)
                {
                    CSteamID host = new CSteamID(authority.Session.HostSteamId);
                    bool member = authority.Transport.IsCurrentLobbyMember(host);
                    if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                        !member)
                        return false;
                    bool compatible = authority.Lobby.IsPeerCompatibilityValidated(host);
                    if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                        !compatible)
                        return false;
                    bool admitted = authority.Transport.HasCompletedLobbyPeerAdmission(host);
                    if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                        !admitted)
                        return false;
                    if (authority.Kind == LocalOperationAuthorityKind.PersonalUse)
                    {
                        bool capability = PeerSupportsPersonalUseValidation(host);
                        if (!IsLocalOperationAuthorityPassiveCurrent(authority) ||
                            !capability)
                            return false;
                    }
                }

                ulong account = SteamUser.GetSteamID().m_SteamID;
                return account == authority.Session.LocalActorSteamId &&
                    IsLocalOperationAuthorityPassiveCurrent(authority);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool TryBeginLocalOperationInvocation(
            LocalOperationAuthority authority,
            object operationPin,
            out LocalOperationInvocation invocation)
        {
            invocation = null;
            object priorInventoryIncarnation = latestInventoryOperationV3Incarnation;
            object priorLocalIncarnation =
                latestLocalOperationInvocationIncarnation;
            if (currentLocalOperationInvocation != null ||
                currentInventoryOperationV3Incarnation != null ||
                !IsLocalOperationAuthorityCurrent(authority) ||
                !ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    priorInventoryIncarnation) ||
                !ReferenceEquals(
                    latestLocalOperationInvocationIncarnation,
                    priorLocalIncarnation) ||
                currentLocalOperationInvocation != null)
                return false;

            var candidate = new LocalOperationInvocation
            {
                Authority = authority,
                OperationPin = operationPin,
                Identity = new object(),
                ResetIncarnation = localOperationInvocationResetIncarnation,
                PriorInventoryIncarnation = priorInventoryIncarnation,
                PriorLocalInvocationIncarnation = priorLocalIncarnation
            };
            latestLocalOperationInvocationIncarnation = candidate.Identity;
            currentLocalOperationInvocationIncarnation = candidate.Identity;
            currentLocalOperationInvocation = candidate;
            if (!IsLocalOperationInvocationPassiveCurrent(candidate))
            {
                EndLocalOperationInvocation(candidate);
                return false;
            }
            invocation = candidate;
            return true;
        }

        internal bool IsLocalOperationInvocationPassiveCurrent(
            LocalOperationInvocation invocation)
        {
            return invocation != null && !invocation.Ended &&
                invocation.Identity != null &&
                ReferenceEquals(currentLocalOperationInvocation, invocation) &&
                ReferenceEquals(currentLocalOperationInvocationIncarnation,
                    invocation.Identity) &&
                ReferenceEquals(latestLocalOperationInvocationIncarnation,
                    invocation.Identity) &&
                ReferenceEquals(localOperationInvocationResetIncarnation,
                    invocation.ResetIncarnation) &&
                ReferenceEquals(latestInventoryOperationV3Incarnation,
                    invocation.PriorInventoryIncarnation) &&
                IsLocalOperationAuthorityPassiveCurrent(invocation.Authority);
        }

        private bool IsLocalOperationInvocationCurrent(
            LocalOperationInvocation invocation)
        {
            if (!IsLocalOperationInvocationPassiveCurrent(invocation))
                return false;
            object inventoryIncarnation = invocation.PriorInventoryIncarnation;
            object localIncarnation = invocation.Identity;
            return IsLocalOperationAuthorityCurrent(invocation.Authority) &&
                IsLocalOperationInvocationPassiveCurrent(invocation) &&
                ReferenceEquals(latestInventoryOperationV3Incarnation,
                    inventoryIncarnation) &&
                ReferenceEquals(latestLocalOperationInvocationIncarnation,
                    localIncarnation);
        }

        private void EndLocalOperationInvocation(
            LocalOperationInvocation invocation)
        {
            if (invocation == null || invocation.Ended)
                return;
            invocation.Ended = true;
            if (ReferenceEquals(localOperationInvocationResetIncarnation,
                    invocation.ResetIncarnation) &&
                ReferenceEquals(currentLocalOperationInvocation, invocation) &&
                ReferenceEquals(currentLocalOperationInvocationIncarnation,
                    invocation.Identity))
            {
                currentLocalOperationInvocation = null;
                currentLocalOperationInvocationIncarnation = null;
            }
        }

        private void InvalidateLocalOperationInvocation()
        {
            latestLocalOperationInvocationIncarnation = new object();
            currentLocalOperationInvocationIncarnation = null;
            currentLocalOperationInvocation = null;
        }

        private void ResetLocalOperationInvocation()
        {
            localOperationInvocationResetIncarnation = new object();
            inventorySyncLifecycleIncarnation = new object();
            InvalidateLocalOperationInvocation();
        }
    }
}
