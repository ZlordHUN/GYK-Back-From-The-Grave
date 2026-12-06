using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Session-bound complete weather snapshots. Clock application is owned by
    /// GameTimeSync; cinematic/local presentation stays in the matching local
    /// environment context. Native presentation callbacks are not an atomic ACK.
    /// </summary>
    public partial class WeatherSync : MonoBehaviour
    {
        private const float SyncIntervalSeconds = 2f;
        private const float RetryIntervalSeconds = 1f;
        private const float DeferredPresentationLifetimeSeconds = 10f;
        private static WeatherSync _instance;
        public static WeatherSync Instance => _instance;
        private bool isSyncEnabled;
        private object receiverSubscriptionCycle;
        private SteamP2PManager receiverSubscriptionTransport;
        public bool IsStateReceiverReady => isSyncEnabled && isActiveAndEnabled &&
            receiverSubscriptionTransport != null &&
            ReferenceEquals(receiverSubscriptionTransport, SteamP2PManager.Instance);

        private ActorOperationSessionBinding sequenceBinding;
        private ulong lastSentSequence, lastAppliedSequence;
        // A replacement component in the same application must not reuse old
        // offer identities or accept periodic snapshots that were already stale.
        // Keep only the active session tuple, not an unbounded session history.
        private static ActorOperationSessionBinding retainedSequenceBinding;
        private static ulong retainedSentSequence, retainedAppliedSequence;
        private bool sendingSnapshot, applyingSnapshot;
        private float nextSendAt, retryNotBefore, nextWarningAt;
        private int lastSentDay = -1;
        private DeferredPresentation deferredPresentation;
        private object presentationCycle = new object();

        private sealed class DeferredPresentation
        {
            internal WeatherSnapshot Snapshot;
            internal WeatherSnapshotState Lifetime;
            internal ActorOperationSessionBinding Binding;
            internal CSteamID Sender;
            internal SteamP2PManager Transport;
            internal object Cycle, Subscription;
            internal float ExpiresAt, RetryAt;
        }

        private void InvalidateDeferredPresentation()
        {
            deferredPresentation = null;
            receiverBaselineLifetime = null;
            presentationCycle = new object();
        }

        private void Awake()
        {
            if (_instance != null && _instance != this) { Destroy(gameObject); return; }
            _instance = this;
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo("[WeatherSync] Initialized");
        }

        private void OnEnable()
        {
            InvalidateDeferredPresentation();
            object cycle = new object();
            receiverSubscriptionCycle = cycle;
            receiverSubscriptionTransport = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport != null)
            {
                transport.OnWeatherSyncReceived -= OnWeatherSyncReceived;
                transport.OnWeatherSyncReceived += OnWeatherSyncReceived;
            }
            if (ReferenceEquals(receiverSubscriptionCycle, cycle) && isActiveAndEnabled &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport))
                receiverSubscriptionTransport = transport;
        }

        private void OnDisable()
        {
            InvalidateDeferredPresentation();
            receiverSubscriptionCycle = null;
            receiverSubscriptionTransport = null;
            try
            {
                if (SteamP2PManager.Instance != null)
                    SteamP2PManager.Instance.OnWeatherSyncReceived -= OnWeatherSyncReceived;
            }
            finally
            {
                receiverSubscriptionCycle = null;
                receiverSubscriptionTransport = null;
            }
        }

        public void EnableSync()
        {
            InvalidateDeferredPresentation();
            isSyncEnabled = true;
            nextSendAt = retryNotBefore = 0f;
            lastSentDay = -1;
            // Accepted cursors belong to the application epoch, not an enable cycle.
            CoopMod.Logger.LogInfo("[WeatherSync] Sync enabled");
            if (OnlineCoopManager.Instance?.IsHost == true) SendWeatherSync();
        }

        public void DisableSync()
        {
            InvalidateDeferredPresentation();
            isSyncEnabled = false;
            CoopMod.Logger.LogInfo("[WeatherSync] Sync disabled");
        }

        private void Update()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                TryReplayDeferredPresentation();
                if (!IsStateReceiverReady || OnlineCoopManager.Instance?.IsHost != true ||
                    MainGame.me?.save == null) return;
                if (MainGame.me.save.day == lastSentDay && Time.realtimeSinceStartup < nextSendAt) return;
                SendWeatherSync();
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.Weather", __hotSection); }
        }

        public void SendWeatherSync()
        {
            if (sendingSnapshot || applyingSnapshot || !IsStateReceiverReady ||
                !MainGame.game_started || Time.realtimeSinceStartup < retryNotBefore ||
                SyncBehaviour.GlobalRemoteApplyActive) return;
            sendingSnapshot = true;
            retryNotBefore = Time.realtimeSinceStartup + RetryIntervalSeconds;
            try
            {
                // Freeze native inputs before callback-capable Steam identity queries.
                if (!WeatherSnapshotState.TryCapture(out var capture) ||
                    !TryGetSession(ActorOperationSessionRole.Host, out var binding)) return;
                EnsureSequenceBinding(binding);
                var transport = SteamP2PManager.Instance;
                if (lastSentSequence == ulong.MaxValue || !capture.IsStillCurrent() ||
                    !WeatherSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        lastSentSequence + 1, capture.Snapshot, out var payload) ||
                    !IsCurrentSession(binding) || !capture.IsStillCurrent() ||
                    !HasPassiveAuthority(binding, transport)) return;
                // Reserve before transport callbacks; recapture never reuses old bytes.
                lastSentSequence++;
                retainedSentSequence = lastSentSequence;
                ulong sequence = lastSentSequence;
                bool accepted = transport.BroadcastWeatherSync(payload, () =>
                    IsCurrentSession(binding) && capture.IsStillCurrent() &&
                    HasPassiveAuthority(binding, transport) && lastSentSequence == sequence);
                if (accepted && IsCurrentSession(binding) && capture.IsStillCurrent() &&
                    HasPassiveAuthority(binding, transport))
                {
                    lastSentDay = capture.Snapshot.Day;
                    nextSendAt = Time.realtimeSinceStartup + SyncIntervalSeconds;
                    retryNotBefore = 0f;
                }
            }
            catch (Exception ex) { Warn("Could not capture complete weather snapshot: " + ex.Message); }
            finally { sendingSnapshot = false; }
        }

        internal bool CanReceiveFrom(CSteamID sender)
        {
            try { return TryGetAuthorizedSender(sender, out _); }
            catch (Exception) { return false; }
        }

        private void OnWeatherSyncReceived(CSteamID sender, byte[] payload)
            => ApplyWeather(sender, payload, null);

        private WeatherBaselineApplyResult ApplyWeather(CSteamID sender, byte[] payload, Func<bool> isStillReady)
        {
            if (applyingSnapshot || sendingSnapshot || !IsStateReceiverReady || !MainGame.game_started)
                return WeatherBaselineApplyResult.Rejected;
            // A running scene holds a temporary environment on this machine: the stream must not undo it (slice d-cov5w).
            // Normal receives resume when the scene restores it.
            // Safety net: a hold whose graph is no longer running is released here, so a receive is never blocked for good.
            if (EnvironmentHold.IsHeld)
                EnvironmentHold.ReleaseStaleHolds(message => CoopMod.Logger.LogInfo("[WeatherSync] " + message));
            if (!EnvironmentHold.StreamMayApply())
                return WeatherBaselineApplyResult.Rejected;
            applyingSnapshot = true;
            object cycle = presentationCycle, subscription = receiverSubscriptionCycle;
            float receivedAt = Time.realtimeSinceStartup;
            try
            {
                if (!WeatherSnapshotState.TryCapture(out var capture) ||
                    !TryGetAuthorizedSender(sender, out var binding)) return WeatherBaselineApplyResult.Rejected;
                if (!WeatherSnapshotCodec.TryDecode(payload, binding.LobbyId, binding.HostSteamId,
                        binding.Epoch, out var snapshot)) return WeatherBaselineApplyResult.Rejected;
                EnsureSequenceBinding(binding);
                var transport = SteamP2PManager.Instance;
                if ((isStillReady != null && !isStillReady()) || !capture.IsStillCurrent() ||
                    !HasPassiveAuthority(binding, transport) || !IsPresentationCycleCurrent(cycle, subscription))
                    return WeatherBaselineApplyResult.Rejected;
                if (snapshot.Sequence <= lastAppliedSequence)
                {
                    // A targeted offer overtaken by periodic weather requests a
                    // newer capture; only the coordinator can re-ACK an exact
                    // retained installation without applying it again.
                    if (isStillReady == null || !TryGetAuthorizedSender(sender, out var staleSession) ||
                        !SameSession(staleSession, binding) || !isStillReady() || !capture.IsStillCurrent() ||
                        !HasPassiveAuthority(binding, transport) || !IsPresentationCycleCurrent(cycle, subscription))
                        return WeatherBaselineApplyResult.Rejected;
                    return WeatherBaselineApplyResult.Stale;
                }
                // An eligible newer candidate supersedes deferred work even if
                // its resource preparation fails. Never replay an older view.
                deferredPresentation = null;
                if (!capture.TryPrepare(snapshot, out var prepared)) return WeatherBaselineApplyResult.Rejected;
                if (!TryGetAuthorizedSender(sender, out var current) || !SameSession(current, binding) ||
                    (isStillReady != null && !isStillReady()) ||
                    !capture.IsStillCurrent() || !HasPassiveAuthority(binding, transport) ||
                    snapshot.Sequence <= lastAppliedSequence || !IsPresentationCycleCurrent(cycle, subscription))
                    return WeatherBaselineApplyResult.Rejected;

                // All assets and target mappings are ready before the first write.
                // UpdateWeather/Deserialize/controller callbacks remain non-atomic;
                // a thrown or invalidated presentation does not certify a baseline.
                if (!prepared.Apply(() => TryGetAuthorizedSender(sender, out var authorized) && SameSession(authorized, binding) &&
                    (isStillReady == null || isStillReady()) &&
                    prepared.IsContextCurrent() &&
                    HasPassiveAuthority(binding, transport) && IsPresentationCycleCurrent(cycle, subscription)))
                    return WeatherBaselineApplyResult.Rejected;
                if (!TryGetAuthorizedSender(sender, out current) || !SameSession(current, binding) ||
                    (isStillReady != null && !isStillReady()) ||
                    !prepared.IsContextCurrent() || !HasPassiveAuthority(binding, transport) ||
                    snapshot.Sequence <= lastAppliedSequence || !IsPresentationCycleCurrent(cycle, subscription))
                    return WeatherBaselineApplyResult.Rejected;
                lastAppliedSequence = snapshot.Sequence;
                retainedAppliedSequence = lastAppliedSequence;
                if (isStillReady != null)
                    RetainReceiverBaselineLifetime(capture, binding, transport, cycle, subscription);
                if (!prepared.IncludesPresentation && Time.realtimeSinceStartup < receivedAt + DeferredPresentationLifetimeSeconds)
                    deferredPresentation = new DeferredPresentation
                    {
                        Snapshot = snapshot, Lifetime = capture, Binding = binding, Sender = sender,
                        Transport = transport, Cycle = cycle, Subscription = subscription,
                        ExpiresAt = receivedAt + DeferredPresentationLifetimeSeconds,
                        RetryAt = Time.realtimeSinceStartup + RetryIntervalSeconds
                    };
                return WeatherBaselineApplyResult.Applied;
            }
            catch (Exception ex)
            {
                Warn("Weather snapshot deferred; native presentation may be partial: " + ex.Message);
                return WeatherBaselineApplyResult.Rejected;
            }
            finally { applyingSnapshot = false; }
        }

        private bool IsPresentationCycleCurrent(object cycle, object subscription) =>
            ReferenceEquals(presentationCycle, cycle) && ReferenceEquals(receiverSubscriptionCycle, subscription) &&
            IsStateReceiverReady && MainGame.game_started;

        private bool IsDeferredPresentationCurrent(DeferredPresentation pending) =>
            ReferenceEquals(deferredPresentation, pending) &&
            Time.realtimeSinceStartup < pending.ExpiresAt &&
            IsPresentationCycleCurrent(pending.Cycle, pending.Subscription) &&
            pending.Snapshot.Sequence == lastAppliedSequence &&
            pending.Lifetime.IsNativeLifetimeCurrent() && HasPassiveAuthority(pending.Binding, pending.Transport);

        private void TryReplayDeferredPresentation()
        {
            var pending = deferredPresentation;
            if (pending == null || applyingSnapshot || sendingSnapshot) return;
            // A deferred presentation of a snapshot received before the hold must not replay over it.
            if (!EnvironmentHold.StreamMayApply())
            {
                deferredPresentation = null;
                return;
            }
            bool applyingPresentation = false;
            try
            {
                // Cheap lifetime checks run every frame. Native capture, Steam
                // membership checks and resource retries are bounded to 1 Hz.
                if (!IsDeferredPresentationCurrent(pending))
                {
                    deferredPresentation = null;
                    return;
                }
                if (Time.realtimeSinceStartup < pending.RetryAt || SyncBehaviour.GlobalRemoteApplyActive) return;
                pending.RetryAt = Time.realtimeSinceStartup + RetryIntervalSeconds;
                applyingSnapshot = true;
                if (!TryGetAuthorizedSender(pending.Sender, out var current) || !SameSession(current, pending.Binding) ||
                    !IsDeferredPresentationCurrent(pending))
                {
                    if (ReferenceEquals(deferredPresentation, pending)) deferredPresentation = null;
                    return;
                }
                // The original capture is only a lifetime marker. Fresh shared
                // values must survive this presentation-only preparation.
                if (!WeatherSnapshotState.TryCapture(out var capture) ||
                    !capture.MatchesPresentationContext(pending.Snapshot) ||
                    !capture.TryPreparePresentation(pending.Snapshot, out var prepared)) return;
                if (!TryGetAuthorizedSender(pending.Sender, out current) || !SameSession(current, pending.Binding) ||
                    !IsDeferredPresentationCurrent(pending))
                {
                    if (ReferenceEquals(deferredPresentation, pending)) deferredPresentation = null;
                    return;
                }
                if (!capture.IsStillCurrent()) return;
                applyingPresentation = true;
                // A failed native callback can have partial effects. Do not keep
                // replaying that candidate; a fresh host snapshot can recover it.
                prepared.Apply(() => TryGetAuthorizedSender(pending.Sender, out var authorized) &&
                    SameSession(authorized, pending.Binding) &&
                    prepared.IsContextCurrent() && IsDeferredPresentationCurrent(pending));
            }
            catch (Exception ex) { Warn("Deferred weather presentation could not complete: " + ex.Message); }
            finally
            {
                if (ReferenceEquals(deferredPresentation, pending) &&
                    (applyingPresentation || !IsDeferredPresentationCurrent(pending))) deferredPresentation = null;
                applyingSnapshot = false;
            }
        }

        private bool TryGetAuthorizedSender(CSteamID sender, out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!TryGetSession(ActorOperationSessionRole.Client, out binding) ||
                sender.m_SteamID != binding.HostSteamId) return false;
            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsPeerCompatibilityValidated(sender)) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(new CSteamID(binding.LobbyId));
            if (count < 1 || count > 4) return false;
            bool found = false;
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(binding.LobbyId), i) == sender) found = true;
            return found && ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                IsCurrentSession(binding) && HasPassiveAuthority(binding, SteamP2PManager.Instance, requireSequenceBinding: false);
        }

        private bool TryGetSession(ActorOperationSessionRole role, out ActorOperationSessionBinding binding)
        {
            binding = null;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            var transport = SteamP2PManager.Instance;
            if (!isSyncEnabled || !IsStateReceiverReady || !SteamManager.Initialized ||
                online?.IsOnlineCoopEnabled != true || online.IsHost != (role == ActorOperationSessionRole.Host) ||
                lobby?.IsInLobby != true || lobby.CurrentLobbyID == CSteamID.Nil) return false;
            CSteamID lobbyId = lobby.CurrentLobbyID, actor = SteamUser.GetSteamID();
            CSteamID host = SteamMatchmaking.GetLobbyOwner(lobbyId);
            CSteamID currentActor = SteamUser.GetSteamID();
            return SteamManager.Initialized && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                online.IsOnlineCoopEnabled && online.IsHost == (role == ActorOperationSessionRole.Host) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby && lobby.CurrentLobbyID == lobbyId &&
                ReferenceEquals(SteamP2PManager.Instance, transport) && IsStateReceiverReady && currentActor == actor &&
                ActorOperationSession.TryGetCurrent(lobbyId.m_SteamID, actor.m_SteamID, host.m_SteamID, out binding, out _) &&
                binding != null && binding.Role == role;
        }

        private bool IsCurrentSession(ActorOperationSessionBinding expected) =>
            expected != null && TryGetSession(expected.Role, out var current) && SameSession(expected, current);

        private bool HasPassiveAuthority(ActorOperationSessionBinding expected, SteamP2PManager transport,
            bool requireSequenceBinding = true) =>
            expected != null && ReferenceEquals(Instance, this) && IsStateReceiverReady && SteamManager.Initialized &&
            transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
            OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true &&
            OnlineCoopManager.Instance.IsHost == (expected.Role == ActorOperationSessionRole.Host) &&
            SteamLobbyManager.Instance?.IsInLobby == true &&
            SteamLobbyManager.Instance.CurrentLobbyID.m_SteamID == expected.LobbyId &&
            (!requireSequenceBinding || SameSession(sequenceBinding, expected)) &&
            ActorOperationSession.TryGetCurrent(expected.LobbyId, expected.LocalActorSteamId, expected.HostSteamId,
                out var current, out _) && SameSession(expected, current);

        private void EnsureSequenceBinding(ActorOperationSessionBinding binding)
        {
            if (!SameSession(sequenceBinding, binding))
            {
                sequenceBinding = binding;
                lastSentSequence = lastAppliedSequence = 0;
            }
            if (!SameSession(retainedSequenceBinding, binding))
            {
                retainedSequenceBinding = binding;
                retainedSentSequence = retainedAppliedSequence = 0;
            }
            lastSentSequence = Math.Max(lastSentSequence, retainedSentSequence);
            lastAppliedSequence = Math.Max(lastAppliedSequence, retainedAppliedSequence);
        }

        private static bool SameSession(ActorOperationSessionBinding a, ActorOperationSessionBinding b) =>
            a != null && b != null && a.LobbyId == b.LobbyId && a.HostSteamId == b.HostSteamId &&
            a.Epoch == b.Epoch && a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;

        private void Warn(string message)
        {
            if (Time.realtimeSinceStartup < nextWarningAt) return;
            nextWarningAt = Time.realtimeSinceStartup + SyncIntervalSeconds;
            CoopMod.Logger.LogWarning("[WeatherSync] " + (message.Length > 240 ? message.Substring(0, 240) : message));
        }
    }
}
