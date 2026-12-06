using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// Stage fresh-host membership invisibly until the admitted native tail
        /// returns normally. The released owner supplies the exact install proof.
        /// </summary>
        internal bool TryStageFreshHostNativeWorldEntry(
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            GameLoadSync owner,
            object cycle,
            object exactFreshStage,
            out WorldPresentationMembership.TypedWorldEntryPromotion promotion)
        {
            promotion = null;
            if (session == null || attempt == null || owner == null ||
                cycle == null || exactFreshStage == null || MainGame.game_started ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId ||
                !ReferenceEquals(GameLoadSync.Instance, owner) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !attempt.IsNewGame || !attempt.MatchesSession(session) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !owner.IsFreshHostWorldEntryStageCurrentForTransport(
                    exactFreshStage, session, attempt, cycle,
                    requireCompletedIntro: false, invokeNativeCallbacks: true) ||
                !IsCurrentWorldEntrySession(session) ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                MainGame.game_started ||
                !owner.IsFreshHostWorldEntryStageCurrentForTransport(
                    exactFreshStage, session, attempt, cycle,
                    requireCompletedIntro: false, invokeNativeCallbacks: false))
                return false;

            if (!worldPresentationMembership.TryStageTypedWorldEntry(
                    session, attempt, exactFreshStage, out promotion))
                return false;
            return promotion.IsCurrentPassive(exactFreshStage) &&
                owner.IsFreshHostWorldEntryStageCurrentForTransport(
                    exactFreshStage, session, attempt, cycle,
                    requireCompletedIntro: false, invokeNativeCallbacks: false) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt);
        }

        internal bool TryCancelFreshHostNativeWorldEntry(
            WorldPresentationMembership.TypedWorldEntryPromotion promotion,
            object exactFreshStage) =>
            worldPresentationMembership.TryCancelTypedWorldEntry(promotion,
                exactFreshStage);

        internal bool TryCompleteFreshHostNativeWorldEntry(
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            GameLoadSync owner,
            object cycle,
            object exactFreshStage,
            WorldPresentationMembership.TypedWorldEntryPromotion promotion)
        {
            if (session == null || attempt == null || owner == null ||
                cycle == null || exactFreshStage == null || promotion == null ||
                !MainGame.game_started ||
                session.Role != ActorOperationSessionRole.Host ||
                session.LocalActorSteamId != session.HostSteamId ||
                !ReferenceEquals(GameLoadSync.Instance, owner) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !attempt.IsNewGame || !attempt.MatchesSession(session) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !owner.IsFreshHostWorldEntryStageCurrentForTransport(
                    exactFreshStage, session, attempt, cycle,
                    requireCompletedIntro: true, invokeNativeCallbacks: false) ||
                !IsCurrentWorldEntrySession(session) ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !MainGame.game_started ||
                !owner.IsFreshHostWorldEntryStageCurrentForTransport(
                    exactFreshStage, session, attempt, cycle,
                    requireCompletedIntro: true, invokeNativeCallbacks: false) ||
                !promotion.IsCurrentPassive(exactFreshStage))
                return false;

            if (!worldPresentationMembership.TryCompleteTypedWorldEntry(
                    promotion, exactFreshStage, MainGame.game_started))
                return false;
            BroadcastWorldParticipantRoster();
            return ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                worldPresentationMembership.HasEnteredWorld(session,
                    MainGame.game_started);
        }
    }
}
