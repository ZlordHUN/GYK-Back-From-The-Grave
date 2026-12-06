using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Version-2 frozen grant-event and character-delivery formats. The existing
    /// GrantRecordCodec remains the strict v1 decoder; v1 identities lack reward
    /// bytes and are not upgraded by consulting a current catalogue.
    /// </summary>
    public static class DurableGrantRecordCodec
    {
        public const byte Version = 2;
        public const int ChecksumBytes = 32;
        public const int MaximumEventLedgerBytes = GrantEventLedger.MaximumAggregateRewardBytes +
            GrantEventLedger.MaximumEvents * 640 + 64;
        public const int MaximumDeliveryReceiptBytes = CharacterGrantDeliveryReceipts.MaximumReceipts * 96 + 64;
        private static readonly byte[] LedgerMagic = { (byte)'G', (byte)'K', (byte)'G', (byte)'E' };
        private static readonly byte[] ReceiptsMagic = { (byte)'G', (byte)'K', (byte)'D', (byte)'R' };

        public static bool TryEncodeLedger(GrantEventLedger ledger, out byte[] bytes,
            out DurableGrantFailure failure)
        {
            bytes = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (ledger == null || ledger.CampaignId == Guid.Empty) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(LedgerMagic);
                    writer.Write(Version);
                    DurableOperationEncoding.WriteGuid(writer, ledger.CampaignId);
                    writer.Write((ushort)ledger.Count);
                    for (int i = 0; i < ledger.Count; i++) WriteEvent(writer, ledger.GetEvent(i));
                    writer.Flush();
                    AppendChecksum(writer, stream);
                    if (stream.Length > MaximumEventLedgerBytes)
                    {
                        failure = DurableGrantFailure.TooManyBytes;
                        return false;
                    }
                    bytes = stream.ToArray();
                }
                failure = DurableGrantFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = DurableGrantFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeLedger(byte[] bytes, out GrantEventLedger ledger,
            out DurableGrantFailure failure)
        {
            ledger = null;
            if (!TryOpen(bytes, LedgerMagic, MaximumEventLedgerBytes,
                    out BinaryReader reader, out MemoryStream stream, out failure)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid campaignId = DurableOperationEncoding.ReadGuid(reader);
                    int count = reader.ReadUInt16();
                    if (count > GrantEventLedger.MaximumEvents)
                    {
                        failure = DurableGrantFailure.TooManyEvents;
                        return false;
                    }
                    var events = new GrantEventRecord[count];
                    for (int i = 0; i < count; i++)
                    {
                        if (!TryReadEvent(reader, out events[i], out failure)) return false;
                    }
                    if (stream.Position != stream.Length - ChecksumBytes)
                    {
                        failure = DurableGrantFailure.MalformedPayload;
                        return false;
                    }
                    if (!ChecksumMatches(bytes))
                    {
                        failure = DurableGrantFailure.InvalidChecksum;
                        return false;
                    }
                    return GrantEventLedger.TryCreate(campaignId, events, out ledger, out failure);
                }
                catch (Exception)
                {
                    ledger = null;
                    failure = DurableGrantFailure.MalformedPayload;
                    return false;
                }
            }
        }

        public static bool TryEncodeDeliveryReceipts(CharacterGrantDeliveryReceipts receipts,
            GrantEventLedger ledger, out byte[] bytes, out DurableGrantFailure failure)
        {
            bytes = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (receipts == null || ledger == null) return false;
            if (!ValidateReceiptsAgainstLedger(receipts, ledger, out failure)) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ReceiptsMagic);
                    writer.Write(Version);
                    writer.Write(receipts.ActorSteamId);
                    writer.Write((ushort)receipts.Count);
                    for (int i = 0; i < receipts.Count; i++)
                    {
                        GrantDeliveryReceipt receipt = receipts.GetReceipt(i);
                        DurableOperationEncoding.WriteGuid(writer, receipt.OriginCampaignId);
                        DurableOperationEncoding.WriteGuid(writer, receipt.EventId);
                        writer.Write(receipt.GetEventDigest());
                        writer.Write(receipt.ResultingCharacterRevision);
                    }
                    writer.Flush();
                    AppendChecksum(writer, stream);
                    if (stream.Length > MaximumDeliveryReceiptBytes)
                    {
                        failure = DurableGrantFailure.TooManyBytes;
                        return false;
                    }
                    bytes = stream.ToArray();
                }
                failure = DurableGrantFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = DurableGrantFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeDeliveryReceipts(byte[] bytes, ulong expectedActorSteamId,
            GrantEventLedger ledger, out CharacterGrantDeliveryReceipts receipts,
            out DurableGrantFailure failure)
        {
            receipts = null;
            if (expectedActorSteamId == 0UL || ledger == null)
            {
                failure = DurableGrantFailure.InvalidActor;
                return false;
            }
            if (!TryOpen(bytes, ReceiptsMagic, MaximumDeliveryReceiptBytes,
                    out BinaryReader reader, out MemoryStream stream, out failure)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    ulong actor = reader.ReadUInt64();
                    if (actor == 0UL || actor != expectedActorSteamId)
                    {
                        failure = DurableGrantFailure.InvalidActor;
                        return false;
                    }
                    int count = reader.ReadUInt16();
                    if (count > CharacterGrantDeliveryReceipts.MaximumReceipts)
                    {
                        failure = DurableGrantFailure.TooManyEvents;
                        return false;
                    }
                    var values = new GrantDeliveryReceipt[count];
                    for (int i = 0; i < count; i++)
                    {
                        Guid origin = DurableOperationEncoding.ReadGuid(reader);
                        Guid eventId = DurableOperationEncoding.ReadGuid(reader);
                        byte[] digest = reader.ReadBytes(ChecksumBytes);
                        ulong revision = reader.ReadUInt64();
                        if (digest.Length != ChecksumBytes ||
                            !GrantDeliveryReceipt.TryCreate(actor, origin, eventId, digest, revision,
                                out values[i], out failure)) return false;
                    }
                    if (stream.Position != stream.Length - ChecksumBytes)
                    {
                        failure = DurableGrantFailure.MalformedPayload;
                        return false;
                    }
                    if (!ChecksumMatches(bytes))
                    {
                        failure = DurableGrantFailure.InvalidChecksum;
                        return false;
                    }
                    return CharacterGrantDeliveryReceipts.TryCreate(actor, values, ledger,
                        out receipts, out failure);
                }
                catch (Exception)
                {
                    receipts = null;
                    failure = DurableGrantFailure.MalformedPayload;
                    return false;
                }
            }
        }

        private static void WriteEvent(BinaryWriter writer, GrantEventRecord record)
        {
            DurableOperationEncoding.WriteGuid(writer, record.OriginCampaignId);
            DurableOperationEncoding.WriteGuid(writer, record.EventId);
            writer.Write(record.Ordinal);
            DurableOperationEncoding.WriteAscii(writer, record.ProducerId);
            DurableOperationEncoding.WriteAscii(writer, record.ProducerKey);
            DurableOperationEncoding.WriteAscii(writer, record.OccurrenceKey);
            DurableOperationEncoding.WriteAscii(writer, record.RewardAdapterId);
            writer.Write(record.RewardAdapterVersion);
            byte[] reward = record.GetRewardBytes();
            writer.Write((uint)reward.Length);
            writer.Write(reward);
            writer.Write(record.GetRewardDigest());
            writer.Write(record.GetEventDigest());
        }

        private static bool TryReadEvent(BinaryReader reader, out GrantEventRecord record,
            out DurableGrantFailure failure)
        {
            record = null;
            failure = DurableGrantFailure.MalformedPayload;
            try
            {
                Guid origin = DurableOperationEncoding.ReadGuid(reader);
                Guid eventId = DurableOperationEncoding.ReadGuid(reader);
                uint ordinal = reader.ReadUInt32();
                string producer = DurableOperationEncoding.ReadAscii(reader, GrantEventRecord.MaximumProducerFieldBytes);
                string producerKey = DurableOperationEncoding.ReadAscii(reader, GrantEventRecord.MaximumProducerFieldBytes);
                string occurrence = DurableOperationEncoding.ReadAscii(reader, GrantEventRecord.MaximumProducerFieldBytes);
                string adapter = DurableOperationEncoding.ReadAscii(reader, GrantEventRecord.MaximumAdapterIdBytes);
                uint adapterVersion = reader.ReadUInt32();
                uint rewardLength = reader.ReadUInt32();
                if (rewardLength > GrantEventRecord.MaximumRewardBytes)
                {
                    failure = DurableGrantFailure.TooManyBytes;
                    return false;
                }
                byte[] reward = reader.ReadBytes((int)rewardLength);
                if (reward.Length != rewardLength)
                {
                    failure = DurableGrantFailure.MalformedPayload;
                    return false;
                }
                byte[] digest = reader.ReadBytes(ChecksumBytes);
                if (digest.Length != ChecksumBytes)
                {
                    failure = DurableGrantFailure.MalformedPayload;
                    return false;
                }
                byte[] eventDigest = reader.ReadBytes(ChecksumBytes);
                if (eventDigest.Length != ChecksumBytes)
                {
                    failure = DurableGrantFailure.MalformedPayload;
                    return false;
                }
                if (!GrantEventRecord.TryCreate(origin, eventId, ordinal, producer,
                        producerKey, occurrence, adapter, adapterVersion, reward,
                        out record, out failure)) return false;
                if (!DurableOperationEncoding.BytesEqual(digest, record.GetRewardDigest()))
                {
                    record = null;
                    failure = DurableGrantFailure.RewardDigestMismatch;
                    return false;
                }
                if (!DurableOperationEncoding.BytesEqual(eventDigest, record.GetEventDigest()))
                {
                    record = null;
                    failure = DurableGrantFailure.EventDigestMismatch;
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                failure = DurableGrantFailure.MalformedPayload;
                return false;
            }
        }

        private static bool ValidateReceiptsAgainstLedger(CharacterGrantDeliveryReceipts receipts,
            GrantEventLedger ledger, out DurableGrantFailure failure)
        {
            var copy = new GrantDeliveryReceipt[receipts.Count];
            for (int i = 0; i < copy.Length; i++) copy[i] = receipts.GetReceipt(i);
            return CharacterGrantDeliveryReceipts.TryCreate(receipts.ActorSteamId, copy,
                ledger, out _, out failure);
        }

        private static bool TryOpen(byte[] bytes, byte[] magic, int maximumBytes,
            out BinaryReader reader, out MemoryStream stream, out DurableGrantFailure failure)
        {
            reader = null;
            stream = null;
            failure = DurableGrantFailure.MalformedPayload;
            if (bytes == null || bytes.Length < 4 + 1 + ChecksumBytes || bytes.Length > maximumBytes)
            {
                failure = bytes != null && bytes.Length > maximumBytes
                    ? DurableGrantFailure.TooManyBytes : DurableGrantFailure.MalformedPayload;
                return false;
            }
            try
            {
                stream = new MemoryStream(bytes, false);
                reader = new BinaryReader(stream, Encoding.UTF8, true);
                byte[] actualMagic = reader.ReadBytes(4);
                for (int i = 0; i < magic.Length; i++)
                    if (actualMagic[i] != magic[i]) return FailOpen(ref reader, ref stream, DurableGrantFailure.MalformedPayload, out failure);
                if (reader.ReadByte() != Version)
                    return FailOpen(ref reader, ref stream, DurableGrantFailure.UnsupportedVersion, out failure);
                if (!ChecksumMatches(bytes))
                    return FailOpen(ref reader, ref stream, DurableGrantFailure.InvalidChecksum, out failure);
                failure = DurableGrantFailure.None;
                return true;
            }
            catch (Exception)
            {
                return FailOpen(ref reader, ref stream, DurableGrantFailure.MalformedPayload, out failure);
            }
        }

        private static void AppendChecksum(BinaryWriter writer, MemoryStream stream)
        {
            byte[] checksum = DurableOperationEncoding.Sha256(stream.ToArray());
            writer.Write(checksum);
            writer.Flush();
        }

        private static bool ChecksumMatches(byte[] bytes)
        {
            if (bytes == null || bytes.Length < ChecksumBytes) return false;
            int bodyLength = bytes.Length - ChecksumBytes;
            var body = new byte[bodyLength];
            Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            var actual = new byte[ChecksumBytes];
            Buffer.BlockCopy(bytes, bodyLength, actual, 0, ChecksumBytes);
            return DurableOperationEncoding.BytesEqual(DurableOperationEncoding.Sha256(body), actual);
        }

        private static bool FailOpen(ref BinaryReader reader, ref MemoryStream stream,
            DurableGrantFailure reason, out DurableGrantFailure failure)
        {
            if (reader != null) reader.Dispose();
            if (stream != null) stream.Dispose();
            reader = null;
            stream = null;
            failure = reason;
            return false;
        }
    }
}
