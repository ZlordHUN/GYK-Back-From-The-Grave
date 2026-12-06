using System;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        private WorldEntryLoadAttempt localConversionReadAttempt;
        private object localConversionReadCycle;

        /// <summary>
        /// Creates a private native-read cycle. It owns the exact reserved
        /// attempt without entering the group Ready/Prepared barrier or sending
        /// any peer message.
        /// </summary>
        internal bool BeginLocalConversionReadCycle(
            WorldEntryLoadAttempt attempt, out object cycle)
        {
            cycle = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            if (attempt == null || !ReferenceEquals(this, Instance) ||
                MainGame.game_started || isWaitingForSync ||
                worldEntryCycle != null || worldEntryAttempt != null ||
                localConversionReadCycle != null ||
                session?.Role != ActorOperationSessionRole.Host ||
                !attempt.MatchesSession(session) ||
                !ReferenceEquals(transport?.ActiveWorldEntryAttempt, attempt) ||
                !transport.IsCurrentWorldEntryAttempt(attempt))
                return false;

            object candidate = new object();
            worldEntryCycle = candidate;
            worldEntryAttempt = attempt;
            localConversionReadCycle = candidate;
            localConversionReadAttempt = attempt;
            if (!IsCurrentLocalConversionReadOwner(candidate, attempt))
            {
                if (ReferenceEquals(worldEntryCycle, candidate) &&
                    ReferenceEquals(worldEntryAttempt, attempt))
                {
                    worldEntryCycle = null;
                    worldEntryAttempt = null;
                }
                localConversionReadCycle = null;
                localConversionReadAttempt = null;
                return false;
            }

            cycle = candidate;
            return true;
        }

        /// <summary>
        /// Passive ownership check used only by conversion-only native reads.
        /// Ordinary native startup continues to require IsCurrentNativeReadOwner,
        /// which also requires the real group synchronization wait.
        /// </summary>
        internal bool IsCurrentLocalConversionReadOwner(
            object cycle, WorldEntryLoadAttempt attempt)
        {
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            return ReferenceEquals(this, Instance) && cycle != null &&
                attempt != null && ReferenceEquals(localConversionReadCycle, cycle) &&
                ReferenceEquals(localConversionReadAttempt, attempt) &&
                ReferenceEquals(worldEntryCycle, cycle) &&
                ReferenceEquals(worldEntryAttempt, attempt) && !worldEntryFailed &&
                !isWaitingForSync && !MainGame.game_started &&
                session?.Role == ActorOperationSessionRole.Host &&
                attempt.MatchesSession(session) &&
                ReferenceEquals(transport?.ActiveWorldEntryAttempt, attempt);
        }

        /// <summary>
        /// Retires the exact private cycle after the native reader has restored
        /// the pre-read roots. A superseding ordinary cycle is never reset.
        /// </summary>
        internal bool RetireLocalConversionReadCycle(
            WorldEntryLoadAttempt attempt, object cycle)
        {
            if (attempt == null || cycle == null ||
                !ReferenceEquals(localConversionReadCycle, cycle) ||
                !ReferenceEquals(localConversionReadAttempt, attempt) ||
                !ReferenceEquals(worldEntryCycle, cycle) ||
                !ReferenceEquals(worldEntryAttempt, attempt))
                return false;
            worldEntryCycle = null;
            worldEntryAttempt = null;
            localConversionReadCycle = null;
            localConversionReadAttempt = null;
            return worldEntryCycle == null && worldEntryAttempt == null &&
                localConversionReadCycle == null && localConversionReadAttempt == null;
        }

        private void RetireLocalConversionReadCycleForReset(
            object cycle, WorldEntryLoadAttempt attempt)
        {
            if (cycle == null || attempt == null ||
                !ReferenceEquals(localConversionReadCycle, cycle) ||
                !ReferenceEquals(localConversionReadAttempt, attempt))
                return;

            SteamP2PManager.Instance?
                .RetireLocalConversionWorldEntryForCycleReset(attempt);
            localConversionReadCycle = null;
            localConversionReadAttempt = null;
        }
    }
}
