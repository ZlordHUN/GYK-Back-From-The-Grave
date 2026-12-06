using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal static partial class CheckpointPublicationReservationStore
    {
        internal static bool TryReadCompleteIdentityForExportUnderLease(string rootPath,
            CampaignRevisionReference exactHead, CheckpointManifest exactManifest,
            ICheckpointPublicationFiles files, out Guid[] knownCampaignIds,
            out CheckpointCampaignIdentitySupportFailure failure)
        {
            knownCampaignIds = null;
            failure = CheckpointCampaignIdentitySupportFailure.IncompleteIdentity;
            if (string.IsNullOrEmpty(rootPath) || exactHead == null || files == null ||
                exactManifest != null &&
                    (!CheckpointManifestCodec.TryGetReference(exactManifest,
                        out CampaignRevisionReference manifestReference, out _) ||
                    !manifestReference.Equals(exactHead))) return false;

            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                string pendingDirectory = Path.Combine(directory, "pending");
                if (!TryValidateReservationDirectoryForExport(directory, pendingDirectory, files) ||
                    !FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                    EntryExists(files, ImportRequiredPath(directory)) ||
                    !TryReadCampaignClaim(directory, exactHead.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity targetClaim) ||
                    !targetClaim.IdentityComplete)
                {
                    failure = CheckpointCampaignIdentitySupportFailure.IncompleteIdentity;
                    return false;
                }

                Guid[] targetIds = targetClaim.GetKnownCampaignIds();
                var allClaimedIds = new HashSet<Guid>();
                var allCampaignClaims = new Dictionary<Guid, CheckpointPublicationCampaignIdentity>();
                var operationClaims = new Dictionary<Guid, CheckpointPublicationReservation>();
                var stageOwners = new Dictionary<Guid, Guid>();
                var completeOwners = new HashSet<Guid>();
                var finalOwners = new HashSet<Guid>();
                var protectedFiles = new HashSet<Guid>();
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length > MaximumCampaignPrefixEntriesToInspect)
                {
                    failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                    return false;
                }

                for (int index = 0; index < entries.Length; index++)
                {
                    string path = entries[index];
                    string name = Path.GetFileName(path);
                    if (string.Equals(name, "pending", StringComparison.Ordinal)) continue;
                    if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            pendingDirectory, path)) continue;
                    if (TryParseClaimFileName(name, "campaign-", out Guid campaignId))
                    {
                        if (files.DirectoryExists(path) ||
                            !TryReadCampaignClaim(directory, campaignId, files,
                                out CheckpointPublicationCampaignIdentity claim) ||
                            !claim.IdentityComplete) return false;
                        allCampaignClaims.Add(campaignId, claim);
                        Guid[] ids = claim.GetKnownCampaignIds();
                        for (int idIndex = 0; idIndex < ids.Length; idIndex++)
                            allClaimedIds.Add(ids[idIndex]);
                        continue;
                    }
                    if (TryParseClaimFileName(name, "protected-", out Guid protectedId))
                    {
                        if (files.DirectoryExists(path) ||
                            !FileBytesEqual(files, path, ProtectedIdBytes(protectedId)))
                            return false;
                        protectedFiles.Add(protectedId);
                        continue;
                    }
                    if (TryParseClaimFileName(name, "operation-", out Guid operationId))
                    {
                        if (files.DirectoryExists(path) ||
                            !TryReadInitial(files, path,
                                out CheckpointPublicationReservation operation, out _)) return false;
                        if (operation.OperationId != operationId || !operation.IdentityComplete ||
                            operationClaims.ContainsKey(operationId)) return false;
                        operationClaims.Add(operationId, operation);
                        continue;
                    }
                    if (TryParseClaimFileName(name, "stage-", out Guid stageId))
                    {
                        if (files.DirectoryExists(path) ||
                            !TryReadBounded(files, path, MaximumClaimBytes, out byte[] bytes) ||
                            !TryDecodeInitial(bytes, out CheckpointPublicationReservation stage) ||
                            stage.StageId != stageId || !BytesEqual(bytes, stage.GetEncodedInitial()) ||
                            stageOwners.ContainsKey(stageId)) return false;
                        stageOwners.Add(stageId, stage.OperationId);
                        continue;
                    }
                    if (TryParseClaimFileName(name, "complete-", out Guid completeId))
                    {
                        if (files.DirectoryExists(path) ||
                            !TryReadBounded(files, path, 64, out byte[] bytes) ||
                            bytes.Length != 4 + 1 + 16 + 32 ||
                            !TryReadClaimOperationId(bytes, CompleteMagic, completeId) ||
                            !completeOwners.Add(completeId)) return false;
                        continue;
                    }
                    if (TryParseClaimFileName(name, "final-", out Guid finalId))
                    {
                        if (files.DirectoryExists(path) ||
                            !TryReadBounded(files, path, 4 + 1 + 16 + 32 +
                                CampaignLineageCodec.ReferenceSize, out byte[] bytes) ||
                            !TryReadClaimOperationId(bytes, FinalMagic, finalId) ||
                            !finalOwners.Add(finalId)) return false;
                        continue;
                    }
                    if (string.Equals(name, Path.GetFileName(ReadyPath(directory)),
                            StringComparison.Ordinal))
                    {
                        if (files.DirectoryExists(path) || !FileBytesEqual(files, path, ReadyBytes()))
                            return false;
                        continue;
                    }
                    // Import-required evidence, malformed/temporary claim names,
                    // unknown files and directories all make export ambiguous.
                    return false;
                }

                foreach (KeyValuePair<Guid, CheckpointPublicationCampaignIdentity> pair in
                    allCampaignClaims)
                {
                    Guid[] ids = pair.Value.GetKnownCampaignIds();
                    for (int index = 0; index < ids.Length; index++)
                        if (!protectedFiles.Contains(ids[index]) ||
                            !FileBytesEqual(files, ProtectedIdPath(directory, ids[index]),
                                ProtectedIdBytes(ids[index]))) return false;
                }
                if (allClaimedIds.Count != protectedFiles.Count) return false;
                foreach (Guid id in protectedFiles)
                    if (!allClaimedIds.Contains(id)) return false;

                if (!allCampaignClaims.TryGetValue(exactHead.CampaignId,
                        out CheckpointPublicationCampaignIdentity exactClaim) ||
                    !IdsEqual(targetIds, exactClaim.GetKnownCampaignIds())) return false;

                foreach (KeyValuePair<Guid, CheckpointPublicationReservation> pair in operationClaims)
                {
                    CheckpointPublicationReservation operation = pair.Value;
                    Guid operationId = pair.Key;
                    if (!allCampaignClaims.TryGetValue(operation.CampaignId,
                            out CheckpointPublicationCampaignIdentity operationClaim) ||
                        !operationClaim.IdentityComplete ||
                        !IdsEqual(operation.GetKnownCampaignIds(), operationClaim.GetKnownCampaignIds()) ||
                        !completeOwners.Contains(operationId) ||
                        !stageOwners.TryGetValue(operation.StageId, out Guid stageOwner) ||
                        stageOwner != operationId || !finalOwners.Contains(operationId) ||
                        !TryReadInitial(files, OperationPath(directory, operationId),
                            out CheckpointPublicationReservation stored, out byte[] initial) ||
                        !BytesEqual(initial, operation.GetEncodedInitial()) ||
                        !FileBytesEqual(files, CompletePath(directory, operationId),
                            CompleteBytes(operationId, initial)) ||
                        !FileBytesEqual(files, StagePath(directory, operation.StageId), initial) ||
                        !TryReadFinalReference(files, directory, stored, initial,
                            out CampaignRevisionReference finalReference) ||
                        finalReference.CampaignId != operation.CampaignId) return false;

                    if (operation.CampaignId == exactHead.CampaignId)
                    {
                        if (finalReference.Equals(exactHead)) continue;
                        if (exactManifest == null || finalReference.Revision >= exactHead.Revision ||
                            !CheckpointHistoryStore.TryOpen(rootPath,
                                out CheckpointHistoryStore history, out _) ||
                            !CheckpointHistory.TryCreateMembershipProof(exactManifest,
                                finalReference, history, out _, out _)) return false;
                    }
                    else
                    {
                        CampaignRevisionReference otherHead = CheckpointPublicationStore.ReadHead(
                            CheckpointPublicationStore.HeadPath(rootPath, operation.CampaignId),
                            files, out bool otherHeadPresent);
                        if (!otherHeadPresent || otherHead == null ||
                            finalReference.Revision > otherHead.Revision) return false;
                    }
                }

                if (operationClaims.Count != stageOwners.Count ||
                    operationClaims.Count != completeOwners.Count ||
                    operationClaims.Count != finalOwners.Count ||
                    !TryValidateReservationDirectoryForExport(directory, pendingDirectory, files) ||
                    !FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                    EntryExists(files, ImportRequiredPath(directory)) ||
                    !TryReadCampaignClaim(directory, exactHead.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity reopenedClaim) ||
                    !reopenedClaim.IdentityComplete ||
                    !IdsEqual(targetIds, reopenedClaim.GetKnownCampaignIds())) return false;

                for (int index = 0; index < targetIds.Length; index++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, targetIds[index]),
                        ProtectedIdBytes(targetIds[index]))) return false;
                knownCampaignIds = targetIds;
                failure = CheckpointCampaignIdentitySupportFailure.None;
                return true;
            }
            catch (Exception)
            {
                knownCampaignIds = null;
                failure = CheckpointCampaignIdentitySupportFailure.Ambiguous;
                return false;
            }
        }

        internal static bool TryCanBeginSupportedIdentityImportUnderLease(string rootPath,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(rootPath) || files == null) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (files.FileExists(directory)) return false;
                if (!files.DirectoryExists(directory)) return true;
                FileAttributes attributes = File.GetAttributes(directory);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != FileAttributes.Directory ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(directory)) return false;
                string[] entries = Directory.GetFileSystemEntries(directory);
                if (entries.Length == 0) return true;
                string pending = Path.Combine(directory, "pending");
                if (!files.DirectoryExists(pending) || files.FileExists(pending) ||
                    (File.GetAttributes(pending) & (FileAttributes.Directory |
                        FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory ||
                    !CheckpointPublicationDurability.ValidateExistingDirectory(pending)) return false;
                bool sawPending = false;
                for (int index = 0; index < entries.Length; index++)
                {
                    string entry = entries[index];
                    if (string.Equals(Path.GetFullPath(entry), Path.GetFullPath(pending),
                            StringComparison.Ordinal))
                    {
                        if (sawPending) return false;
                        sawPending = true;
                        continue;
                    }
                    if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            pending, entry)) continue;
                    return false;
                }
                if (!sawPending) return false;
                using (IEnumerator<string> pendingEntries = Directory.EnumerateFileSystemEntries(
                           pending).GetEnumerator()) return !pendingEntries.MoveNext();
            }
            catch (Exception) { return false; }
        }

        internal static bool TryInstallCompleteIdentityFromSupportUnderLease(string rootPath,
            CampaignRevisionReference reference, byte[] exactSupportBytes,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(rootPath) || reference == null || files == null ||
                !CheckpointCampaignIdentitySupportCodec.TryDecode(exactSupportBytes,
                    out CampaignRevisionReference supportReference, out Guid[] ids, out _) ||
                !supportReference.Equals(reference)) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                string pendingDirectory = Path.Combine(directory, "pending");
                if (!EnsureManagedDirectory(files, directory) ||
                    !EnsureManagedDirectory(files, pendingDirectory)) return false;
                if (EntryExists(files, ImportRequiredPath(directory))) return false;

                byte[] claimBytes = EncodeCampaignIdentity(reference.CampaignId, true, ids);
                if (EntryExists(files, CampaignPath(directory, reference.CampaignId)) &&
                    !FileBytesEqual(files, CampaignPath(directory, reference.CampaignId), claimBytes))
                    return false;
                for (int index = 0; index < ids.Length; index++)
                    if (EntryExists(files, ProtectedIdPath(directory, ids[index])) &&
                        !FileBytesEqual(files, ProtectedIdPath(directory, ids[index]),
                            ProtectedIdBytes(ids[index]))) return false;

                if (!TryValidateOnlyExpectedImportArtifacts(directory, pendingDirectory,
                        reference.CampaignId, ids, files)) return false;
                if (!TryInstallImmutable(files, CampaignPath(directory, reference.CampaignId),
                        claimBytes, out _) ) return false;
                for (int index = 0; index < ids.Length; index++)
                    if (!TryInstallImmutable(files, ProtectedIdPath(directory, ids[index]),
                            ProtectedIdBytes(ids[index]), out _)) return false;

                // Ready is the final identity-registry record. A crash before this
                // point leaves the journal as the only authority to resume these
                // exact bytes; an arbitrary incomplete root cannot be upgraded.
                if (!TryInstallImmutable(files, ReadyPath(directory), ReadyBytes(), out _) ||
                    !TryReadCampaignClaim(directory, reference.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity reopened) ||
                    !reopened.IdentityComplete ||
                    !IdsEqual(ids, reopened.GetKnownCampaignIds()) ||
                    !FileBytesEqual(files, ReadyPath(directory), ReadyBytes())) return false;
                for (int index = 0; index < ids.Length; index++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, ids[index]),
                            ProtectedIdBytes(ids[index]))) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryValidateCompleteIdentityForSupportUnderLease(string rootPath,
            CampaignRevisionReference reference, Guid[] expectedIds,
            ICheckpointPublicationFiles files)
        {
            if (string.IsNullOrEmpty(rootPath) || reference == null || expectedIds == null ||
                files == null || !CheckpointCampaignIdentitySupportCodec.TryEncode(reference,
                    expectedIds, out _)) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                    EntryExists(files, ImportRequiredPath(directory)) ||
                    !TryReadCampaignClaim(directory, reference.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity claim) ||
                    !claim.IdentityComplete || !IdsEqual(expectedIds, claim.GetKnownCampaignIds()))
                    return false;
                for (int index = 0; index < expectedIds.Length; index++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, expectedIds[index]),
                            ProtectedIdBytes(expectedIds[index]))) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryReadCompleteCampaignIdentityForSupportUnderLease(
            string rootPath, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files, out Guid[] knownCampaignIds)
        {
            knownCampaignIds = null;
            if (string.IsNullOrEmpty(rootPath) || reference == null || files == null) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                    EntryExists(files, ImportRequiredPath(directory)) ||
                    !TryReadCampaignClaim(directory, reference.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity claim) ||
                    !claim.IdentityComplete) return false;
                Guid[] ids = claim.GetKnownCampaignIds();
                if (!CheckpointCampaignIdentitySupportCodec.TryEncode(reference, ids, out _))
                    return false;
                for (int index = 0; index < ids.Length; index++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, ids[index]),
                            ProtectedIdBytes(ids[index]))) return false;
                if (!FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                    EntryExists(files, ImportRequiredPath(directory)) ||
                    !TryReadCampaignClaim(directory, reference.CampaignId, files,
                        out CheckpointPublicationCampaignIdentity reopened) ||
                    !reopened.IdentityComplete || !IdsEqual(ids, reopened.GetKnownCampaignIds()))
                    return false;
                for (int index = 0; index < ids.Length; index++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, ids[index]),
                            ProtectedIdBytes(ids[index]))) return false;
                knownCampaignIds = ids;
                return true;
            }
            catch (Exception)
            {
                knownCampaignIds = null;
                return false;
            }
        }

        private static bool TryValidateReservationDirectoryForExport(string directory,
            string pendingDirectory, ICheckpointPublicationFiles files)
        {
            if (files.FileExists(directory) || !files.DirectoryExists(directory) ||
                files.FileExists(pendingDirectory) || !files.DirectoryExists(pendingDirectory))
                return false;
            FileAttributes directoryAttributes = File.GetAttributes(directory);
            FileAttributes pendingAttributes = File.GetAttributes(pendingDirectory);
            if ((directoryAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) != FileAttributes.Directory ||
                (pendingAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                    FileAttributes.Device)) != FileAttributes.Directory ||
                !CheckpointPublicationDurability.ValidateExistingDirectory(directory) ||
                !CheckpointPublicationDurability.ValidateExistingDirectory(pendingDirectory)) return false;
            using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                       pendingDirectory).GetEnumerator()) return !entries.MoveNext();
        }

        private static bool TryValidateOnlyExpectedImportArtifacts(string directory,
            string pendingDirectory, Guid campaignId, Guid[] ids,
            ICheckpointPublicationFiles files)
        {
            if (!TryValidateReservationDirectoryForExport(directory, pendingDirectory, files))
                return false;
            string[] entries = Directory.GetFileSystemEntries(directory);
            if (entries.Length > ids.Length + 4) return false;
            for (int index = 0; index < entries.Length; index++)
            {
                string path = entries[index];
                string name = Path.GetFileName(path);
                if (string.Equals(name, "pending", StringComparison.Ordinal) ||
                    string.Equals(name, Path.GetFileName(ReadyPath(directory)), StringComparison.Ordinal))
                    continue;
                if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                        pendingDirectory, path)) continue;
                if (TryParseClaimFileName(name, "campaign-", out Guid existingCampaign) &&
                    existingCampaign == campaignId) continue;
                if (TryParseClaimFileName(name, "protected-", out Guid protectedId) &&
                    Array.IndexOf(ids, protectedId) >= 0) continue;
                return false;
            }
            return true;
        }

        private static bool TryReadFinalReference(ICheckpointPublicationFiles files,
            string directory, CheckpointPublicationReservation reservation, byte[] initial,
            out CampaignRevisionReference reference)
        {
            reference = null;
            if (reservation == null || initial == null ||
                !TryReadBounded(files, FinalPath(directory, reservation.OperationId),
                    4 + 1 + 16 + 32 + CampaignLineageCodec.ReferenceSize,
                    out byte[] bytes) || bytes.Length != 4 + 1 + 16 + 32 +
                    CampaignLineageCodec.ReferenceSize) return false;
            try
            {
                if (!TryReadClaimOperationId(bytes, FinalMagic, reservation.OperationId)) return false;
                int offset = 5 + 16 + 32;
                var encodedReference = new byte[CampaignLineageCodec.ReferenceSize];
                Buffer.BlockCopy(bytes, offset, encodedReference, 0, encodedReference.Length);
                if (!CampaignLineageCodec.TryDecodeReference(encodedReference,
                        out CampaignRevisionReference parsed, out _) ||
                    !BytesEqual(bytes, EncodeFinal(reservation, parsed))) return false;
                reference = parsed;
                return true;
            }
            catch (Exception) { reference = null; return false; }
        }

        private static bool TryReadClaimOperationId(byte[] bytes, byte[] magic, Guid expectedId)
        {
            if (bytes == null || magic == null || bytes.Length < 5 + 16) return false;
            for (int index = 0; index < magic.Length; index++)
                if (bytes[index] != magic[index]) return false;
            if (bytes[4] != Version) return false;
            int offset = 5;
            return ReadGuid(bytes, ref offset) == expectedId;
        }

        private static bool TryParseClaimFileName(string name, string prefix, out Guid id)
        {
            id = Guid.Empty;
            const string suffix = ".claim";
            if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix, StringComparison.Ordinal) ||
                name.Length != prefix.Length + 32 + suffix.Length ||
                !name.EndsWith(suffix, StringComparison.Ordinal)) return false;
            string text = name.Substring(prefix.Length, 32);
            return Guid.TryParseExact(text, "N", out id) &&
                string.Equals(id.ToString("N"), text, StringComparison.Ordinal);
        }

        private static bool IdsEqual(Guid[] left, Guid[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }
    }
}
