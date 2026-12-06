using System;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    public sealed partial class ReliableTransport
    {
        private const int NativeFragmentAbortHeaderBytes = EnvelopeHeaderBytes + sizeof(ulong);
        // The world-generation envelope's version-2 layout: opcode, version,
        // lobby, host, session epoch, world generation, sender nonce and the
        // inner length. It repeats WorldGenerationEnvelopeCodec so this file
        // stays linkable without the codec; LobbyBootstrapTests links both and
        // fails when they differ.
        private const byte NativeWorldEnvelopeVersion = 2;
        private const int NativeWorldEnvelopeHeaderBytes =
            1 + 1 + 5 * sizeof(ulong) + sizeof(int);
        private const int NativeWorldEnvelopeInnerLengthOffset =
            NativeWorldEnvelopeHeaderBytes - sizeof(int);
        private const int MaxNativeFragmentAssemblies = 3;
        private const float NativeFragmentAssemblyLifetimeSeconds = 60f;

        private int nativeFragmentAssemblyCount;
        private long nativeFragmentAssemblyBytes;

        private sealed class NativeFragmentAssembly
        {
            public ulong MessageId;
            public int Lane;
            public int TotalBytes;
            public ushort FragmentCount;
            public ulong WorldGenerationId;
            public byte[] Bytes;
            public bool[] Received;
            public int ReceivedCount;
            public float ExpiresAt;
        }

        internal sealed class NativeFragmentSendToken
        {
            internal readonly CSteamID Peer;
            internal readonly object State;
            internal readonly object SessionCycle;
            internal readonly CSteamID Lobby;
            internal readonly ulong LocalNonce;
            internal readonly ulong RemoteNonce;
            internal readonly ulong TransportSession;
            internal readonly ulong MessageId;
            internal readonly int Lane;
            internal readonly ulong WorldGenerationId;
            internal readonly byte[] Data;
            internal readonly ushort FragmentCount;

            internal NativeFragmentSendToken(CSteamID peer, object state,
                object sessionCycle, CSteamID lobby, ulong localNonce,
                ulong remoteNonce, ulong transportSession, ulong messageId,
                int lane, ulong worldGenerationId, byte[] data,
                ushort fragmentCount)
            {
                Peer = peer;
                State = state;
                SessionCycle = sessionCycle;
                Lobby = lobby;
                LocalNonce = localNonce;
                RemoteNonce = remoteNonce;
                TransportSession = transportSession;
                MessageId = messageId;
                Lane = lane;
                WorldGenerationId = worldGenerationId;
                Data = data;
                FragmentCount = fragmentCount;
            }
        }

        internal bool TryCaptureNativeFragmentSendToken(CSteamID peer,
            byte[] data, int lane, Func<bool> isStillCurrent,
            out object token)
        {
            token = null;
            if (data == null || data.Length <=
                    WorldApplicationTransportLimits.MaxNativeReliablePacketBytes ||
                data.Length > GetMaxMessageBytes(lane) || !IsSupportedLane(lane) ||
                lobbyID == CSteamID.Nil || localNonce == 0 ||
                !ReferenceEquals(manager.Reliable, this) ||
                !manager.IsPreparedWorldApplicationPayloadCurrent(data) ||
                !IsCallerCurrent(isStillCurrent) ||
                !peers.TryGetValue(peer.m_SteamID, out PeerState state) ||
                state.Peer != peer || state.Route != RouteState.Native ||
                !state.MetadataConfirmed || !state.HasRemoteNonce ||
                state.RemoteNonce == 0 || !state.NativeRouteCommitted ||
                state.ZoneNavLifetimeInvalid ||
                state.NextNativeFragmentMessageId == ulong.MaxValue)
                return false;

            if (!TryGetNativeFragmentWorldGeneration(data,
                    out ulong worldGenerationId))
                return false;

            object capturedCycle = queueSessionCycle;
            CSteamID capturedLobby = lobbyID;
            ulong capturedLocalNonce = localNonce;
            ulong capturedRemoteNonce = state.RemoteNonce;
            ulong messageId = state.NextNativeFragmentMessageId + 1;
            ulong transportSession = ComputeBaseSession(peer,
                capturedRemoteNonce, 0);
            int fragmentCount = (data.Length + NativeFragmentPayloadBytes - 1) /
                NativeFragmentPayloadBytes;
            if (fragmentCount <= 0 || fragmentCount > ushort.MaxValue)
                return false;

            if (!TryGetRemoteCapability(peer, out ulong advertisedNonce) ||
                advertisedNonce != capturedRemoteNonce ||
                !IsNativeFragmentSendSessionCurrent(peer, state, capturedCycle,
                    capturedLobby, capturedLocalNonce, capturedRemoteNonce,
                    transportSession, data, worldGenerationId) ||
                !IsCallerCurrent(isStillCurrent) ||
                !IsNativeFragmentSendSessionCurrent(peer, state, capturedCycle,
                    capturedLobby, capturedLocalNonce, capturedRemoteNonce,
                    transportSession, data, worldGenerationId))
                return false;

            var captured = new NativeFragmentSendToken(peer, state, capturedCycle,
                capturedLobby, capturedLocalNonce, capturedRemoteNonce,
                transportSession, messageId, lane, worldGenerationId, data,
                (ushort)fragmentCount);
            token = captured;
            return IsNativeFragmentSendSessionCurrent(peer, state,
                capturedCycle, capturedLobby, capturedLocalNonce,
                capturedRemoteNonce, transportSession, data,
                worldGenerationId) &&
                IsCallerCurrent(isStillCurrent) &&
                IsNativeFragmentSendSessionCurrent(peer, state,
                    capturedCycle, capturedLobby, capturedLocalNonce,
                    capturedRemoteNonce, transportSession, data,
                    worldGenerationId);
        }

        internal bool CommitNativeFragmentSendToken(
            object opaqueToken, byte[] data)
        {
            NativeFragmentSendToken token = opaqueToken as NativeFragmentSendToken;
            PeerState state = token?.State as PeerState;
            if (token == null || state == null || token.Data != data ||
                state.NextNativeFragmentMessageId == ulong.MaxValue ||
                state.NextNativeFragmentMessageId + 1 != token.MessageId ||
                !IsNativeFragmentSendTokenReadyToCommitPassive(token, data))
                return false;
            state.NextNativeFragmentMessageId = token.MessageId;
            return true;
        }

        private bool IsNativeFragmentSendTokenReadyToCommitPassive(
            NativeFragmentSendToken token, byte[] data)
        {
            PeerState state = token?.State as PeerState;
            return token != null && data != null &&
                ReferenceEquals(token.Data, data) && data.Length >
                    WorldApplicationTransportLimits.MaxNativeReliablePacketBytes &&
                data.Length <= GetMaxMessageBytes(token.Lane) &&
                ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(queueSessionCycle, token.SessionCycle) &&
                lobbyID == token.Lobby && token.Lobby != CSteamID.Nil &&
                localNonce == token.LocalNonce && token.LocalNonce != 0 &&
                state != null && state.Peer == token.Peer &&
                state.Route == RouteState.Native && state.MetadataConfirmed &&
                state.HasRemoteNonce && state.RemoteNonce == token.RemoteNonce &&
                state.NativeRouteCommitted && !state.ZoneNavLifetimeInvalid &&
                peers.TryGetValue(token.Peer.m_SteamID, out PeerState current) &&
                ReferenceEquals(current, state) &&
                TryGetNativeFragmentWorldGeneration(data,
                    out ulong currentWorldGenerationId) &&
                currentWorldGenerationId == token.WorldGenerationId;
        }

        internal int GetNativeFragmentCount(object opaqueToken)
        {
            NativeFragmentSendToken token = opaqueToken as NativeFragmentSendToken;
            return token == null ? 0 : token.FragmentCount;
        }

        internal bool IsNativeFragmentSendTokenCurrent(
            object opaqueToken, byte[] data,
            Func<bool> isStillCurrent)
        {
            NativeFragmentSendToken token = opaqueToken as NativeFragmentSendToken;
            if (!IsNativeFragmentSendTokenCurrentPassive(token, data) ||
                !IsCallerCurrent(isStillCurrent))
                return false;

            bool metadataMatches = TryGetRemoteCapability(token.Peer,
                out ulong advertisedNonce) && advertisedNonce == token.RemoteNonce;
            return metadataMatches &&
                IsNativeFragmentSendTokenCurrentPassive(token, data) &&
                IsCallerCurrent(isStillCurrent) &&
                IsNativeFragmentSendTokenCurrentPassive(token, data);
        }

        internal bool TryBuildNativeFragment(object opaqueToken,
            byte[] data, int fragmentIndex, out byte[] wire)
        {
            wire = null;
            NativeFragmentSendToken token = opaqueToken as NativeFragmentSendToken;
            if (!IsNativeFragmentSendTokenCurrentPassive(token, data) ||
                fragmentIndex < 0 || fragmentIndex >= token.FragmentCount)
                return false;

            int offset = fragmentIndex * NativeFragmentPayloadBytes;
            int payloadLength = Math.Min(NativeFragmentPayloadBytes,
                data.Length - offset);
            if (payloadLength <= 0 || payloadLength > NativeFragmentPayloadBytes)
                return false;

            var candidate = new byte[NativeFragmentHeaderBytes + payloadLength];
            WriteNativeFragmentBase(candidate, KindNativeFragment,
                token.Lane, token.LocalNonce, token.RemoteNonce,
                token.TransportSession);
            WriteUInt64(candidate, EnvelopeHeaderBytes, token.MessageId);
            WriteUInt32(candidate, EnvelopeHeaderBytes + 8,
                (uint)data.Length);
            WriteUInt16(candidate, EnvelopeHeaderBytes + 12,
                (ushort)fragmentIndex);
            WriteUInt16(candidate, EnvelopeHeaderBytes + 14,
                token.FragmentCount);
            WriteUInt64(candidate, EnvelopeHeaderBytes + 16,
                token.WorldGenerationId);
            Buffer.BlockCopy(data, offset, candidate, NativeFragmentHeaderBytes,
                payloadLength);
            if (candidate.Length > WorldApplicationTransportLimits.MaxNativeFragmentWireBytes)
                return false;
            wire = candidate;
            return true;
        }

        internal bool TryBuildNativeFragmentAbort(object opaqueToken,
            byte[] data, out byte[] wire)
        {
            wire = null;
            NativeFragmentSendToken token = opaqueToken as NativeFragmentSendToken;
            if (!IsNativeFragmentTransportSessionCurrent(token, data))
                return false;

            var candidate = new byte[NativeFragmentAbortHeaderBytes];
            WriteNativeFragmentBase(candidate, KindNativeFragmentAbort,
                token.Lane, token.LocalNonce, token.RemoteNonce,
                token.TransportSession);
            WriteUInt64(candidate, EnvelopeHeaderBytes, token.MessageId);
            wire = candidate;
            return true;
        }

        private bool IsNativeFragmentSendTokenCurrentPassive(
            NativeFragmentSendToken token, byte[] data)
        {
            PeerState state = token?.State as PeerState;
            return token != null && data != null &&
                ReferenceEquals(token.Data, data) && data.Length >
                    WorldApplicationTransportLimits.MaxNativeReliablePacketBytes &&
                data.Length <= GetMaxMessageBytes(token.Lane) &&
                ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(queueSessionCycle, token.SessionCycle) &&
                lobbyID == token.Lobby && token.Lobby != CSteamID.Nil &&
                localNonce == token.LocalNonce && token.LocalNonce != 0 &&
                state != null && state.Peer == token.Peer &&
                state.Route == RouteState.Native && state.MetadataConfirmed &&
                state.HasRemoteNonce && state.RemoteNonce == token.RemoteNonce &&
                (state.NextNativeFragmentMessageId >= token.MessageId ||
                 (state.NextNativeFragmentMessageId != ulong.MaxValue &&
                  state.NextNativeFragmentMessageId + 1 == token.MessageId)) &&
                state.NativeRouteCommitted && !state.ZoneNavLifetimeInvalid &&
                peers.TryGetValue(token.Peer.m_SteamID, out PeerState current) &&
                ReferenceEquals(current, state) &&
                ComputeBaseSession(token.Peer, token.RemoteNonce, 0) ==
                    token.TransportSession &&
                manager.IsPreparedWorldApplicationPayloadCurrent(data) &&
                TryGetNativeFragmentWorldGeneration(data,
                    out ulong currentWorldGenerationId) &&
                currentWorldGenerationId == token.WorldGenerationId;
        }

        private bool IsNativeFragmentSendSessionCurrent(
            NativeFragmentSendToken token, byte[] data)
        {
            PeerState state = token?.State as PeerState;
            if (state == null || !IsNativeFragmentSendSessionCurrent(token.Peer, state,
                    token.SessionCycle, token.Lobby, token.LocalNonce,
                    token.RemoteNonce, token.TransportSession, data,
                    token.WorldGenerationId))
                return false;

            bool metadataMatches = TryGetRemoteCapability(token.Peer,
                out ulong advertisedNonce) && advertisedNonce == token.RemoteNonce;
            return metadataMatches &&
                IsNativeFragmentSendSessionCurrent(token.Peer, state,
                    token.SessionCycle, token.Lobby, token.LocalNonce,
                    token.RemoteNonce, token.TransportSession, data,
                    token.WorldGenerationId);
        }

        private bool IsNativeFragmentTransportSessionCurrent(
            NativeFragmentSendToken token, byte[] data)
        {
            PeerState state = token?.State as PeerState;
            if (token == null || data == null || !ReferenceEquals(token.Data, data) ||
                state == null || !IsNativeFragmentTransportSessionCurrent(token.Peer, state,
                    token.SessionCycle, token.Lobby, token.LocalNonce,
                    token.RemoteNonce, token.TransportSession))
                return false;

            bool metadataMatches = TryGetRemoteCapability(token.Peer,
                out ulong advertisedNonce) && advertisedNonce == token.RemoteNonce;
            return metadataMatches &&
                IsNativeFragmentTransportSessionCurrent(token.Peer, state,
                    token.SessionCycle, token.Lobby, token.LocalNonce,
                    token.RemoteNonce, token.TransportSession);
        }

        private bool IsNativeFragmentTransportSessionCurrent(CSteamID peer,
            PeerState state, object sessionCycle, CSteamID lobby,
            ulong local, ulong remote, ulong transportSession)
        {
            return ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(queueSessionCycle, sessionCycle) &&
                lobbyID == lobby && lobby != CSteamID.Nil && localNonce == local &&
                local != 0 && peers.TryGetValue(peer.m_SteamID,
                    out PeerState current) && ReferenceEquals(current, state) &&
                state.Peer == peer && state.Route == RouteState.Native &&
                state.MetadataConfirmed && state.HasRemoteNonce &&
                state.RemoteNonce == remote && remote != 0 &&
                state.NativeRouteCommitted && !state.ZoneNavLifetimeInvalid &&
                ComputeBaseSession(peer, remote, 0) == transportSession;
        }

        private bool IsNativeFragmentSendSessionCurrent(CSteamID peer,
            PeerState state, object sessionCycle, CSteamID lobby,
            ulong local, ulong remote, ulong transportSession, byte[] data,
            ulong worldGenerationId)
        {
            return data != null && ReferenceEquals(manager.Reliable, this) &&
                ReferenceEquals(queueSessionCycle, sessionCycle) &&
                lobbyID == lobby && lobby != CSteamID.Nil && localNonce == local &&
                local != 0 && peers.TryGetValue(peer.m_SteamID,
                    out PeerState current) && ReferenceEquals(current, state) &&
                state.Peer == peer && state.Route == RouteState.Native &&
                state.MetadataConfirmed && state.HasRemoteNonce &&
                state.RemoteNonce == remote && remote != 0 &&
                state.NativeRouteCommitted && !state.ZoneNavLifetimeInvalid &&
                ComputeBaseSession(peer, remote, 0) == transportSession &&
                manager.IsPreparedWorldApplicationPayloadCurrent(data) &&
                TryGetNativeFragmentWorldGeneration(data,
                    out ulong currentWorldGenerationId) &&
                currentWorldGenerationId == worldGenerationId;
        }

        private bool TryGetNativeFragmentWorldGeneration(byte[] data,
            out ulong worldGenerationId)
        {
            worldGenerationId = 0;
            if (data == null || data.Length == 0)
                return false;

            if (data[0] != (byte)Op.WorldGenerationEnvelope)
                return !WorldMessageScopePolicy.IsWorldGenerationMessage((Op)data[0]);

            if (data.Length < NativeWorldEnvelopeHeaderBytes + 1 ||
                data[1] != NativeWorldEnvelopeVersion || ReadUInt64(data, 2) == 0 ||
                ReadUInt64(data, 10) == 0 || ReadUInt64(data, 18) == 0 ||
                (worldGenerationId = ReadUInt64(data, 26)) == 0 ||
                ReadUInt32(data, NativeWorldEnvelopeInnerLengthOffset) == 0 ||
                ReadUInt32(data, NativeWorldEnvelopeInnerLengthOffset) !=
                    data.Length - NativeWorldEnvelopeHeaderBytes ||
                !WorldMessageScopePolicy.IsWorldGenerationMessage(
                    (Op)data[NativeWorldEnvelopeHeaderBytes]))
                return false;
            return data.Length <= MaxLogicalMessageBytes;
        }

        private bool IsNativeFragmentReceiveContextCurrent(CSteamID sender,
            PeerState state, object sessionCycle, CSteamID lobby,
            ulong localNonceAtEntry)
        {
            if (!IsNativeFragmentReceiveContextCurrentPassive(sender, state,
                    sessionCycle, lobby, localNonceAtEntry))
                return false;
            bool member = !manager.IsPeerReleased(sender) &&
                manager.IsCurrentLobbyMember(sender);
            return member && IsNativeFragmentReceiveContextCurrentPassive(
                sender, state, sessionCycle, lobby, localNonceAtEntry);
        }

        private bool IsNativeFragmentReceiveContextCurrentPassive(
            CSteamID sender, PeerState state, object sessionCycle,
            CSteamID lobby, ulong localNonceAtEntry)
        {
            return sender != CSteamID.Nil && lobby != CSteamID.Nil &&
                localNonceAtEntry != 0 && lobbyID == lobby &&
                localNonce == localNonceAtEntry &&
                ReferenceEquals(queueSessionCycle, sessionCycle) &&
                ReferenceEquals(manager.Reliable, this) &&
                !manager.IsPeerReleased(sender) &&
                peers.TryGetValue(sender.m_SteamID, out PeerState current) &&
                ReferenceEquals(current, state) && state.Peer == sender;
        }

        internal void RetireNativeFragmentAssembliesForWorldGeneration(
            ulong currentWorldGenerationId)
        {
            foreach (PeerState state in peers.Values)
            {
                NativeFragmentAssembly assembly = state.NativeFragmentAssembly;
                if (assembly != null && assembly.WorldGenerationId != 0UL &&
                    assembly.WorldGenerationId != currentWorldGenerationId)
                    ClearNativeFragmentAssembly(state);
            }
        }

        private void HandleNativeFragmentEnvelope(PeerState state,
            byte[] wire, int length, byte kind, int lane, ulong sourceNonce,
            ulong targetNonce, ulong session, object sessionCycle,
            CSteamID lobby, ulong localNonceAtEntry)
        {
            CSteamID sender = state.Peer;
            if (IsInitiatingNativeFallback(state))
            {
                // A versioned fragment bound to the peer's current nonce and
                // session is only ever sent on a committed native route, so it
                // proves the peer's route is native (committed on our
                // FALLBACK_COMMIT, or at its own deadline): commit too, once the
                // binding holds, instead of losing the message. The binding
                // repeats HandleEnvelope's own checks, as defence in depth.
                if (!state.HasRemoteNonce || state.RemoteNonce != sourceNonce ||
                    targetNonce != localNonceAtEntry ||
                    session != ComputeBaseSession(sender, sourceNonce, 0))
                    return;
                LockNative(state, "versioned native fragment during our fallback", force: true);
                if (!IsNativeFragmentReceiveContextCurrent(sender, state,
                        sessionCycle, lobby, localNonceAtEntry) ||
                    state.Route != RouteState.Native)
                    return;
            }
            else if (state.Route == RouteState.Channel ||
                (state.Route == RouteState.Probing &&
                 (state.HandshakeObserved || state.FallbackPending)))
            {
                return;
            }
            else if (state.Route == RouteState.Unknown ||
                state.Route == RouteState.Probing)
            {
                LockNative(state, "received versioned native fragment");
                if (!IsNativeFragmentReceiveContextCurrent(sender, state,
                        sessionCycle, lobby, localNonceAtEntry) ||
                    state.Route != RouteState.Native)
                    return;
            }
            if (state.Route != RouteState.Native ||
                !state.HasRemoteNonce || state.RemoteNonce != sourceNonce ||
                targetNonce != localNonceAtEntry ||
                session != ComputeBaseSession(sender, sourceNonce, 0))
                return;

            if (kind == KindNativeFragmentAbort)
            {
                HandleNativeFragmentAbort(state, wire, lane,
                    sessionCycle, lobby, localNonceAtEntry);
                return;
            }

            ulong messageId = ReadUInt64(wire, EnvelopeHeaderBytes);
            uint totalLengthValue = ReadUInt32(wire, EnvelopeHeaderBytes + 8);
            ushort fragmentIndex = ReadUInt16(wire, EnvelopeHeaderBytes + 12);
            ushort fragmentCount = ReadUInt16(wire, EnvelopeHeaderBytes + 14);
            ulong worldGenerationId = ReadUInt64(wire, EnvelopeHeaderBytes + 16);
            if (messageId == 0 || totalLengthValue == 0 ||
                totalLengthValue > GetMaxMessageBytes(lane) ||
                totalLengthValue <= WorldApplicationTransportLimits.MaxNativeReliablePacketBytes ||
                totalLengthValue > int.MaxValue || fragmentCount == 0 ||
                fragmentIndex >= fragmentCount)
                return;

            int totalLength = (int)totalLengthValue;
            int expectedCount = (totalLength + NativeFragmentPayloadBytes - 1) /
                NativeFragmentPayloadBytes;
            int offset = fragmentIndex * NativeFragmentPayloadBytes;
            int expectedPayloadLength = Math.Min(NativeFragmentPayloadBytes,
                totalLength - offset);
            if (expectedCount != fragmentCount || expectedPayloadLength <= 0 ||
                length - NativeFragmentHeaderBytes != expectedPayloadLength)
                return;

            if (!IsNativeFragmentReceiveContextCurrent(sender, state,
                    sessionCycle, lobby, localNonceAtEntry))
                return;

            NativeFragmentAssembly assembly = state.NativeFragmentAssembly;
            bool startsNewMessage = assembly == null ||
                assembly.MessageId != messageId;
            if (startsNewMessage)
            {
                if (fragmentIndex != 0 ||
                    state.LastObservedNativeFragmentMessageId == ulong.MaxValue ||
                    messageId <= state.LastObservedNativeFragmentMessageId)
                    return;

                if (worldGenerationId != 0UL &&
                    !manager.IsActiveWorldGenerationIdCurrent(worldGenerationId))
                    return;

                if (assembly != null)
                    ClearNativeFragmentAssembly(state);
                if (nativeFragmentAssemblyCount >= MaxNativeFragmentAssemblies ||
                    nativeFragmentAssemblyBytes >
                        (long)MaxNativeFragmentAssemblies * MaxLogicalMessageBytes - totalLength)
                    return;

                assembly = new NativeFragmentAssembly
                {
                    MessageId = messageId,
                    Lane = lane,
                    TotalBytes = totalLength,
                    FragmentCount = fragmentCount,
                    WorldGenerationId = worldGenerationId,
                    Bytes = new byte[totalLength],
                    Received = new bool[fragmentCount],
                    ExpiresAt = Time.realtimeSinceStartup +
                        NativeFragmentAssemblyLifetimeSeconds
                };
                state.NativeFragmentAssembly = assembly;
                nativeFragmentAssemblyCount++;
                nativeFragmentAssemblyBytes += totalLength;
                // Consuming the id at first admitted chunk prevents a replayed
                // or expired partial message from being restarted later. Higher
                // ids may begin after a lost/retired predecessor, as the Steam
                // reliable stream can skip an entry that never emitted bytes.
                state.LastObservedNativeFragmentMessageId = messageId;
            }
            else if (assembly.Lane != lane || assembly.TotalBytes != totalLength ||
                assembly.FragmentCount != fragmentCount ||
                assembly.WorldGenerationId != worldGenerationId)
            {
                ClearNativeFragmentAssembly(state);
                return;
            }

            int payloadOffset = NativeFragmentHeaderBytes;
            if (assembly.Received[fragmentIndex])
            {
                for (int i = 0; i < expectedPayloadLength; i++)
                {
                    if (assembly.Bytes[offset + i] == wire[payloadOffset + i])
                        continue;
                    ClearNativeFragmentAssembly(state);
                    return;
                }
                return;
            }

            Buffer.BlockCopy(wire, payloadOffset, assembly.Bytes, offset,
                expectedPayloadLength);
            assembly.Received[fragmentIndex] = true;
            assembly.ReceivedCount++;
            if (assembly.ReceivedCount != assembly.FragmentCount)
                return;

            byte[] complete = assembly.Bytes;
            ClearNativeFragmentAssembly(state);
            if (!IsNativeFragmentReceiveContextCurrent(sender, state,
                    sessionCycle, lobby, localNonceAtEntry))
                return;

            bool generationMatches = TryGetNativeFragmentWorldGeneration(
                complete, out ulong decodedWorldGeneration) &&
                decodedWorldGeneration == worldGenerationId;
            if (!generationMatches)
                return;

            // Retire before dispatch so a reentrant duplicate cannot deliver the
            // same logical frame twice. A stale but structurally valid world frame
            // consumes its sequence and cannot block the following control tail.
            if (worldGenerationId != 0 &&
                !manager.IsPreparedWorldApplicationPayloadCurrent(complete))
                return;

            if (!IsNativeFragmentReceiveContextCurrent(sender, state,
                    sessionCycle, lobby, localNonceAtEntry))
                return;
            manager.DispatchReassembledMessage(sender, complete, lane);
        }

        private void HandleNativeFragmentAbort(PeerState state, byte[] wire,
            int lane, object sessionCycle, CSteamID lobby,
            ulong localNonceAtEntry)
        {
            ulong messageId = ReadUInt64(wire, EnvelopeHeaderBytes);
            if (messageId == 0)
                return;

            NativeFragmentAssembly assembly = state.NativeFragmentAssembly;
            if (assembly != null && assembly.MessageId > messageId)
                return;
            if (messageId < state.LastObservedNativeFragmentMessageId)
                return;
            if (messageId == state.LastObservedNativeFragmentMessageId &&
                (assembly == null || assembly.MessageId != messageId))
                return;
            if (!IsNativeFragmentReceiveContextCurrent(state.Peer, state,
                    sessionCycle, lobby, localNonceAtEntry))
                return;

            if (assembly != null && assembly.MessageId != messageId)
                ClearNativeFragmentAssembly(state);
            ClearNativeFragmentAssembly(state);
            state.LastObservedNativeFragmentMessageId = messageId;
        }

        private void ExpireNativeFragmentAssembly(PeerState state, float now)
        {
            NativeFragmentAssembly assembly = state?.NativeFragmentAssembly;
            if (assembly != null && now >= assembly.ExpiresAt)
                ClearNativeFragmentAssembly(state);
        }

        private void ClearNativeFragmentAssemblies()
        {
            foreach (PeerState state in peers.Values)
                ClearNativeFragmentAssembly(state);
            nativeFragmentAssemblyCount = 0;
            nativeFragmentAssemblyBytes = 0L;
        }

        private void ClearNativeFragmentAssembly(PeerState state)
        {
            if (state == null || state.NativeFragmentAssembly == null)
                return;
            nativeFragmentAssemblyCount--;
            nativeFragmentAssemblyBytes -=
                state.NativeFragmentAssembly.TotalBytes;
            state.NativeFragmentAssembly = null;
            if (nativeFragmentAssemblyCount < 0)
                nativeFragmentAssemblyCount = 0;
            if (nativeFragmentAssemblyBytes < 0)
                nativeFragmentAssemblyBytes = 0L;
        }

        private static void WriteNativeFragmentBase(byte[] destination,
            byte kind, int lane, ulong sourceNonce, ulong targetNonce,
            ulong session)
        {
            destination[0] = TagEnvelope;
            destination[1] = WireVersion;
            destination[2] = kind;
            destination[3] = (byte)lane;
            WriteUInt64(destination, 4, sourceNonce);
            WriteUInt64(destination, 12, targetNonce);
            WriteUInt64(destination, 20, session);
        }

        private static void WriteUInt16(byte[] destination, int offset,
            ushort value)
        {
            destination[offset] = (byte)value;
            destination[offset + 1] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] source, int offset) =>
            (ushort)(source[offset] | source[offset + 1] << 8);

        private static uint ReadUInt32(byte[] source, int offset) =>
            (uint)(source[offset] | source[offset + 1] << 8 |
                source[offset + 2] << 16 | source[offset + 3] << 24);

        private static ulong ReadUInt64(byte[] source, int offset)
        {
            uint low = ReadUInt32(source, offset);
            uint high = ReadUInt32(source, offset + 4);
            return low | ((ulong)high << 32);
        }
    }
}
