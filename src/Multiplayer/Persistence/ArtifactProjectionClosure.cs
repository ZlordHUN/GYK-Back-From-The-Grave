using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum ArtifactProjectionClosureKind : byte
    {
        CurrentOwnerProfile = 1,
        RetiredOwnerProfile = 2,
        CurrentWorldSnapshot = 3
    }

    /// <summary>
    /// Passive exact row copied from an artifact sidecar or a parsed native
    /// projection. Digests are owned snapshots; this value does not prove that
    /// a locator names a live node or authorize removal/materialization.
    /// </summary>
    public sealed class ArtifactProjectionContentRow
    {
        private readonly byte[] itemPayloadDigest;

        private ArtifactProjectionContentRow(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, byte[] ownedItemPayloadDigest, string exactNodeLocator,
            string itemAdapterId, uint itemAdapterVersion)
        {
            Key = key;
            CustodyRevision = custodyRevision;
            ProjectionId = projectionId;
            itemPayloadDigest = ownedItemPayloadDigest;
            ExactNodeLocator = exactNodeLocator;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public string ExactNodeLocator { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();

        public static bool TryCreate(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, byte[] itemPayloadDigest, string exactNodeLocator,
            string itemAdapterId, uint itemAdapterVersion,
            out ArtifactProjectionContentRow row)
        {
            row = null;
            if (key == null || key.OriginCampaignId == Guid.Empty ||
                key.ArtifactId == Guid.Empty || custodyRevision == 0UL ||
                projectionId == Guid.Empty || itemPayloadDigest == null ||
                itemPayloadDigest.Length != CampaignObligationsCodec.DigestBytes ||
                !ArtifactProjectionBinding.IsNonzeroDigest(itemPayloadDigest) ||
                !IsCanonicalLocator(exactNodeLocator) ||
                !ActorOperationIntent.IsAdapterId(itemAdapterId) || itemAdapterVersion == 0U)
                return false;
            try
            {
                row = new ArtifactProjectionContentRow(key, custodyRevision,
                    projectionId, (byte[])itemPayloadDigest.Clone(), exactNodeLocator,
                    itemAdapterId, itemAdapterVersion);
                return true;
            }
            catch (Exception)
            {
                row = null;
                return false;
            }
        }

        internal bool IsValid() => Key != null && Key.OriginCampaignId != Guid.Empty &&
            Key.ArtifactId != Guid.Empty && CustodyRevision != 0UL &&
            ProjectionId != Guid.Empty &&
            ArtifactProjectionBinding.IsNonzeroDigest(itemPayloadDigest) &&
            IsCanonicalLocator(ExactNodeLocator) &&
            ActorOperationIntent.IsAdapterId(ItemAdapterId) && ItemAdapterVersion != 0U;

        internal static bool IsCanonicalLocator(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > ArtifactProjectionBinding.MaximumLocatorBytes) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '\u0021' || value[i] > '\u007e') return false;
            return true;
        }
    }

    /// <summary>
    /// Immutable passive snapshot of one selected character capsule's artifact
    /// sidecar. Version 1 deliberately has unknown projection history; a missing
    /// sidecar there is never interpreted as an empty artifact set.
    /// </summary>
    public sealed class ArtifactProjectionCapsuleSnapshot
    {
        // Matches CheckpointManifest.MaxCharacters, the selected checkpoint cap.
        public const int MaximumCapsules = 64;
        public const int MaximumRows = ArtifactCustodyLedger.MaximumArtifacts;
        private readonly byte[] profileBodyDigest;
        private readonly byte[] capsuleContentDigest;
        private readonly ArtifactProjectionContentRow[] rows;

        private ArtifactProjectionCapsuleSnapshot(ushort encodingVersion,
            ulong capsuleByteLength, byte[] ownedCapsuleContentDigest,
            ulong ownerActorSteamId, ulong characterRevision,
            byte[] ownedProfileBodyDigest, ArtifactProjectionContentRow[] ownedRows)
        {
            EncodingVersion = encodingVersion;
            CapsuleByteLength = capsuleByteLength;
            capsuleContentDigest = ownedCapsuleContentDigest;
            OwnerActorSteamId = ownerActorSteamId;
            CharacterRevision = characterRevision;
            profileBodyDigest = ownedProfileBodyDigest;
            rows = ownedRows;
        }

        public ushort EncodingVersion { get; }
        public ulong CapsuleByteLength { get; }
        public ulong OwnerActorSteamId { get; }
        public ulong CharacterRevision { get; }
        public int ArtifactRowCount => rows == null ? 0 : rows.Length;
        public bool HasArtifactProjectionSection => IsCapsuleV2OrV3(EncodingVersion);
        public byte[] GetCapsuleContentDigest() => (byte[])capsuleContentDigest.Clone();
        public byte[] GetProfileBodyDigest() => (byte[])profileBodyDigest.Clone();
        public ArtifactProjectionContentRow GetArtifactRow(int index) => rows[index];

        /// <summary>
        /// Copies all mutable metadata before reading the caller's row-list
        /// Count, freezes Count once in a try block, bounds before allocation,
        /// then copies each row once. A null row list is permitted only for an
        /// actual capsule-v1 descriptor and denotes unknown history.
        /// </summary>
        public static bool TryCreatePassive(ushort encodingVersion,
            ulong capsuleByteLength, byte[] capsuleContentDigest,
            ulong ownerActorSteamId, ulong characterRevision,
            byte[] profileBodyDigest,
            IReadOnlyList<ArtifactProjectionContentRow> sortedRows,
            out ArtifactProjectionCapsuleSnapshot snapshot)
        {
            snapshot = null;
            if (encodingVersion != 1 && !IsCapsuleV2OrV3(encodingVersion)) return false;
            if (capsuleByteLength == 0UL ||
                capsuleByteLength > RetiredArtifactProjectionRecord.MaximumCapsuleBytes ||
                ownerActorSteamId == 0UL || characterRevision == 0UL ||
                capsuleContentDigest == null ||
                capsuleContentDigest.Length != CampaignObligationsCodec.DigestBytes ||
                profileBodyDigest == null ||
                profileBodyDigest.Length != CampaignObligationsCodec.DigestBytes ||
                !ArtifactProjectionBinding.IsNonzeroDigest(capsuleContentDigest) ||
                !ArtifactProjectionBinding.IsNonzeroDigest(profileBodyDigest)) return false;

            byte[] frozenCapsuleDigest;
            byte[] frozenBodyDigest;
            try
            {
                frozenCapsuleDigest = (byte[])capsuleContentDigest.Clone();
                frozenBodyDigest = (byte[])profileBodyDigest.Clone();
            }
            catch (Exception) { return false; }

            if (encodingVersion == 1)
            {
                if (sortedRows != null) return false;
                snapshot = new ArtifactProjectionCapsuleSnapshot(encodingVersion,
                    capsuleByteLength, frozenCapsuleDigest, ownerActorSteamId,
                    characterRevision, frozenBodyDigest, null);
                return true;
            }
            if (sortedRows == null) return false;

            int count;
            try { count = sortedRows.Count; }
            catch (Exception) { return false; }
            if (count < 0 || count > MaximumRows) return false;
            var frozenRows = new ArtifactProjectionContentRow[count];
            try
            {
                for (int i = 0; i < count; i++) frozenRows[i] = sortedRows[i];
            }
            catch (Exception) { return false; }

            var projectionIds = new HashSet<Guid>();
            var exactLocators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < frozenRows.Length; i++)
            {
                ArtifactProjectionContentRow current = frozenRows[i];
                if (current == null || !current.IsValid() ||
                    !projectionIds.Add(current.ProjectionId) ||
                    !exactLocators.Add(current.ExactNodeLocator)) return false;
                if (i > 0 && frozenRows[i - 1].Key.CompareTo(current.Key) >= 0)
                    return false;
            }
            snapshot = new ArtifactProjectionCapsuleSnapshot(encodingVersion,
                capsuleByteLength, frozenCapsuleDigest, ownerActorSteamId,
                characterRevision, frozenBodyDigest, frozenRows);
            return true;
        }

        internal bool IsValid() =>
            (EncodingVersion == 1 || IsCapsuleV2OrV3(EncodingVersion)) &&
            CapsuleByteLength > 0UL &&
            CapsuleByteLength <= RetiredArtifactProjectionRecord.MaximumCapsuleBytes &&
            OwnerActorSteamId != 0UL && CharacterRevision != 0UL &&
            ArtifactProjectionBinding.IsNonzeroDigest(capsuleContentDigest) &&
            ArtifactProjectionBinding.IsNonzeroDigest(profileBodyDigest) &&
            (EncodingVersion == 1
                ? rows == null : rows != null && rows.Length <= MaximumRows);

        private static bool IsCapsuleV2OrV3(ushort encodingVersion) =>
            encodingVersion == 2 || encodingVersion == 3;

        internal bool HasDescriptor(ushort version, ulong byteLength, byte[] digest) =>
            EncodingVersion == version && CapsuleByteLength == byteLength &&
            DurableOperationEncoding.BytesEqual(capsuleContentDigest, digest);
    }

    /// <summary>One exact world-snapshot node from an immutable parsed source.</summary>
    public sealed class ArtifactProjectionWorldNodeSnapshot
    {
        private readonly byte[] snapshotDigest;
        private readonly byte[] itemPayloadDigest;

        private ArtifactProjectionWorldNodeSnapshot(ArtifactKey key,
            ulong custodyRevision, Guid projectionId, Guid worldBindingId,
            ulong worldSnapshotRevision, byte[] ownedSnapshotDigest,
            string exactNodeLocator, string persistentNativeId,
            byte[] ownedItemPayloadDigest, string itemAdapterId,
            uint itemAdapterVersion)
        {
            Key = key;
            CustodyRevision = custodyRevision;
            ProjectionId = projectionId;
            WorldBindingId = worldBindingId;
            WorldSnapshotRevision = worldSnapshotRevision;
            snapshotDigest = ownedSnapshotDigest;
            ExactNodeLocator = exactNodeLocator;
            PersistentNativeId = persistentNativeId;
            itemPayloadDigest = ownedItemPayloadDigest;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public Guid WorldBindingId { get; }
        public ulong WorldSnapshotRevision { get; }
        public string ExactNodeLocator { get; }
        public string PersistentNativeId { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public byte[] GetSnapshotDigest() => (byte[])snapshotDigest.Clone();
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();

        public static bool TryCreatePassive(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, Guid worldBindingId, ulong worldSnapshotRevision,
            byte[] snapshotDigest, string exactNodeLocator, string persistentNativeId,
            byte[] itemPayloadDigest, string itemAdapterId, uint itemAdapterVersion,
            out ArtifactProjectionWorldNodeSnapshot snapshot)
        {
            snapshot = null;
            if (key == null || key.OriginCampaignId == Guid.Empty ||
                key.ArtifactId == Guid.Empty || custodyRevision == 0UL ||
                projectionId == Guid.Empty || worldBindingId == Guid.Empty ||
                worldSnapshotRevision == 0UL || snapshotDigest == null ||
                snapshotDigest.Length != CampaignObligationsCodec.DigestBytes ||
                itemPayloadDigest == null ||
                itemPayloadDigest.Length != CampaignObligationsCodec.DigestBytes ||
                !ArtifactProjectionBinding.IsNonzeroDigest(snapshotDigest) ||
                !ArtifactProjectionBinding.IsNonzeroDigest(itemPayloadDigest) ||
                !ArtifactProjectionContentRow.IsCanonicalLocator(exactNodeLocator) ||
                !ActorOperationIntent.IsAdapterId(itemAdapterId) || itemAdapterVersion == 0U ||
                (persistentNativeId != null &&
                    !IsCanonicalNativeId(persistentNativeId))) return false;
            try
            {
                snapshot = new ArtifactProjectionWorldNodeSnapshot(key, custodyRevision,
                    projectionId, worldBindingId, worldSnapshotRevision,
                    (byte[])snapshotDigest.Clone(), exactNodeLocator, persistentNativeId,
                    (byte[])itemPayloadDigest.Clone(), itemAdapterId, itemAdapterVersion);
                return true;
            }
            catch (Exception)
            {
                snapshot = null;
                return false;
            }
        }

        private static bool IsCanonicalNativeId(string value)
        {
            if (string.IsNullOrEmpty(value) ||
                value.Length > ArtifactProjectionBinding.MaximumNativeIdBytes) return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '\u0021' || value[i] > '\u007e') return false;
            return true;
        }

        internal bool Matches(ArtifactCustodyRecord record)
        {
            ArtifactProjectionBinding projection = record == null ? null : record.Projection;
            return record != null && record.Custody == ArtifactCustodyKind.World &&
                record.Key.Equals(Key) && record.CustodyRevision == CustodyRevision &&
                projection != null && projection.Domain == ArtifactProjectionDomain.WorldSnapshot &&
                projection.ProjectionId == ProjectionId &&
                projection.WorldBindingId == WorldBindingId &&
                projection.WorldSnapshotRevision == WorldSnapshotRevision &&
                string.Equals(projection.Locator, ExactNodeLocator, StringComparison.Ordinal) &&
                string.Equals(projection.PersistentNativeId, PersistentNativeId,
                    StringComparison.Ordinal) &&
                DurableOperationEncoding.BytesEqual(projection.GetContainerDigest(), snapshotDigest) &&
                DurableOperationEncoding.BytesEqual(record.GetItemPayloadDigest(), itemPayloadDigest) &&
                string.Equals(record.ItemAdapterId, ItemAdapterId, StringComparison.Ordinal) &&
                record.ItemAdapterVersion == ItemAdapterVersion;
        }
    }

    /// <summary>
    /// Passive row describing a native saved-player shadow. The host actor and
    /// exact capsule descriptor must come from the unique saved-host position
    /// row in a future typed reader; this data object cannot establish that fact.
    /// </summary>
    public sealed class ArtifactProjectionNativeShadowRow
    {
        private readonly byte[] itemPayloadDigest;

        private ArtifactProjectionNativeShadowRow(ArtifactKey key,
            ulong custodyRevision, Guid projectionId,
            byte[] ownedItemPayloadDigest, string exactNativeNodeLocator,
            string itemAdapterId, uint itemAdapterVersion)
        {
            Key = key;
            CustodyRevision = custodyRevision;
            ProjectionId = projectionId;
            itemPayloadDigest = ownedItemPayloadDigest;
            ExactNativeNodeLocator = exactNativeNodeLocator;
            ItemAdapterId = itemAdapterId;
            ItemAdapterVersion = itemAdapterVersion;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public string ExactNativeNodeLocator { get; }
        public string ItemAdapterId { get; }
        public uint ItemAdapterVersion { get; }
        public byte[] GetItemPayloadDigest() => (byte[])itemPayloadDigest.Clone();

        public static bool TryCreate(ArtifactKey key, ulong custodyRevision,
            Guid projectionId, byte[] itemPayloadDigest, string exactNativeNodeLocator,
            string itemAdapterId, uint itemAdapterVersion,
            out ArtifactProjectionNativeShadowRow row)
        {
            row = null;
            if (!ArtifactProjectionContentRow.TryCreate(key, custodyRevision,
                    projectionId, itemPayloadDigest, exactNativeNodeLocator,
                    itemAdapterId, itemAdapterVersion,
                    out ArtifactProjectionContentRow content)) return false;
            row = new ArtifactProjectionNativeShadowRow(key, custodyRevision,
                projectionId, content.GetItemPayloadDigest(), exactNativeNodeLocator,
                itemAdapterId, itemAdapterVersion);
            return true;
        }

        internal bool Matches(ArtifactProjectionContentRow row) => row != null &&
            Key.Equals(row.Key) && CustodyRevision == row.CustodyRevision &&
            ProjectionId == row.ProjectionId &&
            string.Equals(ItemAdapterId, row.ItemAdapterId, StringComparison.Ordinal) &&
            ItemAdapterVersion == row.ItemAdapterVersion &&
            DurableOperationEncoding.BytesEqual(itemPayloadDigest, row.GetItemPayloadDigest());
    }

    /// <summary>
    /// Passive copy of the selected manifest's native-data blob reference. A
    /// typed reader must create it from the exact manifest it selected; it is
    /// not proof that the native bytes were decoded or their nodes resolved.
    /// </summary>
    public sealed class ArtifactProjectionNativeSaveContentDescriptor
    {
        private readonly byte[] digest;

        private ArtifactProjectionNativeSaveContentDescriptor(ushort formatVersion,
            ulong byteLength, byte[] ownedDigest)
        {
            FormatVersion = formatVersion;
            ByteLength = byteLength;
            digest = ownedDigest;
        }

        public ushort FormatVersion { get; }
        public ulong ByteLength { get; }
        public byte[] GetDigest() => (byte[])digest.Clone();

        public static bool TryCreatePassive(ushort formatVersion, ulong byteLength,
            byte[] contentDigest,
            out ArtifactProjectionNativeSaveContentDescriptor descriptor)
        {
            descriptor = null;
            if (formatVersion == 0 || byteLength == 0UL ||
                byteLength > ArtifactProjectionSavedHostShadowSnapshot.MaximumNativeSaveBytes ||
                contentDigest == null || contentDigest.Length != CampaignObligationsCodec.DigestBytes ||
                !ArtifactProjectionBinding.IsNonzeroDigest(contentDigest)) return false;
            try
            {
                descriptor = new ArtifactProjectionNativeSaveContentDescriptor(formatVersion,
                    byteLength, (byte[])contentDigest.Clone());
                return true;
            }
            catch (Exception)
            {
                descriptor = null;
                return false;
            }
        }

        internal bool Matches(ArtifactProjectionSavedHostShadowSnapshot shadow) =>
            shadow != null && FormatVersion == shadow.NativeSaveFormatVersion &&
            ByteLength == shadow.NativeSaveByteLength &&
            DurableOperationEncoding.BytesEqual(digest, shadow.GetNativeSaveDigest());
    }

    /// <summary>
    /// Snapshot of the second serialized view of a saved-host artifact projection.
    /// It is passive content only; the enclosing typed reader must bind HostActor
    /// to the unique IsHost position row and parse the exact native save bytes.
    /// </summary>
    public sealed class ArtifactProjectionSavedHostShadowSnapshot
    {
        public const ulong MaximumNativeSaveBytes = 128UL * 1024 * 1024;
        private readonly byte[] nativeSaveDigest;
        private readonly byte[] capsuleDigest;
        private readonly ArtifactProjectionNativeShadowRow[] rows;

        private ArtifactProjectionSavedHostShadowSnapshot(ulong hostActorSteamId,
            ushort capsuleEncodingVersion, ulong capsuleByteLength,
            byte[] ownedCapsuleDigest, ushort nativeSaveFormatVersion,
            ulong nativeSaveByteLength,
            byte[] ownedNativeSaveDigest, ArtifactProjectionNativeShadowRow[] ownedRows)
        {
            HostActorSteamId = hostActorSteamId;
            CapsuleEncodingVersion = capsuleEncodingVersion;
            CapsuleByteLength = capsuleByteLength;
            capsuleDigest = ownedCapsuleDigest;
            NativeSaveFormatVersion = nativeSaveFormatVersion;
            NativeSaveByteLength = nativeSaveByteLength;
            nativeSaveDigest = ownedNativeSaveDigest;
            rows = ownedRows;
        }

        public ulong HostActorSteamId { get; }
        public ushort CapsuleEncodingVersion { get; }
        public ulong CapsuleByteLength { get; }
        public ushort NativeSaveFormatVersion { get; }
        public ulong NativeSaveByteLength { get; }
        public int Count => rows.Length;
        public ArtifactProjectionNativeShadowRow GetRow(int index) => rows[index];
        public byte[] GetCapsuleDigest() => (byte[])capsuleDigest.Clone();
        public byte[] GetNativeSaveDigest() => (byte[])nativeSaveDigest.Clone();

        public static bool TryCreatePassive(ulong hostActorSteamId,
            ushort capsuleEncodingVersion, ulong capsuleByteLength,
            byte[] capsuleDigest, ushort nativeSaveFormatVersion,
            ulong nativeSaveByteLength,
            byte[] nativeSaveDigest,
            IReadOnlyList<ArtifactProjectionNativeShadowRow> sortedRows,
            out ArtifactProjectionSavedHostShadowSnapshot snapshot)
        {
            snapshot = null;
            if (hostActorSteamId == 0UL ||
                (capsuleEncodingVersion != 2 && capsuleEncodingVersion != 3) ||
                nativeSaveFormatVersion == 0 ||
                capsuleByteLength == 0UL || capsuleByteLength >
                    RetiredArtifactProjectionRecord.MaximumCapsuleBytes ||
                nativeSaveByteLength == 0UL || nativeSaveByteLength >
                    MaximumNativeSaveBytes ||
                capsuleDigest == null || capsuleDigest.Length != CampaignObligationsCodec.DigestBytes ||
                nativeSaveDigest == null || nativeSaveDigest.Length != CampaignObligationsCodec.DigestBytes ||
                !ArtifactProjectionBinding.IsNonzeroDigest(capsuleDigest) ||
                !ArtifactProjectionBinding.IsNonzeroDigest(nativeSaveDigest) || sortedRows == null)
                return false;

            byte[] frozenCapsuleDigest;
            byte[] frozenNativeDigest;
            try
            {
                frozenCapsuleDigest = (byte[])capsuleDigest.Clone();
                frozenNativeDigest = (byte[])nativeSaveDigest.Clone();
            }
            catch (Exception) { return false; }
            int count;
            try { count = sortedRows.Count; }
            catch (Exception) { return false; }
            if (count < 0 || count > ArtifactCustodyLedger.MaximumArtifacts) return false;
            var frozenRows = new ArtifactProjectionNativeShadowRow[count];
            try
            {
                for (int i = 0; i < count; i++) frozenRows[i] = sortedRows[i];
            }
            catch (Exception) { return false; }
            var keys = new HashSet<ArtifactKey>();
            var locators = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < frozenRows.Length; i++)
            {
                ArtifactProjectionNativeShadowRow current = frozenRows[i];
                if (current == null || current.Key == null || current.CustodyRevision == 0UL ||
                    current.ProjectionId == Guid.Empty ||
                    !ArtifactProjectionBinding.IsNonzeroDigest(current.GetItemPayloadDigest()) ||
                    !keys.Add(current.Key) || !locators.Add(current.ExactNativeNodeLocator)) return false;
                if (i > 0 && frozenRows[i - 1].Key.CompareTo(current.Key) >= 0) return false;
            }
            snapshot = new ArtifactProjectionSavedHostShadowSnapshot(hostActorSteamId,
                capsuleEncodingVersion, capsuleByteLength, frozenCapsuleDigest,
                nativeSaveFormatVersion, nativeSaveByteLength, frozenNativeDigest, frozenRows);
            return true;
        }

        internal bool MatchesCapsule(ArtifactProjectionCapsuleSnapshot capsule) =>
            capsule != null && HostActorSteamId == capsule.OwnerActorSteamId &&
            capsule.HasDescriptor(CapsuleEncodingVersion, CapsuleByteLength, capsuleDigest);
    }

    /// <summary>
    /// Immutable content classifications returned only after exact current and
    /// retired bindings close over the selected capsule/world/native-shadow
    /// snapshots. This result is never native-node authority or mutation authority.
    /// </summary>
    public sealed class ArtifactProjectionClosureResult
    {
        private readonly ArtifactProjectionClosureEntry[] entries;

        internal ArtifactProjectionClosureResult(ArtifactProjectionClosureEntry[] ownedEntries)
        {
            entries = ownedEntries;
        }

        public int Count => entries.Length;
        public ArtifactProjectionClosureEntry GetEntry(int index) => entries[index];
        public bool IsContentOnly => true;
        public bool IsNativeNodeAuthority => false;
        public bool IsMutationAuthority => false;
    }

    public sealed class ArtifactProjectionClosureEntry
    {
        internal ArtifactProjectionClosureEntry(ArtifactProjectionContentRow row,
            ArtifactProjectionClosureKind kind, ArtifactProjectionCapsuleSnapshot capsule)
        {
            Key = row.Key;
            CustodyRevision = row.CustodyRevision;
            ProjectionId = row.ProjectionId;
            Kind = kind;
            Capsule = capsule;
            Row = row;
        }

        public ArtifactKey Key { get; }
        public ulong CustodyRevision { get; }
        public Guid ProjectionId { get; }
        public ArtifactProjectionClosureKind Kind { get; }
        public ArtifactProjectionCapsuleSnapshot Capsule { get; }
        public ArtifactProjectionContentRow Row { get; }
    }

    /// <summary>
    /// Performs exact passive closure across one ledger and selected immutable
    /// content snapshots. Its output cannot authorize runtime admission,
    /// deletion, artifact delivery, or native Item mutation.
    /// </summary>
    public static class ArtifactProjectionClosure
    {
        public static bool TryValidateContent(ArtifactCustodyLedger ledger,
            IReadOnlyList<ArtifactProjectionCapsuleSnapshot> selectedCapsules,
            IReadOnlyList<ArtifactProjectionWorldNodeSnapshot> worldNodes,
            ArtifactProjectionNativeSaveContentDescriptor selectedNativeSave,
            ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            out ArtifactProjectionClosureResult result,
            out CampaignObligationsFailure failure)
        {
            result = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (ledger == null || selectedCapsules == null || worldNodes == null ||
                selectedNativeSave == null || savedHostShadow == null) return false;
            if (!selectedNativeSave.Matches(savedHostShadow))
            {
                failure = CampaignObligationsFailure.ProjectionMismatch;
                return false;
            }

            ArtifactProjectionCapsuleSnapshot[] capsules;
            ArtifactProjectionWorldNodeSnapshot[] worlds;
            if (!TryFreeze(selectedCapsules, ArtifactProjectionCapsuleSnapshot.MaximumCapsules,
                    out capsules, out CampaignObligationsFailure freezeFailure))
            {
                failure = freezeFailure == CampaignObligationsFailure.TooManyRecords
                    ? CampaignObligationsFailure.TooManyCapsules : freezeFailure;
                return false;
            }
            if (!TryFreeze(worldNodes, ArtifactCustodyLedger.MaximumArtifacts,
                    out worlds, out freezeFailure))
            {
                failure = freezeFailure;
                return false;
            }

            var capsuleOwners = new HashSet<ulong>();
            for (int i = 0; i < capsules.Length; i++)
            {
                ArtifactProjectionCapsuleSnapshot capsule = capsules[i];
                if (capsule == null || !capsule.IsValid()) return false;
                if (!capsuleOwners.Add(capsule.OwnerActorSteamId))
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
                if (!capsule.HasArtifactProjectionSection)
                {
                    failure = CampaignObligationsFailure.ProjectionHistoryUnknown;
                    return false;
                }
            }
            long totalCapsuleRows = 0L;
            for (int i = 0; i < capsules.Length; i++)
            {
                totalCapsuleRows += capsules[i].ArtifactRowCount;
                if (totalCapsuleRows > (long)ArtifactCustodyLedger.MaximumRetiredProjections +
                    ArtifactCustodyLedger.MaximumArtifacts)
                {
                    failure = CampaignObligationsFailure.TooManyRecords;
                    return false;
                }
            }
            if (ledger.EncodingVersion != 2)
            {
                failure = CampaignObligationsFailure.ProjectionHistoryUnknown;
                return false;
            }

            ArtifactProjectionCapsuleSnapshot hostCapsule = null;
            for (int i = 0; i < capsules.Length; i++)
            {
                if (!savedHostShadow.MatchesCapsule(capsules[i])) continue;
                if (hostCapsule != null)
                {
                    failure = CampaignObligationsFailure.ProjectionOverlap;
                    return false;
                }
                hostCapsule = capsules[i];
            }
            if (hostCapsule == null)
            {
                failure = CampaignObligationsFailure.MissingProjection;
                return false;
            }

            var currentByProjection = new Dictionary<Guid, ArtifactCustodyRecord>();
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord current = ledger.GetArtifact(i);
                if (current.Projection != null)
                    currentByProjection.Add(current.Projection.ProjectionId, current);
            }
            var retiredByProjection = new Dictionary<Guid, int>();
            for (int i = 0; i < ledger.RetiredProjectionCount; i++)
                retiredByProjection.Add(ledger.GetRetiredProjection(i).ProjectionId, i);
            var worldByProjection = new Dictionary<Guid, ArtifactProjectionWorldNodeSnapshot>();
            for (int i = 0; i < worlds.Length; i++)
            {
                if (worlds[i] == null || worldByProjection.ContainsKey(worlds[i].ProjectionId))
                {
                    failure = CampaignObligationsFailure.DuplicateProjection;
                    return false;
                }
                worldByProjection.Add(worlds[i].ProjectionId, worlds[i]);
            }
            var retiredSeen = new bool[ledger.RetiredProjectionCount];
            var ownerCurrentSeen = new HashSet<Guid>();
            var worldSeen = new HashSet<Guid>();
            var selectedProjectionIds = new HashSet<Guid>();
            var entries = new List<ArtifactProjectionClosureEntry>();

            for (int i = 0; i < capsules.Length; i++)
            {
                ArtifactProjectionCapsuleSnapshot capsule = capsules[i];
                var capsuleLocators = new HashSet<string>(StringComparer.Ordinal);
                for (int rowIndex = 0; rowIndex < capsule.ArtifactRowCount; rowIndex++)
                {
                    ArtifactProjectionContentRow row = capsule.GetArtifactRow(rowIndex);
                    if (row == null || !row.IsValid())
                    {
                        failure = CampaignObligationsFailure.UnexpectedProjection;
                        return false;
                    }
                    if (!capsuleLocators.Add(row.ExactNodeLocator) ||
                        !selectedProjectionIds.Add(row.ProjectionId))
                    {
                        failure = CampaignObligationsFailure.ProjectionOverlap;
                        return false;
                    }
                    int matches = 0;
                    ArtifactProjectionClosureKind kind = 0;
                    if (currentByProjection.TryGetValue(row.ProjectionId,
                            out ArtifactCustodyRecord current) &&
                        MatchesCurrentOwnerProjection(row, capsule, current))
                    {
                        matches++;
                        kind = ArtifactProjectionClosureKind.CurrentOwnerProfile;
                        if (!ownerCurrentSeen.Add(row.ProjectionId))
                        {
                            failure = CampaignObligationsFailure.ProjectionOverlap;
                            return false;
                        }
                    }
                    if (retiredByProjection.TryGetValue(row.ProjectionId,
                            out int retiredIndex))
                    {
                        RetiredArtifactProjectionRecord retired = ledger.GetRetiredProjection(retiredIndex);
                        if (MatchesRetiredOwnerProjection(row, capsule, retired))
                        {
                            matches++;
                            kind = ArtifactProjectionClosureKind.RetiredOwnerProfile;
                            if (retiredSeen[retiredIndex])
                            {
                                failure = CampaignObligationsFailure.ProjectionOverlap;
                                return false;
                            }
                            retiredSeen[retiredIndex] = true;
                        }
                    }
                    if (matches != 1)
                    {
                        failure = matches == 0
                            ? CampaignObligationsFailure.ProjectionMismatch
                            : CampaignObligationsFailure.ProjectionOverlap;
                        return false;
                    }
                    entries.Add(new ArtifactProjectionClosureEntry(row, kind, capsule));
                }
            }

            for (int i = 0; i < ledger.RetiredProjectionCount; i++)
            {
                if (!retiredSeen[i])
                {
                    failure = CampaignObligationsFailure.MissingProjection;
                    return false;
                }
            }

            int ownerCurrentCount = 0;
            int worldCurrentCount = 0;
            for (int i = 0; i < ledger.ArtifactCount; i++)
            {
                ArtifactCustodyRecord record = ledger.GetArtifact(i);
                if (record.Custody != ArtifactCustodyKind.Carried &&
                    record.Custody != ArtifactCustodyKind.World) continue;
                ArtifactProjectionBinding projection = record.Projection;
                if (projection == null)
                {
                    failure = CampaignObligationsFailure.MissingProjection;
                    return false;
                }
                if (record.Custody == ArtifactCustodyKind.Carried &&
                    projection.Domain == ArtifactProjectionDomain.OwnerProfile)
                {
                    ownerCurrentCount++;
                    if (!ownerCurrentSeen.Contains(projection.ProjectionId))
                    {
                        failure = CampaignObligationsFailure.MissingProjection;
                        return false;
                    }
                }
                else if (record.Custody == ArtifactCustodyKind.World &&
                    projection.Domain == ArtifactProjectionDomain.WorldSnapshot)
                {
                    if (!worldByProjection.TryGetValue(projection.ProjectionId,
                            out ArtifactProjectionWorldNodeSnapshot matched) ||
                        !matched.Matches(record) || !worldSeen.Add(projection.ProjectionId))
                    {
                        failure = CampaignObligationsFailure.MissingProjection;
                        return false;
                    }
                    worldCurrentCount++;
                    ArtifactProjectionContentRow worldRow;
                    if (!ArtifactProjectionContentRow.TryCreate(record.Key,
                            record.CustodyRevision, projection.ProjectionId,
                            record.GetItemPayloadDigest(), projection.Locator,
                            record.ItemAdapterId, record.ItemAdapterVersion,
                            out worldRow)) return false;
                    entries.Add(new ArtifactProjectionClosureEntry(worldRow,
                        ArtifactProjectionClosureKind.CurrentWorldSnapshot, null));
                }
                else
                {
                    failure = CampaignObligationsFailure.ProjectionMismatch;
                    return false;
                }
            }

            if (worldSeen.Count != worlds.Length)
            {
                failure = CampaignObligationsFailure.UnexpectedProjection;
                return false;
            }

            if (!ValidateSavedHostShadow(hostCapsule, savedHostShadow,
                    entries, out failure)) return false;

            if (ownerCurrentCount + worldCurrentCount + ledger.RetiredProjectionCount !=
                entries.Count)
            {
                failure = CampaignObligationsFailure.ProjectionClosureMismatch;
                return false;
            }
            result = new ArtifactProjectionClosureResult(entries.ToArray());
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static bool ValidateSavedHostShadow(ArtifactProjectionCapsuleSnapshot hostCapsule,
            ArtifactProjectionSavedHostShadowSnapshot savedHostShadow,
            List<ArtifactProjectionClosureEntry> entries,
            out CampaignObligationsFailure failure)
        {
            failure = CampaignObligationsFailure.ProjectionClosureMismatch;
            var expected = new Dictionary<ArtifactKey, ArtifactProjectionContentRow>();
            for (int i = 0; i < entries.Count; i++)
            {
                ArtifactProjectionClosureEntry entry = entries[i];
                if (entry.Kind == ArtifactProjectionClosureKind.CurrentOwnerProfile &&
                    ReferenceEquals(entry.Capsule, hostCapsule))
                {
                    expected.Add(entry.Key, entry.Row);
                }
            }
            if (savedHostShadow.Count != expected.Count) return false;
            for (int i = 0; i < savedHostShadow.Count; i++)
            {
                ArtifactProjectionNativeShadowRow shadow = savedHostShadow.GetRow(i);
                if (shadow == null || !expected.TryGetValue(shadow.Key,
                        out ArtifactProjectionContentRow ownerRow) ||
                    !shadow.Matches(ownerRow)) return false;
            }
            failure = CampaignObligationsFailure.None;
            return true;
        }

        private static bool MatchesCurrentOwnerProjection(ArtifactProjectionContentRow row,
            ArtifactProjectionCapsuleSnapshot capsule, ArtifactCustodyRecord record)
        {
            ArtifactProjectionBinding projection = record.Projection;
            return record.Custody == ArtifactCustodyKind.Carried &&
                record.Key.Equals(row.Key) && record.CustodyRevision == row.CustodyRevision &&
                projection != null && projection.Domain == ArtifactProjectionDomain.OwnerProfile &&
                projection.OwnerActorSteamId == capsule.OwnerActorSteamId &&
                projection.OwnerCharacterRevision == capsule.CharacterRevision &&
                projection.ProjectionId == row.ProjectionId &&
                string.Equals(projection.Locator, row.ExactNodeLocator, StringComparison.Ordinal) &&
                DurableOperationEncoding.BytesEqual(projection.GetContainerDigest(),
                    capsule.GetProfileBodyDigest()) &&
                DurableOperationEncoding.BytesEqual(record.GetItemPayloadDigest(),
                    row.GetItemPayloadDigest()) &&
                string.Equals(record.ItemAdapterId, row.ItemAdapterId, StringComparison.Ordinal) &&
                record.ItemAdapterVersion == row.ItemAdapterVersion;
        }

        private static bool MatchesRetiredOwnerProjection(ArtifactProjectionContentRow row,
            ArtifactProjectionCapsuleSnapshot capsule, RetiredArtifactProjectionRecord retired) =>
            retired != null && retired.Key.Equals(row.Key) &&
            retired.CustodyRevision == row.CustodyRevision &&
            retired.ProjectionId == row.ProjectionId &&
            retired.OwnerActorSteamId == capsule.OwnerActorSteamId &&
            retired.OwnerCharacterRevision == capsule.CharacterRevision &&
            string.Equals(retired.ExactNodeLocator, row.ExactNodeLocator, StringComparison.Ordinal) &&
            retired.CapsuleEncodingVersion == capsule.EncodingVersion &&
            retired.CapsuleByteLength == capsule.CapsuleByteLength &&
            DurableOperationEncoding.BytesEqual(retired.GetCapsuleContentDigest(),
                capsule.GetCapsuleContentDigest()) &&
            DurableOperationEncoding.BytesEqual(retired.GetProfileBodyDigest(),
                capsule.GetProfileBodyDigest()) &&
            DurableOperationEncoding.BytesEqual(retired.GetItemPayloadDigest(),
                row.GetItemPayloadDigest()) &&
            string.Equals(retired.ItemAdapterId, row.ItemAdapterId, StringComparison.Ordinal) &&
            retired.ItemAdapterVersion == row.ItemAdapterVersion;

        private static bool TryFreeze<T>(IReadOnlyList<T> source, int maximum,
            out T[] frozen, out CampaignObligationsFailure failure)
        {
            frozen = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            int count;
            try { count = source.Count; }
            catch (Exception) { return false; }
            if (count < 0 || count > maximum)
            {
                failure = CampaignObligationsFailure.TooManyRecords;
                return false;
            }
            try
            {
                var copy = new T[count];
                for (int i = 0; i < count; i++) copy[i] = source[i];
                frozen = copy;
                failure = CampaignObligationsFailure.None;
                return true;
            }
            catch (Exception)
            {
                frozen = null;
                return false;
            }
        }
    }
}
