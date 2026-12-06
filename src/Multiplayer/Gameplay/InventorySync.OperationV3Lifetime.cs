using System;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private object chestMoveCaptureResetIncarnation = new object();

        // Reference identity, rather than a wrapping integer, makes every
        // accepted synchronous operation incarnation unique. Nested delivery
        // immediately supersedes the operation which entered the callback.
        private object latestInventoryOperationV3Incarnation;
        private object currentInventoryOperationV3Incarnation;
        private RemoteApplyScope currentRemoteApplyScope;
        private object remoteApplyResetIncarnation = new object();

        internal sealed class RemoteApplyScope
        {
            internal RemoteApplyScope Parent;
            internal object ResetIncarnation;
            internal bool Ended;
        }

        internal sealed class OperationV3Lease
        {
            internal object Incarnation;
            internal object PriorIncarnation;
            internal CSteamID Sender;
            internal byte Subtype;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal object SubscriptionCycle;
            internal ActorOperationSessionBinding Session;
            internal SteamIdCharacterHandle SenderHandle;
            internal CharacterHandleContinuation SenderContinuation;
            internal SteamIdCharacterHandle LocalHandle;
            internal CharacterHandleContinuation LocalContinuation;
            internal ulong CharacterSessionGeneration;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject LocalPlayer;
            internal WorldGameObject RegisteredLocalPlayer;
            internal bool LocalIsHost;
            internal bool RequiresPersonalUseCapability;

            // Captured only for a host-authored chest result. TypedCampaignSession
            // is true when a typed enrollment is bound to this exact session;
            // CampaignBinding then carries the head and enrollment authenticated
            // through it, and stays null when that head could not be authenticated.
            // A typed session never degrades to the context-only checks.
            internal bool TypedCampaignSession;
            internal CampaignOperationBinding CampaignBinding;
        }

        internal sealed class LocalHostEgressScope
        {
            internal object Incarnation;
            internal object PriorIncarnation;
            internal OnlineCoopManager Online;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal object SubscriptionCycle;
            internal ActorOperationSessionBinding Session;
            internal SteamIdCharacterHandle LocalHandle;
            internal CharacterHandleContinuation LocalContinuation;
            internal ulong CharacterSessionGeneration;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject LocalPlayer;
            internal WorldGameObject RegisteredLocalPlayer;
        }

        private bool TryCaptureInboundOperationV3Lease(
            CSteamID sender,
            byte subtype,
            out OperationV3Lease lease)
        {
            lease = null;
            object priorIncarnation = latestInventoryOperationV3Incarnation;
            if (!InventoryOperationV3Codec.EnsureFieldCoverage())
                return false;

            var online = OnlineCoopManager.Instance;
            var transport = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            object subscriptionCycle = receiverSubscriptionCycle;
            var game = MainGame.me;
            GameSave save = game?.save;
            object worldRoot = game?.world_root;
            WorldGameObject localPlayer = game?.player;
            WorldGameObject registeredLocalPlayer = online?.LocalPlayerComponent?.wgo;
            ulong characterSessionGeneration =
                SteamIdCharacterResolver.SessionGeneration;
            if (online == null || transport == null || lobby == null ||
                !isSyncEnabled || !isActiveAndEnabled ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                subscriptionCycle == null ||
                !ReferenceEquals(receiverSubscriptionTransport, transport) ||
                !online.IsOnlineCoopEnabled || !SteamManager.Initialized ||
                !lobby.IsInLobby || !MainGame.game_started ||
                game == null || save == null || worldRoot == null ||
                localPlayer == null ||
                (registeredLocalPlayer != null &&
                 !ReferenceEquals(registeredLocalPlayer, localPlayer)))
                return false;

            // Pin roots before asking the transport for its bound session: that
            // query crosses Steam and can synchronously invoke callbacks which
            // replace the local world. Such a callback must invalidate this
            // attempt rather than make the replacement world its authority.
            var candidate = new OperationV3Lease
            {
                PriorIncarnation = priorIncarnation,
                Sender = sender,
                Subtype = subtype,
                Online = online,
                Transport = transport,
                Lobby = lobby,
                SubscriptionCycle = subscriptionCycle,
                CharacterSessionGeneration = characterSessionGeneration,
                Game = game,
                Save = save,
                WorldRoot = worldRoot,
                LocalPlayer = localPlayer,
                RegisteredLocalPlayer = registeredLocalPlayer,
                RequiresPersonalUseCapability =
                    subtype == PersonalUseRequest ||
                    subtype == PersonalUseDecision ||
                    subtype == PersonalInventoryCheckpoint ||
                    subtype == PersonalInventoryCheckpointAck
            };
            if (!IsOperationV3PinnedCaptureRootsCurrent(candidate) ||
                !transport.TryCaptureStateReceiverSessionBinding(
                    out ActorOperationSessionBinding capturedSession) ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate) ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate) ||
                !ReferenceEquals(session, capturedSession) ||
                session == null || session.LobbyId == 0UL ||
                session.LocalActorSteamId == 0UL || session.HostSteamId == 0UL ||
                !transport.IsStateReceiverSessionBound(session) ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate))
                return false;
            candidate.Session = session;

            bool localIsHost = session.Role == ActorOperationSessionRole.Host;
            if ((!localIsHost && session.Role != ActorOperationSessionRole.Client) ||
                online.IsHost != localIsHost ||
                (localIsHost && session.LocalActorSteamId != session.HostSteamId) ||
                (!localIsHost && session.LocalActorSteamId == session.HostSteamId))
                return false;

            // Floor chest directions (decision 101, slice d-floor4): the forward goes host to holder, the answer
            // goes holder to host, the request goes requester to host, and the contents relay goes holder to host
            // and then host to the floor's occupants.
            bool hostToClient = subtype == ChestMoveResult ||
                subtype == PersonalUseDecision ||
                subtype == PersonalInventoryCheckpointAck ||
                subtype == FloorChestMoveForward ||
                subtype == FloorChestMoveAnswer ||
                subtype == FloorChestContentsRelay;
            bool clientToHost = subtype == ChestMoveRequest ||
                subtype == InventoryOperationV3Codec.NestedChestDepositRequestSubtype ||
                subtype == PersonalUseRequest ||
                subtype == PersonalInventoryCheckpoint ||
                subtype == ChestMoveResultAck ||
                subtype == FloorChestMoveRequest ||
                subtype == FloorChestMoveAnswer ||
                subtype == FloorChestContentsRelay;
            if ((!hostToClient && !clientToHost) ||
                (localIsHost && !clientToHost) ||
                (!localIsHost && !hostToClient) ||
                sender == CSteamID.Nil ||
                sender.m_SteamID == session.LocalActorSteamId ||
                (!localIsHost && sender.m_SteamID != session.HostSteamId))
                return false;

            if (!IsOperationV3PinnedCaptureRootsCurrent(candidate) ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId)
                return false;
            candidate.LocalIsHost = localIsHost;

            if (!SteamIdCharacterResolver.TryResolve(
                    sender,
                    out SteamIdCharacterHandle senderHandle,
                    out CharacterHandleFailure _) ||
                senderHandle == null || senderHandle.SteamId != sender.m_SteamID ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate))
                return false;
            candidate.SenderHandle = senderHandle;

            if (!SteamIdCharacterResolver.TryCapture(
                    senderHandle,
                    out CharacterHandleContinuation senderContinuation,
                    out CharacterHandleFailure _) ||
                senderContinuation == null ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate))
                return false;
            candidate.SenderContinuation = senderContinuation;

            if (!SteamIdCharacterResolver.TryResolve(
                    session.LocalActorSteamId,
                    out SteamIdCharacterHandle localHandle,
                    out CharacterHandleFailure _) ||
                localHandle == null ||
                localHandle.SteamId != session.LocalActorSteamId ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate))
                return false;
            candidate.LocalHandle = localHandle;

            if (!SteamIdCharacterResolver.TryCapture(
                    localHandle,
                    out CharacterHandleContinuation localContinuation,
                    out CharacterHandleFailure _) ||
                localContinuation == null ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate))
                return false;
            candidate.LocalContinuation = localContinuation;

            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    localHandle,
                    out WorldGameObject resolvedLocalPlayer,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(resolvedLocalPlayer, localPlayer) ||
                !IsOperationV3PinnedCaptureRootsCurrent(candidate) ||
                !IsOperationV3CaptureRootsCurrent(candidate))
                return false;

            bool member = transport.IsCurrentLobbyMember(sender);
            if (!IsOperationV3CaptureRootsCurrent(candidate) || !member)
                return false;
            bool compatible = lobby.IsPeerCompatibilityValidated(sender);
            if (!IsOperationV3CaptureRootsCurrent(candidate) || !compatible)
                return false;

            bool senderRoleAdmitted;
            if (localIsHost)
            {
                bool hostPeerAdmitted = lobby.HasCompletedHostPeerAdmission(sender);
                if (!IsOperationV3CaptureRootsCurrent(candidate) ||
                    !hostPeerAdmitted)
                    return false;
                senderRoleAdmitted = online.IsRemotePlayer(sender);
            }
            else
            {
                senderRoleAdmitted =
                    SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID) == sender;
            }
            if (!IsOperationV3CaptureRootsCurrent(candidate) ||
                !senderRoleAdmitted)
                return false;

            if (candidate.RequiresPersonalUseCapability)
            {
                bool capability = PeerSupportsPersonalUseValidation(sender);
                if (!IsOperationV3CaptureRootsCurrent(candidate) || !capability)
                    return false;
            }

            if (subtype == ChestMoveResult ||
                subtype == InventoryOperationV3Codec.NestedChestDepositRequestSubtype)
            {
                // Campaign evidence is captured for chest results and the new
                // nested-deposit witness route only. Legacy flat chest requests
                // keep their existing context-only admission surface.
                // The head read can cross callbacks: recheck the pinned roots.
                CampaignOperationBindingStatus campaignStatus =
                    ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                        transport, session, out CampaignOperationBinding campaignBinding);
                if (!IsOperationV3CaptureRootsCurrent(candidate))
                    return false;
                candidate.TypedCampaignSession =
                    campaignStatus != CampaignOperationBindingStatus.NoTypedCampaign;
                candidate.CampaignBinding =
                    campaignStatus == CampaignOperationBindingStatus.Bound
                        ? campaignBinding
                        : null;
            }

            lease = candidate;
            return true;
        }

        private bool IsOperationV3PinnedCaptureRootsCurrent(
            OperationV3Lease lease)
        {
            return lease != null &&
                ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    lease.PriorIncarnation) &&
                isSyncEnabled && isActiveAndEnabled &&
                ReferenceEquals(InventorySync.Instance, this) &&
                ReferenceEquals(OnlineCoopManager.Instance, lease.Online) &&
                ReferenceEquals(SteamP2PManager.Instance, lease.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, lease.Lobby) &&
                ReferenceEquals(receiverSubscriptionCycle, lease.SubscriptionCycle) &&
                ReferenceEquals(receiverSubscriptionTransport, lease.Transport) &&
                lease.Online != null && lease.Online.IsOnlineCoopEnabled &&
                lease.Lobby != null && lease.Lobby.IsInLobby &&
                MainGame.game_started &&
                lease.Game != null && lease.Save != null &&
                lease.WorldRoot != null && lease.LocalPlayer != null &&
                ReferenceEquals(MainGame.me, lease.Game) &&
                ReferenceEquals(MainGame.me?.save, lease.Save) &&
                ReferenceEquals(MainGame.me?.world_root, lease.WorldRoot) &&
                ReferenceEquals(MainGame.me?.player, lease.LocalPlayer) &&
                ReferenceEquals(
                    lease.Online.LocalPlayerComponent?.wgo,
                    lease.RegisteredLocalPlayer) &&
                SteamIdCharacterResolver.SessionGeneration ==
                    lease.CharacterSessionGeneration;
        }

        private bool TryCaptureLocalHostEgressScope(
            out LocalHostEgressScope scope)
        {
            scope = null;
            object prior = latestInventoryOperationV3Incarnation;
            if (currentInventoryOperationV3Incarnation != null ||
                !InventoryOperationV3Codec.EnsureFieldCoverage())
                return false;

            var online = OnlineCoopManager.Instance;
            var transport = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            object subscriptionCycle = receiverSubscriptionCycle;
            var game = MainGame.me;
            var candidate = new LocalHostEgressScope
            {
                PriorIncarnation = prior,
                Online = online,
                Transport = transport,
                Lobby = lobby,
                SubscriptionCycle = subscriptionCycle,
                CharacterSessionGeneration =
                    SteamIdCharacterResolver.SessionGeneration,
                Game = game,
                Save = game?.save,
                WorldRoot = game?.world_root,
                LocalPlayer = game?.player,
                RegisteredLocalPlayer = online?.LocalPlayerComponent?.wgo
            };
            if (!IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                transport == null ||
                !transport.TryCaptureStateReceiverSessionBinding(
                    out ActorOperationSessionBinding capturedSession) ||
                !IsLocalHostEgressCaptureRootsCurrent(candidate))
                return false;
            if (!IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                online == null || transport == null || lobby == null ||
                candidate.Game == null || candidate.Save == null ||
                candidate.WorldRoot == null || candidate.LocalPlayer == null ||
                !transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) ||
                !ReferenceEquals(session, capturedSession) ||
                session == null || session.Role != ActorOperationSessionRole.Host ||
                session.HostSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId)
                return false;
            candidate.Session = session;
            if (!IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                !transport.IsStateReceiverSessionBound(session) ||
                !IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !online.IsHost)
                return false;

            if (!SteamIdCharacterResolver.TryResolve(
                    session.LocalActorSteamId,
                    out SteamIdCharacterHandle handle,
                    out CharacterHandleFailure _) ||
                handle == null || handle.SteamId != session.LocalActorSteamId)
                return false;
            candidate.LocalHandle = handle;
            if (!IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                !SteamIdCharacterResolver.TryCapture(
                    handle,
                    out CharacterHandleContinuation continuation,
                    out CharacterHandleFailure _) ||
                continuation == null)
                return false;
            candidate.LocalContinuation = continuation;
            if (!SteamIdCharacterResolver.TryResolveLocalWorldObject(
                    handle,
                    out WorldGameObject player,
                    out CharacterHandleFailure _) ||
                !ReferenceEquals(player, candidate.LocalPlayer) ||
                !IsLocalHostEgressCaptureRootsCurrent(candidate))
                return false;

            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID);
            if (!IsLocalHostEgressCaptureRootsCurrent(candidate) ||
                owner.m_SteamID != session.HostSteamId ||
                !online.IsOnlineCoopEnabled ||
                !IsLocalHostEgressCaptureRootsCurrent(candidate))
                return false;

            candidate.Incarnation = new object();
            latestInventoryOperationV3Incarnation = candidate.Incarnation;
            currentInventoryOperationV3Incarnation = candidate.Incarnation;
            if (!IsLocalHostEgressScopePassiveCurrent(candidate))
            {
                EndLocalHostEgressScope(candidate);
                return false;
            }
            scope = candidate;
            return true;
        }

        private bool IsLocalHostEgressCaptureRootsCurrent(
            LocalHostEgressScope scope)
        {
            return scope != null &&
                ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    scope.PriorIncarnation) &&
                currentInventoryOperationV3Incarnation == null &&
                isSyncEnabled && isActiveAndEnabled &&
                ReferenceEquals(InventorySync.Instance, this) &&
                ReferenceEquals(OnlineCoopManager.Instance, scope.Online) &&
                ReferenceEquals(SteamP2PManager.Instance, scope.Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, scope.Lobby) &&
                ReferenceEquals(receiverSubscriptionCycle, scope.SubscriptionCycle) &&
                ReferenceEquals(receiverSubscriptionTransport, scope.Transport) &&
                ReferenceEquals(MainGame.me, scope.Game) &&
                ReferenceEquals(MainGame.me?.save, scope.Save) &&
                ReferenceEquals(MainGame.me?.world_root, scope.WorldRoot) &&
                ReferenceEquals(MainGame.me?.player, scope.LocalPlayer) &&
                ReferenceEquals(
                    scope.Online?.LocalPlayerComponent?.wgo,
                    scope.RegisteredLocalPlayer) &&
                SteamIdCharacterResolver.SessionGeneration ==
                    scope.CharacterSessionGeneration &&
                MainGame.game_started;
        }

        private bool IsLocalHostEgressScopePassiveCurrent(
            LocalHostEgressScope scope)
        {
            if (scope == null || scope.Incarnation == null ||
                !ReferenceEquals(
                    currentInventoryOperationV3Incarnation,
                    scope.Incarnation) ||
                !ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    scope.Incarnation) ||
                !InventoryOperationV3Codec.EnsureFieldCoverage() ||
                !isSyncEnabled || !isActiveAndEnabled ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                !ReferenceEquals(OnlineCoopManager.Instance, scope.Online) ||
                !ReferenceEquals(SteamP2PManager.Instance, scope.Transport) ||
                !ReferenceEquals(SteamLobbyManager.Instance, scope.Lobby) ||
                !ReferenceEquals(receiverSubscriptionCycle, scope.SubscriptionCycle) ||
                !ReferenceEquals(receiverSubscriptionTransport, scope.Transport) ||
                scope.Game == null || scope.Save == null || scope.WorldRoot == null ||
                scope.LocalPlayer == null ||
                !scope.Online.IsOnlineCoopEnabled || !scope.Online.IsHost ||
                !scope.Lobby.IsInLobby ||
                scope.Lobby.CurrentLobbyID.m_SteamID != scope.Session.LobbyId ||
                !ReferenceEquals(MainGame.me, scope.Game) ||
                !ReferenceEquals(MainGame.me?.save, scope.Save) ||
                !ReferenceEquals(MainGame.me?.world_root, scope.WorldRoot) ||
                !ReferenceEquals(MainGame.me?.player, scope.LocalPlayer) ||
                !ReferenceEquals(
                    scope.Online.LocalPlayerComponent?.wgo,
                    scope.RegisteredLocalPlayer) ||
                SteamIdCharacterResolver.SessionGeneration !=
                    scope.CharacterSessionGeneration ||
                !MainGame.game_started)
                return false;

            if (!SteamIdCharacterResolver.TryResume(
                    scope.LocalContinuation,
                    out SteamIdCharacterHandle resumed,
                    out CharacterHandleFailure _))
                return false;
            bool exactActor =
                ReferenceEquals(resumed, scope.LocalHandle) &&
                resumed.SteamId == scope.Session.LocalActorSteamId;
            if (!exactActor)
                return false;
            bool bound = scope.Transport.IsStateReceiverSessionBound(
                scope.Session);
            return bound &&
                ReferenceEquals(MainGame.me?.player, scope.LocalPlayer) &&
                ReferenceEquals(
                    scope.Online.LocalPlayerComponent?.wgo,
                    scope.RegisteredLocalPlayer) &&
                ReferenceEquals(
                    currentInventoryOperationV3Incarnation,
                    scope.Incarnation) &&
                ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    scope.Incarnation);
        }

        private bool IsLocalHostEgressScopeCurrent(LocalHostEgressScope scope)
        {
            if (!IsLocalHostEgressScopePassiveCurrent(scope))
                return false;
            try
            {
                bool bound = scope.Transport.IsStateReceiverSessionBound(
                    scope.Session);
                if (!IsLocalHostEgressScopePassiveCurrent(scope) || !bound)
                    return false;
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(
                    scope.Lobby.CurrentLobbyID);
                return IsLocalHostEgressScopePassiveCurrent(scope) &&
                    owner.m_SteamID == scope.Session.HostSteamId;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void EndLocalHostEgressScope(LocalHostEgressScope scope)
        {
            if (scope?.Incarnation != null &&
                ReferenceEquals(
                    currentInventoryOperationV3Incarnation,
                    scope.Incarnation))
                currentInventoryOperationV3Incarnation = null;
        }

        // Commit only after the entire frame passed structural, role and pure
        // Item preflight. If a newer valid receive completed during any active
        // query above, PriorIncarnation prevents this older packet adopting it.
        private bool CommitOperationV3Lease(OperationV3Lease lease)
        {
            if (!IsOperationV3CaptureRootsCurrent(lease))
                return false;
            InvalidateLocalOperationInvocation();
            var incarnation = new object();
            lease.Incarnation = incarnation;
            latestInventoryOperationV3Incarnation = incarnation;
            currentInventoryOperationV3Incarnation = incarnation;
            return IsOperationV3LeasePassiveCurrent(lease);
        }

        // This is the coarse active proof at phase boundaries. Every native or
        // otherwise callback-capable call must be followed by the passive proof
        // before the operation performs another write.
        private bool IsOperationV3LeaseCurrent(OperationV3Lease lease)
        {
            if (!IsOperationV3LeasePassiveCurrent(lease))
                return false;
            try
            {
                bool member = lease.Transport.IsCurrentLobbyMember(lease.Sender);
                if (!IsOperationV3LeasePassiveCurrent(lease) || !member)
                    return false;
                bool compatible = lease.Lobby.IsPeerCompatibilityValidated(
                    lease.Sender);
                if (!IsOperationV3LeasePassiveCurrent(lease) || !compatible)
                    return false;

                if (lease.LocalIsHost)
                {
                    bool peerAdmitted = lease.Lobby.HasCompletedHostPeerAdmission(
                        lease.Sender);
                    if (!IsOperationV3LeasePassiveCurrent(lease) || !peerAdmitted)
                        return false;
                    bool remote = lease.Online.IsRemotePlayer(lease.Sender);
                    if (!IsOperationV3LeasePassiveCurrent(lease) || !remote)
                        return false;
                }
                else
                {
                    CSteamID owner = SteamMatchmaking.GetLobbyOwner(
                        lease.Lobby.CurrentLobbyID);
                    if (!IsOperationV3LeasePassiveCurrent(lease) ||
                        owner != lease.Sender)
                        return false;
                }

                if (lease.RequiresPersonalUseCapability)
                {
                    bool capability = PeerSupportsPersonalUseValidation(
                        lease.Sender);
                    if (!IsOperationV3LeasePassiveCurrent(lease) || !capability)
                        return false;
                }

                return IsOperationV3LeasePassiveCurrent(lease);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Terminal passive comparison: it performs no Steam member, owner or
        // character-world resolution queries. Continuations prove the exact
        // sender/local admission incarnations, not merely equal Steam IDs.
        private bool IsOperationV3LeasePassiveCurrent(OperationV3Lease lease)
        {
            if (lease == null || lease.Incarnation == null ||
                !ReferenceEquals(
                    currentInventoryOperationV3Incarnation,
                    lease.Incarnation) ||
                !ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    lease.Incarnation) ||
                !InventoryOperationV3Codec.EnsureFieldCoverage() ||
                !IsOperationV3ReferencesCurrent(lease))
                return false;

            return true;
        }

        private bool IsOperationV3CaptureRootsCurrent(OperationV3Lease lease)
        {
            return lease != null &&
                ReferenceEquals(
                    latestInventoryOperationV3Incarnation,
                    lease.PriorIncarnation) &&
                IsOperationV3ReferencesCurrent(lease);
        }

        private bool IsOperationV3ReferencesCurrent(OperationV3Lease lease)
        {
            if (lease == null || !MainGame.game_started ||
                !isSyncEnabled || !isActiveAndEnabled ||
                !ReferenceEquals(InventorySync.Instance, this) ||
                !ReferenceEquals(OnlineCoopManager.Instance, lease.Online) ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lease.Lobby) ||
                !ReferenceEquals(receiverSubscriptionCycle, lease.SubscriptionCycle) ||
                !ReferenceEquals(receiverSubscriptionTransport, lease.Transport) ||
                !lease.Online.IsOnlineCoopEnabled ||
                !lease.Lobby.IsInLobby ||
                lease.Lobby.CurrentLobbyID.m_SteamID != lease.Session.LobbyId ||
                !lease.Lobby.HasCachedPeerCompatibility(
                    lease.Sender.m_SteamID) ||
                !lease.Transport.HasCompletedLobbyPeerAdmission(lease.Sender) ||
                !ReferenceEquals(MainGame.me, lease.Game) ||
                !ReferenceEquals(MainGame.me?.save, lease.Save) ||
                !ReferenceEquals(MainGame.me?.world_root, lease.WorldRoot) ||
                !ReferenceEquals(MainGame.me?.player, lease.LocalPlayer) ||
                !ReferenceEquals(lease.Online.LocalPlayerComponent?.wgo,
                    lease.RegisteredLocalPlayer) ||
                SteamIdCharacterResolver.SessionGeneration !=
                    lease.CharacterSessionGeneration ||
                !lease.Transport.IsStateReceiverSessionBound(lease.Session) ||
                lease.Online.IsHost != lease.LocalIsHost)
                return false;

            if (lease.LocalContinuation != null &&
                (!SteamIdCharacterResolver.TryResume(
                    lease.LocalContinuation,
                    out SteamIdCharacterHandle resumedLocal,
                    out CharacterHandleFailure _) ||
                 !ReferenceEquals(resumedLocal, lease.LocalHandle) ||
                 resumedLocal.SteamId != lease.Session.LocalActorSteamId))
                return false;

            if (lease.SenderContinuation != null &&
                (!SteamIdCharacterResolver.TryResume(
                    lease.SenderContinuation,
                    out SteamIdCharacterHandle resumedSender,
                    out CharacterHandleFailure _) ||
                 !ReferenceEquals(resumedSender, lease.SenderHandle) ||
                 resumedSender.SteamId != lease.Sender.m_SteamID))
                return false;

            // Continuation resumption is registry-local; these final roots stay
            // terminal so equal-ID replacements cannot be silently adopted.
            return ReferenceEquals(MainGame.me?.player, lease.LocalPlayer) &&
                ReferenceEquals(lease.Online.LocalPlayerComponent?.wgo,
                    lease.RegisteredLocalPlayer);
        }

        private void EndInventoryOperationV3Lease(OperationV3Lease lease)
        {
            if (lease != null && lease.Incarnation != null &&
                ReferenceEquals(
                    currentInventoryOperationV3Incarnation,
                    lease.Incarnation))
                currentInventoryOperationV3Incarnation = null;
        }

        private object BeginRemoteApplyScope(OperationV3Lease lease)
        {
            return IsOperationV3LeasePassiveCurrent(lease)
                ? BeginRemoteApplyScope()
                : null;
        }

        private object BeginRemoteApplyScope()
        {
            var scope = new RemoteApplyScope
            {
                Parent = currentRemoteApplyScope,
                ResetIncarnation = remoteApplyResetIncarnation
            };
            currentRemoteApplyScope = scope;
            isApplyingRemote = true;
            return scope;
        }

        private void EndRemoteApplyScope(object scope)
        {
            if (!(scope is RemoteApplyScope ownedScope))
                return;
            ownedScope.Ended = true;
            if (!ReferenceEquals(
                    ownedScope.ResetIncarnation,
                    remoteApplyResetIncarnation) ||
                !ReferenceEquals(currentRemoteApplyScope, ownedScope))
                return;

            currentRemoteApplyScope = ownedScope.Parent;
            while (currentRemoteApplyScope != null &&
                   (currentRemoteApplyScope.Ended ||
                    !ReferenceEquals(
                        currentRemoteApplyScope.ResetIncarnation,
                        remoteApplyResetIncarnation)))
            {
                currentRemoteApplyScope = currentRemoteApplyScope.Parent;
            }
            isApplyingRemote = currentRemoteApplyScope != null;
        }

        private void RecoverLeakedRemoteApplyScope()
        {
            CoopMod.Logger.LogWarning(
                "[InventorySync] A remote inventory apply was still marked active at the start of a frame; " +
                "clearing it so inventory sends resume.");
            ResetRemoteApplyScope();
        }

        private void ResetRemoteApplyScope()
        {
            remoteApplyResetIncarnation = new object();
            currentRemoteApplyScope = null;
            isApplyingRemote = false;
        }

        private void ResetInventoryOperationV3Incarnation()
        {
            ResetLocalOperationInvocation();
            ResetDeferredNestedChestDepositIntent();
            chestMoveCaptureResetIncarnation = new object();
            chestMoveCaptureDepth = 0;
            currentInventoryOperationV3Incarnation = null;
            latestInventoryOperationV3Incarnation = new object();
        }

        partial void ResetDeferredNestedChestDepositIntent();
    }
}
