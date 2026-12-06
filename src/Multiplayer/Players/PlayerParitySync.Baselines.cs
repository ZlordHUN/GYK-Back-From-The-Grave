using System;
using System.Collections.Generic;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class PlayerParitySync
    {
        internal struct CampaignSequenceAcknowledgement
        {
            public ulong OriginSteamId;
            public ulong OriginTransportSessionNonce;
            public ulong Sequence;
        }

        private sealed class PendingCampaignOffer
        {
            public ulong TransportSessionNonce;
            public ulong BaseCampaignRevision;
            public ulong Sequence;
            public string CampaignFingerprint;
            public GameRes Projection;
        }

        private sealed class PendingCampaignOfferReissue
        {
            internal PendingCampaignOffer SemanticOffer;
            internal ulong TransportSessionNonce;
            internal ulong Sequence;
        }

        internal sealed partial class PlayerParitySnapshot
        {
            public ulong OriginSteamId;
            public ulong TransportSessionNonce;
            public ulong Sequence;
            public ulong CampaignRevision;
            public float CampaignBodyCapacity = 0f;
            public List<CampaignSequenceAcknowledgement> CampaignAcknowledgements =
                new List<CampaignSequenceAcknowledgement>();
            public string PlayerParamsJson;
            public GameRes CampaignProjection;
            public string CampaignFingerprint;
            public string StatsFingerprint;
            public string ActionFingerprint;
            public string Fingerprint;
        }

        private sealed class LocalCampaignScope
        {
            internal OnlineCoopManager Online;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject Actor;
            internal Item Data;
            internal GameRes Parameters;
            internal bool IsHost;
            internal ulong CharacterSessionGeneration;
            internal bool HasSession;
            internal ulong LobbyId;
            internal ulong LocalActorSteamId;
            internal ulong HostSteamId;
            internal ulong SessionEpoch;
            internal ActorOperationSessionRole SessionRole;

            internal bool SameNativeRoots(LocalCampaignScope other) =>
                other != null && ReferenceEquals(Online, other.Online) &&
                ReferenceEquals(Game, other.Game) && ReferenceEquals(Save, other.Save) &&
                ReferenceEquals(WorldRoot, other.WorldRoot) &&
                ReferenceEquals(Actor, other.Actor) && ReferenceEquals(Data, other.Data) &&
                ReferenceEquals(Parameters, other.Parameters) && IsHost == other.IsHost &&
                CharacterSessionGeneration == other.CharacterSessionGeneration;

            internal bool SameScope(LocalCampaignScope other) =>
                SameNativeRoots(other) && HasSession == other.HasSession &&
                (!HasSession ||
                 (LobbyId == other.LobbyId &&
                  LocalActorSteamId == other.LocalActorSteamId &&
                  HostSteamId == other.HostSteamId && SessionEpoch == other.SessionEpoch &&
                  SessionRole == other.SessionRole));

            internal void RetainSessionFrom(LocalCampaignScope other)
            {
                if (other == null || !other.HasSession)
                    return;
                HasSession = true;
                LobbyId = other.LobbyId;
                LocalActorSteamId = other.LocalActorSteamId;
                HostSteamId = other.HostSteamId;
                SessionEpoch = other.SessionEpoch;
                SessionRole = other.SessionRole;
            }
        }

        private LocalCampaignScope localCampaignScope;
        private PendingCampaignOfferReissue pendingCampaignOfferReissue;
        private object parityBaselineLifecycleIncarnation = new object();
        private ReceiverBaselineLifetime receiverBaselineLifetime;
        private MixedCharacterLiveCustody installedBodyCapacityCustody;
        private float installedCampaignBodyCapacity;
        private object receiverBaselineApplyReservation;
        private bool capturingReceiverBaseline;
        private readonly HashSet<ulong> peerIncarnationAwaitingSnapshot =
            new HashSet<ulong>();
        private ReceiverBaselinePartialRecovery partialBaselineRecovery;

        private void EnsureLocalTransportSession()
        {
            ulong currentNonce = GetLocalTransportNonce();
            bool nonceChanged = currentNonce != localTransportSessionNonce;
            LocalCampaignScope previousScope = localCampaignScope;
            bool hasCurrentScope = TryCaptureLocalCampaignScope(
                out LocalCampaignScope currentScope);

            if (hasCurrentScope && previousScope != null &&
                currentScope.SameNativeRoots(previousScope) && !currentScope.HasSession)
            {
                // A temporarily unavailable transport binding is not proof that
                // the native campaign scope changed. Keep the prior session
                // identity until a new binding can be compared.
                currentScope.RetainSessionFrom(previousScope);
            }

            bool campaignScopeChanged = hasCurrentScope && previousScope != null &&
                !currentScope.SameScope(previousScope);
            if (campaignScopeChanged)
            {
                ResetCampaignSessionState();
                localCampaignScope = currentScope;
            }
            else if (nonceChanged)
            {
                ResetLocalTransportStatePreservingCampaign();
                if (hasCurrentScope)
                    localCampaignScope = currentScope;
            }
            else if (hasCurrentScope)
            {
                localCampaignScope = currentScope;
            }

            localTransportSessionNonce = currentNonce;
            if (campaignScopeChanged || (nonceChanged && previousScope == null))
                CaptureClientBootstrapBaselineIfNeeded();
        }

        private bool TryCaptureLocalCampaignScope(out LocalCampaignScope scope)
        {
            scope = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject actor = game?.player;
            Item data = actor?.data;
            GameRes parameters = data?.GetParams();
            if (online == null || game == null || save == null ||
                game.world_root == null || actor == null || data == null || parameters == null)
                return false;
            if (online.LocalPlayerComponent?.wgo != null &&
                !ReferenceEquals(online.LocalPlayerComponent.wgo, actor))
                return false;

            var result = new LocalCampaignScope
            {
                Online = online,
                Game = game,
                Save = save,
                WorldRoot = game.world_root,
                Actor = actor,
                Data = data,
                Parameters = parameters,
                IsHost = online.IsHost,
                CharacterSessionGeneration = SteamIdCharacterResolver.SessionGeneration
            };

            SteamP2PManager transport = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (transport != null &&
                transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session) && session != null)
            {
                result.HasSession = true;
                result.LobbyId = session.LobbyId;
                result.LocalActorSteamId = session.LocalActorSteamId;
                result.HostSteamId = session.HostSteamId;
                result.SessionEpoch = session.Epoch;
                result.SessionRole = session.Role;
            }

            // If the transport temporarily has no binding, retain the last
            // complete scope and defer destructive reset decisions until its
            // replacement (if any) can be identified.
            if (result.HasSession && lobby != null && lobby.IsInLobby &&
                lobby.CurrentLobbyID != CSteamID.Nil &&
                result.LobbyId != lobby.CurrentLobbyID.m_SteamID)
                return false;

            scope = result;
            return true;
        }

        private void ResetLocalTransportStatePreservingCampaign()
        {
            receiveTimings.Reset();
            pendingHostResponse.Reset();
            nextSequence = 0UL;
            forceNextSend = true;
            lastSentFingerprint = string.Empty;
            lastSentStatsFingerprint = string.Empty;
            lastSentActionFingerprint = string.Empty;
            lastOversizeSnapshotFingerprint = string.Empty;
            lastReceivedSequenceByOrigin.Clear();
            lastAppliedActionReceiptByOrigin.Clear();
            lastReceivedTransportNonceByOrigin.Clear();
            lastRevisionRecoveryAttemptAtByOrigin.Clear();
            pendingRevisionRecoveryPeerByOrigin.Clear();
            revisionRecoveryBlockByOrigin.Clear();
            peerIncarnationAwaitingSnapshot.Clear();
            pendingCampaignOfferReissue = null;
            InvalidateReceiverBaselineState();
        }

        private void ResetCampaignSessionState()
        {
            receiveTimings.Reset();
            pendingHostResponse.Reset();
            nextSequence = 0UL;
            campaignRevision = 0UL;
            installedCampaignRevision = 0UL;
            hostCampaignFingerprint = string.Empty;
            installedCampaignBaseline = null;
            clientBootstrapCampaignBaseline = null;
            ClearPendingCampaignOffers();
            forceNextSend = true;
            lastSentFingerprint = string.Empty;
            lastSentStatsFingerprint = string.Empty;
            lastSentActionFingerprint = string.Empty;
            lastReceivedSequenceByOrigin.Clear();
            lastAppliedActionReceiptByOrigin.Clear();
            lastReceivedTransportNonceByOrigin.Clear();
            lastRevisionRecoveryAttemptAtByOrigin.Clear();
            pendingRevisionRecoveryPeerByOrigin.Clear();
            revisionRecoveryBlockByOrigin.Clear();
            peerIncarnationAwaitingSnapshot.Clear();
            reportedLocalProjectionRepair = false;
            lastOversizeSnapshotFingerprint = string.Empty;
            InvalidateReceiverBaselineState();
        }

        private void ClearPendingCampaignOffers()
        {
            pendingCampaignOffers.Clear();
            pendingCampaignOfferReissue = null;
            reportedPendingCampaignOfferLimit = false;
        }

        private void CaptureClientBootstrapBaselineIfNeeded()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (installedCampaignBaseline != null ||
                clientBootstrapCampaignBaseline != null ||
                pendingCampaignOffers.Count != 0 ||
                onlineCoop == null || onlineCoop.IsHost ||
                !CanUsePlayerState())
            {
                return;
            }

            try
            {
                // This is not authoritative campaign state. It is only the local
                // before-image used to identify mutations made after sync was
                // enabled but before the first authenticated host checkpoint.
                clientBootstrapCampaignBaseline =
                    GetCampaignParamsForSnapshot(MainGame.me.player);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParitySync] Could not capture client bootstrap " +
                    "baseline: " + ex.Message);
            }
        }

        private void InvalidateReceiverBaselineForSyncLifecycle()
        {
            InvalidateReceiverBaselineState();
        }

        private sealed class ReceiverBaselineLifetime
        {
            internal PlayerParitySync Sync;
            internal object Lifecycle;
            internal object SubscriptionCycle;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal ReliableTransport Reliable;
            internal ActorOperationSessionBinding Session;
            internal OnlineCoopManager Online;
            internal MainGame Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject LocalActor;
            internal Item LocalData;
            internal GameRes LocalParameters;
            internal ulong LocalTransportNonce;
            internal ulong RemoteHostTransportNonce;
            internal object RemoteHostPeerLifetime;
            internal ulong CharacterSessionGeneration;

            internal bool IsCurrent(PlayerParitySync owner)
            {
                if (!IsPassiveCurrent(owner) ||
                    !Transport.IsStateReceiverSessionBound(Session) ||
                    Lobby.GetLobbyOwner().m_SteamID != Session.HostSteamId)
                    return false;

                // This authorization reads live Steam member metadata. Keep it
                // before the terminal callback-free root and peer proof.
                if (Session.Role == ActorOperationSessionRole.Client &&
                    (RemoteHostTransportNonce == 0UL ||
                     !Reliable.IsCurrentRemoteNonce(
                         new CSteamID(Session.HostSteamId), RemoteHostTransportNonce)))
                    return false;

                return IsPassiveCurrent(owner);
            }

            internal bool IsPassiveCurrent(PlayerParitySync owner)
            {
                if (owner == null || Session == null || Online == null ||
                    Transport == null || Lobby == null || Reliable == null ||
                    Game == null || Save == null || LocalActor == null ||
                    LocalData == null || LocalParameters == null ||
                    !ReferenceEquals(owner, Sync) ||
                    !ReferenceEquals(PlayerParitySync.Instance, Sync) ||
                    !owner.isSyncEnabled || !owner.isActiveAndEnabled ||
                    !ReferenceEquals(owner.parityBaselineLifecycleIncarnation, Lifecycle) ||
                    !ReferenceEquals(owner.receiverSubscriptionCycle, SubscriptionCycle) ||
                    !ReferenceEquals(owner.receiverSubscriptionTransport, Transport) ||
                    !ReferenceEquals(OnlineCoopManager.Instance, Online) ||
                    Online?.IsOnlineCoopEnabled != true ||
                    Online.IsHost != (Session.Role == ActorOperationSessionRole.Host) ||
                    ReferenceEquals(Online.LocalPlayerComponent?.wgo, LocalActor) == false ||
                    !ReferenceEquals(SteamP2PManager.Instance, Transport) ||
                    !ReferenceEquals(Transport.Reliable, Reliable) ||
                    !Transport.IsStateReceiverSessionBound(Session) ||
                    !ReferenceEquals(SteamLobbyManager.Instance, Lobby) ||
                    !Lobby.IsInLobby || Lobby.CurrentLobbyID.m_SteamID != Session.LobbyId ||
                    Reliable?.LocalNonce != LocalTransportNonce ||
                    !ReferenceEquals(MainGame.me, Game) || !MainGame.game_started ||
                    !ReferenceEquals(Game?.save, Save) ||
                    !ReferenceEquals(Game?.world_root, WorldRoot) ||
                    !ReferenceEquals(Game?.player, LocalActor) ||
                    !ReferenceEquals(LocalActor?.data, LocalData) ||
                    !ReferenceEquals(LocalData?.GetParams(), LocalParameters) ||
                    SteamIdCharacterResolver.SessionGeneration != CharacterSessionGeneration)
                    return false;

                if (Session.Role == ActorOperationSessionRole.Client &&
                    (RemoteHostTransportNonce == 0UL ||
                     !Reliable.IsRemoteNonceLifetimeCurrent(
                         new CSteamID(Session.HostSteamId), RemoteHostTransportNonce,
                         RemoteHostPeerLifetime)))
                    return false;

                return true;
            }

            internal bool SameRoots(ReceiverBaselineLifetime other)
            {
                return other != null && ReferenceEquals(Sync, other.Sync) &&
                    ReferenceEquals(Lifecycle, other.Lifecycle) &&
                    ReferenceEquals(SubscriptionCycle, other.SubscriptionCycle) &&
                    ReferenceEquals(Transport, other.Transport) &&
                    ReferenceEquals(Lobby, other.Lobby) &&
                    ReferenceEquals(Reliable, other.Reliable) &&
                    ReferenceEquals(Session, other.Session) &&
                    ReferenceEquals(Online, other.Online) &&
                    ReferenceEquals(Game, other.Game) && ReferenceEquals(Save, other.Save) &&
                    ReferenceEquals(WorldRoot, other.WorldRoot) &&
                    ReferenceEquals(LocalActor, other.LocalActor) &&
                    ReferenceEquals(LocalData, other.LocalData) &&
                    ReferenceEquals(LocalParameters, other.LocalParameters) &&
                    LocalTransportNonce == other.LocalTransportNonce &&
                    RemoteHostTransportNonce == other.RemoteHostTransportNonce &&
                    ReferenceEquals(RemoteHostPeerLifetime, other.RemoteHostPeerLifetime) &&
                    CharacterSessionGeneration == other.CharacterSessionGeneration;
            }
        }

        private sealed class ReceiverBaselinePin
        {
            internal ReceiverBaselineLifetime Lifetime;
        }

        private sealed class ReceiverBaselinePartialRecovery
        {
            internal StateBaselineMessage Offer;
            internal ReceiverBaselineLifetime Lifetime;
            internal StateOwnershipValue[] PartialProjection;
        }

        private sealed class PendingCampaignOfferEvidence
        {
            internal PendingCampaignOffer Offer;
            internal ulong TransportSessionNonce;
            internal ulong BaseCampaignRevision;
            internal ulong Sequence;
            internal string CampaignFingerprint;
            internal GameRes Projection;
            internal StateOwnershipValue[] ProjectionValues;
        }

        private sealed class CampaignApplyPreflight
        {
            internal GameRes InstalledBaseline;
            internal StateOwnershipValue[] InstalledProjection;
            internal GameRes BootstrapBaseline;
            internal StateOwnershipValue[] BootstrapProjection;
            internal StateOwnershipValue[] LiveProjection;
            internal PendingCampaignOfferEvidence[] Offers;
            internal PendingCampaignOfferReissue Reissue;
            internal PendingCampaignOffer ReissueOffer;
            internal ulong ReissueNonce;
            internal ulong ReissueSequence;
            internal ReceiverBaselinePartialRecovery PartialRecovery;
            internal StateBaselineMessage RecoveryOffer;
            internal ReceiverBaselineLifetime RecoveryLifetime;
            internal StateOwnershipValue[] RecoveryProjection;

            internal bool IsIntentCurrent(PlayerParitySync owner)
            {
                try
                {
                    if (owner == null ||
                        !ReferenceEquals(owner.installedCampaignBaseline, InstalledBaseline) ||
                        !ReferenceEquals(owner.clientBootstrapCampaignBaseline, BootstrapBaseline) ||
                        !SameOptionalProjection(
                            InstalledProjection,
                            InstalledBaseline == null ? null : CopyCampaignValues(InstalledBaseline)) ||
                        !SameOptionalProjection(
                            BootstrapProjection,
                            BootstrapBaseline == null ? null : CopyCampaignValues(BootstrapBaseline)) ||
                        owner.pendingCampaignOffers.Count != Offers.Length ||
                        !ReferenceEquals(owner.pendingCampaignOfferReissue, Reissue) ||
                        (Reissue != null &&
                         (!ReferenceEquals(Reissue.SemanticOffer, ReissueOffer) ||
                          Reissue.TransportSessionNonce != ReissueNonce ||
                          Reissue.Sequence != ReissueSequence)) ||
                        !ReferenceEquals(owner.partialBaselineRecovery, PartialRecovery))
                        return false;

                    for (int index = 0; index < Offers.Length; index++)
                    {
                        PendingCampaignOfferEvidence evidence = Offers[index];
                        PendingCampaignOffer current = owner.pendingCampaignOffers[index];
                        if (!ReferenceEquals(evidence.Offer, current) ||
                            current.TransportSessionNonce != evidence.TransportSessionNonce ||
                            current.BaseCampaignRevision != evidence.BaseCampaignRevision ||
                            current.Sequence != evidence.Sequence ||
                            !string.Equals(
                                current.CampaignFingerprint,
                                evidence.CampaignFingerprint,
                                StringComparison.Ordinal) ||
                            !ReferenceEquals(current.Projection, evidence.Projection) ||
                            !PlayerCampaignBaselineCodec.SameProjection(
                                evidence.ProjectionValues,
                                CopyCampaignValues(current.Projection)))
                            return false;
                    }

                    if (PartialRecovery != null &&
                        (!ReferenceEquals(PartialRecovery.Offer, RecoveryOffer) ||
                         !ReferenceEquals(PartialRecovery.Lifetime, RecoveryLifetime) ||
                         !PlayerCampaignBaselineCodec.SameProjection(
                             RecoveryProjection, PartialRecovery.PartialProjection)))
                        return false;
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }

            internal bool IsLiveProjectionCurrent(
                PlayerParitySync owner,
                ReceiverBaselinePin pin)
            {
                try
                {
                    return pin?.Lifetime != null &&
                        ReferenceEquals(pin.Lifetime.LocalParameters,
                            pin.Lifetime.LocalData.GetParams()) &&
                        PlayerCampaignBaselineCodec.SameProjection(
                            LiveProjection,
                            ProjectCampaignParameterValues(
                                pin.Lifetime.LocalParameters,
                                includeRegisteredDefaults: true));
                }
                catch (Exception)
                {
                    return false;
                }
            }

            private static bool SameOptionalProjection(
                StateOwnershipValue[] expected,
                StateOwnershipValue[] actual) =>
                expected == null ? actual == null :
                    actual != null && PlayerCampaignBaselineCodec.SameProjection(
                        expected, actual);
        }

        private CampaignApplyPreflight CaptureCampaignApplyPreflight(
            ReceiverBaselinePin pin)
        {
            if (pin?.Lifetime == null)
                throw new InvalidOperationException("Campaign apply roots are unavailable");

            var preflight = new CampaignApplyPreflight
            {
                InstalledBaseline = installedCampaignBaseline,
                InstalledProjection = installedCampaignBaseline == null
                    ? null : CopyCampaignValues(installedCampaignBaseline),
                BootstrapBaseline = clientBootstrapCampaignBaseline,
                BootstrapProjection = clientBootstrapCampaignBaseline == null
                    ? null : CopyCampaignValues(clientBootstrapCampaignBaseline),
                LiveProjection = ProjectCampaignParameterValues(
                    pin.Lifetime.LocalParameters, includeRegisteredDefaults: true),
                Offers = new PendingCampaignOfferEvidence[pendingCampaignOffers.Count],
                Reissue = pendingCampaignOfferReissue,
                ReissueOffer = pendingCampaignOfferReissue?.SemanticOffer,
                ReissueNonce = pendingCampaignOfferReissue?.TransportSessionNonce ?? 0UL,
                ReissueSequence = pendingCampaignOfferReissue?.Sequence ?? 0UL,
                PartialRecovery = partialBaselineRecovery,
                RecoveryOffer = partialBaselineRecovery?.Offer,
                RecoveryLifetime = partialBaselineRecovery?.Lifetime,
                RecoveryProjection = partialBaselineRecovery?.PartialProjection == null
                    ? null : (StateOwnershipValue[])partialBaselineRecovery.PartialProjection.Clone()
            };

            for (int index = 0; index < pendingCampaignOffers.Count; index++)
            {
                PendingCampaignOffer offer = pendingCampaignOffers[index];
                preflight.Offers[index] = new PendingCampaignOfferEvidence
                {
                    Offer = offer,
                    TransportSessionNonce = offer.TransportSessionNonce,
                    BaseCampaignRevision = offer.BaseCampaignRevision,
                    Sequence = offer.Sequence,
                    CampaignFingerprint = offer.CampaignFingerprint,
                    Projection = offer.Projection,
                    ProjectionValues = CopyCampaignValues(offer.Projection)
                };
            }

            return preflight;
        }

        /// <summary>
        /// Historical receipt lifetime for this exact receiver and native
        /// session. Campaign values are intentionally not part of the token:
        /// later ordinary gameplay does not undo a completed baseline receipt.
        /// </summary>
        internal object ReceiverBaselineLifetimeToken
        {
            get
            {
                ReceiverBaselineLifetime lifetime = receiverBaselineLifetime;
                if (lifetime != null && !lifetime.IsCurrent(this))
                {
                    receiverBaselineLifetime = null;
                    installedBodyCapacityCustody = null;
                    return null;
                }
                return lifetime;
            }
        }

        /// <summary>
        /// Callback-free terminal proof for historical receipt publication.
        /// This checks the exact captured lifecycle and native parameter bag
        /// after all active readiness queries have completed.
        /// </summary>
        internal bool IsReceiverBaselineLifetimePassivelyCurrent(object token)
        {
            var lifetime = token as ReceiverBaselineLifetime;
            return lifetime != null && ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this) &&
                ReferenceEquals(receiverBaselineLifetime, lifetime);
        }

        internal bool TryCaptureReceiverBaseline(
            Func<bool> isStillReady,
            out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || capturingReceiverBaseline ||
                !isSyncEnabled || !IsStateReceiverReady || !MainGame.game_started ||
                SyncBehaviour.GlobalRemoteApplyActive ||
                !PlayerCampaignBaselineCodec.EnsurePayloadCoverage())
                return false;

            // Targeted and ordinary snapshots share one non-wrapping sequence
            // domain. Observe a changed local nonce before reserving from it.
            EnsureLocalTransportSession();
            capturingReceiverBaseline = true;
            try
            {
                ulong sequenceBeforeCapture = nextSequence;
                if (!TryCaptureReceiverBaselinePin(
                        ActorOperationSessionRole.Host, 0UL, 0UL,
                        out ReceiverBaselinePin pin) ||
                    !IsHostBaselinePin(pin, isStillReady))
                    return false;

                GameRes source = pin.Lifetime.LocalParameters;
                StateOwnershipValue[] values = ProjectCampaignParameterValues(
                    source, includeRegisteredDefaults: true);
                string fingerprint = BuildCampaignValueFingerprint(values);
                float campaignBodyCapacity;
                MixedCharacterLiveCustody bodyCapacityCustody = null;
                if (TryCaptureCurrentMixedCustody(
                        out LivePersonalMutationAuthority bodyAuthority,
                        out MixedCharacterLiveCustody bodyCustody) &&
                    ReferenceEquals(bodyAuthority.Parameters, source) &&
                    ReferenceEquals(bodyAuthority.Player, pin.Lifetime.LocalActor) &&
                    ReferenceEquals(bodyAuthority.Data, pin.Lifetime.LocalData) &&
                    PlayerCampaignBaselineCodec.IsValidBodyCapacity(
                        bodyCustody.BodyCapacity?.Value ?? float.NaN))
                {
                    campaignBodyCapacity = bodyCustody.BodyCapacity.Value;
                    bodyCapacityCustody = bodyCustody;
                }
                else if (!TryReadFreshHostBodyCapacity(pin, source, out campaignBodyCapacity))
                {
                    return false;
                }
                fingerprint = IncludeCampaignBodyCapacity(
                    fingerprint, campaignBodyCapacity);
                // Targeted capture must bind current source values to the
                // matching campaign revision while leaving ordinary send
                // fingerprints, dirty flags and response tickets untouched.
                RefreshHostCampaignRevision(fingerprint);
                if (campaignRevision == 0UL || nextSequence != sequenceBeforeCapture ||
                    !IsHostBaselinePin(pin, isStillReady))
                    return false;

                if (!TryGetNextParitySequence(sequenceBeforeCapture, out ulong sequence) ||
                    !PlayerCampaignBaselineCodec.TryCreate(
                        pin.Lifetime.Session.LocalActorSteamId,
                        pin.Lifetime.LocalTransportNonce,
                        sequence,
                        campaignRevision,
                        campaignBodyCapacity,
                        values,
                        out PlayerCampaignBaselineSnapshot snapshot) ||
                    !PlayerCampaignBaselineCodec.TryEncode(snapshot, out byte[] frozen) ||
                    frozen == null || frozen.Length > PlayerCampaignBaselineCodec.MaxPayloadBytes)
                    return false;

                StateOwnershipValue[] currentValues = ProjectCampaignParameterValues(
                    pin.Lifetime.LocalParameters, includeRegisteredDefaults: true);
                ReceiverBaselineLifetime lifetime = CreateReceiverBaselineLifetime(pin.Lifetime);
                if (!PlayerCampaignBaselineCodec.SameProjection(values, currentValues) ||
                    !(bodyCapacityCustody != null
                        ? bodyCapacityCustody.IsStillCurrentPassive(allowWorldRootTransition: false) &&
                          MixedCharacterStatComposition.SameFloatBits(
                              bodyCapacityCustody.BodyCapacity.Value, campaignBodyCapacity)
                        : TryReadFreshHostBodyCapacity(pin, source, out float recheckedBodyCapacity) &&
                          MixedCharacterStatComposition.SameFloatBits(
                              recheckedBodyCapacity, campaignBodyCapacity)) ||
                    !IsHostBaselinePin(pin, isStillReady) ||
                    nextSequence != sequenceBeforeCapture ||
                    campaignRevision != snapshot.CampaignRevision ||
                    !lifetime.IsCurrent(this) ||
                    !TryReserveParitySequence(sequenceBeforeCapture, sequence))
                    return false;

                receiverBaselineLifetime = lifetime;
                payload = frozen;
                return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParitySync] Campaign receiver baseline capture deferred: " + ex.Message);
                return false;
            }
            finally
            {
                capturingReceiverBaseline = false;
            }
        }

        internal bool IsReceiverBaselineOfferCurrent(StateBaselineMessage offer)
        {
            if (offer == null || offer.SnapshotKind != StateBaselineKind.ParitySnapshot ||
                !offer.IsSnapshot || !offer.EnsureEnvelopeCoverage() ||
                receiverBaselineLifetime == null ||
                !PlayerCampaignBaselineCodec.TryDecode(
                    offer.CopyPayload(), out PlayerCampaignBaselineSnapshot snapshot) ||
                snapshot.Sequence != offer.Sequence)
                return false;

            try
            {
                if (!TryCaptureReceiverBaselinePin(
                        ActorOperationSessionRole.Host, 0UL, 0UL,
                        out ReceiverBaselinePin pin) ||
                    !pin.Lifetime.IsCurrent(this) ||
                    !receiverBaselineLifetime.SameRoots(pin.Lifetime) ||
                    !offer.Request.MatchesSession(pin.Lifetime.Session) ||
                    offer.Request.ActorSteamId == pin.Lifetime.Session.LocalActorSteamId ||
                    snapshot.OriginSteamId != pin.Lifetime.Session.LocalActorSteamId ||
                    snapshot.TransportSessionNonce != pin.Lifetime.LocalTransportNonce)
                    return false;

                // This is a historical offer lifetime check. Campaign values
                // may legitimately change after capture; they do not revoke an
                // already published offer or its eventual receipt.
                return receiverBaselineLifetime.IsCurrent(this);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Passive exact-offer check for the terminal reliable queue guard.
        /// It does not recapture lobby ownership or compare live campaign values.
        /// </summary>
        internal bool IsReceiverBaselineOfferPassivelyCurrent(
            StateBaselineMessage offer, object lifetimeToken)
        {
            var lifetime = lifetimeToken as ReceiverBaselineLifetime;
            if (lifetime == null || !ReferenceEquals(receiverBaselineLifetime, lifetime) ||
                !lifetime.IsPassiveCurrent(this) || offer == null ||
                !offer.IsSnapshot || offer.SnapshotKind != StateBaselineKind.ParitySnapshot ||
                !offer.EnsureEnvelopeCoverage() ||
                !PlayerCampaignBaselineCodec.TryDecode(
                    offer.CopyPayload(), out PlayerCampaignBaselineSnapshot snapshot))
                return false;

            ActorOperationSessionBinding session = lifetime.Session;
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId == session.HostSteamId &&
                offer.Request.MatchesSession(session) &&
                offer.Request.ActorSteamId != session.LocalActorSteamId &&
                snapshot.OriginSteamId == session.HostSteamId &&
                snapshot.TransportSessionNonce == lifetime.LocalTransportNonce &&
                snapshot.Sequence == offer.Sequence &&
                ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this);
        }

        /// <summary>
        /// Terminal proof for a client's applied receipt. This checks the
        /// immutable incoming offer against the exact receiver lifetime that
        /// installed it, without active lobby or native queries.
        /// </summary>
        internal bool IsReceiverBaselineAppliedOfferPassivelyCurrent(
            StateBaselineMessage offer, object lifetimeToken)
        {
            var lifetime = lifetimeToken as ReceiverBaselineLifetime;
            if (lifetime == null || !ReferenceEquals(receiverBaselineLifetime, lifetime) ||
                !lifetime.IsPassiveCurrent(this) || offer == null ||
                !offer.IsSnapshot || offer.SnapshotKind != StateBaselineKind.ParitySnapshot ||
                !offer.EnsureEnvelopeCoverage() ||
                !PlayerCampaignBaselineCodec.TryDecode(
                    offer.CopyPayload(), out PlayerCampaignBaselineSnapshot snapshot))
                return false;

            ActorOperationSessionBinding session = lifetime.Session;
            return session != null && session.Role == ActorOperationSessionRole.Client &&
                session.LocalActorSteamId == offer.Request.ActorSteamId &&
                offer.Request.MatchesSession(session) &&
                snapshot.OriginSteamId == session.HostSteamId &&
                snapshot.TransportSessionNonce == lifetime.RemoteHostTransportNonce &&
                snapshot.Sequence == offer.Sequence &&
                installedBodyCapacityCustody != null &&
                installedBodyCapacityCustody.IsStillCurrentPassive(
                    allowWorldRootTransition: false) &&
                MixedCharacterStatComposition.SameFloatBits(
                    installedCampaignBodyCapacity, snapshot.CampaignBodyCapacity) &&
                MixedCharacterStatComposition.SameFloatBits(
                    installedBodyCapacityCustody.BodyCapacity.Value,
                    snapshot.CampaignBodyCapacity) &&
                ReferenceEquals(receiverBaselineLifetime, lifetime) &&
                lifetime.IsPassiveCurrent(this);
        }

        internal PlayerCampaignBaselineApplyResult TryApplyReceiverBaseline(
            CSteamID sender,
            StateBaselineMessage message,
            Func<bool> isStillReady)
        {
            if (sender == CSteamID.Nil || message == null || isStillReady == null ||
                !message.IsSnapshot || message.SnapshotKind != StateBaselineKind.ParitySnapshot ||
                !message.EnsureEnvelopeCoverage() ||
                !PlayerCampaignBaselineCodec.TryDecode(
                    message.CopyPayload(), out PlayerCampaignBaselineSnapshot snapshot) ||
                snapshot.Sequence != message.Sequence)
                return PlayerCampaignBaselineApplyResult.Deferred;

            if (!TryCaptureReceiverBaselinePin(
                    ActorOperationSessionRole.Client,
                    sender.m_SteamID,
                    snapshot.TransportSessionNonce,
                    out ReceiverBaselinePin pin) ||
                !IsClientBaselineIdentity(pin, message, sender))
                return PlayerCampaignBaselineApplyResult.Deferred;

            if (!TryCaptureCurrentMixedCustody(
                    out LivePersonalMutationAuthority bodyAuthority,
                    out MixedCharacterLiveCustody bodyCustody) ||
                !ReferenceEquals(bodyAuthority.Player, pin.Lifetime.LocalActor) ||
                !ReferenceEquals(bodyAuthority.Data, pin.Lifetime.LocalData) ||
                !ReferenceEquals(bodyAuthority.Parameters, pin.Lifetime.LocalParameters) ||
                !PlayerCampaignBaselineCodec.IsValidBodyCapacity(
                    snapshot.CampaignBodyCapacity))
                return PlayerCampaignBaselineApplyResult.Deferred;

            // Bind this install to the accepted session, the enrollment's live
            // head, the authenticated host and the exact local target before any
            // callback-capable read or native setter. A typed session that cannot
            // authenticate defers the baseline unchanged; an untyped session keeps
            // the original route. The binding is composed into the continuing
            // checks below, so every recheck the apply already makes includes it.
            if (MixedStatOperationBindings.TryCapture(
                    MixedStatOperationKind.CampaignBodyProjection, snapshot.Sequence,
                    bodyAuthority.Handle?.SteamId ?? 0UL, bodyAuthority.Parameters,
                    bodyAuthority.IsStillCurrentPassive,
                    pin.Lifetime.Session.HostSteamId, null, pin.Lifetime.Session,
                    out MixedStatOperationBinding bodyBinding,
                    out string bindingError) == MixedStatBindingStatus.Refused)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParitySync] Campaign receiver baseline deferred: " +
                    bindingError);
                return PlayerCampaignBaselineApplyResult.Deferred;
            }

            ObserveReceiverBaselineHostIncarnation(snapshot, pin);
            StateOwnershipValue[] sourceValues = snapshot.CopyValues();
            CampaignApplyPreflight preflight;
            try
            {
                preflight = CaptureCampaignApplyPreflight(pin);
            }
            catch (Exception)
            {
                return PlayerCampaignBaselineApplyResult.Deferred;
            }

            // Freeze campaign contents and journal identity before invoking the
            // readiness callback. Revalidate immediately afterward so callback
            // reentry cannot be overwritten by the first native setter.
            if (!IsClientBaselinePin(pin, message, sender, isStillReady) ||
                !preflight.IsIntentCurrent(this) ||
                !preflight.IsLiveProjectionCurrent(this, pin))
                return PlayerCampaignBaselineApplyResult.Deferred;

            StateOwnershipValue[] currentValues = preflight.LiveProjection;

            GameRes previousBaseline = preflight.InstalledBaseline ??
                preflight.BootstrapBaseline;
            GameRes latestOffer = GetLatestPendingCampaignOfferProjection();
            bool recoveringPartial = preflight.PartialRecovery != null &&
                pendingCampaignOffers.Count == 0 &&
                preflight.PartialRecovery.Offer.MatchesOffer(message) &&
                preflight.PartialRecovery.Lifetime.SameRoots(pin.Lifetime) &&
                PlayerCampaignBaselineCodec.SameProjection(
                    preflight.PartialRecovery.PartialProjection, currentValues);
            bool hasPending;
            try
            {
                hasPending = PlayerCampaignBaselineApply.HasUnresolvedCampaignMutations(
                    ToCanonicalValues(snapshot),
                    previousBaseline == null ? null : CopyCampaignValues(previousBaseline),
                    currentValues,
                    latestOffer == null ? null : CopyCampaignValues(latestOffer),
                    pendingCampaignOffers.Count);
                if (recoveringPartial)
                    hasPending = false;
                else if (preflight.PartialRecovery != null)
                    // A matching native projection does not retroactively
                    // prove a partial install from a retired offer lifetime.
                    // Only the exact immutable offer, roots and recorded
                    // adapter-written prefix may recover that install.
                    hasPending = true;
            }
            catch (Exception)
            {
                return PlayerCampaignBaselineApplyResult.Deferred;
            }

            object reservation = new object();
            if (receiverBaselineApplyReservation != null)
                return PlayerCampaignBaselineApplyResult.Deferred;
            receiverBaselineApplyReservation = reservation;
            try
            {
                bool installAttempted = false;
                Func<bool> passivelyCurrent = () => ReferenceEquals(
                        receiverBaselineApplyReservation, reservation) &&
                    pin.Lifetime.IsPassiveCurrent(this) &&
                    preflight.IsIntentCurrent(this) &&
                    bodyBinding.IsPassiveCurrent();
                Func<bool> current = () =>
                {
                    if (!passivelyCurrent() ||
                        !IsReadyCallbackCurrent(isStillReady, message) ||
                        !bodyBinding.TryRecheckActive(out _) ||
                        !passivelyCurrent())
                        return false;
                    return installAttempted ||
                        preflight.IsLiveProjectionCurrent(this, pin);
                };

                // Prepare native-shaped and receipt data before the first live
                // setter. Publication below only assigns private fields.
                GameRes preparedBaseline = BuildCampaignBaselineGameRes(sourceValues);
                ReceiverBaselineLifetime preparedLifetime =
                    CreateReceiverBaselineLifetime(pin.Lifetime);
                StateOwnershipValue[] exactPartialProjection = null;
                MixedCharacterLiveCustody installedBodyCustody = bodyCustody;
                bool newHostIncarnation = peerIncarnationAwaitingSnapshot.Contains(
                    snapshot.OriginSteamId);

                PlayerCampaignBaselineApplyResult result =
                    PlayerCampaignBaselineApply.TryApply(
                        snapshot,
                        message.Sequence,
                        pin.Lifetime.Session.LocalActorSteamId,
                        pin.Lifetime.Session.HostSteamId,
                        sender.m_SteamID,
                        currentClientSessionBound: pin.Lifetime.Session.Role == ActorOperationSessionRole.Client &&
                            pin.Lifetime.Transport.IsStateReceiverSessionBound(pin.Lifetime.Session),
                        exactReadyRequest: message.Request.MatchesSession(pin.Lifetime.Session) &&
                            message.Request.ActorSteamId == pin.Lifetime.Session.LocalActorSteamId,
                        currentTransportNonceMatches: snapshot.TransportSessionNonce ==
                            pin.Lifetime.RemoteHostTransportNonce &&
                            pin.Lifetime.Reliable.IsCurrentRemoteNonce(
                                sender, snapshot.TransportSessionNonce),
                        latestAcceptedHostSequence: newHostIncarnation
                            ? 0UL : GetLatestSequence(snapshot.OriginSteamId),
                        installedCampaignRevision: newHostIncarnation
                            ? 0UL : installedCampaignRevision,
                        hasUnresolvedCampaignMutations: hasPending,
                        isStillCurrent: current,
                        isPassivelyCurrent: passivelyCurrent,
                        install: () =>
                        {
                            installAttempted = true;
                            return InstallFullCampaignProjection(
                                pin.Lifetime, sourceValues, bodyAuthority, bodyCustody,
                                snapshot.CampaignBodyCapacity, bodyBinding,
                                out installedBodyCustody,
                                out exactPartialProjection);
                        },
                        readback: () =>
                        {
                            if (installedBodyCustody == null ||
                                !installedBodyCustody.IsStillCurrentPassive(
                                    allowWorldRootTransition: false) ||
                                !MixedCharacterStatComposition.SameFloatBits(
                                    installedBodyCustody.BodyCapacity.Value,
                                    snapshot.CampaignBodyCapacity))
                                return null;
                            return ProjectCampaignParameterValues(
                                pin.Lifetime.LocalParameters,
                                includeRegisteredDefaults: true);
                        },
                        publishReceipt: () =>
                        {
                            if (!passivelyCurrent())
                                return PlayerCampaignBaselineApplyResult.Deferred;
                            bool awaitingIncarnationCheckpoint =
                                peerIncarnationAwaitingSnapshot.Contains(
                                    snapshot.OriginSteamId);
                            if ((!awaitingIncarnationCheckpoint &&
                                 snapshot.Sequence <= GetLatestSequence(snapshot.OriginSteamId)) ||
                                (!awaitingIncarnationCheckpoint &&
                                 snapshot.CampaignRevision < installedCampaignRevision))
                                return PlayerCampaignBaselineApplyResult.Stale;
                            PublishAppliedReceiverBaseline(
                                preparedLifetime, preparedBaseline, snapshot,
                                installedBodyCustody);
                            partialBaselineRecovery = null;
                            return PlayerCampaignBaselineApplyResult.Applied;
                        });

                if (result != PlayerCampaignBaselineApplyResult.Applied &&
                    installAttempted && exactPartialProjection != null &&
                    passivelyCurrent())
                {
                    StateOwnershipValue[] afterFailure = ProjectCampaignParameterValues(
                        pin.Lifetime.LocalParameters, includeRegisteredDefaults: true);
                    if (PlayerCampaignBaselineCodec.SameProjection(
                            exactPartialProjection, afterFailure))
                    {
                        // Keep adapter-authored writes in place. A retry may
                        // resume only from this exact known prefix under the
                        // same offer and roots; rolling back through native
                        // setters could overwrite a genuine callback mutation.
                        partialBaselineRecovery = new ReceiverBaselinePartialRecovery
                        {
                            Offer = message,
                            Lifetime = pin.Lifetime,
                            PartialProjection = afterFailure
                        };
                    }
                    else
                    {
                        // The live projection no longer matches this exact
                        // adapter write prefix; preserve it for ordinary
                        // gameplay reconciliation rather than rolling it back.
                        partialBaselineRecovery = null;
                    }
                }

                if (result == PlayerCampaignBaselineApplyResult.Applied)
                    TryRefreshCampaignPresentation(refreshRelationships: true);
                return result;
            }
            finally
            {
                if (ReferenceEquals(receiverBaselineApplyReservation, reservation))
                    receiverBaselineApplyReservation = null;
            }
        }

        private bool TryCaptureReceiverBaselinePin(
            ActorOperationSessionRole requiredRole,
            ulong expectedSenderSteamId,
            ulong expectedRemoteNonce,
            out ReceiverBaselinePin pin)
        {
            pin = null;
            if (!isSyncEnabled || !isActiveAndEnabled || !IsStateReceiverReady ||
                !MainGame.game_started || !CanUsePlayerState())
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled || transport == null ||
                lobby == null || !lobby.IsInLobby || lobby.CurrentLobbyID == CSteamID.Nil ||
                !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                session.Role != requiredRole || online.IsHost != (requiredRole == ActorOperationSessionRole.Host) ||
                session.LocalActorSteamId != GetLocalSteamId() ||
                session.LobbyId != lobby.CurrentLobbyID.m_SteamID ||
                session.HostSteamId == 0UL || session.Epoch == 0UL ||
                (requiredRole == ActorOperationSessionRole.Host &&
                 (session.LocalActorSteamId != session.HostSteamId ||
                  lobby.GetLobbyOwner().m_SteamID != session.HostSteamId)) ||
                (requiredRole == ActorOperationSessionRole.Client &&
                 (expectedSenderSteamId == 0UL || expectedSenderSteamId != session.HostSteamId ||
                  lobby.GetLobbyOwner().m_SteamID != session.HostSteamId)))
                return false;

            ReliableTransport reliable = transport.Reliable;
            if (reliable == null || reliable.LocalNonce == 0UL ||
                (requiredRole == ActorOperationSessionRole.Client &&
                 (expectedRemoteNonce == 0UL ||
                  !reliable.IsCurrentRemoteNonce(
                      new CSteamID(session.HostSteamId), expectedRemoteNonce))))
                return false;

            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject actor = game?.player;
            Item data = actor?.data;
            GameRes parameters = data?.GetParams();
            if (game == null || save == null || game.world_root == null || actor == null ||
                data == null || parameters == null ||
                !CampaignSaveFieldBoundary.EnsureCoverage(save) ||
                !NativeItemStateBoundary.EnsureCoverage(
                    ItemOwnershipContext.SteamIdCharacterState,
                    data.GetType(), parameters.GetType(), out _) ||
                !StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, parameters.GetType()) ||
                !PlayerCampaignBaselineCodec.EnsurePayloadCoverage())
                return false;

            var lifetime = new ReceiverBaselineLifetime
            {
                Sync = this,
                Lifecycle = parityBaselineLifecycleIncarnation,
                SubscriptionCycle = receiverSubscriptionCycle,
                Transport = transport,
                Lobby = lobby,
                Reliable = reliable,
                Session = session,
                Online = online,
                Game = game,
                Save = save,
                WorldRoot = game.world_root,
                LocalActor = actor,
                LocalData = data,
                LocalParameters = parameters,
                LocalTransportNonce = reliable.LocalNonce,
                RemoteHostTransportNonce = requiredRole == ActorOperationSessionRole.Client
                    ? expectedRemoteNonce : 0UL,
                RemoteHostPeerLifetime = requiredRole == ActorOperationSessionRole.Client
                    ? reliable.CaptureRemoteNonceLifetime(
                        new CSteamID(session.HostSteamId), expectedRemoteNonce)
                    : null,
                CharacterSessionGeneration = SteamIdCharacterResolver.SessionGeneration
            };
            if (requiredRole == ActorOperationSessionRole.Client &&
                lifetime.RemoteHostPeerLifetime == null)
                return false;
            if (!lifetime.IsCurrent(this))
                return false;

            pin = new ReceiverBaselinePin { Lifetime = lifetime };
            return true;
        }

        private bool IsHostBaselinePin(
            ReceiverBaselinePin pin,
            Func<bool> isStillReady)
        {
            return pin?.Lifetime != null &&
                pin.Lifetime.Session.Role == ActorOperationSessionRole.Host &&
                pin.Lifetime.Session.LocalActorSteamId == pin.Lifetime.Session.HostSteamId &&
                pin.Lifetime.IsCurrent(this) && IsReadyCallbackCurrent(isStillReady, null) &&
                pin.Lifetime.IsCurrent(this);
        }

        private bool IsClientBaselinePin(
            ReceiverBaselinePin pin,
            StateBaselineMessage message,
            CSteamID sender,
            Func<bool> isStillReady)
        {
            return IsClientBaselineIdentity(pin, message, sender) &&
                IsReadyCallbackCurrent(isStillReady, message) &&
                pin.Lifetime.IsCurrent(this);
        }

        private bool IsClientBaselineIdentity(
            ReceiverBaselinePin pin,
            StateBaselineMessage message,
            CSteamID sender)
        {
            return pin?.Lifetime != null && message != null &&
                pin.Lifetime.Session.Role == ActorOperationSessionRole.Client &&
                sender.m_SteamID == pin.Lifetime.Session.HostSteamId &&
                message.Request.MatchesSession(pin.Lifetime.Session) &&
                message.Request.ActorSteamId == pin.Lifetime.Session.LocalActorSteamId &&
                pin.Lifetime.RemoteHostTransportNonce != 0UL &&
                pin.Lifetime.IsCurrent(this);
        }

        private bool IsReadyCallbackCurrent(
            Func<bool> isStillReady,
            StateBaselineMessage message)
        {
            if (isStillReady == null)
                return false;
            try
            {
                return isStillReady() &&
                    (message == null ||
                     (message.EnsureEnvelopeCoverage() &&
                      message.Request.MatchesSession(GetCurrentStateReceiverSession()) &&
                      message.Request.ActorSteamId == GetLocalSteamId()));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private ActorOperationSessionBinding GetCurrentStateReceiverSession()
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            return transport != null && transport.TryGetStateReceiverSession(
                    out ActorOperationSessionBinding session)
                    ? session : null;
        }

        private ReceiverBaselineLifetime CreateReceiverBaselineLifetime(
            ReceiverBaselineLifetime candidate)
        {
            ReceiverBaselineLifetime previous = receiverBaselineLifetime;
            return previous != null && previous.IsCurrent(this) && previous.SameRoots(candidate)
                ? previous : candidate;
        }

        private bool InstallFullCampaignProjection(
            ReceiverBaselineLifetime lifetime,
            StateOwnershipValue[] values,
            LivePersonalMutationAuthority bodyAuthority,
            MixedCharacterLiveCustody bodyCustody,
            float campaignBodyCapacity,
            MixedStatOperationBinding bodyBinding,
            out MixedCharacterLiveCustody installedBodyCustody,
            out StateOwnershipValue[] exactPartialProjection)
        {
            installedBodyCustody = null;
            exactPartialProjection = null;
            if (lifetime == null || values == null ||
                bodyAuthority == null || bodyCustody == null || bodyBinding == null ||
                !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(values) ||
                !PlayerCampaignBaselineCodec.IsValidBodyCapacity(campaignBodyCapacity) ||
                !ReferenceEquals(lifetime.LocalActor, bodyAuthority.Player) ||
                !ReferenceEquals(lifetime.LocalData, bodyAuthority.Data) ||
                !ReferenceEquals(lifetime.LocalParameters, bodyAuthority.Parameters) ||
                !lifetime.IsPassiveCurrent(this))
                return false;

            var desired = new Dictionary<string, float>(StringComparer.Ordinal);
            for (int index = 0; index < values.Length; index++)
                desired.Add(values[index].Key, values[index].Value);

            // Prepare the exact post-setter projections on a detached copy.
            // Rollback/retry is allowed only if live state matches a known
            // adapter-produced prefix, so setter callbacks that make their own
            // campaign changes remain visible to ordinary reconciliation.
            var writes = new List<KeyValuePair<string, float>>();
            List<string> localKeys = new List<string>(lifetime.LocalParameters.Types);
            for (int index = 0; index < localKeys.Count; index++)
            {
                string localKey = localKeys[index];
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(localKey);
                if (StateOwnershipPolicy.ClassifyPlayerGameResParameter(canonical).Ownership ==
                    StateOwnershipKind.Campaign)
                    writes.Add(new KeyValuePair<string, float>(
                        localKey, desired.TryGetValue(canonical, out float value) ? value : 0f));
            }
            for (int index = 0; index < values.Length; index++)
                writes.Add(new KeyValuePair<string, float>(values[index].Key, values[index].Value));

            StateOwnershipValue[] rawValues = CaptureRawParameterValues(
                lifetime.LocalParameters);
            var rawByKey = new Dictionary<string, float>(StringComparer.Ordinal);
            for (int index = 0; index < rawValues.Length; index++)
                rawByKey.Add(rawValues[index].Key, rawValues[index].Value);
            StateOwnershipValue[] expectedBefore = StateOwnershipPolicy
                .ProjectPlayerGameResCampaignValues(
                    rawValues, includeRegisteredDefaults: true, MaxCampaignParamCount);

            synchronizedCampaignApplyDepth++;
            try
            {
                for (int index = 0; index < writes.Count; index++)
                {
                    if (!lifetime.IsPassiveCurrent(this) ||
                        !bodyBinding.IsPassiveCurrent())
                    {
                        exactPartialProjection = expectedBefore;
                        return false;
                    }

                    rawByKey[writes[index].Key] = writes[index].Value;
                    StateOwnershipValue[] expectedAfter = StateOwnershipPolicy
                        .ProjectPlayerGameResCampaignValues(
                            ToOwnershipValues(rawByKey),
                            includeRegisteredDefaults: true,
                            MaxCampaignParamCount);
                    try
                    {
                        lifetime.LocalParameters.Set(writes[index].Key, writes[index].Value);
                    }
                    catch (Exception)
                    {
                        try
                        {
                            StateOwnershipValue[] actual = ProjectCampaignParameterValues(
                                lifetime.LocalParameters, includeRegisteredDefaults: true);
                            if (PlayerCampaignBaselineCodec.SameProjection(
                                    expectedAfter, actual))
                                exactPartialProjection = actual;
                            else if (PlayerCampaignBaselineCodec.SameProjection(
                                         expectedBefore, actual))
                                exactPartialProjection = actual;
                        }
                        catch (Exception) { }
                        return false;
                    }

                    StateOwnershipValue[] current = ProjectCampaignParameterValues(
                        lifetime.LocalParameters, includeRegisteredDefaults: true);
                    if (!PlayerCampaignBaselineCodec.SameProjection(expectedAfter, current))
                        return false;
                    expectedBefore = expectedAfter;
                }

                exactPartialProjection = expectedBefore;
                if (!lifetime.IsPassiveCurrent(this) ||
                    !bodyAuthority.ValidateActive() ||
                    !bodyCustody.IsStillCurrentPassive(
                        allowWorldRootTransition: false))
                    return false;

                Func<bool> projectionPin = () =>
                    lifetime.IsPassiveCurrent(this) &&
                    bodyAuthority.IsStillCurrentPassive();
                if (!PersonalBuffState.TryInstallCampaignBodyCapacityProjection(
                        bodyAuthority, bodyCustody, campaignBodyCapacity,
                        projectionPin, bodyBinding, out installedBodyCustody,
                        out _, out _) || installedBodyCustody == null)
                    return false;
                return lifetime.IsPassiveCurrent(this) &&
                    bodyBinding.IsPassiveCurrent() &&
                    installedBodyCustody.IsStillCurrentPassive(
                        allowWorldRootTransition: false);
            }
            finally
            {
                synchronizedCampaignApplyDepth--;
            }
        }

        private void PublishAppliedReceiverBaseline(
            ReceiverBaselineLifetime lifetime,
            GameRes baseline,
            PlayerCampaignBaselineSnapshot snapshot,
            MixedCharacterLiveCustody bodyCustody)
        {
            lastReceivedSequenceByOrigin[snapshot.OriginSteamId] = snapshot.Sequence;
            lastReceivedTransportNonceByOrigin[snapshot.OriginSteamId] =
                snapshot.TransportSessionNonce;
            installedCampaignRevision = snapshot.CampaignRevision;
            installedCampaignBodyCapacity = snapshot.CampaignBodyCapacity;
            installedBodyCapacityCustody = bodyCustody;
            installedCampaignBaseline = baseline;
            clientBootstrapCampaignBaseline = null;
            receiverBaselineLifetime = lifetime;
            peerIncarnationAwaitingSnapshot.Remove(snapshot.OriginSteamId);
        }

        private static GameRes BuildCampaignBaselineGameRes(StateOwnershipValue[] values)
        {
            var baseline = new GameRes();
            for (int index = 0; index < values.Length; index++)
                baseline.Set(values[index].Key, values[index].Value);
            return baseline;
        }

        private void ObserveReceiverBaselineHostIncarnation(
            PlayerCampaignBaselineSnapshot snapshot,
            ReceiverBaselinePin pin)
        {
            if (snapshot == null || pin?.Lifetime == null ||
                pin.Lifetime.Session.Role != ActorOperationSessionRole.Client)
                return;

            ulong previousNonce;
            if (!lastReceivedTransportNonceByOrigin.TryGetValue(
                    snapshot.OriginSteamId, out previousNonce) ||
                previousNonce == snapshot.TransportSessionNonce)
            {
                lastReceivedTransportNonceByOrigin[snapshot.OriginSteamId] =
                    snapshot.TransportSessionNonce;
                return;
            }

            peerIncarnationAwaitingSnapshot.Add(snapshot.OriginSteamId);
            lastAppliedActionReceiptByOrigin.Remove(snapshot.OriginSteamId);
            lastRevisionRecoveryAttemptAtByOrigin.Remove(snapshot.OriginSteamId);
            pendingRevisionRecoveryPeerByOrigin.Remove(snapshot.OriginSteamId);
            revisionRecoveryBlockByOrigin.Remove(snapshot.OriginSteamId);
            // Preserve the old cursor, baseline and local mutation journal
            // until an exact new-incarnation checkpoint is reconciled.
            receiverBaselineLifetime = null;
            installedBodyCapacityCustody = null;
            partialBaselineRecovery = null;
            lastReceivedTransportNonceByOrigin[snapshot.OriginSteamId] =
                snapshot.TransportSessionNonce;
        }

        /// <summary>
        /// Shared ordinary-parity nonce bookkeeping. A newly authenticated
        /// peer nonce begins a sequence incarnation for either local role; the
        /// old cursor and campaign journal remain until a complete snapshot is
        /// accepted. This method is called only after ReliableTransport has
        /// authenticated the sender nonce.
        /// </summary>
        private void ObserveAuthenticatedParityTransportNonce(
            ulong originSteamId,
            ulong nonce,
            bool localIsHost)
        {
            if (originSteamId == 0UL || nonce == 0UL)
                return;

            if (lastReceivedTransportNonceByOrigin.TryGetValue(
                    originSteamId, out ulong previousNonce) &&
                previousNonce != nonce)
            {
                lastAppliedActionReceiptByOrigin.Remove(originSteamId);
                lastRevisionRecoveryAttemptAtByOrigin.Remove(originSteamId);
                pendingRevisionRecoveryPeerByOrigin.Remove(originSteamId);
                revisionRecoveryBlockByOrigin.Remove(originSteamId);
                peerIncarnationAwaitingSnapshot.Add(originSteamId);
                if (!localIsHost)
                {
                    // A new host transport incarnation revokes receiver-local
                    // receipts, while leaving any pending campaign offers for
                    // ordinary parity reconciliation intact.
                    receiverBaselineLifetime = null;
                    installedBodyCapacityCustody = null;
                    partialBaselineRecovery = null;
                }
            }

            lastReceivedTransportNonceByOrigin[originSteamId] = nonce;
        }

        private bool IsStaleParitySequence(ulong originSteamId, ulong sequence)
        {
            if (peerIncarnationAwaitingSnapshot.Contains(originSteamId))
                return false;
            return lastReceivedSequenceByOrigin.TryGetValue(
                    originSteamId, out ulong previousSequence) &&
                sequence <= previousSequence;
        }

        private bool TryAdmitOrdinaryParitySnapshot(
            ulong originSteamId,
            ulong sequence,
            Func<bool> authenticatedTransportAndRevisionCurrent)
        {
            if (originSteamId == 0UL || sequence == 0UL ||
                authenticatedTransportAndRevisionCurrent == null)
                return false;
            try
            {
                return authenticatedTransportAndRevisionCurrent() &&
                    !IsStaleParitySequence(originSteamId, sequence);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool TryAdmitAuthenticatedOrdinaryParitySnapshot(
            PlayerParitySnapshot snapshot,
            CSteamID sender,
            OnlineCoopManager online,
            Func<bool> revisionIsCurrent)
        {
            if (snapshot == null || sender == CSteamID.Nil || online == null ||
                revisionIsCurrent == null || snapshot.OriginSteamId == 0UL ||
                snapshot.OriginSteamId == GetLocalSteamId() ||
                snapshot.OriginSteamId != sender.m_SteamID ||
                (online.IsHost && snapshot.CampaignAcknowledgements.Count != 0))
                return false;

            return TryAdmitOrdinaryParitySnapshot(
                snapshot.OriginSteamId,
                snapshot.Sequence,
                () => ValidateTransportSession(snapshot, sender, online) &&
                    revisionIsCurrent());
        }

        private bool ValidateTransportSession(
            PlayerParitySnapshot snapshot,
            CSteamID sender,
            OnlineCoopManager online)
        {
            ReliableTransport reliable = SteamP2PManager.Instance?.Reliable;
            if (snapshot == null || sender == CSteamID.Nil || online == null ||
                reliable == null || !reliable.IsCurrentRemoteNonce(
                    sender, snapshot.TransportSessionNonce))
                return false;

            ObserveAuthenticatedParityTransportNonce(
                snapshot.OriginSteamId,
                snapshot.TransportSessionNonce,
                online.IsHost);
            return true;
        }

        private bool ValidateCampaignRevision(
            PlayerParitySnapshot snapshot,
            CSteamID sender,
            OnlineCoopManager online)
        {
            if (snapshot == null || online == null)
                return false;
            if (online.IsHost)
            {
                try
                {
                    RefreshHostCampaignRevisionFromCurrentState();
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[PlayerParitySync] Could not validate host campaign baseline: " +
                        ex.Message);
                    return false;
                }

                if (snapshot.CampaignRevision != campaignRevision)
                {
                    CoopMod.Logger.LogDebug(
                        "[PlayerParitySync] Rejected client campaign revision " +
                        snapshot.CampaignRevision + "; host is at " + campaignRevision);
                    SendRevisionRecoveryCheckpoint(sender, snapshot);
                    return false;
                }

                pendingRevisionRecoveryPeerByOrigin.Remove(snapshot.OriginSteamId);
                revisionRecoveryBlockByOrigin.Remove(snapshot.OriginSteamId);
                return true;
            }

            if (snapshot.CampaignRevision < installedCampaignRevision &&
                !peerIncarnationAwaitingSnapshot.Contains(snapshot.OriginSteamId))
            {
                CoopMod.Logger.LogDebug(
                    "[PlayerParitySync] Ignored stale host campaign revision " +
                    snapshot.CampaignRevision + "; installed revision is " +
                    installedCampaignRevision);
                return false;
            }

            return true;
        }

        private void SendRevisionRecoveryCheckpoint(
            CSteamID peer,
            PlayerParitySnapshot rejectedSnapshot)
        {
            pendingRevisionRecoveryPeerByOrigin[
                rejectedSnapshot.OriginSteamId] = peer;
        }

        private List<CampaignSequenceAcknowledgement>
            CaptureCampaignAcknowledgements(bool isHost)
        {
            var acknowledgements = new List<CampaignSequenceAcknowledgement>();
            if (!isHost || lastReceivedSequenceByOrigin.Count == 0)
                return acknowledgements;

            var origins = new List<ulong>();
            foreach (KeyValuePair<ulong, ulong> entry in lastReceivedSequenceByOrigin)
            {
                if (entry.Key == 0UL || entry.Value == 0UL ||
                    peerIncarnationAwaitingSnapshot.Contains(entry.Key) ||
                    SteamP2PManager.Instance?.IsCurrentLobbyMember(
                        new CSteamID(entry.Key)) != true)
                    continue;
                origins.Add(entry.Key);
            }

            origins.Sort();
            for (int index = 0; index < origins.Count; index++)
            {
                ulong origin = origins[index];
                if (!lastReceivedTransportNonceByOrigin.TryGetValue(origin, out ulong nonce) ||
                    SteamP2PManager.Instance?.Reliable?.IsCurrentRemoteNonce(
                        new CSteamID(origin), nonce) != true)
                    continue;

                acknowledgements.Add(new CampaignSequenceAcknowledgement
                {
                    OriginSteamId = origin,
                    OriginTransportSessionNonce = nonce,
                    Sequence = lastReceivedSequenceByOrigin[origin]
                });
                if (acknowledgements.Count > MaxCampaignAcknowledgementCount)
                    throw new InvalidDataException(
                        "Too many active campaign acknowledgement origins");
            }

            return acknowledgements;
        }

        private bool PreparePendingCampaignSnapshotForSend(
            PlayerParitySnapshot snapshot)
        {
            if (snapshot?.CampaignProjection == null)
                return false;
            if (pendingCampaignOffers.Count < MaxPendingCampaignOffers)
                return true;

            PendingCampaignOffer latest = pendingCampaignOffers[
                pendingCampaignOffers.Count - 1];
            if (pendingCampaignOfferReissue != null &&
                pendingCampaignOfferReissue.TransportSessionNonce == localTransportSessionNonce &&
                ReferenceEquals(pendingCampaignOfferReissue.SemanticOffer, latest))
            {
                ApplyFrozenPendingCampaignProjection(snapshot, latest);
                return true;
            }

            if (latest.TransportSessionNonce == localTransportSessionNonce)
                return CanCoalesceWithLatestPendingCampaignOffer(snapshot);

            // The journal remains full and unchanged. Reissue its frozen latest
            // semantic projection in the new transport incarnation; after an
            // accepted send, a bounded alias ties this sequence to that exact
            // existing entry so only its authenticated ACK can retire the prefix.
            ApplyFrozenPendingCampaignProjection(snapshot, latest);
            return true;
        }

        private void ApplyFrozenPendingCampaignProjection(
            PlayerParitySnapshot snapshot,
            PendingCampaignOffer offer)
        {
            snapshot.CampaignProjection = CopyCanonicalCampaignBaseline(offer.Projection);
            snapshot.PlayerParamsJson = JsonUtility.ToJson(snapshot.CampaignProjection);
            snapshot.CampaignFingerprint = offer.CampaignFingerprint;
            BuildFingerprints(snapshot);
        }

        private void RecordPendingCampaignOffer(PlayerParitySnapshot snapshot)
        {
            if (snapshot?.CampaignProjection == null)
                return;

            if (pendingCampaignOffers.Count == 0)
            {
                GameRes baseline = installedCampaignBaseline ??
                    clientBootstrapCampaignBaseline;
                if (baseline == null)
                    return;

                GameRes pending = CapturePendingCampaignMutations(
                    baseline,
                    snapshot.CampaignProjection,
                    null);
                if (pending.Types == null || pending.Types.Count == 0)
                    return;
            }

            if (pendingCampaignOfferReissue != null &&
                pendingCampaignOfferReissue.TransportSessionNonce == localTransportSessionNonce &&
                ReferenceEquals(
                    pendingCampaignOfferReissue.SemanticOffer,
                    pendingCampaignOffers[pendingCampaignOffers.Count - 1]))
            {
                // Keep the first accepted reissue sequence cumulative, matching
                // ordinary coalescing, until its host ACK arrives.
                return;
            }

            if (CanCoalesceWithLatestPendingCampaignOffer(snapshot))
                return;

            if (pendingCampaignOffers.Count < MaxPendingCampaignOffers)
            {
                pendingCampaignOffers.Add(new PendingCampaignOffer
                {
                    TransportSessionNonce = localTransportSessionNonce,
                    BaseCampaignRevision = snapshot.CampaignRevision,
                    Sequence = snapshot.Sequence,
                    CampaignFingerprint = snapshot.CampaignFingerprint,
                    Projection = CopyCanonicalCampaignBaseline(snapshot.CampaignProjection)
                });
                return;
            }

            PendingCampaignOffer latest = pendingCampaignOffers[
                pendingCampaignOffers.Count - 1];
            if (latest.TransportSessionNonce != localTransportSessionNonce)
            {
                pendingCampaignOfferReissue = new PendingCampaignOfferReissue
                {
                    SemanticOffer = latest,
                    TransportSessionNonce = localTransportSessionNonce,
                    Sequence = snapshot.Sequence
                };
            }
        }

        private void RecordAcceptedPendingCampaignSnapshot(
            PlayerParitySnapshot snapshot)
        {
            // The ordinary send path calls this only after the transport
            // accepts the immutable serialized snapshot. Keeping that boundary
            // explicit lets the adapter harness drive the same queue commit.
            RecordPendingCampaignOffer(snapshot);
        }

        private bool CanCoalesceWithLatestPendingCampaignOffer(
            PlayerParitySnapshot snapshot)
        {
            if (snapshot?.CampaignProjection == null ||
                string.IsNullOrEmpty(snapshot.CampaignFingerprint) ||
                pendingCampaignOffers.Count == 0)
                return false;

            PendingCampaignOffer latest = pendingCampaignOffers[
                pendingCampaignOffers.Count - 1];
            if (pendingCampaignOfferReissue != null &&
                pendingCampaignOfferReissue.TransportSessionNonce == localTransportSessionNonce &&
                ReferenceEquals(pendingCampaignOfferReissue.SemanticOffer, latest))
            {
                return string.Equals(
                        latest.CampaignFingerprint,
                        snapshot.CampaignFingerprint,
                        StringComparison.Ordinal) &&
                    PlayerCampaignBaselineCodec.SameProjection(
                    CopyCanonicalCampaignValues(latest.Projection),
                    CopyCanonicalCampaignValues(snapshot.CampaignProjection));
            }

            return latest.TransportSessionNonce == localTransportSessionNonce &&
                latest.BaseCampaignRevision == snapshot.CampaignRevision &&
                string.Equals(
                    latest.CampaignFingerprint,
                    snapshot.CampaignFingerprint,
                    StringComparison.Ordinal);
        }

        private PendingCampaignOffer FindAcknowledgedPendingCampaignOffer(
            PlayerParitySnapshot snapshot)
        {
            if (pendingCampaignOffers.Count == 0 ||
                snapshot?.CampaignAcknowledgements == null)
                return null;

            ulong localSteamId = GetLocalSteamId();
            for (int index = 0; index < snapshot.CampaignAcknowledgements.Count; index++)
            {
                CampaignSequenceAcknowledgement acknowledgement =
                    snapshot.CampaignAcknowledgements[index];
                if (acknowledgement.OriginSteamId != localSteamId ||
                    acknowledgement.OriginTransportSessionNonce != localTransportSessionNonce)
                    continue;

                if (pendingCampaignOfferReissue != null &&
                    pendingCampaignOfferReissue.TransportSessionNonce == localTransportSessionNonce &&
                    pendingCampaignOfferReissue.Sequence <= acknowledgement.Sequence &&
                    pendingCampaignOffers.Contains(
                        pendingCampaignOfferReissue.SemanticOffer))
                    return pendingCampaignOfferReissue.SemanticOffer;

                for (int offerIndex = pendingCampaignOffers.Count - 1;
                     offerIndex >= 0; offerIndex--)
                {
                    PendingCampaignOffer offer = pendingCampaignOffers[offerIndex];
                    if (offer.TransportSessionNonce == localTransportSessionNonce &&
                        offer.Sequence <= acknowledgement.Sequence)
                        return offer;
                }
            }

            return null;
        }

        private GameRes GetLatestPendingCampaignOfferProjection() =>
            pendingCampaignOffers.Count == 0
                ? null
                : pendingCampaignOffers[pendingCampaignOffers.Count - 1].Projection;

        private static GameRes CapturePendingCampaignMutations(
            GameRes baseline,
            GameRes current,
            GameRes firstOfferedProjection)
        {
            var pending = new GameRes();
            if (baseline == null || current == null)
                return pending;

            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddCanonicalCampaignKeys(keys, baseline);
            AddCanonicalCampaignKeys(keys, current);
            AddCanonicalCampaignKeys(keys, firstOfferedProjection);
            foreach (string key in keys)
            {
                StateOwnershipRule rule =
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(key);
                float before = baseline.Get(key, 0f);
                float after = current.Get(key, 0f);
                bool hasOffered = firstOfferedProjection != null;
                float offered = hasOffered
                    ? firstOfferedProjection.Get(key, 0f) : 0f;
                if (rule.Ownership == StateOwnershipKind.Campaign &&
                    StateOwnershipPolicy.IsPendingPlayerGameResCampaignMutation(
                        key, before, hasOffered, offered, after))
                    pending.Set(key, after);
            }
            return pending;
        }

        private static void AddCanonicalCampaignKeys(
            HashSet<string> destination,
            GameRes source)
        {
            if (destination == null || source?.Types == null)
                return;
            for (int index = 0; index < source.Types.Count; index++)
            {
                string canonical = StateOwnershipPolicy
                    .CanonicalizePlayerGameResParameterKey(source.Types[index]);
                if (StateOwnershipPolicy.ClassifyPlayerGameResParameter(canonical)
                    .Ownership == StateOwnershipKind.Campaign)
                    destination.Add(canonical);
            }
        }

        private void RemovePendingCampaignOffersThrough(
            PendingCampaignOffer acknowledgedOffer)
        {
            int index = pendingCampaignOffers.IndexOf(acknowledgedOffer);
            if (index >= 0)
                pendingCampaignOffers.RemoveRange(0, index + 1);
            if (pendingCampaignOfferReissue != null &&
                !pendingCampaignOffers.Contains(
                    pendingCampaignOfferReissue.SemanticOffer))
                pendingCampaignOfferReissue = null;
            if (pendingCampaignOffers.Count < MaxPendingCampaignOffers)
                reportedPendingCampaignOfferLimit = false;
        }

        internal bool HarnessPrepareAcceptedCampaignSnapshot(
            StateOwnershipValue[] liveProjection,
            ulong revision,
            out ulong sequence)
        {
            sequence = 0UL;
            GameRes projection = BuildCampaignBaselineGameRes(liveProjection);
            var snapshot = new PlayerParitySnapshot
            {
                OriginSteamId = GetLocalSteamId(),
                TransportSessionNonce = localTransportSessionNonce,
                CampaignRevision = revision,
                CampaignProjection = projection,
                CampaignFingerprint = BuildCampaignValueFingerprint(liveProjection),
                PlayerParamsJson = JsonUtility.ToJson(projection)
            };
            if (!PreparePendingCampaignSnapshotForSend(snapshot) ||
                !TryGetNextParitySequence(nextSequence, out sequence) ||
                !TryReserveParitySequence(nextSequence, sequence))
                return false;
            snapshot.Sequence = sequence;
            RecordAcceptedPendingCampaignSnapshot(snapshot);
            return true;
        }

        internal StateOwnershipValue[] HarnessLatestPendingProjection()
        {
            GameRes latest = GetLatestPendingCampaignOfferProjection();
            return latest == null ? null : CopyCampaignValues(latest);
        }

        internal bool HarnessMatchAndRetirePendingAcknowledgement(
            ulong origin, ulong nonce, ulong sequence)
        {
            var snapshot = new PlayerParitySnapshot();
            snapshot.CampaignAcknowledgements.Add(new CampaignSequenceAcknowledgement
            {
                OriginSteamId = origin,
                OriginTransportSessionNonce = nonce,
                Sequence = sequence
            });
            PendingCampaignOffer acknowledged = FindAcknowledgedPendingCampaignOffer(snapshot);
            if (acknowledged == null)
                return false;
            RemovePendingCampaignOffersThrough(acknowledged);
            return true;
        }

        internal ulong[] HarnessCaptureCampaignAcknowledgementTuples()
        {
            List<CampaignSequenceAcknowledgement> values =
                CaptureCampaignAcknowledgements(isHost: true);
            var flattened = new ulong[values.Count * 3];
            for (int index = 0; index < values.Count; index++)
            {
                flattened[index * 3] = values[index].OriginSteamId;
                flattened[index * 3 + 1] = values[index].OriginTransportSessionNonce;
                flattened[index * 3 + 2] = values[index].Sequence;
            }
            return flattened;
        }

        internal bool HarnessAdmitAuthenticatedOrdinarySnapshot(
            ulong origin, ulong nonce, ulong sequence, ulong revision)
        {
            var snapshot = new PlayerParitySnapshot
            {
                OriginSteamId = origin,
                TransportSessionNonce = nonce,
                Sequence = sequence,
                CampaignRevision = revision
            };
            return TryAdmitAuthenticatedOrdinaryParitySnapshot(
                snapshot,
                new CSteamID(origin),
                OnlineCoopManager.Instance,
                () => ValidateCampaignRevision(
                    snapshot, new CSteamID(origin), OnlineCoopManager.Instance));
        }

        private void CommitAppliedOrdinaryParitySnapshot(
            ulong originSteamId,
            ulong sequence)
        {
            if (originSteamId == 0UL || sequence == 0UL)
                return;
            lastReceivedSequenceByOrigin[originSteamId] = sequence;
            peerIncarnationAwaitingSnapshot.Remove(originSteamId);
        }

        private static bool ShouldClearPendingCampaignOfferJournal(
            int pendingOfferCount,
            ulong oldestOfferBaseRevision,
            ulong currentHostRevision)
        {
            return pendingOfferCount > 0 &&
                currentHostRevision > oldestOfferBaseRevision;
        }

        private void InvalidateReceiverBaselineForPeer(ulong peerSteamId)
        {
            ReceiverBaselineLifetime lifetime = receiverBaselineLifetime;
            if (lifetime != null && lifetime.Session.Role == ActorOperationSessionRole.Client &&
                lifetime.Session.HostSteamId == peerSteamId)
                InvalidateReceiverBaselineState();
        }

        private void InvalidateReceiverBaselineState()
        {
            parityBaselineLifecycleIncarnation = new object();
            receiverBaselineLifetime = null;
            installedBodyCapacityCustody = null;
            installedCampaignBodyCapacity = 0f;
            receiverBaselineApplyReservation = null;
            partialBaselineRecovery = null;
            capturingReceiverBaseline = false;
        }

        private static bool TryGetNextParitySequence(ulong current, out ulong next)
        {
            next = 0UL;
            if (current == ulong.MaxValue)
                return false;
            next = current + 1UL;
            return next != 0UL;
        }

        private bool TryReserveParitySequence(ulong expectedCurrent, ulong candidate)
        {
            if (!TryGetNextParitySequence(expectedCurrent, out ulong expectedNext) ||
                candidate != expectedNext || nextSequence != expectedCurrent)
                return false;
            nextSequence = candidate;
            return true;
        }

        private ulong GetLatestSequence(ulong originSteamId)
        {
            return lastReceivedSequenceByOrigin.TryGetValue(originSteamId, out ulong sequence)
                ? sequence : 0UL;
        }

        private static GameRes CopyCanonicalCampaignBaseline(GameRes admittedHostParams)
        {
            return BuildCampaignBaselineGameRes(
                CopyCanonicalCampaignValues(admittedHostParams));
        }

        /// <summary>
        /// Finishes an ordinary authenticated host checkpoint after every
        /// callback-capable projection, setter and canonical-copy read/write
        /// has completed. Admission is checked again after the detached copy;
        /// the in-memory before-image and offer journal then publish without
        /// calling back into native state.
        /// </summary>
        private bool TryCommitHostCampaignCheckpoint(
            GameRes admittedHostParams,
            GameRes localParams,
            Func<bool> isAdmissionCurrent,
            bool clearPendingOffers,
            PendingCampaignOffer acknowledgedOffer)
        {
            if (admittedHostParams == null || localParams == null ||
                isAdmissionCurrent == null || !isAdmissionCurrent())
                return false;

            GameRes nextInstalledBaseline =
                CopyCanonicalCampaignBaseline(admittedHostParams);
            if (nextInstalledBaseline == null || !isAdmissionCurrent())
                return false;

            // No native access follows the final admission check. These
            // assignments and bounded list updates are the commit boundary.
            installedCampaignBaseline = nextInstalledBaseline;
            clientBootstrapCampaignBaseline = null;
            if (clearPendingOffers)
                ClearPendingCampaignOffers();
            else if (acknowledgedOffer != null)
                RemovePendingCampaignOffersThrough(acknowledgedOffer);
            return true;
        }

        private static StateOwnershipValue[] CopyCanonicalCampaignValues(GameRes source)
        {
            StateOwnershipValue[] values = CopyCampaignValues(source);
            Array.Sort(values, (left, right) =>
                string.CompareOrdinal(left.Key, right.Key));
            if (!PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(values))
                throw new InvalidDataException(
                    "The campaign projection is not canonical and complete");
            return values;
        }

        private static StateOwnershipValue[] CopyCampaignValues(GameRes campaign)
        {
            if (campaign?.Types == null || campaign.Types.Count > MaxCampaignParamCount)
                throw new InvalidOperationException("Invalid campaign parameter projection");
            var values = new List<StateOwnershipValue>(campaign.Types.Count);
            for (int index = 0; index < campaign.Types.Count; index++)
            {
                string key = campaign.Types[index];
                values.Add(new StateOwnershipValue(key, campaign.Get(key)));
            }
            return values.ToArray();
        }

        private static StateOwnershipValue[] ProjectCampaignParameterValues(
            GameRes source,
            bool includeRegisteredDefaults)
        {
            StateOwnershipValue[] raw = CaptureRawParameterValues(source);
            return StateOwnershipPolicy.ProjectPlayerGameResCampaignValues(
                raw, includeRegisteredDefaults, MaxCampaignParamCount);
        }

        private static string IncludeCampaignBodyCapacity(
            string fingerprint,
            float campaignBodyCapacity)
        {
            int bits = BitConverter.ToInt32(
                BitConverter.GetBytes(campaignBodyCapacity), 0);
            return (fingerprint ?? string.Empty) + "|body_capacity=" +
                bits.ToString("X8");
        }

        /// <summary>
        /// Reads a fresh new-game host's campaign body capacity, which has no
        /// MixedCharacterLiveCustody (see PlayerParitySync.TryCaptureReleasedFreshHostBodyCapacity).
        /// Installed by PlayerParitySync at initialization; absent, the capture refuses as before.
        /// </summary>
        internal delegate bool FreshHostBodyCapacityReader(
            WorldGameObject player, GameSave save, out float bodyCapacity);

        internal static FreshHostBodyCapacityReader FreshHostBodyCapacity = null;

        private static bool TryReadFreshHostBodyCapacity(
            ReceiverBaselinePin pin, GameRes source, out float bodyCapacity)
        {
            bodyCapacity = float.NaN;
            WorldGameObject player = pin?.Lifetime?.LocalActor;
            GameSave save = MainGame.me?.save;
            FreshHostBodyCapacityReader reader = FreshHostBodyCapacity;
            return reader != null && player != null && save != null &&
                ReferenceEquals(player.data, pin.Lifetime.LocalData) &&
                ReferenceEquals(player.data?.GetParams(), source) &&
                reader(player, save, out bodyCapacity);
        }

        private static bool TryCaptureCurrentMixedCustody(
            out LivePersonalMutationAuthority authority,
            out MixedCharacterLiveCustody custody)
        {
            authority = null;
            custody = null;
            if (LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority captured,
                    out _) != LivePersonalMutationResolution.Authorized ||
                captured == null)
                return false;
            // A replaced perk list (host technology snapshot) leaves only the
            // custody's perk capture stale; take it again instead of failing
            // every capture for the rest of the session.
            if ((!MixedCharacterLiveCustody.TryGetCurrent(
                    captured, out MixedCharacterLiveCustody current, out _) &&
                 !MixedCharacterLiveCustody.TryRebindCampaignPerkMembership(
                    captured, out current, out _)) ||
                current == null ||
                !current.IsStillCurrentPassive(allowWorldRootTransition: false))
                return false;
            authority = captured;
            custody = current;
            return true;
        }

        private static StateOwnershipValue[] CaptureRawParameterValues(GameRes source)
        {
            if (source?.Types == null || source.Types.Count > MaxCampaignParamCount)
                throw new InvalidOperationException("Invalid campaign parameter source");
            var values = new StateOwnershipValue[source.Types.Count];
            for (int index = 0; index < values.Length; index++)
            {
                string key = source.Types[index];
                values[index] = new StateOwnershipValue(key, source.Get(key));
            }
            return values;
        }

        private static StateOwnershipValue[] ToOwnershipValues(
            Dictionary<string, float> source)
        {
            if (source == null || source.Count > MaxCampaignParamCount)
                throw new InvalidOperationException("Invalid campaign parameter source");
            var values = new StateOwnershipValue[source.Count];
            int index = 0;
            foreach (KeyValuePair<string, float> pair in source)
                values[index++] = new StateOwnershipValue(pair.Key, pair.Value);
            return values;
        }

        private static string BuildCampaignValueFingerprint(
            StateOwnershipValue[] values)
        {
            if (values == null || values.Length > MaxCampaignParamCount ||
                !PlayerCampaignBaselineCodec.IsCanonicalCompleteProjection(values))
                throw new InvalidOperationException("Invalid campaign fingerprint projection");

            var builder = new System.Text.StringBuilder(values.Length * 24);
            for (int index = 0; index < values.Length; index++)
            {
                float value = values[index].Value;
                if (value == 0f)
                    value = 0f;
                int bits = BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
                builder.Append(values[index].Key)
                    .Append('=')
                    .Append(bits.ToString("X8"))
                    .Append(';');
            }
            return builder.ToString();
        }

        private static StateOwnershipValue[] ToCanonicalValues(
            PlayerCampaignBaselineSnapshot snapshot) => snapshot?.CopyValues();
    }
}
