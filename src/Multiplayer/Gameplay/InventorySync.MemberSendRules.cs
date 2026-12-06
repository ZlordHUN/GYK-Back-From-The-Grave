using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        /// <summary>
        /// Containers a member sends only for its own player's marked change, never
        /// for a difference it merely sees against the host's last copy. On an
        /// autopsy table that difference is this game's own simulation (the body on
        /// it decaying), which the host's game runs as well; the player's put and
        /// take of a body are marked explicitly, and body parts travel through the
        /// autopsy lane. Sending the difference made the host install this game's
        /// whole table, with this game's craft progress, over its own every few
        /// seconds (live 12-04).
        /// </summary>
        partial void ClassifyExplicitOnlyMemberSend(WorldGameObject wgo, ref bool explicitOnly)
        {
            try { explicitOnly = wgo != null && wgo.is_autopsy_table; }
            catch (Exception) { explicitOnly = false; }
        }
    }
}
