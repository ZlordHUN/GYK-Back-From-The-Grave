using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for a hit on a mirrored floor (decision 101, slice d-floor2b5). An occupant's hit on a
    // mirror is sent through the host to the floor's holder, which judges it on its own native mob. The
    // holder's verdict goes back to the sender only. No game, Unity or Steam types live here. The glue is
    // in CombatSync.FloorHits.cs, and the frames are in FloorHitFrameCodec.cs.

    /// <summary>
    /// Who judges a hit on an enemy. The host judges a world enemy and an enemy on a floor the host holds. The
    /// floor's holder judges an enemy on any other floor. Zero when nobody can judge it.
    /// </summary>
    internal static class DungeonFloorHitJudge
    {
        internal static ulong JudgeOf(bool floorEnemy, bool hostHoldsFloor, ulong holder, ulong host)
        {
            if (!floorEnemy || hostHoldsFloor) return host;
            return holder;
        }
    }

    /// <summary>What the host does with an intent it received from a member.</summary>
    internal enum DungeonFloorHitRelayAction : byte
    {
        Refuse = 0,
        JudgeHere = 1,
        RelayToHolder = 2
    }

    /// <summary>
    /// The host's relay rule. An intent is relayed only from an occupant of the floor to that floor's holder. When
    /// the host is the holder it judges the intent itself. Anything else is refused, and nothing is sent.
    /// </summary>
    internal static class DungeonFloorHitRelay
    {
        internal static DungeonFloorHitRelayAction Decide(bool attackerIsOccupant, bool hasHolder, ulong holder,
            ulong host, ulong attacker)
        {
            if (!attackerIsOccupant || !hasHolder || holder == 0UL || host == 0UL || attacker == 0UL || holder == attacker)
                return DungeonFloorHitRelayAction.Refuse;
            return holder == host ? DungeonFloorHitRelayAction.JudgeHere : DungeonFloorHitRelayAction.RelayToHolder;
        }
    }

    /// <summary>
    /// The holder's admission of an intent. It takes an intent only from the host, in the current session, for a
    /// floor it holds and has loaded, from an occupant of that floor that is not the holder itself.
    /// </summary>
    internal static class DungeonFloorHitHolderRule
    {
        internal static bool Admits(bool fromHost, bool sessionMatches, bool holdsLoadedFloor, bool attackerIsOccupant,
            ulong attacker, ulong local)
        {
            return fromHost && sessionMatches && holdsLoadedFloor && attackerIsOccupant &&
                attacker != 0UL && attacker != local;
        }
    }

    /// <summary>
    /// The host's return rule for a verdict. A verdict is forwarded only when it comes from the floor's holder, and
    /// only to the occupant that sent the intent. The host keeps nothing for it.
    /// </summary>
    internal static class DungeonFloorHitVerdictRule
    {
        internal static bool ForwardToAttacker(bool fromHolder, ulong attacker, ulong host)
        {
            return fromHolder && attacker != 0UL && attacker != host;
        }
    }

    /// <summary>
    /// The damage an occupant's native write on a mirror asks for. A write that does not lower the hit points asks
    /// for nothing. The mirror keeps its own hit points either way.
    /// </summary>
    internal static class DungeonFloorHitClaim
    {
        internal static bool TryClaim(float before, float after, float maximumHp, out float claim)
        {
            claim = 0f;
            if (float.IsNaN(before) || float.IsInfinity(before) || float.IsNaN(after) || float.IsInfinity(after))
                return false;
            float delta = before - after;
            if (!(delta > 0f) || float.IsInfinity(delta))
                return false;
            claim = HitArbitrationPolicy.CanonicalizeNativeDamage(delta, maximumHp);
            if (!(claim > 0f))
                return false;
            return true;
        }
    }
}
