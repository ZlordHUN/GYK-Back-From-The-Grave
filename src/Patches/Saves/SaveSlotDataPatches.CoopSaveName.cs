namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from SaveSlotDataPatches.cs so the source-linked harnesses
    // that compile that file need none of the members used here.
    public static partial class SaveSlotDataPatches
    {
        // The name the host typed for a co-op campaign save of this slot's file.
        static partial void TakeCoopCampaignSaveName(SaveSlotData slot, ref string name)
        {
            if (slot != null &&
                CampaignSaveManifestPatches.TryGetNewCampaignSaveLabel(slot.filename_no_extension,
                    out string typed))
                name = typed;
        }
    }
}
