using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CampaignObligationsFailure
    {
        None,
        InvalidContainer,
        InvalidIdentity,
        InvalidOccurrence,
        InvalidPayload,
        PayloadDigestMismatch,
        InvalidCustody,
        InvalidProjection,
        DuplicateArtifact,
        DuplicateProducerOccurrence,
        DuplicateProjection,
        DuplicateLocator,
        DuplicateEscrow,
        InvalidOperation,
        EscrowConservation,
        NonCanonicalOrder,
        TooManyRecords,
        TooManyBytes,
        UnsupportedVersion,
        InvalidChecksum,
        MalformedPayload,
        InvalidRetiredProjection,
        DuplicateRetiredProjection,
        ProjectionHistoryUnknown,
        ProjectionClosureMismatch,
        MissingProjection,
        UnexpectedProjection,
        ProjectionOverlap,
        ProjectionMismatch,
        TooManyCapsules
    }

    /// <summary>Stable inherited identity; item ID and content are not identity.</summary>
    public sealed class ArtifactKey : IEquatable<ArtifactKey>, IComparable<ArtifactKey>
    {
        private ArtifactKey(Guid originCampaignId, Guid artifactId)
        {
            OriginCampaignId = originCampaignId;
            ArtifactId = artifactId;
        }

        public Guid OriginCampaignId { get; }
        public Guid ArtifactId { get; }

        public static bool TryCreate(Guid originCampaignId, Guid artifactId,
            out ArtifactKey key)
        {
            key = null;
            if (originCampaignId == Guid.Empty || artifactId == Guid.Empty) return false;
            key = new ArtifactKey(originCampaignId, artifactId);
            return true;
        }

        public int CompareTo(ArtifactKey other)
        {
            if (ReferenceEquals(other, null)) return 1;
            int order = string.CompareOrdinal(OriginCampaignId.ToString("N"),
                other.OriginCampaignId.ToString("N"));
            return order != 0 ? order : string.CompareOrdinal(ArtifactId.ToString("N"),
                other.ArtifactId.ToString("N"));
        }

        public bool Equals(ArtifactKey other) => !ReferenceEquals(other, null) &&
            OriginCampaignId == other.OriginCampaignId && ArtifactId == other.ArtifactId;
        public override bool Equals(object obj) => Equals(obj as ArtifactKey);
        public override int GetHashCode() => unchecked(OriginCampaignId.GetHashCode() * 397 ^ ArtifactId.GetHashCode());
        public override string ToString() => OriginCampaignId.ToString("N") + "/" + ArtifactId.ToString("N");
    }

    /// <summary>
    /// Code-owned stable production occurrence, not an item ID or item-content
    /// lookup. Repeated occurrences retain their original artifact record,
    /// including after it becomes consumed.
    /// </summary>
    public sealed class ArtifactProducerOccurrence : IEquatable<ArtifactProducerOccurrence>,
        IComparable<ArtifactProducerOccurrence>
    {
        private ArtifactProducerOccurrence(string adapterId, uint adapterVersion,
            string sourceOccurrence, uint outputIndex)
        {
            AdapterId = adapterId;
            AdapterVersion = adapterVersion;
            SourceOccurrence = sourceOccurrence;
            OutputIndex = outputIndex;
        }

        public string AdapterId { get; }
        public uint AdapterVersion { get; }
        public string SourceOccurrence { get; }
        public uint OutputIndex { get; }

        public static bool TryCreate(string adapterId, uint adapterVersion,
            string sourceOccurrence, uint outputIndex,
            out ArtifactProducerOccurrence occurrence)
        {
            occurrence = null;
            if (!ActorOperationIntent.IsAdapterId(adapterId) || adapterVersion == 0U ||
                !GrantEventRecord.IsAsciiField(sourceOccurrence,
                    GrantEventRecord.MaximumProducerFieldBytes)) return false;
            occurrence = new ArtifactProducerOccurrence(adapterId, adapterVersion,
                sourceOccurrence, outputIndex);
            return true;
        }

        public int CompareTo(ArtifactProducerOccurrence other)
        {
            if (ReferenceEquals(other, null)) return 1;
            int order = string.CompareOrdinal(AdapterId, other.AdapterId);
            if (order != 0) return order;
            order = AdapterVersion.CompareTo(other.AdapterVersion);
            if (order != 0) return order;
            order = string.CompareOrdinal(SourceOccurrence, other.SourceOccurrence);
            return order != 0 ? order : OutputIndex.CompareTo(other.OutputIndex);
        }

        public bool Equals(ArtifactProducerOccurrence other) =>
            !ReferenceEquals(other, null) && CompareTo(other) == 0;
        public override bool Equals(object obj) => Equals(obj as ArtifactProducerOccurrence);
        public override int GetHashCode() => GetIdentityKey().GetHashCode();

        internal string GetIdentityKey() => AdapterId + "\0" +
            AdapterVersion.ToString(CultureInfo.InvariantCulture) + "\0" +
            SourceOccurrence + "\0" + OutputIndex.ToString(CultureInfo.InvariantCulture);
    }

    public enum ArtifactProjectionDomain : byte
    {
        OwnerProfile = 1,
        WorldSnapshot = 2
    }

    /// <summary>
    /// Passive exact locator inside one hashed profile or world payload. The
    /// locator only addresses bytes in that named payload; it does not prove
    /// ownership or authorize a live Item reference.
    /// </summary>
    public sealed class ArtifactProjectionBinding
    {
        public const int MaximumLocatorBytes = 256;
        public const int MaximumNativeIdBytes = 128;
        private readonly byte[] containerDigest;

        private ArtifactProjectionBinding(ArtifactProjectionDomain domain, Guid projectionId,
            byte[] ownedContainerDigest, string locator, ulong ownerActorSteamId,
            ulong ownerCharacterRevision, Guid worldBindingId,
            ulong worldSnapshotRevision, string persistentNativeId)
        {
            Domain = domain;
            ProjectionId = projectionId;
            containerDigest = ownedContainerDigest;
            Locator = locator;
            OwnerActorSteamId = ownerActorSteamId;
            OwnerCharacterRevision = ownerCharacterRevision;
            WorldBindingId = worldBindingId;
            WorldSnapshotRevision = worldSnapshotRevision;
            PersistentNativeId = persistentNativeId;
        }

        public ArtifactProjectionDomain Domain { get; }
        public Guid ProjectionId { get; }
        public string Locator { get; }
        public ulong OwnerActorSteamId { get; }
        public ulong OwnerCharacterRevision { get; }
        public Guid WorldBindingId { get; }
        public ulong WorldSnapshotRevision { get; }
        public string PersistentNativeId { get; }
        public byte[] GetContainerDigest() => (byte[])containerDigest.Clone();

        public static bool TryCreateOwnerProfile(ulong ownerActorSteamId,
            ulong ownerCharacterRevision, Guid projectionId, byte[] profilePayloadDigest,
            string exactNodeLocator, out ArtifactProjectionBinding binding)
        {
            binding = null;
            if (ownerActorSteamId == 0UL || ownerCharacterRevision == 0UL ||
                projectionId == Guid.Empty || !IsNonzeroDigest(profilePayloadDigest) ||
                !IsAscii(exactNodeLocator, MaximumLocatorBytes)) return false;
            binding = new ArtifactProjectionBinding(ArtifactProjectionDomain.OwnerProfile,
                projectionId, (byte[])profilePayloadDigest.Clone(), exactNodeLocator,
                ownerActorSteamId, ownerCharacterRevision, Guid.Empty, 0UL, null);
            return true;
        }

        public static bool TryCreateWorldSnapshot(Guid worldBindingId,
            ulong worldSnapshotRevision, Guid projectionId, byte[] snapshotPayloadDigest,
            string exactNodeLocator, string persistentNativeId,
            out ArtifactProjectionBinding binding)
        {
            binding = null;
            if (worldBindingId == Guid.Empty || worldSnapshotRevision == 0UL ||
                projectionId == Guid.Empty || !IsNonzeroDigest(snapshotPayloadDigest) ||
                !IsAscii(exactNodeLocator, MaximumLocatorBytes) ||
                (persistentNativeId != null && !IsAscii(persistentNativeId, MaximumNativeIdBytes)))
                return false;
            binding = new ArtifactProjectionBinding(ArtifactProjectionDomain.WorldSnapshot,
                projectionId, (byte[])snapshotPayloadDigest.Clone(), exactNodeLocator,
                0UL, 0UL, worldBindingId, worldSnapshotRevision, persistentNativeId);
            return true;
        }

        internal bool IsValid()
        {
            if (ProjectionId == Guid.Empty || !IsNonzeroDigest(containerDigest) ||
                !IsAscii(Locator, MaximumLocatorBytes)) return false;
            if (Domain == ArtifactProjectionDomain.OwnerProfile)
                return OwnerActorSteamId != 0UL && OwnerCharacterRevision != 0UL &&
                    WorldBindingId == Guid.Empty && WorldSnapshotRevision == 0UL &&
                    PersistentNativeId == null;
            if (Domain == ArtifactProjectionDomain.WorldSnapshot)
                return OwnerActorSteamId == 0UL && OwnerCharacterRevision == 0UL &&
                    WorldBindingId != Guid.Empty && WorldSnapshotRevision != 0UL &&
                    (PersistentNativeId == null || IsAscii(PersistentNativeId, MaximumNativeIdBytes));
            return false;
        }

        internal string GetLocatorIdentityKey()
        {
            string domainFields = Domain == ArtifactProjectionDomain.OwnerProfile
                ? OwnerActorSteamId.ToString(CultureInfo.InvariantCulture) + "\0" +
                    OwnerCharacterRevision.ToString(CultureInfo.InvariantCulture)
                : WorldBindingId.ToString("N") + "\0" +
                    WorldSnapshotRevision.ToString(CultureInfo.InvariantCulture);
            return ((byte)Domain).ToString(CultureInfo.InvariantCulture) + "\0" +
                domainFields + "\0" + DigestHex(containerDigest) + "\0" + Locator;
        }

        private static bool IsAscii(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value) || value.Length > maximum) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '\u0021' || value[i] > '\u007e') return false;
            return true;
        }

        internal static bool IsNonzeroDigest(byte[] digest)
        {
            if (digest == null || digest.Length != DurableOperationCodec.DigestBytes) return false;
            int aggregate = 0;
            for (int i = 0; i < digest.Length; i++) aggregate |= digest[i];
            return aggregate != 0;
        }

        internal static string DigestHex(byte[] digest)
        {
            var characters = new char[digest.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < digest.Length; i++)
            {
                characters[i * 2] = hex[digest[i] >> 4];
                characters[i * 2 + 1] = hex[digest[i] & 0x0f];
            }
            return new string(characters);
        }
    }

    public enum ArtifactCustodyKind : byte
    {
        Escrow = 1,
        Carried = 2,
        World = 3,
        Consumed = 4
    }

    /// <summary>
    /// One immutable content record for a unique artifact. Equal Item payloads
    /// remain distinct when their keys and producer occurrences differ. This is
    /// a passive custody statement, not a projection registry or native permit.
    /// </summary>
    public sealed class ArtifactCustodyRecord
    {
        public const int MaximumItemPayloadBytes = 64 * 1024;
        private readonly byte[] itemPayload;
        private readonly byte[] itemPayloadDigest;

        private ArtifactCustodyRecord(ArtifactKey key, ArtifactProducerOccurrence occurrence,
            string itemAdapterId, uint itemAdapterVersion, byte[] ownedPayload,
            byte[] ownedPayloadDigest, ulong custodyRevision, ArtifactCustodyKind custody,
            ArtifactProjectionBinding projection)
        {
            Key = key;
            Occurrence = occurrence;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
            itemPayload = ownedPayload;
            itemPayloadDigest = ownedPayloadDigest;
            CustodyRevision = custodyRevision;
            Custody = custody;
            Projection = projection;
        }

        public ArtifactKey Key { get; }
        public ArtifactProducerOccurrence Occurrence { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public int ItemPayloadLength => itemPayload.Length;
        public byte[] GetCanonicalItemPayload() => (byte[])itemPayload.Clone();
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();
        public ulong CustodyRevision { get; }
        public ArtifactCustodyKind Custody { get; }
        public ArtifactProjectionBinding Projection { get; }
        public bool CanStack => false;

        public static bool TryCreate(ArtifactKey key, ArtifactProducerOccurrence occurrence,
            string itemAdapterId, uint itemAdapterVersion, byte[] canonicalItemPayload,
            ulong custodyRevision, ArtifactCustodyKind custody,
            ArtifactProjectionBinding projection, out ArtifactCustodyRecord record,
            out CampaignObligationsFailure failure)
        {
            record = null;
            failure = CampaignObligationsFailure.InvalidIdentity;
            if (key == null || occurrence == null) return false;
            failure = CampaignObligationsFailure.InvalidPayload;
            if (!ActorOperationIntent.IsAdapterId(itemAdapterId) || itemAdapterVersion == 0U ||
                canonicalItemPayload == null || canonicalItemPayload.Length == 0 ||
                canonicalItemPayload.Length > MaximumItemPayloadBytes) return false;
            failure = CampaignObligationsFailure.InvalidCustody;
            if (custodyRevision == 0UL ||
                (custody != ArtifactCustodyKind.Escrow && custody != ArtifactCustodyKind.Carried &&
                 custody != ArtifactCustodyKind.World && custody != ArtifactCustodyKind.Consumed)) return false;
            failure = CampaignObligationsFailure.InvalidProjection;
            bool requiresOwnerProjection = custody == ArtifactCustodyKind.Carried;
            bool requiresWorldProjection = custody == ArtifactCustodyKind.World;
            if (requiresOwnerProjection && (projection == null || !projection.IsValid() ||
                    projection.Domain != ArtifactProjectionDomain.OwnerProfile) ||
                requiresWorldProjection && (projection == null || !projection.IsValid() ||
                    projection.Domain != ArtifactProjectionDomain.WorldSnapshot) ||
                !requiresOwnerProjection && !requiresWorldProjection && projection != null) return false;

            byte[] payload = (byte[])canonicalItemPayload.Clone();
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create()) digest = algorithm.ComputeHash(payload);
            record = new ArtifactCustodyRecord(key, occurrence, itemAdapterId,
                itemAdapterVersion, payload, digest, custodyRevision, custody, projection);
            failure = CampaignObligationsFailure.None;
            return true;
        }
    }

    /// <summary>
    /// Passive proof-shaped content for one artifact projection retained in an
    /// exact old owner capsule after its custody moved elsewhere. The complete
    /// Item bytes remain in that capsule; this row binds their digest and codec
    /// to one exact profile node and full capsule descriptor. It is not a live
    /// deletion or recovery permit.
    /// </summary>
    public sealed class RetiredArtifactProjectionRecord : IComparable<RetiredArtifactProjectionRecord>
    {
        public const int MaximumCapsuleBytes = 16 * 1024 * 1024;
        public const ushort CapsuleV2EncodingVersion = 2;
        public const ushort CapsuleV3EncodingVersion = 3;
        public const int FixedEncodedBytes = 186;
        // Fixed field framing plus the minimum one-byte locator and adapter ID.
        // This is a safe lower bound for the child-v2 decoder's count preflight.
        public const int MinimumEncodedBytes = FixedEncodedBytes + 2;
        private readonly byte[] profileBodyDigest;
        private readonly byte[] capsuleContentDigest;
        private readonly byte[] itemPayloadDigest;

        private RetiredArtifactProjectionRecord(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, ulong ownerActorSteamId, ulong ownerCharacterRevision,
            byte[] ownedProfileBodyDigest, string exactNodeLocator,
            ushort capsuleEncodingVersion, ulong capsuleByteLength,
            byte[] ownedCapsuleContentDigest, byte[] ownedItemPayloadDigest,
            string itemAdapterId, uint itemAdapterVersion)
        {
            Key = key;
            CustodyRevision = custodyRevision;
            ProjectionId = projectionId;
            OwnerActorSteamId = ownerActorSteamId;
            OwnerCharacterRevision = ownerCharacterRevision;
            profileBodyDigest = ownedProfileBodyDigest;
            ExactNodeLocator = exactNodeLocator;
            CapsuleEncodingVersion = capsuleEncodingVersion;
            CapsuleByteLength = capsuleByteLength;
            capsuleContentDigest = ownedCapsuleContentDigest;
            itemPayloadDigest = ownedItemPayloadDigest;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public ulong OwnerActorSteamId { get; }
        public ulong OwnerCharacterRevision { get; }
        public string ExactNodeLocator { get; }
        public ushort CapsuleEncodingVersion { get; }
        public ulong CapsuleByteLength { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public byte[] GetProfileBodyDigest() => (byte[])profileBodyDigest.Clone();
        public byte[] GetCapsuleContentDigest() => (byte[])capsuleContentDigest.Clone();
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();

        public static bool TryCreatePassive(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, ulong ownerActorSteamId, ulong ownerCharacterRevision,
            byte[] profileBodyDigest, string exactNodeLocator,
            ushort capsuleEncodingVersion, ulong capsuleByteLength,
            byte[] capsuleContentDigest, byte[] itemPayloadDigest,
            string itemAdapterId, uint itemAdapterVersion,
            out RetiredArtifactProjectionRecord record,
            out CampaignObligationsFailure failure)
        {
            record = null;
            failure = CampaignObligationsFailure.InvalidIdentity;
            if (key == null || key.OriginCampaignId == Guid.Empty ||
                key.ArtifactId == Guid.Empty || custodyRevision == 0UL ||
                projectionId == Guid.Empty || ownerActorSteamId == 0UL ||
                ownerCharacterRevision == 0UL) return false;
            failure = CampaignObligationsFailure.InvalidProjection;
            if (!IsSupportedCapsuleEncodingVersion(capsuleEncodingVersion) ||
                capsuleByteLength == 0UL || capsuleByteLength > MaximumCapsuleBytes ||
                !IsCanonicalLocator(exactNodeLocator)) return false;
            failure = CampaignObligationsFailure.InvalidPayload;
            if (!ActorOperationIntent.IsAdapterId(itemAdapterId) || itemAdapterVersion == 0U ||
                !ArtifactProjectionBinding.IsNonzeroDigest(profileBodyDigest) ||
                !ArtifactProjectionBinding.IsNonzeroDigest(capsuleContentDigest) ||
                !ArtifactProjectionBinding.IsNonzeroDigest(itemPayloadDigest)) return false;

            try
            {
                record = new RetiredArtifactProjectionRecord(key, custodyRevision,
                    projectionId, ownerActorSteamId, ownerCharacterRevision,
                    (byte[])profileBodyDigest.Clone(), exactNodeLocator,
                    capsuleEncodingVersion, capsuleByteLength,
                    (byte[])capsuleContentDigest.Clone(), (byte[])itemPayloadDigest.Clone(),
                    itemAdapterId, itemAdapterVersion);
                failure = CampaignObligationsFailure.None;
                return true;
            }
            catch (Exception)
            {
                record = null;
                failure = CampaignObligationsFailure.InvalidRetiredProjection;
                return false;
            }
        }

        internal bool IsValidPassive() => keyIsValid() && CustodyRevision != 0UL &&
            ProjectionId != Guid.Empty && OwnerActorSteamId != 0UL &&
            OwnerCharacterRevision != 0UL &&
            IsSupportedCapsuleEncodingVersion(CapsuleEncodingVersion) &&
            CapsuleByteLength > 0UL && CapsuleByteLength <= MaximumCapsuleBytes &&
            IsCanonicalLocator(ExactNodeLocator) &&
            ActorOperationIntent.IsAdapterId(ItemAdapterId) && ItemAdapterVersion != 0U &&
            ArtifactProjectionBinding.IsNonzeroDigest(profileBodyDigest) &&
            ArtifactProjectionBinding.IsNonzeroDigest(capsuleContentDigest) &&
            ArtifactProjectionBinding.IsNonzeroDigest(itemPayloadDigest);

        private static bool IsSupportedCapsuleEncodingVersion(ushort version) =>
            version == CapsuleV2EncodingVersion || version == CapsuleV3EncodingVersion;

        public int CompareTo(RetiredArtifactProjectionRecord other)
        {
            if (ReferenceEquals(other, null)) return 1;
            int order = Key.CompareTo(other.Key);
            if (order != 0) return order;
            order = CustodyRevision.CompareTo(other.CustodyRevision);
            if (order != 0) return order;
            order = CompareGuid(ProjectionId, other.ProjectionId);
            if (order != 0) return order;
            order = OwnerActorSteamId.CompareTo(other.OwnerActorSteamId);
            if (order != 0) return order;
            order = OwnerCharacterRevision.CompareTo(other.OwnerCharacterRevision);
            if (order != 0) return order;
            order = CapsuleEncodingVersion.CompareTo(other.CapsuleEncodingVersion);
            if (order != 0) return order;
            order = CapsuleByteLength.CompareTo(other.CapsuleByteLength);
            if (order != 0) return order;
            order = CompareBytes(capsuleContentDigest, other.capsuleContentDigest);
            if (order != 0) return order;
            order = CompareBytes(profileBodyDigest, other.profileBodyDigest);
            if (order != 0) return order;
            order = string.CompareOrdinal(ExactNodeLocator, other.ExactNodeLocator);
            if (order != 0) return order;
            order = string.CompareOrdinal(ItemAdapterId, other.ItemAdapterId);
            if (order != 0) return order;
            order = ItemAdapterVersion.CompareTo(other.ItemAdapterVersion);
            return order != 0 ? order : CompareBytes(itemPayloadDigest, other.itemPayloadDigest);
        }

        internal string GetLocatorIdentityKey() => OwnerActorSteamId.ToString(CultureInfo.InvariantCulture) +
            "\0" + OwnerCharacterRevision.ToString(CultureInfo.InvariantCulture) + "\0" +
            CapsuleEncodingVersion.ToString(CultureInfo.InvariantCulture) + "\0" +
            CapsuleByteLength.ToString(CultureInfo.InvariantCulture) + "\0" +
            ArtifactProjectionBinding.DigestHex(capsuleContentDigest) + "\0" + ExactNodeLocator;

        private bool keyIsValid() => Key != null && Key.OriginCampaignId != Guid.Empty &&
            Key.ArtifactId != Guid.Empty;

        private static bool IsCanonicalLocator(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > ArtifactProjectionBinding.MaximumLocatorBytes) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '\u0021' || value[i] > '\u007e') return false;
            return true;
        }

        private static int CompareGuid(Guid left, Guid right) =>
            string.CompareOrdinal(left.ToString("N"), right.ToString("N"));

        private static int CompareBytes(byte[] left, byte[] right)
        {
            int length = Math.Min(left.Length, right.Length);
            for (int i = 0; i < length; i++)
                if (left[i] != right[i]) return left[i].CompareTo(right[i]);
            return left.Length.CompareTo(right.Length);
        }
    }

    /// <summary>Exact source node inside one authenticated owner-profile payload.</summary>
    public sealed class TurnInEscrowSource
    {
        private readonly byte[] profilePayloadDigest;

        private TurnInEscrowSource(ulong ownerActorSteamId, ulong characterRevision,
            byte[] ownedDigest, string exactStackLocator)
        {
            OwnerActorSteamId = ownerActorSteamId;
            CharacterRevision = characterRevision;
            profilePayloadDigest = ownedDigest;
            ExactStackLocator = exactStackLocator;
        }

        public ulong OwnerActorSteamId { get; }
        public ulong CharacterRevision { get; }
        public string ExactStackLocator { get; }
        public byte[] GetProfilePayloadDigest() => (byte[])profilePayloadDigest.Clone();

        public static bool TryCreate(ulong ownerActorSteamId, ulong characterRevision,
            byte[] profilePayloadDigest, string exactStackLocator,
            out TurnInEscrowSource source)
        {
            source = null;
            if (ownerActorSteamId == 0UL || characterRevision == 0UL ||
                !ArtifactProjectionBinding.IsNonzeroDigest(profilePayloadDigest) ||
                string.IsNullOrEmpty(exactStackLocator) ||
                exactStackLocator.Length > ArtifactProjectionBinding.MaximumLocatorBytes) return false;
            for (int i = 0; i < exactStackLocator.Length; i++)
                if (exactStackLocator[i] < '\u0021' || exactStackLocator[i] > '\u007e') return false;
            source = new TurnInEscrowSource(ownerActorSteamId, characterRevision,
                (byte[])profilePayloadDigest.Clone(), exactStackLocator);
            return true;
        }

        internal string GetLocatorIdentityKey() => OwnerActorSteamId.ToString(CultureInfo.InvariantCulture) +
            "\0" + CharacterRevision.ToString(CultureInfo.InvariantCulture) + "\0" +
            ArtifactProjectionBinding.DigestHex(profilePayloadDigest) + "\0" + ExactStackLocator;
    }

    /// <summary>
    /// Separate fungible turn-in escrow. Source-stack and one-unit payloads are
    /// both frozen; pending, consumed and refunded units must conserve the exact
    /// reserved unit count. This record is never a personal grant receipt.
    /// </summary>
    public sealed class TurnInEscrowRecord
    {
        public const int MaximumFrozenPayloadBytes = 64 * 1024;
        private readonly byte[] sourceStackPayload;
        private readonly byte[] sourceStackDigest;
        private readonly byte[] unitPayload;
        private readonly byte[] unitPayloadDigest;

        private TurnInEscrowRecord(Guid escrowId, ulong ownerActorSteamId,
            TurnInEscrowSource source, string itemAdapterId, uint itemAdapterVersion,
            byte[] ownedSourcePayload, byte[] ownedSourceDigest,
            byte[] ownedUnitPayload, byte[] ownedUnitDigest, uint sourceStackUnits,
            uint reservedUnits, uint pendingUnits, uint consumedUnits, uint refundedUnits,
            ActorOperationKey originatingOperation, uint inputSlot,
            string purposeAdapterId, uint purposeAdapterVersion)
        {
            EscrowId = escrowId;
            OwnerActorSteamId = ownerActorSteamId;
            Source = source;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
            sourceStackPayload = ownedSourcePayload;
            sourceStackDigest = ownedSourceDigest;
            unitPayload = ownedUnitPayload;
            unitPayloadDigest = ownedUnitDigest;
            SourceStackUnits = sourceStackUnits;
            ReservedUnits = reservedUnits;
            PendingUnits = pendingUnits;
            ConsumedUnits = consumedUnits;
            RefundedUnits = refundedUnits;
            OriginatingOperation = originatingOperation;
            InputSlot = inputSlot;
            PurposeAdapterId = purposeAdapterId;
            PurposeAdapterVersion = purposeAdapterVersion;
        }

        public Guid EscrowId { get; }
        public ulong OwnerActorSteamId { get; }
        public TurnInEscrowSource Source { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public int SourceStackPayloadLength => sourceStackPayload.Length;
        public int UnitPayloadLength => unitPayload.Length;
        public byte[] GetSourceStackPayload() => (byte[])sourceStackPayload.Clone();
        public byte[] GetSourceStackDigest() => (byte[])sourceStackDigest.Clone();
        public byte[] GetUnitPayload() => (byte[])unitPayload.Clone();
        public byte[] GetUnitPayloadDigest() => (byte[])unitPayloadDigest.Clone();
        public uint SourceStackUnits { get; }
        public uint ReservedUnits { get; }
        public uint PendingUnits { get; }
        public uint ConsumedUnits { get; }
        public uint RefundedUnits { get; }
        public ActorOperationKey OriginatingOperation { get; }
        public uint InputSlot { get; }
        public string PurposeAdapterId { get; }
        public uint PurposeAdapterVersion { get; }

        public static bool TryCreate(Guid escrowId, ulong ownerActorSteamId,
            TurnInEscrowSource source, string itemAdapterId, uint itemAdapterVersion,
            byte[] frozenSourceStackPayload, uint sourceStackUnits,
            byte[] frozenUnitPayload, uint reservedUnits, uint pendingUnits,
            uint consumedUnits, uint refundedUnits, ActorOperationKey originatingOperation,
            uint inputSlot, string purposeAdapterId, uint purposeAdapterVersion,
            out TurnInEscrowRecord record, out CampaignObligationsFailure failure)
        {
            record = null;
            failure = CampaignObligationsFailure.InvalidIdentity;
            if (escrowId == Guid.Empty || ownerActorSteamId == 0UL || source == null ||
                source.OwnerActorSteamId != ownerActorSteamId) return false;
            failure = CampaignObligationsFailure.InvalidOperation;
            if (originatingOperation == null || originatingOperation.ActorSteamId != ownerActorSteamId)
                return false;
            failure = CampaignObligationsFailure.InvalidPayload;
            if (!ActorOperationIntent.IsAdapterId(itemAdapterId) || itemAdapterVersion == 0U ||
                !ActorOperationIntent.IsAdapterId(purposeAdapterId) || purposeAdapterVersion == 0U ||
                !IsBoundedPayload(frozenSourceStackPayload) || !IsBoundedPayload(frozenUnitPayload) ||
                sourceStackUnits == 0U || reservedUnits == 0U || reservedUnits > sourceStackUnits)
                return false;
            failure = CampaignObligationsFailure.EscrowConservation;
            ulong settledUnits = (ulong)pendingUnits + consumedUnits + refundedUnits;
            if (settledUnits != reservedUnits) return false;

            byte[] sourcePayload = (byte[])frozenSourceStackPayload.Clone();
            byte[] oneUnit = (byte[])frozenUnitPayload.Clone();
            byte[] sourceDigest;
            byte[] unitDigest;
            using (SHA256 algorithm = SHA256.Create()) sourceDigest = algorithm.ComputeHash(sourcePayload);
            using (SHA256 algorithm = SHA256.Create()) unitDigest = algorithm.ComputeHash(oneUnit);
            record = new TurnInEscrowRecord(escrowId, ownerActorSteamId, source,
                itemAdapterId, itemAdapterVersion, sourcePayload, sourceDigest, oneUnit,
                unitDigest, sourceStackUnits, reservedUnits, pendingUnits, consumedUnits,
                refundedUnits, originatingOperation, inputSlot, purposeAdapterId,
                purposeAdapterVersion);
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static bool IsBoundedPayload(byte[] payload) =>
            payload != null && payload.Length > 0 && payload.Length <= MaximumFrozenPayloadBytes;
    }

    /// <summary>
    /// Current branch container for immutable artifact and turn-in obligations.
    /// Fork-copy changes only this container's campaign ID; inherited records,
    /// occurrences, projections, payloads, operations and tombstones remain exact.
    /// </summary>
    public sealed class ArtifactCustodyLedger
    {
        public const int MaximumArtifacts = 4096;
        public const int MaximumTurnInEscrows = 4096;
        public const int MaximumRetiredProjections = 64 * MaximumArtifacts;
        private readonly ArtifactCustodyRecord[] artifacts;
        private readonly TurnInEscrowRecord[] escrows;
        private readonly RetiredArtifactProjectionRecord[] retiredProjections;

        private ArtifactCustodyLedger(Guid campaignId, ArtifactCustodyRecord[] ownedArtifacts,
            TurnInEscrowRecord[] ownedEscrows,
            RetiredArtifactProjectionRecord[] ownedRetiredProjections,
            byte encodingVersion)
        {
            CampaignId = campaignId;
            artifacts = ownedArtifacts;
            escrows = ownedEscrows;
            retiredProjections = ownedRetiredProjections;
            EncodingVersion = encodingVersion;
        }

        public Guid CampaignId { get; }
        public byte EncodingVersion { get; }
        public int ArtifactCount => artifacts.Length;
        public int TurnInEscrowCount => escrows.Length;
        public int RetiredProjectionCount => retiredProjections.Length;
        public ArtifactCustodyRecord GetArtifact(int index) => artifacts[index];
        public TurnInEscrowRecord GetTurnInEscrow(int index) => escrows[index];
        public RetiredArtifactProjectionRecord GetRetiredProjection(int index) => retiredProjections[index];
        internal IReadOnlyList<ArtifactCustodyRecord> ArtifactRecords => artifacts;
        internal IReadOnlyList<TurnInEscrowRecord> EscrowRecords => escrows;
        internal IReadOnlyList<RetiredArtifactProjectionRecord> RetiredProjectionRecords => retiredProjections;

        public static ArtifactCustodyLedger CreateEmpty(Guid campaignId)
        {
            if (campaignId == Guid.Empty)
                throw new ArgumentException("A campaign identity is required.", nameof(campaignId));
            return new ArtifactCustodyLedger(campaignId,
                new ArtifactCustodyRecord[0], new TurnInEscrowRecord[0],
                new RetiredArtifactProjectionRecord[0], 1);
        }

        public static ArtifactCustodyLedger CreateEmptyV2(Guid campaignId)
        {
            if (campaignId == Guid.Empty)
                throw new ArgumentException("A campaign identity is required.", nameof(campaignId));
            return new ArtifactCustodyLedger(campaignId,
                new ArtifactCustodyRecord[0], new TurnInEscrowRecord[0],
                new RetiredArtifactProjectionRecord[0], 2);
        }

        public static bool TryCreate(Guid campaignId,
            IReadOnlyList<ArtifactCustodyRecord> sortedArtifacts,
            IReadOnlyList<TurnInEscrowRecord> sortedEscrows,
            out ArtifactCustodyLedger ledger, out CampaignObligationsFailure failure)
            => TryCreateCore(campaignId, sortedArtifacts, sortedEscrows,
                new RetiredArtifactProjectionRecord[0], 1, out ledger, out failure);

        public static bool TryCreateV2(Guid campaignId,
            IReadOnlyList<ArtifactCustodyRecord> sortedArtifacts,
            IReadOnlyList<TurnInEscrowRecord> sortedEscrows,
            IReadOnlyList<RetiredArtifactProjectionRecord> sortedRetiredProjections,
            out ArtifactCustodyLedger ledger, out CampaignObligationsFailure failure)
            => TryCreateCore(campaignId, sortedArtifacts, sortedEscrows,
                sortedRetiredProjections, 2, out ledger, out failure);

        private static bool TryCreateCore(Guid campaignId,
            IReadOnlyList<ArtifactCustodyRecord> sortedArtifacts,
            IReadOnlyList<TurnInEscrowRecord> sortedEscrows,
            IReadOnlyList<RetiredArtifactProjectionRecord> sortedRetiredProjections,
            byte encodingVersion, out ArtifactCustodyLedger ledger,
            out CampaignObligationsFailure failure)
        {
            ledger = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (campaignId == Guid.Empty || sortedArtifacts == null || sortedEscrows == null ||
                sortedRetiredProjections == null || (encodingVersion != 1 && encodingVersion != 2)) return false;

            int artifactCount;
            int escrowCount;
            int retiredCount;
            try
            {
                artifactCount = sortedArtifacts.Count;
                escrowCount = sortedEscrows.Count;
                retiredCount = sortedRetiredProjections.Count;
            }
            catch (Exception)
            {
                return false;
            }

            failure = CampaignObligationsFailure.TooManyRecords;
            if (artifactCount < 0 || escrowCount < 0 || retiredCount < 0 ||
                artifactCount > MaximumArtifacts || escrowCount > MaximumTurnInEscrows ||
                retiredCount > MaximumRetiredProjections ||
                (encodingVersion == 1 && retiredCount != 0)) return false;
            if ((long)retiredCount * RetiredArtifactProjectionRecord.MinimumEncodedBytes >
                CampaignObligationsCodec.MaximumEncodedBytes)
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }

            ArtifactCustodyRecord[] artifactCopy;
            TurnInEscrowRecord[] escrowCopy;
            RetiredArtifactProjectionRecord[] retiredCopy;
            try
            {
                artifactCopy = new ArtifactCustodyRecord[artifactCount];
                escrowCopy = new TurnInEscrowRecord[escrowCount];
                retiredCopy = new RetiredArtifactProjectionRecord[retiredCount];
                for (int i = 0; i < artifactCopy.Length; i++) artifactCopy[i] = sortedArtifacts[i];
                for (int i = 0; i < escrowCopy.Length; i++) escrowCopy[i] = sortedEscrows[i];
                for (int i = 0; i < retiredCopy.Length; i++) retiredCopy[i] = sortedRetiredProjections[i];
            }
            catch (Exception)
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }

            var keys = new HashSet<ArtifactKey>();
            var occurrences = new HashSet<string>(StringComparer.Ordinal);
            var projections = new HashSet<Guid>();
            var locators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < artifactCopy.Length; i++)
            {
                ArtifactCustodyRecord current = artifactCopy[i];
                if (current == null || current.Key == null || current.Occurrence == null)
                {
                    failure = CampaignObligationsFailure.InvalidIdentity;
                    return false;
                }
                if (i > 0 && artifactCopy[i - 1].Key.CompareTo(current.Key) >= 0)
                {
                    failure = artifactCopy[i - 1].Key.Equals(current.Key)
                        ? CampaignObligationsFailure.DuplicateArtifact
                        : CampaignObligationsFailure.NonCanonicalOrder;
                    return false;
                }
                if (!keys.Add(current.Key))
                {
                    failure = CampaignObligationsFailure.DuplicateArtifact;
                    return false;
                }
                string occurrenceIdentity = encodingVersion == 1
                    ? current.Occurrence.GetIdentityKey()
                    : current.Key.OriginCampaignId.ToString("N") + "\0" +
                        current.Occurrence.GetIdentityKey();
                if (!occurrences.Add(occurrenceIdentity))
                {
                    failure = CampaignObligationsFailure.DuplicateProducerOccurrence;
                    return false;
                }
                if (current.Projection != null)
                {
                    if (!current.Projection.IsValid())
                    {
                        failure = CampaignObligationsFailure.InvalidProjection;
                        return false;
                    }
                    if (!projections.Add(current.Projection.ProjectionId))
                    {
                        failure = CampaignObligationsFailure.DuplicateProjection;
                        return false;
                    }
                    if (!locators.Add(current.Projection.GetLocatorIdentityKey()))
                    {
                        failure = CampaignObligationsFailure.DuplicateLocator;
                        return false;
                    }
                }
            }

            var recordsByKey = new Dictionary<ArtifactKey, ArtifactCustodyRecord>();
            for (int i = 0; i < artifactCopy.Length; i++)
                recordsByKey.Add(artifactCopy[i].Key, artifactCopy[i]);

            var retiredProjectionIds = new HashSet<Guid>();
            var retiredLocators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < retiredCopy.Length; i++)
            {
                RetiredArtifactProjectionRecord current = retiredCopy[i];
                if (current == null || !current.IsValidPassive())
                {
                    failure = CampaignObligationsFailure.InvalidRetiredProjection;
                    return false;
                }
                if (i > 0 && retiredCopy[i - 1].CompareTo(current) >= 0)
                {
                    failure = retiredCopy[i - 1].CompareTo(current) == 0
                        ? CampaignObligationsFailure.DuplicateRetiredProjection
                        : CampaignObligationsFailure.NonCanonicalOrder;
                    return false;
                }
                if (!recordsByKey.TryGetValue(current.Key,
                        out ArtifactCustodyRecord currentArtifact) ||
                    currentArtifact.CustodyRevision <= current.CustodyRevision ||
                    currentArtifact.Projection != null &&
                        currentArtifact.Projection.ProjectionId == current.ProjectionId)
                {
                    failure = CampaignObligationsFailure.InvalidRetiredProjection;
                    return false;
                }
                if (!retiredProjectionIds.Add(current.ProjectionId) ||
                    !retiredLocators.Add(current.GetLocatorIdentityKey()))
                {
                    failure = CampaignObligationsFailure.DuplicateRetiredProjection;
                    return false;
                }
                if (projections.Contains(current.ProjectionId))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
            }

            var escrowIds = new HashSet<Guid>();
            var operationSlots = new HashSet<string>(StringComparer.Ordinal);
            var sourceLocators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < escrowCopy.Length; i++)
            {
                TurnInEscrowRecord current = escrowCopy[i];
                if (current == null || current.OriginatingOperation == null || current.Source == null)
                {
                    failure = CampaignObligationsFailure.InvalidIdentity;
                    return false;
                }
                if (i > 0 && string.CompareOrdinal(escrowCopy[i - 1].EscrowId.ToString("N"),
                        current.EscrowId.ToString("N")) >= 0)
                {
                    failure = escrowCopy[i - 1].EscrowId == current.EscrowId
                        ? CampaignObligationsFailure.DuplicateEscrow
                        : CampaignObligationsFailure.NonCanonicalOrder;
                    return false;
                }
                if (!escrowIds.Add(current.EscrowId))
                {
                    failure = CampaignObligationsFailure.DuplicateEscrow;
                    return false;
                }
                string operationSlot = current.OriginatingOperation.ToString() + "\0" +
                    current.InputSlot.ToString(CultureInfo.InvariantCulture);
                if (!operationSlots.Add(operationSlot))
                {
                    failure = CampaignObligationsFailure.DuplicateEscrow;
                    return false;
                }
                if (!sourceLocators.Add(current.Source.GetLocatorIdentityKey()))
                {
                    failure = CampaignObligationsFailure.DuplicateLocator;
                    return false;
                }
            }

            if (!CampaignObligationsCodec.TryMeasureArtifactCustodyLedger(campaignId,
                    encodingVersion, artifactCopy, escrowCopy, retiredCopy,
                    out int encodedLength, out failure)) return false;
            if (encodedLength > CampaignObligationsCodec.MaximumEncodedBytes)
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
            ledger = new ArtifactCustodyLedger(campaignId, artifactCopy, escrowCopy,
                retiredCopy, encodingVersion);
            failure = CampaignObligationsFailure.None;
            return true;
        }

        internal bool TryRetargetContainerCampaign(Guid newCampaignId,
            out ArtifactCustodyLedger retargeted, out CampaignObligationsFailure failure)
        {
            retargeted = null;
            if (newCampaignId == Guid.Empty || newCampaignId == CampaignId)
            {
                failure = CampaignObligationsFailure.InvalidIdentity;
                return false;
            }
            return TryCreateCore(newCampaignId, artifacts, escrows, retiredProjections,
                EncodingVersion, out retargeted, out failure);
        }
    }
}
