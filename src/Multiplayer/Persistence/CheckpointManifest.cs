using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointManifestFailure
    {
        None, MissingManifest, InvalidLineage, InvalidFormatVersion, InvalidLength,
        InvalidHash, MissingComponent, InvalidCharacter, DuplicateCharacter,
        CharacterLimitExceeded, InvalidRoster, DuplicateRosterMember, MissingActiveCharacter,
        InvalidOrder, OversizedManifest, UnsupportedVersion, MalformedPayload, TrailingData,
        ParentMismatch, RosterMismatch, MissingPreparedCharacter, UnexpectedPreparedCharacter,
        CharacterRevisionMismatch, CharacterContentMismatch, MissingRetainedCharacter,
        UnknownOfflineCharacter, TotalSizeExceeded, ContentReadFailed,
        ContentLengthMismatch, ContentHashMismatch, ContentWriteFailed,
        InvalidHistory, HistoryTransitionMismatch, HistoryDowngrade,
        InvalidBootstrapPurpose, BootstrapTransitionMismatch,
        InvalidRootDigests, RootDigestDowngrade
    }

    public enum CheckpointComponentKind : byte
    {
        NativeData = 0,
        NativeInfo = 1,
        NativePositions = 2,
        GrantLedger = 3,
        MutationReceipts = 4,
        CharacterState = 5
    }

    /// <summary>
    /// A content address, not evidence that a blob exists, has the claimed schema,
    /// or was produced by an authorized actor. Format versions belong to each
    /// component's codec independently of the manifest and multiplayer protocol.
    /// </summary>
    public sealed class CheckpointBlobReference : IEquatable<CheckpointBlobReference>
    {
        private readonly byte[] hash;
        private CheckpointBlobReference(ushort formatVersion, ulong byteLength, byte[] ownedHash)
        {
            FormatVersion = formatVersion;
            ByteLength = byteLength;
            hash = ownedHash;
        }
        public ushort FormatVersion { get; }
        public ulong ByteLength { get; }
        public byte[] GetHash() => (byte[])hash.Clone();

        public static bool TryCreate(ushort formatVersion, ulong byteLength, byte[] hash,
            out CheckpointBlobReference reference, out CheckpointManifestFailure failure)
        {
            reference = null;
            if (formatVersion == 0)
            {
                failure = CheckpointManifestFailure.InvalidFormatVersion;
                return false;
            }
            if (byteLength == 0 || byteLength > CheckpointManifest.MaxNativeDataBytes)
            {
                failure = CheckpointManifestFailure.InvalidLength;
                return false;
            }
            if (hash == null || hash.Length != 32)
            {
                failure = CheckpointManifestFailure.InvalidHash;
                return false;
            }
            byte[] frozen = (byte[])hash.Clone();
            bool any = false;
            for (int i = 0; i < frozen.Length; i++) any |= frozen[i] != 0;
            if (!any)
            {
                failure = CheckpointManifestFailure.InvalidHash;
                return false;
            }
            reference = new CheckpointBlobReference(formatVersion, byteLength, frozen);
            failure = CheckpointManifestFailure.None;
            return true;
        }

        public bool Equals(CheckpointBlobReference other)
        {
            if (ReferenceEquals(other, null) || FormatVersion != other.FormatVersion ||
                ByteLength != other.ByteLength) return false;
            for (int i = 0; i < hash.Length; i++) if (hash[i] != other.hash[i]) return false;
            return true;
        }
        public override bool Equals(object other) => Equals(other as CheckpointBlobReference);
        public override int GetHashCode()
        {
            unchecked
            {
                int code = FormatVersion * 31 + ByteLength.GetHashCode();
                for (int i = 0; i < hash.Length; i++) code = code * 31 + hash[i];
                return code;
            }
        }
    }

    /// <summary>
    /// A manifest-owned character descriptor. Campaign scope comes from the
    /// manifest/lineage, enabling explicit forks to inherit immutable records.
    /// It includes neither a host identity nor the containing manifest digest.
    /// </summary>
    public sealed class CheckpointCharacterReference : IEquatable<CheckpointCharacterReference>
    {
        private CheckpointCharacterReference(ulong steamId, ulong revision, CheckpointBlobReference state)
        {
            SteamId = steamId;
            Revision = revision;
            State = state;
        }
        public ulong SteamId { get; }
        public ulong Revision { get; }
        public CheckpointBlobReference State { get; }

        public static bool TryCreate(ulong steamId, ulong revision, CheckpointBlobReference state,
            out CheckpointCharacterReference reference, out CheckpointManifestFailure failure)
        {
            reference = null;
            if (steamId == 0 || revision == 0)
            {
                failure = CheckpointManifestFailure.InvalidCharacter;
                return false;
            }
            if (state == null)
            {
                failure = CheckpointManifestFailure.MissingComponent;
                return false;
            }
            if (state.ByteLength > CheckpointManifest.MaxCharacterBytes)
            {
                failure = CheckpointManifestFailure.InvalidLength;
                return false;
            }
            reference = new CheckpointCharacterReference(steamId, revision, state);
            failure = CheckpointManifestFailure.None;
            return true;
        }

        public bool Equals(CheckpointCharacterReference other)
            => !ReferenceEquals(other, null) && SteamId == other.SteamId &&
                Revision == other.Revision && State.Equals(other.State);
        public override bool Equals(object other) => Equals(other as CheckpointCharacterReference);
        public override int GetHashCode()
        {
            unchecked { return (SteamId.GetHashCode() * 31 + Revision.GetHashCode()) * 31 + State.GetHashCode(); }
        }
    }

    /// <summary>A typed lookup key, never an untrusted filesystem path.</summary>
    public sealed class CheckpointComponentReference
    {
        internal CheckpointComponentReference(CheckpointComponentKind kind, ulong steamId, CheckpointBlobReference blob)
        {
            Kind = kind;
            SteamId = steamId;
            Blob = blob;
        }
        public CheckpointComponentKind Kind { get; }
        public ulong SteamId { get; }
        public CheckpointBlobReference Blob { get; }
    }

    public enum CheckpointBootstrapPhase : byte
    {
        FreshEnrollmentBase = 1,
        EnrollmentComplete = 2
    }

    /// <summary>
    /// Durable description of the two manifests that bracket first enrollment.
    /// This is descriptive checkpoint content, not actor, install, or runtime
    /// entry authority.
    /// </summary>
    public sealed class CheckpointBootstrapPurpose : IEquatable<CheckpointBootstrapPurpose>
    {
        private readonly ulong[] acceptedRoster;

        private CheckpointBootstrapPurpose(CheckpointBootstrapPhase phase,
            Guid bootstrapId, ulong hostSteamId, ulong[] ownedRoster)
        {
            Phase = phase;
            BootstrapId = bootstrapId;
            HostSteamId = hostSteamId;
            acceptedRoster = ownedRoster;
        }

        public CheckpointBootstrapPhase Phase { get; }
        public Guid BootstrapId { get; }
        public ulong HostSteamId { get; }
        public int AcceptedRosterCount => acceptedRoster.Length;
        public ulong GetAcceptedRosterMember(int index) => acceptedRoster[index];

        public bool ContainsAcceptedActor(ulong steamId)
            => Array.BinarySearch(acceptedRoster, steamId) >= 0;

        public static bool TryCreate(CheckpointBootstrapPhase phase, Guid bootstrapId,
            ulong hostSteamId, IList<ulong> acceptedRoster,
            out CheckpointBootstrapPurpose purpose, out CheckpointManifestFailure failure)
        {
            purpose = null;
            failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
            if ((phase != CheckpointBootstrapPhase.FreshEnrollmentBase &&
                 phase != CheckpointBootstrapPhase.EnrollmentComplete) ||
                bootstrapId == Guid.Empty || hostSteamId == 0 || acceptedRoster == null)
                return false;
            try
            {
                int count = acceptedRoster.Count;
                if (count < 1 || count > CheckpointManifest.MaxActivePlayers) return false;
                var frozen = new ulong[count];
                for (int i = 0; i < count; i++)
                {
                    frozen[i] = acceptedRoster[i];
                    if (frozen[i] == 0) return false;
                }
                if (acceptedRoster.Count != count) return false;
                Array.Sort(frozen);
                bool hasHost = false;
                for (int i = 0; i < count; i++)
                {
                    if (i != 0 && frozen[i - 1] == frozen[i])
                    {
                        failure = CheckpointManifestFailure.DuplicateRosterMember;
                        return false;
                    }
                    hasHost |= frozen[i] == hostSteamId;
                }
                if (!hasHost) return false;
                purpose = new CheckpointBootstrapPurpose(phase, bootstrapId,
                    hostSteamId, frozen);
                failure = CheckpointManifestFailure.None;
                return true;
            }
            catch (Exception)
            {
                purpose = null;
                failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                return false;
            }
        }

        public bool Equals(CheckpointBootstrapPurpose other)
        {
            if (ReferenceEquals(other, null) || Phase != other.Phase ||
                BootstrapId != other.BootstrapId || HostSteamId != other.HostSteamId ||
                acceptedRoster.Length != other.acceptedRoster.Length) return false;
            for (int i = 0; i < acceptedRoster.Length; i++)
                if (acceptedRoster[i] != other.acceptedRoster[i]) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CheckpointBootstrapPurpose);

        public override int GetHashCode()
        {
            unchecked
            {
                int code = ((int)Phase * 31 + BootstrapId.GetHashCode()) * 31 +
                    HostSteamId.GetHashCode();
                for (int i = 0; i < acceptedRoster.Length; i++)
                    code = code * 31 + acceptedRoster[i].GetHashCode();
                return code;
            }
        }
    }

    /// <summary>
    /// The complete prospective checkpoint inventory. All five global roles and
    /// every retained character are mandatory. No partial or truncated manifest
    /// is produced. This is not native payload validation or durable publication.
    /// </summary>
    public sealed class CheckpointManifest
    {
        // Explicit admission limits, not claims about limits of vanilla files.
        public const int MaxCharacters = 64;
        public const int MaxActivePlayers = 4;
        public const ulong MaxNativeDataBytes = 128UL * 1024 * 1024;
        public const ulong MaxNativeInfoBytes = 64UL * 1024;
        public const ulong MaxNativePositionsBytes = 64UL * 1024;
        public const ulong MaxGrantLedgerBytes = 16UL * 1024 * 1024;
        public const ulong MaxMutationReceiptsBytes = 32UL * 1024 * 1024;
        public const ulong MaxCharacterBytes = 16UL * 1024 * 1024;
        public const ulong MaxTotalContentBytes = 1024UL * 1024 * 1024;

        private readonly CheckpointCharacterReference[] characters;
        private readonly ulong[] activeRoster;
        private readonly CheckpointComponentReference[] components;
        private readonly byte encodingVersion;
        private readonly ulong historyStartRevision;
        private readonly CheckpointHistoryFrontier historyFrontier;
        private readonly CheckpointBootstrapPurpose bootstrapPurpose;
        private readonly CheckpointRootDigestSet rootDigests;
        private CheckpointManifest(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, CheckpointCharacterReference[] ownedCharacters,
            ulong[] ownedRoster, ulong total, byte ownedEncodingVersion,
            ulong ownedHistoryStartRevision, CheckpointHistoryFrontier ownedHistoryFrontier,
            CheckpointBootstrapPurpose ownedBootstrapPurpose, CheckpointRootDigestSet ownedRootDigests)
        {
            rootDigests = ownedRootDigests;
            Lineage = lineage;
            NativeData = nativeData;
            NativeInfo = nativeInfo;
            NativePositions = nativePositions;
            GrantLedger = grantLedger;
            MutationReceipts = mutationReceipts;
            characters = ownedCharacters;
            activeRoster = ownedRoster;
            TotalContentBytes = total;
            encodingVersion = ownedEncodingVersion;
            historyStartRevision = ownedHistoryStartRevision;
            historyFrontier = ownedHistoryFrontier;
            bootstrapPurpose = ownedBootstrapPurpose;
            components = new CheckpointComponentReference[5 + characters.Length];
            components[0] = new CheckpointComponentReference(CheckpointComponentKind.NativeData, 0, nativeData);
            components[1] = new CheckpointComponentReference(CheckpointComponentKind.NativeInfo, 0, nativeInfo);
            components[2] = new CheckpointComponentReference(CheckpointComponentKind.NativePositions, 0, nativePositions);
            components[3] = new CheckpointComponentReference(CheckpointComponentKind.GrantLedger, 0, grantLedger);
            components[4] = new CheckpointComponentReference(CheckpointComponentKind.MutationReceipts, 0, mutationReceipts);
            for (int i = 0; i < characters.Length; i++)
                components[i + 5] = new CheckpointComponentReference(CheckpointComponentKind.CharacterState,
                    characters[i].SteamId, characters[i].State);
        }

        public CampaignLineage Lineage { get; }
        /// <summary>The immutable manifest frame version retained by decode/encode.</summary>
        public byte EncodingVersion => encodingVersion;
        public bool HasHistory => encodingVersion == CheckpointManifestCodec.HistoryVersion ||
            encodingVersion == CheckpointManifestCodec.BootstrapVersion ||
            encodingVersion == CheckpointManifestCodec.RootDigestVersion;
        public CheckpointBootstrapPurpose BootstrapPurpose => bootstrapPurpose;
        /// <summary>
        /// A history frame that binds no bootstrap purpose: version 2, or version 4 without
        /// one. The history transitions that once compared with version 2 use this.
        /// </summary>
        public bool IsPlainHistory => HasHistory && bootstrapPurpose == null;
        /// <summary>
        /// The native root-member digest set (WP-11 S2). Present only in a version-4
        /// frame; a retained version 1 to 3 manifest has none and is not refused for it.
        /// </summary>
        public CheckpointRootDigestSet RootMemberDigests => rootDigests;
        public bool HasRootMemberDigests => rootDigests != null;
        public bool IsFreshEnrollmentBase => bootstrapPurpose?.Phase ==
            CheckpointBootstrapPhase.FreshEnrollmentBase;
        /// <summary>First revision committed by this v2/v3 history segment; zero for v1.</summary>
        public ulong HistoryStartRevision => historyStartRevision;
        /// <summary>Canonical accumulator for complete same-campaign references before this revision.</summary>
        public CheckpointHistoryFrontier HistoryFrontier => historyFrontier;
        public CheckpointBlobReference NativeData { get; }
        public CheckpointBlobReference NativeInfo { get; }
        public CheckpointBlobReference NativePositions { get; }
        public CheckpointBlobReference GrantLedger { get; }
        public CheckpointBlobReference MutationReceipts { get; }
        public ulong TotalContentBytes { get; }
        public int CharacterCount => characters.Length;
        public int ActivePlayerCount => activeRoster.Length;
        public int ComponentCount => components.Length;
        public CheckpointCharacterReference GetCharacter(int index) => characters[index];
        public ulong GetActivePlayer(int index) => activeRoster[index];
        public CheckpointComponentReference GetComponent(int index) => components[index];

        public bool TryGetCharacter(ulong steamId, out CheckpointCharacterReference character)
        {
            for (int i = 0; i < characters.Length; i++)
                if (characters[i].SteamId == steamId)
                {
                    character = characters[i];
                    return true;
                }
            character = null;
            return false;
        }

        public static bool TryCreate(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, IList<CheckpointCharacterReference> characters,
            IList<ulong> activeRoster, out CheckpointManifest manifest, out CheckpointManifestFailure failure)
            => TryCreateCore(lineage, nativeData, nativeInfo, nativePositions, grantLedger,
                mutationReceipts, characters, activeRoster, 1, 0, null, null, null,
                out manifest, out failure);

        /// <summary>
        /// Creates a version 2 manifest with a canonical Merkle frontier. The
        /// history declaration is structurally checked here; its relationship to
        /// a parent and the exact committed parent reference is checked by
        /// CheckpointManifestSelection.TryValidateHistoryTransition.
        /// </summary>
        public static bool TryCreateWithHistory(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, IList<CheckpointCharacterReference> characters,
            IList<ulong> activeRoster, ulong historyStartRevision,
            IList<CheckpointHistoryNode> historyPeaks, out CheckpointManifest manifest,
            out CheckpointManifestFailure failure)
        {
            manifest = null;
            failure = CheckpointManifestFailure.InvalidHistory;
            try
            {
                if (lineage == null)
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                if (historyStartRevision == 0 || historyStartRevision > lineage.Revision)
                    return false;
                ulong leafCount = lineage.Revision - historyStartRevision;
                if (!CheckpointHistoryFrontier.TryCreate(leafCount, historyPeaks,
                        out CheckpointHistoryFrontier frontier, out _)) return false;
                if ((lineage.Kind == CampaignLineageKind.NewCampaign ||
                        lineage.Kind == CampaignLineageKind.Fork) &&
                    (historyStartRevision != 1 || leafCount != 0)) return false;
                return TryCreateCore(lineage, nativeData, nativeInfo, nativePositions,
                    grantLedger, mutationReceipts, characters, activeRoster,
                    CheckpointManifestCodec.HistoryVersion, historyStartRevision, frontier,
                    null, null, out manifest, out failure);
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointManifestFailure.InvalidHistory;
                return false;
            }
        }

        /// <summary>
        /// Creates a version 3 manifest carrying the durable purpose for one
        /// bounded bootstrap boundary. Its relation to the exact parent is
        /// checked by CheckpointManifestSelection.TryValidateHistoryTransition.
        /// </summary>
        public static bool TryCreateWithBootstrapPurpose(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, IList<CheckpointCharacterReference> characters,
            IList<ulong> activeRoster, ulong historyStartRevision,
            IList<CheckpointHistoryNode> historyPeaks, CheckpointBootstrapPurpose bootstrapPurpose,
            out CheckpointManifest manifest, out CheckpointManifestFailure failure)
        {
            manifest = null;
            failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
            try
            {
                if (lineage == null)
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                if (bootstrapPurpose == null || historyStartRevision == 0 ||
                    historyStartRevision > lineage.Revision)
                    return false;
                ulong leafCount = lineage.Revision - historyStartRevision;
                if (!CheckpointHistoryFrontier.TryCreate(leafCount, historyPeaks,
                        out CheckpointHistoryFrontier frontier, out _)) return false;
                if (lineage.Kind == CampaignLineageKind.Fork ||
                    (bootstrapPurpose.Phase == CheckpointBootstrapPhase.FreshEnrollmentBase &&
                     (lineage.Kind != CampaignLineageKind.NewCampaign || lineage.Revision != 1)) ||
                    (bootstrapPurpose.Phase == CheckpointBootstrapPhase.EnrollmentComplete &&
                     (lineage.Kind != CampaignLineageKind.Continue || lineage.Revision != 2)))
                    return false;
                return TryCreateCore(lineage, nativeData, nativeInfo, nativePositions,
                    grantLedger, mutationReceipts, characters, activeRoster,
                    CheckpointManifestCodec.BootstrapVersion, historyStartRevision, frontier,
                    bootstrapPurpose, null, out manifest, out failure);
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                return false;
            }
        }

        /// <summary>
        /// Creates a version 4 manifest (WP-11 S2): the history segment, an optional
        /// bootstrap purpose, and the canonical native root-member digest set. The set
        /// is part of the frame, so the revision reference binds it.
        /// </summary>
        public static bool TryCreateWithRootDigests(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, IList<CheckpointCharacterReference> characters,
            IList<ulong> activeRoster, ulong historyStartRevision,
            IList<CheckpointHistoryNode> historyPeaks, CheckpointBootstrapPurpose bootstrapPurpose,
            CheckpointRootDigestSet rootDigests, out CheckpointManifest manifest,
            out CheckpointManifestFailure failure)
        {
            manifest = null;
            failure = CheckpointManifestFailure.InvalidHistory;
            try
            {
                if (lineage == null)
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                if (rootDigests == null)
                {
                    failure = CheckpointManifestFailure.InvalidRootDigests;
                    return false;
                }
                if (historyStartRevision == 0 || historyStartRevision > lineage.Revision)
                    return false;
                ulong leafCount = lineage.Revision - historyStartRevision;
                if (!CheckpointHistoryFrontier.TryCreate(leafCount, historyPeaks,
                        out CheckpointHistoryFrontier frontier, out _)) return false;
                if ((lineage.Kind == CampaignLineageKind.NewCampaign ||
                        lineage.Kind == CampaignLineageKind.Fork) &&
                    (historyStartRevision != 1 || leafCount != 0)) return false;
                if (bootstrapPurpose != null &&
                    (lineage.Kind == CampaignLineageKind.Fork ||
                    (bootstrapPurpose.Phase == CheckpointBootstrapPhase.FreshEnrollmentBase &&
                     (lineage.Kind != CampaignLineageKind.NewCampaign || lineage.Revision != 1)) ||
                    (bootstrapPurpose.Phase == CheckpointBootstrapPhase.EnrollmentComplete &&
                     (lineage.Kind != CampaignLineageKind.Continue || lineage.Revision != 2))))
                    return false;
                return TryCreateCore(lineage, nativeData, nativeInfo, nativePositions,
                    grantLedger, mutationReceipts, characters, activeRoster,
                    CheckpointManifestCodec.RootDigestVersion, historyStartRevision, frontier,
                    bootstrapPurpose, rootDigests, out manifest, out failure);
            }
            catch (Exception)
            {
                manifest = null;
                failure = CheckpointManifestFailure.InvalidHistory;
                return false;
            }
        }

        private static bool TryCreateCore(CampaignLineage lineage,
            CheckpointBlobReference nativeData, CheckpointBlobReference nativeInfo,
            CheckpointBlobReference nativePositions, CheckpointBlobReference grantLedger,
            CheckpointBlobReference mutationReceipts, IList<CheckpointCharacterReference> characters,
            IList<ulong> activeRoster, byte ownedEncodingVersion,
            ulong ownedHistoryStartRevision, CheckpointHistoryFrontier ownedHistoryFrontier,
            CheckpointBootstrapPurpose ownedBootstrapPurpose, CheckpointRootDigestSet ownedRootDigests,
            out CheckpointManifest manifest, out CheckpointManifestFailure failure)
        {
            manifest = null;
            failure = CheckpointManifestFailure.MalformedPayload;
            try
            {
                if (lineage == null)
                {
                    failure = CheckpointManifestFailure.InvalidLineage;
                    return false;
                }
                if (ownedEncodingVersion == CheckpointManifestCodec.HistoryVersion ||
                    ownedEncodingVersion == CheckpointManifestCodec.BootstrapVersion ||
                    ownedEncodingVersion == CheckpointManifestCodec.RootDigestVersion)
                {
                    if (ownedHistoryStartRevision == 0 || ownedHistoryStartRevision > lineage.Revision ||
                        ownedHistoryFrontier == null ||
                        ownedHistoryFrontier.LeafCount != lineage.Revision - ownedHistoryStartRevision)
                    {
                        failure = CheckpointManifestFailure.InvalidHistory;
                        return false;
                    }
                }
                else if (ownedEncodingVersion != CheckpointManifestCodec.Version ||
                    ownedHistoryStartRevision != 0 || ownedHistoryFrontier != null)
                {
                    failure = CheckpointManifestFailure.InvalidHistory;
                    return false;
                }
                // Version 3 always binds a purpose; version 4 may bind one (the optional
                // presence byte); versions 1 and 2 never do.
                if ((ownedEncodingVersion == CheckpointManifestCodec.BootstrapVersion &&
                        ownedBootstrapPurpose == null) ||
                    (ownedEncodingVersion != CheckpointManifestCodec.BootstrapVersion &&
                        ownedEncodingVersion != CheckpointManifestCodec.RootDigestVersion &&
                        ownedBootstrapPurpose != null))
                {
                    failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
                    return false;
                }
                // Version 4 always binds the root digest set; no other version may carry one.
                if ((ownedEncodingVersion == CheckpointManifestCodec.RootDigestVersion) !=
                    (ownedRootDigests != null))
                {
                    failure = CheckpointManifestFailure.InvalidRootDigests;
                    return false;
                }
                ulong total = 0;
                if (!TryAdd(nativeData, MaxNativeDataBytes, ref total, out failure) ||
                    !TryAdd(nativeInfo, MaxNativeInfoBytes, ref total, out failure) ||
                    !TryAdd(nativePositions, MaxNativePositionsBytes, ref total, out failure) ||
                    !TryAdd(grantLedger, MaxGrantLedgerBytes, ref total, out failure) ||
                    !TryAdd(mutationReceipts, MaxMutationReceiptsBytes, ref total, out failure) ||
                    !TryFreezeCharacters(characters, out var frozenCharacters, out failure) ||
                    !TryFreezeRoster(activeRoster, out var frozenRoster, out failure)) return false;
                foreach (var character in frozenCharacters)
                    if (!TryAdd(character.State, MaxCharacterBytes, ref total, out failure)) return false;
                foreach (ulong actor in frozenRoster)
                {
                    bool found = false;
                    foreach (var character in frozenCharacters) found |= character.SteamId == actor;
                    if (!found)
                    {
                        failure = CheckpointManifestFailure.MissingActiveCharacter;
                        return false;
                    }
                }
                if (lineage.Kind == CampaignLineageKind.NewCampaign)
                {
                    if (frozenCharacters.Length != frozenRoster.Length)
                    {
                        failure = CheckpointManifestFailure.UnknownOfflineCharacter;
                        return false;
                    }
                    foreach (var character in frozenCharacters)
                        if (character.Revision != 1)
                        {
                            failure = CheckpointManifestFailure.CharacterRevisionMismatch;
                            return false;
                    }
                }
                if (ownedBootstrapPurpose != null &&
                    !ValidateBootstrapShape(lineage, frozenCharacters, frozenRoster,
                        ownedHistoryStartRevision, ownedHistoryFrontier,
                        ownedBootstrapPurpose, out failure)) return false;
                manifest = new CheckpointManifest(lineage, nativeData, nativeInfo, nativePositions,
                    grantLedger, mutationReceipts, frozenCharacters, frozenRoster, total,
                    ownedEncodingVersion, ownedHistoryStartRevision, ownedHistoryFrontier,
                    ownedBootstrapPurpose, ownedRootDigests);
                failure = CheckpointManifestFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointManifestFailure.MalformedPayload;
                return false;
            }
        }

        private static bool ValidateBootstrapShape(CampaignLineage lineage,
            CheckpointCharacterReference[] frozenCharacters, ulong[] frozenRoster,
            ulong historyStartRevision, CheckpointHistoryFrontier historyFrontier,
            CheckpointBootstrapPurpose purpose, out CheckpointManifestFailure failure)
        {
            failure = CheckpointManifestFailure.InvalidBootstrapPurpose;
            if (lineage == null || purpose == null || historyFrontier == null ||
                historyStartRevision != 1 ||
                !purpose.ContainsAcceptedActor(purpose.HostSteamId)) return false;
            if (purpose.Phase == CheckpointBootstrapPhase.FreshEnrollmentBase)
            {
                if (lineage.Kind != CampaignLineageKind.NewCampaign || lineage.Revision != 1 ||
                    historyFrontier.LeafCount != 0 || historyFrontier.PeakCount != 0 ||
                    frozenRoster.Length != 1 || frozenRoster[0] != purpose.HostSteamId ||
                    frozenCharacters.Length != 1 ||
                    frozenCharacters[0].SteamId != purpose.HostSteamId ||
                    frozenCharacters[0].Revision != 1) return false;
            }
            else if (purpose.Phase == CheckpointBootstrapPhase.EnrollmentComplete)
            {
                if (lineage.Kind != CampaignLineageKind.Continue || lineage.Revision != 2 ||
                    historyFrontier.LeafCount != 1 || frozenRoster.Length != purpose.AcceptedRosterCount ||
                    frozenCharacters.Length != purpose.AcceptedRosterCount) return false;
                for (int i = 0; i < purpose.AcceptedRosterCount; i++)
                {
                    ulong actor = purpose.GetAcceptedRosterMember(i);
                    if (frozenRoster[i] != actor || frozenCharacters[i].SteamId != actor ||
                        frozenCharacters[i].Revision != (actor == purpose.HostSteamId ? 2UL : 1UL))
                        return false;
                }
            }
            else return false;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        private static bool TryAdd(CheckpointBlobReference blob, ulong maximum, ref ulong total,
            out CheckpointManifestFailure failure)
        {
            if (blob == null)
            {
                failure = CheckpointManifestFailure.MissingComponent;
                return false;
            }
            if (blob.ByteLength > maximum)
            {
                failure = CheckpointManifestFailure.InvalidLength;
                return false;
            }
            if (blob.ByteLength > MaxTotalContentBytes - total)
            {
                failure = CheckpointManifestFailure.TotalSizeExceeded;
                return false;
            }
            total += blob.ByteLength;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        internal static bool TryFreezeCharacters(IList<CheckpointCharacterReference> source,
            out CheckpointCharacterReference[] frozen, out CheckpointManifestFailure failure)
        {
            frozen = null;
            failure = CheckpointManifestFailure.CharacterLimitExceeded;
            if (source == null) return false;
            int count = source.Count;
            if (count < 1 || count > MaxCharacters) return false;
            var copy = new CheckpointCharacterReference[count];
            for (int i = 0; i < count; i++)
            {
                copy[i] = source[i];
                if (copy[i] == null)
                {
                    failure = CheckpointManifestFailure.InvalidCharacter;
                    return false;
                }
            }
            if (source.Count != count) return false;
            Array.Sort(copy, (a, b) => a.SteamId.CompareTo(b.SteamId));
            for (int i = 1; i < count; i++)
                if (copy[i - 1].SteamId == copy[i].SteamId)
                {
                    failure = CheckpointManifestFailure.DuplicateCharacter;
                    return false;
                }
            frozen = copy;
            failure = CheckpointManifestFailure.None;
            return true;
        }

        internal static bool TryFreezeRoster(IList<ulong> source,
            out ulong[] frozen, out CheckpointManifestFailure failure)
        {
            frozen = null;
            failure = CheckpointManifestFailure.InvalidRoster;
            if (source == null) return false;
            int count = source.Count;
            if (count < 1 || count > MaxActivePlayers) return false;
            var copy = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                copy[i] = source[i];
                if (copy[i] == 0) return false;
            }
            if (source.Count != count) return false;
            Array.Sort(copy);
            for (int i = 1; i < count; i++)
                if (copy[i - 1] == copy[i])
                {
                    failure = CheckpointManifestFailure.DuplicateRosterMember;
                    return false;
                }
            frozen = copy;
            failure = CheckpointManifestFailure.None;
            return true;
        }
    }
}
