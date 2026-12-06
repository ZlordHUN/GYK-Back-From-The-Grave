using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private bool dispatchingQuestMessage, receivingQuestMessage;

        /// <summary>
        /// Queue one frozen, session-enveloped full quest snapshot for the exact admitted roster.
        /// The required caller guard must be a passive native/capture proof:
        /// this wrapper performs the callback-capable session/roster queries.
        /// Queue admission is not delivery or an applied-baseline receipt.
        /// Events retain their existing direct reliable broadcast semantics.
        /// </summary>
        public bool BroadcastQuestSnapshot(byte[] payload, Func<bool> isStillCurrent)
            => BroadcastQuestMessage(payload, isStillCurrent, true);

        public bool BroadcastQuestSync(byte[] payload, Func<bool> isStillCurrent)
            => BroadcastQuestMessage(payload, isStillCurrent, false);

        private bool BroadcastQuestMessage(byte[] payload, Func<bool> isStillCurrent, bool fullSnapshot)
        {
            if (dispatchingQuestMessage || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                isStillCurrent == null || payload == null ||
                payload.Length < QuestMessageCodec.MinimumPayloadBytes ||
                payload.Length > QuestMessageCodec.MaxPayloadBytes) return false;
            dispatchingQuestMessage = true;
            try
            {
                // Decode detached bytes before any callback-capable transport
                // work, and use those same bytes for the queued envelope.
                byte[] frozen = (byte[])payload.Clone();
                if (!QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !QuestMessageCodec.TryDecode(frozen, out var message) ||
                    (message.Subtype == 0) != fullSnapshot) return false;
                QuestSync receiver = QuestSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                ReliableTransport reliable = Reliable;
                if (receiver == null || subscription == null ||
                    !TryGetStateReceiverSession(out var session) ||
                    !QuestMessageMatchesSession(message, session) || message.ActorSteamId != session.LocalActorSteamId ||
                    (fullSnapshot && session.Role != ActorOperationSessionRole.Host) ||
                    !IsQuestMessageContextCurrent(session, lobby, receiver, subscription) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage()) return false;

                byte[] frame;
                using (var writer = new MsgWriter(Op.QuestSync, frozen.Length + 5))
                {
                    writer.WriteBytes(frozen);
                    frame = writer.ToArray();
                }
                if (!fullSnapshot)
                {
                    // Preserve direct event topology and partial-admission
                    // behavior. Events have no durable outbox/applied receipt;
                    // imposing full-roster atomic admission would lose events.
                    if (!isStillCurrent() || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                        !IsQuestMessageContextCurrent(session, lobby, receiver, subscription) ||
                        !QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                    bool broadcast = TryBroadcastBinary(frame, EP2PSend.k_EP2PSendReliable);
                    return broadcast && QuestMessageCodec.EnsureWireFieldCoverage() &&
                        IsQuestMessageContextCurrent(session, lobby, receiver, subscription) &&
                        QuestMessageCodec.EnsureWireFieldCoverage();
                }
                if (!IsQuestSnapshotQueueContextCurrent(session, lobby, reliable, receiver, subscription) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !TryReadQuestSnapshotRecipients(session, lobby, null, out var recipients) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !IsQuestSnapshotQueueContextCurrent(session, lobby, reliable, receiver, subscription)) return false;
                bool accepted = reliable.TryQueueGuardedBatch(recipients, frame, 0, () =>
                    QuestMessageCodec.EnsureWireFieldCoverage() &&
                    TryReadQuestSnapshotRecipients(session, lobby, null, out var current) &&
                    SameQuestSnapshotRecipients(recipients, current) &&
                    IsQuestSnapshotQueueContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    isStillCurrent() &&
                    QuestMessageCodec.EnsureWireFieldCoverage() &&
                    IsQuestSnapshotQueueContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    QuestMessageCodec.EnsureWireFieldCoverage());
                return accepted && QuestMessageCodec.EnsureWireFieldCoverage() &&
                    IsQuestSnapshotQueueContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    QuestMessageCodec.EnsureWireFieldCoverage();
            }
            catch (Exception) { return false; }
            finally { dispatchingQuestMessage = false; }
        }

        private bool IsQuestSnapshotQueueContextCurrent(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, ReliableTransport reliable, QuestSync receiver, object subscription) =>
            ReferenceEquals(Reliable, reliable) && reliable != null &&
            IsQuestMessageContextCurrent(session, lobby, receiver, subscription);

        private bool IsQuestMessageContextCurrent(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, QuestSync receiver, object subscription) =>
            session != null && SteamManager.Initialized && MainGame.game_started &&
            ReferenceEquals(Instance, this) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby != null && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
            receiver != null && ReferenceEquals(QuestSync.Instance, receiver) && receiver.IsStateReceiverReady &&
            subscription != null && ReferenceEquals(receiver.SnapshotSubscriptionToken, subscription) &&
            IsStateReceiverSessionBound(session);

        private bool TryReadQuestSnapshotRecipients(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, CSteamID? onlyAdmitPeer, out List<CSteamID> recipients)
        {
            recipients = null;
            if (session == null ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) || lobby == null ||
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
            // Compatibility queries can invoke native identity callbacks after
            // an earlier member was read. Observe the complete set again before
            // the final identity/caller proof; never substitute a new recipient.
            // This is a bounded observation, not an atomic Steam roster lock.
            var confirmed = new HashSet<ulong>();
            for (int index = 0; index < count; index++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, index);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) ||
                    !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != seen.Count || lobby.GetLobbyMemberCount() != count ||
                !IsCurrentWorldEntrySession(session) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lobby) || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId) return false;
            peers.Sort((a, b) => a.m_SteamID.CompareTo(b.m_SteamID));
            recipients = peers;
            return true;
        }

        private static bool SameQuestSnapshotRecipients(IList<CSteamID> captured, IList<CSteamID> current)
        {
            if (captured == null || current == null || captured.Count != current.Count) return false;
            for (int index = 0; index < captured.Count; index++)
                if (captured[index] != current[index]) return false;
            return true;
        }

        private static bool QuestMessageMatchesSession(QuestMessage message, ActorOperationSessionBinding session) =>
            message != null && session != null && message.LobbyId == session.LobbyId &&
            message.HostSteamId == session.HostSteamId && message.Epoch == session.Epoch;

        internal bool IsQuestMessageCurrent(CSteamID sender, QuestMessage message)
        {
            try
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                QuestSync receiver = QuestSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                bool current = TryGetStateReceiverSession(out var session) &&
                    IsQuestMessageCurrent(sender, message, session, lobby, receiver, subscription);
                return current && QuestMessageCodec.EnsureWireFieldCoverage();
            }
            catch (Exception) { return false; }
        }

        private bool IsQuestMessageCurrent(CSteamID sender, QuestMessage message, ActorOperationSessionBinding session,
            SteamLobbyManager lobby, QuestSync receiver, object subscription) =>
            QuestMessageCodec.EnsureWireFieldCoverage() &&
            QuestMessageMatchesSession(message, session) && message.ActorSteamId == sender.m_SteamID &&
            (message.Subtype != 0 || (session.Role == ActorOperationSessionRole.Client && sender.m_SteamID == session.HostSteamId)) &&
            IsCurrentQuestMessageSender(sender, session, lobby, receiver, subscription) &&
            QuestMessageCodec.EnsureWireFieldCoverage();

        private bool IsCurrentQuestMessageSender(CSteamID sender, ActorOperationSessionBinding session,
            SteamLobbyManager lobby, QuestSync receiver, object subscription)
        {
            return sender != CSteamID.Nil && session != null && sender.m_SteamID != session.LocalActorSteamId &&
                IsQuestMessageContextCurrent(session, lobby, receiver, subscription) &&
                TryReadQuestSnapshotRecipients(session, lobby, sender, out var peers) && peers.Contains(sender) &&
                IsQuestMessageContextCurrent(session, lobby, receiver, subscription);
        }

        private void HandleQuestSyncMessage(CSteamID sender, ref MsgReader reader)
        {
            if (receivingQuestMessage || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                reader.Op != Op.QuestSync || reader.Remaining < sizeof(int)) return;
            int length = reader.ReadInt32();
            // Bound and consume exactly the declared envelope. Admission precedes
            // allocation; strict GQST decoding then authenticates the inner actor.
            if (length < QuestMessageCodec.MinimumPayloadBytes || length > QuestMessageCodec.MaxPayloadBytes ||
                length != reader.Remaining) return;
            receivingQuestMessage = true;
            try
            {
                QuestSync receiver = QuestSync.Instance;
                object subscription = receiver?.SnapshotSubscriptionToken;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                if (!TryGetStateReceiverSession(out var session) ||
                    !IsCurrentQuestMessageSender(sender, session, lobby, receiver, subscription) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage()) return;
                byte[] envelope = reader.ReadRawBytes(length);
                if (!QuestMessageCodec.TryDecode(envelope, out var message) ||
                    !IsQuestMessageCurrent(sender, message, session, lobby, receiver, subscription) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage()) return;
                var handlers = OnQuestSyncReceived;
                if (handlers == null) return;
                foreach (Action<CSteamID, byte[]> handler in handlers.GetInvocationList())
                {
                    if (!QuestMessageCodec.EnsureWireFieldCoverage() ||
                        !IsQuestMessageCurrent(sender, message, session, lobby, receiver, subscription) ||
                        !QuestMessageCodec.EnsureWireFieldCoverage()) return;
                    // One subscriber cannot rewrite another subscriber's actor,
                    // namespace or strict body through shared byte-array aliases.
                    byte[] subscriberCopy = (byte[])envelope.Clone();
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return;
                    handler(sender, subscriberCopy);
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return;
                }
            }
            catch (Exception) { }
            finally { receivingQuestMessage = false; }
        }
    }
}
