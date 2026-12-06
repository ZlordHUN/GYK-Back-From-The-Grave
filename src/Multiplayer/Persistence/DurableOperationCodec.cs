using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical, bounded codecs for operation journals and terminal receipts.
    /// Version 1 is the original format and can express only the Character
    /// scope. Version 2 adds a scope byte to every journal entry and every
    /// receipt, and a Campaign receipt carries no character revision pair
    /// (decision D2 of the host command path). A record that does not need a
    /// scope is never written as version 2: a journal or a receipt set is
    /// version 2 exactly when at least one of its records has a scope other
    /// than Character, so every empty or Character-only set encodes to the
    /// same bytes as before and no value has two encodings. Both versions
    /// decode; any other version byte is refused.
    /// </summary>
    public static class DurableOperationCodec
    {
        public const byte Version = 1;
        public const byte ScopedVersion = 2;
        public const int DigestBytes = 32;
        public const int MaximumJournalBytes = ActorOperationJournal.MaximumAggregatePayloadBytes +
            ActorOperationJournal.MaximumIntents * 512 + 64;
        public const int MaximumTerminalReceiptBytes =
            ActorOperationTerminalReceiptSet.MaximumReceipts * 192 + 64;
        private static readonly byte[] JournalMagic = { (byte)'G', (byte)'K', (byte)'O', (byte)'J' };
        private static readonly byte[] ReceiptMagic = { (byte)'G', (byte)'K', (byte)'O', (byte)'R' };

        public static bool TryEncodeJournal(ActorOperationJournal journal, out byte[] bytes,
            out DurableOperationFailure failure)
        {
            bytes = null;
            failure = DurableOperationFailure.MalformedPayload;
            if (journal == null) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    bool scoped = false;
                    for (int i = 0; i < journal.Count; i++)
                        scoped |= journal.GetIntent(i).Scope != DurableOperationScope.Character;
                    writer.Write(JournalMagic);
                    writer.Write(scoped ? ScopedVersion : Version);
                    writer.Write((ushort)journal.Count);
                    for (int i = 0; i < journal.Count; i++)
                    {
                        ActorOperationIntent intent = journal.GetIntent(i);
                        if (scoped) writer.Write((byte)intent.Scope);
                        byte[] fields = DurableOperationEncoding.EncodeIntentFields(intent.Key,
                            intent.Parent, intent.BaseHead, intent.ExpectedCharacterRevision,
                            intent.AdapterId, intent.AdapterVersion, intent.GetCanonicalPayload(),
                            CopyActors(intent));
                        writer.Write((uint)fields.Length);
                        writer.Write(fields);
                        writer.Write(intent.GetPayloadDigest());
                        writer.Write(intent.GetFingerprint());
                        ActorOperationProgress progress;
                        if (!journal.TryGetProgress(intent.Key, out progress)) return false;
                        writer.Write((byte)progress.State);
                        writer.Write(progress.Sequence);
                    }
                    writer.Flush();
                    byte[] body = stream.ToArray();
                    byte[] checksum = DurableOperationEncoding.Sha256(body);
                    writer.Write(checksum);
                    writer.Flush();
                    if (stream.Length > MaximumJournalBytes)
                    {
                        failure = DurableOperationFailure.TooManyBytes;
                        return false;
                    }
                    bytes = stream.ToArray();
                }
                failure = DurableOperationFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = DurableOperationFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeJournal(byte[] bytes, out ActorOperationJournal journal,
            out DurableOperationFailure failure)
        {
            journal = null;
            failure = DurableOperationFailure.MalformedPayload;
            if (!TryOpen(bytes, JournalMagic, MaximumJournalBytes, out BinaryReader reader,
                    out MemoryStream stream, out byte version, out int count, out failure)) return false;
            if (count > ActorOperationJournal.MaximumIntents)
            {
                reader.Dispose();
                stream.Dispose();
                failure = DurableOperationFailure.TooManyRecords;
                return false;
            }
            using (reader)
            using (stream)
            {
                try
                {
                    var intents = new ActorOperationIntent[count];
                    var progress = new ActorOperationProgress[count];
                    int aggregatePayload = 0;
                    bool anyScoped = false;
                    for (int i = 0; i < count; i++)
                    {
                        DurableOperationScope scope = DurableOperationScope.Character;
                        if (version == ScopedVersion)
                        {
                            scope = (DurableOperationScope)reader.ReadByte();
                            anyScoped |= scope != DurableOperationScope.Character;
                        }
                        uint fieldsLength = reader.ReadUInt32();
                        if (fieldsLength > ActorOperationIntent.MaximumPayloadBytes + 512U ||
                            fieldsLength > stream.Length - stream.Position - DigestBytes * 2 - 5)
                        {
                            failure = DurableOperationFailure.TooManyBytes;
                            return false;
                        }
                        byte[] fields = reader.ReadBytes((int)fieldsLength);
                        ActorOperationIntent intent = null;
                        DurableOperationFailure intentFailure = DurableOperationFailure.MalformedPayload;
                        if (fields.Length != fieldsLength ||
                            !TryDecodeIntentFields(fields, scope, out intent, out intentFailure))
                        {
                            failure = intentFailure;
                            return false;
                        }
                        byte[] digest = reader.ReadBytes(DigestBytes);
                        byte[] fingerprint = reader.ReadBytes(DigestBytes);
                        if (digest.Length != DigestBytes || fingerprint.Length != DigestBytes)
                        {
                            failure = DurableOperationFailure.MalformedPayload;
                            return false;
                        }
                        if (!DurableOperationEncoding.BytesEqual(digest, intent.GetPayloadDigest()))
                        {
                            failure = DurableOperationFailure.InvalidChecksum;
                            return false;
                        }
                        if (!DurableOperationEncoding.BytesEqual(fingerprint, intent.GetFingerprint()))
                        {
                            failure = DurableOperationFailure.FingerprintMismatch;
                            return false;
                        }
                        var state = (ActorOperationProgressState)reader.ReadByte();
                        uint sequence = reader.ReadUInt32();
                        intents[i] = intent;
                        progress[i] = new ActorOperationProgress(state, sequence);
                        if (intent.PayloadLength > ActorOperationJournal.MaximumAggregatePayloadBytes - aggregatePayload)
                        {
                            failure = DurableOperationFailure.TooManyBytes;
                            return false;
                        }
                        aggregatePayload += intent.PayloadLength;
                    }
                    // A scoped journal that names no scope but Character is the
                    // same journal as its version-1 bytes; refusing it keeps one
                    // encoding for every value.
                    if (stream.Position != stream.Length - DigestBytes ||
                        (version == ScopedVersion && !anyScoped))
                    {
                        failure = DurableOperationFailure.MalformedPayload;
                        return false;
                    }
                    if (!ChecksumMatches(bytes))
                    {
                        failure = DurableOperationFailure.InvalidChecksum;
                        return false;
                    }
                    return ActorOperationJournal.TryCreate(intents, progress, out journal, out failure);
                }
                catch (Exception)
                {
                    journal = null;
                    failure = DurableOperationFailure.MalformedPayload;
                    return false;
                }
            }
        }

        public static bool TryEncodeTerminalReceipts(ActorOperationTerminalReceiptSet receipts,
            out byte[] bytes, out DurableOperationFailure failure)
        {
            bytes = null;
            failure = DurableOperationFailure.MalformedPayload;
            if (receipts == null) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    bool scoped = false;
                    for (int i = 0; i < receipts.Count; i++)
                        scoped |= receipts.GetReceipt(i).Scope != DurableOperationScope.Character;
                    writer.Write(ReceiptMagic);
                    writer.Write(scoped ? ScopedVersion : Version);
                    writer.Write((ushort)receipts.Count);
                    for (int i = 0; i < receipts.Count; i++)
                    {
                        ActorOperationTerminalReceipt receipt = receipts.GetReceipt(i);
                        DurableOperationEncoding.WriteKey(writer, receipt.Key);
                        writer.Write(receipt.Parent == null ? (byte)0 : (byte)1);
                        if (receipt.Parent != null) DurableOperationEncoding.WriteKey(writer, receipt.Parent);
                        writer.Write(receipt.GetFingerprint());
                        writer.Write((byte)receipt.Outcome);
                        if (scoped) writer.Write((byte)receipt.Scope);
                        if (receipt.HasCharacterRevisionPair)
                        {
                            writer.Write(receipt.ExpectedCharacterRevision);
                            writer.Write(receipt.ResultingCharacterRevision);
                        }
                        DurableOperationEncoding.WriteGuid(writer, receipt.CheckpointCampaignId);
                        writer.Write(receipt.CheckpointRevision);
                    }
                    writer.Flush();
                    byte[] checksum = DurableOperationEncoding.Sha256(stream.ToArray());
                    writer.Write(checksum);
                    writer.Flush();
                    if (stream.Length > MaximumTerminalReceiptBytes)
                    {
                        failure = DurableOperationFailure.TooManyBytes;
                        return false;
                    }
                    bytes = stream.ToArray();
                }
                failure = DurableOperationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = DurableOperationFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeTerminalReceipts(byte[] bytes,
            out ActorOperationTerminalReceiptSet receipts, out DurableOperationFailure failure)
        {
            receipts = null;
            failure = DurableOperationFailure.MalformedPayload;
            if (!TryOpen(bytes, ReceiptMagic, MaximumTerminalReceiptBytes, out BinaryReader reader,
                    out MemoryStream stream, out byte version, out int count, out failure)) return false;
            if (count > ActorOperationTerminalReceiptSet.MaximumReceipts)
            {
                reader.Dispose();
                stream.Dispose();
                failure = DurableOperationFailure.TooManyRecords;
                return false;
            }
            using (reader)
            using (stream)
            {
                try
                {
                    var values = new ActorOperationTerminalReceipt[count];
                    bool anyScoped = false;
                    for (int i = 0; i < count; i++)
                    {
                        if (!DurableOperationEncoding.TryReadKey(reader, out ActorOperationKey key))
                        {
                            failure = DurableOperationFailure.InvalidKey;
                            return false;
                        }
                        byte parentPresent = reader.ReadByte();
                        ActorOperationKey parent = null;
                        if (parentPresent == 1)
                        {
                            if (!DurableOperationEncoding.TryReadKey(reader, out parent))
                            {
                                failure = DurableOperationFailure.InvalidParent;
                                return false;
                            }
                        }
                        else if (parentPresent != 0)
                        {
                            failure = DurableOperationFailure.InvalidParent;
                            return false;
                        }
                        byte[] fingerprint = reader.ReadBytes(DigestBytes);
                        if (fingerprint.Length != DigestBytes)
                        {
                            failure = DurableOperationFailure.MalformedPayload;
                            return false;
                        }
                        var outcome = (ActorOperationProgressState)reader.ReadByte();
                        DurableOperationScope scope = DurableOperationScope.Character;
                        if (version == ScopedVersion)
                        {
                            scope = (DurableOperationScope)reader.ReadByte();
                            // Whether a pair follows depends on the scope, so an
                            // undefined one is refused before anything is read by it.
                            if (!DurableOperationEncoding.IsDefinedScope(scope))
                            {
                                failure = DurableOperationFailure.InvalidScope;
                                return false;
                            }
                            anyScoped |= scope != DurableOperationScope.Character;
                        }
                        // A Campaign receipt has no pair on the disk, so there is
                        // nothing to read and nothing a forged record could put there.
                        ulong expected = 0UL;
                        ulong result = 0UL;
                        if (scope != DurableOperationScope.Campaign)
                        {
                            expected = reader.ReadUInt64();
                            result = reader.ReadUInt64();
                        }
                        Guid checkpointCampaign = DurableOperationEncoding.ReadGuid(reader);
                        ulong checkpointRevision = reader.ReadUInt64();
                        if (!ActorOperationTerminalReceipt.TryCreate(scope, key, parent, fingerprint,
                                outcome, expected, result, checkpointCampaign, checkpointRevision,
                                out values[i], out failure)) return false;
                    }
                    if (stream.Position != stream.Length - DigestBytes ||
                        (version == ScopedVersion && !anyScoped))
                    {
                        failure = DurableOperationFailure.MalformedPayload;
                        return false;
                    }
                    if (!ChecksumMatches(bytes))
                    {
                        failure = DurableOperationFailure.InvalidChecksum;
                        return false;
                    }
                    return ActorOperationTerminalReceiptSet.TryCreate(values, out receipts, out failure);
                }
                catch (Exception)
                {
                    receipts = null;
                    failure = DurableOperationFailure.MalformedPayload;
                    return false;
                }
            }
        }

        private static ulong[] CopyActors(ActorOperationIntent intent)
        {
            var actors = new ulong[intent.AffectedActorCount];
            for (int i = 0; i < actors.Length; i++) actors[i] = intent.GetAffectedActor(i);
            return actors;
        }

        private static bool TryDecodeIntentFields(byte[] fields, DurableOperationScope scope,
            out ActorOperationIntent intent, out DurableOperationFailure failure)
        {
            intent = null;
            failure = DurableOperationFailure.MalformedPayload;
            using (var stream = new MemoryStream(fields, false))
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                try
                {
                    if (!DurableOperationEncoding.TryReadKey(reader, out ActorOperationKey key))
                    {
                        failure = DurableOperationFailure.InvalidKey;
                        return false;
                    }
                    byte parentPresent = reader.ReadByte();
                    ActorOperationKey parent = null;
                    if (parentPresent == 1)
                    {
                        if (!DurableOperationEncoding.TryReadKey(reader, out parent))
                        {
                            failure = DurableOperationFailure.InvalidParent;
                            return false;
                        }
                    }
                    else if (parentPresent != 0)
                    {
                        failure = DurableOperationFailure.InvalidParent;
                        return false;
                    }
                    CampaignRevisionReference head = DurableOperationEncoding.ReadHead(reader);
                    ulong expectedRevision = reader.ReadUInt64();
                    string adapter = DurableOperationEncoding.ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
                    uint adapterVersion = reader.ReadUInt32();
                    uint payloadLength = reader.ReadUInt32();
                    if (payloadLength > ActorOperationIntent.MaximumPayloadBytes ||
                        payloadLength > stream.Length - stream.Position - 1)
                    {
                        failure = DurableOperationFailure.InvalidPayload;
                        return false;
                    }
                    byte[] payload = reader.ReadBytes((int)payloadLength);
                    int actorCount = reader.ReadByte();
                    // The count is only bounded here; whether it suits the scope
                    // (none for Campaign, one to four otherwise) is the factory's rule.
                    if (actorCount > ActorOperationIntent.MaximumAffectedActors ||
                        actorCount * 8L != stream.Length - stream.Position)
                    {
                        failure = DurableOperationFailure.InvalidActors;
                        return false;
                    }
                    var actors = new ulong[actorCount];
                    for (int i = 0; i < actorCount; i++) actors[i] = reader.ReadUInt64();
                    if (stream.Position != stream.Length)
                    {
                        failure = DurableOperationFailure.MalformedPayload;
                        return false;
                    }
                    return ActorOperationIntent.TryCreate(scope, key, parent, head, expectedRevision,
                        adapter, adapterVersion, payload, actors, out intent, out failure);
                }
                catch (Exception)
                {
                    failure = DurableOperationFailure.MalformedPayload;
                    return false;
                }
            }
        }

        private static bool TryOpen(byte[] bytes, byte[] magic, int maximumBytes,
            out BinaryReader reader, out MemoryStream stream, out byte version, out int count,
            out DurableOperationFailure failure)
        {
            reader = null;
            stream = null;
            version = 0;
            count = 0;
            failure = DurableOperationFailure.MalformedPayload;
            if (bytes == null || bytes.Length < 4 + 1 + 2 + DigestBytes || bytes.Length > maximumBytes)
            {
                failure = bytes != null && bytes.Length > maximumBytes
                    ? DurableOperationFailure.TooManyBytes : DurableOperationFailure.MalformedPayload;
                return false;
            }
            try
            {
                stream = new MemoryStream(bytes, false);
                reader = new BinaryReader(stream, Encoding.UTF8, true);
                byte[] actualMagic = reader.ReadBytes(4);
                for (int i = 0; i < magic.Length; i++)
                    if (actualMagic[i] != magic[i]) return FailOpen(ref reader, ref stream, DurableOperationFailure.MalformedPayload, out failure);
                version = reader.ReadByte();
                if (version != Version && version != ScopedVersion)
                    return FailOpen(ref reader, ref stream, DurableOperationFailure.UnsupportedVersion, out failure);
                count = reader.ReadUInt16();
                if (!ChecksumMatches(bytes))
                    return FailOpen(ref reader, ref stream, DurableOperationFailure.InvalidChecksum, out failure);
                failure = DurableOperationFailure.None;
                return true;
            }
            catch (Exception)
            {
                return FailOpen(ref reader, ref stream, DurableOperationFailure.MalformedPayload, out failure);
            }
        }

        private static bool FailOpen(ref BinaryReader reader, ref MemoryStream stream,
            DurableOperationFailure reason, out DurableOperationFailure failure)
        {
            if (reader != null) reader.Dispose();
            if (stream != null) stream.Dispose();
            reader = null;
            stream = null;
            failure = reason;
            return false;
        }

        private static bool ChecksumMatches(byte[] bytes)
        {
            if (bytes == null || bytes.Length < DigestBytes) return false;
            int bodyLength = bytes.Length - DigestBytes;
            var body = new byte[bodyLength];
            Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            byte[] expected = DurableOperationEncoding.Sha256(body);
            var actual = new byte[DigestBytes];
            Buffer.BlockCopy(bytes, bodyLength, actual, 0, DigestBytes);
            return DurableOperationEncoding.BytesEqual(expected, actual);
        }
    }
}
