using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class ZoneNavSync
    {
        private bool dispatchingZoneEvent, handlingZoneEvent;
        private static ZoneEventTarget outboundPublicationLifetime;

        // A receiver/subscription can be recreated without replacing the world.
        // Preserve sealed history across that churn, but never carry it into a
        // different native application. No live authorization or collection scan.
        internal static object OutboundPublicationLifetimeToken
        {
            get
            {
                if (outboundPublicationLifetime != null && outboundPublicationLifetime.IsIdentityCurrent())
                    return outboundPublicationLifetime;
                var current = new ZoneEventTarget();
                if (!current.IsIdentityCurrent()) return null;
                outboundPublicationLifetime = current;
                return current;
            }
        }

        // Pin native owners before live authorization. This is not a complete
        // projection of native zone scripts or a transactional effect receipt.
        private sealed class ZoneEventTarget
        {
            private readonly MainGame game = MainGame.me;
            internal readonly GameSave Save = MainGame.me?.save;
            private readonly WorldGameObject player = MainGame.me?.player;
            internal readonly Item PlayerData = MainGame.me?.player?.data;
            private readonly object map = MainGame.me?.save?.map;
            private readonly object root = MainGame.me?.world_root;
            private readonly object logics = MainGame.me?.save?.game_logics;

            private static bool Alive(object value) => !ReferenceEquals(value, null) &&
                (!(value is UnityEngine.Object native) || native != null);

            internal bool IsCurrent() => MainGame.game_started && IsIdentityCurrent();

            internal bool IsIdentityCurrent() => Alive(game) &&
                Ownership.CampaignSaveFieldBoundary.EnsureCoverage(Save) &&
                Alive(player) && PlayerData != null && Alive(map) && Alive(root) && Alive(logics) &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, Save) &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, PlayerData) &&
                ReferenceEquals(Save.map, map) && ReferenceEquals(game.world_root, root) &&
                ReferenceEquals(Save.game_logics, logics);
        }

        internal void SendZoneDiscoveredEvent(string zoneId) =>
            SendZoneEvent(SubZoneDiscovered, zoneId ?? "");

        internal void SendGDPointStateEvent(string gdTag, bool enabled, Func<bool> isStillCurrent = null,
            Func<bool> historicalLease = null) =>
            SendZoneEvent(SubGDPointState, gdTag ?? "", enabled, isStillCurrent: isStillCurrent, historicalLease: historicalLease);

        internal void SendGDPointRequestEvent(string gdTag, bool enabled, byte kind, Func<bool> isStillCurrent = null,
            Func<bool> historicalLease = null) =>
            SendZoneEvent(SubGDPointRequest, gdTag ?? "", enabled, 0, kind, null, isStillCurrent, historicalLease);

        internal void SendZoneEnabledEvent(string zoneId, bool enabled, Func<bool> isStillCurrent = null,
            Func<bool> historicalLease = null) =>
            SendZoneEvent(SubZoneEnabled, zoneId ?? "", enabled, isStillCurrent: isStillCurrent, historicalLease: historicalLease);

        internal void SendTeleportLockEvent(bool locked, int lockParam)
        {
            if (!isApplyingRemoteTeleportLock) SendZoneEvent(SubTeleportLock, null, locked, lockParam);
        }

        internal void SendGDZoneEvent(string zoneName, byte eventType, string ovrMusic,
            Func<bool> isStillCurrent = null, Func<bool> historicalLease = null) =>
            SendZoneEvent(SubGDZoneEvent, zoneName ?? "", false, 0, eventType, ovrMusic ?? "",
                isStillCurrent, historicalLease);

        private static bool CanStoreZoneLockParam(int value)
        {
            float stored = value;
            return (double)stored == (double)value;
        }

        private void SendZoneEvent(byte subtype, string id, bool enabled = false,
            int lockParam = 0, byte eventType = 0, string music = null, Func<bool> isStillCurrent = null,
            Func<bool> historicalLease = null)
        {
            // Keep direct events active during full dispatch: some effects do
            // not exist in a full refresh and cannot be recovered by dropping it.
            // Local navigation state moved: the next host refresh must be applied
            // in full. A discovery (often a resend) only adds a zone, which a
            // refresh never removes, so it keeps the cache; a GDZone transition
            // only reports an enter/exit and changes no refreshed state.
            if (subtype != SubZoneDiscovered && subtype != SubGDZoneEvent) ForgetAppliedZoneContent();
            if (handlingZoneSnapshot || capturingZoneSnapshot || dispatchingZoneEvent ||
                !IsStateReceiverReady || !IsOnline || GlobalRemoteApplyActive ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype)) return;
            if (subtype == SubTeleportLock && !CanStoreZoneLockParam(lockParam)) return;
            dispatchingZoneEvent = true;
            SteamP2PManager outboxTransport = null;
            try
            {
                if ((isStillCurrent != null && !isStillCurrent()) ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype)) return;
                var target = new ZoneEventTarget();
                object application = OutboundPublicationLifetimeToken;
                if (application == null || !target.IsCurrent() || !TryCaptureZoneContext(IsHost, out var context) ||
                    (isStillCurrent != null && !isStillCurrent())) return;
                // Session selection precedes this cache so a new application
                // cannot inherit the previous session's teleport suppression.
                if (subtype == SubTeleportLock && hasLastSentTeleportLock &&
                    lastSentTeleportLocked == enabled && lastSentTeleportLockParam == lockParam) return;
                uint sequence = context.Sequences.NextSequence;
                if (!ZoneNavEventCodec.TryEncode(subtype, sequence, id, enabled, lockParam, eventType, music, out var body) ||
                    !ZoneNavMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var envelope) ||
                    !context.IsCurrent(true) || !target.IsCurrent() ||
                    (isStillCurrent != null && !isStillCurrent()) ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype) || !context.IsCurrent() ||
                    !target.IsCurrent() || !context.Sequences.TryReserve(sequence)) return;
                NextSequence = context.Sequences.NextSequence;
                if ((IsHost && (subtype == SubZoneDiscovered || subtype == SubGDPointState || subtype == SubZoneEnabled)) ||
                    subtype == SubTeleportLock)
                    ForceNextSend = true;
                outboxTransport = context.Transport;
                bool accepted = context.Transport.BroadcastZoneNavSync(envelope, () =>
                    !GlobalRemoteApplyActive && context.IsCurrent() && target.IsCurrent() &&
                    (isStillCurrent == null || isStillCurrent()) &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype) &&
                    context.IsCurrent() && target.IsCurrent(), () =>
                    context.IsHistoricalCurrent() && target.IsIdentityCurrent() &&
                    (historicalLease == null || historicalLease()), application);
                if (!accepted || !context.IsCurrent() || !target.IsCurrent() ||
                    (isStillCurrent != null && !isStillCurrent()) ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype) ||
                    !context.IsCurrent() || !target.IsCurrent()) return;
                if (subtype == SubTeleportLock)
                {
                    hasLastSentTeleportLock = true;
                    lastSentTeleportLocked = enabled;
                    lastSentTeleportLockParam = lockParam;
                }
                CoopMod.Logger.LogInfo($"{LogPrefix} Retained session-bound navigation event for ordered delivery: type={subtype}, id={id}");
            }
            catch (Exception ex) { WarnZoneSnapshot("Navigation event send stopped: " + ex.Message); }
            finally
            {
                // A network callback may complete another native operation.
                // It must append behind this record, not be suppressed by the
                // authorization/recording guard. The transport guards its drain.
                dispatchingZoneEvent = false;
                outboxTransport?.RetryZoneNavEventOutbox(true);
            }
        }

        // Host diagnostics only: a player's dropped navigation event used to
        // vanish silently while the player resent it every second.
        private float nextZoneEventDropLogAt;

        private void NoteZoneEventDropped(ZoneNavEvent incoming, string reason)
        {
            if (!IsHost || incoming == null) return;
            float now = Time.realtimeSinceStartup;
            if (now < nextZoneEventDropLogAt) return;
            nextZoneEventDropLogAt = now + 30f;
            CoopMod.Logger.LogWarning($"{LogPrefix} Ignored a player's navigation event " +
                $"(type={incoming.Subtype}, id={incoming.Id}): {reason}.");
        }

        private void HandleZoneEvent(CSteamID sender, ZoneNavMessage message)
        {
            if (message == null || !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) ||
                !ZoneNavEventCodec.EnsureWireFieldCoverage() ||
                !ZoneNavEventCodec.TryDecode(message.CopyPayload(), out var incoming)) return;
            if (handlingZoneSnapshot || capturingZoneSnapshot || handlingZoneEvent ||
                !IsStateReceiverReady || !IsOnline || GlobalRemoteApplyActive)
            {
                NoteZoneEventDropped(incoming, "another world update was being applied");
                return;
            }
            // The wire preserves int32 grammar, but native Item storage is
            // float-based. Reject lossy values before consuming any cursor.
            if (incoming.Subtype == SubTeleportLock &&
                !CanStoreZoneLockParam(incoming.LockParam)) return;
            // A member's point request is applied by the host only. Members never apply it.
            if (incoming.Subtype == SubGDPointRequest && !IsHost) return;
            handlingZoneEvent = true;
            GDPointEventTarget relayTarget = null;
            bool relayEnabled = false;
            try
            {
                var target = new ZoneEventTarget();
                GDPointEventTarget pointTarget = null;
                WorldZoneEventTarget worldZoneTarget = null;
                // Point and zone events address one native identity, not the
                // first active branch a tag/ID lookup returns. Freeze bounded
                // registries (and a zone's native collider write sets) before
                // live authorization and consuming the shared sequence fence.
                bool pointEvent = incoming.Subtype == SubGDPointState || incoming.Subtype == SubGDPointRequest;
                if (!target.IsCurrent()) { NoteZoneEventDropped(incoming, "the local world is not ready"); return; }
                if ((pointEvent && !GDPointEventTarget.TryCapture(incoming.Id, out pointTarget)) ||
                    (incoming.Subtype == SubZoneEnabled &&
                    !WorldZoneEventTarget.TryCapture(incoming.Id, out worldZoneTarget)))
                {
                    NoteZoneEventDropped(incoming, "its target was not found");
                    return;
                }
                bool EventTargetCurrent() => (pointTarget == null || pointTarget.IsCurrent()) &&
                    (worldZoneTarget == null || worldZoneTarget.IsCurrent());
                if (!TryCaptureZoneContext(IsHost, out var context))
                {
                    NoteZoneEventDropped(incoming, "no current session context");
                    return;
                }
                if (!target.IsCurrent() || !EventTargetCurrent() ||
                    !context.Transport.IsZoneNavMessageCurrent(sender, message) || !context.IsCurrent() ||
                    !target.IsCurrent() || !EventTargetCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) ||
                    !ZoneNavEventCodec.EnsureWireFieldCoverage() ||
                    !context.IsCurrent() || !target.IsCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) ||
                    !ZoneNavEventCodec.EnsureWireFieldCoverage())
                {
                    NoteZoneEventDropped(incoming, "the sender or session changed");
                    return;
                }
                if (!PointEventSenderAdmitted(incoming, sender, context, pointTarget))
                {
                    NoteZoneEventDropped(incoming, "the sender may not change this point");
                    return;
                }
                if (!context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence))
                {
                    NoteZoneEventDropped(incoming, "it is older than the sender's last accepted event (sequence " +
                        incoming.Sequence + ")");
                    return;
                }
                // Complete grammar, native target preflight and exact source/scope
                // precede this fence. Native effects remain one-shot and may
                // be partial; neither a cursor nor a queue is an Applied ACK.
                RecordZoneSequence(context, sender, incoming.Sequence);
                if (incoming.Subtype == SubZoneDiscovered &&
                    TryDropZoneDiscoveredForRecoveryTest(incoming, sender, context, target.Save)) return;
                bool Continue() => EventTargetCurrent() && context.Transport.IsZoneNavMessageCurrent(sender, message) &&
                    context.IsCurrent() && target.IsCurrent() && EventTargetCurrent() && context.IsCurrent() &&
                    target.IsCurrent() &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) &&
                    ZoneNavEventCodec.EnsureWireFieldCoverage();
                if (!Continue()) return;
                // An applied event moves local navigation state; the next host
                // refresh must be applied in full. A remote GDZone transition is
                // only observed (ObserveGDZoneEvent) and moves nothing.
                if (incoming.Subtype != SubGDZoneEvent) ForgetAppliedZoneContent();
                PrunePendingPointSorts();
                switch (incoming.Subtype)
                {
                    case SubZoneDiscovered: ApplyZoneDiscovery(incoming, target, Continue); break;
                    case SubGDPointState: ApplyPointEvent(incoming, pointTarget, context, sender, Continue); break;
                    case SubGDPointRequest:
                        relayTarget = ApplyPointRequest(incoming, pointTarget, context, sender, Continue) ? pointTarget : null;
                        relayEnabled = incoming.Enabled;
                        break;
                    case SubZoneEnabled: ApplyZoneEnabledEvent(incoming, worldZoneTarget, Continue); break;
                    case SubTeleportLock: ApplyTeleportEvent(incoming, target.PlayerData, sender, Continue); break;
                    case SubGDZoneEvent: ObserveGDZoneEvent(incoming, Continue); break;
                }
            }
            catch (Exception ex) { WarnZoneSnapshot("Navigation event application stopped; native effects may be partial: " + ex.Message); }
            finally { handlingZoneEvent = false; }
            // The host's own state event for an accepted member request. Sent after the receive guard clears, so it is
            // not suppressed as a remote echo and carries the host's sequence.
            if (relayTarget != null) RelayAcceptedPointRequest(relayTarget, relayEnabled);
        }

        // A GD point state is accepted from the host only. A member's request is accepted by the host only, from a
        // non-host sender that is admitted and within reach. Checked before the sender's sequence is consumed.
        private bool PointEventSenderAdmitted(ZoneNavEvent incoming, CSteamID sender, ZoneSnapshotContext context,
            GDPointEventTarget point)
        {
            bool fromHost = sender.m_SteamID == context.Session.HostSteamId;
            if (incoming.Subtype == SubGDPointState) return fromHost;
            if (incoming.Subtype != SubGDPointRequest) return true;
            return IsHost && !fromHost && context.Session.Role == ActorOperationSessionRole.Host && point != null &&
                GDPointRequestAdmitted(incoming, sender, point);
        }

        // Pure rule: the kind must be one a native action can produce, and the point must be within the write reach
        // of the requesting member (distance only; a GD point has no zone). The reach constant is pinned to SceneWriteReach.
        internal const float GDPointRequestReach = 96f * 64f;

        internal static bool AdmitsGDPointRequest(byte kind, bool enabled, float memberX, float memberY,
            float pointX, float pointY)
        {
            if (!ZoneNavEventCodec.IsGDPointRequestKind(kind, enabled)) return false;
            if (float.IsNaN(memberX) || float.IsNaN(memberY) || float.IsNaN(pointX) || float.IsNaN(pointY) ||
                float.IsInfinity(memberX) || float.IsInfinity(memberY) || float.IsInfinity(pointX) || float.IsInfinity(pointY))
                return false;
            float dx = pointX - memberX, dy = pointY - memberY;
            return dx * dx + dy * dy <= GDPointRequestReach * GDPointRequestReach;
        }

        private bool GDPointRequestAdmitted(ZoneNavEvent incoming, CSteamID sender, GDPointEventTarget point)
        {
            WorldGameObject member = OnlineCoopManager.Instance?.GetRemotePlayer(sender);
            if (member == null || member.transform == null) return false;
            Vector3 at = member.transform.position, pos = point.Point.pos;
            return AdmitsGDPointRequest(incoming.EventType, incoming.Enabled, at.x, at.y, pos.x, pos.y);
        }

        // Host only. Applies the member's change once through the same point path as a host event (sorting included),
        // returning true only when this call changed the point's state.
        private bool ApplyPointRequest(ZoneNavEvent incoming, GDPointEventTarget point, ZoneSnapshotContext context,
            CSteamID sender, Func<bool> isCurrent)
        {
            if (point == null || !IsHost || !isCurrent()) return false;
            bool changed = point.GameObject.activeSelf != incoming.Enabled;
            var applied = new ZoneNavEvent(SubGDPointState, incoming.Sequence, incoming.Id, incoming.Enabled, 0, 0, null);
            ApplyPointEvent(applied, point, context, sender, isCurrent);
            return changed && point.IsCurrent() && point.GameObject.activeSelf == incoming.Enabled;
        }

        private void RelayAcceptedPointRequest(GDPointEventTarget point, bool enabled)
        {
            try
            {
                if (!IsHost) return;
                SendGDPointStateEvent(point.Point.gd_tag, enabled,
                    () => point.IsCurrent() && point.GameObject.activeSelf == enabled);
            }
            catch (Exception ex) { WarnZoneSnapshot("Accepted point request relay stopped: " + ex.Message); }
        }

        private void ApplyZoneDiscovery(ZoneNavEvent incoming, ZoneEventTarget target, Func<bool> isCurrent)
        {
            if (!isCurrent()) return;
            var save = target.Save;
            if (!Ownership.CampaignSaveFieldBoundary.EnsureCoverage(save)) return;
            if (save.known_world_zones == null) save.known_world_zones = new System.Collections.Generic.List<string>();
            if (save.known_world_zones.Contains(incoming.Id))
            {
                // A client may be retrying after a lost host checkpoint. The
                // existing canonical snapshot is its discovery acknowledgement.
                if (IsHost)
                {
                    ForceNextSend = true;
                    CoopMod.Logger.LogInfo($"{LogPrefix} A player's discovered zone is already known here: " +
                        $"zone={incoming.Id}; the next refresh confirms it");
                }
                return;
            }
            save.known_world_zones.Add(incoming.Id);
            if (IsHost) ForceNextSend = true;
            if (!isCurrent()) return;
            Patches.MapGUIPatches.RefreshKnownZoneVisibility();
            if (isCurrent()) CoopMod.Logger.LogInfo($"{LogPrefix} Applied ZoneDiscovered: zone={incoming.Id}");
        }

        private void ApplyPointEvent(ZoneNavEvent incoming, GDPointEventTarget target, ZoneSnapshotContext context,
            CSteamID sender, Func<bool> isCurrent)
        {
            if (target == null) return;
            var point = target.Point;
            var gameObject = target.GameObject;
            bool PointCurrent() => target.IsCurrent();
            if (!isCurrent() || !PointCurrent()) return;
            if (incoming.Enabled)
            {
                if (!BeginPointSort(point, gameObject, context) || !isCurrent() || !PointCurrent()) return;
            }
            if (gameObject.activeSelf != incoming.Enabled)
            {
                // Retain pending sort intent before activation can throw after
                // changing activeSelf. The accepted sequence is never replayed.
                if (IsHost) ForceNextSend = true;
                gameObject.SetActive(incoming.Enabled);
            }
            if (!PointCurrent() || gameObject.activeSelf != incoming.Enabled || !isCurrent() || !PointCurrent() ||
                gameObject.activeSelf != incoming.Enabled) return;
            if (!incoming.Enabled) ForgetPendingPointSort(gameObject);
            // Native enabling forces sorting even when the point was already
            // active; disabling and unchanged full snapshots do not.
            if (incoming.Enabled && !CompletePointSort(gameObject, () =>
                ZoneNavMessageCodec.EnsureWireFieldCoverage(incoming.Subtype) &&
                ZoneNavEventCodec.EnsureWireFieldCoverage() && context.IsCurrent() &&
                context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) && PointCurrent() &&
                context.IsCurrent() && ZoneNavEventCodec.EnsureWireFieldCoverage() &&
                ZoneNavMessageCodec.EnsureWireFieldCoverage(incoming.Subtype))) return;
            if (!isCurrent() || !PointCurrent() || gameObject.activeSelf != incoming.Enabled) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied GDPointState: tag={incoming.Id}, enabled={incoming.Enabled}");
        }

        private void ApplyZoneEnabledEvent(ZoneNavEvent incoming, WorldZoneEventTarget target, Func<bool> isCurrent)
        {
            // The enclosing continuation checks this exact target both before
            // and after live authorization, including its fresh root write set.
            if (target == null || !isCurrent()) return;
            var zone = target.Zone;
            // A native zone has no single enabled flag: its cached children and
            // current root colliders can disagree. Even a same-state/empty-set
            // call refreshes membership on enable, or clears it on disable.
            // Execute that whole native operation once per admitted sequence;
            // never infer completion from the first collider or replay a failed
            // operation under its consumed sequence.
            // Collider state now belongs to the full snapshot. A received client
            // operation (including a partial native attempt) should promptly
            // publish the host's resulting scalar state for missed-event recovery.
            if (IsHost) ForceNextSend = true;
            isApplyingRemoteZoneState = true;
            try
            {
                if (incoming.Enabled) zone.EnableWorldZone();
                else zone.DisableWorldZone();
            }
            finally { isApplyingRemoteZoneState = false; }
            if (isCurrent())
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied ZoneEnabled: zone={incoming.Id}, enabled={incoming.Enabled}");
        }

        // Teleport locks are scene-scoped (decision 86). A remote lock is written onto this
        // machine's character only while that character is a participant of the sender's
        // scene. Native glue installs the probe; without it every remote lock is refused.
        internal static Func<ulong, bool> ScenePartyProbe;

        // Every teleport lock a runner sends, members included, is recorded here before the participant test, so a
        // player who joins the runner's scene later takes the runner's last lock (decision 86, lock on joining).
        internal static Action<ulong, bool, int> TeleportLockObserved;

        internal static bool IsScenePartyMember(CSteamID sender)
        {
            Func<ulong, bool> probe = ScenePartyProbe;
            if (probe == null) return false;
            try { return probe(sender.m_SteamID); }
            catch (Exception) { return false; }
        }

        private void ApplyTeleportEvent(ZoneNavEvent incoming, Item playerData, CSteamID sender, Func<bool> isCurrent)
        {
            if (!isCurrent()) return;
            TeleportLockObserved?.Invoke(sender.m_SteamID, incoming.Enabled, incoming.LockParam);
            if (!IsScenePartyMember(sender))
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Observed remote TeleportLock outside this player's scene; local lock unchanged.");
                return;
            }
            bool locked = playerData.GetParam("lock_tp", 0f) > 0.5f;
            if (!isCurrent()) return;
            int lockParam = (int)playerData.GetParam("lock_tp_param", 0f);
            if (!isCurrent()) return;
            isApplyingRemoteTeleportLock = true;
            try
            {
                if (locked != incoming.Enabled) playerData.SetParam("lock_tp", incoming.Enabled ? 1f : 0f);
                if (!isCurrent()) return;
                if (lockParam != incoming.LockParam) playerData.SetParam("lock_tp_param", (float)incoming.LockParam);
            }
            finally { isApplyingRemoteTeleportLock = false; }
            if (isCurrent()) CoopMod.Logger.LogInfo($"{LogPrefix} Applied TeleportLock: locked={incoming.Enabled}, param={incoming.LockParam}");
        }

        // Native glue for the lock on joining (decision 86): a player who joins a running scene takes the runner's last
        // lock. It writes the two parameters ApplyTeleportEvent writes, under the same guard.
        internal void ApplyRecordedSceneLock(ulong runner, bool locked, int lockParam)
        {
            // Decision 86: the runner's lock applies only to a participant of the runner's scene.
            if (!IsScenePartyMember(new CSteamID(runner))) return;
            Item playerData = MainGame.me?.player?.data;
            if (playerData == null) return;
            bool current = playerData.GetParam("lock_tp", 0f) > 0.5f;
            int currentParam = (int)playerData.GetParam("lock_tp_param", 0f);
            isApplyingRemoteTeleportLock = true;
            try
            {
                if (current != locked) playerData.SetParam("lock_tp", locked ? 1f : 0f);
                if (currentParam != lockParam) playerData.SetParam("lock_tp_param", (float)lockParam);
            }
            finally { isApplyingRemoteTeleportLock = false; }
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied the scene's TeleportLock on joining: locked={locked}, param={lockParam}");
        }

        private void ObserveGDZoneEvent(ZoneNavEvent incoming, Func<bool> isCurrent)
        {
            // This authenticated event has consumed its shared source sequence,
            // but it describes the remote player's transition, not ours. Native
            // local GDZone triggers own music, loops and environment presentation.
            // SmartAudioEngine's process-wide override list is keyed by music ID,
            // not player/zone ownership: even an exit from the SAME zone could
            // remove the local player's still-needed override. Never replay it,
            // look up a same-named zone, or infer local occupancy from this event.
            if (isCurrent()) CoopMod.Logger.LogInfo(
                $"{LogPrefix} Observed remote GDZone transition: zone={incoming.Id}, type={incoming.EventType}; local audio remains native-owned.");
        }
    }
}
