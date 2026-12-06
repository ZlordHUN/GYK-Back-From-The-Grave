using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        private WorldEntryLoadAttempt localConversionWorldEntryAttempt;
        private ActorOperationSessionBinding localConversionWorldEntrySession;

        /// <summary>
        /// Reserves a host-owned attempt for the local legacy preflight read.
        /// This stages the native generation needed by the authenticated reader,
        /// but deliberately does not consume the lobby's one start, track peer
        /// readiness, or advertise GAME_START.
        /// </summary>
        internal bool TryReserveLocalConversionWorldEntryLoad(
            string saveSlotName, out WorldEntryLoadAttempt attempt)
        {
            attempt = null;
            RetireStaleLocalConversionWorldEntryToken();
            ActorOperationSessionBinding session = worldEntrySession;
            if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                MainGame.game_started || !worldEntryAdmissionAllowsStart ||
                session?.Role != ActorOperationSessionRole.Host ||
                activeWorldEntryAttempt != null ||
                localConversionWorldEntryAttempt != null ||
                claimedWorldEntrySessions.Contains(WorldEntrySessionKey(session)) ||
                string.IsNullOrEmpty(saveSlotName) ||
                !TryReadWorldEntryRoster(session, out List<ulong> roster) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) ||
                !worldEntryAdmissionAllowsStart || MainGame.game_started ||
                activeWorldEntryAttempt != null)
                return false;

            ulong generation = CreateNonzeroRandomId();
            ulong loadId = CreateNonzeroRandomId();
            if (generation == 0UL || loadId == 0UL ||
                !WorldEntryLoadAttempt.TryCreate(session, generation, loadId,
                    isNewGame: false, saveSlotName, roster,
                    out WorldEntryLoadAttempt candidate) ||
                !IsWorldEntryAttemptRosterExactAtAdmission(candidate, session) ||
                !WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||
                !ReferenceEquals(worldEntrySession, session) ||
                activeWorldEntryAttempt != null || MainGame.game_started)
                return false;

            activeWorldEntryAttempt = candidate;
            AdvanceWorldEntryAttemptGeneration();
            localConversionWorldEntryAttempt = candidate;
            localConversionWorldEntrySession = session;
            if (!StageWorldGeneration(candidate, session, runningJoin: false))
            {
                if (ReferenceEquals(activeWorldEntryAttempt, candidate))
                {
                    activeWorldEntryAttempt = null;
                    RetirePendingUnstartedGeneration(candidate);
                    AdvanceWorldEntryAttemptGeneration();
                }
                localConversionWorldEntryAttempt = null;
                localConversionWorldEntrySession = null;
                return false;
            }

            if (!ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, candidate) ||
                !ReferenceEquals(pendingWorldGenerationAttempt, candidate) ||
                worldEntryStartDispatched || MainGame.game_started)
            {
                TryRetireLocalConversionWorldEntryLoad(candidate);
                return false;
            }

            attempt = candidate;
            return true;
        }

        /// <summary>
        /// Retires only the still-unpublished attempt created for a local
        /// conversion read. It leaves the lobby session and its Ready roster
        /// available for the later ordinary managed-slot start.
        /// </summary>
        internal bool TryRetireLocalConversionWorldEntryLoad(
            WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (attempt == null || session?.Role != ActorOperationSessionRole.Host ||
                !ReferenceEquals(localConversionWorldEntryAttempt, attempt) ||
                !ReferenceEquals(localConversionWorldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !attempt.MatchesSession(session) || worldEntryStartDispatched ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(this, Instance))
                return false;

            RetireRunningJoinAttemptRecords(attempt);
            RetirePendingUnstartedGeneration(attempt);
            activeWorldEntryAttempt = null;
            AdvanceWorldEntryAttemptGeneration();
            localConversionWorldEntryAttempt = null;
            localConversionWorldEntrySession = null;
            return ReferenceEquals(worldEntrySession, session) &&
                activeWorldEntryAttempt == null && !worldEntryStartDispatched;
        }

        internal void RetireLocalConversionWorldEntryForCycleReset(
            WorldEntryLoadAttempt attempt)
        {
            if (attempt == null ||
                !ReferenceEquals(localConversionWorldEntryAttempt, attempt))
                return;
            if (!TryRetireLocalConversionWorldEntryLoad(attempt))
            {
                ActorOperationSessionBinding ownedSession =
                    localConversionWorldEntrySession;
                if (ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                    ReferenceEquals(worldEntrySession, ownedSession))
                {
                    RetirePendingUnstartedGeneration(attempt);
                    activeWorldEntryAttempt = null;
                    worldEntryStartDispatched = false;
                    AdvanceWorldEntryAttemptGeneration();
                }
                localConversionWorldEntryAttempt = null;
                localConversionWorldEntrySession = null;
            }
        }

        private void RetireStaleLocalConversionWorldEntryToken()
        {
            WorldEntryLoadAttempt attempt = localConversionWorldEntryAttempt;
            ActorOperationSessionBinding session = localConversionWorldEntrySession;
            if (attempt == null ||
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                ReferenceEquals(worldEntrySession, session))
                return;
            RetirePendingUnstartedGeneration(attempt);
            localConversionWorldEntryAttempt = null;
            localConversionWorldEntrySession = null;
        }
    }
}
