using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    /// <summary>
    /// Native carried-item setters run quest and presentation callbacks. Keep
    /// each setter in its originating restore attempt and do not report success
    /// until the final callback has returned to the same actor and roots.
    /// </summary>
    internal static class CharacterOverheadInstallBoundary
    {
        internal static bool TryApply(BaseCharacterComponent character,
            Item overhead, Func<bool> current, out string error)
        {
            error = string.Empty;
            if (character == null || overhead == null || current == null)
            {
                error = "the carried-item install target or authority is unavailable";
                return false;
            }

            try
            {
                if (!current()) return Replaced(out error);
                if (character.has_overhead)
                {
                    if (!current()) return Replaced(out error);
                    character.SetOverheadItem(null);
                    if (!current()) return Replaced(out error);
                }

                if (!current()) return Replaced(out error);
                if (overhead.IsEmpty())
                    return true;

                character.SetOverheadItem(overhead);
                if (!current()) return Replaced(out error);
                return true;
            }
            catch (Exception ex)
            {
                error = "carried-item restore failed: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                return false;
            }
        }

        private static bool Replaced(out string error)
        {
            error = "the character preparation changed during carried-item restoration";
            return false;
        }
    }
}
