using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        private object zoneSnapshotCycle = new object();
        private bool handlingZoneSnapshot, capturingZoneSnapshot, dispatchingZoneSnapshot;
        internal object SnapshotSubscriptionToken => StateReceiverSubscriptionCycle;
        private const float ZoneSnapshotQueueRetrySeconds = 1f;
        private float nextZoneSnapshotQueueRetryAt;
        private ZoneNavSnapshotState pendingZoneCaptureState;
        private ZoneSnapshotContext pendingZoneCaptureContext;
        private byte[] pendingZoneCapturePayload;
        private uint pendingZoneCaptureSequence;
        // The periodic lease the pending capture was taken under; null only
        // for a capture made outside the periodic sender.
        private object pendingZoneCaptureLease;
        private static ZoneNavSequenceState retainedZoneSequences;
        private ZoneNavSequenceState zoneSequenceMirror;
        private float nextZoneSnapshotWarningAt;

        private sealed class ZoneSnapshotContext
        {
            internal ZoneNavSync Receiver;
            internal object Cycle, Subscription;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal OnlineCoopManager Online;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal ZoneNavSequenceState Sequences;

            // Historical completion is independent of the current receiver,
            // subscription, readiness and the latest sequence/value. Transport
            // readiness is checked separately before attempting queue admission.
            internal bool IsHistoricalCurrent() => Session != null && Transport != null &&
                ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                ReferenceEquals(SteamLobbyManager.Instance, Lobby) && Lobby != null &&
                Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                ReferenceEquals(OnlineCoopManager.Instance, Online) && Online != null &&
                Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                Transport.IsStateReceiverSessionBound(Session);

            internal bool IsCurrent(bool authenticate = false)
            {
                if (authenticate)
                {
                    if (Transport == null || !Transport.TryGetStateReceiverSession(out var current) ||
                        !ReferenceEquals(current, Session)) return false;
                    if (Session.Role == ActorOperationSessionRole.Client &&
                        (Lobby == null || !Lobby.IsPeerCompatibilityValidated(new CSteamID(Session.HostSteamId)))) return false;
                    var lobbyId = new CSteamID(Session.LobbyId);
                    int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
                    if (count < (Session.Role == ActorOperationSessionRole.Host ? 1 : 2) || count > 4) return false;
                    var members = new HashSet<ulong>();
                    for (int i = 0; i < count; i++)
                    {
                        ulong member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                        if (member == 0 || !members.Add(member)) return false;
                    }
                    if (!members.Contains(Session.HostSteamId) || !members.Contains(Session.LocalActorSteamId) ||
                        !Transport.TryGetStateReceiverSession(out var afterMembership) ||
                        !ReferenceEquals(afterMembership, Session)) return false;
                }
                return (Sequences == null || ReferenceEquals(retainedZoneSequences, Sequences)) &&
                    SyncBehaviour.IsCapturedWorldGenerationCurrent(Transport, WorldGenerationId) &&
                    Receiver != null && ReferenceEquals(Instance, Receiver) &&
                    ReferenceEquals(Receiver.zoneSnapshotCycle, Cycle) &&
                    ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) &&
                    Receiver.IsStateReceiverReady && MainGame.game_started &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    Lobby != null && Lobby.IsInLobby && Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                    (Session.Role != ActorOperationSessionRole.Client || Lobby.HasCachedPeerCompatibility(Session.HostSteamId)) &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) && Online != null && Online.IsOnlineCoopEnabled &&
                    Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                    Transport.IsStateReceiverSessionBound(Session);
            }
        }

        private bool TryCaptureZoneContext(bool host, out ZoneSnapshotContext context)
        {
            context = new ZoneSnapshotContext
            {
                Receiver = this, Cycle = zoneSnapshotCycle, Subscription = StateReceiverSubscriptionCycle,
                Transport = SteamP2PManager.Instance, Lobby = SteamLobbyManager.Instance, Online = OnlineCoopManager.Instance
            };
            if (context.Transport == null || !context.Transport.TryGetStateReceiverSession(out var session) ||
                session == null || session.Role != (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client)) return false;
            context.Session = session;
            // Pin the host-issued generation, including the zero value that
            // means "no activated world". The periodic lease intentionally
            // admits that state, but a later activation or a different
            // generation still retires this custody and its sequence namespace.
            if (!SyncBehaviour.TryCaptureWorldGenerationId(context.Transport,
                    out context.WorldGenerationId) && retainedZoneSequences != null &&
                retainedZoneSequences.MatchesSession(session))
                context.WorldGenerationId = retainedZoneSequences.WorldGenerationId;
            if (!context.IsCurrent(true)) return false;
            if (retainedZoneSequences == null ||
                !retainedZoneSequences.Matches(session, context.WorldGenerationId))
            {
                retainedZoneSequences = new ZoneNavSequenceState(session,
                    context.WorldGenerationId);
                LastSentFingerprint = string.Empty;
                ForceNextSend = true;
                nextZoneSnapshotQueueRetryAt = 0f;
                ResetTeleportLockSendState();
            }
            context.Sequences = retainedZoneSequences;
            if (!ReferenceEquals(zoneSequenceMirror, context.Sequences))
            {
                zoneSequenceMirror = context.Sequences;
                ClearSequences();
                foreach (var accepted in context.Sequences.Received)
                    RecordAcceptedSequence(accepted.Value, new CSteamID(accepted.Key));
            }
            NextSequence = context.Sequences.NextSequence;
            return context.IsCurrent();
        }

        // The retained fence outlives component and subscription resets on
        // purpose, but a released peer is a different trigger: its next
        // membership restarts at zero. Only the current receiver retires the
        // entry, and it never re-seeds the base mirror, so the cursor the
        // release just forgot stays forgotten.
        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || !ReferenceEquals(Instance, this)) return;
            ZoneNavSequenceState retained = retainedZoneSequences;
            if (retained != null) retained.Forget(peerSteamId);
        }

        private void RecordZoneSequence(ZoneSnapshotContext context, CSteamID sender, uint sequence)
        {
            context.Sequences.RecordAccepted(sender.m_SteamID, sequence);
            RecordAcceptedSequence(sequence, sender);
        }

        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = null;
            if (handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneSnapshot || handlingZoneEvent || dispatchingZoneEvent ||
                !IsStateReceiverReady || !IsHost || GlobalRemoteApplyActive ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(0))
                return null;
            ClearPendingZoneCapture();
            capturingZoneSnapshot = true;
            try
            {
                // Freeze native facts before live authority queries. Missing or
                // excessive data rejects the whole capture, never a truncated prefix.
                if (!TryCaptureNativeZoneSnapshot(out var native)) return null;
                if (!TryCaptureZoneContext(true, out var context) || !native.IsStillCurrent())
                {
                    WarnZoneSnapshot("Full zone/navigation capture deferred: authority is unavailable or native data changed during authorization.");
                    return null;
                }
                uint sequence = context.Sequences.NextSequence;
                var source = native.Snapshot;
                if (sequence == uint.MaxValue || !ZoneNavSnapshotCodec.TryCreate(sequence, source.KnownZones,
                    source.LayoutHash, source.Points, source.TeleportLocked, source.TeleportLockParam, source.WorldZones, out var numbered) ||
                    !ZoneNavSnapshotCodec.TryEncode(numbered, out var body) ||
                    !ZoneNavMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var payload)) return null;
                string content = ZoneNavSnapshotCodec.ContentFingerprint(native.Snapshot);
                if (content == null || !context.IsCurrent(true) || !native.IsStillCurrent() ||
                    !IsActivePeriodicSnapshotLeaseCurrent ||
                    !context.IsCurrent() || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !context.Sequences.TryReserve(sequence)) return null;
                NextSequence = context.Sequences.NextSequence;
                fingerprint = content;
                pendingZoneCaptureState = native;
                pendingZoneCaptureContext = context;
                pendingZoneCapturePayload = (byte[])payload.Clone();
                pendingZoneCaptureSequence = sequence;
                pendingZoneCaptureLease = activeSyncSequenceOperation;
                return payload;
            }
            catch (Exception ex) { WarnZoneSnapshot("Full zone/navigation capture deferred: " + ex.Message); return null; }
            finally { capturingZoneSnapshot = false; }
        }

        protected override void BroadcastPayload(byte[] payload) =>
            BroadcastPreparedZoneSnapshot(payload);

        private bool TryCaptureNativeZoneSnapshot(out ZoneNavSnapshotState native)
        {
            if (ZoneNavSnapshotState.TryCapture(0, out native, out var failure)) return true;
            WarnZoneSnapshot("Native zone/navigation capture deferred: " + failure);
            return false;
        }

        private void ClearPendingZoneCapture()
        {
            pendingZoneCaptureState = null;
            pendingZoneCaptureContext = null;
            pendingZoneCapturePayload = null;
            pendingZoneCaptureSequence = 0;
            pendingZoneCaptureLease = null;
        }

        private static bool SameZonePayload(byte[] supplied, byte[] captured)
        {
            if (supplied == null || captured == null || supplied.Length != captured.Length) return false;
            for (int i = 0; i < supplied.Length; i++)
                if (supplied[i] != captured[i]) return false;
            return true;
        }

        private void BroadcastPreparedZoneSnapshot(byte[] payload)
        {
            if (handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneSnapshot || handlingZoneEvent || dispatchingZoneEvent) return;
            var capture = pendingZoneCaptureState;
            var context = pendingZoneCaptureContext;
            var frozen = pendingZoneCapturePayload;
            uint sequence = pendingZoneCaptureSequence;
            object lease = pendingZoneCaptureLease;
            // A capture is a one-use local proof, not a reusable send capability.
            // Detach it before callback-capable authorization or queue preparation.
            ClearPendingZoneCapture();
            object cycle = zoneSnapshotCycle;
            object subscription = StateReceiverSubscriptionCycle;
            bool accepted = false;
            dispatchingZoneSnapshot = true;
            try
            {
                if (!ZoneNavMessageCodec.EnsureWireFieldCoverage(0) || capture == null || context == null ||
                    GlobalRemoteApplyActive || !SameZonePayload(payload, frozen) ||
                    !context.IsCurrent(true) || !capture.IsStillCurrent() ||
                    context.Sequences.NextSequence != sequence + 1) return;
                accepted = context.Transport.BroadcastZoneNavSnapshot(frozen, () =>
                    // The transport finishes live Steam/roster checks first.
                    // This last native/session proof must remain callback-free.
                    (lease == null || IsPeriodicSnapshotLeaseCurrent(lease)) &&
                    !GlobalRemoteApplyActive && ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                    context.IsCurrent() && capture.IsStillCurrent() &&
                    context.Sequences.NextSequence == sequence + 1);
            }
            catch (Exception ex) { WarnZoneSnapshot("Zone/navigation snapshot queue admission deferred: " + ex.Message); }
            finally
            {
                dispatchingZoneSnapshot = false;
                // An old dispatch must not install its retry deadline into a
                // receiver that was disabled/re-enabled by a native callback.
                if (ReferenceEquals(cycle, zoneSnapshotCycle))
                {
                    if (!accepted)
                    {
                        // The periodic base records its fingerprint before send.
                        // Failed admission must not suppress identical content;
                        // recapture after bounded backpressure uses a fresh sequence.
                        LastSentFingerprint = string.Empty;
                        ForceNextSend = true;
                        // Subscription-only replacement does not reset the base
                        // fingerprint. Clear the unsent mark without carrying an
                        // old subscription's backoff into the fresh subscription.
                        nextZoneSnapshotQueueRetryAt = ReferenceEquals(subscription, StateReceiverSubscriptionCycle)
                            ? UnityEngine.Time.realtimeSinceStartup + ZoneSnapshotQueueRetrySeconds : 0f;
                    }
                    else nextZoneSnapshotQueueRetryAt = 0f;
                }
            }
        }

        // Client cache of the content (no sequence) of the last full refresh that
        // was applied in full. Forgotten whenever local navigation state moves:
        // any applied or sent navigation event, any new full apply attempt, and
        // a new receiver cycle/session.
        private const float UnchangedRefreshFullCheckSeconds = 300f;
        private string appliedZoneContent;
        private float appliedZoneContentAt;
        private object appliedZoneContentCycle, appliedZoneContentSubscription;
        private ActorOperationSessionBinding appliedZoneContentSession;
        private int skippedUnchangedRefreshes;

        private void ForgetAppliedZoneContent()
        {
            appliedZoneContent = null;
            appliedZoneContentCycle = null;
            appliedZoneContentSubscription = null;
            appliedZoneContentSession = null;
        }

        private void RememberAppliedZoneContent(ZoneNavSnapshot incoming, ZoneSnapshotContext context)
        {
            appliedZoneContent = ZoneNavSnapshotCodec.ContentFingerprint(incoming);
            appliedZoneContentAt = UnityEngine.Time.realtimeSinceStartup;
            appliedZoneContentCycle = zoneSnapshotCycle;
            appliedZoneContentSubscription = StateReceiverSubscriptionCycle;
            appliedZoneContentSession = context?.Session;
        }

        private bool TrySkipUnchangedFullRefresh(CSteamID sender, ZoneNavMessage message, ZoneNavSnapshot incoming)
        {
            string cached = appliedZoneContent;
            // A pending point sort or an armed recovery test needs the full path,
            // and so does a host teleport lock: it applies only to members of the
            // host's scene, which can change without the content changing.
            if (cached == null || incoming.TeleportLocked || pendingPointSorts.Count > 0 ||
                dropNextHostFullSnapshotForTest ||
                pendingRecoveryTestZoneId != null ||
                UnityEngine.Time.realtimeSinceStartup - appliedZoneContentAt >= UnchangedRefreshFullCheckSeconds ||
                !ReferenceEquals(appliedZoneContentCycle, zoneSnapshotCycle) ||
                !ReferenceEquals(appliedZoneContentSubscription, StateReceiverSubscriptionCycle)) return false;
            string content = ZoneNavSnapshotCodec.ContentFingerprint(incoming);
            if (content == null || !string.Equals(content, cached, StringComparison.Ordinal)) return false;
            GameSave save = MainGame.me?.save;
            if (save == null || !TryCaptureZoneContext(false, out var context) ||
                !ReferenceEquals(context.Session, appliedZoneContentSession) ||
                !context.Transport.IsZoneNavMessageCurrent(sender, message) || !context.IsCurrent() ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                !context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence)) return false;
            // Consume the sequence so ordering stays exact; the host's zones
            // still acknowledge this player's pending discoveries.
            RecordZoneSequence(context, sender, incoming.Sequence);
            TeleportLockObserved?.Invoke(sender.m_SteamID, incoming.TeleportLocked, incoming.TeleportLockParam);
            AcknowledgeLocalDiscoveries(context, save, incoming.KnownZones);
            skippedUnchangedRefreshes++;
            if (skippedUnchangedRefreshes == 1 || skippedUnchangedRefreshes % 20 == 0)
                CoopMod.Logger.LogInfo($"{LogPrefix} Skipped an unchanged full zone/nav refresh " +
                    $"({skippedUnchangedRefreshes} so far); a full check still runs every {UnchangedRefreshFullCheckSeconds:0} s.");
            return true;
        }

        private void HandleFullSnapshotPayload(CSteamID sender, ZoneNavMessage message) =>
            ApplyFullSnapshotPayload(sender, message, null);

        private ZoneNavBaselineApplyResult ApplyFullSnapshotPayload(CSteamID sender, ZoneNavMessage message, Func<bool> isStillReady)
        {
            if (handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneSnapshot || handlingZoneEvent || dispatchingZoneEvent ||
                !IsStateReceiverReady || !IsOnline || IsHost || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                GlobalRemoteApplyActive) return ZoneNavBaselineApplyResult.Rejected;
            // Validate all compression, fields, fallback records and EOF before
            // native capture, test-drop hooks, sequence consumption or writes.
            if (!ZoneNavSnapshotCodec.TryDecode(message.CopyPayload(), out var incoming))
            {
                WarnZoneSnapshot("Rejected malformed full zone/navigation snapshot.");
                return ZoneNavBaselineApplyResult.Rejected;
            }
            handlingZoneSnapshot = true;
            long zoneStage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            string zoneStageName = "ZoneNav.Prepare";
            void NextZoneStage(string name)
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection(zoneStageName, zoneStage);
                zoneStage = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                zoneStageName = name;
            }
            try
            {
                // The host re-sends the whole state every 30 s as a safety net.
                // Same content as the last refresh applied in full: skip the
                // ~100 ms native capture and projection (full check every 5 min).
                if (isStillReady == null && TrySkipUnchangedFullRefresh(sender, message, incoming))
                    return ZoneNavBaselineApplyResult.Applied;
                ForgetAppliedZoneContent();
                if (!TryCaptureNativeZoneSnapshot(out var native) ||
                    !TryCaptureZoneContext(false, out var context) ||
                    !context.Transport.IsZoneNavMessageCurrent(sender, message) || !context.IsCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !native.IsStillCurrent()) return ZoneNavBaselineApplyResult.Rejected;
                if (!context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence))
                    return isStillReady != null && ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                        context.IsCurrent(true) && isStillReady() && ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                        context.IsCurrent() && native.IsStillCurrent() && context.IsCurrent() &&
                        ZoneNavMessageCodec.EnsureWireFieldCoverage(0)
                        ? ZoneNavBaselineApplyResult.Stale : ZoneNavBaselineApplyResult.Rejected;
                // Recovery fault injection exercises periodic delivery, not the
                // independent initial-baseline offer/receipt lane.
                if (isStillReady == null && TryDropImmediateFullSnapshotForRecoveryTest(incoming.Sequence, sender, context))
                    return ZoneNavBaselineApplyResult.Rejected;
                ZoneNavSnapshotPlan plan;
                bool prepared = isStillReady == null ? native.TryPrepare(incoming, out plan) :
                    native.TryPrepareReceiverBaseline(incoming, out plan);
                if (!prepared)
                {
                    WarnZoneSnapshot(isStillReady == null
                        ? "Full zone/navigation refresh deferred: known zones, GDPoints or the complete WorldZone collider layout are incomplete, ambiguous or changed."
                        : "Zone/navigation receiver baseline pending: exact point/collider layouts or host-equal retained discoveries are unavailable.");
                    return ZoneNavBaselineApplyResult.Rejected;
                }
                if (!native.TryPrepareProjection(plan, out var projection)) return ZoneNavBaselineApplyResult.Rejected;
                var lifetime = isStillReady == null ? null : PrepareReceiverBaselineLifetime(native, context);
                bool knownZonesChanged = plan.KnownZones.Count != native.Zones.Count;
                if (!ZoneNavMessageCodec.EnsureWireFieldCoverage(0) || !context.IsCurrent(true) ||
                    (isStillReady != null && !isStillReady()) || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !context.IsCurrent() || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !native.IsStillCurrent() || !projection.IsComplete() ||
                    !context.IsCurrent() || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                    !context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence)) return ZoneNavBaselineApplyResult.Rejected;

                // Managed publication precedes native activation/parameter/UI
                // callbacks. Consume once before those effects: they may be
                // partial and cannot be certified or safely replayed as a whole.
                RecordZoneSequence(context, sender, incoming.Sequence);
                if (!projection.PublishKnownZones()) return ZoneNavBaselineApplyResult.Rejected;
                // Check the previous native callback before asking live authority
                // anything else. A later planned write must not hide interference
                // with an earlier point, an unchanged point or the known-zone list.
                bool ProjectionCurrent()
                {
                    if (projection.IsCurrent()) return true;
                    WarnZoneSnapshot("Full zone/navigation refresh stopped: native callbacks changed the staged known-zone/activeSelf/collider projection; prior effects are not rolled back.");
                    return false;
                }
                // Callback-capable queries first (Steam membership, readiness),
                // then the cheap local facts they could have changed. One pass
                // of each: this runs many times per refresh, and repeating the
                // whole chain made every 30 s refresh a ~200 ms frame stall.
                bool Continue() => ZoneNavMessageCodec.EnsureWireFieldCoverage(0) && context.IsCurrent(true) &&
                    (isStillReady == null || isStillReady()) && context.IsCurrent() && ProjectionCurrent() &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(0);
                NextZoneStage("ZoneNav.Points");
                PrunePendingPointSorts();
                int changed = 0;
                foreach (var target in plan.Points)
                {
                    // Reading activeSelf does not dispatch a native callback.
                    // Clean unchanged points retain the cheap path. A previous
                    // partial enabling pass can leave activeSelf true while its
                    // child sorting is still pending; retry only that marker.
                    if (target.GameObject == null) return ZoneNavBaselineApplyResult.Rejected;
                    bool stateChanged = target.GameObject.activeSelf != target.Enabled;
                    if (!stateChanged && !target.Enabled) ForgetPendingPointSort(target.GameObject);
                    if (!stateChanged && !(target.Enabled && HasPendingPointSort(target.Point, target.GameObject))) continue;
                    if (!Continue()) return ZoneNavBaselineApplyResult.Rejected;
                    if (target.Enabled && !BeginPointSort(target.Point, target.GameObject, context)) return ZoneNavBaselineApplyResult.Rejected;
                    if (stateChanged)
                    {
                        if (!projection.TryExpectPoint(target)) return ZoneNavBaselineApplyResult.Rejected;
                        target.GameObject.SetActive(target.Enabled);
                        // Only this activation was expected. Stop before another
                        // helper/query if a callback changed other shared facts.
                        if (!ProjectionCurrent()) return ZoneNavBaselineApplyResult.Rejected;
                        changed++;
                        if (!target.Enabled) ForgetPendingPointSort(target.GameObject);
                    }
                    if (target.Enabled && (!Continue() ||
                        !CompletePointSort(target.GameObject, () => ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                            context.IsCurrent() && projection.IsCurrent() && context.IsCurrent() &&
                            ZoneNavMessageCodec.EnsureWireFieldCoverage(0)) ||
                        !Continue())) return ZoneNavBaselineApplyResult.Rejected;
                }
                // GDPoint activation may attach new components. Prove complete
                // topology before beginning scalar projection, without scanning
                // component arrays once per individual setter or child sorter.
                if (!Continue() || !projection.IsComplete()) return ZoneNavBaselineApplyResult.Rejected;
                NextZoneStage("ZoneNav.Zones");
                int collidersChanged = 0;
                foreach (var target in plan.WorldZones.Targets)
                {
                    if (target.Collider == null) return ZoneNavBaselineApplyResult.Rejected;
                    if (target.Collider.enabled == target.Enabled) continue;
                    if (!Continue() || !plan.WorldZones.TryExpect(target)) return ZoneNavBaselineApplyResult.Rejected;
                    // Project the exact bit, not a whole-zone enable/disable:
                    // the native methods flatten mixed states and also rebuild
                    // membership/grids/totems. Those derived caches are outside
                    // this scalar baseline, not story operations to replay.
                    target.Collider.enabled = target.Enabled;
                    if (!ProjectionCurrent()) return ZoneNavBaselineApplyResult.Rejected;
                    collidersChanged++;
                }
                // Host member lists install after the collider projection is proven
                // complete. This path runs no native callback and adds no collider
                // component, so the layout proof above still holds.
                NextZoneStage("ZoneNav.Finish");
                // One proof between each callback-capable step. Back-to-back
                // repeats with nothing in between cannot observe anything new.
                if (!TimedZoneCheck("ZoneNav.Fin.Continue", Continue) || !TimedZoneCheck("ZoneNav.Fin.Complete", projection.IsComplete) ||
                    !TimedZoneCheck("ZoneNav.Fin.Membership", () => TryInstallWorldZoneMembership(projection.WorldZones, incoming.WorldZones)) || !TimedZoneCheck("ZoneNav.Fin.Continue", Continue))
                    return ZoneNavBaselineApplyResult.Rejected;
                if (!TimedZoneCheck("ZoneNav.Fin.TeleportLock", () => ApplySnapshotTeleportLock(native, incoming, sender, Continue)) ||
                    !TimedZoneCheck("ZoneNav.Fin.Continue", Continue)) return ZoneNavBaselineApplyResult.Rejected;
                if (knownZonesChanged)
                {
                    TimedZoneCheck("ZoneNav.Fin.MapRefresh", () => { Patches.MapGUIPatches.RefreshKnownZoneVisibility(); return true; });
                    if (!TimedZoneCheck("ZoneNav.Fin.Continue", Continue)) return ZoneNavBaselineApplyResult.Rejected;
                }
                CompleteZoneRecoveryTestIfRecovered(native.Save);
                ApplyEchoSuppress();
                // The recovery log above can call back; the completion log
                // below must not claim an apply that is about to be refused.
                if (!TimedZoneCheck("ZoneNav.Fin.Continue", Continue) ||
                    !TimedZoneCheck("ZoneNav.Fin.Complete", projection.IsComplete))
                    return ZoneNavBaselineApplyResult.Rejected;
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied validated full zone/nav refresh " +
                    $"(gd_changed={changed}, gd_mode={(plan.UsedIndexedLayout ? "indexed" : "tag_fallback")}, colliders_changed={collidersChanged}); " +
                    "staged known-zone/activeSelf/collider projection verified, not a complete native-navigation receipt.");
                // A targeted result must remain exact after the final logger
                // and readiness callbacks as well. Only the shared projection
                // is certified, never teleport policy, scripts or rendered UI.
                if (!TimedZoneCheck("ZoneNav.Fin.Continue", Continue) || !TimedZoneCheck("ZoneNav.Fin.Complete", projection.IsComplete) ||
                    (isStillReady != null && !lifetime.IsCurrent()) || !context.IsCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(0)) return ZoneNavBaselineApplyResult.Rejected;
                TimedZoneCheck("ZoneNav.Fin.Discoveries", () => { AcknowledgeLocalDiscoveries(context, native.Save, incoming.KnownZones); return true; });
                if (!context.IsCurrent() || !ZoneNavMessageCodec.EnsureWireFieldCoverage(0))
                    return ZoneNavBaselineApplyResult.Rejected;
                // Publish installation evidence only after the last readiness
                // callback and complete projection proof have succeeded. A late
                // rejected attempt must not replace a legitimate prior token.
                if (isStillReady != null) receiverBaselineLifetime = lifetime;
                RememberAppliedZoneContent(incoming, context);
                return ZoneNavBaselineApplyResult.Applied;
            }
            catch (Exception ex)
            {
                WarnZoneSnapshot("Full zone/navigation refresh stopped; native effects may be partial: " + ex.Message);
            }
            finally
            {
                GraveyardKeeperCoop.Utils.FrameProfiler.EndSection(zoneStageName, zoneStage);
                handlingZoneSnapshot = false;
            }
            return ZoneNavBaselineApplyResult.Rejected;
        }

        // Times one step of a full zone/navigation apply under its own profiler name.
        private static bool TimedZoneCheck(string name, Func<bool> step)
        {
            long started = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try { return step(); }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection(name, started); }
        }

        private bool ApplySnapshotTeleportLock(ZoneNavSnapshotState native, ZoneNavSnapshot incoming, CSteamID sender, Func<bool> isCurrent)
        {
            // This remains the existing session-runtime compatibility pair,
            // not shared campaign ownership or part of an initial-baseline ACK.
            // Decision 86: the host's lock applies only to a participant of the host's scene.
            TeleportLockObserved?.Invoke(sender.m_SteamID, incoming.TeleportLocked, incoming.TeleportLockParam);
            if (!IsScenePartyMember(sender)) return isCurrent();
            var playerData = native.PlayerData;
            bool currentLocked = playerData.GetParam("lock_tp", 0f) > 0.5f;
            if (!isCurrent()) return false;
            int currentParam = (int)playerData.GetParam("lock_tp_param", 0f);
            if (!isCurrent()) return false;
            isApplyingRemoteTeleportLock = true;
            try
            {
                if (currentLocked != incoming.TeleportLocked)
                    playerData.SetParam("lock_tp", incoming.TeleportLocked ? 1f : 0f);
                if (!isCurrent()) return false;
                if (currentParam != incoming.TeleportLockParam)
                    playerData.SetParam("lock_tp_param", (float)incoming.TeleportLockParam);
                return isCurrent();
            }
            finally { isApplyingRemoteTeleportLock = false; }
        }

        private void WarnZoneSnapshot(string message)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < nextZoneSnapshotWarningAt) return;
            nextZoneSnapshotWarningAt = now + 5f;
            CoopMod.Logger.LogWarning(LogPrefix + " " + message);
        }
    }
}
