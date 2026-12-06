using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from CampaignSaveManifestPatches.ManagedSlotFork.cs so the source-linked
    // harnesses that compile that file need none of the members used here; without this part
    // every automatic save saves the running game, as before.
    public static partial class CampaignSaveManifestPatches
    {
        /// <summary>
        /// An automatic save (sleeping, or a save another player asked for) goes to the one Auto
        /// Save (user decisions 2026-12-04). The running game is saved when it is the Auto Save or
        /// a new game not saved yet; a named save is never written by it, so its game is saved as a
        /// separate new save that becomes the Auto Save.
        /// </summary>
        static partial void DecideAutomaticSave(string runningFile, ref Guid newCampaignId,
            ref string label)
        {
            label = CoopSaveKinds.AutoSaveLabel();
            CoopSaveKind kind = CoopSaveKinds.Read(runningFile);
            if (kind == CoopSaveKind.Named) newCampaignId = Guid.NewGuid();
            CoopMod.Logger.LogInfo("[CoopSaves] Automatic save of '" + runningFile + "' (" + kind +
                "): " + (newCampaignId == Guid.Empty
                    ? "saves the running game as the Auto Save"
                    : "makes a new Auto Save, campaign " + newCampaignId.ToString("N")));
        }

        static partial void FinishAutomaticSave(string runningFile, Guid newCampaignId, bool saved)
        {
            if (saved) CoopSaveKinds.NoteAutomaticSaveSaved(runningFile, newCampaignId);
        }
    }

    /// <summary>
    /// The host's place for a save another player asked for (a member's sleep, or a member's own
    /// save): it is an automatic save, so it goes to the Auto Save exactly as the host's sleep does.
    /// Members never make named saves; the host does.
    /// </summary>
    internal sealed class CoopAutoSaveRequestPolicy : IMultiplayerSaveRequestPolicy
    {
        internal static readonly CoopAutoSaveRequestPolicy Shared = new CoopAutoSaveRequestPolicy();

        public object BeginRequestedSave(out Guid newCampaignId)
        {
            newCampaignId = Guid.Empty;
            string running = MainGame.me?.save_slot?.filename_no_extension;
            if (string.IsNullOrEmpty(running) ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(running))
                return null;
            CampaignSaveManifestPatches.NewCampaignSave chosen =
                CampaignSaveManifestPatches.BeginRequestedAutomaticSave(running);
            if (chosen != null) newCampaignId = chosen.CampaignId;
            return chosen;
        }

        public void EndRequestedSave(object begun, bool saved)
            => CampaignSaveManifestPatches.EndRequestedAutomaticSave(
                begun as CampaignSaveManifestPatches.NewCampaignSave, saved);
    }
}
