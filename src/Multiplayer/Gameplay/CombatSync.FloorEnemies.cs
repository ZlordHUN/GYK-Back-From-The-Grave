using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Enemies on a floor the host does not hold (decision 101, slice d-floor2b6). The holder is the judge of its
    /// floor's enemies, so it picks their targets among the floor's players (itself and its occupants) with the
    /// host's rule, and its own enemies attack natively. An enemy's hit on a remote occupant's avatar is not applied
    /// on the holder. It is sent as a claim (sub-type 25) to the host, which relays it (sub-type 26) to that occupant
    /// only, and the occupant applies it to its own character. Rules: DungeonFloorEnemy.cs. Frames:
    /// FloorEnemyHitFrameCodec.cs.
    /// </summary>
    public partial class CombatSync
    {
        internal const byte SubFloorEnemyHitClaim = 25;
        internal const byte SubFloorEnemyHitRelay = 26;

        // Degrees per radian, as the native hit direction uses.
        private const float DegreesPerRadian = 57.29578f;

        /// <summary>
        /// True when this machine picks the target of a native enemy on a floor it holds and the host does not hold.
        /// The host keeps its own floors and the world (<see cref="SelectHostMobTarget"/>).
        /// </summary>
        internal bool IsFloorMobPickedHere(WorldGameObject mob)
        {
            if (IsHost || mobSession == null || !DungeonMirrorSync.HoldsFloorMob(mob) ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out int level))
                return false;
            ulong host = mobSession.HostSteamId;
            bool holderKnown = DungeonOccupancyLedger.Shared.TryGetHolder(level, host, out ulong holder);
            return holderKnown && DungeonFloorEnemyTargetRule.PicksHere(true, holder == host, holder, host, LocalSteamId());
        }

        // The holder's own target for one enemy of its floor. Nothing is sent: the choice is this machine's judgment.
        private void SelectFloorMobTarget(WorldGameObject mob, float now)
        {
            if (!mobTargets.TryGetValue(mob.unique_id, out MobTarget target))
            {
                if (mobTargets.Count >= MobTargetPolicy.MaximumTargets) return;
                target = new MobTarget { Mob = mob, SelectedAt = float.NegativeInfinity };
                mobTargets.Add(mob.unique_id, target);
            }
            if (!ReferenceEquals(target.Mob, mob))
            {
                target = new MobTarget { Mob = mob, SelectedAt = float.NegativeInfinity };
                mobTargets[mob.unique_id] = target;
            }
            if (now >= target.SelectedAt && now - target.SelectedAt < 0.2f) return;
            target.SelectedAt = now;
            if (!DungeonFloorLiveSync.TryLoadedFloorLevel(out int level)) return;

            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            string zone = MobZone(mob);
            var candidates = new List<FloorEnemyCandidate>(mobCandidates.Count);
            foreach (var pair in mobCandidates)
            {
                candidates.Add(new FloorEnemyCandidate
                {
                    SteamId = pair.Key,
                    Occupant = ledger.IsOccupant(pair.Key, level),
                    SameZone = string.Equals(zone, pair.Value.Zone, StringComparison.Ordinal),
                    DistanceSquared = (pair.Value.Player.transform.position - mob.transform.position).sqrMagnitude
                });
            }

            ulong selected = DungeonFloorEnemyTargetRule.PickTarget(candidates);
            WorldGameObject chosen = null;
            CharacterActorContext chosenActor = null;
            if (selected != 0UL && mobCandidates.TryGetValue(selected, out MobCandidate candidate))
            {
                chosen = candidate.Player;
                chosenActor = candidate.Actor;
            }
            target.SteamId = chosen == null ? 0UL : selected;
            target.Player = chosen;
            target.Actor = chosenActor;
            target.RefreshedAt = now;
        }

        // ---- Holder: an enemy's hit on a remote occupant's avatar (from the native WasHitBy prefix) ----

        // Projectiles of a floor enemy, as the floor key of the mob that fired each one (captured when it was created).
        private sealed class FloorEnemyShot
        {
            internal int Level;
            internal int SpawnerX;
            internal int SpawnerY;
            internal int Slot;
            internal string ObjId;
        }

        private static readonly ConditionalWeakTable<ProjectileObject, FloorEnemyShot> floorEnemyShots =
            new ConditionalWeakTable<ProjectileObject, FloorEnemyShot>();

        /// <summary>
        /// Records the floor key of a projectile fired by an enemy this machine holds on the loaded floor. The
        /// key is taken when the projectile is created, so a shot still carries after its shooter dies.
        /// </summary>
        internal static void RecordFloorEnemyShot(ProjectileObject projectile, WorldGameObject father)
        {
            floorEnemyShots.Remove(projectile);
            if (projectile == null || father == null || !DungeonFloorLiveSync.TryLoadedFloorLevel(out int level) ||
                !DungeonMirrorSync.HoldsFloorMob(father) ||
                !DungeonMirrorSync.TryFloorMobAddress(father, level, out int spawnerX, out int spawnerY, out int slot))
                return;
            floorEnemyShots.Add(projectile, new FloorEnemyShot
            {
                Level = level, SpawnerX = spawnerX, SpawnerY = spawnerY, Slot = slot, ObjId = father.obj_id
            });
        }

        /// <summary>
        /// The native enemy melee hit on a remote occupant's avatar, from the WasHitBy prefix. The native write on the
        /// avatar stays refused; this carries the hit to that occupant (or, on the host's own floor, relays it).
        /// </summary>
        internal void CarryFloorEnemyHit(WorldGameObject victim, WorldGameObject attacker, ObjectDefinition.DamageType damageType)
        {
            if (!IsOnline || victim == null || attacker == null || !victim.is_player || attacker.is_player ||
                attacker.obj_def?.type != ObjectDefinition.ObjType.Mob || !TryGetSharedSessionEpoch(out ulong epoch) ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out int level) || !DungeonMirrorSync.HoldsFloorMob(attacker) ||
                !DungeonMirrorSync.TryFloorMobAddress(attacker, level, out int spawnerX, out int spawnerY, out int slot))
                return;

            Vector2 toAttacker = (attacker.pos - victim.pos).normalized;
            CarryFloorEnemyClaim(victim, epoch, level, spawnerX, spawnerY, slot, attacker.obj_id,
                attacker.GetDamage(damageType), Mathf.Atan2(toAttacker.y, toAttacker.x) * DegreesPerRadian);
        }

        /// <summary>
        /// The projectile hit on a remote occupant's avatar, from the projectile's collision prefixes. Only a projectile
        /// recorded as fired by a floor enemy this machine holds is carried, and the floor must still be held here.
        /// </summary>
        internal void CarryFloorEnemyProjectileHit(ProjectileObject projectile, WorldGameObject victim)
        {
            if (projectile == null || victim == null || !IsOnline || !victim.is_player || projectile.definition == null ||
                !floorEnemyShots.TryGetValue(projectile, out FloorEnemyShot shot) || !TryGetSharedSessionEpoch(out ulong epoch) ||
                !DungeonFloorLiveSync.TryLoadedFloorLevel(out int level) || level != shot.Level ||
                DungeonEntrySync.Instance == null ||
                !DungeonEntrySync.Instance.TryGetFloorRole(level, out DungeonFloorRole role, out _) ||
                role != DungeonFloorRole.Holder)
                return;

            Vector2 toShot = ((Vector2)projectile.transform.position - victim.pos).normalized;
            CarryFloorEnemyClaim(victim, epoch, level, shot.SpawnerX, shot.SpawnerY, shot.Slot, shot.ObjId,
                projectile.definition.damage, Mathf.Atan2(toShot.y, toShot.x) * DegreesPerRadian);
        }

        // One carried hit: the holder sends the claim to the host, and the host sends the relay itself when it holds the
        // floor. Nothing is applied here, and the decision keeps a world enemy and the host's own avatar native.
        private void CarryFloorEnemyClaim(WorldGameObject victim, ulong epoch, int level, int spawnerX, int spawnerY,
            int slot, string objId, float damage, float direction)
        {
            ulong victimId = RemoteAvatarSteamId(victim);
            DungeonFloorEnemyCarryAction action = DungeonFloorEnemyCarryRule.Decide(true,
                victimId != 0UL && victimId != LocalSteamId(), IsHost);
            if (action == DungeonFloorEnemyCarryAction.Native) return;

            var claim = new FloorEnemyHitFrame
            {
                Incarnation = epoch,
                Victim = victimId,
                Level = level,
                SpawnerX = spawnerX,
                SpawnerY = spawnerY,
                Slot = slot,
                ObjId = objId,
                Damage = damage,
                Direction = direction
            };
            if (action == DungeonFloorEnemyCarryAction.RelayFromHost)
            {
                RelayFloorEnemyFromHost(claim);
                return;
            }
            if (!FloorEnemyHitFrameCodec.TryEncodeClaim(claim, out byte[] body)) return;
            SendSharedFrame(SubFloorEnemyHitClaim, body, toHost: true);
        }

        // The host's own floor: the host is the holder, so it relays the hit to the occupant it names, as holder.
        private void RelayFloorEnemyFromHost(FloorEnemyHitFrame claim)
        {
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch) || claim.Incarnation != epoch) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong host = LocalSteamId();
            bool hostIsHolder = ledger.TryGetHolder(claim.Level, host, out ulong holder) && holder == host;
            bool victimIsOccupant = ledger.IsOccupant(claim.Victim, claim.Level) &&
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(claim.Victim, epoch));
            if (!DungeonFloorEnemyHostRelayRule.RelaysFromHost(hostIsHolder, victimIsOccupant, claim.Victim, host))
                return;

            claim.Holder = host;
            if (FloorEnemyHitFrameCodec.TryEncodeRelay(claim, out byte[] relay))
                SendSharedFrameTo(new CSteamID(claim.Victim), SubFloorEnemyHitRelay, relay);
        }

        // The Steam id of the remote player whose avatar is this object, or 0.
        private static ulong RemoteAvatarSteamId(WorldGameObject avatar)
        {
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null) return 0UL;
            foreach (var pair in online.GetRemotePlayersSnapshot())
            {
                if (ReferenceEquals(online.GetRemotePlayer(pair.Key), avatar)) return pair.Key.m_SteamID;
            }
            return 0UL;
        }

        // ---- Host: the claim from the holder (sub-type 25), and the relay to the victim (sub-type 26) ----

        private void HandleFloorEnemyHitClaim(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorEnemyHitFrameCodec.TryDecodeClaim(body, out FloorEnemyHitFrame claim)) return;
            RouteFloorEnemyClaim(senderID.m_SteamID, claim);
        }

        // Carries one claim only from the floor's holder to an occupant of that floor. The relay names the sender as holder.
        private void RouteFloorEnemyClaim(ulong sender, FloorEnemyHitFrame claim)
        {
            if (!IsHost || !TryGetSharedSessionEpoch(out ulong epoch) || claim.Incarnation != epoch) return;
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            ulong host = LocalSteamId();
            bool senderIsHolder = ledger.TryGetHolder(claim.Level, host, out ulong holder) && holder == sender;
            bool victimIsOccupant = ledger.IsOccupant(claim.Victim, claim.Level) &&
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(claim.Victim, epoch));
            if (!DungeonFloorEnemyRelayRule.Relays(senderIsHolder, victimIsOccupant, sender, claim.Victim, host))
                return;

            claim.Holder = sender;
            if (FloorEnemyHitFrameCodec.TryEncodeRelay(claim, out byte[] relay))
                SendSharedFrameTo(new CSteamID(claim.Victim), SubFloorEnemyHitRelay, relay);
        }

        // ---- Victim: the relayed hit (sub-type 26, from the host), applied to its own character only ----

        private void HandleFloorEnemyHitRelay(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            byte[] body = ReadRemaining(reader);
            if (!FloorEnemyHitFrameCodec.TryDecodeRelay(body, out FloorEnemyHitFrame relay)) return;
            bool fromHost = SteamP2PManager.IsExactCurrentLobbyOwner(senderID);
            bool sessionMatches = TryGetSharedSessionEpoch(out ulong epoch) && relay.Incarnation == epoch;
            if (!fromHost || !sessionMatches) return;

            ulong local = LocalSteamId();
            DungeonOccupancyLedger ledger = DungeonOccupancyLedger.Shared;
            bool holderKnown = ledger.TryGetHolder(relay.Level, senderID.m_SteamID, out ulong holder);
            bool loaded = DungeonFloorLiveSync.TryLoadedFloorLevel(out int loadedLevel) && loadedLevel == relay.Level;
            bool localOccupant = ledger.IsOccupant(local, relay.Level) &&
                ledger.IsAdmitted(new DungeonOccupancyLedger.Actor(local, epoch));
            if (!holderKnown || !DungeonFloorEnemyVictimRule.Admits(fromHost, sessionMatches, loaded, localOccupant,
                    relay.Holder, holder, relay.Victim, local, relay.Damage, LocalMaxHp()))
                return;

            if (!SteamIdCharacterResolver.TryResolveCurrentLocalWorldObject(out SteamIdCharacterHandle handle,
                    out WorldGameObject player, out _) || player == null || player.is_dead || player.hp <= 0f ||
                JoinHoldProtection.IsLocalKeeperHeld(player))
                return;

            // The native hit's own steps, on the victim's own character: its armor and invulnerability in DecHP,
            // then the hurt reaction turned away from the attacker.
            player.components.hp.DecHP(relay.Damage);
            if (player.components.character.enabled)
                player.components.character.OnWasDamaged(relay.Direction);
        }

        // The victim's maximum health, from its own save. Zero when it is not known, which refuses every hit.
        private static float LocalMaxHp()
        {
            GameSave save = MainGame.me?.save;
            return save == null ? 0f : save.max_hp;
        }
    }
}
