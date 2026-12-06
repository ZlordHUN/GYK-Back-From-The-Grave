using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Produces one actual FreshEnrollmentBase H1 from an exact native payload
    /// capture and a privately admitted host profile, then stages, binds,
    /// publishes, resolves an uncertain exact transaction, and reopens the
    /// committed result. This is storage custody only; H1 is not playable.
    /// </summary>
    internal static class NativeBootstrapH1Publication
    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        internal static Action<string> StageCallbackForTest;
        internal static void StageForTest(string stage) =>
            TestStage(stage);

        private static void TestStage(string stage)
        {
            Console.WriteLine("[H1-test] " + stage);
            StageCallbackForTest?.Invoke(stage);
        }
#else
        // Product build: each stage names the loading phase it belongs to
        // and, through the diagnostics sink wired at startup, its name and the
        // time since the previous stage. The portable suites leave both sinks
        // null and observe nothing.
        internal static Func<bool> StageProgressEnabled;
        internal static Action<string> StageProgress;
        internal static Action<string> StagePhase;
        [ThreadStatic] private static long previousStageTimestamp;

        /// <summary>Wires the stage sinks. Only the product calls this, at startup.</summary>
        internal static void InitializeStageProgress(Func<bool> enabled,
            Action<string> progress, Action<string> phase)
        {
            StageProgressEnabled = enabled;
            StageProgress = progress;
            StagePhase = phase;
        }

        internal static void StageForTest(string stage)
        {
            // Every H1 stage writes the world checkpoint.
            try { StagePhase?.Invoke("Writing The World Checkpoint"); }
            catch (Exception) { }
            // Diagnostics must never refuse or fail the publication.
            try
            {
                if (StageProgress == null ||
                    StageProgressEnabled?.Invoke() != true)
                    return;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                long previous = previousStageTimestamp;
                previousStageTimestamp = now;
                StageProgress("H1 publication stage '" + stage + "': " +
                    (previous == 0L ? "first stage"
                        : "+" + (now - previous) * 1000L /
                            System.Diagnostics.Stopwatch.Frequency +
                            "ms since the previous stage"));
            }
            catch (Exception) { }
        }
