using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ActorOperationIntervalLifecycleState : byte
    {
        Reserved = 1,
        BirthPending = 2,
        Initialized = 3
    }

    internal enum ActorOperationIntervalEnrollmentSourceKind : byte
    {
        LocalCommit = 1,
        ReplicaInstall = 2
    }

    /// <summary>
    /// Immutable pointer to a source transaction's separately persisted enrollment
    /// seed. A passive local anchor/install receipt may name this seed but cannot
    /// recreate it after its source transaction and seed file are gone.
    /// </summary>
    internal sealed class ActorOperationIntervalEnrollmentSeed
    {
        private readonly byte[] sourceTransactionDigest;

        internal ActorOperationIntervalEnrollmentSeed(Guid seedId, Guid storeId,
            Guid campaignId, CampaignRevisionReference reference,
            ActiveCampaignSelectionAnchorKind anchorKind,
            ActorOperationIntervalEnrollmentSourceKind sourceKind,
            Guid operationId, Guid stageId, byte[] transactionDigest)
        {
            SeedId = seedId;
            StoreId = storeId;
            CampaignId = campaignId;
            Reference = reference;
            AnchorKind = anchorKind;
            SourceKind = sourceKind;
            OperationId = operationId;
            StageId = stageId;
            sourceTransactionDigest = (byte[])transactionDigest.Clone();
        }

        internal Guid SeedId { get; }
        internal Guid StoreId { get; }
        internal Guid CampaignId { get; }
        internal CampaignRevisionReference Reference { get; }
        internal ActiveCampaignSelectionAnchorKind AnchorKind { get; }
        internal ActorOperationIntervalEnrollmentSourceKind SourceKind { get; }
        internal Guid OperationId { get; }
        internal Guid StageId { get; }
        internal byte[] GetSourceTransactionDigest() => (byte[])sourceTransactionDigest.Clone();

        internal static bool TryCreate(Guid storeId, CampaignRevisionReference reference,
            ActiveCampaignSelectionAnchorKind anchorKind,
            ActorOperationIntervalEnrollmentSourceKind sourceKind,
            Guid operationId, Guid stageId, byte[] sourceTransactionBytes,
            out ActorOperationIntervalEnrollmentSeed seed)
        {
            seed = null;
            if (storeId == Guid.Empty || reference == null || reference.CampaignId == Guid.Empty ||
                operationId == Guid.Empty || stageId == Guid.Empty || sourceTransactionBytes == null ||
                sourceTransactionBytes.Length == 0 ||
                (anchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit &&
                 anchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall) ||
                (sourceKind == ActorOperationIntervalEnrollmentSourceKind.LocalCommit) !=
                    (anchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit) ||
                sourceKind != ActorOperationIntervalEnrollmentSourceKind.LocalCommit &&
                    sourceKind != ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall)
                return false;

            // A seed can only describe the canonical source transaction that
            // was still owned by the local commit/install path when this method
            // was called. It is never constructed from a passive receipt.
            if (sourceKind == ActorOperationIntervalEnrollmentSourceKind.LocalCommit)
            {
                if (!CheckpointPublicationJournal.TryDecode(sourceTransactionBytes,
                        out CheckpointPublicationJournal publication, out _) ||
                    publication == null || !publication.Candidate.Equals(reference) ||
                    publication.OperationId != operationId || publication.StageId != stageId ||
                    !IsSupportedLocalSeedPublication(publication, reference))
                    return false;
            }
            else if (!CheckpointReplicaInstallJournalCodec.TryDecode(sourceTransactionBytes,
                         out CheckpointReplicaInstallJournal install, out _) || install == null ||
                     install.StoreId != storeId || !install.Reference.Equals(reference) ||
                     install.OperationId != operationId || install.StageId != stageId ||
                     install.ExpectedPriorHead != null)
                return false;

            byte[] transactionDigest = Hash(sourceTransactionBytes);
            Guid seedId = DeriveId(storeId, reference, anchorKind, sourceKind,
                operationId, stageId, transactionDigest);
            if (seedId == Guid.Empty) return false;
            seed = new ActorOperationIntervalEnrollmentSeed(seedId, storeId,
                reference.CampaignId, reference, anchorKind, sourceKind,
                operationId, stageId, transactionDigest);
            return true;
        }

        private static bool IsSupportedLocalSeedPublication(
            CheckpointPublicationJournal publication,
            CampaignRevisionReference reference)
        {
            if (publication == null || reference == null ||
                publication.Candidate == null || !publication.Candidate.Equals(reference) ||
                reference.Revision != 1) return false;

            CampaignRevisionReference parent = publication.ExpectedParent;
            CampaignRevisionReference observed = publication.ObservedSourceHead;
            if (parent == null)
                return !publication.IsFork && !publication.IsHistoricalFork && observed == null;

            // A new local enrollment seed belongs to a genesis or Fork
            // publication that owns this new campaign. A Continue publication
            // carries its predecessor's seed and must never mint a replacement.
            if (!publication.IsFork || parent.CampaignId == reference.CampaignId)
                return false;

            if (!publication.IsHistoricalFork)
                return observed == null;

            // Historical Fork keeps the separately admitted source head in
            // its canonical v3 journal. Decode already validates the canonical
            // frame; restate the source relation here as part of seed admission.
            return observed != null && parent.CampaignId == observed.CampaignId &&
                parent.Revision < observed.Revision;
        }

        internal static Guid DeriveId(Guid storeId, CampaignRevisionReference reference,
            ActiveCampaignSelectionAnchorKind anchorKind,
            ActorOperationIntervalEnrollmentSourceKind sourceKind,
            Guid operationId, Guid stageId, byte[] transactionDigest)
        {
            if (!CampaignLineageCodec.TryEncodeReference(reference, out byte[] encodedReference, out _))
                return Guid.Empty;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Encoding.ASCII.GetBytes("GraveyardKeeperCoop.ActorIntervalEnrollmentSeed.v1\0"));
                WriteGuid(writer, storeId);
                writer.Write(encodedReference);
                writer.Write((byte)anchorKind);
                writer.Write((byte)sourceKind);
                WriteGuid(writer, operationId);
                WriteGuid(writer, stageId);
                writer.Write(transactionDigest);
                writer.Flush();
                byte[] digest = Hash(stream.ToArray());
                var id = new byte[16];
                Buffer.BlockCopy(digest, 0, id, 0, id.Length);
                return new Guid(id);
            }
        }

        private static byte[] Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        private static void WriteGuid(BinaryWriter writer, Guid value)
            => writer.Write(value.ToByteArray());
    }

    /// <summary>
    /// Durable lifecycle required by a v3 selection. Format bytes are content
    /// evidence only; only the source-owned activation path may create Reserved.
    /// </summary>
    internal sealed class ActorOperationIntervalLifecycleRecord
    {
        private readonly byte[] anchorDigest;
        private readonly byte[] sourceSeedDigest;
        private readonly byte[] attemptDigest;
        private readonly byte[] birthDigest;
        private readonly byte[] initialAnchorDigest;
        private readonly byte[] completionDigest;

        internal ActorOperationIntervalLifecycleRecord(Guid lifecycleId,
            Guid campaignId, Guid storeId, ulong selectionGeneration,
            CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind anchorKind, byte[] ownedAnchorDigest,
            Guid sourceSeedId, byte[] ownedSourceSeedDigest,
            ActorOperationIntervalLifecycleState state, Guid initializationAttemptId,
            byte[] ownedAttemptDigest, Guid intervalId, byte[] ownedBirthDigest,
            byte[] ownedInitialAnchorDigest, byte[] ownedCompletionDigest)
        {
            LifecycleId = lifecycleId;
            CampaignId = campaignId;
            StoreId = storeId;
            SelectionGeneration = selectionGeneration;
            SelectionAnchor = selectionAnchor;
            AnchorKind = anchorKind;
            anchorDigest = Copy(ownedAnchorDigest);
            SourceSeedId = sourceSeedId;
            sourceSeedDigest = Copy(ownedSourceSeedDigest);
            State = state;
            InitializationAttemptId = initializationAttemptId;
            attemptDigest = Copy(ownedAttemptDigest);
            IntervalId = intervalId;
            birthDigest = Copy(ownedBirthDigest);
            initialAnchorDigest = Copy(ownedInitialAnchorDigest);
            completionDigest = Copy(ownedCompletionDigest);
        }

        internal Guid LifecycleId { get; }
        internal Guid CampaignId { get; }
        internal Guid StoreId { get; }
        internal ulong SelectionGeneration { get; }
        internal CampaignRevisionReference SelectionAnchor { get; }
        internal ActiveCampaignSelectionAnchorKind AnchorKind { get; }
        internal Guid SourceSeedId { get; }
        internal ActorOperationIntervalLifecycleState State { get; }
        internal Guid InitializationAttemptId { get; }
        internal Guid IntervalId { get; }
        internal byte[] GetAnchorDigest() => Copy(anchorDigest);
        internal byte[] GetSourceSeedDigest() => Copy(sourceSeedDigest);
        internal byte[] GetInitializationAttemptDigest() => Copy(attemptDigest);
        internal byte[] GetBirthDigest() => Copy(birthDigest);
        internal byte[] GetInitialAnchorDigest() => Copy(initialAnchorDigest);
        internal byte[] GetCompletionDigest() => Copy(completionDigest);

        internal static bool TryCreateReserved(ActorOperationIntervalEnrollmentSeed seed,
            ulong selectionGeneration, CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind anchorKind, byte[] anchorDigest,
            out ActorOperationIntervalLifecycleRecord record)
        {
            record = null;
            if (seed == null || selectionGeneration == 0 || selectionAnchor == null ||
                selectionAnchor.CampaignId != seed.CampaignId || anchorKind != seed.AnchorKind ||
                !IsDigest(anchorDigest)) return false;
            if (!ActorOperationIntervalLifecycleCodec.TryEncodeSeed(seed,
                    out byte[] seedBytes)) return false;
            record = new ActorOperationIntervalLifecycleRecord(seed.SeedId,
                seed.CampaignId, seed.StoreId, selectionGeneration, selectionAnchor,
                anchorKind, anchorDigest, seed.SeedId,
                ActorOperationIntervalLifecycleCodec.Hash(seedBytes),
                ActorOperationIntervalLifecycleState.Reserved, Guid.Empty, null,
                Guid.Empty, null, null, null);
            return true;
        }

        internal static bool TryCreateBirthPending(ActorOperationIntervalLifecycleRecord reserved,
            Guid attemptId, byte[] attemptDigest,
            out ActorOperationIntervalLifecycleRecord pending)
        {
            pending = null;
            if (reserved == null || reserved.State != ActorOperationIntervalLifecycleState.Reserved ||
                attemptId == Guid.Empty || !IsDigest(attemptDigest)) return false;
            pending = new ActorOperationIntervalLifecycleRecord(reserved.LifecycleId,
                reserved.CampaignId, reserved.StoreId, reserved.SelectionGeneration,
                reserved.SelectionAnchor, reserved.AnchorKind, reserved.anchorDigest,
                reserved.SourceSeedId, reserved.sourceSeedDigest,
                ActorOperationIntervalLifecycleState.BirthPending, attemptId, attemptDigest,
                Guid.Empty, null, null, null);
            return true;
        }

        internal static bool TryCreateInitialized(ActorOperationIntervalLifecycleRecord pending,
            Guid intervalId, byte[] birthDigest, byte[] initialAnchorDigest,
            byte[] completionDigest,
            out ActorOperationIntervalLifecycleRecord initialized)
        {
            initialized = null;
            if (pending == null || pending.State != ActorOperationIntervalLifecycleState.BirthPending ||
                intervalId == Guid.Empty || !IsDigest(birthDigest) ||
                !IsDigest(initialAnchorDigest) || !IsDigest(completionDigest)) return false;
            initialized = new ActorOperationIntervalLifecycleRecord(pending.LifecycleId,
                pending.CampaignId, pending.StoreId, pending.SelectionGeneration,
                pending.SelectionAnchor, pending.AnchorKind, pending.anchorDigest,
                pending.SourceSeedId, pending.sourceSeedDigest,
                ActorOperationIntervalLifecycleState.Initialized,
                pending.InitializationAttemptId, pending.attemptDigest,
                intervalId, birthDigest, initialAnchorDigest, completionDigest);
            return true;
        }

        internal bool ExactlyEquals(ActorOperationIntervalLifecycleRecord other)
        {
            if (other == null || LifecycleId != other.LifecycleId || CampaignId != other.CampaignId ||
                StoreId != other.StoreId || SelectionGeneration != other.SelectionGeneration ||
                !SelectionAnchor.Equals(other.SelectionAnchor) || AnchorKind != other.AnchorKind ||
                SourceSeedId != other.SourceSeedId || State != other.State ||
                InitializationAttemptId != other.InitializationAttemptId || IntervalId != other.IntervalId)
                return false;
            return Eq(anchorDigest, other.anchorDigest) && Eq(sourceSeedDigest, other.sourceSeedDigest) &&
                Eq(attemptDigest, other.attemptDigest) && Eq(birthDigest, other.birthDigest) &&
                Eq(initialAnchorDigest, other.initialAnchorDigest) && Eq(completionDigest, other.completionDigest);
        }

        private static byte[] Copy(byte[] bytes) => bytes == null ? null : (byte[])bytes.Clone();
        private static bool IsDigest(byte[] bytes) => bytes != null && bytes.Length == 32;
        private static bool Eq(byte[] left, byte[] right)
            => left == null ? right == null : right != null && ActiveCampaignSelectionCodec.BytesEqual(left, right);
    }

    /// <summary>Canonical bounded lifecycle/seed/intent/completion frames.</summary>
    internal static class ActorOperationIntervalLifecycleCodec
    {
        internal const int DigestBytes = 32;
        internal const int MaximumSeedBytes = 512;
        internal const int MaximumLifecycleBytes = 1024;
        internal const int MaximumBirthBytes = 4096;
        internal const int MaximumBaseClaimBytes = 512;
        internal const int MaximumCatalogAnchorBytes = 1024;
        internal const int MaximumInitializationIntentBytes = 32 * 1024;
        internal const int MaximumInitializationCompletionBytes = 512;
        private static readonly byte[] SeedMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'E' };
        private static readonly byte[] LifecycleMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'V' };
        private static readonly byte[] IntentMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'Q' };
        private static readonly byte[] CompletionMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'F' };
        private const byte Version = 1;

        internal static byte[] Hash(byte[] bytes)
        { using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes); }

        internal static bool BytesEqual(byte[] left, byte[] right) => Eq(left, right);

        internal static bool TryEncodeSeed(ActorOperationIntervalEnrollmentSeed seed,
            out byte[] bytes)
        {
            bytes = null;
            if (seed == null || !CampaignLineageCodec.TryEncodeReference(seed.Reference,
                    out byte[] reference, out _)) return false;
            return Frame(SeedMagic, MaximumSeedBytes, w =>
            {
                WriteGuid(w, seed.SeedId); WriteGuid(w, seed.StoreId); WriteGuid(w, seed.CampaignId);
                w.Write(reference); w.Write((byte)seed.AnchorKind); w.Write((byte)seed.SourceKind);
                WriteGuid(w, seed.OperationId); WriteGuid(w, seed.StageId);
                w.Write(seed.GetSourceTransactionDigest());
            }, out bytes);
        }

        internal static bool TryDecodeSeed(byte[] bytes,
            out ActorOperationIntervalEnrollmentSeed seed)
        {
            seed = null;
            if (!Open(bytes, SeedMagic, MaximumSeedBytes, out BinaryReader r, out MemoryStream s)) return false;
            using (r) using (s)
            {
                try
                {
                    Guid id = ReadGuid(r), store = ReadGuid(r), campaign = ReadGuid(r);
                    if (!ReadReference(r, out CampaignRevisionReference reference)) return false;
                    byte kind = r.ReadByte(), source = r.ReadByte();
                    Guid operation = ReadGuid(r), stage = ReadGuid(r);
                    byte[] txDigest = ReadBytes(r, DigestBytes);
                    if (s.Position != s.Length || kind < 1 || kind > 2 || source < 1 || source > 2 ||
                        txDigest == null || id == Guid.Empty || store == Guid.Empty ||
                        campaign == Guid.Empty || operation == Guid.Empty || stage == Guid.Empty ||
                        reference.CampaignId != campaign ||
                        (source == (byte)ActorOperationIntervalEnrollmentSourceKind.LocalCommit) !=
                            (kind == (byte)ActiveCampaignSelectionAnchorKind.LocalCommit)) return false;
                    // The source bytes are intentionally not recoverable from this passive frame.
                    seed = new ActorOperationIntervalEnrollmentSeed(id, store, campaign, reference,
                        (ActiveCampaignSelectionAnchorKind)kind,
                        (ActorOperationIntervalEnrollmentSourceKind)source,
                        operation, stage, txDigest);
                    if (id != ActorOperationIntervalEnrollmentSeed.DeriveId(store, reference,
                            (ActiveCampaignSelectionAnchorKind)kind,
                            (ActorOperationIntervalEnrollmentSourceKind)source,
                            operation, stage, txDigest))
                    { seed = null; return false; }
                    if (!TryEncodeSeed(seed, out byte[] canonical) || !Eq(bytes, canonical))
                    { seed = null; return false; }
                    return true;
                }
                catch (Exception) { seed = null; return false; }
            }
        }

        internal static bool TryEncodeLifecycle(ActorOperationIntervalLifecycleRecord record,
            out byte[] bytes)
        {
            bytes = null;
            if (record == null || !CampaignLineageCodec.TryEncodeReference(
                    record.SelectionAnchor, out byte[] anchor, out _)) return false;
            return Frame(LifecycleMagic, MaximumLifecycleBytes, w =>
            {
                WriteGuid(w, record.LifecycleId); WriteGuid(w, record.CampaignId);
                WriteGuid(w, record.StoreId); w.Write(record.SelectionGeneration);
                w.Write((byte)record.AnchorKind); w.Write(anchor); w.Write(record.GetAnchorDigest());
                WriteGuid(w, record.SourceSeedId); w.Write(record.GetSourceSeedDigest());
                w.Write((byte)record.State); WriteGuid(w, record.InitializationAttemptId);
                WriteOptionalDigest(w, record.GetInitializationAttemptDigest());
                WriteGuid(w, record.IntervalId); WriteOptionalDigest(w, record.GetBirthDigest());
                WriteOptionalDigest(w, record.GetInitialAnchorDigest());
                WriteOptionalDigest(w, record.GetCompletionDigest());
            }, out bytes);
        }

        internal static bool TryDecodeLifecycle(byte[] bytes,
            out ActorOperationIntervalLifecycleRecord record)
        {
            record = null;
            if (!Open(bytes, LifecycleMagic, MaximumLifecycleBytes,
                    out BinaryReader r, out MemoryStream s)) return false;
            using (r) using (s)
            {
                try
                {
                    Guid id = ReadGuid(r), campaign = ReadGuid(r), store = ReadGuid(r);
                    ulong generation = r.ReadUInt64(); byte kind = r.ReadByte();
                    if (!ReadReference(r, out CampaignRevisionReference anchor)) return false;
                    byte[] anchorDigest = ReadBytes(r, DigestBytes); Guid seedId = ReadGuid(r);
                    byte[] seedDigest = ReadBytes(r, DigestBytes); byte stateValue = r.ReadByte();
                    Guid attemptId = ReadGuid(r); byte[] attemptDigest = ReadOptionalDigest(r);
                    Guid intervalId = ReadGuid(r); byte[] birthDigest = ReadOptionalDigest(r);
                    byte[] initialAnchorDigest = ReadOptionalDigest(r);
                    byte[] completionDigest = ReadOptionalDigest(r);
                    if (s.Position != s.Length || kind < 1 || kind > 2 || stateValue < 1 || stateValue > 3 ||
                        id == Guid.Empty || campaign == Guid.Empty || store == Guid.Empty || generation == 0 ||
                        seedId != id || anchor.CampaignId != campaign || anchorDigest == null || seedDigest == null)
                        return false;
                    var state = (ActorOperationIntervalLifecycleState)stateValue;
                    if (state == ActorOperationIntervalLifecycleState.Reserved &&
                            (attemptId != Guid.Empty || attemptDigest != null || intervalId != Guid.Empty ||
                             birthDigest != null || initialAnchorDigest != null || completionDigest != null) ||
                        state == ActorOperationIntervalLifecycleState.BirthPending &&
                            (attemptId == Guid.Empty || attemptDigest == null || intervalId != Guid.Empty ||
                             birthDigest != null || initialAnchorDigest != null || completionDigest != null) ||
                        state == ActorOperationIntervalLifecycleState.Initialized &&
                            (attemptId == Guid.Empty || attemptDigest == null || intervalId == Guid.Empty ||
                             birthDigest == null || initialAnchorDigest == null || completionDigest == null))
                        return false;
                    record = new ActorOperationIntervalLifecycleRecord(id, campaign, store,
                        generation, anchor, (ActiveCampaignSelectionAnchorKind)kind,
                        anchorDigest, seedId, seedDigest, state, attemptId, attemptDigest,
                        intervalId, birthDigest, initialAnchorDigest, completionDigest);
                    if (!TryEncodeLifecycle(record, out byte[] canonical) || !Eq(bytes, canonical))
                    { record = null; return false; }
                    return true;
                }
                catch (Exception) { record = null; return false; }
            }
        }

        internal static byte[] EncodeInitializationIntent(Guid lifecycleId, Guid attemptId,
            byte[] seedDigest, byte[] selectionBytes, CampaignRevisionReference baseHead,
            Guid intervalId, Guid catalogAnchorId, Guid reservationOperationId,
            Guid reservationStageId, byte[] birthBytes, byte[] baseClaimBytes,
            byte[] initialAnchorBytes, byte[] pendingLifecycleBytes)
        {
            if (lifecycleId == Guid.Empty || attemptId == Guid.Empty || seedDigest == null ||
                seedDigest.Length != DigestBytes || selectionBytes == null ||
                selectionBytes.Length > ActiveCampaignSelectionCodec.MaximumEncodedSize ||
                baseHead == null || intervalId == Guid.Empty || catalogAnchorId == Guid.Empty ||
                reservationOperationId == Guid.Empty || reservationStageId == Guid.Empty ||
                birthBytes == null || birthBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumBirthBytes ||
                baseClaimBytes == null || baseClaimBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumBaseClaimBytes ||
                initialAnchorBytes == null || initialAnchorBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumCatalogAnchorBytes ||
                pendingLifecycleBytes == null || pendingLifecycleBytes.Length > MaximumLifecycleBytes ||
                !CampaignLineageCodec.TryEncodeReference(baseHead, out byte[] reference, out _)) return null;
            if (!Frame(IntentMagic, MaximumInitializationIntentBytes, w =>
            {
                WriteGuid(w, lifecycleId); WriteGuid(w, attemptId); w.Write(seedDigest);
                WriteSized(w, selectionBytes); w.Write(reference); WriteGuid(w, intervalId);
                WriteGuid(w, catalogAnchorId); WriteGuid(w, reservationOperationId);
                WriteGuid(w, reservationStageId); WriteSized(w, birthBytes);
                WriteSized(w, baseClaimBytes); WriteSized(w, initialAnchorBytes);
                WriteSized(w, pendingLifecycleBytes);
            }, out byte[] result)) return null;
            return result;
        }

        internal static byte[] EncodeInitializationCompletion(Guid lifecycleId,
            Guid attemptId, byte[] intentDigest, byte[] birthDigest, byte[] claimDigest,
            byte[] anchorDigest, byte[] pendingLifecycleDigest)
        {
            if (lifecycleId == Guid.Empty || attemptId == Guid.Empty ||
                !IsDigest(intentDigest) || !IsDigest(birthDigest) || !IsDigest(claimDigest) ||
                !IsDigest(anchorDigest) || !IsDigest(pendingLifecycleDigest)) return null;
            if (!Frame(CompletionMagic, MaximumInitializationCompletionBytes, w =>
            {
                WriteGuid(w, lifecycleId); WriteGuid(w, attemptId); w.Write(intentDigest);
                w.Write(birthDigest); w.Write(claimDigest); w.Write(anchorDigest);
                w.Write(pendingLifecycleDigest);
            }, out byte[] result)) return null;
            return result;
        }

        internal static byte[] ComputeInitializationAttemptDigest(Guid lifecycleId,
            Guid attemptId, byte[] seedDigest, byte[] selectionBytes,
            CampaignRevisionReference baseHead, Guid intervalId, Guid catalogAnchorId,
            Guid reservationOperationId, Guid reservationStageId, byte[] birthBytes,
            byte[] baseClaimBytes, byte[] initialAnchorBytes)
        {
            if (lifecycleId == Guid.Empty || attemptId == Guid.Empty || !IsDigest(seedDigest) ||
                selectionBytes == null || selectionBytes.Length == 0 ||
                selectionBytes.Length > ActiveCampaignSelectionCodec.MaximumEncodedSize ||
                baseHead == null || intervalId == Guid.Empty || catalogAnchorId == Guid.Empty ||
                reservationOperationId == Guid.Empty || reservationStageId == Guid.Empty ||
                birthBytes == null || birthBytes.Length == 0 ||
                birthBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumBirthBytes ||
                baseClaimBytes == null || baseClaimBytes.Length == 0 ||
                baseClaimBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumBaseClaimBytes ||
                initialAnchorBytes == null || initialAnchorBytes.Length == 0 ||
                initialAnchorBytes.Length > ActorOperationIntervalLifecycleCodec.MaximumCatalogAnchorBytes ||
                !CampaignLineageCodec.TryEncodeReference(baseHead,
                    out byte[] reference, out _)) return null;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Encoding.ASCII.GetBytes(
                    "GraveyardKeeperCoop.ActorIntervalInitializationAttempt.v1\0"));
                WriteGuid(writer, lifecycleId); WriteGuid(writer, attemptId);
                writer.Write(seedDigest); WriteSized(writer, selectionBytes); writer.Write(reference);
                WriteGuid(writer, intervalId); WriteGuid(writer, catalogAnchorId);
                WriteGuid(writer, reservationOperationId); WriteGuid(writer, reservationStageId);
                WriteSized(writer, birthBytes); WriteSized(writer, baseClaimBytes);
                WriteSized(writer, initialAnchorBytes); writer.Flush();
                return Hash(stream.ToArray());
            }
        }

        internal static bool TryDecodeInitializationCompletion(byte[] bytes,
            out Guid lifecycleId, out Guid attemptId, out byte[] intentDigest,
            out byte[] birthDigest, out byte[] claimDigest, out byte[] anchorDigest,
            out byte[] pendingLifecycleDigest)
        {
            lifecycleId = attemptId = Guid.Empty;
            intentDigest = birthDigest = claimDigest = anchorDigest = pendingLifecycleDigest = null;
            if (!Open(bytes, CompletionMagic, MaximumInitializationCompletionBytes,
                    out BinaryReader r, out MemoryStream s)) return false;
            using (r) using (s)
            {
                try
                {
                    Guid id = ReadGuid(r), attempt = ReadGuid(r);
                    byte[] intent = ReadBytes(r, DigestBytes), birth = ReadBytes(r, DigestBytes);
                    byte[] claim = ReadBytes(r, DigestBytes), anchor = ReadBytes(r, DigestBytes);
                    byte[] pending = ReadBytes(r, DigestBytes);
                    if (s.Position != s.Length || id == Guid.Empty || attempt == Guid.Empty ||
                        intent == null || birth == null || claim == null || anchor == null || pending == null ||
                        !Frame(CompletionMagic, MaximumInitializationCompletionBytes, w =>
                        {
                            WriteGuid(w, id); WriteGuid(w, attempt); w.Write(intent); w.Write(birth);
                            w.Write(claim); w.Write(anchor); w.Write(pending);
                        }, out byte[] canonical) || !Eq(bytes, canonical)) return false;
                    lifecycleId = id; attemptId = attempt; intentDigest = intent; birthDigest = birth;
                    claimDigest = claim; anchorDigest = anchor; pendingLifecycleDigest = pending;
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        internal static bool TryExtractInitializationIntent(byte[] bytes,
            out Guid lifecycleId, out Guid attemptId, out byte[] seedDigest,
            out byte[] selectionBytes, out CampaignRevisionReference baseHead,
            out Guid intervalId, out Guid catalogAnchorId, out Guid reservationOperationId,
            out Guid reservationStageId, out byte[] birthBytes, out byte[] baseClaimBytes,
            out byte[] initialAnchorBytes, out byte[] pendingLifecycleBytes)
        {
            lifecycleId = attemptId = intervalId = catalogAnchorId = reservationOperationId = reservationStageId = Guid.Empty;
            seedDigest = selectionBytes = birthBytes = baseClaimBytes = initialAnchorBytes = pendingLifecycleBytes = null;
            baseHead = null;
            if (!Open(bytes, IntentMagic, MaximumInitializationIntentBytes,
                    out BinaryReader r, out MemoryStream s)) return false;
            using (r) using (s)
            {
                try
                {
                    Guid id = ReadGuid(r), attempt = ReadGuid(r); byte[] seed = ReadBytes(r, DigestBytes);
                    byte[] selection = ReadSized(r, ActiveCampaignSelectionCodec.MaximumEncodedSize);
                    if (!ReadReference(r, out CampaignRevisionReference head)) return false;
                    Guid interval = ReadGuid(r), catalogAnchor = ReadGuid(r);
                    Guid operation = ReadGuid(r), stage = ReadGuid(r);
                    byte[] birth = ReadSized(r, ActorOperationIntervalLifecycleCodec.MaximumBirthBytes);
                    byte[] claim = ReadSized(r, ActorOperationIntervalLifecycleCodec.MaximumBaseClaimBytes);
                    byte[] anchor = ReadSized(r, ActorOperationIntervalLifecycleCodec.MaximumCatalogAnchorBytes);
                    byte[] pending = ReadSized(r, MaximumLifecycleBytes);
                    if (s.Position != s.Length || id == Guid.Empty || attempt == Guid.Empty ||
                        interval == Guid.Empty || catalogAnchor == Guid.Empty || operation == Guid.Empty ||
                        stage == Guid.Empty || seed == null || selection == null || birth == null ||
                        claim == null || anchor == null || pending == null ||
                        !Frame(IntentMagic, MaximumInitializationIntentBytes, w =>
                        {
                            WriteGuid(w, id); WriteGuid(w, attempt); w.Write(seed); WriteSized(w, selection);
                            CampaignLineageCodec.TryEncodeReference(head, out byte[] reference, out _);
                            w.Write(reference); WriteGuid(w, interval); WriteGuid(w, catalogAnchor);
                            WriteGuid(w, operation); WriteGuid(w, stage); WriteSized(w, birth);
                            WriteSized(w, claim); WriteSized(w, anchor); WriteSized(w, pending);
                        }, out byte[] canonical) || !Eq(bytes, canonical)) return false;
                    lifecycleId = id; attemptId = attempt; seedDigest = seed; selectionBytes = selection;
                    baseHead = head; intervalId = interval; catalogAnchorId = catalogAnchor;
                    reservationOperationId = operation; reservationStageId = stage;
                    birthBytes = birth; baseClaimBytes = claim; initialAnchorBytes = anchor;
                    pendingLifecycleBytes = pending;
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        private static bool Frame(byte[] magic, int maximum, Action<BinaryWriter> body,
            out byte[] bytes)
        {
            bytes = null;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(magic); writer.Write(Version); body(writer); writer.Flush();
                    byte[] prefix = stream.ToArray(); byte[] digest = Hash(prefix);
                    if (prefix.Length + digest.Length > maximum) return false;
                    var framed = new byte[prefix.Length + digest.Length];
                    Buffer.BlockCopy(prefix, 0, framed, 0, prefix.Length);
                    Buffer.BlockCopy(digest, 0, framed, prefix.Length, digest.Length);
                    bytes = framed; return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool Open(byte[] bytes, byte[] magic, int maximum,
            out BinaryReader reader, out MemoryStream stream)
        {
            reader = null; stream = null;
            if (bytes == null || bytes.Length < magic.Length + 1 + DigestBytes || bytes.Length > maximum)
                return false;
            byte[] frozen = (byte[])bytes.Clone();
            int bodyLength = frozen.Length - DigestBytes;
            for (int i = 0; i < magic.Length; i++) if (frozen[i] != magic[i]) return false;
            if (frozen[magic.Length] != Version) return false;
            byte[] expected = Hash(Slice(frozen, 0, bodyLength));
            if (!Eq(expected, Slice(frozen, bodyLength, DigestBytes))) return false;
            stream = new MemoryStream(frozen, magic.Length + 1,
                bodyLength - magic.Length - 1, false);
            reader = new BinaryReader(stream, Encoding.UTF8, true);
            return true;
        }

        private static void WriteOptionalDigest(BinaryWriter w, byte[] digest)
        {
            w.Write(digest == null ? (byte)0 : (byte)1);
            if (digest != null) w.Write(digest);
        }
        private static byte[] ReadOptionalDigest(BinaryReader r)
        {
            byte present = r.ReadByte();
            if (present == 0) return null;
            return present == 1 ? ReadBytes(r, DigestBytes) : throw new InvalidDataException();
        }
        private static void WriteSized(BinaryWriter w, byte[] bytes)
        { w.Write((ushort)bytes.Length); w.Write(bytes); }
        private static byte[] ReadSized(BinaryReader r, int max)
        {
            ushort length = r.ReadUInt16();
            if (length == 0 || length > max) return null;
            return ReadBytes(r, length);
        }
        private static byte[] ReadBytes(BinaryReader r, int length)
        {
            byte[] bytes = r.ReadBytes(length); return bytes.Length == length ? bytes : null;
        }
        private static bool ReadReference(BinaryReader r, out CampaignRevisionReference reference)
        { reference = null; byte[] bytes = ReadBytes(r, CampaignLineageCodec.ReferenceSize); return bytes != null && CampaignLineageCodec.TryDecodeReference(bytes, out reference, out _); }
        private static void WriteGuid(BinaryWriter writer, Guid value) => writer.Write(value.ToByteArray());
        private static Guid ReadGuid(BinaryReader reader) => new Guid(ReadBytes(reader, 16) ?? throw new EndOfStreamException());
        private static byte[] Slice(byte[] bytes, int start, int length)
        { var result = new byte[length]; Buffer.BlockCopy(bytes, start, result, 0, length); return result; }
        private static bool Eq(byte[] left, byte[] right) => ActiveCampaignSelectionCodec.BytesEqual(left, right);
        private static bool IsDigest(byte[] bytes) => bytes != null && bytes.Length == DigestBytes;
    }


    internal static class ActorOperationIntervalLifecycleStore
    {
        internal const string ManagedDirectoryName = "operation-interval-enrollment";
        internal const string CatalogDirectoryName = ".actor-operation-interval-catalog";
        internal const string CampaignStorageDirectoryName = "intervals";
        private const string OperationJournalDirectoryName = ".actor-operation-journals";
        internal const int MaximumUsedBytes = 512;
        internal const ulong MaximumSeedAncestryDepth = 64;

        internal static string SeedPath(string storeRoot, Guid campaignId, Guid seedId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot, ManagedDirectoryName),
                campaignId.ToString("N")), seedId.ToString("N") + ".seed");

        internal static string UsedPath(string storeRoot, Guid campaignId, Guid seedId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot, ManagedDirectoryName),
                campaignId.ToString("N")), seedId.ToString("N") + ".used");

        internal static string LifecyclePath(string catalogRoot, Guid campaignId)
            => Path.Combine(Path.Combine(catalogRoot, CatalogDirectoryName),
                campaignId.ToString("N") + ".lifecycle");

        internal static string CatalogAnchorPath(string catalogRoot, Guid campaignId)
            => Path.Combine(Path.Combine(catalogRoot, CatalogDirectoryName),
                campaignId.ToString("N") + ".active");

        internal static string CampaignStoragePath(string storeRoot, Guid campaignId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot,
                OperationJournalDirectoryName), CampaignStorageDirectoryName),
                campaignId.ToString("N"));

        internal static string LifecycleDirectoryPath(string catalogRoot)
            => Path.Combine(catalogRoot, CatalogDirectoryName);

        internal static bool TryValidateSeedSourceForCurrentHead(
            ActorOperationIntervalEnrollmentSeed seed, CheckpointCommittedSnapshot snapshot,
            string storeRoot, ICheckpointPublicationFiles files)
        {
            if (seed == null || snapshot == null || snapshot.Reference == null ||
                seed.CampaignId != snapshot.Reference.CampaignId || seed.StoreId == Guid.Empty ||
                snapshot.Manifest == null || snapshot.Reference.Revision < seed.Reference.Revision ||
                string.IsNullOrEmpty(storeRoot) || files == null) return false;
            if (seed.Reference.Equals(snapshot.Reference)) return true;
            ulong distance = snapshot.Reference.Revision - seed.Reference.Revision;
            if (distance == 0 || distance > MaximumSeedAncestryDepth) return false;

            // Delayed first birth follows only exact immutable parent references and
            // validates every transition. Missing witnesses or a chain beyond 64 hops
            // requires recovery; they never authorize a replacement seed.
            CheckpointManifest child = snapshot.Manifest;
            CampaignRevisionReference childReference = snapshot.Reference;
            for (ulong depth = 0; depth < distance; depth++)
            {
                CampaignRevisionReference parentReference = child?.Lineage?.Parent;
                CheckpointManifest parent = null;
                bool parentRead;
                if (depth == 0)
                    parentRead = snapshot.TryReadExactParentManifest(parentReference, out parent);
                else
                {
                    CheckpointTransitionWitness parentWitness = null;
                    parentRead = CheckpointTransitionWitnessStore.TryOpenExactUnderLease(
                        storeRoot, child, childReference, files, out parentWitness) &&
                        parentWitness != null && parentWitness.ParentReference != null &&
                        parentWitness.ParentReference.Equals(parentReference);
                    if (parentRead) parent = parentWitness.ParentManifest;
                }
                if (child == null || child.Lineage == null ||
                    child.Lineage.Kind != CampaignLineageKind.Continue ||
                    parentReference == null || parentReference.CampaignId != seed.CampaignId ||
                    parentReference.Revision == ulong.MaxValue ||
                    parentReference.Revision + 1 != childReference.Revision ||
                    !parentRead || parent == null ||
                    !CheckpointManifestSelection.TryValidateHistoryTransition(child,
                        parent, parentReference, out _)) return false;
                if (parentReference.Equals(seed.Reference)) return depth + 1 == distance;
                child = parent;
                childReference = parentReference;
            }
            return false;
        }

        internal static string InitializationIntentPath(string storeRoot, Guid campaignId,
            Guid lifecycleId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot, ManagedDirectoryName),
                campaignId.ToString("N")), lifecycleId.ToString("N") + ".birth-intent");

        internal static string InitializationCompletionPath(string storeRoot, Guid campaignId,
            Guid lifecycleId)
            => Path.Combine(Path.Combine(Path.Combine(storeRoot, ManagedDirectoryName),
                campaignId.ToString("N")), lifecycleId.ToString("N") + ".birth-complete");

        internal static bool TryPersistOwnedSeed(ICheckpointPublicationFiles files,
            string storeRoot, ActorOperationIntervalEnrollmentSeed seed, out byte[] seedDigest)
        {
            seedDigest = null;
            if (files == null || string.IsNullOrEmpty(storeRoot) || seed == null ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeSeed(seed, out byte[] bytes)) return false;
            string directory = Path.GetDirectoryName(SeedPath(storeRoot, seed.CampaignId, seed.SeedId));
            string path = SeedPath(storeRoot, seed.CampaignId, seed.SeedId);
            if (!EnsureDurableDirectory(files, directory)) return false;
            if (!InstallImmutableOrExact(files, path, bytes,
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes) ||
                !ReadExact(files, path, ActorOperationIntervalLifecycleCodec.MaximumSeedBytes,
                    out byte[] reopened) || !ActorOperationIntervalLifecycleCodec.TryDecodeSeed(
                    reopened, out ActorOperationIntervalEnrollmentSeed decoded) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeSeed(decoded, out byte[] canonical) ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(bytes, canonical)) return false;
            seedDigest = ActorOperationIntervalLifecycleCodec.Hash(bytes);
            return true;
        }

        internal static bool TryReadSeed(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid seedId, byte[] expectedDigest,
            out ActorOperationIntervalEnrollmentSeed seed)
        {
            seed = null;
            if (files == null || string.IsNullOrEmpty(storeRoot) || campaignId == Guid.Empty ||
                seedId == Guid.Empty || expectedDigest == null || expectedDigest.Length != 32 ||
                !ReadExact(files, SeedPath(storeRoot, campaignId, seedId),
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes, out byte[] bytes) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeSeed(bytes, out seed) ||
                seed.SeedId != seedId || seed.CampaignId != campaignId ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(
                    ActorOperationIntervalLifecycleCodec.Hash(bytes), expectedDigest))
            { seed = null; return false; }
            return true;
        }

        internal static bool TryReadLifecycle(ICheckpointPublicationFiles files,
            string catalogRoot, Guid campaignId,
            out ActorOperationIntervalLifecycleRecord lifecycle, out byte[] bytes, out bool present)
        {
            lifecycle = null; bytes = null; present = false;
            if (files == null || string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty)
                return false;
            string path = LifecyclePath(catalogRoot, campaignId);
            bool file = files.FileExists(path), directory = files.DirectoryExists(path);
            present = file || directory;
            if (!present) return true;
            if (directory || !file || !ReadExact(files, path,
                    ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes, out bytes) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(bytes, out lifecycle) ||
                lifecycle.CampaignId != campaignId)
            { lifecycle = null; bytes = null; return false; }
            return true;
        }

        internal static bool TryCreateReservedForOwnedSelection(
            ICheckpointPublicationFiles files, string catalogRoot, string storeRoot,
            ActorOperationIntervalEnrollmentSeed seed, byte[] seedDigest,
            ulong generation, byte[] proposedSelectionBytes,
            bool allowRecoverFromActiveSelectionJournal,
            out ActorOperationIntervalLifecycleRecord lifecycle)
        {
            lifecycle = null;
            if (files == null || string.IsNullOrEmpty(catalogRoot) || string.IsNullOrEmpty(storeRoot) ||
                seed == null || seedDigest == null || seedDigest.Length != 32 || generation == 0 ||
                proposedSelectionBytes == null || !ActiveCampaignSelectionCodec.TryDecode(
                    proposedSelectionBytes, out ActiveCampaignSelectionRecord selection) ||
                selection.FormatVersion < 3 || selection.InitializationLifecycleId != seed.SeedId ||
                    selection.CampaignId != seed.CampaignId || selection.StoreId != seed.StoreId ||
                selection.Generation != generation || selection.AnchorKind != seed.AnchorKind) return false;

            if (!TryReadSeed(files, storeRoot, seed.CampaignId, seed.SeedId, seedDigest,
                    out ActorOperationIntervalEnrollmentSeed persistedSeed) ||
                persistedSeed.SourceKind != seed.SourceKind ||
                persistedSeed.OperationId != seed.OperationId || persistedSeed.StageId != seed.StageId ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(
                    persistedSeed.GetSourceTransactionDigest(), seed.GetSourceTransactionDigest())) return false;
            if (!ActorOperationIntervalLifecycleRecord.TryCreateReserved(persistedSeed,
                    generation, selection.AnchorReference, selection.AnchorKind,
                    selection.GetEvidenceDigest(), out ActorOperationIntervalLifecycleRecord proposed) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(proposed,
                    out byte[] lifecycleBytes)) return false;

            string lifecyclePath = LifecyclePath(catalogRoot, seed.CampaignId);
            string usedPath = UsedPath(storeRoot, seed.CampaignId, seed.SeedId);
            byte[] usedBytes = EncodeUsedRecord(seed, generation, proposedSelectionBytes,
                seedDigest, out _);
            if (usedBytes == null || !EnsureDurableDirectory(files, Path.GetDirectoryName(lifecyclePath)) ||
                !EnsureDurableDirectory(files, Path.GetDirectoryName(usedPath))) return false;

            bool lifecyclePresent = files.FileExists(lifecyclePath) || files.DirectoryExists(lifecyclePath);
            bool usedPresent = files.FileExists(usedPath) || files.DirectoryExists(usedPath);
            if (lifecyclePresent)
            {
                if (files.DirectoryExists(lifecyclePath) ||
                    !ReadExact(files, lifecyclePath, ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes,
                        out byte[] actualLifecycle) || !ActorOperationIntervalLifecycleCodec.BytesEqual(
                        actualLifecycle, lifecycleBytes)) return false;
            }
            else
            {
                if (!allowRecoverFromActiveSelectionJournal || usedPresent ||
                    !InstallImmutable(files, lifecyclePath, lifecycleBytes)) return false;
            }
            if (usedPresent)
            {
                if (files.DirectoryExists(usedPath) || !ReadExact(files, usedPath,
                        MaximumUsedBytes, out byte[] actualUsed) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(actualUsed, usedBytes)) return false;
            }
            else if (!InstallImmutable(files, usedPath, usedBytes)) return false;

            if (!TryReadLifecycle(files, catalogRoot, seed.CampaignId,
                    out ActorOperationIntervalLifecycleRecord reopened, out byte[] finalBytes,
                    out bool finalPresent) || !finalPresent || reopened == null ||
                !reopened.ExactlyEquals(proposed) ||
                !ReadExact(files, usedPath, MaximumUsedBytes, out byte[] finalUsed) ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(finalUsed, usedBytes)) return false;
            lifecycle = reopened;
            return true;
        }

        /// <summary>
        /// True when a member's replica enrollment can follow the host to a newer
        /// checkpoint of the same campaign: the catalog lifecycle is still exactly
        /// the Reserved lifecycle of <paramref name="prior"/>, and no interval work
        /// (initialization intent or completion, interval storage, catalog anchor)
        /// was started on it, so moving it loses nothing. Read-only.
        /// </summary>
        internal static bool CanRebindReservedReplicaEnrollment(
            ICheckpointPublicationFiles files, string catalogRoot, string priorStoreRoot,
            string storeRoot, ActiveCampaignSelectionRecord prior, Guid nextSeedId)
        {
            if (files == null || string.IsNullOrEmpty(catalogRoot) ||
                string.IsNullOrEmpty(priorStoreRoot) || string.IsNullOrEmpty(storeRoot) ||
                prior == null || nextSeedId == Guid.Empty ||
                prior.InitializationLifecycleId == Guid.Empty ||
                prior.InitializationLifecycleId == nextSeedId ||
                prior.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall) return false;
            Guid campaignId = prior.CampaignId;
            if (HasStartedIntervalWork(files, catalogRoot, priorStoreRoot, storeRoot,
                    campaignId, prior.InitializationLifecycleId, nextSeedId)) return false;
            return TryReadLifecycle(files, catalogRoot, campaignId,
                    out ActorOperationIntervalLifecycleRecord current, out _, out bool present) &&
                present && IsExactReservedLifecycleOf(current, prior);
        }

        /// <summary>
        /// Moves a member's replica enrollment to the host's newer checkpoint: the
        /// catalog lifecycle of <paramref name="prior"/>, still Reserved with no
        /// interval work, becomes the Reserved lifecycle of the proposed selection,
        /// and the proposed seed is marked used. Runs after the proposed selection
        /// record is written, under its selection journal. A lifecycle that was
        /// already moved is accepted, so journal recovery can finish an
        /// interrupted move.
        /// </summary>
        internal static bool TryRebindReservedReplicaEnrollment(
            ICheckpointPublicationFiles files, string catalogRoot, string priorStoreRoot,
            string storeRoot, ActiveCampaignSelectionRecord prior,
            byte[] proposedSelectionBytes, out ActorOperationIntervalLifecycleRecord lifecycle)
        {
            lifecycle = null;
            if (files == null || string.IsNullOrEmpty(catalogRoot) ||
                string.IsNullOrEmpty(priorStoreRoot) || string.IsNullOrEmpty(storeRoot) ||
                prior == null || proposedSelectionBytes == null ||
                !ActiveCampaignSelectionCodec.TryDecode(proposedSelectionBytes,
                    out ActiveCampaignSelectionRecord selection) || selection == null ||
                selection.FormatVersion != ActiveCampaignSelectionCodec.ActivationFormatVersion ||
                prior.FormatVersion != ActiveCampaignSelectionCodec.ActivationFormatVersion ||
                selection.InitializationLifecycleId == Guid.Empty ||
                prior.InitializationLifecycleId == Guid.Empty ||
                selection.InitializationLifecycleId == prior.InitializationLifecycleId ||
                selection.CampaignId != prior.CampaignId || selection.StoreId == prior.StoreId ||
                selection.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                prior.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                prior.Generation == ulong.MaxValue ||
                selection.Generation != prior.Generation + 1UL) return false;

            Guid campaignId = selection.CampaignId;
            Guid seedId = selection.InitializationLifecycleId;
            if (!ReadExact(files, SeedPath(storeRoot, campaignId, seedId),
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes, out byte[] seedBytes))
                return false;
            byte[] seedDigest = ActorOperationIntervalLifecycleCodec.Hash(seedBytes);
            if (!TryReadSeed(files, storeRoot, campaignId, seedId, seedDigest,
                    out ActorOperationIntervalEnrollmentSeed seed) || seed == null ||
                seed.StoreId != selection.StoreId ||
                seed.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                seed.SourceKind != ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall ||
                !ActorOperationIntervalLifecycleRecord.TryCreateReserved(seed,
                    selection.Generation, selection.AnchorReference, selection.AnchorKind,
                    selection.GetEvidenceDigest(), out ActorOperationIntervalLifecycleRecord proposed) ||
                !ActorOperationIntervalLifecycleCodec.TryEncodeLifecycle(proposed,
                    out byte[] lifecycleBytes)) return false;

            string lifecyclePath = LifecyclePath(catalogRoot, campaignId);
            string usedPath = UsedPath(storeRoot, campaignId, seedId);
            byte[] usedBytes = EncodeUsedRecord(seed, selection.Generation,
                proposedSelectionBytes, seedDigest, out _);
            if (usedBytes == null ||
                !EnsureDurableDirectory(files, Path.GetDirectoryName(usedPath)) ||
                HasStartedIntervalWork(files, catalogRoot, priorStoreRoot, storeRoot,
                    campaignId, prior.InitializationLifecycleId, seedId) ||
                !TryReadLifecycle(files, catalogRoot, campaignId,
                    out ActorOperationIntervalLifecycleRecord current, out byte[] currentBytes,
                    out bool present) || !present || current == null) return false;

            if (!ActorOperationIntervalLifecycleCodec.BytesEqual(currentBytes, lifecycleBytes))
            {
                if (!IsExactReservedLifecycleOf(current, prior) ||
                    !ReplaceExactLifecycle(files, lifecyclePath, currentBytes, lifecycleBytes))
                    return false;
            }
            if (!InstallImmutableOrExact(files, usedPath, usedBytes, MaximumUsedBytes)) return false;

            if (!TryReadLifecycle(files, catalogRoot, campaignId,
                    out ActorOperationIntervalLifecycleRecord reopened, out _,
                    out bool finalPresent) || !finalPresent || reopened == null ||
                !reopened.ExactlyEquals(proposed) ||
                !ReadExact(files, usedPath, MaximumUsedBytes, out byte[] finalUsed) ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(finalUsed, usedBytes)) return false;
            lifecycle = reopened;
            return true;
        }

        private static bool IsExactReservedLifecycleOf(
            ActorOperationIntervalLifecycleRecord lifecycle, ActiveCampaignSelectionRecord selection)
            => lifecycle != null && selection != null &&
                lifecycle.State == ActorOperationIntervalLifecycleState.Reserved &&
                lifecycle.LifecycleId == selection.InitializationLifecycleId &&
                lifecycle.SourceSeedId == selection.InitializationLifecycleId &&
                lifecycle.CampaignId == selection.CampaignId &&
                lifecycle.StoreId == selection.StoreId &&
                lifecycle.SelectionGeneration == selection.Generation &&
                lifecycle.AnchorKind == selection.AnchorKind &&
                lifecycle.SelectionAnchor != null &&
                lifecycle.SelectionAnchor.Equals(selection.AnchorReference) &&
                ActorOperationIntervalLifecycleCodec.BytesEqual(lifecycle.GetAnchorDigest(),
                    selection.GetEvidenceDigest());

        private static bool HasStartedIntervalWork(ICheckpointPublicationFiles files,
            string catalogRoot, string priorStoreRoot, string storeRoot, Guid campaignId,
            Guid priorLifecycleId, Guid nextSeedId)
        {
            return PathPresent(files, CatalogAnchorPath(catalogRoot, campaignId)) ||
                PathPresent(files, CampaignStoragePath(priorStoreRoot, campaignId)) ||
                PathPresent(files, CampaignStoragePath(storeRoot, campaignId)) ||
                PathPresent(files, InitializationIntentPath(priorStoreRoot, campaignId, priorLifecycleId)) ||
                PathPresent(files, InitializationCompletionPath(priorStoreRoot, campaignId, priorLifecycleId)) ||
                PathPresent(files, InitializationIntentPath(storeRoot, campaignId, nextSeedId)) ||
                PathPresent(files, InitializationCompletionPath(storeRoot, campaignId, nextSeedId));
        }

        private static bool PathPresent(ICheckpointPublicationFiles files, string path)
        {
            try { return files.FileExists(path) || files.DirectoryExists(path); }
            catch (Exception) { return true; }
        }

        // Replaces one lifecycle file whose bytes are still exactly prior.
        private static bool ReplaceExactLifecycle(ICheckpointPublicationFiles files,
            string path, byte[] prior, byte[] next)
        {
            int maximum = ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes;
            string temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
            bool replaced = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(next, 0, next.Length); stream.Flush(); files.FlushToDisk(stream);
                }
                if (!ReadExact(files, temporary, next.Length, out byte[] staged) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(next, staged) ||
                    !ReadExact(files, path, maximum, out byte[] still) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(still, prior)) return false;
                CheckpointPublicationStore.NoteDurableWrite();
                try { files.Replace(temporary, path); replaced = true; }
                finally { CheckpointPublicationStore.NoteDurableWrite(); }
                return ReadExact(files, path, maximum, out byte[] installed) &&
                    ActorOperationIntervalLifecycleCodec.BytesEqual(next, installed);
            }
            catch (Exception) { return false; }
            finally
            {
                // A staged copy that never replaced the lifecycle is not evidence.
                if (!replaced)
                {
                    try { if (files.FileExists(temporary)) files.Delete(temporary); }
                    catch (Exception) { }
                }
            }
        }

        internal static bool TryReadUsedRecord(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid seedId, byte[] expectedSelectionBytes)
        {
            if (files == null || campaignId == Guid.Empty || seedId == Guid.Empty ||
                expectedSelectionBytes == null || !ActiveCampaignSelectionCodec.TryDecode(
                    expectedSelectionBytes, out ActiveCampaignSelectionRecord expectedSelection) ||
                expectedSelection.CampaignId != campaignId) return false;
            string path = UsedPath(storeRoot, campaignId, seedId);
            if (!ReadExact(files, path, MaximumUsedBytes, out byte[] bytes) ||
                !TryDecodeUsedRecord(bytes, out Guid decodedSeed, out Guid decodedCampaign,
                    out Guid decodedStore, out ulong decodedGeneration, out byte[] seedDigest,
                    out byte[] selectionDigest) || decodedSeed != seedId || decodedCampaign != campaignId ||
                decodedStore != expectedSelection.StoreId ||
                decodedGeneration != expectedSelection.Generation ||
                !ActorOperationIntervalLifecycleCodec.BytesEqual(selectionDigest,
                    ActiveCampaignSelectionCodec.Digest(expectedSelectionBytes)) ||
                !TryReadSeed(files, storeRoot, campaignId, seedId, seedDigest,
                    out ActorOperationIntervalEnrollmentSeed _)) return false;
            return true;
        }

        /// <summary>
        /// Callback-free final fence for selection activation/recovery. The adapter
        /// checks above establish semantic custody; this direct read catches files
        /// removed by the final adapter callback before the caller retires selection
        /// intent or reports the selected disposition.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool TryVerifySelectionObligationPhysical(string catalogRoot,
            string storeRoot, ActiveCampaignSelectionRecord selection,
            byte[] expectedSelectionBytes, CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease)
        {
            if (string.IsNullOrEmpty(catalogRoot) || string.IsNullOrEmpty(storeRoot) ||
                selection == null || expectedSelectionBytes == null ||
                selection.InitializationLifecycleId == Guid.Empty ||
                catalogLease == null || !catalogLease.IsHeldFor(catalogRoot) ||
                storeLease == null || !storeLease.IsHeldFor(storeRoot) ||
                !ActiveCampaignSelectionCodec.TryDecode(expectedSelectionBytes,
                    out ActiveCampaignSelectionRecord decodedSelection) ||
                !decodedSelection.ExactlyEquals(selection) ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out string managedRoot, out Guid storeId) ||
                storeId != selection.StoreId ||
                !string.Equals(Path.GetFullPath(managedRoot), Path.GetFullPath(catalogRoot),
                    StringComparison.Ordinal)) return false;

            string selectionPath = Path.Combine(Path.Combine(catalogRoot,
                ActiveCampaignSelectionStore.ManagedDirectoryName),
                selection.CampaignId.ToString("N") + ".selection");
            string lifecyclePath = LifecyclePath(catalogRoot, selection.CampaignId);
            string seedPath = SeedPath(storeRoot, selection.CampaignId,
                selection.InitializationLifecycleId);
            string usedPath = UsedPath(storeRoot, selection.CampaignId,
                selection.InitializationLifecycleId);
            string intentPath = InitializationIntentPath(storeRoot,
                selection.CampaignId, selection.InitializationLifecycleId);
            string completionPath = InitializationCompletionPath(storeRoot,
                selection.CampaignId, selection.InitializationLifecycleId);
            string[] directories =
            {
                Path.GetDirectoryName(selectionPath),
                Path.GetDirectoryName(lifecyclePath),
                Path.GetDirectoryName(seedPath),
                Path.GetDirectoryName(usedPath),
                Path.GetDirectoryName(intentPath),
                Path.GetDirectoryName(completionPath)
            };
            var evidence = new List<CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence>();
            var seen = new HashSet<string>(Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            for (int i = 0; i < directories.Length; i++)
            {
                if (string.IsNullOrEmpty(directories[i])) return false;
                string full = Path.GetFullPath(directories[i]);
                if (!seen.Add(full)) continue;
                if (!CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                        full, out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence captured))
                    return false;
                evidence.Add(captured);
            }

            // Keep every callback-capable marker check before the direct physical
            // pass. A callback that changes a record, directory identity, or held
            // owner is caught below without another callback opportunity.
            for (int i = 0; i < evidence.Count; i++)
                if (!CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                        evidence[i].Path)) return false;

            if (!TryReadPhysicalExact(selectionPath,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize,
                    expectedSelectionBytes.Length, out byte[] actualSelection) ||
                !ActiveCampaignSelectionCodec.BytesEqual(actualSelection, expectedSelectionBytes))
                return false;
            if (!TryReadPhysicalExact(lifecyclePath,
                    ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes, 0,
                    out byte[] lifecycleBytes)) return false;
            if (!ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(lifecycleBytes,
                    out ActorOperationIntervalLifecycleRecord lifecycle) ||
                lifecycle.LifecycleId != selection.InitializationLifecycleId ||
                lifecycle.CampaignId != selection.CampaignId ||
                lifecycle.StoreId != selection.StoreId ||
                lifecycle.SelectionGeneration != selection.Generation ||
                lifecycle.AnchorKind != selection.AnchorKind ||
                !lifecycle.SelectionAnchor.Equals(selection.AnchorReference) ||
                !ActiveCampaignSelectionCodec.BytesEqual(lifecycle.GetAnchorDigest(),
                    selection.GetEvidenceDigest())) return false;
            if (!TryReadPhysicalExact(seedPath,
                    ActorOperationIntervalLifecycleCodec.MaximumSeedBytes, 0,
                    out byte[] seedBytes)) return false;
            if (!ActorOperationIntervalLifecycleCodec.TryDecodeSeed(seedBytes,
                    out ActorOperationIntervalEnrollmentSeed seed) ||
                seed.SeedId != lifecycle.SourceSeedId ||
                seed.SeedId != selection.InitializationLifecycleId ||
                seed.StoreId != selection.StoreId || seed.CampaignId != selection.CampaignId ||
                !ActiveCampaignSelectionCodec.BytesEqual(
                    ActorOperationIntervalLifecycleCodec.Hash(seedBytes),
                    lifecycle.GetSourceSeedDigest())) return false;
            if (!TryReadPhysicalExact(usedPath, MaximumUsedBytes, 0, out byte[] usedBytes) ||
                !TryDecodeUsedRecord(usedBytes, out Guid usedSeedId,
                    out Guid usedCampaign, out Guid usedStore, out ulong usedGeneration,
                    out byte[] usedSeedDigest, out byte[] usedSelectionDigest) ||
                usedSeedId != seed.SeedId || usedCampaign != selection.CampaignId ||
                usedStore != selection.StoreId || usedGeneration != selection.Generation ||
                !ActiveCampaignSelectionCodec.BytesEqual(usedSeedDigest,
                    ActorOperationIntervalLifecycleCodec.Hash(seedBytes)) ||
                !ActiveCampaignSelectionCodec.BytesEqual(usedSelectionDigest,
                    ActiveCampaignSelectionCodec.Digest(expectedSelectionBytes)) ||
                !HasNoPhysicalPendingNamespace(lifecyclePath) ||
                !HasNoPhysicalPendingNamespace(seedPath) ||
                !HasNoPhysicalPendingNamespace(usedPath) ||
                !HasNoPhysicalPendingNamespace(intentPath) ||
                !HasNoPhysicalPendingNamespace(completionPath)) return false;

            for (int i = 0; i < evidence.Count; i++)
                if (!CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                        evidence[i])) return false;
            return catalogLease.IsHeldFor(catalogRoot) &&
                storeLease.IsHeldFor(storeRoot);
        }

        private static bool TryReadPhysicalExact(string path, int maximumBytes,
            int exactBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (string.IsNullOrEmpty(path) || maximumBytes <= 0 ||
                    exactBytes < 0 || exactBytes > maximumBytes ||
                    !File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    long length = stream.Length;
                    if (length <= 0 || length > maximumBytes ||
                        exactBytes != 0 && length != exactBytes) return false;
                    byte[] read = new byte[(int)length];
                    int offset = 0;
                    while (offset < read.Length)
                    {
                        int count = stream.Read(read, offset, read.Length - offset);
                        if (count <= 0 || count > read.Length - offset) return false;
                        offset += count;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = read;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool HasNoPhysicalPendingNamespace(string canonicalPath)
        {
            try
            {
                string directory = Path.GetDirectoryName(Path.GetFullPath(canonicalPath));
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return true;
                FileAttributes attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    return false;
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                           directory, Path.GetFileName(canonicalPath) + ".pending*").GetEnumerator())
                    return !entries.MoveNext();
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception) { return false; }
        }

        internal static byte[] EncodeUsedRecord(ActorOperationIntervalEnrollmentSeed seed,
            ulong generation, byte[] selectionBytes, byte[] seedDigest, out byte[] digest)
        {
            digest = null;
            if (seed == null || generation == 0 || selectionBytes == null || seedDigest == null ||
                seedDigest.Length != 32) return null;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(new byte[] { (byte)'G', (byte)'K', (byte)'I', (byte)'U' });
                writer.Write((byte)1); writer.Write(seed.SeedId.ToByteArray());
                writer.Write(seed.CampaignId.ToByteArray()); writer.Write(seed.StoreId.ToByteArray());
                writer.Write(generation); writer.Write(seedDigest);
                writer.Write(ActiveCampaignSelectionCodec.Digest(selectionBytes));
                writer.Flush(); byte[] body = stream.ToArray(); digest = ActorOperationIntervalLifecycleCodec.Hash(body);
                byte[] result = new byte[body.Length + digest.Length];
                Buffer.BlockCopy(body, 0, result, 0, body.Length);
                Buffer.BlockCopy(digest, 0, result, body.Length, digest.Length);
                return result;
            }
        }

        private static bool TryDecodeUsedRecord(byte[] bytes, out Guid seedId,
            out Guid campaignId, out Guid storeId, out ulong generation,
            out byte[] seedDigest, out byte[] selectionDigest)
        {
            seedId = campaignId = storeId = Guid.Empty;
            generation = 0; seedDigest = selectionDigest = null;
            if (bytes == null || bytes.Length != 4 + 1 + 16 + 16 + 16 + 8 + 32 + 32 + 32 ||
                bytes[0] != 'G' || bytes[1] != 'K' || bytes[2] != 'I' || bytes[3] != 'U' ||
                bytes[4] != 1) return false;
            int bodyLength = bytes.Length - 32;
            byte[] body = new byte[bodyLength]; Buffer.BlockCopy(bytes, 0, body, 0, bodyLength);
            byte[] digest = ActorOperationIntervalLifecycleCodec.Hash(body);
            byte[] stored = new byte[32]; Buffer.BlockCopy(bytes, bodyLength, stored, 0, 32);
            if (!ActorOperationIntervalLifecycleCodec.BytesEqual(digest, stored)) return false;
            seedId = new Guid(ReadGuid(bytes, 5)); campaignId = new Guid(ReadGuid(bytes, 21));
            storeId = new Guid(ReadGuid(bytes, 37)); generation = BitConverter.ToUInt64(bytes, 53);
            seedDigest = new byte[32]; Buffer.BlockCopy(bytes, 61, seedDigest, 0, 32);
            selectionDigest = new byte[32]; Buffer.BlockCopy(bytes, 93, selectionDigest, 0, 32);
            return seedId != Guid.Empty && campaignId != Guid.Empty && storeId != Guid.Empty &&
                generation != 0;
        }

        private static byte[] ReadGuid(byte[] bytes, int offset)
        {
            var value = new byte[16];
            Buffer.BlockCopy(bytes, offset, value, 0, value.Length);
            return value;
        }

        internal static bool TryWriteInitializedTransition(
            ActorOperationIntervalStore.WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter,
            string lifecyclePath, byte[] priorBytes, byte[] nextBytes)
        {
            ICheckpointPublicationFiles files = session?.Files;
            if (files == null || string.IsNullOrEmpty(lifecyclePath) || priorBytes == null ||
                lease == null || originalWriter == null ||
                !ReferenceEquals(lease.Files, files) ||
                !string.Equals(Path.GetFullPath(session.CatalogRoot),
                    Path.GetFullPath(lease.CatalogRoot), StringComparison.Ordinal) ||
                !string.Equals(Path.GetFullPath(session.StoreRoot),
                    Path.GetFullPath(lease.StoreRoot), StringComparison.Ordinal) ||
                session.CampaignId != lease.CampaignId || session.StoreId != lease.StoreId ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !lease.IsCurrentForInitializedInterval() ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !lease.IsLeaseCustodyCurrent() ||
                nextBytes == null || !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(
                    priorBytes, out ActorOperationIntervalLifecycleRecord prior) ||
                !ActorOperationIntervalLifecycleCodec.TryDecodeLifecycle(nextBytes,
                    out ActorOperationIntervalLifecycleRecord next) ||
                prior.LifecycleId != next.LifecycleId || prior.CampaignId != next.CampaignId ||
                prior.StoreId != next.StoreId || prior.SelectionGeneration != next.SelectionGeneration ||
                prior.State == ActorOperationIntervalLifecycleState.Initialized ||
                (prior.State == ActorOperationIntervalLifecycleState.Reserved &&
                    next.State != ActorOperationIntervalLifecycleState.BirthPending) ||
                (prior.State == ActorOperationIntervalLifecycleState.BirthPending &&
                    next.State != ActorOperationIntervalLifecycleState.Initialized) ||
                !ReadExact(files, lifecyclePath, ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes,
                    out byte[] current) || !ActorOperationIntervalLifecycleCodec.BytesEqual(current, priorBytes) ||
                !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                !lease.IsLeaseCustodyCurrent()) return false;
            return ReplaceExactForInitializedTransition(files, lifecyclePath, priorBytes,
                nextBytes, ActorOperationIntervalLifecycleCodec.MaximumLifecycleBytes,
                session, lease, originalWriter);
        }

        internal static bool TryReadCompletion(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid lifecycleId,
            out byte[] bytes, out bool present)
        {
            bytes = null; present = false;
            if (files == null || string.IsNullOrEmpty(storeRoot) || campaignId == Guid.Empty ||
                lifecycleId == Guid.Empty) return false;
            string path = InitializationCompletionPath(storeRoot, campaignId, lifecycleId);
            present = files.FileExists(path) || files.DirectoryExists(path);
            if (!present) return true;
            return !files.DirectoryExists(path) && ReadExact(files, path,
                ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes,
                out bytes);
        }

        internal static bool TryInstallCompletion(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid lifecycleId, byte[] completionBytes)
        {
            if (files == null || completionBytes == null ||
                !EnsureDurableDirectory(files, Path.GetDirectoryName(
                    InitializationCompletionPath(storeRoot, campaignId, lifecycleId)))) return false;
            return InstallImmutableOrExact(files,
                InitializationCompletionPath(storeRoot, campaignId, lifecycleId), completionBytes,
                ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes);
        }

        internal static bool TryReadInitializationIntent(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid lifecycleId,
            out byte[] bytes, out bool present)
        {
            bytes = null; present = false;
            if (files == null) return false;
            string path = InitializationIntentPath(storeRoot, campaignId, lifecycleId);
            present = files.FileExists(path) || files.DirectoryExists(path);
            if (!present) return true;
            return !files.DirectoryExists(path) && ReadExact(files, path,
                ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes, out bytes);
        }

        internal static bool TryInstallInitializationIntent(ICheckpointPublicationFiles files,
            string storeRoot, Guid campaignId, Guid lifecycleId, byte[] intentBytes)
        {
            if (files == null || intentBytes == null ||
                !EnsureDurableDirectory(files, Path.GetDirectoryName(
                    InitializationIntentPath(storeRoot, campaignId, lifecycleId)))) return false;
            return InstallImmutableOrExact(files,
                InitializationIntentPath(storeRoot, campaignId, lifecycleId), intentBytes,
                ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes);
        }

        internal static bool TryValidateEnrollmentSeedInventory(string enrollmentRoot,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(enrollmentRoot) || files == null) return false;
            try
            {
                string root = Path.GetFullPath(enrollmentRoot);
                FileAttributes rootAttributes = File.GetAttributes(root);
                if ((rootAttributes & FileAttributes.Directory) == 0 ||
                    (rootAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(root) ||
                    !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        Path.GetDirectoryName(root), out _, out Guid storeId) || storeId == Guid.Empty)
                    return false;

                string[] campaigns = Directory.GetFileSystemEntries(root);
                if (campaigns == null || campaigns.Length > 256) return false;
                var seenCampaigns = new HashSet<Guid>();
                var seedDigests = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var usedReferences = new List<Tuple<string, Guid, Guid, ulong, byte[]>>();
                long totalBytes = 0;
                for (int i = 0; i < campaigns.Length; i++)
                {
                    string campaignPath = campaigns[i];
                    string campaignName = Path.GetFileName(campaignPath);
                    if (!Guid.TryParseExact(campaignName, "N", out Guid campaignId) ||
                        !string.Equals(campaignName, campaignId.ToString("N"), StringComparison.Ordinal) ||
                        !seenCampaigns.Add(campaignId)) return false;
                    FileAttributes directoryAttributes = File.GetAttributes(campaignPath);
                    if ((directoryAttributes & FileAttributes.Directory) == 0 ||
                        (directoryAttributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                        !CheckpointPublicationDurability.ValidateExistingDirectory(campaignPath)) return false;
                    string[] records = Directory.GetFileSystemEntries(campaignPath);
                    if (records == null || records.Length > 1024) return false;
                    var seedIds = new HashSet<Guid>();
                    var usedIds = new HashSet<Guid>();
                    for (int j = 0; j < records.Length; j++)
                    {
                        string path = records[j];
                        string name = Path.GetFileName(path);
                        if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                        FileAttributes attributes = File.GetAttributes(path);
                        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                                FileAttributes.Device)) != 0) return false;
                        string[] parts = name.Split('.');
                        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out Guid recordId) ||
                            !string.Equals(parts[0], recordId.ToString("N"), StringComparison.Ordinal) ||
                            recordId == Guid.Empty) return false;
                        int maximum = parts[1] == "seed" ? ActorOperationIntervalLifecycleCodec.MaximumSeedBytes
                            : parts[1] == "used" ? MaximumUsedBytes
                            : parts[1] == "birth-intent" ? ActorOperationIntervalLifecycleCodec.MaximumInitializationIntentBytes
                            : parts[1] == "birth-complete" ? ActorOperationIntervalLifecycleCodec.MaximumInitializationCompletionBytes
                            : 0;
                        if (maximum == 0 || !ReadExact(files, path, maximum, out byte[] bytes)) return false;
                        totalBytes = checked(totalBytes + bytes.Length);
                        if (totalBytes > 16L * 1024L * 1024L) return false;
                        if (parts[1] == "seed")
                        {
                            if (!ActorOperationIntervalLifecycleCodec.TryDecodeSeed(bytes,
                                    out ActorOperationIntervalEnrollmentSeed seed) ||
                                seed.SeedId != recordId || seed.CampaignId != campaignId ||
                                seed.StoreId != storeId || !seedIds.Add(recordId)) return false;
                            seedDigests.Add(campaignName + "/" + parts[0],
                                ActorOperationIntervalLifecycleCodec.Hash(bytes));
                        }
                        else if (parts[1] == "used")
                        {
                            if (!TryDecodeUsedRecord(bytes, out Guid seedId, out Guid usedCampaign,
                                    out Guid usedStore, out ulong generation, out byte[] seedDigest,
                                    out byte[] selectionDigest) || seedId != recordId ||
                                usedCampaign != campaignId || usedStore != storeId || generation == 0 ||
                                selectionDigest == null || !usedIds.Add(recordId)) return false;
                            usedReferences.Add(Tuple.Create(campaignName + "/" + parts[0],
                                seedId, usedCampaign, generation, seedDigest));
                        }
                        else if (parts[1] == "birth-intent")
                        {
                            if (!ActorOperationIntervalLifecycleCodec.TryExtractInitializationIntent(
                                    bytes, out Guid lifecycleId, out _, out _, out _, out _, out _,
                                    out _, out _, out _, out _, out _, out _, out _) ||
                                lifecycleId != recordId) return false;
                        }
                        else if (!ActorOperationIntervalLifecycleCodec.TryDecodeInitializationCompletion(
                                     bytes, out Guid lifecycleId, out _, out _, out _, out _, out _, out _) ||
                                 lifecycleId != recordId) return false;
                    }
                    foreach (Guid usedId in usedIds)
                    {
                        string key = campaignName + "/" + usedId.ToString("N");
                        if (!seedIds.Contains(usedId) || !seedDigests.ContainsKey(key)) return false;
                    }
                    foreach (Guid seedId in seedIds)
                        if (usedIds.Contains(seedId) != files.FileExists(UsedPath(
                                Path.GetDirectoryName(root), campaignId, seedId))) return false;
                }
                for (int i = 0; i < usedReferences.Count; i++)
                {
                    Tuple<string, Guid, Guid, ulong, byte[]> used = usedReferences[i];
                    if (!seedDigests.TryGetValue(used.Item1, out byte[] digest) ||
                        !ActorOperationIntervalLifecycleCodec.BytesEqual(digest, used.Item5)) return false;
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool EnsureDurableDirectory(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return false;
                string full = Path.GetFullPath(path);
                if (!Directory.Exists(full))
                {
                    if (File.Exists(full)) return false;
                    string parent = Path.GetDirectoryName(full);
                    if (string.IsNullOrEmpty(parent) || !EnsureDurableDirectory(files, parent)) return false;
                    files.CreateDirectory(full);
                }
                FileAttributes attributes = File.GetAttributes(full);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(full);
            }
            catch (Exception) { return false; }
        }

        internal static bool InstallImmutableOrExact(ICheckpointPublicationFiles files,
            string path, byte[] bytes, int maximum)
        {
            if (files == null || string.IsNullOrEmpty(path) || bytes == null || bytes.Length == 0 ||
                bytes.Length > maximum) return false;
            bool file = files.FileExists(path), directory = files.DirectoryExists(path);
            if (directory) return false;
            if (file) return ReadExact(files, path, maximum, out byte[] existing) &&
                ActorOperationIntervalLifecycleCodec.BytesEqual(existing, bytes);
            return InstallImmutable(files, path, bytes);
        }

        internal static bool InstallImmutable(ICheckpointPublicationFiles files,
            string path, byte[] bytes)
        {
            if (files == null || string.IsNullOrEmpty(path) || bytes == null || bytes.Length == 0 ||
                files.FileExists(path) || files.DirectoryExists(path)) return false;
            string temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length); stream.Flush(); files.FlushToDisk(stream);
                }
                if (!ReadExact(files, temporary, bytes.Length, out byte[] staged) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(bytes, staged) ||
                    files.FileExists(path) || files.DirectoryExists(path)) return false;
                files.Move(temporary, path);
                return ReadExact(files, path, bytes.Length, out byte[] installed) &&
                    ActorOperationIntervalLifecycleCodec.BytesEqual(bytes, installed);
            }
            catch (Exception) { return false; }
        }

        private static bool ReplaceExactForInitializedTransition(
            ICheckpointPublicationFiles files, string path, byte[] prior, byte[] next,
            int maximum, ActorOperationIntervalStore.WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter)
        {
            if (files == null || session == null || lease == null || originalWriter == null)
                return false;
            // A transition written for a crash-cut temporary can never be the next
            // lifecycle; move it aside rather than refusing every later start.
            ActorOperationIntervalStore.QuarantineTornPendingSiblings(files,
                session.StoreRoot, path, next, maximum, abandonedAttempt: false);
            string directory = Path.GetDirectoryName(path);
            string fileName = Path.GetFileName(path);
            string prefix = fileName + ".pending";
            string exactPrefix = fileName + ".pending-";
            string existingTemporary = null;
            try
            {
                string[] entries = files.ListFiles(directory);
                if (entries == null) return false;
                // This directory is shared by all campaigns. Bound only the
                // pending namespace for this lifecycle; ordinary records from
                // other campaigns do not consume its one-pending allowance.
                int pendingCount = 0;
                for (int i = 0; i < entries.Length; i++)
                {
                    string name = Path.GetFileName(entries[i]);
                    if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    if (!name.StartsWith(exactPrefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(name.Substring(exactPrefix.Length), "N", out _))
                        return false;
                    if (++pendingCount > 1) return false;
                    existingTemporary = Path.Combine(directory, name);
                }
                string temporary = existingTemporary;
                if (temporary != null)
                {
                    if (!ReadExact(files, temporary, maximum, out byte[] staged) ||
                        !ActorOperationIntervalLifecycleCodec.BytesEqual(next, staged) ||
                        !TryRedurablePendingTransition(files, path, temporary, next,
                            maximum, session, lease, originalWriter)) return false;
                }
                else
                {
                    temporary = path + ".pending-" + Guid.NewGuid().ToString("N");
                    using (Stream stream = files.CreateNew(temporary))
                    {
                        if (stream == null || !stream.CanWrite) return false;
                        stream.Write(next, 0, next.Length); stream.Flush(); files.FlushToDisk(stream);
                    }
                    if (!ReadExact(files, temporary, maximum, out byte[] staged) ||
                        !ActorOperationIntervalLifecycleCodec.BytesEqual(next, staged)) return false;
                }
                if (!ReadExact(files, path, maximum, out byte[] current) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(prior, current) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent()) return false;
                files.Replace(temporary, path);
                return ReadExact(files, path, maximum, out byte[] installed) &&
                    ActorOperationIntervalLifecycleCodec.BytesEqual(next, installed) &&
                    session.OwnsWriterIdentityForBoundary(originalWriter) &&
                    lease.IsLeaseCustodyCurrent();
            }
            catch (Exception) { return false; }
        }

        private static bool TryRedurablePendingTransition(
            ICheckpointPublicationFiles files, string canonicalPath, string retainedPath,
            byte[] expected, int maximum,
            ActorOperationIntervalStore.WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter)
        {
            string durableTemporary = canonicalPath + ".pending-" +
                Guid.NewGuid().ToString("N");
            try
            {
                bool custodyAfterFlush = false;
                using (Stream stream = files.CreateNew(durableTemporary))
                {
                    if (stream == null || !stream.CanWrite)
                        throw new IOException("Lifecycle recovery requires an exclusive writable stream.");
                    custodyAfterFlush = session.OwnsWriterIdentityForBoundary(originalWriter) &&
                        lease.IsLeaseCustodyCurrent();
                    if (custodyAfterFlush)
                    {
                        stream.Write(expected, 0, expected.Length);
                        stream.Flush();
                        files.FlushToDisk(stream);
                        custodyAfterFlush = session.OwnsWriterIdentityForBoundary(originalWriter) &&
                            lease.IsLeaseCustodyCurrent();
                    }
                }
                if (!custodyAfterFlush ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ReadExact(files, durableTemporary, maximum, out byte[] durableBytes) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, durableBytes) ||
                    !ReadExact(files, retainedPath, maximum, out byte[] retainedBytes) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, retainedBytes) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent()) return false;

                // Atomically replace the retained name with the newly flushed
                // exact bytes. The canonical transition is not consumed until
                // its pending name has crossed this durability boundary.
                files.Replace(durableTemporary, retainedPath);
                if (!session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ReadExact(files, retainedPath, maximum, out byte[] reopened) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, reopened) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent()) return false;
                return true;
            }
            catch (Exception)
            {
                // The original exact pending transition remains authoritative.
                // Cleanup is allowed only after exact bounded reads of both
                // names and a passive recheck of this operation's original
                // writer and lease. A callback that revoked custody leaves all
                // names intact for conservative recovery.
                TryDeleteExactRedurableCopy(files, durableTemporary, retainedPath,
                    expected, maximum, session, lease, originalWriter);
                return false;
            }
        }

        private static void TryDeleteExactRedurableCopy(
            ICheckpointPublicationFiles files, string temporary, string retained,
            byte[] expected, int maximum,
            ActorOperationIntervalStore.WriterSession session,
            ActiveCampaignSelectionMutationLease lease, object originalWriter)
        {
            try
            {
                if (files == null || session == null || lease == null ||
                    originalWriter == null ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent() ||
                    !ReadExact(files, temporary, maximum, out byte[] temporaryBytes) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, temporaryBytes) ||
                    !ReadExact(files, retained, maximum, out byte[] retainedBytes) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, retainedBytes) ||
                    // Adapter reads above may invoke callbacks. Prove both
                    // exact current names again through bounded callback-free
                    // physical reads before deleting the fresh copy.
                    !TryReadPhysicalExact(retained, maximum, expected.Length,
                        out byte[] currentRetained) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, currentRetained) ||
                    !TryReadPhysicalExact(temporary, maximum, expected.Length,
                        out byte[] currentTemporary) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, currentTemporary) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent()) return;
                files.Delete(temporary);
                if (!TryReadPhysicalExact(retained, maximum, expected.Length,
                        out byte[] afterDelete) ||
                    !ActorOperationIntervalLifecycleCodec.BytesEqual(expected, afterDelete) ||
                    !session.OwnsWriterIdentityForBoundary(originalWriter) ||
                    !lease.IsLeaseCustodyCurrent()) return;
            }
            catch (Exception) { }
        }

        internal static bool ReadExact(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files == null || string.IsNullOrEmpty(path) || maximum <= 0 ||
                    files.DirectoryExists(path) || !files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite || !stream.CanSeek ||
                        stream.Length < 0 || stream.Length > maximum) return false;
                    byte[] result = new byte[(int)stream.Length]; int offset = 0;
                    while (offset < result.Length)
                    {
                        int read = stream.Read(result, offset, result.Length - offset);
                        if (read <= 0 || read > result.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    bytes = result; return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }
    }
}
