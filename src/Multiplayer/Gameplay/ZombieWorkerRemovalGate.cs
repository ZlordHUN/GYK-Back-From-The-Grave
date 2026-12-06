using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The result of one native worker-to-stock attempt, including an ambiguous partial mutation.</summary>
    internal enum ZombieWorkerRemovalOutcome
    {
        Refused,
        Removed,
        Interrupted
    }

    /// <summary>
    /// The shared preflight and native-result boundary for linked, porter and unlinked worker removal. A declared refusal
    /// changes nothing, success is reported only after cargo issuance, and an exception after native entry stays distinct
    /// from a safe refusal so its caller can retain uncertainty and block replay/checkpointing.
    /// </summary>
    internal static class ZombieWorkerRemovalGate
    {
        internal static ZombieWorkerRemovalOutcome TryRun(Func<bool> targetAndWorkerCurrent, Func<bool> stockPointAvailable,
            Func<string> removeToStock, Action restoreDetachedCargo, Action issueDetachedCargo)
        {
            if (targetAndWorkerCurrent == null || stockPointAvailable == null || removeToStock == null ||
                !TryCheck(targetAndWorkerCurrent) || !TryCheck(stockPointAvailable))
            {
                return RestoreOrInterrupted(restoreDetachedCargo);
            }

            string refusal;
            try { refusal = removeToStock(); }
            catch (Exception)
            {
                // The native call may have moved, disabled or unlinked the worker before it threw. The captured porter
                // contents were detached from the worker and were not available to that call, so restore their exact list,
                // but report the worker outcome as interrupted rather than making the request look safe to retry.
                Restore(restoreDetachedCargo);
                return ZombieWorkerRemovalOutcome.Interrupted;
            }
            if (!string.IsNullOrEmpty(refusal))
            {
                return RestoreOrInterrupted(restoreDetachedCargo);
            }

            try
            {
                issueDetachedCargo?.Invoke();
                return ZombieWorkerRemovalOutcome.Removed;
            }
            catch (Exception)
            {
                // Cargo issuance itself may have partially dropped items. Reattaching the original list could duplicate them.
                return ZombieWorkerRemovalOutcome.Interrupted;
            }
        }

        private static ZombieWorkerRemovalOutcome RestoreOrInterrupted(Action restore)
        {
            return Restore(restore) ? ZombieWorkerRemovalOutcome.Refused : ZombieWorkerRemovalOutcome.Interrupted;
        }

        private static bool Restore(Action restore)
        {
            try { restore?.Invoke(); return true; }
            catch (Exception) { return false; }
        }

        private static bool TryCheck(Func<bool> check)
        {
            try { return check(); }
            catch (Exception) { return false; }
        }
    }
}
