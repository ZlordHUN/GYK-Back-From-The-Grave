using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Adapts one exact StoryCatalog personal item grant into the immutable,
    /// content-agnostic campaign grant event the ledger records.
    /// <para>
    /// The event identity is derived only from the campaign, quest and receipt
    /// identifier, so the same semantic grant produces the same event id across
    /// retries, reconnects and application epochs. The item and count travel as
    /// canonical reward bytes behind an explicit adapter id/version; a future
    /// adapter can change the reward shape without changing the identity rule.
    /// </para>
    /// <para>
    /// This is a pure producer adapter. It appends nothing and publishes nothing:
    /// the campaign ledger, checkpoint revision and per-character delivery
    /// receipts still own custody and exactly-once delivery.
    /// </para>
    /// </summary>
    internal static class StoryPersonalGrantEvent
    {
        internal const string ProducerId = "story_catalog";
        internal const string RewardAdapterId = "grant_story_item";
        internal const uint RewardAdapterVersion = 1U;
        internal const int MaximumFieldBytes = 128;
        internal const int MinimumCount = 1;
        internal const int MaximumCount = 999;
        internal const int RewardHeaderBytes = sizeof(ushort) + sizeof(int);

        /// <summary>
        /// Build one grant event for a story personal item grant. <c>producerKey</c>
        /// is the exact quest, task-milestone or cutscene identifier that declared
        /// the grant; <c>occurrenceKey</c> is its catalogue receipt identifier. The
        /// two form the producer's semantic occurrence namespace, so callers must
        /// keep one identifier space per kind rather than reusing a quest id for an
        /// unrelated milestone. The ordinal is supplied here only so a decoding or
        /// migration caller can rebuild an exact event; new production obligations
        /// should use <see cref="TryAppend"/>, which takes the ledger's next free
        /// ordinal instead of trusting a caller to choose one.
        /// </summary>
        internal static bool TryCreate(Guid campaignId, string producerKey,
            string receiptId, string itemId, int count, uint ordinal,
            out GrantEventRecord record, out DurableGrantFailure failure)
        {
            record = null;
            failure = DurableGrantFailure.InvalidIdentity;
            if (campaignId == Guid.Empty ||
                !GrantEventRecord.IsAsciiField(producerKey, MaximumFieldBytes) ||
                !GrantEventRecord.IsAsciiField(receiptId, MaximumFieldBytes) ||
                !GrantEventRecord.IsAsciiField(itemId, MaximumFieldBytes))
                return false;
            failure = DurableGrantFailure.InvalidReward;
            if (count < MinimumCount || count > MaximumCount) return false;

            byte[] reward;
            try
            {
                reward = EncodeReward(itemId, count);
            }
            catch (Exception)
            {
                reward = null;
            }
            if (reward == null)
            {
                failure = DurableGrantFailure.InvalidReward;
                return false;
            }

            // The id is stable across processes: SHA-256 over the semantic key
            // with explicit separators, reduced to a deterministic GUID-shaped
            // identifier with version and variant layout bits.
            byte[] identity;
            using (SHA256 sha = SHA256.Create())
                identity = sha.ComputeHash(Encoding.UTF8.GetBytes(
                    "graveyard-keeper-coop/story-personal-grant/v1\0" +
                    campaignId.ToString("N") + "\0" + producerKey + "\0" + receiptId));
            var eventIdBytes = new byte[16];
            Buffer.BlockCopy(identity, 0, eventIdBytes, 0, eventIdBytes.Length);
            // Guid(byte[]) stores the high byte of Data3 at index 7. Put the
            // version-5-shaped nibble there so Guid.ToByteArray and its text
            // form both describe the same version bits.
            eventIdBytes[7] = (byte)((eventIdBytes[7] & 0x0f) | 0x50);
            eventIdBytes[8] = (byte)((eventIdBytes[8] & 0x3f) | 0x80);
            Guid eventId = new Guid(eventIdBytes);

            return GrantEventRecord.TryCreate(campaignId, eventId, ordinal,
                ProducerId, producerKey, receiptId, RewardAdapterId,
                RewardAdapterVersion, reward, out record, out failure);
        }

        /// <summary>
        /// Appends one story personal grant to the branch's immutable ledger and
        /// returns the next ledger revision. The next free ordinal is chosen from
        /// this immutable ledger snapshot, not by the caller. This method does not
        /// serialize concurrent writers: callers must publish by exact-head
        /// compare so at most one candidate based on the same ledger can commit.
        /// A repeated semantic occurrence is refused by the ledger itself.
        /// Nothing is published or delivered: the caller still owns persistence,
        /// checkpoint publication and the per-character receipt.
        /// </summary>
        internal static bool TryAppend(GrantEventLedger ledger, Guid campaignId,
            string producerKey, string receiptId, string itemId, int count,
            out GrantEventLedger next, out GrantEventRecord record,
            out DurableGrantFailure failure)
        {
            next = null;
            record = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (ledger == null)
                return false;
            failure = DurableGrantFailure.InvalidIdentity;
            if (campaignId == Guid.Empty || ledger.CampaignId != campaignId)
                return false;
            failure = DurableGrantFailure.InvalidOrdinal;
            if (ledger.LastOrdinal == uint.MaxValue)
                return false;

            uint ordinal = ledger.LastOrdinal + 1U;
            if (!TryCreate(campaignId, producerKey, receiptId, itemId, count, ordinal,
                    out GrantEventRecord created, out failure))
                return false;

            // TryAdd re-checks the exact ordinal, duplicate event identity,
            // duplicate producer occurrence, capacity and aggregate reward
            // bytes, so a ledger that skipped this helper still cannot duplicate
            // an obligation.
            if (!ledger.TryAdd(created, out GrantEventLedger appended, out failure))
                return false;

            next = appended;
            record = created;
            failure = DurableGrantFailure.None;
            return true;
        }

        /// <summary>
        /// Decodes canonical reward bytes written by <see cref="EncodeReward"/>
        /// under this adapter. Refuses a different adapter identity, a wrong
        /// version, a non-canonical length or count, trailing bytes and any
        /// non-printable identifier character. Decoding never consults the live
        /// story catalogue, so an old obligation keeps its recorded meaning.
        /// </summary>
        internal static bool TryDecodeReward(GrantEventRecord record, out string itemId,
            out int count, out DurableGrantFailure failure)
        {
            itemId = null;
            count = 0;
            failure = DurableGrantFailure.InvalidContainer;
            if (record == null) return false;
            failure = DurableGrantFailure.UnsupportedVersion;
            if (!string.Equals(record.RewardAdapterId, RewardAdapterId,
                    StringComparison.Ordinal) ||
                record.RewardAdapterVersion != RewardAdapterVersion)
                return false;
            return TryDecodeReward(record.GetRewardBytes(), out itemId, out count,
                out failure);
        }

        internal static bool TryDecodeReward(byte[] reward, out string itemId,
            out int count, out DurableGrantFailure failure)
        {
            itemId = null;
            count = 0;
            failure = DurableGrantFailure.InvalidReward;
            if (reward == null || reward.Length < RewardHeaderBytes) return false;

            int itemLength = reward[0] | (reward[1] << 8);
            if (itemLength <= 0 || itemLength > MaximumFieldBytes) return false;
            if (reward.Length != RewardHeaderBytes + itemLength) return false;

            var characters = new char[itemLength];
            for (int i = 0; i < itemLength; i++)
            {
                char c = (char)reward[sizeof(ushort) + i];
                if (c < '\u0021' || c > '\u007e') return false;
                characters[i] = c;
            }

            int offset = sizeof(ushort) + itemLength;
            int decoded = reward[offset] | (reward[offset + 1] << 8) |
                (reward[offset + 2] << 16) | (reward[offset + 3] << 24);
            if (decoded < MinimumCount || decoded > MaximumCount) return false;

            itemId = new string(characters);
            count = decoded;
            failure = DurableGrantFailure.None;
            return true;
        }

        /// <summary>
        /// Canonical reward bytes: a little-endian UTF-8 length, the exact item
        /// identifier and a little-endian signed count. No locale-dependent text
        /// or ordering participates.
        /// </summary>
        internal static byte[] EncodeReward(string itemId, int count)
        {
            if (!GrantEventRecord.IsAsciiField(itemId, MaximumFieldBytes) ||
                count < MinimumCount || count > MaximumCount)
                return null;
            byte[] item = Encoding.UTF8.GetBytes(itemId);
            if (item.Length > MaximumFieldBytes) return null;
            var reward = new byte[RewardHeaderBytes + item.Length];
            reward[0] = (byte)(item.Length & 0xff);
            reward[1] = (byte)((item.Length >> 8) & 0xff);
            Buffer.BlockCopy(item, 0, reward, sizeof(ushort), item.Length);
            int offset = sizeof(ushort) + item.Length;
            reward[offset] = (byte)(count & 0xff);
            reward[offset + 1] = (byte)((count >> 8) & 0xff);
            reward[offset + 2] = (byte)((count >> 16) & 0xff);
            reward[offset + 3] = (byte)((count >> 24) & 0xff);
            return reward;
        }
    }
}
