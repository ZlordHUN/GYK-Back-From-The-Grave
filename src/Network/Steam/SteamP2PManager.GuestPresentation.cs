using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The guest presentation lane, opcode 138 (protocol 66, decisions B3 and D2). A client sends its own pose, the item
    /// it carries and its area facts to the other non-host members as one <see cref="GuestPresentationFrame"/> body;
    /// a client that receives one decides what to do with it (see PlayerParitySync.GuestPresentation.cs). This partial
    /// moves bytes and answers the receiver's questions about the transport, and nothing else. The sender side
    /// (fan-out, late-join resend, release) is a later slice.
    /// </summary>
    public partial class SteamP2PManager
    {
        public event Action<CSteamID, byte[]> OnGuestPresentationReceived;

        private void HandleGuestPresentationMessage(CSteamID senderID, ref MsgReader reader)
        {
            if (reader.Op != Op.GuestPresentation || reader.Remaining <= 0 ||
                reader.Remaining > GuestPresentationFrame.MaxBodyBytes)
                return;
            OnGuestPresentationReceived?.Invoke(senderID, reader.ReadRawBytes(reader.Remaining));
        }

        /// <summary>
        /// One refused frame, logged under the same bounded per-sender and opcode throttle as a faulting payload. The
        /// outcome names the rule that refused it; routine refusals (a frame that races a session change) are the
        /// receiver's normal answers, so this stays a debug line.
        /// </summary>
        internal void LogGuestPresentationRefusal(CSteamID senderID, GuestPresentationOutcome outcome)
        {
            if (receiveFaults.ShouldLog((byte)Op.GuestPresentation, senderID.m_SteamID, Time.realtimeSinceStartup))
                CoopMod.Logger.LogDebug($"[GuestPresentation] Refused a frame from {senderID}: {outcome}");
        }

        /// <summary>
        /// The transport's answers for the guest presentation receiver, read live. Bound to this transport: once
        /// another transport replaces it, every answer is false.
        /// </summary>
        internal IGuestPresentationAuthority CreateGuestPresentationAuthority()
        {
            return new GuestPresentationAuthority(this);
        }

        private sealed class GuestPresentationAuthority : IGuestPresentationAuthority
        {
            private readonly SteamP2PManager transport;

            internal GuestPresentationAuthority(SteamP2PManager transport)
            {
                this.transport = transport;
            }

            private bool IsLive => transport != null && ReferenceEquals(Instance, transport) &&
                SteamManager.Initialized;

            public bool TryGetSession(out GuestPresentationSession session)
            {
                session = default(GuestPresentationSession);
                if (!IsLive || !transport.TryGetStateReceiverSession(out ActorOperationSessionBinding binding) ||
                    binding == null || binding.Epoch == 0UL)
                    return false;
                session = new GuestPresentationSession
                {
                    LocalSteamId = binding.LocalActorSteamId,
                    HostSteamId = binding.HostSteamId,
                    Epoch = binding.Epoch,
                    LocalIsHost = binding.Role == ActorOperationSessionRole.Host,
                    Token = binding
                };
                return true;
            }

            public bool IsSessionCurrent(GuestPresentationSession session)
            {
                ActorOperationSessionBinding binding = session.Token as ActorOperationSessionBinding;
                return IsLive && binding != null && transport.IsStateReceiverSessionBound(binding) &&
                    SteamUser.GetSteamID().m_SteamID == binding.LocalActorSteamId;
            }

            public bool IsAdmittedRemoteMember(ulong steamId)
            {
                if (!IsLive || steamId == 0UL)
                    return false;
                CSteamID[] admitted = transport.GetCurrentAdmittedRemotePeers();
                for (int i = 0; i < admitted.Length; i++)
                {
                    if (admitted[i].m_SteamID == steamId)
                        return transport.IsCurrentLobbyMember(admitted[i]) && !transport.IsPeerReleased(admitted[i]);
                }

                return false;
            }

            public bool IsCurrentRemoteNonce(ulong steamId, ulong nonce)
            {
                ReliableTransport reliable = IsLive ? transport.Reliable : null;
                return reliable != null && steamId != 0UL && nonce != 0UL &&
                    reliable.IsCurrentRemoteNonce(new CSteamID(steamId), nonce);
            }
        }
    }
}
