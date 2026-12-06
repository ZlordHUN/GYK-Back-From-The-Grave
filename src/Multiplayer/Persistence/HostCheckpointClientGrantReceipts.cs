using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Derives a host-framed member record's grant receipt rows from the uploaded
    /// client body. A client holds no ledger of its own: its delivered per-grant
    /// receipts are the native receipt ids in the profile body's personal-grant
    /// receipt list. The host frames that body at the target revision, so a receipt
    /// found there is bound to that character revision and to the ledger selected
    /// for the checkpoint: the caller passes the grant ledger of the one tip its
    /// attempt reads for the parent head, and the coordinator reads that tip again
    /// before it composes, so this never reads a ledger of its own. Keys that name no
    /// event in that ledger are ignored; an unreadable body or a ledger that carries
    /// no derived event keeps the parent's carried rows, so framing never invents a
    /// receipt.
    /// </summary>
    internal static class HostCheckpointClientGrantReceipts
    {
        internal delegate bool HeldReceiptReader(ulong member, ulong revision, byte[] body,
            IReadOnlyList<string> receiptIds, out IReadOnlyList<string> heldReceiptIds);

        private static readonly object Sync = new object();
        private static HeldReceiptReader heldReceiptReader;

        internal static void Register(HeldReceiptReader held)
        {
            lock (Sync) heldReceiptReader = held;
        }

        internal static void Unregister()
        {
            lock (Sync) heldReceiptReader = null;
        }

        internal static bool TryExtend(CampaignRevisionReference parentHead,
            GrantEventLedger ledger, byte[] parentCapsule, ulong member, ulong revision,
            byte[] body, CampaignCharacterCapsuleGrantReceipts carried,
            out CampaignCharacterCapsuleGrantReceipts extended)
        {
            extended = carried;
            if (parentHead == null || ledger == null || parentCapsule == null || member == 0UL ||
                revision == 0UL || body == null || body.Length <= 0 ||
                carried == null || carried.Count > CampaignCharacterCapsuleGrantReceipts.MaximumReceipts)
                return false;

            HeldReceiptReader readHeld;
            lock (Sync) readHeld = heldReceiptReader;
            if (readHeld == null) return false;

            try
            {
                if (ledger.CampaignId != parentHead.CampaignId || ledger.Count == 0 ||
                    ledger.Count > GrantEventLedger.MaximumEvents)
                    return false;
                if (ledger.Count > CampaignCharacterCapsuleGrantReceipts.MaximumReceipts) return false;

                var receiptIds = new List<string>(ledger.Count);
                for (int i = 0; i < ledger.Count; i++)
                {
                    GrantEventRecord record = ledger.GetEvent(i);
                    if (record == null || string.IsNullOrEmpty(record.OccurrenceKey)) return false;
                    receiptIds.Add(record.OccurrenceKey);
                }
                if (!readHeld(member, revision, body, receiptIds,
                        out IReadOnlyList<string> held) || held == null || held.Count == 0)
                    return false;

                var existing = new HashSet<Guid>();
                for (int i = 0; i < carried.Count; i++)
                    existing.Add(carried.GetReceipt(i).EventId);

                var rows = new List<CampaignCharacterCapsuleGrantReceipt>(carried.Count + held.Count);
                for (int i = 0; i < carried.Count; i++) rows.Add(carried.GetReceipt(i));
                bool added = false;
                for (int i = 0; i < held.Count; i++)
                {
                    GrantEventRecord source = FindByOccurrenceKey(ledger, held[i]);
                    if (source == null) continue;
                    if (existing.Contains(source.EventId)) continue;
                    if (!CampaignCharacterCapsuleGrantReceipt.TryCreate(member,
                            source.OriginCampaignId, source.EventId, source.GetEventDigest(),
                            revision, out CampaignCharacterCapsuleGrantReceipt row, out _))
                        continue;
                    rows.Add(row);
                    existing.Add(source.EventId);
                    added = true;
                }
                if (!added) return false;

                rows.Sort(CampaignCharacterCapsuleGrantReceipts.CompareReceipt);
                if (!CampaignCharacterCapsuleGrantReceipts.TryCreatePassive(member, revision,
                        rows, out CampaignCharacterCapsuleGrantReceipts result, out _))
                    return false;
                extended = result;
                return true;
            }
            catch (Exception)
            {
                extended = carried;
                return false;
            }
        }

        private static GrantEventRecord FindByOccurrenceKey(GrantEventLedger ledger, string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            for (int i = 0; i < ledger.Count; i++)
            {
                GrantEventRecord record = ledger.GetEvent(i);
                if (record != null && string.Equals(record.OccurrenceKey, key,
                        StringComparison.Ordinal))
                    return record;
            }
            return null;
        }
    }
}
