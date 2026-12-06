using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared exact-target checks for retained NPC presentation state. A cached
    /// state can be reused only while its original native binding still names
    /// the same live WGO; a fresh lookup is not authority to bless an old state.
    /// </summary>
    internal static class NpcVisualNativeTargetPolicy
    {
        internal static bool IsRetired(HashSet<long> retiredIds, long uniqueId) =>
            retiredIds != null && retiredIds.Contains(uniqueId);

        internal static long Retire(
            HashSet<long> retiredIds,
            long fallbackUniqueId,
            NativeWgoIdResolver.Binding? capturedBinding)
        {
            long uniqueId = capturedBinding.HasValue &&
                capturedBinding.Value.UniqueId > 0L
                ? capturedBinding.Value.UniqueId
                : fallbackUniqueId;
            if (uniqueId > 0L)
                retiredIds?.Add(uniqueId);
            return uniqueId;
        }

        internal static bool TryKeepExistingBinding(
            long expectedUniqueId,
            WorldGameObject previousTarget,
            WorldGameObject resolvedTarget,
            ref NativeWgoIdResolver.Binding previousBinding)
        {
            if (expectedUniqueId <= 0L || previousTarget == null ||
                !ReferenceEquals(previousTarget, resolvedTarget) ||
                previousBinding.UniqueId != expectedUniqueId ||
                !TryRefreshAfterNativeCallback(ref previousBinding, previousTarget))
            {
                return false;
            }

            return true;
        }

        /// <summary>Rechecks a pinned binding after any callback-capable native mutation.</summary>
        internal static bool TryRefreshAfterNativeCallback(
            ref NativeWgoIdResolver.Binding binding,
            WorldGameObject target)
        {
            if (!NativeWgoIdResolver.TryRefreshBinding(binding,
                    out NativeWgoIdResolver.Binding current) ||
                !ReferenceEquals(current.Target, target))
            {
                return false;
            }

            binding = current;
            return true;
        }
    }
}
