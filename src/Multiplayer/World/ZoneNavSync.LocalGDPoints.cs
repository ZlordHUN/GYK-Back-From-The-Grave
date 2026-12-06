using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        // Weak keys avoid retaining scene objects when a native SetActive throws
        // and no completion can run. Only nested observations of the SAME object
        // supersede one another; independent story targets can still publish.
        private sealed class LocalGDPointVersion { internal object Current; }
        private readonly ConditionalWeakTable<GameObject, LocalGDPointVersion> localGDPointVersions =
            new ConditionalWeakTable<GameObject, LocalGDPointVersion>();
        private bool capturingLocalGDPoint;

        internal sealed class LocalGDPointChange
        {
            internal object Scope;
            internal bool Consumed;
        }

        private sealed class LocalGDPointScope
        {
            internal ZoneNavSync Receiver;
            internal ZoneEventTarget Native;
            internal ZoneSnapshotContext Context;
            internal object Cycle, Subscription, Generation;
            internal LocalGDPointVersion Version;
            internal List<GDPoint> Registry;
            internal GDPoint[] Points;
            internal GameObject[] Objects;
            internal string[] Tags;
            internal GameObject Target;
            internal string Tag;
            internal bool Enabled;
            internal byte Kind;
            private bool valid = true;

            // Passive proof, including at the transport's final queue boundary.
            // Do not do live Steam queries, native lookups, sorting or setters here.
            internal bool IsCurrent(bool expectedEnabled)
            {
                if (!valid) return false;
                try
                {
                    if (Receiver == null || !ReferenceEquals(Instance, Receiver) ||
                        !ReferenceEquals(Receiver.zoneSnapshotCycle, Cycle) ||
                        !ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) ||
                        !ReferenceEquals(Version.Current, Generation) ||
                        !Receiver.CanObserveLocalGDPointState() || Native == null || !Native.IsCurrent() ||
                        Context == null || !Context.IsCurrent() ||
                        Target == null || Target.activeSelf != expectedEnabled ||
                        !ReferenceEquals(WorldMap.gd_points, Registry) || Registry.Count != Points.Length)
                        return Invalidate();
                    for (int i = 0; i < Points.Length; i++)
                    {
                        if (Points[i] == null || Objects[i] == null || !ReferenceEquals(Registry[i], Points[i]) ||
                            !ReferenceEquals(Points[i].gameObject, Objects[i]) ||
                            !string.Equals(Points[i].gd_tag, Tags[i], StringComparison.Ordinal)) return Invalidate();
                    }
                    return true;
                }
                catch (Exception) { return Invalidate(); }
            }

            private bool Invalidate() { valid = false; return false; }

            internal bool HistoricalIdentityIsCurrent()
            {
                if (Native == null || !Native.IsIdentityCurrent() || Context == null ||
                    !Context.IsHistoricalCurrent() || Target == null ||
                    !ReferenceEquals(WorldMap.gd_points, Registry) || Registry.Count != Points.Length) return false;
                for (int i = 0; i < Points.Length; i++)
                    if (Points[i] == null || Objects[i] == null || !ReferenceEquals(Registry[i], Points[i]) ||
                        !ReferenceEquals(Points[i].gameObject, Objects[i]) ||
                        !string.Equals(Points[i].gd_tag, Tags[i], StringComparison.Ordinal)) return false;
                // Close after every callback-capable gameObject getter; a late
                // getter cannot replace an earlier same-count registry row/tag.
                if (!ReferenceEquals(WorldMap.gd_points, Registry) || Registry.Count != Points.Length) return false;
                for (int i = 0; i < Points.Length; i++)
                    if (Points[i] == null || Objects[i] == null || !ReferenceEquals(Registry[i], Points[i]) ||
                        !string.Equals(Points[i].gd_tag, Tags[i], StringComparison.Ordinal)) return false;
                return Native.IsIdentityCurrent() && Context.IsHistoricalCurrent() &&
                    ReferenceEquals(WorldMap.gd_points, Registry) && Registry.Count == Points.Length;
            }
        }

        private bool CanObserveLocalGDPointState() => IsStateReceiverReady && IsOnline &&
            !GlobalRemoteApplyActive && !handlingZoneSnapshot && !capturingZoneSnapshot && !handlingZoneEvent;

        // kind: ZoneNavEventCodec.SubGDPointRequestKind for a story Flow change, SubGDPointRequestCampKind for a camp change.
        internal static LocalGDPointChange CaptureLocalGDPointChange(GameObject target, bool enabled, byte kind = 1)
        {
            var receiver = Instance;
            if (receiver == null || target == null) return null;
            bool ownsCapture = false;
            try
            {
                var version = receiver.localGDPointVersions.GetValue(target, _ => new LocalGDPointVersion());
                var generation = new object();
                version.Current = generation;
                // Invalidate older same-target observations even for a nested
                // no-op or suppressed Flow call. Never inhibit the native call.
                if (!receiver.CanObserveLocalGDPointState() || receiver.dispatchingZoneEvent || receiver.capturingLocalGDPoint ||
                    target.activeSelf == enabled) return null;
                // Authority helpers can call native Flow before SetActive has
                // changed its value. Stop recursive authorization, but preserve
                // the nested native call and its generation invalidation above.
                receiver.capturingLocalGDPoint = true;
                ownsCapture = true;
                var scope = new LocalGDPointScope
                {
                    Receiver = receiver, Native = new ZoneEventTarget(), Target = target, Enabled = enabled, Kind = kind,
                    Version = version, Generation = generation, Cycle = receiver.zoneSnapshotCycle,
                    Subscription = receiver.StateReceiverSubscriptionCycle, Registry = WorldMap.gd_points
                };
                if (!scope.Native.IsCurrent() || scope.Registry == null || scope.Registry.Count == 0 ||
                    scope.Registry.Count > ZoneNavSnapshotCodec.MaxGDPoints) return null;
                // Freeze all tag identities BEFORE callback-capable authority
                // selection, so a same-count replacement cannot retarget the event.
                scope.Points = scope.Registry.ToArray();
                scope.Objects = new GameObject[scope.Points.Length];
                scope.Tags = new string[scope.Points.Length];
                GDPoint selected = null;
                for (int i = 0; i < scope.Points.Length; i++)
                {
                    var point = scope.Points[i];
                    if (point == null || point.gameObject == null) return null;
                    scope.Objects[i] = point.gameObject;
                    scope.Tags[i] = point.gd_tag;
                    if (!ReferenceEquals(scope.Objects[i], target)) continue;
                    if (!ReferenceEquals(selected, null) && !ReferenceEquals(selected, point)) return null;
                    selected = point;
                    scope.Tag = point.gd_tag;
                }
                if (selected == null || string.IsNullOrEmpty(scope.Tag)) return null;
                for (int i = 0; i < scope.Points.Length; i++)
                    if (string.Equals(scope.Tags[i], scope.Tag, StringComparison.Ordinal) &&
                        !ReferenceEquals(scope.Points[i], selected)) return null;
                if (!ZoneNavEventCodec.TryEncode(receiver.IsHost ? SubGDPointState : SubGDPointRequest, 0, scope.Tag, enabled, 0,
                        receiver.IsHost ? (byte)0 : kind, null, out _) ||
                    !receiver.TryCaptureZoneContext(receiver.IsHost, out scope.Context) ||
                    !scope.IsCurrent(!enabled)) return null;
                return new LocalGDPointChange { Scope = scope };
            }
            catch (Exception ex)
            {
                receiver.WarnZoneSnapshot("Local GDPoint observation deferred: " + ex.Message);
                return null;
            }
            finally { if (ownsCapture) receiver.capturingLocalGDPoint = false; }
        }

        internal static void CompleteLocalGDPointChange(LocalGDPointChange observation)
        {
            if (observation == null || observation.Consumed) return;
            observation.Consumed = true;
            var scope = observation.Scope as LocalGDPointScope;
            if (scope == null || !scope.IsCurrent(scope.Enabled)) return;
            // This certifies only the observed SetActive return, not the rest of
            // the story Flow, remote application, or host approval of a client action.
            // A member's change is a request: the host validates it, applies it once and announces the result.
            if (!scope.Receiver.IsHost)
            {
                scope.Receiver.SendGDPointRequestEvent(scope.Tag, scope.Enabled, scope.Kind,
                    () => scope.IsCurrent(scope.Enabled), scope.HistoricalIdentityIsCurrent);
                return;
            }
            scope.Receiver.MarkDirty();
            scope.Receiver.SendGDPointStateEvent(scope.Tag, scope.Enabled, () => scope.IsCurrent(scope.Enabled),
                scope.HistoricalIdentityIsCurrent);
        }
    }
}
