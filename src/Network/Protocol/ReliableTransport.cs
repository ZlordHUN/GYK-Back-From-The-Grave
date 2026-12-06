using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public enum ReliableSendDisposition
    {
        Native,
        Handled,
        Rejected
    }

    /// <summary>
    /// What the transport currently knows about a peer's session incarnation.
    /// </summary>
    public enum RemoteSessionKnowledge
    {
        /// <summary>
        /// The origin has no direct transport state. It may have left, or may be a
        /// relayed origin with no direct channel. Absence alone cannot reset a
        /// sequence cursor; actual release owns that lifecycle transition.
        /// </summary>
        Absent = 0,

        /// <summary>
        /// The peer is in this session but its nonce is not known yet: lobby member
        /// data has not caught up, or it is reaching this peer natively. Its
        /// incarnation is unproven, not different.
        /// </summary>
        Unbound = 1,

        /// <summary>The peer's nonce for this session is known.</summary>
        Bound = 2
    }

    /// <summary>
    /// Application-level reliable delivery over Steam's unreliable datagrams.
    /// Routes are negotiated once per peer and lobby, then remain immutable.
    /// </summary>
    public sealed partial class ReliableTransport
    {
        // Use a distinct key from the public v1 transport. That implementation
        // treats every non-empty "rnet" value as compatible, so reusing it for a
        // different wire format would create an asymmetric mixed-version route.
        public const string CapabilityKey = "rnet3";
        public const string CapabilityValue = "3";
        public const string NonceKey = "rnet3_nonce";
        public const string LegacyCapabilityKey = "rnet";

        // Member data of a session begun with Debug/ForceNativeReliableRoute. It is
        // published before the capability, so a peer that sees the capability sees
        // this too. A pair is forced native only while every other member of the
        // lobby advertises it.
        public const string ForceNativeKey = "rnet3_force";
        public const string ForceNativeValue = "1";

        private const byte TagEnvelope = 0xFE;
        private const byte TagAck = 0xFF;
        private const byte WireVersion = 3;
        private const byte KindHello = 1;
        private const byte KindHelloAck = 2;
        private const byte KindData = 3;
        private const byte KindCommit = 4;
        private const byte KindFallbackRequest = 5;
        private const byte KindFallbackAck = 6;
        private const byte KindFallbackCommit = 7;
        private const byte KindFallbackCommitAck = 8;
        private const byte KindNativeFragment = 9;
        private const byte KindNativeFragmentAbort = 10;

        private const int EnvelopeHeaderBytes = 28;
        private const int HelloBytes = 36;
        private const int HelloAckBytes = 44;
        private const int CommitBytes = 36;
        private const int FallbackBytes = 36;
        private const int FallbackAckBytes = 44;
        private const int DataHeaderBytes = 33;
        private const int AckBytes = 31;
        private const int FragmentPayloadBytes = 1050;
        private const int MaxLogicalMessageBytes =
            WorldApplicationTransportLimits.MaxReliableMessageBytes;
        private const int MaxLobbyLaneMessageBytes = 256 * 1024;
        private const int MaxPendingMessages = 512;
        private const int MaxPendingBytes = 16 * 1024 * 1024;
        private const int NativeFragmentHeaderBytes = 52;
        private const int NativeFragmentPayloadBytes =
            WorldApplicationTransportLimits.MaxNativeFragmentWireBytes -
            NativeFragmentHeaderBytes;
        // Must remain comfortably below SaveTransferManager's first 5 second retry.
        private const float NativeDecisionDelay = 2f;
        private const float NativeFlushRetryDelay = 0.25f;
        private const float HelloInterval = 0.5f;
        private const float FallbackCommitPhase = 2f;
        private const float FallbackResponderLifetime = 6f;
        private const float HeartbeatInterval = 2f;
        private const float RawPeerFreshWindow = 5f;
        private const float DegradedWarningAfter = 15f;

        public static float ChaosDropRate;
        internal static System.Random ChaosRng = new System.Random();

        /// <summary>
        /// TESTING ONLY (Debug/ForceNativeReliableRoute): the pairs of a lobby take
        /// the native reliable route instead of negotiating the RNET channel, so
        /// the native route can be measured, but only while every member of the
        /// lobby has the setting on (each advertises it in its member data). A
        /// lobby in which anyone has it off behaves exactly as without the
        /// setting. A lobby session reads it when it begins and keeps that value
        /// (<see cref="ForcesNativeRoute"/>), so a change in the middle of a session
        /// cannot make this side advertise one thing and judge another.
        /// </summary>
        public static bool ForceNativeRoute;

        /// <summary>
        /// Replaces the simulated-loss generator with a seeded one, so a test can
        /// replay the exact sends a drop rate loses. It never enables the
        /// injector: with a zero drop rate the generator is still not consulted.
        /// </summary>
        internal static void ReseedChaos(int seed)
        {
            ChaosRng = new System.Random(seed);
        }

        private enum RouteState
        {
            Unknown,
            Probing,
            Channel,
            Native
        }

        private sealed class PendingMessage
        {
            public int Lane;
            public byte[] Data;
            // The exact caller lifetime that admitted this payload. A later flush
            // must not deliver it after that operation was replaced or retired.
            public Func<bool> IsStillCurrent;
        }

        private sealed class PeerState
        {
            public ZoneNavQueueLifetime ZoneNavLifetime;
            public bool ZoneNavLifetimeInvalid;
            public CSteamID Peer;
            public RouteState Route;
            public ulong RemoteNonce;
            public bool HasRemoteNonce;
            public RemoteNonceLifetime RemoteNonceLifetime;
            public bool MetadataConfirmed;
            public ulong LocalChallenge;
            public ulong RemoteChallenge;
            public bool HasRemoteChallenge;
            public bool HandshakeObserved;
            public bool FallbackPending;
            // Separate route commitment from fallback handshake bookkeeping.
            // The latter remains live to answer duplicated final controls.
            public bool NativeRouteCommitted;
            public bool FallbackInitiated;
            public bool FallbackCommitPending;
            public bool FallbackResponsePending;
            public ulong RemoteFallbackChallenge;
            public float NextFallbackAt;
            public float FallbackResponseExpiresAt;
            public float FallbackCommitExpiresAt;
            public float NativeDecisionAt;
            // Debug/ForceNativeReliableRoute only: later unanimous consent cannot
            // switch to native after this pair has started an ordinary handshake.
            public bool OrdinaryHandshakeStarted;
            public bool ForcedPathLeft;
            public float NextNativeFlushAt;
            public float NextHelloAt;
            public float NextHeartbeatAt;
            public float LastAuthenticatedReceiveAt = float.NegativeInfinity;
            public bool DegradedWarned;
            public ulong NextNativeFragmentMessageId;
            public ulong LastObservedNativeFragmentMessageId;
            public NativeFragmentAssembly NativeFragmentAssembly;
            public Queue<PendingMessage> Pending = new Queue<PendingMessage>();
            public int PendingBytes;
            public readonly Dictionary<int, ReliableLane> Lanes = new Dictionary<int, ReliableLane>();
        }

        private readonly Dictionary<ulong, PeerState> peers = new Dictionary<ulong, PeerState>();
        private readonly List<PeerState> peerTickSnapshot = new List<PeerState>();

        // The nonces of released incarnations, per peer, for this lobby session.
        // This player's nonce does not change when only a peer leaves, so a frame
        // the peer's earlier incarnation sent still targets it after the peer
        // came back; an unconfirmed frame that carries one is dropped before it
        // can stand for the new incarnation. Member data outranks the table: a
        // nonce it still advertises is current (a released member admitted again
        // keeps its process). Bounded: the oldest goes first, long after any
        // datagram of its incarnation could still be in flight.
        private const int MaxRetiredNonces = 64;
        private readonly HashSet<RetiredNonce> retiredNonces = new HashSet<RetiredNonce>();
        private readonly Queue<RetiredNonce> retiredNonceOrder = new Queue<RetiredNonce>();

        private readonly struct RetiredNonce : IEquatable<RetiredNonce>
        {
            public RetiredNonce(ulong peer, ulong nonce)
            {
                Peer = peer;
                Nonce = nonce;
            }

            public ulong Peer { get; }
            public ulong Nonce { get; }
            public bool Equals(RetiredNonce other) => Peer == other.Peer && Nonce == other.Nonce;
            public override bool Equals(object obj) => obj is RetiredNonce other && Equals(other);
            public override int GetHashCode() => unchecked((Peer.GetHashCode() * 397) ^ Nonce.GetHashCode());
        }
        private readonly SteamP2PManager manager;
        private CSteamID lobbyID = CSteamID.Nil;
        private ulong localNonce;
        private bool forceNativeRoute;
        private object queueSessionCycle = new object();
        private object routeSendOperation;
        private bool guardedAdmissionActive, guardedAdmissionInvalidated;

        public string LocalNonceValue => localNonce.ToString("X16", CultureInfo.InvariantCulture);

        /// <summary>
        /// True when this lobby session was begun with the native route forced, and
        /// so advertises <see cref="ForceNativeKey"/>. Such a session still
        /// advertises its capability and nonce, which every nonce-bound feature
        /// needs (<see cref="IsCurrentRemoteNonce"/> gates movement, presentation
        /// commands, live transforms and parity baselines). What it changes is the
        /// route decision, and only while every other member of the lobby
        /// explicitly advertises the setting as well: then a peer whose capability
        /// is seen is locked native at once, with no HELLO sent, and a HELLO from
        /// the peer is not answered. Missing or mixed consent uses the ordinary
        /// handshake immediately. It can still take the native route if unanimous
        /// consent arrives before either side starts that handshake. Once a
        /// handshake starts or a pair settles, later data cannot change the route.
        /// A pair that has settled is not changed by a member who joins later. It is
        /// not a shared setting.
        /// </summary>
        public bool ForcesNativeRoute => forceNativeRoute;
        public ulong LocalNonce => localNonce;

        /// <summary>
        /// The lobby this transport session is bound to and the nonce its frames are
        /// bound to. False while no session is live, which is the only state in
        /// which the nonce is absent.
        /// </summary>
        public bool TryGetLocalSession(out CSteamID lobby, out ulong nonce)
        {
            lobby = lobbyID;
            nonce = localNonce;
            return lobbyID != CSteamID.Nil && localNonce != 0UL;
        }

        /// <summary>
        /// Captures the exact local transport incarnation. The opaque token is
        /// replaced on BeginLobby/Clear even if a later session reuses the same
        /// lobby and nonce values.
        /// </summary>
        internal bool TryCaptureLocalNonceLifetime(out CSteamID lobby,
            out ulong nonce, out object lifetime)
        {
            lobby = lobbyID;
            nonce = localNonce;
            lifetime = queueSessionCycle;
            return ReferenceEquals(manager.Reliable, this) &&
                lobby != CSteamID.Nil && nonce != 0UL && lifetime != null &&
                ReferenceEquals(lifetime, queueSessionCycle);
        }

        /// <summary>Callback-free closure for a captured local transport session.</summary>
        internal bool IsLocalNonceLifetimeCurrent(CSteamID lobby, ulong nonce,
            object lifetime)
        {
            return lobby != CSteamID.Nil && nonce != 0UL && lifetime != null &&
                ReferenceEquals(manager.Reliable, this) &&
                lobbyID == lobby && localNonce == nonce &&
                ReferenceEquals(queueSessionCycle, lifetime);
        }

        /// <summary>
        /// What this transport knows about the peer's session incarnation, and its
        /// nonce when one is bound. This is transport metadata, not a per-payload
        /// proof: native traffic carries no nonce and may include old stragglers.
        ///
        /// This reads the peer state only. It performs no Steam query, so it is safe
        /// on a per-packet path. Absent and unbound origins retain their current
        /// sequence cursor until a proven nonce change or explicit peer release.
        /// </summary>
        public RemoteSessionKnowledge GetRemoteSessionKnowledge(ulong peerSteamId, out ulong nonce)
        {
            if (!peers.TryGetValue(peerSteamId, out PeerState state))
            {
                nonce = 0UL;
                return RemoteSessionKnowledge.Absent;
            }

            if (!state.HasRemoteNonce)
            {
                nonce = 0UL;
                return RemoteSessionKnowledge.Unbound;
            }

            nonce = state.RemoteNonce;
            return RemoteSessionKnowledge.Bound;
        }

        /// <summary>
        /// Whether a payload that names <paramref name="senderNonce"/> as its
        /// sender's transport nonce can come from the sender's current
        /// incarnation. Zero names none and is not judged. The nonce bound for the
        /// sender admits at once. Otherwise the sender's lobby member data
        /// decides: the nonce it advertises is the current incarnation's, also
        /// when another one is bound (bound from an unconfirmed frame, or kept
        /// across a restart that Steam never showed as a leave). A nonce member
        /// data does not advertise is refused when another one is bound, and,
        /// while none is bound, when a released incarnation of the sender had it
        /// (the retired table, which holds the 64 newest of all peers). Steam
        /// member data is read only for a nonce that would otherwise be refused.
        /// </summary>
        internal bool MayComeFromCurrentIncarnation(CSteamID sender, ulong senderNonce)
        {
            if (senderNonce == 0UL)
                return true;
            bool bound = peers.TryGetValue(sender.m_SteamID, out PeerState state) &&
                state.HasRemoteNonce;
            if (bound ? state.RemoteNonce == senderNonce : !IsRetiredNonce(sender, senderNonce))
                return true;
            // Another nonce is bound, or a released incarnation had this one:
            // only the sender's member data can still name it current.
            return RemoteMetadataMatches(sender, senderNonce);
        }

        /// <summary>
        /// True when this peer's reliable channel is committed. That is the only
        /// state in which keepalives flow in both directions, so it is the only
        /// state in which silence measures liveness rather than a route that has not
        /// been negotiated yet.
        /// </summary>
        public bool HasCommittedChannel(ulong peerSteamId)
        {
            return peers.TryGetValue(peerSteamId, out PeerState state) &&
                state.Route == RouteState.Channel;
        }

        /// <summary>
        /// True when this peer's route has locked to the native path. Such a peer
        /// has no keepalive, so the transport cannot judge its silence; the
        /// native-route health probe does instead. Like a committed channel, a
        /// locked native route never changes for this peer state.
        /// </summary>
        public bool HasCommittedNativeRoute(ulong peerSteamId)
        {
            return peers.TryGetValue(peerSteamId, out PeerState state) &&
                state.Route == RouteState.Native && state.NativeRouteCommitted;
        }

        /// <summary>
        /// Latest nonce/challenge-bound RNET frame, including ACKs and fragments
        /// waiting behind an ordered message. Application delivery is not a sound
        /// liveness clock: a healthy peer can be retransmitting a missing fragment.
        /// </summary>
        public bool TryGetAuthenticatedReceiveAt(ulong peerSteamId, out float receivedAt)
        {
            receivedAt = 0f;
            if (!peers.TryGetValue(peerSteamId, out PeerState state) ||
                state.Route != RouteState.Channel ||
                float.IsNegativeInfinity(state.LastAuthenticatedReceiveAt))
                return false;
            receivedAt = state.LastAuthenticatedReceiveAt;
            return true;
        }

        /// <summary>
        /// True when this peer's committed channel has unacknowledged traffic whose
        /// acknowledgement progress has stalled — the same predicate the degraded
        /// delivery warning uses, so the two can never disagree. Reads peer state
        /// only; it performs no Steam query.
        /// </summary>
        public bool HasStalledDelivery(ulong peerSteamId, float now)
        {
            return peers.TryGetValue(peerSteamId, out PeerState state) &&
                state.Route == RouteState.Channel &&
                IsDeliveryStalled(state, now);
        }

        private sealed class ZoneNavQueueLifetime
        {
            internal readonly object Session;
            internal readonly PeerState State;
            internal ZoneNavQueueLifetime(object session, PeerState state)
            { Session = session; State = state; }
        }

        private sealed class RemoteNonceLifetime
        {
            internal readonly object Session;
            internal readonly PeerState State;
            internal readonly CSteamID Peer;
            internal readonly ulong Nonce;

            internal RemoteNonceLifetime(object session, PeerState state, CSteamID peer, ulong nonce)
            { Session = session; State = state; Peer = peer; Nonce = nonce; }
        }

        /// <summary>
        /// Captures an already-authorized cached peer nonce and exact retained
        /// peer state. This performs no membership or Steam metadata query.
        /// </summary>
        internal object CaptureRemoteNonceLifetime(CSteamID peer, ulong nonce)
        {
            if (nonce == 0UL || !ReferenceEquals(manager.Reliable, this) ||
                !peers.TryGetValue(peer.m_SteamID, out var state) ||
                state.Peer != peer || state.ZoneNavLifetimeInvalid ||
                !state.HasRemoteNonce || state.RemoteNonce != nonce)
                return null;
            object session = queueSessionCycle;
            if (!ReferenceEquals(session, queueSessionCycle) ||
                !ReferenceEquals(manager.Reliable, this))
                return null;

            RemoteNonceLifetime lifetime = state.RemoteNonceLifetime;
            if (lifetime == null || !ReferenceEquals(lifetime.Session, session) ||
                !ReferenceEquals(lifetime.State, state) || lifetime.Peer != peer ||
                lifetime.Nonce != nonce)
            {
                lifetime = new RemoteNonceLifetime(session, state, peer, nonce);
                state.RemoteNonceLifetime = lifetime;
            }

            return ReferenceEquals(session, queueSessionCycle) &&
                ReferenceEquals(manager.Reliable, this) &&
                !state.ZoneNavLifetimeInvalid &&
                ReferenceEquals(state.RemoteNonceLifetime, lifetime)
                ? lifetime : null;
        }

        internal bool TryCaptureRemoteNonceLifetime(
            CSteamID peer, out ulong nonce, out object token)
        {
            nonce = 0UL;
            token = null;
            if (peer == CSteamID.Nil || !ReferenceEquals(manager.Reliable, this) ||
                !peers.TryGetValue(peer.m_SteamID, out var state) || state.Peer != peer ||
                !state.HasRemoteNonce || state.RemoteNonce == 0UL) return false;
            ulong capturedNonce = state.RemoteNonce;
            object capturedToken = CaptureRemoteNonceLifetime(peer, capturedNonce);
            if (capturedToken == null ||
                !IsRemoteNonceLifetimeCurrent(peer, capturedNonce, capturedToken)) return false;
            nonce = capturedNonce;
            token = capturedToken;
            return true;
        }

        /// <summary>Callback-free terminal proof for a previously authorized peer nonce.</summary>
        internal bool IsRemoteNonceLifetimeCurrent(CSteamID peer, ulong nonce, object token)
        {
            var lifetime = token as RemoteNonceLifetime;
            return lifetime != null && nonce != 0UL && lifetime.Nonce == nonce &&
                lifetime.Peer == peer && ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(lifetime.Session, queueSessionCycle) &&
                peers.TryGetValue(peer.m_SteamID, out var state) &&
                ReferenceEquals(state, lifetime.State) && state.Peer == peer &&
                !state.ZoneNavLifetimeInvalid &&
                state.HasRemoteNonce && state.RemoteNonce == nonce &&
                ReferenceEquals(state.RemoteNonceLifetime, lifetime);
        }

        internal bool IsRemoteNonceLifetimeCurrent(CSteamID peer, object token)
        {
            var lifetime = token as RemoteNonceLifetime;
            return lifetime != null &&
                IsRemoteNonceLifetimeCurrent(peer, lifetime.Nonce, lifetime);
        }

        // Stable opaque identity for work retained before RNET owns its bytes.
        // Live preparation is intentionally separate from the passive final
        // proof. First nonce discovery is not a reconnect; replacing a known
        // nonce or removing/recreating a peer retires the previous identity.
        internal object CaptureZoneNavQueueLifetime(CSteamID peer)
        {
            InvalidateGuardedAdmission();
            object session = queueSessionCycle;
            if (!ReferenceEquals(manager.Reliable, this) || !CanOwnPeer(peer)) return null;
            if (!ReferenceEquals(session, queueSessionCycle) || !ReferenceEquals(manager.Reliable, this)) return null;
            PeerState state = GetOrCreatePeer(peer);
            TryStartProbe(state, Time.realtimeSinceStartup);
            if (!ReferenceEquals(session, queueSessionCycle) || !ReferenceEquals(manager.Reliable, this) ||
                !peers.TryGetValue(peer.m_SteamID, out var current) || !ReferenceEquals(state, current) ||
                state.ZoneNavLifetimeInvalid) return null;
            if (state.ZoneNavLifetime == null)
                state.ZoneNavLifetime = new ZoneNavQueueLifetime(session, state);
            return state.ZoneNavLifetime;
        }

        internal bool IsZoneNavQueueLifetimeCurrent(CSteamID peer, object token)
        {
            var lifetime = token as ZoneNavQueueLifetime;
            return lifetime != null && ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(lifetime.Session, queueSessionCycle) &&
                peers.TryGetValue(peer.m_SteamID, out var state) && ReferenceEquals(state, lifetime.State) &&
                !state.ZoneNavLifetimeInvalid && ReferenceEquals(state.ZoneNavLifetime, lifetime);
        }

        public bool IsCurrentRemoteNonce(CSteamID peer, ulong nonce)
        {
            PeerState state;
            ulong advertised;
            return nonce != 0UL &&
                   peers.TryGetValue(peer.m_SteamID, out state) &&
                   state.HasRemoteNonce &&
                   state.RemoteNonce == nonce &&
                   TryGetRemoteCapability(peer, out advertised) &&
                   advertised == nonce;
        }

        public ReliableTransport(SteamP2PManager manager)
        {
            this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        }

        public void BeginLobby(CSteamID newLobbyID)
        {
            InvalidateGuardedAdmission();
            if (newLobbyID == CSteamID.Nil)
            {
                Clear();
                return;
            }

            if (lobbyID == newLobbyID && localNonce != 0)
                return;

            ClearNativeFragmentAssemblies();
            peers.Clear();
            ClearRetiredNonces();
            queueSessionCycle = new object();
            lobbyID = newLobbyID;
            localNonce = CreateNonce();
            forceNativeRoute = ForceNativeRoute;
            CoopMod.Logger.LogInfo($"[RNET] Started transport session for lobby {lobbyID}" +
                (forceNativeRoute
                    ? " (Debug/ForceNativeReliableRoute is on: pairs go native while every member has it on)"
                    : string.Empty));
        }

        public void Clear()
        {
            InvalidateGuardedAdmission();
            queueSessionCycle = new object();
            ClearNativeFragmentAssemblies();
            peers.Clear();
            peerTickSnapshot.Clear();
            ClearRetiredNonces();
            lobbyID = CSteamID.Nil;
            localNonce = 0;
        }

        public void OnPeerEntered(CSteamID peer)
        {
            InvalidateGuardedAdmission();
            if (!CanOwnPeer(peer))
                return;

            PeerState state = GetOrCreatePeer(peer);
            TryStartProbe(state, Time.realtimeSinceStartup);
        }

        public void RemovePeer(CSteamID peer)
        {
            InvalidateGuardedAdmission();
            if (peer != CSteamID.Nil)
            {
                if (peers.TryGetValue(peer.m_SteamID, out PeerState state))
                {
                    ClearNativeFragmentAssembly(state);
                    if (state.HasRemoteNonce)
                        RetireNonce(peer.m_SteamID, state.RemoteNonce);
                }
                peers.Remove(peer.m_SteamID);
            }
        }

        private void RetireNonce(ulong peer, ulong nonce)
        {
            var retired = new RetiredNonce(peer, nonce);
            if (nonce == 0UL || !retiredNonces.Add(retired))
                return;
            retiredNonceOrder.Enqueue(retired);
            while (retiredNonceOrder.Count > MaxRetiredNonces)
                retiredNonces.Remove(retiredNonceOrder.Dequeue());
        }

        private bool IsRetiredNonce(CSteamID peer, ulong nonce)
        {
            return retiredNonces.Count > 0 && retiredNonces.Contains(new RetiredNonce(peer.m_SteamID, nonce));
        }

        private void ClearRetiredNonces()
        {
            retiredNonces.Clear();
            retiredNonceOrder.Clear();
        }

        public ReliableSendDisposition RouteSend(CSteamID peer, byte[] data, int lane)
        {
            return RouteSend(peer, data, lane, out _);
        }

        internal ReliableSendDisposition RouteSend(CSteamID peer, byte[] data,
            int lane, out byte[] preparedData)
            => RouteSend(peer, data, lane, null, out preparedData);

        internal ReliableSendDisposition RouteSend(CSteamID peer, byte[] data,
            int lane, Func<bool> isStillCurrent, out byte[] preparedData)
        {
            preparedData = null;
            InvalidateGuardedAdmission();
            if (peer == CSteamID.Nil || data == null || data.Length == 0 ||
                !IsSupportedLane(lane))
                return ReliableSendDisposition.Rejected;

            // RouteSend is callback-bearing at preparation, membership, and
            // caller-guard boundaries. A nested route may still do its own
            // work, but it replaces this operation identity so the outer
            // candidate cannot be published afterward.
            object operation = new object();
            routeSendOperation = operation;
            CSteamID expectedLobby = lobbyID;
            ulong expectedLocalNonce = localNonce;
            object expectedCycle = queueSessionCycle;
            bool hadPeerState = peers.TryGetValue(peer.m_SteamID,
                out PeerState entryState);
            byte[] ownedInput = (byte[])data.Clone();
            byte[] prepared = null;
            try
            {
                if (!IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, hadPeerState,
                        entryState) ||
                    !manager.TryPrepareWorldApplicationPayload(ownedInput,
                        out prepared) ||
                    prepared == null || prepared.Length == 0 ||
                    prepared.Length > GetMaxMessageBytes(lane) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, hadPeerState,
                        entryState) ||
                    !manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, hadPeerState,
                        entryState))
                    return ReliableSendDisposition.Rejected;

                if (isStillCurrent != null)
                {
                    bool callerCurrent = isStillCurrent();
                    if (!callerCurrent || !IsRouteSendContextCurrent(operation,
                            peer, expectedLobby, expectedLocalNonce,
                            expectedCycle, hadPeerState, entryState) ||
                        !manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                        !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                            expectedLocalNonce, expectedCycle, hadPeerState,
                            entryState))
                        return ReliableSendDisposition.Rejected;
                }

                // Membership is also an extension boundary. Do not create or
                // capture a PeerState until its callback has left the original
                // transport session and peer-map entry intact.
                if (!CanOwnPeer(peer) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, hadPeerState,
                        entryState) ||
                    !manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, hadPeerState,
                        entryState))
                    return ReliableSendDisposition.Rejected;

                PeerState state = GetOrCreatePeer(peer);
                if (!IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, true, state))
                    return ReliableSendDisposition.Rejected;

                float now = Time.realtimeSinceStartup;
                TryStartProbe(state, now);
                if (!IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, true, state) ||
                    !manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, true, state))
                    return ReliableSendDisposition.Rejected;

                if (state.Route == RouteState.Native && state.Pending.Count == 0)
                {
                    preparedData = prepared;
                    return ReliableSendDisposition.Native;
                }

                RouteState expectedRoute = state.Route;
                Queue<PendingMessage> expectedPending = state.Pending;
                int expectedPendingCount = expectedPending.Count;
                int expectedPendingBytes = state.PendingBytes;
                bool directChannel = expectedRoute == RouteState.Channel &&
                    expectedPendingCount == 0;

                // This is the terminal callback before either reliable-channel
                // emission or pending-queue publication. Recheck the captured
                // frame plus exact session, peer, route and queue after it; a
                // true predicate alone cannot adopt a successor. The lane is
                // created only after this last callback, so a refusal cannot
                // leave an empty lane or a numbered tail behind.
                if (isStillCurrent != null)
                {
                    bool callerCurrent = isStillCurrent();
                    if (!callerCurrent)
                        return ReliableSendDisposition.Rejected;
                }
                if (!manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                    !IsRouteSendContextCurrent(operation, peer, expectedLobby,
                        expectedLocalNonce, expectedCycle, true, state) ||
                    state.Route != expectedRoute ||
                    !ReferenceEquals(state.Pending, expectedPending) ||
                    state.Pending.Count != expectedPendingCount ||
                    state.PendingBytes != expectedPendingBytes)
                    return ReliableSendDisposition.Rejected;

                if (directChannel)
                {
                    ReliableLane channel = GetOrCreateLane(state, lane);
                    if (channel == null || !channel.Send(prepared, now))
                        return ReliableSendDisposition.Rejected;
                    preparedData = prepared;
                    return ReliableSendDisposition.Handled;
                }

                if (!EnqueuePending(state, prepared, lane, isStillCurrent))
                    return ReliableSendDisposition.Rejected;

                preparedData = prepared;
                if (state.Route == RouteState.Native)
                    FlushPendingNative(state);
                else if (state.Route == RouteState.Channel)
                    FlushPendingChannel(state, now);

                return ReliableSendDisposition.Handled;
            }
            catch (Exception)
            {
                preparedData = null;
                return ReliableSendDisposition.Rejected;
            }
        }

        private bool IsRouteSendContextCurrent(object operation, CSteamID peer,
            CSteamID expectedLobby, ulong expectedLocalNonce,
            object expectedCycle, bool expectedStatePresent,
            PeerState expectedState)
        {
            if (!ReferenceEquals(routeSendOperation, operation) ||
                !ReferenceEquals(SteamP2PManager.Instance, manager) ||
                !ReferenceEquals(manager.Reliable, this) ||
                !ReferenceEquals(queueSessionCycle, expectedCycle) ||
                lobbyID != expectedLobby || localNonce != expectedLocalNonce ||
                expectedLobby == CSteamID.Nil || expectedLocalNonce == 0)
                return false;

            bool hasCurrentState = peers.TryGetValue(peer.m_SteamID,
                out PeerState currentState);
            if (expectedStatePresent)
                return hasCurrentState && ReferenceEquals(currentState, expectedState) &&
                    currentState.Peer == peer;
            return !hasCurrentState;
        }

        /// <summary>
        /// Reserves the same logical message for every peer as one admission
        /// decision. Nothing is sent while the batch is being admitted: either
        /// every peer receives an owned queue copy, or no peer receives one.
        /// This is used for generation-changing control messages such as
        /// GAME_START, where a partial broadcast would split the lobby.
        /// </summary>
        public bool TryQueueAtomicBatch(
            IList<CSteamID> recipients,
            byte[] data,
            int lane)
        {
            InvalidateGuardedAdmission();
            if (recipients == null || data == null || data.Length == 0 ||
                !IsSupportedLane(lane))
                return false;

            // Own both caller inputs before preparation or membership can call
            // back and mutate the caller's collection or bytes.
            var frozenRecipients = new List<CSteamID>(recipients);
            byte[] frozenInput = (byte[])data.Clone();
            object expectedSession = queueSessionCycle;
            CSteamID expectedLobby = lobbyID;
            ulong expectedNonce = localNonce;
            if (!manager.TryPrepareWorldApplicationPayload(
                    frozenInput, out byte[] preparedCandidate) ||
                preparedCandidate == null || preparedCandidate.Length == 0 ||
                preparedCandidate.Length > GetMaxMessageBytes(lane) ||
                !IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                    expectedNonce))
                return false;
            // Non-world control preparation may return its input array directly.
            // Detach the admitted bytes before any later membership callback.
            byte[] prepared = (byte[])preparedCandidate.Clone();

            var states = new List<PeerState>(frozenRecipients.Count);
            var seen = new HashSet<ulong>();
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < frozenRecipients.Count; i++)
            {
                CSteamID peer = frozenRecipients[i];
                if (!CanOwnPeer(peer) || !seen.Add(peer.m_SteamID) ||
                    !IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                        expectedNonce))
                    return false;

                PeerState state = GetOrCreatePeer(peer);
                TryStartProbe(state, now);
                if (!IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                        expectedNonce) ||
                    !peers.TryGetValue(peer.m_SteamID, out PeerState current) ||
                    !ReferenceEquals(current, state) || current.Peer != peer ||
                    !CanEnqueuePending(state, prepared.Length))
                {
                    CoopMod.Logger.LogWarning(
                        $"[RNET] Atomic batch rejected: pending route queue " +
                        $"full for {PeerName(peer)}");
                    return false;
                }

                states.Add(state);
            }

            if (!IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                    expectedNonce) ||
                !manager.IsPreparedWorldApplicationPayloadCurrent(prepared) ||
                !IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                    expectedNonce))
                return false;
            for (int i = 0; i < states.Count; i++)
            {
                CSteamID peer = frozenRecipients[i];
                if (!IsAtomicBatchSessionCurrent(expectedSession, expectedLobby,
                        expectedNonce) ||
                    !peers.TryGetValue(peer.m_SteamID, out PeerState current) ||
                    !ReferenceEquals(current, states[i]) || current.Peer != peer ||
                    !CanEnqueuePending(current, prepared.Length))
                    return false;
            }

            // No callback may run between this final passive ownership proof and
            // the callback-free publication below.
            for (int i = 0; i < states.Count; i++)
                EnqueuePendingUnchecked(states[i], prepared, lane);

            // Admission is complete, so resolved routes may now dispatch without
            // waiting for another Unity Update. Unknown/probing routes deliberately
            // retain their queued copy until negotiation finishes.
            for (int i = 0; i < states.Count; i++)
            {
                PeerState state = states[i];
                if (state.Route == RouteState.Native)
                    FlushPendingNative(state);
                else if (state.Route == RouteState.Channel)
                    FlushPendingChannel(state, now);
            }
            return true;
        }

        private bool IsAtomicBatchSessionCurrent(object expectedSession,
            CSteamID expectedLobby, ulong expectedNonce)
        {
            return expectedSession != null && ReferenceEquals(queueSessionCycle,
                    expectedSession) &&
                lobbyID == expectedLobby && expectedLobby != CSteamID.Nil &&
                localNonce == expectedNonce && expectedNonce != 0UL &&
                ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(SteamP2PManager.Instance, manager);
        }

        /// <summary>
        /// Admits an owned application-message copy for zero to three remote
        /// peers only after callback-capable route preparation and the caller's
        /// final proof. Publication is callback-free and all-or-none. Unlike the
        /// legacy atomic batch, this never flushes application data immediately;
        /// Tick drains the admitted queues through their ordinary reliable route.
        /// </summary>
        public bool TryQueueGuardedBatch(IList<CSteamID> recipients, byte[] data,
            int lane, Func<bool> isStillCurrent)
        {
            return TryQueueGuardedBatch(recipients, data, lane,
                isStillCurrent, isStillCurrent);
        }

        /// <summary>
        /// Admits an owned application-message copy after the synchronous
        /// producer proof and retains only the message-specific dispatch proof
        /// for a later route flush. The admission proof may be scoped to a
        /// producer invocation and is never evaluated after this method returns.
        /// The dispatch proof must remain valid until the exact queued message is
        /// sent or retired.
        /// </summary>
        public bool TryQueueGuardedBatch(IList<CSteamID> recipients, byte[] data,
            int lane, Func<bool> isStillCurrent,
            Func<bool> isStillCurrentAtDispatch)
        {
            if (guardedAdmissionActive)
            {
                guardedAdmissionInvalidated = true;
                return false;
            }
            if (recipients == null || data == null || data.Length == 0 ||
                isStillCurrent == null || isStillCurrentAtDispatch == null ||
                !IsSupportedLane(lane) ||
                !manager.TryPrepareWorldApplicationPayload(data, out byte[] preparedData) ||
                preparedData == null || preparedData.Length == 0 ||
                preparedData.Length > GetMaxMessageBytes(lane)) return false;

            guardedAdmissionActive = true;
            guardedAdmissionInvalidated = false;
            try
            {
                CSteamID expectedLobby = lobbyID;
                ulong expectedNonce = localNonce;
                object expectedCycle = queueSessionCycle;
                if (!IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;
                int count = recipients.Count;
                if (count < 0 || count > 3) return false;
                // Own both inputs before any membership/capability query. The
                // caller may mutate its original arrays during those callbacks.
                var frozenRecipients = new CSteamID[count];
                var seen = new HashSet<ulong>();
                for (int i = 0; i < count; i++)
                {
                    CSteamID peer = recipients[i];
                    if (peer == CSteamID.Nil || !seen.Add(peer.m_SteamID)) return false;
                    frozenRecipients[i] = peer;
                }
                byte[] frozenData = (byte[])preparedData.Clone();
                if (!IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;

                var states = new PeerState[count];
                float now = Time.realtimeSinceStartup;
                for (int i = 0; i < count; i++)
                {
                    if (!CanOwnPeer(frozenRecipients[i]) ||
                        !IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;
                    states[i] = GetOrCreatePeer(frozenRecipients[i]);
                    TryStartProbe(states[i], now);
                    if (!IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;
                }

                // Preallocate replacement queues, all owned payload copies and
                // the exact prior queue proof before the caller can reenter.
                var prepared = new GuardedQueue[count];
                for (int i = 0; i < count; i++)
                {
                    if (!peers.TryGetValue(frozenRecipients[i].m_SteamID, out var current) ||
                        !ReferenceEquals(current, states[i]) || !CanEnqueuePending(current, frozenData.Length)) return false;
                    prepared[i] = new GuardedQueue(
                        current, frozenData, lane, isStillCurrentAtDispatch);
                }
                if ((!ReferenceEquals(isStillCurrent, isStillCurrentAtDispatch) &&
                     !isStillCurrentAtDispatch()) ||
                    !isStillCurrent() ||
                    !manager.IsPreparedWorldApplicationPayloadCurrent(frozenData) ||
                    !IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;
                for (int i = 0; i < count; i++)
                    if (!peers.TryGetValue(frozenRecipients[i].m_SteamID, out var current) ||
                        !ReferenceEquals(current, states[i]) || current.Peer != frozenRecipients[i] ||
                        !prepared[i].IsCurrent()) return false;
                if (!IsGuardedSessionCurrent(expectedLobby, expectedNonce, expectedCycle)) return false;

                // No callbacks, allocation, native sends, route changes or guard
                // invocations may be inserted into this publication section.
                for (int i = 0; i < count; i++)
                {
                    states[i].Pending = prepared[i].Replacement;
                    states[i].PendingBytes = prepared[i].ReplacementBytes;
                }
                return true;
            }
            catch (Exception) { return false; }
            finally { guardedAdmissionActive = false; }
        }

        private void InvalidateGuardedAdmission()
        {
            if (guardedAdmissionActive) guardedAdmissionInvalidated = true;
        }

        private bool IsGuardedSessionCurrent(CSteamID expectedLobby, ulong expectedNonce, object expectedCycle) =>
            !guardedAdmissionInvalidated && expectedLobby != CSteamID.Nil && expectedNonce != 0 &&
            lobbyID == expectedLobby && localNonce == expectedNonce && ReferenceEquals(queueSessionCycle, expectedCycle) &&
            manager != null && ReferenceEquals(SteamP2PManager.Instance, manager) && ReferenceEquals(manager.Reliable, this);

        private sealed class GuardedQueue
        {
            private readonly PeerState state;
            private readonly Queue<PendingMessage> original;
            private readonly PendingMessage[] items;
            private readonly byte[][] dataReferences, dataCopies;
            private readonly Func<bool>[] lifetimes;
            private readonly int[] lanes;
            private readonly int originalBytes;
            private readonly RouteState route;
            private readonly ulong remoteNonce, localChallenge, remoteChallenge;
            private readonly bool hasRemoteNonce, hasRemoteChallenge, metadataConfirmed;
            public readonly Queue<PendingMessage> Replacement;
            public readonly int ReplacementBytes;

            public GuardedQueue(PeerState state, byte[] data, int lane,
                Func<bool> isStillCurrent)
            {
                this.state = state;
                original = state.Pending;
                originalBytes = state.PendingBytes;
                route = state.Route;
                remoteNonce = state.RemoteNonce; hasRemoteNonce = state.HasRemoteNonce;
                localChallenge = state.LocalChallenge;
                remoteChallenge = state.RemoteChallenge; hasRemoteChallenge = state.HasRemoteChallenge;
                metadataConfirmed = state.MetadataConfirmed;
                items = original.ToArray();
                dataReferences = new byte[items.Length][];
                dataCopies = new byte[items.Length][];
                lifetimes = new Func<bool>[items.Length];
                lanes = new int[items.Length];
                Replacement = new Queue<PendingMessage>(items.Length + 1);
                int actualBytes = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    if (item == null || item.Data == null || item.Data.Length == 0 ||
                        !IsSupportedLane(item.Lane) || item.Data.Length > GetMaxMessageBytes(item.Lane) ||
                        actualBytes > MaxPendingBytes - item.Data.Length)
                        throw new InvalidOperationException("Invalid retained reliable queue.");
                    lanes[i] = item.Lane;
                    lifetimes[i] = item.IsStillCurrent;
                    dataReferences[i] = item.Data;
                    dataCopies[i] = (byte[])item.Data.Clone();
                    actualBytes += item.Data.Length;
                    Replacement.Enqueue(item);
                }
                if (actualBytes != originalBytes || !CanEnqueuePending(state, data.Length))
                    throw new InvalidOperationException("Reliable queue capacity changed.");
                Replacement.Enqueue(new PendingMessage
                {
                    Lane = lane,
                    Data = (byte[])data.Clone(),
                    IsStillCurrent = isStillCurrent
                });
                ReplacementBytes = originalBytes + data.Length;
            }

            public bool IsCurrent()
            {
                if (!ReferenceEquals(state.Pending, original) || state.PendingBytes != originalBytes ||
                    original.Count != items.Length || state.Route != route || state.RemoteNonce != remoteNonce ||
                    state.HasRemoteNonce != hasRemoteNonce || state.LocalChallenge != localChallenge ||
                    state.RemoteChallenge != remoteChallenge || state.HasRemoteChallenge != hasRemoteChallenge ||
                    state.MetadataConfirmed != metadataConfirmed || !CanEnqueuePending(state, ReplacementBytes - originalBytes)) return false;
                int i = 0;
                foreach (PendingMessage item in original)
                {
                    if (!ReferenceEquals(item, items[i]) || item.Lane != lanes[i] ||
                        !ReferenceEquals(item.IsStillCurrent, lifetimes[i]) ||
                        !ReferenceEquals(item.Data, dataReferences[i]) || item.Data.Length != dataCopies[i].Length) return false;
                    for (int j = 0; j < item.Data.Length; j++) if (item.Data[j] != dataCopies[i][j]) return false;
                    i++;
                }
                return true;
            }
        }

        /// <summary>
        /// Called only for packets whose opcode/lane is known to use native reliable delivery.
        /// Normal native-unreliable gameplay packets must bypass this method.
        /// </summary>
        public bool AcceptNativeInbound(CSteamID peer)
        {
            InvalidateGuardedAdmission();
            if (lobbyID == CSteamID.Nil || manager.IsPeerReleased(peer) || !manager.IsCurrentLobbyMember(peer))
                return false;

            PeerState state = GetOrCreatePeer(peer);
            if (!state.HasRemoteNonce)
                RefreshProbeMetadata(state);
            if (IsInitiatingNativeFallback(state))
            {
                // While a fallback we started is negotiated, the peer sends natively
                // only once its route has locked native: on our FALLBACK_COMMIT, or
                // at its own deadline before our request reached it. Its traffic is
                // therefore delivered while we wait, so a lost or late
                // acknowledgement must not cost a message. Our own route stays
                // undecided until FALLBACK_COMMIT_ACK (or a bound fragment), so a
                // native packet that was no commit after all (a straggler of an
                // earlier incarnation) cannot split the pair.
                return true;
            }
            if (state.Route == RouteState.Channel ||
                (state.Route == RouteState.Probing &&
                 (state.HandshakeObserved || state.FallbackPending)))
            {
                CoopMod.Logger.LogWarning($"[RNET] Dropped mixed native-reliable packet from {PeerName(peer)}");
                return false;
            }

            if (state.Route == RouteState.Unknown || state.Route == RouteState.Probing)
                LockNative(state, "received native reliable traffic");

            return true;
        }

        public bool HandleRawIncoming(CSteamID sender, byte[] data, int length)
        {
            InvalidateGuardedAdmission();
            if (data == null || length < 1)
                return false;

            byte tag = data[0];
            if (tag != TagEnvelope && tag != TagAck)
                return false;

            // A recognized transport tag is always consumed, including malformed/stale frames.
            if (lobbyID == CSteamID.Nil || localNonce == 0 ||
                manager.IsPeerReleased(sender) || !manager.IsCurrentLobbyMember(sender))
                return true;

            if (tag == TagEnvelope)
                HandleEnvelope(sender, data, length);
            else
                HandleAck(sender, data, length);
            return true;
        }

        public void Tick()
        {
            InvalidateGuardedAdmission();
            if (lobbyID == CSteamID.Nil || peers.Count == 0)
                return;

            float now = Time.realtimeSinceStartup;
            peerTickSnapshot.Clear();
            peerTickSnapshot.AddRange(peers.Values);
            for (int i = 0; i < peerTickSnapshot.Count; i++)
            {
                PeerState state = peerTickSnapshot[i];
                if (!peers.ContainsKey(state.Peer.m_SteamID))
                    continue;

                ExpireNativeFragmentAssembly(state, now);

                if (state.Route == RouteState.Unknown)
                {
                    TryStartProbe(state, now);
                    if (state.Route == RouteState.Unknown && now >= state.NativeDecisionAt)
                        LockNative(state, "no compatible capability received");
                }

                if (state.Route == RouteState.Probing)
                {
                    RefreshProbeMetadata(state);
                    // A unanimous session is eligible for native, but waits through
                    // the ordinary probe window so an incoming HELLO from a member
                    // with an incomplete roster can keep the pair on the channel.
                    // Unknown or mixed consent starts the normal handshake now.
                    ForcedPairDecision forced = DecideForcedPair(state, now, true);
                    // A handshake this side already answered is not abandoned: the
                    // peer may be committing its channel on that answer. The pair
                    // takes the ordinary route for the rest of the session.
                    if (forced == ForcedPairDecision.Native &&
                        (state.OrdinaryHandshakeStarted || state.HandshakeObserved || state.HasRemoteChallenge ||
                         state.FallbackPending || state.FallbackResponsePending || state.FallbackCommitPending))
                    {
                        state.ForcedPathLeft = true;
                        forced = ForcedPairDecision.Normal;
                    }
                    if (forced == ForcedPairDecision.Native)
                    {
                        if (now >= state.NativeDecisionAt)
                            LockNative(state,
                                "forced by Debug/ForceNativeReliableRoute", force: true);
                        continue;
                    }
                    if (!state.HandshakeObserved && !state.FallbackPending && now >= state.NativeDecisionAt)
                    {
                        state.FallbackPending = true;
                        state.FallbackInitiated = true;
                        state.OrdinaryHandshakeStarted = true;
                        state.ForcedPathLeft = true;
                        state.NextFallbackAt = 0f;
                        CoopMod.Logger.LogInfo($"[RNET] Negotiating native fallback with {PeerName(state.Peer)}");
                    }
                    if (state.FallbackPending)
                    {
                        if (state.FallbackCommitPending && now >= state.FallbackCommitExpiresAt)
                        {
                            // The responder may have forgotten our challenge after prolonged
                            // loss. Return to REQUEST so both sides rebuild the fallback exchange.
                            state.FallbackCommitPending = false;
                            state.RemoteFallbackChallenge = 0;
                            state.NextFallbackAt = 0f;
                        }
                        if (state.FallbackResponsePending && !state.FallbackInitiated &&
                            !state.FallbackCommitPending && now >= state.FallbackResponseExpiresAt)
                        {
                            ClearFallback(state);
                            state.NativeDecisionAt = now + NativeDecisionDelay;
                            continue;
                        }
                        if (now >= state.NextFallbackAt)
                        {
                            state.NextFallbackAt = now + HelloInterval;
                            if (state.FallbackCommitPending)
                                SendControl(state, KindFallbackCommit);
                            else if (state.FallbackInitiated)
                                SendControl(state, KindFallbackRequest);
                        }
                        continue;
                    }
                    if (state.HasRemoteNonce && state.MetadataConfirmed && now >= state.NextHelloAt)
                    {
                        state.NextHelloAt = now + HelloInterval;
                        if (SendControl(state, KindHello))
                        {
                            state.OrdinaryHandshakeStarted = true;
                            state.ForcedPathLeft = true;
                        }
                    }
                }
                else if (state.Route == RouteState.Native)
                {
                    FlushPendingNative(state);
                }
                else if (state.Route == RouteState.Channel)
                {
                    FlushPendingChannel(state, now);
                    TickChannel(state, now);
                }
            }
        }

        private void HandleEnvelope(CSteamID sender, byte[] data, int length)
        {
            if (length < EnvelopeHeaderBytes || data[1] != WireVersion)
                return;

            byte kind = data[2];
            int lane = data[3];
            ulong sourceNonce = BitConverter.ToUInt64(data, 4);
            ulong targetNonce = BitConverter.ToUInt64(data, 12);
            ulong session = BitConverter.ToUInt64(data, 20);
            if (sourceNonce == 0 || targetNonce != localNonce)
                return;
            if (kind == KindHello && length != HelloBytes)
                return;
            if (kind == KindHelloAck && length != HelloAckBytes)
                return;
            if (kind == KindCommit && length != CommitBytes)
                return;
            if ((kind == KindFallbackRequest || kind == KindFallbackCommit ||
                 kind == KindFallbackCommitAck) && length != FallbackBytes)
                return;
            if (kind == KindFallbackAck && length != FallbackAckBytes)
                return;
            if (kind == KindData && (length <= DataHeaderBytes ||
                length > DataHeaderBytes + FragmentPayloadBytes || data[32] > 1))
                return;
            if (kind == KindNativeFragment &&
                (length <= NativeFragmentHeaderBytes ||
                 length > WorldApplicationTransportLimits.MaxNativeFragmentWireBytes))
                return;
            if (kind == KindNativeFragmentAbort &&
                length != NativeFragmentAbortHeaderBytes)
                return;
            if (kind != KindHello && kind != KindHelloAck &&
                kind != KindCommit && kind != KindFallbackRequest &&
                kind != KindFallbackAck && kind != KindFallbackCommit &&
                kind != KindFallbackCommitAck && kind != KindData &&
                kind != KindNativeFragment && kind != KindNativeFragmentAbort)
                return;
            if ((kind == KindData || kind == KindNativeFragment ||
                 kind == KindNativeFragmentAbort) && !IsSupportedLane(lane))
                return;

            object receiveCycle = queueSessionCycle;
            CSteamID receiveLobby = lobbyID;
            ulong receiveLocalNonce = localNonce;
            PeerState state = GetOrCreatePeer(sender);

            bool metadataMatches = RemoteMetadataMatches(sender, sourceNonce);
            bool nativeFragmentKind = kind == KindNativeFragment ||
                kind == KindNativeFragmentAbort;
            if (nativeFragmentKind && !IsNativeFragmentReceiveContextCurrent(
                    sender, state, receiveCycle, receiveLobby, receiveLocalNonce))
                return;

            if (!metadataMatches)
            {
                // A released incarnation's frame still targets this unchanged local
                // nonce after the peer came back, also when it came back without the
                // transport and publishes no member data at all. It is no evidence of
                // anything and must not hold the route in probing or bind the old
                // nonce. A nonce the member data still advertises is the current
                // incarnation's (an admission rolled back and resumed keeps its
                // process), so only an unconfirmed frame is matched here.
                if (IsRetiredNonce(sender, sourceNonce))
                    return;
                // A native fragment is evidence of the native route, never of a
                // handshake: it must not mark the peer as probing us, which would
                // make this side drop the peer's native traffic as mixed and wait
                // for a handshake that never comes. The fragment itself is dropped.
                if (nativeFragmentKind)
                    return;
                // A frame targeting this fresh local nonce is v3 evidence. Prevent a native
                // timeout while Steam member data catches up, but do not trust its payload yet.
                if (state.Route == RouteState.Unknown)
                    state.Route = RouteState.Probing;
                state.HandshakeObserved = true;
                if (!state.HasRemoteNonce)
                {
                    SetRemoteNonce(state, sourceNonce);
                }
                return;
            }

            state.MetadataConfirmed = true;
            if (!BindRemoteNonce(state, sourceNonce))
                return;
            if (nativeFragmentKind)
            {
                if (session != ComputeBaseSession(sender, sourceNonce, 0) ||
                    !IsNativeFragmentReceiveContextCurrent(sender, state,
                        receiveCycle, receiveLobby, receiveLocalNonce))
                    return;
                HandleNativeFragmentEnvelope(state, data, length, kind, lane,
                    sourceNonce, targetNonce, session, receiveCycle,
                    receiveLobby, receiveLocalNonce);
                return;
            }
            if (kind == KindHello || kind == KindHelloAck || kind == KindCommit ||
                kind == KindFallbackRequest || kind == KindFallbackAck ||
                kind == KindFallbackCommit || kind == KindFallbackCommitAck)
            {
                if (lane != 0 || session != ComputeBaseSession(sender, sourceNonce, 0))
                    return;

                if (kind == KindFallbackRequest)
                {
                    ulong requestChallenge = BitConverter.ToUInt64(data, 28);
                    if (requestChallenge == 0 || state.Route == RouteState.Channel)
                        return;
                    state.FallbackPending = true;
                    state.FallbackResponsePending = true;
                    state.OrdinaryHandshakeStarted = true;
                    state.ForcedPathLeft = true;
                    state.RemoteFallbackChallenge = requestChallenge;
                    state.FallbackResponseExpiresAt = Time.realtimeSinceStartup + FallbackResponderLifetime;
                    SendControl(state, KindFallbackAck);
                    return;
                }

                if (kind == KindFallbackAck)
                {
                    ulong echoedChallenge = BitConverter.ToUInt64(data, 28);
                    ulong sourceChallenge = BitConverter.ToUInt64(data, 36);
                    if (!state.FallbackInitiated || echoedChallenge != state.LocalChallenge ||
                        sourceChallenge == 0 ||
                        state.Route == RouteState.Channel)
                        return;
                    state.FallbackPending = true;
                    state.FallbackCommitPending = true;
                    state.RemoteFallbackChallenge = sourceChallenge;
                    state.FallbackCommitExpiresAt = Time.realtimeSinceStartup + FallbackCommitPhase;
                    state.NextFallbackAt = 0f;
                    SendControl(state, KindFallbackCommit);
                    return;
                }

                if (kind == KindFallbackCommit)
                {
                    ulong echoedChallenge = BitConverter.ToUInt64(data, 28);
                    if ((!state.FallbackResponsePending && state.Route != RouteState.Native) ||
                        echoedChallenge != state.LocalChallenge || state.Route == RouteState.Channel)
                        return;
                    SendControl(state, KindFallbackCommitAck);
                    LockNative(state, "native fallback committed by peer", force: true);
                    return;
                }

                if (kind == KindFallbackCommitAck)
                {
                    ulong commitAckChallenge = BitConverter.ToUInt64(data, 28);
                    if (!state.FallbackCommitPending || commitAckChallenge != state.LocalChallenge ||
                        state.Route == RouteState.Channel)
                        return;
                    LockNative(state, "native fallback commit acknowledged", force: true);
                    return;
                }

                // Normal channel controls never mix with fallback negotiation.
                // A unanimous native candidate still answers an ordinary HELLO
                // before its decision window ends, because the peer may have
                // started the handshake while its lobby roster was incomplete.
                ForcedPairDecision forced = DecideForcedPair(state,
                    Time.realtimeSinceStartup, false);
                if (forced == ForcedPairDecision.Native && state.Route != RouteState.Native &&
                    !state.NativeRouteCommitted)
                {
                    // This control proves the peer already took the ordinary
                    // route. Answer it and keep the pair ordinary even though this
                    // observer had unanimous data locally.
                    state.ForcedPathLeft = true;
                    forced = ForcedPairDecision.Normal;
                }
                if (forced != ForcedPairDecision.Normal ||
                    state.Route == RouteState.Native || state.FallbackPending)
                    return;

                state.HandshakeObserved = true;
                if (kind == KindHello)
                {
                    ulong challenge = BitConverter.ToUInt64(data, 28);
                    if (challenge == 0)
                        return;
                    if (state.Route == RouteState.Channel)
                    {
                        if (state.HasRemoteChallenge && state.RemoteChallenge == challenge)
                            SendControl(state, KindHelloAck);
                        return;
                    }

                    state.RemoteChallenge = challenge;
                    state.HasRemoteChallenge = true;
                    state.Route = RouteState.Probing;
                    SendControl(state, KindHelloAck);
                    return;
                }

                if (kind == KindHelloAck)
                {
                    ulong echoedChallenge = BitConverter.ToUInt64(data, 28);
                    ulong sourceChallenge = BitConverter.ToUInt64(data, 36);
                    if (echoedChallenge != state.LocalChallenge || sourceChallenge == 0)
                        return;
                    if (state.HasRemoteChallenge && state.RemoteChallenge != sourceChallenge &&
                        state.Route == RouteState.Channel)
                        return;

                    state.RemoteChallenge = sourceChallenge;
                    state.HasRemoteChallenge = true;
                    SendControl(state, KindCommit);
                    CommitChannel(state, "challenge response received");
                    return;
                }

                ulong echoedCommitChallenge = BitConverter.ToUInt64(data, 28);
                if (echoedCommitChallenge != state.LocalChallenge || !state.HasRemoteChallenge)
                    return;
                if (state.Route == RouteState.Channel)
                    return;

                state.Route = RouteState.Probing;
                CommitChannel(state, "challenge commit received");
                return;
            }

            if (state.Route == RouteState.Native || state.FallbackPending)
                return;
            if (!state.HasRemoteChallenge || session != ComputeChannelSession(state, lane))
                return;
            if (state.Route == RouteState.Unknown || state.Route == RouteState.Probing)
                CommitChannel(state, "valid DATA received");
            if (state.Route != RouteState.Channel)
                return;

            uint sequence = BitConverter.ToUInt32(data, 28);
            bool more = data[32] != 0;
            state.LastAuthenticatedReceiveAt = Time.realtimeSinceStartup;
            ReliableLane channel = GetOrCreateLane(state, lane);
            channel?.HandleData(sequence, more, data, DataHeaderBytes, length - DataHeaderBytes,
                Time.realtimeSinceStartup);
        }

        private void HandleAck(CSteamID sender, byte[] data, int length)
        {
            if (length != AckBytes || data[1] != WireVersion)
                return;

            int lane = data[2];
            if (!IsSupportedLane(lane))
                return;
            ulong sourceNonce = BitConverter.ToUInt64(data, 3);
            ulong targetNonce = BitConverter.ToUInt64(data, 11);
            ulong session = BitConverter.ToUInt64(data, 19);
            uint ackThrough = BitConverter.ToUInt32(data, 27);
            if (sourceNonce == 0 || targetNonce != localNonce ||
                !RemoteMetadataMatches(sender, sourceNonce) ||
                session == 0)
            {
                return;
            }

            PeerState state = GetOrCreatePeer(sender);
            state.MetadataConfirmed = true;
            if (state.Route == RouteState.Native || !BindRemoteNonce(state, sourceNonce))
                return;
            if (!state.HasRemoteChallenge || session != ComputeChannelSession(state, lane))
                return;
            state.HandshakeObserved = true;
            if (state.Route == RouteState.Unknown || state.Route == RouteState.Probing)
                CommitChannel(state, "valid ACK received");

            if (state.Route == RouteState.Channel && state.Lanes.TryGetValue(lane, out ReliableLane channel))
            {
                if (channel.HandleAck(ackThrough, Time.realtimeSinceStartup))
                    state.LastAuthenticatedReceiveAt = Time.realtimeSinceStartup;
            }
        }

        private PeerState GetOrCreatePeer(CSteamID peer)
        {
            if (peers.TryGetValue(peer.m_SteamID, out PeerState state))
                return state;

            float now = Time.realtimeSinceStartup;
            state = new PeerState
            {
                Peer = peer,
                Route = RouteState.Unknown,
                LocalChallenge = CreateNonce(),
                NativeDecisionAt = now + NativeDecisionDelay,
                NextHelloAt = now
            };
            peers[peer.m_SteamID] = state;
            return state;
        }

        private bool CanOwnPeer(CSteamID peer)
        {
            return lobbyID != CSteamID.Nil && localNonce != 0 && peer != CSteamID.Nil &&
                   peer != SteamUser.GetSteamID() && !manager.IsPeerReleased(peer) &&
                   manager.IsCurrentLobbyMember(peer);
        }

        private void TryStartProbe(PeerState state, float now)
        {
            if (state.Route != RouteState.Unknown)
                return;

            if (!TryGetRemoteCapability(state.Peer, out ulong nonce))
                return;

            if (state.HasRemoteNonce && state.RemoteNonce != nonce) state.ZoneNavLifetime = null;
            SetRemoteNonce(state, nonce);
            state.MetadataConfirmed = true;
            state.Route = RouteState.Probing;
            state.NativeDecisionAt = now + NativeDecisionDelay;
            state.NextHelloAt = now;
            CoopMod.Logger.LogInfo($"[RNET] Probing reliable transport with {PeerName(state.Peer)}");
        }

        private void RefreshProbeMetadata(PeerState state)
        {
            if (!TryGetRemoteCapability(state.Peer, out ulong nonce))
                return;

            if (!state.HasRemoteNonce)
            {
                SetRemoteNonce(state, nonce);
                state.MetadataConfirmed = true;
            }
            else if (state.RemoteNonce != nonce)
            {
                if (!state.MetadataConfirmed || state.Route == RouteState.Probing)
                {
                    state.ZoneNavLifetime = null;
                    SetRemoteNonce(state, nonce);
                    state.MetadataConfirmed = true;
                    state.HasRemoteChallenge = false;
                    state.HandshakeObserved = false;
                    ClearFallback(state);
                    state.NativeDecisionAt = Time.realtimeSinceStartup + NativeDecisionDelay;
                }
                else
                {
                    state.ZoneNavLifetimeInvalid = true;
                    state.RemoteNonceLifetime = null;
                    // Do not overwrite an established session. A changed nonce means the old
                    // peer lifecycle should have been removed before a fresh state is created.
                    CoopMod.Logger.LogWarning($"[RNET] Ignored nonce change for {PeerName(state.Peer)}");
                }
            }
            else
            {
                state.MetadataConfirmed = true;
            }
        }

        private enum ForcedPairDecision
        {
            /// <summary>Behave as a session without the setting.</summary>
            Normal,
            /// <summary>Every member advertises the setting: native is eligible after the ordinary probe window.</summary>
            Native,
        }

        private enum ForcedSession
        {
            Off,
            AllOn,
            Unknown
        }

        /// <summary>
        /// Whether every other member of a non-empty, completely enumerated lobby
        /// explicitly advertises the setting. Missing data is not consent: an
        /// absent flag with no capability is unknown, while a visible capability
        /// without the flag is an opt-out. The flag is published before capability.
        /// Only read while this session is forced.
        /// </summary>
        private ForcedSession ReadForcedSession()
        {
            if (!forceNativeRoute || lobbyID == CSteamID.Nil)
                return ForcedSession.Off;

            CSteamID self = SteamUser.GetSteamID();
            int count = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            if (self == CSteamID.Nil || count < 2)
                return ForcedSession.Unknown;

            bool unknown = false;
            bool sawSelf = false;
            var seen = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (member == CSteamID.Nil || !seen.Add(member.m_SteamID))
                    return ForcedSession.Unknown;
                if (member == self)
                {
                    sawSelf = true;
                    continue;
                }
                if (string.Equals(
                        SteamMatchmaking.GetLobbyMemberData(lobbyID, member, ForceNativeKey),
                        ForceNativeValue, StringComparison.Ordinal))
                    continue;
                if (string.IsNullOrEmpty(
                        SteamMatchmaking.GetLobbyMemberData(lobbyID, member, CapabilityKey)))
                {
                    unknown = true;
                    continue;
                }
                return ForcedSession.Off;
            }
            return !sawSelf || unknown ? ForcedSession.Unknown : ForcedSession.AllOn;
        }

        /// <summary>
        /// What a forced session does with one peer right now. Missing or mixed
        /// consent takes the ordinary route immediately. If unanimous consent
        /// arrives before either side starts a handshake, the pair can still take
        /// the native route. Once a handshake starts or a route settles, later
        /// member data cannot switch it. <paramref name="settle"/> records a
        /// known opt-out (the receive path only looks).
        /// </summary>
        private ForcedPairDecision DecideForcedPair(PeerState state, float now, bool settle)
        {
            if (!forceNativeRoute || state.ForcedPathLeft)
                return ForcedPairDecision.Normal;
            switch (ReadForcedSession())
            {
                case ForcedSession.AllOn:
                    return ForcedPairDecision.Native;
                case ForcedSession.Unknown:
                    return ForcedPairDecision.Normal;
                default:
                    if (settle)
                        state.ForcedPathLeft = true;
                    return ForcedPairDecision.Normal;
            }
        }

        private bool TryGetRemoteCapability(CSteamID peer, out ulong nonce)
        {
            nonce = 0;
            if (lobbyID == CSteamID.Nil || !manager.IsCurrentLobbyMember(peer))
                return false;

            string capability = SteamMatchmaking.GetLobbyMemberData(lobbyID, peer, CapabilityKey);
            string nonceText = SteamMatchmaking.GetLobbyMemberData(lobbyID, peer, NonceKey);
            return string.Equals(capability, CapabilityValue, StringComparison.Ordinal) &&
                   ulong.TryParse(nonceText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out nonce) &&
                   nonce != 0;
        }

        private bool RemoteMetadataMatches(CSteamID peer, ulong nonce)
        {
            return TryGetRemoteCapability(peer, out ulong advertised) && advertised == nonce;
        }

        private bool BindRemoteNonce(PeerState state, ulong nonce)
        {
            if (state.HasRemoteNonce)
            {
                if (state.RemoteNonce != nonce)
                {
                    state.ZoneNavLifetimeInvalid = true;
                    state.RemoteNonceLifetime = null;
                    ClearNativeFragmentAssembly(state);
                }
                return state.RemoteNonce == nonce;
            }
            SetRemoteNonce(state, nonce);
            return true;
        }

        private static void SetRemoteNonce(PeerState state, ulong nonce)
        {
            if (!state.HasRemoteNonce || state.RemoteNonce != nonce)
                state.RemoteNonceLifetime = null;
            state.RemoteNonce = nonce;
            state.HasRemoteNonce = true;
        }

        /// <summary>
        /// This end started the native fallback with the peer and has not
        /// committed it yet, whichever phase the exchange is in.
        /// </summary>
        private static bool IsInitiatingNativeFallback(PeerState state)
        {
            return state.Route == RouteState.Probing && state.FallbackInitiated && state.FallbackPending;
        }

        private static void ClearFallback(PeerState state)
        {
            state.FallbackPending = false;
            state.NativeRouteCommitted = false;
            state.FallbackInitiated = false;
            state.FallbackCommitPending = false;
            state.FallbackResponsePending = false;
            state.RemoteFallbackChallenge = 0;
            state.NextFallbackAt = 0f;
            state.FallbackResponseExpiresAt = 0f;
            state.FallbackCommitExpiresAt = 0f;
        }

        private void CommitChannel(PeerState state, string reason)
        {
            if (state.Route == RouteState.Native || state.Route == RouteState.Channel || !state.HasRemoteNonce)
                return;

            state.Route = RouteState.Channel;
            state.NextHeartbeatAt = 0f;
            state.DegradedWarned = false;
            CoopMod.Logger.LogInfo($"[RNET] Reliable channel committed with {PeerName(state.Peer)} ({reason})");
            FlushPendingChannel(state, Time.realtimeSinceStartup);
        }

        private void LockNative(PeerState state, string reason, bool force = false)
        {
            if (state.Route == RouteState.Channel || state.Route == RouteState.Native ||
                (!force && state.Route == RouteState.Probing && state.HandshakeObserved))
            {
                return;
            }

            state.Route = RouteState.Native;
            state.NativeRouteCommitted = true;
            CoopMod.Logger.LogInfo($"[RNET] Using native reliable with {PeerName(state.Peer)} ({reason})");
            FlushPendingNative(state);
        }

        private bool EnqueuePending(PeerState state, byte[] data, int lane,
            Func<bool> isStillCurrent = null)
        {
            if (!CanEnqueuePending(state, data.Length))
            {
                CoopMod.Logger.LogWarning($"[RNET] Pending route queue full for {PeerName(state.Peer)}");
                return false;
            }

            EnqueuePendingUnchecked(state, data, lane, isStillCurrent);
            return true;
        }

        private static bool CanEnqueuePending(PeerState state, int byteCount)
        {
            return state != null && byteCount > 0 &&
                   byteCount <= MaxPendingBytes &&
                   state.Pending.Count < MaxPendingMessages &&
                   state.PendingBytes <= MaxPendingBytes - byteCount;
        }

        private static void EnqueuePendingUnchecked(
            PeerState state,
            byte[] data,
            int lane,
            Func<bool> isStillCurrent = null)
        {
            var copy = new byte[data.Length];
            Buffer.BlockCopy(data, 0, copy, 0, data.Length);
            state.Pending.Enqueue(new PendingMessage
            {
                Lane = lane,
                Data = copy,
                IsStillCurrent = isStillCurrent
            });
            state.PendingBytes += copy.Length;
        }

        private void FlushPendingNative(PeerState state)
        {
            float now = Time.realtimeSinceStartup;
            if (now < state.NextNativeFlushAt)
                return;

            while (state.Route == RouteState.Native && state.Pending.Count > 0)
            {
                object expectedSession = queueSessionCycle;
                Queue<PendingMessage> expectedQueue = state.Pending;
                RouteState expectedRoute = state.Route;
                PendingMessage next = state.Pending.Peek();
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                bool callerCurrent = TryEvaluatePendingGuard(next);
                // The lifetime predicate is arbitrary caller code. It may
                // clear this queue or replace the peer/session even when it
                // returns true, so validate its exact owner/head on both
                // outcomes before the manager can admit the packet.
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                if (!callerCurrent)
                {
                    // The predicate is callback-bearing. Remove only the exact
                    // head that was checked; a replacement queue is left for its
                    // own owner. Exceptions are a revoked guard as well.
                    state.Pending.Dequeue();
                    state.PendingBytes -= next.Data.Length;
                    state.NextNativeFlushAt = 0f;
                    continue;
                }

                Func<bool> admissionCurrent = () => IsPendingHeadCurrent(state,
                    expectedSession, expectedRoute, expectedQueue, next);
                bool accepted = manager.SendNativeReliableFromTransport(
                    state.Peer, next.Data, next.Lane, next.IsStillCurrent,
                    admissionCurrent, out bool permanentlyStale);
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                if (accepted)
                {
                    state.Pending.Dequeue();
                    state.PendingBytes -= next.Data.Length;
                    state.NextNativeFlushAt = 0f;
                    continue;
                }

                bool retryCurrent = TryEvaluatePendingGuard(next);
                // This is a second callback after the native admission failed.
                // It can itself replace the queue while returning true/false;
                // only the exact originally checked head may be retired.
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                if (permanentlyStale || !retryCurrent)
                {
                    state.Pending.Dequeue();
                    state.PendingBytes -= next.Data.Length;
                    state.NextNativeFlushAt = 0f;
                    continue;
                }

                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                state.NextNativeFlushAt = now + NativeFlushRetryDelay;
                return;
            }
        }

        private void FlushPendingChannel(PeerState state, float now)
        {
            while (state.Route == RouteState.Channel && state.Pending.Count > 0)
            {
                object expectedSession = queueSessionCycle;
                Queue<PendingMessage> expectedQueue = state.Pending;
                RouteState expectedRoute = state.Route;
                PendingMessage next = state.Pending.Peek();
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                bool callerCurrent = TryEvaluatePendingGuard(next);
                // A true predicate can still replace its pending queue or peer
                // owner. Do not create a lane or number an old message until its
                // exact session/route/queue/head has been revalidated.
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                if (!callerCurrent)
                {
                    state.Pending.Dequeue();
                    state.PendingBytes -= next.Data.Length;
                    continue;
                }
                ReliableLane channel = GetOrCreateLane(state, next.Lane);
                if (channel == null || !channel.Send(next.Data, now))
                {
                    if (!IsPendingHeadCurrent(state, expectedSession,
                            expectedRoute, expectedQueue, next))
                        return;
                    return;
                }

                // ReliableLane.Send numbers the complete message before it
                // pumps wire callbacks. Once numbered, consume this exact head
                // even if a callback revokes its lifetime; dropping it later
                // would leave a reliable-lane sequence gap.
                if (!IsPendingHeadCurrent(state, expectedSession, expectedRoute,
                        expectedQueue, next))
                    return;
                state.Pending.Dequeue();
                state.PendingBytes -= next.Data.Length;
            }
        }

        private bool IsPendingHeadCurrent(PeerState state, object expectedSession,
            RouteState expectedRoute, Queue<PendingMessage> expectedQueue,
            PendingMessage expectedHead)
        {
            return expectedHead != null && lobbyID != CSteamID.Nil &&
                localNonce != 0UL && ReferenceEquals(queueSessionCycle,
                    expectedSession) && ReferenceEquals(SteamP2PManager.Instance,
                    manager) && ReferenceEquals(manager.Reliable, this) &&
                state != null && state.Route == expectedRoute &&
                peers.TryGetValue(state.Peer.m_SteamID, out PeerState current) &&
                ReferenceEquals(current, state) && current.Peer == state.Peer &&
                ReferenceEquals(state.Pending, expectedQueue) &&
                expectedQueue.Count > 0 &&
                ReferenceEquals(expectedQueue.Peek(), expectedHead);
        }

        private static bool TryEvaluatePendingGuard(PendingMessage message)
        {
            return IsCallerCurrent(message?.IsStillCurrent);
        }

        private static bool IsCallerCurrent(Func<bool> callback)
        {
            if (callback == null) return true;
            try { return callback(); }
            catch (Exception) { return false; }
        }

        private ReliableLane GetOrCreateLane(PeerState state, int lane)
        {
            if (!IsSupportedLane(lane))
                return null;
            if (state.Lanes.TryGetValue(lane, out ReliableLane channel))
                return channel;

            channel = new ReliableLane(
                lane,
                GetMaxMessageBytes(lane),
                (wire, kind, repeated, opcode) => SendWire(state.Peer, wire, kind, repeated, opcode),
                message => Deliver(state.Peer, message, lane),
                () => BuildAck(state, lane));
            channel.FinalizeDataWire = wire =>
            {
                WriteUInt64(wire, 4, localNonce);
                WriteUInt64(wire, 12, state.RemoteNonce);
                WriteUInt64(wire, 20, ComputeChannelSession(state, lane));
            };
            state.Lanes[lane] = channel;
            return channel;
        }

        private void TickChannel(PeerState state, float now)
        {
            foreach (ReliableLane channel in state.Lanes.Values)
                channel.Tick(now);

            if (now >= state.NextHeartbeatAt)
            {
                state.NextHeartbeatAt = now + HeartbeatInterval;
                ReliableLane control = GetOrCreateLane(state, 0);
                control?.Send(new[] { (byte)Op.Heartbeat }, now);
            }

            bool stalled = IsDeliveryStalled(state, now);
            float lastRaw = manager.GetLastPacketRealtimeFrom(state.Peer);
            bool peerFresh = lastRaw > 0f && now - lastRaw <= RawPeerFreshWindow;
            if (stalled && peerFresh && !state.DegradedWarned)
            {
                state.DegradedWarned = true;
                string name = PeerName(state.Peer);
                CoopMod.Logger.LogWarning($"[RNET] Reliable delivery to {name} is stalled; retained packets continue retransmitting");
                NetworkDiagnostics.RecordError("RNET", $"reliable delivery to {name} stalled");
            }
            else if (!stalled)
            {
                state.DegradedWarned = false;
            }
        }

        private static bool IsDeliveryStalled(PeerState state, float now)
        {
            foreach (ReliableLane channel in state.Lanes.Values)
            {
                if (channel.HasPending && now - channel.LastAckProgressAt > DegradedWarningAfter)
                    return true;
            }

            return false;
        }

        private bool SendControl(PeerState state, byte kind)
        {
            if (!state.HasRemoteNonce)
                return false;

            int length;
            if (kind == KindHello)
                length = HelloBytes;
            else if (kind == KindHelloAck)
                length = HelloAckBytes;
            else if (kind == KindCommit)
                length = CommitBytes;
            else if (kind == KindFallbackAck)
                length = FallbackAckBytes;
            else if (kind == KindFallbackRequest || kind == KindFallbackCommit ||
                     kind == KindFallbackCommitAck)
                length = FallbackBytes;
            else
                return false;

            if ((kind == KindHelloAck || kind == KindCommit) && !state.HasRemoteChallenge)
                return false;
            if (kind == KindFallbackAck && state.RemoteFallbackChallenge == 0)
                return false;
            if ((kind == KindFallbackCommit || kind == KindFallbackCommitAck) &&
                state.RemoteFallbackChallenge == 0)
                return false;

            var wire = new byte[length];
            wire[0] = TagEnvelope;
            wire[1] = WireVersion;
            wire[2] = kind;
            wire[3] = 0;
            WriteUInt64(wire, 4, localNonce);
            WriteUInt64(wire, 12, state.RemoteNonce);
            WriteUInt64(wire, 20, ComputeBaseSession(state.Peer, state.RemoteNonce, 0));
            if (kind == KindHello)
            {
                WriteUInt64(wire, 28, state.LocalChallenge);
            }
            else if (kind == KindHelloAck)
            {
                WriteUInt64(wire, 28, state.RemoteChallenge);
                WriteUInt64(wire, 36, state.LocalChallenge);
            }
            else if (kind == KindCommit)
            {
                WriteUInt64(wire, 28, state.RemoteChallenge);
            }
            else if (kind == KindFallbackRequest)
            {
                WriteUInt64(wire, 28, state.LocalChallenge);
            }
            else if (kind == KindFallbackAck)
            {
                WriteUInt64(wire, 28, state.RemoteFallbackChallenge);
                WriteUInt64(wire, 36, state.LocalChallenge);
            }
            else
            {
                WriteUInt64(wire, 28, state.RemoteFallbackChallenge);
            }
            return SendWire(state.Peer, wire);
        }

        private byte[] BuildAck(PeerState state, int lane)
        {
            if (!state.HasRemoteNonce)
                return null;
            var wire = new byte[AckBytes];
            wire[0] = TagAck;
            wire[1] = WireVersion;
            wire[2] = (byte)lane;
            WriteUInt64(wire, 3, localNonce);
            WriteUInt64(wire, 11, state.RemoteNonce);
            WriteUInt64(wire, 19, ComputeChannelSession(state, lane));
            return wire;
        }

        private bool SendWire(CSteamID peer, byte[] wire, int trafficKind = -1, bool repeated = false,
            int faultOpcode = NetworkFaultPlan.NoOpcode)
        {
            if (wire == null || wire.Length == 0)
                return false;
            if (ChaosDropRate > 0f && ChaosRng.NextDouble() < ChaosDropRate)
            {
                manager.RecordSimulatedWireDrop(peer, wire, trafficKind);
                return true;
            }
            return manager.SendRawDatagram(peer, wire, trafficKind, repeated, faultOpcode);
        }

        private void Deliver(CSteamID peer, byte[] message, int lane)
        {
            if (lobbyID == CSteamID.Nil ||
                !peers.TryGetValue(peer.m_SteamID, out PeerState state) ||
                state.Route != RouteState.Channel ||
                !manager.IsCurrentLobbyMember(peer))
            {
                return;
            }

            try
            {
                manager.DispatchReassembledMessage(peer, message, lane);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[RNET] Reassembled message handler failed for {PeerName(peer)}: {ex}");
                NetworkDiagnostics.RecordError("RNET", ex.Message);
            }
        }

        private ulong ComputeBaseSession(CSteamID peer, ulong remoteNonce, int lane)
        {
            return ComputeSession(peer, remoteNonce, 0, 0, lane, includeChallenges: false);
        }

        private ulong ComputeChannelSession(PeerState state, int lane)
        {
            return ComputeSession(
                state.Peer,
                state.RemoteNonce,
                state.LocalChallenge,
                state.RemoteChallenge,
                lane,
                includeChallenges: true);
        }

        private ulong ComputeSession(CSteamID peer, ulong remoteNonce, ulong localChallenge,
            ulong remoteChallenge, int lane, bool includeChallenges)
        {
            ulong localID = SteamUser.GetSteamID().m_SteamID;
            ulong remoteID = peer.m_SteamID;
            ulong hash = 14695981039346656037UL;
            Hash(ref hash, WireVersion);
            Hash(ref hash, lobbyID.m_SteamID);
            if (localID < remoteID)
            {
                Hash(ref hash, localID);
                Hash(ref hash, localNonce);
                if (includeChallenges)
                    Hash(ref hash, localChallenge);
                Hash(ref hash, remoteID);
                Hash(ref hash, remoteNonce);
                if (includeChallenges)
                    Hash(ref hash, remoteChallenge);
            }
            else
            {
                Hash(ref hash, remoteID);
                Hash(ref hash, remoteNonce);
                if (includeChallenges)
                    Hash(ref hash, remoteChallenge);
                Hash(ref hash, localID);
                Hash(ref hash, localNonce);
                if (includeChallenges)
                    Hash(ref hash, localChallenge);
            }
            Hash(ref hash, (ulong)(byte)lane);
            return hash == 0 ? 1UL : hash;
        }

        private static void Hash(ref ulong hash, ulong value)
        {
            unchecked
            {
                for (int i = 0; i < 8; i++)
                {
                    hash ^= (byte)(value >> (i * 8));
                    hash *= 1099511628211UL;
                }
            }
        }

        private static ulong CreateNonce()
        {
            var bytes = new byte[8];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                do
                {
                    rng.GetBytes(bytes);
                } while (BitConverter.ToUInt64(bytes, 0) == 0);
            }
            return BitConverter.ToUInt64(bytes, 0);
        }

        private static void WriteUInt64(byte[] destination, int offset, ulong value)
        {
            destination[offset] = (byte)value;
            destination[offset + 1] = (byte)(value >> 8);
            destination[offset + 2] = (byte)(value >> 16);
            destination[offset + 3] = (byte)(value >> 24);
            destination[offset + 4] = (byte)(value >> 32);
            destination[offset + 5] = (byte)(value >> 40);
            destination[offset + 6] = (byte)(value >> 48);
            destination[offset + 7] = (byte)(value >> 56);
        }

        private static void WriteUInt32(byte[] destination, int offset, uint value)
        {
            destination[offset] = (byte)value;
            destination[offset + 1] = (byte)(value >> 8);
            destination[offset + 2] = (byte)(value >> 16);
            destination[offset + 3] = (byte)(value >> 24);
        }

        private static string PeerName(CSteamID peer)
        {
            string name = SteamFriends.GetFriendPersonaName(peer);
            return string.IsNullOrEmpty(name) ? peer.ToString() : name;
        }

        private static bool IsSupportedLane(int lane)
        {
            return lane == 0 || lane == 1;
        }

        private static int GetMaxMessageBytes(int lane)
        {
            return lane == 1 ? MaxLobbyLaneMessageBytes : MaxLogicalMessageBytes;
        }

        private sealed class ReliableLane
        {
            private const int SendWindow = 96;
            private const int MaxBufferedFragments = 16384;
            private const int MaxBufferedBytes = 16 * 1024 * 1024;
            private const int MaxReorderFragments = 512;
            private const int MaxReorderBytes = 2 * 1024 * 1024;
            private const uint MaxSequenceDistance = 4096;
            private const float AckDelay = 0.03f;
            private const float SendFailureRetry = 0.05f;
            private const float MinRto = 0.2f;
            private const float MaxRto = 3f;
            // Steam sends are synchronous enough that releasing or retrying the whole
            // 96-fragment window in one Update can consume an entire frame.
            private const int MaxDataSendAttemptsPerFrame = 16;

            private sealed class OutFragment
            {
                public uint Sequence;
                public byte[] Wire;
                public float FirstSentAt;
                public float NextAttemptAt;
                public int SuccessfulAttempts;
                public int TrafficKind;
                // The opcode of the message the fragment was cut from, so a
                // developer fault plan can tell bulk payload from control.
                public int FaultOpcode;
                public bool Attempted;
            }

            private sealed class InFragment
            {
                public bool More;
                public byte[] Payload;
            }

            private readonly int lane;
            private readonly int maxLogicalMessageBytes;
            private readonly Func<byte[], int, bool, int, bool> rawSend;
            private readonly Action<byte[]> deliver;
            private readonly Func<byte[]> ackFactory;
            private readonly Queue<OutFragment> sendQueue = new Queue<OutFragment>();
            private readonly SortedDictionary<uint, OutFragment> unacked = new SortedDictionary<uint, OutFragment>();
            private readonly Dictionary<uint, InFragment> reorder = new Dictionary<uint, InFragment>();
            private readonly List<byte> assembly = new List<byte>();
            private readonly List<byte[]> completedMessages = new List<byte[]>();
            private readonly List<uint> acknowledgedSequences = new List<uint>();
            private uint sendSequence;
            private uint receiveNext;
            private int bufferedSendBytes;
            private int reorderBytes;
            private bool discardingOversizedMessage;
            private bool ackDue;
            private float ackAt;
            private bool hasHighestSent;
            private uint highestSent;
            private float smoothedRtt;
            private float rttVariance;
            private float rto = 0.35f;
            private int sendAttemptFrame = -1;
            private int sendAttemptsThisFrame;

            public bool HasPending => sendQueue.Count > 0 || unacked.Count > 0;
            public float LastAckProgressAt { get; private set; }

            public ReliableLane(int lane, int maxLogicalMessageBytes, Func<byte[], int, bool, int, bool> rawSend,
                Action<byte[]> deliver, Func<byte[]> ackFactory)
            {
                this.lane = lane;
                this.maxLogicalMessageBytes = maxLogicalMessageBytes;
                this.rawSend = rawSend;
                this.deliver = deliver;
                this.ackFactory = ackFactory;
                LastAckProgressAt = Time.realtimeSinceStartup;
            }

            public bool Send(byte[] payload, float now)
            {
                if (payload == null || payload.Length == 0 || payload.Length > maxLogicalMessageBytes)
                    return false;

                int fragmentCount = (payload.Length + FragmentPayloadBytes - 1) / FragmentPayloadBytes;
                int wireBytes = payload.Length + fragmentCount * DataHeaderBytes;
                if (fragmentCount > MaxBufferedFragments ||
                    sendQueue.Count + unacked.Count > MaxBufferedFragments - fragmentCount ||
                    bufferedSendBytes > MaxBufferedBytes - wireBytes ||
                    sendSequence > uint.MaxValue - (uint)fragmentCount)
                {
                    return false;
                }

                // Classification comes from the original local message, never
                // from arbitrary continuation-fragment bytes.
                int trafficKind = NetworkTrafficCounters.ClassifyApplication(lane, payload, payload.Length);
                int faultOpcode = NetworkFaultPlan.LogicalOpcode(payload, payload.Length);
                int offset = 0;
                while (offset < payload.Length)
                {
                    int count = Math.Min(FragmentPayloadBytes, payload.Length - offset);
                    bool more = offset + count < payload.Length;
                    uint sequence = sendSequence++;
                    var wire = new byte[DataHeaderBytes + count];
                    wire[0] = TagEnvelope;
                    wire[1] = WireVersion;
                    wire[2] = KindData;
                    wire[3] = (byte)lane;
                    // Nonce/session fields are filled by the outer transport before first send.
                    // The delegate below receives the finalized frame through FinalizeDataWire.
                    WriteUInt32(wire, 28, sequence);
                    wire[32] = more ? (byte)1 : (byte)0;
                    Buffer.BlockCopy(payload, offset, wire, DataHeaderBytes, count);
                    sendQueue.Enqueue(new OutFragment { Sequence = sequence, Wire = wire,
                        NextAttemptAt = now, TrafficKind = trafficKind, FaultOpcode = faultOpcode });
                    bufferedSendBytes += wire.Length;
                    offset += count;
                }

                Pump(now);
                return true;
            }

            public void HandleData(uint sequence, bool more, byte[] wire, int payloadOffset,
                int payloadLength, float now)
            {
                if (payloadLength < 0 || payloadLength > FragmentPayloadBytes)
                    return;

                completedMessages.Clear();
                if (sequence < receiveNext)
                {
                    ScheduleAck(now);
                }
                else if (sequence == receiveNext)
                {
                    Consume(sequence, more, wire, payloadOffset, payloadLength, completedMessages, now);
                    while (reorder.TryGetValue(receiveNext, out InFragment next))
                    {
                        reorder.Remove(receiveNext);
                        reorderBytes -= next.Payload.Length;
                        ConsumeBuffered(next, completedMessages, now);
                    }
                }
                else
                {
                    uint distance = sequence - receiveNext;
                    if (distance <= MaxSequenceDistance &&
                        reorder.Count < MaxReorderFragments &&
                        !reorder.ContainsKey(sequence) &&
                        reorderBytes <= MaxReorderBytes - payloadLength)
                    {
                        var copy = new byte[payloadLength];
                        Buffer.BlockCopy(wire, payloadOffset, copy, 0, payloadLength);
                        reorder[sequence] = new InFragment { More = more, Payload = copy };
                        reorderBytes += copy.Length;
                    }
                    ScheduleAck(now);
                }

                for (int i = 0; i < completedMessages.Count; i++)
                {
                    try
                    {
                        deliver(completedMessages[i]);
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogError($"[RNET] Lane {lane} delivery callback failed: {ex}");
                    }
                }
                completedMessages.Clear();
            }

            public bool HandleAck(uint ackThrough, float now)
            {
                if (!hasHighestSent || ackThrough > highestSent)
                    return false;

                acknowledgedSequences.Clear();
                foreach (KeyValuePair<uint, OutFragment> pair in unacked)
                {
                    if (pair.Key > ackThrough)
                        break;
                    // A cumulative ACK cannot legitimately cover a fragment that this
                    // process has never successfully handed to Steam.
                    if (pair.Value.SuccessfulAttempts == 0)
                        return false;
                    acknowledgedSequences.Add(pair.Key);
                }

                if (acknowledgedSequences.Count == 0)
                    return true;

                for (int i = 0; i < acknowledgedSequences.Count; i++)
                {
                    uint sequence = acknowledgedSequences[i];
                    OutFragment fragment = unacked[sequence];
                    if (fragment.SuccessfulAttempts == 1 && fragment.FirstSentAt > 0f)
                        UpdateRto(now - fragment.FirstSentAt);
                    bufferedSendBytes -= fragment.Wire.Length;
                    unacked.Remove(sequence);
                }
                LastAckProgressAt = now;
                Pump(now);
                return true;
            }

            public void Tick(float now)
            {
                Pump(now);
                foreach (OutFragment fragment in unacked.Values)
                {
                    if (now >= fragment.NextAttemptAt)
                        TrySend(fragment, now);
                }

                if (ackDue && now >= ackAt && receiveNext > 0)
                    TrySendAck(now);
            }

            private void Pump(float now)
            {
                if (unacked.Count == 0 && sendQueue.Count > 0)
                    LastAckProgressAt = now;

                while (sendQueue.Count > 0 && unacked.Count < SendWindow)
                {
                    OutFragment fragment = sendQueue.Dequeue();
                    unacked[fragment.Sequence] = fragment;
                    TrySend(fragment, now);
                }
            }

            private void TrySend(OutFragment fragment, float now)
            {
                int frame = Time.frameCount;
                if (sendAttemptFrame != frame)
                {
                    sendAttemptFrame = frame;
                    sendAttemptsThisFrame = 0;
                }
                if (sendAttemptsThisFrame >= MaxDataSendAttemptsPerFrame)
                    return;
                sendAttemptsThisFrame++;

                FinalizeDataWire?.Invoke(fragment.Wire);

                bool repeated = fragment.Attempted;
                fragment.Attempted = true;
                bool sent = rawSend(fragment.Wire, fragment.TrafficKind, repeated, fragment.FaultOpcode);
                if (!sent)
                {
                    fragment.NextAttemptAt = now + SendFailureRetry;
                    return;
                }

                if (fragment.SuccessfulAttempts == 0)
                    fragment.FirstSentAt = now;
                fragment.SuccessfulAttempts++;
                hasHighestSent = true;
                if (fragment.Sequence > highestSent)
                    highestSent = fragment.Sequence;
                int exponent = Math.Min(3, Math.Max(0, fragment.SuccessfulAttempts - 1));
                fragment.NextAttemptAt = now + Math.Min(MaxRto, rto * (1 << exponent));
            }

            private void Consume(uint sequence, bool more, byte[] wire, int payloadOffset,
                int payloadLength, List<byte[]> completed, float now)
            {
                var payload = new byte[payloadLength];
                Buffer.BlockCopy(wire, payloadOffset, payload, 0, payloadLength);
                receiveNext = sequence + 1;
                ApplyFragment(more, payload, completed);
                ScheduleAck(now);
            }

            private void ConsumeBuffered(InFragment fragment, List<byte[]> completed, float now)
            {
                receiveNext++;
                ApplyFragment(fragment.More, fragment.Payload, completed);
                ScheduleAck(now);
            }

            private void ApplyFragment(bool more, byte[] payload, List<byte[]> completed)
            {
                if (discardingOversizedMessage)
                {
                    if (!more)
                        discardingOversizedMessage = false;
                    return;
                }

                if (assembly.Count > maxLogicalMessageBytes - payload.Length)
                {
                    assembly.Clear();
                    discardingOversizedMessage = more;
                    return;
                }

                assembly.AddRange(payload);
                if (!more)
                {
                    if (assembly.Count > 0)
                        completed.Add(assembly.ToArray());
                    assembly.Clear();
                }
            }

            private void ScheduleAck(float now)
            {
                if (!ackDue)
                    ackAt = now + AckDelay;
                ackDue = true;
            }

            private void TrySendAck(float now)
            {
                byte[] ack = ackFactory();
                if (ack == null)
                    return;
                WriteUInt32(ack, 27, receiveNext - 1);
                if (rawSend(ack, -1, false, NetworkFaultPlan.NoOpcode))
                {
                    ackDue = false;
                }
                else
                {
                    ackAt = now + SendFailureRetry;
                }
            }

            private void UpdateRto(float sample)
            {
                sample = Math.Max(0.001f, sample);
                if (smoothedRtt == 0f)
                {
                    smoothedRtt = sample;
                    rttVariance = sample * 0.5f;
                }
                else
                {
                    rttVariance = 0.75f * rttVariance + 0.25f * Math.Abs(smoothedRtt - sample);
                    smoothedRtt = 0.875f * smoothedRtt + 0.125f * sample;
                }
                rto = Math.Max(MinRto, Math.Min(MaxRto, smoothedRtt + 4f * rttVariance));
            }

            public Action<byte[]> FinalizeDataWire { private get; set; }
        }
    }
}
