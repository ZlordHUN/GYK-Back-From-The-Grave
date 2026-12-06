using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private bool dispatchingZoneNavSnapshot, dispatchingZoneNavEvent;
        private bool receivingZoneNavSnapshot, receivingZoneNavEvent;
        private bool authorizingZoneNavMessage;
        private bool dispatchingZoneNavBaseline, drainingZoneNavEventOutbox;
        private readonly ZoneNavEventOutbox zoneNavEventOutbox = new ZoneNavEventOutbox();
        private readonly Dictionary<ulong, ZoneNavOutboxPeer> zoneNavOutboxPeers = new Dictionary<ulong, ZoneNavOutboxPeer>(3);
        private object zoneNavOutboxCycle = new object(), zoneNavOutboxApplication;
        private ActorOperationSessionBinding zoneNavOutboxSession;
        private ReliableTransport zoneNavOutboxReliable;
        private bool zoneNavOutboxAdmissionFaulted, zoneNavOutboxAdmissionFaultReported;
        private const float ZoneNavOutboxRetrySeconds = 0.25f;
        private const int ZoneNavOutboxAttemptsPerTick = 8, ZoneNavOutboxAttemptsPerPeer = 4;
        private float nextZoneNavOutboxRetryAt;
        private int zoneNavOutboxBudgetFrame = -1, zoneNavOutboxAttempts;
        private readonly Dictionary<ulong, int> zoneNavOutboxPeerAttempts = new Dictionary<ulong, int>(3);
        private ulong lastZoneNavOutboxPeer;

        private sealed class ZoneNavOutboxPeer
        {
            internal CSteamID Peer;
            internal object Application, ReliableLifetime;
            internal ActorOperationSessionBinding Session;
            internal ReliableTransport Reliable;
            internal bool FaultReported;
        }

        public void ClearZoneNavEventOutbox()
        {
            zoneNavEventOutbox.Clear();
            zoneNavOutboxPeers.Clear();
            zoneNavOutboxCycle = new object();
            zoneNavOutboxApplication = null;
            zoneNavOutboxSession = null;
            zoneNavOutboxReliable = null;
            zoneNavOutboxAdmissionFaulted = false;
            zoneNavOutboxAdmissionFaultReported = false;
            nextZoneNavOutboxRetryAt = 0f;
            zoneNavOutboxBudgetFrame = -1;
            zoneNavOutboxAttempts = 0;
            zoneNavOutboxPeerAttempts.Clear();
            lastZoneNavOutboxPeer = 0;
        }

        public void RemoveZoneNavEventOutboxPeer(CSteamID peer)
        {
            zoneNavEventOutbox.RemovePeer(peer.m_SteamID);
            zoneNavOutboxPeers.Remove(peer.m_SteamID);
            zoneNavOutboxPeerAttempts.Remove(peer.m_SteamID);
        }

        // A missing native identity/readiness is a pause, not permission to drop
        // historical work. A positively observed different application/session
        // or transport incarnation discards only the obsolete broker scope.
        private bool ObserveZoneNavOutboxApplication(ActorOperationSessionBinding session, ReliableTransport reliable)
        {
            object application = ZoneNavSync.OutboundPublicationLifetimeToken;
            if (application == null || session == null || reliable == null || !ReferenceEquals(Instance, this) ||
                !ReferenceEquals(Reliable, reliable) || !IsStateReceiverSessionBound(session)) return false;
            if (zoneNavOutboxApplication != null && (!ReferenceEquals(zoneNavOutboxApplication, application) ||
                !ReferenceEquals(zoneNavOutboxSession, session) || !ReferenceEquals(zoneNavOutboxReliable, reliable)))
                ClearZoneNavEventOutbox();
            zoneNavOutboxApplication = application;
            zoneNavOutboxSession = session;
            zoneNavOutboxReliable = reliable;
            return true;
        }

        private bool IsZoneNavOutboxScopeCurrent(object cycle, object application,
            ActorOperationSessionBinding session, ReliableTransport reliable) =>
            ReferenceEquals(zoneNavOutboxCycle, cycle) && application != null &&
            ReferenceEquals(zoneNavOutboxApplication, application) &&
            ReferenceEquals(ZoneNavSync.OutboundPublicationLifetimeToken, application) &&
            ReferenceEquals(zoneNavOutboxSession, session) && ReferenceEquals(zoneNavOutboxReliable, reliable) &&
            ReferenceEquals(Instance, this) && ReferenceEquals(Reliable, reliable) && IsStateReceiverSessionBound(session);

        private bool IsZoneNavOutboxPeerCurrent(ZoneNavOutboxPeer peer) => peer != null &&
            ReferenceEquals(peer.Application, zoneNavOutboxApplication) && ReferenceEquals(peer.Session, zoneNavOutboxSession) &&
            ReferenceEquals(peer.Reliable, Reliable) && IsStateReceiverSessionBound(peer.Session) &&
            peer.Reliable.IsZoneNavQueueLifetimeCurrent(peer.Peer, peer.ReliableLifetime);

        private bool HasZoneNavOutboxBarrier(ulong? peer = null) => zoneNavOutboxAdmissionFaulted ||
            (peer.HasValue ? zoneNavEventOutbox.HasPending(peer.Value) : zoneNavEventOutbox.HasAny);

        /// <summary>
        /// Queue one frozen session-enveloped v3 full snapshot for the admitted host
        /// roster. The required caller guard is passive native/capture proof;
        /// all live Steam queries finish before it runs. This proves queue
        /// ownership only, not delivery or applied state.
        /// </summary>
        public bool BroadcastZoneNavSnapshot(byte[] payload, Func<bool> isStillCurrent)
        {
            if (dispatchingZoneNavSnapshot || dispatchingZoneNavEvent || isStillCurrent == null || payload == null ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(0) ||
                payload.Length < ZoneNavMessageCodec.MinimumPayloadBytes ||
                payload.Length > ZoneNavMessageCodec.MaxPayloadBytes) return false;
            dispatchingZoneNavSnapshot = true;
            try
            {
                // Freeze and validate before any callback-capable live query.
                // The actual bounded compressed frame, not a re-encoding, is sent.
                byte[] frozen = (byte[])payload.Clone();
                if (!ZoneNavMessageCodec.TryDecode(frozen, out var message) || message.Subtype != 0 ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(0)) return false;
                var receiver = ZoneNavSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                var reliable = Reliable;
                if (!TryGetStateReceiverSession(out var session) ||
                    !ZoneNavMessageMatchesSession(message, session) || message.ActorSteamId != session.LocalActorSteamId ||
                    !ObserveZoneNavOutboxApplication(session, reliable) || HasZoneNavOutboxBarrier() ||
                    !IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) ||
                    !TryReadZoneNavSnapshotRoster(session, lobby, null, out var recipients) ||
                    !IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) ||
                    !HasZoneNavSnapshotCompatibility(lobby, recipients)) return false;
                object cycle = zoneNavOutboxCycle, application = zoneNavOutboxApplication;
                byte[] frame;
                using (var writer = new MsgWriter(Op.ZoneNavSync, frozen.Length + 5))
                {
                    writer.WriteBytes(frozen); frame = writer.ToArray();
                }
                bool queued = reliable.TryQueueGuardedBatch(recipients, frame, 0, () =>
                    TryReadZoneNavSnapshotRoster(session, lobby, null, out var current) &&
                    SameZoneNavSnapshotRoster(recipients, current) &&
                    IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(0) && isStillCurrent() &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                    IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) &&
                    HasZoneNavSnapshotCompatibility(lobby, recipients) &&
                    IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable) && !HasZoneNavOutboxBarrier() &&
                    ZoneNavMessageCodec.EnsureWireFieldCoverage(0));
                return queued && ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
                    IsZoneNavSnapshotContextCurrent(session, online, lobby, reliable, receiver, subscription) &&
                    HasZoneNavSnapshotCompatibility(lobby, recipients) && ZoneNavMessageCodec.EnsureWireFieldCoverage(0);
            }
            catch (Exception) { return false; }
            finally { dispatchingZoneNavSnapshot = false; }
        }

        private bool IsZoneNavSnapshotContextCurrent(ActorOperationSessionBinding session, OnlineCoopManager online,
            SteamLobbyManager lobby, ReliableTransport reliable, ZoneNavSync receiver, object subscription) =>
            ZoneNavMessageCodec.EnsureWireFieldCoverage(0) &&
            session != null && session.Role == ActorOperationSessionRole.Host &&
            session.LocalActorSteamId == session.HostSteamId && reliable != null && ReferenceEquals(Reliable, reliable) &&
            IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription);

        private bool IsZoneNavMessageContextCurrent(ActorOperationSessionBinding session, OnlineCoopManager online,
            SteamLobbyManager lobby, ZoneNavSync receiver, object subscription) =>
            session != null && SteamManager.Initialized && MainGame.game_started && ReferenceEquals(Instance, this) &&
            online != null && ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
            online.IsHost == (session.Role == ActorOperationSessionRole.Host) &&
            lobby != null && ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
            receiver != null && ReferenceEquals(ZoneNavSync.Instance, receiver) && receiver.IsStateReceiverReady &&
            subscription != null && ReferenceEquals(receiver.SnapshotSubscriptionToken, subscription) &&
            IsStateReceiverSessionBound(session);

        private bool TryReadZoneNavSnapshotRoster(ActorOperationSessionBinding session, SteamLobbyManager lobby,
            CSteamID? onlyAdmitPeer, out List<CSteamID> recipients)
        {
            recipients = null;
            if (session == null ||
                lobby == null || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !IsCurrentWorldEntrySession(session)) return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > 4) return false;
            var seen = new HashSet<ulong>();
            var peers = new List<CSteamID>(count - 1);
            var lobbyId = new CSteamID(session.LobbyId);
            for (int index = 0; index < count; index++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, index);
                if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                if (peer.m_SteamID == session.LocalActorSteamId) continue;
                if ((!onlyAdmitPeer.HasValue || peer == onlyAdmitPeer.Value) &&
                    !lobby.IsPeerCompatibilityValidated(peer)) return false;
                peers.Add(peer);
            }
            if (!seen.Contains(session.HostSteamId) || !seen.Contains(session.LocalActorSteamId) ||
                lobby.GetLobbyMemberCount() != count) return false;
            // Compatibility callbacks may replace an already-read member.
            // Observe the complete set once more; this is bounded admission,
            // not an atomic lock on Steam's external membership state.
            var confirmed = new HashSet<ulong>();
            for (int index = 0; index < count; index++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, index);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) || !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != seen.Count || lobby.GetLobbyMemberCount() != count ||
                !IsCurrentWorldEntrySession(session) || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId) return false;
            peers.Sort((left, right) => left.m_SteamID.CompareTo(right.m_SteamID));
            recipients = peers;
            return true;
        }

        private static bool SameZoneNavSnapshotRoster(IList<CSteamID> expected, IList<CSteamID> actual)
        {
            if (expected == null || actual == null || expected.Count != actual.Count) return false;
            for (int index = 0; index < expected.Count; index++) if (expected[index] != actual[index]) return false;
            return true;
        }

        private static bool HasZoneNavSnapshotCompatibility(SteamLobbyManager lobby, IList<CSteamID> recipients)
        {
            if (lobby == null || recipients == null) return false;
            foreach (CSteamID peer in recipients) if (!lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
            return true;
        }

        /// <summary>
        /// Seal a completed event into bounded per-peer FIFO ownership. The
        /// current-result proof runs once after live admission and before the
        /// callback-free append section. This never flushes reliable queues.
        /// Drain later, after producer recording guards have been released.
        /// Historical leases intentionally do not require current result bits.
        /// </summary>
        public bool BroadcastZoneNavSync(byte[] payload, Func<bool> isStillCurrent,
            Func<bool> historicalLease, object applicationToken)
        {
            if (dispatchingZoneNavEvent || isStillCurrent == null || historicalLease == null || applicationToken == null ||
                payload == null || payload.Length < ZoneNavMessageCodec.MinimumPayloadBytes ||
                payload.Length > ZoneNavMessageCodec.MaxPayloadBytes ||
                payload.Length < ZoneNavMessageCodec.HeaderBytes + 2 ||
                payload[ZoneNavMessageCodec.HeaderBytes + 1] == 0 ||
                !ZoneNavMessageCodec.EnsureWireFieldCoverage(payload[ZoneNavMessageCodec.HeaderBytes + 1])) return false;
            dispatchingZoneNavEvent = true;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                if (!ZoneNavMessageCodec.TryDecode(frozen, out var message) || message.Subtype == 0) return false;
                var receiver = ZoneNavSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                var reliable = Reliable;
                if (reliable == null || !TryGetStateReceiverSession(out var session) ||
                    !ZoneNavMessageMatchesSession(message, session) || message.ActorSteamId != session.LocalActorSteamId ||
                    !ObserveZoneNavOutboxApplication(session, reliable) ||
                    !ReferenceEquals(applicationToken, zoneNavOutboxApplication) ||
                    !IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription) ||
                    !TryReadNativeZoneNavEventPeers(session, lobby, out var recipients)) return false;
                object cycle = zoneNavOutboxCycle;
                var prepared = new ZoneNavOutboxPeer[recipients.Count];
                for (int i = 0; i < recipients.Count; i++)
                {
                    CSteamID peer = recipients[i];
                    object reliableLifetime = reliable.CaptureZoneNavQueueLifetime(peer);
                    if (reliableLifetime == null) return false;
                    if (!zoneNavOutboxPeers.TryGetValue(peer.m_SteamID, out var captured) ||
                        !ReferenceEquals(captured.Application, applicationToken) || !ReferenceEquals(captured.Session, session) ||
                        !ReferenceEquals(captured.Reliable, reliable) || !ReferenceEquals(captured.ReliableLifetime, reliableLifetime))
                        captured = new ZoneNavOutboxPeer { Peer = peer, Application = applicationToken, Session = session,
                            Reliable = reliable, ReliableLifetime = reliableLifetime };
                    prepared[i] = captured;
                }
                byte[] frame;
                using (var writer = new MsgWriter(Op.ZoneNavSync, frozen.Length + 5))
                { writer.WriteBytes(frozen); frame = writer.ToArray(); }
                if (!TryReadNativeZoneNavEventPeers(session, lobby, out var confirmed) ||
                    !SameZoneNavSnapshotRoster(recipients, confirmed) ||
                    !IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription) ||
                    !IsZoneNavOutboxScopeCurrent(cycle, applicationToken, session, reliable) ||
                    !HasZoneNavSnapshotCompatibility(lobby, recipients) ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) || !isStillCurrent() ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) ||
                    !IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription) ||
                    !IsZoneNavOutboxScopeCurrent(cycle, applicationToken, session, reliable) ||
                    !HasZoneNavSnapshotCompatibility(lobby, recipients) ||
                    !ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype)) return false;
                foreach (var peer in prepared) if (!IsZoneNavOutboxPeerCurrent(peer)) return false;

                // No native/Steam query, lease, queue preparation, logger or
                // sender callback may occur after the result proof above.
                bool owned = !zoneNavOutboxAdmissionFaulted;
                foreach (var peer in prepared)
                {
                    zoneNavOutboxPeers[peer.Peer.m_SteamID] = peer;
                    var result = zoneNavEventOutbox.Append(peer.Peer.m_SteamID, peer, message.Sequence, frame, historicalLease);
                    if (result != ZoneNavOutboxAppendResult.Owned) owned = false;
                    // Unexpected inability to represent an admitted peer cannot
                    // silently let a later full snapshot overtake its lost event.
                    if (result == ZoneNavOutboxAppendResult.Rejected) zoneNavOutboxAdmissionFaulted = true;
                }
                return owned;
            }
            catch (Exception) { return false; }
            finally { dispatchingZoneNavEvent = false; }
        }

        public void RetryZoneNavEventOutbox(bool force = false)
        {
            if (drainingZoneNavEventOutbox || dispatchingZoneNavEvent || dispatchingZoneNavSnapshot ||
                dispatchingZoneNavBaseline || !HasZoneNavOutboxBarrier()) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            int frame = UnityEngine.Time.frameCount;
            if ((!force && now < nextZoneNavOutboxRetryAt) ||
                (zoneNavOutboxBudgetFrame == frame && zoneNavOutboxAttempts >= ZoneNavOutboxAttemptsPerTick)) return;
            nextZoneNavOutboxRetryAt = now + ZoneNavOutboxRetrySeconds;
            if (zoneNavOutboxBudgetFrame != frame)
            {
                zoneNavOutboxBudgetFrame = frame;
                zoneNavOutboxAttempts = 0;
                zoneNavOutboxPeerAttempts.Clear();
            }
            drainingZoneNavEventOutbox = true;
            try
            {
                var reliable = Reliable;
                if (reliable == null || !TryGetStateReceiverSession(out var session) ||
                    !ObserveZoneNavOutboxApplication(session, reliable)) return;
                object cycle = zoneNavOutboxCycle, application = zoneNavOutboxApplication;
                ReportZoneNavOutboxFaults();
                if (!IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable) ||
                    !zoneNavEventOutbox.HasAny || !IsZoneNavOutboxReady(session)) return;
                ulong[] peers = zoneNavEventOutbox.GetPeers();
                var blocked = new bool[peers.Length];
                int start = 0;
                while (start < peers.Length && peers[start] <= lastZoneNavOutboxPeer) start++;
                if (start == peers.Length) start = 0;
                bool progressed;
                do
                {
                    progressed = false;
                    for (int offset = 0; offset < peers.Length && zoneNavOutboxAttempts < ZoneNavOutboxAttemptsPerTick; offset++)
                    {
                        int index = (start + offset) % peers.Length;
                        ulong peerId = peers[index];
                        if (blocked[index]) continue;
                        zoneNavOutboxPeerAttempts.TryGetValue(peerId, out int peerAttempts);
                        if (peerAttempts >= ZoneNavOutboxAttemptsPerPeer) { blocked[index] = true; continue; }
                        if (!IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable) || !IsZoneNavOutboxReady(session)) return;
                        if (!zoneNavOutboxPeers.TryGetValue(peerId, out var peer)) { blocked[index] = true; continue; }
                        // Refresh only the transport-incarnation proof. A newly
                        // observed nonce/peer lifetime retires the obsolete
                        // backlog, never rebinds its frames to the new peer.
                        object currentLifetime = reliable.CaptureZoneNavQueueLifetime(peer.Peer);
                        if (!IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable)) return;
                        if (currentLifetime == null)
                        {
                            // Unavailable admission with a still-current token
                            // is temporary. A recognized invalid old lifetime
                            // must remain a visible ordering fault, not silently
                            // retire or rebind work to an unproven connection.
                            if (!reliable.IsZoneNavQueueLifetimeCurrent(peer.Peer, peer.ReliableLifetime) &&
                                zoneNavOutboxPeers.TryGetValue(peerId, out var retained) && ReferenceEquals(retained, peer) &&
                                zoneNavEventOutbox.TryPeek(peerId, out var invalid) && ReferenceEquals(invalid.Lifetime, peer))
                                zoneNavEventOutbox.Fault(invalid);
                            blocked[index] = true;
                            continue;
                        }
                        if (!ReferenceEquals(currentLifetime, peer.ReliableLifetime))
                        {
                            if (zoneNavEventOutbox.RemovePeer(peerId, peer) &&
                                zoneNavOutboxPeers.TryGetValue(peerId, out var currentPeer) && ReferenceEquals(currentPeer, peer))
                                zoneNavOutboxPeers.Remove(peerId);
                            blocked[index] = true;
                            continue;
                        }
                        if (!zoneNavEventOutbox.TryPeek(peerId, out var entry)) { blocked[index] = true; continue; }
                        zoneNavOutboxAttempts++;
                        zoneNavOutboxPeerAttempts[peerId] = peerAttempts + 1;
                        lastZoneNavOutboxPeer = peerId;
                        bool accepted = TryDrainZoneNavEvent(entry, peer, cycle, application, session, reliable);
                        if (!accepted) { blocked[index] = true; continue; }
                        progressed = true;
                    }
                } while (progressed && zoneNavOutboxAttempts < ZoneNavOutboxAttemptsPerTick);
            }
            catch (Exception) { }
            finally
            {
                try { ReportZoneNavOutboxFaults(); } catch (Exception) { }
                drainingZoneNavEventOutbox = false;
            }
        }

        // Deferred until producer recording guards are clear: logging itself
        // can call user hooks, so it never belongs in callback-free admission.
        private void ReportZoneNavOutboxFaults()
        {
            if (zoneNavOutboxAdmissionFaulted && !zoneNavOutboxAdmissionFaultReported)
            {
                zoneNavOutboxAdmissionFaultReported = true;
                const string message = "Navigation event recovery could not retain an admitted peer; further navigation snapshots are blocked until the world/session changes.";
                SetLastNetworkError(message);
                CoopMod.Logger.LogWarning("[ZoneNav] " + message);
            }
            foreach (ulong peerId in zoneNavEventOutbox.GetPeers())
            {
                if (!zoneNavEventOutbox.IsFaulted(peerId) || !zoneNavOutboxPeers.TryGetValue(peerId, out var peer) || peer.FaultReported) continue;
                peer.FaultReported = true;
                string message = "Navigation event recovery for peer " + peerId + " stopped because the bounded queue or its native target proof became invalid; navigation snapshots to that peer remain blocked until its connection or world/session changes.";
                SetLastNetworkError(message);
                CoopMod.Logger.LogWarning("[ZoneNav] " + message);
            }
        }

        private bool IsZoneNavOutboxReady(ActorOperationSessionBinding session)
        {
            var receiver = ZoneNavSync.Instance;
            return !ZoneNavSync.GlobalRemoteApplyActive && IsZoneNavMessageContextCurrent(session,
                OnlineCoopManager.Instance, SteamLobbyManager.Instance, receiver, receiver?.SnapshotSubscriptionToken);
        }

        private bool TryDrainZoneNavEvent(ZoneNavEventOutbox.Entry entry, ZoneNavOutboxPeer peer,
            object cycle, object application, ActorOperationSessionBinding session, ReliableTransport reliable)
        {
            var receiver = ZoneNavSync.Instance;
            object subscription = receiver?.SnapshotSubscriptionToken;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            bool Ready() => !ZoneNavSync.GlobalRemoteApplyActive &&
                IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription);
            // Every retained entry is a previously admitted event envelope.
            // Schema refusal pauses reliable ownership without faulting or
            // discarding the current FIFO head; stale lifetime cleanup remains
            // independent in RetryZoneNavEventOutbox.
            bool SchemaCurrent() => ZoneNavMessageCodec.EnsureWireFieldCoverage(1);
            bool Current() => zoneNavEventOutbox.IsHead(entry) && ReferenceEquals(entry.Lifetime, peer) &&
                IsZoneNavOutboxScopeCurrent(cycle, application, session, reliable) && IsZoneNavOutboxPeerCurrent(peer);
            bool Historical()
            {
                if (!Current() || !Ready()) return false;
                bool valid;
                try { valid = entry.HistoricalLease(); }
                catch (Exception) { valid = false; }
                if (!Current() || !Ready()) return false;
                if (!valid) zoneNavEventOutbox.Fault(entry);
                return valid;
            }
            try
            {
                if (!Current() || !Ready() || !SchemaCurrent() || !Historical() ||
                    !Current() || !Ready() || !SchemaCurrent()) return false;
                byte[] frame = entry.CopyFrame();
                bool queued = reliable.TryQueueGuardedBatch(new[] { peer.Peer }, frame, 0, () =>
                    IsCurrentLobbyMember(peer.Peer) && lobby.IsPeerCompatibilityValidated(peer.Peer) &&
                    IsCurrentWorldEntrySession(session) && Current() && Ready() &&
                    Historical() && Current() && Ready() && lobby.HasCachedPeerCompatibility(peer.Peer.m_SteamID) &&
                    SchemaCurrent());
                // Reliable ownership is irreversible. Remove only this exact
                // head; callbacks cannot retire a replacement stream/head.
                return queued && Current() && zoneNavEventOutbox.Retire(entry);
            }
            catch (Exception) { return false; }
        }

        private bool TryReadNativeZoneNavEventPeers(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, out List<CSteamID> recipients)
        {
            recipients = null;
            if (session == null || lobby == null || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !IsCurrentWorldEntrySession(session)) return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < 1 || count > 4) return false;
            var seen = new HashSet<ulong>();
            var peers = new List<CSteamID>(count - 1);
            var lobbyId = new CSteamID(session.LobbyId);
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                if (peer.m_SteamID != session.LocalActorSteamId && lobby.IsPeerCompatibilityValidated(peer)) peers.Add(peer);
            }
            if (!seen.Contains(session.HostSteamId) || !seen.Contains(session.LocalActorSteamId) ||
                lobby.GetLobbyMemberCount() != count || !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId) return false;
            // A later compatibility query can remove an earlier member. Close
            // selection with a complete membership pass after those callbacks.
            var confirmed = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) || !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != seen.Count || lobby.GetLobbyMemberCount() != count ||
                !IsCurrentWorldEntrySession(session) || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId) return false;
            peers.Sort((left, right) => left.m_SteamID.CompareTo(right.m_SteamID));
            recipients = peers;
            return true;
        }

        private static bool ZoneNavMessageMatchesSession(ZoneNavMessage message, ActorOperationSessionBinding session) =>
            message != null && session != null && message.LobbyId == session.LobbyId &&
            message.HostSteamId == session.HostSteamId && message.Epoch == session.Epoch;

        internal bool IsZoneNavMessageCurrent(CSteamID sender, ZoneNavMessage message)
        {
            try
            {
                var receiver = ZoneNavSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                return TryGetStateReceiverSession(out var session) &&
                    IsZoneNavMessageCurrent(sender, message, session, online, lobby, receiver, subscription);
            }
            catch (Exception) { return false; }
        }

        private bool IsZoneNavMessageCurrent(CSteamID sender, ZoneNavMessage message, ActorOperationSessionBinding session,
            OnlineCoopManager online, SteamLobbyManager lobby, ZoneNavSync receiver, object subscription) =>
            message != null && ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype) &&
            ZoneNavMessageMatchesSession(message, session) && message.ActorSteamId == sender.m_SteamID &&
            (message.Subtype != 0 || (session.Role == ActorOperationSessionRole.Client && sender.m_SteamID == session.HostSteamId)) &&
            IsCurrentZoneNavMessageSender(sender, session, online, lobby, receiver, subscription) &&
            ZoneNavMessageCodec.EnsureWireFieldCoverage(message.Subtype);

        private bool IsCurrentZoneNavMessageSender(CSteamID sender, ActorOperationSessionBinding session,
            OnlineCoopManager online, SteamLobbyManager lobby, ZoneNavSync receiver, object subscription) =>
            sender != CSteamID.Nil && session != null && sender.m_SteamID != session.LocalActorSteamId &&
            IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription) &&
            TryReadZoneNavSnapshotRoster(session, lobby, sender, out var peers) && peers.Contains(sender) &&
            IsZoneNavMessageContextCurrent(session, online, lobby, receiver, subscription) && lobby.HasCachedPeerCompatibility(sender.m_SteamID);

        private void HandleZoneNavSyncMessage(CSteamID sender, ref MsgReader reader)
        {
            if (authorizingZoneNavMessage || (receivingZoneNavSnapshot && receivingZoneNavEvent) ||
                reader.Op != Op.ZoneNavSync || reader.Remaining < sizeof(int)) return;
            int length = reader.ReadInt32();
            if (length < ZoneNavMessageCodec.MinimumPayloadBytes || length > ZoneNavMessageCodec.MaxPayloadBytes || length != reader.Remaining) return;
            bool entered = false, snapshot = false;
            string dropReason = null;
            try
            {
                // Native authority queries may reenter packet dispatch. Never
                // recurse until this physical sender has been fully checked.
                authorizingZoneNavMessage = true;
                var receiver = ZoneNavSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                if (!TryGetStateReceiverSession(out var session)) { dropReason = "no current session"; return; }
                if (!IsCurrentZoneNavMessageSender(sender, session, online, lobby, receiver, subscription))
                {
                    dropReason = "the sender is not a current, compatible session member";
                    return;
                }
                byte[] envelope = reader.ReadRawBytes(length);
                if (!ZoneNavMessageCodec.TryDecode(envelope, out var message)) { dropReason = "malformed message"; return; }
                if (!IsZoneNavMessageCurrent(sender, message, session, online, lobby, receiver, subscription))
                {
                    dropReason = $"the message is not for this session (type={message.Subtype}, lobby {message.LobbyId}/{session.LobbyId}, " +
                        $"host {message.HostSteamId}/{session.HostSteamId}, epoch {message.Epoch}/{session.Epoch}, " +
                        $"actor {message.ActorSteamId}/{sender.m_SteamID})";
                    return;
                }
                snapshot = message.Subtype == 0;
                if (snapshot ? receivingZoneNavSnapshot : receivingZoneNavEvent) { dropReason = "a message of this kind was still being applied"; return; }
                if (snapshot) receivingZoneNavSnapshot = true; else receivingZoneNavEvent = true;
                entered = true;
                authorizingZoneNavMessage = false;
                var handlers = OnZoneNavSyncReceived;
                if (handlers == null) return;
                foreach (Action<CSteamID, byte[]> handler in handlers.GetInvocationList())
                {
                    authorizingZoneNavMessage = true;
                    if (!IsZoneNavMessageCurrent(sender, message, session, online, lobby, receiver, subscription)) return;
                    authorizingZoneNavMessage = false;
                    handler(sender, (byte[])envelope.Clone());
                }
            }
            catch (Exception ex) { dropReason = "receive failed: " + ex.Message; }
            finally
            {
                authorizingZoneNavMessage = false;
                if (entered) { if (snapshot) receivingZoneNavSnapshot = false; else receivingZoneNavEvent = false; }
                // Early returns leave through here; log only after the guards clear.
                if (dropReason != null) NoteZoneNavMessageDropped(sender, dropReason);
            }
        }

        // Host diagnostics only, logged after the receive guards are clear.
        private float nextZoneNavDropLogAt;

        private void NoteZoneNavMessageDropped(CSteamID sender, string reason)
        {
            try
            {
                if (OnlineCoopManager.Instance?.IsHost != true) return;
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now < nextZoneNavDropLogAt) return;
                nextZoneNavDropLogAt = now + 30f;
                CoopMod.Logger.LogWarning($"[ZoneNav] Ignored a navigation message from {sender.m_SteamID}: {reason}.");
            }
            catch (Exception) { }
        }
    }
}
