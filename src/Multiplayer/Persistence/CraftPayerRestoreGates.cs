using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The payer's restart credit (WP-6 stage 2 (iv)): the conditions under which an order that the host sends as a restore
    /// order credits its documents into the payer's game. Every condition must hold; otherwise the answer is ResultNoRecord and
    /// nothing changes. Portable, so each condition has its own seeded break.
    /// </summary>
    internal static class CraftRestartCreditGate
    {
        internal static bool Admit(bool fromHost, bool namesPayer, bool custodyNonzero, bool startedHere, bool craftIdle,
            PayerCreditDecision decision, bool documentsCanonical) =>
            fromHost && namesPayer && custodyNonzero && !startedHere && craftIdle &&
            decision == PayerCreditDecision.Credit && documentsCanonical;
    }

    /// <summary>
    /// The payer's replaced-record credit (WP-6 stage 2 (R4)): a restore order credits the host's copy of the start when the
    /// payer's own start still names the order's job (same recipe, lease revision and amount, and the station still runs it),
    /// but its used list is no longer the list that start built. Every condition must hold; otherwise nothing changes. A
    /// replaced list is the only case that reaches it: a start whose list is intact is settled from that list.
    /// </summary>
    internal static class CraftReplacedCreditGate
    {
        internal static bool Admit(bool fromHost, bool namesPayer, bool custodyNonzero, bool sameJob, bool listReplaced,
            PayerCreditDecision decision, bool documentsCanonical) =>
            fromHost && namesPayer && custodyNonzero && sameJob && listReplaced &&
            decision == PayerCreditDecision.Credit && documentsCanonical;
    }

    /// <summary>
    /// Note DV (slice d-save1d): the payer's started job is still recorded, but its craft has ended, because another player
    /// cancelled it while the payer was away. A restore order credits the host's copy of the record once: the same custody id
    /// the marker has not held, a payer named by the order, a craft that is no longer running and whose used list was replaced
    /// (or emptied). Every condition must hold; otherwise nothing changes.
    /// </summary>
    internal static class CraftEndedRestoreCreditGate
    {
        internal static bool Admit(bool fromHost, bool namesPayer, bool custodyNonzero, bool craftIdle, bool listReplaced,
            PayerCreditDecision decision, bool documentsCanonical) =>
            fromHost && namesPayer && custodyNonzero && craftIdle && listReplaced &&
            decision == PayerCreditDecision.Credit && documentsCanonical;
    }

    /// <summary>
    /// The restore order's documents, admitted with the claim tail's bounds (1 to 64 documents, 1 to 15360 bytes each, 64 KiB
    /// in all). Each document must decode and re-serialize to its exact bytes, so a document that is not canonical is refused.
    /// </summary>
    internal static class CraftRestoreDocuments
    {
        internal static bool TryAdmit<T>(IList<byte[]> documents, Func<byte[], T> read, Func<T, byte[]> write,
            out List<T> items) where T : class
        {
            items = null;
            if (documents == null || documents.Count < 1 || documents.Count > CraftPayerCustodyRecord.MaximumDocuments) return false;
            var admitted = new List<T>(documents.Count);
            int total = 0;
            for (int i = 0; i < documents.Count; i++)
            {
                byte[] document = documents[i];
                if (document == null || document.Length < 1 || document.Length > CraftPayerCustodyRecord.MaximumDocumentBytes)
                    return false;
                total += document.Length;
                if (total > CraftPayerCustodyRecord.MaximumRecordDocumentBytes) return false;
                T item;
                byte[] again;
                try
                {
                    item = read(document);
                    if (item == null) return false;
                    again = write(item);
                }
                catch (Exception) { return false; }
                if (!SameBytes(again, document)) return false;
                admitted.Add(item);
            }
            items = admitted;
            return true;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }

    /// <summary>
    /// The payer's acceptance of a host's retire notice (WP-6 stage 2 (iv)). Only the authenticated host, for this payer, in
    /// the current session, with a nonzero id. Anything else changes nothing.
    /// </summary>
    internal static class CraftRetireNoticeGate
    {
        internal static bool Accept(bool senderIsHost, ulong target, ulong localSteamId, bool sessionCurrent, Guid custodyId) =>
            senderIsHost && sessionCurrent && localSteamId != 0UL && target == localSteamId && custodyId != Guid.Empty;
    }
}
