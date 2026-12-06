namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Makes a committed fork playable: selects it as a local campaign of its own and writes
    /// its own native slot. It never touches the source campaign's selection or slot.
    /// </summary>
    internal interface ICampaignForkInstaller
    {
        /// <summary>
        /// Idempotent for the exact committed head: a retry after a partial install finishes
        /// it. <paramref name="slotName"/> is the new native slot when it returns true.
        /// </summary>
        bool TryInstall(CampaignRevisionReference forkHead, out string slotName,
            out string refusal);
    }
}
