using System;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        private sealed class MobProjectileAuthority
        {
            internal bool OnlineAtBirth;
            internal bool Authorized;
            internal ActorOperationSessionBinding Session;
            internal CharacterActorContext HostActor;
            internal CharacterActorContext LocalActor;
            internal WorldGameObject LocalPlayer;
            internal object LocalData;
            internal GameSave Save;
            internal object World;
            internal string Zone;
        }

        // Weak keys let native projectile destruction own lifetime. Do not clear
        // these tombstones on session reset: an old projectile must never be
        // mistaken for a fresh offline/unscoped collision after a world switch.
        private static readonly ConditionalWeakTable<ProjectileObject, MobProjectileAuthority>
            mobProjectileAuthority = new ConditionalWeakTable<ProjectileObject, MobProjectileAuthority>();

        private bool HasCurrentMobProvenance(WorldGameObject mob)
        {
            if (!IsTargetableMob(mob) || !ReferenceEquals(FindWgoByUniqueId(mob.unique_id), mob)) return false;
            if (IsHost)
            {
                RefreshMobCandidates(UnityEngine.Time.realtimeSinceStartup);
                SelectHostMobTarget(mob, UnityEngine.Time.realtimeSinceStartup);
            }
            else if (IsFloorMobPickedHere(mob))
            {
                RefreshMobCandidates(UnityEngine.Time.realtimeSinceStartup);
                SelectFloorMobTarget(mob, UnityEngine.Time.realtimeSinceStartup);
            }
            // Only host selection or a completely validated host packet creates
            // this entry. Its selection lease is deliberately not a damage lease.
            return mobTargets.TryGetValue(mob.unique_id, out MobTarget target) &&
                ReferenceEquals(target.Mob, mob) && IsActorCurrent(mobHostActor);
        }

        internal static bool MayReceiveNativeMobDamage(WorldGameObject victim, WorldGameObject attacker)
        {
            // A joining keeper takes no hit from anything, mob or not, while it is held
            // for its starting data: the whole native hit is skipped, reaction included.
            if (JoinHoldProtection.IsLocalKeeperHeld(victim)) return false;
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true ||
                attacker?.obj_def?.type != ObjectDefinition.ObjType.Mob || victim == null || !victim.is_player)
                return true;
            CombatSync sync = Instance;
            if (sync == null || !sync.EnsureMobSession(force: true) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out SteamIdCharacterHandle handle,
                    out WorldGameObject local, out _) || !ReferenceEquals(victim, local)) return false;
            return MobTargetPolicy.AllowsDamage(handle.SteamId, handle.SteamId,
                sync.HasCurrentMobProvenance(attacker), !local.is_dead && local.hp > 0f,
                string.Equals(MobZone(attacker), MobZone(local), StringComparison.Ordinal));
        }

        internal static void CaptureMobProjectile(ProjectileObject projectile, WorldGameObject father)
        {
            if (projectile == null || father?.obj_def?.type != ObjectDefinition.ObjType.Mob) return;
            RecordFloorEnemyShot(projectile, father);
            var authority = new MobProjectileAuthority
                { OnlineAtBirth = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true };
            mobProjectileAuthority.Remove(projectile);
            mobProjectileAuthority.Add(projectile, authority);
            CombatSync sync = Instance;
            if (!authority.OnlineAtBirth || sync == null || !sync.EnsureMobSession(force: true) ||
                !sync.HasCurrentMobProvenance(father) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out SteamIdCharacterHandle localHandle,
                    out WorldGameObject local, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(localHandle, out CharacterActorContext localActor, out _))
                return;
            authority.Session = sync.mobSession;
            authority.HostActor = sync.mobHostActor;
            authority.LocalActor = localActor;
            authority.LocalPlayer = local;
            authority.LocalData = local.data;
            authority.Save = sync.mobSave;
            authority.World = sync.mobWorld;
            authority.Zone = MobZone(father);
            authority.Authorized = true;
        }

        internal static bool MayReceiveNativeMobProjectileDamage(WorldGameObject victim, ProjectileObject projectile)
        {
            // Same protection for every projectile, whoever fired it and however it was captured.
            if (JoinHoldProtection.IsLocalKeeperHeld(victim)) return false;
            if (victim == null || !victim.is_player || projectile == null) return true;
            bool online = OnlineCoopManager.Instance?.IsOnlineCoopEnabled == true;
            if (!mobProjectileAuthority.TryGetValue(projectile, out MobProjectileAuthority authority))
                return !online || projectile.father?.obj_def?.type != ObjectDefinition.ObjType.Mob;
            if (!authority.OnlineAtBirth) return !online;
            CombatSync sync = Instance;
            if (!online || !authority.Authorized || sync == null || !sync.EnsureMobSession(force: true) ||
                !ReferenceEquals(authority.Session, sync.mobSession) ||
                !ReferenceEquals(authority.Save, sync.mobSave) || !ReferenceEquals(authority.World, sync.mobWorld) ||
                !IsActorCurrent(authority.HostActor) || !IsActorCurrent(authority.LocalActor) ||
                !SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out SteamIdCharacterHandle localHandle,
                    out WorldGameObject local, out _) || !ReferenceEquals(victim, local) ||
                !ReferenceEquals(authority.LocalPlayer, local) || !ReferenceEquals(authority.LocalData, local.data))
                return false;
            // The native projectile remains dangerous after its shooter dies,
            // despawns, or chooses another target. Only its captured provenance
            // and the actual collided owner's current life/zone are relevant.
            return MobTargetPolicy.AllowsDamage(localHandle.SteamId, localHandle.SteamId, true,
                !local.is_dead && local.hp > 0f, string.Equals(authority.Zone, MobZone(local), StringComparison.Ordinal));
        }
    }
}
