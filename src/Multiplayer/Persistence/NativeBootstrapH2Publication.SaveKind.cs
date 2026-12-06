namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // Kept apart from NativeBootstrapH2Publication.Materialization.cs so the source-linked
    // harnesses that compile that file need none of the members used here.
    internal static partial class NativeBootstrapH2Publication
    {
        // A new game's first save becomes the Auto Save at its first automatic save.
        static partial void NoteNewGameSlotMaterialized(string nativeSaveFolder, string basename)
            => GraveyardKeeperCoop.Patches.CoopSaveKinds.MarkWorking(nativeSaveFolder, basename);
    }
}
