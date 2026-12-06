using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Read-only byte custody of one fully verified checkpoint that was the exact
    /// stored campaign head when it was opened. This is a point-in-time snapshot:
    /// it does not track later head changes or grant session, freshness or actor
    /// authority. Dispose closes its private verified container and invalidates all
    /// component and container views.
    /// </summary>
    public sealed class CheckpointCommittedSnapshot : IDisposable
    {
        private readonly object gate = new object();
        private readonly string publicationRoot;
        private readonly ICheckpointPublicationFiles publicationFiles;
        private CheckpointStagedCandidate verified;

        internal CheckpointCommittedSnapshot(CheckpointStagedCandidate verified,
            RetainedCharacterRecords retainedCharacters, CheckpointRevisionIndex revisionIndex,
            CheckpointTransitionWitness transitionWitness,
            string ownedPublicationRoot, ICheckpointPublicationFiles ownedPublicationFiles)
        {
            this.verified = verified ?? throw new ArgumentNullException(nameof(verified));
            RetainedCharacters = retainedCharacters ??
                throw new ArgumentNullException(nameof(retainedCharacters));
            RevisionIndex = revisionIndex ?? throw new ArgumentNullException(nameof(revisionIndex));
            TransitionWitness = transitionWitness ?? throw new ArgumentNullException(nameof(transitionWitness));
            publicationRoot = ownedPublicationRoot ??
                throw new ArgumentNullException(nameof(ownedPublicationRoot));
            publicationFiles = ownedPublicationFiles ??
                throw new ArgumentNullException(nameof(ownedPublicationFiles));
            Manifest = verified.Manifest;
            Reference = verified.Reference;
        }

        /// <summary>The immutable manifest verified from the committed bytes.</summary>
        public CheckpointManifest Manifest { get; }

        /// <summary>The exact campaign revision whose bytes this snapshot owns.</summary>
        public CampaignRevisionReference Reference { get; }

        /// <summary>The exact byte length of the retained verified container.</summary>
        internal long ContainerLength
        {
            get
            {
                lock (gate)
                {
                    RequireOpen();
                    return verified.ContainerLength;
                }
            }
        }

        /// <summary>
        /// The retained character records derived from this verified manifest.
        /// They describe the bytes held by this snapshot, even after the campaign
        /// head advances.
        /// </summary>
        public RetainedCharacterRecords RetainedCharacters { get; }

        /// <summary>
        /// The canonical immutable character index reopened from storage and
        /// matched to the fully verified manifest held by this snapshot.
        /// </summary>
        public CheckpointRevisionIndex RevisionIndex { get; }

        /// <summary>
        /// The exact canonical immediate-parent manifest witness verified for this
        /// committed reference. It carries no parent payload or authority.
        /// </summary>
        internal CheckpointTransitionWitness TransitionWitness { get; }

        /// <summary>
        /// Callback-free lifetime pin for code that already checked the stored
        /// head at an admission/save boundary. This does not re-read the head.
        /// </summary>
        internal bool IsOpen
        {
            get { lock (gate) return verified != null; }
        }

        /// <summary>
        /// Rechecks the current committed head under the publication root lease.
        /// Unlike <see cref="Reference"/>, this result is freshness-sensitive and
        /// must be queried again after callbacks before a typed source is used.
        /// </summary>
        internal bool IsCurrentCommittedHead()
        {
            CheckpointStagedCandidate candidate;
            lock (gate)
            {
                candidate = verified;
                if (candidate == null) return false;
            }

            // A positive answer stands while the memo stamp is unchanged (the
            // same Unity main-thread frame with no store write since; see
            // PersistenceHotPathCache) and this snapshot is still open.
            Func<object> stampSource = MemoStampSource;
            object stamp = stampSource?.Invoke();
            if (stamp != null && ReferenceEquals(stamp, currentMemoStamp))
                lock (gate) return ReferenceEquals(verified, candidate);
            currentMemoStamp = null;

            bool current;
            using (MemoCheckScope?.Invoke())
                current = CheckpointPublicationStore.IsCurrentCommittedHead(
                    publicationRoot, Reference, publicationFiles);
            lock (gate)
            {
                current = current && ReferenceEquals(verified, candidate);
                if (current && stamp != null &&
                    ReferenceEquals(stamp, stampSource?.Invoke()))
                    currentMemoStamp = stamp;
                return current;
            }
        }

        /// <summary>
        /// Returns a token that stays the same object while a positive check may
        /// be reused, or null when it may not. Set once by the mod at startup;
        /// unset in the harnesses, where every check reads storage.
        /// </summary>
        internal static Func<object> MemoStampSource { get; set; }

        /// <summary>
        /// Opens the scope a check runs in, so its own maintenance writes do
        /// not void its memo (PersistenceHotPathCache). Set by the mod.
        /// </summary>
        internal static Func<IDisposable> MemoCheckScope { get; set; }

        private object currentMemoStamp;
        private object headMemoStamp;
        private CampaignRevisionReference headMemo;

        /// <summary>
        /// Re-reads the campaign's current committed head from this snapshot's
        /// store under the catalog/store leases and verifies it is still the
        /// committed head. The snapshot's own <see cref="Reference"/> is admission
        /// evidence only and is never assumed current.
        /// </summary>
        internal bool TryReadCurrentHead(out CampaignRevisionReference head,
            out CheckpointPublicationFailure failure)
        {
            head = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            CheckpointStagedCandidate candidate;
            lock (gate)
            {
                candidate = verified;
                if (candidate == null) return false;
            }

            // The host reads its head through here once per currentness check
            // (see CampaignOperationBinding.ReadCurrentHead). A head read
            // successfully stands while the memo stamp is unchanged and this
            // snapshot is still open; a failure is never kept.
            Func<object> stampSource = MemoStampSource;
            object stamp = stampSource?.Invoke();
            if (stamp != null && ReferenceEquals(stamp, headMemoStamp))
            {
                CampaignRevisionReference memo = headMemo;
                lock (gate)
                {
                    if (memo != null && ReferenceEquals(verified, candidate))
                    {
                        head = memo;
                        failure = CheckpointPublicationFailure.None;
                        return true;
                    }
                }
            }
            headMemoStamp = null;
            headMemo = null;

            bool read;
            using (MemoCheckScope?.Invoke())
                read = TryReadCurrentHeadCore(candidate, out head, out failure);
            if (!read) return false;
            if (stamp != null && ReferenceEquals(stamp, stampSource?.Invoke()))
            {
                headMemo = head;
                headMemoStamp = stamp;
            }
            return true;
        }

        private bool TryReadCurrentHeadCore(CheckpointStagedCandidate candidate,
            out CampaignRevisionReference head,
            out CheckpointPublicationFailure failure)
        {
            head = null;
            failure = CheckpointPublicationFailure.InvalidRoot;
            try
            {
                string storeRoot = Path.GetFullPath(publicationRoot);
                bool managedStore = CheckpointReplicaInstallStore
                    .TryGetManagedCatalogRootForStoreRoot(storeRoot,
                        out string catalogRoot, out Guid storeId);
                CheckpointPublicationLease catalogLease = null;
                ActiveCampaignSelectionRecord selected = null;

                if (managedStore)
                {
                    if (!CheckpointPublicationLease.TryAcquire(catalogRoot,
                            out catalogLease, out failure)) return false;
                }

                using (catalogLease)
                {
                    if (managedStore &&
                        (!ActiveCampaignSelectionStore
                            .TryReestablishRetiredDispositionUnderLease(
                                catalogRoot, Reference.CampaignId,
                                publicationFiles) ||
                         !ActiveCampaignSelectionStore
                            .TryReadSelectionReadOnlyUnderLease(catalogRoot,
                                Reference.CampaignId, publicationFiles,
                                out selected) || selected == null ||
                         selected.StoreId != storeId ||
                         selected.CampaignId != Reference.CampaignId))
                    {
                        failure = CheckpointPublicationFailure.SelectionRejected;
                        return false;
                    }

                    if (!CheckpointPublicationLease.TryAcquire(storeRoot,
                            out CheckpointPublicationLease storeLease, out failure))
                        return false;
                    using (storeLease)
                    {
                        if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                                Reference.CampaignId,
                                out CampaignRevisionReference observed, out failure) ||
                            observed == null)
                            return false;

                        if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(
                                storeRoot, observed, publicationFiles,
                                out CheckpointCommittedSnapshot verifiedHead,
                                out failure) || verifiedHead == null)
                            return false;
                        using (verifiedHead)
                        {
                            if (verifiedHead.Reference == null ||
                                !verifiedHead.Reference.Equals(observed))
                            {
                                failure = CheckpointPublicationFailure.HeadMismatch;
                                return false;
                            }
                        }

                        // Storage reads can invoke trusted test adapters. Re-read
                        // both catalog selection and store head while their
                        // catalog-to-store leases remain held.
                        if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                                Reference.CampaignId,
                                out CampaignRevisionReference finalHead, out failure) ||
                            finalHead == null || !observed.Equals(finalHead))
                        {
                            if (failure == CheckpointPublicationFailure.None)
                                failure = CheckpointPublicationFailure.HeadMismatch;
                            return false;
                        }

                        if (managedStore &&
                            (!ActiveCampaignSelectionStore
                                .TryReestablishRetiredDispositionUnderLease(
                                    catalogRoot, Reference.CampaignId,
                                    publicationFiles) ||
                             !ActiveCampaignSelectionStore
                                .TryReadSelectionReadOnlyUnderLease(catalogRoot,
                                    Reference.CampaignId, publicationFiles,
                                    out ActiveCampaignSelectionRecord finalSelection) ||
                             finalSelection == null ||
                             !selected.ExactlyEquals(finalSelection) ||
                             finalSelection.StoreId != storeId))
                        {
                            failure = CheckpointPublicationFailure.SelectionRejected;
                            return false;
                        }

                        lock (gate)
                        {
                            if (!ReferenceEquals(verified, candidate))
                            {
                                failure = CheckpointPublicationFailure.ContentMismatch;
                                return false;
                            }
                        }

                        head = observed;
                        failure = CheckpointPublicationFailure.None;
                        return true;
                    }
                }
            }
            catch (Exception)
            {
                head = null;
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Opens and verifies the exact retained parent manifest named by this
        /// snapshot's lineage. Historical bytes are checked against their own
        /// committed reference; this does not make them the current head.
        /// </summary>
        internal bool TryReadExactHistoricalManifest(
            CampaignRevisionReference expectedReference,
            out CheckpointManifest historicalManifest)
        {
            CheckpointStagedCandidate candidate;
            lock (gate)
            {
                candidate = verified;
                if (candidate == null)
                {
                    historicalManifest = null;
                    return false;
                }
            }

            if (!CheckpointPublicationStore.TryReadHistoricalManifest(
                publicationRoot, expectedReference, publicationFiles,
                out CheckpointManifest loaded))
            {
                historicalManifest = null;
                return false;
            }
            lock (gate)
            {
                if (!ReferenceEquals(verified, candidate))
                {
                    historicalManifest = null;
                    return false;
                }
                historicalManifest = loaded;
                return true;
            }
        }

        /// <summary>
        /// Returns the exact immediate parent manifest from bounded witness custody.
        /// This is distinct from historical container lookup: it does not establish
        /// arbitrary historical commitment or membership.
        /// </summary>
        internal bool TryReadExactParentManifest(
            CampaignRevisionReference expectedReference,
            out CheckpointManifest parentManifest)
        {
            CheckpointStagedCandidate candidate;
            lock (gate)
            {
                candidate = verified;
                if (candidate == null)
                {
                    parentManifest = null;
                    return false;
                }
            }

            CheckpointTransitionWitness witness = TransitionWitness;
            CheckpointManifest parent = witness?.ParentManifest;
            if (expectedReference == null || witness == null || parent == null ||
                !witness.ChildReference.Equals(Reference) ||
                !witness.MatchesChild(candidate.Manifest) ||
                witness.ParentReference == null || !witness.ParentReference.Equals(expectedReference))
            {
                parentManifest = null;
                return false;
            }

            lock (gate)
            {
                if (!ReferenceEquals(verified, candidate))
                {
                    parentManifest = null;
                    return false;
                }
                parentManifest = parent;
                return true;
            }
        }

        /// <summary>
        /// Opens a bounded, read-only, non-seekable view of one exact component in
        /// the verified manifest. The supplied component must match its role,
        /// character owner and blob descriptor exactly.
        /// </summary>
        public Stream OpenComponentRead(CheckpointComponentReference component)
        {
            lock (gate)
            {
                RequireOpen();
                return verified.OpenComponentRead(component);
            }
        }

        /// <summary>
        /// Opens the exact manifest-declared state bytes for an enrolled character.
        /// Steam ID zero and unknown characters are rejected; no other character's
        /// record is substituted.
        /// </summary>
        public Stream OpenCharacterRead(ulong steamId)
        {
            if (steamId == 0UL)
                throw new ArgumentOutOfRangeException(nameof(steamId));
            lock (gate)
            {
                RequireOpen();
                for (int i = 0; i < Manifest.CharacterCount; i++)
                {
                    if (Manifest.GetCharacter(i).SteamId == steamId)
                        return verified.OpenComponentRead(Manifest.GetComponent(5 + i));
                }
                throw new ArgumentException("Character is not retained by this checkpoint.",
                    nameof(steamId));
            }
        }

        /// <summary>
        /// Opens an independent bounded, read-only, non-seekable view of the full
        /// verified container, beginning at byte zero.
        /// </summary>
        public Stream OpenContainerRead()
        {
            lock (gate)
            {
                RequireOpen();
                return verified.OpenContainerRead();
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                CheckpointStagedCandidate owned = verified;
                verified = null;
                // The candidate invalidates existing views before closing its
                // handle, so they stay invalid even if the close itself throws.
                if (owned != null) owned.Dispose();
            }
        }

        private void RequireOpen()
        {
            if (verified == null)
                throw new ObjectDisposedException(nameof(CheckpointCommittedSnapshot));
        }
    }
}
