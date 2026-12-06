using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Which owner's character state one party transaction describes.</summary>
    public enum PartyConvergenceTarget : byte
    {
        /// <summary>The local machine's own host/keeper.</summary>
        Host = 1,

        /// <summary>A joining receiver's own keeper.</summary>
        Receiver = 2
    }

    /// <summary>Why a production party-convergence binding or receipt was refused.</summary>
    public enum PartyCheckpointConvergenceRefusal : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The exact session/actor/head/target binding is missing or malformed.</summary>
        InvalidBinding = 1,

        /// <summary>A retained character descriptor is missing or malformed.</summary>
        InvalidMember = 2,

        /// <summary>The checkpoint does not carry an active owner's exact record.</summary>
        MissingRecord = 3,

        /// <summary>The canonical load receipt was refused by the portable model.</summary>
        ReceiptRefused = 4,

        /// <summary>The receipt names another campaign, head, host or target actor.</summary>
        ReceiptMismatch = 5,

        /// <summary>The canonical removal snapshot is not the one this binding expects.</summary>
        RemovalMismatch = 6,

        /// <summary>The transaction is not yet complete enough to report.</summary>
        NotVerified = 7
    }

    /// <summary>
    /// The exact production identity one party checkpoint transaction is bound to:
    /// the current lobby, host, actor-operation session epoch, world generation and
    /// load/request identity, the accepted campaign head and digest, the target
    /// role, and the frozen active roster. Constructing a binding copies and checks
    /// every value; it does not prove any of them is current. The caller must take
    /// them from the authenticated transfer/session objects it already validated.
    /// </summary>
    public sealed class PartyCheckpointConvergenceBinding
    {
        private readonly byte[] headDigest;
        private readonly ulong[] roster;

        private PartyCheckpointConvergenceBinding(Guid campaignId, ulong headRevision,
            byte[] ownedHeadDigest, ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong worldGenerationId, ulong requestId,
            ulong actorSteamId, PartyConvergenceTarget target, ulong[] ownedRoster)
        {
            CampaignId = campaignId;
            HeadRevision = headRevision;
            headDigest = ownedHeadDigest;
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            RequestId = requestId;
            ActorSteamId = actorSteamId;
            Target = target;
            roster = ownedRoster;
        }

        /// <summary>The campaign the accepted checkpoint belongs to.</summary>
        public Guid CampaignId { get; }

        /// <summary>The accepted head revision.</summary>
        public ulong HeadRevision { get; }

        /// <summary>The current lobby.</summary>
        public ulong LobbyId { get; }

        /// <summary>The current lobby host.</summary>
        public ulong HostSteamId { get; }

        /// <summary>The actor-operation session epoch.</summary>
        public ulong SessionEpoch { get; }

        /// <summary>The current world generation.</summary>
        public ulong WorldGenerationId { get; }

        /// <summary>The current load/request identity.</summary>
        public ulong RequestId { get; }

        /// <summary>The owner whose record this transaction describes.</summary>
        public ulong ActorSteamId { get; }

        /// <summary>Which character-state owner the transaction describes.</summary>
        public PartyConvergenceTarget Target { get; }

        /// <summary>How many active owners the frozen roster names.</summary>
        public int ActiveCount => roster.Length;

        /// <summary>A copy of the frozen active roster, ascending.</summary>
        public ulong[] CopyRoster()
        {
            return (ulong[])roster.Clone();
        }

        /// <summary>The active Steam ID at one ascending index.</summary>
        public ulong GetActive(int index)
        {
            if (index < 0 || index >= roster.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return roster[index];
        }

        /// <summary>Whether the frozen roster names the Steam ID.</summary>
        public bool IsActive(ulong steamId)
        {
            for (int index = 0; index < roster.Length; index++)
                if (roster[index] == steamId) return true;
            return false;
        }

        /// <summary>A copy of the accepted head digest.</summary>
        public byte[] CopyHeadDigest()
        {
            return (byte[])headDigest.Clone();
        }

        /// <summary>The replication epoch these identities describe.</summary>
        public ReplicationEpoch Epoch =>
            new ReplicationEpoch(SessionEpoch, WorldGenerationId, RequestId);

        /// <summary>Exact identity comparison, roster and digest included.</summary>
        public bool Matches(PartyCheckpointConvergenceBinding other)
        {
            if (other == null || CampaignId != other.CampaignId ||
                HeadRevision != other.HeadRevision || LobbyId != other.LobbyId ||
                HostSteamId != other.HostSteamId ||
                SessionEpoch != other.SessionEpoch ||
                WorldGenerationId != other.WorldGenerationId ||
                RequestId != other.RequestId || ActorSteamId != other.ActorSteamId ||
                Target != other.Target || roster.Length != other.roster.Length ||
                !PartyCheckpointLoad.SameBytes(headDigest, other.headDigest))
                return false;
            for (int index = 0; index < roster.Length; index++)
                if (roster[index] != other.roster[index]) return false;
            return true;
        }

        /// <summary>
        /// Create one exact binding. Every identity is nonzero except the campaign
        /// and head, which the portable model validates; the roster is ascending,
        /// unique, one to four members, and contains both the host and the target
        /// actor.
        /// </summary>
        public static bool TryCreate(Guid campaignId, ulong headRevision,
            byte[] headDigestBytes, ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong worldGenerationId, ulong requestId,
            ulong actorSteamId, PartyConvergenceTarget target, IList<ulong> activeRoster,
            out PartyCheckpointConvergenceBinding binding)
        {
            binding = null;
            if (campaignId == Guid.Empty || headRevision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidDigest(headDigestBytes) ||
                lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL ||
                worldGenerationId == 0UL || requestId == 0UL ||
                actorSteamId == 0UL ||
                (target != PartyConvergenceTarget.Host &&
                 target != PartyConvergenceTarget.Receiver) ||
                (target == PartyConvergenceTarget.Host
                    ? actorSteamId != hostSteamId
                    : actorSteamId == hostSteamId) ||
                !TryCopyRoster(activeRoster, out ulong[] roster))
                return false;
            if (!Contains(roster, hostSteamId) || !Contains(roster, actorSteamId))
                return false;

            binding = new PartyCheckpointConvergenceBinding(campaignId, headRevision,
                (byte[])headDigestBytes.Clone(), lobbyId, hostSteamId, sessionEpoch,
                worldGenerationId, requestId, actorSteamId, target, roster);
            return true;
        }

        private static bool TryCopyRoster(IList<ulong> source, out ulong[] roster)
        {
            roster = null;
            int count;
            try { count = source == null ? 0 : source.Count; }
            catch (Exception) { return false; }
            if (!PartyCheckpointLoadPolicy.IsValidActiveCount(count)) return false;
            var copy = new ulong[count];
            try
            {
                for (int index = 0; index < count; index++)
                {
                    copy[index] = source[index];
                    if (copy[index] == 0UL) return false;
                    if (index > 0 && copy[index] <= copy[index - 1]) return false;
                }
            }
            catch (Exception) { return false; }
            roster = copy;
            return true;
        }

        private static bool Contains(ulong[] values, ulong value)
        {
            for (int index = 0; index < values.Length; index++)
                if (values[index] == value) return true;
            return false;
        }
    }

    /// <summary>
    /// Production bridge between the authenticated checkpoint transfer/session
    /// identities and the portable full-party load model.
    ///
    /// It produces the canonical receipt for one exact owner from the manifest's
    /// retained table: the local owner's record is the only one marked installed;
    /// every other active owner's record is marked carried, never installed into
    /// the local player's state. A host-side expectation marks every record carried,
    /// because the host has no authority to install a remote owner's record.
    ///
    /// The bridge does not authenticate anything. The caller supplies identities it
    /// already validated and the manifest/custody it already admitted; this class
    /// only checks that they agree exactly.
    /// </summary>
    public static class PartyCheckpointConvergenceBridge
    {
        /// <summary>
        /// Build the canonical receipt for one binding from the exact retained
        /// table and canonical removal snapshot. <paramref name="installLocalRecord"/>
        /// is true only for the owner's own machine; a host-side expectation passes
        /// false so every active record is carried, not installed.
        /// </summary>
        public static bool TryBuildReceipt(PartyCheckpointConvergenceBinding binding,
            IList<PartyCheckpointMember> retainedMembers,
            IList<KeyValuePair<ulong, ulong>> canonicalRemovals,
            bool installLocalRecord, out PartyCheckpointLoadReceipt receipt,
            out PartyCheckpointConvergenceRefusal refusal)
        {
            receipt = null;
            refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (binding == null ||
                !PartyCheckpointClaim.TryCreate(binding.CampaignId, binding.HeadRevision,
                    binding.CopyHeadDigest(), binding.HostSteamId, binding.CopyRoster(),
                    out PartyCheckpointClaim claim))
                return false;

            refusal = PartyCheckpointConvergenceRefusal.InvalidMember;
            if (!PartyCheckpointLoad.TryBegin(claim, retainedMembers,
                    canonicalRemovals, binding.ActorSteamId, null,
                    out PartyCheckpointLoad load, out PartyCheckpointLoadRefusal loadRefusal))
            {
                refusal = loadRefusal == PartyCheckpointLoadRefusal.MissingActiveMember
                    ? PartyCheckpointConvergenceRefusal.MissingRecord
                    : PartyCheckpointConvergenceRefusal.ReceiptRefused;
                return false;
            }

            while (load.TryGetCurrentStep(out PartyCheckpointLoadStep step))
            {
                bool installed = installLocalRecord &&
                    step.SteamId == binding.ActorSteamId;
                if (installed)
                {
                    if (!load.MarkInstalled(step.SteamId))
                    {
                        refusal = PartyCheckpointConvergenceRefusal.ReceiptRefused;
                        return false;
                    }
                }
                else if (!load.MarkCarried(step.SteamId))
                {
                    refusal = PartyCheckpointConvergenceRefusal.ReceiptRefused;
                    return false;
                }
            }

            if (!load.TryCompleteVerified(out receipt))
            {
                refusal = PartyCheckpointConvergenceRefusal.NotVerified;
                return false;
            }
            refusal = PartyCheckpointConvergenceRefusal.None;
            return true;
        }

        /// <summary>
        /// Verify a receipt against one exact binding, retained table and canonical
        /// removal snapshot. The check is exact: another campaign, head, host,
        /// actor, roster, retained table or removal snapshot is refused.
        /// </summary>
        public static bool TryVerifyReceipt(PartyCheckpointConvergenceBinding binding,
            IList<PartyCheckpointMember> retainedMembers,
            IList<KeyValuePair<ulong, ulong>> canonicalRemovals,
            PartyCheckpointLoadReceipt receipt,
            out PartyCheckpointConvergenceRefusal refusal)
        {
            refusal = PartyCheckpointConvergenceRefusal.InvalidBinding;
            if (binding == null || receipt == null) return false;
            if (!PartyCheckpointClaim.TryCreate(binding.CampaignId, binding.HeadRevision,
                    binding.CopyHeadDigest(), binding.HostSteamId, binding.CopyRoster(),
                    out PartyCheckpointClaim claim))
                return false;

            refusal = PartyCheckpointConvergenceRefusal.ReceiptMismatch;
            if (receipt.LocalActor != binding.ActorSteamId ||
                receipt.CampaignId != binding.CampaignId ||
                receipt.HeadRevision != binding.HeadRevision ||
                receipt.HostSteamId != binding.HostSteamId ||
                !PartyCheckpointLoad.SameBytes(receipt.CopyHeadDigest(),
                    binding.CopyHeadDigest()) ||
                receipt.ActiveCount != binding.ActiveCount)
                return false;
            if (!receipt.VerifyAgainst(claim, retainedMembers,
                    out PartyCheckpointLoadRefusal loadRefusal))
            {
                refusal = loadRefusal == PartyCheckpointLoadRefusal.MemberMismatch
                    ? PartyCheckpointConvergenceRefusal.MissingRecord
                    : PartyCheckpointConvergenceRefusal.ReceiptMismatch;
                return false;
            }

            refusal = PartyCheckpointConvergenceRefusal.RemovalMismatch;
            if (canonicalRemovals == null) return false;
            if (canonicalRemovals.Count != receipt.RemovalCount) return false;
            for (int index = 0; index < canonicalRemovals.Count; index++)
            {
                if (canonicalRemovals[index].Key != receipt.GetRemovedSteamId(index) ||
                    canonicalRemovals[index].Value != receipt.GetRemovedRevision(index))
                    return false;
            }

            refusal = PartyCheckpointConvergenceRefusal.None;
            return true;
        }

        /// <summary>
        /// The same canonical derivation from an already decoded retained table and
        /// active roster. Every retained owner outside the active roster is recorded
        /// as removed at the exact accepted head; the result ascends by Steam ID and
        /// is bounded by the baseline removal ceiling.
        /// </summary>
        public static bool TryBuildCanonicalRemovals(
            IList<PartyCheckpointMember> retainedMembers,
            IList<ulong> activeRoster, ulong headRevision,
            out KeyValuePair<ulong, ulong>[] canonicalRemovals)
        {
            canonicalRemovals = null;
            if (retainedMembers == null || activeRoster == null || headRevision == 0UL ||
                !PartyCheckpointLoadPolicy.IsValidActiveCount(activeRoster.Count))
                return false;
            var active = new ulong[activeRoster.Count];
            for (int index = 0; index < active.Length; index++)
            {
                active[index] = activeRoster[index];
                if (active[index] == 0UL) return false;
                if (index > 0 && active[index] <= active[index - 1]) return false;
            }
            var retained = new List<PartyCheckpointMember>(retainedMembers.Count);
            for (int index = 0; index < retainedMembers.Count; index++)
            {
                if (retainedMembers[index] == null) return false;
                retained.Add(retainedMembers[index]);
            }
            retained.Sort(PartyCheckpointMember.Compare);
            for (int index = 1; index < retained.Count; index++)
                if (retained[index].SteamId == retained[index - 1].SteamId) return false;

            var removals = new List<KeyValuePair<ulong, ulong>>();
            for (int index = 0; index < retained.Count; index++)
            {
                if (Array.BinarySearch(active, retained[index].SteamId) >= 0) continue;
                if (removals.Count >= PartyCheckpointLoadPolicy.MaxBaselineRemovalRecords)
                    return false;
                removals.Add(new KeyValuePair<ulong, ulong>(retained[index].SteamId,
                    headRevision));
            }
            canonicalRemovals = removals.ToArray();
            return true;
        }

        /// <summary>
        /// The canonical claim for one binding, or null when the identities are not
        /// a valid claim. A caller that already has a receipt needs no claim.
        /// </summary>
        public static PartyCheckpointClaim TryGetClaim(
            PartyCheckpointConvergenceBinding binding)
        {
            if (binding == null) return null;
            return PartyCheckpointClaim.TryCreate(binding.CampaignId,
                binding.HeadRevision, binding.CopyHeadDigest(),
                binding.HostSteamId, binding.CopyRoster(),
                out PartyCheckpointClaim claim) ? claim : null;
        }
    }

    /// <summary>
    /// Bounded main-thread record of the last local party receipts and host-side
    /// expectations. It is the production handoff between the transfer/install
    /// path and the coordinator: the transfer path records what it proved, and the
    /// coordinator reads the exact binding back. It keeps at most sixteen entries,
    /// evicts the oldest, holds no clock, callback or native reference, and is not
    /// persisted. It is not authority: a recorded receipt still has to match the
    /// exact session/actor/head/target the caller asks about.
    /// </summary>
    internal static class PartyCheckpointConvergenceRegistry
    {
        private const int MaximumEntries = PartyConvergencePolicy.MaxTrackedHeadNotices;

        private sealed class Entry
        {
            internal PartyCheckpointConvergenceBinding Binding;
            internal PartyCheckpointLoadReceipt Receipt;
            internal bool HostExpectation;
            internal bool SelectionAccepted;
        }

        private static readonly object Gate = new object();
        private static readonly List<Entry> Entries = new List<Entry>();

        internal static bool TryRecordLocalReceipt(
            PartyCheckpointConvergenceBinding binding,
            PartyCheckpointLoadReceipt receipt)
        {
            if (binding == null || receipt == null ||
                binding.Target != PartyConvergenceTarget.Receiver ||
                receipt.LocalActor != binding.ActorSteamId) return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, false);
                if (existing != null)
                {
                    existing.Receipt = receipt;
                    return true;
                }
                return Add(new Entry
                {
                    Binding = binding,
                    Receipt = receipt,
                    HostExpectation = false
                });
            }
        }

        /// <summary>
        /// Remove only the exact local receipt just published by a restore
        /// invocation whose final passive identity check failed. A replacement
        /// receipt for this binding is preserved.
        /// </summary>
        internal static bool TryRemoveLocalReceipt(
            PartyCheckpointConvergenceBinding binding,
            PartyCheckpointLoadReceipt expectedReceipt)
        {
            if (binding == null || expectedReceipt == null) return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, false);
                if (existing == null ||
                    !ReferenceEquals(existing.Receipt, expectedReceipt))
                    return false;
                Entries.Remove(existing);
                return true;
            }
        }

        internal static bool TryRecordHostExpectation(
            PartyCheckpointConvergenceBinding binding,
            PartyCheckpointLoadReceipt receipt)
        {
            if (binding == null || receipt == null ||
                binding.Target != PartyConvergenceTarget.Receiver ||
                receipt.LocalActor != binding.ActorSteamId) return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, true);
                if (existing != null)
                {
                    existing.Receipt = receipt;
                    return true;
                }
                return Add(new Entry
                {
                    Binding = binding,
                    Receipt = receipt,
                    HostExpectation = true
                });
            }
        }

        internal static bool TryMarkHostSelectionAccepted(
            PartyCheckpointConvergenceBinding binding)
        {
            if (binding == null || binding.Target != PartyConvergenceTarget.Receiver)
                return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, true);
                if (existing == null) return false;
                existing.SelectionAccepted = true;
                return true;
            }
        }

        internal static bool TryGetLocalReceipt(
            PartyCheckpointConvergenceBinding binding,
            out PartyCheckpointLoadReceipt receipt)
        {
            receipt = null;
            if (binding == null) return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, false);
                if (existing == null) return false;
                receipt = existing.Receipt;
                return receipt != null;
            }
        }

        internal static bool TryGetLatestLocalReceipt(ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong actorSteamId,
            out PartyCheckpointConvergenceBinding binding,
            out PartyCheckpointLoadReceipt receipt)
        {
            binding = null;
            receipt = null;
            lock (Gate)
            {
                for (int index = Entries.Count - 1; index >= 0; index--)
                {
                    Entry entry = Entries[index];
                    if (entry.HostExpectation || entry.Binding == null ||
                        entry.Binding.LobbyId != lobbyId ||
                        entry.Binding.HostSteamId != hostSteamId ||
                        entry.Binding.SessionEpoch != sessionEpoch ||
                        entry.Binding.ActorSteamId != actorSteamId ||
                        entry.Receipt == null) continue;
                    binding = entry.Binding;
                    receipt = entry.Receipt;
                    return true;
                }
            }
            return false;
        }

        internal static bool TryGetHostExpectation(
            PartyCheckpointConvergenceBinding binding,
            out PartyCheckpointLoadReceipt receipt, out bool selectionAccepted)
        {
            receipt = null;
            selectionAccepted = false;
            if (binding == null) return false;
            lock (Gate)
            {
                Entry existing = FindExact(binding, true);
                if (existing == null) return false;
                receipt = existing.Receipt;
                selectionAccepted = existing.SelectionAccepted;
                return receipt != null;
            }
        }

        internal static void ResetForTests()
        {
            lock (Gate) Entries.Clear();
        }

        private static Entry FindExact(PartyCheckpointConvergenceBinding binding,
            bool hostExpectation)
        {
            for (int index = 0; index < Entries.Count; index++)
            {
                Entry entry = Entries[index];
                if (entry.HostExpectation == hostExpectation &&
                    entry.Binding != null && entry.Binding.Matches(binding))
                    return entry;
            }
            return null;
        }

        private static bool Add(Entry entry)
        {
            if (Entries.Count >= MaximumEntries) Entries.RemoveAt(0);
            Entries.Add(entry);
            return true;
        }
    }
}
