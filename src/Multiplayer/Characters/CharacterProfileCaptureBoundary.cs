using System;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    /// <summary>Run live capture only under its exact local actor and roots.</summary>
    internal static class CharacterProfileCaptureBoundary
    {
        internal static bool TryCapture(SteamIdCharacterHandle handle,
            WorldGameObject candidate, Func<bool> isCurrentAttempt,
            Func<Item, GameSave, Func<bool>, bool> capture)
        {
            if (capture == null || isCurrentAttempt == null || !isCurrentAttempt() || candidate == null ||
                !SteamIdCharacterResolver.IsLocalWorldObject(handle, candidate) ||
                !SteamIdCharacterResolver.TryCapture(handle, out var continuation, out _) ||
                !SteamIdCharacterResolver.TryCaptureActorContext(handle, out var actor, out _))
                return false;
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            Item item = candidate.data;
            GameRes parameters = item?.GetParams();
            if (save == null || item == null || parameters == null)
                return false;

            bool active = true;
            bool CurrentRoots()
            {
                if (!isCurrentAttempt() || !ReferenceEquals(game, MainGame.me) ||
                    !SteamIdCharacterResolver.TryResume(continuation, out var resumed, out _) ||
                    !ReferenceEquals(resumed, handle) ||
                    !SteamIdCharacterResolver.IsLocalWorldObject(handle, candidate))
                    return false;
                // Recheck after native/Steam reads: a callback may have rotated
                // the session or installed another world during resolution.
                return isCurrentAttempt() && ReferenceEquals(game, MainGame.me) &&
                    ReferenceEquals(save, game.save) && ReferenceEquals(candidate, game.player) &&
                    ReferenceEquals(item, candidate.data) &&
                    ReferenceEquals(parameters, item.GetParams()) &&
                    SteamIdCharacterResolver.TryResume(continuation, out resumed, out _) &&
                    ReferenceEquals(resumed, handle) && CharacterActorScope.IsCurrentActor(handle);
            }

            // Refusal is sticky. A retained callback cannot regain permission
            // after this synchronous capture has returned (or thrown).
            bool Current() => active && (active = CurrentRoots());

            if (!actor.TryEnter(out var scope, out _))
                return false;
            using (scope)
            {
                try { return Current() && capture(item, save, Current) && Current(); }
                finally { active = false; }
            }
        }
    }
}
