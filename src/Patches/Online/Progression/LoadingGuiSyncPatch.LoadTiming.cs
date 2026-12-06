namespace GraveyardKeeperCoop.Patches
{
    // Kept out of the harness-linked LoadingGuiSyncPatch.cs: the timing log
    // lives with the load-selection patches.
    public static partial class LoadingGuiSyncPatch
    {
        static partial void LogLoadSelectStep(string step)
            => SaveSlotsMenuPatches.LogOnSelectStep(step);
    }
}
