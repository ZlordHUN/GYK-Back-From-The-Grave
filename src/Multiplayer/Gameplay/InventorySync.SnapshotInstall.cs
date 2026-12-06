using System;
using System.Collections.Generic;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private const int MaxRejectedInventoryTargetDiagnostics = 16;
        private static readonly HashSet<string> RejectedInventoryTargetDiagnostics =
            new HashSet<string>(StringComparer.Ordinal);

        private static string BuildWgoKey(
            bool isLocalPlayerInventory,
            long uniqueId,
            string objId,
            string customTag,
            Vector3 position)
        {
            if (isLocalPlayerInventory)
                return "player:local";
            if (uniqueId > 0L)
                return "u:" + uniqueId;
            if (!string.IsNullOrEmpty(customTag))
                return "t:" + customTag;
            return string.Format(
                "p:{0}:{1:F1}:{2:F1}",
                objId ?? string.Empty,
                position.x,
                position.y);
        }

        private static bool IsAuthorizedReceivedCampaignInventoryTarget(
            InventoryWgoEntry entry,
            WorldGameObject wgo)
        {
            if (entry == null || wgo?.data == null || wgo.is_removed ||
                wgo.is_player || wgo.GetComponent<PlayerComponent>() != null ||
                SpawnSync.IsTransientBuildingPreview(wgo))
                return false;

            if (entry.UniqueId != 0L && wgo.unique_id != entry.UniqueId)
                return false;
            if (!string.IsNullOrEmpty(entry.ObjId) &&
                !string.Equals(entry.ObjId, wgo.obj_id, StringComparison.Ordinal))
                return false;
            if (!string.IsNullOrEmpty(entry.CustomTag) &&
                !string.Equals(
                    entry.CustomTag,
                    wgo.custom_tag,
                    StringComparison.Ordinal))
                return false;

            string resolvedKey = BuildWgoKey(
                false,
                wgo.unique_id,
                wgo.obj_id,
                wgo.custom_tag,
                wgo.transform.position);
            return string.Equals(entry.Key, resolvedKey, StringComparison.Ordinal);
        }

        private static void ReportRejectedInventoryTarget(
            InventoryWgoEntry entry)
        {
            string diagnostic =
                $"uid={entry?.UniqueId ?? 0L};" +
                $"obj={ClipRejectedTargetText(entry?.ObjId, 48)};" +
                $"tag={ClipRejectedTargetText(entry?.CustomTag, 48)}";
            lock (RejectedInventoryTargetDiagnostics)
            {
                if (RejectedInventoryTargetDiagnostics.Count >=
                        MaxRejectedInventoryTargetDiagnostics ||
                    !RejectedInventoryTargetDiagnostics.Add(diagnostic))
                    return;
            }
            CoopMod.Logger.LogWarning(
                "[InventorySync] Rejected unresolved or non-campaign WGO " +
                "inventory target: " + diagnostic);
        }

        private static string ClipRejectedTargetText(
            string value,
            int maxLength)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            string escaped = value.Replace("\\", "\\\\")
                .Replace("'", "\\'").Replace("\r", "\\r")
                .Replace("\n", "\\n").Replace("\t", "\\t");
            return escaped.Length <= maxLength
                ? escaped
                : escaped.Substring(0, maxLength) + "...";
        }

        private bool ApplyChestWgoEntry(
            InventoryWgoEntry entry,
            OperationV3Lease lease,
            Func<bool> continuation = null,
            Func<bool> beforeMutation = null,
            Action refusedBeforeMutation = null,
            Func<Item, WorldGameObject, Func<bool>> sealCandidate = null)
        {
            bool IsCurrent() => IsOperationV3LeasePassiveCurrent(lease) &&
                (continuation == null || IsCurrentOrUnscoped(continuation));
            if (entry == null || entry.IsLocalPlayerInventory ||
                !IsOperationV3LeaseCurrent(lease))
                return false;

            if (entry.UniqueId <= 0L || string.IsNullOrEmpty(entry.ObjId) ||
                !NativeWgoIdResolver.TryResolveExact(
                    entry.UniqueId, entry.ObjId,
                    entry.CustomTag ?? string.Empty,
                    out WorldGameObject target,
                    out NativeWgoIdResolver.Binding targetBinding) ||
                !IsCurrent() ||
                !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target))
                return false;
            bool authorized = IsAuthorizedReceivedCampaignInventoryTarget(
                entry, target);
            if (!IsCurrent() || !authorized)
                return false;

            Item originalData = target.data;
            List<Item> originalInventory = originalData.inventory;
            List<Item> originalSecondary = originalData.secondary_inventory;
            bool IsOriginalTargetCurrent()
            {
                if (!IsCurrent() ||
                    !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) ||
                    !ReferenceEquals(ResolveWgo(entry, IsCurrent), target) ||
                    !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) ||
                    !IsCurrent())
                    return false;
                bool targetAuthorized = IsAuthorizedReceivedCampaignInventoryTarget(
                    entry, target);
                return IsCurrent() && targetAuthorized &&
                    ReferenceEquals(target.data, originalData) &&
                    ReferenceEquals(originalData.inventory, originalInventory) &&
                    ReferenceEquals(originalData.secondary_inventory, originalSecondary) &&
                    NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) &&
                    IsCurrent();
            }

            if (!TryDeserializeCampaignItemForTarget(
                    entry.ItemJson, target, rootSecondaryCarried: true,
                    emptyCreatesDefaultItem: false, IsCurrent,
                    out Item item,
                    out string _) ||
                item == null || !IsCurrent())
                return false;

            var secondary = new List<Item>();
            for (int i = 0; i < entry.SecondaryItemJsons.Count; i++)
            {
                string json = entry.SecondaryItemJsons[i];
                if (string.IsNullOrEmpty(json))
                {
                    secondary.Add(null);
                    continue;
                }
                if (!TryDeserializeCampaignItemForTarget(
                        json, target, rootSecondaryCarried: false,
                        emptyCreatesDefaultItem: false, IsCurrent,
                        out Item child,
                        out string _) ||
                    child == null || !IsCurrent())
                    return false;
                secondary.Add(child);
            }
            item.secondary_inventory = secondary;

            // A typed-campaign session seals the finished candidate here, before
            // anything else reads it. The sealer also re-decodes the exact
            // received documents and compares them to the seal, so a decode-time
            // callback cannot substitute the installed content; a mismatch
            // returns null like any other seal refusal. Sealing admits the
            // native tree, and the comparison it returns is what the sink runs
            // last. A candidate that cannot be sealed is reported like any other
            // refusal before mutation.
            Func<bool> candidateCurrent = null;
            if (sealCandidate != null)
            {
                try { candidateCurrent = sealCandidate(item, target); }
                catch (Exception) { candidateCurrent = null; }
                if (candidateCurrent == null)
                {
                    refusedBeforeMutation?.Invoke();
                    return false;
                }
            }

            entry.Fingerprint = BuildCheapItemFingerprint(item);
            if (!IsOriginalTargetCurrent() || !IsOperationV3LeaseCurrent(lease) ||
                !IsOriginalTargetCurrent())
                return false;

            List<Item> installedInventory = item.inventory;
            List<Item> installedSecondary = item.secondary_inventory;

            return ApplyWgoEntry(
                entry,
                target,
                item,
                IsOriginalTargetCurrent,
                () => IsInstalledWgoTargetCurrent(
                    lease, entry, target, item,
                    installedInventory, installedSecondary,
                    targetBinding, continuation),
                beforeMutation,
                refusedBeforeMutation,
                candidateCurrent);
        }

        private bool IsInstalledWgoTargetCurrent(
            OperationV3Lease lease,
            InventoryWgoEntry entry,
            WorldGameObject target,
            Item installedItem,
            List<Item> installedInventory,
            List<Item> installedSecondary,
            NativeWgoIdResolver.Binding targetBinding,
            Func<bool> continuation = null)
        {
            bool IsCurrent() => IsOperationV3LeasePassiveCurrent(lease) &&
                (continuation == null || IsCurrentOrUnscoped(continuation));
            if (!IsCurrent() ||
                !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) ||
                !ReferenceEquals(ResolveWgo(entry, IsCurrent), target) ||
                !NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) ||
                !IsCurrent())
                return false;
            bool authorized = IsAuthorizedReceivedCampaignInventoryTarget(
                entry, target);
            return IsCurrent() && authorized &&
                ReferenceEquals(target?.data, installedItem) &&
                ReferenceEquals(installedItem?.inventory, installedInventory) &&
                ReferenceEquals(
                    installedItem?.secondary_inventory,
                    installedSecondary) &&
                NativeWgoIdResolver.IsCurrentTarget(targetBinding, target) &&
                IsCurrent();
        }

        // ApplyDrops calls this immediately before WorldMap.OnDropItemRemoved.
        // The active lease query can run Steam/game callbacks, so exact list,
        // row, resource, and GameObject identity are deliberately rechecked
        // after it and directly before invoking the removal sink.
        private static bool TryRunExactDropRemovalSink(
            DropsList expectedList,
            List<DropResGameObject> expectedObjects,
            DropResGameObject expectedDrop,
            Item expectedItem,
            GameObject expectedGameObject,
            Func<bool> isCurrent,
            Action<Item> removalSink)
        {
            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsExactDropCurrent(
                    expectedList,
                    expectedObjects,
                    expectedDrop,
                    expectedItem,
                    expectedGameObject))
                return false;

            removalSink?.Invoke(expectedItem);
            return true;
        }

        private static bool ContainsReference<T>(IList<T> values, T target)
            where T : class
        {
            if (values == null || target == null)
                return false;
            for (int i = 0; i < values.Count; i++)
            {
                if (ReferenceEquals(values[i], target))
                    return true;
            }
            return false;
        }

        private static bool IsExactDropCurrent(
            DropsList expectedList,
            List<DropResGameObject> expectedObjects,
            DropResGameObject expectedDrop,
            Item expectedItem,
            GameObject expectedGameObject)
        {
            return expectedList != null && expectedObjects != null &&
                   expectedDrop != null && expectedGameObject != null &&
                   ReferenceEquals(DropsList.me, expectedList) &&
                   ReferenceEquals(expectedList.drops, expectedObjects) &&
                   ContainsReference(expectedObjects, expectedDrop) &&
                   ReferenceEquals(expectedDrop.res, expectedItem) &&
                   ReferenceEquals(expectedDrop.gameObject, expectedGameObject);
        }

        private static bool ApplyWgoEntry(
            InventoryWgoEntry entry,
            WorldGameObject wgo,
            Item item,
            Func<bool> isCurrent = null,
            Func<bool> isCurrentAfterRestore = null,
            Func<bool> beforeMutation = null,
            Action refusedBeforeMutation = null,
            Func<bool> candidateCurrent = null)
        {
            // Payload v2 peers may still send the legacy player:local entry. It is
            // personal state, not a shared container, so never apply it locally.
            if (entry == null || entry.IsLocalPlayerInventory || item == null)
                return false;

            if (!IsCurrentOrUnscoped(isCurrent) ||
                !IsAuthorizedReceivedCampaignInventoryTarget(entry, wgo))
            {
                ReportRejectedInventoryTarget(entry);
                return false;
            }
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;

            // Starter seed counts/claim receipts are host canonical. Withdrawals
            // and later deposits use the revision-checked chest-operation lane;
            // an old generic client snapshot must never restore an already taken seed.
            bool isHostOwnedStarter =
                QuestSideEffectSync.IsHostOwnedStarterContainer(wgo);
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (isHostOwnedStarter)
                return false;

            // Do not acknowledge a pre-extraction/decay echo over the exact
            // locally owned autopsy job or its bounded terminal handoff.
            bool preserveAutopsy =
                CraftSync.Instance?.ShouldPreserveAutopsyInventory(wgo) == true;
            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            if (preserveAutopsy)
                return false;

            if (!IsCurrentOrUnscoped(isCurrent))
                return false;
            // An optional last fence (the typed-campaign check of a client chest
            // result) runs immediately before the sink and the target is pinned
            // again after it, because the fence's own readers are callback-capable.
            // Either refusal has mutated nothing and is reported to the caller.
            if (beforeMutation != null &&
                (!IsCurrentOrUnscoped(beforeMutation) ||
                 !IsCurrentOrUnscoped(isCurrent)))
            {
                refusedBeforeMutation?.Invoke();
                return false;
            }
            // The sealed candidate is compared last. The checks above ran every
            // callback-capable reader, so this content comparison is the final
            // step before the sink; a candidate that changed after it was sealed
            // has mutated nothing yet and is reported like the refusals above.
            if (candidateCurrent != null && !IsCurrentOrUnscoped(candidateCurrent))
            {
                refusedBeforeMutation?.Invoke();
                return false;
            }
            wgo.RestoreSavedInventory(item);
            // RestoreSavedInventory replaces WGO.data with the admitted Item;
            // after this exact assignment the old prepared data object is no
            // longer the expected target state.
            Func<bool> postRestoreCurrent = isCurrentAfterRestore ?? isCurrent;
            if (!IsCurrentOrUnscoped(postRestoreCurrent))
                return false;
            try
            {
                wgo.Redraw(true);
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                SmartDrawer drawer =
                    wgo.GetComponentInChildren<SmartDrawer>(true);
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                drawer?.Redraw(true);
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                bool showQualityHint = wgo.show_quality_hint;
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                ObjectDefinition definition = wgo.obj_def;
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                ObjectDefinition.QualityType qualityType = definition == null
                    ? ObjectDefinition.QualityType.Hidden
                    : definition.quality_type;
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                if (showQualityHint && definition != null &&
                    qualityType != ObjectDefinition.QualityType.Hidden)
                {
                    // Quality may be derived from synchronized inventory contents
                    // (most importantly the body inside a grave). A visual redraw
                    // alone leaves the existing skull widget stale.
                    wgo.SetQualityHint(true);
                }
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
            }
            catch (Exception ex)
            {
                if (!IsCurrentOrUnscoped(postRestoreCurrent))
                    return false;
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Failed to redraw synchronized WGO '{wgo.obj_id}': {ex.Message}");
            }

            return IsCurrentOrUnscoped(postRestoreCurrent);
        }
    }
}
