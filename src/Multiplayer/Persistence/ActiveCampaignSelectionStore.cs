using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ActiveCampaignSelectionFailure
    {
        None,
        Missing,
        InvalidRoot,
        InvalidRecord,
        GenerationConflict,
        StoreUnavailable,
        Ambiguous,
        StorageFailure
    }

    /// <summary>
    /// Durable mapping for one visible local campaign slot. AnchorReference is
    /// the install selected at the last switch; the visible moving revision is
    /// always read from that StoreId's ordinary .head file.
    /// </summary>
    internal enum ActiveCampaignSelectionAnchorKind : byte
    {
        ReplicaInstall = 1,
        LocalCommit = 2
    }

    internal sealed class ActiveCampaignSelectionRecord
    {
        private readonly byte[] installDigest;

        internal ActiveCampaignSelectionRecord(Guid campaignId, ulong generation,
            Guid storeId, CampaignRevisionReference anchorReference,
            ActiveCampaignSelectionAnchorKind anchorKind, byte formatVersion,
            byte[] ownedInstallDigest, Guid initializationLifecycleId = default(Guid))
        {
            CampaignId = campaignId;
            Generation = generation;
            StoreId = storeId;
            AnchorReference = anchorReference ?? throw new ArgumentNullException(nameof(anchorReference));
            AnchorKind = anchorKind;
            FormatVersion = formatVersion;
            installDigest = ownedInstallDigest == null
                ? throw new ArgumentNullException(nameof(ownedInstallDigest))
                : (byte[])ownedInstallDigest.Clone();
            InitializationLifecycleId = initializationLifecycleId;
        }

        internal Guid CampaignId { get; }
        internal ulong Generation { get; }
        internal Guid StoreId { get; }
        internal CampaignRevisionReference AnchorReference { get; }
        internal ActiveCampaignSelectionAnchorKind AnchorKind { get; }
        internal byte FormatVersion { get; }
        internal byte[] GetInstallDigest() => (byte[])installDigest.Clone();
        internal byte[] GetEvidenceDigest() => (byte[])installDigest.Clone();
        internal Guid InitializationLifecycleId { get; }

        internal bool ExactlyEquals(ActiveCampaignSelectionRecord other)
            => other != null && CampaignId == other.CampaignId && Generation == other.Generation &&
                StoreId == other.StoreId && AnchorKind == other.AnchorKind &&
                FormatVersion == other.FormatVersion && AnchorReference.Equals(other.AnchorReference) &&
                InitializationLifecycleId == other.InitializationLifecycleId &&
                ActiveCampaignSelectionCodec.BytesEqual(installDigest, other.installDigest);
    }

    internal static class ActiveCampaignSelectionCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'A', (byte)'S' };
        private const byte LegacyVersion = 1;
        private const byte Version = 2;
        internal const byte ActivationFormatVersion = 3;
        private const int DigestBytes = 32;
        internal const int EncodedSize = 4 + 1 + 16 + 8 + 16 +
            CampaignLineageCodec.ReferenceSize + DigestBytes + DigestBytes;
        internal const int VersionTwoEncodedSize = EncodedSize + 1;
        internal const int ActivationEncodedSize = VersionTwoEncodedSize + 16;
        internal const int MaximumEncodedSize = ActivationEncodedSize;

        internal static bool TryCreate(Guid campaignId, ulong generation, Guid storeId,
            CampaignRevisionReference anchor, ActiveCampaignSelectionAnchorKind anchorKind,
            byte[] installDigest,
            out ActiveCampaignSelectionRecord record)
            => TryCreate(campaignId, generation, storeId, anchor, anchorKind,
                installDigest, Guid.Empty, out record);

        internal static bool TryCreate(Guid campaignId, ulong generation, Guid storeId,
            CampaignRevisionReference anchor, ActiveCampaignSelectionAnchorKind anchorKind,
            byte[] installDigest, Guid initializationLifecycleId,
            out ActiveCampaignSelectionRecord record)
        {
            record = null;
            if (campaignId == Guid.Empty || generation == 0 || storeId == Guid.Empty ||
                anchor == null || anchor.CampaignId != campaignId || installDigest == null ||
                installDigest.Length != DigestBytes ||
                anchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    anchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit) return false;
            record = new ActiveCampaignSelectionRecord(campaignId, generation,
                storeId, anchor, anchorKind,
                initializationLifecycleId == Guid.Empty ? Version : ActivationFormatVersion,
                installDigest, initializationLifecycleId);
            return true;
        }

        internal static bool TryEncode(ActiveCampaignSelectionRecord record,
            out byte[] bytes)
        {
            bytes = null;
            if (record == null || !TryCreate(record.CampaignId, record.Generation,
                    record.StoreId, record.AnchorReference, record.AnchorKind,
                    record.GetInstallDigest(), out _) ||
                record.FormatVersion != LegacyVersion && record.FormatVersion != Version &&
                    record.FormatVersion != ActivationFormatVersion ||
                record.FormatVersion == LegacyVersion &&
                    record.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                (record.FormatVersion == ActivationFormatVersion) !=
                    (record.InitializationLifecycleId != Guid.Empty) ||
                record.FormatVersion != ActivationFormatVersion &&
                    record.InitializationLifecycleId != Guid.Empty ||
                !CampaignLineageCodec.TryEncodeReference(record.AnchorReference,
                    out byte[] reference, out _)) return false;
            int encodedSize = record.FormatVersion == LegacyVersion
                ? EncodedSize : record.FormatVersion == Version ? VersionTwoEncodedSize : ActivationEncodedSize;
            var frame = new byte[encodedSize];
            Buffer.BlockCopy(Magic, 0, frame, 0, Magic.Length);
            frame[4] = record.FormatVersion;
            int offset = 5;
            WriteGuid(frame, ref offset, record.CampaignId);
            WriteUInt64(frame, ref offset, record.Generation);
            WriteGuid(frame, ref offset, record.StoreId);
            Buffer.BlockCopy(reference, 0, frame, offset, reference.Length);
            offset += reference.Length;
            if (record.FormatVersion != LegacyVersion) frame[offset++] = (byte)record.AnchorKind;
            byte[] install = record.GetInstallDigest();
            Buffer.BlockCopy(install, 0, frame, offset, install.Length);
            offset += install.Length;
            if (record.FormatVersion == ActivationFormatVersion)
            {
                WriteGuid(frame, ref offset, record.InitializationLifecycleId);
            }
            Hash(frame, 0, offset, out byte[] checksum);
            Buffer.BlockCopy(checksum, 0, frame, offset, checksum.Length);
            bytes = frame;
            return true;
        }

        internal static bool TryDecode(byte[] bytes,
            out ActiveCampaignSelectionRecord record)
        {
            record = null;
            if (bytes == null || bytes.Length != EncodedSize &&
                bytes.Length != VersionTwoEncodedSize && bytes.Length != ActivationEncodedSize) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                for (int i = 0; i < Magic.Length; i++) if (frozen[i] != Magic[i]) return false;
                bool legacy = frozen[4] == LegacyVersion;
                bool activation = frozen[4] == ActivationFormatVersion;
                if (!legacy && frozen[4] != Version && !activation ||
                    legacy && frozen.Length != EncodedSize ||
                    frozen[4] == Version && frozen.Length != VersionTwoEncodedSize ||
                    activation && frozen.Length != ActivationEncodedSize) return false;
                int checksumOffset = frozen.Length - DigestBytes;
                Hash(frozen, 0, checksumOffset, out byte[] checksum);
                if (!BytesEqualAt(frozen, checksumOffset, checksum)) return false;
                int offset = 5;
                Guid campaign = ReadGuid(frozen, ref offset);
                ulong generation = ReadUInt64(frozen, ref offset);
                Guid store = ReadGuid(frozen, ref offset);
                var referenceBytes = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(frozen, offset, referenceBytes, 0, referenceBytes.Length);
                offset += referenceBytes.Length;
                if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                        out CampaignRevisionReference anchor, out _)) return false;
                ActiveCampaignSelectionAnchorKind kind = ActiveCampaignSelectionAnchorKind.ReplicaInstall;
                if (!legacy)
                {
                    byte encodedKind = frozen[offset++];
                    if (encodedKind != (byte)ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                        encodedKind != (byte)ActiveCampaignSelectionAnchorKind.LocalCommit) return false;
                    kind = (ActiveCampaignSelectionAnchorKind)encodedKind;
                }
                var install = new byte[DigestBytes];
                Buffer.BlockCopy(frozen, offset, install, 0, install.Length);
                offset += install.Length;
                Guid lifecycleId = Guid.Empty;
                if (activation) lifecycleId = ReadGuid(frozen, ref offset);
                if (campaign == Guid.Empty || generation == 0 || store == Guid.Empty ||
                    anchor.CampaignId != campaign ||
                    install.Length != DigestBytes)
                {
                    record = null;
                    return false;
                }
                if (activation && lifecycleId == Guid.Empty) return false;
                record = new ActiveCampaignSelectionRecord(campaign, generation, store,
                    anchor, kind, legacy ? LegacyVersion : activation ? ActivationFormatVersion : Version,
                    install, lifecycleId);
                if (
                    !TryEncode(record, out byte[] canonical) || !BytesEqual(frozen, canonical))
                {
                    record = null;
                    return false;
                }
                return true;
            }
            catch (Exception) { record = null; return false; }
        }

        internal static byte[] Digest(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        internal static byte[] Slice(byte[] bytes, int offset, int length)
        {
            var result = new byte[length];
            Buffer.BlockCopy(bytes, offset, result, 0, length);
            return result;
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] encoded = value.ToByteArray();
            Buffer.BlockCopy(encoded, 0, bytes, offset, encoded.Length);
            offset += encoded.Length;
        }
        private static Guid ReadGuid(byte[] bytes, ref int offset)
        {
            var encoded = new byte[16];
            Buffer.BlockCopy(bytes, offset, encoded, 0, encoded.Length);
            offset += encoded.Length;
            return new Guid(encoded);
        }
        private static void WriteUInt64(byte[] bytes, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8) bytes[offset++] = (byte)(value >> shift);
        }
        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8) value |= (ulong)bytes[offset++] << shift;
            return value;
        }
        private static void Hash(byte[] bytes, int offset, int count, out byte[] digest)
        {
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(bytes, offset, count);
        }
        private static bool BytesEqualAt(byte[] source, int offset, byte[] expected)
        {
            if (offset < 0 || source.Length - offset != expected.Length) return false;
            int different = 0;
            for (int i = 0; i < expected.Length; i++) different |= source[offset + i] ^ expected[i];
            return different == 0;
        }
    }

    internal enum ActiveCampaignSelectionRecoveryOutcome
    {
        None,
        Selected,
        NotSelected,
        Ambiguous
    }

    internal sealed class ActiveCheckpointStoreLease
    {
        private readonly string root;
        private readonly ActiveCampaignSelectionRecord selection;
        private readonly CampaignRevisionReference currentHead;

        internal ActiveCheckpointStoreLease(string ownedRoot,
            ActiveCampaignSelectionRecord ownedSelection,
            CampaignRevisionReference ownedCurrentHead)
        {
            root = ownedRoot;
            selection = ownedSelection;
            currentHead = ownedCurrentHead;
        }

        internal Guid CampaignId => selection.CampaignId;
        internal ulong SelectionGeneration => selection.Generation;
        internal Guid StoreId => selection.StoreId;
        internal CampaignRevisionReference SelectionAnchor => selection.AnchorReference;
        internal CampaignRevisionReference CurrentHead => currentHead;

        /// <summary>
        /// Rechecks only local durable selection generation and the selected
        /// store's moving head. This is not actor/session, typed-admission,
        /// acknowledgement, or gameplay authority.
        /// </summary>
        internal bool IsCurrent() => ActiveCampaignSelectionStore.IsCurrent(root,
            selection, currentHead);
    }

    /// <summary>
    /// A storage-only mutation capability that owns the catalog and selected
    /// StoreId leases in catalog-to-store order. Its evidence remains valid only
    /// while these exact locks are held; this is not actor, session, admission,
    /// acknowledgement, or gameplay authority.
    /// </summary>
    internal sealed class ActiveCampaignSelectionMutationLease : IDisposable
    {
        private readonly object custodyGate = new object();
        private readonly string catalogRoot;
        private readonly string storeRoot;
        private readonly ICheckpointPublicationFiles files;
        private readonly ActiveCampaignSelectionRecord selection;
        private readonly CampaignRevisionReference currentHead;
        private CheckpointPublicationLease catalogLease;
        private CheckpointPublicationLease storeLease;
        private bool disposed;

        internal ActiveCampaignSelectionMutationLease(string ownedCatalogRoot,
            string ownedStoreRoot, ICheckpointPublicationFiles ownedFiles,
            ActiveCampaignSelectionRecord ownedSelection,
            CampaignRevisionReference ownedCurrentHead,
            CheckpointPublicationLease ownedCatalogLease,
            CheckpointPublicationLease ownedStoreLease)
        {
            if (string.IsNullOrEmpty(ownedCatalogRoot) || string.IsNullOrEmpty(ownedStoreRoot) ||
                ownedFiles == null || ownedSelection == null || ownedCurrentHead == null ||
                ownedCatalogLease == null || !ownedCatalogLease.IsHeldFor(ownedCatalogRoot) ||
                ownedStoreLease == null || !ownedStoreLease.IsHeldFor(ownedStoreRoot))
                throw new ArgumentException("An active catalog-to-store lease pair is required.");
            catalogRoot = ownedCatalogRoot;
            storeRoot = ownedStoreRoot;
            files = ownedFiles;
            selection = ownedSelection;
            currentHead = ownedCurrentHead;
            catalogLease = ownedCatalogLease;
            storeLease = ownedStoreLease;
        }

        internal string CatalogRoot => catalogRoot;
        internal string StoreRoot => storeRoot;
        internal Guid CampaignId => selection.CampaignId;
        internal ulong SelectionGeneration => selection.Generation;
        internal Guid StoreId => selection.StoreId;
        internal CampaignRevisionReference SelectionAnchor => selection.AnchorReference;
        internal ActiveCampaignSelectionAnchorKind AnchorKind => selection.AnchorKind;
        internal CampaignRevisionReference CurrentHead => currentHead;
        internal ICheckpointPublicationFiles Files => files;

        /// <summary>
        /// Returns canonical bytes for the immutable selection record captured
        /// when this lease was created. This is content evidence only; it does
        /// not refresh the selection or prove that it is still current.
        /// </summary>
        internal bool TryGetCapturedSelectionRecordBytes(out byte[] bytes)
        {
            bytes = null;
            if (!IsLeaseCustodyCurrent() ||
                !ActiveCampaignSelectionCodec.TryEncode(selection, out byte[] captured) ||
                !IsLeaseCustodyCurrent()) return false;
            bytes = captured;
            return true;
        }

        /// <summary>Rechecks the exact selection, anchor, head and transaction fences under the held locks.</summary>
        internal bool IsCurrent()
        {
            if (!TryCaptureHeldLeases(out CheckpointPublicationLease capturedCatalog,
                    out CheckpointPublicationLease capturedStore)) return false;
            if (!capturedCatalog.IsHeldFor(catalogRoot) ||
                !capturedStore.IsHeldFor(storeRoot) ||
                !ActiveCampaignSelectionStore.IsCurrentUnderHeldLeases(catalogRoot,
                    storeRoot, selection, currentHead, files)) return false;
            return StillOwnsHeldLeases(capturedCatalog, capturedStore);
        }

        /// <summary>
        /// Callback-free custody fence for the concrete catalog/store locks.
        /// This proves only that this capability still owns its original held
        /// leases; callers must finish callback-capable exact-state validation
        /// before using it as their final passive check.
        /// </summary>
        internal bool IsLeaseCustodyCurrent()
        {
            if (!TryCaptureHeldLeases(out CheckpointPublicationLease capturedCatalog,
                    out CheckpointPublicationLease capturedStore)) return false;
            return StillOwnsHeldLeases(capturedCatalog, capturedStore);
        }

        /// <summary>
        /// Opens the exact current committed snapshot while this capability owns
        /// both locks. The caller owns the returned snapshot and should recheck
        /// IsCurrent after any callback-capable work before publishing derived data.
        /// </summary>
        internal bool TryOpenCurrentSnapshot(out CheckpointCommittedSnapshot snapshot)
        {
            snapshot = null;
            if (!IsCurrent() || !CheckpointPublicationStore.TryOpenCommittedUnderLease(
                    storeRoot, currentHead, files,
                    out CheckpointCommittedSnapshot opened, out _) || opened == null)
                return false;
            if (!IsCurrent())
            {
                try { opened.Dispose(); }
                catch (Exception) { }
                return false;
            }
            snapshot = opened;
            return true;
        }

        /// <summary>
        /// Read-only exact currentness for an already durably admitted initialized
        /// interval. This is available only on this concrete, still-held lease;
        /// reacquisition continues to use the durable general currentness path.
        /// </summary>
        internal bool IsCurrentForInitializedInterval()
            => ActiveCampaignSelectionStore.IsCurrentForInitializedInterval(this);

        /// <summary>
        /// Opens the current committed snapshot with exact existing sidecars and
        /// read-only selection/disposition checks under this same concrete lease.
        /// Missing or malformed evidence is refused, never repaired.
        /// </summary>
        internal bool TryOpenCurrentSnapshotForInitializedInterval(
            out CheckpointCommittedSnapshot snapshot)
            => ActiveCampaignSelectionStore.TryOpenCurrentSnapshotForInitializedInterval(
                this, out snapshot);

        private bool TryCaptureHeldLeases(out CheckpointPublicationLease capturedCatalog,
            out CheckpointPublicationLease capturedStore)
        {
            lock (custodyGate)
            {
                capturedCatalog = catalogLease;
                capturedStore = storeLease;
                return !disposed && capturedCatalog != null && capturedStore != null;
            }
        }

        /// <summary>
        /// Callback-free final custody check. Storage validation may invoke an
        /// adapter that disposes this capability, so checking only before those
        /// callbacks would let a released lease report current.
        /// </summary>
        private bool StillOwnsHeldLeases(CheckpointPublicationLease capturedCatalog,
            CheckpointPublicationLease capturedStore)
        {
            lock (custodyGate)
                return !disposed && ReferenceEquals(catalogLease, capturedCatalog) &&
                    ReferenceEquals(storeLease, capturedStore) &&
                    capturedCatalog.IsHeldFor(catalogRoot) &&
                    capturedStore.IsHeldFor(storeRoot);
        }

        public void Dispose()
        {
            CheckpointPublicationLease store;
            CheckpointPublicationLease catalog;
            lock (custodyGate)
            {
                if (disposed) return;
                disposed = true;
                store = storeLease;
                catalog = catalogLease;
                storeLease = null;
                catalogLease = null;
            }
            if (store != null) store.Dispose();
            if (catalog != null) catalog.Dispose();
        }
    }

    /// <summary>
    /// Stores one visible campaign-to-StoreId selection. Passive replica install
    /// never calls this store. Compare/exchange is a local storage primitive for
    /// a separate coordinator that has already completed typed admission and an
    /// authenticated exact-head choice; its result is only local selection
    /// freshness, never a load/session/ACK capability.
    /// </summary>
    internal static class ActiveCampaignSelectionStore
    {
        internal enum ReceivedSelectionTransitionKind : byte
        {
            Advanced = 1,
            EnrolledAnchorNoOp = 2
        }

        /// <summary>
        /// Exact content relation returned by the received-selection transaction.
        /// This cannot be constructed by a caller and does not grant live/session
        /// authority. It lets the owning completion prove that its captured
        /// baseline and passive receipt are the ones the store actually consumed.
        /// </summary>
        internal sealed class ReceivedSelectionTransitionProof
        {
            private readonly ActiveCampaignSelectionRecord expectedSelection;
            private readonly CampaignRevisionReference expectedHead;
            private readonly ulong expectedGeneration;
            private readonly Guid expectedStoreId;
            private readonly CheckpointReplicaInstallReceipt receipt;
            private readonly ActiveCampaignSelectionRecord transactionSelection;
            private readonly CampaignRevisionReference transactionHead;
            private readonly ActiveCampaignSelectionRecord selected;

            private ReceivedSelectionTransitionProof(
                ActiveCampaignSelectionRecord ownedExpectedSelection,
                CampaignRevisionReference ownedExpectedHead,
                ulong ownedExpectedGeneration, Guid ownedExpectedStoreId,
                CheckpointReplicaInstallReceipt ownedReceipt,
                ActiveCampaignSelectionRecord ownedTransactionSelection,
                CampaignRevisionReference ownedTransactionHead,
                ActiveCampaignSelectionRecord ownedSelected,
                ReceivedSelectionTransitionKind ownedKind)
            {
                expectedSelection = ownedExpectedSelection;
                expectedHead = ownedExpectedHead;
                expectedGeneration = ownedExpectedGeneration;
                expectedStoreId = ownedExpectedStoreId;
                receipt = ownedReceipt;
                transactionSelection = ownedTransactionSelection;
                transactionHead = ownedTransactionHead;
                selected = ownedSelected;
                Kind = ownedKind;
            }

            internal ReceivedSelectionTransitionKind Kind { get; }

            internal bool MatchesCapturedAttempt(
                ActiveCampaignSelectionRecord exactExpectedSelection,
                CampaignRevisionReference exactExpectedHead,
                ulong exactExpectedGeneration, Guid exactExpectedStoreId,
                CheckpointReplicaInstallReceipt exactReceipt,
                ActiveCampaignSelectionRecord exactSelected)
            {
                bool sameExpectedSelection = expectedSelection == null
                    ? exactExpectedSelection == null
                    : expectedSelection.ExactlyEquals(exactExpectedSelection);
                bool sameExpectedHead = expectedHead == null
                    ? exactExpectedHead == null
                    : expectedHead.Equals(exactExpectedHead);
                if (!sameExpectedSelection || !sameExpectedHead ||
                    expectedGeneration != exactExpectedGeneration ||
                    expectedStoreId != exactExpectedStoreId ||
                    !ReferenceEquals(receipt, exactReceipt) || selected == null ||
                    exactSelected == null || !selected.ExactlyEquals(exactSelected) ||
                    receipt == null || receipt.Record == null ||
                    selected.StoreId != receipt.StoreId ||
                    selected.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                    !selected.AnchorReference.Equals(receipt.Reference) ||
                    !ActiveCampaignSelectionCodec.BytesEqual(
                        selected.GetEvidenceDigest(), receipt.GetDigest())) return false;

                if (Kind == ReceivedSelectionTransitionKind.Advanced)
                    return SameRecord(expectedSelection, transactionSelection) &&
                        SameReference(expectedHead, transactionHead) &&
                        expectedGeneration != ulong.MaxValue &&
                        selected.Generation == expectedGeneration + 1UL;

                bool exactCapturedNoOp = expectedSelection != null &&
                    expectedGeneration == selected.Generation &&
                    expectedStoreId == selected.StoreId &&
                    expectedSelection.ExactlyEquals(selected) && expectedHead != null &&
                    expectedHead.Equals(transactionHead);
                if (Kind != ReceivedSelectionTransitionKind.EnrolledAnchorNoOp ||
                    !exactCapturedNoOp ||
                    selected.InitializationLifecycleId == Guid.Empty ||
                    receipt.Record.EnrollmentSeedId != selected.InitializationLifecycleId ||
                    receipt.Record.GetEnrollmentSeedDigest() == null ||
                    !selected.ExactlyEquals(transactionSelection) ||
                    transactionHead == null ||
                    !transactionHead.Equals(selected.AnchorReference)) return false;

                return true;
            }

            private static bool SameRecord(ActiveCampaignSelectionRecord left,
                ActiveCampaignSelectionRecord right)
                => left == null ? right == null : left.ExactlyEquals(right);

            private static bool SameReference(CampaignRevisionReference left,
                CampaignRevisionReference right)
                => left == null ? right == null : left.Equals(right);

            // The factory is internal because the outer store cannot invoke a
            // private nested constructor in C#. The private store-owned key is
            // required for issuance and is never exposed to same-assembly callers.
            internal static ReceivedSelectionTransitionProof Create(object storeIssuer,
                ActiveCampaignSelectionRecord expectedSelection,
                CampaignRevisionReference expectedHead,
                ulong expectedGeneration, Guid expectedStoreId,
                CheckpointReplicaInstallReceipt receipt,
                ActiveCampaignSelectionRecord transactionSelection,
                CampaignRevisionReference transactionHead,
                ActiveCampaignSelectionRecord selected,
                ReceivedSelectionTransitionKind kind)
            {
                if (!ReferenceEquals(storeIssuer, ReceivedSelectionProofIssuer)) return null;
                return new ReceivedSelectionTransitionProof(expectedSelection,
                    expectedHead, expectedGeneration, expectedStoreId, receipt,
                    transactionSelection, transactionHead, selected, kind);
            }
        }

        private static readonly object ReceivedSelectionProofIssuer = new object();

        internal const string ManagedDirectoryName = ".campaign-selection";
        private const string JournalSuffix = ".selection-journal";
        private const string RetiredJournalSuffix = ".selection-retired";
        internal const int JournalMaximumBytes = 4 + 1 + 16 + 1 + 4 +
            ActiveCampaignSelectionCodec.MaximumEncodedSize * 2 + 32;

        internal static bool TryCompareExchangeSelection(string root, Guid campaignId,
            ulong expectedGeneration, Guid expectedStoreId,
            CheckpointReplicaInstallReceipt selectedInstall,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection,
            out ActiveCampaignSelectionFailure failure)
            => TryCompareExchangeSelectionCore(root, campaignId, expectedGeneration,
                expectedStoreId, selectedInstall, null, null, null, files,
                out selection, out failure, out _, out _);

        /// <summary>
        /// Received-entry selection CAS closes over the exact selection record and
        /// moving head observed before typed materialization. It rechecks that old
        /// store/head while holding the catalog lease through the candidate CAS, so
        /// an ordinary Continue cannot advance the source between precheck and
        /// selection. The immutable promoted source remains a separate lifetime.
        /// </summary>
        internal static bool TryCompareExchangeReceivedSelection(string root,
            Guid campaignId, ActiveCampaignSelectionRecord expectedSelection,
            CampaignRevisionReference expectedSelectedHead,
            ulong expectedGeneration, Guid expectedStoreId,
            CheckpointReplicaInstallReceipt selectedInstall,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection,
            out ReceivedSelectionTransitionProof transitionProof,
            out ActiveCampaignSelectionFailure failure)
        {
            selection = null;
            transitionProof = null;
            failure = ActiveCampaignSelectionFailure.InvalidRecord;
            bool absentBaseline = expectedGeneration == 0 &&
                expectedStoreId == Guid.Empty && expectedSelection == null &&
                expectedSelectedHead == null;
            bool exactBaseline = expectedGeneration > 0 &&
                expectedStoreId != Guid.Empty && expectedSelection != null &&
                expectedSelectedHead != null;
            if (!absentBaseline && !exactBaseline) return false;
            if (!TryCompareExchangeSelectionCore(root, campaignId, expectedGeneration,
                expectedStoreId, selectedInstall, null, expectedSelection,
                expectedSelectedHead, files, out selection, out failure,
                out ActiveCampaignSelectionRecord transactionSelection,
                out CampaignRevisionReference transactionHead)) return false;

            ReceivedSelectionTransitionKind kind = transactionSelection != null &&
                transactionSelection.ExactlyEquals(selection) &&
                selection.InitializationLifecycleId != Guid.Empty
                ? ReceivedSelectionTransitionKind.EnrolledAnchorNoOp
                : ReceivedSelectionTransitionKind.Advanced;
            // The only trusted issuance site follows successful validated store
            // work and supplies the private store-owned issuer key.
            transitionProof = ReceivedSelectionTransitionProof.Create(
                ReceivedSelectionProofIssuer, expectedSelection, expectedSelectedHead,
                expectedGeneration, expectedStoreId,
                selectedInstall, transactionSelection, transactionHead, selection, kind);
            if (transitionProof == null || !transitionProof.MatchesCapturedAttempt(expectedSelection,
                    expectedSelectedHead, expectedGeneration, expectedStoreId,
                    selectedInstall, selection))
            {
                selection = null;
                transitionProof = null;
                failure = ActiveCampaignSelectionFailure.Ambiguous;
                return false;
            }
            return true;
        }

        internal static bool TryCompareExchangeLocalSelection(string root, Guid campaignId,
            ulong expectedGeneration, Guid expectedStoreId,
            CheckpointLocalCommitAnchorStore.ReopenedAnchor selectedAnchor,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection,
            out ActiveCampaignSelectionFailure failure)
            => TryCompareExchangeSelectionCore(root, campaignId, expectedGeneration,
                expectedStoreId, null, selectedAnchor, null, null, files,
                out selection, out failure, out _, out _);

        private static bool TryCompareExchangeSelectionCore(string root, Guid campaignId,
            ulong expectedGeneration, Guid expectedStoreId,
            CheckpointReplicaInstallReceipt selectedInstall,
            CheckpointLocalCommitAnchorStore.ReopenedAnchor selectedLocalAnchor,
            ActiveCampaignSelectionRecord expectedSelection,
            CampaignRevisionReference expectedSelectedHead,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection,
            out ActiveCampaignSelectionFailure failure,
            out ActiveCampaignSelectionRecord transactionSelection,
            out CampaignRevisionReference transactionHead)
        {
            selection = null;
            failure = ActiveCampaignSelectionFailure.InvalidRecord;
            transactionSelection = null;
            transactionHead = null;
            bool replicaSelection = selectedInstall != null && selectedLocalAnchor == null;
            bool localSelection = selectedInstall == null && selectedLocalAnchor != null;
            Guid selectedStoreId = replicaSelection ? selectedInstall.StoreId :
                localSelection ? selectedLocalAnchor.StoreId : Guid.Empty;
            CampaignRevisionReference selectedReference = replicaSelection
                ? selectedInstall.Reference : localSelection ? selectedLocalAnchor.Reference : null;
            byte[] selectedDigest = replicaSelection ? selectedInstall.GetDigest() :
                localSelection ? selectedLocalAnchor.GetDigest() : null;
            ActiveCampaignSelectionAnchorKind selectedKind = replicaSelection
                ? ActiveCampaignSelectionAnchorKind.ReplicaInstall
                : ActiveCampaignSelectionAnchorKind.LocalCommit;
            Guid enrollmentSeedId = replicaSelection
                ? selectedInstall.Record.EnrollmentSeedId :
                localSelection ? selectedLocalAnchor.EnrollmentSeedId : Guid.Empty;
            byte[] enrollmentSeedDigest = replicaSelection
                ? selectedInstall.Record.GetEnrollmentSeedDigest() :
                localSelection ? selectedLocalAnchor.GetEnrollmentSeedDigest() : null;
            if (campaignId == Guid.Empty || (!replicaSelection && !localSelection) || files == null ||
                selectedStoreId == Guid.Empty || selectedReference == null ||
                selectedReference.CampaignId != campaignId ||
                expectedGeneration == 0 && expectedStoreId != Guid.Empty ||
                expectedGeneration > 0 && expectedStoreId == Guid.Empty ||
                expectedSelection == null && expectedSelectedHead != null ||
                expectedSelection != null && (expectedGeneration == 0 ||
                    expectedSelectedHead == null ||
                    expectedSelection.CampaignId != campaignId ||
                    expectedSelection.Generation != expectedGeneration ||
                    expectedSelection.StoreId != expectedStoreId ||
                    expectedSelectedHead.CampaignId != campaignId)) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath))
            {
                failure = ActiveCampaignSelectionFailure.InvalidRoot;
                return false;
            }
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
            using (lease)
            {
                if (!EnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName)))
                {
                    failure = ActiveCampaignSelectionFailure.StorageFailure;
                    return false;
                }
                if (!TryReestablishRetiredDispositionUnderLease(rootPath, campaignId, files))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                string recordPath = SelectionPath(rootPath, campaignId);
                string journalPath = JournalPath(rootPath, campaignId);
                if (files.FileExists(journalPath) || files.DirectoryExists(journalPath))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (!TryReadRecord(files, recordPath, campaignId,
                        out ActiveCampaignSelectionRecord current, out bool present))
                {
                    failure = ActiveCampaignSelectionFailure.InvalidRecord;
                    return false;
                }
                bool capturedBaselineMatches = expectedGeneration == 0
                    ? !present
                    : present && current.Generation == expectedGeneration &&
                        current.StoreId == expectedStoreId &&
                        (expectedSelection == null ||
                            expectedSelection.ExactlyEquals(current));
                if (!capturedBaselineMatches)
                {
                    failure = ActiveCampaignSelectionFailure.GenerationConflict;
                    return false;
                }
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(rootPath,
                    selectedStoreId);
                CheckpointPublicationLease storeLease = null;
                if (expectedSelection != null)
                {
                    string expectedStoreRoot = CheckpointReplicaInstallStore.StoreRootPath(
                        rootPath, expectedStoreId);
                    if (!CheckpointPublicationLease.TryAcquire(expectedStoreRoot,
                            out CheckpointPublicationLease expectedStoreLease, out _))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (selectedStoreId == expectedStoreId)
                    {
                        if (!TryValidateExpectedReceivedHeadUnderLease(expectedStoreRoot,
                                expectedSelection, expectedSelectedHead, files,
                                out failure))
                        {
                            expectedStoreLease.Dispose();
                            return false;
                        }
                        storeLease = expectedStoreLease;
                    }
                    else
                    {
                        using (expectedStoreLease)
                            if (!TryValidateExpectedReceivedHeadUnderLease(expectedStoreRoot,
                                    expectedSelection, expectedSelectedHead, files,
                                    out failure)) return false;
                    }
                }
                if (storeLease == null && !CheckpointPublicationLease.TryAcquire(storeRoot,
                        out storeLease, out _))
                {
                    failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                    return false;
                }
                using (storeLease)
                {
                    string storeHeadPath = CheckpointPublicationStore.HeadPath(storeRoot,
                        campaignId);
                    CampaignRevisionReference storeHead = CheckpointPublicationStore.ReadHead(
                        storeHeadPath, files, out bool hasStoreHead);
                    string localJournal = CheckpointPublicationStore.JournalPath(storeRoot,
                        campaignId);
                    if (!CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                            selectedStoreId, storeRoot, files) ||
                        !hasStoreHead || storeHead == null ||
                        storeHead.CampaignId != campaignId ||
                        replicaSelection && !storeHead.Equals(selectedReference) ||
                        CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) ||
                        files.FileExists(localJournal) || files.DirectoryExists(localJournal))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                            storeHead, files, out CheckpointCommittedSnapshot snapshot, out _) ||
                        snapshot == null)
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    snapshot.Dispose();
                    if (!TryVerifyAnchorEvidenceUnderLease(selectedStoreId, storeRoot,
                            selectedReference, selectedKind, selectedDigest, files))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }

                    bool sameSelectedAnchor = present && current.StoreId == selectedStoreId &&
                        current.AnchorKind == selectedKind && current.AnchorReference.Equals(selectedReference) &&
                        ActiveCampaignSelectionCodec.BytesEqual(current.GetEvidenceDigest(), selectedDigest);
                    // A member's enrolled replica follows the host to a newer
                    // checkpoint of the same campaign (the host saved since this
                    // member last held it) when nothing was built on the old
                    // enrollment: its lifecycle is still Reserved and no interval
                    // work exists. The lifecycle moves with the selection. Only a
                    // strictly newer revision moves it: the same or an older
                    // revision installed in another store stays refused.
                    bool rebindReplicaEnrollment = false;
                    if (present && current.InitializationLifecycleId != Guid.Empty)
                    {
                        if (sameSelectedAnchor && enrollmentSeedId == current.InitializationLifecycleId &&
                            TryValidateEnrolledSelectionNoOpUnderHeldLeases(rootPath,
                                storeRoot, current, storeHead, files, lease, storeLease))
                        {
                            transactionSelection = current;
                            transactionHead = storeHead;
                            selection = current;
                            failure = ActiveCampaignSelectionFailure.None;
                            return true;
                        }
                        rebindReplicaEnrollment = replicaSelection && !sameSelectedAnchor &&
                            expectedSelection != null && expectedSelectedHead != null &&
                            current.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                            current.StoreId != selectedStoreId &&
                            current.AnchorReference != null && selectedReference != null &&
                            selectedReference.CampaignId == current.AnchorReference.CampaignId &&
                            selectedReference.Revision > current.AnchorReference.Revision &&
                            enrollmentSeedId != Guid.Empty && enrollmentSeedDigest != null &&
                            ActorOperationIntervalLifecycleStore.CanRebindReservedReplicaEnrollment(
                                files, rootPath,
                                CheckpointReplicaInstallStore.StoreRootPath(rootPath, current.StoreId),
                                storeRoot, current, enrollmentSeedId);
                        if (!rebindReplicaEnrollment)
                        {
                            failure = ActiveCampaignSelectionFailure.GenerationConflict;
                            return false;
                        }
                    }
                    if (present && !sameSelectedAnchor && !rebindReplicaEnrollment &&
                        HasAnyIntervalEvidence(rootPath, storeRoot, current.StoreId,
                            campaignId, files))
                    {
                        failure = ActiveCampaignSelectionFailure.GenerationConflict;
                        return false;
                    }

                    bool mintLifecycle = !present && expectedGeneration == 0 &&
                        enrollmentSeedId != Guid.Empty && enrollmentSeedDigest != null;
                    if (mintLifecycle && (EntityExists(files,
                            ActorOperationIntervalLifecycleStore.CatalogAnchorPath(rootPath, campaignId)) ||
                        EntityExists(files, ActorOperationIntervalLifecycleStore.CampaignStoragePath(
                            storeRoot, campaignId))))
                    {
                        failure = ActiveCampaignSelectionFailure.GenerationConflict;
                        return false;
                    }
                    if (expectedGeneration == ulong.MaxValue)
                    {
                        failure = ActiveCampaignSelectionFailure.GenerationConflict;
                        return false;
                    }
                    bool bindLifecycle = mintLifecycle || rebindReplicaEnrollment;
                    ActorOperationIntervalEnrollmentSeed enrollmentSeed = null;
                    if (bindLifecycle && !ActorOperationIntervalLifecycleStore.TryReadSeed(
                            files, storeRoot, campaignId, enrollmentSeedId, enrollmentSeedDigest,
                            out enrollmentSeed))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (bindLifecycle && (enrollmentSeed.SourceKind !=
                        (localSelection ? ActorOperationIntervalEnrollmentSourceKind.LocalCommit :
                                ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall) ||
                        enrollmentSeed.AnchorKind != selectedKind ||
                        !TryVerifySeedSourceForCurrentHead(storeRoot, enrollmentSeed, files)))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (!ActiveCampaignSelectionCodec.TryCreate(campaignId,
                            expectedGeneration + 1, selectedStoreId,
                            selectedReference, selectedKind, selectedDigest,
                            bindLifecycle ? enrollmentSeedId : Guid.Empty,
                            out ActiveCampaignSelectionRecord proposed) ||
                        !ActiveCampaignSelectionCodec.TryEncode(proposed,
                            out byte[] proposedBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.InvalidRecord;
                        return false;
                    }
                    byte[] priorBytes = null;
                    if (present && !ActiveCampaignSelectionCodec.TryEncode(current,
                            out priorBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.InvalidRecord;
                        return false;
                    }
                    if (!TryEncodeJournal(campaignId, priorBytes, proposedBytes,
                            out byte[] journalBytes) ||
                        !WriteNew(files, journalPath, journalBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.StorageFailure;
                        return false;
                    }
                    if (mintLifecycle && !ActorOperationIntervalLifecycleStore.TryCreateReservedForOwnedSelection(
                            files, rootPath, storeRoot, enrollmentSeed, enrollmentSeedDigest,
                            proposed.Generation, proposedBytes, true,
                            out ActorOperationIntervalLifecycleRecord _))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!WriteAtomic(files, recordPath, proposedBytes, present) ||
                        !TryReadRecord(files, recordPath, campaignId,
                            out ActiveCampaignSelectionRecord installed,
                            out bool installedPresent) || !installedPresent ||
                        !installed.ExactlyEquals(proposed) ||
                        !TryVerifyAnchorEvidenceUnderLease(selectedStoreId, storeRoot,
                            proposed.AnchorReference, proposed.AnchorKind,
                            proposed.GetEvidenceDigest(), files))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    // The record crossed first, so recovery finishes this move
                    // forward (TryFinishReplicaEnrollmentRebind) if it stops here.
                    if (rebindReplicaEnrollment &&
                        !ActorOperationIntervalLifecycleStore.TryRebindReservedReplicaEnrollment(
                            files, rootPath,
                            CheckpointReplicaInstallStore.StoreRootPath(rootPath, current.StoreId),
                            storeRoot, current, proposedBytes,
                            out ActorOperationIntervalLifecycleRecord _))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                        storeHeadPath, files, out bool finalHeadPresent);
                    if (!finalHeadPresent || finalHead == null ||
                        !finalHead.Equals(storeHead) ||
                        proposed.InitializationLifecycleId != Guid.Empty &&
                            (!TryVerifyLifecycleForSelection(rootPath, storeRoot,
                                proposed, files, out _, out _, null, journalBytes) ||
                             !ActorOperationIntervalLifecycleStore.TryVerifySelectionObligationPhysical(
                                rootPath, storeRoot, proposed, proposedBytes, lease, storeLease)))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!CheckpointPublicationStore.TryRetireExactJournalUnderLease(files,
                            journalPath, RetiredJournalPath(rootPath, campaignId),
                            journalBytes, JournalMaximumBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.StorageFailure;
                        return false;
                    }
                    if (proposed.InitializationLifecycleId != Guid.Empty &&
                        !TryValidateRetiredSelectedUnderHeldLeases(rootPath,
                            storeRoot, proposed, journalBytes, files, lease, storeLease,
                            out CampaignRevisionReference validatedHead))
                    {
                        TryReopenActiveJournalAfterFailedSelectionFence(files,
                            rootPath, storeRoot, journalPath,
                            RetiredJournalPath(rootPath, campaignId), proposed,
                            validatedHead, lease, storeLease, journalBytes);
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    selection = proposed;
                    transactionSelection = present ? current : null;
                    transactionHead = present ? expectedSelectedHead : null;
                    failure = ActiveCampaignSelectionFailure.None;
                    return true;
                }
            }
        }

        private static bool TryVerifyLifecycleForSelection(string catalogRoot,
            string storeRoot, ActiveCampaignSelectionRecord selection,
            ICheckpointPublicationFiles files,
            out ActorOperationIntervalLifecycleRecord lifecycle, out byte[] lifecycleBytes,
            ActiveCampaignSelectionMutationLease initializedLease = null,
            byte[] exactSelectionJournal = null)
        {
            lifecycle = null; lifecycleBytes = null;
            if (selection == null || files == null) return false;
            if (selection.InitializationLifecycleId == Guid.Empty)
                return selection.FormatVersion != ActiveCampaignSelectionCodec.ActivationFormatVersion;
            if (initializedLease != null &&
                (initializedLease.StoreId != selection.StoreId ||
                 initializedLease.CampaignId != selection.CampaignId ||
                 initializedLease.SelectionGeneration != selection.Generation ||
                 initializedLease.AnchorKind != selection.AnchorKind ||
                 !initializedLease.SelectionAnchor.Equals(selection.AnchorReference) ||
                 !ReferenceEquals(initializedLease.Files, files) ||
                 !string.Equals(Path.GetFullPath(initializedLease.CatalogRoot),
                     Path.GetFullPath(catalogRoot), StringComparison.Ordinal) ||
                 !string.Equals(Path.GetFullPath(initializedLease.StoreRoot),
                     Path.GetFullPath(storeRoot), StringComparison.Ordinal) ||
                 !initializedLease.IsLeaseCustodyCurrent())) return false;
            if (selection.FormatVersion != ActiveCampaignSelectionCodec.ActivationFormatVersion ||
                !ActiveCampaignSelectionCodec.TryEncode(selection, out byte[] selectionBytes) ||
                !ActorOperationIntervalLifecycleStore.TryReadLifecycle(files, catalogRoot,
                    selection.CampaignId, out lifecycle, out lifecycleBytes, out bool present) ||
                !present || lifecycle == null || lifecycle.LifecycleId != selection.InitializationLifecycleId ||
                lifecycle.CampaignId != selection.CampaignId || lifecycle.StoreId != selection.StoreId ||
                lifecycle.SelectionGeneration != selection.Generation ||
                lifecycle.AnchorKind != selection.AnchorKind ||
                !lifecycle.SelectionAnchor.Equals(selection.AnchorReference) ||
                !ActiveCampaignSelectionCodec.BytesEqual(lifecycle.GetAnchorDigest(),
                    selection.GetEvidenceDigest()) ||
                lifecycle.SourceSeedId != selection.InitializationLifecycleId ||
                !ActorOperationIntervalLifecycleStore.TryReadSeed(files, storeRoot,
                    selection.CampaignId, lifecycle.SourceSeedId,
                    lifecycle.GetSourceSeedDigest(), out ActorOperationIntervalEnrollmentSeed seed) ||
                seed.AnchorKind != selection.AnchorKind || seed.StoreId != selection.StoreId ||
                seed.CampaignId != selection.CampaignId ||
                seed.SourceKind != (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit
                    ? ActorOperationIntervalEnrollmentSourceKind.LocalCommit
                    : ActorOperationIntervalEnrollmentSourceKind.ReplicaInstall) ||
                !TryVerifySeedSourceForCurrentHead(storeRoot, seed, files,
                    initializedLease, exactSelectionJournal) ||
                !ActorOperationIntervalLifecycleStore.TryReadUsedRecord(files, storeRoot,
                    selection.CampaignId, lifecycle.SourceSeedId, selectionBytes)) return false;
            return initializedLease == null || initializedLease.IsLeaseCustodyCurrent();
        }

        private static bool TryVerifySeedSourceForCurrentHead(string storeRoot,
            ActorOperationIntervalEnrollmentSeed seed, ICheckpointPublicationFiles files,
            ActiveCampaignSelectionMutationLease initializedLease = null,
            byte[] exactSelectionJournal = null)
        {
            if (string.IsNullOrEmpty(storeRoot) || seed == null || files == null ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out _, out Guid storeId) || storeId == Guid.Empty ||
                seed.StoreId != storeId)
                return false;
            CampaignRevisionReference currentHead = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, seed.CampaignId),
                files, out bool headPresent);
            if (!headPresent || currentHead == null ||
                currentHead.CampaignId != seed.CampaignId) return false;
            if (seed.Reference.Equals(currentHead))
                return initializedLease == null || initializedLease.IsLeaseCustodyCurrent();
            CheckpointCommittedSnapshot snapshot;
            if (initializedLease != null)
            {
                if (!currentHead.Equals(initializedLease.CurrentHead) ||
                    !CheckpointPublicationStore.TryOpenCommittedForInitializedInterval(
                        initializedLease, out snapshot, out _) || snapshot == null) return false;
            }
            else if (exactSelectionJournal != null)
            {
                if (!CheckpointPublicationStore.TryOpenCommittedForSelectionRecoveryUnderLease(
                        storeRoot, currentHead, files, exactSelectionJournal,
                        out snapshot, out _) || snapshot == null) return false;
            }
            else if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                         currentHead, files, out snapshot, out _) || snapshot == null) return false;
            using (snapshot)
            {
                bool valid = ActorOperationIntervalLifecycleStore.TryValidateSeedSourceForCurrentHead(
                    seed, snapshot, storeRoot, files);
                return valid && (initializedLease == null ||
                    initializedLease.IsLeaseCustodyCurrent());
            }
        }

        private static bool HasAnyIntervalEvidence(string catalogRoot, string selectedStoreRoot,
            Guid oldStoreId, Guid campaignId, ICheckpointPublicationFiles files)
        {
            string oldStoreRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot, oldStoreId);
            return EntityExists(files, ActorOperationIntervalLifecycleStore.CatalogAnchorPath(
                    catalogRoot, campaignId)) ||
                EntityExists(files, ActorOperationIntervalLifecycleStore.CampaignStoragePath(
                    oldStoreRoot, campaignId)) ||
                EntityExists(files, ActorOperationIntervalLifecycleStore.CampaignStoragePath(
                    selectedStoreRoot, campaignId)) ||
                EntityExists(files, ActorOperationIntervalLifecycleStore.LifecyclePath(
                    catalogRoot, campaignId));
        }

        private static bool EntityExists(ICheckpointPublicationFiles files, string path)
        {
            try { return files.FileExists(path) || files.DirectoryExists(path); }
            catch (Exception) { return true; }
        }

        private static bool TryValidateExpectedReceivedHeadUnderLease(string storeRoot,
            ActiveCampaignSelectionRecord expectedSelection,
            CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionFailure failure)
        {
            failure = ActiveCampaignSelectionFailure.StoreUnavailable;
            if (string.IsNullOrEmpty(storeRoot) || expectedSelection == null ||
                expectedHead == null || files == null ||
                expectedSelection.CampaignId != expectedHead.CampaignId) return false;
            try
            {
                Guid storeId = expectedSelection.StoreId;
                string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                    expectedSelection.CampaignId);
                string publicationJournal = CheckpointPublicationStore.JournalPath(
                    storeRoot, expectedSelection.CampaignId);
                if (!CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                        storeId, storeRoot, files) ||
                    CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) ||
                    files.FileExists(publicationJournal) || files.DirectoryExists(publicationJournal) ||
                    HasActiveSelectionJournalForStoreRoot(storeRoot,
                        expectedSelection.CampaignId, files))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                CampaignRevisionReference currentHead = CheckpointPublicationStore.ReadHead(
                    headPath, files, out bool headPresent);
                if (!headPresent || currentHead == null ||
                    currentHead.CampaignId != expectedSelection.CampaignId ||
                    !currentHead.Equals(expectedHead))
                {
                    failure = ActiveCampaignSelectionFailure.GenerationConflict;
                    return false;
                }
                if (!TryVerifyAnchorEvidenceUnderLease(storeId, storeRoot,
                        expectedSelection.AnchorReference, expectedSelection.AnchorKind,
                        expectedSelection.GetEvidenceDigest(), files) ||
                    !CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                        expectedHead, files, out CheckpointCommittedSnapshot snapshot, out _) ||
                    snapshot == null)
                {
                    failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                    return false;
                }
                using (snapshot) { }
                failure = ActiveCampaignSelectionFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Read-only check of a retired selection journal for one campaign. Call
        /// under the catalog lease. Returns true when the retired path is absent or
        /// its decoded prior/proposed bytes still name the current selection; a
        /// malformed, mismatched or orphaned journal is reported as not valid. It
        /// never reaffirms, repairs or deletes the evidence.
        /// </summary>
        internal static bool TryValidateRetiredSelectionReadOnly(string root,
            Guid campaignId, ICheckpointPublicationFiles files,
            out bool present, out bool valid)
        {
            present = false;
            valid = false;
            if (campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath)) return false;
            string retiredPath = RetiredJournalPath(rootPath, campaignId);
            if (!files.FileExists(retiredPath))
            {
                valid = !files.DirectoryExists(retiredPath);
                return valid;
            }
            present = true;
            if (files.DirectoryExists(retiredPath)) return true;
            if (!TryReadBounded(files, retiredPath, JournalMaximumBytes,
                    out byte[] terminalBytes) ||
                !TryDecodeJournal(terminalBytes, campaignId,
                    out byte[] priorBytes, out byte[] proposedBytes) ||
                !TryReadOptionalBytes(files, SelectionPath(rootPath, campaignId),
                    ActiveCampaignSelectionCodec.MaximumEncodedSize,
                    out byte[] currentBytes)) return true;
            bool prior = priorBytes == null && currentBytes == null ||
                priorBytes != null &&
                    ActiveCampaignSelectionCodec.BytesEqual(priorBytes, currentBytes);
            bool proposed = proposedBytes != null && currentBytes != null &&
                ActiveCampaignSelectionCodec.BytesEqual(proposedBytes, currentBytes);
            valid = prior || proposed;
            return true;
        }

        /// <summary>
        /// Reads the exact visible selection without acquiring another lease or
        /// repairing evidence. The caller must already hold the catalog
        /// publication lease. A live selection journal, malformed retired
        /// disposition, absent record, or unsafe selection file is refused.
        /// </summary>
        internal static bool TryReadSelectionReadOnlyUnderLease(string root,
            Guid campaignId, ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection)
        {
            selection = null;
            if (campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath)) return false;
            string journalPath = JournalPath(rootPath, campaignId);
            if (files.FileExists(journalPath) || files.DirectoryExists(journalPath))
                return false;
            if (!TryValidateRetiredSelectionReadOnly(rootPath, campaignId, files,
                    out _, out bool retiredValid) || !retiredValid) return false;
            string path = SelectionPath(rootPath, campaignId);
            if (files.DirectoryExists(path) ||
                !TryReadBounded(files, path, ActiveCampaignSelectionCodec.MaximumEncodedSize,
                    out byte[] bytes) ||
                !ActiveCampaignSelectionCodec.TryDecode(bytes,
                    out ActiveCampaignSelectionRecord decoded) || decoded == null ||
                decoded.CampaignId != campaignId) return false;
            selection = decoded;
            return true;
        }

        internal static bool TryReadSelection(string root, Guid campaignId,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection,
            out ActiveCampaignSelectionFailure failure)
        {
            selection = null;
            failure = ActiveCampaignSelectionFailure.InvalidRoot;
            if (campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath)) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
            using (lease)
            {
                if (!EnsureDirectory(files, Path.Combine(rootPath, ManagedDirectoryName)))
                {
                    failure = ActiveCampaignSelectionFailure.StorageFailure;
                    return false;
                }
                if (!TryReestablishRetiredDispositionUnderLease(rootPath, campaignId, files))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (files.FileExists(JournalPath(rootPath, campaignId)) ||
                    files.DirectoryExists(JournalPath(rootPath, campaignId)))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (!TryReadRecord(files, SelectionPath(rootPath, campaignId), campaignId,
                        out selection, out bool present))
                {
                    failure = ActiveCampaignSelectionFailure.InvalidRecord;
                    return false;
                }
                failure = present ? ActiveCampaignSelectionFailure.None : ActiveCampaignSelectionFailure.Missing;
                return present;
            }
        }

        internal static bool TryRecoverSelection(string root, Guid campaignId,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecoveryOutcome outcome,
            out ActiveCampaignSelectionFailure failure)
            => TryRecoverSelectionCore(root, campaignId, files, false, null, null,
                out outcome, out failure);

        /// <summary>
        /// Recovers a selection journal only when its exact prior/proposed records
        /// match the supplied intent. The comparison is made under the catalog
        /// lease that performs recovery, so a substituted journal is left untouched.
        /// </summary>
        internal static bool TryRecoverSelectionExactJournal(string root, Guid campaignId,
            ICheckpointPublicationFiles files, byte[] expectedPriorBytes,
            byte[] expectedProposedBytes,
            out ActiveCampaignSelectionRecoveryOutcome outcome,
            out ActiveCampaignSelectionFailure failure)
        {
            outcome = ActiveCampaignSelectionRecoveryOutcome.Ambiguous;
            failure = ActiveCampaignSelectionFailure.InvalidRecord;
            if (campaignId == Guid.Empty || expectedProposedBytes == null ||
                !ActiveCampaignSelectionCodec.TryDecode(expectedProposedBytes,
                    out ActiveCampaignSelectionRecord expectedProposed) ||
                expectedProposed == null || expectedProposed.CampaignId != campaignId ||
                expectedPriorBytes != null &&
                    (!ActiveCampaignSelectionCodec.TryDecode(expectedPriorBytes,
                        out ActiveCampaignSelectionRecord expectedPrior) ||
                     expectedPrior == null || expectedPrior.CampaignId != campaignId))
                return false;
            return TryRecoverSelectionCore(root, campaignId, files, true,
                expectedPriorBytes, expectedProposedBytes, out outcome, out failure);
        }

        private static bool TryRecoverSelectionCore(string root, Guid campaignId,
            ICheckpointPublicationFiles files, bool requireExactJournal,
            byte[] expectedPriorBytes, byte[] expectedProposedBytes,
            out ActiveCampaignSelectionRecoveryOutcome outcome,
            out ActiveCampaignSelectionFailure failure)
        {
            outcome = ActiveCampaignSelectionRecoveryOutcome.Ambiguous;
            failure = ActiveCampaignSelectionFailure.InvalidRoot;
            if (campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath)) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease lease, out _))
            {
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
            using (lease)
            {
                string journalPath = JournalPath(rootPath, campaignId);
                if (files.DirectoryExists(journalPath))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (!files.FileExists(journalPath))
                {
                    string retiredPath = RetiredJournalPath(rootPath, campaignId);
                    if (files.DirectoryExists(retiredPath))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (files.FileExists(retiredPath))
                    {
                        if (!TryReadBounded(files, retiredPath, JournalMaximumBytes,
                                out byte[] retiredBytes) ||
                            !TryDecodeJournal(retiredBytes, campaignId,
                                out byte[] retiredPrior, out byte[] retiredProposed) ||
                            requireExactJournal &&
                                (!OptionalBytesEqual(retiredPrior, expectedPriorBytes) ||
                                 !ActiveCampaignSelectionCodec.BytesEqual(retiredProposed,
                                     expectedProposedBytes)) ||
                            !TryReadOptionalBytes(files,
                                SelectionPath(rootPath, campaignId),
                                ActiveCampaignSelectionCodec.MaximumEncodedSize,
                                out byte[] retiredCurrentBytes))
                        {
                            failure = ActiveCampaignSelectionFailure.Ambiguous;
                            return false;
                        }
                        bool retiredSelected = ActiveCampaignSelectionCodec.BytesEqual(
                            retiredCurrentBytes, retiredProposed);
                        bool retiredNotSelected =
                            retiredPrior == null && retiredCurrentBytes == null ||
                            retiredPrior != null && ActiveCampaignSelectionCodec.BytesEqual(
                                retiredCurrentBytes, retiredPrior);
                        if (!retiredSelected && !retiredNotSelected ||
                            !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                                retiredPath, retiredBytes, JournalMaximumBytes))
                        {
                            failure = ActiveCampaignSelectionFailure.Ambiguous;
                            return false;
                        }
                        if (retiredSelected)
                        {
                            if (!ActiveCampaignSelectionCodec.TryDecode(retiredProposed,
                                    out ActiveCampaignSelectionRecord retiredSelection) ||
                                retiredSelection == null)
                            {
                                failure = ActiveCampaignSelectionFailure.Ambiguous;
                                return false;
                            }
                            if (retiredSelection.InitializationLifecycleId == Guid.Empty)
                            {
                                outcome = ActiveCampaignSelectionRecoveryOutcome.Selected;
                                failure = ActiveCampaignSelectionFailure.None;
                                return true;
                            }
                            string retiredStoreRoot = CheckpointReplicaInstallStore.StoreRootPath(
                                rootPath, retiredSelection.StoreId);
                            if (!CheckpointPublicationLease.TryAcquire(retiredStoreRoot,
                                    out CheckpointPublicationLease retiredStoreLease, out _))
                            {
                                failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                                return false;
                            }
                            using (retiredStoreLease)
                            {
                                if (!TryValidateRetiredSelectedUnderHeldLeases(rootPath,
                                        retiredStoreRoot, retiredSelection, retiredBytes,
                                        files, lease, retiredStoreLease, out _))
                                {
                                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                                    return false;
                                }
                            }
                        }
                        outcome = retiredSelected
                            ? ActiveCampaignSelectionRecoveryOutcome.Selected
                            : ActiveCampaignSelectionRecoveryOutcome.NotSelected;
                        failure = ActiveCampaignSelectionFailure.None;
                        return true;
                    }
                    outcome = ActiveCampaignSelectionRecoveryOutcome.None;
                    failure = ActiveCampaignSelectionFailure.None;
                    return true;
                }
                if (!TryReadBounded(files, journalPath, JournalMaximumBytes,
                        out byte[] journalBytes) ||
                    !TryDecodeJournal(journalBytes, campaignId, out byte[] priorBytes,
                        out byte[] proposedBytes) ||
                    requireExactJournal &&
                        (!OptionalBytesEqual(priorBytes, expectedPriorBytes) ||
                         !ActiveCampaignSelectionCodec.BytesEqual(proposedBytes,
                             expectedProposedBytes)) ||
                    !ActiveCampaignSelectionCodec.TryDecode(proposedBytes,
                        out ActiveCampaignSelectionRecord proposed) ||
                    !proposed.CampaignId.Equals(campaignId))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                string recordPath = SelectionPath(rootPath, campaignId);
                if (!TryReadOptionalBytes(files, recordPath,
                        ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] currentBytes))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                bool isProposed = ActiveCampaignSelectionCodec.BytesEqual(currentBytes, proposedBytes);
                bool isPrior = (priorBytes == null && currentBytes == null) ||
                    priorBytes != null && ActiveCampaignSelectionCodec.BytesEqual(currentBytes, priorBytes);
                if (!isProposed && !isPrior)
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }

                if (isPrior)
                {
                    // The catalog name never crossed the selection linearization
                    // point. Preserve the exact prior mapping (including absence)
                    // and retire this attempt as not selected. The candidate is
                    // merely unselected evidence here; recovery must not require
                    // that destination to remain available or healthy.
                    string priorRecordPath = SelectionPath(rootPath, campaignId);
                    if (priorBytes != null &&
                        !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                            priorRecordPath, priorBytes, ActiveCampaignSelectionCodec.MaximumEncodedSize) ||
                        priorBytes == null &&
                            (files.FileExists(priorRecordPath) || files.DirectoryExists(priorRecordPath)) ||
                        !TryReadOptionalBytes(files, priorRecordPath,
                            ActiveCampaignSelectionCodec.MaximumEncodedSize,
                            out byte[] reaffirmedPrior) ||
                        !OptionalBytesEqual(reaffirmedPrior, priorBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!CheckpointPublicationStore.TryRetireExactJournalUnderLease(files,
                            journalPath, RetiredJournalPath(rootPath, campaignId), journalBytes,
                            JournalMaximumBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.StorageFailure;
                        return false;
                    }
                    if (!TryReadOptionalBytes(files, priorRecordPath,
                            ActiveCampaignSelectionCodec.MaximumEncodedSize,
                            out byte[] afterRetirement) ||
                        !OptionalBytesEqual(afterRetirement, priorBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    outcome = ActiveCampaignSelectionRecoveryOutcome.NotSelected;
                    failure = ActiveCampaignSelectionFailure.None;
                    return true;
                }

                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(rootPath,
                    proposed.StoreId);
                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out CheckpointPublicationLease storeLease, out _))
                {
                    failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                    return false;
                }
                using (storeLease)
                {
                    if (!TryFinishReplicaEnrollmentRebind(rootPath, storeRoot, priorBytes,
                            proposed, proposedBytes, files))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!TryValidateSelectedStoreUnderLease(rootPath, storeRoot,
                            proposed, files, journalBytes, lease, storeLease))
                    {
                        // The mapping is forward-only once swapped. Preserve the
                        // proposed record and journal if its exact destination is
                        // absent, changed, or still in an unrelated transaction.
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    // The exact proposed mapping crossed the catalog linearization
                    // point, so recovery is forward-only from this branch.
                    // Reaffirm it before retiring the intent.
                    if (!WriteAtomic(files, recordPath, proposedBytes, true))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!TryReadRecord(files, recordPath, campaignId,
                            out ActiveCampaignSelectionRecord installed,
                            out bool installedPresent) || !installedPresent ||
                        !installed.ExactlyEquals(proposed) ||
                        !TryValidateSelectedStoreUnderLease(rootPath, storeRoot,
                            proposed, files, journalBytes, lease, storeLease))
                    {
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    if (!CheckpointPublicationStore.TryRetireExactJournalUnderLease(files,
                            journalPath, RetiredJournalPath(rootPath, campaignId), journalBytes,
                            JournalMaximumBytes))
                    {
                        failure = ActiveCampaignSelectionFailure.StorageFailure;
                        return false;
                    }
                    if (proposed.InitializationLifecycleId != Guid.Empty &&
                        !TryValidateRetiredSelectedUnderHeldLeases(rootPath, storeRoot,
                            proposed, journalBytes, files, lease, storeLease,
                            out CampaignRevisionReference validatedHead))
                    {
                        TryReopenActiveJournalAfterFailedSelectionFence(files,
                            rootPath, storeRoot, journalPath,
                            RetiredJournalPath(rootPath, campaignId), proposed,
                            validatedHead, lease, storeLease, journalBytes);
                        failure = ActiveCampaignSelectionFailure.Ambiguous;
                        return false;
                    }
                    outcome = ActiveCampaignSelectionRecoveryOutcome.Selected;
                    failure = ActiveCampaignSelectionFailure.None;
                    return true;
                }
            }
        }

        // A journal whose proposed record already crossed and that moves an
        // enrolled replica to another store is a member following the host's
        // newer checkpoint; it stopped before its lifecycle moved. Finish that
        // move here. Any other transaction passes through unchanged.
        private static bool TryFinishReplicaEnrollmentRebind(string rootPath,
            string storeRoot, byte[] priorBytes, ActiveCampaignSelectionRecord proposed,
            byte[] proposedBytes, ICheckpointPublicationFiles files)
        {
            if (proposed == null || priorBytes == null || proposedBytes == null ||
                proposed.InitializationLifecycleId == Guid.Empty ||
                proposed.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                !ActiveCampaignSelectionCodec.TryDecode(priorBytes,
                    out ActiveCampaignSelectionRecord prior) || prior == null ||
                prior.InitializationLifecycleId == Guid.Empty ||
                prior.AnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall ||
                prior.StoreId == proposed.StoreId) return true;
            return ActorOperationIntervalLifecycleStore.TryRebindReservedReplicaEnrollment(
                files, rootPath, CheckpointReplicaInstallStore.StoreRootPath(rootPath, prior.StoreId),
                storeRoot, prior, proposedBytes, out ActorOperationIntervalLifecycleRecord _);
        }

        private static bool TryValidateSelectedStoreUnderLease(string rootPath,
            string storeRoot, ActiveCampaignSelectionRecord proposed,
            ICheckpointPublicationFiles files, byte[] exactJournal,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease)
        {
            if (proposed == null || files == null || exactJournal == null ||
                !ActiveCampaignSelectionCodec.TryEncode(proposed,
                    out byte[] proposedBytes) ||
                !TryCaptureSelectedDispositionDirectories(rootPath, storeRoot,
                    proposed.CampaignId,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        catalogEvidence,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        storeEvidence) ||
                !TryCapturePermittedRetiredSelectionJournal(rootPath,
                    proposed.CampaignId, exactJournal, files,
                    out byte[] expectedRetiredJournal) ||
                !CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                    proposed.StoreId, storeRoot, files) ||
                HasActiveInstallOrPublicationJournal(storeRoot,
                    proposed.CampaignId, files)) return false;
            CampaignRevisionReference before = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, proposed.CampaignId),
                files, out bool present);
            if (!present || before == null || before.CampaignId != proposed.CampaignId ||
                proposed.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    !before.Equals(proposed.AnchorReference) ||
                !CheckpointPublicationStore.TryOpenCommittedForSelectionRecoveryUnderLease(
                    storeRoot, before, files, exactJournal,
                    out CheckpointCommittedSnapshot snapshot, out _) || snapshot == null)
                return false;
            bool disposed;
            using (snapshot) disposed = DisposeSnapshot(snapshot);
            if (!disposed || !TryVerifyAnchorEvidenceUnderLease(proposed.StoreId,
                    storeRoot, proposed.AnchorReference, proposed.AnchorKind,
                    proposed.GetEvidenceDigest(), files)) return false;
            CampaignRevisionReference after = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, proposed.CampaignId),
                files, out bool stillPresent);
            if (!stillPresent || after == null || !after.Equals(before) ||
                HasActiveInstallOrPublicationJournal(storeRoot, proposed.CampaignId, files) ||
                !IsExactActiveSelectionJournalForStoreRoot(storeRoot, proposed.CampaignId,
                    files, exactJournal) ||
                !CampaignLineageCodec.TryEncodeReference(before,
                    out byte[] expectedHeadBytes, out _)) return false;
            if (proposed.InitializationLifecycleId != Guid.Empty &&
                (!TryVerifyLifecycleForSelection(rootPath, storeRoot, proposed,
                    files, out _, out _, null, exactJournal) ||
                 !ActorOperationIntervalLifecycleStore.TryVerifySelectionObligationPhysical(
                    rootPath, storeRoot, proposed, proposedBytes, catalogLease,
                    storeLease))) return false;
            // Obligation validation includes callbacks. Close the selected
            // record, captured commit head, and journal disposition with direct
            // bounded reads only after that callback-bearing pass is complete.
            return TryVerifySelectedDispositionPhysical(rootPath, storeRoot,
                proposed, proposedBytes, expectedHeadBytes, exactJournal,
                expectedRetiredJournal, false, catalogLease, storeLease,
                catalogEvidence, storeEvidence);
        }

        private static bool TryValidateRetiredSelectedUnderHeldLeases(string rootPath,
            string storeRoot, ActiveCampaignSelectionRecord selected,
            byte[] exactRetiredJournal, ICheckpointPublicationFiles files,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease,
            out CampaignRevisionReference validatedHead)
        {
            validatedHead = null;
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                selected == null || exactRetiredJournal == null || files == null ||
                selected.InitializationLifecycleId == Guid.Empty ||
                !ActiveCampaignSelectionCodec.TryEncode(selected, out byte[] selectedBytes) ||
                !TryCaptureSelectedDispositionDirectories(rootPath, storeRoot,
                    selected.CampaignId,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        catalogEvidence,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        storeEvidence) ||
                !TryReadBounded(files, RetiredJournalPath(rootPath, selected.CampaignId),
                    JournalMaximumBytes, out byte[] retiredBefore) ||
                !ActiveCampaignSelectionCodec.BytesEqual(retiredBefore, exactRetiredJournal) ||
                !TryReadOptionalBytes(files, SelectionPath(rootPath, selected.CampaignId),
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] currentSelection) ||
                !ActiveCampaignSelectionCodec.BytesEqual(currentSelection, selectedBytes) ||
                HasActiveSelectionJournal(rootPath, selected.CampaignId, files) ||
                HasActiveInstallOrPublicationJournal(storeRoot, selected.CampaignId, files))
                return false;

            CampaignRevisionReference before = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, selected.CampaignId),
                files, out bool headPresent);
            validatedHead = before;
            if (!headPresent || before == null || before.CampaignId != selected.CampaignId ||
                selected.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    !before.Equals(selected.AnchorReference) ||
                !CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                    before, files, out CheckpointCommittedSnapshot snapshot, out _) ||
                snapshot == null) return false;
            bool disposed;
            using (snapshot) disposed = DisposeSnapshot(snapshot);
            if (!disposed || !TryVerifyAnchorEvidenceUnderLease(selected.StoreId,
                    storeRoot, selected.AnchorReference, selected.AnchorKind,
                    selected.GetEvidenceDigest(), files) ||
                !TryVerifyLifecycleForSelection(rootPath, storeRoot, selected,
                    files, out _, out _)) return false;

            CampaignRevisionReference after = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, selected.CampaignId),
                files, out bool afterPresent);
            if (!afterPresent || after == null || !after.Equals(before) ||
                HasActiveInstallOrPublicationJournal(storeRoot, selected.CampaignId, files) ||
                HasActiveSelectionJournal(rootPath, selected.CampaignId, files) ||
                !TryReadOptionalBytes(files, SelectionPath(rootPath, selected.CampaignId),
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] finalSelection) ||
                !ActiveCampaignSelectionCodec.BytesEqual(finalSelection, selectedBytes) ||
                !TryReadBounded(files, RetiredJournalPath(rootPath, selected.CampaignId),
                    JournalMaximumBytes, out byte[] retiredAfter) ||
                !ActiveCampaignSelectionCodec.BytesEqual(retiredAfter, exactRetiredJournal))
                return false;

            if (!CampaignLineageCodec.TryEncodeReference(before,
                    out byte[] expectedHeadBytes, out _) ||
                !ActorOperationIntervalLifecycleStore.TryVerifySelectionObligationPhysical(
                    rootPath, storeRoot, selected, selectedBytes, catalogLease, storeLease))
                return false;
            // The lifecycle physical pass invokes directory-marker callbacks.
            // Reclose every custody input those callbacks could change after
            // the pass, including the exact retired disposition and commit head.
            return TryVerifySelectedDispositionPhysical(rootPath, storeRoot,
                selected, selectedBytes, expectedHeadBytes, exactRetiredJournal,
                exactRetiredJournal, true, catalogLease, storeLease,
                catalogEvidence, storeEvidence);
        }

        private static bool TryValidateEnrolledSelectionNoOpUnderHeldLeases(
            string rootPath, string storeRoot,
            ActiveCampaignSelectionRecord selected,
            CampaignRevisionReference capturedHead,
            ICheckpointPublicationFiles files,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease)
        {
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                selected == null || selected.InitializationLifecycleId == Guid.Empty ||
                capturedHead == null || files == null ||
                !ActiveCampaignSelectionCodec.TryEncode(selected,
                    out byte[] selectedBytes) ||
                !CampaignLineageCodec.TryEncodeReference(capturedHead,
                    out byte[] expectedHeadBytes, out _) ||
                !TryCaptureSelectedDispositionDirectories(rootPath, storeRoot,
                    selected.CampaignId,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        catalogEvidence,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        storeEvidence) ||
                !TryReadOptionalBytes(files, SelectionPath(rootPath, selected.CampaignId),
                    ActiveCampaignSelectionCodec.MaximumEncodedSize,
                    out byte[] selectionBefore) ||
                !ActiveCampaignSelectionCodec.BytesEqual(selectionBefore, selectedBytes))
                return false;

            string retiredPath = RetiredJournalPath(rootPath, selected.CampaignId);
            if (!TryReadOptionalBytes(files, retiredPath, JournalMaximumBytes,
                    out byte[] retiredBefore) ||
                retiredBefore != null &&
                    (!TryDecodeJournal(retiredBefore, selected.CampaignId,
                        out _, out byte[] retiredProposed) ||
                     !ActiveCampaignSelectionCodec.BytesEqual(retiredProposed,
                         selectedBytes)) ||
                HasActiveSelectionJournal(rootPath, selected.CampaignId, files) ||
                HasActiveInstallOrPublicationJournal(storeRoot, selected.CampaignId, files))
                return false;

            CampaignRevisionReference currentHead = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, selected.CampaignId),
                files, out bool headPresent);
            if (!headPresent || currentHead == null || !currentHead.Equals(capturedHead) ||
                !CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                    currentHead, files, out CheckpointCommittedSnapshot snapshot, out _) ||
                snapshot == null) return false;
            bool disposed;
            using (snapshot) disposed = DisposeSnapshot(snapshot);
            if (!disposed || !TryVerifyLifecycleForSelection(rootPath, storeRoot,
                    selected, files, out _, out _) ||
                !ActorOperationIntervalLifecycleStore.TryVerifySelectionObligationPhysical(
                    rootPath, storeRoot, selected, selectedBytes,
                    catalogLease, storeLease)) return false;

            // Lifecycle verification invokes file and directory callbacks. Close
            // the exact pre-callback selection/head/journal disposition only after
            // every callback-bearing check has completed.
            return TryVerifyEnrolledSelectionNoOpPhysical(rootPath, storeRoot,
                selected, selectedBytes, expectedHeadBytes, retiredBefore,
                catalogLease, storeLease, catalogEvidence, storeEvidence);
        }

        private static bool TryVerifyEnrolledSelectionNoOpPhysical(string rootPath,
            string storeRoot, ActiveCampaignSelectionRecord selected,
            byte[] expectedSelectionBytes, byte[] expectedHeadBytes,
            byte[] expectedRetiredJournal,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                catalogEvidence,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                storeEvidence)
        {
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                selected == null || expectedSelectionBytes == null ||
                expectedHeadBytes == null || catalogLease == null ||
                !catalogLease.IsHeldFor(rootPath) || storeLease == null ||
                !storeLease.IsHeldFor(storeRoot) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;

            string selectionPath = SelectionPath(rootPath, selected.CampaignId);
            string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                selected.CampaignId);
            string activeSelectionJournal = JournalPath(rootPath, selected.CampaignId);
            string retiredSelectionJournal = RetiredJournalPath(rootPath,
                selected.CampaignId);
            string publicationJournal = CheckpointPublicationStore.JournalPath(storeRoot,
                selected.CampaignId);
            string installJournal = CheckpointReplicaInstallStore.JournalPath(storeRoot);
            if (!TryVerifyPhysicalExactBytes(selectionPath, expectedSelectionBytes,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, catalogEvidence) ||
                !TryVerifyPhysicalExactBytes(headPath, expectedHeadBytes,
                    CampaignLineageCodec.ReferenceSize, storeEvidence) ||
                !TryVerifyPhysicalAbsent(activeSelectionJournal, catalogEvidence) ||
                !TryVerifyPhysicalOptionalExactBytes(retiredSelectionJournal,
                    expectedRetiredJournal, JournalMaximumBytes, catalogEvidence) ||
                !TryVerifyPhysicalAbsent(publicationJournal, storeEvidence) ||
                !TryVerifyPhysicalAbsent(installJournal, storeEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;

            return catalogLease.IsHeldFor(rootPath) && storeLease.IsHeldFor(storeRoot);
        }

        private static bool TryCapturePermittedRetiredSelectionJournal(string rootPath,
            Guid campaignId, byte[] activeJournal, ICheckpointPublicationFiles files,
            out byte[] expectedRetiredJournal)
        {
            expectedRetiredJournal = null;
            if (string.IsNullOrEmpty(rootPath) || campaignId == Guid.Empty ||
                activeJournal == null || files == null ||
                !TryDecodeJournal(activeJournal, campaignId,
                    out byte[] activePrior, out _)) return false;

            string retiredPath = RetiredJournalPath(rootPath, campaignId);
            if (!TryReadOptionalBytes(files, retiredPath, JournalMaximumBytes,
                    out byte[] retiredJournal)) return false;
            if (retiredJournal == null) return true;
            if (!TryDecodeJournal(retiredJournal, campaignId,
                    out byte[] retiredPrior, out byte[] retiredProposed)) return false;

            // Restoration can leave byte-identical active and retired names.
            // A prior completed marker can also remain while a later selection
            // transaction is active; its terminal record must link to that
            // transaction's exact prior selection.
            bool exactRestoredCopy = ActiveCampaignSelectionCodec.BytesEqual(
                retiredJournal, activeJournal);
            bool exactSupersededTerminal = OptionalBytesEqual(activePrior,
                    retiredPrior) || OptionalBytesEqual(activePrior, retiredProposed);
            if (!exactRestoredCopy && !exactSupersededTerminal) return false;
            expectedRetiredJournal = retiredJournal;
            return true;
        }

        private static bool TryCaptureSelectedDispositionDirectories(string rootPath,
            string storeRoot, Guid campaignId,
            out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                catalogEvidence,
            out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                storeEvidence)
        {
            catalogEvidence = null;
            storeEvidence = null;
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                campaignId == Guid.Empty) return false;
            try
            {
                string recordDirectory = Path.GetDirectoryName(
                    SelectionPath(rootPath, campaignId));
                string headDirectory = Path.GetDirectoryName(
                    CheckpointPublicationStore.HeadPath(storeRoot, campaignId));
                return !string.IsNullOrEmpty(recordDirectory) &&
                    !string.IsNullOrEmpty(headDirectory) &&
                    CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                        recordDirectory, out catalogEvidence) &&
                    CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                        headDirectory, out storeEvidence);
            }
            catch (Exception) { return false; }
        }

        private static bool TryVerifySelectedDispositionPhysical(string rootPath,
            string storeRoot, ActiveCampaignSelectionRecord selected,
            byte[] selectedBytes, byte[] expectedHeadBytes, byte[] expectedJournal,
            byte[] expectedRetiredJournal, bool retiredDisposition,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                catalogEvidence,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                storeEvidence)
        {
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                selected == null || selected.CampaignId == Guid.Empty ||
                selectedBytes == null || selectedBytes.Length == 0 ||
                expectedHeadBytes == null || expectedHeadBytes.Length == 0 ||
                expectedJournal == null || expectedJournal.Length == 0 ||
                catalogLease == null || !catalogLease.IsHeldFor(rootPath) ||
                storeLease == null || !storeLease.IsHeldFor(storeRoot) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;

            string recordPath = SelectionPath(rootPath, selected.CampaignId);
            string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                selected.CampaignId);
            string activeSelectionJournal = JournalPath(rootPath, selected.CampaignId);
            string retiredSelectionJournal = RetiredJournalPath(rootPath,
                selected.CampaignId);
            string publicationJournal = CheckpointPublicationStore.JournalPath(storeRoot,
                selected.CampaignId);
            string installJournal = CheckpointReplicaInstallStore.JournalPath(storeRoot);
            string expectedSelectionJournal = retiredDisposition
                ? retiredSelectionJournal : activeSelectionJournal;
            if (!TryVerifyPhysicalExactBytes(recordPath, selectedBytes,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, catalogEvidence) ||
                !TryVerifyPhysicalExactBytes(headPath, expectedHeadBytes,
                    CampaignLineageCodec.ReferenceSize, storeEvidence) ||
                !TryVerifyPhysicalExactBytes(expectedSelectionJournal, expectedJournal,
                    JournalMaximumBytes, catalogEvidence) ||
                !(retiredDisposition
                    ? TryVerifyPhysicalAbsent(activeSelectionJournal, catalogEvidence)
                    : TryVerifyPhysicalOptionalExactBytes(retiredSelectionJournal,
                        expectedRetiredJournal, JournalMaximumBytes, catalogEvidence)) ||
                !TryVerifyPhysicalAbsent(publicationJournal, storeEvidence) ||
                !TryVerifyPhysicalAbsent(installJournal, storeEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;

            // These are passive checks of the exact original lease objects,
            // after all callbacks and direct physical reads have completed.
            return catalogLease.IsHeldFor(rootPath) && storeLease.IsHeldFor(storeRoot);
        }

        private static bool TryVerifyPhysicalAbsent(string path,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence evidence)
        {
            if (string.IsNullOrEmpty(path) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    evidence)) return false;
            try
            {
                File.GetAttributes(path);
                return false;
            }
            catch (FileNotFoundException)
            {
                return CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    evidence);
            }
            catch (Exception) { return false; }
        }

        private static bool TryVerifyPhysicalOptionalExactBytes(string path,
            byte[] expected, int maximumBytes,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence evidence)
        {
            if (string.IsNullOrEmpty(path) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    evidence)) return false;
            try
            {
                File.GetAttributes(path);
                return expected != null && TryVerifyPhysicalExactBytes(path,
                    expected, maximumBytes, evidence);
            }
            catch (FileNotFoundException)
            {
                return expected == null &&
                    CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                        evidence);
            }
            catch (Exception) { return false; }
        }

        private static bool TryReopenActiveJournalAfterFailedSelectionFence(
            ICheckpointPublicationFiles files, string rootPath, string storeRoot,
            string journalPath, string retiredPath,
            ActiveCampaignSelectionRecord selected,
            CampaignRevisionReference selectedHead,
            CheckpointPublicationLease catalogLease,
            CheckpointPublicationLease storeLease, byte[] exactJournal)
        {
            if (files == null || string.IsNullOrEmpty(rootPath) ||
                string.IsNullOrEmpty(storeRoot) || selected == null ||
                selectedHead == null || selectedHead.CampaignId != selected.CampaignId ||
                catalogLease == null || !catalogLease.IsHeldFor(rootPath) ||
                storeLease == null || !storeLease.IsHeldFor(storeRoot) ||
                !ActiveCampaignSelectionCodec.TryEncode(selected, out byte[] selectedBytes) ||
                !CampaignLineageCodec.TryEncodeReference(selectedHead,
                    out byte[] selectedHeadBytes, out _) ||
                string.IsNullOrEmpty(journalPath) ||
                string.IsNullOrEmpty(retiredPath) || exactJournal == null ||
                exactJournal.Length == 0 || exactJournal.Length > JournalMaximumBytes)
                return false;

            string recordPath = SelectionPath(rootPath, selected.CampaignId);
            string headPath = CheckpointPublicationStore.HeadPath(storeRoot,
                selected.CampaignId);
            string catalogDirectory = Path.GetDirectoryName(recordPath);
            string storeDirectory = Path.GetDirectoryName(headPath);
            if (string.IsNullOrEmpty(catalogDirectory) || string.IsNullOrEmpty(storeDirectory) ||
                !CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                    catalogDirectory, out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        catalogEvidence) ||
                !CheckpointPublicationDurability.TryCaptureExistingDirectoryReadOnlyEvidence(
                    storeDirectory, out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        storeEvidence) ||
                !TryVerifySelectionJournalRestorationFence(rootPath, storeRoot,
                    recordPath, headPath, journalPath, retiredPath, selectedBytes,
                    selectedHeadBytes, exactJournal, null, catalogLease, storeLease,
                    catalogEvidence, storeEvidence)) return false;

            string temporaryPath = journalPath + ".restore-pending-" +
                Guid.NewGuid().ToString("N");
            // The active journal remains absent while the staged recovery
            // obligation is written. All marker callbacks run before the final
            // callback-free source, stage, directory-identity and lease fence.
            if (!WriteNew(files, temporaryPath, exactJournal) ||
                !ValidateSelectionRestorationDirectories(catalogDirectory, storeDirectory) ||
                !TryVerifySelectionJournalRestorationFence(rootPath, storeRoot,
                    recordPath, headPath, journalPath, retiredPath, selectedBytes,
                    selectedHeadBytes, exactJournal, temporaryPath, catalogLease,
                    storeLease, catalogEvidence, storeEvidence)) return false;
            try { files.Move(temporaryPath, journalPath); }
            catch (Exception) { return false; }

            return TryVerifySelectionJournalInstalledPhysical(rootPath, storeRoot,
                recordPath, headPath, journalPath, retiredPath, temporaryPath,
                selectedBytes, selectedHeadBytes, exactJournal, catalogLease,
                storeLease, catalogEvidence, storeEvidence);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ValidateSelectionRestorationDirectories(
            string catalogDirectory, string storeDirectory)
        {
            return !string.IsNullOrEmpty(catalogDirectory) &&
                !string.IsNullOrEmpty(storeDirectory) &&
                CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                    catalogDirectory) &&
                (string.Equals(Path.GetFullPath(catalogDirectory),
                     Path.GetFullPath(storeDirectory),
                     Path.DirectorySeparatorChar == '\\'
                         ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                 CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                     storeDirectory));
        }

        private static bool TryVerifySelectionJournalRestorationFence(string rootPath,
            string storeRoot, string recordPath, string headPath, string journalPath,
            string retiredPath, byte[] selectedBytes, byte[] selectedHeadBytes,
            byte[] exactJournal, string temporaryPath,
            CheckpointPublicationLease catalogLease, CheckpointPublicationLease storeLease,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence catalogEvidence,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence storeEvidence)
        {
            if (catalogLease == null || !catalogLease.IsHeldFor(rootPath) ||
                storeLease == null || !storeLease.IsHeldFor(storeRoot) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence) ||
                Directory.Exists(recordPath) || Directory.Exists(headPath) ||
                Directory.Exists(journalPath) || Directory.Exists(retiredPath) ||
                File.Exists(journalPath) ||
                !TryVerifyPhysicalExactBytes(recordPath, selectedBytes,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, catalogEvidence) ||
                !TryVerifyPhysicalExactBytes(headPath, selectedHeadBytes,
                    CampaignLineageCodec.ReferenceSize, storeEvidence) ||
                !TryVerifyPhysicalExactBytes(retiredPath, exactJournal,
                    JournalMaximumBytes, catalogEvidence) ||
                !string.IsNullOrEmpty(temporaryPath) &&
                    !TryVerifyPhysicalExactBytes(temporaryPath, exactJournal,
                        JournalMaximumBytes, catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;
            // These are passive checks of the exact original lease objects,
            // after all marker callbacks and direct physical reads.
            return catalogLease.IsHeldFor(rootPath) && storeLease.IsHeldFor(storeRoot);
        }

        private static bool TryVerifySelectionJournalInstalledPhysical(string rootPath,
            string storeRoot, string recordPath, string headPath, string journalPath,
            string retiredPath, string temporaryPath, byte[] selectedBytes,
            byte[] selectedHeadBytes, byte[] exactJournal,
            CheckpointPublicationLease catalogLease, CheckpointPublicationLease storeLease,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence catalogEvidence,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence storeEvidence)
        {
            if (catalogLease == null || !catalogLease.IsHeldFor(rootPath) ||
                storeLease == null || !storeLease.IsHeldFor(storeRoot) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence) ||
                Directory.Exists(recordPath) || Directory.Exists(headPath) ||
                Directory.Exists(journalPath) || Directory.Exists(retiredPath) ||
                Directory.Exists(temporaryPath) ||
                !TryVerifyPhysicalExactBytes(recordPath, selectedBytes,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, catalogEvidence) ||
                !TryVerifyPhysicalExactBytes(headPath, selectedHeadBytes,
                    CampaignLineageCodec.ReferenceSize, storeEvidence) ||
                !TryVerifyPhysicalExactBytes(retiredPath, exactJournal,
                    JournalMaximumBytes, catalogEvidence) ||
                !TryVerifyPhysicalExactBytes(journalPath, exactJournal,
                    JournalMaximumBytes, catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;
            return catalogLease.IsHeldFor(rootPath) && storeLease.IsHeldFor(storeRoot);
        }

        private static bool TryVerifyPhysicalExactBytes(string path, byte[] expected,
            int maximumBytes,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence evidence)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || expected == null ||
                    expected.Length == 0 || expected.Length > maximumBytes ||
                    evidence == null ||
                    !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                        evidence) ||
                    !File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (var stream = new FileStream(path, FileMode.Open,
                           FileAccess.Read, FileShare.Read))
                {
                    long length = stream.Length;
                    if (length != expected.Length || length > maximumBytes) return false;
                    byte[] actual = new byte[expected.Length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int count = stream.Read(actual, offset, actual.Length - offset);
                        if (count <= 0 || count > actual.Length - offset) return false;
                        offset += count;
                    }
                    return stream.ReadByte() == -1 &&
                        ActiveCampaignSelectionCodec.BytesEqual(actual, expected) &&
                        CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                            evidence);
                }
            }
            catch (Exception) { return false; }
        }

        private static bool TryVerifyAnchorEvidenceUnderLease(Guid storeId,
            string storeRoot, CampaignRevisionReference anchorReference,
            ActiveCampaignSelectionAnchorKind kind, byte[] expectedDigest,
            ICheckpointPublicationFiles files)
        {
            if (storeId == Guid.Empty || anchorReference == null || expectedDigest == null ||
                files == null) return false;
            if (kind == ActiveCampaignSelectionAnchorKind.ReplicaInstall)
                return CheckpointReplicaInstallStore.TryReopenReceiptReadOnlyUnderLease(storeId,
                        storeRoot, anchorReference, files,
                        out CheckpointReplicaInstallReceipt receipt, out _) && receipt != null &&
                    ActiveCampaignSelectionCodec.BytesEqual(receipt.GetDigest(), expectedDigest);
            if (kind == ActiveCampaignSelectionAnchorKind.LocalCommit)
                return CheckpointLocalCommitAnchorStore.TryReopenUnderLease(storeId,
                        storeRoot, anchorReference, files,
                        out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor) && anchor != null &&
                    ActiveCampaignSelectionCodec.BytesEqual(anchor.GetDigest(), expectedDigest);
            return false;
        }

        private static bool HasActiveInstallOrPublicationJournal(string storeRoot,
            Guid campaignId, ICheckpointPublicationFiles files)
        {
            string publication = CheckpointPublicationStore.JournalPath(storeRoot, campaignId);
            return files.FileExists(publication) || files.DirectoryExists(publication) ||
                CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files);
        }

        private static bool TryVerifySelectedStoreOwnershipUnderLease(string rootPath,
            Guid campaignId, ActiveCampaignSelectionRecord selection, string storeRoot,
            ICheckpointPublicationFiles files)
        {
            if (selection == null || files == null ||
                HasActiveSelectionJournal(rootPath, campaignId, files) ||
                CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) ||
                !TryReadRecord(files, SelectionPath(rootPath, campaignId), campaignId,
                    out ActiveCampaignSelectionRecord beforeAnchor, out bool beforePresent) ||
                !beforePresent || !selection.ExactlyEquals(beforeAnchor) ||
                !TryVerifyAnchorEvidenceUnderLease(selection.StoreId, storeRoot,
                    selection.AnchorReference, selection.AnchorKind,
                    selection.GetEvidenceDigest(), files)) return false;

            // Anchor reopening can invoke storage callbacks. Keep the captured
            // StoreId/generation/anchor enrolled only while the exact selection and
            // both non-publication journal fences remain unchanged afterwards.
            return !HasActiveSelectionJournal(rootPath, campaignId, files) &&
                !CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) &&
                TryReadRecord(files, SelectionPath(rootPath, campaignId), campaignId,
                    out ActiveCampaignSelectionRecord afterAnchor, out bool afterPresent) &&
                afterPresent && selection.ExactlyEquals(afterAnchor);
        }

        private static bool TryVerifySelectedStorePhysicalFence(string rootPath,
            Guid campaignId, ActiveCampaignSelectionRecord selection, string storeRoot,
            CampaignRevisionReference expectedHead, byte[] expectedPublicationJournal,
            bool publicationJournalPresent, byte[] expectedRetiredSelectionJournal,
            byte[] expectedRetiredReplicaJournal, ICheckpointPublicationFiles files,
            CheckpointPublicationLease catalogLease, CheckpointPublicationLease storeLease)
        {
            byte[] expectedHeadBytes = null;
            if (selection == null || selection.CampaignId != campaignId ||
                files == null || catalogLease == null || storeLease == null ||
                publicationJournalPresent && (expectedPublicationJournal == null ||
                    expectedPublicationJournal.Length == 0) ||
                !publicationJournalPresent && expectedPublicationJournal != null ||
                expectedHead != null && expectedHead.CampaignId != campaignId ||
                !ActiveCampaignSelectionCodec.TryEncode(selection,
                    out byte[] expectedSelectionBytes)) return false;
            if (expectedHead != null && !CampaignLineageCodec.TryEncodeReference(expectedHead,
                    out expectedHeadBytes, out _)) return false;
            if (
                !TryCaptureSelectedDispositionDirectories(rootPath, storeRoot, campaignId,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        catalogEvidence,
                    out CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence
                        storeEvidence)) return false;

            string selectionPath = SelectionPath(rootPath, campaignId);
            string headPath = CheckpointPublicationStore.HeadPath(storeRoot, campaignId);
            string selectionJournalPath = JournalPath(rootPath, campaignId);
            string retiredSelectionJournalPath = RetiredJournalPath(rootPath, campaignId);
            string publicationJournalPath = CheckpointPublicationStore.JournalPath(storeRoot,
                campaignId);
            string installJournalPath = CheckpointReplicaInstallStore.JournalPath(storeRoot);
            string retiredReplicaJournalPath = CheckpointReplicaInstallStore.RetiredJournalPath(
                storeRoot);
            bool headMatches = expectedHead == null
                ? TryVerifyPhysicalAbsent(headPath, storeEvidence)
                : TryVerifyPhysicalExactBytes(headPath, expectedHeadBytes,
                    CampaignLineageCodec.ReferenceSize, storeEvidence);
            bool publicationJournalMatches = publicationJournalPresent
                ? TryVerifyPhysicalExactBytes(publicationJournalPath,
                    expectedPublicationJournal, CheckpointPublicationJournal.MaxEncodedSize,
                    storeEvidence)
                : TryVerifyPhysicalAbsent(publicationJournalPath, storeEvidence);
            if (!TryVerifyPhysicalExactBytes(selectionPath, expectedSelectionBytes,
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, catalogEvidence) ||
                !headMatches ||
                !TryVerifyPhysicalAbsent(selectionJournalPath, catalogEvidence) ||
                !TryVerifyPhysicalOptionalExactBytes(retiredSelectionJournalPath,
                    expectedRetiredSelectionJournal, JournalMaximumBytes, catalogEvidence) ||
                !publicationJournalMatches ||
                !TryVerifyPhysicalAbsent(installJournalPath, storeEvidence) ||
                !TryVerifyPhysicalOptionalExactBytes(retiredReplicaJournalPath,
                    expectedRetiredReplicaJournal,
                    CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                    storeEvidence) ||
                !TryVerifyPhysicalAnchorEvidence(storeRoot, selection, storeEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    catalogEvidence) ||
                !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                    storeEvidence)) return false;

            // This physical closure follows every callback-capable anchor read. It
            // binds the exact selection, moving head, journal disposition, and
            // anchor bytes while the original catalog/store leases remain held.
            return catalogLease.IsHeldFor(rootPath) && storeLease.IsHeldFor(storeRoot);
        }

        private static bool RetiredSelectionJournalMatchesExactSelection(Guid campaignId,
            ActiveCampaignSelectionRecord selection, byte[] retiredJournalBytes)
        {
            if (selection == null || selection.CampaignId != campaignId ||
                !ActiveCampaignSelectionCodec.TryEncode(selection,
                    out byte[] selectionBytes)) return false;
            if (retiredJournalBytes == null) return true;
            return TryDecodeJournal(retiredJournalBytes, campaignId,
                    out byte[] priorBytes, out byte[] proposedBytes) &&
                (ActiveCampaignSelectionCodec.BytesEqual(priorBytes, selectionBytes) ||
                 ActiveCampaignSelectionCodec.BytesEqual(proposedBytes, selectionBytes));
        }

        private static bool TryVerifyPhysicalAnchorEvidence(string storeRoot,
            ActiveCampaignSelectionRecord selection,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence storeEvidence)
        {
            if (string.IsNullOrEmpty(storeRoot) || selection == null ||
                storeEvidence == null) return false;
            byte[] anchorBytes;
            if (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit)
            {
                string path = CheckpointLocalCommitAnchorStore.AnchorPath(storeRoot,
                    selection.AnchorReference);
                return TryReadPhysicalBoundedBytes(path,
                        CheckpointLocalCommitAnchorCodec.MaximumEncodedSize, storeEvidence,
                        out anchorBytes) &&
                    CheckpointLocalCommitAnchorCodec.TryDecode(anchorBytes,
                        out Guid storeId, out CampaignRevisionReference reference,
                        out byte[] digest) && storeId == selection.StoreId &&
                    reference.Equals(selection.AnchorReference) &&
                    ActiveCampaignSelectionCodec.BytesEqual(digest,
                        selection.GetEvidenceDigest());
            }
            if (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall)
            {
                string path = CheckpointReplicaInstallStore.InstallRecordPath(storeRoot,
                    selection.AnchorReference);
                return TryReadPhysicalBoundedBytes(path,
                        CheckpointReplicaInstallRecordCodec.MaximumEncodedSize,
                        storeEvidence, out anchorBytes) &&
                    CheckpointReplicaInstallRecordCodec.TryDecode(anchorBytes,
                        out CheckpointReplicaInstallRecord record) && record != null &&
                    record.StoreId == selection.StoreId &&
                    record.Reference.Equals(selection.AnchorReference) &&
                    ActiveCampaignSelectionCodec.BytesEqual(
                        CheckpointCampaignIdentitySupportCodec.HashBytes(anchorBytes),
                        selection.GetEvidenceDigest());
            }
            return false;
        }

        private static bool TryReadPhysicalBoundedBytes(string path, int maximumBytes,
            CheckpointPublicationDurability.ExistingDirectoryReadOnlyEvidence evidence,
            out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (string.IsNullOrEmpty(path) || maximumBytes <= 0 || evidence == null ||
                    !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                        evidence) || !File.Exists(path) || Directory.Exists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                           FileShare.Read))
                {
                    long length = stream.Length;
                    if (length <= 0 || length > maximumBytes) return false;
                    var actual = new byte[(int)length];
                    int offset = 0;
                    while (offset < actual.Length)
                    {
                        int count = stream.Read(actual, offset, actual.Length - offset);
                        if (count <= 0 || count > actual.Length - offset) return false;
                        offset += count;
                    }
                    if (stream.ReadByte() != -1 ||
                        !CheckpointPublicationDurability.VerifyExistingDirectoryReadOnlyEvidence(
                            evidence)) return false;
                    bytes = actual;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        internal static bool TryAcquireCurrentStoreLease(string root, Guid campaignId,
            out ActiveCheckpointStoreLease storeLease,
            out ActiveCampaignSelectionFailure failure)
            => TryAcquireCurrentStoreLease(root, campaignId,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores,
                out storeLease, out failure);

        /// <summary>
        /// Confirms that a previously admitted immutable head remains the exact
        /// pointer selected by this catalog generation and StoreId. This bounded
        /// check intentionally does not reopen the committed container: callers
        /// may use it only when they already hold full content admission for the
        /// same reference and are reading its revision for transient in-memory
        /// state. Any operation that reads or publishes checkpoint content must
        /// keep using the full current-head reader.
        /// </summary>
        internal static bool IsExactCurrentHeadPointer(string root, Guid campaignId,
            ulong expectedGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead)
            => IsExactCurrentHeadPointer(root, campaignId, expectedGeneration,
                expectedStoreId, expectedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);

        internal static bool IsExactCurrentHeadPointer(string root, Guid campaignId,
            ulong expectedGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead,
            ICheckpointPublicationFiles files)
        {
            if (campaignId == Guid.Empty || expectedGeneration == 0UL ||
                expectedStoreId == Guid.Empty || expectedHead == null ||
                expectedHead.CampaignId != campaignId || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string catalogRoot)) return false;

            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(
                catalogRoot, expectedStoreId);
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out string resolvedCatalogRoot,
                    out Guid resolvedStoreId) || resolvedStoreId != expectedStoreId ||
                !SamePath(catalogRoot, resolvedCatalogRoot)) return false;

            CheckpointPublicationLease catalogLease = null;
            CheckpointPublicationLease storeLease = null;
            try
            {
                if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                        out catalogLease, out _) ||
                    !CheckpointPublicationStore.TryValidateManagedDirectoriesReadOnly(
                        catalogRoot) ||
                    !TryReadExactSelectedPointerState(catalogRoot, campaignId,
                        expectedGeneration, expectedStoreId, files,
                        out ActiveCampaignSelectionRecord selected)) return false;

                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out storeLease, out _) ||
                    !CheckpointPublicationStore.TryValidateManagedDirectoriesReadOnly(
                        storeRoot) ||
                    !HasExactPointerStoreState(catalogRoot, storeRoot, campaignId,
                        expectedStoreId, expectedHead, selected, files)) return false;

                return catalogLease.IsHeldFor(catalogRoot) &&
                    storeLease.IsHeldFor(storeRoot) &&
                    TryReadExactSelectedPointerState(catalogRoot, campaignId,
                        expectedGeneration, expectedStoreId, files,
                        out ActiveCampaignSelectionRecord finalSelection) &&
                    selected.ExactlyEquals(finalSelection) &&
                    HasExactPointerStoreState(catalogRoot, storeRoot, campaignId,
                        expectedStoreId, expectedHead, selected, files) &&
                    catalogLease.IsHeldFor(catalogRoot) &&
                    storeLease.IsHeldFor(storeRoot);
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                storeLease?.Dispose();
                catalogLease?.Dispose();
            }
        }

        private static bool TryReadExactSelectedPointerState(string catalogRoot,
            Guid campaignId, ulong expectedGeneration, Guid expectedStoreId,
            ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionRecord selection)
        {
            selection = null;
            if (HasActiveSelectionJournal(catalogRoot, campaignId, files) ||
                !TryValidateRetiredSelectionReadOnly(catalogRoot, campaignId,
                    files, out _, out bool retiredValid) || !retiredValid ||
                !TryReadSelectionReadOnlyUnderLease(catalogRoot, campaignId,
                    files, out selection) || selection == null ||
                selection.Generation != expectedGeneration ||
                selection.StoreId != expectedStoreId)
            {
                selection = null;
                return false;
            }
            return true;
        }

        private static bool HasExactPointerStoreState(string catalogRoot,
            string storeRoot, Guid campaignId, Guid expectedStoreId,
            CampaignRevisionReference expectedHead,
            ActiveCampaignSelectionRecord selection,
            ICheckpointPublicationFiles files)
        {
            if (selection == null || selection.CampaignId != campaignId ||
                selection.StoreId != expectedStoreId ||
                HasActiveSelectionJournal(catalogRoot, campaignId, files) ||
                HasActiveInstallOrPublicationJournal(storeRoot, campaignId, files) ||
                !CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                    out CampaignRevisionReference currentHead, out _) ||
                currentHead == null || !currentHead.Equals(expectedHead)) return false;

            // The only live state accepted here is an unchanged, already-admitted
            // head. Do not use this pointer-only proof to materialize any bytes.
            return true;
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                    comparison);
            }
            catch (Exception) { return false; }
        }

        internal static bool TryAcquireCurrentStoreLease(string root, Guid campaignId,
            ICheckpointPublicationFiles files,
            out ActiveCheckpointStoreLease storeLease,
            out ActiveCampaignSelectionFailure failure)
        {
            storeLease = null;
            failure = ActiveCampaignSelectionFailure.InvalidRoot;
            if (campaignId == Guid.Empty || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath)) return false;
            if (!CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease catalogLease, out _))
            {
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
            using (catalogLease)
            {
                string retiredSelectionJournalPath = RetiredJournalPath(rootPath, campaignId);
                if (!TryReadOptionalBytes(files, retiredSelectionJournalPath,
                        JournalMaximumBytes, out byte[] capturedRetiredSelectionJournal) ||
                    !TryReestablishRetiredDispositionUnderLease(rootPath, campaignId, files) ||
                    !TryReadOptionalBytes(files, retiredSelectionJournalPath,
                        JournalMaximumBytes, out byte[] validatedRetiredSelectionJournal) ||
                    !OptionalBytesEqual(capturedRetiredSelectionJournal,
                        validatedRetiredSelectionJournal))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                string journal = JournalPath(rootPath, campaignId);
                if (files.FileExists(journal) || files.DirectoryExists(journal))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (!TryReadRecord(files,
                        SelectionPath(rootPath, campaignId), campaignId,
                        out ActiveCampaignSelectionRecord selection, out bool present) || !present)
                {
                    failure = present ? ActiveCampaignSelectionFailure.InvalidRecord :
                        ActiveCampaignSelectionFailure.Missing;
                    return false;
                }
                if (!RetiredSelectionJournalMatchesExactSelection(campaignId, selection,
                        capturedRetiredSelectionJournal))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(rootPath,
                    selection.StoreId);
                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out CheckpointPublicationLease storeLock, out _))
                {
                    failure = ActiveCampaignSelectionFailure.StorageFailure;
                    return false;
                }
                using (storeLock)
                {
                    string retiredReplicaJournalPath =
                        CheckpointReplicaInstallStore.RetiredJournalPath(storeRoot);
                    if (!TryReadOptionalBytes(files, retiredReplicaJournalPath,
                            CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                            out byte[] capturedRetiredReplicaJournal) ||
                        !CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                            selection.StoreId, storeRoot, files) ||
                        !TryReadOptionalBytes(files, retiredReplicaJournalPath,
                            CheckpointReplicaInstallJournalCodec.MaximumEncodedBytes,
                            out byte[] validatedRetiredReplicaJournal) ||
                        !OptionalBytesEqual(capturedRetiredReplicaJournal,
                            validatedRetiredReplicaJournal) ||
                        HasActiveSelectionJournal(rootPath, campaignId, files) ||
                        CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) ||
                        !TryVerifySelectedStoreOwnershipUnderLease(rootPath, campaignId,
                            selection, storeRoot, files))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    Func<byte[], bool, CampaignRevisionReference, bool> continuationGuard =
                        (expectedJournalBytes, expectedJournalPresent, expectedHead) =>
                            TryVerifySelectedStoreOwnershipUnderLease(rootPath, campaignId,
                                selection, storeRoot, files) &&
                            TryVerifySelectedStorePhysicalFence(rootPath, campaignId,
                                selection, storeRoot, expectedHead, expectedJournalBytes,
                                expectedJournalPresent, capturedRetiredSelectionJournal,
                                capturedRetiredReplicaJournal, files, catalogLease, storeLock);
                    if (!CheckpointPublicationStore.TryRecoverSelectedUnderLease(storeRoot,
                            campaignId, files, continuationGuard,
                            out CheckpointRecoveryOutcome _,
                            out CampaignRevisionReference head,
                            out CheckpointPublicationFailure _) ||
                        head == null || head.CampaignId != campaignId ||
                        HasActiveSelectionJournal(rootPath, campaignId, files) ||
                        CheckpointReplicaInstallStore.HasActiveInstallJournal(storeRoot, files) ||
                        HasActiveInstallOrPublicationJournal(storeRoot, campaignId, files) ||
                        !TryVerifySelectedStoreOwnershipUnderLease(rootPath, campaignId,
                            selection, storeRoot, files))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                            head, files,
                            out CheckpointCommittedSnapshot snapshot, out _) || snapshot == null)
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    if (!DisposeSnapshot(snapshot) ||
                        HasActiveInstallOrPublicationJournal(storeRoot, campaignId, files))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                        CheckpointPublicationStore.HeadPath(storeRoot, campaignId), files,
                        out bool finalHeadPresent);
                    if (!finalHeadPresent || finalHead == null || !finalHead.Equals(head) ||
                        HasActiveSelectionJournal(rootPath, campaignId, files) ||
                        HasActiveInstallOrPublicationJournal(storeRoot, campaignId, files) ||
                        !TryVerifySelectedStoreOwnershipUnderLease(rootPath, campaignId,
                            selection, storeRoot, files) ||
                        !TryVerifySelectedStorePhysicalFence(rootPath, campaignId,
                            selection, storeRoot, head, null, false,
                            capturedRetiredSelectionJournal, capturedRetiredReplicaJournal, files,
                            catalogLease, storeLock))
                    {
                        failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                        return false;
                    }
                    storeLease = new ActiveCheckpointStoreLease(rootPath, selection, head);
                    failure = ActiveCampaignSelectionFailure.None;
                    return true;
                }
            }
        }

        /// <summary>
        /// Acquires a storage-only mutation capability for one exact active
        /// selection. The catalog lease is acquired first and retained together
        /// with the selected StoreId lease until the returned capability is disposed.
        /// </summary>
        internal static bool TryAcquireCurrentStoreMutationLease(string root,
            Guid campaignId, ulong expectedGeneration, Guid expectedStoreId,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files,
            out ActiveCampaignSelectionMutationLease mutationLease,
            out ActiveCampaignSelectionFailure failure)
        {
            mutationLease = null;
            failure = ActiveCampaignSelectionFailure.InvalidRoot;
            if (campaignId == Guid.Empty || expectedGeneration == 0 ||
                expectedStoreId == Guid.Empty || expectedHead == null ||
                expectedHead.CampaignId != campaignId || files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath)) return false;

            CheckpointPublicationLease catalogLease = null;
            CheckpointPublicationLease storeLease = null;
            try
            {
                if (!CheckpointPublicationLease.TryAcquire(rootPath,
                        out catalogLease, out _))
                {
                    failure = ActiveCampaignSelectionFailure.StorageFailure;
                    return false;
                }
                if (!TryReestablishRetiredDispositionUnderLease(rootPath, campaignId, files))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                string selectionJournal = JournalPath(rootPath, campaignId);
                if (files.FileExists(selectionJournal) || files.DirectoryExists(selectionJournal))
                {
                    failure = ActiveCampaignSelectionFailure.Ambiguous;
                    return false;
                }
                if (!TryReadRecord(files, SelectionPath(rootPath, campaignId), campaignId,
                        out ActiveCampaignSelectionRecord selection, out bool present) || !present)
                {
                    failure = present ? ActiveCampaignSelectionFailure.InvalidRecord :
                        ActiveCampaignSelectionFailure.Missing;
                    return false;
                }
                if (selection.Generation != expectedGeneration ||
                    selection.StoreId != expectedStoreId)
                {
                    failure = ActiveCampaignSelectionFailure.GenerationConflict;
                    return false;
                }

                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(rootPath,
                    expectedStoreId);
                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out storeLease, out _))
                {
                    failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                    return false;
                }
                if (!IsCurrentUnderHeldLeases(rootPath, storeRoot, selection,
                        expectedHead, files))
                {
                    failure = ActiveCampaignSelectionFailure.StoreUnavailable;
                    return false;
                }
                mutationLease = new ActiveCampaignSelectionMutationLease(rootPath,
                    storeRoot, files, selection, expectedHead, catalogLease, storeLease);
                catalogLease = null;
                storeLease = null;
                failure = ActiveCampaignSelectionFailure.None;
                return true;
            }
            catch (Exception)
            {
                mutationLease = null;
                failure = ActiveCampaignSelectionFailure.StorageFailure;
                return false;
            }
            finally
            {
                if (storeLease != null) storeLease.Dispose();
                if (catalogLease != null) catalogLease.Dispose();
            }
        }

        internal static bool IsCurrent(string root, ActiveCampaignSelectionRecord expected,
            CampaignRevisionReference expectedHead)
            => IsCurrent(root, expected, expectedHead,
                CheckpointPublicationStore.DefaultFilesForAuxiliaryStores);

        internal static bool IsCurrent(string root, ActiveCampaignSelectionRecord expected,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files)
        {
            if (expected == null || expectedHead == null ||
                files == null ||
                !CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(root,
                    out string rootPath) || !CheckpointPublicationLease.TryAcquire(rootPath,
                    out CheckpointPublicationLease catalogLease, out _)) return false;
            using (catalogLease)
            {
                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(rootPath,
                    expected.StoreId);
                if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                        out CheckpointPublicationLease storeLock, out _)) return false;
                using (storeLock) return IsCurrentUnderHeldLeases(rootPath, storeRoot,
                    expected, expectedHead, files);
            }
        }

        /// <summary>Shared exact-state verifier for reacquiring and held mutation leases.</summary>
        internal static bool IsCurrentUnderHeldLeases(string rootPath, string storeRoot,
            ActiveCampaignSelectionRecord expected,
            CampaignRevisionReference expectedHead, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(rootPath) || string.IsNullOrEmpty(storeRoot) ||
                expected == null || expectedHead == null || files == null ||
                expected.CampaignId != expectedHead.CampaignId ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    storeRoot, out string managedRoot, out Guid actualStoreId) ||
                actualStoreId != expected.StoreId ||
                !string.Equals(Path.GetFullPath(rootPath), managedRoot, StringComparison.Ordinal))
                return false;
            if (!TryReestablishRetiredDispositionUnderLease(rootPath,
                    expected.CampaignId, files)) return false;
            string activeJournal = JournalPath(rootPath, expected.CampaignId);
            if (files.FileExists(activeJournal) || files.DirectoryExists(activeJournal) ||
                !TryReadRecord(files, SelectionPath(rootPath, expected.CampaignId),
                    expected.CampaignId, out ActiveCampaignSelectionRecord current,
                    out bool present) || !present || !expected.ExactlyEquals(current)) return false;

            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, expected.CampaignId),
                files, out bool presentHead);
            if (!CheckpointReplicaInstallStore.TryReestablishAnyRetiredDispositionUnderLease(
                    expected.StoreId, storeRoot, files) ||
                !presentHead || head == null || !head.Equals(expectedHead) ||
                HasActiveInstallOrPublicationJournal(storeRoot, expected.CampaignId, files)) return false;
            if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                    head, files, out CheckpointCommittedSnapshot snapshot, out _) ||
                snapshot == null || !DisposeSnapshot(snapshot) ||
                !TryVerifyAnchorEvidenceUnderLease(expected.StoreId, storeRoot,
                    expected.AnchorReference, expected.AnchorKind,
                    expected.GetEvidenceDigest(), files) ||
                !TryVerifyLifecycleForSelection(rootPath, storeRoot, expected,
                    files, out _, out _)) return false;
            CampaignRevisionReference finalHead = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(storeRoot, expected.CampaignId),
                files, out bool finalPresent);
            return finalPresent && finalHead != null && finalHead.Equals(expectedHead) &&
                !HasActiveInstallOrPublicationJournal(storeRoot, expected.CampaignId, files) &&
                !HasActiveSelectionJournalForStoreRoot(storeRoot,
                    expected.CampaignId, files) &&
                TryReadRecord(files, SelectionPath(rootPath, expected.CampaignId),
                    expected.CampaignId, out ActiveCampaignSelectionRecord rechecked,
                    out bool recheckedPresent) && recheckedPresent &&
                expected.ExactlyEquals(rechecked);
        }

        internal static bool IsCurrentForInitializedInterval(
            ActiveCampaignSelectionMutationLease lease)
        {
            if (!TryOpenCurrentSnapshotForInitializedInterval(lease,
                    out CheckpointCommittedSnapshot snapshot) || snapshot == null) return false;
            if (!DisposeSnapshot(snapshot)) return false;
            if (!lease.TryGetCapturedSelectionRecordBytes(out byte[] capturedBytes) ||
                !TryVerifyInitializedSelectionFencesReadOnly(lease, capturedBytes) ||
                !TryVerifyAnchorEvidenceForInitializedInterval(lease, capturedBytes) ||
                !TryVerifyInitializedSelectionFencesReadOnly(lease, capturedBytes)) return false;
            return lease.IsLeaseCustodyCurrent();
        }

        internal static bool TryOpenCurrentSnapshotForInitializedInterval(
            ActiveCampaignSelectionMutationLease lease,
            out CheckpointCommittedSnapshot snapshot)
        {
            snapshot = null;
            if (lease == null || !lease.TryGetCapturedSelectionRecordBytes(
                    out byte[] capturedBytes) ||
                !TryVerifyInitializedSelectionFencesReadOnly(lease, capturedBytes))
                return false;
            CheckpointCommittedSnapshot opened = null;
            if (!CheckpointPublicationStore.TryOpenCommittedForInitializedInterval(
                    lease, out opened, out _) || opened == null)
            {
                try { opened?.Dispose(); }
                catch (Exception) { }
                return false;
            }

            if (!TryVerifyAnchorEvidenceForInitializedInterval(lease, capturedBytes) ||
                !TryVerifyInitializedSelectionFencesReadOnly(lease, capturedBytes) ||
                !lease.IsLeaseCustodyCurrent())
            {
                try { opened.Dispose(); }
                catch (Exception) { }
                return false;
            }
            snapshot = opened;
            return true;
        }

        private static bool TryVerifyInitializedSelectionFencesReadOnly(
            ActiveCampaignSelectionMutationLease lease, byte[] capturedSelectionBytes)
        {
            if (lease == null || capturedSelectionBytes == null ||
                !CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                    lease.StoreRoot, out string managedRoot, out Guid storeId) ||
                storeId != lease.StoreId ||
                !string.Equals(managedRoot, Path.GetFullPath(lease.CatalogRoot),
                    StringComparison.Ordinal) ||
                !lease.IsLeaseCustodyCurrent() ||
                !TryVerifyRetiredDispositionReadOnlyForInitializedIntervalUnderLease(lease) ||
                !TryReadCapturedSelectionFromDisk(lease, capturedSelectionBytes) ||
                !TryVerifyLifecycleForSelection(lease.CatalogRoot, lease.StoreRoot,
                    ActiveCampaignSelectionCodec.TryDecode(capturedSelectionBytes,
                        out ActiveCampaignSelectionRecord capturedSelection) ? capturedSelection : null,
                    lease.Files, out _, out _, lease) ||
                !CheckpointReplicaInstallStore.TryVerifyAnyRetiredDispositionReadOnlyUnderLease(
                    lease.StoreId, lease.StoreRoot, lease.Files) ||
                !TryReadCurrentHeadForInitializedInterval(lease) ||
                !TryReadCapturedSelectionFromDisk(lease, capturedSelectionBytes) ||
                !TryReadCurrentHeadForInitializedInterval(lease) ||
                !TryVerifyRetiredDispositionReadOnlyForInitializedIntervalUnderLease(lease) ||
                !CheckpointReplicaInstallStore.TryVerifyAnyRetiredDispositionReadOnlyUnderLease(
                    lease.StoreId, lease.StoreRoot, lease.Files) ||
                !lease.IsLeaseCustodyCurrent()) return false;
            return true;
        }

        private static bool TryReadCapturedSelectionFromDisk(
            ActiveCampaignSelectionMutationLease lease, byte[] expectedBytes)
        {
            if (lease == null || expectedBytes == null ||
                HasActiveSelectionJournalForStoreRoot(lease.StoreRoot,
                    lease.CampaignId, lease.Files) ||
                !TryReadRecord(lease.Files, SelectionPath(lease.CatalogRoot,
                    lease.CampaignId), lease.CampaignId,
                    out ActiveCampaignSelectionRecord current, out bool present) || !present ||
                current == null || !ActiveCampaignSelectionCodec.TryEncode(current,
                    out byte[] actualBytes) ||
                !ActiveCampaignSelectionCodec.BytesEqual(expectedBytes, actualBytes)) return false;
            return true;
        }

        private static bool TryReadCurrentHeadForInitializedInterval(
            ActiveCampaignSelectionMutationLease lease)
        {
            if (lease == null || lease.CurrentHead == null ||
                HasActiveInstallOrPublicationJournal(lease.StoreRoot, lease.CampaignId,
                    lease.Files) || HasActiveSelectionJournalForStoreRoot(lease.StoreRoot,
                    lease.CampaignId, lease.Files)) return false;
            CampaignRevisionReference head = CheckpointPublicationStore.ReadHead(
                CheckpointPublicationStore.HeadPath(lease.StoreRoot, lease.CampaignId),
                lease.Files, out bool present);
            return present && head != null && head.Equals(lease.CurrentHead) &&
                !HasActiveInstallOrPublicationJournal(lease.StoreRoot, lease.CampaignId,
                    lease.Files) && !HasActiveSelectionJournalForStoreRoot(
                    lease.StoreRoot, lease.CampaignId, lease.Files);
        }

        private static bool TryVerifyAnchorEvidenceForInitializedInterval(
            ActiveCampaignSelectionMutationLease lease, byte[] capturedSelectionBytes)
        {
            if (lease == null || capturedSelectionBytes == null ||
                !ActiveCampaignSelectionCodec.TryDecode(capturedSelectionBytes,
                    out ActiveCampaignSelectionRecord selection) ||
                selection.CampaignId != lease.CampaignId || selection.StoreId != lease.StoreId ||
                selection.Generation != lease.SelectionGeneration ||
                selection.AnchorKind != lease.AnchorKind ||
                !selection.AnchorReference.Equals(lease.SelectionAnchor)) return false;
            if (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.ReplicaInstall)
            {
                return CheckpointReplicaInstallStore
                    .TryReopenReceiptForInitializedIntervalUnderLease(selection.StoreId,
                        lease.StoreRoot, selection.AnchorReference, lease.Files,
                        out CheckpointReplicaInstallReceipt receipt, out _) && receipt != null &&
                    ActiveCampaignSelectionCodec.BytesEqual(receipt.GetDigest(),
                        selection.GetEvidenceDigest());
            }
            if (selection.AnchorKind == ActiveCampaignSelectionAnchorKind.LocalCommit)
            {
                return CheckpointLocalCommitAnchorStore
                    .TryReopenReadOnlyForInitializedIntervalUnderLease(lease,
                        out CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor) &&
                    anchor != null && anchor.Reference.Equals(selection.AnchorReference) &&
                    anchor.StoreId == selection.StoreId &&
                    ActiveCampaignSelectionCodec.BytesEqual(anchor.GetDigest(),
                        selection.GetEvidenceDigest());
            }
            return false;
        }

        private static bool TryVerifyRetiredDispositionReadOnlyForInitializedIntervalUnderLease(
            ActiveCampaignSelectionMutationLease lease)
        {
            if (lease == null || !lease.TryGetCapturedSelectionRecordBytes(
                    out byte[] expectedSelectionBytes)) return false;
            string activePath = JournalPath(lease.CatalogRoot, lease.CampaignId);
            string retiredPath = RetiredJournalPath(lease.CatalogRoot, lease.CampaignId);
            if (lease.Files.FileExists(activePath) || lease.Files.DirectoryExists(activePath) ||
                lease.Files.DirectoryExists(retiredPath)) return false;
            if (!lease.Files.FileExists(retiredPath))
                return !lease.Files.FileExists(retiredPath) &&
                    !lease.Files.DirectoryExists(retiredPath) &&
                    TryReadCapturedSelectionFromDisk(lease, expectedSelectionBytes);

            if (!TryReadBounded(lease.Files, retiredPath, JournalMaximumBytes,
                    out byte[] terminalBytes) ||
                !TryDecodeJournal(terminalBytes, lease.CampaignId,
                    out byte[] priorBytes, out byte[] proposedBytes) ||
                !TryEncodeJournal(lease.CampaignId, priorBytes, proposedBytes,
                    out byte[] canonicalTerminal) ||
                !ActiveCampaignSelectionCodec.BytesEqual(terminalBytes, canonicalTerminal))
                return false;
            bool matchesPrior = priorBytes != null &&
                ActiveCampaignSelectionCodec.BytesEqual(priorBytes, expectedSelectionBytes);
            bool matchesProposed = ActiveCampaignSelectionCodec.BytesEqual(
                proposedBytes, expectedSelectionBytes);
            if ((!matchesPrior && !matchesProposed) ||
                !TryReadCapturedSelectionFromDisk(lease, expectedSelectionBytes) ||
                lease.Files.FileExists(activePath) || lease.Files.DirectoryExists(activePath) ||
                !TryReadBounded(lease.Files, retiredPath, JournalMaximumBytes,
                    out byte[] reopenedTerminal) ||
                !ActiveCampaignSelectionCodec.BytesEqual(terminalBytes, reopenedTerminal) ||
                lease.Files.DirectoryExists(retiredPath) ||
                !TryReadCapturedSelectionFromDisk(lease, expectedSelectionBytes) ||
                lease.Files.FileExists(activePath) || lease.Files.DirectoryExists(activePath))
                return false;
            return true;
        }

        private static bool DisposeSnapshot(CheckpointCommittedSnapshot snapshot)
        {
            if (snapshot == null) return false;
            try { snapshot.Dispose(); return true; }
            catch (Exception) { return false; }
        }

        private static string SelectionPath(string root, Guid campaignId)
            => Path.Combine(Path.Combine(root, ManagedDirectoryName), campaignId.ToString("N") + ".selection");
        internal static string JournalPath(string root, Guid campaignId)
            => Path.Combine(Path.Combine(root, ManagedDirectoryName), campaignId.ToString("N") + JournalSuffix);
        internal static string RetiredJournalPath(string root, Guid campaignId)
            => Path.Combine(Path.Combine(root, ManagedDirectoryName), campaignId.ToString("N") + RetiredJournalSuffix);
        internal static bool HasActiveSelectionJournal(string root, Guid campaignId,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(root) || campaignId == Guid.Empty || files == null) return true;
            string path = JournalPath(root, campaignId);
            return files.FileExists(path) || files.DirectoryExists(path);
        }
        internal static bool HasActiveSelectionJournalForStoreRoot(string storeRoot,
            Guid campaignId, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(storeRoot) || files == null) return true;
            string catalogRoot = storeRoot;
            try
            {
                DirectoryInfo store = new DirectoryInfo(Path.GetFullPath(storeRoot));
                if (store.Parent != null && string.Equals(store.Parent.Name,
                        CheckpointReplicaInstallStore.ManagedDirectoryName,
                        StringComparison.Ordinal) && store.Parent.Parent != null)
                    catalogRoot = store.Parent.Parent.FullName;
            }
            catch (Exception) { return true; }
            return HasActiveSelectionJournal(catalogRoot, campaignId, files);
        }

        internal static bool IsExactActiveSelectionJournalForStoreRoot(string storeRoot,
            Guid campaignId, ICheckpointPublicationFiles files, byte[] expected)
        {
            if (expected == null || string.IsNullOrEmpty(storeRoot) ||
                campaignId == Guid.Empty || files == null) return false;
            string catalogRoot = storeRoot;
            try
            {
                DirectoryInfo store = new DirectoryInfo(Path.GetFullPath(storeRoot));
                if (store.Parent != null && string.Equals(store.Parent.Name,
                        CheckpointReplicaInstallStore.ManagedDirectoryName,
                        StringComparison.Ordinal) && store.Parent.Parent != null)
                    catalogRoot = store.Parent.Parent.FullName;
            }
            catch (Exception) { return false; }
            string path = JournalPath(catalogRoot, campaignId);
            return !files.DirectoryExists(path) &&
                TryReadBounded(files, path, JournalMaximumBytes, out byte[] actual) &&
                actual != null && ActiveCampaignSelectionCodec.BytesEqual(expected, actual);
        }

        private static bool TryReadRecord(ICheckpointPublicationFiles files,
            string path, Guid campaignId, out ActiveCampaignSelectionRecord record,
            out bool present)
        {
            record = null;
            present = files.FileExists(path);
            if (!present) return !files.DirectoryExists(path);
            return TryReadBounded(files, path, ActiveCampaignSelectionCodec.MaximumEncodedSize,
                out byte[] bytes) && ActiveCampaignSelectionCodec.TryDecode(bytes, out record) &&
                record.CampaignId == campaignId;
        }

        private static bool TryReaffirmRetiredSelectionJournal(string root,
            Guid campaignId, ICheckpointPublicationFiles files)
        {
            string path = RetiredJournalPath(root, campaignId);
            if (files.DirectoryExists(path)) return false;
            if (!files.FileExists(path)) return true;
            if (!TryReadBounded(files, path, JournalMaximumBytes, out byte[] bytes) ||
                !TryDecodeJournal(bytes, campaignId, out byte[] prior, out byte[] proposed) ||
                !TryReadOptionalBytes(files, SelectionPath(root, campaignId),
                    ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] current)) return false;
            bool matchesPrior = prior == null && current == null ||
                prior != null && ActiveCampaignSelectionCodec.BytesEqual(prior, current);
            bool matchesProposed = ActiveCampaignSelectionCodec.BytesEqual(proposed, current);
            return (matchesPrior || matchesProposed) &&
                CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                    path, bytes, JournalMaximumBytes);
        }

        /// <summary>
        /// A missing active journal is not enough to establish that its terminal
        /// rename crossed the directory durability barrier. Under the catalog
        /// lock, re-read the exact terminal record and mapping, reaffirm the marker,
        /// then re-read both before allowing current use or another mutation.
        /// Callers acquire any destination store lock afterward (catalog first).
        /// </summary>
        internal static bool TryReestablishRetiredDispositionUnderLease(string root,
            Guid campaignId, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(root) || campaignId == Guid.Empty || files == null)
                return false;
            try
            {
                string activePath = JournalPath(root, campaignId);
                string retiredPath = RetiredJournalPath(root, campaignId);
                string selectionPath = SelectionPath(root, campaignId);
                if (files.FileExists(activePath) || files.DirectoryExists(activePath) ||
                    files.DirectoryExists(retiredPath)) return false;
                if (!files.FileExists(retiredPath)) return true;
                if (!TryReadBounded(files, retiredPath, JournalMaximumBytes,
                        out byte[] terminalBytes) ||
                    !TryDecodeJournal(terminalBytes, campaignId,
                        out byte[] priorBytes, out byte[] proposedBytes) ||
                    !TryReadOptionalBytes(files, selectionPath,
                        ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] currentBytes))
                    return false;
                bool prior = priorBytes == null && currentBytes == null ||
                    priorBytes != null &&
                        ActiveCampaignSelectionCodec.BytesEqual(priorBytes, currentBytes);
                bool proposed = ActiveCampaignSelectionCodec.BytesEqual(
                    proposedBytes, currentBytes);
                if (!prior && !proposed ||
                    !CheckpointPublicationStore.TryReaffirmExactFileUnderLease(files,
                        retiredPath, terminalBytes, JournalMaximumBytes)) return false;

                return !files.FileExists(activePath) && !files.DirectoryExists(activePath) &&
                    !files.DirectoryExists(retiredPath) &&
                    TryReadBounded(files, retiredPath, JournalMaximumBytes,
                        out byte[] reopenedTerminal) &&
                    ActiveCampaignSelectionCodec.BytesEqual(terminalBytes, reopenedTerminal) &&
                    TryReadOptionalBytes(files, selectionPath,
                        ActiveCampaignSelectionCodec.MaximumEncodedSize, out byte[] reopenedCurrent) &&
                    OptionalBytesEqual(currentBytes, reopenedCurrent);
            }
            catch (Exception) { return false; }
        }

        private static bool TryEncodeJournal(Guid campaignId, byte[] priorBytes,
            byte[] proposedBytes, out byte[] bytes)
        {
            bytes = null;
            if (campaignId == Guid.Empty || !IsSelectionRecordSize(proposedBytes?.Length ?? 0) ||
                priorBytes != null && !IsSelectionRecordSize(priorBytes.Length))
                return false;
            int length = 4 + 1 + 16 + 1 + 2 + (priorBytes?.Length ?? 0) + 2 +
                proposedBytes.Length + 32;
            if (length > JournalMaximumBytes) return false;
            var frame = new byte[length];
            frame[0] = (byte)'G'; frame[1] = (byte)'K'; frame[2] = (byte)'A'; frame[3] = (byte)'J';
            frame[4] = 1;
            int offset = 5;
            byte[] id = campaignId.ToByteArray();
            Buffer.BlockCopy(id, 0, frame, offset, id.Length);
            offset += id.Length;
            frame[offset++] = priorBytes == null ? (byte)0 : (byte)1;
            WriteUInt16(frame, ref offset, (ushort)(priorBytes?.Length ?? 0));
            if (priorBytes != null) { Buffer.BlockCopy(priorBytes, 0, frame, offset, priorBytes.Length); offset += priorBytes.Length; }
            WriteUInt16(frame, ref offset, (ushort)proposedBytes.Length);
            Buffer.BlockCopy(proposedBytes, 0, frame, offset, proposedBytes.Length);
            offset += proposedBytes.Length;
            byte[] digest = ActiveCampaignSelectionCodec.Digest(ActiveCampaignSelectionCodec.Slice(frame, 0, offset));
            Buffer.BlockCopy(digest, 0, frame, offset, digest.Length);
            bytes = frame;
            return true;
        }

        private static bool TryDecodeJournal(byte[] bytes, Guid campaignId,
            out byte[] priorBytes, out byte[] proposedBytes)
        {
            priorBytes = null;
            proposedBytes = null;
            if (bytes == null || bytes.Length < 4 + 1 + 16 + 1 + 2 + 2 +
                    ActiveCampaignSelectionCodec.EncodedSize + 32 ||
                bytes.Length > JournalMaximumBytes || bytes[0] != 'G' || bytes[1] != 'K' ||
                bytes[2] != 'A' || bytes[3] != 'J' || bytes[4] != 1) return false;
            byte[] frozen = (byte[])bytes.Clone();
            int checksumOffset = frozen.Length - 32;
            if (!ActiveCampaignSelectionCodec.BytesEqual(
                    ActiveCampaignSelectionCodec.Digest(ActiveCampaignSelectionCodec.Slice(
                        frozen, 0, checksumOffset)),
                    ActiveCampaignSelectionCodec.Slice(frozen, checksumOffset, 32))) return false;
            int offset = 5;
            var id = new byte[16];
            Buffer.BlockCopy(frozen, offset, id, 0, id.Length);
            offset += id.Length;
            if (new Guid(id) != campaignId) return false;
            byte hasPrior = frozen[offset++];
            if (hasPrior > 1) return false;
            ushort priorLength = ReadUInt16(frozen, ref offset);
            if ((hasPrior == 0 && priorLength != 0) ||
                (hasPrior == 1 && !IsSelectionRecordSize(priorLength))) return false;
            if (priorLength > 0)
            {
                priorBytes = new byte[priorLength];
                Buffer.BlockCopy(frozen, offset, priorBytes, 0, priorLength);
                offset += priorLength;
                if (!ActiveCampaignSelectionCodec.TryDecode(priorBytes,
                        out ActiveCampaignSelectionRecord old) || old.CampaignId != campaignId) return false;
            }
            ushort proposedLength = ReadUInt16(frozen, ref offset);
            if (!IsSelectionRecordSize(proposedLength) ||
                checksumOffset != offset + proposedLength) return false;
            proposedBytes = new byte[proposedLength];
            Buffer.BlockCopy(frozen, offset, proposedBytes, 0, proposedLength);
            return ActiveCampaignSelectionCodec.TryDecode(proposedBytes,
                out ActiveCampaignSelectionRecord proposed) && proposed.CampaignId == campaignId;
        }

        private static bool IsSelectionRecordSize(int length)
            => length == ActiveCampaignSelectionCodec.EncodedSize ||
                length == ActiveCampaignSelectionCodec.VersionTwoEncodedSize ||
                length == ActiveCampaignSelectionCodec.ActivationEncodedSize;

        private static bool TryReadOptionalBytes(ICheckpointPublicationFiles files,
            string path, int max, out byte[] bytes)
        {
            bytes = null;
            if (files.DirectoryExists(path)) return false;
            if (!files.FileExists(path)) return true;
            return TryReadBounded(files, path, max, out bytes);
        }

        private static bool OptionalBytesEqual(byte[] left, byte[] right)
            => left == null ? right == null : right != null &&
                ActiveCampaignSelectionCodec.BytesEqual(left, right);

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (maximum <= 0 || files.DirectoryExists(path) || !files.FileExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long physicalLength = new FileInfo(path).Length;
                if (physicalLength <= 0L || physicalLength > maximum) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite ||
                        !stream.CanSeek || stream.Length <= 0L ||
                        stream.Length > maximum || stream.Length != physicalLength) return false;
                    var data = new byte[maximum];
                    int offset = 0;
                    while (offset < data.Length)
                    {
                        int read = stream.Read(data, offset, data.Length - offset);
                        if (read <= 0 || read > data.Length - offset) break;
                        offset += read;
                    }
                    if (offset != stream.Length || stream.ReadByte() != -1) return false;
                    if (offset != data.Length) Array.Resize(ref data, offset);
                    bytes = data;
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        private static bool WriteNew(ICheckpointPublicationFiles files,
            string path, byte[] bytes)
        {
            if (files.FileExists(path) || files.DirectoryExists(path)) return false;
            try
            {
                using (Stream stream = files.CreateNew(path))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                return TryReadBounded(files, path, bytes.Length, out byte[] reopened) &&
                    ActiveCampaignSelectionCodec.BytesEqual(bytes, reopened);
            }
            catch (Exception) { return false; }
        }

        private static bool WriteAtomic(ICheckpointPublicationFiles files,
            string path, byte[] bytes, bool replace)
        {
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            if (!WriteNew(files, temporary, bytes)) return false;
            // A new selection changes which head a reader would see.
            CheckpointPublicationStore.NoteDurableWrite();
            try
            {
                if (replace) files.Replace(temporary, path);
                else files.Move(temporary, path);
            }
            catch (Exception) { return false; }
            finally { CheckpointPublicationStore.NoteDurableWrite(); }
            return TryReadBounded(files, path, bytes.Length, out byte[] installed) &&
                ActiveCampaignSelectionCodec.BytesEqual(bytes, installed);
        }

        private static bool EnsureDirectory(ICheckpointPublicationFiles files, string path)
        {
            try
            {
                if (!files.DirectoryExists(path))
                {
                    if (files.FileExists(path)) return false;
                    string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (string.IsNullOrEmpty(parent) || !files.DirectoryExists(parent)) return false;
                    files.CreateDirectory(path);
                }
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }
        private static ushort ReadUInt16(byte[] bytes, ref int offset)
        {
            int low = bytes[offset++];
            return (ushort)(low | bytes[offset++] << 8);
        }
    }
}
