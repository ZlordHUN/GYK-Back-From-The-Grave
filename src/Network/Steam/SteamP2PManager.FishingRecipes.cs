using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private bool dispatchingFishingRecipeUnlock;

        /// <summary>
        /// Queue an owned intent only to its exact current admitted host. The
        /// caller supplies a passive native/catch proof, checked after route and
        /// roster callbacks. Queue acceptance is not host application evidence.
        /// </summary>
        public bool TrySendFishingRecipeUnlock(byte[] payload, Func<bool> isStillCurrent)
        {
            if (!FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() || dispatchingFishingRecipeUnlock || isStillCurrent == null || payload == null ||
                payload.Length > FishingRecipeUnlockMessage.MaxPayloadBytes) return false;
            dispatchingFishingRecipeUnlock = true;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                if (!FishingRecipeUnlockMessage.TryDecode(frozen, out var message)) return false;
                TechSync receiver = TechSync.Instance;
                object subscription = receiver?.FishingRecipeSubscriptionToken;
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                ReliableTransport reliable = Reliable;
                if (!TryGetStateReceiverSession(out var session) || !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||
                    session.Role != ActorOperationSessionRole.Client ||
                    message.LobbyId != session.LobbyId || message.HostSteamId != session.HostSteamId ||
                    message.Epoch != session.Epoch || message.ActorSteamId != session.LocalActorSteamId ||
                    !IsFishingRecipeContextCurrent(session, lobby, reliable, receiver, subscription) ||
                    !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||
                    !TryReadFishingRecipeRoster(session, lobby, out var roster) ||
                    !FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() ||
                    !IsFishingRecipeContextCurrent(session, lobby, reliable, receiver, subscription)) return false;

                byte[] frame;
                using (var writer = new MsgWriter(Op.TechSync, frozen.Length + 5))
                { writer.WriteBytes(frozen); frame = writer.ToArray(); }
                var recipient = new[] { new CSteamID(message.HostSteamId) };
                bool accepted = reliable.TryQueueGuardedBatch(recipient, frame, 0, () =>
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                    TryReadFishingRecipeRoster(session, lobby, out var current) &&
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() && SameFishingRecipeRoster(roster, current) &&
                    IsFishingRecipeContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() && isStillCurrent() &&
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                    IsFishingRecipeContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage());
                return accepted && FishingRecipeUnlockMessage.EnsureRecordTypeCoverage() &&
                    IsFishingRecipeContextCurrent(session, lobby, reliable, receiver, subscription) &&
                    FishingRecipeUnlockMessage.EnsureRecordTypeCoverage();
            }
            catch (Exception) { return false; }
            finally { dispatchingFishingRecipeUnlock = false; }
        }

        private bool IsFishingRecipeContextCurrent(ActorOperationSessionBinding session,
            SteamLobbyManager lobby, ReliableTransport reliable, TechSync receiver, object subscription) =>
            session != null && session.Role == ActorOperationSessionRole.Client && SteamManager.Initialized &&
            MainGame.game_started && ReferenceEquals(Instance, this) && reliable != null && ReferenceEquals(Reliable, reliable) &&
            lobby != null && ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            lobby.CurrentLobbyID.m_SteamID == session.LobbyId && lobby.HasCachedPeerCompatibility(session.HostSteamId) &&
            receiver != null && ReferenceEquals(TechSync.Instance, receiver) &&
            receiver.IsStateReceiverReady && subscription != null && ReferenceEquals(receiver.FishingRecipeSubscriptionToken, subscription) &&
            IsStateReceiverSessionBound(session);

        private bool TryReadFishingRecipeRoster(ActorOperationSessionBinding session, SteamLobbyManager lobby, out List<ulong> members)
        {
            members = null;
            if (session == null || lobby == null || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !IsCurrentWorldEntrySession(session)) return false;
            int count = lobby.GetLobbyMemberCount();
            if (count < 2 || count > 4 || !lobby.IsPeerCompatibilityValidated(new CSteamID(session.HostSteamId))) return false;
            var seen = new HashSet<ulong>();
            var lobbyId = new CSteamID(session.LobbyId);
            for (int i = 0; i < count; i++)
            {
                ulong peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                if (peer == 0 || !seen.Add(peer)) return false;
            }
            if (!seen.Contains(session.HostSteamId) || !seen.Contains(session.LocalActorSteamId) ||
                lobby.GetLobbyMemberCount() != count) return false;
            var confirmed = new HashSet<ulong>();
            for (int i = 0; i < count; i++)
            {
                ulong peer = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                if (!seen.Contains(peer) || !confirmed.Add(peer)) return false;
            }
            if (confirmed.Count != count || lobby.GetLobbyMemberCount() != count ||
                !IsCurrentWorldEntrySession(session) || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID.m_SteamID != session.LobbyId) return false;
            members = new List<ulong>(seen);
            members.Sort();
            return true;
        }

        private static bool SameFishingRecipeRoster(List<ulong> expected, List<ulong> current)
        {
            if (expected == null || current == null || expected.Count != current.Count) return false;
            for (int i = 0; i < expected.Count; i++) if (expected[i] != current[i]) return false;
            return true;
        }
    }
}
