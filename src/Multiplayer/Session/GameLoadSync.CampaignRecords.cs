namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        // Implemented in GameLoadSync.CampaignRecordsCheckScope.cs, which the
        // source-linked harnesses do not compile: runs the preparation in one
        // shared receipt check scope and reports a slow pass. Without it the
        // preparation runs plainly.
        partial void PrepareCampaignRecordsInOneCheckScope(
            WorldEntryLoadAttempt attempt, ref bool ready, ref bool handled);

        partial void PrepareCampaignRecordsBeforeWorldEntryRelease(
            WorldEntryLoadAttempt attempt, ref bool ready, ref string waitingFor)
        {
            // The warmup loop retries this gate before the host can acknowledge
            // PREPARED or release the frozen roster. A cold source or a ledger
            // owner that is not ready keeps the bounded warmup pending.
            if (!ready || MainGame.game_started) return;
            bool handled = false;
            PrepareCampaignRecordsInOneCheckScope(attempt, ref ready, ref handled);
            if (!handled)
                ready = CampaignRecordsRuntime.PrepareForWorldEntryBarrier(attempt);
            if (!ready) waitingFor = "Restoring shared campaign records";
        }
    }
}
