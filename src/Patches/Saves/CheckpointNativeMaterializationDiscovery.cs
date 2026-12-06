using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Carries the closed index receipt from one native discovery callback to
    /// the exact slot object selected by local-host startup. A receipt remains
    /// storage evidence only and is rechecked at each load boundary.
    /// </summary>
    internal static class CheckpointNativeMaterializationPatches
    {
        internal const string DamagedSlotDisplayText =
            "DAMAGED SAVE — UNAVAILABLE";
        internal const string DamagedSlotDetailsText =
            "Native save files are incomplete.";

        private sealed class ReceiptHolder
        {
            internal CheckpointNativeMaterializationReadReceipt Receipt;
        }

        private sealed class DamagedSlotHolder
        {
            internal string Basename;
            internal string CatalogRoot;
        }

        private static readonly ConditionalWeakTable<SaveSlotData, ReceiptHolder>
            receiptsBySlot = new ConditionalWeakTable<SaveSlotData, ReceiptHolder>();
        private static readonly ConditionalWeakTable<SaveSlotData, DamagedSlotHolder>
            damagedSlotsBySlot = new ConditionalWeakTable<SaveSlotData, DamagedSlotHolder>();

        internal static List<SaveSlotData> FilterDiscoveredSlots(
            IList<SaveSlotData> nativeSlots, string capturedNativeFolder,
            string currentNativeFolder)
        {
            if (nativeSlots == null) return null;
            if (!CheckpointNativeMaterializationCatalogRoot.TryResolveCapturedFolder(
                    capturedNativeFolder, currentNativeFolder,
                    out string catalogRoot))
                return new List<SaveSlotData>();

            List<SaveSlotData> manualVisible = ManualSavePublication.FilterSlotsForDiscovery(
                nativeSlots, capturedNativeFolder) ?? new List<SaveSlotData>();
            if (!CheckpointNativeMaterializationStore.TryListMaterializedSlotsForDiscovery(
                    catalogRoot, capturedNativeFolder,
                    out CheckpointNativeMaterializationReadReceipt[] receipts,
                    out string[] halfDeletedBasenames,
                    out CheckpointNativeMaterializationFailure failure))
            {
                CoopMod.Logger.LogWarning(
                    "[NativeCheckpoint] Indexed slots are hidden because their catalog " +
                    "could not be verified: " + failure);
                return RemoveUnverifiedReservedSlots(manualVisible);
            }

            var byBasename = new Dictionary<string,
                CheckpointNativeMaterializationReadReceipt>(StringComparer.Ordinal);
            var halfDeleted = new HashSet<string>(
                halfDeletedBasenames ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (receipts != null)
            {
                foreach (CheckpointNativeMaterializationReadReceipt receipt in receipts)
                {
                    if (receipt == null || byBasename.ContainsKey(receipt.Basename))
                        return RemoveUnverifiedReservedSlots(manualVisible);
                    byBasename.Add(receipt.Basename, receipt);
                }
            }

            var visible = new List<SaveSlotData>(manualVisible.Count + halfDeleted.Count);
            var visibleDamaged = new HashSet<string>(StringComparer.Ordinal);
            foreach (SaveSlotData slot in manualVisible)
            {
                if (slot == null)
                {
                    visible.Add(null);
                    continue;
                }

                string basename = slot.filename_no_extension;
                if (!CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        basename))
                {
                    damagedSlotsBySlot.Remove(slot);
                    receiptsBySlot.Remove(slot);
                    visible.Add(slot);
                    continue;
                }

                if (halfDeleted.Contains(basename))
                {
                    receiptsBySlot.Remove(slot);
                    BindDamagedSlot(slot, basename, catalogRoot);
                    visibleDamaged.Add(basename);
                    visible.Add(slot);
                    continue;
                }

                if (!byBasename.TryGetValue(basename,
                        out CheckpointNativeMaterializationReadReceipt receipt) ||
                    !receipt.MatchesNativeMetadata(slot.stats, slot.real_time,
                        slot.game_time, slot.version))
                {
                    receiptsBySlot.Remove(slot);
                    damagedSlotsBySlot.Remove(slot);
                    continue;
                }

                damagedSlotsBySlot.Remove(slot);
                receiptsBySlot.Remove(slot);
                receiptsBySlot.Add(slot, new ReceiptHolder { Receipt = receipt });
                visible.Add(slot);
            }

            foreach (string basename in halfDeleted)
            {
                if (visibleDamaged.Contains(basename)) continue;
                var damaged = new SaveSlotData
                {
                    filename_no_extension = basename,
                    stats = string.Empty,
                    real_time = DamagedSlotDisplayText,
                    game_time = 0f,
                    version = 0f
                };
                BindDamagedSlot(damaged, basename, catalogRoot);
                visible.Add(damaged);
            }
            return visible;
        }

        private static void BindDamagedSlot(SaveSlotData slot, string basename,
            string catalogRoot)
        {
            if (slot == null || string.IsNullOrEmpty(basename) ||
                string.IsNullOrEmpty(catalogRoot)) return;
            damagedSlotsBySlot.Remove(slot);
            damagedSlotsBySlot.Add(slot, new DamagedSlotHolder
            {
                Basename = basename,
                CatalogRoot = catalogRoot
            });
        }

        internal static bool IsDamagedSlot(SaveSlotData slot)
        {
            string nativeFolder;
            try { nativeFolder = PlatformSpecific.GetSaveFolder(); }
            catch { return false; }
            return IsDamagedSlot(slot, nativeFolder);
        }

        internal static bool IsDamagedSlot(SaveSlotData slot, string nativeSaveFolder)
        {
            return HasDamagedSlotMarker(slot) &&
                damagedSlotsBySlot.TryGetValue(slot, out DamagedSlotHolder holder) &&
                CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    holder.CatalogRoot, nativeSaveFolder);
        }

        private static bool HasDamagedSlotMarker(SaveSlotData slot)
        {
            return slot != null && !string.IsNullOrEmpty(slot.filename_no_extension) &&
                damagedSlotsBySlot.TryGetValue(slot, out DamagedSlotHolder holder) &&
                holder != null && string.Equals(holder.Basename,
                    slot.filename_no_extension, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(holder.CatalogRoot);
        }

        internal static bool TryGetDiscoveredReceipt(SaveSlotData slot,
            string nativeSaveFolder,
            out CheckpointNativeMaterializationReadReceipt receipt)
        {
            receipt = null;
            if (slot == null || HasDamagedSlotMarker(slot) ||
                string.IsNullOrEmpty(slot.filename_no_extension) ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension) ||
                !receiptsBySlot.TryGetValue(slot, out ReceiptHolder holder) ||
                holder?.Receipt == null ||
                !holder.Receipt.MatchesNativeMetadata(slot.stats, slot.real_time,
                    slot.game_time, slot.version) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                    holder.Receipt.CatalogRoot, nativeSaveFolder) ||
                !string.Equals(holder.Receipt.Basename, slot.filename_no_extension,
                    StringComparison.Ordinal)) return false;
            receipt = holder.Receipt;
            return true;
        }

        /// <summary>
        /// Passively confirms that a slot still carries the exact receipt object
        /// that was previously verified and bound during discovery. This is an
        /// identity/metadata hint for no-work host ticks only; it does not prove
        /// that the receipt is still durable or authorize a load or mutation.
        /// </summary>
        internal static bool IsSameDiscoveredReceiptForSlot(SaveSlotData slot,
            CheckpointNativeMaterializationReadReceipt expected)
        {
            try
            {
                return slot != null && expected != null &&
                    !HasDamagedSlotMarker(slot) &&
                    !string.IsNullOrEmpty(slot.filename_no_extension) &&
                    receiptsBySlot.TryGetValue(slot, out ReceiptHolder holder) &&
                    holder?.Receipt != null && ReferenceEquals(holder.Receipt, expected) &&
                    expected.MatchesNativeMetadata(slot.stats, slot.real_time,
                        slot.game_time, slot.version) &&
                    string.Equals(expected.Basename, slot.filename_no_extension,
                        StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// After the host re-materialized a discovered slot from a later
        /// revision of the same campaign (the newcomer continuation), binds the
        /// new receipt to the same slot object. Each of these must hold:
        /// <list type="bullet">
        /// <item>the slot still carries exactly <paramref name="previous"/>;</item>
        /// <item>the replacement names the same basename, catalog, campaign,
        /// store and generation;</item>
        /// <item>the replacement is current and matches the slot's native
        /// metadata, which the continuation carries unchanged.</item>
        /// </list>
        /// Storage evidence only; every later load boundary rechecks it.
        /// </summary>
        internal static bool TryBindRematerializedReceipt(SaveSlotData slot,
            CheckpointNativeMaterializationReadReceipt previous,
            CheckpointNativeMaterializationReadReceipt replacement)
        {
            try
            {
                if (slot == null || previous == null || replacement == null ||
                    ReferenceEquals(previous, replacement) ||
                    !receiptsBySlot.TryGetValue(slot, out ReceiptHolder holder) ||
                    holder == null || !ReferenceEquals(holder.Receipt, previous) ||
                    !string.Equals(replacement.Basename, previous.Basename,
                        StringComparison.Ordinal) ||
                    !string.Equals(replacement.Basename, slot.filename_no_extension,
                        StringComparison.Ordinal) ||
                    !string.Equals(replacement.CatalogRoot, previous.CatalogRoot,
                        StringComparison.Ordinal) ||
                    replacement.CampaignId != previous.CampaignId ||
                    replacement.StoreId != previous.StoreId ||
                    replacement.SelectionGeneration != previous.SelectionGeneration ||
                    !replacement.MatchesNativeMetadata(slot.stats, slot.real_time,
                        slot.game_time, slot.version) ||
                    !replacement.IsCurrent())
                    return false;
                holder.Receipt = replacement;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// After the host's own checkpoint re-materialized the running game's session
        /// slot from a later head of the same campaign: moves the slot object's four
        /// native metadata fields to the replacement's native info (the fields the native
        /// save would have prepared) and binds the replacement as the slot's receipt, so a
        /// running join can again check the slot against its current receipt. Nothing
        /// stays changed unless the bind is accepted.
        /// </summary>
        internal static bool TryRebindSessionSlotAfterCheckpoint(SaveSlotData slot,
            string nativeSaveFolder, CheckpointNativeMaterializationReadReceipt replacement)
        {
            try
            {
                if (slot == null || replacement == null ||
                    !TryGetDiscoveredReceipt(slot, nativeSaveFolder,
                        out CheckpointNativeMaterializationReadReceipt previous))
                    return false;

                string stats = slot.stats;
                string realTime = slot.real_time;
                float gameTime = slot.game_time;
                float version = slot.version;
                slot.stats = replacement.NativeStats;
                slot.real_time = replacement.NativeRealTime;
                slot.game_time = replacement.NativeGameTime;
                slot.version = replacement.NativeVersion;
                if (TryBindRematerializedReceipt(slot, previous, replacement)) return true;

                slot.stats = stats;
                slot.real_time = realTime;
                slot.game_time = gameTime;
                slot.version = version;
                return false;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Links a new game's released save slot to the receipt of the campaign save it was
        /// materialized from (the new game's first checkpoint). The save menu links every
        /// loaded campaign save this way; the released slot is created by the new-game
        /// release itself and never passes through the menu. Each of these must hold:
        /// <list type="bullet">
        /// <item>the slot is an indexed campaign slot named exactly by the receipt;</item>
        /// <item>the receipt matches the slot's native metadata and this native folder;</item>
        /// <item>the receipt is still the campaign's selected head;</item>
        /// <item>the slot carries no other receipt.</item>
        /// </list>
        /// Storage evidence only; every later save and load boundary rechecks it.
        /// </summary>
        internal static bool TryBindReleasedNewGameSlot(SaveSlotData slot,
            string nativeSaveFolder, CheckpointNativeMaterializationReadReceipt receipt)
        {
            try
            {
                if (slot == null || receipt == null || HasDamagedSlotMarker(slot) ||
                    string.IsNullOrEmpty(slot.filename_no_extension) ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension) ||
                    !string.Equals(receipt.Basename, slot.filename_no_extension,
                        StringComparison.Ordinal) ||
                    !receipt.MatchesNativeMetadata(slot.stats, slot.real_time,
                        slot.game_time, slot.version) ||
                    !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(
                        receipt.CatalogRoot, nativeSaveFolder) ||
                    !receipt.IsCurrent())
                    return false;
                if (receiptsBySlot.TryGetValue(slot, out ReceiptHolder existing))
                    return existing != null && ReferenceEquals(existing.Receipt, receipt);
                receiptsBySlot.Add(slot, new ReceiptHolder { Receipt = receipt });
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryGetCurrentReceipt(SaveSlotData slot,
            string nativeSaveFolder,
            out CheckpointNativeMaterializationReadReceipt receipt)
        {
            return TryGetDiscoveredReceipt(slot, nativeSaveFolder, out receipt) &&
                receipt.IsCurrent();
        }

        /// <summary>
        /// Cheap currentness hint for a host-start click: proves the discovered
        /// receipt's exact campaign, store, generation and head are still the
        /// selected pointer, without reopening the committed container or
        /// re-reading the slot's native outputs. A positive answer does not
        /// admit content by itself; the native read still fully reopens and
        /// verifies the receipt on its worker before any byte is used. A
        /// negative answer sends the caller to the full reopen.
        /// </summary>
        internal static bool TryConfirmSelectedHeadUnchanged(
            CheckpointNativeMaterializationReadReceipt receipt)
        {
            if (receipt == null || string.IsNullOrEmpty(receipt.CatalogRoot) ||
                receipt.CampaignId == Guid.Empty || receipt.StoreId == Guid.Empty ||
                receipt.SelectionGeneration == 0UL || receipt.SourceReference == null)
                return false;
            try
            {
#if LOCAL_HOST_NATIVE_READ_TESTS
                // Portable hosts model the selected pointer on the discovered
                // receipt itself; the production store is not linked there.
                return receipt.IsCurrent();
#else
                return ActiveCampaignSelectionStore.IsExactCurrentHeadPointer(
                    receipt.CatalogRoot, receipt.CampaignId, receipt.SelectionGeneration,
                    receipt.StoreId, receipt.SourceReference, receipt.Files);
#endif
            }
            catch (Exception) { return false; }
        }

        internal static bool IsCurrentMaterializedSlot(SaveSlotData slot)
        {
            string nativeFolder;
            try { nativeFolder = PlatformSpecific.GetSaveFolder(); }
            catch { return false; }
            return TryGetCurrentReceipt(slot, nativeFolder, out _);
        }

        private static List<SaveSlotData> RemoveUnverifiedReservedSlots(
            IList<SaveSlotData> slots)
        {
            var visible = new List<SaveSlotData>(slots?.Count ?? 0);
            if (slots == null) return visible;
            foreach (SaveSlotData slot in slots)
            {
                if (slot == null ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension))
                    visible.Add(slot);
            }
            return visible;
        }
    }
}
