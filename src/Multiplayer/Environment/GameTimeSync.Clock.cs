using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameTimeSync
    {
        private readonly AuthoritativeClockCatchUp clockCatchUp = new AuthoritativeClockCatchUp();

        // The host's catch-up state, read by the campaign records (watermark restore and capture).
        internal AuthoritativeClockCatchUp CatchUpForRecords => clockCatchUp;
        private ActorOperationSessionBinding clockSession;
        private object clockLifetime = new object();
        private CampaignRecordsBinding campaignRecordsRestoreBinding;
        private bool preserveCampaignWatermarkOnNextEnable;
        private bool capturingClockTarget;
        private bool publishingHostClock;
        private TimeSyncMessage latestNormalClock;
        private NativeClockCatchUpTarget latestNormalTarget;

        private void ResetClockCatchUp()
        {
            clockLifetime = new object();
            clockSession = null;
            latestNormalClock = null;
            latestNormalTarget = null;
            clockCatchUp.Reset();
            clockCatchUp.DailyWatermarkMoved = null;
        }

        // Reset the real catch-up owner before campaign restore, while the lane is still gated. The matching
        // OnSyncEnabled must retain the just-restored watermark instead of clearing it a second time.
        internal bool TryPrepareCampaignRecordsRestore(CampaignRecordsBinding binding)
        {
            if (binding == null || binding.CampaignId == Guid.Empty ||
                !IsCurrentCampaignRecordsBinding(binding)) return false;
            if (campaignRecordsRestoreBinding != null && campaignRecordsRestoreBinding.SameWorld(binding))
                return true;
            ResetClockCatchUp();
            campaignRecordsRestoreBinding = binding;
            preserveCampaignWatermarkOnNextEnable = true;
            return true;
        }

        private static bool IsCurrentCampaignRecordsBinding(CampaignRecordsBinding binding)
        {
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            return binding != null && transport != null && session?.Role == ActorOperationSessionRole.Host &&
                session.LobbyId == binding.LobbyId && session.LocalActorSteamId == binding.LocalActorSteamId &&
                session.HostSteamId == binding.HostSteamId && session.Epoch == binding.Epoch &&
                transport.ActiveWorldGenerationId == binding.WorldGenerationId &&
                transport.IsCurrentWorldEntryAdmissionSession(session);
        }

        private bool PreservePreparedCampaignWatermark() =>
            campaignRecordsRestoreBinding != null && preserveCampaignWatermarkOnNextEnable &&
            CampaignRecordsBinder.IsBoundTo(campaignRecordsRestoreBinding) &&
            IsCurrentCampaignRecordsBinding(campaignRecordsRestoreBinding);

        // One frozen sample is shared by the ordinary datagram and, when waking,
        // the reliable WakeAll tail. Native clock reads cannot be repeated after
        // transport callbacks under a sequence belonging to an earlier sample.
        private bool TryBroadcastHostClock(out TimeSyncMessage message, out Func<bool> isStillCurrent)
        {
            message = null; isStillCurrent = null;
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || publishingHostClock ||
                !IsStateReceiverReady || !IsOnline || !IsHost || !MainGame.game_started) return false;
            publishingHostClock = true;
            try
            {
                var game = MainGame.me;
                var save = game?.save;
                var player = game?.player;
                var playerData = player?.data;
                var worldRoot = game?.world_root;
                var map = save?.map;
                var objects = WorldMap.objs;
                var transport = SteamP2PManager.Instance;
                object lifetime = clockLifetime, subscription = StateReceiverSubscriptionCycle;
                var clock = TimeOfDay.me;
                if (game == null || save == null || player == null || playerData == null || worldRoot == null ||
                    map == null || objects == null || clock == null || transport == null) return false;
                int day = save.day;
                float rawTime = clock.time_of_day;
                float timeK = clock.GetTimeK();
                bool Bound() => ReferenceEquals(TimeOfDay.me, clock) && game != null && clock != null &&
                    MainGame.game_started && ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                    player != null && worldRoot != null && ReferenceEquals(game.player, player) &&
                    ReferenceEquals(player.data, playerData) && ReferenceEquals(game.world_root, worldRoot) &&
                    ReferenceEquals(save.map, map) && ReferenceEquals(WorldMap.objs, objects) &&
                    ReferenceEquals(SteamP2PManager.Instance, transport) && ReferenceEquals(Instance, this) &&
                    IsStateReceiverReady && IsOnline && IsHost && ReferenceEquals(clockLifetime, lifetime) &&
                    ReferenceEquals(StateReceiverSubscriptionCycle, subscription);
                // Check passive native scalars last, after any lazy singleton
                // lookup. A callback cannot change the advertised timestamp.
                bool Captured() => Bound() && save.day == day && clock.time_of_day == rawTime &&
                    timeK == (rawTime + 1f) / 2f && TimeSyncMessage.EnsureRecordTypeCoverage();
                if (!Captured() || !transport.TryBroadcastTimeSync(day, timeK, Captured, out var frozen) ||
                    frozen == null || !Captured() || !transport.IsTimeSyncPublicationCurrent(frozen)) return false;
                message = frozen;
                isStillCurrent = () => Captured() && transport.IsTimeSyncPublicationCurrent(frozen);
                return true;
            }
            catch (Exception) { return false; }
            finally { publishingHostClock = false; }
        }

        // Legacy public entry point remains available, but all work is now queued
        // for the client's bounded Update pump rather than an unbounded caller.
        public static void ApplyAuthoritativeTime(int day, float timeK)
        {
            var sync = Instance;
            if (sync != null && AuthoritativeClockCatchUp.IsValid(day, timeK) &&
                sync.TryCaptureClockTarget(null, out var target))
                sync.clockCatchUp.Request(target, day, timeK);
        }

        private bool TryCaptureClockTarget(CSteamID? expectedHost, out NativeClockCatchUpTarget target,
            Func<bool> additionalCurrent = null)
        {
            target = null;
            if ((additionalCurrent != null && !TimeSyncMessage.EnsureRecordTypeCoverage()) ||
                capturingClockTarget || !IsStateReceiverReady || !IsOnline || IsHost || !MainGame.game_started) return false;
            capturingClockTarget = true;
            try
            {
                var authority = new ClockAuthority(this, expectedHost, additionalCurrent);
                // Native roots are captured BEFORE the callback-capable Steam
                // queries performed by authority.IsCurrent during initialization.
                Func<bool> timeSyncFieldCoverage = additionalCurrent == null
                    ? null : (Func<bool>)TimeSyncMessage.EnsureRecordTypeCoverage;
                if (!NativeClockCatchUpTarget.TryCapture(authority.IsCurrent, authority.IsStillBound, out var candidate,
                        timeSyncFieldCoverage) ||
                    authority.Binding == null || !candidate.IsStillBound() ||
                    (additionalCurrent != null && !TimeSyncMessage.EnsureRecordTypeCoverage())) return false;
                if (!SameClockSession(clockSession, authority.Binding))
                {
                    clockCatchUp.Reset();
                    latestNormalClock = null;
                    latestNormalTarget = null;
                    clockSession = authority.Binding;
                    // A member restores its stored watermark into this fresh session (decision CE).
                    MemberLocalStateGlue.AttachClockWatermark(clockCatchUp);
                }
                target = candidate;
                return true;
            }
            catch (Exception) { return false; }
            finally { capturingClockTarget = false; }
        }

        private void OnTimeSyncReceived(CSteamID senderID, TimeSyncMessage message)
        {
            var transport = SteamP2PManager.Instance;
            if (!TimeSyncMessage.EnsureRecordTypeCoverage() || message == null || transport == null) return;
            bool Current() => ReferenceEquals(SteamP2PManager.Instance, transport) &&
                transport.IsTimeSyncMessageCurrent(senderID, message);
            // Pin native roots before any callback-capable authority/lease
            // query so a callback cannot make us adopt a replacement save.
            if (!TryCaptureClockTarget(senderID, out var target, Current)) return;
            double skewMinutes = Math.Abs(((double)message.Day - target.Day + message.TimeK - target.CurrentTimeK) * 24d * 60d);
            if (skewMinutes >= ClockSkewDiagnosticMinutes && Time.realtimeSinceStartup >= nextClockSkewDiagnosticAt)
            {
                nextClockSkewDiagnosticAt = Time.realtimeSinceStartup + ClockSkewDiagnosticIntervalSeconds;
                CoopMod.Logger.LogWarning($"[GameTimeSync] Correcting client clock skew of {skewMinutes:F1} in-game minutes " +
                    $"(local={target.Day}:{target.CurrentTimeK:F5}, host={message.Day}:{message.TimeK:F5})");
            }
            // The retained transport lease closes diagnostics/callbacks and
            // survives dispatch for the bounded daily-catch-up pump.
            if (!target.IsStillBound()) return;
            // A running time-lapse on this machine keeps the host's clock out (slice d-cov5j, note EM). The safety net releases a
            // lapse whose graph has ended, so a receive is never blocked for good.
            if (EnvironmentHold.IsHeldFor(EnvironmentHold.ClockKind))
            {
                EnvironmentHold.ReleaseStaleHolds(message2 => CoopMod.Logger.LogWarning("[GameTimeSync] " + message2));
                if (EnvironmentHold.IsHeldFor(EnvironmentHold.ClockKind)) return;
            }
            // Publish retained normal intent before callback-capable Request.
            // An older unseen wake can arrive there and must defer THIS sample;
            // never overwrite a nested newer normal after Request returns.
            latestNormalClock = message;
            latestNormalTarget = target;
            clockCatchUp.Request(target, message.Day, message.TimeK);
        }

        // Protocol 31 requires the exact session-bearing body, even for WakeAll.
        // Never fall back to an unscoped clockless/optional-tail wake.
        private bool TryHandleClockedWake(CSteamID sender, uint cycle, ref MsgReader reader)
        {
            if (!TimeSyncCodec.TryRead(ref reader, out var message)) return true;
            var transport = SteamP2PManager.Instance;
            Func<bool> wakeLease = null;
            bool Current() => ReferenceEquals(SteamP2PManager.Instance, transport) && (wakeLease == null || wakeLease());
            if (transport == null || !TryCaptureClockTarget(sender, out var target, Current) ||
                !transport.TryAcceptWakeTime(sender, message, out wakeLease) || wakeLease == null ||
                !target.IsStillBound()) return true;
            if (!clockCatchUp.Request(target, message.Day, message.TimeK, () =>
                {
                    if (sleepCycle != cycle || wakeCompletionCycle != cycle || !awaitingLocalWakeCompletion ||
                        !target.IsStillBound() || sleepCycle != cycle ||
                        wakeCompletionCycle != cycle || !awaitingLocalWakeCompletion ||
                        wakeLease == null || !wakeLease()) return;
                    ApplySynchronizedWake();
                }) || !wakeLease() || !target.IsStillBound()) return true;
            sleepCycle = cycle;
            PrepareLocalWakeCompletion(cycle);
            if (!wakeLease() || !target.IsStillBound()) return true;
            // The host has ended fast-forward. Do not accelerate local sleep
            // independently while its exact wake clock catches up over updates.
            fastForwardAuthorized = false;
            ApplySleepClockPolicy();
            if (!wakeLease() || !target.IsStillBound()) return true;
            // Reliable WakeAll can trail a newer ordinary sample. Install the
            // exact wake clock first, then retain that newer sample rather than
            // losing it when the priority request replaces normal catch-up.
            var following = latestNormalClock;
            var followingTarget = latestNormalTarget;
            if (sleepCycle == cycle && target.IsStillBound() && following != null && followingTarget != null &&
                following.LobbyId == message.LobbyId && following.HostSteamId == message.HostSteamId &&
                following.SessionEpoch == message.SessionEpoch && following.Sequence > message.Sequence &&
                followingTarget.IsStillBound() && wakeLease())
                clockCatchUp.Request(followingTarget, following.Day, following.TimeK);
            return true;
        }

        private static bool SameClockSession(ActorOperationSessionBinding left, ActorOperationSessionBinding right) =>
            left != null && ReferenceEquals(left, right) && left.LobbyId == right.LobbyId && left.HostSteamId == right.HostSteamId &&
            left.LocalActorSteamId == right.LocalActorSteamId && left.Epoch == right.Epoch && left.Role == right.Role;

        private sealed class ClockAuthority
        {
            private readonly GameTimeSync sync;
            private readonly OnlineCoopManager online;
            private readonly SteamLobbyManager lobby;
            private readonly SteamP2PManager transport;
            private readonly object subscription, lifetime;
            private readonly ulong lobbyId;
            private readonly CSteamID? expectedHost;
            private readonly Func<bool> additionalCurrent;
            internal ActorOperationSessionBinding Binding { get; }

            internal ClockAuthority(GameTimeSync sync, CSteamID? expectedHost, Func<bool> additionalCurrent)
            {
                this.sync = sync; this.expectedHost = expectedHost;
                this.additionalCurrent = additionalCurrent;
                online = OnlineCoopManager.Instance; lobby = SteamLobbyManager.Instance;
                lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                transport = SteamP2PManager.Instance;
                subscription = sync.StateReceiverSubscriptionCycle; lifetime = sync.clockLifetime;
                ActorOperationSession.TryGetLobbyBinding(lobbyId, out var binding);
                Binding = binding;
            }

            internal bool IsCurrent()
            {
                if (!IsStillBound()) return false;
                CSteamID actor = SteamUser.GetSteamID();
                CSteamID owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId));
                if (actor == CSteamID.Nil || owner == CSteamID.Nil || actor == owner ||
                    actor.m_SteamID != Binding.LocalActorSteamId || owner.m_SteamID != Binding.HostSteamId ||
                    (expectedHost.HasValue && owner != expectedHost.Value) ||
                    !lobby.IsPeerCompatibilityValidated(owner) || SteamUser.GetSteamID() != actor ||
                    !CommonRoots() || !ActorOperationSession.TryGetCurrent(lobbyId, actor.m_SteamID,
                        owner.m_SteamID, out var current, out _) || current.Role != ActorOperationSessionRole.Client ||
                    !SameClockSession(Binding, current)) return false;
                return IsStillBound();
            }

            internal bool IsStillBound()
            {
                bool current = CommonRoots() && (additionalCurrent == null || additionalCurrent()) && CommonRoots() &&
                    Binding != null && Binding.Role == ActorOperationSessionRole.Client &&
                    lobby.HasCachedPeerCompatibility(Binding.HostSteamId) &&
                    ActorOperationSession.TryGetCurrent(Binding.LobbyId, Binding.LocalActorSteamId,
                        Binding.HostSteamId, out var currentBinding, out _) && SameClockSession(Binding, currentBinding);
                bool covered = additionalCurrent == null || TimeSyncMessage.EnsureRecordTypeCoverage();
                return current && covered;
            }

            private bool CommonRoots()
            {
                bool current = SteamManager.Initialized && MainGame.game_started &&
                    ReferenceEquals(Instance, sync) && sync.IsStateReceiverReady && sync.IsOnline && !sync.IsHost &&
                    online != null && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                    transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                    lobby != null && ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
                    lobbyId != 0 && lobby.CurrentLobbyID.m_SteamID == lobbyId && subscription != null &&
                    ReferenceEquals(sync.StateReceiverSubscriptionCycle, subscription) &&
                    ReferenceEquals(sync.clockLifetime, lifetime);
                bool covered = additionalCurrent == null || TimeSyncMessage.EnsureRecordTypeCoverage();
                return current && covered;
            }
        }
    }
}
