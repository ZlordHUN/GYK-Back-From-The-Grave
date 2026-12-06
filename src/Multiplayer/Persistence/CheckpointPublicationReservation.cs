using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal sealed class CheckpointPublicationCampaignIdentity
    {
        private readonly Guid[] knownCampaignIds;

        internal CheckpointPublicationCampaignIdentity(Guid campaignId,
            bool identityComplete, Guid[] ownedKnownCampaignIds)
        {
            CampaignId = campaignId;
            IdentityComplete = identityComplete;
            knownCampaignIds = (Guid[])ownedKnownCampaignIds.Clone();
        }

        internal Guid CampaignId { get; }
        internal bool IdentityComplete { get; }
        internal Guid[] GetKnownCampaignIds() => (Guid[])knownCampaignIds.Clone();
    }

    /// <summary>
    /// Immutable identity reserved before checkpoint capture. This token contains
    /// no filesystem path or writer capability; candidate binding is a separate
    /// durable step after a complete stage has been captured and verified.
    /// </summary>
    public sealed class CheckpointPublicationReservation
    {
        private readonly byte[] encodedInitial;
        private readonly Guid[] knownCampaignIds;

        internal CheckpointPublicationReservation(Guid campaignId, Guid operationId,
            Guid stageId, CampaignLineageKind lineageKind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead, bool identityComplete,
            Guid[] ownedKnownCampaignIds, byte[] ownedEncodedInitial)
        {
            CampaignId = campaignId;
            OperationId = operationId;
            StageId = stageId;
            LineageKind = lineageKind;
            SelectedParent = selectedParent;
            ObservedSourceHead = observedSourceHead;
            IdentityComplete = identityComplete;
            knownCampaignIds = (Guid[])ownedKnownCampaignIds.Clone();
            encodedInitial = (byte[])ownedEncodedInitial.Clone();
        }

        public Guid CampaignId { get; }
        public Guid OperationId { get; }
        public Guid StageId { get; }
        public CampaignLineageKind LineageKind { get; }
        public CampaignRevisionReference SelectedParent { get; }
        public CampaignRevisionReference ObservedSourceHead { get; }

        /// <summary>
        /// False means this is a conservative continuation of a legacy campaign
        /// whose full cross-fork identity inventory has not been imported. It may
        /// continue its exact head, but cannot authorize a new campaign identity.
        /// </summary>
        public bool IdentityComplete { get; }

        internal byte[] GetEncodedInitial() => (byte[])encodedInitial.Clone();
        internal Guid[] GetKnownCampaignIds() => (Guid[])knownCampaignIds.Clone();
    }

    /// <summary>Persistent, root-wide reservation and final-candidate custody.</summary>
    internal static partial class CheckpointPublicationReservationStore
    {
        internal const string ManagedDirectoryName = ".checkpoint-reservations";
        internal const int MaximumKnownCampaignIds = 256;
        private const int MaximumClaimBytes = 5 + 48 + 1 + 1 +
            CampaignLineageCodec.ReferenceSize + 1 + CampaignLineageCodec.ReferenceSize +
            1 + 2 + MaximumKnownCampaignIds * 16;
        private const int MaximumIdentityBytes = 4 + 1 + 16 + 1 + 2 +
            MaximumKnownCampaignIds * 16;
        private const int MaximumPendingClaimsToInspect = 4096;
        internal const int MaximumCampaignPrefixEntriesToInspect = 8192;
        private static readonly byte[] InitialMagic = { (byte)'G', (byte)'K', (byte)'P', (byte)'R' };
        private static readonly byte[] ProtectedMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'D' };
        private static readonly byte[] ReadyMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'R' };
        private static readonly byte[] CompleteMagic = { (byte)'G', (byte)'K', (byte)'P', (byte)'C' };
        private static readonly byte[] FinalMagic = { (byte)'G', (byte)'K', (byte)'P', (byte)'F' };
        private static readonly byte[] ImportRequiredMagic = { (byte)'G', (byte)'K', (byte)'I', (byte)'M' };
        private static readonly byte[] IdentityMagic = { (byte)'G', (byte)'K', (byte)'C', (byte)'I' };
        private const byte Version = 1;

        internal static bool IsReservedQuarantineFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            if (fileName.StartsWith(ManagedDirectoryName, StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (string name in new[] { "identity-registry.v1", "legacy-import-required.v1" })
                if (string.Equals(fileName, name, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (string prefix in new[] { "operation-", "stage-", "campaign-", "protected-",
                "complete-", "final-" })
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    fileName.EndsWith(".claim", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static bool TryReserveBeforeCaptureUnderLease(string rootPath,
            Guid campaignId, Guid operationId, Guid stageId, CampaignLineageKind lineageKind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead,
            ICheckpointPublicationFiles files,
            out CheckpointPublicationReservation reservation,
            out CheckpointPublicationFailure failure)
        {
            reservation = null;
            failure = CheckpointPublicationFailure.InvalidCandidate;
            if (campaignId == Guid.Empty || operationId == Guid.Empty || stageId == Guid.Empty ||
                files == null || !IsValidProposal(campaignId, lineageKind, selectedParent,
                    observedSourceHead)) return false;

            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!EnsureManagedDirectory(files, directory))
                {
                    failure = CheckpointPublicationFailure.PathRejected;
                    return false;
                }
                string pendingDirectory = Path.Combine(directory, "pending");
                string operationPath = OperationPath(directory, operationId);
                string pendingPath = PendingPath(pendingDirectory, operationId);
                bool freshIdentity = lineageKind != CampaignLineageKind.Continue;
                bool existingProposal = EntryExists(files, operationPath) ||
                    EntryExists(files, pendingPath);
                // Reject known-incomplete legacy registries before creating the
                // pending directory, whose durable Windows sibling marker is
                // otherwise a mutation on a refused fresh-identity proposal.
                if (freshIdentity && !existingProposal)
                {
                    string readyPath = ReadyPath(directory);
                    bool readyExists = EntryExists(files, readyPath);
                    if (EntryExists(files, ImportRequiredPath(directory)) ||
                        readyExists && !FileBytesEqual(files, readyPath, ReadyBytes()) ||
                        !readyExists && HasLegacyIdentityArtifacts(rootPath))
                    {
                        failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                        return false;
                    }
                }
                if (!EnsureManagedDirectory(files, pendingDirectory))
                {
                    failure = CheckpointPublicationFailure.PathRejected;
                    return false;
                }
                string stagePath = StagePath(directory, stageId);
                string campaignPath = CampaignPath(directory, campaignId);
                bool identityRegistryWasReady = EntryExists(files, ReadyPath(directory));
                // A crash may have left a torn pending claim that would block every
                // reservation: move it, and any stranded claim temporaries, aside first.
                QuarantineStrandedUnderLease(rootPath, files);
                if (!TryReconcilePendingTemporaryArtifacts(pendingDirectory, directory, files))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }

                byte[] existingInitial = null;
                CheckpointPublicationReservation existingReservation = null;
                if (EntryExists(files, operationPath))
                {
                    if (!TryReadInitial(files, operationPath, out existingReservation,
                            out existingInitial) ||
                        !SameProposal(existingReservation, campaignId, operationId, stageId,
                            lineageKind, selectedParent, observedSourceHead))
                    {
                        failure = CheckpointPublicationFailure.ReservationConflict;
                        return false;
                    }
                }
                else if (EntryExists(files, pendingPath))
                {
                    if (!TryReadInitial(files, pendingPath, out existingReservation,
                            out existingInitial) ||
                        !SameProposal(existingReservation, campaignId, operationId, stageId,
                            lineageKind, selectedParent, observedSourceHead))
                    {
                        failure = CheckpointPublicationFailure.ReservationConflict;
                        return false;
                    }
                }

                bool identityComplete;
                Guid[] knownCampaignIds;
                if (existingReservation != null)
                {
                    identityComplete = existingReservation.IdentityComplete;
                    knownCampaignIds = existingReservation.GetKnownCampaignIds();
                }
                else if (freshIdentity)
                {
                    if (!TryEnsureIdentityRegistryReady(rootPath, directory, files,
                            out failure)) return false;
                    identityComplete = true;
                    if (lineageKind == CampaignLineageKind.NewCampaign)
                    {
                        knownCampaignIds = new[] { campaignId };
                    }
                    else
                    {
                        if (!TryReadCampaignClaim(directory, selectedParent.CampaignId,
                                files, out CheckpointPublicationCampaignIdentity sourceClaim) ||
                            !sourceClaim.IdentityComplete)
                        {
                            failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                            return false;
                        }
                        knownCampaignIds = AddCampaignId(sourceClaim.GetKnownCampaignIds(),
                            campaignId);
                        if (knownCampaignIds == null)
                        {
                            failure = CheckpointPublicationFailure.CampaignIdentityConflict;
                            return false;
                        }
                    }
                }
                else
                {
                    if (TryReadCampaignClaim(directory, campaignId, files,
                            out CheckpointPublicationCampaignIdentity currentClaim))
                    {
                        identityComplete = currentClaim.IdentityComplete;
                        knownCampaignIds = currentClaim.GetKnownCampaignIds();
                    }
                    else
                    {
                        if (EntryExists(files, ReadyPath(directory)))
                        {
                            failure = CheckpointPublicationFailure.CampaignIdentityConflict;
                            return false;
                        }
                        if (!CheckpointPublicationStore.TryValidateHeadForReservationUnderLease(
                                rootPath, selectedParent, files, out failure)) return false;
                        // Exact legacy-head continuations remain possible, but a
                        // persistent marker blocks fresh identities until a bounded
                        // import accounts for this campaign's older fork ancestry.
                        identityComplete = false;
                        knownCampaignIds = new[] { campaignId };
                        if (!TryInstallImmutable(files,
                                ImportRequiredPath(directory), ImportRequiredBytes(), out failure))
                            return false;
                    }
                }

                if (knownCampaignIds == null || knownCampaignIds.Length == 0 ||
                    knownCampaignIds.Length > MaximumKnownCampaignIds)
                {
                    failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                    return false;
                }
                var proposal = new CheckpointPublicationReservation(campaignId, operationId,
                    stageId, lineageKind, selectedParent, observedSourceHead,
                    identityComplete, knownCampaignIds, existingInitial ?? Array.Empty<byte>());
                byte[] initial;
                if (existingReservation != null)
                {
                    initial = existingInitial;
                    proposal = DecodeInitialForProposal(existingReservation, initial);
                }
                else if (!TryEncodeInitial(proposal, out initial))
                {
                    failure = CheckpointPublicationFailure.InvalidCandidate;
                    return false;
                }

                byte[] identityBytes = EncodeCampaignIdentity(campaignId,
                    identityComplete, knownCampaignIds);
                if (identityComplete)
                {
                    if (!FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                        EntryExists(files, ImportRequiredPath(directory)))
                    {
                        failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                        return false;
                    }
                }
                else if (!FileBytesEqual(files, ImportRequiredPath(directory),
                             ImportRequiredBytes()))
                {
                    failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                    return false;
                }
                if (existingReservation == null && freshIdentity)
                {
                    if (!TryEnsureIdentityRegistryReady(rootPath, directory, files,
                            out failure)) return false;
                    if (!TryCheckPendingReservations(pendingDirectory, directory,
                            campaignId, operationId, stageId, lineageKind,
                            selectedParent, observedSourceHead, files, out bool collision))
                    {
                        failure = CheckpointPublicationFailure.StorageFailure;
                        return false;
                    }
                    if (collision)
                    {
                        failure = CheckpointPublicationFailure.CampaignIdentityConflict;
                        return false;
                    }
                    bool prefixArtifact = false;
                    bool prefixScanComplete = true;
                    if (!identityRegistryWasReady)
                        prefixArtifact = HasCampaignPrefixArtifact(rootPath, campaignId,
                            out prefixScanComplete);
                    if (EntryExists(files, campaignPath) ||
                        EntryExists(files, ProtectedIdPath(directory, campaignId)) ||
                        prefixArtifact ||
                        !prefixScanComplete ||
                        EntryExists(files, CheckpointPublicationStore.HeadPath(rootPath, campaignId)) ||
                        EntryExists(files, CheckpointPublicationStore.JournalPath(rootPath, campaignId)) ||
                        EntryExists(files, HistoryCampaignPath(rootPath, campaignId)) ||
                        EntryExists(files, IndexCampaignPath(rootPath, campaignId)))
                    {
                        failure = CheckpointPublicationFailure.CampaignIdentityConflict;
                        return false;
                    }
                }
                else if (EntryExists(files, campaignPath) &&
                    !FileBytesEqual(files, campaignPath, identityBytes))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }

                if (EntryExists(files, stagePath) && !FileBytesEqual(files, stagePath, initial) ||
                    existingReservation == null && EntryExists(files,
                        CheckpointStagingStore.StagePath(rootPath, stageId)))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }
                if (EntryExists(files, pendingPath) && !FileBytesEqual(files, pendingPath,
                        initial))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }

                if (existingReservation == null)
                {
                    if (!TryCheckPendingReservations(pendingDirectory, directory,
                            campaignId, operationId, stageId, lineageKind,
                            selectedParent, observedSourceHead, files, out bool pendingCollision))
                    {
                        failure = CheckpointPublicationFailure.StorageFailure;
                        return false;
                    }
                    if (pendingCollision)
                    {
                        failure = CheckpointPublicationFailure.CampaignIdentityConflict;
                        return false;
                    }
                }

                // Publish a bounded pending identity first. If a later durable edge
                // is uncertain, another reservation sees every possibly claimed
                // campaign ID, including fork ancestors without their own head.
                if (!TryInstallImmutable(files, pendingPath, initial, out failure) ||
                    !TryInstallImmutable(files, operationPath, initial, out failure) ||
                    !TryInstallImmutable(files, stagePath, initial, out failure)) return false;

                if (!TryInstallImmutable(files, campaignPath, identityBytes,
                        out failure)) return false;
                for (int i = 0; i < knownCampaignIds.Length; i++)
                    if (!TryInstallImmutable(files,
                            ProtectedIdPath(directory, knownCampaignIds[i]),
                            ProtectedIdBytes(knownCampaignIds[i]), out failure)) return false;

                if (!TryInstallImmutable(files, CompletePath(directory, operationId),
                        CompleteBytes(operationId, initial),
                        out failure)) return false;
                if (!TryReconcilePendingTemporaryArtifacts(pendingDirectory, directory, files))
                {
                    failure = CheckpointPublicationFailure.StorageFailure;
                    return false;
                }
                TryDeleteQuiet(files, pendingPath);
                reservation = DecodeInitialForProposal(proposal, initial);
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                reservation = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        internal static bool TryBindCandidateUnderLease(string rootPath,
            CheckpointPublicationReservation reservation, CheckpointStagedCandidate candidate,
            ICheckpointPublicationFiles files, out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.ReservationMissing;
            if (reservation == null || candidate == null || files == null) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!TryReadInitial(files, OperationPath(directory, reservation.OperationId),
                        out CheckpointPublicationReservation stored, out byte[] initial) ||
                    !BytesEqual(initial, reservation.GetEncodedInitial()) ||
                    !FileBytesEqual(files, StagePath(directory, reservation.StageId), initial) ||
                    !FileBytesEqual(files, CompletePath(directory, reservation.OperationId),
                        CompleteBytes(reservation.OperationId, initial)) ||
                    !TryValidateCandidateShape(stored, candidate))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }
                byte[] final = EncodeFinal(stored, candidate.Reference);
                if (!TryInstallImmutable(files, FinalPath(directory, stored.OperationId), final,
                        out failure)) return false;
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        internal static bool TryValidateForPublicationUnderLease(string rootPath,
            CheckpointStagedCandidate candidate, CampaignRevisionReference expectedParent,
            CampaignRevisionReference observedSourceHead, Guid operationId,
            bool historicalFork, ICheckpointPublicationFiles files,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.ReservationMissing;
            if (candidate == null || files == null || operationId == Guid.Empty) return false;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!TryReadInitial(files, OperationPath(directory, operationId),
                        out CheckpointPublicationReservation reservation, out byte[] initial) ||
                    reservation.StageId != candidate.StageId ||
                    !FileBytesEqual(files, StagePath(directory, reservation.StageId), initial) ||
                    !FileBytesEqual(files, CompletePath(directory, operationId),
                        CompleteBytes(operationId, initial)) ||
                    !TryValidateCandidateShape(reservation, candidate) ||
                    !EqualsReference(reservation.SelectedParent, expectedParent))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }

                bool fork = reservation.LineageKind == CampaignLineageKind.Fork;
                if (fork)
                {
                    if (historicalFork)
                    {
                        if (!EqualsReference(reservation.ObservedSourceHead, observedSourceHead))
                        {
                            failure = CheckpointPublicationFailure.ReservationConflict;
                            return false;
                        }
                    }
                    else if (observedSourceHead != null ||
                        !EqualsReference(reservation.ObservedSourceHead,
                            reservation.SelectedParent))
                    {
                        failure = CheckpointPublicationFailure.ReservationConflict;
                        return false;
                    }
                }
                else if (historicalFork || reservation.ObservedSourceHead != null)
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }

                byte[] identityBytes = EncodeCampaignIdentity(reservation.CampaignId,
                    reservation.IdentityComplete, reservation.GetKnownCampaignIds());
                if (!FileBytesEqual(files, CampaignPath(directory, reservation.CampaignId),
                        identityBytes))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }
                Guid[] ids = reservation.GetKnownCampaignIds();
                for (int i = 0; i < ids.Length; i++)
                    if (!FileBytesEqual(files, ProtectedIdPath(directory, ids[i]),
                            ProtectedIdBytes(ids[i])))
                    {
                        failure = CheckpointPublicationFailure.ReservationConflict;
                        return false;
                    }
                if (reservation.IdentityComplete)
                {
                    if (!FileBytesEqual(files, ReadyPath(directory), ReadyBytes()) ||
                        EntryExists(files, ImportRequiredPath(directory)))
                    {
                        failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                        return false;
                    }
                }
                else if (!FileBytesEqual(files, ImportRequiredPath(directory),
                             ImportRequiredBytes()))
                {
                    failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                    return false;
                }
                byte[] expectedFinal = EncodeFinal(reservation, candidate.Reference);
                if (!FileBytesEqual(files, FinalPath(directory, operationId), expectedFinal))
                {
                    failure = CheckpointPublicationFailure.ReservationMissing;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        private static bool IsValidProposal(Guid campaignId, CampaignLineageKind kind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead)
        {
            if (kind == CampaignLineageKind.NewCampaign)
                return selectedParent == null && observedSourceHead == null;
            if (kind == CampaignLineageKind.Continue)
                return selectedParent != null && selectedParent.CampaignId == campaignId &&
                    selectedParent.Revision != ulong.MaxValue && observedSourceHead == null;
            if (kind == CampaignLineageKind.Fork)
                return selectedParent != null && selectedParent.CampaignId != campaignId &&
                    observedSourceHead != null &&
                    observedSourceHead.CampaignId == selectedParent.CampaignId &&
                    observedSourceHead.Revision >= selectedParent.Revision;
            return false;
        }

        private static bool TryValidateCandidateShape(CheckpointPublicationReservation reservation,
            CheckpointStagedCandidate candidate)
        {
            if (reservation == null || candidate == null || candidate.Manifest == null ||
                candidate.Reference == null || candidate.StageId != reservation.StageId ||
                candidate.Reference.CampaignId != reservation.CampaignId ||
                candidate.Manifest.Lineage == null ||
                candidate.Manifest.Lineage.Kind != reservation.LineageKind ||
                !CheckpointManifestCodec.TryGetReference(candidate.Manifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !manifestReference.Equals(candidate.Reference)) return false;
            CampaignLineage lineage = candidate.Manifest.Lineage;
            if (!EqualsReference(lineage.Parent, reservation.SelectedParent)) return false;
            switch (reservation.LineageKind)
            {
                case CampaignLineageKind.NewCampaign:
                    return candidate.Reference.Revision == 1;
                case CampaignLineageKind.Continue:
                    return reservation.SelectedParent != null &&
                        reservation.SelectedParent.Revision != ulong.MaxValue &&
                        candidate.Reference.Revision == reservation.SelectedParent.Revision + 1;
                case CampaignLineageKind.Fork:
                    return candidate.Reference.Revision == 1 &&
                        reservation.SelectedParent != null &&
                        reservation.ObservedSourceHead != null;
                default:
                    return false;
            }
        }

        private static bool TryEnsureIdentityRegistryReady(string rootPath,
            string reservationDirectory, ICheckpointPublicationFiles files,
            out CheckpointPublicationFailure failure)
        {
            string readyPath = ReadyPath(reservationDirectory);
            byte[] ready = ReadyBytes();
            string importPath = ImportRequiredPath(reservationDirectory);
            if (EntryExists(files, importPath))
            {
                failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                return false;
            }
            if (EntryExists(files, readyPath))
            {
                if (!FileBytesEqual(files, readyPath, ready))
                {
                    failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                    return false;
                }
                failure = CheckpointPublicationFailure.None;
                return true;
            }
            if (HasLegacyIdentityArtifacts(rootPath))
            {
                failure = CheckpointPublicationFailure.LegacyIdentityImportRequired;
                return false;
            }
            if (!TryInstallImmutable(files, readyPath, ready, out failure)) return false;
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool HasLegacyIdentityArtifacts(string rootPath)
        {
            foreach (string name in new[] { "heads", "committed", "orphans",
                CheckpointHistoryStore.ManagedDirectoryName,
                CheckpointRevisionIndexStore.ManagedDirectoryName })
            {
                string path = Path.Combine(rootPath, name);
                if (!Directory.Exists(path)) continue;
                // Crash evidence this layer moved aside is not a legacy campaign.
                if (name == "orphans")
                {
                    if (!TryDirectoryHasEntryOtherThanStranded(path, out bool otherEntry) ||
                        otherEntry) return true;
                    continue;
                }
                if (!TryDirectoryHasEntry(path, out bool hasEntry) || hasEntry) return true;
            }
            try
            {
                using (IEnumerator<string> entries = Directory.EnumerateFiles(rootPath,
                           "*.gkstage").GetEnumerator())
                    if (entries.MoveNext()) return true;
            }
            catch (Exception) { return true; }
            return false;
        }

        private static bool TryCheckPendingReservations(string pendingDirectory,
            string reservationDirectory, Guid targetCampaignId, Guid operationId,
            Guid stageId, CampaignLineageKind lineageKind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead,
            ICheckpointPublicationFiles files, out bool collision)
        {
            collision = false;
            try
            {
                int inspected = 0;
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                           pendingDirectory).GetEnumerator())
                {
                    while (entries.MoveNext())
                    {
                        if (++inspected > MaximumPendingClaimsToInspect) return false;
                        string pendingPath = entries.Current;
                        string name = Path.GetFileName(pendingPath);
                        const string prefix = "operation-";
                        const string suffix = ".claim";
                        if (TryParsePendingTemporaryName(name, out Guid temporaryOperationId))
                        {
                            if (files.DirectoryExists(pendingPath) ||
                                !TryReadInitial(files, pendingPath,
                                    out CheckpointPublicationReservation temporary,
                                    out byte[] temporaryInitial) ||
                                temporary.OperationId != temporaryOperationId ||
                                !TryValidateTemporaryClaimEvidence(pendingPath,
                                    reservationDirectory, temporary, temporaryInitial,
                                    files, out bool backedByCanonicalClaim)) return false;

                            if (!backedByCanonicalClaim &&
                                !SameProposal(temporary, targetCampaignId, operationId,
                                    stageId, lineageKind, selectedParent, observedSourceHead))
                            {
                                Guid[] temporaryKnown = temporary.GetKnownCampaignIds();
                                bool sharesKnownCampaign = false;
                                for (int i = 0; i < temporaryKnown.Length; i++)
                                    if (temporaryKnown[i] == targetCampaignId)
                                    {
                                        sharesKnownCampaign = true;
                                        break;
                                    }
                                if (temporary.OperationId == operationId ||
                                    temporary.StageId == stageId ||
                                    temporary.CampaignId == targetCampaignId ||
                                    sharesKnownCampaign)
                                {
                                    collision = true;
                                    return true;
                                }
                            }
                            continue;
                        }
                        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
                            !name.EndsWith(suffix, StringComparison.Ordinal) ||
                            name.Length != prefix.Length + 32 + suffix.Length) return false;
                        string idText = name.Substring(prefix.Length, 32);
                        if (!Guid.TryParseExact(idText, "N", out Guid pendingOperationId))
                            return false;
                        if (pendingOperationId == operationId) continue;

                        if (files.DirectoryExists(pendingPath)) return false;
                        if (!TryReadInitial(files, pendingPath,
                                out CheckpointPublicationReservation pending,
                                out byte[] pendingInitial) ||
                            pending.OperationId != pendingOperationId) return false;
                        string completePath = CompletePath(reservationDirectory,
                            pendingOperationId);
                        if (EntryExists(files, completePath))
                        {
                            if (!FileBytesEqual(files, completePath,
                                    CompleteBytes(pendingOperationId, pendingInitial))) return false;
                            TryDeleteQuiet(files, pendingPath);
                            continue;
                        }

                        if (pending.OperationId == operationId || pending.StageId == stageId ||
                            pending.CampaignId == targetCampaignId)
                        {
                            collision = true;
                            return true;
                        }
                    Guid[] known = pending.GetKnownCampaignIds();
                    for (int i = 0; i < known.Length; i++)
                            if (known[i] == targetCampaignId)
                            {
                                collision = true;
                                return true;
                            }
                    }
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReconcilePendingTemporaryArtifacts(string pendingDirectory,
            string reservationDirectory, ICheckpointPublicationFiles files)
        {
            try
            {
                int inspected = 0;
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                           pendingDirectory).GetEnumerator())
                {
                    while (entries.MoveNext())
                    {
                        if (++inspected > MaximumPendingClaimsToInspect) return false;
                        string temporaryPath = entries.Current;
                        string name = Path.GetFileName(temporaryPath);
                        if (!TryParsePendingTemporaryName(name, out Guid operationId))
                        {
                            if (name.IndexOf(".claim.tmp-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                name.IndexOf(".claim.reaffirm-", StringComparison.OrdinalIgnoreCase) >= 0)
                                return false;
                            continue;
                        }
                        if (files.DirectoryExists(temporaryPath) ||
                            !TryReadInitial(files, temporaryPath,
                                out CheckpointPublicationReservation temporary,
                                out byte[] initial) || temporary.OperationId != operationId ||
                            !TryValidateTemporaryClaimEvidence(temporaryPath,
                                reservationDirectory, temporary, initial, files,
                                out bool backedByCanonicalClaim)) return false;
                        if (backedByCanonicalClaim)
                        {
                            TryDeleteQuiet(files, temporaryPath);
                            if (EntryExists(files, temporaryPath)) return false;
                        }
                    }
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateTemporaryClaimEvidence(string temporaryPath,
            string reservationDirectory, CheckpointPublicationReservation reservation,
            byte[] initial, ICheckpointPublicationFiles files,
            out bool backedByCanonicalClaim)
        {
            backedByCanonicalClaim = false;
            string pendingDirectory = Path.GetDirectoryName(temporaryPath);
            string canonicalPending = PendingPath(pendingDirectory, reservation.OperationId);
            bool hasCanonicalPending = EntryExists(files, canonicalPending);
            if (hasCanonicalPending && !FileBytesEqual(files, canonicalPending, initial))
                return false;

            string operationPath = OperationPath(reservationDirectory, reservation.OperationId);
            string stagePath = StagePath(reservationDirectory, reservation.StageId);
            string campaignPath = CampaignPath(reservationDirectory, reservation.CampaignId);
            string completePath = CompletePath(reservationDirectory, reservation.OperationId);
            string readyPath = ReadyPath(reservationDirectory);
            string importPath = ImportRequiredPath(reservationDirectory);
            byte[] identity = EncodeCampaignIdentity(reservation.CampaignId,
                reservation.IdentityComplete, reservation.GetKnownCampaignIds());
            byte[] complete = CompleteBytes(reservation.OperationId, initial);

            bool operationExists = EntryExists(files, operationPath);
            bool stageExists = EntryExists(files, stagePath);
            bool campaignExists = EntryExists(files, campaignPath);
            bool completeExists = EntryExists(files, completePath);
            if (operationExists && !FileBytesEqual(files, operationPath, initial) ||
                stageExists && !FileBytesEqual(files, stagePath, initial) ||
                campaignExists && !FileBytesEqual(files, campaignPath, identity) ||
                completeExists && !FileBytesEqual(files, completePath, complete)) return false;

            bool markersValid;
            if (reservation.IdentityComplete)
            {
                markersValid = !EntryExists(files, importPath) &&
                    (!EntryExists(files, readyPath) ||
                        FileBytesEqual(files, readyPath, ReadyBytes()));
            }
            else
            {
                markersValid = !EntryExists(files, readyPath) &&
                    (!EntryExists(files, importPath) ||
                        FileBytesEqual(files, importPath, ImportRequiredBytes()));
            }
            if (!markersValid) return false;

            Guid[] knownCampaignIds = reservation.GetKnownCampaignIds();
            for (int i = 0; i < knownCampaignIds.Length; i++)
            {
                string protectedPath = ProtectedIdPath(reservationDirectory,
                    knownCampaignIds[i]);
                if (EntryExists(files, protectedPath) &&
                    !FileBytesEqual(files, protectedPath,
                        ProtectedIdBytes(knownCampaignIds[i]))) return false;
            }

            bool requiredMarkerExists = reservation.IdentityComplete
                ? EntryExists(files, readyPath) && !EntryExists(files, importPath)
                : EntryExists(files, importPath) && !EntryExists(files, readyPath);
            bool allCanonicalClaims = operationExists && stageExists && campaignExists &&
                completeExists && markersValid && requiredMarkerExists;
            for (int i = 0; i < knownCampaignIds.Length && allCanonicalClaims; i++)
                allCanonicalClaims = FileBytesEqual(files,
                    ProtectedIdPath(reservationDirectory, knownCampaignIds[i]),
                    ProtectedIdBytes(knownCampaignIds[i]));
            backedByCanonicalClaim = hasCanonicalPending || allCanonicalClaims;
            return true;
        }

        private static bool TryParsePendingTemporaryName(string name, out Guid operationId)
        {
            operationId = Guid.Empty;
            const string prefix = "operation-";
            const string claim = ".claim";
            if (string.IsNullOrEmpty(name) || !name.StartsWith(prefix,
                    StringComparison.Ordinal)) return false;
            int idStart = prefix.Length;
            if (name.Length < idStart + 32 + claim.Length + 1 + 32) return false;
            string idText = name.Substring(idStart, 32);
            int claimStart = idStart + 32;
            int suffixStart = claimStart + claim.Length;
            if (!Guid.TryParseExact(idText, "N", out operationId) ||
                operationId.ToString("N") != idText ||
                !name.Substring(claimStart).StartsWith(claim, StringComparison.Ordinal)) return false;
            string suffixText = name.Substring(suffixStart);
            string temporaryMarker = null;
            if (suffixText.StartsWith(".tmp-", StringComparison.Ordinal))
                temporaryMarker = ".tmp-";
            else if (suffixText.StartsWith(".reaffirm-", StringComparison.Ordinal))
                temporaryMarker = ".reaffirm-";
            if (temporaryMarker == null ||
                name.Length != suffixStart + temporaryMarker.Length + 32) return false;
            string temporaryId = name.Substring(suffixStart + temporaryMarker.Length, 32);
            return Guid.TryParseExact(temporaryId, "N", out Guid parsedTemporaryId) &&
                parsedTemporaryId.ToString("N") == temporaryId;
        }

        internal static bool HasCampaignPrefixArtifact(string rootPath, Guid campaignId,
            out bool scanComplete)
        {
            scanComplete = true;
            string prefix = campaignId.ToString("N") + "_";
            int inspected = 0;
            foreach (string directoryName in new[] { "committed", "orphans" })
            {
                string directory = Path.Combine(rootPath, directoryName);
                if (!Directory.Exists(directory)) continue;
                try
                {
                    using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(
                               directory).GetEnumerator())
                    {
                        while (entries.MoveNext())
                        {
                            if (++inspected > MaximumCampaignPrefixEntriesToInspect)
                            {
                                scanComplete = false;
                                return true;
                            }
                            if (Path.GetFileName(entries.Current).StartsWith(prefix,
                                    StringComparison.OrdinalIgnoreCase)) return true;
                        }
                    }
                }
                catch (Exception)
                {
                    scanComplete = false;
                    return true;
                }
            }
            return false;
        }

        private static bool TryReadCampaignClaim(string directory, Guid campaignId,
            ICheckpointPublicationFiles files,
            out CheckpointPublicationCampaignIdentity identity)
        {
            identity = null;
            string path = CampaignPath(directory, campaignId);
            if (!TryReadBounded(files, path, MaximumIdentityBytes, out byte[] payload) ||
                !TryDecodeCampaignIdentity(payload, out identity) ||
                identity.CampaignId != campaignId ||
                !TryEncodeCampaignIdentity(identity.CampaignId, identity.IdentityComplete,
                    identity.GetKnownCampaignIds(), out byte[] canonical) ||
                !BytesEqual(payload, canonical))
            {
                identity = null;
                return false;
            }
            return true;
        }

        private static byte[] EncodeCampaignIdentity(Guid campaignId, bool identityComplete,
            Guid[] knownCampaignIds)
        {
            if (!TryEncodeCampaignIdentity(campaignId, identityComplete, knownCampaignIds,
                    out byte[] payload))
                throw new InvalidDataException("A campaign identity claim was not canonical.");
            return payload;
        }

        private static bool TryEncodeCampaignIdentity(Guid campaignId, bool identityComplete,
            Guid[] knownCampaignIds, out byte[] payload)
        {
            payload = null;
            if (campaignId == Guid.Empty || knownCampaignIds == null ||
                knownCampaignIds.Length == 0 ||
                knownCampaignIds.Length > MaximumKnownCampaignIds) return false;
            var known = (Guid[])knownCampaignIds.Clone();
            Array.Sort(known, CompareGuidOrdinal);
            bool containsCampaign = false;
            for (int i = 0; i < known.Length; i++)
            {
                if (known[i] == Guid.Empty || i > 0 && known[i] == known[i - 1]) return false;
                if (known[i] == campaignId) containsCampaign = true;
            }
            if (!containsCampaign) return false;
            var bytes = new byte[4 + 1 + 16 + 1 + 2 + known.Length * 16];
            Buffer.BlockCopy(IdentityMagic, 0, bytes, 0, IdentityMagic.Length);
            bytes[4] = Version;
            int offset = 5;
            WriteGuid(bytes, ref offset, campaignId);
            bytes[offset++] = identityComplete ? (byte)1 : (byte)0;
            WriteUInt16(bytes, ref offset, (ushort)known.Length);
            for (int i = 0; i < known.Length; i++) WriteGuid(bytes, ref offset, known[i]);
            if (offset != bytes.Length) return false;
            payload = bytes;
            return true;
        }

        private static bool TryDecodeCampaignIdentity(byte[] payload,
            out CheckpointPublicationCampaignIdentity identity)
        {
            identity = null;
            if (payload == null || payload.Length < 4 + 1 + 16 + 1 + 2 ||
                payload.Length > MaximumIdentityBytes) return false;
            try
            {
                for (int i = 0; i < IdentityMagic.Length; i++)
                    if (payload[i] != IdentityMagic[i]) return false;
                if (payload[4] != Version) return false;
                int offset = 5;
                Guid campaignId = ReadGuid(payload, ref offset);
                byte complete = payload[offset++];
                if (complete > 1) return false;
                ushort count = ReadUInt16(payload, ref offset);
                if (campaignId == Guid.Empty || count < 1 ||
                    count > MaximumKnownCampaignIds || offset + count * 16 != payload.Length)
                    return false;
                var ids = new Guid[count];
                bool containsCampaign = false;
                for (int i = 0; i < ids.Length; i++)
                {
                    ids[i] = ReadGuid(payload, ref offset);
                    if (ids[i] == Guid.Empty || i > 0 &&
                        CompareGuidOrdinal(ids[i - 1], ids[i]) >= 0) return false;
                    if (ids[i] == campaignId) containsCampaign = true;
                }
                if (!containsCampaign) return false;
                identity = new CheckpointPublicationCampaignIdentity(campaignId,
                    complete != 0, ids);
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryDirectoryHasEntryOtherThanStranded(string path, out bool hasEntry)
        {
            hasEntry = false;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(path))
                    if (!Path.GetFileName(entry).StartsWith(CheckpointPublicationStore.StrandedPrefix,
                            StringComparison.Ordinal))
                    {
                        hasEntry = true;
                        break;
                    }
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Moves aside what a crash left in the reservation store: claim and registry
        /// temporaries beside the claims (never authority, since a claim name exists
        /// only after a rename of a flushed, verified temporary) and an unreadable
        /// pending claim temporary, which would otherwise make every reservation
        /// fail. A readable pending claim temporary is reserved evidence and stays;
        /// an exact retry reconstructs and reconciles it. The caller holds the root
        /// lease. Returns how many files were moved.
        /// </summary>
        internal static int QuarantineStrandedUnderLease(string rootPath,
            ICheckpointPublicationFiles files)
        {
            int moved = 0;
            try
            {
                string directory = Path.Combine(rootPath, ManagedDirectoryName);
                if (!files.DirectoryExists(directory)) return 0;
                foreach (string name in files.ListFiles(directory))
                {
                    if (!IsStrandedClaimTemporaryName(name)) continue;
                    if (CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files, rootPath,
                            Path.Combine(directory, name), "stranded-claim-temp", "reservation"))
                        moved++;
                }
                string pending = Path.Combine(directory, "pending");
                if (!files.DirectoryExists(pending)) return moved;
                foreach (string name in files.ListFiles(pending))
                {
                    if (!TryParsePendingTemporaryName(name, out Guid operationId)) continue;
                    string path = Path.Combine(pending, name);
                    if (TryReadInitial(files, path, out CheckpointPublicationReservation temporary,
                            out _) && temporary.OperationId == operationId) continue;
                    if (CheckpointPublicationStore.TryQuarantineStrandedUnderLease(files, rootPath, path,
                            "torn-pending-claim", "reservation")) moved++;
                }
            }
            catch (Exception)
            {
            }
            return moved;
        }

        // "<claim kind>-<guid N>.claim" or "identity-registry.v1" / "legacy-import-required.v1",
        // followed by ".tmp-" or ".reaffirm-" and a guid.
        private static bool IsStrandedClaimTemporaryName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string marker in new[] { ".tmp-", ".reaffirm-" })
            {
                int at = name.LastIndexOf(marker, StringComparison.Ordinal);
                if (at <= 0 || name.Length != at + marker.Length + 32 ||
                    !CheckpointPublicationStore.IsLowerHexRun(name, at + marker.Length)) continue;
                string canonical = name.Substring(0, at);
                if (canonical == "identity-registry.v1" || canonical == "legacy-import-required.v1")
                    return true;
                foreach (string kind in new[] { "operation-", "stage-", "campaign-", "protected-",
                    "complete-", "final-" })
                    if (canonical.Length == kind.Length + 32 + ".claim".Length &&
                        canonical.StartsWith(kind, StringComparison.Ordinal) &&
                        canonical.EndsWith(".claim", StringComparison.Ordinal) &&
                        CheckpointPublicationStore.IsLowerHexRun(canonical, kind.Length)) return true;
            }
            return false;
        }

        private static bool TryDirectoryHasEntry(string path, out bool hasEntry)
        {
            hasEntry = false;
            try
            {
                using (IEnumerator<string> entries = Directory.EnumerateFileSystemEntries(path)
                           .GetEnumerator())
                    hasEntry = entries.MoveNext();
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryEncodeInitial(CheckpointPublicationReservation reservation,
            out byte[] payload)
        {
            payload = null;
            if (reservation == null || !IsValidProposal(reservation.CampaignId,
                    reservation.LineageKind, reservation.SelectedParent,
                    reservation.ObservedSourceHead)) return false;
            Guid[] known = reservation.GetKnownCampaignIds();
            if (known.Length == 0 || known.Length > MaximumKnownCampaignIds) return false;
            Array.Sort(known, CompareGuidOrdinal);
            for (int i = 1; i < known.Length; i++) if (known[i] == known[i - 1]) return false;
            byte[] parent = null;
            if (reservation.SelectedParent != null &&
                !CampaignLineageCodec.TryEncodeReference(reservation.SelectedParent,
                    out parent, out _)) return false;
            byte[] observed = null;
            if (reservation.ObservedSourceHead != null &&
                !CampaignLineageCodec.TryEncodeReference(reservation.ObservedSourceHead,
                    out observed, out _)) return false;
            int length = InitialMagic.Length + 1 + 48 + 1 +
                1 + CampaignLineageCodec.ReferenceSize + 1 + CampaignLineageCodec.ReferenceSize +
                1 + 2 + known.Length * 16;
            var encoded = new byte[length];
            Buffer.BlockCopy(InitialMagic, 0, encoded, 0, InitialMagic.Length);
            encoded[4] = Version;
            int offset = 5;
            WriteGuid(encoded, ref offset, reservation.CampaignId);
            WriteGuid(encoded, ref offset, reservation.OperationId);
            WriteGuid(encoded, ref offset, reservation.StageId);
            encoded[offset++] = (byte)reservation.LineageKind;
            encoded[offset++] = parent == null ? (byte)0 : (byte)1;
            if (parent != null) Buffer.BlockCopy(parent, 0, encoded, offset, parent.Length);
            offset += CampaignLineageCodec.ReferenceSize;
            encoded[offset++] = observed == null ? (byte)0 : (byte)1;
            if (observed != null) Buffer.BlockCopy(observed, 0, encoded, offset, observed.Length);
            offset += CampaignLineageCodec.ReferenceSize;
            encoded[offset++] = reservation.IdentityComplete ? (byte)1 : (byte)0;
            WriteUInt16(encoded, ref offset, (ushort)known.Length);
            for (int i = 0; i < known.Length; i++) WriteGuid(encoded, ref offset, known[i]);
            if (offset != encoded.Length) return false;
            payload = encoded;
            return true;
        }

        private static bool TryReadInitial(ICheckpointPublicationFiles files, string path,
            out CheckpointPublicationReservation reservation, out byte[] payload)
        {
            reservation = null;
            payload = null;
            if (!TryReadBounded(files, path, MaximumClaimBytes, out byte[] bytes) ||
                !TryDecodeInitial(bytes, out reservation) ||
                !TryEncodeInitial(reservation, out byte[] canonical) || !BytesEqual(bytes, canonical))
            {
                reservation = null;
                return false;
            }
            payload = bytes;
            return true;
        }

        private static bool TryDecodeInitial(byte[] payload,
            out CheckpointPublicationReservation reservation)
        {
            reservation = null;
            if (payload == null || payload.Length < 5 + 48 + 1 + 1 +
                    CampaignLineageCodec.ReferenceSize + 1 + CampaignLineageCodec.ReferenceSize + 1 + 2 ||
                payload.Length > MaximumClaimBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                for (int i = 0; i < InitialMagic.Length; i++)
                    if (frozen[i] != InitialMagic[i]) return false;
                if (frozen[4] != Version) return false;
                int offset = 5;
                Guid campaignId = ReadGuid(frozen, ref offset);
                Guid operationId = ReadGuid(frozen, ref offset);
                Guid stageId = ReadGuid(frozen, ref offset);
                CampaignLineageKind kind = (CampaignLineageKind)frozen[offset++];
                byte parentPresent = frozen[offset++];
                if (parentPresent > 1) return false;
                CampaignRevisionReference parent = ReadReference(frozen, ref offset, parentPresent);
                byte observedPresent = frozen[offset++];
                if (observedPresent > 1) return false;
                CampaignRevisionReference observed = ReadReference(frozen, ref offset, observedPresent);
                byte identityComplete = frozen[offset++];
                if (identityComplete > 1) return false;
                ushort count = ReadUInt16(frozen, ref offset);
                if (count < 1 || count > MaximumKnownCampaignIds ||
                    offset + count * 16 != frozen.Length) return false;
                var known = new Guid[count];
                for (int i = 0; i < known.Length; i++)
                {
                    known[i] = ReadGuid(frozen, ref offset);
                    if (known[i] == Guid.Empty || i > 0 && CompareGuidOrdinal(known[i - 1], known[i]) >= 0)
                        return false;
                }
                if (Array.BinarySearch(known, campaignId, Comparer<Guid>.Create(CompareGuidOrdinal)) < 0)
                    return false;
                var parsed = new CheckpointPublicationReservation(campaignId, operationId,
                    stageId, kind, parent, observed, identityComplete != 0, known, frozen);
                if (!IsValidProposal(campaignId, kind, parent, observed) ||
                    campaignId == Guid.Empty || operationId == Guid.Empty || stageId == Guid.Empty)
                    return false;
                reservation = parsed;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static CheckpointPublicationReservation DecodeInitialForProposal(
            CheckpointPublicationReservation source, byte[] bytes)
            => new CheckpointPublicationReservation(source.CampaignId, source.OperationId,
                source.StageId, source.LineageKind, source.SelectedParent,
                source.ObservedSourceHead, source.IdentityComplete,
                source.GetKnownCampaignIds(), bytes);

        private static bool SameProposal(CheckpointPublicationReservation existing,
            Guid campaignId, Guid operationId, Guid stageId, CampaignLineageKind kind,
            CampaignRevisionReference selectedParent,
            CampaignRevisionReference observedSourceHead)
            => existing != null && existing.CampaignId == campaignId &&
                existing.OperationId == operationId && existing.StageId == stageId &&
                existing.LineageKind == kind &&
                EqualsReference(existing.SelectedParent, selectedParent) &&
                EqualsReference(existing.ObservedSourceHead, observedSourceHead);

        private static byte[] EncodeFinal(CheckpointPublicationReservation reservation,
            CampaignRevisionReference reference)
        {
            if (!CampaignLineageCodec.TryEncodeReference(reference, out byte[] encodedReference, out _))
                throw new InvalidDataException("A final reservation requires an exact revision reference.");
            byte[] initial = reservation.GetEncodedInitial();
            byte[] initialHash;
            using (var sha = SHA256.Create()) initialHash = sha.ComputeHash(initial);
            var result = new byte[4 + 1 + 16 + 32 + encodedReference.Length];
            Buffer.BlockCopy(FinalMagic, 0, result, 0, 4);
            result[4] = Version;
            int offset = 5;
            WriteGuid(result, ref offset, reservation.OperationId);
            Buffer.BlockCopy(initialHash, 0, result, offset, initialHash.Length);
            offset += initialHash.Length;
            Buffer.BlockCopy(encodedReference, 0, result, offset, encodedReference.Length);
            return result;
        }

        private static bool TryInstallImmutable(ICheckpointPublicationFiles files,
            string canonicalPath, byte[] bytes, out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.StorageFailure;
            if (EntryExists(files, canonicalPath))
            {
                if (!FileBytesEqual(files, canonicalPath, bytes))
                {
                    failure = CheckpointPublicationFailure.ReservationConflict;
                    return false;
                }
                return TryReaffirm(files, canonicalPath, bytes);
            }
            string temporary = canonicalPath + ".tmp-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(bytes, 0, bytes.Length);
                    files.FlushToDisk(stream);
                }
                if (!FileBytesEqual(files, temporary, bytes)) return false;
                files.Move(temporary, canonicalPath);
                return FileBytesEqual(files, canonicalPath, bytes);
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        private static bool TryReaffirm(ICheckpointPublicationFiles files, string canonicalPath,
            byte[] expected)
        {
            string temporary = canonicalPath + ".reaffirm-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!FileBytesEqual(files, temporary, expected) ||
                    !FileBytesEqual(files, canonicalPath, expected)) return false;
                files.Replace(temporary, canonicalPath);
                return FileBytesEqual(files, canonicalPath, expected);
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files, string path,
            int maximumLength, out byte[] payload)
        {
            payload = null;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                long length = new FileInfo(path).Length;
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0 || length < 1 || length > maximumLength) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var bytes = new byte[(int)length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0 || read > bytes.Length - offset) return false;
                        offset += read;
                    }
                    if (stream.ReadByte() != -1) return false;
                    payload = bytes;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool FileBytesEqual(ICheckpointPublicationFiles files, string path,
            byte[] expected)
        {
            if (!TryReadBounded(files, path, Math.Max(MaximumClaimBytes, expected.Length),
                    out byte[] actual)) return false;
            return BytesEqual(actual, expected);
        }

        private static bool EntryExists(ICheckpointPublicationFiles files, string path)
            => files.FileExists(path) || files.DirectoryExists(path);

        private static bool EnsureManagedDirectory(ICheckpointPublicationFiles files, string path)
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
            catch (Exception) { return false; }
        }

        private static bool TryInstallProtectedId(ICheckpointPublicationFiles files,
            string path, Guid id, out CheckpointPublicationFailure failure)
            => TryInstallImmutable(files, path, ProtectedIdBytes(id), out failure);

        private static byte[] ProtectedIdBytes(Guid id)
        {
            var bytes = new byte[4 + 1 + 16];
            Buffer.BlockCopy(ProtectedMagic, 0, bytes, 0, 4);
            bytes[4] = Version;
            Buffer.BlockCopy(id.ToByteArray(), 0, bytes, 5, 16);
            return bytes;
        }

        private static byte[] ReadyBytes()
        {
            var bytes = new byte[5];
            Buffer.BlockCopy(ReadyMagic, 0, bytes, 0, 4);
            bytes[4] = Version;
            return bytes;
        }

        private static byte[] ImportRequiredBytes()
        {
            var bytes = new byte[5];
            Buffer.BlockCopy(ImportRequiredMagic, 0, bytes, 0, 4);
            bytes[4] = Version;
            return bytes;
        }

        private static byte[] CompleteBytes(Guid operationId, byte[] initial)
        {
            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(initial);
            var bytes = new byte[4 + 1 + 16 + hash.Length];
            Buffer.BlockCopy(CompleteMagic, 0, bytes, 0, 4);
            bytes[4] = Version;
            Buffer.BlockCopy(operationId.ToByteArray(), 0, bytes, 5, 16);
            Buffer.BlockCopy(hash, 0, bytes, 21, hash.Length);
            return bytes;
        }

        private static Guid[] AddCampaignId(Guid[] source, Guid target)
        {
            for (int i = 0; i < source.Length; i++) if (source[i] == target) return null;
            var result = new Guid[source.Length + 1];
            Array.Copy(source, result, source.Length);
            result[result.Length - 1] = target;
            Array.Sort(result, CompareGuidOrdinal);
            return result;
        }

        private static int CompareGuidOrdinal(Guid left, Guid right)
            => string.CompareOrdinal(left.ToString("N"), right.ToString("N"));

        private static bool EqualsReference(CampaignRevisionReference left,
            CampaignRevisionReference right)
            => left == null ? right == null : left.Equals(right);

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static void WriteGuid(byte[] bytes, ref int offset, Guid value)
        {
            byte[] guid = value.ToByteArray();
            Buffer.BlockCopy(guid, 0, bytes, offset, guid.Length);
            offset += guid.Length;
        }

        private static Guid ReadGuid(byte[] bytes, ref int offset)
        {
            var guid = new byte[16];
            Buffer.BlockCopy(bytes, offset, guid, 0, guid.Length);
            offset += guid.Length;
            return new Guid(guid);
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

        private static CampaignRevisionReference ReadReference(byte[] bytes, ref int offset,
            byte present)
        {
            var encoded = new byte[CampaignLineageCodec.ReferenceSize];
            Buffer.BlockCopy(bytes, offset, encoded, 0, encoded.Length);
            offset += encoded.Length;
            if (present == 0)
            {
                for (int i = 0; i < encoded.Length; i++) if (encoded[i] != 0) return null;
                return null;
            }
            if (!CampaignLineageCodec.TryDecodeReference(encoded,
                    out CampaignRevisionReference reference, out _)) throw new InvalidDataException();
            return reference;
        }

        private static string OperationPath(string directory, Guid operationId)
            => Path.Combine(directory, "operation-" + operationId.ToString("N") + ".claim");
        private static string StagePath(string directory, Guid stageId)
            => Path.Combine(directory, "stage-" + stageId.ToString("N") + ".claim");
        private static string CampaignPath(string directory, Guid campaignId)
            => Path.Combine(directory, "campaign-" + campaignId.ToString("N") + ".claim");
        private static string ProtectedIdPath(string directory, Guid campaignId)
            => Path.Combine(directory, "protected-" + campaignId.ToString("N") + ".claim");
        private static string PendingPath(string pendingDirectory, Guid operationId)
            => Path.Combine(pendingDirectory, "operation-" + operationId.ToString("N") + ".claim");
        private static string CompletePath(string directory, Guid operationId)
            => Path.Combine(directory, "complete-" + operationId.ToString("N") + ".claim");
        private static string FinalPath(string directory, Guid operationId)
            => Path.Combine(directory, "final-" + operationId.ToString("N") + ".claim");
        private static string ReadyPath(string directory)
            => Path.Combine(directory, "identity-registry.v1");
        private static string ImportRequiredPath(string directory)
            => Path.Combine(directory, "legacy-import-required.v1");
        private static string HistoryCampaignPath(string rootPath, Guid campaignId)
            => Path.Combine(Path.Combine(rootPath, CheckpointHistoryStore.ManagedDirectoryName),
                campaignId.ToString("N"));
        private static string IndexCampaignPath(string rootPath, Guid campaignId)
            => Path.Combine(Path.Combine(rootPath, CheckpointRevisionIndexStore.ManagedDirectoryName),
                campaignId.ToString("N"));

        private static void TryDeleteQuiet(ICheckpointPublicationFiles files, string path)
        {
            try { if (files.FileExists(path)) files.Delete(path); }
            catch (Exception) { }
        }
    }
}
