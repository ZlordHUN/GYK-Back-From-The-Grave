using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical passive codecs for initialized interval storage records. They do
    /// not mint admission, effect, cut, committed-child, or retirement authority.
    /// </summary>
    internal static class ActorOperationIntervalCodec
    {
        internal const byte Version = 1;
        // Only the immutable intent record has a second version: it adds the
        // scope byte that a Campaign or CampaignAndCharacter intent needs
        // (decision D2 of the host command path). A Character intent keeps its
        // version-1 record byte for byte, and no record has two encodings.
        internal const byte ScopedIntentVersion = 2;
        internal const int DigestBytes = 32;
        internal const int MaximumBirthBytes = 4096;
        // A compact current-state digest source. Payload bytes live once in
        // immutable per-intent files, not in every state transition.
        internal const int MaximumSnapshotBytes = 256 * 1024;
        internal const int MaximumIntentRecordBytes = ActorOperationIntent.MaximumPayloadBytes + 1024;
        internal const int MaximumTransitionCount = ActorOperationJournal.MaximumIntents * 4;
        internal const int MaximumTransitionRecordBytes = MaximumBaseClaimBytes;
        internal const int MaximumCompletionRecordBytes = MaximumBaseClaimBytes;
        internal const long MaximumIntentHistoryBytes =
            (long)ActorOperationJournal.MaximumAggregatePayloadBytes +
            (long)ActorOperationJournal.MaximumIntents * 1024L;
        internal const long MaximumTransitionHistoryBytes =
            (long)MaximumTransitionCount * (MaximumTransitionRecordBytes + MaximumCompletionRecordBytes);
        internal const long MaximumCanonicalIntervalBytes = MaximumIntentHistoryBytes +
            MaximumTransitionHistoryBytes + MaximumBirthBytes + MaximumBaseClaimBytes +
            MaximumCatalogAnchorBytes;
        internal const int MaximumPendingEvidenceFilesPerRecord = 16;
        internal const long MaximumPendingTransactionAndCompletionBytes =
            (long)MaximumTransitionCount * MaximumPendingEvidenceFilesPerRecord *
            (MaximumTransitionRecordBytes + MaximumCompletionRecordBytes);
        internal const long MaximumPendingAnchorBytes =
            (long)MaximumPendingEvidenceFilesPerRecord * MaximumCatalogAnchorBytes;
        internal const long MaximumAcceptedAndInFlightRecordBytes =
            MaximumCanonicalIntervalBytes + MaximumPendingTransactionAndCompletionBytes +
            MaximumPendingAnchorBytes;
        internal const int MaximumCanonicalIntervalRecordFiles =
            3 + ActorOperationJournal.MaximumIntents + MaximumTransitionCount * 2;
        internal const int MaximumAcceptedAndInFlightRecordFiles =
            MaximumCanonicalIntervalRecordFiles + MaximumTransitionCount * 2 *
                MaximumPendingEvidenceFilesPerRecord + MaximumPendingEvidenceFilesPerRecord;
        internal const int MaximumCatalogAnchorBytes = 1024;
        internal const int MaximumBaseClaimBytes = 512;
        internal const int MaximumSealBytes = 512;
        internal const int MaximumRetirementBytes = 1024;

        private static readonly byte[] BirthMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'B' };
        private static readonly byte[] IntentMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'I' };
        private static readonly byte[] SnapshotMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'S' };
        private static readonly byte[] CatalogMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'C' };
        private static readonly byte[] BaseClaimMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'H' };
        private static readonly byte[] SealMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'L' };
        private static readonly byte[] RetirementMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'R' };
        private static readonly byte[] TransactionMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'T' };
        private static readonly byte[] CompletionMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'M' };
        private static readonly byte[] ChildSetDomain = Encoding.ASCII.GetBytes(
            "GraveyardKeeperCoop.ActorOperationInterval.ChildSet.v1\0");
        private static readonly byte[] SelectionBindingDomain = Encoding.ASCII.GetBytes(
            "GraveyardKeeperCoop.ActorOperationInterval.SelectionBinding.v1\0");

        /// <summary>
        /// Computes a canonical digest from the concrete selected-store lease
        /// identity. It binds the selection facts available on that lease; it is
        /// not proof of install contents or a live execution capability.
        /// </summary>
        internal static byte[] DigestSelectionBinding(Guid campaignId, Guid storeId,
            ulong generation, CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind anchorKind)
        {
            if (campaignId == Guid.Empty || storeId == Guid.Empty || generation == 0 ||
                selectionAnchor == null || selectionAnchor.CampaignId != campaignId ||
                selectionAnchor.Revision == 0 ||
                anchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    anchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                !CampaignLineageCodec.TryEncodeReference(selectionAnchor,
                    out byte[] reference, out _)) return null;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(SelectionBindingDomain);
                    WriteGuid(writer, campaignId);
                    WriteGuid(writer, storeId);
                    WriteUInt64(writer, generation);
                    writer.Write((byte)anchorKind);
                    writer.Write(reference);
                    writer.Flush();
                    return Sha256(stream.ToArray());
                }
            }
            catch (Exception) { return null; }
        }

        internal static bool TryEncodeBirth(ActorOperationIntervalBirth birth, out byte[] bytes)
        {
            bytes = null;
            if (birth == null || !CampaignLineageCodec.TryEncodeReference(birth.BaseHead,
                    out byte[] baseReference, out _) ||
                !CampaignLineageCodec.TryEncodeReference(birth.SelectionAnchor,
                    out byte[] anchorReference, out _)) return false;
            return TryFrame(BirthMagic, MaximumBirthBytes, writer =>
            {
                WriteGuid(writer, birth.IntervalId);
                WriteGuid(writer, birth.CatalogAnchorId);
                WriteGuid(writer, birth.StoreId);
                WriteGuid(writer, birth.CampaignId);
                WriteUInt64(writer, birth.SelectionGeneration);
                writer.Write((byte)birth.SelectionAnchorKind);
                writer.Write(anchorReference);
                writer.Write(birth.GetSelectionAnchorDigest());
                writer.Write(baseReference);
                writer.Write((ushort)birth.CharacterCount);
                for (int i = 0; i < birth.CharacterCount; i++)
                {
                    ActorOperationIntervalCharacterDescriptor character = birth.GetCharacter(i);
                    WriteUInt64(writer, character.ActorSteamId);
                    WriteUInt64(writer, character.Revision);
                    WriteUInt16(writer, character.FormatVersion);
                    WriteUInt64(writer, character.ByteLength);
                    writer.Write(character.GetStateHash());
                }
                writer.Write((ushort)birth.EligibleActorCount);
                for (int i = 0; i < birth.EligibleActorCount; i++)
                    WriteUInt64(writer, birth.GetEligibleActor(i));
                WriteUInt16(writer, birth.MaximumIntents);
                WriteUInt32(writer, birth.MaximumAggregatePayloadBytes);
                WriteUInt16(writer, birth.MaximumDescendants);
                WriteGuid(writer, birth.PublicationOperationId);
                WriteGuid(writer, birth.PublicationStageId);
                WriteGuid(writer, birth.PreviousRetirementId);
                if (birth.HasPreviousRetirement) writer.Write(birth.GetPreviousRetirementDigest());
            }, out bytes);
        }

        internal static bool TryDecodeBirth(byte[] bytes, out ActorOperationIntervalBirth birth)
        {
            birth = null;
            if (!TryOpenFrame(bytes, BirthMagic, MaximumBirthBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid intervalId = ReadGuid(reader);
                    Guid catalogAnchorId = ReadGuid(reader);
                    Guid storeId = ReadGuid(reader);
                    Guid campaignId = ReadGuid(reader);
                    ulong generation = ReadUInt64(reader);
                    byte anchorKindValue = reader.ReadByte();
                    if (anchorKindValue != (byte)ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                        anchorKindValue != (byte)ActiveCampaignSelectionAnchorKind.LocalCommit) return false;
                    if (!ReadReference(reader, out CampaignRevisionReference anchor) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] anchorDigest) ||
                        !ReadReference(reader, out CampaignRevisionReference baseHead)) return false;

                    ushort characterCount = ReadUInt16(reader);
                    if (characterCount < 1 || characterCount > ActorOperationIntervalBirth.AbsoluteMaximumParticipantCount)
                        return false;
                    var characters = new ActorOperationIntervalCharacterDescriptor[characterCount];
                    for (int i = 0; i < characterCount; i++)
                    {
                        ulong actor = ReadUInt64(reader);
                        ulong revision = ReadUInt64(reader);
                        ushort format = ReadUInt16(reader);
                        ulong length = ReadUInt64(reader);
                        if (!ReadBytesExact(reader, DigestBytes, out byte[] hash) ||
                            !ActorOperationIntervalCharacterDescriptor.TryCreate(actor,
                                revision, format, length, hash, out characters[i])) return false;
                    }

                    ushort eligibleCount = ReadUInt16(reader);
                    if (eligibleCount != characterCount) return false;
                    var actors = new ulong[eligibleCount];
                    for (int i = 0; i < eligibleCount; i++) actors[i] = ReadUInt64(reader);
                    ushort maxIntents = ReadUInt16(reader);
                    uint maxPayload = ReadUInt32(reader);
                    ushort maxDescendants = ReadUInt16(reader);
                    Guid operationId = ReadGuid(reader);
                    Guid stageId = ReadGuid(reader);
                    Guid previousRetirement = ReadGuid(reader);
                    byte[] previousDigest = null;
                    if (previousRetirement != Guid.Empty &&
                        !ReadBytesExact(reader, DigestBytes, out previousDigest)) return false;
                    if (stream.Position != stream.Length ||
                        !ActorOperationIntervalBirth.TryCreate(intervalId, catalogAnchorId,
                            storeId, campaignId, baseHead, generation, anchor,
                            (ActiveCampaignSelectionAnchorKind)anchorKindValue, anchorDigest,
                            characters, actors, maxIntents, maxPayload, maxDescendants,
                            operationId, stageId, previousRetirement, previousDigest,
                            out ActorOperationIntervalBirth decoded) ||
                        !TryEncodeBirth(decoded, out byte[] canonical) || !BytesEqual(bytes, canonical)) return false;
                    birth = decoded;
                    return true;
                }
                catch (Exception) { birth = null; return false; }
            }
        }

        internal static bool TryEncodeBaseClaim(ActorOperationIntervalBirth birth, out byte[] bytes)
        {
            bytes = null;
            if (birth == null || !TryEncodeBirth(birth, out byte[] birthBytes)) return false;
            byte[] digest = Sha256(birthBytes);
            if (!CampaignLineageCodec.TryEncodeReference(birth.BaseHead, out byte[] reference, out _))
                return false;
            return TryFrame(BaseClaimMagic, MaximumBaseClaimBytes, writer =>
            {
                WriteGuid(writer, birth.CampaignId);
                WriteGuid(writer, birth.StoreId);
                writer.Write(reference);
                WriteGuid(writer, birth.IntervalId);
                writer.Write(digest);
            }, out bytes);
        }

        internal static bool TryDecodeBaseClaim(byte[] bytes, out Guid campaignId,
            out Guid storeId, out CampaignRevisionReference baseHead,
            out Guid intervalId, out byte[] birthDigest)
        {
            campaignId = Guid.Empty;
            storeId = Guid.Empty;
            baseHead = null;
            intervalId = Guid.Empty;
            birthDigest = null;
            if (!TryOpenFrame(bytes, BaseClaimMagic, MaximumBaseClaimBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid decodedCampaign = ReadGuid(reader);
                    Guid decodedStore = ReadGuid(reader);
                    if (!ReadReference(reader, out CampaignRevisionReference decodedHead)) return false;
                    Guid decodedInterval = ReadGuid(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] decodedDigest) ||
                        stream.Position != stream.Length || decodedCampaign == Guid.Empty ||
                        decodedStore == Guid.Empty || decodedInterval == Guid.Empty ||
                        !TryEncodeBaseClaimFrame(decodedCampaign, decodedStore, decodedHead,
                            decodedInterval, decodedDigest, out byte[] canonical) ||
                        !BytesEqual(bytes, canonical)) return false;
                    campaignId = decodedCampaign;
                    storeId = decodedStore;
                    baseHead = decodedHead;
                    intervalId = decodedInterval;
                    birthDigest = decodedDigest;
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        internal static bool TryEncodeSnapshot(ActorOperationIntervalSnapshot snapshot,
            out byte[] bytes)
        {
            bytes = null;
            if (snapshot == null || snapshot.Journal == null ||
                snapshot.Journal.Count > ActorOperationJournal.MaximumIntents ||
                snapshot.ChildBudgetCount > ActorOperationJournal.MaximumIntents) return false;
            return TryFrame(SnapshotMagic, MaximumSnapshotBytes, writer =>
            {
                WriteGuid(writer, snapshot.IntervalId);
                WriteGuid(writer, snapshot.TransactionId);
                WriteUInt64(writer, snapshot.Sequence);
                writer.Write(snapshot.GetBirthDigest());
                writer.Write(snapshot.GetPreviousSnapshotDigest());
                WriteUInt16(writer, checked((ushort)snapshot.Journal.Count));
                for (int i = 0; i < snapshot.Journal.Count; i++)
                {
                    ActorOperationIntent intent = snapshot.Journal.GetIntent(i);
                    if (!snapshot.Journal.TryGetProgress(intent.Key,
                            out ActorOperationProgress progress)) throw new InvalidDataException();
                    WriteOperationKey(writer, intent.Key);
                    writer.Write(intent.GetFingerprint());
                    writer.Write((byte)progress.State);
                    WriteUInt32(writer, progress.Sequence);
                }
                WriteUInt16(writer, checked((ushort)snapshot.ChildBudgetCount));
                for (int i = 0; i < snapshot.ChildBudgetCount; i++)
                {
                    ActorOperationIntervalChildBudget budget = snapshot.GetChildBudget(i);
                    WriteOperationKey(writer, budget.RootKey);
                    WriteUInt16(writer, budget.DescendantCount);
                    WriteUInt32(writer, budget.DescendantPayloadBytes);
                    writer.Write(budget.GetDescendantDigest());
                }
            }, out bytes);
        }

        internal static bool TryEncodeIntent(ActorOperationIntent intent, out byte[] bytes)
        {
            bytes = null;
            if (intent == null || intent.Key == null) return false;
            try
            {
                var actors = new ulong[intent.AffectedActorCount];
                for (int i = 0; i < actors.Length; i++) actors[i] = intent.GetAffectedActor(i);
                byte[] fields = DurableOperationEncoding.EncodeIntentFields(intent.Key,
                    intent.Parent, intent.BaseHead, intent.ExpectedCharacterRevision,
                    intent.AdapterId, intent.AdapterVersion, intent.GetCanonicalPayload(), actors);
                byte[] payloadDigest = intent.GetPayloadDigest();
                byte[] fingerprint = intent.GetFingerprint();
                if (fields == null || payloadDigest == null || payloadDigest.Length != DigestBytes ||
                    fingerprint == null || fingerprint.Length != DigestBytes) return false;
                bool scoped = intent.Scope != DurableOperationScope.Character;
                return TryFrame(IntentMagic, scoped ? ScopedIntentVersion : Version,
                    MaximumIntentRecordBytes, writer =>
                {
                    if (scoped) writer.Write((byte)intent.Scope);
                    WriteUInt32(writer, checked((uint)fields.Length));
                    writer.Write(fields);
                    writer.Write(payloadDigest);
                    writer.Write(fingerprint);
                }, out bytes);
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        internal static bool TryDecodeIntent(byte[] bytes, out ActorOperationIntent intent)
        {
            intent = null;
            // The record is version 1 (Character) or version 2 (names its scope). A
            // version-2 record that names Character decodes to an intent whose
            // canonical encoding is version 1, so the final comparison refuses it.
            if (bytes == null || bytes.Length <= IntentMagic.Length) return false;
            byte version = bytes[IntentMagic.Length];
            if (version != Version && version != ScopedIntentVersion) return false;
            if (!TryOpenFrame(bytes, IntentMagic, version, MaximumIntentRecordBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    var scope = DurableOperationScope.Character;
                    if (version == ScopedIntentVersion)
                        scope = (DurableOperationScope)reader.ReadByte();
                    uint fieldsLength = ReadUInt32(reader);
                    if (fieldsLength > ActorOperationIntent.MaximumPayloadBytes + 512U ||
                        fieldsLength > stream.Length - stream.Position - DigestBytes * 2) return false;
                    byte[] fields = reader.ReadBytes((int)fieldsLength);
                    if (fields.Length != fieldsLength ||
                        !TryDecodeStandaloneIntentFields(fields, scope, out ActorOperationIntent decoded))
                        return false;
                    byte[] payloadDigest = reader.ReadBytes(DigestBytes);
                    byte[] fingerprint = reader.ReadBytes(DigestBytes);
                    if (payloadDigest.Length != DigestBytes || fingerprint.Length != DigestBytes ||
                        stream.Position != stream.Length ||
                        !BytesEqual(payloadDigest, decoded.GetPayloadDigest()) ||
                        !BytesEqual(fingerprint, decoded.GetFingerprint()) ||
                        !TryEncodeIntent(decoded, out byte[] canonical) ||
                        !BytesEqual(bytes, canonical)) return false;
                    intent = decoded;
                    return true;
                }
                catch (Exception)
                {
                    intent = null;
                    return false;
                }
            }
        }

        private static bool TryDecodeStandaloneIntentFields(byte[] fields,
            DurableOperationScope scope, out ActorOperationIntent intent)
        {
            intent = null;
            if (fields == null || fields.Length == 0 ||
                fields.Length > ActorOperationIntent.MaximumPayloadBytes + 512) return false;
            try
            {
                using (var stream = new MemoryStream(fields, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (!DurableOperationEncoding.TryReadKey(reader,
                            out ActorOperationKey key)) return false;
                    byte parentPresent = reader.ReadByte();
                    if (parentPresent > 1) return false;
                    ActorOperationKey parent = null;
                    if (parentPresent != 0 && !DurableOperationEncoding.TryReadKey(
                            reader, out parent)) return false;
                    CampaignRevisionReference baseHead = DurableOperationEncoding.ReadHead(reader);
                    ulong expectedRevision = reader.ReadUInt64();
                    string adapter = DurableOperationEncoding.ReadAscii(reader,
                        ActorOperationIntent.MaximumAdapterIdBytes);
                    uint adapterVersion = reader.ReadUInt32();
                    uint payloadLength = reader.ReadUInt32();
                    if (payloadLength > ActorOperationIntent.MaximumPayloadBytes ||
                        payloadLength > stream.Length - stream.Position) return false;
                    byte[] payload = reader.ReadBytes((int)payloadLength);
                    if (payload.Length != payloadLength) return false;
                    int actorCount = reader.ReadByte();
                    // Only the count is bounded here; whether it suits the scope is the factory's rule.
                    if (actorCount > ActorOperationIntent.MaximumAffectedActors ||
                        stream.Length - stream.Position != actorCount * sizeof(ulong)) return false;
                    var actors = new ulong[actorCount];
                    for (int i = 0; i < actors.Length; i++) actors[i] = reader.ReadUInt64();
                    if (stream.Position != stream.Length ||
                        !ActorOperationIntent.TryCreate(scope, key, parent, baseHead, expectedRevision,
                            adapter, adapterVersion, payload, actors,
                            out ActorOperationIntent decoded, out _) ||
                        !BytesEqual(fields, DurableOperationEncoding.EncodeIntentFields(key,
                            parent, baseHead, expectedRevision, adapter, adapterVersion,
                            payload, actors))) return false;
                    intent = decoded;
                    return true;
                }
            }
            catch (Exception)
            {
                intent = null;
                return false;
            }
        }

        internal static bool TryEncodeCatalogAnchor(ActorOperationIntervalCatalogAnchor anchor,
            out byte[] bytes)
        {
            bytes = null;
            if (anchor == null) return false;
            return TryCreateCatalogAnchorFrame(anchor.CatalogAnchorId, anchor.IntervalId,
                anchor.StoreId, anchor.CampaignId, anchor.SelectionGeneration,
                anchor.SelectionAnchorKind, anchor.SelectionAnchor,
                anchor.GetSelectionAnchorDigest(), anchor.BaseHead, anchor.GetBirthDigest(),
                anchor.SnapshotSequence, anchor.GetSnapshotDigest(), anchor.TransactionId,
                out bytes);
        }

        internal static bool TryDecodeCatalogAnchor(byte[] bytes,
            out ActorOperationIntervalCatalogAnchor anchor)
        {
            anchor = null;
            if (!TryOpenFrame(bytes, CatalogMagic, MaximumCatalogAnchorBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid anchorId = ReadGuid(reader);
                    Guid intervalId = ReadGuid(reader);
                    Guid storeId = ReadGuid(reader);
                    Guid campaignId = ReadGuid(reader);
                    ulong generation = ReadUInt64(reader);
                    byte kindValue = reader.ReadByte();
                    if (kindValue != (byte)ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                        kindValue != (byte)ActiveCampaignSelectionAnchorKind.LocalCommit ||
                        !ReadReference(reader, out CampaignRevisionReference selectionAnchor) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] selectionDigest) ||
                        !ReadReference(reader, out CampaignRevisionReference baseHead) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] birthDigest)) return false;
                    ulong sequence = ReadUInt64(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] snapshotDigest)) return false;
                    Guid transactionId = ReadGuid(reader);
                    if (stream.Position != stream.Length || anchorId == Guid.Empty ||
                        intervalId == Guid.Empty || storeId == Guid.Empty || campaignId == Guid.Empty ||
                        generation == 0 || sequence == 0 || !HasNonzeroByte(selectionDigest) ||
                        !HasNonzeroByte(birthDigest) || !HasNonzeroByte(snapshotDigest) ||
                        !CampaignLineageCodec.TryEncodeReference(selectionAnchor, out _, out _) ||
                        !CampaignLineageCodec.TryEncodeReference(baseHead, out _, out _) ||
                        !TryCreateCatalogAnchorFrame(anchorId, intervalId, storeId, campaignId,
                            generation, (ActiveCampaignSelectionAnchorKind)kindValue,
                            selectionAnchor, selectionDigest, baseHead, birthDigest,
                            sequence, snapshotDigest, transactionId,
                            out byte[] canonical) ||
                        !BytesEqual(bytes, canonical)) return false;
                    anchor = new ActorOperationIntervalCatalogAnchor(anchorId, intervalId,
                        storeId, campaignId, generation, selectionAnchor,
                        (ActiveCampaignSelectionAnchorKind)kindValue, selectionDigest,
                        baseHead, birthDigest, sequence, snapshotDigest, transactionId);
                    return true;
                }
                catch (Exception) { anchor = null; return false; }
            }
        }

        internal static bool TryEncodeSeal(ActorOperationIntervalSealRecord seal,
            out byte[] bytes)
        {
            bytes = null;
            if (seal == null) return false;
            return TryFrame(SealMagic, MaximumSealBytes, writer =>
            {
                WriteGuid(writer, seal.IntervalId);
                writer.Write(seal.GetBirthDigest());
                WriteUInt64(writer, seal.SnapshotSequence);
                writer.Write(seal.GetJournalDigest());
                writer.Write(seal.GetCutObservationDigest());
                writer.Write(seal.GetTerminalSetDigest());
                WriteGuid(writer, seal.PublicationOperationId);
                WriteGuid(writer, seal.PublicationStageId);
            }, out bytes);
        }

        internal static bool TryDecodeSeal(byte[] bytes,
            out ActorOperationIntervalSealRecord seal)
        {
            seal = null;
            if (!TryOpenFrame(bytes, SealMagic, MaximumSealBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid intervalId = ReadGuid(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] birthDigest)) return false;
                    ulong sequence = ReadUInt64(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] journalDigest) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] cutDigest) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] terminalDigest)) return false;
                    Guid operationId = ReadGuid(reader);
                    Guid stageId = ReadGuid(reader);
                    if (stream.Position != stream.Length ||
                        !ActorOperationIntervalSealRecord.TryCreate(intervalId, birthDigest,
                            sequence, journalDigest, cutDigest, terminalDigest,
                            operationId, stageId, out ActorOperationIntervalSealRecord decoded) ||
                        !TryEncodeSeal(decoded, out byte[] canonical) || !BytesEqual(bytes, canonical))
                        return false;
                    seal = decoded;
                    return true;
                }
                catch (Exception) { seal = null; return false; }
            }
        }

        internal static bool TryEncodeRetirement(ActorOperationIntervalRetirementRecord retirement,
            out byte[] bytes)
        {
            bytes = null;
            if (retirement == null || !CampaignLineageCodec.TryEncodeReference(
                    retirement.CommittedReference, out byte[] reference, out _) ||
                !TryEncodeHistoryLocator(retirement.HistoryLocator, out byte[] locator)) return false;
            return TryFrame(RetirementMagic, MaximumRetirementBytes, writer =>
            {
                WriteGuid(writer, retirement.RetirementId);
                WriteGuid(writer, retirement.IntervalId);
                writer.Write(retirement.GetBirthDigest());
                writer.Write(retirement.GetSealDigest());
                writer.Write(retirement.GetJournalDigest());
                writer.Write((byte)retirement.Disposition);
                writer.Write(reference);
                writer.Write(retirement.GetReceiptComponentDigest());
                WriteUInt16(writer, checked((ushort)locator.Length));
                writer.Write(locator);
            }, out bytes);
        }

        internal static bool TryEncodeTransaction(
            ActorOperationIntervalMutationTransaction transaction, out byte[] bytes)
        {
            bytes = null;
            if (transaction == null) return false;
            return TryFrame(TransactionMagic, MaximumBaseClaimBytes, writer =>
            {
                WriteGuid(writer, transaction.TransactionId);
                WriteGuid(writer, transaction.IntervalId);
                WriteUInt64(writer, transaction.Sequence);
                writer.Write(transaction.GetPreviousSnapshotDigest());
                writer.Write(transaction.GetPreviousCatalogAnchorDigest());
                writer.Write(transaction.GetNextSnapshotDigest());
                writer.Write(transaction.GetNextCatalogAnchorDigest());
                writer.Write((byte)transaction.Kind);
                WriteOperationKey(writer, transaction.Key);
                writer.Write((byte)transaction.ExpectedState);
                writer.Write((byte)transaction.NextState);
            }, out bytes);
        }

        internal static bool TryDecodeTransaction(byte[] bytes,
            out ActorOperationIntervalMutationTransaction transaction)
        {
            transaction = null;
            if (!TryOpenFrame(bytes, TransactionMagic, MaximumBaseClaimBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid transactionId = ReadGuid(reader);
                    Guid intervalId = ReadGuid(reader);
                    ulong sequence = ReadUInt64(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] previousSnapshot) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] previousAnchor) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] nextSnapshot) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] nextAnchor)) return false;
                    byte kindValue = reader.ReadByte();
                    if (kindValue < (byte)ActorOperationIntervalMutationKind.AddPrepared ||
                        kindValue > (byte)ActorOperationIntervalMutationKind.RejectPrepared ||
                        !ReadOperationKey(reader, out ActorOperationKey key)) return false;
                    byte expectedValue = reader.ReadByte();
                    byte nextValue = reader.ReadByte();
                    if (stream.Position != stream.Length ||
                        !ActorOperationIntervalMutationTransaction.TryCreate(transactionId,
                            intervalId, sequence, previousSnapshot, previousAnchor,
                            nextSnapshot, nextAnchor,
                            (ActorOperationIntervalMutationKind)kindValue, key,
                            (ActorOperationProgressState)expectedValue,
                            (ActorOperationProgressState)nextValue,
                            out ActorOperationIntervalMutationTransaction decoded) ||
                        !TryEncodeTransaction(decoded, out byte[] canonical) ||
                        !BytesEqual(bytes, canonical)) return false;
                    transaction = decoded;
                    return true;
                }
                catch (Exception) { transaction = null; return false; }
            }
        }

        internal static bool TryEncodeCompletion(
            ActorOperationIntervalMutationTransaction transaction,
            out byte[] bytes)
        {
            bytes = null;
            if (transaction == null || !TryEncodeTransaction(transaction,
                    out byte[] transactionBytes)) return false;
            return TryFrame(CompletionMagic, MaximumBaseClaimBytes, writer =>
            {
                WriteGuid(writer, transaction.TransactionId);
                WriteUInt64(writer, transaction.Sequence);
                writer.Write(Sha256(transactionBytes));
                writer.Write(transaction.GetNextSnapshotDigest());
                writer.Write(transaction.GetNextCatalogAnchorDigest());
            }, out bytes);
        }

        internal static bool ValidateCompletion(byte[] bytes,
            ActorOperationIntervalMutationTransaction transaction)
            => TryEncodeCompletion(transaction, out byte[] expected) && BytesEqual(bytes, expected);

        internal static bool TryDecodeRetirement(byte[] bytes,
            out ActorOperationIntervalRetirementRecord retirement)
        {
            retirement = null;
            if (!TryOpenFrame(bytes, RetirementMagic, MaximumRetirementBytes,
                    out BinaryReader reader, out MemoryStream stream)) return false;
            using (reader)
            using (stream)
            {
                try
                {
                    Guid retirementId = ReadGuid(reader);
                    Guid intervalId = ReadGuid(reader);
                    if (!ReadBytesExact(reader, DigestBytes, out byte[] birthDigest) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] sealDigest) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] journalDigest)) return false;
                    byte dispositionValue = reader.ReadByte();
                    if (!ReadReference(reader, out CampaignRevisionReference committed) ||
                        !ReadBytesExact(reader, DigestBytes, out byte[] receiptsDigest)) return false;
                    ushort locatorLength = ReadUInt16(reader);
                    if (locatorLength == 0 || locatorLength > 256 ||
                        !ReadBytesExact(reader, locatorLength, out byte[] locatorBytes) ||
                        stream.Position != stream.Length || !TryDecodeHistoryLocator(locatorBytes,
                            out string locator) ||
                        !ActorOperationIntervalRetirementRecord.TryCreate(retirementId,
                            intervalId, birthDigest, sealDigest, journalDigest,
                            (ActorOperationIntervalRetirementDisposition)dispositionValue,
                            committed, receiptsDigest, locator,
                            out ActorOperationIntervalRetirementRecord decoded) ||
                        !TryEncodeRetirement(decoded, out byte[] canonical) ||
                        !BytesEqual(bytes, canonical)) return false;
                    retirement = decoded;
                    return true;
                }
                catch (Exception) { retirement = null; return false; }
            }
        }

        internal static byte[] DigestBirth(ActorOperationIntervalBirth birth)
            => TryEncodeBirth(birth, out byte[] bytes) ? Sha256(bytes) : null;

        internal static byte[] DigestSnapshot(ActorOperationIntervalSnapshot snapshot)
            => TryEncodeSnapshot(snapshot, out byte[] bytes) ? Sha256(bytes) : null;

        internal static byte[] ComputeChildSetDigest(ActorOperationJournal journal,
            ActorOperationKey rootKey, out ushort descendantCount,
            out uint descendantPayloadBytes)
        {
            descendantCount = 0;
            descendantPayloadBytes = 0;
            if (journal == null || rootKey == null || journal.GetIntent(rootKey) == null) return null;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(ChildSetDomain);
                    WriteOperationKey(writer, rootKey);
                    var children = new Dictionary<ActorOperationKey, List<ActorOperationKey>>();
                    for (int i = 0; i < journal.Count; i++)
                    {
                        ActorOperationIntent intent = journal.GetIntent(i);
                        if (intent.Parent == null) continue;
                        if (!children.TryGetValue(intent.Parent,
                                out List<ActorOperationKey> siblings))
                        {
                            siblings = new List<ActorOperationKey>();
                            children.Add(intent.Parent, siblings);
                        }
                        siblings.Add(intent.Key);
                    }
                    var descendantKeys = new HashSet<ActorOperationKey>();
                    var pending = new Stack<ActorOperationKey>();
                    pending.Push(rootKey);
                    while (pending.Count > 0)
                    {
                        ActorOperationKey parent = pending.Pop();
                        if (!children.TryGetValue(parent, out List<ActorOperationKey> childKeys)) continue;
                        for (int i = 0; i < childKeys.Count; i++)
                            if (descendantKeys.Add(childKeys[i])) pending.Push(childKeys[i]);
                    }
                    ushort count = 0;
                    uint payloadBytes = 0;
                    for (int i = 0; i < journal.Count; i++)
                    {
                        ActorOperationIntent intent = journal.GetIntent(i);
                        if (!descendantKeys.Contains(intent.Key)) continue;
                        if (count == ushort.MaxValue || intent.PayloadLength > uint.MaxValue - payloadBytes)
                            return null;
                        count++;
                        payloadBytes += (uint)intent.PayloadLength;
                        WriteOperationKey(writer, intent.Key);
                        writer.Write(intent.GetFingerprint());
                        WriteUInt32(writer, checked((uint)intent.PayloadLength));
                    }
                    writer.Flush();
                    descendantCount = count;
                    descendantPayloadBytes = payloadBytes;
                    return Sha256(stream.ToArray());
                }
            }
            catch (Exception)
            {
                descendantCount = 0;
                descendantPayloadBytes = 0;
                return null;
            }
        }

        internal static bool IsDescendantOf(ActorOperationJournal journal,
            ActorOperationIntent candidate, ActorOperationKey ancestor)
        {
            if (journal == null || candidate == null || ancestor == null) return false;
            ActorOperationKey parent = candidate.Parent;
            int remaining = journal.Count;
            while (parent != null && remaining-- > 0)
            {
                if (parent.Equals(ancestor)) return true;
                ActorOperationIntent parentIntent = journal.GetIntent(parent);
                if (parentIntent == null) return false;
                parent = parentIntent.Parent;
            }
            return false;
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        internal static byte[] Sha256(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static bool TryEncodeBaseClaimFrame(Guid campaignId, Guid storeId,
            CampaignRevisionReference baseHead, Guid intervalId, byte[] birthDigest,
            out byte[] bytes)
        {
            bytes = null;
            if (campaignId == Guid.Empty || storeId == Guid.Empty || baseHead == null ||
                baseHead.CampaignId != campaignId || intervalId == Guid.Empty ||
                !IsDigest(birthDigest) || !CampaignLineageCodec.TryEncodeReference(baseHead,
                    out byte[] reference, out _)) return false;
            return TryFrame(BaseClaimMagic, MaximumBaseClaimBytes, writer =>
            {
                WriteGuid(writer, campaignId);
                WriteGuid(writer, storeId);
                writer.Write(reference);
                WriteGuid(writer, intervalId);
                writer.Write(birthDigest);
            }, out bytes);
        }

        private static bool TryCreateCatalogAnchorFrame(Guid anchorId, Guid intervalId,
            Guid storeId, Guid campaignId, ulong generation,
            ActiveCampaignSelectionAnchorKind kind, CampaignRevisionReference selectionAnchor,
            byte[] selectionDigest, CampaignRevisionReference baseHead, byte[] birthDigest,
            ulong sequence, byte[] snapshotDigest, Guid transactionId,
            out byte[] bytes)
        {
            bytes = null;
            if (anchorId == Guid.Empty || intervalId == Guid.Empty || storeId == Guid.Empty ||
                campaignId == Guid.Empty || generation == 0 || sequence == 0 ||
                selectionAnchor == null || selectionAnchor.CampaignId != campaignId ||
                selectionAnchor.Revision == 0 || baseHead == null || baseHead.CampaignId != campaignId ||
                !IsDigest(selectionDigest) || !IsDigest(birthDigest) || !IsDigest(snapshotDigest) ||
                (sequence == 1) != (transactionId == Guid.Empty) ||
                kind != ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    kind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                !CampaignLineageCodec.TryEncodeReference(selectionAnchor, out byte[] anchorReference, out _) ||
                !CampaignLineageCodec.TryEncodeReference(baseHead, out byte[] baseReference, out _)) return false;
            return TryFrame(CatalogMagic, MaximumCatalogAnchorBytes, writer =>
            {
                WriteGuid(writer, anchorId);
                WriteGuid(writer, intervalId);
                WriteGuid(writer, storeId);
                WriteGuid(writer, campaignId);
                WriteUInt64(writer, generation);
                writer.Write((byte)kind);
                writer.Write(anchorReference);
                writer.Write(selectionDigest);
                writer.Write(baseReference);
                writer.Write(birthDigest);
                WriteUInt64(writer, sequence);
                writer.Write(snapshotDigest);
                WriteGuid(writer, transactionId);
            }, out bytes);
        }

        private static bool TryEncodeHistoryLocator(string locator, out byte[] bytes)
        {
            bytes = null;
            if (!ActorOperationIntervalRetirementRecord.IsSafeHistoryLocator(locator)) return false;
            try
            {
                var encoding = new UTF8Encoding(false, true);
                byte[] encoded = encoding.GetBytes(locator);
                if (encoded.Length == 0 || encoded.Length > 256) return false;
                bytes = encoded;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryDecodeHistoryLocator(byte[] bytes, out string locator)
        {
            locator = null;
            if (bytes == null || bytes.Length == 0 || bytes.Length > 256) return false;
            try
            {
                string decoded = new UTF8Encoding(false, true).GetString(bytes);
                if (!ActorOperationIntervalRetirementRecord.IsSafeHistoryLocator(decoded)) return false;
                locator = decoded;
                return true;
            }
            catch (Exception) { locator = null; return false; }
        }

        private static bool TryFrame(byte[] magic, int maximumBytes,
            Action<BinaryWriter> writeBody, out byte[] bytes)
            => TryFrame(magic, Version, maximumBytes, writeBody, out bytes);

        private static bool TryFrame(byte[] magic, byte version, int maximumBytes,
            Action<BinaryWriter> writeBody, out byte[] bytes)
        {
            bytes = null;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(magic);
                    writer.Write(version);
                    writeBody(writer);
                    writer.Flush();
                    if (stream.Length > maximumBytes - DigestBytes) return false;
                    byte[] body = stream.ToArray();
                    byte[] digest = Sha256(body);
                    writer.Write(digest);
                    writer.Flush();
                    if (stream.Length > maximumBytes) return false;
                    bytes = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool TryOpenFrame(byte[] bytes, byte[] magic, int maximumBytes,
            out BinaryReader reader, out MemoryStream payloadStream)
            => TryOpenFrame(bytes, magic, Version, maximumBytes, out reader, out payloadStream);

        private static bool TryOpenFrame(byte[] bytes, byte[] magic, byte version, int maximumBytes,
            out BinaryReader reader, out MemoryStream payloadStream)
        {
            reader = null;
            payloadStream = null;
            if (bytes == null || bytes.Length < magic.Length + 1 + DigestBytes ||
                bytes.Length > maximumBytes) return false;
            byte[] frozen = (byte[])bytes.Clone();
            int digestOffset = frozen.Length - DigestBytes;
            for (int i = 0; i < magic.Length; i++) if (frozen[i] != magic[i]) return false;
            if (frozen[magic.Length] != version) return false;
            var body = new byte[digestOffset];
            Buffer.BlockCopy(frozen, 0, body, 0, body.Length);
            if (!BytesEqualAt(frozen, digestOffset, Sha256(body))) return false;
            payloadStream = new MemoryStream(frozen, magic.Length + 1,
                digestOffset - magic.Length - 1, false);
            reader = new BinaryReader(payloadStream, Encoding.UTF8, true);
            return true;
        }

        private static bool ReadReference(BinaryReader reader,
            out CampaignRevisionReference reference)
        {
            reference = null;
            byte[] bytes = new byte[CampaignLineageCodec.ReferenceSize];
            if (!ReadExactly(reader, bytes)) return false;
            return CampaignLineageCodec.TryDecodeReference(bytes, out reference, out _);
        }

        private static bool ReadOperationKey(BinaryReader reader, out ActorOperationKey key)
        {
            key = null;
            Guid campaign = ReadGuid(reader);
            ulong actor = ReadUInt64(reader);
            Guid intent = ReadGuid(reader);
            return ActorOperationKey.TryCreate(campaign, actor, intent, out key);
        }

        private static void WriteOperationKey(BinaryWriter writer, ActorOperationKey key)
        {
            WriteGuid(writer, key.OriginCampaignId);
            WriteUInt64(writer, key.ActorSteamId);
            WriteGuid(writer, key.IntentId);
        }

        private static bool ReadBytesExact(BinaryReader reader, int count, out byte[] bytes)
        {
            bytes = null;
            if (count < 0) return false;
            var candidate = new byte[count];
            if (!ReadExactly(reader, candidate)) return false;
            bytes = candidate;
            return true;
        }

        private static bool ReadExactly(BinaryReader reader, byte[] bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = reader.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0 || read > bytes.Length - offset) return false;
                offset += read;
            }
            return true;
        }

        private static void WriteGuid(BinaryWriter writer, Guid value) => writer.Write(value.ToByteArray());
        private static Guid ReadGuid(BinaryReader reader) => new Guid(ReadBytes(reader, 16));
        private static byte[] ReadBytes(BinaryReader reader, int count)
        {
            byte[] bytes = reader.ReadBytes(count);
            if (bytes.Length != count) throw new EndOfStreamException();
            return bytes;
        }
        private static ushort ReadUInt16(BinaryReader reader) => reader.ReadUInt16();
        private static uint ReadUInt32(BinaryReader reader) => reader.ReadUInt32();
        private static ulong ReadUInt64(BinaryReader reader) => reader.ReadUInt64();
        private static void WriteUInt16(BinaryWriter writer, ushort value) => writer.Write(value);
        private static void WriteUInt32(BinaryWriter writer, uint value) => writer.Write(value);
        private static void WriteUInt64(BinaryWriter writer, ulong value) => writer.Write(value);

        private static bool IsDigest(byte[] value)
        {
            if (value == null || value.Length != DigestBytes) return false;
            return HasNonzeroByte(value);
        }

        private static bool HasNonzeroByte(byte[] value)
        {
            bool any = false;
            if (value == null) return false;
            for (int i = 0; i < value.Length; i++) any |= value[i] != 0;
            return any;
        }

        private static bool BytesEqualAt(byte[] source, int offset, byte[] expected)
        {
            if (source == null || expected == null || offset < 0 || source.Length - offset != expected.Length)
                return false;
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= source[offset + i] ^ expected[i];
            return different == 0;
        }
    }
}
