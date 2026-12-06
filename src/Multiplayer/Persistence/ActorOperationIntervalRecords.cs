using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum ActorOperationIntervalFailure
    {
        None,
        InitializationRequired,
        RecoveryRequired,
        InvalidPath,
        PathRejected,
        WriterBusy,
        WrongStore,
        SelectionChanged,
        CorruptRecord,
        InvalidBirth,
        InvalidSnapshot,
        InvalidOperation,
        ConflictingState,
        CapacityExceeded,
        StorageFailure
    }

    internal enum ActorOperationIntervalMutationOutcome : byte
    {
        None = 0,
        Persisted = 1,
        AlreadyRecorded = 2
    }

    internal enum ActorOperationIntervalRetirementDisposition : byte
    {
        CommittedClosed = 1,
        RestoredAtBase = 2,
        VerifiedHistoricalChild = 3
    }

    internal enum ActorOperationIntervalMutationKind : byte
    {
        AddPrepared = 1,
        CloseDescendants = 2,
        MarkStarted = 3,
        RecordApplied = 4,
        RecordUncertain = 5,
        RejectPrepared = 6
    }

    /// <summary>
    /// Exact owner/revision/blob descriptor for one active character in the
    /// interval's bounded active census. It is not the full retained-character
    /// set of a checkpoint manifest and is not a live actor capability.
    /// </summary>
    internal sealed class ActorOperationIntervalCharacterDescriptor
    {
        private readonly byte[] stateHash;

        private ActorOperationIntervalCharacterDescriptor(ulong actorSteamId,
            ulong revision, ushort formatVersion, ulong byteLength, byte[] ownedHash)
        {
            ActorSteamId = actorSteamId;
            Revision = revision;
            FormatVersion = formatVersion;
            ByteLength = byteLength;
            stateHash = ownedHash;
        }

        internal ulong ActorSteamId { get; }
        internal ulong Revision { get; }
        internal ushort FormatVersion { get; }
        internal ulong ByteLength { get; }
        internal byte[] GetStateHash() => (byte[])stateHash.Clone();

        internal static bool TryCreate(ulong actorSteamId, ulong revision,
            ushort formatVersion, ulong byteLength, byte[] stateHash,
            out ActorOperationIntervalCharacterDescriptor descriptor)
        {
            descriptor = null;
            if (actorSteamId == 0 || revision == 0 || formatVersion == 0 ||
                byteLength == 0 || byteLength > CheckpointManifest.MaxCharacterBytes ||
                stateHash == null || stateHash.Length != 32 || !HasNonzeroByte(stateHash)) return false;
            descriptor = new ActorOperationIntervalCharacterDescriptor(actorSteamId,
                revision, formatVersion, byteLength, (byte[])stateHash.Clone());
            return true;
        }

        internal static bool TryFromCheckpointCharacter(CheckpointCharacterReference character,
            out ActorOperationIntervalCharacterDescriptor descriptor)
        {
            descriptor = null;
            return character != null && TryCreate(character.SteamId, character.Revision,
                character.State.FormatVersion, character.State.ByteLength,
                character.State.GetHash(), out descriptor);
        }

        internal bool ExactlyEquals(ActorOperationIntervalCharacterDescriptor other)
            => other != null && ActorSteamId == other.ActorSteamId && Revision == other.Revision &&
                FormatVersion == other.FormatVersion && ByteLength == other.ByteLength &&
                ActorOperationIntervalCodec.BytesEqual(stateHash, other.stateHash);

        private static bool HasNonzeroByte(byte[] bytes)
        {
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>
    /// Immutable storage identity for one interval. Character descriptors are
    /// the active census subset (at most four actors); a checkpoint may retain
    /// additional inactive characters. This record cannot authorize a live
    /// interval or establish that initialization was the first use.
    /// </summary>
    internal sealed class ActorOperationIntervalBirth
    {
        internal const int AbsoluteMaximumParticipantCount = 4;
        internal const int AbsoluteMaximumIntentCount = 1024;
        internal const int AbsoluteMaximumPayloadBytes = 16 * 1024 * 1024;

        private readonly byte[] selectionAnchorDigest;
        private readonly byte[] previousRetirementDigest;
        private readonly ActorOperationIntervalCharacterDescriptor[] characters;
        private readonly ulong[] eligibleActors;

        private ActorOperationIntervalBirth(Guid intervalId, Guid catalogAnchorId,
            Guid storeId, Guid campaignId, CampaignRevisionReference baseHead,
            ulong selectionGeneration, CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind selectionAnchorKind,
            byte[] ownedSelectionAnchorDigest,
            ActorOperationIntervalCharacterDescriptor[] ownedCharacters,
            ulong[] ownedEligibleActors, ushort maximumIntents,
            uint maximumAggregatePayloadBytes, ushort maximumDescendants,
            Guid publicationOperationId, Guid publicationStageId,
            Guid previousRetirementId, byte[] ownedPreviousRetirementDigest)
        {
            IntervalId = intervalId;
            CatalogAnchorId = catalogAnchorId;
            StoreId = storeId;
            CampaignId = campaignId;
            BaseHead = baseHead;
            SelectionGeneration = selectionGeneration;
            SelectionAnchor = selectionAnchor;
            SelectionAnchorKind = selectionAnchorKind;
            selectionAnchorDigest = ownedSelectionAnchorDigest;
            characters = ownedCharacters;
            eligibleActors = ownedEligibleActors;
            MaximumIntents = maximumIntents;
            MaximumAggregatePayloadBytes = maximumAggregatePayloadBytes;
            MaximumDescendants = maximumDescendants;
            PublicationOperationId = publicationOperationId;
            PublicationStageId = publicationStageId;
            PreviousRetirementId = previousRetirementId;
            previousRetirementDigest = ownedPreviousRetirementDigest;
        }

        internal Guid IntervalId { get; }
        internal Guid CatalogAnchorId { get; }
        internal Guid StoreId { get; }
        internal Guid CampaignId { get; }
        internal CampaignRevisionReference BaseHead { get; }
        internal ulong SelectionGeneration { get; }
        internal CampaignRevisionReference SelectionAnchor { get; }
        internal ActiveCampaignSelectionAnchorKind SelectionAnchorKind { get; }
        internal ushort MaximumIntents { get; }
        internal uint MaximumAggregatePayloadBytes { get; }
        internal ushort MaximumDescendants { get; }
        internal Guid PublicationOperationId { get; }
        internal Guid PublicationStageId { get; }
        internal Guid PreviousRetirementId { get; }
        internal int CharacterCount => characters.Length;
        internal int EligibleActorCount => eligibleActors.Length;
        internal bool HasPreviousRetirement => PreviousRetirementId != Guid.Empty;
        internal ActorOperationIntervalCharacterDescriptor GetCharacter(int index) => characters[index];
        internal ulong GetEligibleActor(int index) => eligibleActors[index];
        internal byte[] GetSelectionAnchorDigest() => (byte[])selectionAnchorDigest.Clone();
        internal byte[] GetPreviousRetirementDigest() => (byte[])previousRetirementDigest.Clone();

        internal bool TryGetCharacter(ulong actorSteamId,
            out ActorOperationIntervalCharacterDescriptor descriptor)
        {
            for (int i = 0; i < characters.Length; i++)
            {
                if (characters[i].ActorSteamId != actorSteamId) continue;
                descriptor = characters[i];
                return true;
            }
            descriptor = null;
            return false;
        }

        internal bool IsEligibleActor(ulong actorSteamId)
        {
            for (int i = 0; i < eligibleActors.Length; i++)
                if (eligibleActors[i] == actorSteamId) return true;
            return false;
        }

        internal static bool TryCreate(Guid intervalId, Guid catalogAnchorId,
            Guid storeId, Guid campaignId, CampaignRevisionReference baseHead,
            ulong selectionGeneration, CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind selectionAnchorKind,
            byte[] selectionAnchorDigest,
            IReadOnlyList<ActorOperationIntervalCharacterDescriptor> characters,
            IReadOnlyList<ulong> eligibleActors, ushort maximumIntents,
            uint maximumAggregatePayloadBytes, ushort maximumDescendants,
            Guid publicationOperationId, Guid publicationStageId,
            Guid previousRetirementId, byte[] previousRetirementDigest,
            out ActorOperationIntervalBirth birth)
        {
            birth = null;
            if (intervalId == Guid.Empty || catalogAnchorId == Guid.Empty || storeId == Guid.Empty ||
                campaignId == Guid.Empty || baseHead == null || baseHead.CampaignId != campaignId ||
                selectionGeneration == 0 || selectionAnchor == null ||
                selectionAnchor.CampaignId != campaignId || selectionAnchor.Revision == 0 ||
                selectionAnchorKind != ActiveCampaignSelectionAnchorKind.ReplicaInstall &&
                    selectionAnchorKind != ActiveCampaignSelectionAnchorKind.LocalCommit ||
                selectionAnchorDigest == null || selectionAnchorDigest.Length != 32 ||
                !HasNonzeroByte(selectionAnchorDigest) || characters == null || eligibleActors == null ||
                characters.Count < 1 || characters.Count > AbsoluteMaximumParticipantCount ||
                eligibleActors.Count != characters.Count || maximumIntents < 1 ||
                maximumIntents > AbsoluteMaximumIntentCount || maximumAggregatePayloadBytes < 1 ||
                maximumAggregatePayloadBytes > AbsoluteMaximumPayloadBytes || maximumDescendants > maximumIntents ||
                publicationOperationId == Guid.Empty || publicationStageId == Guid.Empty ||
                (previousRetirementId == Guid.Empty) != (previousRetirementDigest == null) ||
                previousRetirementDigest != null && (previousRetirementDigest.Length != 32 ||
                    !HasNonzeroByte(previousRetirementDigest))) return false;

            var frozenCharacters = new ActorOperationIntervalCharacterDescriptor[characters.Count];
            var frozenActors = new ulong[eligibleActors.Count];
            ulong prior = 0;
            for (int i = 0; i < frozenCharacters.Length; i++)
            {
                ActorOperationIntervalCharacterDescriptor character = characters[i];
                ulong actor = eligibleActors[i];
                if (character == null || character.ActorSteamId <= prior || actor != character.ActorSteamId)
                    return false;
                frozenCharacters[i] = character;
                frozenActors[i] = actor;
                prior = actor;
            }

            birth = new ActorOperationIntervalBirth(intervalId, catalogAnchorId, storeId,
                campaignId, baseHead, selectionGeneration, selectionAnchor, selectionAnchorKind,
                (byte[])selectionAnchorDigest.Clone(), frozenCharacters, frozenActors,
                maximumIntents, maximumAggregatePayloadBytes, maximumDescendants,
                publicationOperationId, publicationStageId, previousRetirementId,
                previousRetirementDigest == null ? null : (byte[])previousRetirementDigest.Clone());
            return true;
        }

        internal static byte[] Digest(ActorOperationIntervalBirth birth)
            => ActorOperationIntervalCodec.DigestBirth(birth);

        private static bool HasNonzeroByte(byte[] bytes)
        {
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>
    /// Durable closure of a root's exact predeclared descendant tree. The digest
    /// names existing immutable intents; it is not a count-only promise or proof
    /// that future callbacks/effects have completed.
    /// </summary>
    internal sealed class ActorOperationIntervalChildBudget
    {
        private readonly byte[] descendantDigest;

        private ActorOperationIntervalChildBudget(ActorOperationKey rootKey,
            ushort descendantCount, uint descendantPayloadBytes, byte[] ownedDigest)
        {
            RootKey = rootKey;
            DescendantCount = descendantCount;
            DescendantPayloadBytes = descendantPayloadBytes;
            descendantDigest = ownedDigest;
        }

        internal ActorOperationKey RootKey { get; }
        internal ushort DescendantCount { get; }
        internal uint DescendantPayloadBytes { get; }
        internal byte[] GetDescendantDigest() => (byte[])descendantDigest.Clone();

        internal static bool TryCreate(ActorOperationKey rootKey,
            ushort descendantCount, uint descendantPayloadBytes, byte[] digest,
            out ActorOperationIntervalChildBudget budget)
        {
            budget = null;
            if (rootKey == null || digest == null || digest.Length != 32 || !HasNonzeroByte(digest))
                return false;
            budget = new ActorOperationIntervalChildBudget(rootKey, descendantCount,
                descendantPayloadBytes, (byte[])digest.Clone());
            return true;
        }

        internal bool ExactlyEquals(ActorOperationIntervalChildBudget other)
            => other != null && RootKey.Equals(other.RootKey) &&
                DescendantCount == other.DescendantCount &&
                DescendantPayloadBytes == other.DescendantPayloadBytes &&
                ActorOperationIntervalCodec.BytesEqual(descendantDigest, other.descendantDigest);

        private static bool HasNonzeroByte(byte[] bytes)
        {
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>Immutable sequence in one initialized interval's journal history.</summary>
    internal sealed class ActorOperationIntervalSnapshot
    {
        private readonly byte[] birthDigest;
        private readonly byte[] previousSnapshotDigest;
        private readonly ActorOperationIntervalChildBudget[] childBudgets;

        private ActorOperationIntervalSnapshot(Guid intervalId, Guid transactionId, ulong sequence,
            byte[] ownedBirthDigest, byte[] ownedPreviousSnapshotDigest,
            ActorOperationJournal journal,
            ActorOperationIntervalChildBudget[] ownedChildBudgets)
        {
            IntervalId = intervalId;
            TransactionId = transactionId;
            Sequence = sequence;
            birthDigest = ownedBirthDigest;
            previousSnapshotDigest = ownedPreviousSnapshotDigest;
            Journal = journal;
            childBudgets = ownedChildBudgets;
        }

        internal Guid IntervalId { get; }
        internal Guid TransactionId { get; }
        internal ulong Sequence { get; }
        internal ActorOperationJournal Journal { get; }
        internal int ChildBudgetCount => childBudgets.Length;
        internal byte[] GetBirthDigest() => (byte[])birthDigest.Clone();
        internal byte[] GetPreviousSnapshotDigest() => (byte[])previousSnapshotDigest.Clone();
        internal ActorOperationIntervalChildBudget GetChildBudget(int index) => childBudgets[index];

        internal bool TryGetChildBudget(ActorOperationKey rootKey,
            out ActorOperationIntervalChildBudget budget)
        {
            for (int i = 0; i < childBudgets.Length; i++)
            {
                if (!childBudgets[i].RootKey.Equals(rootKey)) continue;
                budget = childBudgets[i];
                return true;
            }
            budget = null;
            return false;
        }

        internal static bool TryCreate(Guid intervalId, Guid transactionId, ulong sequence,
            byte[] birthDigest, byte[] previousSnapshotDigest,
            ActorOperationJournal journal,
            IReadOnlyList<ActorOperationIntervalChildBudget> childBudgets,
            out ActorOperationIntervalSnapshot snapshot)
        {
            snapshot = null;
            if (intervalId == Guid.Empty || sequence == 0 ||
                (sequence == 1) != (transactionId == Guid.Empty) || birthDigest == null ||
                birthDigest.Length != 32 || !HasNonzeroByte(birthDigest) ||
                previousSnapshotDigest == null || previousSnapshotDigest.Length != 32 ||
                (sequence == 1 && HasNonzeroByte(previousSnapshotDigest)) ||
                (sequence > 1 && !HasNonzeroByte(previousSnapshotDigest)) ||
                journal == null || childBudgets == null ||
                childBudgets.Count > ActorOperationIntervalBirth.AbsoluteMaximumIntentCount) return false;

            var frozen = new ActorOperationIntervalChildBudget[childBudgets.Count];
            for (int i = 0; i < frozen.Length; i++)
            {
                ActorOperationIntervalChildBudget budget = childBudgets[i];
                if (budget == null || budget.RootKey == null ||
                    i > 0 && frozen[i - 1].RootKey.CompareTo(budget.RootKey) >= 0) return false;
                frozen[i] = budget;
            }
            snapshot = new ActorOperationIntervalSnapshot(intervalId, transactionId, sequence,
                (byte[])birthDigest.Clone(), (byte[])previousSnapshotDigest.Clone(), journal,
                frozen);
            return true;
        }

        internal static byte[] Digest(ActorOperationIntervalSnapshot snapshot)
            => ActorOperationIntervalCodec.DigestSnapshot(snapshot);

        private static bool HasNonzeroByte(byte[] bytes)
        {
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>
    /// Independent catalog-side anchor for the active initialized interval and
    /// exact compact state digest. It is storage data; callers still need the concrete held
    /// selection lease and live coordinator authority for any action.
    /// </summary>
    internal sealed class ActorOperationIntervalCatalogAnchor
    {
        private readonly byte[] birthDigest;
        private readonly byte[] snapshotDigest;
        private readonly byte[] selectionAnchorDigest;

        internal ActorOperationIntervalCatalogAnchor(Guid catalogAnchorId,
            Guid intervalId, Guid storeId, Guid campaignId, ulong selectionGeneration,
            CampaignRevisionReference selectionAnchor,
            ActiveCampaignSelectionAnchorKind selectionAnchorKind,
            byte[] ownedSelectionAnchorDigest, CampaignRevisionReference baseHead,
            byte[] ownedBirthDigest, ulong snapshotSequence, byte[] ownedSnapshotDigest,
            Guid transactionId)
        {
            CatalogAnchorId = catalogAnchorId;
            IntervalId = intervalId;
            StoreId = storeId;
            CampaignId = campaignId;
            SelectionGeneration = selectionGeneration;
            SelectionAnchor = selectionAnchor;
            SelectionAnchorKind = selectionAnchorKind;
            selectionAnchorDigest = ownedSelectionAnchorDigest;
            BaseHead = baseHead;
            birthDigest = ownedBirthDigest;
            SnapshotSequence = snapshotSequence;
            snapshotDigest = ownedSnapshotDigest;
            TransactionId = transactionId;
        }

        internal Guid CatalogAnchorId { get; }
        internal Guid IntervalId { get; }
        internal Guid StoreId { get; }
        internal Guid CampaignId { get; }
        internal ulong SelectionGeneration { get; }
        internal CampaignRevisionReference SelectionAnchor { get; }
        internal ActiveCampaignSelectionAnchorKind SelectionAnchorKind { get; }
        internal CampaignRevisionReference BaseHead { get; }
        internal ulong SnapshotSequence { get; }
        internal Guid TransactionId { get; }
        internal byte[] GetSelectionAnchorDigest() => (byte[])selectionAnchorDigest.Clone();
        internal byte[] GetBirthDigest() => (byte[])birthDigest.Clone();
        internal byte[] GetSnapshotDigest() => (byte[])snapshotDigest.Clone();

        internal static bool TryCreate(ActorOperationIntervalBirth birth,
            ActorOperationIntervalSnapshot snapshot,
            Guid transactionId,
            out ActorOperationIntervalCatalogAnchor anchor)
        {
            anchor = null;
            if (birth == null || snapshot == null || snapshot.IntervalId != birth.IntervalId ||
                !ActorOperationIntervalCodec.BytesEqual(snapshot.GetBirthDigest(),
                    ActorOperationIntervalBirth.Digest(birth)) ||
                !ActorOperationIntervalCodec.TryEncodeSnapshot(snapshot, out byte[] snapshotBytes) ||
                (snapshot.Sequence == 1) != (transactionId == Guid.Empty) ||
                (snapshot.Sequence > 1 && transactionId == Guid.Empty)) return false;
            byte[] snapshotDigest = ActorOperationIntervalCodec.Sha256(snapshotBytes);
            anchor = new ActorOperationIntervalCatalogAnchor(birth.CatalogAnchorId,
                birth.IntervalId, birth.StoreId, birth.CampaignId, birth.SelectionGeneration,
                birth.SelectionAnchor, birth.SelectionAnchorKind,
                birth.GetSelectionAnchorDigest(), birth.BaseHead,
                ActorOperationIntervalBirth.Digest(birth), snapshot.Sequence, snapshotDigest,
                transactionId);
            return true;
        }

        internal bool MatchesBirth(ActorOperationIntervalBirth birth)
            => birth != null && CatalogAnchorId == birth.CatalogAnchorId &&
                IntervalId == birth.IntervalId && StoreId == birth.StoreId &&
                CampaignId == birth.CampaignId && SelectionGeneration == birth.SelectionGeneration &&
                SelectionAnchor.Equals(birth.SelectionAnchor) &&
                SelectionAnchorKind == birth.SelectionAnchorKind &&
                BaseHead.Equals(birth.BaseHead) &&
                ActorOperationIntervalCodec.BytesEqual(selectionAnchorDigest,
                    birth.GetSelectionAnchorDigest()) &&
                ActorOperationIntervalCodec.BytesEqual(birthDigest,
                    ActorOperationIntervalBirth.Digest(birth));

        internal bool ExactlyEquals(ActorOperationIntervalCatalogAnchor other)
            => other != null && CatalogAnchorId == other.CatalogAnchorId &&
                IntervalId == other.IntervalId && StoreId == other.StoreId &&
                CampaignId == other.CampaignId && SelectionGeneration == other.SelectionGeneration &&
                SelectionAnchor.Equals(other.SelectionAnchor) &&
                SelectionAnchorKind == other.SelectionAnchorKind &&
                BaseHead.Equals(other.BaseHead) && SnapshotSequence == other.SnapshotSequence &&
                TransactionId == other.TransactionId &&
                ActorOperationIntervalCodec.BytesEqual(selectionAnchorDigest,
                    other.selectionAnchorDigest) &&
                ActorOperationIntervalCodec.BytesEqual(birthDigest, other.birthDigest) &&
                ActorOperationIntervalCodec.BytesEqual(snapshotDigest, other.snapshotDigest);

        private static bool HasNonzeroByte(byte[] bytes)
        {
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>
    /// Durable CAS intent for one compact-state transition. Recovery may finish this
    /// exact transition forward from retained immutable intent and transition records; it never
    /// guesses a state from an orphan snapshot or rolls the catalog anchor back.
    /// </summary>
    internal sealed class ActorOperationIntervalMutationTransaction
    {
        private readonly byte[] previousSnapshotDigest;
        private readonly byte[] previousCatalogAnchorDigest;
        private readonly byte[] nextSnapshotDigest;
        private readonly byte[] nextCatalogAnchorDigest;

        private ActorOperationIntervalMutationTransaction(Guid transactionId,
            Guid intervalId, ulong sequence, byte[] ownedPreviousSnapshotDigest,
            byte[] ownedPreviousCatalogAnchorDigest, byte[] ownedNextSnapshotDigest,
            byte[] ownedNextCatalogAnchorDigest, ActorOperationIntervalMutationKind kind,
            ActorOperationKey key, ActorOperationProgressState expectedState,
            ActorOperationProgressState nextState)
        {
            TransactionId = transactionId;
            IntervalId = intervalId;
            Sequence = sequence;
            previousSnapshotDigest = ownedPreviousSnapshotDigest;
            previousCatalogAnchorDigest = ownedPreviousCatalogAnchorDigest;
            nextSnapshotDigest = ownedNextSnapshotDigest;
            nextCatalogAnchorDigest = ownedNextCatalogAnchorDigest;
            Kind = kind;
            Key = key;
            ExpectedState = expectedState;
            NextState = nextState;
        }

        internal Guid TransactionId { get; }
        internal Guid IntervalId { get; }
        internal ulong Sequence { get; }
        internal ActorOperationIntervalMutationKind Kind { get; }
        internal ActorOperationKey Key { get; }
        internal ActorOperationProgressState ExpectedState { get; }
        internal ActorOperationProgressState NextState { get; }
        internal byte[] GetPreviousSnapshotDigest() => (byte[])previousSnapshotDigest.Clone();
        internal byte[] GetPreviousCatalogAnchorDigest() => (byte[])previousCatalogAnchorDigest.Clone();
        internal byte[] GetNextSnapshotDigest() => (byte[])nextSnapshotDigest.Clone();
        internal byte[] GetNextCatalogAnchorDigest() => (byte[])nextCatalogAnchorDigest.Clone();

        internal static bool TryCreate(Guid transactionId, Guid intervalId, ulong sequence,
            byte[] previousSnapshotDigest, byte[] previousCatalogAnchorDigest,
            byte[] nextSnapshotDigest, byte[] nextCatalogAnchorDigest,
            ActorOperationIntervalMutationKind kind, ActorOperationKey key,
            ActorOperationProgressState expectedState, ActorOperationProgressState nextState,
            out ActorOperationIntervalMutationTransaction transaction)
        {
            transaction = null;
            if (transactionId == Guid.Empty || intervalId == Guid.Empty || sequence < 2 ||
                !IsDigest(previousSnapshotDigest) || !IsDigest(previousCatalogAnchorDigest) ||
                !IsDigest(nextSnapshotDigest) || !IsDigest(nextCatalogAnchorDigest) ||
                !IsValidMutation(kind, expectedState, nextState) || key == null ||
                key.IntentId == Guid.Empty) return false;
            transaction = new ActorOperationIntervalMutationTransaction(transactionId,
                intervalId, sequence, (byte[])previousSnapshotDigest.Clone(),
                (byte[])previousCatalogAnchorDigest.Clone(), (byte[])nextSnapshotDigest.Clone(),
                (byte[])nextCatalogAnchorDigest.Clone(), kind, key, expectedState, nextState);
            return true;
        }

        private static bool IsValidMutation(ActorOperationIntervalMutationKind kind,
            ActorOperationProgressState expectedState, ActorOperationProgressState nextState)
        {
            switch (kind)
            {
                case ActorOperationIntervalMutationKind.AddPrepared:
                case ActorOperationIntervalMutationKind.CloseDescendants:
                    return expectedState == ActorOperationProgressState.Prepared &&
                        nextState == ActorOperationProgressState.Prepared;
                case ActorOperationIntervalMutationKind.MarkStarted:
                    return expectedState == ActorOperationProgressState.Prepared &&
                        nextState == ActorOperationProgressState.Started;
                case ActorOperationIntervalMutationKind.RecordApplied:
                    return expectedState == ActorOperationProgressState.Started &&
                        nextState == ActorOperationProgressState.AppliedProvisional;
                case ActorOperationIntervalMutationKind.RecordUncertain:
                    return expectedState == ActorOperationProgressState.Started &&
                        nextState == ActorOperationProgressState.Uncertain;
                case ActorOperationIntervalMutationKind.RejectPrepared:
                    return expectedState == ActorOperationProgressState.Prepared &&
                        nextState == ActorOperationProgressState.RejectedProvisional;
                default:
                    return false;
            }
        }

        private static bool IsDigest(byte[] bytes)
        {
            if (bytes == null || bytes.Length != 32) return false;
            bool any = false;
            for (int i = 0; i < bytes.Length; i++) any |= bytes[i] != 0;
            return any;
        }
    }

    /// <summary>
    /// Passive canonical description of a closed cut. This record can be
    /// encoded/decoded as data, but the interval store exposes no operation that
    /// accepts it as proof or retires a journal from it.
    /// </summary>
    internal sealed class ActorOperationIntervalSealRecord
    {
        private readonly byte[] birthDigest;
        private readonly byte[] journalDigest;
        private readonly byte[] cutObservationDigest;
        private readonly byte[] terminalSetDigest;

        private ActorOperationIntervalSealRecord(Guid intervalId, byte[] ownedBirthDigest,
            ulong snapshotSequence, byte[] ownedJournalDigest,
            byte[] ownedCutObservationDigest, byte[] ownedTerminalSetDigest,
            Guid publicationOperationId, Guid publicationStageId)
        {
            IntervalId = intervalId;
            birthDigest = ownedBirthDigest;
            SnapshotSequence = snapshotSequence;
            journalDigest = ownedJournalDigest;
            cutObservationDigest = ownedCutObservationDigest;
            terminalSetDigest = ownedTerminalSetDigest;
            PublicationOperationId = publicationOperationId;
            PublicationStageId = publicationStageId;
        }

        internal Guid IntervalId { get; }
        internal ulong SnapshotSequence { get; }
        internal Guid PublicationOperationId { get; }
        internal Guid PublicationStageId { get; }
        internal byte[] GetBirthDigest() => (byte[])birthDigest.Clone();
        internal byte[] GetJournalDigest() => (byte[])journalDigest.Clone();
        internal byte[] GetCutObservationDigest() => (byte[])cutObservationDigest.Clone();
        internal byte[] GetTerminalSetDigest() => (byte[])terminalSetDigest.Clone();

        internal static bool TryCreate(Guid intervalId, byte[] birthDigest,
            ulong snapshotSequence, byte[] journalDigest, byte[] cutObservationDigest,
            byte[] terminalSetDigest, Guid publicationOperationId,
            Guid publicationStageId, out ActorOperationIntervalSealRecord seal)
        {
            seal = null;
            if (intervalId == Guid.Empty || !IsDigest(birthDigest) || snapshotSequence == 0 ||
                !IsDigest(journalDigest) || !IsDigest(cutObservationDigest) ||
                !IsDigest(terminalSetDigest) || publicationOperationId == Guid.Empty ||
                publicationStageId == Guid.Empty) return false;
            seal = new ActorOperationIntervalSealRecord(intervalId,
                (byte[])birthDigest.Clone(), snapshotSequence,
                (byte[])journalDigest.Clone(), (byte[])cutObservationDigest.Clone(),
                (byte[])terminalSetDigest.Clone(), publicationOperationId, publicationStageId);
            return true;
        }

        private static bool IsDigest(byte[] bytes) => bytes != null && bytes.Length == 32;
    }

    /// <summary>
    /// Passive immutable retirement record format. No storage API in this slice
    /// creates or consumes this type; a future proof-backed transaction must
    /// retain the original keys and unique archive locator.
    /// </summary>
    internal sealed class ActorOperationIntervalRetirementRecord
    {
        private readonly byte[] birthDigest;
        private readonly byte[] sealDigest;
        private readonly byte[] journalDigest;
        private readonly byte[] receiptComponentDigest;

        private ActorOperationIntervalRetirementRecord(Guid retirementId,
            Guid intervalId, byte[] ownedBirthDigest, byte[] ownedSealDigest,
            byte[] ownedJournalDigest,
            ActorOperationIntervalRetirementDisposition disposition,
            CampaignRevisionReference committedReference,
            byte[] ownedReceiptComponentDigest, string historyLocator)
        {
            RetirementId = retirementId;
            IntervalId = intervalId;
            birthDigest = ownedBirthDigest;
            sealDigest = ownedSealDigest;
            journalDigest = ownedJournalDigest;
            Disposition = disposition;
            CommittedReference = committedReference;
            receiptComponentDigest = ownedReceiptComponentDigest;
            HistoryLocator = historyLocator;
        }

        internal Guid RetirementId { get; }
        internal Guid IntervalId { get; }
        internal ActorOperationIntervalRetirementDisposition Disposition { get; }
        internal CampaignRevisionReference CommittedReference { get; }
        internal string HistoryLocator { get; }
        internal byte[] GetBirthDigest() => (byte[])birthDigest.Clone();
        internal byte[] GetSealDigest() => (byte[])sealDigest.Clone();
        internal byte[] GetJournalDigest() => (byte[])journalDigest.Clone();
        internal byte[] GetReceiptComponentDigest() => (byte[])receiptComponentDigest.Clone();

        internal static bool TryCreate(Guid retirementId, Guid intervalId,
            byte[] birthDigest, byte[] sealDigest, byte[] journalDigest,
            ActorOperationIntervalRetirementDisposition disposition,
            CampaignRevisionReference committedReference,
            byte[] receiptComponentDigest, string historyLocator,
            out ActorOperationIntervalRetirementRecord retirement)
        {
            retirement = null;
            if (retirementId == Guid.Empty || intervalId == Guid.Empty || !IsDigest(birthDigest) ||
                !IsDigest(sealDigest) || !IsDigest(journalDigest) ||
                disposition != ActorOperationIntervalRetirementDisposition.CommittedClosed &&
                    disposition != ActorOperationIntervalRetirementDisposition.RestoredAtBase &&
                    disposition != ActorOperationIntervalRetirementDisposition.VerifiedHistoricalChild ||
                committedReference == null || !IsDigest(receiptComponentDigest) ||
                !IsSafeHistoryLocator(historyLocator)) return false;
            retirement = new ActorOperationIntervalRetirementRecord(retirementId, intervalId,
                (byte[])birthDigest.Clone(), (byte[])sealDigest.Clone(),
                (byte[])journalDigest.Clone(), disposition, committedReference,
                (byte[])receiptComponentDigest.Clone(), historyLocator);
            return true;
        }

        private static bool IsDigest(byte[] bytes) => bytes != null && bytes.Length == 32;

        internal static bool IsSafeHistoryLocator(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 256 || value[0] == '/' ||
                value.IndexOf('\\') >= 0 || value.IndexOf(':') >= 0) return false;
            string[] parts = value.Split('/');
            for (int i = 0; i < parts.Length; i++)
                if (parts[i].Length == 0 || parts[i] == "." || parts[i] == "..") return false;
            return true;
        }
    }

    internal sealed class ActorOperationIntervalState
    {
        internal ActorOperationIntervalState(ActorOperationIntervalBirth birth,
            ActorOperationIntervalSnapshot snapshot,
            ActorOperationIntervalCatalogAnchor anchor,
            IReadOnlyList<byte[]> anchorHistoryBytes = null)
        {
            Birth = birth;
            Snapshot = snapshot;
            Anchor = anchor;
            if (anchorHistoryBytes == null)
            {
                AnchorHistoryBytes = new byte[0][];
                return;
            }
            var frozen = new byte[anchorHistoryBytes.Count][];
            for (int i = 0; i < frozen.Length; i++)
                frozen[i] = anchorHistoryBytes[i] == null ? null :
                    (byte[])anchorHistoryBytes[i].Clone();
            AnchorHistoryBytes = frozen;
        }

        internal ActorOperationIntervalBirth Birth { get; }
        internal ActorOperationIntervalSnapshot Snapshot { get; }
        internal ActorOperationIntervalCatalogAnchor Anchor { get; }
        internal IReadOnlyList<byte[]> AnchorHistoryBytes { get; }
    }
}
