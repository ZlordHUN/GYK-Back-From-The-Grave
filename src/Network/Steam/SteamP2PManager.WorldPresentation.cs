using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamP2PManager
    {
        /// <summary>
        /// True only for a peer already committed to this session's world-presentation roster. Completed lobby
        /// admission and a pending running-join attempt are not proof that the peer has entered the live world.
        /// </summary>
        internal bool HasPeersEnteredCurrentWorld(ActorOperationSessionBinding session) =>
            session != null && ReferenceEquals(worldEntrySession, session) &&
            worldPresentationMembership.HasPeersEnteredWorld(session, MainGame.game_started);

        private bool IsWorldPresentationSessionEntered(
            ActorOperationSessionBinding session) =>
            ReferenceEquals(worldEntrySession, session) &&
            worldPresentationMembership.HasEnteredWorld(session,
                MainGame.game_started);

        /// <summary>
        /// The world entry attempt only while it is still loading. A finished
        /// entry keeps its attempt recorded for the whole session (it is the
        /// session's reservation), so ActiveWorldEntryAttempt alone does not
        /// mean a load is in progress (live 12-03: every observer camera hand-off
        /// was refused as "world entry in progress" long after the join).
        /// </summary>
        internal WorldEntryLoadAttempt LoadingWorldEntryAttempt
        {
            get
            {
                WorldEntryLoadAttempt attempt = activeWorldEntryAttempt;
                ActorOperationSessionBinding session = worldEntrySession;
                if (attempt == null || session == null) return attempt;
                return IsWorldPresentationSessionEntered(session) ? null : attempt;
            }
        }

        internal bool PromoteWorldEntryToPresentation(WorldEntryLoadAttempt attempt)
        {
            ActorOperationSessionBinding session = worldEntrySession;
            if (attempt == null || session == null ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !IsCurrentWorldEntryAttempt(attempt) || !MainGame.game_started ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !ReferenceEquals(worldEntrySession, session))
                return false;

            if (!worldPresentationMembership.PromoteSuccessfulWorldEntry(
                    session, attempt, MainGame.game_started))
                return false;
            if (session.Role == ActorOperationSessionRole.Host)
                BroadcastWorldParticipantRoster();
            return ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt);
        }

        /// <summary>
        /// Stage a typed native startup only after GameLoadSync has validated
        /// its exact owned Ready/Prepared barrier and held Intro. Transport
        /// session/attempt checks may invoke native callbacks, so the owner
        /// revalidates its private stage identity as the final callback-free
        /// fence before staging.
        /// </summary>
        internal bool TryStageTypedNativeWorldEntry(
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            GameLoadSync owner,
            object cycle,
            object startupStage,
            out WorldPresentationMembership.TypedWorldEntryPromotion promotion)
        {
            promotion = null;
            if (session == null || attempt == null || owner == null ||
                cycle == null || startupStage == null || MainGame.game_started ||
                !ReferenceEquals(GameLoadSync.Instance, owner) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !attempt.MatchesSession(session) ||
                !owner.IsTypedNativeWorldEntryStageCurrentForTransport(
                    startupStage, session, attempt, cycle,
                    requireReleasedIntro: false, invokeNativeCallbacks: true) ||
                !IsCurrentWorldEntrySession(session) ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                MainGame.game_started ||
                !owner.IsTypedNativeWorldEntryStageCurrentForTransport(
                    startupStage, session, attempt, cycle,
                    requireReleasedIntro: false, invokeNativeCallbacks: false))
                return false;

            if (!worldPresentationMembership.TryStageTypedWorldEntry(
                    session, attempt, startupStage, out promotion))
                return false;
            return promotion.IsCurrentPassive(startupStage) &&
                owner.IsTypedNativeWorldEntryStageCurrentForTransport(
                    startupStage, session, attempt, cycle,
                    requireReleasedIntro: false, invokeNativeCallbacks: false) &&
                ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt);
        }

        internal bool TryCancelTypedNativeWorldEntryPromotion(
            WorldPresentationMembership.TypedWorldEntryPromotion promotion,
            object exactStartupProof) =>
            worldPresentationMembership.TryCancelTypedWorldEntry(promotion,
                exactStartupProof);

        /// <summary>
        /// Commit the staged membership only after the typed native tail has
        /// completed. A fresh authenticated session/attempt check is followed
        /// by the exact stage proof and a callback-free membership mutation;
        /// only then can a host publish the completed roster.
        /// </summary>
        internal bool TryCompleteTypedNativeWorldEntry(
            ActorOperationSessionBinding session,
            WorldEntryLoadAttempt attempt,
            GameLoadSync owner,
            object cycle,
            object startupStage,
            WorldPresentationMembership.TypedWorldEntryPromotion promotion)
        {
            if (session == null || attempt == null || owner == null ||
                cycle == null || startupStage == null || promotion == null ||
                !MainGame.game_started ||
                !ReferenceEquals(GameLoadSync.Instance, owner) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !attempt.Contains(session.LocalActorSteamId) ||
                !attempt.MatchesSession(session) ||
                !owner.IsTypedNativeWorldEntryStageCurrentForTransport(
                    startupStage, session, attempt, cycle,
                    requireReleasedIntro: true, invokeNativeCallbacks: false) ||
                !IsCurrentWorldEntrySession(session) ||
                !IsCurrentWorldEntryAttempt(attempt) ||
                !ReferenceEquals(worldEntrySession, session) ||
                !ReferenceEquals(activeWorldEntryAttempt, attempt) ||
                !MainGame.game_started ||
                !owner.IsTypedNativeWorldEntryStageCurrentForTransport(
                    startupStage, session, attempt, cycle,
                    requireReleasedIntro: true, invokeNativeCallbacks: false) ||
                !promotion.IsCurrentPassive(startupStage))
                return false;

            if (!worldPresentationMembership.TryCompleteTypedWorldEntry(
                    promotion, startupStage, MainGame.game_started))
                return false;
            if (session.Role == ActorOperationSessionRole.Host)
                BroadcastWorldParticipantRoster();
            return ReferenceEquals(worldEntrySession, session) &&
                ReferenceEquals(activeWorldEntryAttempt, attempt) &&
                worldPresentationMembership.HasEnteredWorld(session,
                    MainGame.game_started);
        }

    }
}
