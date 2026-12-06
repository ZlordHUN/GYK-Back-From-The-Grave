using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Progression;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class CutsceneSyncPatches
    {
        /// <summary>
        /// Payload and presentation state for one received peer FlowScript.
        /// The retained holding is distinct from the singleton physical
        /// presentation slot: queued owners keep this exact state without
        /// acquiring controls, camera, NPC, or campaign authority.
        /// </summary>
        internal sealed class RemoteCutsceneSession
        {
            public CSteamID SenderID;
            public CharacterActorContext Actor;
            public RetainedCutsceneSessionRecord Holding;
            public object WorldNamespace;
            public ulong WorldGeneration;
            public string ScriptName;
            public Vector3 OriginWorldPos;
            public byte Facing;
            public string OriginZoneId;
            // The sender's number for this one run of the script; its finish must name the same run.
            public uint RunId;
            // The start was sent to a late joiner: the script is never mirrored from its start here.
            public bool LateJoin;
            public float StartedAt;
            public bool IsParticipating;
            public bool JoinWalkStarted;
            public bool MirrorsLocalExecution;
            public bool ScopeRejectionLogged;
            public bool CampaignSideEffectsAuthorized;
            public CutsceneCameraState CameraState;
            public ObservedControlLease ParticipationControlLease;
            public ObservedMovementPresentation MovementPresentation;
            // The shared dialogue this participant joined with a live observed
            // scene; released when its participation ends.
            public MirroredCutsceneDialogueLifetime ObservedDialogueLifetime;
            public ObserverCameraPresentationToken CameraToken;
            public bool CameraOwnershipRevoked;
            // A late joiner retries the sender's camera target for a short
            // window: the join can land mid-teleport, and the teleport's own
            // camera reset then undoes the first apply.
            public float CameraRetryUntil;
            public float NextCameraRetryAt;
            public bool CameraRefusalLogged;
            public bool CameraRetakeUsed;
            public bool NeedsActivation;
            public bool HasScope;
            public bool RequireProximity;
            public bool CompletionWasSelected;
            public bool CampaignSideEffectsAuthorizationInProgress;
        }
    }
}
