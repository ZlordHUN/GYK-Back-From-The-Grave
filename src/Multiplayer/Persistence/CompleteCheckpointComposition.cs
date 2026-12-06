using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Why a complete checkpoint candidate was refused.</summary>
    internal enum CompleteCheckpointFailure : byte
    {
        None,
        InvalidLineage,
        InvalidParent,
        GrantTipMismatch,
        InvalidObligations,
        InvalidReceipts,
        InvalidComponent,
        InvalidCharacter,
        InvalidRoster,
        MissingRetainedCharacter,
        InvalidHistory,
        ManifestRefused,
        InvalidRootDigests
    }

    /// <summary>
    /// One exact component body with the format version its producer declared.
    /// The reference is computed here from the retained copy, so a caller cannot
    /// substitute different bytes between composition and staging.
    /// </summary>
    internal sealed class CompleteCheckpointBlob
    {
        private readonly byte[] bytes;

        private CompleteCheckpointBlob(CheckpointBlobReference reference, byte[] ownedBytes)
        {
            Reference = reference;
            bytes = ownedBytes;
        }

        internal CheckpointBlobReference Reference { get; }

        internal byte[] CopyBytes() => (byte[])bytes.Clone();

        internal static bool TryCreate(ushort formatVersion, byte[] bytes,
            out CompleteCheckpointBlob blob, out CompleteCheckpointFailure failure)
        {
            blob = null;
            failure = CompleteCheckpointFailure.InvalidComponent;
            if (formatVersion == 0 || bytes == null || bytes.Length == 0) return false;
            byte[] ownedBytes;
            try { ownedBytes = (byte[])bytes.Clone(); }
            catch (Exception) { return false; }
            byte[] digest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    digest = algorithm.ComputeHash(ownedBytes);
            }
            catch (Exception)
            {
                return false;
            }
            if (!CheckpointBlobReference.TryCreate(formatVersion, (ulong)ownedBytes.Length,
                    digest, out CheckpointBlobReference reference, out _))
                return false;
            blob = new CompleteCheckpointBlob(reference, ownedBytes);
            failure = CompleteCheckpointFailure.None;
            return true;
        }
    }

    /// <summary>
    /// One exact encoded character-record frame. The factory decodes the frame,
    /// requires its own owner and revision, and derives the manifest reference
    /// from the retained bytes; composition never reuses a caller-supplied
    /// descriptor.
    /// </summary>
    internal sealed class CompleteCheckpointCharacterRecord
    {
        private readonly byte[] bytes;

        private CompleteCheckpointCharacterRecord(CheckpointCharacterReference reference,
            byte[] ownedBytes)
        {
            Reference = reference;
            bytes = ownedBytes;
        }

        internal CheckpointCharacterReference Reference { get; }
        internal ulong SteamId => Reference.SteamId;
        internal ulong Revision => Reference.Revision;
        internal byte[] CopyBytes() => (byte[])bytes.Clone();

        internal static bool TryCreate(byte[] encodedRecord,
            out CompleteCheckpointCharacterRecord record,
            out CompleteCheckpointFailure failure)
        {
            record = null;
            failure = CompleteCheckpointFailure.InvalidCharacter;
            if (encodedRecord == null || encodedRecord.Length == 0) return false;
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(encodedRecord,
                    out CampaignCharacterRecordFrame frame, out _) ||
                frame == null)
                return false;
            if (!CampaignCharacterRecordCodec.TryGetBlobReference(frame,
                    out CheckpointBlobReference blob, out _) ||
                blob == null)
                return false;
            if (!CheckpointCharacterReference.TryCreate(frame.SteamId,
                    frame.CharacterRevision, blob,
                    out CheckpointCharacterReference reference, out _) ||
                reference == null)
                return false;
            record = new CompleteCheckpointCharacterRecord(reference,
                frame.GetEncodedBytes());
            failure = CompleteCheckpointFailure.None;
            return true;
        }
    }

    /// <summary>
    /// One composition-checked complete checkpoint candidate: the manifest that
    /// names the bytes, the exact component bodies it owns, and its prospective
    /// revision reference. Opaque payloads have not received native semantic or
    /// session-authority admission. Staging and publication remain separate,
    /// explicit steps.
    /// </summary>
    internal sealed class CompleteCheckpointCandidate : IDisposable
    {
        private readonly object gate = new object();
        private readonly CompleteCheckpointBlob[] globals;
        private readonly CompleteCheckpointCharacterRecord[] characters;
        private readonly ulong[] activeRoster;
        private bool disposed;

        internal CompleteCheckpointCandidate(CampaignLineage lineage,
            CampaignGrantTip grantTip, CheckpointManifest manifest,
            CampaignRevisionReference reference, CompleteCheckpointBlob[] ownedGlobals,
            CompleteCheckpointCharacterRecord[] ownedCharacters, ulong[] ownedActiveRoster)
        {
            Lineage = lineage;
            GrantTip = grantTip;
            Manifest = manifest;
            Reference = reference;
            globals = ownedGlobals;
            characters = ownedCharacters;
            activeRoster = ownedActiveRoster;
        }

        internal CampaignLineage Lineage { get; }
        internal CampaignRevisionReference Parent => Lineage.Parent;
        internal CheckpointManifest Manifest { get; }
        internal CampaignRevisionReference Reference { get; }

        /// <summary>
        /// The exact grant tip this candidate installs. Null only for a new
        /// campaign, which carries no prior pending appends.
        /// </summary>
        internal CampaignGrantTip GrantTip { get; }

        internal IList<ulong> CopyActiveRoster() => (ulong[])activeRoster.Clone();

        /// <summary>
        /// The prepared records for exactly the frozen active roster. Absent
        /// characters stay in the manifest but are never presented as prepared
        /// active records to the publication selection contract.
        /// </summary>
        internal IList<CheckpointCharacterReference> CopyPreparedActiveCharacters()
        {
            var prepared = new List<CheckpointCharacterReference>(activeRoster.Length);
            for (int i = 0; i < activeRoster.Length; i++)
            {
                for (int j = 0; j < characters.Length; j++)
                {
                    if (characters[j].SteamId != activeRoster[i]) continue;
                    prepared.Add(characters[j].Reference);
                    break;
                }
            }
            return prepared;
        }

        internal Stream OpenComponent(CheckpointComponentReference component)
        {
            lock (gate)
            {
                if (disposed)
                    throw new ObjectDisposedException(nameof(CompleteCheckpointCandidate));
                if (component == null || !TryResolveBytes(component, out byte[] bytes))
                    throw new ArgumentException(
                        "Component is not owned by this candidate.", nameof(component));
                return new MemoryStream(bytes, false);
            }
        }

        private bool TryResolveBytes(CheckpointComponentReference component, out byte[] bytes)
        {
            bytes = null;
            if (component.Kind == CheckpointComponentKind.CharacterState)
            {
                for (int i = 0; i < characters.Length; i++)
                {
                    if (characters[i].SteamId != component.SteamId) continue;
                    if (!component.Blob.Equals(characters[i].Reference.State))
                        return false;
                    bytes = characters[i].CopyBytes();
                    return true;
                }
                return false;
            }
            int index = (int)component.Kind;
            if (index < 0 || index >= globals.Length || component.SteamId != 0UL)
                return false;
            if (!component.Blob.Equals(globals[index].Reference)) return false;
            bytes = globals[index].CopyBytes();
            return true;
        }

        internal bool TryStage(string root, Guid stageId,
            out CheckpointStagedCandidate staged, out CheckpointStagingFailure failure)
        {
            staged = null;
            lock (gate)
            {
                if (disposed)
                {
                    failure = CheckpointStagingFailure.InvalidManifest;
                    return false;
                }
            }
            if (CheckpointStagingStore.TryStage(root, stageId, Manifest,
                    OpenComponent, out staged, out failure)) return true;

            // A reserved operation can be retried after the stage was durably
            // installed but before candidate binding or head publication. Reopen
            // only that exact stage ID, and accept it only after the normal
            // container verifier proves the candidate reference and every body.
            if (failure == CheckpointStagingFailure.StageAlreadyExists &&
                CheckpointStagingStore.TryRecover(root, stageId, Reference,
                    out staged, out failure)) return true;
            return false;
        }

        /// <summary>
        /// The exact complete-container length staging would write: the stage
        /// header, the canonical manifest payload and every declared component.
        /// This is a measurement, not a commitment or availability claim.
        /// </summary>
        internal bool TryMeasureContainer(out long containerBytes)
        {
            containerBytes = 0L;
            lock (gate)
            {
                if (disposed) return false;
            }
            if (!CheckpointManifestCodec.TryEncode(Manifest, out byte[] manifestBytes,
                    out _) ||
                manifestBytes == null) return false;
            try
            {
                long total = CheckpointStagingStore.HeaderBytes + manifestBytes.Length;
                for (int i = 0; i < globals.Length; i++)
                    total = checked(total + (long)globals[i].Reference.ByteLength);
                for (int i = 0; i < characters.Length; i++)
                    total = checked(total +
                        (long)characters[i].Reference.State.ByteLength);
                containerBytes = total;
                return true;
            }
            catch (Exception)
            {
                containerBytes = 0L;
                return false;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
            }
        }
    }

    /// <summary>
    /// Composes one complete checkpoint candidate from already validated pieces.
    /// <para>
    /// A continuation must install the exact obligations successor of the grant
    /// tip admitted for its parent and close the mutation interval over the same
    /// parent. A fork must derive its obligations from the tip's fork copy. A new
    /// campaign has no tip and carries an explicit obligations bundle instead.
    /// </para>
    /// <para>
    /// The active roster, each character frame, and absent-character carry-forward
    /// are checked against the exact parent manifest. Nothing here captures native
    /// state, reserves identities, stages bytes, publishes a head or delivers a
    /// reward.
    /// </para>
    /// </summary>
    internal static class CompleteCheckpointComposer
    {
        internal static bool TryCompose(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, CampaignGrantTip grantTip,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
            => TryComposeInternal(lineage, exactParentManifest, grantTip, nativeData,
                nativeInfo, nativePositions, mutationReceipts, characters, activeRoster,
                false, null, out candidate, out failure);

        /// <summary>
        /// Composes a version-4 candidate (WP-11 S2) whose history frontier is derived from
        /// the exact parent manifest and whose manifest carries the native root-member digest
        /// set of the nativeData bytes. A v2 or v4 parent appends its revision; a legacy
        /// parent starts a new segment at the candidate revision; a fork resets history at
        /// revision one. A missing digest set refuses the composition.
        /// </summary>
        internal static bool TryComposeWithHistory(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, CampaignGrantTip grantTip,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster, CheckpointRootDigestSet rootDigests,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
            => TryComposeInternal(lineage, exactParentManifest, grantTip, nativeData,
                nativeInfo, nativePositions, mutationReceipts, characters, activeRoster,
                true, rootDigests, out candidate, out failure);

        private static bool TryComposeInternal(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, CampaignGrantTip grantTip,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster, bool useHistory, CheckpointRootDigestSet rootDigests,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
        {
            candidate = null;
            failure = CompleteCheckpointFailure.InvalidLineage;
            if (lineage == null || lineage.Kind == CampaignLineageKind.NewCampaign ||
                lineage.Parent == null || grantTip == null)
            {
                failure = grantTip == null
                    ? CompleteCheckpointFailure.GrantTipMismatch
                    : CompleteCheckpointFailure.InvalidLineage;
                return false;
            }
            if (exactParentManifest == null ||
                !CheckpointManifestCodec.TryGetReference(exactParentManifest,
                    out CampaignRevisionReference parentReference, out _) ||
                !parentReference.Equals(lineage.Parent))
            {
                failure = CompleteCheckpointFailure.InvalidParent;
                return false;
            }
            if (!grantTip.ParentHead.Equals(lineage.Parent))
            {
                failure = CompleteCheckpointFailure.GrantTipMismatch;
                return false;
            }

            byte[] encodedObligations;
            if (lineage.Kind == CampaignLineageKind.Continue)
            {
                if (grantTip.Obligations == null ||
                    grantTip.Obligations.CampaignId != lineage.CampaignId)
                {
                    failure = CompleteCheckpointFailure.InvalidObligations;
                    return false;
                }
                if (!CampaignObligationsCodec.TryEncode(grantTip.Obligations,
                        out encodedObligations, out _))
                {
                    failure = CompleteCheckpointFailure.InvalidObligations;
                    return false;
                }
                if (!SameBytes(encodedObligations, grantTip.EncodedObligations))
                {
                    // The tip must describe exactly the obligations component the
                    // checkpoint will carry; a re-encoded equal bundle is accepted.
                    failure = CompleteCheckpointFailure.GrantTipMismatch;
                    return false;
                }
            }
            else
            {
                if (grantTip.Obligations == null ||
                    !grantTip.Obligations.TryCreateForkCopy(lineage.Parent, lineage,
                        out CampaignObligationsBundle forkObligations, out _) ||
                    !CampaignObligationsCodec.TryEncode(forkObligations,
                        out encodedObligations, out _))
                {
                    failure = CompleteCheckpointFailure.InvalidObligations;
                    return false;
                }
            }

            return TryComposeCore(lineage, exactParentManifest, grantTip,
                encodedObligations, nativeData, nativeInfo, nativePositions,
                mutationReceipts, characters, activeRoster, useHistory, rootDigests,
                out candidate, out failure);
        }

        internal static bool TryComposeGenesis(CampaignLineage lineage,
            CampaignObligationsBundle obligations,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
            => TryComposeGenesisInternal(lineage, obligations, nativeData, nativeInfo,
                nativePositions, mutationReceipts, characters, activeRoster, false, null,
                out candidate, out failure);

        internal static bool TryComposeGenesisWithHistory(CampaignLineage lineage,
            CampaignObligationsBundle obligations,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster, CheckpointRootDigestSet rootDigests,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
            => TryComposeGenesisInternal(lineage, obligations, nativeData, nativeInfo,
                nativePositions, mutationReceipts, characters, activeRoster, true, rootDigests,
                out candidate, out failure);

        private static bool TryComposeGenesisInternal(CampaignLineage lineage,
            CampaignObligationsBundle obligations,
            CompleteCheckpointBlob nativeData, CompleteCheckpointBlob nativeInfo,
            CompleteCheckpointBlob nativePositions, MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster, bool useHistory, CheckpointRootDigestSet rootDigests,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
        {
            candidate = null;
            failure = CompleteCheckpointFailure.InvalidLineage;
            if (lineage == null || lineage.Kind != CampaignLineageKind.NewCampaign ||
                lineage.Parent != null || obligations == null ||
                obligations.CampaignId != lineage.CampaignId)
            {
                failure = obligations == null
                    ? CompleteCheckpointFailure.InvalidObligations
                    : CompleteCheckpointFailure.InvalidLineage;
                return false;
            }
            if (!CampaignObligationsCodec.TryEncode(obligations,
                    out byte[] encodedObligations, out _))
            {
                failure = CompleteCheckpointFailure.InvalidObligations;
                return false;
            }
            return TryComposeCore(lineage, null, null, encodedObligations,
                nativeData, nativeInfo, nativePositions, mutationReceipts,
                characters, activeRoster, useHistory, rootDigests, out candidate, out failure);
        }

        private static bool TryComposeCore(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, CampaignGrantTip grantTip,
            byte[] encodedObligations, CompleteCheckpointBlob nativeData,
            CompleteCheckpointBlob nativeInfo, CompleteCheckpointBlob nativePositions,
            MutationReceipts mutationReceipts,
            IList<CompleteCheckpointCharacterRecord> characters,
            IList<ulong> activeRoster, bool useHistory, CheckpointRootDigestSet rootDigests,
            out CompleteCheckpointCandidate candidate,
            out CompleteCheckpointFailure failure)
        {
            candidate = null;
            if (nativeData == null || nativeInfo == null || nativePositions == null ||
                encodedObligations == null || encodedObligations.Length == 0)
            {
                failure = CompleteCheckpointFailure.InvalidComponent;
                return false;
            }
            if (!TryFreezeCharacters(characters,
                    out CompleteCheckpointCharacterRecord[] frozenCharacters,
                    out failure))
                return false;
            if (!TryFreezeRoster(activeRoster, out ulong[] frozenRoster))
            {
                failure = CompleteCheckpointFailure.InvalidRoster;
                return false;
            }
            if (!TryValidateReceipts(lineage, exactParentManifest, mutationReceipts,
                    frozenCharacters, frozenRoster, out failure))
                return false;
            if (!TryValidateCharacterTransitions(lineage, exactParentManifest,
                    mutationReceipts, frozenCharacters, frozenRoster, out failure))
                return false;
            if (!CompleteCheckpointBlob.TryCreate(CampaignObligationsCodec.Version,
                    encodedObligations, out CompleteCheckpointBlob obligationsBlob, out _))
            {
                failure = CompleteCheckpointFailure.InvalidObligations;
                return false;
            }
            if (!MutationReceiptsCodec.TryEncode(mutationReceipts,
                    out byte[] encodedReceipts, out _) ||
                !CompleteCheckpointBlob.TryCreate(MutationReceiptsCodec.Version,
                    encodedReceipts, out CompleteCheckpointBlob receiptsBlob, out _))
            {
                failure = CompleteCheckpointFailure.InvalidReceipts;
                return false;
            }

            var globals = new[]
            {
                nativeData, nativeInfo, nativePositions, obligationsBlob, receiptsBlob
            };
            var references = new CheckpointCharacterReference[frozenCharacters.Length];
            for (int i = 0; i < frozenCharacters.Length; i++)
                references[i] = frozenCharacters[i].Reference;

            if (!TryCreateManifest(lineage, exactParentManifest, globals, references,
                    frozenRoster, useHistory, rootDigests, out CheckpointManifest manifest,
                    out failure))
                return false;
            if (!CheckpointManifestCodec.TryGetReference(manifest,
                    out CampaignRevisionReference reference, out _) || reference == null)
            {
                failure = CompleteCheckpointFailure.ManifestRefused;
                return false;
            }

            candidate = new CompleteCheckpointCandidate(lineage, grantTip, manifest,
                reference, globals, frozenCharacters, frozenRoster);
            failure = CompleteCheckpointFailure.None;
            return true;
        }

        private static bool TryCreateManifest(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, CompleteCheckpointBlob[] globals,
            CheckpointCharacterReference[] references, ulong[] roster, bool useHistory,
            CheckpointRootDigestSet rootDigests,
            out CheckpointManifest manifest, out CompleteCheckpointFailure failure)
        {
            manifest = null;
            failure = CompleteCheckpointFailure.ManifestRefused;
            if (!useHistory)
            {
                // The version-1 encoding has no digest set; a set is refused, never dropped.
                if (rootDigests != null)
                {
                    failure = CompleteCheckpointFailure.InvalidRootDigests;
                    return false;
                }
                return CheckpointManifest.TryCreate(lineage, globals[0].Reference,
                        globals[1].Reference, globals[2].Reference, globals[3].Reference,
                        globals[4].Reference, references, roster,
                        out manifest, out _) && manifest != null;
            }
            if (!TryDeriveHistory(lineage, exactParentManifest,
                    out ulong historyStartRevision,
                    out CheckpointHistoryFrontier frontier))
            {
                failure = CompleteCheckpointFailure.InvalidHistory;
                return false;
            }
            var peaks = new List<CheckpointHistoryNode>(frontier.PeakCount);
            for (int i = 0; i < frontier.PeakCount; i++) peaks.Add(frontier.GetPeak(i));
            if (rootDigests == null)
            {
                failure = CompleteCheckpointFailure.InvalidRootDigests;
                return false;
            }
            if (!CheckpointManifest.TryCreateWithRootDigests(lineage, globals[0].Reference,
                    globals[1].Reference, globals[2].Reference, globals[3].Reference,
                    globals[4].Reference, references, roster, historyStartRevision,
                    peaks, null, rootDigests, out manifest, out _) || manifest == null)
            {
                failure = CompleteCheckpointFailure.InvalidHistory;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Derives the candidate frontier from the exact parent manifest. A v2
        /// parent appends its own revision; a v1 parent starts a new segment at
        /// the candidate revision; a fork or new campaign resets at revision 1.
        /// </summary>
        private static bool TryDeriveHistory(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, out ulong historyStartRevision,
            out CheckpointHistoryFrontier frontier)
        {
            historyStartRevision = 0UL;
            frontier = null;
            if (lineage == null) return false;
            if (lineage.Kind == CampaignLineageKind.Continue)
            {
                if (exactParentManifest == null) return false;
                if (exactParentManifest.HasHistory)
                {
                    if (exactParentManifest.HistoryFrontier == null ||
                        exactParentManifest.HistoryStartRevision == 0 ||
                        !exactParentManifest.HistoryFrontier.TryAppend(lineage.Parent,
                            out frontier, out _, out _) || frontier == null)
                        return false;
                    historyStartRevision = exactParentManifest.HistoryStartRevision;
                    return true;
                }
                // The first v2 continuation after a v1 manifest starts a new
                // bounded segment at its own revision.
                historyStartRevision = lineage.Revision;
                return TryCreateEmptyFrontier(out frontier);
            }
            if (lineage.Kind == CampaignLineageKind.Fork ||
                lineage.Kind == CampaignLineageKind.NewCampaign)
            {
                historyStartRevision = 1UL;
                return TryCreateEmptyFrontier(out frontier);
            }
            return false;
        }

        private static bool TryCreateEmptyFrontier(out CheckpointHistoryFrontier frontier)
            => CheckpointHistoryFrontier.TryCreate(0UL, new CheckpointHistoryNode[0],
                out frontier, out _) && frontier != null;

        private static bool TryFreezeCharacters(
            IList<CompleteCheckpointCharacterRecord> source,
            out CompleteCheckpointCharacterRecord[] frozen,
            out CompleteCheckpointFailure failure)
        {
            frozen = null;
            failure = CompleteCheckpointFailure.InvalidCharacter;
            if (source == null) return false;
            int count;
            try { count = source.Count; }
            catch (Exception) { return false; }
            if (count < 1 || count > CheckpointManifest.MaxCharacters) return false;
            var copy = new CompleteCheckpointCharacterRecord[count];
            try
            {
                for (int i = 0; i < count; i++) copy[i] = source[i];
            }
            catch (Exception)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                if (copy[i] == null) return false;
                for (int j = 0; j < i; j++)
                    if (copy[j].SteamId == copy[i].SteamId) return false;
            }
            frozen = copy;
            failure = CompleteCheckpointFailure.None;
            return true;
        }

        private static bool TryFreezeRoster(IList<ulong> source, out ulong[] frozen)
        {
            frozen = null;
            if (source == null) return false;
            int count;
            try { count = source.Count; }
            catch (Exception) { return false; }
            if (count < 1 || count > CheckpointManifest.MaxActivePlayers) return false;
            var copy = new ulong[count];
            try
            {
                for (int i = 0; i < count; i++) copy[i] = source[i];
            }
            catch (Exception)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                if (copy[i] == 0UL) return false;
                for (int j = 0; j < i; j++)
                    if (copy[j] == copy[i]) return false;
            }
            frozen = copy;
            return true;
        }

        private static bool TryValidateReceipts(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, MutationReceipts receipts,
            CompleteCheckpointCharacterRecord[] characters, ulong[] roster,
            out CompleteCheckpointFailure failure)
        {
            failure = CompleteCheckpointFailure.InvalidReceipts;
            if (receipts == null || receipts.CampaignId != lineage.CampaignId ||
                receipts.OuterRevision != lineage.Revision ||
                receipts.OuterLineageKind != lineage.Kind ||
                receipts.EncodingVersion != MutationReceiptsCodec.Version)
                return false;
            if (!receipts.TryValidateOuterLineage(lineage, out _)) return false;

            if (lineage.Kind == CampaignLineageKind.NewCampaign)
            {
                if (exactParentManifest != null || receipts.Mode != MutationReceiptsMode.Bootstrap ||
                    receipts.BaseHead != null || receipts.SupersededBy != null ||
                    receipts.ParticipantCount != 0)
                {
                    failure = CompleteCheckpointFailure.InvalidParent;
                    return false;
                }
                return true;
            }

            if (lineage.Kind == CampaignLineageKind.Fork)
            {
                if (exactParentManifest == null ||
                    receipts.Mode != MutationReceiptsMode.Bootstrap ||
                    receipts.BaseHead != null || receipts.SupersededBy != null ||
                    receipts.ParticipantCount != 0)
                {
                    failure = CompleteCheckpointFailure.InvalidParent;
                    return false;
                }
                return true;
            }

            if (exactParentManifest == null ||
                (receipts.Mode != MutationReceiptsMode.ClosedInterval &&
                 receipts.Mode != MutationReceiptsMode.RestoredInterval) ||
                receipts.BaseHead == null ||
                !receipts.BaseHead.Equals(lineage.Parent))
                return false;
            if (receipts.Mode == MutationReceiptsMode.RestoredInterval &&
                (receipts.SupersededBy == null ||
                 !receipts.SupersededBy.Equals(lineage.Parent)))
                return false;
            if (receipts.ParticipantCount < 1 ||
                receipts.ParticipantCount > MutationReceipts.MaximumParticipants)
                return false;
            for (int i = 0; i < receipts.ParticipantCount; i++)
            {
                MutationReceiptParticipantRevision participant = receipts.GetParticipant(i);
                if (participant == null || IndexOf(roster, participant.ActorSteamId) < 0)
                    return false;
                CompleteCheckpointCharacterRecord character =
                    FindCharacter(characters, participant.ActorSteamId);
                if (character == null ||
                    character.Revision != participant.ResultingCharacterRevision)
                    return false;
                if (!exactParentManifest.TryGetCharacter(participant.ActorSteamId,
                        out CheckpointCharacterReference parentCharacter))
                {
                    if (participant.Kind != MutationReceiptParticipantKind.NewEnrollment ||
                        participant.ExpectedCharacterRevision != 0UL ||
                        character.Revision != 1UL)
                        return false;
                }
                else if (participant.Kind != MutationReceiptParticipantKind.ExistingCharacter ||
                    parentCharacter.Revision != participant.ExpectedCharacterRevision)
                {
                    return false;
                }
            }
            failure = CompleteCheckpointFailure.None;
            return true;
        }

        private static bool TryValidateCharacterTransitions(CampaignLineage lineage,
            CheckpointManifest exactParentManifest, MutationReceipts receipts,
            CompleteCheckpointCharacterRecord[] characters, ulong[] roster,
            out CompleteCheckpointFailure failure)
        {
            failure = CompleteCheckpointFailure.InvalidCharacter;
            if (exactParentManifest != null)
            {
                for (int i = 0; i < exactParentManifest.CharacterCount; i++)
                    if (FindCharacter(characters,
                            exactParentManifest.GetCharacter(i).SteamId) == null)
                    {
                        // Every enrolled character survives, even when absent.
                        failure = CompleteCheckpointFailure.MissingRetainedCharacter;
                        return false;
                    }
            }
            foreach (CompleteCheckpointCharacterRecord character in characters)
            {
                bool active = IndexOf(roster, character.SteamId) >= 0;
                CheckpointCharacterReference parentCharacter = null;
                bool hasParent = exactParentManifest != null &&
                    exactParentManifest.TryGetCharacter(character.SteamId,
                        out parentCharacter);
                if (!active)
                {
                    // A character absent from a parent-based continuation or fork
                    // is carried verbatim; a fork cannot invent an offline actor.
                    if ((lineage.Kind == CampaignLineageKind.Continue ||
                         lineage.Kind == CampaignLineageKind.Fork) &&
                        (!hasParent || !parentCharacter.Equals(character.Reference)))
                        return false;
                    if (lineage.Kind == CampaignLineageKind.Continue &&
                        receipts != null && receipts.Mode != MutationReceiptsMode.Bootstrap &&
                        FindParticipant(receipts, character.SteamId) != null)
                        return false;
                    continue;
                }
                if (lineage.Kind != CampaignLineageKind.Continue) continue;
                if (!hasParent)
                {
                    if (character.Revision != 1UL ||
                        FindParticipant(receipts, character.SteamId)?.Kind !=
                            MutationReceiptParticipantKind.NewEnrollment)
                        return false;
                    continue;
                }
                MutationReceiptParticipantRevision participant =
                    FindParticipant(receipts, character.SteamId);
                if (character.Revision == parentCharacter.Revision)
                {
                    if (!parentCharacter.Equals(character.Reference) || participant != null)
                        return false;
                }
                else if (character.Revision == parentCharacter.Revision + 1UL)
                {
                    if (participant == null ||
                        participant.Kind != MutationReceiptParticipantKind.ExistingCharacter ||
                        participant.ExpectedCharacterRevision != parentCharacter.Revision ||
                        participant.ResultingCharacterRevision != character.Revision)
                        return false;
                }
                else
                {
                    return false;
                }
            }
            // Every participant must name an active character; the receipt check
            // already enforced this, and this second pass makes a receipt for an
            // absent actor impossible even if that check is relaxed later.
            if (receipts != null && receipts.Mode != MutationReceiptsMode.Bootstrap)
            {
                for (int i = 0; i < receipts.ParticipantCount; i++)
                {
                    MutationReceiptParticipantRevision participant = receipts.GetParticipant(i);
                    if (participant == null || FindCharacter(characters,
                            participant.ActorSteamId) == null)
                        return false;
                }
            }
            failure = CompleteCheckpointFailure.None;
            return true;
        }

        private static CompleteCheckpointCharacterRecord FindCharacter(
            CompleteCheckpointCharacterRecord[] characters, ulong steamId)
        {
            for (int i = 0; i < characters.Length; i++)
                if (characters[i].SteamId == steamId) return characters[i];
            return null;
        }

        private static MutationReceiptParticipantRevision FindParticipant(
            MutationReceipts receipts, ulong steamId)
        {
            if (receipts == null) return null;
            for (int i = 0; i < receipts.ParticipantCount; i++)
            {
                MutationReceiptParticipantRevision participant = receipts.GetParticipant(i);
                if (participant != null && participant.ActorSteamId == steamId)
                    return participant;
            }
            return null;
        }

        private static int IndexOf(ulong[] values, ulong value)
        {
            for (int i = 0; i < values.Length; i++)
                if (values[i] == value) return i;
            return -1;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++)
                difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }

    /// <summary>
    /// Bounded total-container policy for complete checkpoint publication. The
    /// manifest already bounds every component individually; this adds one
    /// practical aggregate ceiling so a candidate that is legal in parts cannot
    /// consume unbounded staging/disk before the writer is refused.
    /// </summary>
    internal sealed class CompleteCheckpointBudgetPolicy
    {
        /// <summary>Default beta ceiling for one staged complete checkpoint.</summary>
        internal const long DefaultMaximumContainerBytes = 256L * 1024 * 1024;

        private static readonly CompleteCheckpointBudgetPolicy defaultPolicy =
            new CompleteCheckpointBudgetPolicy(DefaultMaximumContainerBytes);

        private CompleteCheckpointBudgetPolicy(long maximumContainerBytes)
        {
            MaximumContainerBytes = maximumContainerBytes;
        }

        internal static CompleteCheckpointBudgetPolicy Default => defaultPolicy;

        internal long MaximumContainerBytes { get; }

        internal static bool TryCreate(long maximumContainerBytes,
            out CompleteCheckpointBudgetPolicy policy)
        {
            policy = null;
            if (maximumContainerBytes <= 0L) return false;
            policy = new CompleteCheckpointBudgetPolicy(maximumContainerBytes);
            return true;
        }
    }

    /// <summary>
    /// The outcome of one complete-checkpoint publish attempt. Publication is
    /// committed whenever <see cref="Published"/> is true; grant-append
    /// retirement is a separate, proven cleanup step and may still fail while
    /// the new head remains valid.
    /// </summary>
    internal sealed class CompleteCheckpointPublicationOutcome
    {
        internal CompleteCheckpointPublicationOutcome(bool published,
            CampaignRevisionReference head, int retiredAppends,
            CampaignGrantAppendFailure retirementFailure,
            CheckpointStagingFailure stagingFailure,
            CheckpointPublicationFailure publicationFailure,
            bool alreadyCommitted = false,
            bool budgetExceeded = false,
            CompleteCheckpointAdmissionRefusal admissionRefusal = null,
            bool typedAdmissionPassed = false)
        {
            Published = published;
            Head = head;
            RetiredAppends = retiredAppends;
            RetirementFailure = retirementFailure;
            StagingFailure = stagingFailure;
            PublicationFailure = publicationFailure;
            AlreadyCommitted = alreadyCommitted;
            BudgetExceeded = budgetExceeded;
            AdmissionRefusal = admissionRefusal;
            TypedAdmissionPassed = typedAdmissionPassed;
        }

        internal bool Published { get; }

        /// <summary>
        /// True when the exact candidate was already the stored head and this
        /// attempt verified and adopted it instead of staging a second copy.
        /// </summary>
        internal bool AlreadyCommitted { get; }

        /// <summary>
        /// True when the candidate's exact complete-container length exceeded the
        /// caller's aggregate budget. Nothing was staged, adopted or committed.
        /// </summary>
        internal bool BudgetExceeded { get; }

        /// <summary>
        /// The typed refusal that stopped a typed publication before any head
        /// moved; null for every other outcome. A refusal leaves exactly the
        /// reservation and stage a refused publication leaves, and nothing else.
        /// </summary>
        internal CompleteCheckpointAdmissionRefusal AdmissionRefusal { get; }

        internal CompleteCheckpointAdmissionFailure AdmissionFailure =>
            AdmissionRefusal == null ? CompleteCheckpointAdmissionFailure.None
                : AdmissionRefusal.Failure;

        /// <summary>
        /// True only when this call ran the typed admission on the staged bytes
        /// and it accepted them. An exact already-committed head is confirmed,
        /// not re-admitted, and reports false.
        /// </summary>
        internal bool TypedAdmissionPassed { get; }
        internal CampaignRevisionReference Head { get; }
        internal int RetiredAppends { get; }
        internal CampaignGrantAppendFailure RetirementFailure { get; }
        internal CheckpointStagingFailure StagingFailure { get; }
        internal CheckpointPublicationFailure PublicationFailure { get; }

        internal bool RetirementComplete =>
            RetirementFailure == CampaignGrantAppendFailure.None;
    }

    /// <summary>
    /// Stages and publishes one composed complete checkpoint, then retires the
    /// parent head's pending grant appends that the published head now carries.
    /// Retirement only applies to a Continue: a fork belongs to another campaign
    /// and must not remove the source campaign's pending evidence. The underlying
    /// stores still own byte verification, compare-head commit and proof-based
    /// removal. A same-operation retry can reopen its exact surviving stage
    /// after full verification. `TryPublishOrAdopt` also accepts an exact retry
    /// whose candidate is already the stored head, after reopening and verifying
    /// the committed bytes, and re-runs retirement idempotently.
    /// Before a parent-based candidate creates its publication journal, the
    /// publisher replays the parent's exact pending grant tip under the same
    /// publication lease and checks that the composed obligations component
    /// still represents that tip.
    /// <para>
    /// The <c>TryPublish</c>, <c>TryPublishWithinBudget</c> and <c>TryPublishOrAdopt</c>
    /// entry points are content-only: they neither judge typed payload semantics
    /// nor ask for stopped-save cut evidence. A live save publishes through
    /// <see cref="TryPublishTyped"/>, which requires a
    /// <see cref="CompleteCheckpointPublicationEvidence"/>. It binds the
    /// candidate to the sealed cut's census, records and head, then runs the
    /// injected typed admission on the verified stage before the publication
    /// lease is taken, and rechecks the authority fence and the exact pending
    /// grant tip under that lease before the durable intent is written. A
    /// refusal leaves at most what any refused publication leaves (a reservation
    /// and a stage) and never a journal, a promoted container or a moved head.
    /// </para>
    /// </summary>
    internal static class CompleteCheckpointPublisher
    {
        internal static CompleteCheckpointPublicationOutcome TryPublish(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId)
            => TryPublishWithinBudget(root, candidate, exactParentManifest, operationId,
                CompleteCheckpointBudgetPolicy.Default);

        /// <summary>
        /// Publishes only when the exact complete-container length fits the
        /// caller's aggregate budget. The measurement happens before staging, so
        /// an oversized candidate leaves no stage artifact and no head change.
        /// </summary>
        internal static CompleteCheckpointPublicationOutcome TryPublishWithinBudget(
            string root, CompleteCheckpointCandidate candidate,
            CheckpointManifest exactParentManifest, Guid operationId,
            CompleteCheckpointBudgetPolicy budget)
        {
            if (!TryValidateCandidate(candidate, exactParentManifest,
                    out CheckpointPublicationFailure failure))
                return Refused(CheckpointStagingFailure.InvalidManifest, failure);
            if (budget == null)
                return Refused(CheckpointStagingFailure.InvalidManifest,
                    CheckpointPublicationFailure.InvalidCandidate);
            if (!candidate.TryMeasureContainer(out long containerBytes) ||
                containerBytes > budget.MaximumContainerBytes)
                return BudgetRefused();
            return PublishValidated(root, candidate, exactParentManifest, operationId, null);
        }

        /// <summary>
        /// Publishes, or adopts the exact already-committed candidate. An exact
        /// retry after an uncertain completion verifies the stored head names the
        /// candidate's reference and that its committed bytes still reopen before
        /// reporting success. If the stored head is the exact expected parent for a
        /// continuation, it uses ordinary compare-head publication; every other
        /// different stored head is a conflict. The same operation ID reuses its
        /// exact reservation and may reopen a surviving stage after verifying the
        /// complete container against the candidate. It does not recover an
        /// unresolved publication journal. Exact already-committed adoption is
        /// the retry seam for a crash between commit and grant-append retirement.
        /// </summary>
        internal static CompleteCheckpointPublicationOutcome TryPublishOrAdopt(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId)
            => TryPublishOrAdoptWithinBudget(root, candidate, exactParentManifest,
                operationId, CompleteCheckpointBudgetPolicy.Default);

        internal static CompleteCheckpointPublicationOutcome TryPublishOrAdoptWithinBudget(
            string root, CompleteCheckpointCandidate candidate,
            CheckpointManifest exactParentManifest, Guid operationId,
            CompleteCheckpointBudgetPolicy budget)
            => PublishOrConfirm(root, candidate, exactParentManifest, operationId, budget,
                null, false);

        /// <summary>
        /// Publishes one continuation through the typed route: the sealed cut and
        /// the typed admission in <paramref name="evidence"/> are mandatory, and
        /// the stored head is read like an exact-retry publication reads it. A
        /// head still at the parent publishes after the admission accepts the
        /// staged bytes. A head that already is the candidate is confirmed (its
        /// committed bytes reopen and verify) and its pending appends retire
        /// idempotently, but it is not admitted again, because admission gates
        /// moving a head and this call moves none; the outcome reports that
        /// through <see cref="CompleteCheckpointPublicationOutcome.TypedAdmissionPassed"/>.
        /// Any other head is a conflict. Only a continuation publishes here: a
        /// cut is opened against one exact committed head.
        /// </summary>
        internal static CompleteCheckpointPublicationOutcome TryPublishTyped(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence)
            => TryPublishTypedWithinBudget(root, candidate, exactParentManifest, operationId,
                CompleteCheckpointBudgetPolicy.Default, evidence);

        internal static CompleteCheckpointPublicationOutcome TryPublishTypedWithinBudget(
            string root, CompleteCheckpointCandidate candidate,
            CheckpointManifest exactParentManifest, Guid operationId,
            CompleteCheckpointBudgetPolicy budget,
            CompleteCheckpointPublicationEvidence evidence)
        {
            if (evidence == null)
                return AdmissionRefused(new CompleteCheckpointAdmissionRefusal(
                    CompleteCheckpointAdmissionFailure.EvidenceMissing));
            return PublishOrConfirm(root, candidate, exactParentManifest, operationId, budget,
                evidence, false);
        }

        /// <summary>
        /// Publishes one explicit fork through the typed route: a new campaign of its own
        /// (revision one) whose lineage names the exact source head as its parent. Only a
        /// fork publishes here, and only a continuation publishes through
        /// <see cref="TryPublishTyped"/>; neither route accepts the other's lineage.
        /// <para>
        /// The evidence is the same as a continuation's, and its cut is the SOURCE
        /// campaign's: it was opened against the exact source head the fork parents, so
        /// its roster and fresh member records are the fork candidate's, and the fork has
        /// no cut of its own. The typed admission judges the staged bytes exactly as it
        /// does for a continuation. The source campaign's head, containers and history are
        /// never written: the fork has its own head, and a committed fork retires none of
        /// the source's pending grant appends.
        /// </para>
        /// <para>
        /// A head that already is the candidate is confirmed, not admitted again; any other
        /// head of the fork's campaign is a conflict.
        /// </para>
        /// </summary>
        internal static CompleteCheckpointPublicationOutcome TryPublishTypedFork(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactSourceManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence)
        {
            if (evidence == null)
                return AdmissionRefused(new CompleteCheckpointAdmissionRefusal(
                    CompleteCheckpointAdmissionFailure.EvidenceMissing));
            return PublishOrConfirm(root, candidate, exactSourceManifest, operationId,
                CompleteCheckpointBudgetPolicy.Default, evidence, true);
        }

        private static CompleteCheckpointPublicationOutcome PublishOrConfirm(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId, CompleteCheckpointBudgetPolicy budget,
            CompleteCheckpointPublicationEvidence evidence, bool explicitFork)
        {
            if (!TryValidateCandidate(candidate, exactParentManifest,
                    out CheckpointPublicationFailure failure))
                return Refused(CheckpointStagingFailure.InvalidManifest, failure);
            // The cheap, in-memory evidence binding comes before any measuring,
            // reading or durable work, so a mismatched cut leaves nothing behind.
            if (evidence != null && !TryBindEvidence(candidate, evidence, explicitFork,
                    operationId, out CompleteCheckpointAdmissionRefusal bindingRefusal))
                return AdmissionRefused(bindingRefusal);
            if (budget == null)
                return Refused(CheckpointStagingFailure.InvalidManifest,
                    CheckpointPublicationFailure.InvalidCandidate);
            if (!candidate.TryMeasureContainer(out long containerBytes) ||
                containerBytes > budget.MaximumContainerBytes)
                return BudgetRefused();

            bool headPresent = CheckpointPublicationStore.TryReadHead(root,
                candidate.Reference.CampaignId,
                out CampaignRevisionReference existing,
                out CheckpointPublicationFailure headFailure);
            if (headPresent && existing != null)
            {
                if (!existing.Equals(candidate.Reference))
                {
                    // A normal continuation starts with the exact expected parent
                    // already installed. Route that case through ordinary
                    // compare-head publication; every other different head stays
                    // a conflict.
                    if (candidate.Lineage.Kind == CampaignLineageKind.Continue &&
                        candidate.Parent != null && existing.Equals(candidate.Parent))
                        return PublishValidated(root, candidate, exactParentManifest,
                            operationId, evidence);
                    return Refused(CheckpointStagingFailure.None,
                        CheckpointPublicationFailure.HeadMismatch);
                }
                if (!TryVerifyCommitted(root, candidate, out failure))
                    return Refused(CheckpointStagingFailure.None, failure);
                return Committed(root, candidate, existing, true, false);
            }
            if (!headPresent && headFailure != CheckpointPublicationFailure.HeadMissing)
                return Refused(CheckpointStagingFailure.None, headFailure);
            return PublishValidated(root, candidate, exactParentManifest, operationId,
                evidence);
        }

        /// <summary>
        /// Binds a candidate to its publication evidence before any durable work:
        /// the sealed cut must be this candidate's own (same campaign and exact
        /// parent head, the same active roster, and for every active member the
        /// same fresh record), the pending grant tip must be bound, and the live
        /// authority fence must hold. The cut is immutable, so equality here is
        /// equality at the publication boundary; the fence and the grant tip are
        /// asked again under the publication lease.
        /// <para>
        /// A continuation's cut is its own campaign's. An explicit fork's cut is its
        /// SOURCE campaign's (the campaign of its parent), because the cut was opened
        /// against the exact source head; the fork's own campaign has no head yet.
        /// </para>
        /// </summary>
        private static bool TryBindEvidence(CompleteCheckpointCandidate candidate,
            CompleteCheckpointPublicationEvidence evidence, bool explicitFork,
            Guid operationId, out CompleteCheckpointAdmissionRefusal refusal)
        {
            refusal = null;
            StoppedSaveCutSealed cut = evidence.Cut;
            if (cut == null || evidence.Admission == null ||
                evidence.AuthorityIsCurrent == null)
                return BindingRefused(CompleteCheckpointAdmissionFailure.EvidenceMissing,
                    out refusal);
            // A caller that names its operation is bound to it: the same candidate
            // and cut may not be published under another attempt's identity. An
            // empty operation is the legacy callers' "not stated" and is accepted.
            if (evidence.OperationId != Guid.Empty && evidence.OperationId != operationId)
                return BindingRefused(CompleteCheckpointAdmissionFailure.OperationMismatch,
                    out refusal);
            // A named continuation must carry the managed target fence. A portable
            // or legacy caller that does not name its operation keeps publishing
            // without one, and a fork's target does not exist until its installer
            // runs, so the fork path stays target-free by design.
            if (!explicitFork && evidence.OperationId != Guid.Empty &&
                (evidence.NativeTarget == null || evidence.NativeTargetIsCurrent == null))
                return BindingRefused(CompleteCheckpointAdmissionFailure.NativeTargetMismatch,
                    out refusal);
            if (candidate.Lineage.Kind != (explicitFork
                    ? CampaignLineageKind.Fork : CampaignLineageKind.Continue) ||
                candidate.Parent == null)
                return BindingRefused(CompleteCheckpointAdmissionFailure.UnsupportedLineage,
                    out refusal);
            if (evidence.NativeTarget != null &&
                evidence.NativeTarget.Kind != (explicitFork
                    ? CompleteCheckpointNativeTargetKind.Fork
                    : CompleteCheckpointNativeTargetKind.Continue))
                return BindingRefused(CompleteCheckpointAdmissionFailure.NativeTargetMismatch,
                    out refusal);
            if (candidate.GrantTip == null)
                return BindingRefused(CompleteCheckpointAdmissionFailure.LedgerTipUnbound,
                    out refusal);
            Guid cutCampaign = explicitFork
                ? candidate.Parent.CampaignId : candidate.Reference.CampaignId;
            if (cut.CampaignId != cutCampaign ||
                cut.ParentHead == null || cut.ParentHead.CampaignId != cut.CampaignId)
                return BindingRefused(CompleteCheckpointAdmissionFailure.CutCampaignMismatch,
                    out refusal);
            if (!cut.ParentHead.Equals(candidate.Parent))
                return BindingRefused(CompleteCheckpointAdmissionFailure.CutHeadMismatch,
                    out refusal);

            IList<ulong> roster = candidate.CopyActiveRoster();
            IList<CheckpointCharacterReference> prepared =
                candidate.CopyPreparedActiveCharacters();
            if (cut.RosterCount != roster.Count || cut.RecordCount != roster.Count ||
                prepared.Count != roster.Count)
                return BindingRefused(CompleteCheckpointAdmissionFailure.CutRosterMismatch,
                    out refusal);
            for (int i = 0; i < roster.Count; i++)
            {
                bool censused = false;
                for (int j = 0; j < cut.RosterCount && !censused; j++)
                    censused = cut.GetRosterMember(j) == roster[i];
                if (!censused)
                    return BindingRefused(
                        CompleteCheckpointAdmissionFailure.CutRosterMismatch, out refusal);
            }
            for (int i = 0; i < prepared.Count; i++)
            {
                if (!cut.TryGetRecord(prepared[i].SteamId,
                        out CheckpointCharacterReference sealedRecord) ||
                    !sealedRecord.Equals(prepared[i]))
                    return BindingRefused(
                        CompleteCheckpointAdmissionFailure.CutRecordMismatch, out refusal);
            }
            if (!TryBindAbsentRecords(candidate.Manifest, cut, roster, out refusal))
                return false;

            if (!IsAuthorityCurrent(evidence))
                return BindingRefused(CompleteCheckpointAdmissionFailure.AuthorityNotCurrent,
                    out refusal);
            return true;
        }

        /// <summary>
        /// Binds the complete checkpoint's absent half to the sealed cut. Every
        /// character the candidate carries but the cut did not actively record must
        /// be the exact parent record the cut sealed as absent, and every sealed
        /// absent record must still be present exactly. The active roster is the
        /// cut's, already checked above; this closes the roster/census binding so a
        /// missing, changed or invented absent record cannot be published.
        /// </summary>
        internal static bool TryBindAbsentRecords(CheckpointManifest candidate,
            StoppedSaveCutSealed cut, IList<ulong> activeRoster,
            out CompleteCheckpointAdmissionRefusal refusal)
        {
            refusal = null;
            if (candidate == null || cut == null || activeRoster == null)
                return BindingRefused(CompleteCheckpointAdmissionFailure.CutRecordMismatch,
                    out refusal);
            for (int i = 0; i < candidate.CharacterCount; i++)
            {
                CheckpointCharacterReference character = candidate.GetCharacter(i);
                if (IsActive(activeRoster, character.SteamId)) continue;
                if (!cut.TryGetAbsentRecord(character.SteamId,
                        out CheckpointCharacterReference sealedAbsent) ||
                    sealedAbsent == null || !sealedAbsent.Equals(character))
                    return BindingRefused(CompleteCheckpointAdmissionFailure.CutRecordMismatch,
                        out refusal);
            }
            for (int i = 0; i < cut.AbsentRecordCount; i++)
            {
                CheckpointCharacterReference sealedAbsent = cut.GetAbsentRecord(i);
                if (!candidate.TryGetCharacter(sealedAbsent.SteamId,
                        out CheckpointCharacterReference character) ||
                    !sealedAbsent.Equals(character))
                    return BindingRefused(CompleteCheckpointAdmissionFailure.CutRecordMismatch,
                        out refusal);
            }
            return true;
        }

        private static bool IsActive(IList<ulong> roster, ulong steamId)
        {
            for (int i = 0; i < roster.Count; i++)
                if (roster[i] == steamId) return true;
            return false;
        }

        private static bool BindingRefused(CompleteCheckpointAdmissionFailure failure,
            out CompleteCheckpointAdmissionRefusal refusal)
        {
            refusal = new CompleteCheckpointAdmissionRefusal(failure);
            return false;
        }

        // The fence is caller code: an exception or a false is a refusal.
        private static bool IsAuthorityCurrent(CompleteCheckpointPublicationEvidence evidence)
        {
            try { return evidence.AuthorityIsCurrent(); }
            catch (Exception) { return false; }
        }

        // The target fence is caller code too. It is asked only under the
        // publication lease and must be passive: a throw or a false is a refusal.
        private static bool IsNativeTargetCurrent(CompleteCheckpointPublicationEvidence evidence)
        {
            Func<bool> check = evidence == null ? null : evidence.NativeTargetIsCurrent;
            if (check == null) return true;
            try { return check(); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Runs the injected typed admission on the verified stage that is about to
        /// be promoted. The seam is caller code: a throw, a false without a
        /// refusal, or a refusal that names no failure all stop the publication.
        /// </summary>
        private static bool TryAdmitStaged(CompleteCheckpointPublicationEvidence evidence,
            CompleteCheckpointCandidate candidate, CheckpointStagedCandidate staged,
            CheckpointManifest exactParentManifest,
            out CompleteCheckpointAdmissionRefusal refusal)
        {
            refusal = null;
            if (staged == null || !staged.Reference.Equals(candidate.Reference))
            {
                refusal = new CompleteCheckpointAdmissionRefusal(
                    CompleteCheckpointAdmissionFailure.StagedPayloadInvalid);
                return false;
            }
            try
            {
                if (evidence.Admission.TryAdmit(staged, exactParentManifest,
                        evidence.AuthorityIsCurrent, out refusal))
                {
                    refusal = null;
                    return true;
                }
            }
            catch (Exception)
            {
                refusal = new CompleteCheckpointAdmissionRefusal(
                    CompleteCheckpointAdmissionFailure.AdmissionFault);
                return false;
            }
            if (refusal == null || refusal.Failure == CompleteCheckpointAdmissionFailure.None)
                refusal = new CompleteCheckpointAdmissionRefusal(
                    CompleteCheckpointAdmissionFailure.AdmissionFault);
            return false;
        }

        private static bool TryValidateCandidate(CompleteCheckpointCandidate candidate,
            CheckpointManifest exactParentManifest, out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.InvalidCandidate;
            if (candidate == null || candidate.Manifest == null ||
                candidate.Lineage == null || candidate.Reference == null)
                return false;
            if (!CheckpointManifestCodec.TryGetReference(candidate.Manifest,
                    out CampaignRevisionReference manifestReference, out _) ||
                !manifestReference.Equals(candidate.Reference))
                return false;
            if (candidate.Parent == null)
            {
                if (exactParentManifest != null)
                {
                    failure = CheckpointPublicationFailure.InvalidParent;
                    return false;
                }
            }
            else
            {
                if (exactParentManifest == null ||
                    !CheckpointManifestCodec.TryGetReference(exactParentManifest,
                        out CampaignRevisionReference parentReference, out _) ||
                    !parentReference.Equals(candidate.Parent))
                {
                    failure = CheckpointPublicationFailure.InvalidParent;
                    return false;
                }
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool TryVerifyCommitted(string root,
            CompleteCheckpointCandidate candidate, out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.InvalidHead;
            if (!CheckpointPublicationStore.TryRecoverAndOpenIndexedCurrent(root,
                    candidate.Reference.CampaignId, out CheckpointCommittedSnapshot snapshot,
                    out _, out CheckpointPublicationFailure openFailure) || snapshot == null)
            {
                failure = openFailure == CheckpointPublicationFailure.None
                    ? CheckpointPublicationFailure.InvalidHead : openFailure;
                return false;
            }
            using (snapshot)
            {
                if (!snapshot.Reference.Equals(candidate.Reference))
                {
                    failure = CheckpointPublicationFailure.HeadMismatch;
                    return false;
                }
                if (!snapshot.IsOpen || !snapshot.IsCurrentCommittedHead())
                {
                    failure = CheckpointPublicationFailure.InvalidHead;
                    return false;
                }
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        /// <summary>
        /// Binds a managed target snapshot to the exact publication root. A target
        /// may only name the catalog and store that root belongs to, in the native
        /// folder whose catalog that is. A standalone root (portable fixtures and
        /// non-managed callers) has no managed catalog to bind; production host
        /// checkpoints always publish into a managed store root and must state the
        /// target, which the caller rule above enforces.
        /// </summary>
        internal static bool TryValidateNativeTargetForRoot(string root,
            CompleteCheckpointPublicationEvidence evidence,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.None;
            CompleteCheckpointNativeTarget target = evidence == null ? null : evidence.NativeTarget;
            if (target == null) return true;
            if (!CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(root,
                    out string catalogRoot, out Guid storeId)) return true;
            failure = CheckpointPublicationFailure.InvalidRoot;
            if (storeId != target.StoreId ||
                !SamePath(catalogRoot, target.CatalogRoot) ||
                !CheckpointNativeMaterializationCatalogRoot.IsForNativeFolder(target.CatalogRoot,
                    target.NativeFolder)) return false;
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
            try
            {
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar),
                    comparison);
            }
            catch (Exception) { return false; }
        }

        private static CompleteCheckpointPublicationOutcome PublishValidated(string root,
            CompleteCheckpointCandidate candidate, CheckpointManifest exactParentManifest,
            Guid operationId, CompleteCheckpointPublicationEvidence evidence)
        {
            // The target snapshot, when present, must name this exact root before
            // the publisher reserves anything. A mismatch leaves only the caller's
            // pre-capture reservation behind, never a stage or a journal.
            if (!TryValidateNativeTargetForRoot(root, evidence,
                    out CheckpointPublicationFailure targetFailure))
                return Refused(CheckpointStagingFailure.None, targetFailure);

            // Reservation retries must name the same durable stage. Operation IDs
            // are already root-wide unique in the reservation store, so using the
            // same value also makes an interrupted precommit attempt resumable.
            Guid stageId = operationId;
            CampaignRevisionReference observedSourceHead =
                candidate.Lineage.Kind == CampaignLineageKind.Fork
                    ? candidate.Parent : null;
            if (!CheckpointPublicationStore.TryReserveBeforeCapture(root,
                    candidate.Reference.CampaignId, operationId, stageId,
                    candidate.Lineage.Kind, candidate.Parent, observedSourceHead,
                    out CheckpointPublicationReservation reservation,
                    out CheckpointPublicationFailure reservationFailure))
                return Refused(CheckpointStagingFailure.None, reservationFailure);

            if (!candidate.TryStage(root, stageId,
                    out CheckpointStagedCandidate staged,
                    out CheckpointStagingFailure stagingFailure) || staged == null)
                return Refused(stagingFailure, CheckpointPublicationFailure.None);

            CampaignRevisionReference published;
            using (staged)
            {
                if (!CheckpointPublicationStore.TryBindCandidate(root, reservation,
                        staged, out CheckpointPublicationFailure bindingFailure))
                    return Refused(CheckpointStagingFailure.None, bindingFailure);

                // The typed route judges the verified stage itself, after it is
                // bound and before the publication lease or any journal exists.
                if (evidence != null && !TryAdmitStaged(evidence, candidate, staged,
                        exactParentManifest, out CompleteCheckpointAdmissionRefusal refusal))
                    return AdmissionRefused(refusal);

                // The authority fence, the managed native target and the exact
                // pending grant tip are asked again under the publication lease,
                // immediately before the durable intent. A target that is gone here
                // must not get a journal or a head, and nothing has been committed.
                CompleteCheckpointAdmissionRefusal leaseRefusal = null;
                CheckpointPreJournalValidation preJournalValidation =
                    candidate.GrantTip == null && evidence == null
                        ? null
                        : (string heldRoot, ICheckpointPublicationFiles files,
                            out CheckpointPublicationFailure validationFailure) =>
                        {
                            validationFailure = CheckpointPublicationFailure.ContentMismatch;
                            if (evidence != null && !IsAuthorityCurrent(evidence))
                            {
                                leaseRefusal = new CompleteCheckpointAdmissionRefusal(
                                    CompleteCheckpointAdmissionFailure.AuthorityNotCurrent);
                                return false;
                            }
                            if (evidence != null && !IsNativeTargetCurrent(evidence))
                            {
                                leaseRefusal = new CompleteCheckpointAdmissionRefusal(
                                    CompleteCheckpointAdmissionFailure.NativeTargetMismatch);
                                return false;
                            }
                            if (candidate.GrantTip == null)
                            {
                                validationFailure = CheckpointPublicationFailure.None;
                                return true;
                            }
                            return TryValidateGrantTipUnderLease(heldRoot, files, candidate,
                                out validationFailure);
                        };
                CheckpointPublicationFailure publicationFailure;
                bool publishSucceeded = preJournalValidation == null
                    ? CheckpointPublicationStore.TryPublish(root, staged,
                        exactParentManifest, candidate.Parent,
                        candidate.CopyActiveRoster(), candidate.CopyPreparedActiveCharacters(),
                        operationId, out published, out publicationFailure)
                    : CheckpointPublicationStore.TryPublishWithPreJournalValidation(
                        root, staged, exactParentManifest, candidate.Parent,
                        candidate.CopyActiveRoster(), candidate.CopyPreparedActiveCharacters(),
                        operationId, preJournalValidation, out published,
                        out publicationFailure);
                if (!publishSucceeded ||
                    published == null)
                    return leaseRefusal != null
                        ? AdmissionRefused(leaseRefusal)
                        : Refused(CheckpointStagingFailure.None, publicationFailure);
            }
            return Committed(root, candidate, published, false, evidence != null);
        }

        private static bool TryValidateGrantTipUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CompleteCheckpointCandidate candidate,
            out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.ContentMismatch;
            if (candidate == null || candidate.GrantTip == null || candidate.Parent == null ||
                candidate.Manifest == null || candidate.Lineage == null || files == null ||
                !candidate.GrantTip.ParentHead.Equals(candidate.Parent) ||
                (candidate.Lineage.Kind != CampaignLineageKind.Continue &&
                 candidate.Lineage.Kind != CampaignLineageKind.Fork)) return false;
            if (!CampaignGrantAppendStore.TryReadTipUnderLease(rootPath,
                    candidate.Parent, files, candidate.GrantTip.ExpiredDropReceipts,
                    candidate.GrantTip.ProtectiveCursor, out CampaignGrantTip currentTip,
                    out CampaignGrantAppendFailure tipFailure) || currentTip == null)
            {
                failure = tipFailure == CampaignGrantAppendFailure.HeadChanged
                    ? CheckpointPublicationFailure.HeadMismatch
                    : tipFailure == CampaignGrantAppendFailure.JournalInFlight
                        ? CheckpointPublicationFailure.JournalInFlight
                        : tipFailure == CampaignGrantAppendFailure.StorageFailure
                            ? CheckpointPublicationFailure.StorageFailure
                            : CheckpointPublicationFailure.ContentMismatch;
                return false;
            }
            if (currentTip.PendingAppendCount != candidate.GrantTip.PendingAppendCount)
                return false;

            CampaignObligationsBundle expectedObligations = currentTip.Obligations;
            if (candidate.Lineage.Kind == CampaignLineageKind.Fork &&
                !currentTip.Obligations.TryCreateForkCopy(candidate.Parent,
                    candidate.Lineage, out expectedObligations, out _))
                return false;
            if (expectedObligations == null ||
                !CampaignObligationsCodec.TryEncode(expectedObligations,
                    out byte[] encodedObligations, out _)) return false;

            CheckpointComponentReference candidateObligations = candidate.Manifest.GetComponent(
                (int)CheckpointComponentKind.GrantLedger);
            if (candidateObligations?.Blob == null ||
                !CompleteCheckpointBlob.TryCreate(candidateObligations.Blob.FormatVersion,
                    encodedObligations, out CompleteCheckpointBlob verifiedBlob, out _) ||
                !verifiedBlob.Reference.Equals(candidateObligations.Blob)) return false;

            if (candidate.Lineage.Kind == CampaignLineageKind.Continue &&
                !CampaignGrantAppendStore.TryPrepareDropRetirementWitnessUnderLease(rootPath,
                    files, candidate.Parent, candidate.Reference,
                    currentTip.Obligations.Records, candidate.GrantTip.ExpiredDropReceipts,
                    candidate.GrantTip.ProtectiveCursor,
                    out CampaignGrantAppendFailure witnessFailure))
            {
                failure = witnessFailure == CampaignGrantAppendFailure.HeadChanged
                    ? CheckpointPublicationFailure.HeadMismatch
                    : witnessFailure == CampaignGrantAppendFailure.StorageFailure
                        ? CheckpointPublicationFailure.StorageFailure
                        : CheckpointPublicationFailure.ContentMismatch;
                return false;
            }

            failure = CheckpointPublicationFailure.None;
            return true;
        }

        private static CompleteCheckpointPublicationOutcome Committed(string root,
            CompleteCheckpointCandidate candidate, CampaignRevisionReference published,
            bool alreadyCommitted, bool typedAdmissionPassed)
        {
            int retired = 0;
            CampaignGrantAppendFailure retirementFailure = CampaignGrantAppendFailure.None;
            if (candidate.Lineage.Kind == CampaignLineageKind.Continue &&
                candidate.GrantTip != null)
            {
                // The head is already committed. A failed retirement leaves the
                // pending records provable and retryable; it never invalidates
                // the publication. An exact retry is idempotent.
                if (!CampaignGrantAppendStore.TryRetirePublished(root,
                        candidate.Parent, published, candidate.GrantTip.ExpiredDropReceipts,
                        candidate.GrantTip.ProtectiveCursor, out retired,
                        out retirementFailure))
                    retired = 0;
            }
            return new CompleteCheckpointPublicationOutcome(true, published, retired,
                retirementFailure, CheckpointStagingFailure.None,
                CheckpointPublicationFailure.None, alreadyCommitted, false, null,
                typedAdmissionPassed);
        }

        private static CompleteCheckpointPublicationOutcome Refused(
            CheckpointStagingFailure stagingFailure,
            CheckpointPublicationFailure publicationFailure) =>
            new CompleteCheckpointPublicationOutcome(false, null, 0,
                CampaignGrantAppendFailure.None, stagingFailure, publicationFailure);

        private static CompleteCheckpointPublicationOutcome AdmissionRefused(
            CompleteCheckpointAdmissionRefusal refusal) =>
            new CompleteCheckpointPublicationOutcome(false, null, 0,
                CampaignGrantAppendFailure.None, CheckpointStagingFailure.None,
                CheckpointPublicationFailure.None, false, false, refusal);

        private static CompleteCheckpointPublicationOutcome BudgetRefused() =>
            new CompleteCheckpointPublicationOutcome(false, null, 0,
                CampaignGrantAppendFailure.None, CheckpointStagingFailure.None,
                CheckpointPublicationFailure.None, false, true);
    }
}
