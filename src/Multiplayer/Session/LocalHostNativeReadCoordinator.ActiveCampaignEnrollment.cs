using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class LocalHostNativeReadCoordinator
    {
        /// <summary>
        /// Validates the exact Stage-4 promoted source retained by an active
        /// campaign enrollment. This deliberately checks source lifetime,
        /// native roots, session, and generation without consulting the moving
        /// committed head or the original load-attempt freshness.
        /// </summary>
        internal static bool IsActiveCampaignEnrollmentSourceCurrent(
            object activeWorldCustody, GameSave exactSave,
            TypedCheckpointCustody admittedHead,
            WorldGenerationNativeRoots exactRoots,
            ActorOperationSessionBinding expectedSession,
            SteamP2PManager expectedTransport, ulong actorSteamId,
            ulong worldGenerationId)
        {
            if (!IsActiveCampaignEnrollmentSourcePassiveCurrent(
                    activeWorldCustody, exactSave, admittedHead, exactRoots,
                    expectedSession, expectedTransport, actorSteamId,
                    worldGenerationId))
                return false;

            // The owner/session check can query Steam and re-enter startup.
            // Recheck every retained root after it returns; never adopt a
            // replacement session or generation from the callback.
            if (!expectedTransport.IsCurrentWorldEntryAdmissionSession(
                    expectedSession))
                return false;

            return IsActiveCampaignEnrollmentSourcePassiveCurrent(
                activeWorldCustody, exactSave, admittedHead, exactRoots,
                expectedSession, expectedTransport, actorSteamId,
                worldGenerationId);
        }

        /// <summary>
        /// Callback-free closure over the exact promoted source and native
        /// roots. Call this after any Steam/session query so reentrant changes
        /// cannot be hidden by a second callback-bearing validation pass.
        /// </summary>
        internal static bool IsActiveCampaignEnrollmentSourcePassiveCurrent(
            object activeWorldCustody, GameSave exactSave,
            TypedCheckpointCustody admittedHead,
            WorldGenerationNativeRoots exactRoots,
            ActorOperationSessionBinding expectedSession,
            SteamP2PManager expectedTransport, ulong actorSteamId,
            ulong worldGenerationId)
        {
            if (exactSave == null || admittedHead == null || exactRoots == null ||
                expectedSession == null || expectedTransport == null ||
                actorSteamId == 0UL || worldGenerationId == 0UL ||
                expectedSession.LocalActorSteamId != actorSteamId ||
                !ReferenceEquals(SteamP2PManager.Instance, expectedTransport) ||
                !ReferenceEquals(expectedTransport.WorldEntryAdmissionSession,
                    expectedSession) ||
                !expectedTransport.IsActiveWorldGenerationCurrent(
                    expectedSession, worldGenerationId, exactRoots) ||
                !exactRoots.IsCurrent())
                return false;

            if (activeWorldCustody is ActiveTypedWorldCustody active)
            {
                if (!ReferenceEquals(active.Transport, expectedTransport) ||
                    !ReferenceEquals(active.Session, expectedSession) ||
                    active.GenerationId != worldGenerationId ||
                    !ReferenceEquals(active.Roots, exactRoots))
                    return false;

                return IsCapturedTypedStartupCustodyCurrent(activeWorldCustody,
                    exactSave, admittedHead, exactRoots);
            }

            // Received existing saves retain the same installed typed source
            // through NativeWorldSnapshotRetention. Its passive predicate pins
            // the exact receiver, actor/session, materialization, decoded save,
            // roots, and generation while allowing later same-world attempts.
            return SaveTransferManager.IsPromotedReceivedTypedWorldCurrent(
                activeWorldCustody, exactSave, admittedHead, exactRoots);
        }
    }
}
