using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One exact local observer presentation. The reference itself is the
    /// presentation token: two presentations from the same admitted actor never
    /// share movement state or cleanup authority.
    /// </summary>
    internal sealed class ObservedMovementPresentation
    {
        internal readonly CSteamID SenderID;
        internal CharacterActorContext Actor;
        internal readonly object PresentationIdentity = new object();
        internal ObservedCutsceneMovement NativeLease;
        internal bool Active = true;

        internal bool WalkInProgress;
        internal bool BypassNextCutsceneWalkScopeCheck;
        internal Vector3 WalkTargetPos;
        internal byte WalkTargetFacing;
        internal float WalkStartTime;
        internal float WalkFacingHoldUntil;
        internal bool WalkSpeedStored;
        internal float WalkOriginalSpeed;

        internal bool FollowActive;
        internal bool FollowMoving;
        internal bool FollowMovementIssued;
        internal float FollowNextCheckTime;
        internal bool FollowSpeedStored;
        internal float FollowOriginalSpeed;

        internal ObservedMovementPresentation(
            CSteamID senderID,
            CharacterActorContext actor)
        {
            SenderID = senderID;
            Actor = actor;
        }
    }
}
