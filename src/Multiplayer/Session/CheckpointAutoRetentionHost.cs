using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Production wiring of the automatic checkpoint cleanup (slice A22): reads the
    /// <c>[Saves] KeepCheckpointRevisions</c> setting, resolves the catalog under the
    /// native save folder and queues a run on a worker. Two triggers exist: a
    /// successful publication of the campaign (the host's own save or a record round,
    /// through <see cref="HostCheckpointService.PublicationObserver"/>) and one run at
    /// startup after checkpoint recovery. It adds no chat line; the run writes one log
    /// summary and a few detail lines, and <c>/retention</c> shows the policy and the
    /// last run.
    /// </summary>
    internal static class CheckpointAutoRetentionHost
    {
        private static readonly CheckpointAutoRetentionRunner Runner =
            new CheckpointAutoRetentionRunner(ResolveCatalogRoot, CurrentSettings,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, LogLine, null);

        /// <summary>The configured setting; a refused value falls back to the default.</summary>
        internal static CheckpointAutoRetentionSettings CurrentSettings()
        {
            int configured = CheckpointAutoRetentionSettings.DefaultKeepRecentRevisions;
            try
            {
                if (ModConfig.KeepCheckpointRevisions != null)
                    configured = ModConfig.KeepCheckpointRevisions.Value;
            }
            catch (Exception) { /* an unreadable setting is the default */ }
            return CheckpointAutoRetentionSettings.FromConfiguredValue(configured);
        }

        /// <summary>The cleanup's policy and last run, for the host's <c>/retention</c>.</summary>
        internal static string[] DescribeStatus()
            => CheckpointAutoRetention.DescribePolicyAndLastRun(CurrentSettings());

        /// <summary>
        /// The policy the host's review plans with: the one the cleanup would use,
        /// so the review shows what the next run would delete.
        /// </summary>
        internal static CheckpointRetentionPolicy ReviewPolicy()
            => CurrentSettings().TryBuildPolicy(out CheckpointRetentionPolicy policy)
                ? policy
                : CheckpointRetentionPolicy.Default;

        /// <summary>
        /// One run after the startup checkpoint recovery completed. It takes the
        /// process load admission before reading the catalog: a campaign load (or
        /// the host checkpoint coordinator's first binding) refuses to overlap it,
        /// and a load already admitted skips the run. A running pass stops before
        /// its next deletion when a load begins.
        /// </summary>
        internal static void RequestAtStartup()
        {
            object owner = null;
            Runner.Request(CheckpointAutoRetentionTrigger.Startup,
                () => (owner = CheckpointLoadAdmission.TryBeginCleanup()) != null,
                () => CheckpointLoadAdmission.EndCleanup(owner),
                () => CheckpointLoadAdmission.IsCurrent(owner));
        }

        // The service whose store the running after-publication cleanup holds, for exactly the
        // run's duration; null between runs. A save that is not served by that service's own
        // coordinator (the fork of "Save as new campaign") asks it to stop through here.
        private static HostCheckpointService runningService;

        /// <summary>
        /// One run after the service's campaign published a checkpoint. The run's gate is the
        /// service's: a save, a round, the fork or the service's retirement closes it, and the run
        /// then stops before its next deletion.
        /// </summary>
        internal static void RequestAfterPublication(HostCheckpointService service)
        {
            if (service == null) return;
            Runner.Request(CheckpointAutoRetentionTrigger.AfterPublication,
                () =>
                {
                    if (!service.TryBeginRetention()) return false;
                    Volatile.Write(ref runningService, service);
                    return true;
                },
                () =>
                {
                    try { Interlocked.CompareExchange(ref runningService, null, service); }
                    finally { service.EndRetention(); }
                },
                service.IsRetentionStillAdmitted);
        }

        /// <summary>
        /// For a save that meets the store without going through the checkpoint service: asks the
        /// running after-publication cleanup to stop and waits for it (on the calling thread, at most
        /// the coordinator's bound). True when a cleanup was running and has ended; false when none
        /// was running or it had not ended in time.
        /// </summary>
        internal static bool StopCleanupForSave()
        {
            HostCheckpointService running = Volatile.Read(ref runningService);
            if (running == null) return false;
            try { return running.StopRetentionAndWait(); }
            catch (Exception ex)
            {
                LogLine("the cleanup could not be asked to stop: " + ex.GetType().Name);
                return false;
            }
        }

        private static string ResolveCatalogRoot()
            => CheckpointNativeMaterializationCatalogRoot.TryResolve(
                PlatformSpecific.GetSaveFolder(), out string root) ? root : null;

        private static void LogLine(string line)
        {
            try { CoopMod.Logger.LogInfo("[CheckpointCleanup] " + line); }
            catch (Exception) { /* logging is best effort */ }
        }
    }
}
