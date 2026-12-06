using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// A receiver-ready request also supports a separately admitted running-
        /// world join, so it uses the session binding, not the original load roster.
        /// </summary>
        public bool TryGetStateReceiverSession(out ActorOperationSessionBinding binding)
        {
            binding = null;
            var expected = worldEntrySession;
            if (!IsCurrentWorldEntrySession(expected) ||
                !ReferenceEquals(worldEntrySession, expected))
                return false;
            binding = expected;
            return true;
        }

        // Passive final proof after callback-capable readiness/native queries.
        // Clearing only the transport binding must invalidate the old proof too.
        public bool IsStateReceiverSessionBound(ActorOperationSessionBinding expected) =>
            expected != null && ReferenceEquals(worldEntrySession, expected) &&
            ActorOperationSession.TryGetCurrent(expected.LobbyId, expected.LocalActorSteamId,
                expected.HostSteamId, out var current, out _) &&
            SameWorldEntrySession(expected, current) &&
            ReferenceEquals(worldEntrySession, expected);

        public bool TrySendStateReceiverReady(StateReceiverReady record, Func<bool> isStillReady = null)
        {
            if (record == null || !record.EnsureEnvelopeCoverage() || !TryGetStateReceiverSession(out var session) ||
                session.Role != ActorOperationSessionRole.Client ||
                record.ActorSteamId != session.LocalActorSteamId ||
                !record.MatchesSession(session))
                return false;
            byte[] message = StateReceiverReadyCodec.Write(record);
            if (message == null) return false;
            // Native authorization queries above can reenter local readiness.
            // Let the caller recheck its frozen proof after those queries, then
            // use only passive binding checks before handing bytes to transport.
            if (isStillReady != null)
            {
                try { if (!isStillReady()) return false; }
                catch (Exception) { return false; }
            }
            if (!record.EnsureEnvelopeCoverage() || !IsStateReceiverSessionBound(session)) return false;
            bool accepted = SendBinary(new CSteamID(record.HostSteamId), message,
                EP2PSend.k_EP2PSendReliable);
            return accepted && IsCurrentWorldEntrySession(session) &&
                ReferenceEquals(worldEntrySession, session);
        }

        private void HandleStateReceiverReadyMessage(CSteamID sender, ref MsgReader reader)
        {
            if (!StateReceiverReady.EnsureRecordTypeCoverage() || !TryGetStateReceiverSession(out var session) ||
                session.Role != ActorOperationSessionRole.Host ||
                !StateReceiverReadyCodec.TryRead(ref reader, out var record) ||
                !IsCurrentStateReceiverSender(sender, record, session))
                return;
            var handlers = OnStateReceiverReadyReceived;
            if (handlers != null)
            {
                foreach (Action<CSteamID, StateReceiverReady> handler in handlers.GetInvocationList())
                {
                    // A preceding subscriber may tear down this session, revoke the
                    // peer, or switch accounts. Never dispatch through that boundary.
                    if (!IsCurrentStateReceiverSender(sender, record, session)) return;
                    handler(sender, record);
                }
            }
            if (IsCurrentStateReceiverSender(sender, record, session))
                OnInitialWorldEntryPeerStateReceiverReady(sender, record);
        }

        private bool IsCurrentStateReceiverSender(
            CSteamID sender, StateReceiverReady record, ActorOperationSessionBinding session)
        {
            var lobby = SteamLobbyManager.Instance;
            return session != null && session.Role == ActorOperationSessionRole.Host &&
                record != null && record.EnsureEnvelopeCoverage() && record.MatchesSession(session) &&
                sender.m_SteamID == record.ActorSteamId &&
                sender.m_SteamID != session.LocalActorSteamId &&
                lobby != null && lobby.IsPeerCompatibilityValidated(sender) &&
                IsCurrentLobbyMember(sender) && IsCurrentWorldEntrySession(session) &&
                ReferenceEquals(SteamLobbyManager.Instance, lobby) &&
                ReferenceEquals(worldEntrySession, session) && record.EnsureEnvelopeCoverage();
        }
    }
}
