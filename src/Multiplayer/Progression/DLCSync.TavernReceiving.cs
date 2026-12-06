using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class DLCSync
    {
        private object tavernReceiveLifetime = new object(), tavernReceiveAttempt;
        private TavernReceiveScope tavernReceiveScope;
        private bool hasTavernSequence;
        private uint lastTavernSequence, pendingTavernSequence;

        private void ResetTavernReceiveState()
        {
            tavernReceiveLifetime = new object();
            tavernReceiveAttempt = null;
            tavernReceiveScope = null;
            hasTavernSequence = false;
        }

        private void HandleTavernEngineSync(BinaryReader reader, CSteamID senderID)
        {
            if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return;
            if (!TavernEngineSnapshot.TryRead(reader, out var snapshot)) return;
            var scope = new TavernReceiveScope(this, senderID.m_SteamID);
            // Capture receiver/native/session roots passively. Native live
            // content is frozen by TryApply before its first authorization call.
            if (!scope.IsStillBound()) return;
            if (!scope.SameScope(tavernReceiveScope))
            {
                tavernReceiveScope = scope;
                tavernReceiveAttempt = null;
                hasTavernSequence = false;
            }
            if ((hasTavernSequence && snapshot.Sequence <= lastTavernSequence) ||
                (tavernReceiveAttempt != null && snapshot.Sequence <= pendingTavernSequence)) return;

            var attempt = new object();
            tavernReceiveAttempt = attempt;
            pendingTavernSequence = snapshot.Sequence;
            Func<bool> current = () => ReferenceEquals(tavernReceiveAttempt, attempt) &&
                scope.IsAuthorized() && ReferenceEquals(tavernReceiveAttempt, attempt) && scope.IsStillBound();
            try
            {
                if (!TavernSnapshotApplication.TryApply(scope.Engine, snapshot, current, out string error))
                {
                    if (!string.IsNullOrEmpty(error) && ReferenceEquals(tavernReceiveAttempt, attempt) &&
                        scope.IsStillBound())
                        CoopMod.Logger.LogWarning(LogPrefix + " Tavern snapshot not applied: " + error);
                    return;
                }
                if (!TavernEngineSnapshot.EnsureRecordTypeCoverage()) return;
                // TryApply's final publication has no callbacks. Consume only
                // successfully published state, before any diagnostic reentry.
                lastTavernSequence = snapshot.Sequence;
                hasTavernSequence = true;
                tavernReceiveAttempt = null;
                CoopMod.Logger.LogInfo($"{LogPrefix} Applied TavernEngineSync: tempRemoved={snapshot.TemporarilyRemoved}, points={snapshot.PointCount}, visitors={snapshot.VisitorCount}, locks={snapshot.LockCount}");
            }
            finally
            {
                if (ReferenceEquals(tavernReceiveAttempt, attempt)) tavernReceiveAttempt = null;
            }
        }

        private sealed class TavernReceiveScope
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
            internal readonly PlayersTavernEngine Engine;

            internal TavernReceiveScope(DLCSync sync, ulong sender)
            {
                this.sync = sync; this.sender = sender;
                lifetime = sync.tavernReceiveLifetime;
                subscription = sync.StateReceiverSubscriptionCycle;
                game = MainGame.me; save = game?.save; Engine = save?.players_tavern_engine;
                map = save?.map; worldRoot = game?.world_root; world = WorldMap.objs;
                online = OnlineCoopManager.Instance; transport = SteamP2PManager.Instance;
                lobby = SteamLobbyManager.Instance; lobbyId = lobby?.CurrentLobbyID.m_SteamID ?? 0;
                ActorOperationSession.TryGetLobbyBinding(lobbyId, out binding);
            }

            internal bool SameScope(TavernReceiveScope other) => other != null &&
                ReferenceEquals(sync, other.sync) && ReferenceEquals(game, other.game) &&
                ReferenceEquals(save, other.save) && ReferenceEquals(Engine, other.Engine) &&
                ReferenceEquals(map, other.map) && ReferenceEquals(worldRoot, other.worldRoot) &&
                ReferenceEquals(world, other.world) && ReferenceEquals(online, other.online) &&
                ReferenceEquals(transport, other.transport) && ReferenceEquals(lobby, other.lobby) &&
                lobbyId == other.lobbyId && sender == other.sender && ReferenceEquals(binding, other.binding) &&
                ReferenceEquals(subscription, other.subscription) && ReferenceEquals(lifetime, other.lifetime);

            internal bool IsStillBound() => SteamManager.Initialized && MainGame.game_started &&
                ReferenceEquals(Instance, sync) && sync.IsStateReceiverReady && sync.IsOnline && !sync.IsHost &&
                SessionAuthorityConfig.EnableDlcStories && game != null && save != null && Engine != null &&
                map != null && worldRoot != null && world != null && game.world_root != null &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(save.players_tavern_engine, Engine) && ReferenceEquals(save.map, map) &&
                ReferenceEquals(game.world_root, worldRoot) && ReferenceEquals(WorldMap.objs, world) &&
                ReferenceEquals(sync.tavernReceiveLifetime, lifetime) && subscription != null &&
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
                        !DLCEngine.IsDLCAvailable(DLCEngine.DLCVersion.Stories)) return false;
                    return SteamUser.GetSteamID().m_SteamID == actor &&
                        SteamMatchmaking.GetLobbyOwner(new CSteamID(lobbyId)).m_SteamID == owner && IsStillBound();
                }
                catch (Exception) { return false; }
            }
        }
    }
}
