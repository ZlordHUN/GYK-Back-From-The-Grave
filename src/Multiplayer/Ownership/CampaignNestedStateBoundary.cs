namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>Preflight the nested branches requested by the native-save manifest.
    /// Kept separate from root coverage: a covered GameSave type is not a covered object graph.</summary>
    internal static class CampaignNestedStateBoundary
    {
        internal static bool CanUseNativeTypes(out string error)
        {
            return SavedWorldRecordBoundary.CanUseNativeTypes(out error) &&
                NativeQuestRecordBoundary.CanUseNativeTypes(out error) &&
                DlcWorkerRecordStateBoundary.CanUseNativeTypes(out error) &&
                DungeonLogicStateBoundary.EnsureCoverage(out error) &&
                NativeWeatherSaveBoundary.CanUseNativeTypes(out error);
        }

        internal static bool TryValidate(GameSave save, out string error)
        {
            error = "nested save owner is absent";
            return save != null && SavedWorldRecordBoundary.TryValidateDrops(save.drops, out error) &&
                SavedWorldRecordBoundary.TryValidatePoints(save.gd_points, out error) &&
                NativeQuestRecordBoundary.TryValidate(save.quests, save.known_npcs, out error) &&
                DlcWorkerRecordStateBoundary.TryValidate(save.players_tavern_engine, save.refugees_camp_data, save.workers, out error) &&
                DungeonLogicStateBoundary.TryValidateDungeons(save.dungeons, out error) &&
                DungeonLogicStateBoundary.TryValidateLogics(save.game_logics, out error) &&
                NativeWeatherSaveBoundary.TryValidateSaved(save, out error);
        }
    }
}
