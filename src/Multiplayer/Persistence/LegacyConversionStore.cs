using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyConversionStoreFailure : byte
    {
        None = 0,
        InvalidRequest,
        CatalogUnavailable,
        TooManyEntries,
        StorageFailure,
        AlreadyExists,
        Missing,
        Corrupt,
        SourceChanged,
        Superseded
    }

    /// <summary>
    /// What the claim directory says about one slot, read once: the claim filed
    /// under the exact key of the bytes being judged, its outcome record, and
    /// every other claim ever filed for the same basename (a slot whose files
    /// have changed since a claim was made).
    /// </summary>
    internal sealed class LegacyConversionScan
    {
        internal LegacyConversionClaim Claim;
        internal bool ClaimUnreadable;
        internal LegacyConversionDone Done;
        internal bool DoneUnreadable;
        internal readonly List<LegacyConversionClaim> OtherClaimsForBasename =
            new List<LegacyConversionClaim>();
        internal readonly List<LegacyConversionDone> OtherDones =
            new List<LegacyConversionDone>();
        internal int Entries;
    }

    /// <summary>
    /// The durable files of legacy conversions, all under one directory of the
    /// checkpoint catalog (<c>gkcoop_checkpoints/legacy-conversion</c>), keyed by
    /// the claim key in lower-case hexadecimal:
    /// <list type="bullet">
    /// <item><c>&lt;key&gt;.claim</c>: the claim (written once, never rewritten);</item>
    /// <item><c>&lt;key&gt;.done</c>: the outcome record, a separate append;</item>
    /// <item><c>&lt;key&gt;/source.dat</c>, <c>source.info</c>: verified private copies of
    /// the legacy files, made through <see cref="LegacyMigrationTransaction"/>;</item>
    /// <item><c>&lt;key&gt;/capture.bin</c>: the durable live capture;</item>
    /// <item><c>&lt;key&gt;.quarantine</c>: why the game's own load refused this exact save (written
    /// once, only for the refusals that need the game to derive);</item>
    /// <item>and, in the sibling directory <c>legacy-conversion-reports</c>, one plain-words
    /// <c>&lt;slot&gt;.txt</c> report per quarantined slot, which is advice for the player and never
    /// evidence for any decision.</item>
    /// </list>
    /// Every write is create-new, flushed, renamed without replacement and read
    /// back. The legacy save folder is never written: the only path in it that
    /// this class names is a source it reads.
    /// </summary>
    internal sealed class LegacyConversionStore
    {
        internal const string DirectoryName = "legacy-conversion";
        internal const string DoneExtension = ".done";
        internal const string QuarantineExtension = ".quarantine";
        internal const string ReportDirectoryName = "legacy-conversion-reports";
        internal const string ReportSuffix = ".txt";
        internal const string SourceDatName = "source.dat";
        internal const string SourceInfoName = "source.info";
        internal const string CaptureName = "capture.bin";
        internal const string OriginExtension = ".origin";
        internal const string SourcePositionsName = "source.positions";
        internal const string SourceIdentityName = "source.identity";
        internal const int MaximumEntries = 1024;
        private const string StageInfix = ".stage-";

        private readonly string catalogRoot;
        private readonly ICheckpointPublicationFiles files;

        internal LegacyConversionStore(string catalog, ICheckpointPublicationFiles publicationFiles)
        {
            if (string.IsNullOrEmpty(catalog)) throw new ArgumentException("A catalog root is required.", nameof(catalog));
            if (publicationFiles == null) throw new ArgumentNullException(nameof(publicationFiles));
            catalogRoot = catalog;
            files = publicationFiles;
        }

        internal string CatalogRoot => catalogRoot;
        internal string DirectoryPath => Path.Combine(catalogRoot, DirectoryName);
        internal string ClaimPath(byte[] key) => Path.Combine(DirectoryPath, LegacyConversionClaimKey.FileName(key));
        internal string DonePath(byte[] key) => Path.Combine(DirectoryPath, LegacyConversionClaimKey.ToHex(key) + DoneExtension);
        internal string OriginPath(byte[] key) => Path.Combine(DirectoryPath, LegacyConversionClaimKey.ToHex(key) + OriginExtension);
        internal string QuarantinePath(byte[] key) => Path.Combine(DirectoryPath, LegacyConversionClaimKey.ToHex(key) + QuarantineExtension);
        internal string ReportDirectoryPath => Path.Combine(catalogRoot, ReportDirectoryName);
        internal string ReportPath(string basename) => Path.Combine(ReportDirectoryPath, basename + ReportSuffix);
        internal string WorkDirectory(byte[] key) => Path.Combine(DirectoryPath, LegacyConversionClaimKey.ToHex(key));
        internal string WorkPath(byte[] key, string name) => Path.Combine(WorkDirectory(key), name);
        internal string StoreRoot(Guid storeId) => CheckpointReplicaInstallStore.StoreRootPath(catalogRoot, storeId);

        // ---- reading --------------------------------------------------------

        /// <summary>
        /// Reads every claim and outcome record in the directory (bounded) and
        /// answers for one slot. A missing directory is an empty answer.
        /// </summary>
        internal bool TryScan(string basename, byte[] key, out LegacyConversionScan scan,
            out LegacyConversionStoreFailure failure)
        {
            scan = new LegacyConversionScan();
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (!LegacySlotNames.IsClaimSafe(basename) || key == null || key.Length != LegacyConversionClaimKey.DigestBytes)
                return false;
            string claimName = LegacyConversionClaimKey.FileName(key);
            string doneName = Path.GetFileName(DonePath(key));
            try
            {
                if (files.FileExists(DirectoryPath) || !files.DirectoryExists(DirectoryPath))
                {
                    failure = files.FileExists(DirectoryPath)
                        ? LegacyConversionStoreFailure.Corrupt : LegacyConversionStoreFailure.None;
                    return failure == LegacyConversionStoreFailure.None;
                }
                string[] names = files.ListFiles(DirectoryPath);
                if (names == null || names.Length > MaximumEntries)
                {
                    failure = LegacyConversionStoreFailure.TooManyEntries;
                    scan = null;
                    return false;
                }
                scan.Entries = names.Length;
                Array.Sort(names, StringComparer.Ordinal);
                foreach (string name in names)
                {
                    if (name.EndsWith(LegacyConversionClaimKey.FileExtension, StringComparison.Ordinal))
                    {
                        bool thisKey = string.Equals(name, claimName, StringComparison.Ordinal);
                        LegacyConversionClaim claim = null;
                        bool decoded = TryReadBounded(Path.Combine(DirectoryPath, name),
                                LegacyConversionClaimCodec.MaximumEncodedBytes, out byte[] bytes) &&
                            LegacyConversionClaimCodec.TryDecode(bytes, out claim, out _) &&
                            string.Equals(claim.FileName, name, StringComparison.Ordinal);
                        if (thisKey)
                        {
                            if (decoded) scan.Claim = claim;
                            else scan.ClaimUnreadable = true;
                        }
                        else if (decoded && string.Equals(claim.Basename, basename, StringComparison.Ordinal))
                            scan.OtherClaimsForBasename.Add(claim);
                    }
                    else if (name.EndsWith(DoneExtension, StringComparison.Ordinal))
                    {
                        bool thisKey = string.Equals(name, doneName, StringComparison.Ordinal);
                        if (thisKey)
                        {
                            if (TryReadDone(Path.Combine(DirectoryPath, name), out LegacyConversionDone done))
                                scan.Done = done;
                            else scan.DoneUnreadable = true;
                        }
                        else if (TryReadDone(Path.Combine(DirectoryPath, name), out LegacyConversionDone other))
                            scan.OtherDones.Add(other);
                    }
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                scan = null;
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Reads the bounded canonical claim catalog without changing it. A malformed claim makes
        /// the catalog unavailable to safety decisions; callers must not silently treat a damaged
        /// legacy roster as an empty one.
        /// </summary>
        internal bool TryReadAllClaims(out List<LegacyConversionClaim> claims,
            out LegacyConversionStoreFailure failure)
        {
            claims = new List<LegacyConversionClaim>();
            failure = LegacyConversionStoreFailure.InvalidRequest;
            try
            {
                if (files.FileExists(DirectoryPath))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                if (!files.DirectoryExists(DirectoryPath))
                {
                    failure = LegacyConversionStoreFailure.None;
                    return true;
                }
                string[] names = files.ListFiles(DirectoryPath);
                if (names == null || names.Length > MaximumEntries)
                {
                    failure = LegacyConversionStoreFailure.TooManyEntries;
                    return false;
                }
                Array.Sort(names, StringComparer.Ordinal);
                foreach (string name in names)
                {
                    if (name == null || !name.EndsWith(LegacyConversionClaimKey.FileExtension,
                            StringComparison.Ordinal)) continue;
                    if (!LegacySlotNames.IsClaimSafe(name.Substring(0,
                            name.Length - LegacyConversionClaimKey.FileExtension.Length)) ||
                        !TryReadBounded(Path.Combine(DirectoryPath, name),
                            LegacyConversionClaimCodec.MaximumEncodedBytes, out byte[] bytes) ||
                        !LegacyConversionClaimCodec.TryDecode(bytes,
                            out LegacyConversionClaim claim, out _) ||
                        claim == null || !string.Equals(claim.FileName, name,
                            StringComparison.Ordinal))
                    {
                        claims.Clear();
                        failure = LegacyConversionStoreFailure.Corrupt;
                        return false;
                    }
                    claims.Add(claim);
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                claims.Clear();
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        private bool TryReadDone(string path, out LegacyConversionDone done)
        {
            done = null;
            return TryReadBounded(path, LegacyConversionDoneCodec.EncodedBytes, out byte[] bytes) &&
                LegacyConversionDoneCodec.TryDecode(bytes, out done, out _);
        }

        internal bool TryReadCapture(byte[] key, byte[] claimSha256,
            out LegacyConversionCapture capture, out LegacyConversionStoreFailure failure)
        {
            capture = null;
            string path = WorkPath(key, CaptureName);
            try
            {
                if (!files.FileExists(path))
                {
                    failure = files.DirectoryExists(path)
                        ? LegacyConversionStoreFailure.Corrupt : LegacyConversionStoreFailure.Missing;
                    return false;
                }
                if (!TryReadBounded(path, LegacyConversionCaptureCodec.MaximumEncodedBytes, out byte[] bytes) ||
                    !LegacyConversionCaptureCodec.TryDecode(bytes, out capture, out _) ||
                    !LegacyConversionRecordBytes.SameBytes(capture.GetClaimSha256(), claimSha256))
                {
                    capture = null;
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                capture = null;
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Reads one of the conversion's private evidence copies (already verified when it was made).
        /// False when it is absent, a directory or too large.
        /// </summary>
        internal bool TryReadPrivate(byte[] key, string name, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                string path = WorkPath(key, name);
                return files.FileExists(path) && TryReadBounded(path, maximumBytes, out bytes);
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        /// <summary>Reads one verified private copy and proves it still has the claimed digest.</summary>
        internal bool TryReadCopy(byte[] key, string name, int maximumBytes, byte[] expectedSha256,
            out byte[] bytes, out LegacyConversionStoreFailure failure)
        {
            bytes = null;
            string path = WorkPath(key, name);
            try
            {
                if (!files.FileExists(path))
                {
                    failure = files.DirectoryExists(path)
                        ? LegacyConversionStoreFailure.Corrupt : LegacyConversionStoreFailure.Missing;
                    return false;
                }
                if (!TryReadBounded(path, maximumBytes, out byte[] read) ||
                    !LegacyConversionRecordBytes.SameBytes(LegacySlotEvidence.Sha256(read), expectedSha256))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                bytes = read;
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        // ---- writing --------------------------------------------------------

        /// <summary>Files the claim. An existing claim file is never replaced.</summary>
        internal bool TryWriteClaim(LegacyConversionClaim claim, out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (claim == null) return false;
            byte[] key = claim.GetKey();
            if (key == null) return false;
            return TryWriteInDirectory(ClaimPath(key), claim.GetEncodedBytes(), out failure);
        }

        /// <summary>Reads the refusal recorded for one exact save, if any (Missing when none).</summary>
        internal bool TryReadQuarantine(byte[] key, out LegacyConversionQuarantine quarantine,
            out LegacyConversionStoreFailure failure)
        {
            quarantine = null;
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || key.Length != LegacyConversionClaimKey.DigestBytes) return false;
            string path = QuarantinePath(key);
            try
            {
                if (!files.FileExists(path))
                {
                    failure = files.DirectoryExists(path)
                        ? LegacyConversionStoreFailure.Corrupt : LegacyConversionStoreFailure.Missing;
                    return false;
                }
                if (!TryReadBounded(path, LegacyConversionQuarantineCodec.EncodedBytes, out byte[] bytes) ||
                    !LegacyConversionQuarantineCodec.TryDecode(bytes, out quarantine, out _) ||
                    !LegacyConversionRecordBytes.SameBytes(quarantine.GetKey(), key))
                {
                    quarantine = null;
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                quarantine = null;
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>Records why the game refused one exact save. An existing record is never replaced.</summary>
        internal bool TryWriteQuarantine(byte[] key, LegacyConversionQuarantine quarantine,
            out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || quarantine == null ||
                !LegacyConversionRecordBytes.SameBytes(quarantine.GetKey(), key)) return false;
            return TryWriteInDirectory(QuarantinePath(key), quarantine.GetEncodedBytes(), out failure);
        }

        /// <summary>
        /// Writes (or refreshes, when the words changed) the plain-words report of one quarantined
        /// slot. Best effort: a report is advice for the player, never an input of any decision, so
        /// a failure to write one changes nothing else.
        /// </summary>
        internal bool TryWriteReport(string basename, string text, out string path)
        {
            path = null;
            if (!LegacySlotNames.IsClaimSafe(basename) || string.IsNullOrEmpty(text)) return false;
            string temporary = null;
            try
            {
                if (!TryEnsureCatalog(out string resolved)) return false;
                if (files.DirectoryExists(ReportDirectoryPath))
                {
                    if (!EnsureDirectory(ReportDirectoryPath)) return false;
                }
                else
                {
                    // Like the claim directory, created under the catalog's lease.
                    if (!CheckpointPublicationLease.TryAcquire(resolved, out CheckpointPublicationLease lease, out _))
                        return false;
                    using (lease)
                        if (!EnsureDirectory(ReportDirectoryPath)) return false;
                }
                path = ReportPath(basename);
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                if (files.FileExists(path) && TryReadBounded(path, bytes.Length, out byte[] existing) &&
                    LegacyConversionRecordBytes.SameBytes(existing, bytes))
                    return true;
                temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                if (files.FileExists(path)) files.Replace(temporary, path);
                else files.Move(temporary, path);
                temporary = null;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (temporary != null) TryDelete(temporary);
            }
        }

        /// <summary>Records the finished conversion. An existing record is never replaced.</summary>
        internal bool TryWriteDone(byte[] key, LegacyConversionDone done,
            out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || done == null) return false;
            return TryWriteInDirectory(DonePath(key), done.GetEncodedBytes(), out failure);
        }

        /// <summary>Keeps the live capture. An existing capture is never replaced.</summary>
        internal bool TryWriteCapture(byte[] key, LegacyConversionCapture capture,
            out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || capture == null) return false;
            if (!TryEnsureWorkDirectory(key, out failure)) return false;
            return WriteNew(WorkPath(key, CaptureName), capture.GetEncodedBytes(), out failure);
        }

        /// <summary>
        /// Reads the portable origin evidence kept for one claim key. The file is
        /// canonical and bounded; a malformed, extended or non-canonical frame is
        /// corrupt evidence, never a partial answer.
        /// </summary>
        internal bool TryReadOriginEvidence(byte[] key,
            out LegacyCampaignOriginEvidence evidence,
            out LegacyConversionStoreFailure failure)
        {
            evidence = null;
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null) return false;
            string path = OriginPath(key);
            try
            {
                if (!files.FileExists(path))
                {
                    failure = files.DirectoryExists(path)
                        ? LegacyConversionStoreFailure.Corrupt
                        : LegacyConversionStoreFailure.Missing;
                    return false;
                }
                if (!TryReadBounded(path, LegacyCampaignOriginEvidenceCodec.MaximumEncodedBytes,
                        out byte[] bytes) ||
                    !LegacyCampaignOriginEvidenceCodec.TryDecode(bytes, out evidence, out _) ||
                    evidence == null)
                {
                    evidence = null;
                    failure = LegacyConversionStoreFailure.Corrupt;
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
        }

        /// <summary>
        /// Keeps the portable origin evidence for one claim. The exact same record
        /// may be written again; a different record at the same path is refused.
        /// </summary>
        internal bool TryWriteOriginEvidence(byte[] key,
            LegacyCampaignOriginEvidence evidence, out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || evidence == null) return false;
            try
            {
                if (!TryEnsureClaimDirectory(out failure)) return false;
                string path = OriginPath(key);
                if (files.DirectoryExists(path))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                if (files.FileExists(path))
                {
                    if (!TryReadOriginEvidence(key, out LegacyCampaignOriginEvidence existing,
                            out _) || existing == null || !existing.ExactlyEquals(evidence))
                    {
                        failure = LegacyConversionStoreFailure.Corrupt;
                        return false;
                    }
                    failure = LegacyConversionStoreFailure.None;
                    return true;
                }
                if (!TryWriteInDirectory(path, evidence.GetEncodedBytes(), out failure))
                {
                    if (failure == LegacyConversionStoreFailure.AlreadyExists)
                    {
                        if (TryReadOriginEvidence(key, out LegacyCampaignOriginEvidence raced, out _) &&
                            raced != null && raced.ExactlyEquals(evidence))
                        {
                            failure = LegacyConversionStoreFailure.None;
                            return true;
                        }
                        failure = LegacyConversionStoreFailure.Corrupt;
                    }
                    return false;
                }
                if (!TryReadOriginEvidence(key, out LegacyCampaignOriginEvidence reopened,
                        out _) || reopened == null || !reopened.ExactlyEquals(evidence))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Reads the portable origin evidence of one converted campaign from its
        /// claim catalog. It is a host-side export helper: a receiver with no local
        /// claim catalog gets <see cref="LegacyConversionStoreFailure.Missing"/>.
        /// </summary>
        internal bool TryReadOriginEvidenceForCampaign(Guid campaignId,
            out LegacyCampaignOriginEvidence evidence,
            out LegacyConversionStoreFailure failure)
        {
            evidence = null;
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (campaignId == Guid.Empty) return false;
            if (!TryReadAllClaims(out List<LegacyConversionClaim> claims, out failure))
                return false;
            LegacyConversionClaim match = null;
            for (int index = 0; index < claims.Count; index++)
            {
                if (claims[index].CampaignId != campaignId) continue;
                if (match != null)
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                match = claims[index];
            }
            if (match == null)
            {
                failure = LegacyConversionStoreFailure.Missing;
                return false;
            }
            if (!TryReadOriginEvidence(match.GetKey(), out evidence, out failure))
                return false;
            if (evidence == null || evidence.CampaignId != campaignId ||
                !evidence.MatchesClaim(match))
            {
                evidence = null;
                failure = LegacyConversionStoreFailure.Corrupt;
                return false;
            }
            failure = LegacyConversionStoreFailure.None;
            return true;
        }

        /// <summary>
        /// Copies one legacy file into the conversion's work directory through the
        /// staged, verified, source-unchanged transaction, pinned to the claimed
        /// digest. An existing copy is accepted only when it has that exact digest.
        /// The source is only read.
        /// </summary>
        internal bool TryCopyVerified(byte[] key, string sourcePath, string name, int maximumBytes,
            byte[] expectedSha256, Func<bool> isCurrent, out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (key == null || string.IsNullOrEmpty(sourcePath) || expectedSha256 == null ||
                maximumBytes <= 0)
                return false;
            if (!TryEnsureWorkDirectory(key, out failure)) return false;
            string destination = WorkPath(key, name);
            try
            {
                if (files.DirectoryExists(destination))
                {
                    failure = LegacyConversionStoreFailure.Corrupt;
                    return false;
                }
                if (files.FileExists(destination))
                {
                    if (TryReadBounded(destination, maximumBytes, out byte[] existing) &&
                        LegacyConversionRecordBytes.SameBytes(LegacySlotEvidence.Sha256(existing), expectedSha256))
                    {
                        failure = LegacyConversionStoreFailure.None;
                        return true;
                    }
                    // A private copy without the claimed digest is this conversion's own work
                    // file, never the source: it is replaced from the pinned original.
                    files.Delete(destination);
                }
                string stage = destination + StageInfix + Guid.NewGuid().ToString("N");
                if (!LegacyMigrationTransaction.TryMigrate(files, sourcePath, stage, destination,
                        expectedSha256, maximumBytes, bytes => bytes, isCurrent,
                        out _, out LegacyMigrationFailure migrationFailure))
                {
                    failure = migrationFailure == LegacyMigrationFailure.SourceChanged ||
                        migrationFailure == LegacyMigrationFailure.SourceMissing
                        ? LegacyConversionStoreFailure.SourceChanged
                        : migrationFailure == LegacyMigrationFailure.OwnershipChanged
                            ? LegacyConversionStoreFailure.Superseded
                            : LegacyConversionStoreFailure.StorageFailure;
                    return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Creates the conversion's campaign store directory under the catalog,
        /// under the catalog lease and within the catalog's store budget for the
        /// campaign. It creates nothing inside the store: the publication store
        /// does that.
        /// </summary>
        internal bool TryCreateStore(Guid storeId, Guid campaignId, out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.InvalidRequest;
            if (storeId == Guid.Empty || campaignId == Guid.Empty) return false;
            failure = LegacyConversionStoreFailure.CatalogUnavailable;
            try
            {
                if (!TryEnsureCatalog(out string resolved) ||
                    !CheckpointPublicationLease.TryAcquire(resolved, out CheckpointPublicationLease lease, out _))
                    return false;
                using (lease)
                {
                    string stores = Path.Combine(resolved, CheckpointReplicaInstallStore.ManagedDirectoryName);
                    string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(resolved, storeId);
                    failure = LegacyConversionStoreFailure.StorageFailure;
                    if (!EnsureDirectory(stores) ||
                        !CheckpointReplicaInstallStore.TryCheckStoreBudgetForLegacyConversion(
                            resolved, storeId, campaignId, files) ||
                        !EnsureDirectory(storeRoot))
                        return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Deletes the conversion's private work files (the verified copies, any
        /// leftover stage and the capture) after the conversion finished. The
        /// claim and the outcome record stay. Best effort; never throws.
        /// </summary>
        internal void TryCleanupWork(byte[] key)
        {
            try
            {
                string directory = WorkDirectory(key);
                if (!files.DirectoryExists(directory)) return;
                string[] names = files.ListFiles(directory);
                if (names == null || names.Length > 64) return;
                foreach (string name in names)
                {
                    bool ours = name == SourceDatName || name == SourceInfoName || name == CaptureName ||
                        name == SourcePositionsName || name == SourceIdentityName ||
                        name.StartsWith(SourcePositionsName + StageInfix, StringComparison.Ordinal) ||
                        name.StartsWith(SourceIdentityName + StageInfix, StringComparison.Ordinal) ||
                        name.StartsWith(SourceDatName + StageInfix, StringComparison.Ordinal) ||
                        name.StartsWith(SourceInfoName + StageInfix, StringComparison.Ordinal) ||
                        name.StartsWith(CaptureName + ".tmp-", StringComparison.Ordinal) ||
                        name.StartsWith(SourceDatName + ".tmp-", StringComparison.Ordinal);
                    if (!ours) continue;
                    try { files.Delete(Path.Combine(directory, name)); }
                    catch (Exception)
                    {
                        // A file that cannot be removed now is removed by a later pass.
                    }
                }
            }
            catch (Exception)
            {
                // Cleanup is never part of the conversion's outcome.
            }
        }

        // ---- primitives -----------------------------------------------------

        private bool TryWriteInDirectory(string path, byte[] bytes, out LegacyConversionStoreFailure failure)
        {
            if (!TryEnsureClaimDirectory(out failure)) return false;
            return WriteNew(path, bytes, out failure);
        }

        /// <summary>
        /// Resolves the checkpoint catalog, creating it when it is the one missing
        /// directory: the catalog is the only thing created beside the existing
        /// native save folder.
        /// </summary>
        private bool TryEnsureCatalog(out string resolved)
        {
            resolved = null;
            try
            {
                if (!files.DirectoryExists(catalogRoot))
                {
                    string full = Path.GetFullPath(catalogRoot);
                    string parent = Path.GetDirectoryName(full);
                    if (files.FileExists(catalogRoot) || string.IsNullOrEmpty(parent) ||
                        !files.DirectoryExists(parent) ||
                        !string.Equals(Path.GetFileName(full),
                            CheckpointNativeMaterializationCatalogRoot.DirectoryName, StringComparison.Ordinal))
                        return false;
                    files.CreateDirectory(catalogRoot);
                }
                return CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(catalogRoot, out resolved) &&
                    SamePath(resolved, catalogRoot);
            }
            catch (Exception)
            {
                resolved = null;
                return false;
            }
        }

        private static bool SamePath(string left, string right) =>
            string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private bool TryEnsureClaimDirectory(out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.CatalogUnavailable;
            try
            {
                if (!TryEnsureCatalog(out string resolved)) return false;
                if (files.DirectoryExists(DirectoryPath))
                {
                    failure = LegacyConversionStoreFailure.None;
                    return true;
                }
                if (!CheckpointPublicationLease.TryAcquire(resolved, out CheckpointPublicationLease lease, out _))
                    return false;
                using (lease)
                {
                    failure = LegacyConversionStoreFailure.StorageFailure;
                    if (!EnsureDirectory(DirectoryPath)) return false;
                }
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = LegacyConversionStoreFailure.StorageFailure;
                return false;
            }
        }

        private bool TryEnsureWorkDirectory(byte[] key, out LegacyConversionStoreFailure failure)
        {
            if (!TryEnsureClaimDirectory(out failure)) return false;
            failure = LegacyConversionStoreFailure.StorageFailure;
            try
            {
                string directory = WorkDirectory(key);
                if (files.FileExists(directory)) return false;
                if (!files.DirectoryExists(directory)) files.CreateDirectory(directory);
                if (!files.DirectoryExists(directory)) return false;
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool EnsureDirectory(string path)
        {
            try
            {
                if (!files.DirectoryExists(path))
                {
                    if (files.FileExists(path)) return false;
                    files.CreateDirectory(path);
                }
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool WriteNew(string path, byte[] bytes, out LegacyConversionStoreFailure failure)
        {
            failure = LegacyConversionStoreFailure.StorageFailure;
            string temporary = null;
            try
            {
                if (files.FileExists(path) || files.DirectoryExists(path))
                {
                    failure = LegacyConversionStoreFailure.AlreadyExists;
                    return false;
                }
                temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                using (Stream stream = files.CreateNew(temporary))
                {
                    if (stream == null || !stream.CanWrite) return false;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                try { files.Move(temporary, path); }
                catch (Exception)
                {
                    // A name that appeared meanwhile is another writer's file, not ours.
                    if (files.FileExists(path))
                    {
                        failure = LegacyConversionStoreFailure.AlreadyExists;
                        TryDelete(temporary);
                        return false;
                    }
                    return false;
                }
                if (!TryReadBounded(path, bytes.Length, out byte[] reopened) ||
                    !LegacyConversionRecordBytes.SameBytes(bytes, reopened))
                    return false;
                failure = LegacyConversionStoreFailure.None;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void TryDelete(string path)
        {
            try { if (files.FileExists(path)) files.Delete(path); }
            catch (Exception)
            {
                // Only a leftover temporary; never an input of any decision.
            }
        }

        private bool TryReadBounded(string path, int maximumBytes, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (files.DirectoryExists(path) || !files.FileExists(path)) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length > maximumBytes || stream.Length < 1)
                        return false;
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
    }

    internal static partial class CheckpointReplicaInstallStore
    {
        /// <summary>
        /// Catalog-lock-only capacity check for a campaign store that is about to
        /// be created for a legacy conversion: the same budget a new store of any
        /// other origin is held to.
        /// </summary>
        internal static bool TryCheckStoreBudgetForLegacyConversion(string rootPath,
            Guid storeId, Guid campaignId, ICheckpointPublicationFiles files)
        {
            return TryCheckStoreBudget(rootPath, storeId, campaignId, files,
                out CheckpointReplicaInstallFailure failure) &&
                failure == CheckpointReplicaInstallFailure.None;
        }
    }
}
