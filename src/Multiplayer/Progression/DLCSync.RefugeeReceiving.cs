using System;
using System.IO;
using DLCRefugees;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class DLCSync
    {
        private object refugeeReceiveLifetime = new object(), refugeeReceiveAttempt;
        private RefugeeReceiveScope refugeeReceiveScope;
        private bool hasRefugeeSequence;
        private uint lastRefugeeSequence, pendingRefugeeSequence;

        private void ResetRefugeeReceiveState()
        {
            refugeeReceiveLifetime = new object();
            refugeeReceiveAttempt = null;
            refugeeReceiveScope = null;
            hasRefugeeSequence = false;
            acceptedRefugeeMusicScope = null;
            refugeeMusicEntry = null;
        }

        private void HandleRefugeeCampSync(BinaryReader reader, CSteamID senderID)
        {
            if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return;
            if (!RefugeeCampSnapshot.TryRead(reader, out var snapshot)) return;
            var scope = new RefugeeReceiveScope(this, senderID.m_SteamID);
            // Capture receiver/native/session roots passively. Native live
            // content is frozen by TryApply before its first authorization call.
            if (!scope.IsStillBound()) return;
            if (!scope.SameScope(refugeeReceiveScope))
            {
                refugeeReceiveScope = scope;
                refugeeReceiveAttempt = null;
                hasRefugeeSequence = false;
            }
            if ((hasRefugeeSequence && snapshot.Sequence <= lastRefugeeSequence) ||
                (refugeeReceiveAttempt != null && snapshot.Sequence <= pendingRefugeeSequence)) return;

            var attempt = new object();
            refugeeReceiveAttempt = attempt;
            pendingRefugeeSequence = snapshot.Sequence;
            Func<bool> current = () => ReferenceEquals(refugeeReceiveAttempt, attempt) &&
                scope.IsAuthorized() && ReferenceEquals(refugeeReceiveAttempt, attempt) && scope.IsStillBound();
            try
            {
                if (!RefugeeSnapshotApplication.TryApply(scope.Data, snapshot, current, out string error))
                {
                    if (!string.IsNullOrEmpty(error) && ReferenceEquals(refugeeReceiveAttempt, attempt) &&
                        scope.IsStillBound())
                        CoopMod.Logger.LogWarning(LogPrefix + " Refugee snapshot not applied: " + error);
                    return;
                }
                if (!RefugeeCampSnapshot.EnsureRecordTypeCoverage()) return;
                // TryApply's final publication has no callbacks. Consume only
                // successfully published state, before any diagnostic reentry.
                lastRefugeeSequence = snapshot.Sequence;
                hasRefugeeSequence = true;
                refugeeReceiveAttempt = null;
                acceptedRefugeeMusicScope = scope;
                acceptedRefugeeMusic = scope.Data.camp_music;
                acceptedRefugeeAlarichMusic = scope.Data.camp_music_alarich;
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied RefugeeCampSync: live={snapshot.IsCampLiving}, active={snapshot.ActiveCount}, spawned={snapshot.SpawnedCount}, toSpawn={snapshot.QueuedCount}");
            }
            finally
            {
                if (ReferenceEquals(refugeeReceiveAttempt, attempt)) refugeeReceiveAttempt = null;
            }
        }

        private sealed class RefugeeReceiveScope
        {
            private readonly DLCSync sync;
            private readonly MainGame game;
            private readonly GameSave save;
            private readonly object map, worldRoot, world, subscription, lifetime;
            private readonly OnlineCoopManager online;
            private readonly SteamP2PManager transport;
            private readonly SteamLobbyManager lobby;
            private readonly ulong lobbyId, sender;
            private readonly ActorOperationSessionBinding binding;
            internal readonly RefugeeCampData Data;

            internal RefugeeReceiveScope(DLCSync sync, ulong sender)
            {
                this.sync = sync; this.sender = sender;
                lifetime = sync.refugeeReceiveLifetime;
                subscription = sync.StateReceiverSubscriptionCycle;
                game = MainGame.me; save = game?.save; Data = save?.refugees_camp_data;
                map = save?.map; worldRoot = game?.world_root; world = WorldMap.objs;
                online = OnlineCoopManager.Instance; transport = SteamP2PManager.Instance;
                lobby = SteamLobbyManager.Instance; lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                ActorOperationSession.TryGetLobbyBinding(lobbyId, out binding);
            }

            internal bool SameScope(RefugeeReceiveScope other) => other != null &&
                ReferenceEquals(sync, other.sync) && ReferenceEquals(game, other.game) &&
                ReferenceEquals(save, other.save) && ReferenceEquals(Data, other.Data) &&
                ReferenceEquals(map, other.map) && ReferenceEquals(worldRoot, other.worldRoot) &&
                ReferenceEquals(world, other.world) && ReferenceEquals(online, other.online) &&
                ReferenceEquals(transport, other.transport) && ReferenceEquals(lobby, other.lobby) &&
                lobbyId == other.lobbyId && sender == other.sender && ReferenceEquals(binding, other.binding) &&
                ReferenceEquals(subscription, other.subscription) && ReferenceEquals(lifetime, other.lifetime);

            internal bool IsStillBound() => SteamManager.Initialized && MainGame.game_started &&
                ReferenceEquals(Instance, sync) && sync.IsStateReceiverReady && sync.IsOnline && !sync.IsHost &&
                SessionAuthorityConfig.EnableDlcRefugees && game != null && save != null && Data != null &&
                map != null && worldRoot != null && world != null && game.world_root != null &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(save.refugees_camp_data, Data) && ReferenceEquals(save.map, map) &&
                ReferenceEquals(game.world_root, worldRoot) && ReferenceEquals(WorldMap.objs, world) &&
                ReferenceEquals(sync.refugeeReceiveLifetime, lifetime) && subscription != null &&
                ReferenceEquals(sync.StateReceiverSubscriptionCycle, subscription) &&
                online != null && ReferenceEquals(OnlineCoopManager.Instance, online) &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport) &&
                lobby != null && ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
                lobbyId != 0 && lobby.CurrentLobbyID.m_SteamID == lobbyId && binding != null &&
                binding.Role == ActorOperationSessionRole.Client && sender == binding.HostSteamId &&
                lobby.HasCachedPeerCompatibility(sender) &&
                ActorOperationSession.TryGetCurrent(lobbyId, binding.LocalActorSteamId, sender,
                    out var bound, out _) && ReferenceEquals(binding, bound);

            internal bool IsAuthorized()
            {
                try
                {
                    if (!IsStillBound()) return false;
                    ulong actor = SteamUser.GetSteamID().m_SteamID;
                    ulong owner = SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId)).m_SteamID;
                    if (actor != binding.LocalActorSteamId || owner != sender || actor == owner ||
                        !lobby.IsPeerCompatibilityValidated(new CSteamID(sender)) ||
                        !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Refugees)) return false;
                    return SteamUser.GetSteamID().m_SteamID == actor &&
                        SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId)).m_SteamID == owner && IsStillBound();
                }
                catch (Exception) { return false; }
            }
        }
    }
}
