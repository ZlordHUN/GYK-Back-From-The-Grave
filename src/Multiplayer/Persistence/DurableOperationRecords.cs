using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum DurableOperationFailure
    {
        None,
        InvalidKey,
        InvalidBase,
        InvalidParent,
        InvalidAdapter,
        InvalidPayload,
        InvalidActors,
        DuplicateKey,
        MissingParent,
        ParentMismatch,
        InvalidProgress,
        InvalidReceipt,
        FingerprintMismatch,
        NonCanonicalOrder,
        TooManyRecords,
        TooManyBytes,
        UnsupportedVersion,
        MalformedPayload,
        InvalidChecksum,
        StorageFailure,
        ConflictingState,
        InvalidScope
    }

    /// <summary>
    /// Which part of the saved state an on-disk intent or receipt claims to
    /// change (decision D2 of the host command path). Character is the only
    /// scope the first record version could express, so every record written
    /// before scopes existed reads as Character: the acting character's record
    /// advances by one revision. Campaign is a command that changed shared
    /// campaign state and no character: its intent lists no affected character
    /// and its receipt carries no character revision pair, so it never claims a
    /// personal change. CampaignAndCharacter changed both and keeps the
    /// Character rule. The values are those of the in-memory
    /// ActorOperationMutationScope, but the persistence code names no type of
    /// the operations code, so an adapter maps between the two by value. Zero
    /// is not a scope. The scope belongs to the command. That every active
    /// character's record advances once per save is a rule of the save and of
    /// its participant list (MutationReceipts), never of a scope.
    /// </summary>
    public enum DurableOperationScope : byte
    {
        Character = 1,
        Campaign = 2,
        CampaignAndCharacter = 3
    }

    /// <summary>Immutable semantic identity. Session epochs never participate.</summary>
    public sealed class ActorOperationKey : IEquatable<ActorOperationKey>, IComparable<ActorOperationKey>
    {
        private ActorOperationKey(Guid originCampaignId, ulong actorSteamId, Guid intentId)
        {
            OriginCampaignId = originCampaignId;
            ActorSteamId = actorSteamId;
            IntentId = intentId;
        }

        public Guid OriginCampaignId { get; }
        public ulong ActorSteamId { get; }
        public Guid IntentId { get; }

        public static bool TryCreate(Guid originCampaignId, ulong actorSteamId, Guid intentId,
            out ActorOperationKey key)
        {
            key = null;
            if (originCampaignId == Guid.Empty || actorSteamId == 0UL || intentId == Guid.Empty)
                return false;
            key = new ActorOperationKey(originCampaignId, actorSteamId, intentId);
            return true;
        }

        public int CompareTo(ActorOperationKey other)
        {
            if (ReferenceEquals(other, null)) return 1;
            int order = string.CompareOrdinal(OriginCampaignId.ToString("N"), other.OriginCampaignId.ToString("N"));
            if (order != 0) return order;
            order = ActorSteamId.CompareTo(other.ActorSteamId);
            return order != 0 ? order : string.CompareOrdinal(IntentId.ToString("N"), other.IntentId.ToString("N"));
        }

        public bool Equals(ActorOperationKey other) =>
            !ReferenceEquals(other, null) && OriginCampaignId == other.OriginCampaignId &&
            ActorSteamId == other.ActorSteamId && IntentId == other.IntentId;

        public override bool Equals(object obj) => Equals(obj as ActorOperationKey);
        public override int GetHashCode() => unchecked((OriginCampaignId.GetHashCode() * 397 ^ ActorSteamId.GetHashCode()) * 397 ^ IntentId.GetHashCode());
        public override string ToString() => OriginCampaignId.ToString("N") + "/" + ActorSteamId + "/" + IntentId.ToString("N");
    }

    /// <summary>
    /// Immutable input captured before an operation is sent or enters native code.
    /// Payload bytes are supplied by a code-owned adapter and are never rebuilt
    /// from live state when this intent is retried. The scope says which part
    /// of the saved state the operation may change: a Campaign intent lists no
    /// affected character, and every other scope lists at least the acting one.
    /// </summary>
    public sealed class ActorOperationIntent
    {
        public const int MaximumPayloadBytes = 64 * 1024;
        public const int MaximumAdapterIdBytes = 64;
        public const int MaximumAffectedActors = 4;

        private readonly byte[] canonicalPayload;
        private readonly byte[] payloadDigest;
        private readonly byte[] fingerprint;
        private readonly ulong[] affectedActors;

        private ActorOperationIntent(DurableOperationScope scope, ActorOperationKey key,
            ActorOperationKey parent,
            CampaignRevisionReference baseHead, ulong expectedCharacterRevision,
            string adapterId, uint adapterVersion, byte[] payload, ulong[] actors,
            byte[] digest, byte[] ownedFingerprint)
        {
            Scope = scope;
            Key = key;
            Parent = parent;
            BaseHead = baseHead;
            ExpectedCharacterRevision = expectedCharacterRevision;
            AdapterId = adapterId;
            AdapterVersion = adapterVersion;
            canonicalPayload = payload;
            payloadDigest = digest;
            affectedActors = actors;
            fingerprint = ownedFingerprint;
        }

        /// <summary>
        /// Character for every intent made without naming a scope, which is what
        /// every record written before scopes existed means.
        /// </summary>
        public DurableOperationScope Scope { get; }
        public ActorOperationKey Key { get; }
        public ActorOperationKey Parent { get; }
        public CampaignRevisionReference BaseHead { get; }
        public ulong ExpectedCharacterRevision { get; }
        public string AdapterId { get; }
        public uint AdapterVersion { get; }
        public int PayloadLength => canonicalPayload.Length;
        public int AffectedActorCount => affectedActors.Length;
        public byte[] GetCanonicalPayload() => (byte[])canonicalPayload.Clone();
        public byte[] GetPayloadDigest() => (byte[])payloadDigest.Clone();
        public byte[] GetFingerprint() => (byte[])fingerprint.Clone();
        public ulong GetAffectedActor(int index) => affectedActors[index];

        /// <summary>
        /// Exact semantic retry check. It includes the immutable base, parent,
        /// adapter/version, frozen payload, participant list and, for a scope
        /// other than Character, the scope through the fingerprint, while
        /// leaving current-session authentication separate.
        /// </summary>
        public bool Matches(ActorOperationIntent other)
        {
            return other != null && Key.Equals(other.Key) &&
                DurableOperationEncoding.BytesEqual(fingerprint, other.fingerprint);
        }

        /// <summary>
        /// An intent of the Character scope, which is the only scope a record
        /// could carry before scopes existed: the owner is among the one to four
        /// affected characters. Its fingerprint and encoding are unchanged.
        /// </summary>
        public static bool TryCreate(ActorOperationKey key, ActorOperationKey parent,
            CampaignRevisionReference baseHead, ulong expectedCharacterRevision,
            string adapterId, uint adapterVersion, byte[] canonicalPayload,
            IReadOnlyList<ulong> affectedActors, out ActorOperationIntent intent,
            out DurableOperationFailure failure)
        {
            return TryCreate(DurableOperationScope.Character, key, parent, baseHead,
                expectedCharacterRevision, adapterId, adapterVersion, canonicalPayload,
                affectedActors, out intent, out failure);
        }

        /// <summary>
        /// An intent of a stated scope. A Campaign intent must list no affected
        /// character, so it cannot claim to change any character's record;
        /// Character and CampaignAndCharacter keep the original rule that one to
        /// four affected characters are listed in ascending order and include the
        /// acting one. The owner's expected character revision is required for
        /// every scope, because the owner is still bound to its record at the
        /// interval base even when the command leaves that record alone.
        /// </summary>
        public static bool TryCreate(DurableOperationScope scope, ActorOperationKey key,
            ActorOperationKey parent,
            CampaignRevisionReference baseHead, ulong expectedCharacterRevision,
            string adapterId, uint adapterVersion, byte[] canonicalPayload,
            IReadOnlyList<ulong> affectedActors, out ActorOperationIntent intent,
            out DurableOperationFailure failure)
        {
            intent = null;
            failure = DurableOperationFailure.InvalidScope;
            if (!DurableOperationEncoding.IsDefinedScope(scope)) return false;
            failure = DurableOperationFailure.InvalidKey;
            if (key == null || key.IntentId == Guid.Empty || key.ActorSteamId == 0UL) return false;
            failure = DurableOperationFailure.InvalidBase;
            if (baseHead == null || baseHead.CampaignId != key.OriginCampaignId ||
                expectedCharacterRevision == 0UL) return false;
            failure = DurableOperationFailure.InvalidParent;
            if (parent != null && (!parent.OriginCampaignId.Equals(key.OriginCampaignId) ||
                parent.ActorSteamId != key.ActorSteamId || parent.IntentId == key.IntentId)) return false;
            failure = DurableOperationFailure.InvalidAdapter;
            if (!IsAdapterId(adapterId) || adapterVersion == 0U) return false;
            failure = DurableOperationFailure.InvalidPayload;
            if (canonicalPayload == null || canonicalPayload.Length > MaximumPayloadBytes) return false;
            failure = DurableOperationFailure.InvalidActors;
            bool campaignOnly = scope == DurableOperationScope.Campaign;
            if (affectedActors == null ||
                (campaignOnly ? affectedActors.Count != 0 : affectedActors.Count == 0) ||
                affectedActors.Count > MaximumAffectedActors) return false;
            var payload = (byte[])canonicalPayload.Clone();
            var actors = new ulong[affectedActors.Count];
            ulong previous = 0UL;
            bool includesActor = false;
            for (int i = 0; i < actors.Length; i++)
            {
                ulong actor = affectedActors[i];
                if (actor == 0UL || (i > 0 && actor <= previous)) return false;
                actors[i] = actor;
                previous = actor;
                includesActor |= actor == key.ActorSteamId;
            }
            if (!campaignOnly && !includesActor) return false;
            byte[] digest = DurableOperationEncoding.Sha256(payload);
            byte[] canonical = DurableOperationEncoding.EncodeIntentFields(key, parent, baseHead,
                expectedCharacterRevision, adapterId, adapterVersion, payload, actors);
            byte[] fingerprint = DurableOperationEncoding.IntentFingerprint(scope, canonical);
            intent = new ActorOperationIntent(scope, key, parent, baseHead,
                expectedCharacterRevision, adapterId, adapterVersion, payload, actors,
                digest, fingerprint);
            failure = DurableOperationFailure.None;
            return true;
        }

        internal static bool IsAdapterId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaximumAdapterIdBytes) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
                    !(c >= '0' && c <= '9') && c != '.' && c != '_' && c != '-') return false;
            }
            return true;
        }
    }

    public enum ActorOperationProgressState : byte
    {
        Prepared = 1,
        Started = 2,
        AppliedProvisional = 3,
        RejectedProvisional = 4,
        Uncertain = 5
    }

    public readonly struct ActorOperationProgress
    {
        public ActorOperationProgressState State { get; }
        public uint Sequence { get; }

        public ActorOperationProgress(ActorOperationProgressState state, uint sequence)
        {
            State = state;
            Sequence = sequence;
        }

        public static bool IsTransitionAllowed(ActorOperationProgressState current,
            ActorOperationProgressState next)
        {
            if (current == ActorOperationProgressState.Prepared)
                return next == ActorOperationProgressState.Started || next == ActorOperationProgressState.RejectedProvisional;
            if (current == ActorOperationProgressState.Started)
                return next == ActorOperationProgressState.AppliedProvisional ||
                    next == ActorOperationProgressState.RejectedProvisional || next == ActorOperationProgressState.Uncertain;
            return false;
        }
    }

    /// <summary>
    /// A terminal receipt embedded in a checkpoint. Its checkpoint campaign and
    /// revision identify where it was first included; it deliberately has no
    /// containing manifest digest, avoiding a self-hash cycle. Decoding it alone
    /// does not prove that checkpoint was committed or reopened. The scope is the
    /// scope of the intent it answers. Character and CampaignAndCharacter
    /// receipts carry the character revision pair, which goes up by exactly one
    /// because the save advances every active character once. A Campaign
    /// receipt carries no pair: it claims no change to any character, so both
    /// revision properties read zero and HasCharacterRevisionPair is false.
    /// </summary>
    public sealed class ActorOperationTerminalReceipt
    {
        private readonly byte[] fingerprint;

        private ActorOperationTerminalReceipt(DurableOperationScope scope,
            ActorOperationKey key, ActorOperationKey parent,
            byte[] ownedFingerprint, ActorOperationProgressState outcome,
            ulong expectedCharacterRevision, ulong resultingCharacterRevision,
            Guid checkpointCampaignId, ulong checkpointRevision)
        {
            Scope = scope;
            Key = key;
            Parent = parent;
            fingerprint = ownedFingerprint;
            Outcome = outcome;
            ExpectedCharacterRevision = expectedCharacterRevision;
            ResultingCharacterRevision = resultingCharacterRevision;
            CheckpointCampaignId = checkpointCampaignId;
            CheckpointRevision = checkpointRevision;
        }

        /// <summary>Character for every receipt made without naming a scope.</summary>
        public DurableOperationScope Scope { get; }
        public ActorOperationKey Key { get; }
        public ActorOperationKey Parent { get; }
        public ActorOperationProgressState Outcome { get; }
        /// <summary>The owner's revision at the interval base; zero when the receipt carries no pair.</summary>
        public ulong ExpectedCharacterRevision { get; }
        /// <summary>The owner's revision after the save; zero when the receipt carries no pair.</summary>
        public ulong ResultingCharacterRevision { get; }
        /// <summary>False only for a Campaign receipt.</summary>
        public bool HasCharacterRevisionPair => Scope != DurableOperationScope.Campaign;
        public Guid CheckpointCampaignId { get; }
        public ulong CheckpointRevision { get; }
        public byte[] GetFingerprint() => (byte[])fingerprint.Clone();

        /// <summary>A receipt of the Character scope, the only scope the first record version had.</summary>
        public static bool TryCreate(ActorOperationKey key, ActorOperationKey parent,
            byte[] intentFingerprint, ActorOperationProgressState outcome,
            ulong expectedCharacterRevision, ulong resultingCharacterRevision,
            Guid checkpointCampaignId, ulong checkpointRevision,
            out ActorOperationTerminalReceipt receipt, out DurableOperationFailure failure)
        {
            return TryCreate(DurableOperationScope.Character, key, parent, intentFingerprint,
                outcome, expectedCharacterRevision, resultingCharacterRevision,
                checkpointCampaignId, checkpointRevision, out receipt, out failure);
        }

        /// <summary>
        /// A receipt of a stated scope. Character and CampaignAndCharacter keep
        /// the +1 rule: the pair must be present and the result exactly one
        /// above the expected revision. A Campaign receipt must carry no pair,
        /// so both revisions are passed as zero and anything else is refused;
        /// it can then never state a character change that the command did
        /// not make.
        /// </summary>
        public static bool TryCreate(DurableOperationScope scope, ActorOperationKey key,
            ActorOperationKey parent,
            byte[] intentFingerprint, ActorOperationProgressState outcome,
            ulong expectedCharacterRevision, ulong resultingCharacterRevision,
            Guid checkpointCampaignId, ulong checkpointRevision,
            out ActorOperationTerminalReceipt receipt, out DurableOperationFailure failure)
        {
            receipt = null;
            failure = DurableOperationFailure.InvalidScope;
            if (!DurableOperationEncoding.IsDefinedScope(scope)) return false;
            failure = DurableOperationFailure.InvalidReceipt;
            bool pairIsValid = scope == DurableOperationScope.Campaign
                ? expectedCharacterRevision == 0UL && resultingCharacterRevision == 0UL
                : expectedCharacterRevision != 0UL && expectedCharacterRevision != ulong.MaxValue &&
                    resultingCharacterRevision == expectedCharacterRevision + 1UL;
            if (key == null || intentFingerprint == null || intentFingerprint.Length != 32 ||
                (outcome != ActorOperationProgressState.AppliedProvisional &&
                 outcome != ActorOperationProgressState.RejectedProvisional) ||
                !pairIsValid ||
                checkpointCampaignId != key.OriginCampaignId || checkpointRevision == 0UL) return false;
            if (parent != null && (parent.OriginCampaignId != key.OriginCampaignId ||
                parent.ActorSteamId != key.ActorSteamId || parent.IntentId == key.IntentId))
            {
                failure = DurableOperationFailure.InvalidParent;
                return false;
            }
            receipt = new ActorOperationTerminalReceipt(scope, key, parent,
                (byte[])intentFingerprint.Clone(), outcome, expectedCharacterRevision,
                resultingCharacterRevision, checkpointCampaignId, checkpointRevision);
            failure = DurableOperationFailure.None;
            return true;
        }

        public bool Matches(ActorOperationIntent intent)
        {
            if (intent == null || !Key.Equals(intent.Key) || !Equals(Parent, intent.Parent) ||
                Scope != intent.Scope) return false;
            if (HasCharacterRevisionPair &&
                ExpectedCharacterRevision != intent.ExpectedCharacterRevision) return false;
            byte[] other = intent.GetFingerprint();
            return DurableOperationEncoding.BytesEqual(fingerprint, other);
        }
    }

    public sealed class ActorOperationTerminalReceiptSet
    {
        public const int MaximumReceipts = 4096;
        private readonly ActorOperationTerminalReceipt[] receipts;
        private ActorOperationTerminalReceiptSet(ActorOperationTerminalReceipt[] owned) => receipts = owned;
        public int Count => receipts.Length;
        public ActorOperationTerminalReceipt GetReceipt(int index) => receipts[index];

        public static ActorOperationTerminalReceiptSet CreateEmpty() =>
            new ActorOperationTerminalReceiptSet(new ActorOperationTerminalReceipt[0]);

        public static bool TryCreate(IReadOnlyList<ActorOperationTerminalReceipt> sorted,
            out ActorOperationTerminalReceiptSet set, out DurableOperationFailure failure)
        {
            set = null;
            failure = DurableOperationFailure.TooManyRecords;
            if (sorted == null || sorted.Count > MaximumReceipts) return false;
            var copy = new ActorOperationTerminalReceipt[sorted.Count];
            var byKey = new Dictionary<ActorOperationKey, ActorOperationTerminalReceipt>();
            for (int i = 0; i < sorted.Count; i++)
            {
                ActorOperationTerminalReceipt current = sorted[i];
                if (current == null || current.Key == null)
                {
                    failure = DurableOperationFailure.InvalidReceipt;
                    return false;
                }
                if (i > 0)
                {
                    int order = sorted[i - 1].Key.CompareTo(current.Key);
                    if (order == 0) { failure = DurableOperationFailure.DuplicateKey; return false; }
                    if (order > 0) { failure = DurableOperationFailure.NonCanonicalOrder; return false; }
                }
                copy[i] = current;
                byKey.Add(current.Key, current);
            }
            for (int i = 0; i < copy.Length; i++)
            {
                ActorOperationKey parent = copy[i].Parent;
                if (parent != null && !byKey.ContainsKey(parent))
                {
                    failure = DurableOperationFailure.MissingParent;
                    return false;
                }
                if (parent != null)
                {
                    ActorOperationTerminalReceipt parentReceipt = byKey[parent];
                    if (!HasValidParentReceiptTemporal(parentReceipt, copy[i]))
                    {
                        failure = DurableOperationFailure.ParentMismatch;
                        return false;
                    }
                }
            }
            var positions = new Dictionary<ActorOperationKey, int>();
            for (int i = 0; i < copy.Length; i++) positions.Add(copy[i].Key, i);
            var colors = new byte[copy.Length];
            for (int i = 0; i < copy.Length; i++)
            {
                if (VisitParent(i, copy, positions, colors))
                {
                    failure = DurableOperationFailure.ParentMismatch;
                    return false;
                }
            }
            set = new ActorOperationTerminalReceiptSet(copy);
            failure = DurableOperationFailure.None;
            return true;
        }

        private static bool VisitParent(int index, ActorOperationTerminalReceipt[] values,
            Dictionary<ActorOperationKey, int> positions, byte[] colors)
        {
            if (colors[index] == 1) return true;
            if (colors[index] == 2) return false;
            colors[index] = 1;
            ActorOperationKey parent = values[index].Parent;
            if (parent != null && positions.TryGetValue(parent, out int parentIndex) &&
                VisitParent(parentIndex, values, positions, colors)) return true;
            colors[index] = 2;
            return false;
        }

        /// <summary>Checks data linkage only; checkpoint authority is a separate proof.</summary>
        public bool TryValidateIntentBindings(ActorOperationJournal journal,
            out DurableOperationFailure failure)
        {
            failure = DurableOperationFailure.InvalidReceipt;
            if (journal == null) return false;
            for (int i = 0; i < receipts.Length; i++)
            {
                ActorOperationProgress progress;
                if (!journal.TryGetProgress(receipts[i].Key, out progress))
                {
                    failure = DurableOperationFailure.InvalidReceipt;
                    return false;
                }
                ActorOperationIntent intent = journal.GetIntent(receipts[i].Key);
                if (!receipts[i].Matches(intent) ||
                    progress.State != receipts[i].Outcome ||
                    intent.BaseHead.Revision == ulong.MaxValue ||
                    receipts[i].CheckpointCampaignId != intent.BaseHead.CampaignId ||
                    receipts[i].CheckpointRevision != intent.BaseHead.Revision + 1UL)
                {
                    failure = DurableOperationFailure.FingerprintMismatch;
                    return false;
                }
                if (receipts[i].Parent != null)
                {
                    int parentIndex = IndexOf(receipts[i].Parent);
                    ActorOperationIntent parentIntent = journal.GetIntent(receipts[i].Parent);
                    if (parentIndex < 0 || parentIntent == null ||
                        !ActorOperationJournal.HasValidParentTemporal(parentIntent, intent) ||
                        !HasValidParentReceiptTemporal(receipts[parentIndex], receipts[i]))
                    {
                        failure = DurableOperationFailure.ParentMismatch;
                        return false;
                    }
                }
            }
            failure = DurableOperationFailure.None;
            return true;
        }

        private int IndexOf(ActorOperationKey key)
        {
            int low = 0, high = receipts.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) / 2);
                int order = receipts[middle].Key.CompareTo(key);
                if (order == 0) return middle;
                if (order < 0) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }

        private static bool HasValidParentReceiptTemporal(ActorOperationTerminalReceipt parent,
            ActorOperationTerminalReceipt child)
        {
            if (parent == null || child == null || parent.Key == null || child.Key == null ||
                parent.Key.OriginCampaignId != child.Key.OriginCampaignId ||
                parent.Key.ActorSteamId != child.Key.ActorSteamId ||
                parent.CheckpointCampaignId != child.CheckpointCampaignId) return false;
            if (child.CheckpointRevision < parent.CheckpointRevision) return false;
            // A Campaign receipt carries no character revision pair, so a link
            // with a Campaign receipt on either side has no pairs to compare and
            // is ordered by its checkpoint alone. The owner's revisions are
            // ordered by the intents' own parent check, which
            // TryValidateIntentBindings applies.
            if (!parent.HasCharacterRevisionPair || !child.HasCharacterRevisionPair) return true;
            if (child.CheckpointRevision == parent.CheckpointRevision)
                return child.ExpectedCharacterRevision == parent.ExpectedCharacterRevision &&
                    child.ResultingCharacterRevision == parent.ResultingCharacterRevision;
            // These monotonic checks apply only to keys linked by the explicit
            // same-actor, same-origin parent relation. They do not establish
            // checkpoint ancestry; the coordinator must prove that from heads.
            return child.ExpectedCharacterRevision >= parent.ResultingCharacterRevision;
        }
    }

    internal static class DurableOperationEncoding
    {
        private static readonly byte[] ScopedIntentDomain = Encoding.ASCII.GetBytes(
            "GraveyardKeeperCoop.ActorOperationIntent.Scoped.v2\0");

        internal static byte[] Sha256(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(bytes);
        }

        /// <summary>Exhaustive table of the scopes a record may name; zero and every unassigned byte are not one.</summary>
        internal static bool IsDefinedScope(DurableOperationScope scope)
        {
            switch (scope)
            {
                case DurableOperationScope.Character:
                case DurableOperationScope.Campaign:
                case DurableOperationScope.CampaignAndCharacter:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The immutable identity of an intent. A Character intent keeps the
        /// identity it had before scopes existed, the digest of its canonical
        /// fields alone, so every earlier record, receipt and snapshot digest
        /// still verifies. Any other scope hashes its own domain, its scope byte
        /// and the fields, so the scope can never be changed or dropped without
        /// changing the identity that receipts and snapshots bind.
        /// </summary>
        internal static byte[] IntentFingerprint(DurableOperationScope scope, byte[] canonicalFields)
        {
            if (scope == DurableOperationScope.Character) return Sha256(canonicalFields);
            var scoped = new byte[ScopedIntentDomain.Length + 1 + canonicalFields.Length];
            Buffer.BlockCopy(ScopedIntentDomain, 0, scoped, 0, ScopedIntentDomain.Length);
            scoped[ScopedIntentDomain.Length] = (byte)scope;
            Buffer.BlockCopy(canonicalFields, 0, scoped, ScopedIntentDomain.Length + 1,
                canonicalFields.Length);
            return Sha256(scoped);
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        internal static void WriteGuid(BinaryWriter writer, Guid id)
        {
            byte[] bytes = id.ToByteArray();
            writer.Write(bytes[3]); writer.Write(bytes[2]); writer.Write(bytes[1]); writer.Write(bytes[0]);
            writer.Write(bytes[5]); writer.Write(bytes[4]); writer.Write(bytes[7]); writer.Write(bytes[6]);
            for (int i = 8; i < 16; i++) writer.Write(bytes[i]);
        }

        internal static Guid ReadGuid(BinaryReader reader)
        {
            byte[] bytes = new byte[16];
            bytes[3] = reader.ReadByte(); bytes[2] = reader.ReadByte();
            bytes[1] = reader.ReadByte(); bytes[0] = reader.ReadByte();
            bytes[5] = reader.ReadByte(); bytes[4] = reader.ReadByte();
            bytes[7] = reader.ReadByte(); bytes[6] = reader.ReadByte();
            for (int i = 8; i < 16; i++) bytes[i] = reader.ReadByte();
            return new Guid(bytes);
        }

        internal static void WriteKey(BinaryWriter writer, ActorOperationKey key)
        {
            WriteGuid(writer, key.OriginCampaignId);
            writer.Write(key.ActorSteamId);
            WriteGuid(writer, key.IntentId);
        }

        internal static bool TryReadKey(BinaryReader reader, out ActorOperationKey key)
        {
            key = null;
            return ActorOperationKey.TryCreate(ReadGuid(reader), reader.ReadUInt64(), ReadGuid(reader), out key);
        }

        internal static void WriteHead(BinaryWriter writer, CampaignRevisionReference head)
        {
            WriteGuid(writer, head.CampaignId);
            writer.Write(head.Revision);
            byte[] digest = head.GetManifestHash();
            writer.Write(digest);
        }

        internal static CampaignRevisionReference ReadHead(BinaryReader reader)
        {
            Guid campaign = ReadGuid(reader);
            ulong revision = reader.ReadUInt64();
            byte[] digest = reader.ReadBytes(CampaignRevisionReference.ManifestHashBytes);
            if (digest.Length != CampaignRevisionReference.ManifestHashBytes ||
                !CampaignRevisionReference.TryCreate(campaign, revision, digest,
                    out CampaignRevisionReference head, out _)) throw new InvalidDataException();
            return head;
        }

        internal static void WriteAscii(BinaryWriter writer, string value)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(value);
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }

        internal static string ReadAscii(BinaryReader reader, int maximum)
        {
            int length = reader.ReadUInt16();
            if (length < 1 || length > maximum) throw new InvalidDataException();
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            for (int i = 0; i < bytes.Length; i++)
                if (bytes[i] < 0x21 || bytes[i] > 0x7e) throw new InvalidDataException();
            return Encoding.ASCII.GetString(bytes);
        }

        internal static byte[] EncodeIntentFields(ActorOperationKey key, ActorOperationKey parent,
            CampaignRevisionReference baseHead, ulong expectedCharacterRevision,
            string adapterId, uint adapterVersion, byte[] payload, ulong[] actors)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                WriteKey(writer, key);
                writer.Write(parent == null ? (byte)0 : (byte)1);
                if (parent != null) WriteKey(writer, parent);
                WriteHead(writer, baseHead);
                writer.Write(expectedCharacterRevision);
                WriteAscii(writer, adapterId);
                writer.Write(adapterVersion);
                writer.Write((uint)payload.Length);
                writer.Write(payload);
                writer.Write((byte)actors.Length);
                for (int i = 0; i < actors.Length; i++) writer.Write(actors[i]);
                writer.Flush();
                return stream.ToArray();
            }
        }
    }
}
