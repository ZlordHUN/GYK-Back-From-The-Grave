using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        // Only the current session is retained, including departed actors' floors.
        // Component recreation and same-epoch cleanup must not rewind wire order.
        private static ActorOperationSessionBinding retainedMovementSequenceSession;
        private static ulong retainedMovementSequenceGeneration;
        private static PlayerMovementSequenceState retainedMovementSequences;
        private PlayerMovementSequenceState movementSequences;
        private object movementReceiveCycle = new object();
        private bool authorizingMovement, sendingMovement;
        private readonly Dictionary<ulong, MovementAdmission> latestMovement = new Dictionary<ulong, MovementAdmission>();

        private sealed class MovementAdmission
        {
            internal CSteamID Sender;
            internal PlayerMovementMessage Message;
            internal MovementContext Context;
            internal object PeerLifetime;
        }

        private sealed class MovementContext
        {
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal OnlineCoopManager Online;
            internal ReliableTransport Reliable;
            internal ulong LocalNonce;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal PlayerMovementSequenceState Sequences;
            internal object Cycle, ReceiverLifetime;
            internal MainGame Game;
            internal GameSave Save;
            internal WorldGameObject Player;
            internal Item PlayerData;
            internal object Root, Map, Objects;

            private static bool Alive(object value) => !ReferenceEquals(value, null) &&
                (!(value is UnityEngine.Object native) || native != null);

            // Closing proofs use already captured objects and cached membership
            // authority; never lazily resolve a replacement native target.
            internal bool IsCurrent()
            {
                try
                {
                    return PlayerMovementMessage.EnsureRecordTypeCoverage() &&
                        SteamManager.Initialized && MainGame.game_started && Transport != null &&
                        ReferenceEquals(Instance, Transport) && ReferenceEquals(Transport.movementReceiveCycle, Cycle) &&
                        Reliable != null && ReferenceEquals(Transport.Reliable, Reliable) &&
                        LocalNonce != 0 && Reliable.LocalNonce == LocalNonce &&
                        Lobby != null && ReferenceEquals(SteamLobbyManager.Instance, Lobby) && Lobby.IsInLobby &&
                        Session != null && Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                        WorldGenerationId != 0UL &&
                        Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId) &&
                        Online != null && ReferenceEquals(OnlineCoopManager.Instance, Online) && Online.IsOnlineCoopEnabled &&
                        Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                        ReceiverLifetime != null && ReferenceEquals(Online.MovementReceiverLifetime, ReceiverLifetime) &&
                        Transport.IsStateReceiverSessionBound(Session) &&
                        (Sequences == null || ReferenceEquals(Transport.movementSequences, Sequences)) &&
                        Alive(Game) && Save != null && Alive(Player) && PlayerData != null && Alive(Root) &&
                        Map != null && Objects != null && ReferenceEquals(MainGame.me, Game) &&
                        ReferenceEquals(Game.save, Save) && ReferenceEquals(Game.player, Player) &&
                        ReferenceEquals(Player.data, PlayerData) && ReferenceEquals(Game.world_root, Root) &&
                        ReferenceEquals(Save.map, Map) && ReferenceEquals(WorldMap.objs, Objects) &&
                        ReferenceEquals(Instance, Transport) && ReferenceEquals(Transport.movementReceiveCycle, Cycle) &&
                        ReferenceEquals(Online.MovementReceiverLifetime, ReceiverLifetime) &&
                        Transport.IsStateReceiverSessionBound(Session) &&
                        Transport.IsActiveWorldGenerationCurrent(Session, WorldGenerationId);
                }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// Read-only: the movement action sequence the local player's latest
        /// movement send was captured under, or zero before any action. It
        /// reserves no sequence and changes nothing.
        /// </summary>
        internal uint CurrentLocalActionSequence() => movementSequences?.CurrentActionSequence ?? 0U;

        private MovementContext CaptureMovementContext()
        {
            var context = new MovementContext { Transport = this, Cycle = movementReceiveCycle,
                Lobby = SteamLobbyManager.Instance, Online = OnlineCoopManager.Instance, Game = MainGame.me, Reliable = Reliable };
            context.LocalNonce = context.Reliable?.LocalNonce ?? 0;
            context.ReceiverLifetime = context.Online?.MovementReceiverLifetime;
            context.Save = context.Game?.save;
            context.Player = context.Game?.player;
            context.PlayerData = context.Player?.data;
            context.Root = context.Game?.world_root;
            context.Map = context.Save?.map;
            context.Objects = WorldMap.objs;
            ActorOperationSession.TryGetLobbyBinding(context.Lobby?.CurrentLobbyID.m_SteamID ?? 0, out context.Session);
            context.WorldGenerationId = context.Session == null ? 0UL : ActiveWorldGenerationId;
            return context;
        }

        private static bool SameMovementSession(ActorOperationSessionBinding left, ActorOperationSessionBinding right) =>
            left != null && right != null && left.LobbyId == right.LobbyId &&
            left.HostSteamId == right.HostSteamId && left.LocalActorSteamId == right.LocalActorSteamId &&
            left.Epoch == right.Epoch && left.Role == right.Role;

        private bool BindMovementSequenceState(MovementContext context)
        {
            if (!context.IsCurrent()) return false;
            if (retainedMovementSequences == null || !SameMovementSession(retainedMovementSequenceSession, context.Session) ||
                retainedMovementSequenceGeneration != context.WorldGenerationId)
            {
                retainedMovementSequenceSession = context.Session;
                retainedMovementSequenceGeneration = context.WorldGenerationId;
                retainedMovementSequences = new PlayerMovementSequenceState();
            }
            if (!ReferenceEquals(movementSequences, retainedMovementSequences))
            {
                movementSequences = retainedMovementSequences;
                latestMovement.Clear();
            }
            context.Sequences = movementSequences;
            return context.IsCurrent();
        }

        private static bool MovementMessageMatches(PlayerMovementMessage sample, ActorOperationSessionBinding session) =>
            sample != null && session != null && sample.LobbyId == session.LobbyId &&
            sample.HostSteamId == session.HostSteamId && sample.SessionEpoch == session.Epoch;

        private bool AuthenticateMovementContext(MovementContext context, out List<CSteamID> recipients)
        {
            recipients = null;
            if (!context.IsCurrent() || !TryGetStateReceiverSession(out var current) ||
                !ReferenceEquals(current, context.Session)) return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(context.Session.LobbyId));
            bool host = context.Session.Role == ActorOperationSessionRole.Host;
            if (actor.m_SteamID != context.Session.LocalActorSteamId || owner.m_SteamID != context.Session.HostSteamId ||
                (host ? actor != owner : actor == owner)) return false;
            int count = context.Lobby.GetLobbyMemberCount();
            if (count < (host ? 1 : 2) || count > 4) return false;
            var seen = new HashSet<ulong>();
            var selected = new List<CSteamID>(count - 1);
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(context.Session.LobbyId), i);
                if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                if (peer != actor && context.Lobby.IsPeerCompatibilityValidated(peer)) selected.Add(peer);
            }
            if (!seen.Contains(actor.m_SteamID) || !seen.Contains(owner.m_SteamID) ||
                (!host && !selected.Contains(owner))) return false;
            var confirmed = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID peer = SteamMatchmaking.GetLobbyMemberByIndex(new CSteamID(context.Session.LobbyId), i);
                if (peer == CSteamID.Nil || !seen.Contains(peer.m_SteamID) || !confirmed.Add(peer.m_SteamID)) return false;
            }
            if (confirmed.Count != count || context.Lobby.GetLobbyMemberCount() != count ||
                SteamUser.GetSteamID() != actor || SteamMatchmaking.GetLobbyOwner(new CSteamID(context.Session.LobbyId)) != owner ||
                !context.IsCurrent()) return false;
            foreach (CSteamID peer in selected) if (!context.Lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
            selected.Sort((a, b) => a.m_SteamID.CompareTo(b.m_SteamID));
            recipients = selected;
            return true;
        }

        public bool SendPosition(Vector3 position)
        {
            // The old position-only API must not supersede an action with an
            // incomplete record. Capture its locomotion and semantic pose too.
            try
            {
                var context = CaptureMovementContext();
                var components = context.Player?.components;
                var character = components?.character;
                if (character == null) return false;
                var direction = character.direction;
                var movement = character.movement_dir;
                var animation = character.anim_state;
                bool Current() => context.IsCurrent() && ReferenceEquals(context.Player.components, components) &&
                    ReferenceEquals(components.character, character) && character.direction.Equals(direction) &&
                    character.movement_dir.Equals(movement) && character.anim_state == animation;
                return TrySendPlayerMovement(position, direction,
                    animation == CharAnimState.Walking && movement.sqrMagnitude > 0.0001f,
                    Vector2.zero, false, Current, out _);
            }
            catch (Exception) { return false; }
        }

        public bool SendPositionWithState(Vector3 position, Vector2 direction, bool isMoving, Vector2 velocity = default) =>
            TrySendPlayerMovement(position, direction, isMoving, velocity, true, () => true, out _);

        public bool SendAnimationState(int animState, int itemType) =>
            ReferenceEquals(Instance, this) && OnlineCoopManager.Instance?.TryPublishAnimationState(animState, itemType) == true;

        // False includes any refused datagram or invalidated source. Reserved
        // sequences stay consumed after partial publication; retries use a fresh
        // sample. True means attempted delivery, never a native application ACK.
        internal bool TrySendPlayerMovement(Vector3 position, Vector2 direction, bool isMoving, Vector2 velocity,
            bool hasState, Func<bool> isStillCurrent, out PlayerMovementMessage message)
        {
            message = null;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || isStillCurrent == null) return false;
            try
            {
                var context = CaptureMovementContext();
                if (!context.IsCurrent() || !context.Online.TryGetLocalAnimationPose(out int animation, out int item,
                    out object intent, out Func<bool> poseCurrent) || poseCurrent == null) return false;
                bool Current() => context.IsCurrent() && poseCurrent() && context.IsCurrent() &&
                    isStillCurrent() && context.IsCurrent();
                return TrySendPlayerPose(position, direction, isMoving, velocity, animation, item, intent,
                    hasState ? Op.PlayerState : Op.PlayerPosition, Current, out message);
            }
            catch (Exception) { return false; }
        }

        internal bool TrySendPlayerPose(Vector3 position, Vector2 direction, bool isMoving, Vector2 velocity,
            int animationState, int itemType, object actionIntent, Op opcode, Func<bool> isStillCurrent,
            out PlayerMovementMessage message)
        {
            message = null;
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || sendingMovement ||
                isStillCurrent == null || actionIntent == null) return false;
            sendingMovement = true;
            try
            {
                var context = CaptureMovementContext();
                float timestamp = Time.realtimeSinceStartup;
                if (!AuthenticateMovementContext(context, out var recipients) || !BindMovementSequenceState(context) ||
                    !isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent() ||
                    !PlayerMovementMessage.TryCreate(context.Session.LobbyId, context.Session.HostSteamId, context.Session.Epoch,
                        context.Session.LocalActorSteamId, context.LocalNonce, context.Sequences.NextSend, position, direction, isMoving, velocity,
                        timestamp, context.Sequences.NextSend, animationState, itemType, opcode, out _)) return false;

                object[] peerLifetimes = null;
                if (opcode == Op.PlayerAnimation)
                {
                    peerLifetimes = new object[recipients.Count];
                    for (int i = 0; i < recipients.Count; i++)
                    {
                        peerLifetimes[i] = context.Reliable.CaptureZoneNavQueueLifetime(recipients[i]);
                        if (peerLifetimes[i] == null || !context.IsCurrent()) return false;
                    }
                }
                if (!isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent() ||
                    !context.Sequences.TryReserveSend(actionIntent, animationState, itemType, out uint sequence, out uint actionSequence) ||
                    !PlayerMovementMessage.TryCreate(context.Session.LobbyId, context.Session.HostSteamId, context.Session.Epoch,
                        context.Session.LocalActorSteamId, context.LocalNonce, sequence, position, direction, isMoving, velocity,
                        timestamp, actionSequence, animationState, itemType, opcode, out var sample)) return false;
                byte[] frame = PlayerMovementCodec.Write(sample);
                if (frame == null || !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent()) return false;
                if (opcode == Op.PlayerAnimation)
                {
                    bool Current()
                    {
                        if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent() ||
                            !isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent()) return false;
                        for (int i = 0; i < recipients.Count; i++)
                            if (!context.Lobby.HasCachedPeerCompatibility(recipients[i].m_SteamID) ||
                                !context.Reliable.IsZoneNavQueueLifetimeCurrent(recipients[i], peerLifetimes[i])) return false;
                        return context.IsCurrent();
                    }
                    // All capability/lifetime preparation precedes the guarded
                    // queue boundary. Its final proof is passive: capturing a
                    // peer lifetime here would invalidate guarded admission.
                    if (!Current() || !context.Reliable.TryQueueGuardedBatch(recipients, frame, 0, Current) ||
                        !PlayerMovementMessage.EnsureRecordTypeCoverage() || !Current()) return false;
                    message = sample;
                    return true; // Owned by the reliable queue, not applied/ACKed.
                }
                bool accepted = true;
                foreach (CSteamID peer in recipients)
                {
                    if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !IsCurrentLobbyMember(peer) ||
                        !context.Lobby.IsPeerCompatibilityValidated(peer) || !context.IsCurrent() ||
                        !isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent() ||
                        !context.Lobby.HasCachedPeerCompatibility(peer.m_SteamID)) return false;
                    accepted &= SendBinaryImmediate(peer, (byte[])frame.Clone(), EP2PSend.k_EP2PSendUnreliable, 0);
                    if (!context.IsCurrent() || !isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() ||
                        !context.IsCurrent()) return false;
                }
                if (!context.IsCurrent() || !isStillCurrent() || !PlayerMovementMessage.EnsureRecordTypeCoverage() ||
                    !context.IsCurrent()) return false;
                message = sample;
                return accepted;
            }
            catch (Exception) { return false; }
            finally { sendingMovement = false; }
        }

        private void HandlePositionMessage(CSteamID sender, ref MsgReader reader) => HandlePlayerMovementMessage(sender, ref reader);
        private void HandlePlayerStateMessage(CSteamID sender, ref MsgReader reader) => HandlePlayerMovementMessage(sender, ref reader);
        private void HandlePlayerAnimationMessage(CSteamID sender, ref MsgReader reader) => HandlePlayerMovementMessage(sender, ref reader);

        private void HandlePlayerMovementMessage(CSteamID sender, ref MsgReader reader)
        {
            if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || authorizingMovement ||
                !PlayerMovementCodec.TryRead(ref reader, out var sample)) return;
            MovementAdmission admission;
            authorizingMovement = true;
            try
            {
                var context = CaptureMovementContext();
                if (!MovementMessageMatches(sample, context.Session) || sender.m_SteamID != sample.ActorSteamId ||
                    sample.ActorSteamId == context.Session.LocalActorSteamId ||
                    !AuthenticateMovementContext(context, out var recipients) || !recipients.Contains(sender) ||
                    !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent()) return;
                // The existing peer-owned Steam nonce identifies an incarnation,
                // not reliable delivery. Restart/rejoin may send sequence 1 under
                // a new nonce; old incarnation packets cannot revive old state.
                object peerLifetime = context.Reliable.CaptureZoneNavQueueLifetime(sender);
                if (peerLifetime == null || !context.Reliable.IsCurrentRemoteNonce(sender, sample.SenderNonce) ||
                    !context.IsCurrent() || !context.Reliable.IsZoneNavQueueLifetimeCurrent(sender, peerLifetime) ||
                    !BindMovementSequenceState(context) ||
                    !context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) ||
                    !PlayerMovementMessage.EnsureRecordTypeCoverage() || !context.IsCurrent() ||
                    !context.Sequences.TryAccept(sample) || !PlayerMovementMessage.EnsureRecordTypeCoverage()) return;
                admission = new MovementAdmission { Sender = sender, Message = sample, Context = context, PeerLifetime = peerLifetime };
                // The single immutable state/position record and actor's floor
                // are committed before any subscriber can reenter this boundary.
                latestMovement[sample.ActorSteamId] = admission;
            }
            catch (Exception) { return; }
            finally { authorizingMovement = false; }

            var handlers = OnRemotePlayerMovement;
            if (handlers == null) return;
            foreach (Action<CSteamID, PlayerMovementMessage> handler in handlers.GetInvocationList())
            {
                authorizingMovement = true;
                bool current;
                try
                {
                    current = AuthenticateMovementContext(admission.Context, out var recipients) && recipients.Contains(sender) &&
                        ReferenceEquals(admission.Context.Reliable.CaptureZoneNavQueueLifetime(sender), admission.PeerLifetime) &&
                        admission.Context.Reliable.IsCurrentRemoteNonce(sender, sample.SenderNonce) &&
                        IsPlayerMovementCurrent(sender, sample);
                }
                catch (Exception) { current = false; }
                finally { authorizingMovement = false; }
                if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !current) return;
                try { handler(sender, sample); }
                catch (Exception) { /* A subscriber owns neither the floor nor other subscribers. */ }
                if (!PlayerMovementMessage.EnsureRecordTypeCoverage() || !IsPlayerMovementCurrent(sender, sample)) return;
            }
        }

        internal bool IsPlayerMovementCurrent(CSteamID sender, PlayerMovementMessage sample)
        {
            return PlayerMovementMessage.EnsureRecordTypeCoverage() && sample != null && sender.m_SteamID == sample.ActorSteamId &&
                latestMovement.TryGetValue(sample.ActorSteamId, out var admission) && admission.Sender == sender &&
                ReferenceEquals(admission.Message, sample) && MovementMessageMatches(sample, admission.Context.Session) &&
                admission.Context.IsCurrent() && admission.Context.Lobby.HasCachedPeerCompatibility(sender.m_SteamID) &&
                admission.Context.Reliable.IsZoneNavQueueLifetimeCurrent(sender, admission.PeerLifetime) &&
                admission.Context.Sequences.IsLatest(sample.ActorSteamId, sample.SenderNonce, sample.Sequence) &&
                latestMovement.TryGetValue(sample.ActorSteamId, out var closing) && ReferenceEquals(admission, closing) &&
                admission.Context.IsCurrent();
        }

        private void ClearPlayerMovementReceiveState()
        {
            movementReceiveCycle = new object();
            latestMovement.Clear();
        }

        private void RemovePlayerMovementPeer(CSteamID peer) => latestMovement.Remove(peer.m_SteamID);
    }
}
