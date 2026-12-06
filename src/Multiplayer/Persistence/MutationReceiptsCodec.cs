using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical version-1 encoding for mutation receipts. Older and unknown
    /// formats fail closed; a historical typed reader may separately classify
    /// a verified pre-receipt checkpoint as OutcomeUnavailableRequiresReentry.
    /// </summary>
    public static class MutationReceiptsCodec
    {
        public const byte Version = 1;
        public const int DigestBytes = 32;
        public const int MaximumBytes = 32 * 1024 * 1024;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'M', (byte)'R' };

        public static bool TryEncode(MutationReceipts component, out byte[] bytes,
            out MutationReceiptsFailure failure)
        {
            bytes = null;
            failure = MutationReceiptsFailure.MalformedPayload;
            if (component == null) return false;
            if (!DurableOperationCodec.TryEncodeJournal(component.Journal,
                    out byte[] journalBytes, out _))
            {
                failure = MutationReceiptsFailure.InvalidJournal;
                return false;
            }
            if (!DurableOperationCodec.TryEncodeTerminalReceipts(component.TerminalReceipts,
                    out byte[] receiptBytes, out _))
            {
                failure = MutationReceiptsFailure.InvalidTerminalReceipts;
                return false;
            }

            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    if (component.EncodingVersion != Version)
                    {
                        failure = MutationReceiptsFailure.UnsupportedVersion;
                        return false;
                    }
                    writer.Write(component.EncodingVersion);
                    writer.Write((byte)component.Mode);
                    DurableOperationEncoding.WriteGuid(writer, component.CampaignId);
                    writer.Write(component.OuterRevision);
                    writer.Write((byte)component.OuterLineageKind);
                    WriteOptionalReference(writer, component.OuterParent);
                    WriteOptionalReference(writer, component.BaseHead);
                    WriteOptionalReference(writer, component.SupersededBy);
                    writer.Write((byte)component.ParticipantCount);
                    for (int i = 0; i < component.ParticipantCount; i++)
                    {
                        MutationReceiptParticipantRevision participant = component.GetParticipant(i);
                        writer.Write((byte)participant.Kind);
                        writer.Write(participant.ActorSteamId);
                        writer.Write(participant.ExpectedCharacterRevision);
                        writer.Write(participant.ResultingCharacterRevision);
                    }
                    writer.Write((uint)journalBytes.Length);
                    writer.Write(journalBytes);
                    writer.Write((uint)receiptBytes.Length);
                    writer.Write(receiptBytes);
                    writer.Write((ushort)component.SupersededIntentCount);
                    for (int i = 0; i < component.SupersededIntentCount; i++)
                    {
                        DurableOperationEncoding.WriteKey(writer, component.GetSupersededKey(i));
                        writer.Write((byte)MutationReceiptDisposition.SupersededByExactCheckpoint);
                    }
                    writer.Flush();
                    byte[] checksum = DurableOperationEncoding.Sha256(stream.ToArray());
                    writer.Write(checksum);
                    writer.Flush();
                    if (stream.Length > MaximumBytes)
                    {
                        failure = MutationReceiptsFailure.TooManyBytes;
                        return false;
                    }
                    bytes = stream.ToArray();
                }
                failure = MutationReceiptsFailure.None;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                failure = MutationReceiptsFailure.TooManyBytes;
                return false;
            }
        }

        public static bool TryDecode(byte[] bytes, out MutationReceipts component,
            out MutationReceiptsFailure failure)
        {
            component = null;
            failure = MutationReceiptsFailure.MalformedPayload;
            if (bytes == null || bytes.Length < 5 + DigestBytes || bytes.Length > MaximumBytes)
            {
                if (bytes != null && bytes.Length > MaximumBytes)
                    failure = MutationReceiptsFailure.TooManyBytes;
                return false;
            }
            byte[] frozenBytes = (byte[])bytes.Clone();
            if (!ChecksumMatches(frozenBytes))
            {
                failure = MutationReceiptsFailure.InvalidChecksum;
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(frozenBytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    byte[] magic = reader.ReadBytes(Magic.Length);
                    if (!BytesEqual(magic, Magic)) return false;
                    byte version = reader.ReadByte();
                    if (version != Version)
                    {
                        failure = MutationReceiptsFailure.UnsupportedVersion;
                        return false;
                    }
                    MutationReceiptsMode mode = (MutationReceiptsMode)reader.ReadByte();
                    Guid campaignId = DurableOperationEncoding.ReadGuid(reader);
                    ulong outerRevision = reader.ReadUInt64();
                    CampaignLineageKind lineageKind = (CampaignLineageKind)reader.ReadByte();
                    if (!TryReadOptionalReference(reader, out CampaignRevisionReference outerParent) ||
                        !TryReadOptionalReference(reader, out CampaignRevisionReference baseHead) ||
                        !TryReadOptionalReference(reader, out CampaignRevisionReference supersededBy))
                    {
                        failure = MutationReceiptsFailure.MalformedPayload;
                        return false;
                    }
                    if (!MutationReceipts.TryValidateDecodedOuterLineage(campaignId, outerRevision,
                            lineageKind, outerParent, out CampaignLineage lineage, out failure)) return false;

                    int participantCount = reader.ReadByte();
                    if (participantCount > MutationReceipts.MaximumParticipants)
                    {
                        failure = MutationReceiptsFailure.InvalidParticipants;
                        return false;
                    }
                    var participants = new MutationReceiptParticipantRevision[participantCount];
                    for (int i = 0; i < participants.Length; i++)
                    {
                        MutationReceiptParticipantKind participantKind =
                            (MutationReceiptParticipantKind)reader.ReadByte();
                        ulong actor = reader.ReadUInt64();
                        ulong expectedRevision = reader.ReadUInt64();
                        ulong resultingRevision = reader.ReadUInt64();
                        bool valid = participantKind == MutationReceiptParticipantKind.ExistingCharacter
                            ? MutationReceiptParticipantRevision.TryCreate(actor, expectedRevision,
                                resultingRevision, out participants[i])
                            : participantKind == MutationReceiptParticipantKind.NewEnrollment &&
                                expectedRevision == 0UL && resultingRevision == 1UL &&
                                MutationReceiptParticipantRevision.TryCreateEnrollment(actor,
                                    out participants[i]);
                        if (!valid)
                        {
                            failure = MutationReceiptsFailure.InvalidParticipants;
                            return false;
                        }
                    }

                    if (!TryReadSection(reader, stream, out byte[] journalBytes, out failure) ||
                        !TryReadSection(reader, stream, out byte[] terminalBytes, out failure)) return false;
                    if (!DurableOperationCodec.TryDecodeJournal(journalBytes,
                            out ActorOperationJournal journal, out _))
                    {
                        failure = MutationReceiptsFailure.InvalidJournal;
                        return false;
                    }
                    if (!DurableOperationCodec.TryDecodeTerminalReceipts(terminalBytes,
                            out ActorOperationTerminalReceiptSet terminalReceipts, out _))
                    {
                        failure = MutationReceiptsFailure.InvalidTerminalReceipts;
                        return false;
                    }
                    int supersededCount = reader.ReadUInt16();
                    if (supersededCount > ActorOperationJournal.MaximumIntents)
                    {
                        failure = MutationReceiptsFailure.TooManyIntents;
                        return false;
                    }
                    var supersededKeys = new ActorOperationKey[supersededCount];
                    for (int i = 0; i < supersededKeys.Length; i++)
                    {
                        if (!DurableOperationEncoding.TryReadKey(reader, out supersededKeys[i]))
                        {
                            failure = MutationReceiptsFailure.MalformedPayload;
                            return false;
                        }
                        MutationReceiptDisposition disposition =
                            (MutationReceiptDisposition)reader.ReadByte();
                        if (disposition != MutationReceiptDisposition.SupersededByExactCheckpoint)
                        {
                            failure = MutationReceiptsFailure.InvalidHistoricalState;
                            return false;
                        }
                        if (i > 0)
                        {
                            int order = supersededKeys[i - 1].CompareTo(supersededKeys[i]);
                            if (order >= 0)
                            {
                                failure = order == 0 ? MutationReceiptsFailure.InvalidJournal :
                                    MutationReceiptsFailure.NonCanonicalOrder;
                                return false;
                            }
                        }
                    }
                    if (stream.Position != stream.Length - DigestBytes)
                    {
                        failure = MutationReceiptsFailure.MalformedPayload;
                        return false;
                    }
                    return MutationReceipts.TryCreateDecoded(version, mode, lineage, baseHead,
                        supersededBy, participants, journal, terminalReceipts,
                        supersededKeys, out component, out failure);
                }
            }
            catch (Exception)
            {
                component = null;
                failure = MutationReceiptsFailure.MalformedPayload;
                return false;
            }
        }

        private static void WriteOptionalReference(BinaryWriter writer,
            CampaignRevisionReference reference)
        {
            writer.Write(reference == null ? (byte)0 : (byte)1);
            if (reference == null) return;
            DurableOperationEncoding.WriteGuid(writer, reference.CampaignId);
            writer.Write(reference.Revision);
            writer.Write(reference.GetManifestHash());
        }

        private static bool TryReadOptionalReference(BinaryReader reader,
            out CampaignRevisionReference reference)
        {
            reference = null;
            byte present = reader.ReadByte();
            if (present == 0) return true;
            if (present != 1) return false;
            Guid campaign = DurableOperationEncoding.ReadGuid(reader);
            ulong revision = reader.ReadUInt64();
            byte[] hash = reader.ReadBytes(CampaignRevisionReference.ManifestHashBytes);
            return hash.Length == CampaignRevisionReference.ManifestHashBytes &&
                CampaignRevisionReference.TryCreate(campaign, revision, hash,
                    out reference, out _);
        }

        private static bool TryReadSection(BinaryReader reader, MemoryStream stream,
            out byte[] section, out MutationReceiptsFailure failure)
        {
            section = null;
            failure = MutationReceiptsFailure.MalformedPayload;
            uint length = reader.ReadUInt32();
            long available = stream.Length - stream.Position - DigestBytes;
            if (available < 0 || length > MaximumBytes || length > available)
            {
                failure = length > MaximumBytes
                    ? MutationReceiptsFailure.TooManyBytes
                    : MutationReceiptsFailure.MalformedPayload;
                return false;
            }
            section = reader.ReadBytes((int)length);
            if (section.Length != length) return false;
            failure = MutationReceiptsFailure.None;
            return true;
        }

        private static bool ChecksumMatches(byte[] bytes)
        {
            if (bytes == null || bytes.Length < DigestBytes) return false;
            int bodyLength = bytes.Length - DigestBytes;
            var body = new byte[bodyLength];
            Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            var digest = new byte[DigestBytes];
            Buffer.BlockCopy(bytes, bodyLength, digest, 0, DigestBytes);
            return DurableOperationEncoding.BytesEqual(
                DurableOperationEncoding.Sha256(body), digest);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
