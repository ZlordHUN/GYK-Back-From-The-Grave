using System;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Replicated attack flags and collider sprites are presentation, not another
    // execution of their owner's attack. Never borrow private equipment to make
    // a remote avatar's native GetDamage fallback look authoritative.
    internal static class PlayerAttackAuthority
    {
        private sealed class Shot
        {
            internal bool Online;
            internal WorldGameObject Player;
            internal object Data;
            internal GameSave Save;
            internal object World;
            internal ActorOperationSessionBinding Session;
            internal CharacterActorContext Actor;
        }

        private static readonly ConditionalWeakTable<ProjectileObject, Shot> shots =
            new ConditionalWeakTable<ProjectileObject, Shot>();

        private static bool TryOwner(out WorldGameObject player,
            out SteamIdCharacterHandle handle, out ActorOperationSessionBinding session)
        {
            player = null; handle = null; session = null;
            var online = OnlineCoopManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            if (online?.IsOnlineCoopEnabled != true || CombatSync.Instance?.IsStateReceiverReady != true ||
                !MainGame.game_started || MainGame.game_starting || GameLoadSync.Instance?.IsWaitingForSync == true ||
                MainGame.me?.save == null || WorldMap.objs == null || lobby?.IsInLobby != true ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out handle, out player, out _)) return false;
            return ActorOperationSession.TryGetCurrent(lobby.CurrentLobbyID.m_SteamID,
                handle.SteamId, lobby.GetLobbyOwner().m_SteamID, out session, out _) &&
                online.IsHost == (session.HostSteamId == handle.SteamId);
        }

        internal static bool MayHit(WorldGameObject attacker, WorldGameObject victim)
        {
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true || attacker?.is_player != true) return true;
            // PvP is not enabled by the cosmetic attack transport.
            return victim != null && !victim.is_player && TryOwner(out WorldGameObject local, out _, out _) &&
                ReferenceEquals(attacker, local) && !local.is_dead && local.hp > 0f;
        }

        internal static void Capture(ProjectileObject projectile, WorldGameObject father)
        {
            if (projectile == null || father?.is_player != true) return;
            var shot = new Shot { Online = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true };
            shots.Remove(projectile); shots.Add(projectile, shot);
            if (!shot.Online || !TryOwner(out WorldGameObject local, out SteamIdCharacterHandle handle,
                    out ActorOperationSessionBinding session) || !ReferenceEquals(local, father) ||
                local.is_dead || local.hp <= 0f ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out CharacterActorContext actor, out _)) return;
            shot.Player = local; shot.Data = local.data; shot.Save = MainGame.me.save;
            shot.World = WorldMap.objs; shot.Actor = actor; shot.Session = session;
        }

        internal static bool MayHit(ProjectileObject projectile, WorldGameObject victim)
            => MayHit(projectile, victim, false);

        internal static bool MayHitWorld(ProjectileObject projectile, WorldGameObject victim)
            => MayHit(projectile, victim, true);

        private static bool MayHit(ProjectileObject projectile, WorldGameObject victim, bool allowWorldCollider)
        {
            if (projectile == null) return true;
            bool online = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            if (!shots.TryGetValue(projectile, out Shot shot))
                return !online || projectile.father?.is_player != true;
            if (!shot.Online) return !online;
            // Native OnHitNonCombat(null) means an ordinary wall/prop collider:
            // it still runs impact/despawn, not a missing combat victim.
            return online && (victim != null ? !victim.is_player : allowWorldCollider) && shot.Player != null &&
                shot.Actor != null && shot.Actor.TryResume(out _, out _) &&
                TryOwner(out WorldGameObject local, out _, out ActorOperationSessionBinding session) &&
                ReferenceEquals(shot.Player, local) && ReferenceEquals(shot.Data, local.data) &&
                ReferenceEquals(shot.Session, session) && ReferenceEquals(shot.Save, MainGame.me.save) &&
                ReferenceEquals(shot.World, WorldMap.objs);
        }
    }
}
