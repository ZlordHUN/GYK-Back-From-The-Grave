using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        private static readonly FieldInfo LocalGDZoneInsideField = typeof(GDZone).GetField(
            "_is_player_inside", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        private sealed class LocalGDZoneVersion { internal object Current; }
        private readonly ConditionalWeakTable<GDZone, LocalGDZoneVersion> localGDZoneVersions =
            new ConditionalWeakTable<GDZone, LocalGDZoneVersion>();
        [ThreadStatic]
        private static LocalGDZoneScope localGDZoneCapture;

        internal sealed class LocalGDZoneTransition
        {
            internal object Scope;
            internal bool Consumed;
        }

        private sealed class LocalGDZoneScope
        {
            internal ZoneNavSync Receiver;
            internal ZoneEventTarget Native;
            internal ZoneSnapshotContext Context;
            internal GDZone Zone;
            internal GameObject ZoneObject, CollisionObject;
            internal Collider2D Collision;
            internal WorldGameObject Player;
            internal GDZone.GDZoneEvent SelectedEvent, EnterEvent;
            internal object SelectedScript, SelectedEnvironment;
            internal string Name, Music;
            internal bool Entering;
            internal object Cycle, Subscription, Generation;
            internal LocalGDZoneVersion Version;
            private bool valid = true;

            internal void CancelUnprovenCapture() { valid = false; }

            private bool MetadataIsCurrent() => Zone != null && ZoneObject != null &&
                Collision != null && CollisionObject != null && Player != null && Player.is_player &&
                ReferenceEquals(MainGame.me?.player, Player) &&
                string.Equals(Zone.name, Name, StringComparison.Ordinal) &&
                ReferenceEquals(Entering ? Zone.on_enter : Zone.on_exit, SelectedEvent) &&
                ReferenceEquals(Zone.on_enter, EnterEvent) && EnterEvent != null &&
                string.Equals(EnterEvent.ovr_music, Music, StringComparison.Ordinal) &&
                ReferenceEquals(SelectedEvent?.flow_script, SelectedScript) &&
                ReferenceEquals(SelectedEvent?.environment_preset, SelectedEnvironment);

            // Native ownership queries precede the closing scalar/metadata
            // proof. No Steam authorization, script execution, audio or logger
            // belongs in either the current-result or historical proof.
            private bool IdentityIsCurrent() => MetadataIsCurrent() &&
                ReferenceEquals(Zone.gameObject, ZoneObject) &&
                ReferenceEquals(Collision.gameObject, CollisionObject) &&
                ReferenceEquals(CollisionObject.GetComponentInParent<WorldGameObject>(), Player) &&
                MetadataIsCurrent();

            private bool ScopeIsCurrent(bool requireContext) =>
                valid && Receiver != null && ReferenceEquals(Instance, Receiver) &&
                ReferenceEquals(Receiver.zoneSnapshotCycle, Cycle) &&
                ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) &&
                Version != null && ReferenceEquals(Version.Current, Generation) &&
                Receiver.CanObserveLocalGDZoneTransition() && Native != null && Native.IsCurrent() &&
                (!requireContext || (Context != null && Context.IsCurrent()));

            internal bool IsCurrent(bool expectedInside, bool requireContext = true)
            {
                if (!valid) return false;
                try
                {
                    if (!ScopeIsCurrent(requireContext) || !IdentityIsCurrent() ||
                        !ScopeIsCurrent(requireContext) ||
                        !TryReadLocalGDZoneInside(Zone, out bool inside) || inside != expectedInside ||
                        !ScopeIsCurrent(requireContext))
                    { valid = false; return false; }
                    return true;
                }
                catch (Exception) { valid = false; return false; }
            }

            // Retained events describe a completed transition, not the latest
            // occupancy bit. Later enter/exit calls and receiver recreation must
            // not invalidate their ordered history; owner/metadata changes do.
            internal bool HistoricalIdentityIsCurrent()
            {
                try
                {
                    return Native != null && Native.IsIdentityCurrent() &&
                        Context != null && Context.IsHistoricalCurrent() && IdentityIsCurrent() &&
                        Native.IsIdentityCurrent() && Context.IsHistoricalCurrent();
                }
                catch (Exception) { return false; }
            }
        }

        private static bool TryReadLocalGDZoneInside(GDZone zone, out bool inside)
        {
            inside = false;
            if (zone == null || LocalGDZoneInsideField == null || LocalGDZoneInsideField.FieldType != typeof(bool)) return false;
            inside = (bool)LocalGDZoneInsideField.GetValue(zone);
            return true;
        }

        private bool CanObserveLocalGDZoneTransition() => IsStateReceiverReady && IsOnline &&
            !GlobalRemoteApplyActive && !handlingZoneSnapshot && !capturingZoneSnapshot && !handlingZoneEvent;

        internal static LocalGDZoneTransition CaptureLocalGDZoneTransition(
            GDZone zone,
            Collider2D collision,
            bool entering,
            Func<bool> admissionProof,
            out bool allowOriginal)
        {
            allowOriginal = false;
            var receiver = Instance;
            var pending = localGDZoneCapture;
            if (pending != null)
            {
                if (ReferenceEquals(pending.Zone, zone) &&
                    TryReadLocalGDZoneInside(zone, out bool nestedInside) &&
                    nestedInside != entering)
                {
                    // A same-zone potential transition supersedes the pending
                    // observer, even though native admission is refused during
                    // an unproven callback re-entry.
                    pending.CancelUnprovenCapture();
                }
                return null;
            }

            var scope = new LocalGDZoneScope
            {
                Receiver = receiver,
                Zone = zone,
                Collision = collision,
                Entering = entering,
                Cycle = receiver?.zoneSnapshotCycle,
                Subscription = receiver?.StateReceiverSubscriptionCycle
            };
            localGDZoneCapture = scope;
            try
            {
                bool admitted;
                try
                {
                    admitted = admissionProof == null || admissionProof();
                }
                catch (Exception)
                {
                    admitted = false;
                }

                allowOriginal = admitted;
                if (!admitted || receiver == null || zone == null || collision == null)
                    return CloseAdmissionAndReturn(null, admissionProof, ref allowOriginal);

                LocalGDZoneTransition observation = null;
                try
                {
                    scope.Native = new ZoneEventTarget();
                    scope.Player = MainGame.me?.player;
                    scope.ZoneObject = zone.gameObject;
                    scope.Name = zone.name;
                    scope.CollisionObject = collision.gameObject;
                    scope.SelectedEvent = entering ? zone.on_enter : zone.on_exit;
                    scope.EnterEvent = zone.on_enter;
                    scope.SelectedScript = scope.SelectedEvent?.flow_script;
                    scope.SelectedEnvironment = scope.SelectedEvent?.environment_preset;
                    scope.Music = scope.EnterEvent?.ovr_music;
                    if (scope.Player != null && scope.Player.is_player && scope.CollisionObject != null &&
                        ReferenceEquals(scope.CollisionObject.GetComponentInParent<WorldGameObject>(), scope.Player) &&
                        ReferenceEquals(collision.gameObject, scope.CollisionObject) &&
                        ReferenceEquals(MainGame.me?.player, scope.Player) && scope.Player != null && scope.Player.is_player &&
                        TryReadLocalGDZoneInside(zone, out bool inside) && inside != entering)
                    {
                        // Only a potentially real transition rotates this weak
                        // per-zone generation. A duplicate native no-op does not.
                        var version = receiver.localGDZoneVersions.GetValue(zone, _ => new LocalGDZoneVersion());
                        var generation = new object();
                        version.Current = generation;
                        scope.Version = version;
                        scope.Generation = generation;
                        if (receiver.CanObserveLocalGDZoneTransition() && !receiver.dispatchingZoneEvent &&
                            scope.IsCurrent(!entering, false) &&
                            ZoneNavEventCodec.TryEncode(SubGDZoneEvent, 0, scope.Name, false, 0,
                                entering ? (byte)0 : (byte)1, scope.Music ?? string.Empty, out _) &&
                            receiver.TryCaptureZoneContext(receiver.IsHost, out scope.Context) &&
                            scope.IsCurrent(!entering))
                        {
                            observation = new LocalGDZoneTransition { Scope = scope };
                        }
                    }
                }
                catch (Exception)
                {
                    // Observer failures never replace native execution or policy.
                    observation = null;
                }

                return CloseAdmissionAndReturn(observation, admissionProof, ref allowOriginal);
            }
            finally
            {
                if (ReferenceEquals(localGDZoneCapture, scope))
                    localGDZoneCapture = null;
            }
        }

        private static LocalGDZoneTransition CloseAdmissionAndReturn(
            LocalGDZoneTransition observation,
            Func<bool> admissionProof,
            ref bool allowOriginal)
        {
            bool current;
            try { current = admissionProof == null || admissionProof(); }
            catch (Exception) { current = false; }
            allowOriginal = allowOriginal && current;
            return allowOriginal ? observation : null;
        }

        internal static void CompleteLocalGDZoneTransition(LocalGDZoneTransition observation, bool ranOriginal)
        {
            if (observation == null || observation.Consumed) return;
            observation.Consumed = true;
            if (!ranOriginal) return;
            try
            {
                var scope = observation.Scope as LocalGDZoneScope;
                if (scope == null || !scope.IsCurrent(scope.Entering)) return;
                scope.Receiver.SendGDZoneEvent(scope.Name, scope.Entering ? (byte)0 : (byte)1,
                    scope.Music ?? string.Empty, () => scope.IsCurrent(scope.Entering), scope.HistoricalIdentityIsCurrent);
            }
            catch (Exception) { }
        }
    }
}
