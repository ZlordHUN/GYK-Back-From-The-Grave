using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointNativeMaterializationKind : byte
    {
        Continue = 1,
        Fork = 2
    }

    internal enum CheckpointNativeMaterializationFailure
    {
        None,
        InvalidInput,
        InvalidNativeFolder,
        InvalidIndex,
        PendingTransaction,
        StaleSelection,
        InvalidSnapshot,
        InvalidNativeMetadata,
        InvalidPositions,
        UnknownExistingFiles,
        ConflictingMapping,
        StorageFailure,
        AmbiguousRecovery,
        MissingMapping,
        InvalidReceipt,
        SlotFilesPresent
    }

    /// <summary>
    /// Exact derivative identity for one committed local campaign checkpoint.
    /// This record is storage evidence only. It cannot select a campaign or
    /// authorize an actor, session, native load, or gameplay mutation.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationRecord
    {
        private readonly byte[] dataDigest;
        private readonly byte[] infoDigest;
        private readonly byte[] sourcePositionsDigest;
        private readonly byte[] positionsDigest;

        internal CheckpointNativeMaterializationRecord(
            CheckpointNativeMaterializationKind kind, string folderPath,
            Guid folderIdentity, string basename, Guid storeId, Guid campaignId,
            ulong selectionGeneration, ActiveCampaignSelectionAnchorKind anchorKind,
            CampaignRevisionReference anchorReference,
            CampaignRevisionReference sourceReference, Guid transactionId,
            ulong dataLength, ulong infoLength, ulong sourcePositionsLength,
            ulong positionsLength, byte[] ownedDataDigest, byte[] ownedInfoDigest,
            byte[] ownedSourcePositionsDigest, byte[] ownedPositionsDigest,
            bool positionsSlotRewritten)
        {
            Kind = kind;
            FolderPath = folderPath;
            FolderIdentity = folderIdentity;
            Basename = basename;
            StoreId = storeId;
            CampaignId = campaignId;
            SelectionGeneration = selectionGeneration;
            AnchorKind = anchorKind;
            AnchorReference = anchorReference;
            SourceReference = sourceReference;
            TransactionId = transactionId;
            DataLength = dataLength;
            InfoLength = infoLength;
            SourcePositionsLength = sourcePositionsLength;
            PositionsLength = positionsLength;
            dataDigest = Clone(ownedDataDigest);
            infoDigest = Clone(ownedInfoDigest);
            sourcePositionsDigest = Clone(ownedSourcePositionsDigest);
            positionsDigest = Clone(ownedPositionsDigest);
            PositionsSlotRewritten = positionsSlotRewritten;
        }

        internal CheckpointNativeMaterializationKind Kind { get; }
        internal string FolderPath { get; }
        internal Guid FolderIdentity { get; }
        internal string Basename { get; }
        internal Guid StoreId { get; }
        internal Guid CampaignId { get; }
        internal ulong SelectionGeneration { get; }
        internal ActiveCampaignSelectionAnchorKind AnchorKind { get; }
        internal CampaignRevisionReference AnchorReference { get; }
        internal CampaignRevisionReference SourceReference { get; }
        internal Guid TransactionId { get; }
        internal ulong DataLength { get; }
        internal ulong InfoLength { get; }
        internal ulong SourcePositionsLength { get; }
        internal ulong PositionsLength { get; }
        internal bool PositionsSlotRewritten { get; }
        internal byte[] GetDataDigest() => Clone(dataDigest);
        internal byte[] GetInfoDigest() => Clone(infoDigest);
        internal byte[] GetSourcePositionsDigest() => Clone(sourcePositionsDigest);
        internal byte[] GetPositionsDigest() => Clone(positionsDigest);

        private static byte[] Clone(byte[] bytes)
            => bytes == null ? null : (byte[])bytes.Clone();
    }

    /// <summary>
    /// Closed, short-lived receipt for one materialized native slot. The receipt
    /// binds the exact index bytes and all three sibling files to the selected
    /// StoreId, generation, anchor and current head. Recheck it immediately before
    /// a native callback or delayed load; it is not actor/session authority.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationReadReceipt
    {
        private readonly byte[] encodedIndex;
        private readonly ICheckpointPublicationFiles files;

        internal CheckpointNativeMaterializationReadReceipt(
            string catalogRoot, string folderPath,
            CheckpointNativeMaterializationRecord record,
            byte[] ownedEncodedIndex, CheckpointNativeMetadata nativeMetadata,
            ICheckpointPublicationFiles ownedFiles)
        {
            CatalogRoot = catalogRoot;
            FolderPath = folderPath;
            Record = record;
            encodedIndex = (byte[])ownedEncodedIndex.Clone();
            NativeGameTime = nativeMetadata.GameTime;
            NativeStats = nativeMetadata.Stats;
            NativeRealTime = nativeMetadata.RealTime;
            NativeVersion = nativeMetadata.Version;
            NativeInfoFormatVersion = nativeMetadata.InfoFormatVersion;
            files = ownedFiles;
        }

        internal string CatalogRoot { get; }
        internal string FolderPath { get; }
        internal string Basename => Record.Basename;
        internal Guid CampaignId => Record.CampaignId;
        internal Guid StoreId => Record.StoreId;
        internal ulong SelectionGeneration => Record.SelectionGeneration;
        internal CampaignRevisionReference SourceReference => Record.SourceReference;
        internal float NativeGameTime { get; }
        internal string NativeStats { get; }
        internal string NativeRealTime { get; }
        internal float NativeVersion { get; }
        internal ushort NativeInfoFormatVersion { get; }
        internal CheckpointNativeMaterializationRecord Record { get; }
        internal ICheckpointPublicationFiles Files => files;

        internal byte[] GetEncodedIndexCopy() => (byte[])encodedIndex.Clone();

        // One host-start action asks the same captured receipt whether it is
        // current several times (menu redraw, newcomer detection, claim
        // capture). Each full check reopens the catalog, store and index. The
        // action shares one positive answer instead: no negative result is
        // cached, the scope never crosses a frame, and the native read and
        // admission recheck the receipt again after the action ends.
        [ThreadStatic] private static int currentCheckScopeDepth;
        [ThreadStatic] private static Dictionary<
            CheckpointNativeMaterializationReadReceipt, bool> currentCheckScopeVerdicts;

        internal static IDisposable EnterCurrentCheckScope() =>
            new CurrentCheckScope();

        private sealed class CurrentCheckScope : IDisposable
        {
            private bool disposed;

            internal CurrentCheckScope() { currentCheckScopeDepth++; }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (--currentCheckScopeDepth > 0) return;
                currentCheckScopeDepth = 0;
                currentCheckScopeVerdicts = null;
            }
        }

        /// <summary>
        /// Reopens the exact selected store and exact output files under the
        /// catalog→store→native-folder lock order. No caller callback is accepted.
        /// </summary>
        internal bool IsCurrent()
        {
            // Gameplay and join code ask this per message and inside loops, and
            // each full check reopens three leases and the store. A positive
            // answer stands while the memo stamp is unchanged: the same Unity
            // main-thread frame with no store or native save write since (see
            // PersistenceHotPathCache). No negative answer is kept. Without a
            // stamp source (the harnesses) nothing is kept.
            Func<object> stampSource = MemoStampSource;
            object stamp = stampSource?.Invoke();
            if (stamp != null && ReferenceEquals(stamp, memoStamp)) return true;
            memoStamp = null;
            bool current;
            using (MemoCheckScope?.Invoke()) current = IsCurrentScoped();
            if (current && stamp != null && ReferenceEquals(stamp, stampSource?.Invoke()))
                memoStamp = stamp;
            return current;
        }

        /// <summary>
        /// Returns a token that stays the same object while a positive check may
        /// be reused, or null when it may not. Set once by the mod at startup.
        /// </summary>
        internal static Func<object> MemoStampSource { get; set; }

        /// <summary>
        /// Opens the scope a check runs in, so its own maintenance writes do
        /// not void its memo (PersistenceHotPathCache). Set by the mod.
        /// </summary>
        internal static Func<IDisposable> MemoCheckScope { get; set; }

        private object memoStamp;

        private bool IsCurrentScoped()
        {
            if (currentCheckScopeDepth > 0)
            {
                Dictionary<CheckpointNativeMaterializationReadReceipt, bool> verdicts =
                    currentCheckScopeVerdicts;
                if (verdicts != null && verdicts.ContainsKey(this)) return true;
                bool valid = IsCurrentCore();
                if (valid)
                {
                    if (verdicts == null)
                        currentCheckScopeVerdicts = verdicts =
                            new Dictionary<
                                CheckpointNativeMaterializationReadReceipt, bool>();
                    verdicts[this] = true;
                }
                return valid;
            }
            return IsCurrentCore();
        }

        private bool IsCurrentCore()
        {
            return CheckpointNativeMaterializationStore.TryReopenReceipt(
                CatalogRoot, FolderPath, Basename, files,
                out CheckpointNativeMaterializationReadReceipt current,
                out _) && current != null &&
                CheckpointNativeMaterializationCodec.BytesEqual(
                    encodedIndex, current.encodedIndex) &&
                Record.SourceReference.Equals(current.Record.SourceReference) &&
                Record.StoreId == current.Record.StoreId &&
                Record.SelectionGeneration == current.Record.SelectionGeneration;
        }

        /// <summary>
        /// Worker-safe receipt currentness check using metadata admitted for
        /// this exact selected source.
        /// </summary>
        internal bool IsCurrent(CheckpointNativeMetadataEvidence metadataEvidence)
        {
            return metadataEvidence != null &&
                CheckpointNativeMaterializationStore.TryReopenReceipt(
                    CatalogRoot, FolderPath, Basename, files, metadataEvidence,
                    out CheckpointNativeMaterializationReadReceipt current, out _) &&
                current != null && CheckpointNativeMaterializationCodec.BytesEqual(
                    encodedIndex, current.encodedIndex) &&
                Record.SourceReference.Equals(current.Record.SourceReference) &&
                Record.StoreId == current.Record.StoreId &&
                Record.SelectionGeneration == current.Record.SelectionGeneration;
        }

        internal bool MatchesNativeGameTime(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value == NativeGameTime;
        }

        internal bool MatchesNativeMetadata(string stats, string realTime,
            float gameTime, float version)
        {
            return string.Equals(NativeStats, stats, StringComparison.Ordinal) &&
                string.Equals(NativeRealTime, realTime, StringComparison.Ordinal) &&
                MatchesNativeGameTime(gameTime) && !float.IsNaN(version) &&
                !float.IsInfinity(version) && version == NativeVersion;
        }

        internal bool MatchesNativeMetadata(string stats, string realTime,
            float gameTime, float version, ushort infoFormatVersion)
        {
            return infoFormatVersion == NativeInfoFormatVersion &&
                MatchesNativeMetadata(stats, realTime, gameTime, version);
        }
    }

    /// <summary>
    /// Owns the exact selected committed snapshot bound to a captured native
    /// materialization receipt. The snapshot is immutable point-in-time storage;
    /// IsCurrent rechecks its selection and indexed native siblings before a
    /// caller uses results across callbacks. This is storage custody only.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationReadSource : IDisposable
    {
        private readonly CheckpointNativeMaterializationReadReceipt receipt;
        private CheckpointCommittedSnapshot sourceSnapshot;

        internal CheckpointNativeMaterializationReadSource(
            CheckpointNativeMaterializationReadReceipt ownedReceipt,
            CheckpointCommittedSnapshot ownedSnapshot)
        {
            receipt = ownedReceipt ?? throw new ArgumentNullException(nameof(ownedReceipt));
            sourceSnapshot = ownedSnapshot ?? throw new ArgumentNullException(nameof(ownedSnapshot));
        }

        internal CheckpointNativeMaterializationReadReceipt Receipt => receipt;

        /// <summary>
        /// Exact committed bytes retained from the selected head at bind time.
        /// Keep this source object alive through the native completion/world
        /// lifetime; dispose it only when that owner retires.
        /// </summary>
        internal CheckpointCommittedSnapshot SourceSnapshot => sourceSnapshot;

        internal string NativeDataPath => Path.Combine(receipt.FolderPath,
            receipt.Basename + ".dat");
        internal string NativeInfoPath => Path.Combine(receipt.FolderPath,
            receipt.Basename + ".info");
        internal string NativePositionsPath => Path.Combine(receipt.FolderPath,
            receipt.Basename + ".coop_positions.json");

        /// <summary>
        /// Performs storage IO to reopen and recheck the captured selection,
        /// index and sibling outputs. Never call while holding a native lock or
        /// describe this as a callback-free lifetime check.
        /// </summary>
        internal bool IsCurrent()
        {
            CheckpointCommittedSnapshot snapshot = sourceSnapshot;
            return IsSourceLifetimeCurrent(snapshot) && receipt.IsCurrent() &&
                IsSourceLifetimeCurrent(snapshot);
        }

        /// <summary>
        /// Worker-safe storage currentness check using metadata admitted for
        /// this exact selected source.
        /// </summary>
        internal bool IsCurrent(CheckpointNativeMetadataEvidence metadataEvidence)
        {
            CheckpointCommittedSnapshot snapshot = sourceSnapshot;
            return metadataEvidence != null && IsSourceLifetimeCurrent(snapshot) &&
                receipt.IsCurrent(metadataEvidence) &&
                IsSourceLifetimeCurrent(snapshot);
        }

        /// <summary>
        /// Callback-free lifetime check for the immutable source snapshot after
        /// native activation. It deliberately does not require the durable head
        /// or index to remain current after this source's world has taken custody.
        /// </summary>
        internal bool IsSourceLifetimeCurrent()
        {
            return IsSourceLifetimeCurrent(sourceSnapshot);
        }

        /// <summary>
        /// Acquires catalog→store→native-folder custody for the bounded final
        /// native admission/publication boundary. The owner must dispose this
        /// before invoking completion callbacks or beginning asynchronous work.
        /// </summary>
        internal bool TryAcquireFinalAdmissionLease(
            out CheckpointNativeMaterializationFinalAdmissionLease lease)
            => CheckpointNativeMaterializationStore.TryAcquireFinalAdmissionLease(
                this, out lease);

        /// <summary>
        /// Worker-safe final custody acquisition with NativeInfo evidence
        /// admitted for this exact source.
        /// </summary>
        internal bool TryAcquireFinalAdmissionLease(
            CheckpointNativeMetadataEvidence metadataEvidence,
            out CheckpointNativeMaterializationFinalAdmissionLease lease)
            => CheckpointNativeMaterializationStore.TryAcquireFinalAdmissionLease(
                this, metadataEvidence, out lease);

        internal bool TryReadNativeData(out byte[] bytes)
            => TryReadBoundSourceComponent(sourceSnapshot, 0,
                receipt.Record.DataLength,
                receipt.Record.GetDataDigest(),
                CheckpointNativeMaterializationCodec.MaximumNativeDataBytes, out bytes);

        internal bool TryReadNativeInfo(out byte[] bytes)
            => TryReadBoundSourceComponent(sourceSnapshot, 1,
                receipt.Record.InfoLength,
                receipt.Record.GetInfoDigest(),
                CheckpointNativeMaterializationCodec.MaximumNativeInfoBytes, out bytes);

        internal bool TryReadSourcePositions(out byte[] bytes)
            => TryReadBoundSourceComponent(sourceSnapshot, 2,
                receipt.Record.SourcePositionsLength,
                receipt.Record.GetSourcePositionsDigest(),
                CheckpointNativeMaterializationCodec.MaximumPositionsBytes, out bytes);

        public void Dispose()
        {
            CheckpointCommittedSnapshot snapshot = sourceSnapshot;
            sourceSnapshot = null;
            snapshot?.Dispose();
        }

        private bool TryReadBoundSourceComponent(CheckpointCommittedSnapshot snapshot,
            int componentIndex, ulong expectedLength, byte[] expectedDigest, int maximumBytes,
            out byte[] bytes)
        {
            bytes = null;
            if (!IsCurrent() || snapshot == null || snapshot.Manifest == null ||
                componentIndex < 0 || componentIndex >= snapshot.Manifest.ComponentCount ||
                componentIndex > 2) return false;
            CheckpointComponentReference component = snapshot.Manifest.GetComponent(componentIndex);
            CheckpointBlobReference blob = component?.Blob;
            CheckpointBlobReference manifestBlob = componentIndex == 0
                ? snapshot.Manifest.NativeData : componentIndex == 1
                    ? snapshot.Manifest.NativeInfo : snapshot.Manifest.NativePositions;
            if (blob == null || !ReferenceEquals(blob, manifestBlob) ||
                blob.ByteLength != expectedLength ||
                expectedLength == 0 || expectedLength > (ulong)maximumBytes ||
                !CheckpointNativeMaterializationCodec.BytesEqual(
                    blob.GetHash(), expectedDigest)) return false;

            try
            {
                int length = checked((int)expectedLength);
                var owned = new byte[length];
                using (Stream input = snapshot.OpenComponentRead(component))
                {
                    int offset = 0;
                    while (offset < owned.Length)
                    {
                        int read = input.Read(owned, offset, owned.Length - offset);
                        if (read <= 0 || read > owned.Length - offset) return false;
                        offset += read;
                    }
                    if (input.ReadByte() != -1) return false;
                }
                using (SHA256 algorithm = SHA256.Create())
                    if (!CheckpointNativeMaterializationCodec.BytesEqual(
                            algorithm.ComputeHash(owned), expectedDigest)) return false;
                if (!IsCurrent() || !IsSourceLifetimeCurrent(snapshot)) return false;
                bytes = owned;
                return true;
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private bool IsSourceLifetimeCurrent(CheckpointCommittedSnapshot expectedSnapshot)
        {
            return expectedSnapshot != null &&
                ReferenceEquals(expectedSnapshot, sourceSnapshot) &&
                expectedSnapshot.IsOpen && expectedSnapshot.Reference != null &&
                expectedSnapshot.Reference.Equals(receipt.SourceReference);
        }
    }

    /// <summary>
    /// Short-lived final storage custody for native admission. It keeps the
    /// exact selected catalog/store and native-folder locks held while callers
    /// perform their final synchronous native probes and passive owner checks.
    /// It carries no actor or gameplay authority.
    /// </summary>
    internal sealed class CheckpointNativeMaterializationFinalAdmissionLease : IDisposable
    {
        private readonly object gate = new object();
        private readonly CheckpointNativeMaterializationReadSource source;
        private ActiveCampaignSelectionMutationLease mutationLease;
        private CheckpointPublicationLease folderLease;
        private bool disposed;

        internal CheckpointNativeMaterializationFinalAdmissionLease(
            CheckpointNativeMaterializationReadSource ownedSource,
            ActiveCampaignSelectionMutationLease ownedMutationLease,
            CheckpointPublicationLease ownedFolderLease)
        {
            source = ownedSource ?? throw new ArgumentNullException(nameof(ownedSource));
            mutationLease = ownedMutationLease ??
                throw new ArgumentNullException(nameof(ownedMutationLease));
            folderLease = ownedFolderLease ??
                throw new ArgumentNullException(nameof(ownedFolderLease));
        }

        internal bool IsCurrent()
        {
            if (!TryCapture(out ActiveCampaignSelectionMutationLease capturedMutation,
                    out CheckpointPublicationLease capturedFolder) ||
                !source.IsSourceLifetimeCurrent() ||
                !CheckpointNativeMaterializationStore.IsFinalAdmissionCurrent(
                    source, capturedMutation, capturedFolder)) return false;
            return StillOwns(capturedMutation, capturedFolder) &&
                source.IsSourceLifetimeCurrent();
        }

        /// <summary>
        /// Worker-safe currentness check using exact NativeInfo evidence. Null
        /// evidence never falls through to the native metadata decoder.
        /// </summary>
        internal bool IsCurrent(CheckpointNativeMetadataEvidence metadataEvidence)
        {
            if (metadataEvidence == null ||
                !TryCapture(out ActiveCampaignSelectionMutationLease capturedMutation,
                    out CheckpointPublicationLease capturedFolder) ||
                !source.IsSourceLifetimeCurrent() ||
                !CheckpointNativeMaterializationStore.IsFinalAdmissionCurrent(
                    source, capturedMutation, capturedFolder, metadataEvidence)) return false;
            return StillOwns(capturedMutation, capturedFolder) &&
                source.IsSourceLifetimeCurrent();
        }

        /// <summary>Callback-free final custody pin after IsCurrent storage IO.</summary>
        internal bool IsCustodyCurrent()
        {
            if (!TryCapture(out ActiveCampaignSelectionMutationLease capturedMutation,
                    out CheckpointPublicationLease capturedFolder)) return false;
            return source.IsSourceLifetimeCurrent() &&
                capturedMutation.IsLeaseCustodyCurrent() &&
                capturedFolder.IsHeldFor(source.Receipt.FolderPath) &&
                StillOwns(capturedMutation, capturedFolder);
        }

        /// <summary>Callback-free retained immutable snapshot lifetime pin.</summary>
        internal bool IsSourceLifetimeCurrent() => source.IsSourceLifetimeCurrent();

        public void Dispose()
        {
            ActiveCampaignSelectionMutationLease mutation;
            CheckpointPublicationLease folder;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                mutation = mutationLease;
                folder = folderLease;
                mutationLease = null;
                folderLease = null;
            }
            if (folder != null) folder.Dispose();
            if (mutation != null) mutation.Dispose();
        }

        private bool TryCapture(out ActiveCampaignSelectionMutationLease capturedMutation,
            out CheckpointPublicationLease capturedFolder)
        {
            lock (gate)
            {
                capturedMutation = mutationLease;
                capturedFolder = folderLease;
                return !disposed && capturedMutation != null && capturedFolder != null;
            }
        }

        private bool StillOwns(ActiveCampaignSelectionMutationLease capturedMutation,
            CheckpointPublicationLease capturedFolder)
        {
            lock (gate)
                return !disposed && ReferenceEquals(mutationLease, capturedMutation) &&
                    ReferenceEquals(folderLease, capturedFolder);
        }
    }

    /// <summary>
    /// Canonical bounded storage codecs for native materialization records,
    /// folder identities and the single in-flight transaction. Every decoder
    /// checks exact length, digest, fields, and a byte-for-byte canonical re-encode.
    /// </summary>
    internal static class CheckpointNativeMaterializationCodec
    {
        internal const string ManagedDirectoryName = ".bftg-native-materialization";
        internal const int MaximumFolderPathBytes = 2048;
        internal const int MaximumManagedEntries = 128;
        internal const int MaximumMaterializedSlots = 64;
        internal const int MaximumRecordBytes = 4096;
        internal const int MaximumJournalBytes = 2 * MaximumRecordBytes + 128;
        internal const int MaximumNativeDataBytes = 128 * 1024 * 1024;
        internal const int MaximumNativeInfoBytes = 64 * 1024;
        internal const int MaximumPositionsBytes = 64 * 1024;
        internal const int MaximumBasenameBytes = 48;

        private static readonly byte[] RecordMagic = { (byte)'G', (byte)'K', (byte)'N', (byte)'I' };
        private static readonly byte[] JournalMagic = { (byte)'G', (byte)'K', (byte)'N', (byte)'J' };
        private static readonly byte[] FolderMagic = { (byte)'G', (byte)'K', (byte)'N', (byte)'D' };
        private static readonly byte[] RecordDomain = Encoding.ASCII.GetBytes("BFTG/NATIVE-MATERIALIZATION/INDEX/v1\0");
        private static readonly byte[] JournalDomain = Encoding.ASCII.GetBytes("BFTG/NATIVE-MATERIALIZATION/JOURNAL/v1\0");
        private static readonly byte[] FolderDomain = Encoding.ASCII.GetBytes("BFTG/NATIVE-MATERIALIZATION/FOLDER/v1\0");
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private const byte Version = 1;
        private const int DigestBytes = 32;

        internal static bool IsReservedBasename(string basename)
        {
            // Reserve case aliases of this namespace too: on a case-insensitive
            // native filesystem, an uppercase spelling can address the exact
            // canonical path while the strict parser must reject it as authority.
            const string prefix = "coop_";
            if (basename == null || basename.Length != prefix.Length + 32 ||
                !basename.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            for (int index = prefix.Length; index < basename.Length; index++)
            {
                char value = basename[index];
                if (!((value >= '0' && value <= '9') ||
                      (value >= 'a' && value <= 'f') ||
                      (value >= 'A' && value <= 'F'))) return false;
            }
            return true;
        }

        internal static bool TryCreateBasename(CheckpointNativeMaterializationKind kind,
            Guid campaignId, out string basename)
        {
            basename = null;
            if (campaignId == Guid.Empty || !IsKnownKind(kind)) return false;
            // The campaign identity, rather than the operation that last
            // materialized it, owns its one native slot. A new fork has a new
            // campaign ID and therefore receives a distinct recognized co-op
            // basename; continuing that fork reuses this same basename.
            basename = "coop_" + campaignId.ToString("N");
            return true;
        }

        internal static bool TryParseCampaignBasename(string basename,
            out Guid campaignId)
        {
            campaignId = Guid.Empty;
            const string prefix = "coop_";
            if (basename == null || basename.Length != prefix.Length + 32 ||
                !basename.StartsWith(prefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(basename.Substring(prefix.Length), "N", out Guid id) ||
                id == Guid.Empty || !string.Equals(basename,
                    prefix + id.ToString("N"), StringComparison.Ordinal)) return false;
            campaignId = id;
            return true;
        }

        internal static bool TryEncodeRecord(CheckpointNativeMaterializationRecord record,
            out byte[] bytes)
        {
            bytes = null;
            if (!ValidateRecord(record, out byte[] pathBytes, out byte[] anchorBytes,
                    out byte[] sourceBytes)) return false;
            byte[] basenameBytes = Encoding.ASCII.GetBytes(record.Basename);
            int bodyLength;
            try
            {
                bodyLength = checked(4 + 1 + 1 + 1 + 1 + 16 + 2 + pathBytes.Length +
                    1 + basenameBytes.Length + 16 + 16 + 8 +
                    CampaignLineageCodec.ReferenceSize * 2 + 16 +
                    8 * 4 + DigestBytes * 4);
            }
            catch (OverflowException) { return false; }
            if (bodyLength + DigestBytes > MaximumRecordBytes) return false;
            var encoded = new byte[bodyLength + DigestBytes];
            int offset = 0;
            Copy(RecordMagic, encoded, ref offset);
            encoded[offset++] = Version;
            encoded[offset++] = (byte)record.Kind;
            encoded[offset++] = (byte)record.AnchorKind;
            encoded[offset++] = record.PositionsSlotRewritten ? (byte)1 : (byte)0;
            WriteGuid(encoded, ref offset, record.FolderIdentity);
            WriteUInt16(encoded, ref offset, checked((ushort)pathBytes.Length));
            Copy(pathBytes, encoded, ref offset);
            encoded[offset++] = checked((byte)basenameBytes.Length);
            Copy(basenameBytes, encoded, ref offset);
            WriteGuid(encoded, ref offset, record.StoreId);
            WriteGuid(encoded, ref offset, record.CampaignId);
            WriteUInt64(encoded, ref offset, record.SelectionGeneration);
            Copy(anchorBytes, encoded, ref offset);
            Copy(sourceBytes, encoded, ref offset);
            WriteGuid(encoded, ref offset, record.TransactionId);
            WriteUInt64(encoded, ref offset, record.DataLength);
            WriteUInt64(encoded, ref offset, record.InfoLength);
            WriteUInt64(encoded, ref offset, record.SourcePositionsLength);
            WriteUInt64(encoded, ref offset, record.PositionsLength);
            Copy(record.GetDataDigest(), encoded, ref offset);
            Copy(record.GetInfoDigest(), encoded, ref offset);
            Copy(record.GetSourcePositionsDigest(), encoded, ref offset);
            Copy(record.GetPositionsDigest(), encoded, ref offset);
            WriteDigest(RecordDomain, encoded, 0, offset, out byte[] digest);
            Copy(digest, encoded, ref offset);
            if (offset != encoded.Length) return false;
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeRecord(byte[] bytes,
            out CheckpointNativeMaterializationRecord record)
        {
            record = null;
            if (bytes == null || bytes.Length < 4 + 4 + 16 + 2 + 1 + 16 + 16 + 8 +
                    CampaignLineageCodec.ReferenceSize * 2 + 16 + 8 * 4 + DigestBytes * 5 + 1 ||
                bytes.Length > MaximumRecordBytes) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                int offset = 0;
                if (!Has(frozen, ref offset, RecordMagic) || frozen[offset++] != Version)
                    return false;
                CheckpointNativeMaterializationKind kind = (CheckpointNativeMaterializationKind)frozen[offset++];
                ActiveCampaignSelectionAnchorKind anchorKind = (ActiveCampaignSelectionAnchorKind)frozen[offset++];
                byte rewrittenByte = frozen[offset++];
                if (!IsKnownKind(kind) || !IsKnownAnchorKind(anchorKind) || rewrittenByte > 1)
                    return false;
                Guid folderIdentity = ReadGuid(frozen, ref offset);
                ushort pathLength = ReadUInt16(frozen, ref offset);
                if (pathLength == 0 || pathLength > MaximumFolderPathBytes ||
                    offset > frozen.Length - pathLength) return false;
                string folderPath = StrictUtf8.GetString(frozen, offset, pathLength);
                offset += pathLength;
                byte basenameLength = frozen[offset++];
                if (basenameLength == 0 || basenameLength > MaximumBasenameBytes ||
                    offset > frozen.Length - basenameLength) return false;
                string basename = Encoding.ASCII.GetString(frozen, offset, basenameLength);
                offset += basenameLength;
                Guid storeId = ReadGuid(frozen, ref offset);
                Guid campaignId = ReadGuid(frozen, ref offset);
                ulong generation = ReadUInt64(frozen, ref offset);
                if (!ReadReference(frozen, ref offset, out CampaignRevisionReference anchor) ||
                    !ReadReference(frozen, ref offset, out CampaignRevisionReference source)) return false;
                Guid transactionId = ReadGuid(frozen, ref offset);
                ulong dataLength = ReadUInt64(frozen, ref offset);
                ulong infoLength = ReadUInt64(frozen, ref offset);
                ulong sourcePositionsLength = ReadUInt64(frozen, ref offset);
                ulong positionsLength = ReadUInt64(frozen, ref offset);
                byte[] dataDigest = ReadBytes(frozen, ref offset, DigestBytes);
                byte[] infoDigest = ReadBytes(frozen, ref offset, DigestBytes);
                byte[] sourcePositionsDigest = ReadBytes(frozen, ref offset, DigestBytes);
                byte[] positionsDigest = ReadBytes(frozen, ref offset, DigestBytes);
                int bodyLength = offset;
                byte[] storedDigest = ReadBytes(frozen, ref offset, DigestBytes);
                if (offset != frozen.Length || !DigestMatches(RecordDomain,
                        frozen, bodyLength, storedDigest)) return false;
                var candidate = new CheckpointNativeMaterializationRecord(kind,
                    folderPath, folderIdentity, basename, storeId, campaignId,
                    generation, anchorKind, anchor, source, transactionId,
                    dataLength, infoLength, sourcePositionsLength, positionsLength,
                    dataDigest, infoDigest, sourcePositionsDigest, positionsDigest,
                    rewrittenByte == 1);
                if (!TryEncodeRecord(candidate, out byte[] canonical) ||
                    !BytesEqual(frozen, canonical)) return false;
                record = candidate;
                return true;
            }
            catch (Exception)
            {
                record = null;
                return false;
            }
        }

        internal static bool TryEncodeJournal(Guid transactionId, byte[] oldRecordBytes,
            byte[] newRecordBytes, out byte[] bytes)
        {
            bytes = null;
            if (transactionId == Guid.Empty || newRecordBytes == null ||
                newRecordBytes.Length > MaximumRecordBytes ||
                !TryDecodeRecord(newRecordBytes, out CheckpointNativeMaterializationRecord next) ||
                next.TransactionId != transactionId) return false;
            if (oldRecordBytes != null)
            {
                if (oldRecordBytes.Length > MaximumRecordBytes ||
                    !TryDecodeRecord(oldRecordBytes, out CheckpointNativeMaterializationRecord previous) ||
                    previous.Basename != next.Basename || previous.FolderIdentity != next.FolderIdentity ||
                    previous.FolderPath != next.FolderPath) return false;
            }
            int bodyLength = 4 + 1 + 16 + 1 + 2 + (oldRecordBytes?.Length ?? 0) +
                2 + newRecordBytes.Length;
            if (bodyLength + DigestBytes > MaximumJournalBytes) return false;
            var encoded = new byte[bodyLength + DigestBytes];
            int offset = 0;
            Copy(JournalMagic, encoded, ref offset);
            encoded[offset++] = Version;
            WriteGuid(encoded, ref offset, transactionId);
            encoded[offset++] = oldRecordBytes == null ? (byte)0 : (byte)1;
            WriteUInt16(encoded, ref offset, checked((ushort)(oldRecordBytes?.Length ?? 0)));
            if (oldRecordBytes != null) Copy(oldRecordBytes, encoded, ref offset);
            WriteUInt16(encoded, ref offset, checked((ushort)newRecordBytes.Length));
            Copy(newRecordBytes, encoded, ref offset);
            WriteDigest(JournalDomain, encoded, 0, offset, out byte[] digest);
            Copy(digest, encoded, ref offset);
            if (offset != encoded.Length) return false;
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeJournal(byte[] bytes, out Guid transactionId,
            out byte[] oldRecordBytes, out byte[] newRecordBytes)
        {
            transactionId = Guid.Empty;
            oldRecordBytes = null;
            newRecordBytes = null;
            if (bytes == null || bytes.Length < 4 + 1 + 16 + 1 + 2 + 2 + DigestBytes ||
                bytes.Length > MaximumJournalBytes) return false;
            byte[] frozen = (byte[])bytes.Clone();
            try
            {
                int offset = 0;
                if (!Has(frozen, ref offset, JournalMagic) || frozen[offset++] != Version)
                    return false;
                Guid tx = ReadGuid(frozen, ref offset);
                byte oldPresent = frozen[offset++];
                ushort oldLength = ReadUInt16(frozen, ref offset);
                if (tx == Guid.Empty || oldPresent > 1 ||
                    (oldPresent == 0) != (oldLength == 0) ||
                    oldLength > MaximumRecordBytes || offset > frozen.Length - oldLength)
                    return false;
                byte[] oldBytes = oldLength == 0 ? null : ReadBytes(frozen, ref offset, oldLength);
                ushort newLength = ReadUInt16(frozen, ref offset);
                if (newLength == 0 || newLength > MaximumRecordBytes ||
                    offset > frozen.Length - newLength) return false;
                byte[] newBytes = ReadBytes(frozen, ref offset, newLength);
                int bodyLength = offset;
                byte[] storedDigest = ReadBytes(frozen, ref offset, DigestBytes);
                if (offset != frozen.Length || !DigestMatches(JournalDomain,
                        frozen, bodyLength, storedDigest) ||
                    !TryDecodeRecord(newBytes, out CheckpointNativeMaterializationRecord next) ||
                    next.TransactionId != tx) return false;
                if (oldBytes != null &&
                    (!TryDecodeRecord(oldBytes, out CheckpointNativeMaterializationRecord previous) ||
                     previous.Basename != next.Basename ||
                     previous.FolderIdentity != next.FolderIdentity ||
                     previous.FolderPath != next.FolderPath)) return false;
                if (!TryEncodeJournal(tx, oldBytes, newBytes, out byte[] canonical) ||
                    !BytesEqual(frozen, canonical)) return false;
                transactionId = tx;
                oldRecordBytes = oldBytes;
                newRecordBytes = newBytes;
                return true;
            }
            catch (Exception)
            {
                transactionId = Guid.Empty;
                oldRecordBytes = null;
                newRecordBytes = null;
                return false;
            }
        }

        internal static bool TryEncodeFolderIdentity(string folderPath, Guid identity,
            out byte[] bytes)
        {
            bytes = null;
            if (identity == Guid.Empty || !TryEncodeFolderPath(folderPath, out byte[] pathBytes))
                return false;
            var encoded = new byte[4 + 1 + 16 + 2 + pathBytes.Length + DigestBytes];
            int offset = 0;
            Copy(FolderMagic, encoded, ref offset);
            encoded[offset++] = Version;
            WriteGuid(encoded, ref offset, identity);
            WriteUInt16(encoded, ref offset, checked((ushort)pathBytes.Length));
            Copy(pathBytes, encoded, ref offset);
            WriteDigest(FolderDomain, encoded, 0, offset, out byte[] digest);
            Copy(digest, encoded, ref offset);
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeFolderIdentity(byte[] bytes, string expectedPath,
            out Guid identity)
        {
            identity = Guid.Empty;
            if (bytes == null || bytes.Length < 4 + 1 + 16 + 2 + 1 + DigestBytes ||
                !TryEncodeFolderPath(expectedPath, out byte[] expectedPathBytes)) return false;
            try
            {
                int offset = 0;
                if (!Has(bytes, ref offset, FolderMagic) || bytes[offset++] != Version)
                    return false;
                Guid candidate = ReadGuid(bytes, ref offset);
                ushort pathLength = ReadUInt16(bytes, ref offset);
                if (pathLength == 0 || pathLength != expectedPathBytes.Length ||
                    offset > bytes.Length - pathLength) return false;
                byte[] pathBytes = ReadBytes(bytes, ref offset, pathLength);
                int bodyLength = offset;
                byte[] storedDigest = ReadBytes(bytes, ref offset, DigestBytes);
                if (offset != bytes.Length || candidate == Guid.Empty ||
                    !BytesEqual(pathBytes, expectedPathBytes) ||
                    !DigestMatches(FolderDomain, bytes, bodyLength, storedDigest) ||
                    !TryEncodeFolderIdentity(expectedPath, candidate, out byte[] canonical) ||
                    !BytesEqual(bytes, canonical)) return false;
                identity = candidate;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            int different = 0;
            for (int i = 0; i < left.Length; i++) different |= left[i] ^ right[i];
            return different == 0;
        }

        private static bool ValidateRecord(CheckpointNativeMaterializationRecord record,
            out byte[] pathBytes, out byte[] anchorBytes, out byte[] sourceBytes)
        {
            pathBytes = null;
            anchorBytes = null;
            sourceBytes = null;
            if (record == null || !IsKnownKind(record.Kind) ||
                !IsKnownAnchorKind(record.AnchorKind) || record.FolderIdentity == Guid.Empty ||
                !TryEncodeFolderPath(record.FolderPath, out pathBytes) ||
                !TryParseCampaignBasename(record.Basename, out Guid parsedCampaign) ||
                parsedCampaign != record.CampaignId || record.StoreId == Guid.Empty ||
                record.CampaignId == Guid.Empty || record.SelectionGeneration == 0 ||
                record.AnchorReference == null || record.SourceReference == null ||
                record.AnchorReference.CampaignId != record.CampaignId ||
                record.SourceReference.CampaignId != record.CampaignId ||
                record.TransactionId == Guid.Empty || record.DataLength == 0 ||
                record.DataLength > MaximumNativeDataBytes || record.InfoLength == 0 ||
                record.InfoLength > MaximumNativeInfoBytes ||
                record.SourcePositionsLength == 0 ||
                record.SourcePositionsLength > MaximumPositionsBytes ||
                record.PositionsLength == 0 || record.PositionsLength > MaximumPositionsBytes ||
                !ValidDigest(record.GetDataDigest()) || !ValidDigest(record.GetInfoDigest()) ||
                !ValidDigest(record.GetSourcePositionsDigest()) ||
                !ValidDigest(record.GetPositionsDigest())) return false;
            if (!record.PositionsSlotRewritten &&
                (record.SourcePositionsLength != record.PositionsLength ||
                 !BytesEqual(record.GetSourcePositionsDigest(), record.GetPositionsDigest())))
                return false;
            if (!CampaignLineageCodec.TryEncodeReference(record.AnchorReference,
                    out anchorBytes, out _) ||
                !CampaignLineageCodec.TryEncodeReference(record.SourceReference,
                    out sourceBytes, out _)) return false;
            return anchorBytes.Length == CampaignLineageCodec.ReferenceSize &&
                sourceBytes.Length == CampaignLineageCodec.ReferenceSize;
        }

        private static bool TryEncodeFolderPath(string path, out byte[] encoded)
        {
            encoded = null;
            if (string.IsNullOrEmpty(path) || path.IndexOf('\0') >= 0) return false;
            try
            {
                string full = Path.GetFullPath(path);
                if (!string.Equals(full, path, Path.DirectorySeparatorChar == '\\'
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
                byte[] bytes = StrictUtf8.GetBytes(path);
                if (bytes.Length == 0 || bytes.Length > MaximumFolderPathBytes) return false;
                encoded = bytes;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool IsKnownKind(CheckpointNativeMaterializationKind kind)
            => kind == CheckpointNativeMaterializationKind.Continue ||
               kind == CheckpointNativeMaterializationKind.Fork;

        private static bool IsKnownAnchorKind(ActiveCampaignSelectionAnchorKind kind)
            => kind == ActiveCampaignSelectionAnchorKind.LocalCommit ||
               kind == ActiveCampaignSelectionAnchorKind.ReplicaInstall;

        private static bool ValidDigest(byte[] digest)
        {
            if (digest == null || digest.Length != DigestBytes) return false;
            int any = 0;
            for (int i = 0; i < digest.Length; i++) any |= digest[i];
            return any != 0;
        }

        private static bool ReadReference(byte[] bytes, ref int offset,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (offset < 0 || offset > bytes.Length - CampaignLineageCodec.ReferenceSize)
                return false;
            byte[] encoded = ReadBytes(bytes, ref offset, CampaignLineageCodec.ReferenceSize);
            return CampaignLineageCodec.TryDecodeReference(encoded, out reference, out _);
        }

        private static void WriteDigest(byte[] domain, byte[] source, int offset,
            int length, out byte[] digest)
        {
            byte[] preimage = new byte[checked(domain.Length + length)];
            Buffer.BlockCopy(domain, 0, preimage, 0, domain.Length);
            Buffer.BlockCopy(source, offset, preimage, domain.Length, length);
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(preimage);
        }

        private static bool DigestMatches(byte[] domain, byte[] source,
            int bodyLength, byte[] expected)
        {
            if (expected == null || expected.Length != DigestBytes || bodyLength < 0 ||
                bodyLength > source.Length) return false;
            WriteDigest(domain, source, 0, bodyLength, out byte[] actual);
            return BytesEqual(actual, expected);
        }

        private static bool Has(byte[] source, ref int offset, byte[] expected)
        {
            if (source == null || expected == null || offset < 0 ||
                offset > source.Length - expected.Length) return false;
            for (int i = 0; i < expected.Length; i++)
                if (source[offset + i] != expected[i]) return false;
            offset += expected.Length;
            return true;
        }

        private static void Copy(byte[] source, byte[] destination, ref int offset)
        {
            Buffer.BlockCopy(source, 0, destination, offset, source.Length);
            offset = checked(offset + source.Length);
        }

        private static byte[] ReadBytes(byte[] source, ref int offset, int count)
        {
            if (count < 0 || offset < 0 || offset > source.Length - count)
                throw new InvalidDataException();
            var result = new byte[count];
            Buffer.BlockCopy(source, offset, result, 0, count);
            offset = checked(offset + count);
            return result;
        }

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] encoded = value.ToByteArray();
            Buffer.BlockCopy(encoded, 0, bytes, offset, encoded.Length);
            offset = checked(offset + encoded.Length);
        }

        private static Guid ReadGuid(byte[] bytes, ref int offset)
            => new Guid(ReadBytes(bytes, ref offset, 16));

        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 2) throw new InvalidDataException();
            ushort value = (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
            offset += 2;
            return value;
        }

        private static void WriteUInt64(byte[] bytes, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                bytes[offset++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            if (offset < 0 || offset > bytes.Length - 8) throw new InvalidDataException();
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)bytes[offset++] << shift;
            return value;
        }
    }
}
