using System;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync : PeriodicSyncBehaviour
    {
        public static ZoneNavSync Instance => GetInstance<ZoneNavSync>();

        private const float RecoverySnapshotSeconds = 30f;

        internal const byte SubFullSync = 0;
        internal const byte SubZoneDiscovered = 1;
        internal const byte SubGDPointState = 2;
        internal const byte SubZoneEnabled = 3;
        internal const byte SubTeleportLock = 4;
        internal const byte SubGDZoneEvent = 5;
        // A member's own GD point change. The transport delivers it to every peer; only the host applies it, after validation.
        internal const byte SubGDPointRequest = 6;

        protected override string LogPrefix => "[ZoneNavSync]";
        protected override bool UsesSpecializedSequenceCustody => true;
        // The periodic snapshot is a backstop: zone, point, lock and GD zone changes go out as events when they
        // happen. A full native capture costs the host tens of milliseconds, so it runs at the recovery cadence
        // rather than every 10 s (live 1.3.0 test: a 22-34 ms host hitch every 10 s).
        protected override float SyncIntervalSeconds => RecoverySnapshotSeconds;

        private bool isApplyingRemoteTeleportLock;
        private bool isApplyingRemoteZoneState;
        private bool hasLastSentTeleportLock;
        private bool lastSentTeleportLocked;
        private int lastSentTeleportLockParam;
        private float nextRecoverySnapshotAt;
        private bool dropNextHostZoneDiscoveryForTest;
        private bool dropNextHostFullSnapshotForTest;
        private string pendingRecoveryTestZoneId;
        private float pendingRecoveryTestStartedAt;

        internal bool IsApplyingRemoteTeleportLock => isApplyingRemoteTeleportLock;
        internal bool IsApplyingRemoteZoneState => isApplyingRemoteZoneState;

        protected override void OnPeriodicSyncEnabled()
        {
            pendingPointSorts.Clear();
            receiverBaselineLifetime = null;
            zoneSnapshotCycle = new object();
            zoneSequenceMirror = null;
            ClearPendingZoneCapture();
            nextZoneSnapshotQueueRetryAt = 0f;
            ResetTeleportLockSendState();
            ResetZoneRecoveryTest();
            nextRecoverySnapshotAt = Time.realtimeSinceStartup + RecoverySnapshotSeconds;
        }

        protected override void OnSyncDisabled()
        {
            ForgetAppliedZoneContent();
            pendingPointSorts.Clear();
            localDiscoveryObservationLifetime = new object();
            ClearLocalDiscoveries();
            receiverBaselineLifetime = null;
            zoneSnapshotCycle = new object();
            zoneSequenceMirror = null;
            ClearPendingZoneCapture();
            nextZoneSnapshotQueueRetryAt = 0f;
            isApplyingRemoteTeleportLock = false;
            isApplyingRemoteZoneState = false;
            ResetTeleportLockSendState();
            ResetZoneRecoveryTest();
            nextRecoverySnapshotAt = 0f;
        }

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnZoneNavSyncReceived -= OnZoneNavSyncReceived;
                SteamP2PManager.Instance.OnZoneNavSyncReceived += OnZoneNavSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnZoneNavSyncReceived -= OnZoneNavSyncReceived;
            }
        }

        protected override bool ShouldUpdate() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null;

        protected override bool ShouldSend() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null;

        public override void SendLocalSnapshot(bool force)
        {
            if (handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneSnapshot || handlingZoneEvent || dispatchingZoneEvent ||
                !IsStateReceiverReady || GlobalRemoteApplyActive ||
                Time.realtimeSinceStartup < nextZoneSnapshotQueueRetryAt) return;
            float now = Time.realtimeSinceStartup;
            object cycle = zoneSnapshotCycle;
            object subscription = StateReceiverSubscriptionCycle;
            bool recoveryDue = IsHost && now >= nextRecoverySnapshotAt;
            try { base.SendLocalSnapshot(force || recoveryDue); }
            finally
            {
                // A fingerprint-suppressed capture must not remain dispatchable.
                ClearPendingZoneCapture();
            }
            if (ReferenceEquals(cycle, zoneSnapshotCycle) &&
                ReferenceEquals(subscription, StateReceiverSubscriptionCycle) && IsHost && (force || recoveryDue))
                nextRecoverySnapshotAt = now + RecoverySnapshotSeconds;
        }

        internal bool ArmZoneRecoveryTest(out string error)
        {
            if (!IsSyncEnabled || !IsOnline)
            {
                error = "Zone recovery testing requires an active multiplayer session.";
                return false;
            }
            if (IsHost)
            {
                error = "Run /test zone-recovery on a client, not on the host.";
                return false;
            }

            ResetZoneRecoveryTest();
            dropNextHostZoneDiscoveryForTest = true;
            error = null;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} TEST ARMED: the next host ZoneDiscovered event and its " +
                "immediate full snapshot will be dropped");
            return true;
        }

        private void ResetZoneRecoveryTest()
        {
            dropNextHostZoneDiscoveryForTest = false;
            dropNextHostFullSnapshotForTest = false;
            pendingRecoveryTestZoneId = null;
            pendingRecoveryTestStartedAt = 0f;
        }


        private void ResetTeleportLockSendState()
        {
            hasLastSentTeleportLock = false;
            lastSentTeleportLocked = false;
            lastSentTeleportLockParam = 0;
        }

        private void OnZoneNavSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (!ZoneNavMessageCodec.TryDecode(payload, out var message)) return;
            // Events pass through: HandleZoneEvent applies the same guards and
            // reports a host-side drop instead of losing it silently.
            if (message.Subtype == SubFullSync &&
                (handlingZoneSnapshot || capturingZoneSnapshot || !IsStateReceiverReady || !IsOnline)) return;
            // The sender is compared with the envelope the transport bound to the
            // session before the body is used: the actor is the sender, and a full
            // snapshot is the session host's alone (S13i; the transport checks the
            // same against the live session again).
            if (!IsSenderBoundToZoneEnvelope(senderID, message)) return;
            if (message.Subtype == SubFullSync) HandleFullSnapshotPayload(senderID, message);
            else HandleZoneEvent(senderID, message);
        }

        private static bool IsSenderBoundToZoneEnvelope(CSteamID sender, ZoneNavMessage message) =>
            sender != CSteamID.Nil && message != null && message.ActorSteamId == sender.m_SteamID &&
            (message.Subtype != SubFullSync || message.HostSteamId == sender.m_SteamID);

        private bool TryDropZoneDiscoveredForRecoveryTest(
            ZoneNavEvent incoming, CSteamID sender, ZoneSnapshotContext context, GameSave save)
        {
            // Grammar, physical sender, scope and the shared cursor are already
            // checked by HandleZoneEvent. Do not run a new Steam query here.
            if (!dropNextHostZoneDiscoveryForTest ||
                context.Session.Role != GraveyardKeeperCoop.Multiplayer.Operations.ActorOperationSessionRole.Client ||
                sender.m_SteamID != context.Session.HostSteamId) return false;
            string zoneId = incoming.Id;
            if (save.known_world_zones != null && save.known_world_zones.Contains(zoneId))
            {
                CoopMod.Logger.LogWarning(
                    $"{LogPrefix} TEST SKIP: host reported already-known zone='{zoneId}'; " +
                    "the recovery test remains armed for the next unknown zone.");
                return true;
            }
            dropNextHostZoneDiscoveryForTest = false;
            pendingRecoveryTestZoneId = zoneId;
            pendingRecoveryTestStartedAt = Time.realtimeSinceStartup;
            dropNextHostFullSnapshotForTest = true;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} TEST DROP: ignored host ZoneDiscovered zone='{zoneId}'. " +
                "The live map must remain unchanged until snapshot recovery.");
            return true;
        }

        private bool TryDropImmediateFullSnapshotForRecoveryTest(
            uint sequence, CSteamID sender, ZoneSnapshotContext context)
        {
            if (!dropNextHostFullSnapshotForTest || pendingRecoveryTestZoneId == null) return false;
            if (!context.Sequences.CanAccept(sender.m_SteamID, sequence)) return true;
            RecordZoneSequence(context, sender, sequence);
            dropNextHostFullSnapshotForTest = false;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} TEST DROP: ignored the immediate host full snapshot for " +
                $"zone='{pendingRecoveryTestZoneId}'. Waiting for the periodic recovery snapshot.");
            return true;
        }

        // Called only after the full adapter's current-host/native proof.
        private void CompleteZoneRecoveryTestIfRecovered(GameSave save)
        {
            if (pendingRecoveryTestZoneId == null || save?.known_world_zones == null ||
                !save.known_world_zones.Contains(pendingRecoveryTestZoneId)) return;
            float elapsed = Time.realtimeSinceStartup - pendingRecoveryTestStartedAt;
            string recoveredZone = pendingRecoveryTestZoneId;
            ResetZoneRecoveryTest();
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} TEST PASSED: periodic full snapshot recovered zone='{recoveredZone}' after {elapsed:F1}s");
        }

    }
}
