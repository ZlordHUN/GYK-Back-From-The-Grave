using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>The host's own containers, as the host core needs them. The game glue implements it.</summary>
    internal interface ICraftContainerStore
    {
        /// <summary>The host's view of one container, or null when the host cannot see it.</summary>
        CraftContainerView Resolve(long uniqueId);
        /// <summary>Removes count of one item from the host's copy. False when the host does not hold that many.</summary>
        bool Remove(long uniqueId, string itemId, int count);
        /// <summary>Adds count of one item to the host's copy.</summary>
        bool Add(long uniqueId, string itemId, int count);
    }

    /// <summary>The host's answer to one request (subtype 13).</summary>
    internal struct CraftContainerDeltaAnswer
    {
        public ulong OperationId;
        public ushort Iteration;
        public ulong TargetSteamId;
        public byte Outcome;
        public byte Refusal;
    }

    /// <summary>
    /// The host's side of a craft container delta (protocol 66). Order: the session and sender check, the once-only
    /// record, the admission policy against the host's ledger, then an all-or-nothing apply on the host's own
    /// containers, then the answer. A resend of an applied key is answered as applied and applies nothing. Portable:
    /// the ledger facts and the containers come in through the caller's delegate and interface.
    /// </summary>
    internal sealed class CraftContainerDeltaHostCore
    {
        private readonly HashSet<string> applied = new HashSet<string>(StringComparer.Ordinal);

        internal int AppliedCount => applied.Count;

        internal bool WasApplied(string operationKey) => applied.Contains(operationKey);

        /// <summary>A session change or a peer leaving forgets the once-only record with the session.</summary>
        internal void Clear() => applied.Clear();

        /// <summary>
        /// Receives one decoded request. <paramref name="facts"/> is called only after the session and sender check and the
        /// once-only check, so the ledger is read only for a frame that may be applied.
        /// </summary>
        internal CraftContainerDeltaAnswer Receive(ulong senderSteamId, bool localIsHost, bool senderIsLocal,
            bool senderAuthenticated, CraftContainerDelta request, Func<CraftContainerDelta, CraftContainerDeltaFacts> facts,
            ICraftContainerStore store)
        {
            if (request == null || request.Subtype != CraftContainerDeltaCodec.SubRequest)
                return Refused(senderSteamId, request, (byte)CraftContainerRefusal.Shape);

            // The session and the sender come first: only the host applies, and only an authenticated member other than the host.
            if (!localIsHost || senderIsLocal || !senderAuthenticated || senderSteamId == 0UL)
                return Refused(senderSteamId, request, (byte)CraftContainerRefusal.NotSender);

            CraftContainerDeltaKind kind = KindOf(request.Kind);
            string key = CraftContainerDeltaPolicy.OperationKey(senderSteamId, request.UniqueId, request.LeaseRevision,
                request.CraftId, request.OperationId, request.Iteration);
            if (applied.Contains(key)) return Answer(senderSteamId, request, CraftContainerDeltaCodec.OutcomeApplied, 0);

            CraftContainerDeltaFacts ledger = facts == null ? null : facts(request);
            if (ledger == null || store == null) return Refused(senderSteamId, request, (byte)CraftContainerRefusal.JobState);
            ledger.SenderSteamId = senderSteamId;
            ledger.AlreadyApplied = false;
            CraftContainerRefusal verdict = CraftContainerDeltaPolicy.Evaluate(kind, request.Entries, ledger);
            if (verdict != CraftContainerRefusal.None) return Refused(senderSteamId, request, (byte)verdict);

            if (!ApplyAll(store, request.Entries))
                return Refused(senderSteamId, request, (byte)CraftContainerRefusal.ContainerMissing);
            applied.Add(key);
            return Answer(senderSteamId, request, CraftContainerDeltaCodec.OutcomeApplied, 0);
        }

        /// <summary>
        /// Applies every entry or none. A failed entry puts back the entries already applied, in reverse, so the host's
        /// copy is exactly as it was.
        /// </summary>
        internal static bool ApplyAll(ICraftContainerStore store, IList<CraftContainerEntry> entries)
        {
            if (store == null || entries == null) return false;
            var done = new List<CraftContainerEntry>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                CraftContainerEntry entry = entries[i];
                bool ok = entry.Remove
                    ? store.Remove(entry.ContainerUniqueId, entry.ItemId, entry.Count)
                    : store.Add(entry.ContainerUniqueId, entry.ItemId, entry.Count);
                if (!ok)
                {
                    for (int j = done.Count - 1; j >= 0; j--)
                    {
                        CraftContainerEntry back = done[j];
                        if (back.Remove) store.Add(back.ContainerUniqueId, back.ItemId, back.Count);
                        else store.Remove(back.ContainerUniqueId, back.ItemId, back.Count);
                    }
                    return false;
                }
                done.Add(entry);
            }
            return true;
        }

        internal static CraftContainerDeltaKind KindOf(byte kind)
        {
            if (kind == CraftContainerDeltaCodec.KindConsume) return CraftContainerDeltaKind.Consume;
            if (kind == CraftContainerDeltaCodec.KindProduce) return CraftContainerDeltaKind.Produce;
            return CraftContainerDeltaKind.Unknown;
        }

        private static CraftContainerDeltaAnswer Refused(ulong senderSteamId, CraftContainerDelta request, byte refusal) =>
            Answer(senderSteamId, request, CraftContainerDeltaCodec.OutcomeRefused, refusal);

        private static CraftContainerDeltaAnswer Answer(ulong senderSteamId, CraftContainerDelta request, byte outcome, byte refusal) =>
            new CraftContainerDeltaAnswer
            {
                OperationId = request?.OperationId ?? 0UL,
                Iteration = request?.Iteration ?? (ushort)0,
                TargetSteamId = senderSteamId,
                Outcome = outcome,
                Refusal = refusal,
            };
    }
}
