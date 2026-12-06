using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Callback-free precheck, run before the released native completion is
        /// claimed: the host's own character spawn for its exact released save
        /// can take the trusted-local route (no joiner, typed, or prepared
        /// character state is pending).
        /// </summary>
        internal bool CanAdmitReleasedNativeBootstrapHostLoad(GameSave save, out string error)
        {
            error = "the released host character route is not available";
            if (save == null || rejectedPreparedLoad || pendingLoadProfile != null ||
                nativeNewGameCharacterArmed || pendingProfileInstalledBeforeSpawn ||
                IsJoinerLoadContext() ||
                LocalHostNativeReadCoordinator.IsTypedCheckpointRequiredForExactSave(save))
                return false;
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// The exact released native new-game host world admits its own fresh
        /// host character once, for its exact released save and slot.
        /// </summary>
        partial void AdmitReleasedNativeBootstrapHostLoad(MainGame game, GameSave save,
            ref bool admitted)
        {
            admitted = NativeCampaignBootstrapCoordinator.TryClaimReleasedHostCharacterLoad(
                game, save);
        }

        partial void CheckReleasedNativeBootstrapHostLoad(MainGame game, GameSave save,
            ref bool current)
        {
            current = NativeCampaignBootstrapCoordinator.IsReleasedHostCharacterLoadCurrent(
                game, save);
        }

        partial void BindReleasedNativeBootstrapHostCharacterInstall(
            MainGame game, GameSave save, Item installedItem,
            GameRes installedParameters, Func<bool> isCurrent,
            ref bool admitted)
        {
            NativeBootstrapReleasedHostWorld releasedWorld =
                NativeCampaignBootstrapCoordinator.PublishedReleasedHostWorld;
            admitted = releasedWorld != null &&
                releasedWorld.TryBindSuccessfulFreshCharacterInstall(game,
                    save, installedItem, installedParameters, isCurrent);
        }
    }
}
