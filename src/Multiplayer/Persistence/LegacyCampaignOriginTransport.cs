using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Why a portable legacy-origin transport failed. Every value other than
    /// <see cref="None"/> is a safe refusal: no campaign head, selection, native
    /// slot, character or original legacy file is changed.
    /// </summary>
    internal enum LegacyCampaignOriginTransportFailure : byte
    {
        None = 0,
        InvalidRequest,
        Missing,
        NoOrigin,
        OriginUnavailable,
        OriginMalformed,
        HeadAdvanced,
        NotCanonical,
        ForeignCampaign,
        ForeignHost,
        InvalidRoster,
        MissingHead,
        AncestryUnproven,
        LocalClaimConflict,
        CorruptStore,
        StorageFailure,
        Conflict
    }

    /// <summary>
    /// What a receiving machine holds after it accepted one portable origin
    /// record for an installed replica. The receipt is an in-memory summary of
    /// durable bytes; it authorizes nothing and is not an install or load permit.
    /// </summary>
    internal sealed class LegacyCampaignOriginTransportReceipt
    {
        private readonly byte[] originDigest;

        internal LegacyCampaignOriginTransportReceipt(Guid campaignId, Guid storeId,
            CampaignRevisionReference selectedHead, CampaignRevisionReference originHead,
            byte[] ownedOriginDigest)
        {
            CampaignId = campaignId;
            StoreId = storeId;
            SelectedHead = selectedHead;
            OriginHead = originHead;
            originDigest = ownedOriginDigest == null ? null : (byte[])ownedOriginDigest.Clone();
        }

        internal Guid CampaignId { get; }
        internal Guid StoreId { get; }
        internal CampaignRevisionReference SelectedHead { get; }
        internal CampaignRevisionReference OriginHead { get; }
        internal byte[] GetOriginDigest()
            => originDigest == null ? null : (byte[])originDigest.Clone();

        internal bool ExactlyEquals(LegacyCampaignOriginTransportReceipt other)
            => other != null && CampaignId == other.CampaignId && StoreId == other.StoreId &&
                SameReference(SelectedHead, other.SelectedHead) &&
                SameReference(OriginHead, other.OriginHead) &&
                LegacyConversionRecordBytes.SameBytes(originDigest, other.originDigest);

        private static bool SameReference(CampaignRevisionReference left,
            CampaignRevisionReference right)
            => left == null ? right == null : left.Equals(right);
    }

    /// <summary>
    /// The receiving machine's durable copy of one transported <c>GKLO</c> origin
    /// frame. It lives in its own directory beside the checkpoint stores, never in
    /// the legacy conversion claim catalog: a machine whose entire local claim and
    /// catalog are absent can still hold and use this evidence. The directory
    /// holds at most <see cref="MaximumEntries"/> exact canonical frames, and a
    /// frame is never replaced by different bytes.
    /// <para>
    /// A readable frame is content evidence only. It does not authenticate the
    /// sender, select a campaign, install a replica, or grant enrollment. The
    /// portable transport caller must authenticate the host and bind the frame to
    /// the local installed head before calling <see cref="TryWrite"/> or
    /// <see cref="LegacyCampaignOriginTransport.TryAccept"/>.
    /// </para>
    /// </summary>
    internal static class LegacyCampaignOriginPortableStore
    {
        internal const string DirectoryName = LegacyOriginTransferFile.DirectoryName;
        internal const string FileExtension = LegacyOriginTransferFile.FileExtension;
        internal const int MaximumEntries = LegacyOriginTransferFile.MaximumEntries;

        internal static string DirectoryPath(string catalogRoot)
            => LegacyOriginTransferFile.DirectoryPath(catalogRoot);

        internal static string PathFor(string catalogRoot, Guid campaignId)
            => LegacyOriginTransferFile.PathFor(catalogRoot, campaignId);

        /// <summary>
        /// Reads one campaign's portable record. A missing directory or file is
        /// <see cref="LegacyCampaignOriginTransportFailure.Missing"/> and means no
        /// transported evidence exists. A directory at the file name, an oversized
        /// or truncated file, a non-canonical frame, or a frame naming another
        /// campaign is corrupt evidence and refuses.
        /// </summary>
        internal static bool TryRead(string catalogRoot, Guid campaignId,
            ICheckpointPublicationFiles files, out byte[] encoded,
            out LegacyCampaignOriginTransportFailure failure)
        {
            encoded = null;
            failure = LegacyCampaignOriginTransportFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                files == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string resolved) || !SamePath(resolved, catalogRoot))
            {
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
            string directory = DirectoryPath(resolved);
            string path = PathFor(resolved, campaignId);
            try
            {
                if (files.FileExists(directory))
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                if (!files.DirectoryExists(directory))
                {
                    failure = LegacyCampaignOriginTransportFailure.Missing;
                    return false;
                }
                if (!CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                        directory))
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                string[] names = files.ListFiles(directory);
                if (names == null || names.Length > MaximumEntries)
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                if (files.DirectoryExists(path))
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                if (!files.FileExists(path))
                {
                    failure = LegacyCampaignOriginTransportFailure.Missing;
                    return false;
                }
                if (!TryReadBounded(files, path,
                        LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                        out byte[] bytes) ||
                    !LegacyCampaignOriginEvidenceCodec.TryDecode(bytes,
                        out LegacyCampaignOriginEvidence evidence, out _) ||
                    evidence == null || evidence.CampaignId != campaignId ||
                    !LegacyConversionRecordBytes.SameBytes(bytes,
                        evidence.GetEncodedBytes()))
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                encoded = bytes;
                failure = LegacyCampaignOriginTransportFailure.None;
                return true;
            }
            catch (Exception)
            {
                encoded = null;
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
        }

        internal static bool TryReadEvidence(string catalogRoot, Guid campaignId,
            ICheckpointPublicationFiles files, out LegacyCampaignOriginEvidence evidence,
            out LegacyCampaignOriginTransportFailure failure)
        {
            evidence = null;
            if (!TryRead(catalogRoot, campaignId, files, out byte[] encoded,
                    out failure)) return false;
            if (!LegacyCampaignOriginEvidenceCodec.TryDecode(encoded,
                    out evidence, out _) || evidence == null)
            {
                evidence = null;
                failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                return false;
            }
            failure = LegacyCampaignOriginTransportFailure.None;
            return true;
        }

        /// <summary>
        /// Keeps one canonical transported record. The exact same frame is
        /// idempotent; different bytes at the same campaign are refused without
        /// replacing the earlier evidence. Writes are flushed, moved without
        /// replacement and read back.
        /// </summary>
        internal static bool TryWrite(string catalogRoot, Guid campaignId, byte[] encoded,
            ICheckpointPublicationFiles files,
            out LegacyCampaignOriginTransportFailure failure)
        {
            failure = LegacyCampaignOriginTransportFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                encoded == null || files == null) return false;
            if (!LegacyCampaignOriginEvidenceCodec.TryDecode(encoded,
                    out LegacyCampaignOriginEvidence evidence, out _) ||
                evidence == null || evidence.CampaignId != campaignId ||
                !LegacyConversionRecordBytes.SameBytes(encoded,
                    evidence.GetEncodedBytes()))
            {
                failure = LegacyCampaignOriginTransportFailure.NotCanonical;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string resolved) || !SamePath(resolved, catalogRoot))
            {
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
            string directory = DirectoryPath(resolved);
            string path = PathFor(resolved, campaignId);
            try
            {
                if (files.FileExists(directory) || files.DirectoryExists(path))
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                if (files.FileExists(path))
                {
                    if (!TryReadBounded(files, path,
                            LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                            out byte[] existing) ||
                        !LegacyConversionRecordBytes.SameBytes(existing, encoded))
                    {
                        failure = LegacyCampaignOriginTransportFailure.Conflict;
                        return false;
                    }
                    failure = LegacyCampaignOriginTransportFailure.None;
                    return true;
                }
                if (files.DirectoryExists(directory))
                {
                    if (!CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(
                            directory))
                    {
                        failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                        return false;
                    }
                    string[] names = files.ListFiles(directory);
                    if (names == null || names.Length >= MaximumEntries)
                    {
                        failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                        return false;
                    }
                }
                if (!CheckpointPublicationLease.TryAcquire(resolved,
                        out CheckpointPublicationLease lease, out _))
                {
                    failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                    return false;
                }
                using (lease)
                {
                    if (!files.DirectoryExists(directory))
                    {
                        if (files.FileExists(directory))
                        {
                            failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                            return false;
                        }
                        files.CreateDirectory(directory);
                        if (!CheckpointPublicationDurability.ValidateExistingDirectory(
                                directory))
                        {
                            failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                            return false;
                        }
                    }
                    if (files.DirectoryExists(path))
                    {
                        failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                        return false;
                    }
                    if (files.FileExists(path))
                    {
                        if (TryReadBounded(files, path,
                                LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                                out byte[] raced) &&
                            LegacyConversionRecordBytes.SameBytes(raced, encoded))
                        {
                            failure = LegacyCampaignOriginTransportFailure.None;
                            return true;
                        }
                        failure = LegacyCampaignOriginTransportFailure.Conflict;
                        return false;
                    }
                    string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                    bool moved = false;
                    try
                    {
                        using (Stream stream = files.CreateNew(temporary))
                        {
                            if (stream == null || !stream.CanWrite) return false;
                            stream.Write(encoded, 0, encoded.Length);
                            files.FlushToDisk(stream);
                        }
                        try
                        {
                            files.Move(temporary, path);
                            moved = true;
                        }
                        catch (Exception)
                        {
                            if (files.FileExists(path) && TryReadBounded(files, path,
                                    LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                                    out byte[] winner) &&
                                LegacyConversionRecordBytes.SameBytes(winner, encoded))
                            {
                                failure = LegacyCampaignOriginTransportFailure.None;
                                return true;
                            }
                            failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                            return false;
                        }
                        if (!TryReadBounded(files, path,
                                LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                                out byte[] reopened) ||
                            !LegacyConversionRecordBytes.SameBytes(reopened, encoded))
                        {
                            failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                            return false;
                        }
                        failure = LegacyCampaignOriginTransportFailure.None;
                        return true;
                    }
                    finally
                    {
                        if (!moved)
                        {
                            try { if (files.FileExists(temporary)) files.Delete(temporary); }
                            catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception)
            {
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files, string path,
            int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length > maximumBytes || stream.Length < 1) return false;
                    var buffer = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < buffer.Length)
                    {
                        int read = stream.Read(buffer, offset, buffer.Length - offset);
                        if (read <= 0) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() >= 0) return false;
                    bytes = buffer;
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.GetFullPath(right).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Reconstructs and keeps the portable origin record of a conversion that
    /// finished before the record existed. The reconstruction is accepted only
    /// when the claim's exact done record still names the committed r2, that
    /// container's witness carries the r1 manifest, and both publications verify
    /// against the claim. A missing r2 container or its exact r1 parent witness,
    /// or a done/claim disagreement, writes nothing and leaves the converted campaign reopenable
    /// through its ordinary typed route. This is a content-only backfill; it
    /// grants no import, selection or gameplay authority.
    /// </summary>
    internal static class LegacyCampaignOriginBackfill
    {
        internal static bool TryReadRecordedHead(string catalogRoot,
            LegacyConversionClaim claim, ICheckpointPublicationFiles files,
            out CampaignRevisionReference recorded,
            out LegacyConversionStoreFailure failure)
        {
            recorded = null;
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || claim == null ||
                claim.CampaignId == Guid.Empty || claim.StoreId == Guid.Empty ||
                files == null) return false;
            var store = new LegacyConversionStore(catalogRoot, files);
            byte[] key = claim.GetKey();
            if (key == null) return false;
            if (!store.TryScan(claim.Basename, key, out LegacyConversionScan scan,
                    out failure) || scan == null)
                return false;
            if (scan.Claim == null || scan.ClaimUnreadable || scan.Done == null ||
                scan.DoneUnreadable)
            {
                failure = scan.ClaimUnreadable || scan.DoneUnreadable
                    ? LegacyConversionStoreFailure.Corrupt
                    : LegacyConversionStoreFailure.Missing;
                return false;
            }
            if (!LegacyConversionRecordBytes.SameBytes(scan.Claim.GetEncodedBytes(),
                    claim.GetEncodedBytes()) ||
                !LegacyConversionRecordBytes.SameBytes(scan.Done.GetClaimSha256(),
                    LegacySlotEvidence.Sha256(claim.GetEncodedBytes())) ||
                scan.Done.Head == null)
            {
                failure = LegacyConversionStoreFailure.Corrupt;
                return false;
            }
            recorded = scan.Done.Head;
            if (recorded.Revision != 2UL || recorded.CampaignId != claim.CampaignId)
            {
                recorded = null;
                failure = LegacyConversionStoreFailure.Corrupt;
                return false;
            }
            failure = LegacyConversionStoreFailure.None;
            return true;
        }

        internal static bool TryBackfill(string catalogRoot, LegacyConversionClaim claim,
            CampaignRevisionReference expectedRecordedHead,
            ICheckpointPublicationFiles files,
            out LegacyCampaignOriginEvidence evidence,
            out LegacyConversionStoreFailure failure,
            bool requireCurrentHead = false)
        {
            evidence = null;
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || claim == null ||
                claim.CampaignId == Guid.Empty || claim.StoreId == Guid.Empty ||
                files == null) return false;
            var store = new LegacyConversionStore(catalogRoot, files);
            byte[] key = claim.GetKey();
            if (key == null) return false;

            if (store.TryReadOriginEvidence(key, out LegacyCampaignOriginEvidence existing,
                    out failure))
            {
                if (existing == null || !existing.MatchesClaim(claim) ||
                    existing.Second == null ||
                    expectedRecordedHead != null &&
                        !existing.Second.Equals(expectedRecordedHead))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                evidence = existing;
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            if (failure != LegacyConversionStoreFailure.Missing) return false;

            if (!TryReadRecordedHead(catalogRoot, claim, files,
                    out CampaignRevisionReference recorded,
                    out failure) || recorded == null)
            {
                return false;
            }
            if (expectedRecordedHead != null && !recorded.Equals(expectedRecordedHead))
            {
                failure = LegacyConversionStoreFailure.Corrupt;
                return false;
            }

            string storeRoot = store.StoreRoot(claim.StoreId);
            CheckpointStagedCandidate container = null;
            try
            {
                // The recorded r2 may be historical once the campaign has saved
                // further revisions, so open the exact committed container rather
                // than the current-head-only snapshot API. Its exact witness still
                // carries the r1 manifest needed to verify both publications.
                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                        storeRoot, recorded, files, out container) || container == null ||
                    container.Manifest == null || container.Manifest.Lineage == null ||
                    container.Manifest.Lineage.Parent == null ||
                    !CheckpointTransitionWitnessStore.TryOpenExactUnderLease(storeRoot,
                        container.Manifest, recorded, files,
                        out CheckpointTransitionWitness witness) || witness == null ||
                    witness.ParentManifest == null || witness.ParentReference == null ||
                    !witness.ParentReference.Equals(container.Manifest.Lineage.Parent) ||
                    !LegacyConversionGenesis.TryVerifyFirst(witness.ParentManifest, claim,
                        out _) ||
                    !LegacyConversionGenesis.TryVerifySecond(container.Manifest, claim,
                        container.Manifest.Lineage.Parent, out _))
                {
                    failure = LegacyConversionStoreFailure.Missing;
                    return false;
                }
                CampaignRevisionReference firstReference = container.Manifest.Lineage.Parent;
                if (firstReference == null || firstReference.CampaignId != claim.CampaignId ||
                    firstReference.Revision != 1UL ||
                    !LegacyCampaignOriginEvidenceCodec.TryCreate(claim, firstReference,
                        recorded, out evidence, out _) || evidence == null)
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    evidence = null;
                    return false;
                }
                if (requireCurrentHead &&
                    (!CheckpointPublicationStore.TryReadHead(storeRoot, claim.CampaignId,
                         out CampaignRevisionReference currentHead, out _) ||
                     currentHead == null || !currentHead.Equals(recorded)))
                {
                    evidence = null;
                    failure = LegacyConversionStoreFailure.Superseded;
                    return false;
                }
                if (!store.TryWriteOriginEvidence(key, evidence, out failure))
                {
                    evidence = null;
                    return false;
                }
                if (!store.TryReadOriginEvidence(key, out LegacyCampaignOriginEvidence reopened,
                        out failure) || reopened == null ||
                    !reopened.ExactlyEquals(evidence))
                {
                    evidence = null;
                    return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                evidence = null;
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
            finally
            {
                try { container?.Dispose(); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// Source-level handoff of one converted legacy campaign's portable origin
    /// frame to another machine. The host exports the exact canonical bytes only
    /// while its converted head is still revision two, the head the origin frame
    /// names. The receiving machine accepts them only when its installed replica
    /// head is that exact head or a proven descendant, the origin head's committed
    /// manifest carries the claim's exact native data and info hashes and its
    /// legacy host, and any local conversion claim agrees byte for byte.
    /// <para>
    /// The network channel that moves the returned payload is the caller's. This
    /// type never reads or writes a wire frame, a save slot or a character. A
    /// missing committed parent, a pruned container, a foreign campaign, a foreign
    /// host or a non-canonical frame is refused; nothing is written on refusal.
    /// </para>
    /// </summary>
    internal static class LegacyCampaignOriginTransport
    {
        /// <summary>
        /// Exports the host's portable origin frame for a campaign whose selected
        /// head is still the converted revision the frame describes. The local
        /// claim, the frame, the current head and the committed r2 container must
        /// all agree; a campaign that has advanced is refused rather than carrying
        /// stale ancestry evidence.
        /// </summary>
        internal static bool TryExport(string catalogRoot, Guid campaignId,
            ICheckpointPublicationFiles files, out byte[] payload,
            out LegacyCampaignOriginTransportFailure failure)
        {
            payload = null;
            failure = LegacyCampaignOriginTransportFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                files == null) return false;
            try
            {
                var store = new LegacyConversionStore(catalogRoot, files);
                if (!store.TryReadAllClaims(out System.Collections.Generic.List<
                        LegacyConversionClaim> claims,
                        out LegacyConversionStoreFailure claimFailure))
                {
                    failure = claimFailure == LegacyConversionStoreFailure.StorageFailure
                        ? LegacyCampaignOriginTransportFailure.StorageFailure
                        : LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                LegacyConversionClaim claim = null;
                for (int index = 0; index < claims.Count; index++)
                {
                    if (claims[index].CampaignId != campaignId) continue;
                    if (claim != null)
                    {
                        failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                        return false;
                    }
                    claim = claims[index];
                }
                if (claim == null)
                {
                    failure = LegacyCampaignOriginTransportFailure.NoOrigin;
                    return false;
                }
                // The export is valid only while the selected head is still the
                // exact r2 in the claim's done record. Check this before any
                // missing-origin backfill can create a durable record.
                if (!LegacyCampaignOriginBackfill.TryReadRecordedHead(catalogRoot,
                        claim, files, out CampaignRevisionReference recordedHead,
                        out LegacyConversionStoreFailure recordedFailure))
                {
                    failure = recordedFailure == LegacyConversionStoreFailure.StorageFailure
                        ? LegacyCampaignOriginTransportFailure.StorageFailure
                        : recordedFailure == LegacyConversionStoreFailure.Missing
                            ? LegacyCampaignOriginTransportFailure.NoOrigin
                            : LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                string storeRoot = store.StoreRoot(claim.StoreId);
                if (!CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                        out CampaignRevisionReference head, out _) || head == null ||
                    !head.Equals(recordedHead))
                {
                    failure = LegacyCampaignOriginTransportFailure.HeadAdvanced;
                    return false;
                }
                if (!store.TryReadOriginEvidence(claim.GetKey(),
                        out LegacyCampaignOriginEvidence evidence,
                        out LegacyConversionStoreFailure readFailure))
                {
                    if (readFailure == LegacyConversionStoreFailure.Missing &&
                        LegacyCampaignOriginBackfill.TryBackfill(catalogRoot, claim,
                            recordedHead, files, out evidence, out _,
                            requireCurrentHead: true) && evidence != null)
                    {
                        // An older conversion is backfilled here so the same
                        // export path serves it without a separate caller.
                    }
                    else
                    {
                        failure = readFailure == LegacyConversionStoreFailure.Missing
                            ? LegacyCampaignOriginTransportFailure.NoOrigin
                            : LegacyCampaignOriginTransportFailure.OriginUnavailable;
                        return false;
                    }
                }
                if (evidence == null || !evidence.MatchesClaim(claim) ||
                    evidence.First == null || evidence.Second == null)
                {
                    failure = LegacyCampaignOriginTransportFailure.CorruptStore;
                    return false;
                }
                if (!CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                        out head, out _) ||
                    head == null || !head.Equals(evidence.Second))
                {
                    failure = LegacyCampaignOriginTransportFailure.HeadAdvanced;
                    return false;
                }
                if (!VerifyConvertedHead(storeRoot, evidence, files))
                {
                    failure = LegacyCampaignOriginTransportFailure.OriginUnavailable;
                    return false;
                }
                byte[] encoded = evidence.GetEncodedBytes();
                if (!LegacyCampaignOriginEvidenceCodec.TryDecode(encoded,
                        out LegacyCampaignOriginEvidence reopened, out _) ||
                    reopened == null || !reopened.ExactlyEquals(evidence) ||
                    !LegacyConversionRecordBytes.SameBytes(encoded,
                        reopened.GetEncodedBytes()))
                {
                    failure = LegacyCampaignOriginTransportFailure.OriginMalformed;
                    return false;
                }
                if (!LegacyOriginTransferFile.TryWrite(catalogRoot, campaignId, encoded,
                        files, out _))
                {
                    payload = null;
                    failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                    return false;
                }
                payload = encoded;
                failure = LegacyCampaignOriginTransportFailure.None;
                return true;
            }
            catch (Exception)
            {
                payload = null;
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Admits one exported origin payload into a receiving machine's own
        /// portable store. The receiver's selected head must equal the origin
        /// frame's r2 or descend from it through committed containers; a pruned or
        /// missing parent refuses. A local conversion claim for the campaign, when
        /// one exists, must already hold the exact same frame. The caller supplies
        /// the authenticated host/receiver boundary; this method changes no head,
        /// slot, character or original file.
        /// </summary>
        internal static bool TryAccept(string catalogRoot, Guid campaignId, Guid storeId,
            CampaignRevisionReference selectedHead, byte[] payload,
            ICheckpointPublicationFiles files,
            out LegacyCampaignOriginTransportReceipt receipt,
            out LegacyCampaignOriginTransportFailure failure)
        {
            receipt = null;
            failure = LegacyCampaignOriginTransportFailure.InvalidRequest;
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                storeId == Guid.Empty || selectedHead == null || payload == null ||
                files == null || selectedHead.CampaignId != campaignId) return false;
            if (!LegacyCampaignOriginEvidenceCodec.TryDecode(payload,
                    out LegacyCampaignOriginEvidence evidence, out _) ||
                evidence == null || evidence.First == null || evidence.Second == null ||
                !LegacyConversionRecordBytes.SameBytes(payload,
                    evidence.GetEncodedBytes()))
            {
                failure = LegacyCampaignOriginTransportFailure.NotCanonical;
                return false;
            }
            if (evidence.CampaignId != campaignId)
            {
                failure = LegacyCampaignOriginTransportFailure.ForeignCampaign;
                return false;
            }
            if (evidence.HostSteamId == 0UL || evidence.Roster == null ||
                !evidence.Roster.Contains(evidence.HostSteamId))
            {
                failure = LegacyCampaignOriginTransportFailure.InvalidRoster;
                return false;
            }
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot,
                    out string managedRoot) || !SamePath(managedRoot, catalogRoot))
            {
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
            string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot,
                storeId);
            try
            {
                if (!files.DirectoryExists(storeRoot) ||
                    !CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                        out CampaignRevisionReference head, out _) ||
                    head == null || !head.Equals(selectedHead))
                {
                    failure = LegacyCampaignOriginTransportFailure.MissingHead;
                    return false;
                }
                if (!VerifyConvertedHead(storeRoot, evidence, files))
                {
                    failure = LegacyCampaignOriginTransportFailure.AncestryUnproven;
                    return false;
                }
                if (!selectedHead.Equals(evidence.Second) &&
                    !CampaignNewcomerEnrollmentPublication.TryProveSelectedHeadDescendsFrom(
                        storeRoot, selectedHead, evidence.Second, files))
                {
                    failure = LegacyCampaignOriginTransportFailure.AncestryUnproven;
                    return false;
                }

                var local = new LegacyConversionStore(catalogRoot, files);
                if (!local.TryReadAllClaims(out System.Collections.Generic.List<
                        LegacyConversionClaim> localClaims,
                        out LegacyConversionStoreFailure localFailure))
                {
                    failure = LegacyCampaignOriginTransportFailure.LocalClaimConflict;
                    return false;
                }
                LegacyConversionClaim localClaim = null;
                for (int index = 0; index < localClaims.Count; index++)
                {
                    if (localClaims[index].CampaignId != campaignId) continue;
                    if (localClaim != null)
                    {
                        failure = LegacyCampaignOriginTransportFailure.LocalClaimConflict;
                        return false;
                    }
                    localClaim = localClaims[index];
                }
                if (localClaim != null)
                {
                    if (!local.TryReadOriginEvidence(localClaim.GetKey(),
                            out LegacyCampaignOriginEvidence localEvidence,
                            out LegacyConversionStoreFailure localReadFailure) ||
                        localEvidence == null || !localEvidence.ExactlyEquals(evidence))
                    {
                        failure = LegacyCampaignOriginTransportFailure.LocalClaimConflict;
                        return false;
                    }
                }

                if (!LegacyCampaignOriginPortableStore.TryWrite(catalogRoot, campaignId,
                        payload, files, out failure)) return false;
                receipt = new LegacyCampaignOriginTransportReceipt(campaignId, storeId,
                    selectedHead, evidence.Second, LegacySlotEvidence.Sha256(payload));
                failure = LegacyCampaignOriginTransportFailure.None;
                return true;
            }
            catch (Exception)
            {
                receipt = null;
                failure = LegacyCampaignOriginTransportFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// The committed origin head (r2) must exist in the exact store, name the
        /// frame's r1 as its parent, carry the claim's exact native data and info
        /// hashes and contain the legacy host's keeper. Content checks only; the
        /// caller owns authentication and player authority.
        /// </summary>
        private static bool VerifyConvertedHead(string storeRoot,
            LegacyCampaignOriginEvidence evidence, ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(storeRoot) || evidence == null ||
                evidence.First == null || evidence.Second == null || files == null)
                return false;
            CheckpointCommittedSnapshot snapshot = null;
            try
            {
                if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot,
                        evidence.Second, files, out snapshot, out _) || snapshot == null ||
                    snapshot.Manifest == null || snapshot.Manifest.Lineage == null ||
                    snapshot.Manifest.Lineage.Parent == null ||
                    !snapshot.Manifest.Lineage.Parent.Equals(evidence.First) ||
                    !snapshot.Manifest.TryGetCharacter(evidence.HostSteamId, out _) ||
                    snapshot.Manifest.NativeData == null ||
                    snapshot.Manifest.NativeInfo == null ||
                    !LegacyConversionRecordBytes.SameBytes(
                        snapshot.Manifest.NativeData.GetHash(), evidence.GetDatSha256()) ||
                    !LegacyConversionRecordBytes.SameBytes(
                        snapshot.Manifest.NativeInfo.GetHash(), evidence.GetInfoSha256()))
                    return false;
                return true;
            }
            catch (Exception) { return false; }
            finally
            {
                try { snapshot?.Dispose(); } catch (Exception) { }
            }
        }

        private static bool SamePath(string left, string right)
        {
            try
            {
                return !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right) &&
                    string.Equals(Path.GetFullPath(left).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.GetFullPath(right).TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                        Path.DirectorySeparatorChar == '\\'
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }
    }
}
