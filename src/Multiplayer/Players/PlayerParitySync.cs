using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Utils;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Synchronizes explicitly classified campaign parameters plus the live state
    /// needed to present each remote character. Character inventory, attributes,
    /// effects, equipment, position, and local runtime context are never applied
    /// to the receiving player's character.
    /// </summary>
    public partial class PlayerParitySync : MonoBehaviour
    {
        // Version 6 adds the pose stamp (pose sequence, owner kind, movement action sequence)
        // after Sequence. See PlayerParityPoseStampCodec. Protocol revision 66.
        private const byte PayloadVersion = 6;
        private const float SyncIntervalSeconds = 1f;
        private const float RevisionRecoveryCooldownSeconds = 0.75f;
        private const int MaxPayloadBytes = 128 * 1024;
        private const int MaxBuffCount = 64;
        private const int MaxCampaignParamCount = 2048;
        private const int MaxCampaignAcknowledgementCount = 8;
        private const int MaxPendingCampaignOffers = 64;

        // Exact compiled record coverage is checked at each boundary. The guard
        // caches by payload/type, including refusals; receive and recovery must
        // not bypass the same gate used for ordinary publication.
        private static readonly bool MixedPayloadDefinitionValid =
            StateFieldManifest.IsValidForPublication(
                StateFieldManifest.PlayerParityPayloadId);
        private static bool MixedPayloadManifestValid =>
            MixedPayloadDefinitionValid &&
            StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.PlayerParityPayloadId, typeof(PlayerParitySnapshot)) &&
            PlayerGameResJsonBoundary.EnsureCoverage();
        private static bool reportedMixedPayloadManifestFailure;
        private static readonly BindingFlags RuntimeFieldFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static PlayerParitySync _instance;
        public static PlayerParitySync Instance => _instance;

        private readonly Dictionary<ulong, ulong> lastReceivedSequenceByOrigin = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, RemotePlayerParityActionReceipt>
            lastAppliedActionReceiptByOrigin =
                new Dictionary<ulong, RemotePlayerParityActionReceipt>();
        private readonly Dictionary<ulong, ulong> lastReceivedTransportNonceByOrigin = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, float> lastRevisionRecoveryAttemptAtByOrigin = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, CSteamID> pendingRevisionRecoveryPeerByOrigin = new Dictionary<ulong, CSteamID>();
        private readonly Dictionary<ulong, RevisionRecoveryBlock> revisionRecoveryBlockByOrigin = new Dictionary<ulong, RevisionRecoveryBlock>();

        private bool isSyncEnabled;
        private object receiverSubscriptionCycle;
        private SteamP2PManager receiverSubscriptionTransport;

        /// <summary>Subscription readiness only; does not certify an applied baseline.</summary>
        public bool IsStateReceiverReady => isSyncEnabled && isActiveAndEnabled &&
            receiverSubscriptionTransport != null &&
            ReferenceEquals(receiverSubscriptionTransport, SteamP2PManager.Instance);
        private bool forceNextSend;
        private readonly CoalescedParityResponse pendingHostResponse = new CoalescedParityResponse();
        private readonly CallbackTimingWindow receiveTimings = new CallbackTimingWindow();
        private bool reportedLocalProjectionRepair;
        private int synchronizedCampaignApplyDepth;
        private float lastSendTime = -SyncIntervalSeconds;
        private ulong nextSequence;
        // Pose counter of this sender's animator-global frames. Each capture takes the
        // next value, so the counter only moves forward within one run.
        private uint localPoseSequence;
        private ulong campaignRevision;
        private ulong installedCampaignRevision;
        private string hostCampaignFingerprint = string.Empty;
        private GameRes installedCampaignBaseline;
        private GameRes clientBootstrapCampaignBaseline;
        private readonly List<PendingCampaignOffer> pendingCampaignOffers =
            new List<PendingCampaignOffer>();
        private bool reportedPendingCampaignOfferLimit;
        private ulong localTransportSessionNonce;
        private string lastSentFingerprint = string.Empty;
        private string lastSentStatsFingerprint = string.Empty;
        private string lastSentActionFingerprint = string.Empty;
        private string lastOversizeSnapshotFingerprint = string.Empty;
        private static FieldInfo toolTargetObjField;
        private static FieldInfo toolActionDelayField;
        private static FieldInfo toolTargetStateChangedField;
        private static FieldInfo toolDrivenByAnimEventField;
        private static FieldInfo toolPlayingAnimationField;
        private static FieldInfo toolIsUsingField;
        private static FieldInfo toolTriedToStopField;
        private static FieldInfo toolWasUsingField;
        private static FieldInfo toolActionStartTimeField;
        private static FieldInfo toolCurrentToolField;
        private static FieldInfo attackPerformingField;
        private static FieldInfo attackAnimBasedTimingField;
        private static FieldInfo attackSuccessedField;
        private static FieldInfo attackUsingItemField;
        private static FieldInfo attackStoppedTimeField;

        internal bool IsApplyingSynchronizedCampaignState =>
            synchronizedCampaignApplyDepth > 0;

        private enum RevisionRecoveryResumeCondition
        {
            SnapshotCaptureSucceeds,
            SnapshotSerializationSucceeds,
            SnapshotWireSizeFits
        }

        private struct RevisionRecoveryBlock
        {
            public ulong CampaignRevision;
            public RevisionRecoveryResumeCondition ResumeCondition;
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);

            FreshHostBodyCapacity = TryCaptureReleasedFreshHostBodyCapacity;
            CoopMod.Logger.LogInfo("[PlayerParitySync] Initialized");
        }

        private void OnEnable()
        {
            object cycle = new object();
            receiverSubscriptionCycle = cycle;
            receiverSubscriptionTransport = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnPlayerParityReceived -= OnPlayerParityReceived;
                SteamP2PManager.Instance.OnPlayerParityReceived += OnPlayerParityReceived;
            }
            if (isSyncEnabled)
                SubscribeGuestPresentation();
            if (ReferenceEquals(receiverSubscriptionCycle, cycle) && isActiveAndEnabled &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport))
                receiverSubscriptionTransport = transport;
        }

        private void OnDisable()
        {
            receiveTimings.Reset();
            InvalidateReceiverBaselineState();
            UnsubscribeGuestPresentation();
            receiverSubscriptionCycle = null;
            receiverSubscriptionTransport = null;
            try
            {
                if (SteamP2PManager.Instance != null)
                    SteamP2PManager.Instance.OnPlayerParityReceived -= OnPlayerParityReceived;
            }
            finally
            {
                receiverSubscriptionCycle = null;
                receiverSubscriptionTransport = null;
            }
        }

        public void EnableSync()
        {
            receiveTimings.Reset();
            InvalidateReceiverBaselineForSyncLifecycle();
            isSyncEnabled = true;
            forceNextSend = false;
            lastSendTime = -SyncIntervalSeconds;
            pendingHostResponse.Reset();
            SubscribeGuestPresentation();
            EnsureLocalTransportSession();
            CaptureClientBootstrapBaselineIfNeeded();
            lastSentFingerprint = string.Empty;
            lastSentStatsFingerprint = string.Empty;
            lastSentActionFingerprint = string.Empty;

            CoopMod.Logger.LogInfo("[PlayerParitySync] Sync enabled");
            SendLocalSnapshot(force: true);
        }

        public void DisableSync()
        {
            receiveTimings.Reset();
            InvalidateReceiverBaselineForSyncLifecycle();
            isSyncEnabled = false;
            pendingHostResponse.Reset();
            UnsubscribeGuestPresentation();
            guestPresentation.Clear();
            CoopMod.Logger.LogInfo("[PlayerParitySync] Sync disabled");
        }

        public void OnPeerLeftLobby(CSteamID peer)
        {
            if (peer == CSteamID.Nil)
                return;

            ulong origin = peer.m_SteamID;
            lastReceivedSequenceByOrigin.Remove(origin);
            lastAppliedActionReceiptByOrigin.Remove(origin);
            lastReceivedTransportNonceByOrigin.Remove(origin);
            lastRevisionRecoveryAttemptAtByOrigin.Remove(origin);
            pendingRevisionRecoveryPeerByOrigin.Remove(origin);
            revisionRecoveryBlockByOrigin.Remove(origin);
            // The marker says a new incarnation of this origin still owes a
            // snapshot. The origin is gone, and its cursor and nonce were just
            // removed, so a stale marker must not outlive them.
            peerIncarnationAwaitingSnapshot.Remove(origin);
            guestPresentation.ReleasePeer(origin);
            InvalidateReceiverBaselineForPeer(origin);
        }

        private void Update()
        {
            CampaignBodyCapacityFlowProducerPatches.PumpPendingContinuations();
            if (!isSyncEnabled)
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return;

            if (!CanUsePlayerState())
                return;

            if (onlineCoop.IsHost)
                RetryPendingRevisionRecoveries();

            float now = Time.realtimeSinceStartup;
            if (onlineCoop.IsHost && pendingHostResponse.IsDue(now))
            {
                SendLocalSnapshot(force: true);
                return;
            }
            if (now - lastSendTime < SyncIntervalSeconds)
                return;

            SendLocalSnapshot(force: false);
        }

        public void SendLocalSnapshot(bool force)
        {
            if (force)
                forceNextSend = true;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled || !CanUsePlayerState())
                return;

            if (!MixedPayloadManifestValid)
            {
                if (!reportedMixedPayloadManifestFailure)
                {
                    reportedMixedPayloadManifestFailure = true;
                    CoopMod.Logger.LogWarning(
                        "[PlayerParitySync] Refusing to publish the player " +
                        "parity snapshot: the mixed payload field manifest " +
                        "failed its structural ownership checks");
                }
                return;
            }

            PlayerParitySnapshot snapshot;
            object response = pendingHostResponse.Pending;
            long captureStarted = FrameProfiler.BeginSection();
            try
            {
                snapshot = CaptureSnapshot();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[PlayerParitySync] Failed to capture snapshot: {ex.Message}");
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }
            finally
            {
                FrameProfiler.EndSection("Parity.Capture", captureStarted);
            }

            ResumeRevisionRecoveriesAfter(
                RevisionRecoveryResumeCondition.SnapshotCaptureSucceeds);
            bool needsSerializationProbe = HasRevisionRecoveryBlockWaitingFor(
                RevisionRecoveryResumeCondition.SnapshotSerializationSucceeds) ||
                HasRevisionRecoveryBlockWaitingFor(
                    RevisionRecoveryResumeCondition.SnapshotWireSizeFits);
            if (!forceNextSend && response == null && !needsSerializationProbe &&
                snapshot.StatsFingerprint == lastSentStatsFingerprint &&
                snapshot.ActionFingerprint == lastSentActionFingerprint)
            {
                lastSendTime = Time.realtimeSinceStartup;
                return;
            }

            if (!onlineCoop.IsHost &&
                !PreparePendingCampaignSnapshotForSend(snapshot))
            {
                if (!reportedPendingCampaignOfferLimit)
                {
                    reportedPendingCampaignOfferLimit = true;
                    CoopMod.Logger.LogWarning(
                        "[PlayerParitySync] Paused new campaign offers until " +
                        "the host acknowledges the bounded pending journal");
                }
                lastSendTime = Time.realtimeSinceStartup;
                return;
            }

            ulong sequenceBeforeCapture = nextSequence;
            if (!TryGetNextParitySequence(sequenceBeforeCapture, out ulong candidateSequence))
            {
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }
            snapshot.Sequence = candidateSequence;

            byte[] payload;
            try
            {
                payload = SerializeSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[PlayerParitySync] Failed to serialize snapshot: {ex.Message}");
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }

            ResumeRevisionRecoveriesAfter(
                RevisionRecoveryResumeCondition.SnapshotSerializationSucceeds);

            if (payload.Length > MaxPayloadBytes)
            {
                if (!string.Equals(
                        lastOversizeSnapshotFingerprint,
                        snapshot.Fingerprint,
                        StringComparison.Ordinal))
                {
                    CoopMod.Logger.LogWarning(
                        $"[PlayerParitySync] Snapshot too large " +
                        $"({payload.Length} bytes); not sending");
                    lastOversizeSnapshotFingerprint = snapshot.Fingerprint;
                }
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }

            ResumeRevisionRecoveriesAfter(
                RevisionRecoveryResumeCondition.SnapshotWireSizeFits);
            lastOversizeSnapshotFingerprint = string.Empty;

            var transport = SteamP2PManager.Instance;
            if (!ReferenceEquals(OnlineCoopManager.Instance, onlineCoop) ||
                !onlineCoop.IsOnlineCoopEnabled || !CanUsePlayerState() ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                transport?.Reliable?.LocalNonce != snapshot.TransportSessionNonce ||
                nextSequence != sequenceBeforeCapture)
            {
                EnsureLocalTransportSession();
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }
            if (!TryReserveParitySequence(sequenceBeforeCapture, candidateSequence))
            {
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }

            bool sendAccepted;
            if (transport == null)
            {
                sendAccepted = false;
            }
            else if (onlineCoop.IsHost)
            {
                sendAccepted = transport.BroadcastPlayerParity(payload);
            }
            else
            {
                sendAccepted = transport.SendPlayerParityToHost(payload);
            }

            if (!sendAccepted)
            {
                // Do not acknowledge an unsent snapshot locally. Keeping the old
                // fingerprints makes the current state eligible for the next retry.
                lastSendTime = Time.realtimeSinceStartup;
                pendingHostResponse.Failed(lastSendTime);
                return;
            }

            if (!onlineCoop.IsHost)
                RecordAcceptedPendingCampaignSnapshot(snapshot);

            lastSentFingerprint = snapshot.Fingerprint;
            lastSentStatsFingerprint = snapshot.StatsFingerprint;
            lastSentActionFingerprint = snapshot.ActionFingerprint;
            pendingHostResponse.Accepted(response);
            forceNextSend = false;
            lastSendTime = Time.realtimeSinceStartup;
        }

        private void OnPlayerParityReceived(CSteamID senderID, byte[] payload)
        {
            long started = FrameProfiler.BeginSection();
            if (started == 0L)
                receiveTimings.Reset();
            try
            {
                ReceivePlayerParity(senderID, payload);
            }
            finally
            {
                if (started != 0L && FrameProfiler.Enabled)
                {
                    double milliseconds = (System.Diagnostics.Stopwatch.GetTimestamp() - started) *
                        1000d / System.Diagnostics.Stopwatch.Frequency;
                    if (receiveTimings.Record(Time.realtimeSinceStartup, milliseconds, out var summary))
                    {
                        // Unlike the section totals, max is one complete callback.
                        // This extra line is opt-in and emitted at most once per five seconds.
                        CoopMod.Logger.LogWarning(
                            $"[PERF][PlayerParityReceive] callbacks={summary.Count} " +
                            $"window={summary.Seconds:F1}s total={summary.TotalMilliseconds:F1}ms " +
                            $"mean={summary.TotalMilliseconds / summary.Count:F1}ms " +
                            $"max={summary.MaximumMilliseconds:F1}ms");
                    }
                }
            }
        }

        private void ReceivePlayerParity(CSteamID senderID, byte[] payload)
        {
            if (!isSyncEnabled || !MixedPayloadManifestValid)
                return;

            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled || !CanUsePlayerState())
                return;

            if (payload == null || payload.Length == 0 || payload.Length > MaxPayloadBytes)
                return;
            if (!IsAuthorizedSender(senderID, onlineCoop))
                return;

            long admissionStarted = FrameProfiler.BeginSection();
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission
                hostCheckpointAdmission = null;
            bool admissionReady = onlineCoop.IsHost ||
                PlayerParamSyncPatches
                    .TryCaptureHostCampaignCheckpointAdmission(
                        senderID.m_SteamID,
                        onlineCoop,
                        out hostCheckpointAdmission);
            if (admissionReady)
            {
                Item targetData = MainGame.me.player.data;
                admissionReady =
                    CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me.save) &&
                    NativeItemStateBoundary.EnsureCoverage(
                        ItemOwnershipContext.SteamIdCharacterState,
                        targetData.GetType(), targetData.GetParams()?.GetType(), out _);
            }
            FrameProfiler.EndSection("Parity.Admission", admissionStarted);
            if (!admissionReady)
                return;

            PlayerParitySnapshot snapshot;
            long parseStarted = FrameProfiler.BeginSection();
            try
            {
                snapshot = DeserializeSnapshot(payload);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[PlayerParitySync] Failed to parse snapshot: {ex.Message}");
                return;
            }
            finally
            {
                FrameProfiler.EndSection("Parity.Parse", parseStarted);
            }

            ulong localSteamId = GetLocalSteamId();
            if (snapshot.OriginSteamId == 0UL || snapshot.OriginSteamId == localSteamId)
                return;

            // The payload origin is an assertion, not an authority token. Bind it
            // to the authenticated transport sender before sequence bookkeeping.
            if (snapshot.OriginSteamId != senderID.m_SteamID)
                return;
            if (onlineCoop.IsHost &&
                snapshot.CampaignAcknowledgements.Count != 0)
            {
                return;
            }

            bool revisionAdmitted = TryAdmitAuthenticatedOrdinaryParitySnapshot(
                    snapshot, senderID, onlineCoop,
                    () =>
                    {
                        long revisionStarted = FrameProfiler.BeginSection();
                        try
                        {
                            return ValidateCampaignRevision(
                                snapshot, senderID, onlineCoop);
                        }
                        finally
                        {
                            FrameProfiler.EndSection("Parity.Revision", revisionStarted);
                        }
                    });
            if (!revisionAdmitted)
                return;

            if (hostCheckpointAdmission != null &&
                !hostCheckpointAdmission.IsCurrent())
                return;

            long applyStarted = FrameProfiler.BeginSection();
            try
            {
                ApplySnapshot(snapshot, onlineCoop, hostCheckpointAdmission, revisionAdmitted);
                if (onlineCoop.IsHost)
                {
                    // Apply/sequence/ACK bookkeeping is still immediate. Capture
                    // one fresh cumulative response after the receive batch, not
                    // two full snapshots and a send on every packet's stack.
                    pendingHostResponse.Request(Time.realtimeSinceStartup);
                }
                else
                {
                    SeedLastSentStatFingerprintFromHostCheckpoint(snapshot);
                    // The regular one-second capture detects rebased local
                    // mutations against this installed baseline. A host revision
                    // alone is not a reason to echo another full snapshot.
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[PlayerParitySync] Failed to apply snapshot: {ex.Message}");
            }
            finally
            {
                FrameProfiler.EndSection("Parity.Apply", applyStarted);
            }
        }

        private void RetryPendingRevisionRecoveries()
        {
            if (pendingRevisionRecoveryPeerByOrigin.Count == 0)
                return;

            var origins = new List<ulong>(
                pendingRevisionRecoveryPeerByOrigin.Keys);
            for (int i = 0; i < origins.Count; i++)
            {
                ulong origin = origins[i];
                CSteamID peer;
                if (!pendingRevisionRecoveryPeerByOrigin.TryGetValue(
                        origin,
                        out peer))
                {
                    continue;
                }

                if (IsRevisionRecoveryBlocked(origin) ||
                    (lastRevisionRecoveryAttemptAtByOrigin.TryGetValue(origin, out float attemptedAt) &&
                     Time.realtimeSinceStartup - attemptedAt < RevisionRecoveryCooldownSeconds))
                    continue;

                if (SteamP2PManager.Instance?.IsCurrentLobbyMember(peer) != true)
                {
                    pendingRevisionRecoveryPeerByOrigin.Remove(origin);
                    lastRevisionRecoveryAttemptAtByOrigin.Remove(origin);
                    revisionRecoveryBlockByOrigin.Remove(origin);
                    continue;
                }

                TrySendRevisionRecoveryCheckpoint(origin, peer);
            }
        }

        private void TrySendRevisionRecoveryCheckpoint(
            ulong originSteamId,
            CSteamID peer)
        {
            if (IsRevisionRecoveryBlocked(originSteamId))
                return;

            float now = Time.realtimeSinceStartup;
            float lastAttemptAt;
            if (lastRevisionRecoveryAttemptAtByOrigin.TryGetValue(
                    originSteamId,
                    out lastAttemptAt) &&
                now - lastAttemptAt < RevisionRecoveryCooldownSeconds)
            {
                return;
            }

            lastRevisionRecoveryAttemptAtByOrigin[originSteamId] = now;

            PlayerParitySnapshot checkpoint;
            try
            {
                checkpoint = CaptureSnapshot();
            }
            catch (Exception ex)
            {
                BlockRevisionRecovery(
                    originSteamId,
                    RevisionRecoveryResumeCondition.SnapshotCaptureSucceeds,
                    ex.Message);
                return;
            }

            ulong sequenceBeforeCapture = nextSequence;
            if (!TryGetNextParitySequence(sequenceBeforeCapture, out ulong candidateSequence))
                return;
            checkpoint.Sequence = candidateSequence;
            byte[] payload;
            try
            {
                payload = SerializeSnapshot(checkpoint);
            }
            catch (Exception ex)
            {
                BlockRevisionRecovery(
                    originSteamId,
                    RevisionRecoveryResumeCondition.SnapshotSerializationSucceeds,
                    ex.Message);
                return;
            }

            if (payload.Length > MaxPayloadBytes)
            {
                BlockRevisionRecovery(
                    originSteamId,
                    RevisionRecoveryResumeCondition.SnapshotWireSizeFits,
                    $"checkpoint is {payload.Length} bytes");
                return;
            }

            try
            {
                var transport = SteamP2PManager.Instance;
                OnlineCoopManager online = OnlineCoopManager.Instance;
                if (transport == null || online == null || !online.IsHost ||
                    !online.IsOnlineCoopEnabled || !CanUsePlayerState() ||
                    transport.Reliable?.LocalNonce != checkpoint.TransportSessionNonce ||
                    !transport.TryGetStateReceiverSession(out var session) ||
                    session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId != session.HostSteamId ||
                    !transport.IsStateReceiverSessionBound(session) ||
                    !transport.IsCurrentLobbyMember(peer) ||
                    !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                    !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                    !online.IsHost || !online.IsOnlineCoopEnabled ||
                    transport.Reliable?.LocalNonce != checkpoint.TransportSessionNonce ||
                    nextSequence != sequenceBeforeCapture ||
                    !TryReserveParitySequence(sequenceBeforeCapture, candidateSequence))
                    return;

                if (transport.SendPlayerParityToPeer(peer, payload))
                {
                    pendingRevisionRecoveryPeerByOrigin.Remove(originSteamId);
                    revisionRecoveryBlockByOrigin.Remove(originSteamId);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[PlayerParitySync] Failed to send revision recovery " +
                    $"checkpoint: {ex.Message}");
            }
        }

        private bool IsRevisionRecoveryBlocked(ulong originSteamId)
        {
            RevisionRecoveryBlock block;
            if (!revisionRecoveryBlockByOrigin.TryGetValue(
                    originSteamId,
                    out block))
            {
                return false;
            }

            if (block.CampaignRevision == campaignRevision)
                return true;

            revisionRecoveryBlockByOrigin.Remove(originSteamId);
            return false;
        }

        private void BlockRevisionRecovery(
            ulong originSteamId,
            RevisionRecoveryResumeCondition resumeCondition,
            string reason)
        {
            RevisionRecoveryBlock existing;
            if (revisionRecoveryBlockByOrigin.TryGetValue(
                    originSteamId,
                    out existing) &&
                existing.CampaignRevision == campaignRevision &&
                existing.ResumeCondition == resumeCondition)
            {
                return;
            }

            revisionRecoveryBlockByOrigin[originSteamId] =
                new RevisionRecoveryBlock
                {
                    CampaignRevision = campaignRevision,
                    ResumeCondition = resumeCondition
                };
            CoopMod.Logger.LogWarning(
                $"[PlayerParitySync] Suspended revision recovery for peer " +
                $"{originSteamId} at campaign revision {campaignRevision}: " +
                StateOwnershipPolicy.BoundDiagnosticKey(reason));
        }

        private bool HasRevisionRecoveryBlockWaitingFor(
            RevisionRecoveryResumeCondition condition)
        {
            foreach (RevisionRecoveryBlock block in
                     revisionRecoveryBlockByOrigin.Values)
            {
                if (block.CampaignRevision == campaignRevision &&
                    block.ResumeCondition == condition)
                {
                    return true;
                }
            }

            return false;
        }

        private void ResumeRevisionRecoveriesAfter(
            RevisionRecoveryResumeCondition condition)
        {
            if (revisionRecoveryBlockByOrigin.Count == 0)
                return;

            var origins = new List<ulong>(
                revisionRecoveryBlockByOrigin.Keys);
            for (int i = 0; i < origins.Count; i++)
            {
                RevisionRecoveryBlock block;
                if (revisionRecoveryBlockByOrigin.TryGetValue(
                        origins[i],
                        out block) &&
                    block.ResumeCondition == condition)
                {
                    revisionRecoveryBlockByOrigin.Remove(origins[i]);
                }
            }
        }

        private bool IsStaleSnapshot(PlayerParitySnapshot snapshot)
        {
            return IsStaleParitySequence(
                snapshot.OriginSteamId, snapshot.Sequence);
        }

        private void ApplySnapshot(
            PlayerParitySnapshot snapshot,
            OnlineCoopManager onlineCoop,
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission
                hostCheckpointAdmission,
            bool revisionAdmitted)
        {
            bool applyCampaignCheckpoint = !onlineCoop.IsHost;
            if (applyCampaignCheckpoint &&
                (hostCheckpointAdmission == null ||
                 !hostCheckpointAdmission.IsCurrent()))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target changed before application");

            CSteamID origin = new CSteamID(snapshot.OriginSteamId);
            RemotePlayerPresentationTarget presentationTarget = null;
            if (snapshot.Version >= PayloadVersion)
            {
                // Capture the admitted avatar before campaign-application
                // callbacks can replace the session, world, save, or target.
                // Presentation remains best effort after the campaign receipt.
                long targetStarted = FrameProfiler.BeginSection();
                try
                {
                    onlineCoop.TryCaptureRemotePresentationTarget(
                        origin,
                        out presentationTarget);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[PlayerParitySync] Could not capture remote avatar " +
                        "for best-effort parity presentation: " + ex.Message);
                }
                finally
                {
                    FrameProfiler.EndSection("Parity.Apply.Target", targetStarted);
                }
            }

            if (applyCampaignCheckpoint &&
                !hostCheckpointAdmission.IsCurrent())
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target changed during presentation capture");

            RequireMixedPayloadCoverage();
            var player = MainGame.me.player;
            int campaignChanges = 0;
            bool hostCampaignAdmissionValidated = false;

            if (applyCampaignCheckpoint)
            {
                if (!hostCheckpointAdmission.IsCurrent())
                    throw new InvalidDataException(
                        "The authenticated host checkpoint session or local target was retired before campaign projection");
                if (!TryApplyHostCampaignBodyCapacityProjection(
                        player, snapshot.OriginSteamId,
                        snapshot.CampaignBodyCapacity,
                        out string bodyError))
                    throw new InvalidDataException(
                        "The authenticated host body-capacity projection was deferred: " +
                        bodyError);
                if (!hostCheckpointAdmission.IsCurrent())
                    throw new InvalidDataException(
                        "The authenticated host checkpoint session or local target changed during campaign projection");
            }

            if (!string.IsNullOrEmpty(snapshot.PlayerParamsJson))
            {
                synchronizedCampaignApplyDepth++;
                long campaignStarted = FrameProfiler.BeginSection();
                try
                {
                    if (applyCampaignCheckpoint)
                    {
                        campaignChanges = ApplyHostCampaignParams(
                            player,
                            snapshot.PlayerParamsJson,
                            snapshot.CampaignRevision,
                            FindAcknowledgedPendingCampaignOffer(snapshot),
                            hostCheckpointAdmission,
                            out hostCampaignAdmissionValidated);
                    }
                    else
                    {
                        campaignChanges = MergeRevisionMatchedClientCampaignParams(
                            player,
                            snapshot.PlayerParamsJson,
                            revisionAdmitted);
                    }
                }
                finally
                {
                    FrameProfiler.EndSection("Parity.Apply.Campaign", campaignStarted);
                    synchronizedCampaignApplyDepth--;
                }
            }

            if (applyCampaignCheckpoint && !hostCampaignAdmissionValidated &&
                !hostCheckpointAdmission.IsCurrent(player?.data?.GetParams()))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target was retired during campaign application");

            if (applyCampaignCheckpoint)
            {
                installedCampaignRevision = snapshot.CampaignRevision;
            }
            else if (campaignChanges > 0)
            {
                RefreshHostCampaignRevisionFromCurrentState();
            }

            // Campaign application and its receipt are one commit boundary.
            // Remote-avatar/UI presentation below is best effort and must never
            // erase evidence for campaign state already accepted by the host.
            CommitAppliedOrdinaryParitySnapshot(
                snapshot.OriginSteamId, snapshot.Sequence);

            long avatarStarted = FrameProfiler.BeginSection();
            try
            {
                if (presentationTarget != null &&
                    snapshot.Version >= PayloadVersion)
                {
                    TryApplyRemoteParitySnapshot(
                        onlineCoop,
                        presentationTarget,
                        snapshot,
                        lastAppliedActionReceiptByOrigin);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParitySync] Campaign snapshot committed, but remote " +
                    "character presentation failed: " + ex.Message);
            }
            finally
            {
                FrameProfiler.EndSection("Parity.Apply.Avatar", avatarStarted);
            }
        }

        /// <summary>
        /// Applies only campaign-owned keys from an authoritative host checkpoint.
        /// Character-owned values remain untouched.
        /// </summary>
        private int ApplyHostCampaignParams(
            WorldGameObject player,
            string hostParamsJson,
            ulong hostCampaignRevision,
            PendingCampaignOffer acknowledgedOffer,
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission
                hostCheckpointAdmission,
            out bool admissionValidatedAtCommit)
        {
            admissionValidatedAtCommit = false;
            GameRes localParams = player?.data?.GetParams();
            if (localParams == null)
                return 0;
            if (hostCheckpointAdmission == null ||
                !hostCheckpointAdmission.IsCurrent(localParams))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target was retired before installation");
            RequireParameterBagCoverage(localParams);

            // Validate the authenticated host payload strictly before consulting
            // any potentially malformed legacy aliases in the client's save.
            GameRes hostParams = ProjectCampaignParams(
                PlayerGameResJsonBoundary.Deserialize(hostParamsJson),
                includeRegisteredDefaults: true);
            if (!hostCheckpointAdmission.IsCurrent(localParams))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target changed during payload preparation");
            GameRes previousBaseline =
                installedCampaignBaseline ?? clientBootstrapCampaignBaseline;
            var pending = new GameRes();
            if (previousBaseline != null)
            {
                try
                {
                    GameRes localProjection =
                        GetCampaignParamsForSnapshot(player);
                    pending = CapturePendingCampaignMutations(
                        previousBaseline,
                        localProjection,
                        acknowledgedOffer?.Projection ??
                            GetLatestPendingCampaignOfferProjection());
                }
                catch (Exception ex)
                {
                    // The host checkpoint is authoritative. Ambiguous or corrupt
                    // client-local state cannot be safely rebased, so discard only
                    // those pending mutations and still install the authoritative
                    // checkpoint. Alias alignment below repairs ordinary legacy
                    // spellings; structural bound failures remain fail-closed.
                    if (!reportedLocalProjectionRepair)
                    {
                        reportedLocalProjectionRepair = true;
                        CoopMod.Logger.LogWarning(
                            "[PlayerParitySync] Installed an authoritative host " +
                            "campaign checkpoint without rebasing an invalid local " +
                            "campaign projection; unsafe pending mutations were " +
                            "dropped: " +
                            StateOwnershipPolicy.BoundDiagnosticKey(ex.Message));
                    }
                }
            }
            if (!hostCheckpointAdmission.IsCurrent(localParams))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target changed during pending-state preparation");
            int relationshipsChanged;
            int applied = MergeCampaignParams(
                localParams,
                hostParams,
                StateMergeContext.AuthoritativeCampaignCheckpoint,
                out relationshipsChanged,
                hostCheckpointAdmission);
            int relationshipsAligned;
            applied += AlignCampaignAliasesToHostCheckpoint(
                localParams,
                hostParams,
                out relationshipsAligned,
                hostCheckpointAdmission);
            relationshipsChanged += relationshipsAligned;
            int conflicts;
            ulong oldestOfferBaseRevision = pendingCampaignOffers.Count == 0
                ? 0UL
                : pendingCampaignOffers[0].BaseCampaignRevision;
            bool hostAdvancedPastPendingOffers =
                ShouldClearPendingCampaignOfferJournal(
                    pendingCampaignOffers.Count,
                    oldestOfferBaseRevision,
                    hostCampaignRevision);
            int rebased = ReapplyPendingCampaignMutations(
                localParams,
                pending,
                previousBaseline,
                hostParams,
                acknowledgedOffer?.Projection,
                out conflicts,
                hostCheckpointAdmission);
            if (applied > 0 || rebased > 0)
            {
                TryRefreshCampaignPresentation(relationshipsChanged > 0);
                CoopMod.Logger.LogDebug(
                    $"[PlayerParitySync] Applied {applied} host campaign parameter(s); " +
                    $"rebased {rebased} pending local mutation(s)");
            }
            if (conflicts > 0)
            {
                CoopMod.Logger.LogWarning(
                    $"[PlayerParitySync] Dropped {conflicts} pending campaign " +
                    "mutation(s) because the host changed the same field");
            }

            if (!TryCommitHostCampaignCheckpoint(
                    hostParams,
                    localParams,
                    () => hostCheckpointAdmission.IsCurrent(localParams),
                    hostAdvancedPastPendingOffers,
                    acknowledgedOffer))
                throw new InvalidDataException(
                    "The authenticated host checkpoint session or local target changed before baseline commit");
            admissionValidatedAtCommit = true;

            return applied + rebased;
        }

        private static int AlignCampaignAliasesToHostCheckpoint(
            GameRes destination,
            GameRes hostCheckpoint,
            out int relationshipsAligned,
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission
                hostCheckpointAdmission)
        {
            relationshipsAligned = 0;
            if (destination?.Types == null || hostCheckpoint == null)
                return 0;

            int aligned = 0;
            var localKeys = new List<string>(destination.Types);
            for (int i = 0; i < localKeys.Count; i++)
            {
                string localKey = localKeys[i];
                string canonical =
                    StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(
                        localKey);
                StateOwnershipRule rule =
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(
                        canonical);
                if (rule.Ownership != StateOwnershipKind.Campaign)
                    continue;

                // Registered flags are explicit in the normalized checkpoint;
                // non-positive relationships are intentionally absent and map to
                // authoritative zero. Set the raw spelling too so a legacy casing
                // alias cannot resurrect stale campaign state on projection.
                float hostValue = hostCheckpoint.Get(canonical, 0f);
                float localValue = destination.Get(localKey, 0f);
                if (localValue == hostValue)
                    continue;

                if (hostCheckpointAdmission == null ||
                    !hostCheckpointAdmission.IsCurrent(destination))
                    throw new InvalidDataException(
                        "The authenticated host checkpoint session or local target changed during alias alignment");
                if (rule.Mutation == StateMutationRule.CampaignHostSimulation)
                {
                    PlayerParamSyncPatches.SetHostCampaignCheckpointParameter(
                        hostCheckpointAdmission, destination, localKey, hostValue);
                }
                else
                {
                    destination.Set(localKey, hostValue);
                }
                aligned++;
                if (rule.Merge == StateMergeRule.MonotonicMaximum)
                    relationshipsAligned++;
            }

            return aligned;
        }

        private static int ReapplyPendingCampaignMutations(
            GameRes destination,
            GameRes pending,
            GameRes previousBaseline,
            GameRes newHostBaseline,
            GameRes adoptedFirstOffer,
            out int conflicts,
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission hostCheckpointAdmission)
        {
            conflicts = 0;
            if (destination == null || pending == null ||
                previousBaseline == null || newHostBaseline == null)
            {
                return 0;
            }

            int rebased = 0;
            List<string> keys = pending.Types;
            for (int i = 0; i < keys.Count; i++)
            {
                string key =
                    StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(
                        keys[i]);
                StateOwnershipRule rule =
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(key);
                if (rule.Ownership != StateOwnershipKind.Campaign)
                    continue;

                // Host-simulation fields are authored exclusively by the host.
                // A local pending projection must never overwrite checkpoint data.
                if (rule.Mutation == StateMutationRule.CampaignHostSimulation)
                {
                    conflicts++;
                    continue;
                }

                float desired = pending.Get(keys[i], 0f);
                float current = destination.Get(key, 0f);
                float previous = previousBaseline.Get(key, 0f);
                float host = newHostBaseline.Get(key, 0f);
                bool hasAdoptedOffer = adoptedFirstOffer != null;
                float offered = hasAdoptedOffer
                    ? adoptedFirstOffer.Get(key, 0f)
                    : 0f;
                StateRebaseDecision decision = StateOwnershipPolicy
                    .DecidePlayerGameResPendingRebase(
                        key,
                        previous,
                        hasAdoptedOffer,
                        offered,
                        host,
                        desired);
                if (decision == StateRebaseDecision.HostWinsConflict ||
                    decision == StateRebaseDecision.Reject)
                {
                    conflicts++;
                    continue;
                }

                if (decision == StateRebaseDecision.ReapplyDesiredValue &&
                    current != desired)
                {
                    // Fail closed: the rebase writes only under the checkpoint admission.
                    if (hostCheckpointAdmission == null ||
                        !hostCheckpointAdmission.IsCurrent(destination))
                        throw new InvalidDataException(
                            "The authenticated host checkpoint session or local target changed during pending-state rebase");
                    destination.Set(key, desired);
                    rebased++;
                }
            }

            return rebased;
        }

        /// <summary>
        /// Applies a policy-approved client campaign projection only after its
        /// campaign revision has been matched to the host's current baseline.
        /// Ordinary fields may therefore advance, reset, or decrement; shared
        /// relationships retain their monotonic-maximum rule.
        /// </summary>
        private static int MergeRevisionMatchedClientCampaignParams(
            WorldGameObject player,
            string clientParamsJson,
            bool revisionAdmitted)
        {
            GameRes hostParams = player?.data?.GetParams();
            if (hostParams == null)
                return 0;
            RequireParameterBagCoverage(hostParams);

            GameRes clientParams = ProjectCampaignParams(
                PlayerGameResJsonBoundary.Deserialize(clientParamsJson),
                includeRegisteredDefaults: true);
            int relationshipsChanged;
            int merged = MergeCampaignParams(
                hostParams,
                clientParams,
                StateMergeContext.RevisionMatchedPeerMutation,
                out relationshipsChanged,
                revisionAdmitted: revisionAdmitted);
            if (merged > 0)
            {
                TryRefreshCampaignPresentation(relationshipsChanged > 0);
                CoopMod.Logger.LogInfo(
                    $"[PlayerParitySync] Merged {merged} policy-approved client " +
                    "campaign parameter(s) into host progression");
            }

            return merged;
        }

        private static void TryRefreshCampaignPresentation(
            bool refreshRelationships)
        {
            try
            {
                if (refreshRelationships)
                    PlayerParamSync.RefreshRelationshipUi();
                GUIElements.me?.quest_list?.Redraw();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[PlayerParitySync] Campaign state committed, but its UI " +
                    "refresh failed: " + ex.Message);
            }
        }

        private static int MergeCampaignParams(
            GameRes destination,
            GameRes source,
            StateMergeContext context,
            out int relationshipsChanged,
            PlayerParamSyncPatches.HostCampaignCheckpointAdmission
                hostCheckpointAdmission = null,
            bool revisionAdmitted = false)
        {
            relationshipsChanged = 0;
            if (destination == null || source == null)
                return 0;
            // Fail closed: a peer merge applies only after the caller admitted the snapshot's campaign revision.
            // The authoritative checkpoint path is guarded by its host checkpoint admission instead.
            if (context != StateMergeContext.AuthoritativeCampaignCheckpoint && !revisionAdmitted)
                throw new InvalidDataException(
                    "The peer campaign parameter merge has no admitted campaign revision");
            RequireParameterBagCoverage(destination);
            RequireParameterBagCoverage(source);

            List<string> types = source.Types;
            if (types == null || types.Count > MaxCampaignParamCount)
            {
                throw new InvalidDataException(
                    $"Invalid campaign parameter count {types?.Count ?? -1}");
            }

            int merged = 0;
            for (int i = 0; i < types.Count; i++)
            {
                string sourceType = types[i];
                string type =
                    StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(
                        sourceType);
                StateOwnershipRule rule =
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(type);
                if (rule.Ownership != StateOwnershipKind.Campaign)
                    continue;

                float value = source.Get(sourceType);
                float current = destination.Get(type, 0f);
                StateMergeDecision decision =
                    StateOwnershipPolicy.DecidePlayerGameResMerge(
                        type,
                        destination.Has(type),
                        current,
                        value,
                        context);
                if (decision != StateMergeDecision.ApplyIncoming)
                    continue;

                if (context == StateMergeContext.AuthoritativeCampaignCheckpoint)
                {
                    if (hostCheckpointAdmission == null ||
                        !hostCheckpointAdmission.IsCurrent(destination))
                        throw new InvalidDataException(
                            "The authenticated host checkpoint session or local target changed during parameter merge");
                    if (rule.Mutation == StateMutationRule.CampaignHostSimulation)
                    {
                        PlayerParamSyncPatches.SetHostCampaignCheckpointParameter(
                            hostCheckpointAdmission, destination, type, value);
                    }
                    else
                    {
                        destination.Set(type, value);
                    }
                }
                else
                {
                    destination.Set(type, value);
                }
                merged++;
                if (rule.Merge == StateMergeRule.MonotonicMaximum)
                {
                    relationshipsChanged++;
                    CoopMod.Logger.LogInfo(
                        $"[PlayerParitySync] " +
                        $"{(context == StateMergeContext.RevisionMatchedPeerMutation ? "Advanced" : "Installed")} " +
                        "shared relationship " +
                        $"{type}: {current:F0} -> {value:F0}");
                }
            }

            return merged;
        }

        private void SeedLastSentStatFingerprintFromHostCheckpoint(
            PlayerParitySnapshot hostSnapshot)
        {
            // Use the installed host projection as the send baseline. If a pending
            // client change was safely rebased, CaptureSnapshot remains different
            // and is offered at the next bounded send tick at the new revision.
            lastSentStatsFingerprint = hostSnapshot?.StatsFingerprint ?? string.Empty;
            lastSentFingerprint = lastSentStatsFingerprint;
        }

        private static bool CanUsePlayerState()
        {
            return MainGame.game_started
                && MainGame.me != null
                && MainGame.me.save != null
                && MainGame.me.player != null
                && MainGame.me.player.data != null
                && MainGame.me.player.data.GetParams() != null;
        }

        private static bool IsAuthorizedSender(
            CSteamID senderID,
            OnlineCoopManager onlineCoop)
        {
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (senderID == CSteamID.Nil ||
                senderID == SteamUser.GetSteamID() ||
                onlineCoop == null ||
                !onlineCoop.IsOnlineCoopEnabled ||
                lobby == null ||
                !lobby.IsInLobby ||
                lobby.CurrentLobbyID == CSteamID.Nil ||
                transport == null ||
                !transport.IsCurrentLobbyMember(senderID))
            {
                return false;
            }

            if (!onlineCoop.IsHost)
            {
                return !lobby.IsHost &&
                       SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID) ==
                       senderID;
            }

            return lobby.IsHost &&
                   lobby.IsPeerCompatibilityValidated(senderID) &&
                   onlineCoop.IsRemotePlayer(senderID);
        }

        private static ulong GetLocalSteamId()
        {
            return SteamManager.Initialized ? SteamUser.GetSteamID().m_SteamID : 0UL;
        }

        private static ulong GetLocalTransportNonce()
        {
            return SteamP2PManager.Instance?.Reliable?.LocalNonce ?? 0UL;
        }

        /// <summary>
        /// Re-evaluates the host's canonical campaign projection and advances its
        /// session revision only when the classified campaign state changed.
        /// Patches call this after known mutations; send/receive paths also call it
        /// defensively so an unpatched mutation cannot reuse an old baseline.
        /// </summary>
        public void NotifyLocalCampaignMutation()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            if (!isSyncEnabled || onlineCoop == null || !onlineCoop.IsHost ||
                !CanUsePlayerState())
            {
                return;
            }

            try
            {
                RefreshHostCampaignRevisionFromCurrentState();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[PlayerParitySync] Failed to revise local campaign baseline: {ex.Message}");
            }
        }

        internal bool TryGetCurrentCampaignBodyCapacity(
            bool requireHost,
            out ulong revision,
            out float value)
        {
            revision = 0UL;
            value = 0f;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || (requireHost && !online.IsHost) ||
                (!requireHost && online.IsHost) || !CanUsePlayerState() ||
                !TryReadLocalCampaignBodyCapacity(out float currentBodyCapacity) ||
                !CampaignBodyCapacityComponent.IsValidValue(currentBodyCapacity))
                return false;

            if (requireHost)
            {
                RefreshHostCampaignRevisionFromCurrentState();
                revision = campaignRevision;
            }
            else
            {
                revision = installedCampaignRevision;
            }

            value = currentBodyCapacity;
            // Re-read after the revision refresh: the source (custody or the
            // released fresh-host world) must still be current and unchanged.
            if (revision == 0UL ||
                !TryReadLocalCampaignBodyCapacity(out float recheckedBodyCapacity) ||
                !MixedCharacterStatComposition.SameFloatBits(recheckedBodyCapacity, currentBodyCapacity))
            {
                revision = 0UL;
                value = 0f;
                return false;
            }
            return true;
        }

        internal bool IsCurrentInstalledCampaignBodyCapacity(
            ulong revision,
            float value)
        {
            if (revision == 0UL || installedCampaignRevision != revision ||
                !TryGetCurrentCampaignBodyCapacity(
                    requireHost: false, out ulong currentRevision,
                    out float currentValue))
                return false;
            return currentRevision == revision &&
                MixedCharacterStatComposition.SameFloatBits(currentValue, value);
        }

        internal bool IsCurrentHostCampaignBodyCapacityPassive(
            ulong revision,
            float value,
            LivePersonalMutationAuthority authority,
            MixedCharacterLiveCustody custody)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return revision != 0UL && campaignRevision == revision &&
                online != null && online.IsHost && authority != null &&
                custody != null && authority.IsStillCurrentPassive() &&
                custody.IsStillCurrentPassive(allowWorldRootTransition: false) &&
                MixedCharacterStatComposition.SameFloatBits(
                    custody.BodyCapacity?.Value ?? float.NaN, value);
        }

        private void RefreshHostCampaignRevisionFromCurrentState()
        {
            if (!TryReadLocalCampaignBodyCapacity(out float bodyCapacity))
                return;
            GameRes campaign = GetCampaignParamsForSnapshot(MainGame.me.player);
            RefreshHostCampaignRevision(IncludeCampaignBodyCapacity(
                BuildCampaignValueFingerprint(campaign), bodyCapacity));
        }

        /// <summary>
        /// The local player's campaign body capacity: from its live custody, or for
        /// a fresh new-game host (which has none) from the released world's live
        /// value. Requires the exact live player and its parameters either way.
        /// </summary>
        private static bool TryReadLocalCampaignBodyCapacity(out float bodyCapacity)
        {
            bodyCapacity = float.NaN;
            WorldGameObject player = MainGame.me?.player;
            GameSave save = MainGame.me?.save;
            if (player == null || save == null)
                return false;
            if (TryCaptureCurrentMixedCustody(
                    out LivePersonalMutationAuthority authority,
                    out MixedCharacterLiveCustody custody) &&
                ReferenceEquals(authority.Player, player) &&
                ReferenceEquals(authority.Parameters, player.data?.GetParams()) &&
                PlayerCampaignBaselineCodec.IsValidBodyCapacity(
                    custody.BodyCapacity?.Value ?? float.NaN))
            {
                bodyCapacity = custody.BodyCapacity.Value;
                return true;
            }
            return TryCaptureReleasedFreshHostBodyCapacity(player, save, out bodyCapacity);
        }

        private void RefreshHostCampaignRevision(string campaignFingerprint)
        {
            if (string.IsNullOrEmpty(hostCampaignFingerprint))
            {
                campaignRevision = 1UL;
                hostCampaignFingerprint = campaignFingerprint ?? string.Empty;
                return;
            }

            if (string.Equals(
                    hostCampaignFingerprint,
                    campaignFingerprint,
                    StringComparison.Ordinal))
            {
                return;
            }

            if (campaignRevision == ulong.MaxValue)
            {
                throw new InvalidOperationException(
                    "Campaign revision space was exhausted for this session");
            }

            campaignRevision++;
            hostCampaignFingerprint = campaignFingerprint ?? string.Empty;
        }

        /// <summary>
        /// A fresh new-game host's own character is admitted through
        /// JoinerProfileManager's trusted-local route: no prepared profile is
        /// installed, so no <see cref="MixedCharacterLiveCustody"/> is staged and
        /// the custody capture above can never succeed for it. Its campaign body
        /// capacity is the live body_max minus the personal buff overlay, accepted
        /// only for the exact admitted character of the exact released host world
        /// and the exact live player, save and parameters. A reload or any other
        /// save replaces the released load, so this route ends with it.
        /// </summary>
        private static bool TryCaptureReleasedFreshHostBodyCapacity(
            WorldGameObject player,
            GameSave save,
            out float bodyCapacity)
        {
            bodyCapacity = float.NaN;
            MainGame game = MainGame.me;
            if (OnlineCoopManager.Instance?.IsHost != true ||
                game == null || player == null || save == null ||
                !ReferenceEquals(game.player, player) || !ReferenceEquals(game.save, save))
                return false;

            NativeBootstrapReleasedHostWorld released =
                NativeCampaignBootstrapCoordinator.PublishedReleasedHostWorld;
            if (released == null || !released.IsCharacterAdmissionCurrent(game, save))
                return false;

            GameRes parameters = player.data?.GetParams();
            if (parameters == null ||
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out _) != LivePersonalMutationResolution.Authorized ||
                authority == null ||
                !ReferenceEquals(authority.Player, player) ||
                !ReferenceEquals(authority.Save, save) ||
                !ReferenceEquals(authority.Parameters, parameters))
                return false;

            if (!PersonalBuffState.TryGetPersonalContribution(
                    save.buffs, "body_max", out float personalOverlay, out _))
                return false;

            double campaign = (double)parameters.Get("body_max", 0f) - personalOverlay;
            if (double.IsNaN(campaign) || double.IsInfinity(campaign))
                return false;
            float value = (float)campaign;
            if (!PlayerCampaignBaselineCodec.IsValidBodyCapacity(value) ||
                !released.IsCharacterAdmissionCurrent(game, save))
                return false;
            bodyCapacity = value;
            return true;
        }

        private PlayerParitySnapshot CaptureSnapshot()
        {
            RequireMixedPayloadCoverage();
            if (!CampaignSaveFieldBoundary.EnsureCoverage(MainGame.me.save))
                throw new InvalidDataException("Campaign save field manifest does not cover the capture source");
            EnsureLocalTransportSession();
            if (localTransportSessionNonce == 0UL)
                throw new InvalidOperationException(
                    "Reliable transport session is not initialized");

            WorldGameObject player = MainGame.me.player;
            GameSave save = MainGame.me.save;
            BaseCharacterComponent character = player.components?.character;
            float campaignBodyCapacity;
            MixedCharacterLiveCustody bodyCapacityCustody = null;
            if (TryCaptureCurrentMixedCustody(
                    out LivePersonalMutationAuthority mixedAuthority,
                    out MixedCharacterLiveCustody mixedCustody) &&
                ReferenceEquals(mixedAuthority.Player, player) &&
                ReferenceEquals(mixedAuthority.Save, save) &&
                ReferenceEquals(mixedAuthority.Parameters, player.data.GetParams()) &&
                PlayerCampaignBaselineCodec.IsValidBodyCapacity(
                    mixedCustody.BodyCapacity?.Value ?? float.NaN))
            {
                campaignBodyCapacity = mixedCustody.BodyCapacity.Value;
                bodyCapacityCustody = mixedCustody;
            }
            else if (!TryCaptureReleasedFreshHostBodyCapacity(
                    player, save, out campaignBodyCapacity))
            {
                throw new InvalidDataException(
                    "The exact live campaign body-capacity custody is unavailable");
            }
            GameRes campaign = GetCampaignParamsForSnapshot(player);
            string campaignJson = JsonUtility.ToJson(campaign);
            string campaignFingerprint =
                IncludeCampaignBodyCapacity(
                    BuildCampaignValueFingerprint(campaign), campaignBodyCapacity);
            bool isHost = OnlineCoopManager.Instance?.IsHost == true;
            if (isHost)
            {
                RefreshHostCampaignRevision(campaignFingerprint);
            }

            var snapshot = new PlayerParitySnapshot
            {
                Version = PayloadVersion,
                OriginSteamId = GetLocalSteamId(),
                TransportSessionNonce = localTransportSessionNonce,
                GameTime = MainGame.game_time,
                CampaignRevision = isHost
                    ? campaignRevision
                    : installedCampaignRevision,
                CampaignBodyCapacity = campaignBodyCapacity,
                CampaignAcknowledgements =
                    CaptureCampaignAcknowledgements(isHost),
                PlayerParamsJson = campaignJson,
                CampaignProjection = CopyCanonicalCampaignBaseline(campaign),
                CampaignFingerprint = campaignFingerprint,
                MaxHp = save.max_hp,
                MaxEnergy = save.max_energy,
                MaxSanity = save.max_sanity,
                BuffJsons = new List<string>(),
                AnimState = character != null ? (int)character.anim_state : (int)CharAnimState.Idle,
                GlobalState = GetGlobalState(character),
                Direction = character != null ? character.direction : Vector2.down,
                HasOverhead = character != null && character.has_overhead,
                OverheadItemJson = string.Empty,
                ZoneId = SafeGetZoneId(player),
                SubZoneId = SafeGetSubZoneId(player.transform.position),
                ControlEnabled = character != null && character.control_enabled
            };

            snapshot.ItemType = GetActionItemType(character, snapshot.GlobalState);
            CaptureDungeonContext(snapshot);
            CaptureToolContext(snapshot, player);
            CaptureAttackContext(snapshot, character);

            if (snapshot.HasOverhead && character != null)
            {
                Item overhead = character.GetOverheadItem();
                if (overhead != null && !NativeItemStateBoundary.TrySerialize(
                        overhead, ItemOwnershipContext.SessionActorProjection,
                        out snapshot.OverheadItemJson, out string overheadError))
                    throw new InvalidDataException(overheadError);
                snapshot.HasOverhead = !string.IsNullOrEmpty(snapshot.OverheadItemJson);
            }

            BuildFingerprints(snapshot);
            // Recheck the source the body capacity came from: the custody, or for
            // a fresh new-game host the released world's live value.
            bool bodyCapacityStillCurrent = bodyCapacityCustody != null
                ? bodyCapacityCustody.IsStillCurrentPassive(allowWorldRootTransition: false) &&
                  MixedCharacterStatComposition.SameFloatBits(
                      bodyCapacityCustody.BodyCapacity.Value, campaignBodyCapacity)
                : TryCaptureReleasedFreshHostBodyCapacity(
                      player, save, out float recheckedBodyCapacity) &&
                  MixedCharacterStatComposition.SameFloatBits(
                      recheckedBodyCapacity, campaignBodyCapacity);
            if (!bodyCapacityStillCurrent)
                throw new InvalidDataException(
                    "The live campaign body-capacity custody changed during parity capture");

            // Stamp the frame with the generic lane's owner kind, the movement
            // action it was captured under (zero when there is none yet) and the
            // next pose counter. Both publish and revision recovery capture here.
            snapshot.PoseSequence = PlayerParityPoseStampCodec.NextPoseSequence(localPoseSequence);
            snapshot.OwnerKind = PlayerParityPoseStampCodec.OwnerKindGeneric;
            snapshot.ActionSequence = SteamP2PManager.Instance?.CurrentLocalActionSequence() ?? 0U;
            localPoseSequence = snapshot.PoseSequence;
            return snapshot;
        }

        private static GameRes GetCampaignParamsForSnapshot(WorldGameObject player)
        {
            RequireMixedPayloadCoverage();
            GameRes source = player.data.GetParams();
            RequireParameterBagCoverage(source);
            return ProjectCampaignParams(
                source.Clone(),
                includeRegisteredDefaults: true);
        }

        private static GameRes ProjectCampaignParams(
            GameRes source,
            bool includeRegisteredDefaults)
        {
            if (source == null)
                throw new InvalidDataException("Campaign parameter source is null");

            List<string> types = source.Types;
            if (types == null || types.Count > MaxCampaignParamCount)
            {
                throw new InvalidDataException(
                    $"Invalid local player parameter count {types?.Count ?? -1}");
            }

            var sourceValues = new List<StateOwnershipValue>(types.Count);
            for (int i = 0; i < types.Count; i++)
            {
                string sourceType = types[i];
                sourceValues.Add(
                    new StateOwnershipValue(
                        sourceType,
                        source.Get(sourceType)));
            }

            StateOwnershipValue[] projected =
                StateOwnershipPolicy.ProjectPlayerGameResCampaignValues(
                    sourceValues,
                    includeRegisteredDefaults,
                    MaxCampaignParamCount);
            var campaign = new GameRes();
            for (int i = 0; i < projected.Length; i++)
                campaign.Set(projected[i].Key, projected[i].Value);

            if (campaign.Types == null ||
                campaign.Types.Count > MaxCampaignParamCount)
            {
                throw new InvalidDataException(
                    $"Projected campaign parameter count " +
                    $"{campaign.Types?.Count ?? -1} exceeds " +
                    $"{MaxCampaignParamCount}");
            }

            return campaign;
        }

        private static int GetGlobalState(BaseCharacterComponent character)
        {
            if (character == null)
                return (int)CharAnimState.Idle;

            try
            {
                if (character.wgo?.components?.animator != null &&
                    character.wgo.components.animator.ParamExists("global_state"))
                {
                    return character.wgo.components.animator.GetInteger("global_state");
                }
            }
            catch
            {
            }

            if (character.anim_state == CharAnimState.Tool)
            {
                int itemType = GetActionItemType(character, -1);
                return 100 + itemType;
            }

            return (int)character.anim_state;
        }

        private static int GetActionItemType(BaseCharacterComponent character, int globalState)
        {
            if (globalState >= 100)
                return globalState - 100;

            if (character == null)
                return (int)ItemDefinition.ItemType.None;

            if (character.anim_state != CharAnimState.Tool)
                return (int)ItemDefinition.ItemType.None;

            try
            {
                return character.wgo != null
                    ? (int)character.wgo.GetCurrentItemType()
                    : (int)ItemDefinition.ItemType.None;
            }
            catch
            {
                return (int)ItemDefinition.ItemType.None;
            }
        }

        private static string SafeGetZoneId(WorldGameObject player)
        {
            try
            {
                return player != null ? player.GetMyWorldZoneId() ?? string.Empty : string.Empty;
            }
            catch
            {
                return player?.cur_zone ?? string.Empty;
            }
        }

        private static string SafeGetSubZoneId(Vector3 position)
        {
            try
            {
                Collider2D[] colliders = Physics2D.OverlapPointAll(position);
                if (colliders == null)
                    return string.Empty;

                for (int i = 0; i < colliders.Length; i++)
                {
                    WorldSubZone subZone = colliders[i]?.GetComponentInParent<WorldSubZone>();
                    if (subZone != null && !string.IsNullOrEmpty(subZone.sub_zone_id))
                    {
                        return subZone.sub_zone_id;
                    }
                }
            }
            catch
            {
            }

            return string.Empty;
        }

        private static void CaptureDungeonContext(PlayerParitySnapshot snapshot)
        {
            try
            {
                var dungeonRoot = MainGame.me?.dungeon_root;
                snapshot.IsInDungeon = dungeonRoot != null && dungeonRoot.dungeon_is_loaded_now;
                snapshot.DungeonLevel = dungeonRoot?.cur_dungeon_preset != null
                    ? dungeonRoot.cur_dungeon_preset.dungeon_level
                    : -1;
                snapshot.DungeonPresetName = dungeonRoot?.cur_dungeon_preset != null
                    ? dungeonRoot.cur_dungeon_preset.name ?? string.Empty
                    : string.Empty;
            }
            catch
            {
                snapshot.IsInDungeon = false;
                snapshot.DungeonLevel = -1;
                snapshot.DungeonPresetName = string.Empty;
            }
        }

        private static void CaptureToolContext(PlayerParitySnapshot snapshot, WorldGameObject player)
        {
            ToolComponent tool = player?.components?.tool;
            if (tool == null)
                return;

            WorldGameObject target = GetFieldValue<WorldGameObject>(tool, GetToolTargetObjField(), null);
            snapshot.ToolIsUsing = GetFieldValue(tool, GetToolIsUsingField(), false);
            snapshot.ToolPlayingAnimation = GetFieldValue(tool, GetToolPlayingAnimationField(), false);
            snapshot.ToolDrivenByAnimEvent = GetFieldValue(tool, GetToolDrivenByAnimEventField(), false);
            snapshot.ToolTargetStateChanged = GetFieldValue(tool, GetToolTargetStateChangedField(), false);
            snapshot.ToolTriedToStop = GetFieldValue(tool, GetToolTriedToStopField(), false);
            snapshot.ToolWasUsing = GetFieldValue(tool, GetToolWasUsingField(), false);
            snapshot.ToolActionDelay = GetFieldValue(tool, GetToolActionDelayField(), 0);
            snapshot.ToolCurrentType = (int)GetFieldValue(tool, GetToolCurrentToolField(), ItemDefinition.ItemType.None);

            float actionStart = GetFieldValue(tool, GetToolActionStartTimeField(), -1f);
            snapshot.ToolActionElapsed = actionStart > 0f ? Mathf.Max(0f, Time.time - actionStart) : -1f;

            if (target != null)
            {
                snapshot.ToolTargetUniqueId = target.unique_id;
                snapshot.ToolTargetObjId = target.obj_id ?? string.Empty;
                snapshot.ToolTargetCustomTag = target.custom_tag ?? string.Empty;
                snapshot.ToolTargetPosition = target.transform.position;
            }
        }

        private static void CaptureAttackContext(PlayerParitySnapshot snapshot, BaseCharacterComponent character)
        {
            BaseCharacterAttack attack = character?.attack;
            if (attack == null)
                return;

            snapshot.AttackPerforming = attack.performing_attack;
            snapshot.AttackType = attack.cur_attack_type;
            snapshot.AttackAnimBasedTiming = GetFieldValue(attack, GetAttackAnimBasedTimingField(), false);
            snapshot.AttackUsingItem = GetFieldValue(attack, GetAttackUsingItemField(), false);
            snapshot.AttackSuccessed = GetFieldValue(attack, GetAttackSuccessedField(), false);

            float stoppedTime = GetFieldValue(attack, GetAttackStoppedTimeField(), -1f);
            snapshot.AttackStoppedElapsed = snapshot.AttackPerforming && stoppedTime > 0f
                ? Mathf.Max(0f, Time.time - stoppedTime)
                : -1f;
        }

        private static T GetFieldValue<T>(object target, FieldInfo field, T fallback)
        {
            if (target == null || field == null)
                return fallback;

            try
            {
                object value = field.GetValue(target);
                if (value is T)
                {
                    return (T)value;
                }
            }
            catch
            {
            }

            return fallback;
        }

        private static FieldInfo GetToolTargetObjField() => toolTargetObjField ?? (toolTargetObjField = typeof(ToolComponent).GetField("_target_obj", RuntimeFieldFlags));
        private static FieldInfo GetToolActionDelayField() => toolActionDelayField ?? (toolActionDelayField = typeof(ToolComponent).GetField("_action_delay", RuntimeFieldFlags));
        private static FieldInfo GetToolTargetStateChangedField() => toolTargetStateChangedField ?? (toolTargetStateChangedField = typeof(ToolComponent).GetField("_target_state_changed", RuntimeFieldFlags));
        private static FieldInfo GetToolDrivenByAnimEventField() => toolDrivenByAnimEventField ?? (toolDrivenByAnimEventField = typeof(ToolComponent).GetField("_is_driven_by_anim_event", RuntimeFieldFlags));
        private static FieldInfo GetToolPlayingAnimationField() => toolPlayingAnimationField ?? (toolPlayingAnimationField = typeof(ToolComponent).GetField("_playing_animation", RuntimeFieldFlags));
        private static FieldInfo GetToolIsUsingField() => toolIsUsingField ?? (toolIsUsingField = typeof(ToolComponent).GetField("_is_using_tool", RuntimeFieldFlags));
        private static FieldInfo GetToolTriedToStopField() => toolTriedToStopField ?? (toolTriedToStopField = typeof(ToolComponent).GetField("_tried_to_stop", RuntimeFieldFlags));
        private static FieldInfo GetToolWasUsingField() => toolWasUsingField ?? (toolWasUsingField = typeof(ToolComponent).GetField("_was_using_tool", RuntimeFieldFlags));
        private static FieldInfo GetToolActionStartTimeField() => toolActionStartTimeField ?? (toolActionStartTimeField = typeof(ToolComponent).GetField("_action_start_time", RuntimeFieldFlags));
        private static FieldInfo GetToolCurrentToolField() => toolCurrentToolField ?? (toolCurrentToolField = typeof(ToolComponent).GetField("_current_tool", RuntimeFieldFlags));
        private static FieldInfo GetAttackPerformingField() => attackPerformingField ?? (attackPerformingField = typeof(BaseCharacterAttack).GetField("performing", RuntimeFieldFlags));
        private static FieldInfo GetAttackAnimBasedTimingField() => attackAnimBasedTimingField ?? (attackAnimBasedTimingField = typeof(BaseCharacterAttack).GetField("anim_based_timing", RuntimeFieldFlags));
        private static FieldInfo GetAttackSuccessedField() => attackSuccessedField ?? (attackSuccessedField = typeof(BaseCharacterAttack).GetField("successed", RuntimeFieldFlags));
        private static FieldInfo GetAttackUsingItemField() => attackUsingItemField ?? (attackUsingItemField = typeof(BaseCharacterAttack).GetField("using_item", RuntimeFieldFlags));
        private static FieldInfo GetAttackStoppedTimeField() => attackStoppedTimeField ?? (attackStoppedTimeField = typeof(BaseCharacterAttack).GetField("_stopped_time", RuntimeFieldFlags));

        private static void BuildFingerprints(PlayerParitySnapshot snapshot)
        {
            snapshot.StatsFingerprint = BuildStatsFingerprint(snapshot);
            snapshot.ActionFingerprint = BuildActionFingerprint(snapshot);
            snapshot.Fingerprint = snapshot.StatsFingerprint + "\nACTION\n" + snapshot.ActionFingerprint;
        }

        private static string BuildStatsFingerprint(PlayerParitySnapshot snapshot)
        {
            // Personal maximum stats remain in the legacy wire layout but must
            // neither trigger campaign sends nor be applied by updated receivers.
            string campaignFingerprint = snapshot.CampaignFingerprint;
            if (campaignFingerprint == null)
            {
                GameRes campaign = ProjectCampaignParams(
                    PlayerGameResJsonBoundary.Deserialize(
                        snapshot.PlayerParamsJson ?? string.Empty),
                    includeRegisteredDefaults: true);
                campaignFingerprint =
                    BuildCampaignValueFingerprint(campaign);
                snapshot.CampaignFingerprint = campaignFingerprint;
            }

            return campaignFingerprint +
                   "|campaign_revision:" + snapshot.CampaignRevision;
        }

        private static string BuildCampaignValueFingerprint(GameRes campaign)
        {
            if (campaign?.Types == null ||
                campaign.Types.Count > MaxCampaignParamCount)
            {
                throw new InvalidDataException(
                    $"Invalid campaign fingerprint parameter count " +
                    $"{campaign?.Types?.Count ?? -1}");
            }

            var keys = new List<string>(campaign.Types.Count);
            for (int i = 0; i < campaign.Types.Count; i++)
            {
                string key =
                    StateOwnershipPolicy.CanonicalizePlayerGameResParameterKey(
                        campaign.Types[i]);
                if (!keys.Contains(key))
                    keys.Add(key);
            }
            keys.Sort(StringComparer.Ordinal);

            var builder = new StringBuilder(keys.Count * 24);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                float value = campaign.Get(key, 0f);
                if (!StateOwnershipPolicy.IsFiniteReplicatedValue(value))
                {
                    throw new InvalidDataException(
                        $"Campaign parameter '{key}' is not finite");
                }

                if (value == 0f)
                    value = 0f; // Canonicalize negative zero.
                int bits = BitConverter.ToInt32(BitConverter.GetBytes(value), 0);
                builder.Append(key)
                    .Append('=')
                    .Append(bits.ToString("X8"))
                    .Append(';');
            }

            return builder.ToString();
        }

        private static string BuildActionFingerprint(PlayerParitySnapshot snapshot)
        {
            var builder = new StringBuilder(512);
            builder.Append(snapshot.AnimState).Append('|');
            builder.Append(snapshot.ItemType).Append('|');
            builder.Append(snapshot.GlobalState).Append('|');

            bool directionMatters = snapshot.AnimState != (int)CharAnimState.Idle &&
                                    snapshot.AnimState != (int)CharAnimState.Walking;
            directionMatters = directionMatters || snapshot.GlobalState < 0 || snapshot.GlobalState >= 100;
            if (directionMatters)
            {
                builder.Append(snapshot.Direction.x).Append('|');
                builder.Append(snapshot.Direction.y).Append('|');
            }

            builder.Append(snapshot.HasOverhead).Append('|');
            builder.Append(snapshot.OverheadItemJson).Append('|');
            builder.Append(snapshot.ZoneId).Append('|');
            builder.Append(snapshot.SubZoneId).Append('|');
            builder.Append(snapshot.IsInDungeon).Append('|');
            builder.Append(snapshot.DungeonLevel).Append('|');
            builder.Append(snapshot.DungeonPresetName).Append('|');
            builder.Append(snapshot.ControlEnabled).Append('|');
            builder.Append(snapshot.ToolIsUsing).Append('|');
            builder.Append(snapshot.ToolPlayingAnimation).Append('|');
            builder.Append(snapshot.ToolDrivenByAnimEvent).Append('|');
            builder.Append(snapshot.ToolTargetStateChanged).Append('|');
            builder.Append(snapshot.ToolTriedToStop).Append('|');
            builder.Append(snapshot.ToolWasUsing).Append('|');
            builder.Append(snapshot.ToolActionDelay).Append('|');
            builder.Append(snapshot.ToolCurrentType).Append('|');
            builder.Append(snapshot.ToolTargetUniqueId).Append('|');
            builder.Append(snapshot.ToolTargetObjId).Append('|');
            builder.Append(snapshot.ToolTargetCustomTag).Append('|');
            builder.Append(Mathf.Round(snapshot.ToolTargetPosition.x * 10f) / 10f).Append('|');
            builder.Append(Mathf.Round(snapshot.ToolTargetPosition.y * 10f) / 10f).Append('|');
            builder.Append(snapshot.AttackPerforming).Append('|');
            builder.Append(snapshot.AttackType).Append('|');
            builder.Append(snapshot.AttackAnimBasedTiming).Append('|');
            builder.Append(snapshot.AttackUsingItem).Append('|');
            builder.Append(snapshot.AttackSuccessed);
            return builder.ToString();
        }

        private static byte[] SerializeSnapshot(PlayerParitySnapshot snapshot)
        {
            RequireMixedPayloadCoverage();
            using (var stream = new MemoryStream(2048))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(snapshot.Version);
                writer.Write(snapshot.OriginSteamId);
                writer.Write(snapshot.TransportSessionNonce);
                writer.Write(snapshot.Sequence);
                PlayerParityPoseStampCodec.Write(
                    writer,
                    snapshot.PoseSequence,
                    snapshot.OwnerKind,
                    snapshot.ActionSequence);
                writer.Write(snapshot.GameTime);
                writer.Write(snapshot.CampaignRevision);
                writer.Write(snapshot.CampaignBodyCapacity);
                writer.Write(snapshot.CampaignAcknowledgements.Count);
                for (int i = 0;
                     i < snapshot.CampaignAcknowledgements.Count;
                     i++)
                {
                    writer.Write(
                        snapshot.CampaignAcknowledgements[i].OriginSteamId);
                    writer.Write(
                        snapshot.CampaignAcknowledgements[i]
                            .OriginTransportSessionNonce);
                    writer.Write(
                        snapshot.CampaignAcknowledgements[i].Sequence);
                }
                writer.Write(snapshot.PlayerParamsJson ?? string.Empty);
                writer.Write(snapshot.MaxHp);
                writer.Write(snapshot.MaxEnergy);
                writer.Write(snapshot.MaxSanity);

                writer.Write(snapshot.BuffJsons.Count);
                for (int i = 0; i < snapshot.BuffJsons.Count; i++)
                {
                    writer.Write(snapshot.BuffJsons[i] ?? string.Empty);
                }

                writer.Write(snapshot.AnimState);
                writer.Write(snapshot.ItemType);
                writer.Write(snapshot.GlobalState);
                writer.Write(snapshot.Direction.x);
                writer.Write(snapshot.Direction.y);
                writer.Write(snapshot.HasOverhead);
                writer.Write(snapshot.OverheadItemJson ?? string.Empty);
                writer.Write(snapshot.ZoneId ?? string.Empty);
                writer.Write(snapshot.SubZoneId ?? string.Empty);
                writer.Write(snapshot.IsInDungeon);
                writer.Write(snapshot.DungeonLevel);
                writer.Write(snapshot.DungeonPresetName ?? string.Empty);
                writer.Write(snapshot.ControlEnabled);
                writer.Write(snapshot.ToolIsUsing);
                writer.Write(snapshot.ToolPlayingAnimation);
                writer.Write(snapshot.ToolDrivenByAnimEvent);
                writer.Write(snapshot.ToolTargetStateChanged);
                writer.Write(snapshot.ToolTriedToStop);
                writer.Write(snapshot.ToolWasUsing);
                writer.Write(snapshot.ToolActionDelay);
                writer.Write(snapshot.ToolActionElapsed);
                writer.Write(snapshot.ToolCurrentType);
                writer.Write(snapshot.ToolTargetUniqueId);
                writer.Write(snapshot.ToolTargetObjId ?? string.Empty);
                writer.Write(snapshot.ToolTargetCustomTag ?? string.Empty);
                WriteVector3(writer, snapshot.ToolTargetPosition);
                writer.Write(snapshot.AttackPerforming);
                writer.Write(snapshot.AttackType);
                writer.Write(snapshot.AttackAnimBasedTiming);
                writer.Write(snapshot.AttackUsingItem);
                writer.Write(snapshot.AttackSuccessed);
                writer.Write(snapshot.AttackStoppedElapsed);

                writer.Flush();
                return stream.ToArray();
            }
        }

        private static PlayerParitySnapshot DeserializeSnapshot(byte[] payload)
        {
            RequireMixedPayloadCoverage();
            using (var stream = new MemoryStream(payload, writable: false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                var snapshot = new PlayerParitySnapshot
                {
                    Version = reader.ReadByte()
                };

                if (snapshot.Version != PayloadVersion)
                {
                    throw new InvalidDataException($"Unsupported player parity payload version {snapshot.Version}");
                }

                snapshot.OriginSteamId = reader.ReadUInt64();
                snapshot.TransportSessionNonce = reader.ReadUInt64();
                snapshot.Sequence = reader.ReadUInt64();
                // An invalid stamp is refused here, before the fields after it are read and before any state changes.
                if (!PlayerParityPoseStampCodec.TryRead(
                        reader,
                        out snapshot.PoseSequence,
                        out snapshot.OwnerKind,
                        out snapshot.ActionSequence))
                {
                    throw new InvalidDataException("Invalid player parity pose stamp");
                }
                snapshot.GameTime = reader.ReadSingle();
                snapshot.CampaignRevision = reader.ReadUInt64();
                snapshot.CampaignBodyCapacity = reader.ReadSingle();
                if (!PlayerCampaignBaselineCodec.IsValidBodyCapacity(
                        snapshot.CampaignBodyCapacity))
                    throw new InvalidDataException(
                        "Invalid typed campaign body-capacity value");
                int acknowledgementCount = reader.ReadInt32();
                if (acknowledgementCount < 0 ||
                    acknowledgementCount > MaxCampaignAcknowledgementCount)
                {
                    throw new InvalidDataException(
                        $"Invalid campaign acknowledgement count " +
                        acknowledgementCount);
                }

                snapshot.CampaignAcknowledgements =
                    new List<CampaignSequenceAcknowledgement>(
                        acknowledgementCount);
                var acknowledgedOrigins = new HashSet<ulong>();
                for (int i = 0; i < acknowledgementCount; i++)
                {
                    ulong originSteamId = reader.ReadUInt64();
                    ulong originTransportSessionNonce = reader.ReadUInt64();
                    ulong sequence = reader.ReadUInt64();
                    if (originSteamId == 0UL ||
                        originTransportSessionNonce == 0UL ||
                        sequence == 0U ||
                        !acknowledgedOrigins.Add(originSteamId))
                    {
                        throw new InvalidDataException(
                            "Invalid campaign acknowledgement entry");
                    }

                    snapshot.CampaignAcknowledgements.Add(
                        new CampaignSequenceAcknowledgement
                        {
                            OriginSteamId = originSteamId,
                            OriginTransportSessionNonce =
                                originTransportSessionNonce,
                            Sequence = sequence
                        });
                }
                snapshot.PlayerParamsJson = BoundedBinaryReads.ReadString(reader);
                snapshot.MaxHp = reader.ReadInt32();
                snapshot.MaxEnergy = reader.ReadInt32();
                snapshot.MaxSanity = reader.ReadInt32();

                int buffCount = reader.ReadInt32();
                if (buffCount < 0 || buffCount > MaxBuffCount)
                {
                    throw new InvalidDataException($"Invalid buff count {buffCount}");
                }

                snapshot.BuffJsons = new List<string>(buffCount);
                for (int i = 0; i < buffCount; i++)
                {
                    snapshot.BuffJsons.Add(BoundedBinaryReads.ReadString(reader));
                }

                snapshot.AnimState = reader.ReadInt32();
                snapshot.ItemType = reader.ReadInt32();
                snapshot.GlobalState = reader.ReadInt32();
                snapshot.Direction = new Vector2(reader.ReadSingle(), reader.ReadSingle());
                snapshot.HasOverhead = reader.ReadBoolean();
                snapshot.OverheadItemJson = BoundedBinaryReads.ReadString(reader);

                if (snapshot.Version >= PayloadVersion)
                {
                    snapshot.ZoneId = BoundedBinaryReads.ReadString(reader);
                    snapshot.SubZoneId = BoundedBinaryReads.ReadString(reader);
                    snapshot.IsInDungeon = reader.ReadBoolean();
                    snapshot.DungeonLevel = reader.ReadInt32();
                    snapshot.DungeonPresetName = BoundedBinaryReads.ReadString(reader);
                    snapshot.ControlEnabled = reader.ReadBoolean();
                    snapshot.ToolIsUsing = reader.ReadBoolean();
                    snapshot.ToolPlayingAnimation = reader.ReadBoolean();
                    snapshot.ToolDrivenByAnimEvent = reader.ReadBoolean();
                    snapshot.ToolTargetStateChanged = reader.ReadBoolean();
                    snapshot.ToolTriedToStop = reader.ReadBoolean();
                    snapshot.ToolWasUsing = reader.ReadBoolean();
                    snapshot.ToolActionDelay = reader.ReadInt32();
                    snapshot.ToolActionElapsed = reader.ReadSingle();
                    snapshot.ToolCurrentType = reader.ReadInt32();
                    snapshot.ToolTargetUniqueId = reader.ReadInt64();
                    snapshot.ToolTargetObjId = BoundedBinaryReads.ReadString(reader);
                    snapshot.ToolTargetCustomTag = BoundedBinaryReads.ReadString(reader);
                    snapshot.ToolTargetPosition = ReadVector3(reader);
                    snapshot.AttackPerforming = reader.ReadBoolean();
                    snapshot.AttackType = reader.ReadInt32();
                    snapshot.AttackAnimBasedTiming = reader.ReadBoolean();
                    snapshot.AttackUsingItem = reader.ReadBoolean();
                    snapshot.AttackSuccessed = reader.ReadBoolean();
                    snapshot.AttackStoppedElapsed = reader.ReadSingle();
                }

                if (stream.Position != stream.Length)
                    throw new InvalidDataException("Player parity payload contains trailing fields");
                BuildFingerprints(snapshot);
                return snapshot;
            }
        }

        private static void RequireMixedPayloadCoverage()
        {
            if (!MixedPayloadManifestValid)
                throw new InvalidDataException("Player parity or GameRes field manifest does not cover the record");
        }

        private static void RequireParameterBagCoverage(GameRes parameters)
        {
            if (parameters == null || !StateFieldRecordGuard.EnsureCoverage(
                    StateFieldManifest.PlayerGameResPayloadId, parameters.GetType()))
                throw new InvalidDataException("Player GameRes source or install target has unclassified fields");
        }

        private static void WriteVector3(BinaryWriter writer, Vector3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static Vector3 ReadVector3(BinaryReader reader)
        {
            return new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        internal sealed partial class PlayerParitySnapshot
        {
            public byte Version;
            public uint PoseSequence;
            public byte OwnerKind;
            public uint ActionSequence;
            public float GameTime;
            public int MaxHp;
            public int MaxEnergy;
            public int MaxSanity;
            public List<string> BuffJsons;
            public int AnimState;
            public int ItemType;
            public int GlobalState;
            public Vector2 Direction;
            public bool HasOverhead;
            public string OverheadItemJson;
            public string ZoneId = string.Empty;
            public string SubZoneId = string.Empty;
            public bool IsInDungeon;
            public int DungeonLevel = -1;
            public string DungeonPresetName = string.Empty;
            public bool ControlEnabled = true;
            public bool ToolIsUsing;
            public bool ToolPlayingAnimation;
            public bool ToolDrivenByAnimEvent;
            public bool ToolTargetStateChanged;
            public bool ToolTriedToStop;
            public bool ToolWasUsing;
            public int ToolActionDelay;
            public float ToolActionElapsed = -1f;
            public int ToolCurrentType;
            public long ToolTargetUniqueId = -1L;
            public string ToolTargetObjId = string.Empty;
            public string ToolTargetCustomTag = string.Empty;
            public Vector3 ToolTargetPosition;
            public bool AttackPerforming;
            public int AttackType = -1;
            public bool AttackAnimBasedTiming;
            public bool AttackUsingItem;
            public bool AttackSuccessed;
            public float AttackStoppedElapsed = -1f;
        }

    }
}
