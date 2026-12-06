using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum DurableGrantFailure
    {
        None,
        InvalidContainer,
        InvalidIdentity,
        InvalidOrdinal,
        DuplicateEvent,
        DuplicateProducerOccurrence,
        NonCanonicalOrder,
        InvalidReward,
        RewardDigestMismatch,
        EventDigestMismatch,
        InvalidActor,
        MissingEvent,
        ConflictingReceipt,
        UnsupportedVersion,
        InvalidChecksum,
        TooManyEvents,
        TooManyBytes,
        MalformedPayload,
        NotReserved,
        AlreadyInFlight,
        InvalidLimit
    }

    /// <summary>
    /// Immutable campaign event describing a personal reward obligation. The
    /// canonical reward bytes are frozen under a versioned code-owned adapter;
    /// the current content catalogue is never used to reconstruct old meaning.
    /// </summary>
    public sealed class GrantEventRecord
    {
        public const int MaximumRewardBytes = 16 * 1024;
        public const int MaximumProducerFieldBytes = 128;
        public const int MaximumAdapterIdBytes = 64;
        private readonly byte[] rewardBytes;
        private readonly byte[] rewardDigest;
        private readonly byte[] eventDigest;

        private GrantEventRecord(Guid originCampaignId, Guid eventId, uint ordinal,
            string producerId, string producerKey, string occurrenceKey,
            string rewardAdapterId, uint rewardAdapterVersion, byte[] ownedRewardBytes,
            byte[] ownedRewardDigest, byte[] ownedEventDigest)
        {
            OriginCampaignId = originCampaignId;
            EventId = eventId;
            Ordinal = ordinal;
            ProducerId = producerId;
            ProducerKey = producerKey;
            OccurrenceKey = occurrenceKey;
            RewardAdapterId = rewardAdapterId;
            RewardAdapterVersion = rewardAdapterVersion;
            rewardBytes = ownedRewardBytes;
            rewardDigest = ownedRewardDigest;
            eventDigest = ownedEventDigest;
        }

        public Guid OriginCampaignId { get; }
        public Guid EventId { get; }
        public uint Ordinal { get; }
        public string ProducerId { get; }
        public string ProducerKey { get; }
        public string OccurrenceKey { get; }
        public string RewardAdapterId { get; }
        public uint RewardAdapterVersion { get; }
        public int RewardLength => rewardBytes.Length;
        public byte[] GetRewardBytes() => (byte[])rewardBytes.Clone();
        public byte[] GetRewardDigest() => (byte[])rewardDigest.Clone();
        /// <summary>Digest over the complete immutable event semantics and reward bytes.</summary>
        public byte[] GetEventDigest() => (byte[])eventDigest.Clone();

        public static bool TryCreate(Guid originCampaignId, Guid eventId, uint ordinal,
            string producerId, string producerKey, string occurrenceKey,
            string rewardAdapterId, uint rewardAdapterVersion, byte[] canonicalRewardBytes,
            out GrantEventRecord record, out DurableGrantFailure failure)
        {
            record = null;
            failure = DurableGrantFailure.InvalidIdentity;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty) return false;
            failure = DurableGrantFailure.InvalidOrdinal;
            if (ordinal == 0U) return false;
            failure = DurableGrantFailure.InvalidIdentity;
            if (!IsAsciiField(producerId, MaximumProducerFieldBytes) ||
                !IsAsciiField(producerKey, MaximumProducerFieldBytes) ||
                !IsAsciiField(occurrenceKey, MaximumProducerFieldBytes) ||
                !ActorOperationIntent.IsAdapterId(rewardAdapterId) ||
                rewardAdapterId.Length > MaximumAdapterIdBytes || rewardAdapterVersion == 0U) return false;
            failure = DurableGrantFailure.InvalidReward;
            if (canonicalRewardBytes == null || canonicalRewardBytes.Length > MaximumRewardBytes) return false;
            var payload = (byte[])canonicalRewardBytes.Clone();
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(payload);
            byte[] semanticDigest = ComputeEventDigest(originCampaignId, eventId, ordinal,
                producerId, producerKey, occurrenceKey, rewardAdapterId,
                rewardAdapterVersion, payload);
            record = new GrantEventRecord(originCampaignId, eventId, ordinal, producerId,
                producerKey, occurrenceKey, rewardAdapterId, rewardAdapterVersion,
                payload, digest, semanticDigest);
            failure = DurableGrantFailure.None;
            return true;
        }

        private static byte[] ComputeEventDigest(Guid originCampaignId, Guid eventId,
            uint ordinal, string producerId, string producerKey, string occurrenceKey,
            string rewardAdapterId, uint rewardAdapterVersion, byte[] reward)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                // Domain and schema version keep this semantic fingerprint
                // independent from the payload-only reward digest and file frame.
                writer.Write(new byte[] { (byte)'G', (byte)'K', (byte)'G', (byte)'E', 2 });
                DurableOperationEncoding.WriteGuid(writer, originCampaignId);
                DurableOperationEncoding.WriteGuid(writer, eventId);
                writer.Write(ordinal);
                DurableOperationEncoding.WriteAscii(writer, producerId);
                DurableOperationEncoding.WriteAscii(writer, producerKey);
                DurableOperationEncoding.WriteAscii(writer, occurrenceKey);
                DurableOperationEncoding.WriteAscii(writer, rewardAdapterId);
                writer.Write(rewardAdapterVersion);
                writer.Write((uint)reward.Length);
                writer.Write(reward);
                writer.Flush();
                return DurableOperationEncoding.Sha256(stream.ToArray());
            }
        }

        internal static bool IsAsciiField(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value) || value.Length > maximum) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < '\u0021' || c > '\u007e') return false;
            }
            return true;
        }

        public bool SameEventKey(GrantEventRecord other) =>
            other != null && OriginCampaignId == other.OriginCampaignId && EventId == other.EventId;

        public bool SameProducerOccurrence(GrantEventRecord other) =>
            other != null && OriginCampaignId == other.OriginCampaignId &&
            string.Equals(ProducerId, other.ProducerId, StringComparison.Ordinal) &&
            string.Equals(ProducerKey, other.ProducerKey, StringComparison.Ordinal) &&
            string.Equals(OccurrenceKey, other.OccurrenceKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// Append-only event history for the branch. Fork construction may copy
    /// terminal source events unchanged; new events must originate in this
    /// campaign namespace. Capacity exhaustion refuses new obligations.
    /// </summary>
    public sealed class GrantEventLedger
    {
        public const int MaximumEvents = 4096;
        public const int MaximumAggregateRewardBytes = 16 * 1024 * 1024;
        private readonly GrantEventRecord[] events;

        private GrantEventLedger(Guid campaignId, GrantEventRecord[] ownedEvents)
        {
            CampaignId = campaignId;
            events = ownedEvents;
        }

        public Guid CampaignId { get; }
        public int Count => events.Length;
        public uint LastOrdinal => events.Length == 0 ? 0U : events[events.Length - 1].Ordinal;
        public GrantEventRecord GetEvent(int index) => events[index];

        public static GrantEventLedger CreateEmpty(Guid campaignId)
        {
            if (campaignId == Guid.Empty) throw new ArgumentException("A campaign identity is required.", nameof(campaignId));
            return new GrantEventLedger(campaignId, new GrantEventRecord[0]);
        }

        public static bool TryCreate(Guid campaignId, IReadOnlyList<GrantEventRecord> sortedEvents,
            out GrantEventLedger ledger, out DurableGrantFailure failure)
        {
            ledger = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (campaignId == Guid.Empty || sortedEvents == null) return false;
            failure = DurableGrantFailure.TooManyEvents;
            if (sortedEvents.Count > MaximumEvents) return false;
            int aggregate = 0;
            var eventIds = new HashSet<string>(StringComparer.Ordinal);
            var occurrences = new HashSet<string>(StringComparer.Ordinal);
            var copy = new GrantEventRecord[sortedEvents.Count];
            uint previousOrdinal = 0U;
            for (int i = 0; i < copy.Length; i++)
            {
                GrantEventRecord current = sortedEvents[i];
                if (current == null || current.OriginCampaignId == Guid.Empty || current.EventId == Guid.Empty)
                {
                    failure = DurableGrantFailure.InvalidIdentity;
                    return false;
                }
                if (current.Ordinal <= previousOrdinal)
                {
                    failure = DurableGrantFailure.InvalidOrdinal;
                    return false;
                }
                previousOrdinal = current.Ordinal;
                string idKey = current.OriginCampaignId.ToString("N") + current.EventId.ToString("N");
                // Payload fields reject control characters, so NUL is an
                // unambiguous separator even when printable fields contain '|'.
                string producerKey = current.OriginCampaignId.ToString("N") + "\0" + current.ProducerId + "\0" +
                    current.ProducerKey + "\0" + current.OccurrenceKey;
                if (!eventIds.Add(idKey)) { failure = DurableGrantFailure.DuplicateEvent; return false; }
                if (!occurrences.Add(producerKey))
                {
                    failure = DurableGrantFailure.DuplicateProducerOccurrence;
                    return false;
                }
                if (current.RewardLength > MaximumAggregateRewardBytes - aggregate)
                {
                    failure = DurableGrantFailure.TooManyBytes;
                    return false;
                }
                aggregate += current.RewardLength;
                byte[] digest = current.GetRewardDigest();
                byte[] payloadDigest;
                using (SHA256 algorithm = SHA256.Create()) payloadDigest = algorithm.ComputeHash(current.GetRewardBytes());
                if (!DurableOperationEncoding.BytesEqual(digest, payloadDigest))
                {
                    failure = DurableGrantFailure.RewardDigestMismatch;
                    return false;
                }
                copy[i] = current;
            }
            ledger = new GrantEventLedger(campaignId, copy);
            failure = DurableGrantFailure.None;
            return true;
        }

        public bool TryAdd(GrantEventRecord record, out GrantEventLedger next,
            out DurableGrantFailure failure)
        {
            next = null;
            failure = DurableGrantFailure.InvalidIdentity;
            if (record == null || record.OriginCampaignId != CampaignId) return false;
            failure = DurableGrantFailure.InvalidOrdinal;
            if (LastOrdinal == uint.MaxValue || record.Ordinal != LastOrdinal + 1U) return false;
            failure = DurableGrantFailure.TooManyEvents;
            if (events.Length >= MaximumEvents) return false;
            if (record.RewardLength > MaximumAggregateRewardBytes - GetAggregateRewardBytes())
            {
                failure = DurableGrantFailure.TooManyBytes;
                return false;
            }
            for (int i = 0; i < events.Length; i++)
            {
                if (events[i].SameEventKey(record)) { failure = DurableGrantFailure.DuplicateEvent; return false; }
                if (events[i].SameProducerOccurrence(record))
                {
                    failure = DurableGrantFailure.DuplicateProducerOccurrence;
                    return false;
                }
            }
            var copy = new GrantEventRecord[events.Length + 1];
            Array.Copy(events, copy, events.Length);
            copy[copy.Length - 1] = record;
            next = new GrantEventLedger(CampaignId, copy);
            failure = DurableGrantFailure.None;
            return true;
        }

        public bool TryFind(Guid originCampaignId, Guid eventId, out GrantEventRecord record)
        {
            for (int i = 0; i < events.Length; i++)
            {
                if (events[i].OriginCampaignId == originCampaignId && events[i].EventId == eventId)
                {
                    record = events[i];
                    return true;
                }
            }
            record = null;
            return false;
        }

        private int GetAggregateRewardBytes()
        {
            int bytes = 0;
            for (int i = 0; i < events.Length; i++) bytes += events[i].RewardLength;
            return bytes;
        }
    }

    public sealed class GrantDeliveryReceipt
    {
        private readonly byte[] eventDigest;
        private GrantDeliveryReceipt(ulong actorSteamId, Guid originCampaignId, Guid eventId,
            byte[] ownedEventDigest, ulong resultingCharacterRevision)
        {
            ActorSteamId = actorSteamId;
            OriginCampaignId = originCampaignId;
            EventId = eventId;
            eventDigest = ownedEventDigest;
            ResultingCharacterRevision = resultingCharacterRevision;
        }

        public ulong ActorSteamId { get; }
        public Guid OriginCampaignId { get; }
        public Guid EventId { get; }
        public ulong ResultingCharacterRevision { get; }
        public byte[] GetEventDigest() => (byte[])eventDigest.Clone();

        public static bool TryCreate(ulong actorSteamId, Guid originCampaignId, Guid eventId,
            byte[] eventDigest, ulong resultingCharacterRevision, out GrantDeliveryReceipt receipt,
            out DurableGrantFailure failure)
        {
            receipt = null;
            failure = DurableGrantFailure.InvalidActor;
            if (actorSteamId == 0UL) return false;
            failure = DurableGrantFailure.InvalidIdentity;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty) return false;
            failure = DurableGrantFailure.InvalidReward;
            if (eventDigest == null || eventDigest.Length != 32 || resultingCharacterRevision == 0UL) return false;
            receipt = new GrantDeliveryReceipt(actorSteamId, originCampaignId, eventId,
                (byte[])eventDigest.Clone(), resultingCharacterRevision);
            failure = DurableGrantFailure.None;
            return true;
        }
    }

    public sealed class CharacterGrantDeliveryReceipts
    {
        public const int MaximumReceipts = 4096;
        private readonly GrantDeliveryReceipt[] receipts;
        private CharacterGrantDeliveryReceipts(ulong actorSteamId, GrantDeliveryReceipt[] owned)
        {
            ActorSteamId = actorSteamId;
            receipts = owned;
        }

        public ulong ActorSteamId { get; }
        public int Count => receipts.Length;
        public GrantDeliveryReceipt GetReceipt(int index) => receipts[index];

        /// <summary>
        /// True when this character already holds a receipt for the exact campaign
        /// event. Receipt identity is the origin campaign plus the event id; the
        /// digest and resulting revision are evidence, not the key.
        /// </summary>
        public bool Contains(Guid originCampaignId, Guid eventId)
        {
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty) return false;
            for (int i = 0; i < receipts.Length; i++)
                if (receipts[i].OriginCampaignId == originCampaignId &&
                    receipts[i].EventId == eventId) return true;
            return false;
        }

        /// <summary>Canonical receipt order: origin campaign, then event id.</summary>
        internal static int CompareReceipt(GrantDeliveryReceipt left,
            GrantDeliveryReceipt right)
        {
            int order = string.CompareOrdinal(left.OriginCampaignId.ToString("N"),
                right.OriginCampaignId.ToString("N"));
            return order != 0 ? order : string.CompareOrdinal(left.EventId.ToString("N"),
                right.EventId.ToString("N"));
        }

        public static bool TryCreate(ulong actorSteamId, IReadOnlyList<GrantDeliveryReceipt> sortedReceipts,
            GrantEventLedger ledger, out CharacterGrantDeliveryReceipts result,
            out DurableGrantFailure failure)
        {
            result = null;
            failure = DurableGrantFailure.InvalidActor;
            if (actorSteamId == 0UL) return false;
            failure = DurableGrantFailure.InvalidContainer;
            if (sortedReceipts == null || ledger == null) return false;
            failure = DurableGrantFailure.TooManyEvents;
            if (sortedReceipts.Count > MaximumReceipts) return false;
            var copy = new GrantDeliveryReceipt[sortedReceipts.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                GrantDeliveryReceipt current = sortedReceipts[i];
                if (current == null || current.ActorSteamId != actorSteamId)
                {
                    failure = DurableGrantFailure.InvalidActor;
                    return false;
                }
                if (i > 0)
                {
                    int order = CompareReceipt(sortedReceipts[i - 1], current);
                    if (order == 0) { failure = DurableGrantFailure.ConflictingReceipt; return false; }
                    if (order > 0) { failure = DurableGrantFailure.NonCanonicalOrder; return false; }
                }
                if (!ledger.TryFind(current.OriginCampaignId, current.EventId, out GrantEventRecord grant))
                {
                    failure = DurableGrantFailure.MissingEvent;
                    return false;
                }
                if (!DurableOperationEncoding.BytesEqual(current.GetEventDigest(), grant.GetEventDigest()))
                {
                    failure = DurableGrantFailure.EventDigestMismatch;
                    return false;
                }
                copy[i] = current;
            }
            result = new CharacterGrantDeliveryReceipts(actorSteamId, copy);
            failure = DurableGrantFailure.None;
            return true;
        }

        public bool TryAdd(Guid originCampaignId, Guid eventId, ulong resultingCharacterRevision,
            GrantEventLedger ledger, out CharacterGrantDeliveryReceipts next,
            out DurableGrantFailure failure)
        {
            next = null;
            failure = DurableGrantFailure.MissingEvent;
            if (ledger == null || !ledger.TryFind(originCampaignId, eventId, out GrantEventRecord grant)) return false;
            failure = DurableGrantFailure.TooManyEvents;
            if (receipts.Length >= MaximumReceipts) return false;
            if (!GrantDeliveryReceipt.TryCreate(ActorSteamId, originCampaignId, eventId,
                    grant.GetEventDigest(), resultingCharacterRevision,
                    out GrantDeliveryReceipt newReceipt, out failure)) return false;
            var copy = new GrantDeliveryReceipt[receipts.Length + 1];
            int insert = 0;
            while (insert < receipts.Length &&
                CompareReceipt(receipts[insert], newReceipt) < 0) insert++;
            if (insert < receipts.Length &&
                CompareReceipt(receipts[insert], newReceipt) == 0)
            {
                failure = DurableGrantFailure.ConflictingReceipt;
                return false;
            }
            Array.Copy(receipts, 0, copy, 0, insert);
            copy[insert] = newReceipt;
            Array.Copy(receipts, insert, copy, insert + 1, receipts.Length - insert);
            return TryCreate(ActorSteamId, copy, ledger, out next, out failure);
        }
    }
}
