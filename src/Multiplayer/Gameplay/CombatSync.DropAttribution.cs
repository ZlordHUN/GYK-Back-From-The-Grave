using System;
using BepInEx.Configuration;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Producer attribution of the world drops this machine's native code creates,
    // and the one rule built on it: a drop this machine made should be bound to the
    // operation that produced it. A drop made while an attributed craft, autopsy or
    // item use is running is bound to that operation as one of its concrete
    // outputs; a drop made outside any (a mob's or object's drop table, a script,
    // the player's own drop) becomes an operation of its own, so a kill's drops are
    // attributed too. The ledger only records and logs and no native call changes.
    // What the announcement does with a drop the ledger could not bind is a
    // setting: it observes by default and withholds in strict mode.
    public partial class CombatSync
    {
        // [Network] StrictDropAttribution, bound by ModConfig.InitConfig with the
        // other network settings. Local to each machine and not compared when
        // joining: it decides only whether this machine announces a drop the ledger
        // could not bind. Null until the config is bound, which reads as off.
        internal static ConfigEntry<bool> StrictDropAttribution;

        private static bool StrictDropAttributionOn => StrictDropAttribution?.Value == true;

        // The native Drop wrapper calls DoDrop, and both are patched, so one
        // created drop is announced to the patch layer more than once. Instance
        // ids of the most recently attributed drops make the second call inert.
        private const int AttributedDropRingSize = 64;
        private readonly int[] attributedDropRing = new int[AttributedDropRingSize];
        private int attributedDropNext;

        // Drops the ledger could not bind, counted since sync was turned on. The
        // log shows the first sixteen and then every power of two, so a run of
        // them cannot flood it and a persistent gap still shows.
        private const int MaxUnattributedDropLines = 16;
        private int unattributedDrops;

        internal int UnattributedDropCount => unattributedDrops;

        private void ResetDropProducerGateWarnings() => unattributedDrops = 0;

        private static bool IsLoggedUnattributedCount(int count) =>
            count <= MaxUnattributedDropLines || (count & (count - 1)) == 0;

        /// <summary>
        /// Binds the drop to the operation that produced it. True when it is
        /// bound, now or by the first of the two patch hits one drop gets; false
        /// when it is not a drop this machine produced, or nothing could be
        /// attributed. It never refuses, delays or changes a native call.
        /// </summary>
        internal bool AttributeLocalDropOutput(DropResGameObject drop)
        {
            try
            {
                if (!IsLocallyProducedDrop(drop)) return false;
                Item item = drop.res;
                int instanceId = drop.GetInstanceID();
                if (instanceId == 0) return false;
                if (IsAttributedDrop(instanceId)) return true;
                NativeProducerAttribution.TryGetCurrentDropSource(
                    out string sourceId, out long sourceUniqueId);
                var context = new NativeProducerDropContext(sourceId, sourceUniqueId,
                    drop.zone_id, drop.pos.x, drop.pos.y, drop.pos.z);
                if (!NativeProducerAttribution.RecordDropOutput(item, context,
                        () => ReferenceEquals(drop.res, item))) return false;
                RememberAttributedDrop(instanceId);
                return true;
            }
            catch (Exception)
            {
                // Attribution only; the drop path never sees this.
                return false;
            }
        }

        /// <summary>
        /// Whether this machine announces a drop it created. A drop the ledger
        /// cannot bind to a producing operation is counted and logged, either
        /// way. By default it is still announced: whether the ledger sees every
        /// legitimate drop path is not yet known, and a drop other players never
        /// see would cost them an item, so nothing is shown to the player, who
        /// is not at fault. With <c>[Network] StrictDropAttribution</c> on it is
        /// withheld instead: nothing is sent, no id is reserved, the player whose
        /// action made it is told, and the native drop is untouched. With the
        /// ledger switched off there is no evidence to require and the
        /// announcement goes out in either mode.
        /// </summary>
        internal bool MayAnnounceLocalDrop(DropResGameObject drop)
        {
            if (!IsLocallyProducedDrop(drop)) return false;
            if (!NativeProducerAttribution.Enabled) return true;
            if (AttributeLocalDropOutput(drop)) return true;

            if (unattributedDrops < int.MaxValue) unattributedDrops++;
            bool strict = StrictDropAttributionOn;
            if (IsLoggedUnattributedCount(unattributedDrops))
            {
                CoopMod.Logger.LogWarning(strict
                    ? $"{LogPrefix} Withheld a local drop no producing operation could be " +
                      $"attributed to: item='{drop?.res?.id}' (unattributed so far: {unattributedDrops})"
                    : $"{LogPrefix} Announced a local drop no producing operation could be " +
                      $"attributed to (observing; [Network] StrictDropAttribution withholds it): " +
                      $"item='{drop?.res?.id}' (unattributed so far: {unattributedDrops})");
            }
            if (!strict) return true;
            ReportDropWithheldToPlayer();
            return false;
        }

        // A drop this machine's own native code produced: not a replica applied
        // from another game, nor a destroy cascade that game already announced,
        // not an offline or disabled drop, a technology point or an empty one.
        private bool IsLocallyProducedDrop(DropResGameObject drop)
        {
            if (!IsSyncEnabled || !IsOnline || IsDropCreateBroadcastSuppressed) return false;
            Item item = drop?.res;
            return item != null && !string.IsNullOrEmpty(item.id) && !item.is_tech_point;
        }

        private bool IsAttributedDrop(int instanceId)
        {
            for (int i = 0; i < attributedDropRing.Length; i++)
                if (attributedDropRing[i] == instanceId) return true;
            return false;
        }

        private void RememberAttributedDrop(int instanceId)
        {
            attributedDropRing[attributedDropNext] = instanceId;
            attributedDropNext = (attributedDropNext + 1) % AttributedDropRingSize;
        }
    }
}
