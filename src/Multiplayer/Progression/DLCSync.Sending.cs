using System;
using System.Collections.Generic;
using System.IO;
using DLCRefugees;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class DLCSync
    {
        internal const float MinimumSnapshotAttemptSeconds = 0.25f;
        private float nextDlcAttemptAt;
        private bool sendingDlcSnapshot, forceDlcBroadcast;
        private bool retryRefugees, retryTavern;
        private string lastRefugeeFingerprint = string.Empty;
        private string lastTavernFingerprint = string.Empty;
        private object dlcSendLifetime = new object();
        private OnlineCoopManager lastDlcOnline;
        private SteamP2PManager lastDlcTransport;
        private MainGame lastDlcGame;
        private GameSave lastDlcSave;
        private RefugeeCampData lastDlcCamp;
        private PlayersTavernEngine lastDlcTavern;
        private object lastDlcSubscription;

        private delegate byte[] CaptureDlcSnapshot(out string fingerprint);

        private void ResetDlcSendState()
        {
            dlcSendLifetime = new object();
            nextDlcAttemptAt = float.NegativeInfinity;
            forceDlcBroadcast = retryRefugees = retryTavern = false;
            lastRefugeeFingerprint = lastTavernFingerprint = string.Empty;
            lastDlcOnline = null;
            lastDlcTransport = null;
            lastDlcGame = null;
            lastDlcSave = null;
            lastDlcCamp = null;
            lastDlcTavern = null;
            lastDlcSubscription = null;
            // Do not release an in-flight reentry guard. Its finally owns it.
        }

        // Harmony dirty notifications are hints to compare, not evidence that
        // serialized state changed. Explicit public force calls still resend.
        protected override void SendScheduledSnapshot(bool force) => SendLocalSnapshot(false);

        public override void SendLocalSnapshot(bool force)
        {
            if (force)
            {
                forceDlcBroadcast = true;
                ForceNextSend = true;
            }
            if (sendingDlcSnapshot || !IsSyncEnabled || !IsStateReceiverReady || !IsOnline ||
                !ShouldSend() || GlobalRemoteApplyActive || IsSuppressed ||
                Time.realtimeSinceStartup < nextDlcAttemptAt) return;

            var online = OnlineCoopManager.Instance;
            var transport = SteamP2PManager.Instance;
            var game = MainGame.me;
            var save = game?.save;
            if (transport == null || save == null) return;
            var camp = save.refugees_camp_data;
            var tavern = save.players_tavern_engine;
            var subscription = StateReceiverSubscriptionCycle;
            var lifetime = dlcSendLifetime;
            Func<bool> current = () => ReferenceEquals(dlcSendLifetime, lifetime) &&
                IsSyncEnabled && IsStateReceiverReady && IsOnline && IsHost && MainGame.game_started &&
                game != null && !GlobalRemoteApplyActive && !IsSuppressed &&
                ReferenceEquals(OnlineCoopManager.Instance, online) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(StateReceiverSubscriptionCycle, subscription) &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(save.refugees_camp_data, camp) &&
                ReferenceEquals(save.players_tavern_engine, tavern);
            if (!current()) return;

            if (!ReferenceEquals(lastDlcOnline, online) || !ReferenceEquals(lastDlcTransport, transport) ||
                !ReferenceEquals(lastDlcGame, game) ||
                !ReferenceEquals(lastDlcSave, save) || !ReferenceEquals(lastDlcCamp, camp) ||
                !ReferenceEquals(lastDlcTavern, tavern) || !ReferenceEquals(lastDlcSubscription, subscription))
            {
                lastDlcOnline = online; lastDlcTransport = transport; lastDlcGame = game; lastDlcSave = save;
                lastDlcCamp = camp; lastDlcTavern = tavern; lastDlcSubscription = subscription;
                lastRefugeeFingerprint = lastTavernFingerprint = string.Empty;
                retryRefugees = retryTavern = true;
            }
            if (forceDlcBroadcast) retryRefugees = retryTavern = true;

            // Consume the current scheduling request before callback-capable
            // capture/transport/log work. Nested dirty/force requests survive.
            forceDlcBroadcast = false;
            ForceNextSend = false;
            RecordPeriodicSnapshotAttempt();
            nextDlcAttemptAt = Time.realtimeSinceStartup + MinimumSnapshotAttemptSeconds;
            sendingDlcSnapshot = true;
            try
            {
                SendDlcSubtype("refugee camp", current,
                    () => camp != null && SessionAuthorityConfig.EnableDlcRefugees &&
                        DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees) && SessionAuthorityConfig.EnableDlcRefugees,
                    (out string fingerprint) => CaptureRefugeeCamp(camp, out fingerprint),
                    transport, ref lastRefugeeFingerprint, ref retryRefugees,
                    RefugeeCampSnapshot.EnsureRecordTypeCoverage);
                if (!current()) return;
                SendDlcSubtype("tavern engine", current,
                    () => tavern != null && SessionAuthorityConfig.EnableDlcStories &&
                        DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories) && SessionAuthorityConfig.EnableDlcStories,
                    (out string fingerprint) => CaptureTavernEngine(tavern, out fingerprint),
                    transport, ref lastTavernFingerprint, ref retryTavern,
                    TavernEngineSnapshot.EnsureRecordTypeCoverage);
            }
            finally { sendingDlcSnapshot = false; }
        }

        private void SendDlcSubtype(string label, Func<bool> current, Func<bool> enabled,
            CaptureDlcSnapshot capture, SteamP2PManager transport, ref string previous, ref bool retry,
            Func<bool> recordSchemaCovered)
        {
            try
            {
                if (!current() || !enabled() || !current() || !SchemaCovered(recordSchemaCovered)) return;
                byte[] payload = capture(out string fingerprint);
                if (!current() || !enabled() || !current() || !SchemaCovered(recordSchemaCovered)) return;
                if (payload == null || payload.Length == 0) return;
                if (!retry && fingerprint == previous) return;
                transport.BroadcastDLCSync(payload);
                if (!current() || !SchemaCovered(recordSchemaCovered)) return;
                // This records a returned enqueue attempt, NOT peer application
                // or durable delivery: the legacy broadcast API returns void.
                previous = fingerprint;
                retry = false;
                NoteDlcBroadcast(payload);
            }
            catch (Exception ex)
            {
                if (!current() || !SchemaCovered(recordSchemaCovered)) return;
                retry = true;
                // Failed attempts keep the normal ten-second retry interval.
                // A new dirty/force request may wake it sooner, with the floor.
                try { CoopMod.Logger.LogWarning($"{LogPrefix} Failed to send {label}: {ex.Message}"); }
                catch (Exception) { /* Logging cannot cause a per-frame retry. */ }
            }
        }

        // Names what just went out to the baseline coordinator, which records it as the DLC
        // lane's offer for every joining receiver still waiting on it. The identity is the
        // payload's own sequence (bytes 2 to 5) and the SHA-256 of its exact bytes. Contained:
        // a coordinator failure can never change what this sync sends or when.
        private static void NoteDlcBroadcast(byte[] payload)
        {
            if (payload == null || payload.Length < 6) return;
            try
            {
                var online = OnlineCoopManager.Instance;
                if (online == null) return;
                online.NoteDlcSnapshotSent(payload[1], BitConverter.ToUInt32(payload, 2), Sha256Of(payload));
            }
            catch (Exception ex)
            {
                try { CoopMod.Logger.LogWarning($"[DLCSync] Could not name the sent payload to the coordinator: {ex.Message}"); }
                catch (Exception) { /* Naming it cannot cause a retry. */ }
            }
        }

        private static bool SchemaCovered(Func<bool> ensureCoverage)
        {
            if (ensureCoverage == null) return true;
            try { return ensureCoverage(); }
            catch (Exception) { return false; }
        }

        private static int BoundedCount<T>(List<T> entries, int maximum, string label)
        {
            if (entries == null)
                throw new InvalidDataException(label + " are not initialized; no snapshot sent.");
            if (entries.Count > maximum)
                throw new InvalidDataException(label + " exceed the snapshot limit; no truncated snapshot sent.");
            return entries.Count;
        }

        private static string SnapshotContentFingerprint(byte[] payload)
        {
            // Version + subtype remain significant. Only the uint sequence is
            // omitted; every serialized count, value, string and order is exact.
            return payload[0] + ":" + payload[1] + ":" +
                Convert.ToBase64String(payload, 6, payload.Length - 6);
        }
    }
}
