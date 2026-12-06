using System;
using UnityEngine;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Characters;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CosmeticsSync
    {
        internal bool TryInstallCharacterCosmetics(
            SteamIdCharacterHandle handle, CharacterCosmeticsState state, out string error)
        {
            return TryInstallCharacterCosmetics(handle, state, null, out error);
        }

        internal bool TryInstallCharacterCosmetics(
            SteamIdCharacterHandle handle, CharacterCosmeticsState state,
            Func<bool> isCurrent, out string error)
        {
            error = null;
            bool Current() => isCurrent == null || isCurrent();
            var game = MainGame.me;
            var save = game?.save;
            ulong generation = characterScope.Generation;
            if (!CharacterCosmeticsState.EnsureCoverage() || state == null || !IsCurrentLocalHandle(handle) ||
                !SteamIdCharacterResolver.TryCapture(handle, out CharacterHandleContinuation continuation,
                    out CharacterHandleFailure failure) ||
                !SteamIdCharacterResolver.TryResolveLocalSaveInstallTarget(handle,
                    out Item preparedPlayer, out failure) || save == null ||
                !SteamIdCharacterResolver.TryResume(continuation, out var resumed, out _) ||
                !ReferenceEquals(resumed, handle) || !ReferenceEquals(game, MainGame.me) ||
                !ReferenceEquals(save, game.save) || !ReferenceEquals(preparedPlayer, save.GetSavedPlayerInventory()) ||
                !ReferenceEquals(game, MainGame.me) || !ReferenceEquals(save, game.save) || generation != characterScope.Generation ||
                !SteamIdCharacterResolver.TryResume(continuation, out resumed, out _) || !ReferenceEquals(resumed, handle) ||
                !CharacterCosmeticsState.EnsureCoverage())
            {
                error = "The appearance install target is not the current admitted save character.";
                return false;
            }
            if (!Current())
            {
                error = "The character load changed while resolving the appearance install target.";
                return false;
            }
            // Current() above can cross a native/Steam callback boundary. Close
            // against the exact roots captured before those calls so a
            // reentrant replacement cannot install into a successor scope.
            if (!ReferenceEquals(game, MainGame.me) ||
                !ReferenceEquals(save, game?.save) ||
                !ReferenceEquals(preparedPlayer, save?.GetSavedPlayerInventory()) ||
                generation != characterScope.Generation ||
                !SteamIdCharacterResolver.TryResume(continuation,
                    out SteamIdCharacterHandle finalHandle, out _) ||
                !ReferenceEquals(finalHandle, handle))
            {
                error = "The appearance install target changed during the final admission check.";
                return false;
            }
            if (!characterScope.TryInstall(continuation, state))
            {
                error = "The appearance scope could not be installed.";
                return false;
            }
            installedSave = save;
            installedPlayerData = preparedPlayer;
            playerBeforeInstall = game.player;
            _localDriver = null;
            _localCosmetics = ToPlayerCosmetics(state);
            // Staging deliberately has no renderer, config, preset or network effects.
            return true;
        }

    }
}
