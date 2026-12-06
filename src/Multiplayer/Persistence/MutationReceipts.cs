using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum MutationReceiptsMode : byte
    {
        Bootstrap = 1,
        ClosedInterval = 2,
        RestoredInterval = 3
    }

    public enum MutationReceiptDisposition : byte
    {
        Applied = 1,
        Rejected = 2,
        SupersededByExactCheckpoint = 3
    }

    public enum MutationReceiptParticipantKind : byte
    {
        ExistingCharacter = 1,
        NewEnrollment = 2
    }

    public enum MutationReceiptsHistoricalSemantics : byte
    {
        ReceiptComponentDecodedUnverified = 1,
        OutcomeUnavailableRequiresReentry = 2
    }

    public enum MutationReceiptsFailure
    {
        None,
        InvalidMode,
        InvalidLineage,
        InvalidBase,
        InvalidParticipants,
        InvalidJournal,
        InvalidTerminalReceipts,
        MissingParticipant,
        ParticipantMismatch,
        WrongOuterCheckpoint,
        IntentBaseMismatch,
        UnresolvedIntent,
        AffectedActorNotActive,
        AffectedActorHasNoBaseRecord,
        TooManyIntents,
        TooManyBytes,
        NonCanonicalOrder,
        MalformedPayload,
        UnsupportedVersion,
        InvalidChecksum,
        InvalidHistoricalState
    }

    /// <summary>
    /// One active character's exact owner revision at the interval base and
    /// its single revision in the containing checkpoint. This is passive
    /// component data; it does not prove a frozen participant cut or authorize
    /// a live mutation.
    /// </summary>
    public sealed class MutationReceiptParticipantRevision
    {
        private MutationReceiptParticipantRevision(MutationReceiptParticipantKind kind,
            ulong actorSteamId,
            ulong expectedCharacterRevision, ulong resultingCharacterRevision)
        {
            Kind = kind;
            ActorSteamId = actorSteamId;
            ExpectedCharacterRevision = expectedCharacterRevision;
            ResultingCharacterRevision = resultingCharacterRevision;
        }

        public MutationReceiptParticipantKind Kind { get; }
        public ulong ActorSteamId { get; }
        public ulong ExpectedCharacterRevision { get; }
        public ulong ResultingCharacterRevision { get; }

        public static bool TryCreate(ulong actorSteamId, ulong expectedCharacterRevision,
            ulong resultingCharacterRevision, out MutationReceiptParticipantRevision participant)
        {
            participant = null;
            if (actorSteamId == 0UL || expectedCharacterRevision == 0UL ||
                expectedCharacterRevision == ulong.MaxValue ||
                resultingCharacterRevision != expectedCharacterRevision + 1UL) return false;
            participant = new MutationReceiptParticipantRevision(
                MutationReceiptParticipantKind.ExistingCharacter, actorSteamId,
                expectedCharacterRevision, resultingCharacterRevision);
            return true;
        }

        /// <summary>
        /// Describes a newly enrolled character carried by this checkpoint.
        /// Its real record starts at revision 1; it cannot own or be affected by
        /// a durable intent until a later interval.
        /// </summary>
        public static bool TryCreateEnrollment(ulong actorSteamId,
            out MutationReceiptParticipantRevision participant)
        {
            participant = null;
            if (actorSteamId == 0UL) return false;
            participant = new MutationReceiptParticipantRevision(
                MutationReceiptParticipantKind.NewEnrollment, actorSteamId, 0UL, 1UL);
            return true;
        }
    }

    /// <summary>
    /// Versioned passive persistence component for one bootstrap, closed
    /// mutation interval, or whole-interval restoration. It preserves the
    /// original operation journal and exact checkpoint references. Decoding or
    /// validating this value does not establish a live cut, active session,
    /// native-state admission, or checkpoint publication authority.
    /// </summary>
    public sealed class MutationReceipts
    {
        public const int MaximumParticipants = 4;
        private readonly MutationReceiptParticipantRevision[] participants;
        private readonly ActorOperationKey[] supersededKeys;

        private MutationReceipts(byte encodingVersion, MutationReceiptsMode mode, CampaignLineage outerLineage,
            CampaignRevisionReference baseHead, CampaignRevisionReference supersededBy,
            ActorOperationJournal journal, ActorOperationTerminalReceiptSet terminalReceipts,
            MutationReceiptParticipantRevision[] ownedParticipants,
            ActorOperationKey[] ownedSupersededKeys)
        {
            EncodingVersion = encodingVersion;
            Mode = mode;
            CampaignId = outerLineage.CampaignId;
            OuterRevision = outerLineage.Revision;
            OuterLineageKind = outerLineage.Kind;
            OuterParent = outerLineage.Parent;
            BaseHead = baseHead;
            SupersededBy = supersededBy;
            Journal = journal;
            TerminalReceipts = terminalReceipts;
            participants = ownedParticipants;
            supersededKeys = ownedSupersededKeys;
        }

        public MutationReceiptsMode Mode { get; }
        /// <summary>The exact component frame version retained by decode.</summary>
        public byte EncodingVersion { get; }
        public Guid CampaignId { get; }
        public ulong OuterRevision { get; }
        public CampaignLineageKind OuterLineageKind { get; }
        public CampaignRevisionReference OuterParent { get; }
        /// <summary>The immutable original base shared by a closed interval.</summary>
        public CampaignRevisionReference BaseHead { get; }
        /// <summary>The exact checkpoint whose whole-state copy superseded unresolved work.</summary>
        public CampaignRevisionReference SupersededBy { get; }
        public ActorOperationJournal Journal { get; }
        public ActorOperationTerminalReceiptSet TerminalReceipts { get; }
        public int ParticipantCount => participants.Length;
        public int SupersededIntentCount => supersededKeys.Length;
        public MutationReceiptParticipantRevision GetParticipant(int index) => participants[index];
        public ActorOperationKey GetSupersededKey(int index) => supersededKeys[index];

        /// <summary>
        /// Creates the empty interval carried by the first NewCampaign or Fork
        /// checkpoint. A fork's exact selected source remains the lineage parent.
        /// </summary>
        public static bool TryCreateBootstrap(CampaignLineage outerLineage,
            out MutationReceipts component, out MutationReceiptsFailure failure)
        {
            component = null;
            failure = MutationReceiptsFailure.InvalidLineage;
            if (outerLineage == null || outerLineage.Revision != 1UL ||
                (outerLineage.Kind != CampaignLineageKind.NewCampaign &&
                 outerLineage.Kind != CampaignLineageKind.Fork) ||
                (outerLineage.Kind == CampaignLineageKind.NewCampaign && outerLineage.Parent != null) ||
                (outerLineage.Kind == CampaignLineageKind.Fork && outerLineage.Parent == null)) return false;

            component = new MutationReceipts(MutationReceiptsCodec.Version,
                MutationReceiptsMode.Bootstrap, outerLineage,
                null, null, ActorOperationJournal.CreateEmpty(),
                ActorOperationTerminalReceiptSet.CreateEmpty(),
                new MutationReceiptParticipantRevision[0], new ActorOperationKey[0]);
            failure = MutationReceiptsFailure.None;
            return true;
        }

        /// <summary>
        /// Creates a complete interval whose intents were all frozen against the
        /// same exact head H and whose terminal receipts are all bound to H+1.
        /// The caller must separately establish the real stopped-admission cut.
        /// </summary>
        public static bool TryCreateClosedInterval(CampaignRevisionReference baseHead,
            CampaignLineage outerLineage,
            IReadOnlyList<MutationReceiptParticipantRevision> activeParticipants,
            ActorOperationJournal journal, ActorOperationTerminalReceiptSet terminalReceipts,
            out MutationReceipts component, out MutationReceiptsFailure failure)
        {
            component = null;
            failure = MutationReceiptsFailure.InvalidBase;
            if (baseHead == null || baseHead.Revision == ulong.MaxValue) return false;
            failure = MutationReceiptsFailure.WrongOuterCheckpoint;
            if (!IsExactContinuation(baseHead, outerLineage)) return false;
            if (!TryFreezeParticipants(activeParticipants,
                    out MutationReceiptParticipantRevision[] frozenParticipants, out failure)) return false;
            if (!ValidateInterval(baseHead, outerLineage, frozenParticipants, journal,
                    terminalReceipts, out failure)) return false;

            component = new MutationReceipts(MutationReceiptsCodec.Version,
                MutationReceiptsMode.ClosedInterval,
                outerLineage, baseHead, null, journal, terminalReceipts,
                frozenParticipants, new ActorOperationKey[0]);
            failure = MutationReceiptsFailure.None;
            return true;
        }

        /// <summary>
        /// Preserves every original intent and observed progress while recording
        /// that whole-state restoration from the exact original base H superseded
        /// the interval. Later-descendant recovery requires a separate verified
        /// ancestry and active-session integration and is intentionally refused.
        /// </summary>
        public static bool TryCreateRestoredInterval(CampaignRevisionReference originalBaseHead,
            CampaignRevisionReference supersededBy,
            CampaignLineage outerLineage,
            IReadOnlyList<MutationReceiptParticipantRevision> activeParticipants,
            ActorOperationJournal journal,
            out MutationReceipts component, out MutationReceiptsFailure failure)
        {
            component = null;
            failure = MutationReceiptsFailure.InvalidBase;
            if (originalBaseHead == null || originalBaseHead.Revision == ulong.MaxValue ||
                supersededBy == null || !originalBaseHead.Equals(supersededBy)) return false;
            failure = MutationReceiptsFailure.WrongOuterCheckpoint;
            if (!IsExactContinuation(supersededBy, outerLineage)) return false;
            if (!TryFreezeParticipants(activeParticipants,
                    out MutationReceiptParticipantRevision[] frozenParticipants, out failure)) return false;
            if (!ValidateOriginalJournal(originalBaseHead, frozenParticipants, journal,
                    false, false, false, out failure)) return false;

            var keys = new ActorOperationKey[journal.Count];
            for (int i = 0; i < keys.Length; i++) keys[i] = journal.GetIntent(i).Key;
            component = new MutationReceipts(MutationReceiptsCodec.Version,
                MutationReceiptsMode.RestoredInterval,
                outerLineage, originalBaseHead, supersededBy, journal,
                ActorOperationTerminalReceiptSet.CreateEmpty(), frozenParticipants, keys);
            failure = MutationReceiptsFailure.None;
            return true;
        }

        /// <summary>
        /// Validates only the passive outer lineage fields. A typed checkpoint
        /// reader must separately bind participants and characters to the
        /// manifest and prove its cut; this check is not checkpoint authority.
        /// </summary>
        public bool TryValidateOuterLineage(CampaignLineage lineage,
            out MutationReceiptsFailure failure)
        {
            failure = MutationReceiptsFailure.InvalidLineage;
            if (lineage == null ||
                !HasSameLineage(lineage, CampaignId, OuterRevision,
                    OuterLineageKind, OuterParent)) return false;
            failure = MutationReceiptsFailure.None;
            return true;
        }

        public bool TryGetDisposition(ActorOperationKey key,
            out MutationReceiptDisposition disposition)
        {
            disposition = default(MutationReceiptDisposition);
            if (key == null) return false;
            if (Mode == MutationReceiptsMode.RestoredInterval)
            {
                int index = IndexOf(supersededKeys, key);
                if (index < 0) return false;
                disposition = MutationReceiptDisposition.SupersededByExactCheckpoint;
                return true;
            }
            if (Mode == MutationReceiptsMode.ClosedInterval)
            {
                for (int i = 0; i < TerminalReceipts.Count; i++)
                {
                    ActorOperationTerminalReceipt receipt = TerminalReceipts.GetReceipt(i);
                    if (!receipt.Key.Equals(key)) continue;
                    disposition = receipt.Outcome == ActorOperationProgressState.AppliedProvisional
                        ? MutationReceiptDisposition.Applied : MutationReceiptDisposition.Rejected;
                    return true;
                }
            }
            return false;
        }

        private static bool ValidateInterval(CampaignRevisionReference baseHead,
            CampaignLineage outerLineage,
            MutationReceiptParticipantRevision[] activeParticipants,
            ActorOperationJournal journal, ActorOperationTerminalReceiptSet terminalReceipts,
            out MutationReceiptsFailure failure)
        {
            failure = MutationReceiptsFailure.InvalidJournal;
            if (journal == null) return false;
            failure = MutationReceiptsFailure.InvalidTerminalReceipts;
            if (terminalReceipts == null || terminalReceipts.Count != journal.Count ||
                !terminalReceipts.TryValidateIntentBindings(journal, out _)) return false;
            if (!ValidateOriginalJournal(baseHead, activeParticipants, journal,
                    true, true, true, out failure)) return false;
            for (int i = 0; i < journal.Count; i++)
            {
                ActorOperationIntent intent = journal.GetIntent(i);
                ActorOperationTerminalReceipt receipt = terminalReceipts.GetReceipt(i);
                if (!receipt.Key.Equals(intent.Key) || !receipt.Matches(intent) ||
                    receipt.CheckpointCampaignId != outerLineage.CampaignId ||
                    receipt.CheckpointRevision != outerLineage.Revision)
                {
                    failure = MutationReceiptsFailure.InvalidTerminalReceipts;
                    return false;
                }
                if (!journal.TryGetProgress(intent.Key, out ActorOperationProgress progress) ||
                    (progress.State != ActorOperationProgressState.AppliedProvisional &&
                     progress.State != ActorOperationProgressState.RejectedProvisional))
                {
                    failure = MutationReceiptsFailure.UnresolvedIntent;
                    return false;
                }
            }
            failure = MutationReceiptsFailure.None;
            return true;
        }

        private static bool ValidateOriginalJournal(CampaignRevisionReference baseHead,
            MutationReceiptParticipantRevision[] activeParticipants,
            ActorOperationJournal journal, bool requireResolved, bool allowEnrollment,
            bool allowEmptyJournal,
            out MutationReceiptsFailure failure)
        {
            failure = MutationReceiptsFailure.InvalidJournal;
            if (journal == null || (!allowEmptyJournal && journal.Count == 0) || activeParticipants == null ||
                activeParticipants.Length == 0) return false;
            if (!allowEnrollment)
            {
                for (int i = 0; i < activeParticipants.Length; i++)
                    if (activeParticipants[i].Kind !=
                        MutationReceiptParticipantKind.ExistingCharacter)
                    {
                        failure = MutationReceiptsFailure.InvalidParticipants;
                        return false;
                    }
            }
            if (journal.Count > ActorOperationJournal.MaximumIntents)
            {
                failure = MutationReceiptsFailure.TooManyIntents;
                return false;
            }
            int aggregatePayloadBytes = 0;
            for (int i = 0; i < journal.Count; i++)
            {
                ActorOperationIntent intent = journal.GetIntent(i);
                if (intent == null || intent.Key == null || intent.BaseHead == null)
                {
                    failure = MutationReceiptsFailure.InvalidJournal;
                    return false;
                }
                if (intent.PayloadLength > ActorOperationJournal.MaximumAggregatePayloadBytes -
                    aggregatePayloadBytes)
                {
                    failure = MutationReceiptsFailure.TooManyBytes;
                    return false;
                }
                aggregatePayloadBytes += intent.PayloadLength;
                if (!intent.BaseHead.Equals(baseHead))
                {
                    failure = MutationReceiptsFailure.IntentBaseMismatch;
                    return false;
                }
                int ownerIndex = IndexOf(activeParticipants, intent.Key.ActorSteamId);
                if (ownerIndex < 0)
                {
                    failure = MutationReceiptsFailure.MissingParticipant;
                    return false;
                }
                if (activeParticipants[ownerIndex].Kind !=
                        MutationReceiptParticipantKind.ExistingCharacter ||
                    activeParticipants[ownerIndex].ExpectedCharacterRevision !=
                        intent.ExpectedCharacterRevision)
                {
                    failure = MutationReceiptsFailure.ParticipantMismatch;
                    return false;
                }
                for (int actorIndex = 0; actorIndex < intent.AffectedActorCount; actorIndex++)
                {
                    int affectedIndex = IndexOf(activeParticipants,
                        intent.GetAffectedActor(actorIndex));
                    if (affectedIndex < 0)
                    {
                        failure = MutationReceiptsFailure.AffectedActorNotActive;
                        return false;
                    }
                    if (activeParticipants[affectedIndex].Kind !=
                        MutationReceiptParticipantKind.ExistingCharacter)
                    {
                        failure = MutationReceiptsFailure.AffectedActorHasNoBaseRecord;
                        return false;
                    }
                }
                if (requireResolved && (!journal.TryGetProgress(intent.Key,
                        out ActorOperationProgress progress) ||
                    (progress.State != ActorOperationProgressState.AppliedProvisional &&
                     progress.State != ActorOperationProgressState.RejectedProvisional)))
                {
                    failure = MutationReceiptsFailure.UnresolvedIntent;
                    return false;
                }
            }
            failure = MutationReceiptsFailure.None;
            return true;
        }

        private static bool TryFreezeParticipants(
            IReadOnlyList<MutationReceiptParticipantRevision> input,
            out MutationReceiptParticipantRevision[] frozen, out MutationReceiptsFailure failure)
        {
            frozen = null;
            failure = MutationReceiptsFailure.InvalidParticipants;
            if (input == null) return false;

            int count;
            try { count = input.Count; }
            catch (Exception) { return false; }
            if (count <= 0 || count > MaximumParticipants) return false;

            var values = new MutationReceiptParticipantRevision[count];
            try
            {
                for (int i = 0; i < count; i++) values[i] = input[i];
            }
            catch (Exception)
            {
                failure = MutationReceiptsFailure.InvalidParticipants;
                return false;
            }

            ulong previous = 0UL;
            for (int i = 0; i < values.Length; i++)
            {
                MutationReceiptParticipantRevision current = values[i];
                bool validRevisions = current != null &&
                    (current.Kind == MutationReceiptParticipantKind.ExistingCharacter
                        ? current.ExpectedCharacterRevision > 0UL &&
                            current.ExpectedCharacterRevision < ulong.MaxValue &&
                            current.ResultingCharacterRevision == current.ExpectedCharacterRevision + 1UL
                        : current.Kind == MutationReceiptParticipantKind.NewEnrollment &&
                            current.ExpectedCharacterRevision == 0UL &&
                            current.ResultingCharacterRevision == 1UL);
                if (current == null || !validRevisions || current.ActorSteamId <= previous)
                {
                    failure = i > 0 && current != null && current.ActorSteamId <= previous
                        ? MutationReceiptsFailure.NonCanonicalOrder
                        : MutationReceiptsFailure.InvalidParticipants;
                    return false;
                }
                previous = current.ActorSteamId;
            }
            frozen = values;
            failure = MutationReceiptsFailure.None;
            return true;
        }

        private static bool IsExactContinuation(CampaignRevisionReference parent,
            CampaignLineage lineage)
        {
            return parent != null && lineage != null &&
                lineage.Kind == CampaignLineageKind.Continue &&
                lineage.CampaignId == parent.CampaignId &&
                parent.Revision != ulong.MaxValue && lineage.Revision == parent.Revision + 1UL &&
                lineage.Parent != null && lineage.Parent.Equals(parent);
        }

        private static bool HasSameLineage(CampaignLineage lineage, Guid campaignId,
            ulong revision, CampaignLineageKind kind, CampaignRevisionReference parent)
        {
            if (lineage == null || lineage.CampaignId != campaignId ||
                lineage.Revision != revision || lineage.Kind != kind) return false;
            return ReferenceEquals(lineage.Parent, null)
                ? parent == null
                : parent != null && lineage.Parent.Equals(parent);
        }

        private static int IndexOf(ActorOperationKey[] values, ActorOperationKey key)
        {
            int low = 0, high = values.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                int order = values[middle].CompareTo(key);
                if (order == 0) return middle;
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }

        private static int IndexOf(MutationReceiptParticipantRevision[] values, ulong actorSteamId)
        {
            int low = 0, high = values.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                int order = values[middle].ActorSteamId.CompareTo(actorSteamId);
                if (order == 0) return middle;
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }

        internal static bool TryCreateDecoded(byte encodingVersion, MutationReceiptsMode mode,
            CampaignLineage outerLineage, CampaignRevisionReference baseHead,
            CampaignRevisionReference supersededBy,
            MutationReceiptParticipantRevision[] decodedParticipants,
            ActorOperationJournal journal, ActorOperationTerminalReceiptSet terminalReceipts,
            ActorOperationKey[] decodedSupersededKeys,
            out MutationReceipts component, out MutationReceiptsFailure failure)
        {
            component = null;
            failure = MutationReceiptsFailure.InvalidMode;
            if (outerLineage == null || decodedParticipants == null || journal == null ||
                terminalReceipts == null || decodedSupersededKeys == null)
            {
                failure = MutationReceiptsFailure.MalformedPayload;
                return false;
            }
            switch (mode)
            {
                case MutationReceiptsMode.Bootstrap:
                    if (baseHead != null || supersededBy != null || decodedParticipants.Length != 0 ||
                        decodedSupersededKeys.Length != 0 || journal.Count != 0 ||
                        terminalReceipts.Count != 0)
                        return false;
                    if (!TryCreateBootstrap(outerLineage, out component, out failure)) return false;
                    component = new MutationReceipts(encodingVersion, component.Mode,
                        outerLineage, null, null, component.Journal,
                        component.TerminalReceipts, new MutationReceiptParticipantRevision[0],
                        new ActorOperationKey[0]);
                    return true;
                case MutationReceiptsMode.ClosedInterval:
                    if (supersededBy != null || decodedSupersededKeys.Length != 0)
                        return false;
                    if (!TryCreateClosedInterval(baseHead, outerLineage, decodedParticipants,
                            journal, terminalReceipts, out component, out failure)) return false;
                    component = new MutationReceipts(encodingVersion, component.Mode,
                        outerLineage, component.BaseHead, null, component.Journal,
                        component.TerminalReceipts, CopyParticipants(component),
                        new ActorOperationKey[0]);
                    return true;
                case MutationReceiptsMode.RestoredInterval:
                    if (terminalReceipts.Count != 0 || decodedSupersededKeys.Length != journal.Count)
                        return false;
                    for (int i = 0; i < decodedSupersededKeys.Length; i++)
                        if (decodedSupersededKeys[i] == null ||
                            !decodedSupersededKeys[i].Equals(journal.GetIntent(i).Key))
                        {
                            failure = MutationReceiptsFailure.InvalidJournal;
                            return false;
                        }
                    if (!TryCreateRestoredInterval(baseHead, supersededBy, outerLineage,
                            decodedParticipants, journal, out component, out failure)) return false;
                    component = new MutationReceipts(encodingVersion, component.Mode,
                        outerLineage, component.BaseHead, component.SupersededBy,
                        component.Journal, component.TerminalReceipts,
                        CopyParticipants(component), CopySupersededKeys(component));
                    return true;
                default:
                    return false;
            }
        }

        private static MutationReceiptParticipantRevision[] CopyParticipants(MutationReceipts source)
        {
            var copy = new MutationReceiptParticipantRevision[source.ParticipantCount];
            for (int i = 0; i < copy.Length; i++) copy[i] = source.GetParticipant(i);
            return copy;
        }

        private static ActorOperationKey[] CopySupersededKeys(MutationReceipts source)
        {
            var copy = new ActorOperationKey[source.SupersededIntentCount];
            for (int i = 0; i < copy.Length; i++) copy[i] = source.GetSupersededKey(i);
            return copy;
        }

        internal static bool TryValidateDecodedOuterLineage(Guid campaignId, ulong revision,
            CampaignLineageKind kind, CampaignRevisionReference parent,
            out CampaignLineage lineage, out MutationReceiptsFailure failure)
        {
            lineage = null;
            failure = MutationReceiptsFailure.InvalidLineage;
            if (!CampaignLineage.TryCreate(campaignId, revision, kind, parent,
                    out lineage, out _)) return false;
            failure = MutationReceiptsFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Read classification for checkpoint receipt bytes. A decoded component is
    /// still unverified historical content, not proof of membership or terminal
    /// authority. Missing retained outcome or proof requires exact current
    /// checkpoint reentry, regardless of the component's schema version.
    /// </summary>
    public sealed class MutationReceiptsHistoricalRead
    {
        private MutationReceiptsHistoricalRead(MutationReceiptsHistoricalSemantics semantics,
            MutationReceipts component)
        {
            Semantics = semantics;
            Component = component;
        }

        public MutationReceiptsHistoricalSemantics Semantics { get; }
        public MutationReceipts Component { get; }

        public static bool TryCreateDecodedContentOnly(MutationReceipts component,
            out MutationReceiptsHistoricalRead read)
        {
            read = null;
            if (component == null) return false;
            read = new MutationReceiptsHistoricalRead(
                MutationReceiptsHistoricalSemantics.ReceiptComponentDecodedUnverified, component);
            return true;
        }

        /// <summary>
        /// Use when verified history or retained receipt evidence is unavailable.
        /// This status is a denial/reentry instruction, never evidence that no
        /// operation existed. Malformed or unsupported current bytes remain a
        /// decode failure and must not be mapped to this status.
        /// </summary>
        public static MutationReceiptsHistoricalRead OutcomeUnavailableRequiresReentry()
            => new MutationReceiptsHistoricalRead(
                MutationReceiptsHistoricalSemantics.OutcomeUnavailableRequiresReentry, null);
    }
}
