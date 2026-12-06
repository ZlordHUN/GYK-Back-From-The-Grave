using System.Diagnostics;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class GameLoadSync
    {
        private const double SlowCampaignRecordsPreparationMilliseconds = 250d;

        partial void PrepareCampaignRecordsInOneCheckScope(
            WorldEntryLoadAttempt attempt, ref bool ready, ref bool handled)
        {
            // Every step of the restore asks whether the loaded save's typed
            // receipt is still current, and each full check reopens the
            // catalog, store, index and native files (about a second under
            // Proton). One pass asked it ~18 times and froze the host for
            // 17.5 s, so neither game answered pings. This one synchronous
            // pass shares one positive answer; a negative answer is never
            // shared, and the scope ends before the next frame.
            long started = Stopwatch.GetTimestamp();
            using (CheckpointNativeMaterializationReadReceipt.EnterCurrentCheckScope())
                ready = CampaignRecordsRuntime.PrepareForWorldEntryBarrier(attempt);
            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
            if (elapsedMs >= SlowCampaignRecordsPreparationMilliseconds)
                CoopMod.Logger.LogWarning(
                    $"[GameLoadSync] Campaign records preparation took {elapsedMs:F0} ms (ready={ready})");
            handled = true;
        }
    }
}
