using System;
using System.Reflection;
using System.Threading;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private const BindingFlags StartupInstanceFields =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly FieldInfo StartupSavedInventoryField =
            typeof(GameSave).GetField("_inventory", StartupInstanceFields);

        private enum NativeStartupReceiptPhase
        {
            Prepared = 0,
            SpawnStarted = 1,
            SpawnPromoted = 2,
            TailCompleted = 3,
            Retired = 4,
            TailCompleting = 5
        }

        private enum NativeReceivedClientActivationPhase
        {
            NotRequired = 0,
            PendingLocalSpawn = 1,
            PendingClientActivation = 2,
            Active = 3,
            Retired = 4
        }

        private enum NativeTypedHostActivationPhase
        {
            NotRequired = 0,
            PendingLocalSpawn = 1,
            PendingHostActivation = 2,
            ClaimedBeforeCall = 3,
            HostInProgress = 4,
            Active = 5,
            Retired = 6
        }

        /// <summary>
        /// The newest sealed startup receipt. It is addressable only so the
        /// no-first-Intro ready path can register the own-install against its
        /// exact receipt; every read revalidates the owning entry and phase.
        /// </summary>
        private object currentNativeStartupSealedReceipt;

        /// <summary>
        /// This private entry claim is captured at the original native method
        /// entry, before the existing install prefix can call native getters,
        /// logging, storage, Steam, or other callback-capable operations.
        /// Only this manager can produce or validate it.
        /// </summary>
        private sealed class NativeStartupEntryAdmission :
            INativeTypedHostInstallAdmission
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly MethodBase StartMethod;
            internal readonly object StartCallIdentity = new object();
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object WorldRoot;
            internal readonly WorldGenerationNativeRoots WorldRoots;
            internal readonly TypedCheckpointCustody SelectedHead;
            internal readonly CampaignRevisionReference SelectedReference;
            internal readonly TypedCheckpointCharacter SelectedCharacter;
            internal readonly object ActiveWorldCustody;
            internal readonly SteamLobbyManager Lobby;
            internal readonly OnlineCoopManager Online;
            internal readonly SteamP2PManager Transport;
            internal readonly GameLoadSync LoadSync;
            internal readonly object WorldEntryCycle;
            internal readonly ActorOperationSessionBinding ActorSession;
            internal readonly WorldEntryLoadAttempt WorldEntryAttempt;
            internal readonly ulong LobbyId;
            internal readonly ulong LocalActorSteamId;
            internal readonly bool WasLocalHost;
            internal readonly bool RequiresReceivedClientActivation;
            internal readonly bool RequiresNativeTypedHostActivation;
            internal readonly bool CreatedNativeTypedHostPreparation;
            internal readonly ulong HostActivationPeerSteamId;
            /// <summary>
            /// True only for the exact solo-host existing-save entry: the
            /// authenticated local host is the sole member of its current
            /// lobby, so no nonlocal roster peer exists to authorize the
            /// typed host activation. It is false for every peer entry and is
            /// revalidated together with the roster on each callback.
            /// </summary>
            internal readonly bool SoloHostInstall;
            internal readonly ulong CharacterSessionGeneration;
            internal readonly CharacterHandleContinuation Preparation;
            internal readonly SteamIdCharacterHandle CharacterHandle;
            internal readonly object CharacterAttempt;
            internal readonly JoinerProfile InitialProfile;
            internal readonly Item SavedInventoryItem;
            internal readonly Vector3 SelectedPosition;
            /// <summary>
            /// Non-null only for a new-game entrant: the exact announced H2
            /// this entry admitted, captured at entry and compared afterwards
            /// instead of the enrollment that retires after handoff.
            /// </summary>
            internal readonly CampaignRevisionReference BootstrapH2Reference;
            internal int ReceivedClientActivationPhase;
            internal object ReceivedClientActivationToken;
            internal int HostActivationPhase;
            internal object HostActivationClaim;

            internal NativeStartupEntryAdmission(JoinerProfileManager owner,
                MethodBase startMethod, MainGame game, GameSave save,
                SaveSlotData slot, object worldRoot,
                WorldGenerationNativeRoots worldRoots,
                TypedCheckpointCustody selectedHead,
                TypedCheckpointCharacter selectedCharacter,
                object activeWorldCustody, SteamLobbyManager lobby,
                OnlineCoopManager online, SteamP2PManager transport,
                GameLoadSync loadSync, object worldEntryCycle,
                ActorOperationSessionBinding actorSession,
                WorldEntryLoadAttempt worldEntryAttempt, ulong lobbyId,
                ulong localActorSteamId, bool wasLocalHost,
                ulong characterSessionGeneration,
                CharacterHandleContinuation preparation,
                SteamIdCharacterHandle characterHandle,
                object characterAttempt, JoinerProfile initialProfile,
                Item savedInventoryItem, Vector3 selectedPosition,
                CampaignRevisionReference bootstrapH2Reference = null,
                bool requiresReceivedClientActivation = false,
                bool requiresNativeTypedHostActivation = false,
                bool createdNativeTypedHostPreparation = false,
                ulong hostActivationPeerSteamId = 0UL,
                bool soloHostInstall = false)
            {
                BootstrapH2Reference = bootstrapH2Reference;
                RequiresReceivedClientActivation = requiresReceivedClientActivation;
                RequiresNativeTypedHostActivation = requiresNativeTypedHostActivation;
                CreatedNativeTypedHostPreparation =
                    createdNativeTypedHostPreparation;
                HostActivationPeerSteamId = hostActivationPeerSteamId;
                SoloHostInstall = soloHostInstall && hostActivationPeerSteamId == 0UL;
                ReceivedClientActivationPhase = requiresReceivedClientActivation
                    ? (int)NativeReceivedClientActivationPhase.PendingLocalSpawn
                    : (int)NativeReceivedClientActivationPhase.NotRequired;
                HostActivationPhase = requiresNativeTypedHostActivation
                    ? (int)NativeTypedHostActivationPhase.PendingLocalSpawn
                    : (int)NativeTypedHostActivationPhase.NotRequired;
                Owner = owner;
                StartMethod = startMethod;
                Game = game;
                Save = save;
                Slot = slot;
                WorldRoot = worldRoot;
                WorldRoots = worldRoots;
                SelectedHead = selectedHead;
                SelectedReference = selectedHead?.SelectedReference;
                SelectedCharacter = selectedCharacter;
                ActiveWorldCustody = activeWorldCustody;
                Lobby = lobby;
                Online = online;
                Transport = transport;
                LoadSync = loadSync;
                WorldEntryCycle = worldEntryCycle;
                ActorSession = actorSession;
                WorldEntryAttempt = worldEntryAttempt;
                LobbyId = lobbyId;
                LocalActorSteamId = localActorSteamId;
                WasLocalHost = wasLocalHost;
                CharacterSessionGeneration = characterSessionGeneration;
                Preparation = preparation;
                CharacterHandle = characterHandle;
                CharacterAttempt = characterAttempt;
                InitialProfile = initialProfile;
                SavedInventoryItem = savedInventoryItem;
                SelectedPosition = selectedPosition;
            }

            // An ordinary entry loads a typed existing save; a new-game entry
            // exists only for an entrant whose admitted head is its exact
            // announced H2.
            private bool IsWorldEntryShapeCurrent() => !WorldEntryAttempt.IsNewGame ||
                (BootstrapH2Reference != null &&
                 BootstrapH2Reference.Equals(SelectedReference));

            private bool IsReceivedClientActivationCurrent()
            {
                if (!RequiresReceivedClientActivation)
                    return RequiresNativeTypedHostActivation ||
                        Online?.IsOnlineCoopEnabled == true;

                if (!IsExactReceivedClientStartupShape()) return false;

                NativeReceivedClientActivationPhase phase =
                    (NativeReceivedClientActivationPhase)Volatile.Read(
                        ref ReceivedClientActivationPhase);
                if (phase == NativeReceivedClientActivationPhase.PendingLocalSpawn)
                    return Online != null && !Online.IsOnlineCoopEnabled &&
                        !Online.IsHost && !MainGame.game_started;
                if (phase == NativeReceivedClientActivationPhase.PendingClientActivation)
                {
                    if (Online == null || MainGame.game_started || Online.IsHost)
                        return false;
                    if (!Online.IsOnlineCoopEnabled) return true;
                    return ReceivedClientActivationToken is
                            NativeReceivedClientActivationToken token &&
                        ReferenceEquals(token.Entry, this) &&
                        ReferenceEquals(token.Online, Online) &&
                        ReferenceEquals(Online.LocalPlayerComponent, token.ExactComponent) &&
                        ReferenceEquals(Game?.player, token.ExactComponent?.wgo) &&
                        ReferenceEquals(token.ExactComponent?.wgo?.data,
                            token.Receipt?.InstalledItem);
                }
                if (phase != NativeReceivedClientActivationPhase.Active ||
                    Online == null || !Online.IsOnlineCoopEnabled || Online.IsHost ||
                    ReceivedClientActivationToken is not
                        NativeReceivedClientActivationToken activeToken)
                    return false;
                return ReferenceEquals(activeToken.Entry, this) &&
                    ReferenceEquals(activeToken.Online, Online) &&
                    ReferenceEquals(Online.LocalPlayerComponent,
                        activeToken.ExactComponent) &&
                    ReferenceEquals(Game?.player, activeToken.ExactComponent?.wgo) &&
                    ReferenceEquals(activeToken.ExactComponent?.wgo?.data,
                        activeToken.Receipt?.InstalledItem);
            }

            internal bool IsReceivedClientActivationActive() =>
                !RequiresReceivedClientActivation ||
                Volatile.Read(ref ReceivedClientActivationPhase) ==
                    (int)NativeReceivedClientActivationPhase.Active;

            private bool IsNativeTypedHostActivationCurrent()
            {
                if (!RequiresNativeTypedHostActivation)
                    return true;

                NativeTypedHostActivationPhase phase =
                    (NativeTypedHostActivationPhase)Volatile.Read(
                        ref HostActivationPhase);
                if (phase == NativeTypedHostActivationPhase.PendingLocalSpawn)
                    return IsPendingTypedHostInstallContextCurrent();

                if (SoloHostInstall)
                {
                    // The solo host never enters a peer activation phase: no
                    // nonlocal peer exists to enable online co-op for. Its
                    // own-character install was admitted while the lobby was
                    // exactly one member, so only the post-spawn projection is
                    // checked here. A later running join may enable online
                    // co-op for another peer without invalidating this host's
                    // already-admitted own-character startup.
                    return phase == NativeTypedHostActivationPhase.Active &&
                        HostActivationClaim == null && Online != null &&
                        ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                        (!Online.IsOnlineCoopEnabled || Online.IsHost) &&
                        IsSoloHostAuthorizationCurrent(
                            requireSoloRoster: false);
                }

                if (phase != NativeTypedHostActivationPhase.PendingHostActivation &&
                    phase != NativeTypedHostActivationPhase.ClaimedBeforeCall &&
                    phase != NativeTypedHostActivationPhase.HostInProgress &&
                    phase != NativeTypedHostActivationPhase.Active)
                    return false;

                if (!(HostActivationClaim is
                        NativeTypedHostActivationToken token) ||
                    !ReferenceEquals(token.Entry, this) ||
                    token.PeerSteamId != HostActivationPeerSteamId ||
                    token.PeerSteamId == 0UL || token.Receipt == null ||
                    token.ExactComponent == null || Online == null ||
                    (phase != NativeTypedHostActivationPhase.Active &&
                     MainGame.game_started) ||
                    (Online.LocalPlayerComponent != null &&
                     !ReferenceEquals(Online.LocalPlayerComponent,
                        token.ExactComponent)) ||
                    !ReferenceEquals(Game?.player, token.ExactComponent.wgo) ||
                    !ReferenceEquals(token.ExactComponent.wgo?.data,
                        token.Receipt.InstalledItem) ||
                    !IsAuthorizedHostActivationPeerCurrent())
                    return false;

                if (phase == NativeTypedHostActivationPhase.Active)
                    return Online.IsOnlineCoopEnabled && Online.IsHost &&
                        ReferenceEquals(Online.LocalPlayerComponent,
                            token.ExactComponent);

                if (phase == NativeTypedHostActivationPhase.PendingHostActivation ||
                    phase == NativeTypedHostActivationPhase.ClaimedBeforeCall)
                    return !Online.IsOnlineCoopEnabled && !Online.IsHost &&
                        Online.LocalPlayerComponent == null;

                // The guarded manager route enters this phase immediately
                // before setting its exact host component. The nested remote
                // spawn prefix may then re-enter while online is still false;
                // only this receipt/component/peer claim admits that interval.
                return phase == NativeTypedHostActivationPhase.HostInProgress &&
                    (!Online.IsOnlineCoopEnabled || Online.IsHost) && Online.IsHost &&
                    ReferenceEquals(Online.LocalPlayerComponent,
                        token.ExactComponent);
            }

            internal bool IsPendingTypedHostInstallContextCurrent()
            {
                // Capture the pending host authorization state before any
                // callback-capable lobby, transport, custody, or Steam query.
                // The final fence below must still see this exact phase/token.
                NativeTypedHostActivationPhase capturedPhase =
                    (NativeTypedHostActivationPhase)Volatile.Read(
                        ref HostActivationPhase);
                object capturedClaim = HostActivationClaim;
                if (!RequiresNativeTypedHostActivation || Online == null ||
                    MainGame.game_started ||
                    !ReferenceEquals(Owner?.pendingNativeTypedHostActivationEntry,
                        this) || !WasLocalHost || Lobby?.IsInLobby != true ||
                    !Lobby.IsHost || Lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                    ActorSession?.Role != ActorOperationSessionRole.Host ||
                    ActorSession.LocalActorSteamId != LocalActorSteamId ||
                    ActorSession.HostSteamId != LocalActorSteamId ||
                    WorldEntryAttempt == null || WorldEntryAttempt.IsNewGame ||
                    !ReferenceEquals(Transport?.WorldEntryAdmissionSession,
                        ActorSession) ||
                    !ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                        WorldEntryAttempt) ||
                    !Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt) ||
                    !WorldEntryAttempt.MatchesSession(ActorSession) ||
                    SelectedHead == null || SelectedHead.IsReceivedEntrySource ||
                    !ReferenceEquals(SelectedHead.SelectedReference,
                        SelectedReference) ||
                    !SelectedHead.IsCurrentForDecodedSave(Save) ||
                    !SelectedHead.IsSourceLifetimeCurrent() ||
                    !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        ActiveWorldCustody, Save, SelectedHead) ||
                    !ReferenceEquals(MainGame.me, Game) ||
                    !ReferenceEquals(Game?.save, Save) ||
                    !ReferenceEquals(Game?.save_slot, Slot) ||
                    !ReferenceEquals(Game?.world_root, WorldRoot) ||
                    !ReferenceEquals(Slot?.linked_save, Save) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(Owner, JoinerProfileManager.Instance) ||
                    !LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(
                        Save) || !SteamManager.Initialized ||
                    !SteamIdCharacterResolver.IsSessionActive ||
                    SteamIdCharacterResolver.SessionGeneration !=
                        CharacterSessionGeneration)
                    return false;

                if (!IsPendingHostInstallPhaseAndProjectionCurrent(
                        capturedPhase, capturedClaim))
                    return false;

                ulong localActor = SteamUser.GetSteamID().m_SteamID;
                bool authorityStillCurrent = localActor == LocalActorSteamId &&
                    CharacterHandle?.SteamId == LocalActorSteamId &&
                    IsAuthorizedHostActivationPeerCurrent();
                if (!authorityStillCurrent || !IsEntryOwnerAndRootsCurrent())
                    return false;

                // Steam/transport validation above can re-enter and retire or
                // replace this entry without changing its native roots. The
                // last admission check is deliberately callback-free and
                // restores the pending-entry, profile, phase/token, and online
                // projection fences immediately before Restore may mutate.
                return IsPendingEntryOwnerAndRootsCurrent() &&
                    IsPendingHostInstallPhaseAndProjectionCurrent(
                        capturedPhase, capturedClaim);
            }

            private bool IsPendingHostInstallPhaseAndProjectionCurrent(
                NativeTypedHostActivationPhase expectedPhase,
                object expectedClaim)
            {
                if (!RequiresNativeTypedHostActivation || Online == null ||
                    MainGame.game_started ||
                    Volatile.Read(ref HostActivationPhase) !=
                        (int)expectedPhase ||
                    !ReferenceEquals(HostActivationClaim, expectedClaim))
                    return false;

                bool pendingPhase = expectedPhase ==
                        NativeTypedHostActivationPhase.PendingLocalSpawn ||
                    expectedPhase ==
                        NativeTypedHostActivationPhase.PendingHostActivation ||
                    expectedPhase ==
                        NativeTypedHostActivationPhase.ClaimedBeforeCall;
                if (pendingPhase)
                {
                    bool exactClaim = expectedPhase ==
                            NativeTypedHostActivationPhase.PendingLocalSpawn
                        ? expectedClaim == null
                        : expectedClaim is
                            NativeTypedHostActivationToken pendingToken &&
                          ReferenceEquals(pendingToken.Entry, this) &&
                          ReferenceEquals(pendingToken.Receipt?.Entry, this) &&
                          ReferenceEquals(pendingToken.ExactComponent,
                              pendingToken.Receipt?.PromotedComponent) &&
                          ReferenceEquals(pendingToken.Online, Online) &&
                          pendingToken.PeerSteamId == HostActivationPeerSteamId &&
                          (NativeStartupReceiptPhase)Volatile.Read(
                              ref pendingToken.Receipt.Phase) ==
                              NativeStartupReceiptPhase.SpawnPromoted;
                    return exactClaim && !Online.IsOnlineCoopEnabled &&
                        !Online.IsHost && Online.LocalPlayerComponent == null;
                }

                return expectedPhase ==
                        NativeTypedHostActivationPhase.HostInProgress &&
                    expectedClaim is NativeTypedHostActivationToken token &&
                    ReferenceEquals(token.Entry, this) &&
                    ReferenceEquals(token.Receipt?.Entry, this) &&
                    ReferenceEquals(token.ExactComponent,
                        token.Receipt?.PromotedComponent) &&
                    ReferenceEquals(token.Online, Online) &&
                    token.PeerSteamId == HostActivationPeerSteamId &&
                    (NativeStartupReceiptPhase)Volatile.Read(
                        ref token.Receipt.Phase) ==
                        NativeStartupReceiptPhase.SpawnPromoted &&
                    Online.IsHost &&
                    ReferenceEquals(Online.LocalPlayerComponent,
                        token.ExactComponent) &&
                    ReferenceEquals(Game?.player, token.ExactComponent?.wgo) &&
                    ReferenceEquals(token.ExactComponent?.wgo?.data,
                        token.Receipt?.InstalledItem);
            }

            bool INativeTypedHostInstallAdmission.IsCurrentForPendingInstall(
                TypedCheckpointCustody typedCheckpoint, object activeWorldCustody,
                GameSave exactSave, SteamIdCharacterHandle localCharacter) =>
                RequiresNativeTypedHostActivation &&
                ReferenceEquals(SelectedHead, typedCheckpoint) &&
                ReferenceEquals(ActiveWorldCustody, activeWorldCustody) &&
                ReferenceEquals(Save, exactSave) &&
                ReferenceEquals(CharacterHandle, localCharacter) &&
                IsPendingTypedHostInstallContextCurrent();

            private bool IsPendingEntryOwnerAndRootsCurrent() =>
                !RequiresNativeTypedHostActivation
                    ? IsEntryOwnerAndRootsCurrent()
                    : ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                ReferenceEquals(Owner?.pendingNativeTypedHostActivationEntry,
                    this) &&
                ReferenceEquals(Owner?.preparedCharacterLoadAttempt,
                    CharacterAttempt) &&
                ReferenceEquals(Owner?.pendingCharacterContinuation,
                    Preparation) &&
                ReferenceEquals(Owner?.pendingCharacterHandle, CharacterHandle) &&
                !Owner.rejectedPreparedLoad &&
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save) &&
                ReferenceEquals(StartupSavedInventoryField?.GetValue(Save),
                    SavedInventoryItem) &&
                IsExactPendingProfileTransition() &&
                ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryCycle,
                    WorldEntryCycle) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(Transport?.WorldEntryAdmissionSession,
                    ActorSession) &&
                ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                    WorldEntryAttempt) &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration ==
                    CharacterSessionGeneration;

            internal bool IsAuthorizedHostActivationPeerCurrent()
            {
                if (HostActivationPeerSteamId == 0UL)
                    return SoloHostInstall &&
                        IsSoloHostAuthorizationCurrent(requireSoloRoster: true);
                if (Lobby?.IsInLobby != true || !Lobby.IsHost ||
                    Lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                    HostActivationPeerSteamId == 0UL ||
                    HostActivationPeerSteamId == LocalActorSteamId ||
                    !WorldEntryAttempt.Contains(HostActivationPeerSteamId) ||
                    SteamMatchmaking.GetLobbyOwner(Lobby.CurrentLobbyID).m_SteamID !=
                        LocalActorSteamId)
                    return false;
                int count = Lobby.GetLobbyMemberCount();
                bool found = false;
                for (int i = 0; i < count; i++)
                {
                    if (SteamMatchmaking.GetLobbyMemberByIndex(
                            Lobby.CurrentLobbyID, i).m_SteamID ==
                        HostActivationPeerSteamId)
                    {
                        found = true;
                        break;
                    }
                }
                return found && Lobby.IsInLobby && Lobby.IsHost &&
                    Lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                    Lobby.GetLobbyMemberCount() == count &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    ActorSession?.Role == ActorOperationSessionRole.Host &&
                    ActorSession.LocalActorSteamId == LocalActorSteamId &&
                    ActorSession.HostSteamId == LocalActorSteamId &&
                    ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                        WorldEntryAttempt) &&
                    WorldEntryAttempt.Contains(HostActivationPeerSteamId) &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt);
            }

            /// <summary>
            /// The exact solo-host substitute for a nonlocal activation peer:
            /// the authenticated local host of a current one-member lobby,
            /// bound to this entry's exact session, attempt, and typed
            /// custody. <paramref name="requireSoloRoster"/> keeps the roster
            /// part of the check while the own-character install is being
            /// prepared, so a peer joining during preparation invalidates the
            /// authorization instead of leaving it stale. After spawn the
            /// admitted world no longer depends on the roster, which lets a
            /// later running join proceed without invalidating this host's
            /// already-admitted startup.
            /// </summary>
            private bool IsSoloHostAuthorizationCurrent(bool requireSoloRoster)
            {
                if (!SoloHostInstall || HostActivationPeerSteamId != 0UL ||
                    Lobby?.IsInLobby != true || !Lobby.IsHost ||
                    Lobby.CurrentLobbyID.m_SteamID != LobbyId ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    Online == null || Transport == null ||
                    ActorSession?.Role != ActorOperationSessionRole.Host ||
                    ActorSession.LocalActorSteamId != LocalActorSteamId ||
                    ActorSession.HostSteamId != LocalActorSteamId ||
                    ActorSession.LobbyId != LobbyId ||
                    WorldEntryAttempt == null || WorldEntryAttempt.IsNewGame ||
                    WorldEntryAttempt.LobbyId != LobbyId ||
                    WorldEntryAttempt.HostSteamId != LocalActorSteamId ||
                    !WorldEntryAttempt.Contains(LocalActorSteamId) ||
                    !ReferenceEquals(Transport.WorldEntryAdmissionSession,
                        ActorSession) ||
                    !ReferenceEquals(Transport.ActiveWorldEntryAttempt,
                        WorldEntryAttempt) ||
                    SelectedHead == null || SelectedHead.IsReceivedEntrySource ||
                    !ReferenceEquals(SelectedHead.SelectedReference,
                        SelectedReference) ||
                    Save == null || !SteamManager.Initialized)
                    return false;

                ulong localActor = SteamUser.GetSteamID().m_SteamID;
                CSteamID lobbyId = Lobby.CurrentLobbyID;
                bool ownerIsLocal =
                    SteamMatchmaking.GetLobbyOwner(lobbyId).m_SteamID ==
                        LocalActorSteamId;
                bool custodyCurrent =
                    SelectedHead.IsCurrentForDecodedSave(Save) &&
                    SelectedHead.IsSourceLifetimeCurrent() &&
                    LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        ActiveWorldCustody, Save, SelectedHead);
                if (localActor != LocalActorSteamId || !ownerIsLocal ||
                    !custodyCurrent ||
                    !Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt))
                    return false;

                if (requireSoloRoster)
                {
                    if (Lobby.GetLobbyMemberCount() != 1)
                        return false;
                    if (SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, 0)
                            .m_SteamID != LocalActorSteamId)
                        return false;
                }

                // The Steam and custody reads above may re-enter. Restore the
                // pinned entry, lobby, session, attempt, custody, and roster
                // facts last so a joined peer or replaced successor cannot be
                // adopted by this solo authorization.
                return ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    Lobby.IsInLobby && Lobby.IsHost &&
                    Lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                    ActorSession?.Role == ActorOperationSessionRole.Host &&
                    ActorSession.LocalActorSteamId == LocalActorSteamId &&
                    ActorSession.HostSteamId == LocalActorSteamId &&
                    ActorSession.LobbyId == LobbyId &&
                    ReferenceEquals(Transport.WorldEntryAdmissionSession,
                        ActorSession) &&
                    ReferenceEquals(Transport.ActiveWorldEntryAttempt,
                        WorldEntryAttempt) &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt) &&
                    SelectedHead.IsCurrentForDecodedSave(Save) &&
                    SelectedHead.IsSourceLifetimeCurrent() &&
                    LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                        ActiveWorldCustody, Save, SelectedHead) &&
                    (!requireSoloRoster ||
                     Lobby.GetLobbyMemberCount() == 1);
            }

            /// <summary>
            /// Callback-free own-install projection for the active campaign
            /// enrollment row. A peer host enables online co-op for its peer at
            /// spawn; a solo host has no peer to enable it for, so its exact
            /// admitted entry projection stands in until a running join later
            /// publishes the ordinary host projection.
            /// </summary>
            internal bool IsSoloHostEnrollmentProjectionCurrent(
                PlayerComponent installedComponent)
            {
                if (!SoloHostInstall || HostActivationClaim != null ||
                    Volatile.Read(ref HostActivationPhase) !=
                        (int)NativeTypedHostActivationPhase.Active ||
                    Online == null || installedComponent == null ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    Lobby?.IsInLobby != true || !Lobby.IsHost ||
                    Lobby.CurrentLobbyID.m_SteamID != LobbyId)
                    return false;
                return Online.IsHost &&
                    ReferenceEquals(Online.LocalPlayerComponent,
                        installedComponent);
            }

            /// <summary>
            /// Bounded, code-owned facts for the spawn refusal path. It mirrors
            /// <see cref="IsEntryCurrent"/>'s top-level conjuncts so a real
            /// refusal names its stage without exposing save or actor payloads.
            /// </summary>
            internal string DescribeEntryCurrentFacts()
            {
                bool route = IsAuthenticatedOwnHostEntryCurrent();
                bool resumed = SteamIdCharacterResolver.TryResume(Preparation,
                    out SteamIdCharacterHandle currentHandle, out _) &&
                    ReferenceEquals(currentHandle, CharacterHandle);
                bool custody = LocalHostNativeReadCoordinator
                    .IsCapturedTypedStartupCustodyCurrent(ActiveWorldCustody,
                        Save, SelectedHead, WorldRoots);
                bool attempt = Transport != null &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt);
                bool loadCycle = LoadSync != null &&
                    ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                    IsNativeStartupLoadCycleCurrent();
                bool inventory = ReferenceEquals(
                    StartupSavedInventoryField?.GetValue(Save), SavedInventoryItem);
                bool profile = IsExactPendingProfileTransition();
                bool pendingOwner = IsPendingEntryOwnerAndRootsCurrent();
                bool soloRoster = !SoloHostInstall ||
                    IsSoloHostAuthorizationCurrent(requireSoloRoster: true);
                return "route=" + route + " resumed=" + resumed +
                    " custody=" + custody + " attempt=" + attempt +
                    " loadCycle=" + loadCycle + " inventory=" + inventory +
                    " profile=" + profile + " pendingOwner=" + pendingOwner +
                    " soloRoster=" + soloRoster +
                    " gameStarted=" + MainGame.game_started;
            }

            internal bool IsRequiredStartupActivationActive() =>
                (!RequiresReceivedClientActivation ||
                 Volatile.Read(ref ReceivedClientActivationPhase) ==
                    (int)NativeReceivedClientActivationPhase.Active) &&
                (!RequiresNativeTypedHostActivation ||
                 Volatile.Read(ref HostActivationPhase) ==
                    (int)NativeTypedHostActivationPhase.Active);

            /// <summary>
            /// The host-side authenticated route for this exact entry. A peer
            /// entry keeps the pending-install admission the original capture
            /// checked. A solo entry has no later peer activation, so it keeps
            /// its own roster-bound solo authorization current instead; the
            /// roster part is required only while the install is still pending.
            /// </summary>
            private bool IsAuthenticatedOwnHostEntryCurrent() =>
                SoloHostInstall
                    ? IsSoloHostAuthorizationCurrent(
                        Volatile.Read(ref HostActivationPhase) ==
                            (int)NativeTypedHostActivationPhase.PendingLocalSpawn)
                    : Owner.IsAuthenticatedTypedHostInstallContext(SelectedHead,
                        ActiveWorldCustody, Save, CharacterHandle);

            private bool IsNativeStartupLoadCycleCurrent()
            {
                if (LoadSync == null) return false;
                NativeReceivedClientActivationPhase phase =
                    (NativeReceivedClientActivationPhase)Volatile.Read(
                        ref ReceivedClientActivationPhase);
                NativeTypedHostActivationPhase hostPhase =
                    (NativeTypedHostActivationPhase)Volatile.Read(
                        ref HostActivationPhase);
                if ((RequiresReceivedClientActivation &&
                     phase != NativeReceivedClientActivationPhase.PendingLocalSpawn &&
                     phase != NativeReceivedClientActivationPhase.NotRequired) ||
                    (RequiresNativeTypedHostActivation &&
                     hostPhase != NativeTypedHostActivationPhase.PendingLocalSpawn &&
                     hostPhase != NativeTypedHostActivationPhase.NotRequired))
                    return LoadSync.OwnsNativeWorldEntryCycle(WorldEntryCycle,
                        WorldEntryAttempt);
                return LoadSync.IsCurrentNativeReadOwner(WorldEntryCycle,
                    WorldEntryAttempt);
            }

            internal bool IsExactReceivedClientStartupShape()
            {
                NativeReceivedClientActivationPhase phase =
                    (NativeReceivedClientActivationPhase)Volatile.Read(
                        ref ReceivedClientActivationPhase);
                bool receivedCustodyCurrent = phase ==
                        NativeReceivedClientActivationPhase.PendingLocalSpawn
                    ? SaveTransferManager.IsReceivedNativeEntryCurrentForExactSave(Save)
                    : LocalHostNativeReadCoordinator
                        .IsCapturedTypedStartupCustodyCurrent(ActiveWorldCustody,
                            Save, SelectedHead, WorldRoots);
                bool exactWorldEntry = WorldEntryAttempt?.IsNewGame == true
                    ? BootstrapH2Reference != null &&
                      BootstrapH2Reference.Revision == 2UL &&
                      BootstrapH2Reference.Equals(SelectedReference)
                    : WorldEntryAttempt?.IsNewGame == false &&
                      BootstrapH2Reference == null;
                return exactWorldEntry && !WasLocalHost &&
                    ActorSession?.Role == ActorOperationSessionRole.Client &&
                    ActorSession.LocalActorSteamId == LocalActorSteamId &&
                    ActorSession.HostSteamId != 0UL && ActorSession.HostSteamId != LocalActorSteamId &&
                    Lobby?.IsInLobby == true && !Lobby.IsHost && Online != null &&
                    !Online.IsHost && SelectedHead?.IsReceivedEntrySource == true &&
                    SelectedReference != null &&
                    ReferenceEquals(SelectedHead.SelectedReference, SelectedReference) &&
                    receivedCustodyCurrent;
            }

            internal bool IsEntryCurrent()
            {
                bool authenticatedRoute = WasLocalHost
                    ? IsAuthenticatedOwnHostEntryCurrent()
                    : IsJoinerLoadContext();
                bool resumed = SteamIdCharacterResolver.TryResume(Preparation,
                    out SteamIdCharacterHandle currentHandle, out _) &&
                    ReferenceEquals(currentHandle, CharacterHandle);
                bool activeCustody = LocalHostNativeReadCoordinator
                    .IsCapturedTypedStartupCustodyCurrent(ActiveWorldCustody,
                        Save, SelectedHead, WorldRoots);
                bool currentAttempt = Transport != null &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt);
                bool loadCycleCurrent = LoadSync != null &&
                    ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                    IsNativeStartupLoadCycleCurrent();
                bool currentInventory = ReferenceEquals(
                    StartupSavedInventoryField?.GetValue(Save), SavedInventoryItem);
                bool profileTransition = IsExactPendingProfileTransition();
                ulong localActor = SteamManager.Initialized
                    ? SteamUser.GetSteamID().m_SteamID : 0UL;

                // The final part deliberately contains only pinned reference
                // comparisons and scalar reads. Callback-capable route,
                // resolver, world-generation, reflection and Steam checks above
                // must not leave room for adopting their reentrant successor.
                return authenticatedRoute && resumed && activeCustody &&
                    currentAttempt && loadCycleCurrent && currentInventory &&
                    profileTransition &&
                    localActor == LocalActorSteamId &&
                    ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                    ReferenceEquals(MainGame.me, Game) &&
                    ReferenceEquals(Game?.save, Save) &&
                    ReferenceEquals(Game?.save_slot, Slot) &&
                    ReferenceEquals(Game?.world_root, WorldRoot) &&
                    ReferenceEquals(Slot?.linked_save, Save) &&
                    ReferenceEquals(Owner?.preparedCharacterLoadAttempt, CharacterAttempt) &&
                    ReferenceEquals(Owner?.pendingCharacterContinuation, Preparation) &&
                    ReferenceEquals(Owner?.pendingCharacterHandle, CharacterHandle) &&
                    !Owner.rejectedPreparedLoad &&
                    SteamIdCharacterResolver.IsSessionActive &&
                    SteamIdCharacterResolver.SessionGeneration == CharacterSessionGeneration &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(Transport?.WorldEntryAdmissionSession, ActorSession) &&
                    ReferenceEquals(Transport?.ActiveWorldEntryAttempt, WorldEntryAttempt) &&
                    WorldEntryAttempt != null && IsWorldEntryShapeCurrent() &&
                    WorldEntryAttempt.MatchesSession(ActorSession) &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt) &&
                    Lobby?.IsInLobby == true && Lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                     Lobby.IsHost == WasLocalHost && IsReceivedClientActivationCurrent() &&
                    IsNativeTypedHostActivationCurrent() &&
                    (RequiresNativeTypedHostActivation ||
                     Online.IsHost == WasLocalHost) && SteamManager.Initialized &&
                    LocalActorSteamId == CharacterHandle?.SteamId &&
                    LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(Save) &&
                    ReferenceEquals(SelectedHead?.SelectedReference, SelectedReference) &&
                    SelectedHead.TryGetCharacter(LocalActorSteamId,
                        out TypedCheckpointCharacter currentCharacter) &&
                    ReferenceEquals(currentCharacter, SelectedCharacter) &&
                    currentCharacter.Position != null &&
                    SameVector(currentCharacter.Position.X,
                        currentCharacter.Position.Y, currentCharacter.Position.Z,
                        SelectedPosition) &&
                    IsPendingEntryOwnerAndRootsCurrent();
            }

            private bool IsEntryOwnerAndRootsCurrent()
            {
                JoinerProfile currentProfile = Owner?.pendingLoadProfile;
                bool exactProfile = ReferenceEquals(currentProfile, InitialProfile);
                if (!exactProfile && currentProfile != null)
                {
                    PreparedRestoreContinuationBinding binding =
                        Owner?.activeRestoreContinuation;
                    exactProfile = ReferenceEquals(binding?.Attempt, CharacterAttempt) &&
                        ReferenceEquals(binding?.Preparation, Preparation) &&
                        ReferenceEquals(binding?.InitialProfile, InitialProfile) &&
                        ReferenceEquals(binding?.Profile, currentProfile) &&
                        binding?.TypedProfilePromoted == true &&
                        ReferenceEquals(Owner?.activeSourceCapsuleCustody,
                            currentProfile.SourceCapsuleCustody) &&
                        currentProfile.CapsuleCharacterSteamId == LocalActorSteamId;
                }

                return exactProfile &&
                    ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                    ReferenceEquals(Owner?.preparedCharacterLoadAttempt,
                        CharacterAttempt) &&
                    ReferenceEquals(Owner?.pendingCharacterContinuation,
                        Preparation) &&
                    ReferenceEquals(Owner?.pendingCharacterHandle,
                        CharacterHandle) &&
                    !Owner.rejectedPreparedLoad &&
                    ReferenceEquals(MainGame.me, Game) &&
                    ReferenceEquals(Game?.save, Save) &&
                    ReferenceEquals(Game?.save_slot, Slot) &&
                    ReferenceEquals(Game?.world_root, WorldRoot) &&
                    ReferenceEquals(Slot?.linked_save, Save) &&
                    ReferenceEquals(StartupSavedInventoryField?.GetValue(Save),
                        SavedInventoryItem) &&
                    ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                    ReferenceEquals(LoadSync?.CurrentWorldEntryCycle,
                        WorldEntryCycle) &&
                    ReferenceEquals(LoadSync?.CurrentWorldEntryAttempt,
                        WorldEntryAttempt) &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(Transport?.WorldEntryAdmissionSession,
                        ActorSession) &&
                    ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                        WorldEntryAttempt) &&
                    SteamIdCharacterResolver.IsSessionActive &&
                    SteamIdCharacterResolver.SessionGeneration ==
                        CharacterSessionGeneration &&
                    CharacterHandle?.SteamId == LocalActorSteamId;
            }

            private bool IsCapturedWorldOwnerAndRootsCurrent() =>
                ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save) &&
                ReferenceEquals(StartupSavedInventoryField?.GetValue(Save),
                    SavedInventoryItem) &&
                WorldRoots != null && WorldRoots.IsCurrent() &&
                ReferenceEquals(SelectedHead?.SelectedReference,
                    SelectedReference) &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                ReferenceEquals(Transport?.WorldEntryAdmissionSession,
                    ActorSession) &&
                ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryCycle,
                    WorldEntryCycle) &&
                WorldEntryAttempt != null &&
                WorldEntryAttempt.MatchesSession(ActorSession) &&
                ActorSession?.LocalActorSteamId == LocalActorSteamId &&
                (WasLocalHost
                    ? ActorSession.HostSteamId == LocalActorSteamId
                    : ActorSession.HostSteamId != 0UL &&
                      ActorSession.HostSteamId != LocalActorSteamId) &&
                Lobby?.CurrentLobbyID.m_SteamID == LobbyId &&
                Lobby.IsInLobby && Lobby.IsHost == WasLocalHost &&
                Online != null;

            private bool IsExactPendingProfileTransition()
            {
                JoinerProfile currentProfile = Owner?.pendingLoadProfile;
                if (ReferenceEquals(currentProfile, InitialProfile)) return true;
                PreparedRestoreContinuationBinding binding = Owner?.activeRestoreContinuation;
                bool installedTransition =
                    Owner?.pendingProfileInstalledBeforeSpawn == true;
                bool exactHostInstallInProgress =
                    RequiresNativeTypedHostActivation && WasLocalHost &&
                    InitialProfile == null &&
                    Owner?.pendingProfileInstalledBeforeSpawn == false &&
                    !Owner.rejectedPreparedLoad &&
                    ReferenceEquals(Owner.pendingNativeTypedHostActivationEntry,
                        this) &&
                    Volatile.Read(ref HostActivationPhase) ==
                        (int)NativeTypedHostActivationPhase.PendingLocalSpawn &&
                    HostActivationClaim == null;
                return (installedTransition || exactHostInstallInProgress) &&
                    currentProfile != null && binding != null &&
                    ReferenceEquals(binding.Attempt, CharacterAttempt) &&
                    ReferenceEquals(binding.Preparation, Preparation) &&
                    ReferenceEquals(binding.InitialProfile, InitialProfile) &&
                    ReferenceEquals(binding.Profile, currentProfile) &&
                    binding.TypedProfilePromoted &&
                    currentProfile.SourceCapsuleCustody != null &&
                    ReferenceEquals(Owner.activeSourceCapsuleCustody,
                        currentProfile.SourceCapsuleCustody) &&
                    currentProfile.CapsuleCharacterSteamId == LocalActorSteamId &&
                    currentProfile.IsBoundToCharacter(CharacterHandle) &&
                    CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        currentProfile.SourceCapsuleCustody.EncodingVersion) &&
                    TypedCheckpointBytesEqual(
                        currentProfile.SourceCapsuleCustody.GetEncodedBytes(),
                        SelectedCharacter.GetEncodedBytes());
            }

            internal bool IsActiveWorldCurrent()
            {
                bool activeCustody = LocalHostNativeReadCoordinator
                    .IsCapturedTypedStartupCustodyCurrent(ActiveWorldCustody,
                        Save, SelectedHead, WorldRoots);
                bool currentAttempt = Transport != null &&
                    Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt);
                bool resumed = SteamIdCharacterResolver.TryResume(Preparation,
                    out SteamIdCharacterHandle currentHandle, out _) &&
                    ReferenceEquals(currentHandle, CharacterHandle);
                bool loadCycleCurrent =
                    !RequiresReceivedClientActivation &&
                    !RequiresNativeTypedHostActivation ||
                    IsNativeStartupLoadCycleCurrent();
                ulong localActor = SteamManager.Initialized
                    ? SteamUser.GetSteamID().m_SteamID : 0UL;
                return activeCustody && currentAttempt && resumed && loadCycleCurrent &&
                localActor == LocalActorSteamId &&
                ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save) &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration == CharacterSessionGeneration &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(Transport?.WorldEntryAdmissionSession, ActorSession) &&
                ReferenceEquals(Transport?.ActiveWorldEntryAttempt, WorldEntryAttempt) &&
                WorldEntryAttempt != null && IsWorldEntryShapeCurrent() &&
                WorldEntryAttempt.MatchesSession(ActorSession) &&
                Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt) &&
                Lobby?.IsInLobby == true && Lobby.CurrentLobbyID.m_SteamID == LobbyId &&
                Lobby.IsHost == WasLocalHost && IsReceivedClientActivationCurrent() &&
                IsNativeTypedHostActivationCurrent() &&
                (RequiresNativeTypedHostActivation ||
                 Online.IsHost == WasLocalHost) && SteamManager.Initialized &&
                LocalActorSteamId == CharacterHandle?.SteamId &&
                LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(Save) &&
                ReferenceEquals(SelectedHead?.SelectedReference, SelectedReference) &&
                SelectedHead.TryGetCharacter(LocalActorSteamId,
                    out TypedCheckpointCharacter currentCharacter) &&
                ReferenceEquals(currentCharacter, SelectedCharacter) &&
                IsCapturedWorldOwnerAndRootsCurrent();
            }

            internal bool IsFailurePresentationCurrent() =>
                ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save) &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryCycle,
                    WorldEntryCycle);
        }

        /// <summary>
        /// Passive identity snapshot used by rejected CharacterLoad cleanup.
        /// It records even the absence of a host startup entry so a callback
        /// cannot make an older prefix adopt a same-manager successor.
        /// </summary>
        private sealed class NativeTypedHostStartupEntryIdentity
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly GameSave Save;
            internal readonly INativeTypedHostInstallAdmission Entry;

            internal NativeTypedHostStartupEntryIdentity(
                JoinerProfileManager owner, GameSave save,
                INativeTypedHostInstallAdmission entry)
            {
                Owner = owner;
                Save = save;
                Entry = entry;
            }
        }

        private sealed class NativeStartupSpawnWitness
        {
            internal readonly NativeStartupReceipt Receipt;
            /// <summary>
            /// The exact native player reference observed immediately before
            /// this receipt's one local spawn call. A main-menu reopen can
            /// still hold the previous world's player here, so the spawn
            /// admission binds that reference instead of requiring null and
            /// refuses only a prior player that already owns the installed
            /// Item.
            /// </summary>
            internal WorldGameObject PriorPlayer;
            internal readonly Item ExactInventory;
            internal int Completed;

            internal NativeStartupSpawnWitness(NativeStartupReceipt receipt,
                WorldGameObject priorPlayer, Item exactInventory)
            {
                Receipt = receipt;
                PriorPlayer = priorPlayer;
                ExactInventory = exactInventory;
            }
        }

        /// <summary>
        /// Private sealed receipt created only after the exact original
        /// StartPlayingGame call's existing install prefix succeeds. Callback
        /// wrappers retain this object; no hook can reconstruct it from current
        /// globals.
        /// </summary>
        private sealed class NativeStartupReceipt
        {
            internal readonly NativeStartupEntryAdmission Entry;
            internal readonly JoinerProfile InstalledProfile;
            internal readonly CharacterHandleContinuation Preparation;
            internal readonly object CharacterAttempt;
            internal readonly Item InstalledItem;
            internal readonly GameRes InstalledParameters;
            internal readonly Vector3 SelectedPosition;
            internal readonly NativeStartupSpawnWitness SpawnWitness;
            internal PlayerComponent PromotedComponent;
            internal WorldGameObject PromotedPlayer;
            internal int Phase;

            internal NativeStartupReceipt(NativeStartupEntryAdmission entry,
                JoinerProfile installedProfile, Item installedItem,
                GameRes installedParameters)
            {
                Entry = entry;
                InstalledProfile = installedProfile;
                Preparation = entry.Preparation;
                CharacterAttempt = entry.CharacterAttempt;
                InstalledItem = installedItem;
                InstalledParameters = installedParameters;
                SelectedPosition = entry.SelectedPosition;
                SpawnWitness = new NativeStartupSpawnWitness(this, null,
                    installedItem);
                Phase = (int)NativeStartupReceiptPhase.Prepared;
            }
        }

        /// <summary>
        /// Immutable source stamp made before the typed-custody query can call
        /// native, Steam, or test/application callbacks. The subsequent entry
        /// admission may validate this stamp but may never recapture its
        /// actor, attempt, cycle, or manager identity from newer globals.
        /// </summary>
        private sealed class NativeStartupEntryCaptureStamp
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly MethodBase StartMethod;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData Slot;
            internal readonly object WorldRoot;
            internal readonly SteamLobbyManager Lobby;
            internal readonly OnlineCoopManager Online;
            internal readonly SteamP2PManager Transport;
            internal readonly GameLoadSync LoadSync;
            internal readonly object WorldEntryCycle;
            internal readonly ActorOperationSessionBinding ActorSession;
            internal readonly WorldEntryLoadAttempt WorldEntryAttempt;
            internal readonly object CharacterAttempt;
            internal readonly CharacterHandleContinuation Preparation;
            internal readonly SteamIdCharacterHandle Handle;
            internal readonly JoinerProfile InitialProfile;
            internal readonly ulong CharacterSessionGeneration;
            internal readonly bool SteamInitialized;
            internal readonly ulong LocalActorSteamId;
            internal readonly ulong LobbyId;
            internal readonly bool WasInLobby;
            internal readonly bool WasLocalHost;
            internal readonly bool OnlineWasEnabled;
            internal readonly bool OnlineWasHost;
            internal readonly PlayerComponent OnlineLocalPlayer;

            internal NativeStartupEntryCaptureStamp(JoinerProfileManager owner,
                MethodBase startMethod, MainGame game, GameSave save,
                SaveSlotData slot, object worldRoot, SteamLobbyManager lobby,
                OnlineCoopManager online)
            {
                Owner = owner;
                StartMethod = startMethod;
                Game = game;
                Save = save;
                Slot = slot;
                WorldRoot = worldRoot;
                Lobby = lobby;
                Online = online;
                Transport = SteamP2PManager.Instance;
                LoadSync = GameLoadSync.Instance;
                WorldEntryCycle = LoadSync?.CurrentWorldEntryCycle;
                ActorSession = Transport?.WorldEntryAdmissionSession;
                WorldEntryAttempt = Transport?.ActiveWorldEntryAttempt;
                CharacterAttempt = owner.preparedCharacterLoadAttempt;
                Preparation = owner.pendingCharacterContinuation;
                Handle = owner.pendingCharacterHandle;
                InitialProfile = owner.pendingLoadProfile;
                CharacterSessionGeneration = SteamIdCharacterResolver.SessionGeneration;
                SteamInitialized = SteamManager.Initialized;
                LocalActorSteamId = SteamInitialized
                    ? SteamUser.GetSteamID().m_SteamID : 0UL;
                LobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0UL;
                WasInLobby = lobby?.IsInLobby == true;
                WasLocalHost = lobby?.IsHost == true;
                OnlineWasEnabled = online?.IsOnlineCoopEnabled == true;
                OnlineWasHost = online?.IsHost == true;
                OnlineLocalPlayer = online?.LocalPlayerComponent;
            }

            private bool IsReferenceStampCurrent(object expectedAttempt,
                CharacterHandleContinuation expectedPreparation,
                SteamIdCharacterHandle expectedHandle,
                JoinerProfile expectedProfile)
            {
                bool managerPreparationCurrent = expectedAttempt == null
                    ? ReferenceEquals(Owner?.preparedCharacterLoadAttempt,
                        CharacterAttempt) &&
                      ReferenceEquals(Owner?.pendingCharacterContinuation,
                        Preparation) &&
                      ReferenceEquals(Owner?.pendingCharacterHandle, Handle) &&
                      ReferenceEquals(Owner?.pendingLoadProfile, InitialProfile)
                    : Preparation == null && Handle == null && InitialProfile == null &&
                      ReferenceEquals(Owner?.preparedCharacterLoadAttempt,
                        expectedAttempt) &&
                      ReferenceEquals(Owner?.pendingCharacterContinuation,
                        expectedPreparation) &&
                      ReferenceEquals(Owner?.pendingCharacterHandle,
                        expectedHandle) &&
                      ReferenceEquals(Owner?.pendingLoadProfile, expectedProfile);

                return
                ReferenceEquals(MainGame.me, Game) &&
                ReferenceEquals(Game?.save, Save) &&
                ReferenceEquals(Game?.save_slot, Slot) &&
                ReferenceEquals(Game?.world_root, WorldRoot) &&
                ReferenceEquals(Slot?.linked_save, Save) &&
                ReferenceEquals(Owner, JoinerProfileManager.Instance) &&
                managerPreparationCurrent &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(GameLoadSync.Instance, LoadSync) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryCycle,
                    WorldEntryCycle) &&
                ReferenceEquals(LoadSync?.CurrentWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(Transport?.WorldEntryAdmissionSession,
                    ActorSession) &&
                ReferenceEquals(Transport?.ActiveWorldEntryAttempt,
                    WorldEntryAttempt) &&
                ReferenceEquals(Online?.LocalPlayerComponent, OnlineLocalPlayer) &&
                Online?.IsOnlineCoopEnabled == OnlineWasEnabled &&
                Online?.IsHost == OnlineWasHost &&
                Lobby?.CurrentLobbyID.m_SteamID == LobbyId &&
                Lobby?.IsInLobby == WasInLobby &&
                Lobby?.IsHost == WasLocalHost &&
                SteamIdCharacterResolver.IsSessionActive &&
                SteamIdCharacterResolver.SessionGeneration ==
                    CharacterSessionGeneration;
            }

            internal bool IsCurrent()
                => IsCurrentCore(null, null, null, null);

            internal bool IsCurrentAfterOwnedHostPreparation(object attempt,
                CharacterHandleContinuation preparation,
                SteamIdCharacterHandle handle) => attempt != null &&
                preparation != null && handle != null &&
                IsCurrentCore(attempt, preparation, handle, null);

            private bool IsCurrentCore(object expectedAttempt,
                CharacterHandleContinuation expectedPreparation,
                SteamIdCharacterHandle expectedHandle,
                JoinerProfile expectedProfile)
            {
                if (!IsReferenceStampCurrent(expectedAttempt,
                        expectedPreparation, expectedHandle, expectedProfile) ||
                    WorldEntryAttempt == null ||
                    ActorSession == null ||
                    !WorldEntryAttempt.MatchesSession(ActorSession) ||
                    !Transport.IsCurrentWorldEntryAttempt(WorldEntryAttempt))
                    return false;

                bool actorCurrent = SteamManager.Initialized == SteamInitialized &&
                    SteamInitialized && LocalActorSteamId != 0UL &&
                    SteamUser.GetSteamID().m_SteamID == LocalActorSteamId;
                return actorCurrent && IsReferenceStampCurrent(expectedAttempt,
                    expectedPreparation, expectedHandle, expectedProfile);
            }
        }

        /// <summary>
        /// A host that finished one typed startup and returned to the main menu
        /// leaves that startup behind: this component outlives the session, and its
        /// own session cleanup (<c>Update</c>) follows only a joiner's session. The
        /// finished startup's entry stays published in the one pending-entry slot
        /// (phase Active) and the prepared character stays bound to a character
        /// session that has ended. The next typed load's capture then finds the slot
        /// occupied and a preparation it cannot resume, drops its own entry and
        /// refuses the install ("The multiplayer lobby ended before character
        /// installation"), which strands the host at the menu. A load begins only
        /// while no game runs, so what a finished typed host startup still holds is
        /// stale by construction. Retire its Active entry through the same
        /// retirement a refused or retired receipt uses, and drop a preparation whose
        /// character session is gone. A preparation that can still be resumed was
        /// prepared by a caller for this load and is left alone; so is everything
        /// when a game is running or the load is not a host's typed existing save.
        /// </summary>
        private void RetireFinishedHostStartupBeforeNextLoad(GameSave expectedSave,
            SteamLobbyManager expectedLobby, OnlineCoopManager expectedOnline)
        {
            try
            {
                if (MainGame.game_started || expectedSave == null ||
                    expectedLobby?.IsInLobby != true || !expectedLobby.IsHost ||
                    expectedOnline == null || expectedOnline.IsOnlineCoopEnabled ||
                    !LocalHostNativeReadCoordinator
                        .IsTypedCheckpointRequiredForExactSave(expectedSave))
                    return;

                if (Volatile.Read(ref pendingNativeTypedHostActivationEntry) is
                        NativeStartupEntryAdmission finished &&
                    Volatile.Read(ref finished.HostActivationPhase) ==
                        (int)NativeTypedHostActivationPhase.Active)
                    RetireNativeStartupEntry(finished);

                CharacterHandleContinuation preparation = pendingCharacterContinuation;
                if (preparation != null &&
                    !(SteamIdCharacterResolver.TryResume(preparation,
                          out SteamIdCharacterHandle resumed, out _) &&
                      ReferenceEquals(resumed, pendingCharacterHandle)))
                    ClearPreparedCharacterSessionState(preparation);
            }
            catch (Exception)
            {
                // A cleanup that cannot finish leaves today's behavior: the capture
                // below meets the stale state and refuses closed.
            }
        }

        /// <summary>
        /// Captures only an already admitted, selected typed existing-character
        /// load. Call before the existing StartPlayingGame install prefix.
        /// Ordinary offline loads return false and remain untouched.
        /// </summary>
        internal bool TryCaptureNativeStartupEntryAdmission(
            MethodBase exactStartMethod, out object opaqueEntry)
        {
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            SaveSlotData slot = game?.save_slot;
            object worldRoot = game?.world_root;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return TryCaptureNativeStartupEntryAdmission(exactStartMethod,
                game, save, slot, worldRoot, lobby, online,
                out _, out opaqueEntry, out _);
        }

        internal bool TryCaptureNativeStartupEntryAdmission(
            MethodBase exactStartMethod, MainGame expectedGame,
            GameSave expectedSave, SaveSlotData expectedSlot,
            object expectedWorldRoot, SteamLobbyManager expectedLobby,
            OnlineCoopManager expectedOnline, out bool requiresTypedStartup,
            out object opaqueEntry, out bool suppressOriginal)
        {
            requiresTypedStartup = false;
            opaqueEntry = null;
            suppressOriginal = false;
            RetireFinishedHostStartupBeforeNextLoad(expectedSave, expectedLobby,
                expectedOnline);
            NativeStartupEntryCaptureStamp stamp =
                new NativeStartupEntryCaptureStamp(this, exactStartMethod,
                    expectedGame, expectedSave, expectedSlot, expectedWorldRoot,
                    expectedLobby, expectedOnline);

            bool typed;
            try
            {
                typed = LocalHostNativeReadCoordinator
                    .IsTypedCheckpointRequiredForExactSave(expectedSave);
            }
            catch (Exception)
            {
                // Treat a failed custody query as a typed refusal only when
                // the captured entry was already in the fresh-host route.
                suppressOriginal = stamp.WasInLobby && stamp.WasLocalHost &&
                    expectedOnline != null && !stamp.OnlineWasEnabled;
                requiresTypedStartup = suppressOriginal;
                return false;
            }
            requiresTypedStartup = typed;
            if (!typed) return false;

            // Bounded, payload-free capture facts. This is the only place the
            // typed host/client admission decision sees all of these values at
            // once; refusal stages below are otherwise silent by design.
            CoopMod.Logger.LogInfo(
                "[NativeStartup] typed capture: inLobby=" + stamp.WasInLobby +
                " host=" + stamp.WasLocalHost +
                " onlineEnabled=" + stamp.OnlineWasEnabled +
                " onlineHost=" + stamp.OnlineWasHost +
                " attempt=" + (stamp.WorldEntryAttempt != null) +
                " session=" + (stamp.ActorSession != null) +
                " cycle=" + (stamp.WorldEntryCycle != null) +
                " transport=" + (stamp.Transport != null) +
                " loadSync=" + (stamp.LoadSync != null) +
                " handle=" + (stamp.Handle != null) +
                " preparation=" + (stamp.Preparation != null) +
                " profile=" + (stamp.InitialProfile != null) +
                " localActor=" + stamp.LocalActorSteamId);

            bool hostStartupCandidate = stamp.WasInLobby && stamp.WasLocalHost &&
                expectedOnline != null && !stamp.OnlineWasEnabled;
            suppressOriginal = hostStartupCandidate;
            object hostLease = null;
            object createdAttempt = null;
            CharacterHandleContinuation createdPreparation = null;
            SteamIdCharacterHandle createdHandle = null;
            NativeStartupEntryAdmission pendingHostEntry = null;
            bool captured = false;
            if (hostStartupCandidate)
            {
                hostLease = new object();
                if (Interlocked.CompareExchange(
                        ref nativeTypedHostStartupPreparationLease,
                        hostLease, null) != null)
                    return false;
            }

            try
            {
                captured = TryCaptureNativeStartupEntryAdmissionCore(
                    stamp, hostStartupCandidate, out opaqueEntry,
                    out createdAttempt, out createdPreparation,
                    out createdHandle, out pendingHostEntry);
                if (captured)
                {
                    suppressOriginal = false;
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                opaqueEntry = null;
                return false;
            }
            finally
            {
                if (!captured && pendingHostEntry != null)
                {
                    Interlocked.CompareExchange(
                        ref pendingNativeTypedHostActivationEntry, null,
                        pendingHostEntry);
                    Interlocked.Exchange(
                        ref pendingHostEntry.HostActivationPhase,
                        (int)NativeTypedHostActivationPhase.Retired);
                }
                if (!captured && createdAttempt != null)
                {
                    TryRollbackNativeTypedHostStartupPreparation(
                        createdAttempt, createdPreparation, createdHandle);
                }
                if (hostLease != null)
                    Interlocked.CompareExchange(
                        ref nativeTypedHostStartupPreparationLease, null,
                        hostLease);
            }
        }

        private bool TryCaptureNativeStartupEntryAdmissionCore(
            NativeStartupEntryCaptureStamp stamp, bool hostStartupCandidate,
            out object opaqueEntry, out object createdAttempt,
            out CharacterHandleContinuation createdPreparation,
            out SteamIdCharacterHandle createdHandle,
            out NativeStartupEntryAdmission pendingHostEntry)
        {
            opaqueEntry = null;
            createdAttempt = null;
            createdPreparation = null;
            createdHandle = null;
            pendingHostEntry = null;
            MainGame game = stamp.Game;
            GameSave save = stamp.Save;
            if (!stamp.IsCurrent() ||
                !LocalHostNativeReadCoordinator
                    .IsTypedCheckpointRequiredForExactSave(save) ||
                !stamp.IsCurrent())
                return false;

            MethodInfo expected = typeof(SaveSlotsMenuGUI).GetMethod(
                "StartPlayingGame", BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            if (stamp.StartMethod == null || expected == null ||
                !stamp.StartMethod.Equals(expected))
                return false;

            SaveSlotData slot = stamp.Slot;
            object worldRoot = stamp.WorldRoot;
            object attempt = stamp.CharacterAttempt;
            CharacterHandleContinuation preparation = stamp.Preparation;
            SteamIdCharacterHandle handle = stamp.Handle;
            JoinerProfile initialProfile = stamp.InitialProfile;
            ulong characterSession = stamp.CharacterSessionGeneration;
            ulong localActor = stamp.LocalActorSteamId;
            SteamLobbyManager lobby = stamp.Lobby;
            OnlineCoopManager online = stamp.Online;
            SteamP2PManager transport = stamp.Transport;
            GameLoadSync loadSync = stamp.LoadSync;
            object worldEntryCycle = stamp.WorldEntryCycle;
            ActorOperationSessionBinding actorSession = stamp.ActorSession;
            WorldEntryLoadAttempt worldEntryAttempt = stamp.WorldEntryAttempt;
            ulong lobbyId = stamp.LobbyId;
            bool wasHost = stamp.WasLocalHost;
            CampaignRevisionReference bootstrapH2 = null;

            if (game == null || save == null || slot == null || worldRoot == null ||
                !ReferenceEquals(MainGame.me, game) ||
                !ReferenceEquals(game.save, save) ||
                !ReferenceEquals(game.save_slot, slot) ||
                !ReferenceEquals(game.world_root, worldRoot) ||
                !ReferenceEquals(slot.linked_save, save) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                attempt == null ||
                localActor == 0UL ||
                (handle != null && handle.SteamId != localActor) ||
                !SteamIdCharacterResolver.IsSessionActive || lobby == null ||
                !lobby.IsInLobby || online == null ||
                loadSync == null || worldEntryCycle == null ||
                transport == null || actorSession == null || worldEntryAttempt == null ||
                !loadSync.IsCurrentNativeReadOwner(worldEntryCycle, worldEntryAttempt) ||
                (worldEntryAttempt.IsNewGame &&
                 !TryGetNativeBootstrapEntrantH2(worldEntryAttempt, out bootstrapH2)) ||
                !ReferenceEquals(StartupSavedInventoryField?.DeclaringType, typeof(GameSave)) ||
                StartupSavedInventoryField.FieldType != typeof(Item))
                return false;

            bool requiresReceivedClientActivation =
                !online.IsOnlineCoopEnabled && !wasHost;
            if (requiresReceivedClientActivation &&
                (wasHost || lobby.IsHost || online.IsHost ||
                 actorSession.Role != ActorOperationSessionRole.Client ||
                 actorSession.LocalActorSteamId != localActor ||
                 actorSession.HostSteamId == 0UL || actorSession.HostSteamId == localActor ||
                 !IsJoinerLoadContext()))
                return false;

            bool requiresNativeTypedHostActivation =
                !online.IsOnlineCoopEnabled && wasHost;
            if (requiresNativeTypedHostActivation &&
                (!hostStartupCandidate || online.IsHost || !lobby.IsHost ||
                 actorSession.Role != ActorOperationSessionRole.Host ||
                 actorSession.LocalActorSteamId != localActor ||
                 actorSession.HostSteamId != localActor ||
                 worldEntryAttempt.IsNewGame || MainGame.game_started ||
                 online.LocalPlayerComponent != null))
                return false;

            if (!WorldGenerationNativeRoots.TryCapture(game, save, slot,
                    out WorldGenerationNativeRoots worldRoots) ||
                !LocalHostNativeReadCoordinator.TryCaptureActiveTypedStartupCustody(
                    save, out TypedCheckpointCustody typedHead,
                    out object activeWorldCustody,
                    out WorldGenerationNativeRoots selectedWorldRoots) ||
                !worldRoots.SameNativeRoots(selectedWorldRoots) ||
                !typedHead.TryGetCharacter(localActor,
                    out TypedCheckpointCharacter selectedCharacter) ||
                selectedCharacter?.Position == null ||
                (worldEntryAttempt.IsNewGame &&
                 (bootstrapH2 == null || !bootstrapH2.Equals(typedHead.SelectedReference))))
                return false;

            if (requiresReceivedClientActivation &&
                (!typedHead.IsReceivedEntrySource ||
                 !SaveTransferManager.IsReceivedNativeEntryCurrentForExactSave(save)))
                return false;

            ulong hostActivationPeerSteamId = 0UL;
            bool soloHostInstall = false;
            if (requiresNativeTypedHostActivation &&
                (typedHead.IsReceivedEntrySource ||
                 !TryResolveHostActivationAuthority(lobby, worldEntryAttempt,
                    lobbyId, localActor, typedHead, activeWorldCustody, save,
                    out hostActivationPeerSteamId, out soloHostInstall)))
            {
                // Bounded refusal stage: no peer text, only code-owned facts.
                CoopMod.Logger.LogInfo(
                    "[NativeStartup] typed host activation refused: received=" +
                    typedHead.IsReceivedEntrySource + " lobbyHost=" + lobby.IsHost +
                    " lobbyIdMatch=" + (lobby.CurrentLobbyID.m_SteamID == lobbyId) +
                    " attemptNewGame=" + worldEntryAttempt.IsNewGame +
                    " actorRole=" + actorSession.Role +
                    " actorHostMatch=" + (actorSession.HostSteamId == localActor) +
                    " memberCount=" + lobby.GetLobbyMemberCount() +
                    " soloRoster=" + IsExactSoloHostRoster(lobby, localActor));
                return false;
            }

            if (requiresNativeTypedHostActivation)
            {
                // Bounded admission stage: the resolved authority shape and
                // the roster it was resolved from, with no Steam text.
                CoopMod.Logger.LogInfo(
                    "[NativeStartup] typed host activation admitted: solo=" +
                    soloHostInstall + " memberCount=" +
                    lobby.GetLobbyMemberCount() + " peerCurrent=" +
                    (hostActivationPeerSteamId != 0UL));
            }

            bool createdHostPreparation = false;
            if (requiresNativeTypedHostActivation &&
                preparation == null && handle == null)
            {
                if (initialProfile != null ||
                    !IsCleanForNativeTypedHostStartupPreparation(attempt) ||
                    !SteamIdCharacterResolver.TryResolveLocal(
                        out handle, out CharacterHandleFailure handleFailure) ||
                    handle == null || handle.SteamId != localActor ||
                    !SteamIdCharacterResolver.TryCapture(handle,
                        out preparation, out CharacterHandleFailure continuationFailure) ||
                    preparation == null ||
                    SteamIdCharacterResolver.SessionGeneration != characterSession ||
                    !IsNativeTypedHostStartupSourceCurrent(game, save, slot,
                        worldRoot, lobby, online, transport, loadSync,
                        worldEntryCycle, actorSession, worldEntryAttempt,
                        typedHead, activeWorldCustody, selectedWorldRoots,
                        lobbyId, localActor, characterSession) ||
                    !TryResolveHostActivationAuthority(lobby, worldEntryAttempt,
                        lobbyId, localActor, typedHead, activeWorldCustody, save,
                        out ulong preparedHostActivationPeer,
                        out bool preparedSoloHostInstall) ||
                    preparedHostActivationPeer != hostActivationPeerSteamId ||
                    preparedSoloHostInstall != soloHostInstall)
                    return false;

                // Seed the outer exact-owner cleanup before the helper can
                // publish its attempt and enter callback-capable Unity code.
                createdPreparation = preparation;
                createdHandle = handle;
                if (!TryBeginNativeTypedHostStartupPreparation(attempt, game,
                        save, slot, worldRoot, lobby, online, transport, loadSync,
                        worldEntryCycle, actorSession, worldEntryAttempt,
                        typedHead, activeWorldCustody, selectedWorldRoots,
                        lobbyId, handle, preparation, localActor,
                        characterSession,
                        out createdAttempt, out _))
                    return false;

                attempt = createdAttempt;
                createdHostPreparation = true;
                if (SteamManager.Initialized == false ||
                    SteamUser.GetSteamID().m_SteamID != localActor ||
                    SteamIdCharacterResolver.SessionGeneration != characterSession ||
                    !IsNativeTypedHostStartupSourceCurrent(game, save, slot,
                        worldRoot, lobby, online, transport, loadSync,
                        worldEntryCycle, actorSession, worldEntryAttempt,
                        typedHead, activeWorldCustody, selectedWorldRoots,
                        lobbyId, localActor, characterSession) ||
                    !TryResolveHostActivationAuthority(lobby, worldEntryAttempt,
                        lobbyId, localActor, typedHead, activeWorldCustody, save,
                        out ulong finalHostActivationPeer,
                        out bool finalSoloHostInstall) ||
                    finalHostActivationPeer != hostActivationPeerSteamId ||
                    finalSoloHostInstall != soloHostInstall)
                    return false;
            }

            if (preparation == null || handle == null ||
                (requiresNativeTypedHostActivation &&
                 !createdHostPreparation &&
                 (attempt == null ||
                  !IsNativeTypedHostStartupSourceCurrent(game, save, slot,
                      worldRoot, lobby, online, transport, loadSync,
                      worldEntryCycle, actorSession, worldEntryAttempt,
                      typedHead, activeWorldCustody, selectedWorldRoots,
                      lobbyId, localActor, characterSession))))
                return false;

            Item inventory = StartupSavedInventoryField.GetValue(save) as Item;
            if (inventory == null || !SteamIdCharacterResolver.TryResume(
                    preparation, out SteamIdCharacterHandle resumed, out _) ||
                !ReferenceEquals(resumed, handle))
                return false;

            bool authenticatedRoute = wasHost
                ? requiresNativeTypedHostActivation ||
                  IsAuthenticatedTypedHostInstallContext(typedHead,
                    activeWorldCustody, save, handle)
                : IsJoinerLoadContext() && lobby.IsInLobby && !lobby.IsHost &&
                  (online.IsOnlineCoopEnabled || requiresReceivedClientActivation) &&
                  !online.IsHost;
            if (!authenticatedRoute ||
                selectedCharacter.Descriptor.SteamId != localActor ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                    selectedCharacter.Frame.EncodingVersion) ||
                !selectedCharacter.HasExactFormat18Body)
                return false;

            bool stampStillCurrent = createdHostPreparation
                ? stamp.IsCurrentAfterOwnedHostPreparation(attempt,
                    preparation, handle)
                : stamp.IsCurrent();
            if (!stampStillCurrent)
                return false;

            var entry = new NativeStartupEntryAdmission(this, stamp.StartMethod,
                game, save, slot, worldRoot, selectedWorldRoots, typedHead,
                selectedCharacter, activeWorldCustody, lobby, online, transport,
                loadSync, worldEntryCycle, actorSession, worldEntryAttempt,
                lobbyId, localActor, wasHost,
                characterSession, preparation, handle, attempt, initialProfile,
                inventory, new Vector3(selectedCharacter.Position.X,
                    selectedCharacter.Position.Y, selectedCharacter.Position.Z),
                worldEntryAttempt.IsNewGame ? bootstrapH2 : null,
                requiresReceivedClientActivation,
                requiresNativeTypedHostActivation, createdHostPreparation,
                hostActivationPeerSteamId, soloHostInstall);
            if (requiresNativeTypedHostActivation)
            {
                if (Interlocked.CompareExchange(
                        ref pendingNativeTypedHostActivationEntry, entry, null) != null)
                    return false;
                // Track publication independently from preparation ownership:
                // a callback/exception in the first post-publication query
                // must remove this exact entry even when its preparation was
                // an incumbent which this capture must preserve.
                pendingHostEntry = entry;
            }
            if (!entry.IsEntryCurrent())
            {
                if (requiresNativeTypedHostActivation)
                {
                    Interlocked.CompareExchange(
                        ref pendingNativeTypedHostActivationEntry, null, entry);
                    Interlocked.Exchange(ref entry.HostActivationPhase,
                        (int)NativeTypedHostActivationPhase.Retired);
                }
                return false;
            }
            opaqueEntry = entry;
            return true;
        }

        /// <summary>
        /// Resolves the one authority shape a disabled-online host startup may
        /// use: an authenticated nonlocal roster peer, or, only when no such
        /// peer exists, the exact solo-host roster. The shapes are mutually
        /// exclusive and the caller compares the full shape again after each
        /// callback-capable stage, so a peer joining or leaving cannot be
        /// reinterpreted as the other shape.
        /// </summary>
        private static bool TryResolveHostActivationAuthority(
            SteamLobbyManager lobby, WorldEntryLoadAttempt attempt,
            ulong lobbyId, ulong localActor, TypedCheckpointCustody head,
            object activeWorldCustody, GameSave save, out ulong peerSteamId,
            out bool soloHostInstall)
        {
            soloHostInstall = false;
            if (TryGetAuthorizedHostActivationPeer(lobby, attempt, lobbyId,
                    localActor, out peerSteamId))
                return true;
            peerSteamId = 0UL;
            if (!TryGetSoloHostAuthorization(lobby, attempt, lobbyId, localActor,
                    head, activeWorldCustody, save))
                return false;
            soloHostInstall = true;
            return true;
        }

        /// <summary>
        /// The exact one-member alternative to a nonlocal activation peer: the
        /// authenticated local host is the lobby owner, the only member, the
        /// attempt host, and the actor session host, and the selected typed
        /// custody is the current one for this exact save. It is never a
        /// general bypass for an absent peer in a larger or foreign lobby.
        /// </summary>
        private static bool TryGetSoloHostAuthorization(
            SteamLobbyManager lobby, WorldEntryLoadAttempt attempt,
            ulong lobbyId, ulong localActor, TypedCheckpointCustody head,
            object activeWorldCustody, GameSave save)
        {
            if (lobby == null || attempt == null || head == null || save == null ||
                localActor == 0UL || lobbyId == 0UL || attempt.IsNewGame ||
                head.IsReceivedEntrySource || !lobby.IsInLobby || !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != lobbyId ||
                attempt.LobbyId != lobbyId ||
                attempt.HostSteamId != localActor ||
                !attempt.Contains(localActor) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !SteamManager.Initialized ||
                SteamUser.GetSteamID().m_SteamID != localActor ||
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID !=
                    localActor ||
                lobby.GetLobbyMemberCount() != 1 ||
                SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, 0)
                    .m_SteamID != localActor ||
                !head.IsCurrentForDecodedSave(save) ||
                !head.IsSourceLifetimeCurrent() ||
                !LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, save, head))
                return false;

            // The Steam and custody reads above may re-enter. Repeat the
            // roster, owner, attempt, and custody facts last so a joined peer
            // or replaced custody cannot be adopted by this capture.
            return lobby.IsInLobby && lobby.IsHost &&
                lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                lobby.GetLobbyMemberCount() == 1 &&
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID ==
                    localActor &&
                SteamUser.GetSteamID().m_SteamID == localActor &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                attempt.Contains(localActor) &&
                attempt.LobbyId == lobbyId &&
                attempt.HostSteamId == localActor &&
                head.IsCurrentForDecodedSave(save) &&
                head.IsSourceLifetimeCurrent() &&
                LocalHostNativeReadCoordinator.IsActiveWorldCustodyCurrent(
                    activeWorldCustody, save, head);
        }

        private static bool IsExactSoloHostRoster(SteamLobbyManager lobby,
            ulong localActor) =>
            lobby != null && localActor != 0UL && lobby.IsInLobby &&
            lobby.IsHost && lobby.CurrentLobbyID.m_SteamID != 0UL &&
            lobby.GetLobbyMemberCount() == 1 &&
            SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, 0)
                .m_SteamID == localActor;

        private static bool TryGetAuthorizedHostActivationPeer(
            SteamLobbyManager lobby, WorldEntryLoadAttempt attempt,
            ulong lobbyId, ulong localActor, out ulong peerSteamId)
        {
            peerSteamId = 0UL;
            if (lobby == null || attempt == null || localActor == 0UL ||
                lobbyId == 0UL || !lobby.IsInLobby || !lobby.IsHost ||
                lobby.CurrentLobbyID.m_SteamID != lobbyId ||
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID !=
                    localActor)
                return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < 2 || count > WorldEntryLoadAttempt.MaxRosterCount)
                return false;
            for (int i = 0; i < count; i++)
            {
                ulong candidate = SteamMatchmaking.GetLobbyMemberByIndex(
                    lobby.CurrentLobbyID, i).m_SteamID;
                if (candidate != 0UL && candidate != localActor &&
                    attempt.Contains(candidate))
                {
                    peerSteamId = candidate;
                    break;
                }
            }
            return peerSteamId != 0UL && lobby.IsInLobby && lobby.IsHost &&
                lobby.CurrentLobbyID.m_SteamID == lobbyId &&
                lobby.GetLobbyMemberCount() == count &&
                SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID).m_SteamID ==
                    localActor &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                attempt.Contains(peerSteamId);
        }

        // Implemented with the native bootstrap entrant route. Suites that link
        // this file without it refuse every new-game startup.
        partial void ResolveNativeBootstrapEntrantH2(WorldEntryLoadAttempt attempt,
            ref CampaignRevisionReference reference);

        private bool TryGetNativeBootstrapEntrantH2(WorldEntryLoadAttempt attempt,
            out CampaignRevisionReference reference)
        {
            CampaignRevisionReference captured = null;
            if (attempt != null && attempt.IsNewGame)
                ResolveNativeBootstrapEntrantH2(attempt, ref captured);
            reference = captured;
            return reference != null && reference.Revision == 2UL;
        }

        /// <summary>
        /// Seals the private receipt only after the call-owned entry survives
        /// the earlier existing install prefix and its exact successful result
        /// matches the selected typed character.
        /// </summary>
        internal bool TrySealNativeStartupReceipt(object opaqueEntry,
            MethodBase exactStartMethod, out object opaqueReceipt)
        {
            opaqueReceipt = null;
            if (!(opaqueEntry is NativeStartupEntryAdmission entry) ||
                !ReferenceEquals(entry.Owner, this) ||
                !entry.StartMethod.Equals(exactStartMethod) ||
                !entry.IsEntryCurrent() ||
                !pendingProfileInstalledBeforeSpawn ||
                !ReferenceEquals(installedCharacterPreparation, entry.Preparation) ||
                !ReferenceEquals(installedCharacterAttempt, entry.CharacterAttempt) ||
                !ReferenceEquals(installedCharacterGame, entry.Game) ||
                !ReferenceEquals(installedCharacterSave, entry.Save) ||
                !ReferenceEquals(installedCharacterItem, entry.SavedInventoryItem) ||
                installedCharacterParameters == null ||
                !ReferenceEquals(installedCharacterItem.GetParams(),
                    installedCharacterParameters) ||
                !ReferenceEquals(pendingCharacterContinuation, entry.Preparation) ||
                !ReferenceEquals(pendingCharacterHandle, entry.CharacterHandle) ||
                !ReferenceEquals(preparedCharacterLoadAttempt, entry.CharacterAttempt) ||
                pendingLoadProfile == null ||
                pendingLoadProfile.SourceCapsuleCustody == null ||
                pendingLoadProfile.CapsuleCharacterSteamId != entry.LocalActorSteamId ||
                !pendingLoadProfile.IsBoundToCharacter(entry.CharacterHandle) ||
                !ReferenceEquals(activeSourceCapsuleCustody,
                    pendingLoadProfile.SourceCapsuleCustody) ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                    pendingLoadProfile.SourceCapsuleCustody.EncodingVersion) ||
                !TypedCheckpointBytesEqual(
                    pendingLoadProfile.SourceCapsuleCustody.GetEncodedBytes(),
                    entry.SelectedCharacter.GetEncodedBytes()) ||
                !entry.IsEntryCurrent())
                return false;

            var receipt = new NativeStartupReceipt(entry, pendingLoadProfile,
                installedCharacterItem, installedCharacterParameters);
            // A load without the first Intro has no owned Intro hold to carry
            // this receipt, so keep the newest seal addressable for the exact
            // own-install registration. Every read validates the entry and the
            // SpawnPromoted phase before returning it.
            Interlocked.Exchange(ref currentNativeStartupSealedReceipt, receipt);
            opaqueReceipt = receipt;
            return IsCurrentNativeStartupReceipt(opaqueReceipt);
        }

        internal bool IsNativeStartupEntryCurrent(object opaqueEntry) =>
            opaqueEntry is NativeStartupEntryAdmission entry &&
            ReferenceEquals(entry.Owner, this) && entry.IsEntryCurrent();

        internal bool RequiresNativeReceivedClientActivation(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            receipt.Entry.RequiresReceivedClientActivation;

        internal bool IsNativeReceivedClientActivationCurrent(object opaqueReceipt,
            PlayerComponent exactResult, OnlineCoopManager exactOnline)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !receipt.Entry.RequiresReceivedClientActivation ||
                exactResult == null || exactOnline == null ||
                (NativeReceivedClientActivationPhase)Volatile.Read(
                    ref receipt.Entry.ReceivedClientActivationPhase) !=
                    NativeReceivedClientActivationPhase.PendingClientActivation ||
                receipt.Entry.ActorSession?.Role != ActorOperationSessionRole.Client ||
                !ReferenceEquals(exactOnline, receipt.Entry.Online) ||
                !ReferenceEquals(OnlineCoopManager.Instance, exactOnline) ||
                exactOnline.IsHost ||
                !ReferenceEquals(exactResult.wgo, receipt.Entry.Game?.player) ||
                !ReferenceEquals(exactResult.wgo?.data, receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    receipt.Entry.Save), receipt.InstalledItem) ||
                !receipt.Entry.IsExactReceivedClientStartupShape() ||
                !receipt.Entry.IsEntryCurrent())
                return false;

            ulong currentHost = SteamMatchmaking.GetLobbyOwner(
                receipt.Entry.Lobby.CurrentLobbyID).m_SteamID;
            return currentHost == receipt.Entry.ActorSession.HostSteamId &&
                IsCurrentNativeStartupReceipt(receipt) &&
                receipt.Entry.IsEntryCurrent();
        }

        private sealed class NativeReceivedClientActivationToken
        {
            internal readonly NativeStartupEntryAdmission Entry;
            internal readonly NativeStartupReceipt Receipt;
            internal readonly PlayerComponent ExactComponent;
            internal readonly OnlineCoopManager Online;
            internal readonly ulong HostSteamId;

            internal NativeReceivedClientActivationToken(
                NativeStartupEntryAdmission entry, NativeStartupReceipt receipt,
                PlayerComponent exactComponent, OnlineCoopManager online,
                ulong hostSteamId)
            {
                Entry = entry;
                Receipt = receipt;
                ExactComponent = exactComponent;
                Online = online;
                HostSteamId = hostSteamId;
            }
        }

        private sealed class NativeTypedHostActivationToken
        {
            internal readonly NativeStartupEntryAdmission Entry;
            internal readonly NativeStartupReceipt Receipt;
            internal readonly PlayerComponent ExactComponent;
            internal readonly OnlineCoopManager Online;
            internal readonly ulong PeerSteamId;
            internal NativeTypedHostActivationToken(
                NativeStartupEntryAdmission entry, NativeStartupReceipt receipt,
                PlayerComponent exactComponent, OnlineCoopManager online,
                ulong peerSteamId)
            {
                Entry = entry;
                Receipt = receipt;
                ExactComponent = exactComponent;
                Online = online;
                PeerSteamId = peerSteamId;
            }
        }

        internal bool TryBeginNativeReceivedClientActivation(object opaqueReceipt,
            PlayerComponent exactResult, OnlineCoopManager exactOnline,
            ulong hostSteamId, out object activationToken)
        {
            activationToken = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !receipt.Entry.RequiresReceivedClientActivation ||
                exactResult == null || exactOnline == null ||
                !receipt.Entry.IsExactReceivedClientStartupShape() ||
                (NativeReceivedClientActivationPhase)Volatile.Read(
                    ref receipt.Entry.ReceivedClientActivationPhase) !=
                    NativeReceivedClientActivationPhase.PendingClientActivation ||
                hostSteamId == 0UL ||
                hostSteamId != receipt.Entry.ActorSession.HostSteamId ||
                !ReferenceEquals(exactOnline, receipt.Entry.Online) ||
                !ReferenceEquals(OnlineCoopManager.Instance, exactOnline) ||
                exactOnline.IsHost ||
                SteamMatchmaking.GetLobbyOwner(receipt.Entry.Lobby.CurrentLobbyID).m_SteamID !=
                    hostSteamId ||
                !IsCurrentNativeStartupReceipt(receipt) ||
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnStarted &&
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !ReferenceEquals(exactResult.wgo, receipt.Entry.Game?.player) ||
                !ReferenceEquals(exactResult.wgo?.data, receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    receipt.Entry.Save), receipt.InstalledItem))
                return false;

            NativeStartupReceiptPhase receiptPhase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            if (receiptPhase == NativeStartupReceiptPhase.SpawnPromoted &&
                !ReferenceEquals(exactResult, receipt.PromotedComponent))
                return false;

            var token = new NativeReceivedClientActivationToken(receipt.Entry,
                receipt, exactResult, exactOnline, hostSteamId);
            if (Interlocked.CompareExchange(
                    ref receipt.Entry.ReceivedClientActivationToken, token, null) != null)
                return false;
            if (!receipt.Entry.IsEntryCurrent())
            {
                Interlocked.CompareExchange(
                    ref receipt.Entry.ReceivedClientActivationToken, null, token);
                return false;
            }
            activationToken = token;
            return true;
        }

        internal bool TryCompleteNativeReceivedClientActivation(object opaqueToken)
        {
            if (!(opaqueToken is NativeReceivedClientActivationToken token) ||
                !ReferenceEquals(token.Entry.Owner, this) ||
                !ReferenceEquals(token.Entry.ReceivedClientActivationToken, token) ||
                Volatile.Read(ref token.Entry.ReceivedClientActivationPhase) !=
                    (int)NativeReceivedClientActivationPhase.PendingClientActivation)
                return false;

            NativeStartupReceiptPhase receiptPhase =
                (NativeStartupReceiptPhase)Volatile.Read(ref token.Receipt.Phase);
            if (receiptPhase != NativeStartupReceiptPhase.SpawnStarted &&
                receiptPhase != NativeStartupReceiptPhase.SpawnPromoted)
                return false;

            if (token.HostSteamId != token.Entry.ActorSession.HostSteamId ||
                SteamMatchmaking.GetLobbyOwner(token.Entry.Lobby.CurrentLobbyID).m_SteamID !=
                    token.HostSteamId)
                return false;

            if (!IsCurrentNativeStartupReceipt(token.Receipt) ||
                !token.Entry.IsEntryCurrent() ||
                !token.Online.IsOnlineCoopEnabled || token.Online.IsHost ||
                !ReferenceEquals(OnlineCoopManager.Instance, token.Online) ||
                !ReferenceEquals(token.Online.LocalPlayerComponent, token.ExactComponent) ||
                !ReferenceEquals(MainGame.me, token.Entry.Game) ||
                !ReferenceEquals(token.Entry.Game?.player, token.ExactComponent.wgo) ||
                !ReferenceEquals(token.ExactComponent.wgo?.data,
                    token.Receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    token.Entry.Save), token.Receipt.InstalledItem) ||
                (receiptPhase == NativeStartupReceiptPhase.SpawnPromoted &&
                 !ReferenceEquals(token.Receipt.PromotedComponent, token.ExactComponent)))
                return false;

            if (Interlocked.CompareExchange(
                    ref token.Entry.ReceivedClientActivationPhase,
                    (int)NativeReceivedClientActivationPhase.Active,
                    (int)NativeReceivedClientActivationPhase.PendingClientActivation) !=
                (int)NativeReceivedClientActivationPhase.PendingClientActivation)
                return false;
            if (!token.Entry.IsEntryCurrent())
            {
                Interlocked.Exchange(ref token.Entry.ReceivedClientActivationPhase,
                    (int)NativeReceivedClientActivationPhase.Retired);
                return false;
            }
            return true;
        }

        internal object CaptureNativeTypedHostStartupEntryIdentity(
            GameSave exactSave) => new NativeTypedHostStartupEntryIdentity(
                this, exactSave,
                Volatile.Read(ref pendingNativeTypedHostActivationEntry));

        internal bool IsNativeTypedHostStartupEntryIdentityCurrent(
            object opaqueIdentity, GameSave exactSave)
        {
            if (!(opaqueIdentity is NativeTypedHostStartupEntryIdentity identity) ||
                !ReferenceEquals(identity.Owner, this) ||
                !ReferenceEquals(identity.Save, exactSave))
                return false;
            // This is deliberately a callback-free reference comparison. It
            // fences cleanup without granting any startup or install authority.
            return ReferenceEquals(
                Volatile.Read(ref pendingNativeTypedHostActivationEntry),
                identity.Entry);
        }

        private bool HasCurrentNativeTypedHostStartupEntryFor(
            object expectedAttempt,
            CharacterHandleContinuation expectedPreparation,
            SteamIdCharacterHandle expectedHandle)
        {
            if (!(Volatile.Read(ref pendingNativeTypedHostActivationEntry) is
                    NativeStartupEntryAdmission entry))
                return false;
            return ReferenceEquals(entry.Owner, this) &&
                entry.RequiresNativeTypedHostActivation && entry.WasLocalHost &&
                ReferenceEquals(entry.CharacterAttempt, expectedAttempt) &&
                ReferenceEquals(entry.Preparation, expectedPreparation) &&
                ReferenceEquals(entry.CharacterHandle, expectedHandle) &&
                Volatile.Read(ref entry.HostActivationPhase) ==
                    (int)NativeTypedHostActivationPhase.PendingLocalSpawn &&
                entry.HostActivationClaim == null;
        }

        internal bool RequiresNativeTypedHostActivation(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            receipt.Entry.RequiresNativeTypedHostActivation;

        /// <summary>
        /// True only for the exact solo-host receipt whose roster-bound
        /// own-character install already completed its spawn promotion. The
        /// spawn activation patch uses this to stop treating the absent
        /// nonlocal peer as a runtime host-enable request, without changing
        /// any peer receipt's activation shape.
        /// </summary>
        internal bool IsSoloNativeTypedHostInstall(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            receipt.Entry.RequiresNativeTypedHostActivation &&
            receipt.Entry.SoloHostInstall &&
            receipt.Entry.HostActivationPeerSteamId == 0UL &&
            ReferenceEquals(receipt.Entry.HostActivationClaim, null) &&
            Volatile.Read(ref receipt.Entry.HostActivationPhase) ==
                (int)NativeTypedHostActivationPhase.Active;

        internal bool IsNativeTypedHostActivationCurrent(object opaqueReceipt,
            PlayerComponent exactResult, OnlineCoopManager exactOnline)
        {
            NativeTypedHostActivationPhase phase =
                opaqueReceipt is NativeStartupReceipt phaseReceipt
                    ? (NativeTypedHostActivationPhase)Volatile.Read(
                        ref phaseReceipt.Entry.HostActivationPhase)
                    : NativeTypedHostActivationPhase.Retired;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !receipt.Entry.RequiresNativeTypedHostActivation ||
                exactResult == null || exactOnline == null ||
                (phase != NativeTypedHostActivationPhase.PendingHostActivation &&
                 phase != NativeTypedHostActivationPhase.ClaimedBeforeCall &&
                 phase != NativeTypedHostActivationPhase.HostInProgress &&
                 phase != NativeTypedHostActivationPhase.Active))
                return false;

            if (receipt.Entry.SoloHostInstall)
            {
                // The solo host completes its own activation phase at spawn
                // promotion and never takes a peer claim token. The admission
                // that produced it already required a one-member lobby; the
                // receipt-side currentness checks below revalidate the exact
                // component, entry, and typed world instead.
                return phase == NativeTypedHostActivationPhase.Active &&
                    receipt.Entry.HostActivationClaim == null &&
                    ReferenceEquals(exactOnline, OnlineCoopManager.Instance) &&
                    ReferenceEquals(exactResult.wgo, receipt.Entry.Game?.player) &&
                    ReferenceEquals(exactResult.wgo?.data, receipt.InstalledItem) &&
                    ReferenceEquals(receipt.PromotedComponent, exactResult) &&
                    IsCurrentNativeStartupReceipt(receipt) &&
                    receipt.Entry.IsEntryCurrent();
            }

            if (!(receipt.Entry.HostActivationClaim is
                    NativeTypedHostActivationToken token) ||
                !ReferenceEquals(token.Receipt, receipt) ||
                !ReferenceEquals(token.ExactComponent, exactResult) ||
                !ReferenceEquals(token.Online, exactOnline) ||
                !ReferenceEquals(OnlineCoopManager.Instance, exactOnline) ||
                !ReferenceEquals(exactResult.wgo, receipt.Entry.Game?.player) ||
                !ReferenceEquals(exactResult.wgo?.data, receipt.InstalledItem) ||
                !ReferenceEquals(receipt.PromotedComponent, exactResult) ||
                !IsCurrentNativeStartupReceipt(receipt) ||
                !receipt.Entry.IsEntryCurrent())
                return false;

            bool onlineStateCurrent = phase ==
                    NativeTypedHostActivationPhase.Active
                ? exactOnline.IsOnlineCoopEnabled && exactOnline.IsHost &&
                  ReferenceEquals(exactOnline.LocalPlayerComponent, exactResult)
                : phase == NativeTypedHostActivationPhase.HostInProgress
                    ? exactOnline.IsHost &&
                      ReferenceEquals(exactOnline.LocalPlayerComponent, exactResult)
                    : !exactOnline.IsOnlineCoopEnabled && !exactOnline.IsHost &&
                      exactOnline.LocalPlayerComponent == null;
            bool peerCurrent = receipt.Entry.IsAuthorizedHostActivationPeerCurrent();
            return onlineStateCurrent && peerCurrent &&
                IsCurrentNativeStartupReceipt(receipt) &&
                receipt.Entry.IsEntryCurrent();
        }

        internal bool TryBeginNativeTypedHostActivation(object opaqueReceipt,
            PlayerComponent exactResult, OnlineCoopManager exactOnline,
            out object activationToken, out ulong peerSteamId)
        {
            activationToken = null;
            peerSteamId = 0UL;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !IsNativeTypedHostActivationCurrent(receipt, exactResult,
                    exactOnline) ||
                !(receipt.Entry.HostActivationClaim is
                    NativeTypedHostActivationToken token) ||
                Interlocked.CompareExchange(ref receipt.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.ClaimedBeforeCall,
                    (int)NativeTypedHostActivationPhase.PendingHostActivation) !=
                    (int)NativeTypedHostActivationPhase.PendingHostActivation ||
                !IsNativeTypedHostActivationCurrent(receipt, exactResult,
                    exactOnline))
            {
                return false;
            }
            activationToken = token;
            peerSteamId = token.PeerSteamId;
            return true;
        }

        internal bool TryEnterNativeTypedHostActivationInProgress(
            object opaqueToken)
        {
            if (!(opaqueToken is NativeTypedHostActivationToken token) ||
                !ReferenceEquals(token.Entry.Owner, this) ||
                !ReferenceEquals(token.Entry.HostActivationClaim, token) ||
                Volatile.Read(ref token.Entry.HostActivationPhase) !=
                    (int)NativeTypedHostActivationPhase.ClaimedBeforeCall ||
                (NativeStartupReceiptPhase)Volatile.Read(ref token.Receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !IsNativeTypedHostActivationCurrent(token.Receipt,
                    token.ExactComponent, token.Online))
                return false;

            return Interlocked.CompareExchange(
                    ref token.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.HostInProgress,
                    (int)NativeTypedHostActivationPhase.ClaimedBeforeCall) ==
                (int)NativeTypedHostActivationPhase.ClaimedBeforeCall;
        }

        internal bool TryCompleteNativeTypedHostActivation(object opaqueToken)
        {
            if (!(opaqueToken is NativeTypedHostActivationToken token) ||
                !ReferenceEquals(token.Entry.Owner, this) ||
                !ReferenceEquals(token.Entry.HostActivationClaim, token) ||
                Volatile.Read(ref token.Entry.HostActivationPhase) !=
                    (int)NativeTypedHostActivationPhase.HostInProgress ||
                (NativeStartupReceiptPhase)Volatile.Read(ref token.Receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !IsCurrentNativeStartupReceipt(token.Receipt) ||
                !token.Entry.IsEntryCurrent() ||
                !token.Online.IsOnlineCoopEnabled || !token.Online.IsHost ||
                !ReferenceEquals(OnlineCoopManager.Instance, token.Online) ||
                !ReferenceEquals(token.Online.LocalPlayerComponent,
                    token.ExactComponent) ||
                !ReferenceEquals(MainGame.me, token.Entry.Game) ||
                !ReferenceEquals(token.Entry.Game?.player,
                    token.ExactComponent.wgo) ||
                !ReferenceEquals(token.ExactComponent.wgo?.data,
                    token.Receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    token.Entry.Save), token.Receipt.InstalledItem) ||
                !token.Entry.IsAuthorizedHostActivationPeerCurrent())
                return false;

            if (Interlocked.CompareExchange(ref token.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Active,
                    (int)NativeTypedHostActivationPhase.HostInProgress) !=
                (int)NativeTypedHostActivationPhase.HostInProgress)
                return false;
            if (!token.Entry.IsEntryCurrent())
            {
                Interlocked.Exchange(ref token.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Retired);
                return false;
            }
            if (!token.Online.CompleteNativeStartupHostActivation(
                    token, token.ExactComponent))
            {
                Interlocked.Exchange(ref token.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Retired);
                return false;
            }
            Interlocked.CompareExchange(
                ref pendingNativeTypedHostActivationEntry, null, token.Entry);
            return true;
        }

        internal bool RefuseNativeStartupEntry(object opaqueEntry,
            string reason)
        {
            if (!(opaqueEntry is NativeStartupEntryAdmission entry) ||
                !ReferenceEquals(entry.Owner, this) || !entry.IsEntryCurrent())
                return false;
            // RejectPreparedCharacterLoad snapshots its own attempt/session
            // before its first callback-capable cleanup step. The admission
            // check immediately above prevents this refusal from acquiring a
            // successor's current global owner.
            RejectPreparedCharacterLoad(reason);
            if (entry.RequiresNativeTypedHostActivation)
            {
                Interlocked.CompareExchange(
                    ref pendingNativeTypedHostActivationEntry, null, entry);
                Interlocked.Exchange(ref entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Retired);
                if (entry.HostActivationClaim is
                    NativeTypedHostActivationToken activationToken)
                {
                    try
                    {
                        activationToken.Online?.RetireNativeStartupHostActivation(
                            activationToken, activationToken.ExactComponent);
                    }
                    catch (Exception)
                    {
                        // Retire only the exact manager claim. The outer
                        // receipt cleanup remains idempotent if native peer
                        // teardown throws.
                    }
                }
                if (entry.SoloHostInstall)
                    RetireSoloHostProjection(entry, entry.Online);
            }
            if (entry.IsFailurePresentationCurrent())
                entry.LoadSync?.AbortClientLoadPresentation(
                    entry.WorldEntryAttempt,
                    entry.IsFailurePresentationCurrent);
            return true;
        }

        internal bool RetireNativeStartupEntry(object opaqueEntry)
        {
            if (!(opaqueEntry is NativeStartupEntryAdmission entry) ||
                !ReferenceEquals(entry.Owner, this))
                return false;

            if (entry.RequiresNativeTypedHostActivation)
            {
                Interlocked.CompareExchange(
                    ref pendingNativeTypedHostActivationEntry, null, entry);
                Interlocked.Exchange(ref entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Retired);
                if (entry.HostActivationClaim is
                    NativeTypedHostActivationToken activationToken)
                {
                    try
                    {
                        activationToken.Online?.RetireNativeStartupHostActivation(
                            activationToken, activationToken.ExactComponent);
                    }
                    catch (Exception)
                    {
                        // Rollback is scoped to this exact manager claim.
                        // A native release callback cannot replace or clear a
                        // successor operation during receipt retirement.
                    }
                }
                if (entry.SoloHostInstall)
                    RetireSoloHostProjection(entry, entry.Online);
            }

            if (!entry.CreatedNativeTypedHostPreparation)
                return true;

            try
            {
                return TryRollbackNativeTypedHostStartupPreparation(
                    entry.CharacterAttempt, entry.Preparation,
                    entry.CharacterHandle);
            }
            catch (Exception)
            {
                // A retiring callback cannot acquire or clear a replacement's
                // preparation. The entry remains fail-closed if cleanup throws.
                return false;
            }
        }

        /// <summary>
        /// True when this manager still holds a current sealed typed receipt.
        /// Diagnostic use only; it grants nothing.
        /// </summary>
        internal bool HasCurrentTypedStartupReceipt()
        {
            return Volatile.Read(ref currentNativeStartupSealedReceipt) is
                    NativeStartupReceipt receipt &&
                ReferenceEquals(receipt.Entry.Owner, this) &&
                (receipt.Entry.RequiresNativeTypedHostActivation ||
                 receipt.Entry.RequiresReceivedClientActivation) &&
                IsCurrentNativeStartupReceipt(receipt);
        }

        /// <summary>
        /// Returns the exact sealed typed receipt for one load cycle and attempt
        /// while it is still at SpawnPromoted and pre-Intro ready. An existing
        /// save shows no first Intro, so no owned Intro hold exists to carry the
        /// receipt; this is how that ready path registers the own-install
        /// against its own receipt instead of inventing one.
        /// </summary>
        internal bool TryGetCurrentNativeStartupIntroReceipt(object cycle,
            WorldEntryLoadAttempt attempt, out object opaqueReceipt)
        {
            opaqueReceipt = null;
            if (!(Volatile.Read(ref currentNativeStartupSealedReceipt) is
                    NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) || attempt == null ||
                !ReferenceEquals(receipt.Entry.WorldEntryAttempt, attempt) ||
                !ReferenceEquals(receipt.Entry.WorldEntryCycle, cycle) ||
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !IsCurrentNativeStartupReceipt(receipt) ||
                !IsNativeStartupPreIntroReady(receipt))
                return false;
            opaqueReceipt = receipt;
            return true;
        }

        /// <summary>
        /// The exact native startup method this sealed receipt was captured
        /// for. A released startup continuation that must run inside the
        /// receipt's frame uses this as its scope identity.
        /// </summary>
        internal MethodBase NativeStartupScopeMethod(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this)
                ? receipt.Entry.StartMethod
                : null;

        /// <summary>
        /// Implemented by the product's guarded solo host projection. Fixtures
        /// that do not link that projection keep the solo activation closed
        /// rather than inventing a host state for an unrelated route.
        /// </summary>
        partial void AdmitSoloHostProjection(PlayerComponent exactComponent,
            object operationClaim, Func<bool> isCurrent, ref bool admitted);
        partial void CommitSoloHostProjection(object operationClaim,
            OnlineCoopManager exactOnline);
        partial void RetireSoloHostProjection(object operationClaim,
            OnlineCoopManager exactOnline);

        internal bool IsCurrentNativeStartupReceipt(object opaqueReceipt)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this))
                return false;
            NativeStartupReceiptPhase phase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            if (phase == NativeStartupReceiptPhase.Retired ||
                phase == NativeStartupReceiptPhase.TailCompleted)
                return false;
            if (phase == NativeStartupReceiptPhase.SpawnPromoted ||
                phase == NativeStartupReceiptPhase.TailCompleting)
            {
                return receipt.Entry.IsActiveWorldCurrent() &&
                    ReferenceEquals(receipt.PromotedPlayer,
                        receipt.Entry.Game?.player) &&
                    ReferenceEquals(receipt.PromotedComponent?.wgo,
                        receipt.PromotedPlayer) &&
                    ReferenceEquals(receipt.PromotedPlayer?.data,
                        receipt.InstalledItem);
            }
            return receipt.Entry.IsEntryCurrent() &&
                pendingProfileInstalledBeforeSpawn &&
                ReferenceEquals(installedCharacterPreparation,
                    receipt.Preparation) &&
                ReferenceEquals(installedCharacterAttempt,
                    receipt.CharacterAttempt) &&
                ReferenceEquals(installedCharacterGame,
                    receipt.Entry.Game) &&
                ReferenceEquals(installedCharacterSave,
                    receipt.Entry.Save) &&
                ReferenceEquals(installedCharacterItem,
                    receipt.InstalledItem) &&
                ReferenceEquals(installedCharacterParameters,
                    receipt.InstalledParameters) &&
                ReferenceEquals(pendingLoadProfile, receipt.InstalledProfile) &&
                ReferenceEquals(receipt.InstalledItem.GetParams(),
                    receipt.InstalledParameters);
        }

        internal bool IsRetiredNativeStartupReceipt(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            Volatile.Read(ref receipt.Phase) ==
                (int)NativeStartupReceiptPhase.Retired;

        internal bool IsCompletingNativeStartupReceipt(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            Volatile.Read(ref receipt.Phase) ==
                (int)NativeStartupReceiptPhase.TailCompleting &&
            IsCurrentNativeStartupReceipt(receipt);

        internal bool TryBeginNativeStartupSpawn(object opaqueReceipt,
            bool isLocalPlayer, Item inventory, out object opaqueWitness)
        {
            opaqueWitness = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) || !isLocalPlayer)
                return false;
            WorldGameObject priorPlayer = receipt.Entry.Game.player;
            if (priorPlayer != null &&
                ReferenceEquals(priorPlayer.data, receipt.InstalledItem))
                return false;
            if (!IsCurrentNativeStartupReceipt(receipt) || inventory == null ||
                !ReferenceEquals(inventory, receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    receipt.Entry.Save), receipt.InstalledItem) ||
                Interlocked.CompareExchange(ref receipt.Phase,
                    (int)NativeStartupReceiptPhase.SpawnStarted,
                    (int)NativeStartupReceiptPhase.Prepared) !=
                    (int)NativeStartupReceiptPhase.Prepared)
            {
                // Bounded refusal facts: no inventory or save payloads.
                CoopMod.Logger.LogInfo(
                    "[NativeStartup] spawn admission refused: receipt=" +
                    IsCurrentNativeStartupReceipt(receipt) +
                    " inventoryNull=" + (inventory == null) +
                    " inventoryMatch=" +
                    ReferenceEquals(inventory, receipt.InstalledItem) +
                    " savedInventoryMatch=" +
                    ReferenceEquals(StartupSavedInventoryField?.GetValue(
                        receipt.Entry.Save), receipt.InstalledItem) +
                    " priorPlayer=" + (priorPlayer == null
                        ? "none"
                        : ReferenceEquals(priorPlayer.data,
                            receipt.InstalledItem) ? "ownsItem" : "stale") +
                    " phase=" + (NativeStartupReceiptPhase)Volatile.Read(
                        ref receipt.Phase) +
                    " installedBeforeSpawn=" + pendingProfileInstalledBeforeSpawn +
                    " installedRoots=" +
                    (ReferenceEquals(installedCharacterPreparation,
                        receipt.Preparation) &&
                     ReferenceEquals(installedCharacterAttempt,
                        receipt.CharacterAttempt) &&
                     ReferenceEquals(installedCharacterGame,
                        receipt.Entry.Game) &&
                     ReferenceEquals(installedCharacterSave,
                        receipt.Entry.Save) &&
                     ReferenceEquals(installedCharacterItem,
                        receipt.InstalledItem) &&
                     ReferenceEquals(installedCharacterParameters,
                        receipt.InstalledParameters)) +
                    " pendingProfile=" + ReferenceEquals(pendingLoadProfile,
                        receipt.InstalledProfile) +
                    " " + receipt.Entry.DescribeEntryCurrentFacts());
                return false;
            }

            // The phase CAS above is the single-begin gate; no other caller
            // can publish this witness's prior player after it succeeds.
            receipt.SpawnWitness.PriorPlayer = priorPlayer;
            if (!ReferenceEquals(receipt.Entry.Game.player, priorPlayer))
            {
                RetireNativeStartupReceipt(receipt);
                return false;
            }

            if (receipt.Entry.RequiresReceivedClientActivation &&
                Interlocked.CompareExchange(
                    ref receipt.Entry.ReceivedClientActivationPhase,
                    (int)NativeReceivedClientActivationPhase.PendingClientActivation,
                    (int)NativeReceivedClientActivationPhase.PendingLocalSpawn) !=
                (int)NativeReceivedClientActivationPhase.PendingLocalSpawn)
            {
                RetireNativeStartupReceipt(receipt);
                return false;
            }

            receipt.Entry.Save.player_position = receipt.SelectedPosition;
            if (!IsCurrentNativeStartupReceipt(receipt))
            {
                RetireNativeStartupReceipt(receipt);
                return false;
            }
            opaqueWitness = receipt.SpawnWitness;
            return true;
        }

        internal bool TryPromoteNativeStartupSpawn(object opaqueWitness,
            PlayerComponent result, bool isLocalPlayer, Item inventory)
        {
            if (!(opaqueWitness is NativeStartupSpawnWitness witness) ||
                !(witness.Receipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.SpawnWitness, witness) ||
                Interlocked.CompareExchange(ref witness.Completed, 1, 0) != 0 ||
                !isLocalPlayer || result == null || inventory == null ||
                !ReferenceEquals(inventory, receipt.InstalledItem) ||
                Volatile.Read(ref receipt.Phase) !=
                    (int)NativeStartupReceiptPhase.SpawnStarted)
                return false;

            WorldGameObject player = result.wgo;
            if (player == null ||
                (witness.PriorPlayer != null &&
                 ReferenceEquals(witness.PriorPlayer, player) &&
                 !ReferenceEquals(player.data, receipt.InstalledItem)) ||
                !ReferenceEquals(receipt.Entry.Game.player, player) ||
                !ReferenceEquals(player.data, receipt.InstalledItem) ||
                !ReferenceEquals(StartupSavedInventoryField?.GetValue(
                    receipt.Entry.Save), receipt.InstalledItem) ||
                !receipt.Entry.IsActiveWorldCurrent())
                return false;

            receipt.PromotedPlayer = player;
            receipt.PromotedComponent = result;
            if (Interlocked.CompareExchange(ref receipt.Phase,
                    (int)NativeStartupReceiptPhase.SpawnPromoted,
                    (int)NativeStartupReceiptPhase.SpawnStarted) !=
                    (int)NativeStartupReceiptPhase.SpawnStarted)
                return false;
            if (receipt.Entry.RequiresNativeTypedHostActivation)
            {
                if (receipt.Entry.SoloHostInstall)
                {
                    // The solo host has no nonlocal peer to enable online
                    // co-op for, so it takes no activation token. Its own
                    // install was admitted with the lobby exactly one member;
                    // spawn promotion is the last strict-roster boundary.
                    if (Interlocked.CompareExchange(
                            ref receipt.Entry.HostActivationPhase,
                            (int)NativeTypedHostActivationPhase.Active,
                            (int)NativeTypedHostActivationPhase.PendingLocalSpawn) !=
                        (int)NativeTypedHostActivationPhase.PendingLocalSpawn)
                    {
                        RetireNativeStartupReceipt(receipt);
                        return false;
                    }
                    // Publish this exact component as the host's own player.
                    // Online co-op stays disabled because no peer exists, but
                    // the host/local-player projection is what the campaign
                    // enrollment row and the reopened-world oracle name.
                    bool soloProjectionAdmitted = false;
                    AdmitSoloHostProjection(result, receipt.Entry,
                        () => IsNativeTypedHostActivationCurrent(receipt,
                            result, receipt.Entry.Online),
                        ref soloProjectionAdmitted);
                    if (!soloProjectionAdmitted)
                    {
                        RetireNativeStartupReceipt(receipt);
                        return false;
                    }
                }
                else
                {
                    var hostActivation = new NativeTypedHostActivationToken(
                        receipt.Entry, receipt, result, receipt.Entry.Online,
                        receipt.Entry.HostActivationPeerSteamId);
                    if (Interlocked.CompareExchange(
                            ref receipt.Entry.HostActivationClaim,
                            hostActivation, null) != null ||
                        Interlocked.CompareExchange(
                            ref receipt.Entry.HostActivationPhase,
                            (int)NativeTypedHostActivationPhase.PendingHostActivation,
                            (int)NativeTypedHostActivationPhase.PendingLocalSpawn) !=
                        (int)NativeTypedHostActivationPhase.PendingLocalSpawn)
                    {
                        Interlocked.CompareExchange(
                            ref receipt.Entry.HostActivationClaim, null,
                            hostActivation);
                        RetireNativeStartupReceipt(receipt);
                        return false;
                    }
                }
            }
            if (!IsCurrentNativeStartupReceipt(receipt))
            {
                RetireNativeStartupReceipt(receipt);
                return false;
            }
            if (!ApplyNativeStartupPosition(receipt))
            {
                RetireNativeStartupReceipt(receipt);
                return false;
            }
            return true;
        }

        internal bool ApplyCurrentNativeStartupPosition(object opaqueReceipt)
        {
            return opaqueReceipt is NativeStartupReceipt receipt &&
                ReferenceEquals(receipt.Entry.Owner, this) &&
                IsCurrentNativeStartupReceipt(receipt) &&
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) ==
                    NativeStartupReceiptPhase.SpawnPromoted &&
                ApplyNativeStartupPosition(receipt);
        }

        internal bool CompleteNativeStartupTail(object opaqueReceipt)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                !receipt.Entry.IsRequiredStartupActivationActive() ||
                !IsCurrentNativeStartupReceipt(receipt) ||
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) !=
                    NativeStartupReceiptPhase.SpawnPromoted ||
                !receipt.Entry.IsActiveWorldCurrent())
                return false;
            if (Interlocked.CompareExchange(ref receipt.Phase,
                (int)NativeStartupReceiptPhase.TailCompleting,
                (int)NativeStartupReceiptPhase.SpawnPromoted) ==
                (int)NativeStartupReceiptPhase.SpawnPromoted)
            {
                if (!receipt.Entry.IsActiveWorldCurrent())
                {
                    RetireNativeStartupReceipt(receipt);
                    return false;
                }
                // The selected position was restored at the exact spawn and
                // again after the known Intro/default-bed placement. Later
                // quest or Flow callbacks may legitimately move the player;
                // completion must not rewind that actor-owned startup action.
                // The earlier OnGameStartedPlaying postfix is intentionally
                // held until this exact original native tail returns.
                OnlineCoopManager.Instance?.NotifyNativeStateInitialized(
                    receipt.Entry.Game);
                if (!receipt.Entry.IsActiveWorldCurrent())
                {
                    RetireNativeStartupReceipt(receipt);
                    return false;
                }
                bool worldEntryCompleted = receipt.Entry.LoadSync == null ||
                    receipt.Entry.LoadSync.CompleteTypedNativeWorldEntryAfterTail(
                        this, receipt);
                if (!worldEntryCompleted ||
                    !receipt.Entry.IsActiveWorldCurrent())
                {
                    RetireNativeStartupReceipt(receipt);
                    return false;
                }
                if (Interlocked.CompareExchange(ref receipt.Phase,
                        (int)NativeStartupReceiptPhase.TailCompleted,
                        (int)NativeStartupReceiptPhase.TailCompleting) !=
                    (int)NativeStartupReceiptPhase.TailCompleting)
                    return false;
                if (receipt.Entry.SoloHostInstall)
                    CommitSoloHostProjection(receipt.Entry,
                        receipt.Entry.Online);
                return true;
            }
            return false;
        }

        internal void RetireNativeStartupReceipt(object opaqueReceipt)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this))
                return;
            Interlocked.CompareExchange(ref currentNativeStartupSealedReceipt,
                null, receipt);
            int phase = Volatile.Read(ref receipt.Phase);
            while (phase != (int)NativeStartupReceiptPhase.Retired &&
                   phase != (int)NativeStartupReceiptPhase.TailCompleted)
            {
                int observed = Interlocked.CompareExchange(ref receipt.Phase,
                    (int)NativeStartupReceiptPhase.Retired, phase);
                if (observed == phase)
                    phase = (int)NativeStartupReceiptPhase.Retired;
                else
                    phase = observed;
            }

            // Failure paths can publish Retired before reaching this common
            // cleanup boundary. Repeat exact-entry cleanup for an already
            // retired receipt as well; the entry's private ownership checks
            // make this idempotent and successor-safe. Successful native
            // tails are not retirements.
            if (phase == (int)NativeStartupReceiptPhase.TailCompleted)
                return;
            if (receipt.Entry.RequiresReceivedClientActivation)
                Interlocked.Exchange(
                    ref receipt.Entry.ReceivedClientActivationPhase,
                    (int)NativeReceivedClientActivationPhase.Retired);
            if (receipt.Entry.RequiresNativeTypedHostActivation)
            {
                Interlocked.Exchange(
                    ref receipt.Entry.HostActivationPhase,
                    (int)NativeTypedHostActivationPhase.Retired);
                Interlocked.CompareExchange(
                    ref pendingNativeTypedHostActivationEntry, null,
                    receipt.Entry);
            }
            RetireNativeStartupEntry(receipt.Entry);
        }

        private static bool ApplyNativeStartupPosition(NativeStartupReceipt receipt)
        {
            if (receipt == null || !receipt.Entry.IsActiveWorldCurrent()) return false;
            WorldGameObject player = receipt.PromotedPlayer;
            if (player == null || !ReferenceEquals(player.data, receipt.InstalledItem) ||
                !ReferenceEquals(receipt.Entry.Game.player, player))
                return false;

            player.transform.localPosition = receipt.SelectedPosition;
            if (!receipt.Entry.IsActiveWorldCurrent() ||
                !ReferenceEquals(receipt.Entry.Game.player, player))
                return false;
            player.RefreshPositionCache();
            if (!receipt.Entry.IsActiveWorldCurrent() ||
                !ReferenceEquals(receipt.Entry.Game.player, player)) return false;
            // RefreshPositionCache may call native transform code. Read the
            // refreshed world position only after that callback and recheck
            // the exact startup owner before writing either shared position.
            receipt.Entry.Save.player_position = receipt.SelectedPosition;
            receipt.Entry.Game.player_pos = player.transform.position;
            ChunkedGameObject chunk = player.GetComponent<ChunkedGameObject>();
            if (chunk != null)
            {
                chunk.RecalculateChunk();
                if (!receipt.Entry.IsActiveWorldCurrent()) return false;
            }
            return receipt.Entry.IsActiveWorldCurrent() &&
                ReferenceEquals(receipt.Entry.Game.player, player) &&
                ReferenceEquals(player.data, receipt.InstalledItem);
        }

        /// <summary>
        /// The Intro barrier may release only after the exact own Item has
        /// become the local player and its selected typed placement has been
        /// applied. The post-Intro tail is deliberately not required here:
        /// that tail runs from the continuation this barrier is holding.
        /// </summary>
        internal bool IsNativeStartupPreIntroReady(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            receipt.Entry.IsRequiredStartupActivationActive() &&
            IsCurrentNativeStartupReceipt(receipt) &&
            (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) ==
                NativeStartupReceiptPhase.SpawnPromoted &&
            receipt.PromotedPlayer != null &&
            ReferenceEquals(receipt.Entry.Game?.player, receipt.PromotedPlayer) &&
            ReferenceEquals(receipt.PromotedPlayer.data, receipt.InstalledItem) &&
            SameVector(receipt.Entry.Save.player_position.x,
                receipt.Entry.Save.player_position.y,
                receipt.Entry.Save.player_position.z,
                receipt.SelectedPosition);

        internal bool TryCaptureNativeStartupIntroBinding(object opaqueReceipt,
            GameLoadSync expectedLoadSync, out object worldEntryCycle,
            out WorldEntryLoadAttempt attempt)
        {
            worldEntryCycle = null;
            attempt = null;
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this) ||
                expectedLoadSync == null ||
                !ReferenceEquals(receipt.Entry.LoadSync, expectedLoadSync) ||
                !IsNativeStartupPreIntroReady(receipt))
                return false;
            object cycle = receipt.Entry.WorldEntryCycle;
            WorldEntryLoadAttempt capturedAttempt = receipt.Entry.WorldEntryAttempt;
            if (!expectedLoadSync.OwnsNativeWorldEntryCycle(cycle,
                    capturedAttempt) || !receipt.Entry.IsActiveWorldCurrent())
                return false;
            worldEntryCycle = cycle;
            attempt = capturedAttempt;
            return true;
        }

        internal bool IsCurrentNativeStartupIntroBinding(object opaqueReceipt,
            GameLoadSync loadSync, object worldEntryCycle,
            WorldEntryLoadAttempt attempt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            ReferenceEquals(receipt.Entry.LoadSync, loadSync) &&
            ReferenceEquals(receipt.Entry.WorldEntryCycle, worldEntryCycle) &&
            ReferenceEquals(receipt.Entry.WorldEntryAttempt, attempt) &&
            loadSync?.OwnsNativeWorldEntryCycle(worldEntryCycle, attempt) == true &&
            IsNativeStartupPreIntroReady(receipt) &&
            receipt.Entry.IsActiveWorldCurrent();

        internal bool IsTypedNativeStartupReceipt(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            IsCurrentNativeStartupReceipt(receipt);

        internal bool IsCompletedNativeStartupReceipt(object opaqueReceipt) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase) ==
                NativeStartupReceiptPhase.TailCompleted &&
            receipt.Entry.IsActiveWorldCurrent();

        /// <summary>
        /// Callback-free identity fence used immediately before typed world
        /// presentation staging/commit. Full active-world validation happens
        /// first; this repeats the captured owner, receipt phase, roots, load
        /// cycle, session, attempt, and installed-item references after those
        /// callback-capable checks.
        /// </summary>
        internal bool IsNativeStartupReceiptPhasePassive(object opaqueReceipt,
            bool completed)
        {
            if (!(opaqueReceipt is NativeStartupReceipt receipt) ||
                !ReferenceEquals(receipt.Entry.Owner, this))
                return false;

            NativeStartupEntryAdmission entry = receipt.Entry;
            NativeStartupReceiptPhase observedPhase =
                (NativeStartupReceiptPhase)Volatile.Read(ref receipt.Phase);
            bool phaseCurrent = completed
                ? observedPhase == NativeStartupReceiptPhase.TailCompleted ||
                    observedPhase == NativeStartupReceiptPhase.TailCompleting
                : observedPhase == NativeStartupReceiptPhase.SpawnPromoted;
            MainGame game = entry.Game;
            SteamP2PManager transport = entry.Transport;
            GameLoadSync loadSync = entry.LoadSync;
            return phaseCurrent &&
                entry.IsRequiredStartupActivationActive() &&
                ReferenceEquals(JoinerProfileManager.Instance, this) &&
                ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game?.save, entry.Save) &&
                ReferenceEquals(game?.save_slot, entry.Slot) &&
                ReferenceEquals(game?.world_root, entry.WorldRoot) &&
                ReferenceEquals(entry.Slot?.linked_save, entry.Save) &&
                ReferenceEquals(entry.Owner.installedCharacterPreparation,
                    receipt.Preparation) &&
                ReferenceEquals(entry.Owner.installedCharacterAttempt,
                    receipt.CharacterAttempt) &&
                ReferenceEquals(entry.Owner.installedCharacterGame, game) &&
                ReferenceEquals(entry.Owner.installedCharacterSave,
                    entry.Save) &&
                ReferenceEquals(entry.Owner.installedCharacterItem,
                    receipt.InstalledItem) &&
                ReferenceEquals(game?.player, receipt.PromotedPlayer) &&
                ReferenceEquals(receipt.PromotedPlayer?.data,
                    receipt.InstalledItem) &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(loadSync?.CurrentWorldEntryCycle,
                    entry.WorldEntryCycle) &&
                ReferenceEquals(loadSync?.CurrentWorldEntryAttempt,
                    entry.WorldEntryAttempt) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport?.WorldEntryAdmissionSession,
                    entry.ActorSession) &&
                ReferenceEquals(transport?.ActiveWorldEntryAttempt,
                    entry.WorldEntryAttempt) &&
                entry.WorldEntryAttempt != null &&
                entry.WorldEntryAttempt.MatchesSession(entry.ActorSession);
        }

        internal bool IsNativeStartupReceiptSave(object opaqueReceipt,
            GameSave save) =>
            opaqueReceipt is NativeStartupReceipt receipt &&
            ReferenceEquals(receipt.Entry.Owner, this) &&
            ReferenceEquals(receipt.Entry.Save, save) &&
            (IsCurrentNativeStartupReceipt(receipt) ||
             IsCompletedNativeStartupReceipt(receipt));

        private static bool SameVector(float x, float y, float z, Vector3 vector) =>
            BitConverter.ToInt32(BitConverter.GetBytes(x), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(vector.x), 0) &&
            BitConverter.ToInt32(BitConverter.GetBytes(y), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(vector.y), 0) &&
            BitConverter.ToInt32(BitConverter.GetBytes(z), 0) ==
                BitConverter.ToInt32(BitConverter.GetBytes(vector.z), 0);
    }
}
