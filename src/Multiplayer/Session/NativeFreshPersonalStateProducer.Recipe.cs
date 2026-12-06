namespace GraveyardKeeperCoop.Multiplayer
{
    internal sealed partial class NativeFreshPersonalStateSource
    {
        /// <summary>
        /// Reads the private admitted fresh record into an immutable recipe.
        /// The recipe's currency stays bound to this source, so disposal or
        /// any drift of the admitted kernel, catalog, version, or sin names
        /// refuses every later use. This does not authorize a prepare request,
        /// a profile upload, or publication.
        /// </summary>
        internal bool TryCaptureRecipe(out NativeFreshPersonalRecipe recipe)
        {
            recipe = null;
            if (!IsStillCurrent() ||
                !CopyParameterVectors(out string[] keys, out float[] values))
                return false;
            string[] toolbar = CopyDefaultToolbar();
            if (toolbar == null ||
                !NativeFreshPersonalRecipe.TryCreate(IsStillCurrent, Health, Money,
                    Progress, Durability, MaximumHealth, MaximumEnergy, MaximumSanity,
                    keys, values, toolbar, GameVersion, out NativeFreshPersonalRecipe captured) ||
                captured == null || !IsStillCurrent())
                return false;
            recipe = captured;
            return true;
        }
    }
}
