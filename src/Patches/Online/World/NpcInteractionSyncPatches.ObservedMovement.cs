using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class NpcInteractionSyncPatches
    {
        internal static bool RunPendingRemoteNpcActivationStage(
            Func<bool> ownerCurrent,
            Action activationStage,
            Action<Exception> onFailure)
        {
            if (!IsActivationOwnerCurrent(ownerCurrent))
                return false;

            try
            {
                activationStage?.Invoke();
            }
            catch (Exception ex)
            {
                // The failure handler receives the captured owner, not merely
                // its SteamID. Its cleanup must still revalidate that identity.
                onFailure?.Invoke(ex);
                return false;
            }

            return IsActivationOwnerCurrent(ownerCurrent);
        }

        private static bool IsActivationOwnerCurrent(Func<bool> ownerCurrent)
        {
            if (ownerCurrent == null)
                return false;
            try { return ownerCurrent(); }
            catch { return false; }
        }

        internal static bool TryMatchPendingRemoteNpcActivationCleanup(
            object expectedPending,
            object expectedPresentationIdentity,
            object currentPending,
            object currentPresentationIdentity,
            bool activeActorBindingMatches,
            out bool pendingMatches,
            out bool activeMatches)
        {
            pendingMatches = expectedPending != null &&
                ReferenceEquals(currentPending, expectedPending);
            activeMatches = expectedPresentationIdentity != null &&
                activeActorBindingMatches &&
                ReferenceEquals(currentPresentationIdentity, expectedPresentationIdentity) &&
                (currentPending == null || pendingMatches);
            return pendingMatches || activeMatches;
        }

        internal static bool RequiresObservedNpcMovementOwner(CSteamID senderID) =>
            senderID != CSteamID.Nil && observedNpcInteractionParticipating &&
            observedNpcInteractionSender == senderID &&
            observedNpcPresentationIdentity != null;

        /// <summary>
        /// Retain the exact manager movement token on the NPC presentation that
        /// admitted it. The sender ID alone is not sufficient: a later NPC
        /// interaction by the same peer has a different presentation identity.
        /// </summary>
        internal static bool TryCaptureObservedNpcMovementPresentation(
            CSteamID senderID,
            ObservedMovementPresentation presentation)
        {
            object owner = observedNpcPresentationIdentity;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            CharacterActorContext actor = observedNpcInteractionActor;
            if (senderID == CSteamID.Nil || presentation == null || owner == null ||
                !observedNpcInteractionParticipating ||
                observedNpcInteractionSender != senderID || actor == null ||
                presentation.SenderID != senderID ||
                !actor.IsSameCurrentAdmissionAs(presentation.Actor) ||
                online == null ||
                !online.IsObservedMovementPresentationCurrent(presentation))
            {
                return false;
            }

            ObservedMovementPresentation previous =
                observedNpcMovementPresentation;
            if (previous != null && !ReferenceEquals(previous, presentation) &&
                online.IsObservedMovementPresentationSelected(previous))
            {
                return false;
            }

            observedNpcMovementPresentation = presentation;
            observedNpcMovementPresentationIdentity = owner;
            if (ReferenceEquals(observedNpcPresentationIdentity, owner) &&
                ReferenceEquals(observedNpcMovementPresentation, presentation) &&
                ReferenceEquals(observedNpcMovementPresentationIdentity, owner) &&
                ReferenceEquals(observedNpcInteractionActor, actor) &&
                online.IsObservedMovementPresentationCurrent(presentation))
            {
                return true;
            }

            if (ReferenceEquals(observedNpcMovementPresentation, presentation) &&
                ReferenceEquals(observedNpcMovementPresentationIdentity, owner))
            {
                observedNpcMovementPresentation = null;
                observedNpcMovementPresentationIdentity = null;
            }
            return false;
        }

        /// <summary>
        /// Detach before invoking native cleanup so a reentrant presentation
        /// cannot be cleared by the old interaction's continuation.
        /// </summary>
        internal static ObservedMovementPresentation
            DetachObservedNpcMovementPresentation()
        {
            ObservedMovementPresentation presentation =
                observedNpcMovementPresentation;
            object owner = observedNpcMovementPresentationIdentity;
            observedNpcMovementPresentation = null;
            observedNpcMovementPresentationIdentity = null;

            return presentation != null && owner != null &&
                ReferenceEquals(owner, observedNpcPresentationIdentity)
                    ? presentation
                    : null;
        }

        /// <summary>
        /// Release only the previously detached token. This deliberately has no
        /// actor- or global-selection fallback.
        /// </summary>
        internal static bool EndDetachedObservedNpcMovementPresentation(
            ObservedMovementPresentation presentation,
            string reason)
        {
            if (presentation == null)
                return false;

            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null &&
                online.EndObservedCutsceneFollow(presentation, reason);
        }
    }
}
