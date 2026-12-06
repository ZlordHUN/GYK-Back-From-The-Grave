using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private bool dispatchingCraftSnapshot, dispatchingCraftEvent;
        private bool receivingCraftSnapshot, receivingCraftEvent, authorizingCraftMessage;

        // Phase A (A13e): the frame budget of the craft settlement subtypes (6 to 9). Owned by this manager, cleared
        // when the session binding changes and told of a departed sender by CraftSync.OnPeerLeftLobby.
        private readonly CraftSettlementFrameBudget craftSettlementBudget = new CraftSettlementFrameBudget();
        private ActorOperationSessionBinding craftSettlementBudgetSession;

        internal void ForgetCraftSettlementSender(ulong senderSteamId) => craftSettlementBudget.Forget(senderSteamId);

        // A settlement frame is charged to its sender's budget for its subtype after the session and sender checks
        // and before any decode; the subtype is the second byte of the body that follows the envelope header. Every
        // other craft frame costs nothing here.
        private bool TryChargeCraftSettlementFrame(CSteamID sender, ActorOperationSessionBinding session, byte[] envelope)
        {
            if (envelope == null || envelope.Length <= CraftMessageCodec.HeaderBytes + 1) return true;
            byte subtype = envelope[CraftMessageCodec.HeaderBytes + 1];
            if (!CraftSettlementLanePolicy.IsSettlementSubtype(subtype)) return true;
            if (!ReferenceEquals(craftSettlementBudgetSession, session))
            {
                craftSettlementBudget.Clear();
                craftSettlementBudgetSession = session;
            }
            return craftSettlementBudget.TryCharge(sender.m_SteamID, subtype,
                (long)(UnityEngine.Time.realtimeSinceStartup * 1000f));
        }

        // Capture the already-installed application owner before native state
        // is frozen. Unlike live admission, this performs no Steam queries.
        internal bool TryGetBoundCraftSnapshotSession(out ActorOperationSessionBinding binding)
        {
            binding = null;
            var expected = worldEntrySession;
            if (!ReferenceEquals(Instance, this) || !IsStateReceiverSessionBound(expected) ||
                !ReferenceEquals(worldEntrySession, expected)) return false;
            binding = expected;
            return true;
        }

        /// <summary>
        /// Admit one session-enveloped sparse v4 snapshot to every current remote peer.
        /// The required native proof runs once, after live Steam preparation.
        /// This is queue ownership, not delivery or a world-baseline receipt.
        /// </summary>
        public bool TryBroadcastCraftSnapshot(byte[] payload, Func<bool> isStillCurrent) =>
            TryQueueCraftMessage(payload, isStillCurrent, true, true);

        /// <summary>Admit one client's strict sparse v4 snapshot only to its current host.</summary>
        public bool TrySendCraftSnapshotToHost(byte[] payload, Func<bool> isStillCurrent) =>
            TryQueueCraftMessage(payload, isStillCurrent, false, true);

        // Events reserve their sequence in the adapter before admission. A
        // separate gate lets them overtake an older in-flight snapshot proof.
        // Rejected events gain no durable outbox or delivery receipt here.
        public bool SendCraftSyncToHost(byte[] payload, Func<bool> isStillCurrent) =>
            TryQueueCraftMessage(payload, isStillCurrent, false, false);

        public bool BroadcastCraftSync(byte[] payload, Func<bool> isStillCurrent) =>
            TryQueueCraftMessage(payload, isStillCurrent, true, false);

        private bool TryQueueCraftMessage(byte[] payload, Func<bool> isStillCurrent, bool host, bool snapshot)
        {
            if ((snapshot ? dispatchingCraftSnapshot : dispatchingCraftEvent) || isStillCurrent == null || payload == null ||
                payload.Length < CraftMessageCodec.MinimumPayloadBytes || payload.Length > CraftMessageCodec.MaxLivePayloadBytes) return false;
            if (snapshot) dispatchingCraftSnapshot = true; else dispatchingCraftEvent = true;
            try
            {
                // Own and validate bytes before any callback-capable native query.
                byte[] frozen = (byte[])payload.Clone();
                if (!CraftMessageCodec.TryDecode(frozen, out var message) ||
                    (message.Subtype == 0) != snapshot || !IsCraftSendDirection(message.Subtype, host) ||
                    !CraftMessageRecordsCovered(message.Subtype)) return false;
                var receiver = CraftSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                var reliable = Reliable;
                if (!TryGetStateReceiverSession(out var session) ||
                    !CraftMessageMatchesSession(message, session) || message.ActorSteamId != session.LocalActorSteamId ||
                    !IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) ||
                    !TryReadCraftSnapshotRoster(session, lobby, host, out var roster, out var recipients) ||
                    !IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) ||
                    !HasCraftSnapshotCompatibility(lobby, recipients)) return false;

                byte[] frame;
                using (var writer = new MsgWriter(Op.CraftSync, frozen.Length + 5))
                { writer.WriteBytes(frozen); frame = writer.ToArray(); }
                if (!snapshot)
                {
                    // Ordinary reliable routing deliberately remains available
                    // during guarded snapshot preparation. RNET invalidates that
                    // older preparation when this event queues; a nested guarded
                    // batch would instead reject and lose the event itself.
                    // Each destination is frozen, not rediscovered by a generic
                    // broadcast. Routing can invoke callbacks and partially admit
                    // a host decision; it has no transactional event outbox.
                    bool allAccepted = true;
                    foreach (CSteamID peer in recipients)
                    {
                        if (!TryReadCraftSnapshotRoster(session, lobby, host, out var currentRoster, out var currentRecipients) ||
                            !SameCraftSnapshotPeers(roster, currentRoster) || !SameCraftSnapshotPeers(recipients, currentRecipients) ||
                            !IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) ||
                            !HasCraftSnapshotCompatibility(lobby, recipients) || !CraftMessageRecordsCovered(message.Subtype) || !isStillCurrent() ||
                            !CraftMessageRecordsCovered(message.Subtype) ||
                            !IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription)) return false;
                        bool sent = SendBinary(peer, frame, EP2PSend.k_EP2PSendReliable);
                        if (!IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) ||
                            !HasCraftSnapshotCompatibility(lobby, recipients) || !isStillCurrent() ||
                            !CraftMessageRecordsCovered(message.Subtype)) return false;
                        if (!sent) allAccepted = false;
                    }
                    return allAccepted && isStillCurrent() && CraftMessageRecordsCovered(message.Subtype) &&
                        IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription);
                }
                // Same session, recipients and coverage: what must still hold
                // when the queued copy is really sent on a later tick.
                Func<bool> sessionCurrent = () =>
                    TryReadCraftSnapshotRoster(session, lobby, host, out var currentRoster, out var currentRecipients) &&
                    SameCraftSnapshotPeers(roster, currentRoster) && SameCraftSnapshotPeers(recipients, currentRecipients) &&
                    IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) &&
                    HasCraftSnapshotCompatibility(lobby, recipients) && CraftMessageRecordsCovered(message.Subtype);
                // The caller's capture proof is checked here, at admission
                // only. It pins the sequence and dirty token the caller commits
                // as soon as this returns, so it is false by the next tick: kept
                // as the send-time check it made the transport drop every craft
                // snapshot unsent, and no other player ever got the host's
                // craft state (workstation bars late, stale after the end).
                bool accepted = reliable.TryQueueGuardedBatch(recipients, frame, 0, () =>
                    sessionCurrent() && isStillCurrent() && CraftMessageRecordsCovered(message.Subtype) &&
                    IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) &&
                    HasCraftSnapshotCompatibility(lobby, recipients) && CraftMessageRecordsCovered(message.Subtype),
                    sessionCurrent);
                // Only passive checks may follow the final caller proof, including
                // after the queue owns its copies. Normal reliable Tick sends them.
                return accepted && IsCraftSnapshotContextCurrent(session, host, online, lobby, reliable, receiver, subscription) &&
                    HasCraftSnapshotCompatibility(lobby, recipients) && CraftMessageRecordsCovered(message.Subtype);
            }
            catch (Exception) { return false; }
            finally { if (snapshot) dispatchingCraftSnapshot = false; else dispatchingCraftEvent = false; }
        }

        private bool IsCraftSnapshotContextCurrent(ActorOperationSessionBinding session, bool host,
            OnlineCoopManager online, SteamLobbyManager lobby, ReliableTransport reliable,
            CraftSync receiver, object subscription) =>
            session != null && session.Role == (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client) &&
            reliable != null && ReferenceEquals(Reliable, reliable) &&
            IsCraftMessageContextCurrent(session, online, lobby, receiver, subscription);

        private bool IsCraftMessageContextCurrent(ActorOperationSessionBinding session,
            OnlineCoopManager online, SteamLobbyManager lobby, CraftSync receiver, object subscription) =>
            session != null &&
            SteamManager.Initialized && MainGame.game_started && ReferenceEquals(Instance, this) &&
            online != null && ReferenceEquals(OnlineCoopManager.Instance, online) && online.IsOnlineCoopEnabled &&
            online.IsHost == (session.Role == ActorOperationSessionRole.Host) &&
            lobby != null && ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
            receiver != null && ReferenceEquals(CraftSync.Instance, receiver) && receiver.IsStateReceiverReady &&
            subscription != null && ReferenceEquals(receiver.SnapshotSubscriptionToken, subscription) &&
            IsStateReceiverSessionBound(session);

        private bool TryReadCraftSnapshotRoster(ActorOperationSessionBinding session, SteamLobbyManager lobby, bool host,
            out List<CSteamID> roster, out List<CSteamID> recipients, CSteamID? onlyAdmitPeer = null)
        {
            roster = null; recipients = null;
            if (session == null || lobby == null || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !IsCurrentWorldEntrySession(session)) return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < (host ? 1 : 2) || count > 4) return false;
            var seen = new HashSet<ulong>();
            var members = new List<CSteamID>(count);
            var peers = new List<CSteamID>(host ? count - 1 : 1);
            var lobbyId = new CSteamID(session.LobbyId);
            for (int i = 0; i < count; i++)
            {
                var peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                members.Add(peer);
                if (peer.m_SteamID == session.LocalActorSteamId || (!host && peer.m_SteamID != session.HostSteamId)) continue;
                if ((!onlyAdmitPeer.HasValue || peer == onlyAdmitPeer.Value) &&
                    !lobby.IsPeerCompatibilityValidated(peer)) return false;
                peers.Add(peer);
            }
            if (!seen.Contains(session.HostSteamId) || !seen.Contains(session.LocalActorSteamId) ||
                (!host && peers.Count != 1) || lobby.GetLobbyMemberCount() != count) return false;
            // Compatibility callbacks can replace an earlier member. Observe
            // the same complete set again; never substitute a new destination.
            // Steam membership is observed, not atomically locked by this code.
            var confirmed = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                var peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) || !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != count || lobby.GetLobbyMemberCount() != count || !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) || !lobby.IsInLobby || lobby.CurrentLobbyID != lobbyId) return false;
            members.Sort((left, right) => left.m_SteamID.CompareTo(right.m_SteamID));
            peers.Sort((left, right) => left.m_SteamID.CompareTo(right.m_SteamID));
            roster = members; recipients = peers;
            return true;
        }

        private static bool SameCraftSnapshotPeers(IList<CSteamID> expected, IList<CSteamID> current)
        {
            if (expected == null || current == null || expected.Count != current.Count) return false;
            for (int i = 0; i < expected.Count; i++) if (expected[i] != current[i]) return false;
            return true;
        }

        private static bool HasCraftSnapshotCompatibility(SteamLobbyManager lobby, IList<CSteamID> recipients)
        {
            if (lobby == null || recipients == null) return false;
            for (int i = 0; i < recipients.Count; i++)
                if (!lobby.HasCachedPeerCompatibility(recipients[i].m_SteamID)) return false;
            return true;
        }

        private static bool IsCraftSendDirection(byte subtype, bool host) =>
            subtype == 0 || (CraftContainerDeltaCodec.IsContainerDeltaSubtype(subtype)
                ? (subtype == CraftContainerDeltaCodec.SubAnswer ? host : !host)
                : CraftSettlementLanePolicy.IsSettlementSubtype(subtype)
                ? CraftSettlementLanePolicy.IsSentBy(subtype, host)
                : host ? subtype == 5 : subtype >= 1 && subtype <= 4);

        private static bool CraftMessageRecordsCovered(byte subtype) =>
            CraftMessageCodec.EnsureWireFieldCoverage(subtype);

        private static bool CraftMessageMatchesSession(CraftMessage message, ActorOperationSessionBinding session) =>
            message != null && session != null && message.LobbyId == session.LobbyId &&
            message.HostSteamId == session.HostSteamId && message.Epoch == session.Epoch;

        internal bool IsCraftMessageCurrent(CSteamID sender, CraftMessage message)
        {
            try
            {
                var receiver = CraftSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                return TryGetStateReceiverSession(out var session) &&
                    IsCraftMessageCurrent(sender, message, session, online, lobby, receiver, subscription);
            }
            catch (Exception) { return false; }
        }

        private bool IsCraftMessageCurrent(CSteamID sender, CraftMessage message, ActorOperationSessionBinding session,
            OnlineCoopManager online, SteamLobbyManager lobby, CraftSync receiver, object subscription) =>
            message != null && CraftMessageRecordsCovered(message.Subtype) &&
            CraftMessageMatchesSession(message, session) && message.ActorSteamId == sender.m_SteamID &&
            IsCraftSendDirection(message.Subtype, session.Role == ActorOperationSessionRole.Client) &&
            IsCurrentCraftMessageSender(sender, session, online, lobby, receiver, subscription) &&
            CraftMessageRecordsCovered(message.Subtype);

        private bool IsCurrentCraftMessageSender(CSteamID sender, ActorOperationSessionBinding session,
            OnlineCoopManager online, SteamLobbyManager lobby, CraftSync receiver, object subscription) =>
            sender != CSteamID.Nil && session != null && sender.m_SteamID != session.LocalActorSteamId &&
            (session.Role == ActorOperationSessionRole.Host || sender.m_SteamID == session.HostSteamId) &&
            IsCraftMessageContextCurrent(session, online, lobby, receiver, subscription) &&
            TryReadCraftSnapshotRoster(session, lobby, session.Role == ActorOperationSessionRole.Host,
                out _, out var peers, sender) && peers.Contains(sender) &&
            IsCraftMessageContextCurrent(session, online, lobby, receiver, subscription) && lobby.HasCachedPeerCompatibility(sender.m_SteamID);

        private void HandleCraftSyncMessage(CSteamID sender, ref MsgReader reader)
        {
            if (authorizingCraftMessage || (receivingCraftSnapshot && receivingCraftEvent) ||
                reader.Op != Op.CraftSync || reader.Remaining < sizeof(int)) return;
            int length = reader.ReadInt32();
            if (length < CraftMessageCodec.MinimumPayloadBytes || length > CraftMessageCodec.MaxLivePayloadBytes || length != reader.Remaining) return;
            bool entered = false, snapshot = false;
            try
            {
                // Steam authority callbacks cannot recursively authorize another
                // craft packet. Event and snapshot application have separate gates.
                authorizingCraftMessage = true;
                var receiver = CraftSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                var online = OnlineCoopManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                if (!TryGetStateReceiverSession(out var session) ||
                    !IsCurrentCraftMessageSender(sender, session, online, lobby, receiver, subscription)) return;
                byte[] envelope = reader.ReadRawBytes(length);
                if (!TryChargeCraftSettlementFrame(sender, session, envelope)) return;
                if (!CraftMessageCodec.TryDecode(envelope, out var message) ||
                    !IsCraftMessageCurrent(sender, message, session, online, lobby, receiver, subscription)) return;
                snapshot = message.Subtype == 0;
                if (snapshot ? receivingCraftSnapshot : receivingCraftEvent) return;
                if (snapshot) receivingCraftSnapshot = true; else receivingCraftEvent = true;
                entered = true;
                authorizingCraftMessage = false;
                var handlers = OnCraftSyncReceived;
                if (handlers == null) return;
                foreach (Action<CSteamID, byte[]> handler in handlers.GetInvocationList())
                {
                    authorizingCraftMessage = true;
                    if (!IsCraftMessageCurrent(sender, message, session, online, lobby, receiver, subscription)) return;
                    authorizingCraftMessage = false;
                    handler(sender, (byte[])envelope.Clone());
                    if (!CraftMessageRecordsCovered(message.Subtype)) return;
                }
            }
            catch (Exception) { }
            finally
            {
                authorizingCraftMessage = false;
                if (entered) { if (snapshot) receivingCraftSnapshot = false; else receivingCraftEvent = false; }
            }
        }
    }
}
