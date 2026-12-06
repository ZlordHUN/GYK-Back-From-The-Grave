using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private void Update()
        {
            if (!IsEnabled())
                return;

            bool joinerActive = IsJoinerSessionActive();
            if (wasJoinerSessionActive && !joinerActive)
            {
                CharacterHandleContinuation preparation = pendingCharacterContinuation;
                // The pre-spawn installed marker deliberately survives successful
                // restoration: it proves idempotence and retains the character
                // binding for later save commits. It is NOT unfinished work.
                bool loadWasInFlight = applyCoroutine != null ||
                    pendingLoadProfile != null || nativeNewGameCharacterArmed;
                bool hadPreparedCharacter = loadWasInFlight ||
                    pendingProfileInstalledBeforeSpawn || preparation != null;

                // Even a normal departure must reject delayed pre-spawn callbacks
                // until teardown reaches the stable menu boundary. Otherwise the
                // cancelled host download could look like a trusted local load.
                if (hadPreparedCharacter)
                    rejectedPreparedLoad = true;

                if (loadWasInFlight)
                {
                    AbortFailedLiveCharacterRestore(
                        "the multiplayer session ended during character restore");
                }
                else
                {
                    ClearPreparedCharacterSessionState(preparation);
                }
            }
            else if (rejectedPreparedLoad && IsPreparedCharacterTeardownComplete())
            {
                rejectedPreparedLoad = false;
            }

            wasJoinerSessionActive = joinerActive;
        }

        private bool ClearPreparedCharacterSessionState(
            CharacterHandleContinuation expectedPreparation = null)
        {
            if (expectedPreparation != null &&
                !ReferenceEquals(pendingCharacterContinuation, expectedPreparation))
                return false;
            CharacterHandleContinuation clearingPreparation = pendingCharacterContinuation;
            object clearingAttempt = preparedCharacterLoadAttempt;
            CosmeticsSync.Instance?.ClearInstalledCharacterCosmetics();
            // A callback may prepare the same character continuation again. The
            // retained attempt marker distinguishes that successor from this
            // cancellation and keeps its profile state out of the old cleanup.
            if (!ReferenceEquals(pendingCharacterContinuation, clearingPreparation) ||
                !ReferenceEquals(preparedCharacterLoadAttempt, clearingAttempt))
                return false;
            MixedCharacterLiveCustody.RetirePending(clearingPreparation);
            activeRestoreContinuation = null;
            pendingLoadProfile = null;
            // WP-6 stage 2 (iii-a): the live payer marker belongs to this preparation's session and character.
            LocalPayerCreditMarkerStore.Local.Clear();
            activeSourceCapsuleCustody = null;
            ClearVerifiedCampaignHead();
            pendingCharacterHandle = null;
            pendingCharacterContinuation = null;
            ClearInstalledCharacterTarget();
            pendingProfileInstalledBeforeSpawn = false;
            nativeNewGameCharacterArmed = false;
            activeSaveHash = string.Empty;
            activeWorldSeed = -1;
            appliedThisSession = false;
            return true;
        }

        private bool IsPreparedCharacterTeardownComplete()
        {
            try
            {
                return applyCoroutine == null && pendingLoadProfile == null &&
                       !pendingProfileInstalledBeforeSpawn && !nativeNewGameCharacterArmed &&
                       !MainGame.game_started &&
                       SteamLobbyManager.Instance?.IsInLobby != true &&
                       !LoadingGUI.is_shown;
            }
            catch
            {
                // Keep the latch closed until a complete teardown can be proved.
                return false;
            }
        }
    }
}
