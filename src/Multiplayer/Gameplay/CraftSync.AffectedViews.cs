using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CraftSync
    {
        // Queues a redraw of the open ingredient and crafting-queue windows of a station
        // whose canonical craft state changed. Only a window that is open for this station
        // is queued; the flush rechecks it. Nothing here writes game state.
        private static void QueueCraftStationViews(WorldGameObject station)
        {
            InventorySync sync = InventorySync.Instance;
            if (sync == null || station == null) return;
            sync.QueueAffectedViewIfOpen(AffectedViewKind.Ingredients, station.unique_id);
            sync.QueueAffectedViewIfOpen(AffectedViewKind.CraftQueue, station.unique_id);
        }

        // Queues a redraw of the open autopsy window of a table whose body changed.
        private static void QueueAutopsyChoicesView(WorldGameObject station)
        {
            InventorySync sync = InventorySync.Instance;
            if (sync == null || station == null) return;
            sync.QueueAffectedViewIfOpen(AffectedViewKind.AutopsyChoices, station.unique_id);
        }
    }
}
