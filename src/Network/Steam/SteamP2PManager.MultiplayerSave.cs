using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The multiplayer save lane, opcode 132 (Phase A slice NP3). This partial only moves bytes: it
    /// reads the live session into the receive context the lane's gate judges against, hands every
    /// frame to the host runtime (or, on a member, to the member's handler), puts the host's frames on
    /// the reliable stream and tells the runtime about a released peer and about the end of a session.
    /// New host requests are behind the multi-member switch. The receive hooks and pump remain active
    /// for already-built runtimes so turning the setting off can cancel and retire an open round.
    /// </summary>
    public partial class SteamP2PManager
    {
        // A member reads only the host's frames: its handler is the member runtime (slice NP4).
        private readonly MultiplayerSaveClientSide multiplayerSaveClient =
            new MultiplayerSaveClientSide(MultiplayerSaveClientProduction.Runtime,
                MultiplayerSaveLogOf(MultiplayerSaveNowMilliseconds), MultiplayerSaveNowMilliseconds);

        private static readonly System.Diagnostics.Stopwatch multiplayerSaveClock =
            System.Diagnostics.Stopwatch.StartNew();

        private static long MultiplayerSaveNowMilliseconds() => multiplayerSaveClock.ElapsedMilliseconds;

        private static MultiplayerSaveRefusalLog MultiplayerSaveLogOf(Func<long> clock)
            => new MultiplayerSaveRefusalLog(line => CoopMod.Logger.LogWarning(line), clock);

        /// <summary>
        /// One frame of the multiplayer save lane from a lobby member, after the receive funnel admitted
        /// it inside the world-generation envelope. The lane's own gate judges it next, against the
        /// session this peer is in right now.
        /// </summary>
        private void HandleMultiplayerSaveMessage(
            CSteamID senderID, byte[] data, int length, WorldGenerationEnvelope envelope)
        {
            if (!HostCheckpointMultiMember.IsEnabled)
            {
                // Only a frame the lane would admit may cancel an open cut: the sender is judged first, as
                // the setting-on path judges it, so a stranger's frame changes no round and no hold. An
                // admitted member's frame releases the cut through its normal cancellation path before the
                // disabled response is sent. That releases the host/client freezes and both writer holds
                // exactly once. The setting is read live and has no change event, so this receive path is
                // the only place that can cancel.
                MultiplayerSaveReceiveContext judged = CaptureMultiplayerSaveContext();
                if (MultiplayerSaveReceiveGate.IsLaneAdmittedSender(senderID.m_SteamID, data, length, judged))
                    HostCheckpointProduction.CancelMultiplayerSaveIfDisabled(this);
                // The host's setting decides: a member reads the host's frames and sends its request
                // whatever its own setting is, and a host that has it off refuses a request in words.
                AnswerMultiplayerSaveWhileOff(senderID, data, length, envelope);
                return;
            }
            if (envelope == null || data == null || length < 1 || length > data.Length ||
                senderID == CSteamID.Nil)
            {
                LogMultiplayerSaveDropped(senderID, "it is not a frame of an active world");
                return;
            }
            MultiplayerSaveReceiveContext context = CaptureMultiplayerSaveContext();
            if (context == null)
            {
                LogMultiplayerSaveDropped(senderID, "this peer has no active session to judge it against");
                return;
            }
            if (context.LocalIsHost)
                HostCheckpointProduction.ReceiveMultiplayerSave(this, senderID.m_SteamID, data, length,
                    context);
            else
                multiplayerSaveClient.Receive(senderID.m_SteamID, data, length, context);
        }

        // The session the lane's frames are judged against: lobby, host, session epoch and the active
        // world generation, this peer's role, and the two questions only the lobby can answer. Each
        // question is asked at most once per peer for a frame: the gate asks it, and so may the host
        // binding before it (it must not build anything for a stranger), through one remembered answer.
        private MultiplayerSaveReceiveContext CaptureMultiplayerSaveContext()
        {
            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ulong generation = ActiveWorldGenerationId;
            if (session == null || lobby == null || generation == 0UL || !SteamManager.Initialized ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !MultiplayerSaveSession.TryCreate(session.LobbyId, session.HostSteamId, session.Epoch,
                    generation, out MultiplayerSaveSession laneSession))
                return null;

            bool localIsHost = session.Role == ActorOperationSessionRole.Host &&
                session.LocalActorSteamId == session.HostSteamId && lobby.IsHost;
            return new MultiplayerSaveReceiveContext(laneSession, localIsHost, session.LocalActorSteamId,
                MultiplayerSaveReceiveContext.AskedOnce(id => IsExactCurrentLobbyOwner(new CSteamID(id))),
                MultiplayerSaveReceiveContext.AskedOnce(
                    id => IsAdmittedMultiplayerSaveMember(session, lobby, new CSteamID(id))));
        }

        private MultiplayerSaveSwitchedOffHost multiplayerSaveOff;

        // With this peer's own setting off. A member still reads what the host sends (an ask, a result, a
        // thaw); a host answers a member's save request at once with a refusal and drops every other
        // frame of the lane, with one bounded log line.
        private void AnswerMultiplayerSaveWhileOff(
            CSteamID senderID, byte[] data, int length, WorldGenerationEnvelope envelope)
        {
            if (envelope == null || data == null || length < 1 || length > data.Length ||
                senderID == CSteamID.Nil)
            {
                LogMultiplayerSaveDropped(senderID, "it is not a frame of an active world");
                return;
            }
            MultiplayerSaveReceiveContext context = CaptureMultiplayerSaveContext();
            if (context == null)
            {
                LogMultiplayerSaveDropped(senderID, "this peer has no active session to judge it against");
                return;
            }
            if (!context.LocalIsHost)
            {
                multiplayerSaveClient.Receive(senderID.m_SteamID, data, length, context);
                return;
            }
            if (multiplayerSaveOff == null)
                multiplayerSaveOff = new MultiplayerSaveSwitchedOffHost(new SwitchedOffPort(this),
                    MultiplayerSaveLogOf(MultiplayerSaveNowMilliseconds), MultiplayerSaveNowMilliseconds);
            multiplayerSaveOff.Receive(senderID.m_SteamID, data, length, context);
        }

        // What the switched-off host needs to answer a request: the session it hosts and the stream.
        private sealed class SwitchedOffPort : IMultiplayerSaveHostPort
        {
            private readonly SteamP2PManager owner;

            internal SwitchedOffPort(SteamP2PManager manager) { owner = manager; }

            public bool TryReadSession(out MultiplayerSaveSession session)
                => owner.TryReadHostedMultiplayerSaveSession(owner.worldEntrySession, out session);

            public bool TrySend(ulong member, byte[] frame, Func<bool> stillCurrent)
                => owner.TrySendMultiplayerSave(member, frame, stillCurrent);

            public string NameOf(ulong steamId) => null;

            public void Chat(string line) { }

            public void ChatToMembers(System.Collections.Generic.IReadOnlyList<ulong> members, string line) { }

            public void Log(string line) => CoopMod.Logger.LogInfo(line);
        }

        // A current lobby member other than the host that passed the compatibility check and finished
        // its lobby admission, and has not been released. Only a host asks it.
        private bool IsAdmittedMultiplayerSaveMember(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, CSteamID peer)
        {
            return peer != CSteamID.Nil && peer.m_SteamID != session.HostSteamId &&
                peer.m_SteamID != session.LocalActorSteamId && session.Role == ActorOperationSessionRole.Host &&
                IsCurrentLobbyMember(peer) && lobby.IsPeerCompatibilityValidated(peer) &&
                !IsPeerReleased(peer) && lobby.HasCachedPeerCompatibility(peer.m_SteamID);
        }

        private void LogMultiplayerSaveDropped(CSteamID senderID, string why)
        {
            if (!receiveFaults.ShouldLog((byte)Op.MultiplayerSave, senderID.m_SteamID,
                    Time.realtimeSinceStartup))
                return;
            CoopMod.Logger.LogWarning("[MultiplayerSave] Dropped a frame from " + senderID + ": " + why);
        }

        /// <summary>
        /// The session this peer hosts, as the lane names it, for the exact application session the
        /// host runtime was built for. False when this peer is not that session's host, or its world
        /// generation is not active.
        /// </summary>
        internal bool TryReadHostedMultiplayerSaveSession(ActorOperationSessionBinding expected,
            out MultiplayerSaveSession laneSession)
        {
            laneSession = null;
            ActorOperationSessionBinding session = worldEntrySession;
            ulong generation = ActiveWorldGenerationId;
            if (session == null || !ReferenceEquals(session, expected) ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId || generation == 0UL)
                return false;
            return MultiplayerSaveSession.TryCreate(session.LobbyId, session.HostSteamId, session.Epoch,
                generation, out laneSession);
        }

        /// <summary>
        /// The session this peer is a member (not the host) of, as the lane names it, and its own actor,
        /// for the member runtime. False when this peer is not an admitted member of the current
        /// lobby's session, or its world generation is not active.
        /// </summary>
        internal bool TryReadMemberMultiplayerSaveSession(out MultiplayerSaveSession laneSession,
            out ulong localActorSteamId)
        {
            laneSession = null;
            localActorSteamId = 0UL;
            ActorOperationSessionBinding session = worldEntrySession;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            ulong generation = ActiveWorldGenerationId;
            if (session == null || lobby == null || generation == 0UL || !SteamManager.Initialized ||
                session.Role != ActorOperationSessionRole.Client || session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId == session.HostSteamId || lobby.IsHost || !lobby.IsInLobby ||
                lobby.CurrentLobbyID.m_SteamID != session.LobbyId ||
                !IsExactCurrentLobbyOwner(new CSteamID(session.HostSteamId)) ||
                !MultiplayerSaveSession.TryCreate(session.LobbyId, session.HostSteamId, session.Epoch,
                    generation, out laneSession))
            {
                laneSession = null;
                return false;
            }
            localActorSteamId = session.LocalActorSteamId;
            return true;
        }

        /// <summary>
        /// One encoded frame of the lane to one member, reliable and ordered, inside the world-generation
        /// envelope. <paramref name="stillCurrent"/> is asked again before the bytes leave.
        /// </summary>
        internal bool TrySendMultiplayerSave(ulong member, byte[] frame, Func<bool> stillCurrent)
            => member != 0UL && frame != null && frame.Length != 0 &&
               SendBinary(new CSteamID(member), frame, EP2PSend.k_EP2PSendReliable, 0, stillCurrent);

        /// <summary>
        /// The remote players whose lobby admission completed for the current membership, ascending.
        /// Passive: no Steam or native query, because the host checkpoint census reads it inside the
        /// stopped-save cut's fence and under the publication lease.
        /// </summary>
        internal ulong[] CopyCompletedLobbyPeerAdmissions() => admittedLobbyPeers.CopyAscending();

        // ------------------------------------------------------------------------
        // The frame pump and the session hooks. They stay wired while disabled so an existing runtime
        // can cancel its open round and give up its holds.

        private void PumpMultiplayerSave()
        {
            // A frozen member is thawed even if the setting was turned off meanwhile; with no member
            // runtime built (the setting was never on for a member) this does nothing.
            MultiplayerSaveClientProduction.Pump();
            HostCheckpointProduction.PumpMultiplayerSave(this);
        }

        private void OnMultiplayerSavePeerLeft(CSteamID peer)
        {
            MultiplayerSaveClientProduction.NotifyPeerLeft(peer.m_SteamID);
            multiplayerSaveOff?.OnPeerLeft(peer.m_SteamID);
            HostCheckpointProduction.NotifyMultiplayerSavePeerLeft(this, peer.m_SteamID);
        }

        partial void OnMultiplayerSaveRosterChanged()
        {
            HostCheckpointProduction.NotifyMultiplayerSaveRosterChanged(this);
        }

        partial void RetireMultiplayerSaveForSession()
        {
            MultiplayerSaveClientProduction.EndSession();
            multiplayerSaveOff?.Clear();
            HostCheckpointProduction.RetireMultiplayerSave(this);
            multiplayerSaveClient.Clear();
        }
    }
}
