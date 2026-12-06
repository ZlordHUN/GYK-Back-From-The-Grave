using System;
using System.Collections.Generic;
using System.Diagnostics;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public static partial class DebugChatCommands
    {
        // A chat command runs synchronously against the local save volume. Keep
        // each selected-store plan short so a large or slow catalog cannot freeze
        // the game for the background cleanup budget; an expired plan is reported
        // as a per-selection refusal instead.
        private const long InteractiveRetentionPlanBudgetMilliseconds = 2000L;
        private const long InteractiveEmptyGrantPruneBudgetMilliseconds = 2000L;

        /// <summary>
        /// Host-only retention command. Bare <c>/retention</c> is a read-only
        /// checkpoint retention review; the explicit <c>/retention prune-empty</c>
        /// subcommand separately removes only bounded, canonical old empty pending-
        /// grant directories under the active host campaign's maintenance gate.
        /// The review also lists per-revision replica acknowledgements and bounded
        /// returning-character shadow decisions. All sections and mutations sit
        /// behind the host check; a client gets none of them.
        /// </summary>
        private static void ExecuteRetentionCommand(List<string> args,
            Action<string> respond)
        {
            bool pruneEmpty = args != null && args.Count == 2 &&
                string.Equals(args[1], "prune-empty", StringComparison.Ordinal);
            if (args == null || (args.Count != 1 && !pruneEmpty))
            {
                respond("Usage: /retention [prune-empty] — review is read-only; prune-empty " +
                    "explicitly removes old empty pending-grant directories");
                return;
            }

            if (!IsLocalRetentionOperator())
            {
                respond("Only the host may review checkpoint retention.");
                return;
            }

            if (pruneEmpty)
            {
                ExecuteEmptyPendingGrantPrune(respond);
                return;
            }

            // The review plans with the same policy the automatic cleanup uses (the
            // configured number of newest revisions, exact pins), so what it shows is
            // what the next cleanup run would delete.
            CheckpointRetentionPolicy retentionPolicy =
                CheckpointAutoRetentionHost.ReviewPolicy();
            if (retentionPolicy.TryWithMaximumPlanMilliseconds(
                    InteractiveRetentionPlanBudgetMilliseconds,
                    out CheckpointRetentionPolicy interactivePolicy))
            {
                retentionPolicy = interactivePolicy;
            }
            if (!CheckpointRetentionOperatorQuery.TryRunFromNativeSaveFolder(
                    PlatformSpecific.GetSaveFolder(), retentionPolicy,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    out CheckpointRetentionOperatorQuery query,
                    out CheckpointRetentionOperatorQueryStatus status,
                    out CheckpointCatalogDependencyFailure failure))
            {
                string reason =
                    status == CheckpointRetentionOperatorQueryStatus.ReviewUnavailable
                        ? "review unavailable: " + failure
                        : status.ToString();
                CoopMod.Logger.LogWarning(
                    "[CheckpointRetention] Read-only review failed: " + reason);
                respond("Retention review failed: " + reason + ".");
                RespondAutoCleanupStatus(respond);
                RespondReplicaAckReview(respond);
                RespondReturningShadowReview(respond);
                return;
            }

            string[] lines = query.DescribeResponse(
                CheckpointRetentionOperatorQuery.DefaultResponseLines);
            for (int i = 0; i < lines.Length; i++)
            {
                CoopMod.Logger.LogInfo("[CheckpointRetention] " + lines[i]);
                respond(lines[i]);
            }
            RespondAutoCleanupStatus(respond);
            RespondReplicaAckReview(respond);
            RespondReturningShadowReview(respond);
            respond("Read-only review only; nothing was deleted.");
        }

        /// <summary>
        /// Explicitly removes only old empty pending-grant directories from the
        /// current host's selected store. The live checkpoint service's maintenance
        /// gate excludes saves and rounds, and the retention transaction rechecks the
        /// exact catalog selection plus its store head under catalog-before-store
        /// leases. The ordinary bare <c>/retention</c> path remains read-only.
        /// </summary>
        private static void ExecuteEmptyPendingGrantPrune(Action<string> respond)
        {
            if (!HostCheckpointProduction.TryBeginExplicitRetentionMaintenance(
                    out HostCheckpointService service, out string catalogRoot,
                    out string storeRoot, out Guid storeId,
                    out ActiveCampaignSelectionRecord selection, out string refusal))
            {
                respond("Empty pending-grant cleanup refused: " + refusal + ".");
                return;
            }

            try
            {
                CheckpointRetentionPolicy policy = CheckpointAutoRetentionHost.ReviewPolicy();
                if (!policy.TryWithMaximumApplyMilliseconds(
                        InteractiveEmptyGrantPruneBudgetMilliseconds,
                        out CheckpointRetentionPolicy boundedPolicy))
                {
                    respond("Empty pending-grant cleanup refused: invalid retention policy.");
                    return;
                }

                var clock = Stopwatch.StartNew();
                bool completed = CheckpointRetention.TryPruneAbandonedEmptyPendingGrantDirectories(
                    catalogRoot, storeId, storeRoot, boundedPolicy, selection,
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    () => clock.ElapsedMilliseconds, service.IsRetentionStillAdmitted,
                    out int removedDirectories, out int removedMarkers,
                    out int deferredDirectories, out CheckpointRetentionFailure failure);
                if (!completed)
                {
                    string removedDirectorySummary = removedDirectories +
                        (removedDirectories == 1 ? " directory" : " directories");
                    string removedMarkerSummary = removedMarkers +
                        (removedMarkers == 1 ? " directory marker" : " directory markers");
                    CoopMod.Logger.LogWarning("[CheckpointRetention] Empty pending-grant cleanup " +
                        "stopped: " + failure + " removed-directories=" + removedDirectories +
                        " removed-markers=" + removedMarkers + ".");
                    respond("Empty pending-grant cleanup stopped: " + failure + ". Removed " +
                        removedDirectorySummary + " and " + removedMarkerSummary +
                        " before stopping.");
                    return;
                }

                string removedDirectoriesSummary = removedDirectories +
                    (removedDirectories == 1 ? " directory" : " directories");
                string removedMarkersSummary = removedMarkers +
                    (removedMarkers == 1 ? " directory marker" : " directory markers");
                string summary = "Empty pending-grant cleanup removed " +
                    removedDirectoriesSummary + " and " + removedMarkersSummary +
                    (deferredDirectories > 0
                        ? "; deferred=" + deferredDirectories : string.Empty) +
                    ". No grant records or checkpoint containers were removed.";
                CoopMod.Logger.LogInfo("[CheckpointRetention] " + summary);
                respond(summary);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[CheckpointRetention] Empty pending-grant cleanup " +
                    "failed: " + ex.GetType().Name);
                respond("Empty pending-grant cleanup failed: " + ex.GetType().Name + ".");
            }
            finally
            {
                service.EndRetention();
            }
        }

        /// <summary>
        /// The automatic cleanup's policy (how many newest checkpoints it keeps and
        /// what it always keeps) and the last run of this process. In-memory only; it
        /// reads no storage and never starts a run.
        /// </summary>
        private static void RespondAutoCleanupStatus(Action<string> respond)
        {
            try
            {
                string[] lines = CheckpointAutoRetentionHost.DescribeStatus();
                for (int i = 0; lines != null && i < lines.Length; i++)
                {
                    CoopMod.Logger.LogInfo("[CheckpointCleanup] " + lines[i]);
                    respond(lines[i]);
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[CheckpointCleanup] Status unavailable: " + ex.GetType().Name);
                respond("Automatic cleanup status unavailable.");
            }
        }

        /// <summary>
        /// The durable replica-ACK roster of every published revision: pending,
        /// acknowledged and failed required remote peers. Only called after the host
        /// check; it reads the local catalog and changes nothing.
        /// </summary>
        private static void RespondReplicaAckReview(Action<string> respond)
        {
            try
            {
                bool ok = CheckpointReplicaAckOperatorView.TryDescribeFromNativeSaveFolder(
                    PlatformSpecific.GetSaveFolder(),
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                    CheckpointReplicaAckOperatorView.DefaultMaximumLines,
                    out string[] lines, out CheckpointReplicaAckViewStatus status);
                if (!ok)
                    CoopMod.Logger.LogWarning(
                        "[ReplicaAck] Read-only review failed: " + status);
                for (int i = 0; lines != null && i < lines.Length; i++)
                {
                    CoopMod.Logger.LogInfo("[ReplicaAck] " + lines[i]);
                    respond(lines[i]);
                }
                if (!ok && (lines == null || lines.Length == 0))
                    respond("Replica ACK review failed: " + status + ".");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[ReplicaAck] Read-only review failed: " + ex.GetType().Name);
                respond("Replica ACK review failed.");
            }
        }

        /// <summary>
        /// The bounded returning-character shadow decisions of this process: a
        /// totals header and the newest entries. Only called after the host
        /// check; it reads in-memory evidence, prints nothing while none exists,
        /// and changes nothing.
        /// </summary>
        private static void RespondReturningShadowReview(Action<string> respond)
        {
            try
            {
                string[] lines = ReturningShadowLog.Shared.Describe(
                    ReturningShadowLog.DefaultSummaryLines);
                for (int i = 0; lines != null && i < lines.Length; i++)
                    respond(lines[i]);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[ReturningShadow] Read-only review failed: " + ex.GetType().Name);
                respond("Returning-character shadow review failed.");
            }
        }

        /// <summary>
        /// The managed catalog is the local host's campaign state. A remote client
        /// may not inspect the host's retention evidence, and an offline/local
        /// session remains inspectable by its only operator.
        /// </summary>
        private static bool IsLocalRetentionOperator()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled ||
                onlineCoop.IsHost;
        }
    }
}
