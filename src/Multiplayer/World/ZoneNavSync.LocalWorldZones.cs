using System;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        // Normal native return is the observation boundary; no wrapper invokes
        // native work or catches its exception. Weak keys avoid holding a scene
        // alive if native work throws and its postfix never runs.
        private sealed class LocalWorldZoneVersion { internal object Current; }
        private readonly ConditionalWeakTable<WorldZone, LocalWorldZoneVersion> localWorldZoneVersions =
            new ConditionalWeakTable<WorldZone, LocalWorldZoneVersion>();
        private bool capturingLocalWorldZone;

        internal sealed class LocalWorldZoneOperation
        {
            internal object Scope;
            internal bool Consumed;
        }

        private sealed class LocalWorldZoneScope
        {
            internal ZoneNavSync Receiver;
            internal ZoneEventTarget Native;
            internal ZoneSnapshotContext Context;
            internal WorldZoneEventTarget Target;
            internal WorldZone Instance;
            internal string Id;
            internal bool Enabled;
            internal object Cycle, Subscription, Generation;
            internal LocalWorldZoneVersion Version;
            private bool valid = true;

            // No live Steam queries, logging, setters or native zone methods.
            // Final target proof finishes component discovery before result bits;
            // the enclosing scope closes afterward to catch reentrant authority,
            // lifecycle or same-zone generation changes during those reads.
            internal bool IsCurrent(bool proveResult)
            {
                if (!valid) return false;
                try
                {
                    if (!ScopeIsCurrent() || Target == null || !ReferenceEquals(Target.Zone, Instance) ||
                        !(proveResult ? Target.IsCurrentWithEnabledState(Enabled) : Target.IsCurrent()) ||
                        !ScopeIsCurrent()) return Invalidate();
                    return true;
                }
                catch (Exception) { return Invalidate(); }
            }

            internal bool CapturedIdentityIsCurrent() => valid && Target != null &&
                ReferenceEquals(Target.Zone, Instance) && ScopeIsCurrent(false);

            // Once sealed, later same-zone calls or scalar changes must not
            // erase this historical operation. Do not reuse the current-result
            // latch: only the original native/session/target identities survive.
            internal bool HistoricalIdentityIsCurrent() => Native != null && Native.IsIdentityCurrent() &&
                Context != null && Context.IsHistoricalCurrent() && Target != null &&
                ReferenceEquals(Target.Zone, Instance) && Instance != null &&
                string.Equals(Instance.id, Id, StringComparison.Ordinal) && Target.IsCurrent() &&
                Native.IsIdentityCurrent() && Context.IsHistoricalCurrent();

            private bool ScopeIsCurrent(bool requireContext = true) =>
                Receiver != null && ReferenceEquals(ZoneNavSync.Instance, Receiver) &&
                ReferenceEquals(Receiver.zoneSnapshotCycle, Cycle) &&
                ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) &&
                Version != null && ReferenceEquals(Version.Current, Generation) &&
                Receiver.CanObserveLocalWorldZoneOperation() && Instance != null &&
                string.Equals(Instance.id, Id, StringComparison.Ordinal) && Native != null && Native.IsCurrent() &&
                (!requireContext || (Context != null && Context.IsCurrent()));

            private bool Invalidate() { valid = false; return false; }
        }

        private bool CanObserveLocalWorldZoneOperation() => IsStateReceiverReady && IsOnline &&
            !GlobalRemoteApplyActive && !isApplyingRemoteZoneState &&
            !handlingZoneSnapshot && !capturingZoneSnapshot && !handlingZoneEvent;

        internal static LocalWorldZoneOperation CaptureLocalWorldZoneOperation(WorldZone target, bool enabled)
        {
            var receiver = Instance;
            if (receiver == null || target == null) return null;
            bool ownsCapture = false;
            try
            {
                var version = receiver.localWorldZoneVersions.GetValue(target, _ => new LocalWorldZoneVersion());
                var generation = new object();
                version.Current = generation;
                // A nested call to this exact instance supersedes older work
                // even if observation is suppressed or native execution is later
                // skipped by another patch. Independent zones keep their scope.
                if (!receiver.CanObserveLocalWorldZoneOperation() || receiver.dispatchingZoneEvent ||
                    receiver.capturingLocalWorldZone) return null;
                receiver.capturingLocalWorldZone = true;
                ownsCapture = true;

                var scope = new LocalWorldZoneScope
                {
                    Receiver = receiver, Native = new ZoneEventTarget(), Instance = target,
                    Id = target.id, Enabled = enabled, Cycle = receiver.zoneSnapshotCycle,
                    Subscription = receiver.StateReceiverSubscriptionCycle, Version = version, Generation = generation
                };
                // Freeze the actual native instance and all exact ID/write-set
                // identities before callback-capable session authorization.
                if (!scope.Native.IsCurrent() ||
                    !WorldZoneEventTarget.TryCapture(scope.Id, out scope.Target) ||
                    !ReferenceEquals(scope.Target.Zone, target) ||
                    !ZoneNavEventCodec.TryEncode(SubZoneEnabled, 0, scope.Id, enabled, 0, 0, null, out _) ||
                    !scope.CapturedIdentityIsCurrent() ||
                    !receiver.TryCaptureZoneContext(receiver.IsHost, out scope.Context) || !scope.IsCurrent(false)) return null;

                // There is no same-bit shortcut: even empty Enable refreshes
                // native membership/recalculation and Disable clears membership.
                // Mark before native execution so an exception after partial
                // collider writes still schedules host scalar snapshot recovery.
                if (receiver.IsHost) receiver.MarkDirty();
                return new LocalWorldZoneOperation { Scope = scope };
            }
            // Observation failure is transparent to native execution. Do not
            // invoke a logger here: a logging callback can start another native
            // operation while this capture is still unwinding.
            catch (Exception) { return null; }
            finally { if (ownsCapture) receiver.capturingLocalWorldZone = false; }
        }

        internal static void CompleteLocalWorldZoneOperation(LocalWorldZoneOperation observation, bool ranOriginal)
        {
            if (observation == null || observation.Consumed) return;
            observation.Consumed = true;
            if (!ranOriginal) return;
            try
            {
                var scope = observation.Scope as LocalWorldZoneScope;
                if (scope == null || !scope.IsCurrent(true)) return;
                // Only normal native return and the observed result are proven;
                // this is not a remote Applied ACK or host approval of a client's
                // action. Queue refusal does not cause native replay.
                if (scope.Receiver.IsHost) scope.Receiver.MarkDirty();
                scope.Receiver.SendZoneEnabledEvent(scope.Id, scope.Enabled, () => scope.IsCurrent(true),
                    scope.HistoricalIdentityIsCurrent);
            }
            catch (Exception) { }
        }
    }
}
