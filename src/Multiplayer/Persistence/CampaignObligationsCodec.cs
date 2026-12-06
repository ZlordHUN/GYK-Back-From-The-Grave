using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical bundle codec. The complete encoded component, including every
    /// section frame and checksum, is capped at the checkpoint grant-ledger limit
    /// before a section encoder allocates its output.
    /// <para>
    /// <see cref="Version"/> 3 is the two-section layout (personal grant events and
    /// artifact custody) and the format version the checkpoint manifest records for
    /// the component. A bundle whose <see cref="StoryQuestItemRecord"/> is empty
    /// encodes exactly as before. Only a bundle that holds a non-empty record
    /// encodes as <see cref="StoryItemsVersion"/> 4, with the record's own frame as a
    /// third section; decoding accepts both and rejects a version-4 frame whose
    /// record is empty, because the canonical form of that bundle is version 3.
    /// </para>
    /// <para>
    /// <see cref="CustodyVersion"/> 5 adds the host's held materials for running crafts
    /// (<see cref="CraftPayerCustodyLedger"/>, section <c>GKCC</c>) and reserves the slot of the chest
    /// receipt section. Its layout is the magic, the version, the campaign, five UInt32 section lengths
    /// (grant events, artifact custody, story items, craft custody, chest receipts), the five sections in
    /// that order and the digest. The story section is empty (length 0) when the record is. A bundle
    /// encodes as version 5 exactly when a section that only version 5 carries is non-empty, so every
    /// bundle without custody still writes the version-3 or version-4 bytes it always did; a version-5
    /// frame whose craft custody section is empty is refused as non-canonical, and so is one with a chest
    /// receipt section, which this build does not define yet. The manifest still declares format 3 for the
    /// component whatever the outer version; an older build refuses a version-5 frame as an unsupported
    /// version before it changes anything.
    /// </para>
    /// </summary>
    public static class CampaignObligationsCodec
    {
        public const byte Version = 3;
        public const byte StoryItemsVersion = 4;
        public const byte CustodyVersion = 5;
        public const byte RecordsVersion = 6;
        public const int DigestBytes = 32;
        public const int MaximumEncodedBytes = 16 * 1024 * 1024;
        private const int OuterFrameOverhead = 4 + 1 + 16 + 4 + 4 + DigestBytes;
        private const int OuterFrameOverheadWithStoryItems = OuterFrameOverhead + 4;
        private const int OuterFrameOverheadWithCustody = 4 + 1 + 16 + 5 * 4 + DigestBytes;
        private const int OuterFrameOverheadWithRecords = 4 + 1 + 16 + 6 * 4 + DigestBytes;
        private const int ArtifactFrameV1Overhead = 4 + 1 + 16 + 2 + 2 + DigestBytes;
        private const int ArtifactFrameV2Overhead = ArtifactFrameV1Overhead + 4;
        private static readonly byte[] BundleMagic = { (byte)'G', (byte)'K', (byte)'O', (byte)'B' };
        private static readonly byte[] ArtifactMagic = { (byte)'G', (byte)'K', (byte)'A', (byte)'C' };

        public static bool TryEncode(CampaignObligationsBundle bundle, out byte[] bytes,
            out CampaignObligationsFailure failure)
        {
            bytes = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (bundle == null) return false;
            StoryQuestItemRecord story = bundle.StoryItems;
            CraftPayerCustodyLedger custody = bundle.CraftCustody;
            CampaignRecords records = bundle.Records;
            bool withStoryItems = story != null && !story.IsEmpty;
            bool withCustody = custody != null && !custody.IsEmpty;
            bool withRecords = records != null && !records.IsEmpty;
            if (!TryMeasureBundle(bundle.CampaignId, bundle.GrantEvents,
                    bundle.ArtifactCustody, story, custody, records, out int expectedLength, out failure)) return false;
            if (!DurableGrantRecordCodec.TryEncodeLedger(bundle.GrantEvents,
                    out byte[] grantSection, out DurableGrantFailure grantFailure))
            {
                failure = MapGrantFailure(grantFailure);
                return false;
            }
            if (!TryEncodeArtifactLedger(bundle.ArtifactCustody,
                    out byte[] artifactSection, out failure)) return false;
            byte[] storySection = new byte[0];
            if (withStoryItems && !StoryQuestItemRecordCodec.TryEncode(story, out storySection))
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            byte[] custodySection = new byte[0];
            if (withCustody && !CraftPayerCustodyCodec.TryEncode(custody, out custodySection))
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            byte[] recordsSection = new byte[0];
            if (withRecords && !CampaignRecords.TryEncode(records, out recordsSection, out failure))
            {
                if (failure == CampaignObligationsFailure.None) failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            long frameOverhead = FrameOverhead(withStoryItems, withCustody, withRecords);
            if (frameOverhead + (long)grantSection.Length + artifactSection.Length + storySection.Length +
                custodySection.Length + recordsSection.Length != expectedLength)
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            // The records header carries every length of the version 5 header, so a version 6 bundle always
            // writes the story and custody lengths, even when they are zero.
            bool headerWithCustody = withCustody || withRecords;

            try
            {
                using (var stream = new MemoryStream(expectedLength))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(BundleMagic);
                    writer.Write(withRecords ? RecordsVersion
                        : withCustody ? CustodyVersion : withStoryItems ? StoryItemsVersion : Version);
                    DurableOperationEncoding.WriteGuid(writer, bundle.CampaignId);
                    writer.Write((uint)grantSection.Length);
                    writer.Write((uint)artifactSection.Length);
                    if (withStoryItems || headerWithCustody) writer.Write((uint)storySection.Length);
                    if (headerWithCustody)
                    {
                        writer.Write((uint)custodySection.Length);
                        // The chest receipt section has no content in this build: its length is always zero.
                        writer.Write(0U);
                    }
                    if (withRecords) writer.Write((uint)recordsSection.Length);
                    writer.Write(grantSection);
                    writer.Write(artifactSection);
                    writer.Write(storySection);
                    writer.Write(custodySection);
                    writer.Write(recordsSection);
                    writer.Flush();
                    WriteChecksum(writer, stream);
                    bytes = stream.ToArray();
                }
                if (bytes.Length != expectedLength || bytes.Length > MaximumEncodedBytes)
                {
                    bytes = null;
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
                failure = CampaignObligationsFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
        }

        private static long FrameOverhead(bool withStoryItems, bool withCustody, bool withRecords) =>
            withRecords ? OuterFrameOverheadWithRecords
                : withCustody ? OuterFrameOverheadWithCustody
                : withStoryItems ? OuterFrameOverheadWithStoryItems : OuterFrameOverhead;

        public static bool TryDecode(byte[] bytes, out CampaignObligationsBundle bundle,
            out CampaignObligationsFailure failure)
        {
            bundle = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            if (bytes == null || bytes.Length < OuterFrameOverhead ||
                bytes.Length > MaximumEncodedBytes)
            {
                failure = bytes != null && bytes.Length > MaximumEncodedBytes
                    ? CampaignObligationsFailure.TooManyBytes
                    : CampaignObligationsFailure.MalformedPayload;
                return false;
            }

            byte[] frozen = (byte[])bytes.Clone();
            if (!ChecksumMatches(frozen))
            {
                failure = CampaignObligationsFailure.InvalidChecksum;
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (!HasMagic(reader, BundleMagic)) return false;
                    byte version = reader.ReadByte();
                    if (version != Version && version != StoryItemsVersion && version != CustodyVersion &&
                        version != RecordsVersion)
                    {
                        failure = CampaignObligationsFailure.UnsupportedVersion;
                        return false;
                    }
                    bool withRecords = version == RecordsVersion;
                    bool withCustody = version == CustodyVersion || withRecords;
                    bool withStoryItems = version == StoryItemsVersion;
                    if (withStoryItems && frozen.Length < OuterFrameOverheadWithStoryItems) return false;
                    if (withCustody && !withRecords && frozen.Length < OuterFrameOverheadWithCustody) return false;
                    if (withRecords && frozen.Length < OuterFrameOverheadWithRecords) return false;
                    Guid campaignId = ReadGuid(reader);
                    uint grantLength = reader.ReadUInt32();
                    uint artifactLength = reader.ReadUInt32();
                    uint storyLength = withStoryItems || withCustody ? reader.ReadUInt32() : 0U;
                    uint custodyLength = withCustody ? reader.ReadUInt32() : 0U;
                    uint chestLength = withCustody ? reader.ReadUInt32() : 0U;
                    uint recordsLength = withRecords ? reader.ReadUInt32() : 0U;
                    long remaining = stream.Length - stream.Position - DigestBytes;
                    // Version 4 exists only for a non-empty story record, version 5 only for a non-empty craft
                    // custody section and version 6 only for a non-empty records section. The chest receipt
                    // section has no content in this build.
                    if (grantLength > MaximumEncodedBytes || artifactLength > MaximumEncodedBytes ||
                        storyLength > StoryQuestItemRecordCodec.MaximumEncodedBytes ||
                        custodyLength > CraftPayerCustodyCodec.MaximumEncodedBytes ||
                        recordsLength > CampaignRecords.MaximumEncodedBytes ||
                        (withStoryItems && storyLength == 0U) ||
                        (version == CustodyVersion && custodyLength == 0U) ||
                        (withRecords && recordsLength == 0U) || chestLength != 0U ||
                        (ulong)grantLength + artifactLength + storyLength + custodyLength + chestLength +
                            recordsLength != (ulong)remaining)
                    {
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    byte[] grantSection = ReadBoundedSection(reader, grantLength,
                        DurableGrantRecordCodec.MaximumEventLedgerBytes);
                    byte[] artifactSection = ReadBoundedSection(reader, artifactLength,
                        MaximumEncodedBytes);
                    byte[] storySection = storyLength != 0U
                        ? ReadBoundedSection(reader, storyLength,
                            StoryQuestItemRecordCodec.MaximumEncodedBytes)
                        : new byte[0];
                    byte[] custodySection = custodyLength != 0U
                        ? ReadBoundedSection(reader, custodyLength,
                            CraftPayerCustodyCodec.MaximumEncodedBytes)
                        : new byte[0];
                    byte[] recordsSection = recordsLength != 0U
                        ? ReadBoundedSection(reader, recordsLength, CampaignRecords.MaximumEncodedBytes)
                        : new byte[0];
                    if (stream.Position != stream.Length - DigestBytes) return false;

                    if (!DurableGrantRecordCodec.TryDecodeLedger(grantSection,
                            out GrantEventLedger grantEvents, out DurableGrantFailure grantFailure))
                    {
                        failure = MapGrantFailure(grantFailure);
                        return false;
                    }
                    if (!DurableGrantRecordCodec.TryEncodeLedger(grantEvents,
                            out byte[] canonicalGrant, out _) ||
                        !DurableOperationEncoding.BytesEqual(grantSection, canonicalGrant))
                    {
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    if (grantEvents.CampaignId != campaignId)
                    {
                        failure = CampaignObligationsFailure.InvalidContainer;
                        return false;
                    }
                    if (!TryDecodeArtifactLedger(artifactSection,
                            out ArtifactCustodyLedger artifactCustody, out failure)) return false;
                    if (artifactCustody.CampaignId != campaignId)
                    {
                        failure = CampaignObligationsFailure.InvalidContainer;
                        return false;
                    }
                    StoryQuestItemRecord storyItems = null;
                    if (storyLength != 0U)
                    {
                        if (!StoryQuestItemRecordCodec.TryDecode(storySection, out storyItems, out _) ||
                            storyItems.IsEmpty || storyItems.CampaignId != campaignId)
                        {
                            failure = CampaignObligationsFailure.MalformedPayload;
                            return false;
                        }
                    }
                    CraftPayerCustodyLedger craftCustody = null;
                    if (custodyLength != 0U)
                    {
                        if (!CraftPayerCustodyCodec.TryDecode(custodySection, out craftCustody,
                                out CraftPayerCustodyFailure custodyFailure))
                        {
                            failure = MapCustodyFailure(custodyFailure);
                            return false;
                        }
                        if (craftCustody.IsEmpty || craftCustody.CampaignId != campaignId)
                        {
                            failure = craftCustody.IsEmpty
                                ? CampaignObligationsFailure.MalformedPayload
                                : CampaignObligationsFailure.InvalidContainer;
                            return false;
                        }
                    }
                    CampaignRecords records = null;
                    if (withRecords)
                    {
                        if (!CampaignRecords.TryDecode(recordsSection, out records, out CampaignObligationsFailure recordFailure))
                        {
                            failure = recordFailure == CampaignObligationsFailure.None
                                ? CampaignObligationsFailure.MalformedPayload : recordFailure;
                            return false;
                        }
                        if (records.CampaignId != campaignId)
                        {
                            failure = CampaignObligationsFailure.InvalidContainer;
                            return false;
                        }
                    }
                    if (!CampaignObligationsBundle.TryCreate(campaignId, grantEvents,
                            artifactCustody, storyItems, craftCustody, records, out bundle, out failure)) return false;
                    if (!TryEncode(bundle, out byte[] canonical, out failure) ||
                        !DurableOperationEncoding.BytesEqual(frozen, canonical))
                    {
                        bundle = null;
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    failure = CampaignObligationsFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                bundle = null;
                failure = CampaignObligationsFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryEncodeArtifactLedger(ArtifactCustodyLedger ledger,
            out byte[] bytes, out CampaignObligationsFailure failure)
        {
            bytes = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (ledger == null ||
                !TryMeasureArtifactCustodyLedger(ledger.CampaignId, ledger.EncodingVersion,
                    ledger.ArtifactRecords, ledger.EscrowRecords, ledger.RetiredProjectionRecords,
                    out int expectedLength, out failure)) return false;
            try
            {
                using (var stream = new MemoryStream(expectedLength))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ArtifactMagic);
                    writer.Write(ledger.EncodingVersion);
                    DurableOperationEncoding.WriteGuid(writer, ledger.CampaignId);
                    writer.Write((ushort)ledger.ArtifactCount);
                    writer.Write((ushort)ledger.TurnInEscrowCount);
                    if (ledger.EncodingVersion == 2)
                        writer.Write((uint)ledger.RetiredProjectionCount);
                    for (int i = 0; i < ledger.ArtifactCount; i++)
                        WriteArtifact(writer, ledger.GetArtifact(i));
                    for (int i = 0; i < ledger.TurnInEscrowCount; i++)
                        WriteEscrow(writer, ledger.GetTurnInEscrow(i));
                    for (int i = 0; i < ledger.RetiredProjectionCount; i++)
                        WriteRetiredProjection(writer, ledger.GetRetiredProjection(i));
                    writer.Flush();
                    WriteChecksum(writer, stream);
                    bytes = stream.ToArray();
                }
                if (bytes.Length != expectedLength || bytes.Length > MaximumEncodedBytes)
                {
                    bytes = null;
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
                failure = CampaignObligationsFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecodeArtifactLedger(byte[] bytes,
            out ArtifactCustodyLedger ledger, out CampaignObligationsFailure failure)
        {
            ledger = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            if (bytes == null || bytes.Length < ArtifactFrameV1Overhead ||
                bytes.Length > MaximumEncodedBytes)
            {
                failure = bytes != null && bytes.Length > MaximumEncodedBytes
                    ? CampaignObligationsFailure.TooManyBytes
                    : CampaignObligationsFailure.MalformedPayload;
                return false;
            }
            byte[] frozen = (byte[])bytes.Clone();
            if (!ChecksumMatches(frozen))
            {
                failure = CampaignObligationsFailure.InvalidChecksum;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (!HasMagic(reader, ArtifactMagic)) return false;
                    byte encodingVersion = reader.ReadByte();
                    if (encodingVersion != 1 && encodingVersion != 2)
                    {
                        failure = CampaignObligationsFailure.UnsupportedVersion;
                        return false;
                    }
                    Guid campaignId = ReadGuid(reader);
                    int artifactCount = reader.ReadUInt16();
                    int escrowCount = reader.ReadUInt16();
                    uint retiredCountValue = encodingVersion == 2
                        ? reader.ReadUInt32() : 0U;
                    if (artifactCount > ArtifactCustodyLedger.MaximumArtifacts ||
                        escrowCount > ArtifactCustodyLedger.MaximumTurnInEscrows ||
                        retiredCountValue > ArtifactCustodyLedger.MaximumRetiredProjections)
                    {
                        failure = CampaignObligationsFailure.TooManyRecords;
                        return false;
                    }
                    long remaining = stream.Length - stream.Position - DigestBytes;
                    if ((long)retiredCountValue * RetiredArtifactProjectionRecord.MinimumEncodedBytes > remaining)
                    {
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    var artifacts = new ArtifactCustodyRecord[artifactCount];
                    var escrows = new TurnInEscrowRecord[escrowCount];
                    var retired = new RetiredArtifactProjectionRecord[(int)retiredCountValue];
                    for (int i = 0; i < artifacts.Length; i++)
                        if (!TryReadArtifact(reader, out artifacts[i], out failure)) return false;
                    for (int i = 0; i < escrows.Length; i++)
                        if (!TryReadEscrow(reader, out escrows[i], out failure)) return false;
                    for (int i = 0; i < retired.Length; i++)
                        if (!TryReadRetiredProjection(reader, out retired[i], out failure)) return false;
                    if (stream.Position != stream.Length - DigestBytes) return false;
                    bool created = encodingVersion == 1
                        ? ArtifactCustodyLedger.TryCreate(campaignId, artifacts, escrows,
                            out ledger, out failure)
                        : ArtifactCustodyLedger.TryCreateV2(campaignId, artifacts, escrows,
                            retired, out ledger, out failure);
                    if (!created) return false;
                    if (!TryEncodeArtifactLedger(ledger, out byte[] canonical, out failure) ||
                        !DurableOperationEncoding.BytesEqual(frozen, canonical))
                    {
                        ledger = null;
                        failure = CampaignObligationsFailure.MalformedPayload;
                        return false;
                    }
                    failure = CampaignObligationsFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                ledger = null;
                failure = CampaignObligationsFailure.MalformedPayload;
                return false;
            }
        }

        internal static bool TryMeasureBundle(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifacts, out int encodedLength,
            out CampaignObligationsFailure failure) =>
            TryMeasureBundle(campaignId, grantEvents, artifacts, null, null, out encodedLength, out failure);

        internal static bool TryMeasureBundle(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifacts, StoryQuestItemRecord storyItems, out int encodedLength,
            out CampaignObligationsFailure failure) =>
            TryMeasureBundle(campaignId, grantEvents, artifacts, storyItems, null, out encodedLength, out failure);

        internal static bool TryMeasureBundle(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifacts, StoryQuestItemRecord storyItems,
            CraftPayerCustodyLedger craftCustody, out int encodedLength,
            out CampaignObligationsFailure failure) =>
            TryMeasureBundle(campaignId, grantEvents, artifacts, storyItems, craftCustody, null,
                out encodedLength, out failure);

        internal static bool TryMeasureBundle(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifacts, StoryQuestItemRecord storyItems,
            CraftPayerCustodyLedger craftCustody, CampaignRecords records, out int encodedLength,
            out CampaignObligationsFailure failure)
        {
            encodedLength = 0;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (campaignId == Guid.Empty || grantEvents == null || artifacts == null ||
                grantEvents.CampaignId != campaignId || artifacts.CampaignId != campaignId ||
                (storyItems != null && storyItems.CampaignId != campaignId) ||
                (craftCustody != null && craftCustody.CampaignId != campaignId) ||
                (records != null && records.CampaignId != campaignId)) return false;
            if (!TryMeasureGrantLedger(grantEvents, out int grantLength, out failure) ||
                !TryMeasureArtifactCustodyLedger(campaignId, artifacts.EncodingVersion,
                    artifacts.ArtifactRecords, artifacts.EscrowRecords,
                    artifacts.RetiredProjectionRecords, out int artifactLength, out failure)) return false;
            bool withStoryItems = storyItems != null && !storyItems.IsEmpty;
            bool withCustody = craftCustody != null && !craftCustody.IsEmpty;
            bool withRecords = records != null && !records.IsEmpty;
            int storyLength = withStoryItems ? StoryQuestItemRecordCodec.EncodedLength(storyItems) : 0;
            int custodyLength = withCustody ? CraftPayerCustodyCodec.EncodedLength(craftCustody) : 0;
            int recordsLength = 0;
            if ((withStoryItems && storyLength == 0) || (withCustody && custodyLength == 0))
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
            if (withRecords && !CampaignRecords.TryMeasure(records, out recordsLength))
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
            long total = FrameOverhead(withStoryItems, withCustody, withRecords) +
                (long)grantLength + artifactLength + storyLength + custodyLength + recordsLength;
            if (total > MaximumEncodedBytes)
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
            encodedLength = (int)total;
            failure = CampaignObligationsFailure.None;
            return true;
        }

        internal static bool TryMeasureArtifactCustodyLedger(Guid campaignId,
            byte encodingVersion,
            System.Collections.Generic.IReadOnlyList<ArtifactCustodyRecord> artifacts,
            System.Collections.Generic.IReadOnlyList<TurnInEscrowRecord> escrows,
            System.Collections.Generic.IReadOnlyList<RetiredArtifactProjectionRecord> retiredProjections,
            out int encodedLength, out CampaignObligationsFailure failure)
        {
            encodedLength = 0;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (campaignId == Guid.Empty || artifacts == null || escrows == null ||
                retiredProjections == null) return false;
            failure = CampaignObligationsFailure.UnsupportedVersion;
            if (encodingVersion != 1 && encodingVersion != 2) return false;
            failure = CampaignObligationsFailure.TooManyRecords;
            if (artifacts.Count > ArtifactCustodyLedger.MaximumArtifacts ||
                escrows.Count > ArtifactCustodyLedger.MaximumTurnInEscrows ||
                retiredProjections.Count > ArtifactCustodyLedger.MaximumRetiredProjections ||
                (encodingVersion == 1 && retiredProjections.Count != 0)) return false;
            long length = encodingVersion == 1
                ? ArtifactFrameV1Overhead : ArtifactFrameV2Overhead;
            for (int i = 0; i < artifacts.Count; i++)
            {
                ArtifactCustodyRecord record = artifacts[i];
                if (record == null || record.Key == null || record.Occurrence == null)
                {
                    failure = CampaignObligationsFailure.InvalidIdentity;
                    return false;
                }
                length += 96L + record.Occurrence.AdapterId.Length +
                    record.Occurrence.SourceOccurrence.Length + record.ItemAdapterId.Length +
                    record.ItemPayloadLength;
                if (record.Projection != null)
                {
                    ArtifactProjectionBinding projection = record.Projection;
                    length += projection.Domain == ArtifactProjectionDomain.OwnerProfile
                        ? 67L + projection.Locator.Length
                        : 76L + projection.Locator.Length +
                            (projection.PersistentNativeId == null ? 0L :
                                2L + projection.PersistentNativeId.Length);
                }
                if (length > MaximumEncodedBytes)
                {
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
            }
            for (int i = 0; i < escrows.Count; i++)
            {
                TurnInEscrowRecord record = escrows[i];
                if (record == null || record.Source == null || record.OriginatingOperation == null)
                {
                    failure = CampaignObligationsFailure.InvalidIdentity;
                    return false;
                }
                length += 214L + record.Source.ExactStackLocator.Length +
                    record.ItemAdapterId.Length + record.SourceStackPayloadLength +
                    record.UnitPayloadLength + record.PurposeAdapterId.Length;
                if (length > MaximumEncodedBytes)
                {
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
            }
            for (int i = 0; i < retiredProjections.Count; i++)
            {
                RetiredArtifactProjectionRecord record = retiredProjections[i];
                if (record == null || !record.IsValidPassive())
                {
                    failure = CampaignObligationsFailure.InvalidRetiredProjection;
                    return false;
                }
                length += RetiredArtifactProjectionRecord.FixedEncodedBytes +
                    record.ExactNodeLocator.Length + record.ItemAdapterId.Length;
                if (length > MaximumEncodedBytes)
                {
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
            }
            encodedLength = (int)length;
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static bool TryMeasureGrantLedger(GrantEventLedger ledger,
            out int encodedLength, out CampaignObligationsFailure failure)
        {
            encodedLength = 0;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (ledger == null || ledger.CampaignId == Guid.Empty) return false;
            failure = CampaignObligationsFailure.TooManyRecords;
            if (ledger.Count > GrantEventLedger.MaximumEvents) return false;
            long length = 4L + 1 + 16 + 2 + DigestBytes;
            for (int i = 0; i < ledger.Count; i++)
            {
                GrantEventRecord record = ledger.GetEvent(i);
                if (record == null)
                {
                    failure = CampaignObligationsFailure.InvalidContainer;
                    return false;
                }
                length += 116L + record.ProducerId.Length + record.ProducerKey.Length +
                    record.OccurrenceKey.Length + record.RewardAdapterId.Length + record.RewardLength;
                if (length > MaximumEncodedBytes)
                {
                    failure = CampaignObligationsFailure.TooManyBytes;
                    return false;
                }
            }
            encodedLength = (int)length;
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static void WriteArtifact(BinaryWriter writer, ArtifactCustodyRecord record)
        {
            DurableOperationEncoding.WriteGuid(writer, record.Key.OriginCampaignId);
            DurableOperationEncoding.WriteGuid(writer, record.Key.ArtifactId);
            WriteAscii(writer, record.Occurrence.AdapterId);
            writer.Write(record.Occurrence.AdapterVersion);
            WriteAscii(writer, record.Occurrence.SourceOccurrence);
            writer.Write(record.Occurrence.OutputIndex);
            WriteAscii(writer, record.ItemAdapterId);
            writer.Write(record.ItemAdapterVersion);
            byte[] payload = record.GetCanonicalItemPayload();
            writer.Write((uint)payload.Length);
            writer.Write(payload);
            writer.Write(record.GetItemPayloadDigest());
            writer.Write(record.CustodyRevision);
            writer.Write((byte)record.Custody);
            writer.Write(record.Projection == null ? (byte)0 : (byte)1);
            if (record.Projection != null) WriteProjection(writer, record.Projection);
        }

        private static void WriteRetiredProjection(BinaryWriter writer,
            RetiredArtifactProjectionRecord record)
        {
            DurableOperationEncoding.WriteGuid(writer, record.Key.OriginCampaignId);
            DurableOperationEncoding.WriteGuid(writer, record.Key.ArtifactId);
            writer.Write(record.CustodyRevision);
            DurableOperationEncoding.WriteGuid(writer, record.ProjectionId);
            writer.Write(record.OwnerActorSteamId);
            writer.Write(record.OwnerCharacterRevision);
            writer.Write(record.GetProfileBodyDigest());
            WriteAscii(writer, record.ExactNodeLocator);
            writer.Write(record.CapsuleEncodingVersion);
            writer.Write(record.CapsuleByteLength);
            writer.Write(record.GetCapsuleContentDigest());
            writer.Write(record.GetItemPayloadDigest());
            WriteAscii(writer, record.ItemAdapterId);
            writer.Write(record.ItemAdapterVersion);
        }

        private static bool TryReadRetiredProjection(BinaryReader reader,
            out RetiredArtifactProjectionRecord record,
            out CampaignObligationsFailure failure)
        {
            record = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            Guid originCampaign = ReadGuid(reader);
            Guid artifactId = ReadGuid(reader);
            if (!ArtifactKey.TryCreate(originCampaign, artifactId, out ArtifactKey key))
            {
                failure = CampaignObligationsFailure.InvalidIdentity;
                return false;
            }
            ulong custodyRevision = reader.ReadUInt64();
            Guid projectionId = ReadGuid(reader);
            ulong ownerActor = reader.ReadUInt64();
            ulong ownerCharacterRevision = reader.ReadUInt64();
            byte[] profileBodyDigest = ReadExact(reader, DigestBytes);
            string locator = ReadAscii(reader, ArtifactProjectionBinding.MaximumLocatorBytes);
            ushort capsuleEncodingVersion = reader.ReadUInt16();
            ulong capsuleByteLength = reader.ReadUInt64();
            byte[] capsuleDigest = ReadExact(reader, DigestBytes);
            byte[] itemDigest = ReadExact(reader, DigestBytes);
            string itemAdapterId = ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
            uint itemAdapterVersion = reader.ReadUInt32();
            if (profileBodyDigest.Length != DigestBytes || capsuleDigest.Length != DigestBytes ||
                itemDigest.Length != DigestBytes)
            {
                failure = CampaignObligationsFailure.InvalidPayload;
                return false;
            }
            return RetiredArtifactProjectionRecord.TryCreatePassive(key, custodyRevision,
                projectionId, ownerActor, ownerCharacterRevision, profileBodyDigest,
                locator, capsuleEncodingVersion, capsuleByteLength, capsuleDigest,
                itemDigest, itemAdapterId, itemAdapterVersion, out record, out failure);
        }

        private static bool TryReadArtifact(BinaryReader reader,
            out ArtifactCustodyRecord record, out CampaignObligationsFailure failure)
        {
            record = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            Guid origin = ReadGuid(reader);
            Guid artifactId = ReadGuid(reader);
            if (!ArtifactKey.TryCreate(origin, artifactId, out ArtifactKey key))
            {
                failure = CampaignObligationsFailure.InvalidIdentity;
                return false;
            }
            string occurrenceAdapter = ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
            uint occurrenceVersion = reader.ReadUInt32();
            string sourceOccurrence = ReadAscii(reader, GrantEventRecord.MaximumProducerFieldBytes);
            uint outputIndex = reader.ReadUInt32();
            if (!ArtifactProducerOccurrence.TryCreate(occurrenceAdapter, occurrenceVersion,
                    sourceOccurrence, outputIndex, out ArtifactProducerOccurrence occurrence))
            {
                failure = CampaignObligationsFailure.InvalidOccurrence;
                return false;
            }
            string itemAdapter = ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
            uint itemVersion = reader.ReadUInt32();
            uint payloadLength = reader.ReadUInt32();
            if (payloadLength == 0U || payloadLength > ArtifactCustodyRecord.MaximumItemPayloadBytes ||
                payloadLength > RemainingBeforeDigest(reader))
            {
                failure = CampaignObligationsFailure.InvalidPayload;
                return false;
            }
            byte[] payload = reader.ReadBytes((int)payloadLength);
            byte[] payloadDigest = ReadExact(reader, DigestBytes);
            ulong custodyRevision = reader.ReadUInt64();
            ArtifactCustodyKind custody = (ArtifactCustodyKind)reader.ReadByte();
            byte hasProjection = reader.ReadByte();
            if (payload.Length != payloadLength || payloadDigest.Length != DigestBytes || hasProjection > 1)
                return false;
            ArtifactProjectionBinding projection = null;
            if (hasProjection == 1 && !TryReadProjection(reader, out projection, out failure)) return false;
            if (!ArtifactCustodyRecord.TryCreate(key, occurrence, itemAdapter, itemVersion,
                    payload, custodyRevision, custody, projection, out record, out failure)) return false;
            if (!DurableOperationEncoding.BytesEqual(payloadDigest, record.GetItemPayloadDigest()))
            {
                record = null;
                failure = CampaignObligationsFailure.PayloadDigestMismatch;
                return false;
            }
            return true;
        }

        private static void WriteProjection(BinaryWriter writer, ArtifactProjectionBinding binding)
        {
            writer.Write((byte)binding.Domain);
            DurableOperationEncoding.WriteGuid(writer, binding.ProjectionId);
            writer.Write(binding.GetContainerDigest());
            WriteAscii(writer, binding.Locator);
            if (binding.Domain == ArtifactProjectionDomain.OwnerProfile)
            {
                writer.Write(binding.OwnerActorSteamId);
                writer.Write(binding.OwnerCharacterRevision);
            }
            else
            {
                DurableOperationEncoding.WriteGuid(writer, binding.WorldBindingId);
                writer.Write(binding.WorldSnapshotRevision);
                writer.Write(binding.PersistentNativeId == null ? (byte)0 : (byte)1);
                if (binding.PersistentNativeId != null) WriteAscii(writer, binding.PersistentNativeId);
            }
        }

        private static bool TryReadProjection(BinaryReader reader,
            out ArtifactProjectionBinding binding, out CampaignObligationsFailure failure)
        {
            binding = null;
            failure = CampaignObligationsFailure.InvalidProjection;
            ArtifactProjectionDomain domain = (ArtifactProjectionDomain)reader.ReadByte();
            Guid projectionId = ReadGuid(reader);
            byte[] containerDigest = ReadExact(reader, DigestBytes);
            string locator = ReadAscii(reader, ArtifactProjectionBinding.MaximumLocatorBytes);
            if (containerDigest.Length != DigestBytes) return false;
            if (domain == ArtifactProjectionDomain.OwnerProfile)
            {
                ulong owner = reader.ReadUInt64();
                ulong characterRevision = reader.ReadUInt64();
                return ArtifactProjectionBinding.TryCreateOwnerProfile(owner,
                    characterRevision, projectionId, containerDigest, locator, out binding);
            }
            if (domain == ArtifactProjectionDomain.WorldSnapshot)
            {
                Guid worldBindingId = ReadGuid(reader);
                ulong snapshotRevision = reader.ReadUInt64();
                byte hasNativeId = reader.ReadByte();
                if (hasNativeId > 1) return false;
                string nativeId = hasNativeId == 0 ? null :
                    ReadAscii(reader, ArtifactProjectionBinding.MaximumNativeIdBytes);
                return ArtifactProjectionBinding.TryCreateWorldSnapshot(worldBindingId,
                    snapshotRevision, projectionId, containerDigest, locator, nativeId,
                    out binding);
            }
            return false;
        }

        private static void WriteEscrow(BinaryWriter writer, TurnInEscrowRecord escrow)
        {
            DurableOperationEncoding.WriteGuid(writer, escrow.EscrowId);
            writer.Write(escrow.OwnerActorSteamId);
            writer.Write(escrow.Source.CharacterRevision);
            writer.Write(escrow.Source.GetProfilePayloadDigest());
            WriteAscii(writer, escrow.Source.ExactStackLocator);
            WriteAscii(writer, escrow.ItemAdapterId);
            writer.Write(escrow.ItemAdapterVersion);
            byte[] sourcePayload = escrow.GetSourceStackPayload();
            writer.Write((uint)sourcePayload.Length);
            writer.Write(sourcePayload);
            writer.Write(escrow.GetSourceStackDigest());
            byte[] unitPayload = escrow.GetUnitPayload();
            writer.Write((uint)unitPayload.Length);
            writer.Write(unitPayload);
            writer.Write(escrow.GetUnitPayloadDigest());
            DurableOperationEncoding.WriteKey(writer, escrow.OriginatingOperation);
            writer.Write(escrow.InputSlot);
            WriteAscii(writer, escrow.PurposeAdapterId);
            writer.Write(escrow.PurposeAdapterVersion);
            writer.Write(escrow.SourceStackUnits);
            writer.Write(escrow.ReservedUnits);
            writer.Write(escrow.PendingUnits);
            writer.Write(escrow.ConsumedUnits);
            writer.Write(escrow.RefundedUnits);
        }

        private static bool TryReadEscrow(BinaryReader reader, out TurnInEscrowRecord escrow,
            out CampaignObligationsFailure failure)
        {
            escrow = null;
            failure = CampaignObligationsFailure.MalformedPayload;
            Guid escrowId = ReadGuid(reader);
            ulong ownerActor = reader.ReadUInt64();
            ulong characterRevision = reader.ReadUInt64();
            byte[] sourceProfileDigest = ReadExact(reader, DigestBytes);
            string sourceLocator = ReadAscii(reader, ArtifactProjectionBinding.MaximumLocatorBytes);
            string itemAdapterId = ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
            uint itemAdapterVersion = reader.ReadUInt32();
            if (!TryReadBoundedPayload(reader, TurnInEscrowRecord.MaximumFrozenPayloadBytes,
                    out byte[] sourcePayload))
            {
                failure = CampaignObligationsFailure.InvalidPayload;
                return false;
            }
            byte[] sourceDigest = ReadExact(reader, DigestBytes);
            if (!TryReadBoundedPayload(reader, TurnInEscrowRecord.MaximumFrozenPayloadBytes,
                    out byte[] unitPayload))
            {
                failure = CampaignObligationsFailure.InvalidPayload;
                return false;
            }
            byte[] unitDigest = ReadExact(reader, DigestBytes);
            if (sourceProfileDigest.Length != DigestBytes || sourceDigest.Length != DigestBytes ||
                unitDigest.Length != DigestBytes) return false;
            if (!TurnInEscrowSource.TryCreate(ownerActor, characterRevision,
                    sourceProfileDigest, sourceLocator, out TurnInEscrowSource source))
            {
                failure = CampaignObligationsFailure.InvalidIdentity;
                return false;
            }
            if (!DurableOperationEncoding.TryReadKey(reader, out ActorOperationKey operation))
            {
                failure = CampaignObligationsFailure.InvalidOperation;
                return false;
            }
            uint inputSlot = reader.ReadUInt32();
            string purposeAdapterId = ReadAscii(reader, ActorOperationIntent.MaximumAdapterIdBytes);
            uint purposeAdapterVersion = reader.ReadUInt32();
            uint sourceStackUnits = reader.ReadUInt32();
            uint reservedUnits = reader.ReadUInt32();
            uint pendingUnits = reader.ReadUInt32();
            uint consumedUnits = reader.ReadUInt32();
            uint refundedUnits = reader.ReadUInt32();
            if (!TurnInEscrowRecord.TryCreate(escrowId, ownerActor, source, itemAdapterId,
                    itemAdapterVersion, sourcePayload, sourceStackUnits, unitPayload,
                    reservedUnits, pendingUnits, consumedUnits, refundedUnits, operation,
                    inputSlot, purposeAdapterId, purposeAdapterVersion, out escrow, out failure))
                return false;
            if (!DurableOperationEncoding.BytesEqual(sourceDigest, escrow.GetSourceStackDigest()) ||
                !DurableOperationEncoding.BytesEqual(unitDigest, escrow.GetUnitPayloadDigest()))
            {
                escrow = null;
                failure = CampaignObligationsFailure.PayloadDigestMismatch;
                return false;
            }
            return true;
        }

        private static bool TryReadBoundedPayload(BinaryReader reader, int maximum,
            out byte[] payload)
        {
            payload = null;
            uint length = reader.ReadUInt32();
            if (length == 0U || length > maximum || length > RemainingBeforeDigest(reader)) return false;
            byte[] candidate = reader.ReadBytes((int)length);
            if (candidate.Length != length) return false;
            payload = candidate;
            return true;
        }

        private static long RemainingBeforeDigest(BinaryReader reader) =>
            reader.BaseStream.Length - reader.BaseStream.Position - DigestBytes;

        private static byte[] ReadBoundedSection(BinaryReader reader, uint length, int maximum)
        {
            if (length > maximum || length > reader.BaseStream.Length - reader.BaseStream.Position - DigestBytes)
                throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes((int)length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return bytes;
        }

        private static byte[] ReadExact(BinaryReader reader, int length) => reader.ReadBytes(length);

        private static Guid ReadGuid(BinaryReader reader) =>
            DurableOperationEncoding.ReadGuid(reader);

        private static string ReadAscii(BinaryReader reader, int maximum) =>
            DurableOperationEncoding.ReadAscii(reader, maximum);

        private static void WriteAscii(BinaryWriter writer, string value) =>
            DurableOperationEncoding.WriteAscii(writer, value);

        private static bool HasMagic(BinaryReader reader, byte[] expected)
        {
            byte[] actual = reader.ReadBytes(expected.Length);
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (actual[i] != expected[i]) return false;
            return true;
        }

        private static void WriteChecksum(BinaryWriter writer, MemoryStream stream)
        {
            byte[] body = stream.ToArray();
            byte[] digest = DurableOperationEncoding.Sha256(body);
            writer.Write(digest);
            writer.Flush();
        }

        private static bool ChecksumMatches(byte[] bytes)
        {
            int bodyLength = bytes.Length - DigestBytes;
            if (bodyLength < 0) return false;
            byte[] actual;
            using (SHA256 algorithm = SHA256.Create()) actual = algorithm.ComputeHash(bytes, 0, bodyLength);
            int difference = 0;
            for (int i = 0; i < DigestBytes; i++) difference |=
                actual[i] ^ bytes[bodyLength + i];
            return difference == 0;
        }

        private static CampaignObligationsFailure MapCustodyFailure(CraftPayerCustodyFailure failure)
        {
            switch (failure)
            {
                case CraftPayerCustodyFailure.UnsupportedVersion:
                    return CampaignObligationsFailure.UnsupportedVersion;
                case CraftPayerCustodyFailure.InvalidChecksum:
                    return CampaignObligationsFailure.InvalidChecksum;
                case CraftPayerCustodyFailure.TooManyRecords:
                    return CampaignObligationsFailure.TooManyRecords;
                case CraftPayerCustodyFailure.TooManyBytes:
                    return CampaignObligationsFailure.TooManyBytes;
                default:
                    return CampaignObligationsFailure.MalformedPayload;
            }
        }

        private static CampaignObligationsFailure MapGrantFailure(DurableGrantFailure failure)
        {
            if (failure == DurableGrantFailure.TooManyEvents)
                return CampaignObligationsFailure.TooManyRecords;
            if (failure == DurableGrantFailure.TooManyBytes)
                return CampaignObligationsFailure.TooManyBytes;
            if (failure == DurableGrantFailure.UnsupportedVersion)
                return CampaignObligationsFailure.UnsupportedVersion;
            if (failure == DurableGrantFailure.InvalidChecksum)
                return CampaignObligationsFailure.InvalidChecksum;
            return CampaignObligationsFailure.MalformedPayload;
        }
    }
}
