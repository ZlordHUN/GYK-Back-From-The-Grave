using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        private const float LocalDiscoveryRetrySeconds = 1f;
        // After a few unconfirmed rounds the retry slows down (doubling, up to
        // 30 s): a zone the host keeps ignoring must not be resent every second.
        private const int LocalDiscoveryFastRetryRounds = 5;
        private const float LocalDiscoveryMaxRetrySeconds = 30f;
        private const int LocalDiscoveryRetryBatch = 4;
        private sealed class LocalDiscoveryScope
        {
            internal ZoneEventTarget Native;
            internal SteamP2PManager Transport;
            internal ActorOperationSessionBinding Session;
            internal bool IsCurrent() => Native != null && Native.IsCurrent() &&
                Transport != null && ReferenceEquals(Transport, SteamP2PManager.Instance) &&
                Transport.IsStateReceiverSessionBound(Session);
        }

        // Only successful, newly observed native discoveries enter this journal.
        // Never harvest a whole save's zones or replay zone/teleport scripts.
        private readonly Queue<string> pendingLocalDiscoveries = new Queue<string>();
        private readonly HashSet<string> pendingLocalDiscoveryIds = new HashSet<string>(StringComparer.Ordinal);
        private LocalDiscoveryScope localDiscoveryScope;
        private object localDiscoveryObservationLifetime = new object();
        private float nextLocalDiscoveryRetryAt;
        private int localDiscoveryRetryRounds;
        private bool localDiscoverySlowRetryLogged;
        private bool retryingLocalDiscoveries;

        internal sealed class LocalDiscoveryObservation
        {
            internal ZoneNavSync Receiver;
            internal object Lifetime, Scope;
            internal WorldZone Zone;
            internal string ZoneId;
            internal bool Consumed;
        }

        private void ClearLocalDiscoveries()
        {
            pendingLocalDiscoveries.Clear();
            pendingLocalDiscoveryIds.Clear();
            localDiscoveryScope = null;
            nextLocalDiscoveryRetryAt = 0f;
            ResetLocalDiscoveryBackoff();
        }

        private void ResetLocalDiscoveryBackoff()
        {
            localDiscoveryRetryRounds = 0;
            localDiscoverySlowRetryLogged = false;
        }

        private float NextLocalDiscoveryRetryDelay()
        {
            int rounds = localDiscoveryRetryRounds++;
            if (rounds < LocalDiscoveryFastRetryRounds) return LocalDiscoveryRetrySeconds;
            int doublings = Math.Min(rounds - LocalDiscoveryFastRetryRounds + 1, 5);
            return Math.Min(LocalDiscoveryRetrySeconds * (1 << doublings), LocalDiscoveryMaxRetrySeconds);
        }

        internal static LocalDiscoveryObservation CaptureLocalZoneDiscovery(GameSave save, WorldZone zone)
        {
            if (save == null || zone == null || !ReferenceEquals(MainGame.me?.save, save) ||
                string.IsNullOrEmpty(zone.id) || save.known_world_zones == null || save.known_world_zones.Contains(zone.id)) return null;
            // Pin provenance BEFORE native OnEnteredWorldZone: its achievement
            // callback runs after adding the zone and can replace the application.
            var scope = new LocalDiscoveryScope { Native = new ZoneEventTarget(), Transport = SteamP2PManager.Instance };
            var receiver = Instance;
            var observation = new LocalDiscoveryObservation
            {
                Receiver = receiver, Lifetime = receiver?.localDiscoveryObservationLifetime,
                Scope = scope, Zone = zone, ZoneId = zone.id
            };
            try
            {
                if (!scope.Native.IsCurrent()) return null;
                if (receiver != null && receiver.IsOnline && scope.Transport != null &&
                    scope.Transport.TryGetStateReceiverSession(out var session)) scope.Session = session;
                return IsLocalDiscoveryObservationCurrent(observation, save, zone) &&
                    !save.known_world_zones.Contains(observation.ZoneId) ? observation : null;
            }
            catch (Exception ex)
            {
                receiver?.WarnZoneSnapshot("Local discovery observation deferred: " + ex.Message);
                return null;
            }
        }

        private static bool IsLocalDiscoveryObservationCurrent(LocalDiscoveryObservation observation, GameSave save, WorldZone zone)
        {
            var receiver = observation?.Receiver;
            var scope = observation?.Scope as LocalDiscoveryScope;
            return scope != null && scope.Native.IsCurrent() && ReferenceEquals(scope.Native.Save, save) &&
                zone != null && ReferenceEquals(observation.Zone, zone) &&
                string.Equals(observation.ZoneId, zone.id, StringComparison.Ordinal) &&
                ReferenceEquals(Instance, receiver) && (receiver == null ||
                    ReferenceEquals(receiver.localDiscoveryObservationLifetime, observation.Lifetime)) &&
                (scope.Session == null || scope.IsCurrent());
        }

        internal static void CompleteLocalZoneDiscovery(LocalDiscoveryObservation observation, GameSave save, WorldZone zone)
        {
            if (observation == null || observation.Consumed) return;
            // Consume before UI callbacks: reentrant/repeated postfixes cannot
            // publish one native entry twice, even with an empty journal.
            observation.Consumed = true;
            if (!IsLocalDiscoveryObservationCurrent(observation, save, zone) ||
                save.known_world_zones?.Contains(observation.ZoneId) != true) return;
            var receiver = observation.Receiver;
            var scope = (LocalDiscoveryScope)observation.Scope;
            try
            {
                // UI refresh does not wait for receiver readiness or host ACK.
                // Explicit DisableSync invalidates the observation generation;
                // subscription-only OnDisable deliberately does not.
                Patches.MapGUIPatches.RefreshKnownZoneVisibility();
                if (!IsLocalDiscoveryObservationCurrent(observation, save, zone) ||
                    receiver == null || !receiver.IsOnline || !scope.IsCurrent()) return;
                receiver.ObserveLocalZoneDiscovery(scope, observation.ZoneId);
            }
            catch (Exception ex) { receiver?.WarnZoneSnapshot("Local discovery publication deferred: " + ex.Message); }
        }

        private void ObserveLocalZoneDiscovery(LocalDiscoveryScope observed, string zoneId)
        {
            if (IsHost)
            {
                if (observed.Session.Role != ActorOperationSessionRole.Host) return;
                MarkDirty(); // host already owns this native save mutation
                SendZoneDiscoveredEvent(zoneId);
                return;
            }
            if (observed.Session.Role != ActorOperationSessionRole.Client) return;
            if (!ZoneNavEventCodec.IsValidDiscoveryId(zoneId)) return;
            if (localDiscoveryScope != null && !localDiscoveryScope.IsCurrent()) ClearLocalDiscoveries();
            if (localDiscoveryScope == null) localDiscoveryScope = observed;
            if (!localDiscoveryScope.IsCurrent() || pendingLocalDiscoveryIds.Contains(zoneId)) return;
            if (pendingLocalDiscoveryIds.Count >= ZoneNavSnapshotCodec.MaxZones)
            {
                WarnZoneSnapshot("Local discovery journal is full; additional discoveries exceed the bounded shared-zone projection.");
                return;
            }
            pendingLocalDiscoveryIds.Add(zoneId);
            pendingLocalDiscoveries.Enqueue(zoneId);
            ResetLocalDiscoveryBackoff();
            RetryLocalDiscoveries();
        }

        // Separate from the host-only periodic snapshot scheduler. Local entry
        // during remote apply/readiness loss remains pending without busy sends.
        private void LateUpdate() => RetryLocalDiscoveries();

        private void RetryLocalDiscoveries()
        {
            if (retryingLocalDiscoveries || localDiscoveryScope == null) return;
            var scope = localDiscoveryScope;
            if (!ReferenceEquals(Instance, this) || !IsOnline || IsHost || !scope.IsCurrent())
            {
                ClearLocalDiscoveries();
                return;
            }
            if (!IsStateReceiverReady || GlobalRemoteApplyActive || handlingZoneSnapshot || capturingZoneSnapshot ||
                dispatchingZoneSnapshot || handlingZoneEvent || dispatchingZoneEvent ||
                Time.realtimeSinceStartup < nextLocalDiscoveryRetryAt) return;
            float delay = NextLocalDiscoveryRetryDelay();
            nextLocalDiscoveryRetryAt = Time.realtimeSinceStartup + delay;
            if (delay > LocalDiscoveryRetrySeconds && !localDiscoverySlowRetryLogged)
            {
                localDiscoverySlowRetryLogged = true;
                CoopMod.Logger.LogWarning($"{LogPrefix} The host has not confirmed discovered zone(s) " +
                    string.Join(", ", new List<string>(pendingLocalDiscoveryIds).ToArray()) +
                    "; resending less often (up to every 30 s).");
            }
            retryingLocalDiscoveries = true;
            try
            {
                int count = Math.Min(LocalDiscoveryRetryBatch, pendingLocalDiscoveries.Count);
                for (int i = 0; i < count; i++)
                {
                    if (!ReferenceEquals(scope, localDiscoveryScope) || !scope.IsCurrent()) return;
                    string zone = pendingLocalDiscoveries.Dequeue();
                    if (!pendingLocalDiscoveryIds.Contains(zone)) continue;
                    // Rotate before callback-capable publication. Neither local
                    // queue admission nor an event echo acknowledges host state.
                    pendingLocalDiscoveries.Enqueue(zone);
                    SendZoneDiscoveredEvent(zone);
                }
            }
            finally { retryingLocalDiscoveries = false; }
        }

        private void AcknowledgeLocalDiscoveries(ZoneSnapshotContext context, GameSave save, IList<string> hostZones)
        {
            var scope = localDiscoveryScope;
            if (scope == null || !ReferenceEquals(scope.Native.Save, save) || !scope.IsCurrent() ||
                !ReferenceEquals(scope.Transport, context.Transport) || !ReferenceEquals(scope.Session, context.Session)) return;
            int before = pendingLocalDiscoveryIds.Count;
            foreach (string zone in hostZones) pendingLocalDiscoveryIds.Remove(zone);
            if (pendingLocalDiscoveryIds.Count < before) ResetLocalDiscoveryBackoff();
            if (pendingLocalDiscoveryIds.Count == 0) ClearLocalDiscoveries();
            else
            {
                // Keep both structures bounded after partial acknowledgements;
                // stale queue entries must not accumulate across later entries.
                int count = pendingLocalDiscoveries.Count;
                for (int i = 0; i < count; i++)
                {
                    string zone = pendingLocalDiscoveries.Dequeue();
                    if (pendingLocalDiscoveryIds.Contains(zone)) pendingLocalDiscoveries.Enqueue(zone);
                }
            }
        }
    }
}
