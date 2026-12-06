using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for the enemies of a floor the host does not hold (decision 101, slice d-floor2b6). The floor's
    // holder picks each enemy's target among the floor's players, and an enemy's hit on a remote occupant's
    // avatar is carried through the host to that occupant. No game, Unity or Steam types live here. The glue is in
    // CombatSync.FloorEnemies.cs, and the frames are in FloorEnemyHitFrameCodec.cs.

    /// <summary>One player the holder may pick as an enemy's target, with the facts the host's rule reads.</summary>
    internal struct FloorEnemyCandidate
    {
        public ulong SteamId;

        /// <summary>True when the player is an occupant of the floor. The holder is one.</summary>
        public bool Occupant;

        /// <summary>True when the player stands in the enemy's zone.</summary>
        public bool SameZone;

        public float DistanceSquared;
    }

    /// <summary>
    /// The holder's target rule for an enemy on its floor. Only the judge of an enemy picks its target: the host for
    /// a world enemy and for a floor it holds, the holder otherwise (<see cref="DungeonFloorHitJudge"/>). The
    /// candidates are the floor's players, the holder included, and the host's own ordering decides among them.
    /// </summary>
    internal static class DungeonFloorEnemyTargetRule
    {
        /// <summary>Whether this machine picks the target of an enemy.</summary>
        internal static bool PicksHere(bool floorEnemy, bool hostHoldsFloor, ulong holder, ulong host, ulong local)
        {
            return local != 0UL && DungeonFloorHitJudge.JudgeOf(floorEnemy, hostHoldsFloor, holder, host) == local;
        }

        /// <summary>A candidate counts only when it is a player of the floor.</summary>
        internal static bool Eligible(ulong candidate, bool occupant) => candidate != 0UL && occupant;

        /// <summary>
        /// The nearest eligible candidate in the same zone. Ties go to the lower Steam id, as
        /// <see cref="MobTargetPolicy.Prefer"/> orders them. Zero when no candidate qualifies.
        /// </summary>
        internal static ulong PickTarget(IList<FloorEnemyCandidate> candidates)
        {
            ulong selected = 0UL;
            float distance = float.PositiveInfinity;
            if (candidates == null) return 0UL;
            for (int i = 0; i < candidates.Count; i++)
            {
                FloorEnemyCandidate candidate = candidates[i];
                if (!Eligible(candidate.SteamId, candidate.Occupant) || !candidate.SameZone) continue;
                if (!MobTargetPolicy.Prefer(candidate.SteamId, candidate.DistanceSquared, selected, distance)) continue;
                selected = candidate.SteamId;
                distance = candidate.DistanceSquared;
            }
            return selected;
        }
    }

    /// <summary>
    /// The host's relay rule for an enemy's hit. The host carries a claim only when its sender is the floor's holder,
    /// the victim is an occupant of that floor, and the two are different machines. The host is in neither role.
    /// </summary>
    internal static class DungeonFloorEnemyRelayRule
    {
        internal static bool Relays(bool senderIsHolder, bool victimIsOccupant, ulong sender, ulong victim, ulong host)
        {
            return senderIsHolder && victimIsOccupant && sender != 0UL && victim != 0UL && host != 0UL &&
                sender != host && victim != host && victim != sender;
        }
    }

    /// <summary>
    /// The host's relay for its own floor. When the host holds the floor, the host is the holder, so it sends the hit
    /// to the occupant directly, naming itself as holder. The victim must be another occupant of that floor.
    /// </summary>
    internal static class DungeonFloorEnemyHostRelayRule
    {
        internal static bool RelaysFromHost(bool hostIsHolder, bool victimIsOccupant, ulong victim, ulong host)
        {
            return hostIsHolder && victimIsOccupant && victim != 0UL && host != 0UL && victim != host;
        }
    }

    /// <summary>What carries an enemy's hit on a remote avatar.</summary>
    internal enum DungeonFloorEnemyCarryAction : byte
    {
        /// <summary>Nothing is carried; the native path decides (the avatar's native write stays refused).</summary>
        Native = 0,

        /// <summary>A guest holder sends the claim to the host.</summary>
        SendClaim = 1,

        /// <summary>The host, as holder of its own floor, relays the hit to the victim.</summary>
        RelayFromHost = 2
    }

    /// <summary>
    /// The carry decision for one native hit on an avatar. Only an enemy on a floor this machine holds is carried,
    /// and only onto an avatar that is not this machine's own. A world enemy and the host's own avatar stay native,
    /// so no hit is applied on both the host's avatar and the victim. The same decision serves melee hits and
    /// projectile hits.
    /// </summary>
    internal static class DungeonFloorEnemyCarryRule
    {
        internal static DungeonFloorEnemyCarryAction Decide(bool floorEnemyHeldHere, bool victimRemote, bool hostIsSelf)
        {
            if (!floorEnemyHeldHere || !victimRemote) return DungeonFloorEnemyCarryAction.Native;
            return hostIsSelf ? DungeonFloorEnemyCarryAction.RelayFromHost : DungeonFloorEnemyCarryAction.SendClaim;
        }
    }

    /// <summary>The damage an enemy's hit may carry: finite, above zero, and at most the victim's maximum health.</summary>
    internal static class DungeonFloorEnemyDamage
    {
        internal static bool IsWithinBound(float damage, float maxHp)
        {
            return IsFinite(damage) && IsFinite(maxHp) && damage > 0f && maxHp > 0f && damage <= maxHp;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// The victim's admission of a relayed enemy hit. It takes the hit only from the host, in the current session,
    /// for the loaded floor it occupies, only from that floor's holder, only for itself, and only within the damage
    /// bound. The holder is never the victim.
    /// </summary>
    internal static class DungeonFloorEnemyVictimRule
    {
        internal static bool Admits(bool fromHost, bool sessionMatches, bool loadedAtLevel, bool localOccupant,
            ulong frameHolder, ulong holderOfFloor, ulong frameVictim, ulong local, float damage, float maxHp)
        {
            return fromHost && sessionMatches && loadedAtLevel && localOccupant && local != 0UL &&
                frameVictim == local && frameHolder != 0UL && frameHolder == holderOfFloor && frameHolder != local &&
                DungeonFloorEnemyDamage.IsWithinBound(damage, maxHp);
        }
    }
}