#endif

        internal static bool TryPublish(NativeBootstrapH1Namespace ownedNamespace,
            CheckpointPublicationReservation reservation,
            byte[] exactInitialNativeFrame, ushort nativeInfoFormatVersion,
            byte[] exactNativeInfoBytes, string frozenSlotName,
            NativeBootstrapH1FreshProfileAdmission profile,
            object exactAttempt, object exactPayloadOwner,
            IReadOnlyList<ulong> frozenAcceptedRoster, ulong hostSteamId,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            Func<bool> claimReadFence, CheckpointRootDigestSet rootDigests,
            out NativeBootstrapH1PublicationReceipt receipt,
            out string refusal)
        {
            receipt = null;
            refusal = "native bootstrap H1 publication was refused";
            if (ownedNamespace == null || reservation == null || rootDigests == null ||
                exactInitialNativeFrame == null || exactInitialNativeFrame.Length == 0 ||
                nativeInfoFormatVersion != 2 || exactNativeInfoBytes == null ||
                exactNativeInfoBytes.Length == 0 || string.IsNullOrWhiteSpace(frozenSlotName) ||
                profile == null || profile.OwnerSteamId != hostSteamId || hostSteamId == 0UL ||
                frozenAcceptedRoster == null || frozenAcceptedRoster.Count < 1 ||
                frozenAcceptedRoster.Count > 4 ||
                !profile.IsBoundTo(exactAttempt, exactPayloadOwner) ||
                underlyingFiles == null || liveOwnerFence == null ||
                claimReadFence == null ||
                ownedNamespace.CampaignId == Guid.Empty ||
                reservation.CampaignId != ownedNamespace.CampaignId ||
                reservation.OperationId != ownedNamespace.OperationId ||
                reservation.StageId != ownedNamespace.StageId ||
                reservation.LineageKind != CampaignLineageKind.NewCampaign ||
                !SameRoster(ownedNamespace, frozenAcceptedRoster, hostSteamId) ||
                !SafeSlotName(frozenSlotName))
                return false;

            var operationFence = new NativeBootstrapH1OperationFence(ownedNamespace,
                liveOwnerFence, claimReadFence, underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                operationFence.IsCurrent);
            try
            {
                StageForTest("publish entered");
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(
                           operationFence.IsCurrent))
                {
                    StageForTest("preflight live fence");
                    if (!operationFence.IsLiveCurrent()) return Refuse("the exact native owner was not current at the H1 publication boundary", out refusal);

                    byte[] capsule = profile.CopyCapsule();
                    byte[] nativeData = (byte[])exactInitialNativeFrame.Clone();
                    byte[] nativeInfo = (byte[])exactNativeInfoBytes.Clone();
                    if (!TryCreateLineage(ownedNamespace.CampaignId,
                            out CampaignLineage lineage) ||
                        !TryCreateComponents(lineage, nativeData, nativeInfo,
                            nativeInfoFormatVersion, frozenSlotName, profile,
                            ownedNamespace.BootstrapId, frozenAcceptedRoster,
                            hostSteamId, rootDigests, out CheckpointManifest manifest,
                            out Dictionary<CheckpointComponentKind, byte[]> components,
                            out CheckpointCharacterReference character,
                            out refusal) ||
                        !operationFence.IsLiveCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "H1 content no longer matched its exact owner" : refusal,
                            out refusal);

                    StageForTest("stage candidate");
                    if (!CheckpointStagingStore.TryStage(ownedNamespace.StoreRoot,
                            ownedNamespace.StageId, manifest,
                            component => OpenComponent(components, component),
                            (ICheckpointStagingFiles)fencedFiles,
                            out CheckpointStagedCandidate candidate,
                            out CheckpointStagingFailure stageFailure) || candidate == null)
                        return Refuse("the exact H1 candidate could not be staged: " + stageFailure,
                            out refusal);

                    using (candidate)
                    {
                        StageForTest("bind candidate");
                        CheckpointPublicationFailure bindFailure =
                            CheckpointPublicationFailure.StorageFailure;
                        if (!operationFence.IsLiveCurrent() ||
                            !CheckpointPublicationStore.TryBindCandidate(
                                ownedNamespace.StoreRoot, reservation, candidate,
                                fencedFiles, out bindFailure))
                            return Refuse("the exact H1 candidate could not be bound: " + bindFailure,
                                out refusal);

                        CampaignRevisionReference committed = null;
                        CheckpointPublicationFailure publishFailure =
                            CheckpointPublicationFailure.StorageFailure;
                        StageForTest("publish candidate");
                        bool published = operationFence.IsLiveCurrent() &&
                            CheckpointPublicationStore.TryPublish(ownedNamespace.StoreRoot,
                                candidate, null, null, new[] { hostSteamId },
                                new[] { character }, ownedNamespace.OperationId,
                                fencedFiles, out committed, out publishFailure);

                        if (!published || committed == null ||
                            !operationFence.IsLiveCurrent())
                        {
                            StageForTest("recover candidate");
                            operationFence.EnableExactRecovery(candidate.Reference);
                            CheckpointRecoveryOutcome recovery = CheckpointRecoveryOutcome.Ambiguous;
                            CampaignRevisionReference recoveredHead = null;
                            CheckpointPublicationFailure recoveryFailure =
                                CheckpointPublicationFailure.StorageFailure;
                            if (!operationFence.IsRecoveryCurrent() ||
                                !CheckpointPublicationStore.TryRecover(
                                    ownedNamespace.StoreRoot, ownedNamespace.CampaignId,
                                    fencedFiles, out recovery, out recoveredHead,
                                    out recoveryFailure) ||
                                recoveredHead == null ||
                                !recoveredHead.Equals(candidate.Reference))
                            {
                                refusal = "H1 publication remained uncertain; exact recovery did not prove its candidate";
                                GC.KeepAlive(publishFailure);
                                GC.KeepAlive(recoveryFailure);
                                GC.KeepAlive(recovery);
                                return false;
                            }
                            committed = recoveredHead;
                        }

                        CheckpointCommittedSnapshot reopened = null;
                        CheckpointPublicationFailure openFailure =
                            CheckpointPublicationFailure.StorageFailure;
                        StageForTest("reopen committed revision");
                        if (!committed.Equals(candidate.Reference) ||
                            !operationFence.CanReadCommitted(candidate.Reference) ||
                            !CheckpointPublicationStore.TryOpenCommitted(
                                ownedNamespace.StoreRoot, committed, fencedFiles,
                                out reopened, out openFailure) || reopened == null)
                        {
                            refusal = "the exact committed H1 could not be reopened";
                            GC.KeepAlive(openFailure);
                            return false;
                        }

                        CheckpointLocalCommitAnchorStore.ReopenedAnchor anchor = null;
                        try
                        {
                            StageForTest("reopen local genesis anchor");
                            if (!CheckpointLocalCommitAnchorStore.TryReopen(
                                    ownedNamespace.CatalogRoot, ownedNamespace.StoreId,
                                    committed, fencedFiles, out anchor) || anchor == null ||
                                anchor.StoreId != ownedNamespace.StoreId ||
                                !anchor.Reference.Equals(committed) ||
                                !operationFence.CanReadCommitted(committed))
                            {
                                reopened.Dispose();
                                refusal = "the exact H1 local genesis anchor and enrollment seed could not be reopened";
                                return false;
                            }
                            receipt = new NativeBootstrapH1PublicationReceipt(
                                ownedNamespace.StoreId, committed, reopened, anchor);
                            reopened = null;
                        }
                        finally { reopened?.Dispose(); }
                    }
                }
                refusal = string.Empty;
                StageForTest("publish complete");
                return true;
            }
            catch (Exception ex)
            {
                refusal = "native bootstrap H1 storage failed: " + ex.GetType().Name;
                return false;
            }
        }

        private static bool TryCreateLineage(Guid campaignId, out CampaignLineage lineage)
        {
            return CampaignLineage.TryBegin(campaignId, out lineage, out _);
        }

        private static bool TryCreateComponents(CampaignLineage lineage,
            byte[] nativeData, byte[] nativeInfo, ushort infoFormat,
            string slotName, NativeBootstrapH1FreshProfileAdmission profile,
            Guid bootstrapId, IReadOnlyList<ulong> acceptedRoster, ulong hostSteamId,
            CheckpointRootDigestSet rootDigests, out CheckpointManifest manifest,
            out Dictionary<CheckpointComponentKind, byte[]> components,
            out CheckpointCharacterReference character, out string refusal)
        {
            manifest = null;
            components = null;
            character = null;
            refusal = "the exact FreshEnrollmentBase H1 components were not admitted";
            try
            {
                if (lineage == null || lineage.Kind != CampaignLineageKind.NewCampaign ||
                    lineage.Revision != 1UL || profile == null || profile.OwnerSteamId != hostSteamId ||
                    bootstrapId == Guid.Empty || acceptedRoster == null ||
                    !CheckpointBlobReference.TryCreate(1, (ulong)nativeData.Length,
                        Hash(nativeData), out CheckpointBlobReference nativeDataReference, out _) ||
                    !CheckpointBlobReference.TryCreate(infoFormat, (ulong)nativeInfo.Length,
                        Hash(nativeInfo), out CheckpointBlobReference nativeInfoReference, out _))
                    return false;

                string savedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var positionRows = new List<CheckpointCharacterPosition>(1)
                {
                    new CheckpointCharacterPosition(hostSteamId, true,
                        profile.X, profile.Y, profile.Z)
                };
                if (!CheckpointCharacterPositionsCodec.TryEncode(slotName, savedAtUtc,
                        positionRows, out CheckpointCharacterPositions positions, out _) ||
                    positions == null ||
                    !CheckpointBlobReference.TryCreate(
                        CheckpointCharacterPositionsCodec.Version,
                        (ulong)positions.GetEncodedBytes().Length,
                        Hash(positions.GetEncodedBytes()),
                        out CheckpointBlobReference positionReference, out _)) return false;

                GrantEventLedger grantEvents = GrantEventLedger.CreateEmpty(lineage.CampaignId);
                ArtifactCustodyLedger artifactCustody =
                    ArtifactCustodyLedger.CreateEmptyV2(lineage.CampaignId);
                if (grantEvents.Count != 0 || artifactCustody.ArtifactCount != 0 ||
                    artifactCustody.TurnInEscrowCount != 0 ||
                    artifactCustody.RetiredProjectionCount != 0 ||
                    !CampaignObligationsBundle.TryCreate(lineage.CampaignId,
                        grantEvents, artifactCustody,
                        out CampaignObligationsBundle obligations, out _) ||
                    !CampaignObligationsCodec.TryEncode(obligations,
                        out byte[] obligationsBytes, out _) ||
                    !MutationReceipts.TryCreateBootstrap(lineage,
                        out MutationReceipts mutationReceipts, out _) ||
                    !MutationReceiptsCodec.TryEncode(mutationReceipts,
                        out byte[] mutationBytes, out _)) return false;

                byte[] capsule = profile.CopyCapsule();
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsule,
                        out CampaignCharacterRecordFrame frame, out _) ||
                    frame.EncodingVersion != CampaignCharacterRecordCodec.CapsuleV2Version ||
                    frame.SteamId != hostSteamId || frame.CharacterRevision != 1UL ||
                    frame.GrantReceipts?.Count != 0 || frame.ArtifactProjections?.Count != 0 ||
                    !frame.TryGetBlobReference(out CheckpointBlobReference characterBlob, out _))
                    return false;
                if (!CheckpointCharacterReference.TryCreate(hostSteamId, 1UL,
                        characterBlob, out character, out _)) return false;

                var purposeRoster = new ulong[acceptedRoster.Count];
                for (int i = 0; i < purposeRoster.Length; i++)
                    purposeRoster[i] = acceptedRoster[i];
                if (!CheckpointBlobReference.TryCreate(CampaignObligationsCodec.Version,
                        (ulong)obligationsBytes.Length, Hash(obligationsBytes),
                        out CheckpointBlobReference obligationsReference, out _) ||
                    !CheckpointBlobReference.TryCreate(MutationReceiptsCodec.Version,
                        (ulong)mutationBytes.Length, Hash(mutationBytes),
                        out CheckpointBlobReference mutationReference, out _) ||
                    !CheckpointBootstrapPurpose.TryCreate(
                        CheckpointBootstrapPhase.FreshEnrollmentBase, bootstrapId,
                        hostSteamId, purposeRoster,
                        out CheckpointBootstrapPurpose purpose, out _) ||
                    !CheckpointManifest.TryCreateWithRootDigests(lineage,
                        nativeDataReference, nativeInfoReference, positionReference,
                        obligationsReference, mutationReference, new[] { character },
                        new[] { hostSteamId }, 1UL,
                        Array.Empty<CheckpointHistoryNode>(), purpose, rootDigests,
                        out manifest, out _)) return false;

                components = new Dictionary<CheckpointComponentKind, byte[]>
                {
                    [CheckpointComponentKind.NativeData] = (byte[])nativeData.Clone(),
                    [CheckpointComponentKind.NativeInfo] = (byte[])nativeInfo.Clone(),
                    [CheckpointComponentKind.NativePositions] = positions.GetEncodedBytes(),
                    [CheckpointComponentKind.GrantLedger] = obligationsBytes,
                    [CheckpointComponentKind.MutationReceipts] = mutationBytes
                };
                components[CheckpointComponentKind.CharacterState] = capsule;
                Dictionary<CheckpointComponentKind, byte[]> ownedComponents = components;
                return CheckpointContentVerifier.TryVerify(manifest,
                    component => OpenComponent(ownedComponents, component),
                    out _, out _);
            }
            catch (Exception) { return false; }
        }

        private static Stream OpenComponent(
            IDictionary<CheckpointComponentKind, byte[]> components,
            CheckpointComponentReference component)
        {
            if (components == null || component == null ||
                !components.TryGetValue(component.Kind, out byte[] payload) || payload == null)
                return null;
            return new MemoryStream((byte[])payload.Clone(), false);
        }

        private static bool SameRoster(NativeBootstrapH1Namespace ownedNamespace,
            IReadOnlyList<ulong> roster, ulong host)
        {
            try
            {
                return ownedNamespace.MatchesRoster(roster, host);
            }
            catch (Exception) { return false; }
        }

        private static bool SafeSlotName(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length >
                CheckpointCharacterPositionsCodec.MaximumSlotLength ||
                value == "." || value == ".." || value.IndexOf('/') >= 0 ||
                value.IndexOf('\\') >= 0 || value.IndexOf(':') >= 0 ||
                value.IndexOf('\0') >= 0) return false;
            foreach (char ch in value)
                if (char.IsControl(ch)) return false;
            try { return new UTF8Encoding(false, true).GetByteCount(value) <= 512; }
            catch (Exception) { return false; }
        }

        private static byte[] Hash(byte[] value)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }
    }

    internal sealed class NativeBootstrapH1PublicationReceipt : IDisposable
    {
        private CheckpointCommittedSnapshot snapshot;

        internal NativeBootstrapH1PublicationReceipt(Guid storeId,
            CampaignRevisionReference reference,
            CheckpointCommittedSnapshot ownedSnapshot,
            CheckpointLocalCommitAnchorStore.ReopenedAnchor ownedAnchor)
        {
            StoreId = storeId;
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            snapshot = ownedSnapshot ?? throw new ArgumentNullException(nameof(ownedSnapshot));
            Anchor = ownedAnchor ?? throw new ArgumentNullException(nameof(ownedAnchor));
        }

        internal Guid StoreId { get; }
        internal CampaignRevisionReference Reference { get; }
        internal CheckpointLocalCommitAnchorStore.ReopenedAnchor Anchor { get; }
        internal CheckpointCommittedSnapshot Snapshot => snapshot;

        public void Dispose()
        {
            CheckpointCommittedSnapshot owned = snapshot;
            snapshot = null;
            try { owned?.Dispose(); }
            catch (Exception)
            {
                // Receipt retirement is unconditional cleanup. The snapshot
                // invalidates its candidate before closing; a post-close H1
                // fence may reject because the Attempt is already retired.
                // Keep its durable reference and anchor, and never let that
                // fence interrupt the coordinator's remaining retirement.
            }
        }
    }

    internal sealed class NativeBootstrapH1OperationFence
    {
        internal static long IsLiveCurrentCallCount;
        internal static long IsLiveCurrentElapsedTicks;

        private readonly NativeBootstrapH1Namespace h1Namespace;
        private readonly Func<bool> liveFence;
        private readonly Func<bool> claimReadFence;
        private readonly ICheckpointPublicationFiles files;
        private CampaignRevisionReference recoveryReference;
        private bool recoveryEnabled;

        internal NativeBootstrapH1OperationFence(NativeBootstrapH1Namespace ownedNamespace,
            Func<bool> ownedLiveFence, Func<bool> ownedClaimReadFence,
            ICheckpointPublicationFiles ownedFiles)
        {
            h1Namespace = ownedNamespace;
            liveFence = ownedLiveFence;
            claimReadFence = ownedClaimReadFence;
            files = ownedFiles;
        }

        internal bool IsCurrent()
        {
            // Once the native owner is revoked, only the exact immutable
            // transaction may continue. A still-live Attempt is not permission
            // to let generic recovery consume a substituted same-campaign journal.
            if (recoveryEnabled) return IsRecoveryCurrent();
            if (IsLiveCurrent()) return true;
            return false;
        }

        internal bool IsLiveCurrent()
        {
            long startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (liveFence == null || h1Namespace == null || files == null ||
                    !liveFence()) return false;
                // The claim is read once through the raw, non-recursive
                // evidence files, exactly as recovery reads it. Until now every
                // stream operation of that read paid its own claim fence
                // (fifteen evaluations per check); the claim fence now answers
                // once for the whole read and the live fence has the last word.
                if (!h1Namespace.IsExactClaim(files)) return false;
                if (!(claimReadFence ?? liveFence)()) return false;
                return liveFence();
            }
            catch (Exception) { return false; }
            finally
            {
                System.Threading.Interlocked.Increment(ref IsLiveCurrentCallCount);
                System.Threading.Interlocked.Add(ref IsLiveCurrentElapsedTicks,
                    System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp);
            }
        }

        internal void EnableExactRecovery(CampaignRevisionReference reference)
        {
            recoveryReference = reference;
            recoveryEnabled = reference != null &&
                reference.CampaignId == h1Namespace?.CampaignId;
        }

        internal bool IsRecoveryCurrent()
        {
            if (!recoveryEnabled || h1Namespace == null || files == null ||
                recoveryReference == null) return false;
            try
            {
                // Repeat the raw, non-recursive evidence read around the claim
                // read. Each publication callback is followed by another full
                // exact check before generic recovery can continue. These reads
                // deliberately bypass FencedFiles to avoid recursive recovery
                // checks while inspecting the journal itself.
                return h1Namespace.IsExactClaim(files) &&
                    IsExactRecoveryTransactionPresent() &&
                    h1Namespace.IsExactClaim(files) &&
                    IsExactRecoveryTransactionPresent();
            }
            catch (Exception) { return false; }
        }

        private bool IsExactRecoveryTransactionPresent()
        {
            string journalPath = CheckpointPublicationStore.JournalPath(
                h1Namespace.StoreRoot, h1Namespace.CampaignId);
            if (files.DirectoryExists(journalPath)) return false;
            if (files.FileExists(journalPath))
            {
                byte[] bytes;
                using (Stream stream = files.OpenRead(journalPath))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length < 5 ||
                        stream.Length > CheckpointPublicationJournal.MaxEncodedSize)
                        return false;
                    bytes = new byte[(int)stream.Length];
                    ReadExactly(stream, bytes);
                }
                return CheckpointPublicationJournal.TryDecode(bytes,
                        out CheckpointPublicationJournal journal, out _) &&
                    journal.OperationId == h1Namespace.OperationId &&
                    journal.StageId == h1Namespace.StageId &&
                    journal.ExpectedParent == null && !journal.IsFork &&
                    journal.ObservedSourceHead == null &&
                    journal.Candidate.Equals(recoveryReference);
            }

            return CheckpointPublicationStore.TryReadHead(h1Namespace.StoreRoot,
                       h1Namespace.CampaignId,
                       out CampaignRevisionReference head, out _) &&
                head != null && head.Equals(recoveryReference);
        }

        internal bool CanReadCommitted(CampaignRevisionReference reference)
        {
            if (reference == null || !reference.Equals(recoveryReference) && recoveryEnabled)
                return false;
            return recoveryEnabled ? IsRecoveryCurrent() : IsLiveCurrent();
        }

        private static void ReadExactly(Stream stream, byte[] bytes)
        {
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
        }
    }
}
