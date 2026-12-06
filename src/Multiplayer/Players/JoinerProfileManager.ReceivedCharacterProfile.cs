using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        private sealed partial class JoinerProfile
        {
            private const string RedTechnologyPointsParam =
                PersonalCharacterParameters.RedTechnologyPointsKey;
            private const string GreenTechnologyPointsParam =
                PersonalCharacterParameters.GreenTechnologyPointsKey;
            private const string BlueTechnologyPointsParam =
                PersonalCharacterParameters.BlueTechnologyPointsKey;
            private const string VioletTechnologyPointsParam =
                PersonalCharacterParameters.VioletTechnologyPointsKey;
            private const string RefugeeGratitudeParam =
                PersonalCharacterParameters.RefugeeGratitudeKey;
            private const byte RevisionKindBaseline = 1;
            private const byte RevisionKindHostCommit = 2;

            private struct ItemTraversalEntry
            {
                public ItemTraversalEntry(Item item, int depth)
                {
                    Item = item;
                    Depth = depth;
                }

                public Item Item;
                public int Depth;
            }

            private enum PreparedItemRoot
            {
                Inventory,
                Toolbelt,
                Overhead
            }

            private enum ProfileWriteProjection
            {
                DurableRecord,
                CheckpointCharacter
            }

            /// <summary>
            /// Checkpoint and bootstrap profile bodies can arrive from peers.
            /// The runtime BinaryReader may size its string buffer from the
            /// untrusted 7-bit length prefix, so every string length is first
            /// bounded by the bytes actually remaining in the exact body.
            /// Valid bodies decode to the same strings as the base reader.
            /// </summary>
            private sealed class BoundedProfileBinaryReader : BinaryReader
            {
                private static readonly UTF8Encoding Utf8 = new UTF8Encoding();

                public BoundedProfileBinaryReader(Stream input)
                    : base(input, Utf8)
                {
                }

                public override string ReadString()
                {
                    int length = Read7BitEncodedInt();
                    if (length < 0)
                        throw new InvalidDataException(
                            "character profile string length is negative");
                    if (length == 0) return string.Empty;
                    Stream stream = BaseStream;
                    if (stream == null || !stream.CanSeek ||
                        length > stream.Length - stream.Position)
                        throw new EndOfStreamException(
                            "character profile string length exceeds the remaining body");
                    byte[] bytes = ReadBytes(length);
                    if (bytes.Length != length)
                        throw new EndOfStreamException(
                            "character profile string ended early");
                    return Utf8.GetString(bytes);
                }
            }

            /// <summary>
            /// Caps checkpoint body growth while BinaryWriter is encoding. A
            /// post-serialization length check alone would permit an oversized
            /// profile to grow an unbounded intermediate buffer first.
            /// </summary>
            private sealed class BoundedProfileWriteStream : Stream
            {
                private readonly Stream inner;
                private readonly long maximumLength;

                public BoundedProfileWriteStream(Stream inner, long maximumLength)
                {
                    this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
                    this.maximumLength = maximumLength;
                }

                public override bool CanRead => false;
                public override bool CanSeek => false;
                public override bool CanWrite => inner.CanWrite;
                public override long Length => inner.Length;
                public override long Position
                {
                    get => inner.Position;
                    set => throw new NotSupportedException();
                }
                public override void Flush() => inner.Flush();
                public override int Read(byte[] buffer, int offset, int count)
                    => throw new NotSupportedException();
                public override long Seek(long offset, SeekOrigin origin)
                    => throw new NotSupportedException();
                public override void SetLength(long value)
                    => throw new NotSupportedException();
                public override void Write(byte[] buffer, int offset, int count)
                {
                    if (count < 0 || inner.Position > maximumLength - count)
                        throw new InvalidDataException(
                            "character capsule profile body exceeds its byte bound");
                    inner.Write(buffer, offset, count);
                }
                public override void WriteByte(byte value)
                {
                    if (inner.Position >= maximumLength)
                        throw new InvalidDataException(
                            "character capsule profile body exceeds its byte bound");
                    inner.WriteByte(value);
                }
            }

            private struct PreparedItemValidationEntry
            {
                public PreparedItemValidationEntry(
                    Item item,
                    int depth,
                    PreparedItemRoot root)
                {
                    Item = item;
                    Depth = depth;
                    Root = root;
                }

                public Item Item;
                public int Depth;
                public PreparedItemRoot Root;
            }

            private int inventorySize;
            private readonly List<string> inventoryItems = new List<string>();
            private readonly List<string> toolbeltItems = new List<string>();
            private CharacterToolbarState toolbarState;
            private string gameVersion;
            private float money;
            private bool hasMoney;
            private float health;
            private bool hasHealthState;
            private float energy;
            private float tiredness;
            private float tired;
            private bool hasEnergyState;
            private float progress;
            private float durability;
            private bool hasProgressDurabilityState;
            private int maximumHealth;
            private int maximumEnergy;
            private int maximumSanity;
            private bool hasMaximumStats;
            private float sanity;
            private bool hasSanityState;
            private float redTechnologyPoints;
            private float greenTechnologyPoints;
            private float blueTechnologyPoints;
            private float violetTechnologyPoints;
            private bool hasTechnologyPointBalances;
            private float refugeeGratitudePoints;
            private bool hasRefugeeGratitude;
            private float buffsCapturedAtGameTime;
            private bool hasBuffState;
            private readonly List<string> buffJsons = new List<string>();
            private readonly List<string> personalGrantReceipts =
                new List<string>();
            private readonly List<PersonalCharacterParameter>
                characterParameters = new List<PersonalCharacterParameter>();
            private PersonalMixedStatResiduals mixedStatResiduals;
            // Format 19+: the custody ids this character has been credited for (empty for formats 17 and 18).
            private PayerCreditMarker payerCreditMarker = PayerCreditMarker.Empty;

            // WP-6 stage 2 (iii-a): the live marker of the local character is written into the captured body only.
            internal void SetPayerCreditMarker(PayerCreditMarker value)
            {
                payerCreditMarker = value ?? PayerCreditMarker.Empty;
            }

            // Formats 17 and 18 predate payer-credit markers and install as empty.
            internal PayerCreditMarker PayerCreditMarkerForInstall =>
                sourceFormatVersion == CampaignCharacterRecordCodec.RetainedProfileFormatVersion ||
                sourceFormatVersion == CampaignCharacterRecordCodec.RetainedPreviousProfileFormatVersion
                    ? PayerCreditMarker.Empty : payerCreditMarker;
            private string overheadItemJson = string.Empty;
            private string overheadItemId = "none";
            private List<Item> preparedInventoryItems;
            private List<Item> preparedToolbeltItems;
            private Item preparedOverheadItem;
            private bool hasPreparedItemCandidates;
            private float positionX;
            private float positionY;
            private float positionZ;
            private bool hasPosition;
            private CharacterCosmeticsState cosmeticsState;
            private CharacterIdentificationColor identificationColor;
            private CharacterRecordLineage characterLineage;
            private NativeBootstrapFreshSourceEvidence nativeFreshSourceEvidence;
            // Exact source capsule bytes are separately wrapped by the local
            // profile envelope. This immutable custody never follows mutations
            // to the detached native-profile install candidate.
            private FrozenCampaignCharacterCapsule sourceCapsuleCustody;

            /// <summary>
            /// The Steam-ID character this record's stored state belongs to, or
            /// zero when the record predates identity binding (formats 2-16). It is
            /// written from the same handle that scopes the record's file name, so
            /// a record can be refused for a character it does not belong to even
            /// when the file was copied to that character's path.
            /// </summary>
            private ulong characterSteamId;
            private int sourceFormatVersion;
            private string boundSaveHash = string.Empty;
            private string parentSaveHash = string.Empty;
            private byte revisionKind;

            public int InventoryCount => inventoryItems.Count;
            public int ToolbeltCount => toolbeltItems.Count;
            public float Money => money;
            public float Health => health;
            public float Energy => energy;
            public string ProgressDurabilitySummary =>
                hasProgressDurabilityState
                    ? $"progress={progress:F2}, durability={durability:F2}"
                    : "progress/durability=legacy-host-baseline";
            public string MaximumStatsSummary =>
                hasMaximumStats
                    ? $"hp={maximumHealth},energy={maximumEnergy},sanity={maximumSanity}," +
                      $"current_sanity=" +
                      $"{(hasSanityState ? sanity.ToString("F2") : "legacy-host-baseline")}"
                    : "legacy-host-baseline";
            public string TechnologyPointsSummary =>
                hasTechnologyPointBalances
                    ? $"r={redTechnologyPoints:F0},g={greenTechnologyPoints:F0}," +
                      $"b={blueTechnologyPoints:F0},v={violetTechnologyPoints:F0}"
                    : "legacy-host-baseline";
            public string RefugeeGratitudeSummary =>
                hasRefugeeGratitude
                    ? refugeeGratitudePoints.ToString("F0")
                    : "legacy-host-baseline";
            public int BuffCount => buffJsons.Count;
            public int PersonalGrantReceiptCount =>
                personalGrantReceipts.Count;
            public int CharacterParameterCount => characterParameters.Count;
            public string OverheadItemId => overheadItemId;

            /// <summary>
            /// Durable host-assigned identification colour, or null when this
            /// character has not received one yet. Never a guessed default.
            /// </summary>
            public CharacterIdentificationColor IdentificationColor =>
                identificationColor;

            /// <summary>
            /// The character this record's own identity claim names, or zero when
            /// the record predates identity binding. Never a guessed default.
            /// </summary>
            public ulong RecordedSteamId => characterSteamId;

            /// <summary>
            /// True when this record may be installed as the given character: it
            /// carries no identity/lineage claim (a legacy record scoped by its
            /// file name) or every present claim names exactly that Steam ID.
            /// A record that claims another character is never installable, even
            /// when it sits at this character's path.
            /// </summary>
            public bool IsBoundToCharacter(SteamIdCharacterHandle handle)
            {
                return CharacterRecordIdentity.AllowsInstall(
                    characterSteamId,
                    characterLineage,
                    handle != null ? handle.SteamId : 0UL);
            }

            /// <summary>
            /// The campaign revision this record was captured against, or null for
            /// a record that predates the lineage binding or was written before a
            /// head reference existed. A null lineage is never treated as an
            /// ancestry claim: only exact-revision binding applies to it.
            /// </summary>
            public CharacterRecordLineage Lineage => characterLineage;

            /// <summary>
            /// Binds this record to an exact published campaign head and to the
            /// character's own revision inside it. The caller must have verified
            /// the head independently; this records the claim, it does not
            /// establish one.
            /// </summary>
            public bool TryBindToCampaignHead(SteamIdCharacterHandle handle,
                CampaignHeadReference head, ulong characterRevision, byte[] characterDigest)
            {
                if (handle == null || !IsBoundToCharacter(handle) ||
                    !CharacterRecordLineage.TryCreate(head, handle.SteamId,
                        characterRevision, characterDigest, out CharacterRecordLineage lineage,
                        out _))
                {
                    return false;
                }
                characterLineage = lineage;
                return true;
            }

            public void BindToRevision(
                string saveHash,
                string parentHash,
                bool isBaseline)
            {
                // Binding a saved revision must not relabel a retained
                // format-17 record as format 18: it has no residual tail.
                sourceFormatVersion = sourceFormatVersion ==
                    CampaignCharacterRecordCodec.RetainedProfileFormatVersion
                    ? CampaignCharacterRecordCodec.RetainedProfileFormatVersion
                    : FormatVersion;
                boundSaveHash = (saveHash ?? string.Empty)
                    .Trim()
                    .ToLowerInvariant();
                parentSaveHash = (parentHash ?? string.Empty)
                    .Trim()
                    .ToLowerInvariant();
                revisionKind = isBaseline
                    ? RevisionKindBaseline
                    : RevisionKindHostCommit;
            }

            public bool IsBoundToRevision(string saveHash)
            {
                string expected = (saveHash ?? string.Empty)
                    .Trim()
                    .ToLowerInvariant();
                return sourceFormatVersion >= 5 &&
                       sourceFormatVersion <= FormatVersion &&
                       (revisionKind == RevisionKindBaseline ||
                        revisionKind == RevisionKindHostCommit) &&
                       expected.Length == 64 &&
                       string.Equals(
                           boundSaveHash,
                           expected,
                           StringComparison.Ordinal);
            }

            /// <summary>
            /// Reads only the position that this already admitted profile owns.
            /// No world object, legacy sidecar, proxy snapshot or fallback is
            /// consulted, and this accessor does not mutate profile state.
            /// </summary>
            public bool TryGetCheckpointPosition(
                out float x, out float y, out float z)
            {
                x = positionX;
                y = positionY;
                z = positionZ;
                return hasPosition &&
                    IsFiniteInRange(x, -MaxPositionMagnitude, MaxPositionMagnitude) &&
                    IsFiniteInRange(y, -MaxPositionMagnitude, MaxPositionMagnitude) &&
                    IsFiniteInRange(z, -MaxPositionMagnitude, MaxPositionMagnitude);
            }

            private static bool CheckpointAuthorityCurrent(Func<bool> predicate)
            {
                try { return predicate != null && predicate(); }
                catch { return false; }
            }

            /// <summary>
            /// Serializes this character's complete format-18 personal state into
            /// an independent checkpoint capsule. Native-save binding and prior
            /// campaign lineage are omitted by the projection without changing
            /// this profile object.
            /// </summary>
            public bool TrySerializeCheckpointCharacter(
                SteamIdCharacterHandle handle, ulong characterRevision,
                Func<bool> canSerialize, out byte[] capsule,
                out CampaignCharacterRecordFailure failure)
            {
                capsule = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (sourceCapsuleCustody != null &&
                    CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(
                        sourceCapsuleCustody.EncodingVersion))
                {
                    failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (handle == null || handle.SteamId == 0UL ||
                    characterSteamId == 0UL || characterSteamId != handle.SteamId ||
                    !IsBoundToCharacter(handle))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (characterRevision == 0UL)
                {
                    failure = CampaignCharacterRecordFailure.InvalidRevision;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(sourceFormatVersion) ||
                    !HasCompleteCheckpointCharacterState())
                {
                    failure = CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                if (!EnsureRecordManifestCoverage())
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                // Do not run ValidateSemanticState on the source object: that
                // routine owns transient prepared-item caches and can update
                // the derived overhead-item label. The decoded detached copy is
                // semantically validated below before any frame is returned.
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] appearanceBytes;
                try { appearanceBytes = cosmeticsState.ToBytes(); }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (appearanceBytes == null ||
                    !CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = appearanceBytes == null
                        ? CampaignCharacterRecordFailure.InvalidProfileBody
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                try
                {
                    byte[] profileBody;
                    using (var bodyStream = new MemoryStream())
                    using (var bounded = new BoundedProfileWriteStream(bodyStream,
                               CampaignCharacterRecordCodec.MaximumProfileBodyBytes))
                    using (var writer = new BinaryWriter(bounded,
                               new UTF8Encoding(false, true), true))
                    {
                        WriteProfileRecord(writer,
                            ProfileWriteProjection.CheckpointCharacter,
                            handle.SteamId, appearanceBytes);
                        writer.Flush();
                        if (!CheckpointAuthorityCurrent(canSerialize))
                        {
                            failure = CampaignCharacterRecordFailure.Superseded;
                            return false;
                        }
                        if (bodyStream.Length <= 0 ||
                            bodyStream.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                        {
                            failure = CampaignCharacterRecordFailure.InvalidLength;
                            return false;
                        }
                        profileBody = bodyStream.ToArray();
                    }

                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (!CampaignCharacterRecordCodec.TryEncodeOpaque(handle.SteamId,
                            characterRevision,
                            CampaignCharacterRecordCodec.FormatOfProfileBody(profileBody),
                            profileBody,
                            out CampaignCharacterRecordFrame frame, out failure))
                        return false;

                    byte[] encoded = frame.GetEncodedBytes();
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (!TryDeserializeCheckpointCharacter(encoded, handle.SteamId,
                            canSerialize, out _, out failure))
                        return false;
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    capsule = encoded;
                    failure = CampaignCharacterRecordFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    capsule = null;
                    failure = CheckpointAuthorityCurrent(canSerialize)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            /// <summary>
            /// Performs native format-17 profile admission for a capsule. Opaque
            /// framing alone is insufficient: parsing, semantic validation,
            /// absent lineage, exact owner, and canonical checkpoint re-encoding
            /// are all required before a profile is returned.
            /// </summary>
            public static bool TryDeserializeCheckpointCharacter(
                byte[] capsule, ulong expectedSteamId, Func<bool> canSerialize,
                out JoinerProfile admitted,
                out CampaignCharacterRecordFailure failure)
            {
                admitted = null;
                if (expectedSteamId == 0UL)
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsule,
                        out CampaignCharacterRecordFrame frame, out failure))
                    return false;
                if (frame.SteamId != expectedSteamId)
                {
                    failure = CampaignCharacterRecordFailure.OwnerMismatch;
                    return false;
                }

                byte[] body = frame.GetProfileBody();
                if (!EnsureRecordManifestCoverage() ||
                    !CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                JoinerProfile candidate;
                using (var bodyStream = new MemoryStream(body, false))
                using (var reader = new BoundedProfileBinaryReader(bodyStream))
                    candidate = TryReadProfile(reader, false, out _);
                if (candidate == null ||
                    candidate.sourceFormatVersion != frame.ProfileFormatVersion ||
                    !CampaignCharacterRecordCodec.IsSupportedProfileFormatVersion(candidate.sourceFormatVersion) ||
                    candidate.characterSteamId != expectedSteamId ||
                    candidate.characterLineage != null)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] appearanceBytes;
                try { appearanceBytes = candidate.cosmeticsState?.ToBytes(); }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (appearanceBytes == null ||
                    !CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = appearanceBytes == null
                        ? CampaignCharacterRecordFailure.InvalidProfileBody
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] canonical;
                try
                {
                    using (var canonicalStream = new MemoryStream())
                    using (var bounded = new BoundedProfileWriteStream(canonicalStream,
                               CampaignCharacterRecordCodec.MaximumProfileBodyBytes))
                    using (var writer = new BinaryWriter(bounded,
                               new UTF8Encoding(false, true), true))
                    {
                        candidate.WriteProfileRecord(writer,
                            ProfileWriteProjection.CheckpointCharacter,
                            expectedSteamId, appearanceBytes);
                        writer.Flush();
                        if (canonicalStream.Length >
                            CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                        {
                            failure = CampaignCharacterRecordFailure.InvalidLength;
                            return false;
                        }
                        canonical = canonicalStream.ToArray();
                    }
                }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (!BytesEqual(body, canonical))
                {
                    failure = CampaignCharacterRecordFailure.NonCanonicalProfileBody;
                    return false;
                }
                if (!candidate.TryAttachSourceCapsuleCustody(
                        FrozenCampaignCharacterCapsule.FromDecodedFrame(frame)))
                {
                    failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    candidate = null;
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                admitted = candidate;
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }

            /// <summary>
            /// Captures one bounded, immutable canonical body first. A typed
            /// current-ledger adapter can then read these exact bytes and digest
            /// to build sidecar rows before capsule framing. This is content custody,
            /// not checkpoint membership or runtime authority.
            /// </summary>
            public bool TryCaptureCheckpointCharacterBody(
                SteamIdCharacterHandle handle, ulong characterRevision,
                Func<bool> canCapture,
                out CampaignCharacterProfileBodyCapture bodyCapture,
                out CampaignCharacterRecordFailure failure)
            {
                bodyCapture = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (!CheckpointAuthorityCurrent(canCapture))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (handle == null || handle.SteamId == 0UL ||
                    characterSteamId == 0UL || characterSteamId != handle.SteamId ||
                    !IsBoundToCharacter(handle))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (characterRevision == 0UL)
                {
                    failure = CampaignCharacterRecordFailure.InvalidRevision;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(sourceFormatVersion) ||
                    !HasCompleteCheckpointCharacterState())
                {
                    failure = CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                if (!EnsureRecordManifestCoverage())
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canCapture))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                try
                {
                    if (!TrySerializeCanonicalCheckpointCharacterBody(
                            handle.SteamId, canCapture, out byte[] profileBody,
                            out failure))
                        return false;
                    if (!CampaignCharacterProfileBodyCapture.TryCreateContent(
                            handle.SteamId, characterRevision,
                            CampaignCharacterRecordCodec.FormatOfProfileBody(profileBody),
                            profileBody, out bodyCapture))
                    {
                        failure = CampaignCharacterRecordFailure.InvalidLength;
                        return false;
                    }
                    if (!CheckpointAuthorityCurrent(canCapture))
                    {
                        bodyCapture = null;
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    failure = CampaignCharacterRecordFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    bodyCapture = null;
                    failure = CheckpointAuthorityCurrent(canCapture)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            /// <summary>
            /// Uses the same canonical format-18 writer and reader as a
            /// revisioned checkpoint body, but leaves revision authority to its
            /// future typed owner. This method returns content only.
            /// </summary>
            internal bool TryFreezeNativeBootstrapProfileBody(
                SteamIdCharacterHandle handle,
                Func<bool> producerCurrent,
                out NativeBootstrapProfileBodyContent content,
                out CampaignCharacterRecordFailure failure)
            {
                content = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (!CheckpointAuthorityCurrent(producerCurrent))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (handle == null || handle.SteamId == 0UL ||
                    characterSteamId != handle.SteamId ||
                    !IsBoundToCharacter(handle))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(sourceFormatVersion) ||
                    !HasCompleteCheckpointCharacterState() ||
                    buffJsons.Count != 0 ||
                    BitConverter.ToInt32(BitConverter.GetBytes(
                        buffsCapturedAtGameTime), 0) != 0)
                {
                    failure = CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                if (!EnsureRecordManifestCoverage() ||
                    !CheckpointAuthorityCurrent(producerCurrent))
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }

                try
                {
                    if (!TrySerializeCanonicalCheckpointCharacterBody(
                            handle.SteamId, producerCurrent,
                            out byte[] profileBody, out failure))
                        return false;
                    if (!NativeBootstrapProfileBodyContent.TryCreateContent(
                            handle.SteamId,
                            CampaignCharacterRecordCodec.FormatOfProfileBody(profileBody),
                            profileBody, out content))
                    {
                        failure = CampaignCharacterRecordFailure.InvalidLength;
                        return false;
                    }
                    if (!CheckpointAuthorityCurrent(producerCurrent))
                    {
                        content = null;
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (nativeFreshSourceEvidence == null)
                    {
                        content = null;
                        failure = CampaignCharacterRecordFailure.IncompleteProfile;
                        return false;
                    }
                    failure = CampaignCharacterRecordFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    content = null;
                    failure = CheckpointAuthorityCurrent(producerCurrent)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            internal bool TryGetNativeBootstrapSourceEvidence(
                out INativeBootstrapProfileSourceEvidence sourceEvidence)
            {
                sourceEvidence = nativeFreshSourceEvidence;
                return sourceEvidence != null;
            }

            private sealed class NativeBootstrapFreshSourceEvidence :
                INativeBootstrapProfileSourceEvidence
            {
                private readonly JoinerProfile profile;
                private readonly NativeBootstrapFreshSourceSnapshot snapshot;
                private readonly MixedCharacterStatComposition.FreshDetachedZeroCapture
                    mixedSource;
                private readonly string[] personalGrantReceipts;

                internal NativeBootstrapFreshSourceEvidence(
                    JoinerProfile profile,
                    NativeBootstrapFreshSourceSnapshot snapshot,
                    MixedCharacterStatComposition.FreshDetachedZeroCapture mixedSource)
                {
                    this.profile = profile;
                    this.snapshot = snapshot;
                    this.mixedSource = mixedSource;
                    personalGrantReceipts = profile?.personalGrantReceipts?.ToArray();
                }

                public bool NativeBootstrapSourceStillMatches(
                    NativeCampaignBootstrapCoordinator.Attempt owner,
                    CosmeticsSync.NativeBootstrapAppearanceCapture appearance)
                {
                    if (profile == null || owner == null || appearance == null ||
                        snapshot == null ||
                        !owner.IsFreshProfileCapturePassiveCurrent(snapshot.Save,
                            snapshot.Item, appearance) || mixedSource == null ||
                        !mixedSource.IsStillCurrent(snapshot.Save,
                            snapshot.Parameters, snapshot.Buffs) ||
                        !SameVectorBits(snapshot.Save.player_position,
                            snapshot.Position) ||
                        !snapshot.TryGetIntegerParameter("inventory_size", 0,
                            out int expectedInventorySize) ||
                        expectedInventorySize != profile.inventorySize ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            snapshot.Money, profile.money) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            snapshot.Health, profile.health) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            snapshot.Progress, profile.progress) ||
                        !MixedCharacterStatComposition.SameFloatBits(
                            snapshot.Durability, profile.durability) ||
                        snapshot.MaximumHealth != profile.maximumHealth ||
                        snapshot.MaximumEnergy != profile.maximumEnergy ||
                        snapshot.MaximumSanity != profile.maximumSanity ||
                        !ParameterMatches(snapshot, "energy", 0f, profile.energy) ||
                        !ParameterMatches(snapshot, "tiredness", 0f, profile.tiredness) ||
                        !ParameterMatches(snapshot, "tired", 0f, profile.tired) ||
                        !ParameterMatches(snapshot, "sanity", snapshot.MaximumSanity,
                            profile.sanity) ||
                        !ParameterMatches(snapshot, RedTechnologyPointsParam, 0f,
                            profile.redTechnologyPoints) ||
                        !ParameterMatches(snapshot, GreenTechnologyPointsParam, 0f,
                            profile.greenTechnologyPoints) ||
                        !ParameterMatches(snapshot, BlueTechnologyPointsParam, 0f,
                            profile.blueTechnologyPoints) ||
                        !ParameterMatches(snapshot, VioletTechnologyPointsParam, 0f,
                            profile.violetTechnologyPoints) ||
                        !ParameterMatches(snapshot, RefugeeGratitudeParam, 0f,
                            profile.refugeeGratitudePoints) ||
                        !string.Equals(snapshot.GameVersion.ToString(
                                System.Globalization.CultureInfo.InvariantCulture),
                            profile.gameVersion, StringComparison.Ordinal) ||
                        profile.inventoryItems.Count != 0 ||
                        profile.toolbeltItems.Count != 0 ||
                        profile.buffJsons.Count != 0 ||
                        BitConverter.ToInt32(BitConverter.GetBytes(
                            profile.buffsCapturedAtGameTime), 0) != 0 ||
                        profile.identificationColor != null ||
                        profile.overheadItemJson.Length != 0 ||
                        !appearance.IsPassivelyCurrent())
                        return false;

                    string[] toolbar = snapshot.ToolbarCopy;
                    string[] frozenToolbar = profile.toolbarState?.ToArray();
                    if (frozenToolbar == null || toolbar.Length != frozenToolbar.Length)
                        return false;
                    for (int index = 0; index < toolbar.Length; index++)
                        if (!string.Equals(toolbar[index] ?? string.Empty,
                                frozenToolbar[index], StringComparison.Ordinal))
                            return false;

                    if (personalGrantReceipts == null ||
                        !SameStrings(personalGrantReceipts,
                            profile.personalGrantReceipts))
                        return false;
                    return true;
                }

                private static bool ParameterMatches(
                    NativeBootstrapFreshSourceSnapshot snapshot,
                    string key, float missingDefault,
                    float expected)
                {
                    return snapshot.TryGetParameter(key, missingDefault,
                               out float value, out bool present) &&
                        MixedCharacterStatComposition.SameFloatBits(
                            present ? value : missingDefault, expected);
                }

                private static bool SameVectorBits(Vector3 left, Vector3 right) =>
                    MixedCharacterStatComposition.SameFloatBits(left.x, right.x) &&
                    MixedCharacterStatComposition.SameFloatBits(left.y, right.y) &&
                    MixedCharacterStatComposition.SameFloatBits(left.z, right.z);
            }

            private bool TrySerializeCanonicalCheckpointCharacterBody(
                ulong checkpointSteamId,
                Func<bool> canSerialize,
                out byte[] profileBody,
                out CampaignCharacterRecordFailure failure)
            {
                profileBody = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (checkpointSteamId == 0UL ||
                    !HasCompleteCheckpointCharacterState() ||
                    !CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = checkpointSteamId == 0UL
                        ? CampaignCharacterRecordFailure.InvalidOwner
                        : CampaignCharacterRecordFailure.IncompleteProfile;
                    return false;
                }
                byte[] appearanceBytes;
                try { appearanceBytes = cosmeticsState.ToBytes(); }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (appearanceBytes == null ||
                    !CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = appearanceBytes == null
                        ? CampaignCharacterRecordFailure.InvalidProfileBody
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                try
                {
                    using (var bodyStream = new MemoryStream())
                    using (var bounded = new BoundedProfileWriteStream(bodyStream,
                               CampaignCharacterRecordCodec.MaximumProfileBodyBytes))
                    using (var writer = new BinaryWriter(bounded,
                               new UTF8Encoding(false, true), true))
                    {
                        WriteProfileRecord(writer,
                            ProfileWriteProjection.CheckpointCharacter,
                            checkpointSteamId, appearanceBytes);
                        writer.Flush();
                        if (!CheckpointAuthorityCurrent(canSerialize))
                        {
                            failure = CampaignCharacterRecordFailure.Superseded;
                            return false;
                        }
                        if (bodyStream.Length <= 0 ||
                            bodyStream.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                        {
                            failure = CampaignCharacterRecordFailure.InvalidLength;
                            return false;
                        }
                        profileBody = bodyStream.ToArray();
                    }
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        profileBody = null;
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (!TryValidateCanonicalCheckpointProfileBody(profileBody,
                            checkpointSteamId, canSerialize, out failure,
                            nativeFreshSourceEvidence == null
                                ? null : canSerialize))
                    {
                        profileBody = null;
                        return false;
                    }
                    return true;
                }
                catch (Exception)
                {
                    profileBody = null;
                    failure = CheckpointAuthorityCurrent(canSerialize)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            /// <summary>
            /// Frames an already frozen canonical body with passive v2 sections.
            /// The same body bytes are encoded after external ledger inspection;
            /// this method never reserializes the mutable profile. A typed
            /// current-ledger adapter must still validate section meaning.
            /// </summary>
            public bool TrySerializeCheckpointCharacterV2(
                SteamIdCharacterHandle handle,
                CampaignCharacterProfileBodyCapture bodyCapture,
                Func<bool> canSerialize,
                CampaignCharacterCapsuleGrantReceipts grantReceipts,
                CampaignCharacterArtifactProjectionSection artifactProjections,
                out byte[] capsule,
                out CampaignCharacterRecordFailure failure)
                => TrySerializeCheckpointCharacterCapsule(handle, bodyCapture,
                    canSerialize, grantReceipts, artifactProjections, null,
                    out capsule, out failure);

            /// <summary>
            /// Serializes one already frozen canonical body with the passive
            /// capsule schema selected by its provenance. Ordinary captures pass
            /// no owner history and retain the established v2 bytes; only the
            /// admitted original-load capture supplies v3 history.
            /// </summary>
            internal bool TrySerializeCheckpointCharacterCapsule(
                SteamIdCharacterHandle handle,
                CampaignCharacterProfileBodyCapture bodyCapture,
                Func<bool> canSerialize,
                CampaignCharacterCapsuleGrantReceipts grantReceipts,
                CampaignCharacterArtifactProjectionSection artifactProjections,
                CampaignCharacterOwnerHistory ownerHistory,
                out byte[] capsule,
                out CampaignCharacterRecordFailure failure)
            {
                capsule = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (handle == null || handle.SteamId == 0UL ||
                    characterSteamId != handle.SteamId ||
                    bodyCapture == null || bodyCapture.OwnerSteamId != handle.SteamId ||
                    (ownerHistory != null && ownerHistory.OwnerSteamId != handle.SteamId))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (!IsBoundToCharacter(handle))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (bodyCapture.CharacterRevision == 0UL)
                {
                    failure = CampaignCharacterRecordFailure.InvalidRevision;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(bodyCapture.ProfileFormatVersion) ||
                    bodyCapture.BodyLength <= 0 ||
                    bodyCapture.BodyLength > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (grantReceipts == null || artifactProjections == null)
                {
                    failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                try
                {
                    byte[] exactBody = bodyCapture.GetProfileBody();
                    CampaignCharacterRecordFrame frame;
                    bool encodedFrame = ownerHistory == null
                        ? CampaignCharacterRecordCodec.TryEncodeCapsuleV2(
                            handle.SteamId, bodyCapture.CharacterRevision,
                            bodyCapture.ProfileFormatVersion, exactBody,
                            grantReceipts, artifactProjections,
                            out frame, out failure)
                        : CampaignCharacterRecordCodec.TryEncodeCapsuleV3(
                            handle.SteamId, bodyCapture.CharacterRevision,
                            bodyCapture.ProfileFormatVersion, exactBody,
                            grantReceipts, artifactProjections, ownerHistory,
                            out frame, out failure);
                    if (!encodedFrame)
                        return false;
                    byte[] encoded = frame.GetEncodedBytes();
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (!TryDeserializeCheckpointCharacter(encoded,
                            handle.SteamId, canSerialize, out _, out failure))
                        return false;
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    capsule = encoded;
                    failure = CampaignCharacterRecordFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    capsule = null;
                    failure = CheckpointAuthorityCurrent(canSerialize)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            /// <summary>
            /// Serializes a recaptured owner record while carrying immutable
            /// history, if any, from the exact authenticated parent capsule.
            /// There is no caller-supplied history value, so this path cannot
            /// add or mutate one. A profile already tied to capsule custody must
            /// still name those same exact parent bytes.
            /// </summary>
            internal bool TrySerializeCheckpointCharacterAdvancingExactParent(
                SteamIdCharacterHandle handle,
                CampaignCharacterProfileBodyCapture bodyCapture,
                Func<bool> canSerialize,
                byte[] exactParentCapsule,
                CampaignCharacterCapsuleGrantReceipts grantReceipts,
                CampaignCharacterArtifactProjectionSection artifactProjections,
                out byte[] capsule,
                out CampaignCharacterRecordFailure failure)
            {
                capsule = null;
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (handle == null || handle.SteamId == 0UL ||
                    characterSteamId != handle.SteamId || bodyCapture == null ||
                    bodyCapture.OwnerSteamId != handle.SteamId || !IsBoundToCharacter(handle))
                {
                    failure = CampaignCharacterRecordFailure.InvalidOwner;
                    return false;
                }
                if (sourceCapsuleCustody != null &&
                    (sourceCapsuleCustody.OwnerSteamId != handle.SteamId ||
                     !BytesEqual(sourceCapsuleCustody.GetEncodedBytes(), exactParentCapsule)))
                {
                    failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                    return false;
                }
                if (bodyCapture.CharacterRevision < 2UL ||
                    !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(
                        bodyCapture.ProfileFormatVersion) || bodyCapture.BodyLength <= 0 ||
                    bodyCapture.BodyLength > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (grantReceipts == null || artifactProjections == null || exactParentCapsule == null)
                {
                    failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canSerialize))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                try
                {
                    byte[] exactBody = bodyCapture.GetProfileBody();
                    if (!CampaignCharacterRecordCodec.TryEncodeCapsuleAdvancingExactParent(
                            handle.SteamId, exactParentCapsule, bodyCapture.CharacterRevision,
                            bodyCapture.ProfileFormatVersion, exactBody, grantReceipts,
                            artifactProjections, out CampaignCharacterRecordFrame frame,
                            out failure)) return false;
                    byte[] encoded = frame.GetEncodedBytes();
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    if (!TryDeserializeCheckpointCharacter(encoded, handle.SteamId,
                            canSerialize, out _, out failure)) return false;
                    if (!CheckpointAuthorityCurrent(canSerialize))
                    {
                        failure = CampaignCharacterRecordFailure.Superseded;
                        return false;
                    }
                    capsule = encoded;
                    failure = CampaignCharacterRecordFailure.None;
                    return true;
                }
                catch (Exception)
                {
                    capsule = null;
                    failure = CheckpointAuthorityCurrent(canSerialize)
                        ? CampaignCharacterRecordFailure.SerializationFailed
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
            }

            private static bool TryValidateCanonicalCheckpointProfileBody(
                byte[] body, ulong expectedSteamId, Func<bool> canRead,
                out CampaignCharacterRecordFailure failure,
                Func<bool> validationCurrent = null)
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                if (body == null || body.Length == 0 ||
                    body.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                {
                    failure = CampaignCharacterRecordFailure.InvalidLength;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canRead))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                JoinerProfile candidate;
                using (var bodyStream = new MemoryStream(body, false))
                using (var reader = new BoundedProfileBinaryReader(bodyStream))
                    candidate = TryReadProfile(reader, false, out _,
                        validationCurrent);
                if (candidate == null || !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(candidate.sourceFormatVersion) ||
                    candidate.characterSteamId != expectedSteamId ||
                    candidate.characterLineage != null)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canRead))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] appearanceBytes;
                try { appearanceBytes = candidate.cosmeticsState?.ToBytes(); }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (appearanceBytes == null || !CheckpointAuthorityCurrent(canRead))
                {
                    failure = appearanceBytes == null
                        ? CampaignCharacterRecordFailure.InvalidProfileBody
                        : CampaignCharacterRecordFailure.Superseded;
                    return false;
                }

                byte[] canonical;
                try
                {
                    using (var canonicalStream = new MemoryStream())
                    using (var bounded = new BoundedProfileWriteStream(canonicalStream,
                               CampaignCharacterRecordCodec.MaximumProfileBodyBytes))
                    using (var writer = new BinaryWriter(bounded,
                               new UTF8Encoding(false, true), true))
                    {
                        candidate.WriteProfileRecord(writer,
                            ProfileWriteProjection.CheckpointCharacter,
                            expectedSteamId, appearanceBytes);
                        writer.Flush();
                        canonical = canonicalStream.ToArray();
                    }
                }
                catch (Exception)
                {
                    failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                    return false;
                }
                if (!CheckpointAuthorityCurrent(canRead))
                {
                    failure = CampaignCharacterRecordFailure.Superseded;
                    return false;
                }
                if (!BytesEqual(body, canonical))
                {
                    failure = CampaignCharacterRecordFailure.NonCanonicalProfileBody;
                    return false;
                }
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }

            private bool HasCompleteCheckpointCharacterState()
            {
                return hasMoney && hasHealthState && hasEnergyState &&
                    hasProgressDurabilityState && hasMaximumStats && hasSanityState &&
                    hasTechnologyPointBalances && hasRefugeeGratitude && hasBuffState &&
                    hasPosition && cosmeticsState != null && toolbarState != null;
            }

            private void WriteProfileRecord(BinaryWriter writer,
                ProfileWriteProjection projection, ulong checkpointSteamId,
                byte[] appearanceBytes)
            {
                bool checkpoint = projection == ProfileWriteProjection.CheckpointCharacter;
                // Checkpoint bodies from formats 17, 18 and 19 round-trip at
                // their original version. Other profiles are written as format
                // 20, whose Item documents preserve nested secondary slots.
                int recordVersion = checkpoint &&
                    (sourceFormatVersion == 17 || sourceFormatVersion == 18 ||
                     sourceFormatVersion == 19)
                    ? sourceFormatVersion
                    : FormatVersion;
                writer.Write(recordVersion);
                writer.Write(checkpoint ? 0L : DateTime.UtcNow.Ticks);
                writer.Write(gameVersion ?? string.Empty);
                writer.Write(checkpoint ? string.Empty : boundSaveHash ?? string.Empty);
                writer.Write(checkpoint ? string.Empty : parentSaveHash ?? string.Empty);
                writer.Write(checkpoint ? (byte)0 : revisionKind);
                writer.Write(inventorySize);
                writer.Write(money);
                writer.Write(overheadItemJson ?? string.Empty);
                writer.Write(energy);
                writer.Write(tiredness);
                writer.Write(tired);
                writer.Write(buffsCapturedAtGameTime);
                WriteStrings(writer, buffJsons);
                writer.Write(health);
                writer.Write(redTechnologyPoints);
                writer.Write(greenTechnologyPoints);
                writer.Write(blueTechnologyPoints);
                writer.Write(violetTechnologyPoints);
                writer.Write(refugeeGratitudePoints);
                writer.Write(progress);
                writer.Write(durability);
                writer.Write(maximumHealth);
                writer.Write(maximumEnergy);
                writer.Write(maximumSanity);
                writer.Write(sanity);
                WriteCharacterParameters(writer, characterParameters);
                writer.Write(positionX);
                writer.Write(positionY);
                writer.Write(positionZ);
                WriteStrings(writer, personalGrantReceipts);
                WriteStrings(writer, inventoryItems);
                WriteStrings(writer, toolbeltItems);
                toolbarState.WriteTo(writer);
                writer.Write(appearanceBytes);
                CharacterIdentificationColor.WriteProfileTail(writer, identificationColor);
                WriteCampaignHeadTail(writer,
                    checkpoint ? null : characterLineage);
                WriteCharacterIdentityTail(writer,
                    checkpoint ? checkpointSteamId : characterSteamId);
                if (recordVersion >= 18)
                {
                    if (mixedStatResiduals == null)
                        throw new InvalidDataException(
                            "format-18 mixed-stat residual record is unavailable");
                    mixedStatResiduals.WriteTo(writer);
                }
                if (recordVersion >= 19) PayerCreditMarker.WriteTo(writer, payerCreditMarker);
            }

            private static bool BytesEqual(byte[] left, byte[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                for (int i = 0; i < left.Length; i++)
                    if (left[i] != right[i]) return false;
                return true;
            }
            public bool ApplyToSavePlayer(Item data, GameSave save,
                CharacterProfileInstallContext context)
            {
                return ApplyToSavePlayer(data, save, context, null);
            }

            /// <summary>
            /// Installs this owner's profile against a prepared exact campaign
            /// mixed-stat projection. The component is data/provenance only;
            /// CharacterProfileInstallContext remains the mutation authority.
            /// </summary>
            public bool ApplyToSavePlayer(Item data, GameSave save,
                CharacterProfileInstallContext context,
                CampaignMixedStatValues campaignMixedStats)
            {
                return ApplyToSavePlayerCore(data, save, context,
                    campaignMixedStats, null, null, null);
            }

            internal bool ApplyToSavePlayer(Item data, GameSave save,
                CharacterProfileInstallContext context,
                CampaignMixedStatValues campaignMixedStats,
                PreparedNativeMixedStatsCapture nativeImportCapture,
                CampaignBodyCapacitySource nativeImportSource)
            {
                if (nativeImportCapture == null || nativeImportSource == null ||
                    !PreparedNativeMixedStatsApplyGate.IsExactCurrentForApply(
                        nativeImportCapture, save, data, nativeImportSource,
                        null, null))
                    return false;
                return ApplyToSavePlayerCore(data, save, context,
                    campaignMixedStats, nativeImportCapture, null, null);
            }

            // Every install route (plain, typed, native import) reaches this core. The live payer marker
            // is bound to the local Steam ID only when the whole install succeeds (WP-6 payer binding,
            // decision G). A refused install clears it, so a previous marker never answers for this character.
            private bool ApplyToSavePlayerCore(Item data, GameSave save,
                CharacterProfileInstallContext context,
                CampaignMixedStatValues campaignMixedStats,
                PreparedNativeMixedStatsCapture nativeImportCapture,
                TypedCheckpointCustody typedCheckpoint,
                object activeWorldCustody)
            {
                bool installed = ApplyToSavePlayerBody(data, save, context,
                    campaignMixedStats, nativeImportCapture, typedCheckpoint,
                    activeWorldCustody);
                ulong installSteamId = context?.Handle?.SteamId ?? 0UL;
                if (installed && installSteamId != 0UL && installSteamId == characterSteamId)
                    LocalPayerCreditMarkerStore.Local.TryLoad(installSteamId, PayerCreditMarkerForInstall);
                else
                    LocalPayerCreditMarkerStore.Local.Clear();
                return installed;
            }

            private bool ApplyToSavePlayerBody(Item data, GameSave save,
                CharacterProfileInstallContext context,
                CampaignMixedStatValues campaignMixedStats,
                PreparedNativeMixedStatsCapture nativeImportCapture,
                TypedCheckpointCustody typedCheckpoint,
                object activeWorldCustody)
            {
                // The mutation adapter owns this check, not only its caller.
                // A durable account identity is insufficient after admission,
                // load-attempt or native target replacement.
                if (context == null || !IsBoundToCharacter(context.Handle) ||
                    !context.TryEnterPreparedParameterMutation(
                        data, save, out IDisposable scope, out _))
                    return false;
                using (scope)
                {
                    if (!ApplyPreparedStateToSavePlayer(data, save,
                            () => context.CanMutate(data, save), campaignMixedStats,
                            nativeImportCapture, typedCheckpoint,
                            activeWorldCustody))
                        return false;

                    // Preserve the exact profile residual and the admitted
                    // campaign component across the native pre-spawn/live actor
                    // boundary. The custody is staged only after the complete
                    // profile and buff publication has passed readback.
                    if (campaignMixedStats != null && mixedStatResiduals != null)
                    {
                        // The staging is bound to the accepted session, the live
                        // head when an enrollment is already bound to it, the
                        // exact character and its prepared target. A typed
                        // session that cannot authenticate refuses before the
                        // custody is published; an untyped one keeps this route.
                        if (MixedStatOperationBindings.TryCapture(
                                MixedStatOperationKind.OwnerResidualCapture, 0UL,
                                context.Handle.SteamId, context.Parameters,
                                () => context.IsStillCurrentPassive, 0UL, null,
                                null, out MixedStatOperationBinding stagingBinding,
                                out string stagingBindingError, duringInstall: true) ==
                            MixedStatBindingStatus.Refused)
                        {
                            CoopMod.Logger.LogWarning(
                                "[JoinerProfile] Refused prepared mixed-stat " +
                                "staging: " + stagingBindingError);
                            return false;
                        }
                        if (!MixedCharacterLiveCustody.TryStagePreparedProfileInstall(
                                context, campaignMixedStats, mixedStatResiduals,
                                stagingBinding, out _, out string stagingError))
                        {
                            if (!string.IsNullOrEmpty(stagingError))
                                CoopMod.Logger.LogWarning(
                                    "[JoinerProfile] Refused prepared mixed-stat " +
                                    "staging: " + stagingError);
                            return false;
                        }
                    }
                    return true;
                }
            }

            // Native mutation core. The caller supplies the continuing authority
            // check because preparation/native callbacks can replace the load.
            private bool ApplyPreparedStateToSavePlayer(Item data, GameSave save,
                Func<bool> canMutate,
                CampaignMixedStatValues campaignMixedStats,
                PreparedNativeMixedStatsCapture nativeImportCapture,
                TypedCheckpointCustody typedCheckpoint,
                object activeWorldCustody)
            {
                if (canMutate == null || !canMutate())
                    return false;
                if (!EnsureRecordManifestCoverage())
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused character profile install: the " +
                        "record or GameRes field manifest does not cover every field");
                    return false;
                }

                if (!ValidateSemanticState(out string validationError))
                {
                    CoopMod.Logger.LogError(
                        $"[JoinerProfile] Refused invalid character profile " +
                        $"before apply: {validationError}");
                    return false;
                }

                if (data == null || save == null)
                    return false;

                if (!PreparedMixedStatApplyPreflight.TryPrepare(
                        hasBuffState, sourceFormatVersion, FormatVersion,
                        mixedStatResiduals, campaignMixedStats,
                        nativeImportCapture, save, data, typedCheckpoint,
                        activeWorldCustody,
                        out PersonalMixedStatResiduals installResiduals))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused profile with stale mixed-stat " +
                        "capture, unsupported legacy source, or missing residuals");
                    return false;
                }

                if (!EnsurePlayerRootManifestCoverage(data, save))
                    return false;

                if (!hasPreparedItemCandidates ||
                    preparedInventoryItems == null ||
                    preparedToolbeltItems == null ||
                    preparedOverheadItem == null)
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused character profile without " +
                        "prevalidated item candidates");
                    return false;
                }

                // The buff boundary is preflighted before any other profile state
                // changes. A corrupt host or character effect set therefore cannot
                // leave a partially restored character behind.
                if (!canMutate() || (hasBuffState && !ApplyPersonalBuffs(
                        data, save, canMutate, campaignMixedStats, installResiduals,
                        nativeImportCapture)))
                    return false;

                if (!canMutate())
                    return false;

                // Replace only classified personal ownership state. Do not overwrite
                // the Item root wholesale: its GameRes also contains shared campaign
                // parameters that must continue to come from the host save.
                data.inventory = preparedInventoryItems;
                data.secondary_inventory = preparedToolbeltItems;
                if (hasMoney)
                    data.money = money;
                save.equipped_items = toolbarState.ToArray();
                data.SetInventorySize(
                    Math.Max(inventorySize, data.inventory.Count));

                if (!canMutate())
                    return false;

                if (hasMaximumStats)
                {
                    // Maximum stats belong to this Steam-ID-owned character. Apply
                    // them before current HP/energy so any game-side clamping uses
                    // the joiner's limits rather than the downloaded host's limits.
                    save.max_hp = maximumHealth;
                    save.max_energy = maximumEnergy;
                    save.max_sanity = maximumSanity;
                }
                if (!hasBuffState &&
                    !PersonalCharacterParameters.Replace(
                        data.GetParams(),
                        characterParameters,
                        QuestSideEffectSync.IsPersonalGrantReceipt,
                        out string parameterInstallError,
                        canMutate))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused character parameter install: " +
                        parameterInstallError);
                    return false;
                }

                // Apply only to the verified pre-spawn Item, never an ambient player.
                if (!canMutate())
                    return false;
                if (!QuestSideEffectSync.ClearPersonalGrantReceipts(data, canMutate)) return false;
                if (!canMutate())
                    return false;
                if (!QuestSideEffectSync.ApplyPersonalGrantReceipts(data, personalGrantReceipts, canMutate)) return false;
                if (!canMutate())
                    return false;
                QuestSideEffectSync.AdoptLegacyStoryGrantReceipts(save, data, canMutate);
                if (!canMutate())
                    return false;
                if (hasProgressDurabilityState)
                {
                    // These are captured final character values. Restore them
                    // after replacing buff contributions so effects cannot be
                    // counted twice.
                    data.progress = progress;
                    data.durability = durability;
                }
                if (hasEnergyState)
                {
                    // Apply after swapping buff contributions. Energy-affecting
                    // effects are already reflected in the captured final value.
                    data.SetParam("energy", energy);
                    if (!canMutate()) return false;
                    data.SetParam("tiredness", tiredness);
                    if (!canMutate()) return false;
                    data.SetParam("tired", tired);
                    if (!canMutate()) return false;
                }
                if (hasHealthState)
                {
                    // Apply after swapping effects so an HP-affecting buff is not
                    // added twice to the captured final health value.
                    data.hp = health;
                }
                if (hasSanityState)
                {
                    // Current sanity is character-owned and captured after all
                    // personal effects. Restore it after swapping those effects,
                    // clamped to the restored character maximum.
                    data.SetParam(
                        "sanity",
                        Math.Min(sanity, save.max_sanity));
                    if (!canMutate()) return false;
                }
                if (hasTechnologyPointBalances)
                {
                    // Red, green, blue, and violet points are personal XP and
                    // technology-currency balances. Shared technology unlocks
                    // live in GameSave, but downloading the host save must not
                    // replace the joiner's unspent points.
                    data.SetParam(
                        RedTechnologyPointsParam,
                        redTechnologyPoints);
                    if (!canMutate()) return false;
                    data.SetParam(
                        GreenTechnologyPointsParam,
                        greenTechnologyPoints);
                    if (!canMutate()) return false;
                    data.SetParam(
                        BlueTechnologyPointsParam,
                        blueTechnologyPoints);
                    if (!canMutate()) return false;
                    data.SetParam(
                        VioletTechnologyPointsParam,
                        violetTechnologyPoints);
                    if (!canMutate()) return false;
                }
                if (hasRefugeeGratitude)
                {
                    // Refugee gratitude pays for work queued by this character.
                    // It must follow the player rather than the downloaded host
                    // save's local-player balance.
                    data.SetParam(
                        RefugeeGratitudeParam,
                        refugeeGratitudePoints);
                    if (!canMutate()) return false;
                }
                // The native fallback getter logs when its default is not ready;
                // a log callback can replace the admitted load before assignment.
                Vector3 restoredPosition = hasPosition
                    ? new Vector3(positionX, positionY, positionZ)
                    : World.player_default_pos;
                if (!canMutate()) return false;
                save.player_position = restoredPosition;
                if (!canMutate()) return false;
                if (sourceFormatVersion !=
                        CampaignCharacterRecordCodec.RetainedPreviousProfileFormatVersion &&
                    sourceFormatVersion != CampaignCharacterRecordCodec.PreviousProfileFormatVersion &&
                    sourceFormatVersion != FormatVersion)
                {
                    mixedStatResiduals = installResiduals ??
                        PersonalMixedStatResiduals.CreateZero();
                }
                if (sourceFormatVersion != FormatVersion) sourceFormatVersion = FormatVersion;
                return true;
            }

            public bool TryInstallCosmetics(
                SteamIdCharacterHandle characterHandle,
                out string error)
            {
                return TryInstallCosmetics(characterHandle, null, out error);
            }

            internal bool TryInstallCosmetics(
                SteamIdCharacterHandle characterHandle,
                Func<bool> isCurrent,
                out string error)
            {
                CosmeticsSync cosmetics = CosmeticsSync.Instance;
                if (cosmetics == null)
                {
                    error = "The local appearance manager is unavailable.";
                    return false;
                }
                bool Current() => isCurrent == null || isCurrent();
                if (!Current())
                {
                    error = "The prepared character changed before appearance restoration.";
                    return false;
                }
                CharacterCosmeticsState appearance = cosmeticsState;
                // Formats 2-13 never owned an appearance. Adopt only the current
                // admitted local player's machine default at installation;
                // never read a host appearance or guess one during file parsing.
                if (appearance == null &&
                    !cosmetics.TryCaptureLocalDefaultCosmetics(
                        characterHandle, Current, out appearance, out error))
                    return false;
                if (!Current())
                {
                    error = "The prepared character changed during appearance restoration.";
                    return false;
                }
                if (!cosmetics.TryInstallCharacterCosmetics(
                        characterHandle, appearance, Current, out error) || !Current())
                {
                    if (string.IsNullOrEmpty(error))
                        error = "The prepared character changed during appearance restoration.";
                    return false;
                }
                cosmeticsState = appearance;
                return Current();
            }

            public bool TryApplyOverheadItemToLivePlayer(
                WorldGameObject player,
                Func<bool> canMutate,
                out string error)
            {
                return TryApplyOverheadItem(player, canMutate, out error);
            }

            private bool ApplyPersonalBuffs(Item data, GameSave save,
                Func<bool> canMutate,
                CampaignMixedStatValues campaignMixedStats,
                PersonalMixedStatResiduals installResiduals,
                PreparedNativeMixedStatsCapture nativeImportCapture)
            {
                if (canMutate == null || !canMutate()) return false;
                List<PlayerBuff> loadedHostBuffs = save.buffs;
                if (loadedHostBuffs == null) return false;
                float applyGameTime = MainGame.game_time;
                if (!PersonalBuffState.IsValidBuffTimestamp(
                        buffsCapturedAtGameTime) ||
                    !PersonalBuffState.IsValidBuffTimestamp(applyGameTime))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused invalid personal effect timing state");
                    return false;
                }

                var rebasedProfileBuffs =
                    new List<PlayerBuff>(buffJsons.Count);
                for (int i = 0; i < buffJsons.Count; i++)
                {
                    string json = buffJsons[i];
                    if (string.IsNullOrEmpty(json))
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused an empty personal effect record");
                        return false;
                    }

                    try
                    {
                        if (!PersonalBuffRecordBoundary.TryDeserialize(json,
                                out PlayerBuff buff, out _) || string.IsNullOrEmpty(buff.buff_id) ||
                            !PersonalBuffState.IsValidBuffTimestamp(
                                buff.end_time))
                        {
                            CoopMod.Logger.LogError(
                                "[JoinerProfile] Refused an invalid personal effect record");
                            return false;
                        }

                        double remaining =
                            (double)buff.end_time - buffsCapturedAtGameTime;
                        if (double.IsNaN(remaining) ||
                            double.IsInfinity(remaining) || remaining <= 0d ||
                            remaining > PersonalBuffState.MaxBuffTimeMagnitude)
                        {
                            CoopMod.Logger.LogError(
                                "[JoinerProfile] Refused an expired or invalid " +
                                "personal effect record");
                            return false;
                        }

                        double rebasedEnd = applyGameTime + remaining;
                        if (double.IsNaN(rebasedEnd) ||
                            double.IsInfinity(rebasedEnd) ||
                            Math.Abs(rebasedEnd) >
                                PersonalBuffState.MaxBuffTimeMagnitude)
                        {
                            CoopMod.Logger.LogError(
                                "[JoinerProfile] Refused a personal effect with " +
                                "an invalid rebased expiry");
                            return false;
                        }
                        buff.end_time = (float)rebasedEnd;
                        rebasedProfileBuffs.Add(buff);
                    }
                    catch (Exception)
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused an undecodable personal effect record");
                        return false;
                    }
                }

                // Validate every serialized record, including legacy copies of
                // condition-derived effects, before filtering or changing live
                // player state. This also validates the private serialized tick
                // phase and the exact audited definition scripts.
                if (!PersonalBuffState.TryValidateBuffSet(
                        rebasedProfileBuffs,
                        out string profileBuffError))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused personal effect records: " +
                        profileBuffError);
                    return false;
                }

                var personalBuffs =
                    new List<PlayerBuff>(rebasedProfileBuffs.Count);
                for (int i = 0; i < rebasedProfileBuffs.Count; i++)
                {
                    PlayerBuff buff = rebasedProfileBuffs[i];
                    if (PersonalBuffState.IsConditionDerivedRuntimeBuff(
                            buff.buff_id))
                    {
                        continue;
                    }

                    // Persisted phase is session-derived. Resetting it prevents
                    // a saved backlog from producing one tick per rendered frame.
                    if (!PersonalBuffState.TryResetTickTime(buff))
                    {
                        CoopMod.Logger.LogError(
                            "[JoinerProfile] Refused a personal effect whose " +
                            "tick phase could not be reset");
                        return false;
                    }
                    personalBuffs.Add(buff);
                }

                if (!PersonalBuffState.TryReplaceMixedContributions(
                        data, save, data.GetParams(), campaignMixedStats,
                        installResiduals, loadedHostBuffs, personalBuffs,
                        canMutate,
                        nativeImportCapture == null
                            ? (Func<bool>)null
                            : () => nativeImportCapture.IsStillCurrent(false),
                        out string replacementError))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused personal effect replacement: " +
                        replacementError);
                    return false;
                }

                // The eight mixed atoms were rebuilt from campaign, this
                // character's residual and its own frozen buff set in one
                // callback-free publication. The complete personal parameter
                // lane is validated before it is cleared.
                if (!PersonalCharacterParameters.Validate(
                        characterParameters,
                        QuestSideEffectSync.IsPersonalGrantReceipt,
                        out string parameterError))
                {
                    CoopMod.Logger.LogError(
                        "[JoinerProfile] Refused personal effect replacement: " +
                        parameterError);
                    return false;
                }
                if (!canMutate()) return false;
                if (!PersonalCharacterParameters.TryClear(
                    data.GetParams(),
                    QuestSideEffectSync.IsPersonalGrantReceipt,
                    canMutate)) return false;
                if (!canMutate()) return false;
                return PersonalCharacterParameters.TryWrite(
                    data.GetParams(),
                    characterParameters, canMutate);
            }

            private bool TryApplyOverheadItem(
                WorldGameObject player,
                Func<bool> canMutate,
                out string error)
            {
                error = string.Empty;
                BaseCharacterComponent character =
                    player?.components?.character;
                if (character == null)
                {
                    error = "the live character component is unavailable";
                    return false;
                }

                if (!hasPreparedItemCandidates || preparedOverheadItem == null)
                {
                    error = "the carried item was not prevalidated";
                    return false;
                }

                Item overhead = preparedOverheadItem;
                if (!CharacterOverheadInstallBoundary.TryApply(
                        character, overhead, canMutate, out error))
                    return false;
                // Clearing the host clone can invoke native quest callbacks.
                // Consume the candidate only after both setters and their
                // continuing-authority checks complete successfully.
                preparedOverheadItem = null;
                overheadItemId = overhead.IsEmpty() ? "none" : overhead.id ?? "unknown";
                return true;
            }
            private static JoinerProfile TryReadProfile(
                BinaryReader reader,
                bool legacyReceiptLayout,
                out string error,
                Func<bool> isCurrent = null)
            {
                error = string.Empty;
                if (!EnsureRecordManifestCoverage())
                {
                    error = "character profile fields are not covered by the manifest";
                    return null;
                }

                try
                {
                    int version = reader.ReadInt32();
                    if (version != 2 && version != 3 &&
                        version != 4 && version != 5 && version != 6 &&
                        version != 7 && version != 8 &&
                        version != 9 && version != 10 &&
                        version != 11 &&
                        version != 12 &&
                        version != 13 &&
                        version != 14 &&
                        version != 15 &&
                        version != 16 &&
                        version != 17 &&
                        version != 18 &&
                        version != 19 &&
                        version != FormatVersion)
                    {
                        CoopMod.Logger.LogWarning(
                            $"[JoinerProfile] Version mismatch file={version} " +
                            $"expected={FormatVersion}; ignoring profile");
                        return null;
                    }

                    reader.ReadInt64();
                    var profile = new JoinerProfile
                    {
                        sourceFormatVersion = version,
                        gameVersion = reader.ReadString()
                    };
                    if (version >= 5)
                    {
                        profile.boundSaveHash = reader.ReadString();
                        profile.parentSaveHash = reader.ReadString();
                        profile.revisionKind = reader.ReadByte();
                    }
                    profile.inventorySize = reader.ReadInt32();
                    if (version >= 3)
                    {
                        profile.money = reader.ReadSingle();
                        profile.hasMoney = true;
                    }
                    if (version >= 4)
                    {
                        profile.overheadItemJson = reader.ReadString();
                    }
                    if (version >= 6)
                    {
                        profile.energy = reader.ReadSingle();
                        profile.tiredness = reader.ReadSingle();
                        profile.tired = reader.ReadSingle();
                        profile.hasEnergyState = true;
                        profile.buffsCapturedAtGameTime =
                            reader.ReadSingle();
                        profile.buffJsons.AddRange(
                            ReadStrings(reader, MaxProfileBuffs));
                        profile.hasBuffState = true;
                    }
                    if (version >= 7)
                    {
                        profile.health = reader.ReadSingle();
                        profile.hasHealthState = true;
                    }
                    if (version >= 8)
                    {
                        profile.redTechnologyPoints = reader.ReadSingle();
                        profile.greenTechnologyPoints = reader.ReadSingle();
                        profile.blueTechnologyPoints = reader.ReadSingle();
                        profile.violetTechnologyPoints = reader.ReadSingle();
                        profile.hasTechnologyPointBalances = true;
                    }
                    if (version >= 9)
                    {
                        profile.refugeeGratitudePoints = reader.ReadSingle();
                        profile.hasRefugeeGratitude = true;
                    }
                    if (version >= 10 && !legacyReceiptLayout)
                    {
                        profile.progress = reader.ReadSingle();
                        profile.durability = reader.ReadSingle();
                        profile.hasProgressDurabilityState = true;
                        profile.maximumHealth = reader.ReadInt32();
                        profile.maximumEnergy = reader.ReadInt32();
                        profile.maximumSanity = reader.ReadInt32();
                        profile.hasMaximumStats = true;
                        profile.sanity = reader.ReadSingle();
                        profile.hasSanityState = true;
                    }
                    if (version >= 11 && !legacyReceiptLayout)
                    {
                        profile.characterParameters.AddRange(
                            ReadCharacterParameters(reader));
                    }
                    if (version >= 12 && !legacyReceiptLayout)
                    {
                        profile.positionX = reader.ReadSingle();
                        profile.positionY = reader.ReadSingle();
                        profile.positionZ = reader.ReadSingle();
                        profile.hasPosition = true;
                    }
                    if (legacyReceiptLayout || version >= 13)
                    {
                        profile.personalGrantReceipts.AddRange(
                            ReadStrings(reader, MaxProfileStoryReceipts));
                    }
                    profile.inventoryItems.AddRange(
                        ReadStrings(reader, MaxProfileItems));
                    profile.toolbeltItems.AddRange(
                        ReadStrings(reader, MaxProfileItems));
                    profile.toolbarState = CharacterToolbarState.ReadFrom(reader);
                    if (version >= 14 &&
                        !CharacterCosmeticsState.TryDecode(
                            reader.ReadBytes(CharacterCosmeticsState.EncodedSize),
                            out profile.cosmeticsState))
                        throw new InvalidDataException("character appearance is invalid or truncated");
                    if (version >= 15)
                    {
                        profile.identificationColor =
                            CharacterIdentificationColor.ReadProfileTail(reader);
                    }
                    if (version >= 16)
                    {
                        profile.characterLineage =
                            ReadCampaignHeadTail(reader);
                    }
                    if (version >= 17)
                    {
                        profile.characterSteamId =
                            ReadCharacterIdentityTail(reader);
                    }
                    if (version >= 18)
                    {
                        profile.mixedStatResiduals =
                            PersonalMixedStatResiduals.ReadFrom(reader);
                    }
                    if (version >= 19)
                        profile.payerCreditMarker = PayerCreditMarker.ReadFrom(reader);
                    ApplyLegacyDefaults(profile, legacyReceiptLayout ? 9 : version);
                    if (reader.BaseStream.Position != reader.BaseStream.Length)
                        throw new InvalidDataException(
                            "profile contains trailing data");
                    if (!profile.ValidateSemanticState(
                            out string validationError, isCurrent))
                    {
                        throw new InvalidDataException(validationError);
                    }
                    return profile;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return null;
                }
            }

            private bool ValidateSemanticState(out string error,
                Func<bool> isCurrent = null) =>
                ValidateSemanticState(sourceFormatVersion, out error, isCurrent);

            private bool ValidateSemanticState(int itemDocumentFormatVersion,
                out string error, Func<bool> isCurrent = null)
            {
                bool Current() => isCurrent == null || isCurrent();
                if (!Current())
                {
                    error = "character profile validation owner changed";
                    return false;
                }
                if (toolbarState == null)
                {
                    error = "character toolbar is missing";
                    return false;
                }
                if (sourceFormatVersion >= 14 && cosmeticsState == null)
                {
                    error = "character appearance is missing";
                    return false;
                }
                if (sourceFormatVersion >= 17 && characterSteamId == 0UL)
                {
                    // Formats 17 through 20 always write the identity tail and the reader
                    // refuses a malformed one, so this can only fire for a record
                    // that was constructed rather than decoded. Refuse it instead
                    // of letting it pass as "legacy" and be installed anywhere.
                    error = "character identity claim is missing";
                    return false;
                }
                if (sourceFormatVersion >= 19 && payerCreditMarker == null)
                {
                    error = "format-19-or-newer payer-credit marker is missing";
                    return false;
                }
                if (sourceFormatVersion >= 18 && mixedStatResiduals == null)
                {
                    error = "format-18 mixed-stat residual record is missing";
                    return false;
                }
                if (characterLineage != null && characterSteamId != 0UL &&
                    characterLineage.SteamId != characterSteamId)
                {
                    error = "character identity and lineage claims disagree";
                    return false;
                }
                if (identificationColor != null &&
                    !PlayerIdentificationPalette.IsValidIndex(
                        identificationColor.Index))
                {
                    error = "character identification colour is invalid";
                    return false;
                }
                if (personalGrantReceipts.Count > MaxProfileStoryReceipts)
                {
                    error = "personal story receipt count exceeds its bound";
                    return false;
                }
                var receiptKeys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < personalGrantReceipts.Count; i++)
                {
                    string receipt = personalGrantReceipts[i];
                    if (string.IsNullOrEmpty(receipt) ||
                        receipt.Length > StateOwnershipPolicy.MaxReplicatedKeyLength)
                    {
                        error = "personal story receipt is invalid or duplicated";
                        return false;
                    }
                    bool knownReceipt = QuestSideEffectSync
                        .IsPersonalGrantReceipt(receipt);
                    if (!Current())
                    {
                        error = "character profile validation owner changed";
                        return false;
                    }
                    if (!knownReceipt || !receiptKeys.Add(receipt))
                    {
                        error = "personal story receipt is invalid or duplicated";
                        return false;
                    }
                }

                if (inventorySize < 0 || inventorySize > MaxProfileItems)
                {
                    error = $"invalid inventory size {inventorySize}";
                    return false;
                }
                if (inventoryItems.Count > inventorySize)
                {
                    error =
                        $"inventory count {inventoryItems.Count} exceeds " +
                        $"declared size {inventorySize}";
                    return false;
                }
                if (toolbeltItems.Count > MaxProfileItems)
                {
                    error = "personal inventory collection exceeds its bound";
                    return false;
                }
                if (hasMoney &&
                    !IsFiniteInRange(
                        money,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude))
                {
                    error = "money is non-finite or outside the supported range";
                    return false;
                }
                if (hasMaximumStats &&
                    (!IsValidMaximumStat(maximumHealth) ||
                     !IsValidMaximumStat(maximumEnergy) ||
                     !IsValidMaximumStat(maximumSanity)))
                {
                    error =
                        $"invalid maximum stats hp={maximumHealth}, " +
                        $"energy={maximumEnergy}, sanity={maximumSanity}";
                    return false;
                }
                if (hasProgressDurabilityState &&
                    (!IsFiniteInRange(progress, 0f, 1f) ||
                     !IsFiniteInRange(durability, 0f, 1f)))
                {
                    error = "progress or durability is outside [0,1]";
                    return false;
                }

                float maximumHealthValue = hasMaximumStats
                    ? maximumHealth
                    : MaxCharacterStat;
                float maximumEnergyValue = hasMaximumStats
                    ? maximumEnergy
                    : MaxCharacterStat;
                float maximumSanityValue = hasMaximumStats
                    ? maximumSanity
                    : MaxCharacterStat;
                if (hasHealthState &&
                    (!IsFiniteInRange(
                         health,
                         -MaxPersonalScalarMagnitude,
                         MaxPersonalScalarMagnitude) ||
                     health > maximumHealthValue))
                {
                    error = "health is non-finite or inconsistent with maximum health";
                    return false;
                }
                if (hasPosition &&
                    (!IsFiniteInRange(
                         positionX,
                         -MaxPositionMagnitude,
                         MaxPositionMagnitude) ||
                     !IsFiniteInRange(
                         positionY,
                         -MaxPositionMagnitude,
                         MaxPositionMagnitude) ||
                     !IsFiniteInRange(
                         positionZ,
                         -MaxPositionMagnitude,
                         MaxPositionMagnitude)))
                {
                    error = "character position is invalid";
                    return false;
                }
                if (hasEnergyState &&
                    (!IsFiniteInRange(
                         energy,
                         -maximumEnergyValue,
                         maximumEnergyValue) ||
                     !IsFiniteInRange(tiredness, 0f, MaxTiredness) ||
                     !IsFiniteInRange(tired, 0f, 1f)))
                {
                    error = "energy or tiredness state is invalid";
                    return false;
                }
                if (hasSanityState &&
                    !IsFiniteInRange(
                        sanity,
                        -maximumSanityValue,
                        maximumSanityValue))
                {
                    error = "sanity is non-finite or inconsistent with maximum sanity";
                    return false;
                }
                if (hasTechnologyPointBalances &&
                    (!IsFiniteInRange(
                         redTechnologyPoints,
                         0f,
                         MaxPersonalScalarMagnitude) ||
                     !IsFiniteInRange(
                         greenTechnologyPoints,
                         0f,
                         MaxPersonalScalarMagnitude) ||
                     !IsFiniteInRange(
                         blueTechnologyPoints,
                         0f,
                         MaxPersonalScalarMagnitude) ||
                     !IsFiniteInRange(
                         violetTechnologyPoints,
                         0f,
                         MaxPersonalScalarMagnitude)))
                {
                    error = "technology-point balance is invalid";
                    return false;
                }
                if (hasRefugeeGratitude &&
                    !IsFiniteInRange(
                        refugeeGratitudePoints,
                        0f,
                        MaxPersonalScalarMagnitude))
                {
                    error = "refugee-gratitude balance is invalid";
                    return false;
                }
                if (hasBuffState &&
                    !IsFiniteInRange(
                        buffsCapturedAtGameTime,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude))
                {
                    error = "buff capture time is invalid";
                    return false;
                }

                if (buffJsons.Count > MaxProfileBuffs || (!hasBuffState && buffJsons.Count != 0))
                {
                    error = "personal effect count or ownership state is invalid";
                    return false;
                }
                for (int i = 0; i < buffJsons.Count; i++)
                {
                    if (!PersonalBuffRecordBoundary.TryValidateJson(buffJsons[i], out error) ||
                        !Current())
                    {
                        if (string.IsNullOrEmpty(error))
                            error = "character profile validation owner changed";
                        return false;
                    }
                }

                if (!PersonalCharacterParameters.Validate(
                        characterParameters,
                        QuestSideEffectSync.IsPersonalGrantReceipt,
                        Current,
                        out error))
                {
                    return false;
                }

                if (!TryPrepareItemCandidates(itemDocumentFormatVersion,
                        Current, out error))
                    return false;

                if (!Current())
                {
                    error = "character profile validation owner changed";
                    return false;
                }

                error = string.Empty;
                return true;
            }

            private static bool TryValidateProfileItemClaims(
                List<ItemProducerClaim?> claims,
                List<Item> items,
                out string error)
            {
                error = string.Empty;
                if (claims == null || items == null || claims.Count != items.Count)
                {
                    error = "profile item claim list does not match its decoded tree";
                    return false;
                }
                for (int i = 0; i < claims.Count; i++)
                {
                    if (claims[i].HasValue &&
                        !ProfileItemClaimPolicy.TryMatch(
                            claims[i].Value, items[i], out error))
                        return false;
                }
                return true;
            }

            private bool TryPrepareItemCandidates(out string error) =>
                TryPrepareItemCandidates(null, out error);

            private bool TryPrepareItemCandidates(Func<bool> isCurrent,
                out string error) =>
                TryPrepareItemCandidates(sourceFormatVersion, isCurrent, out error);

            private bool TryPrepareItemCandidates(int itemDocumentFormatVersion,
                Func<bool> isCurrent, out string error)
            {
                hasPreparedItemCandidates = false;
                preparedInventoryItems = null;
                preparedToolbeltItems = null;
                preparedOverheadItem = null;

                try
                {
                    int itemNodeCount = 0;
                    int encodedItemCount = 0;
                    int jsonTokenCount = 0;
                    int encodedItemByteCount = 0;
                    bool supportsNestedSecondary = itemDocumentFormatVersion ==
                        CampaignCharacterRecordCodec.ProfileFormatVersion;
                    List<Item> inventory = DeserializeItems(
                        inventoryItems,
                        ref itemNodeCount,
                        ref encodedItemCount,
                        ref jsonTokenCount,
                        ref encodedItemByteCount,
                        supportsNestedSecondary,
                        isCurrent,
                        out List<ItemProducerClaim?> inventoryClaims);
                    List<Item> toolbelt = DeserializeItems(
                        toolbeltItems,
                        ref itemNodeCount,
                        ref encodedItemCount,
                        ref jsonTokenCount,
                        ref encodedItemByteCount,
                        supportsNestedSecondary,
                        isCurrent,
                        out List<ItemProducerClaim?> toolbeltClaims);
                    Item overhead = DeserializeItem(
                        overheadItemJson,
                        ref itemNodeCount,
                        ref encodedItemCount,
                        ref jsonTokenCount,
                        ref encodedItemByteCount,
                        supportsNestedSecondary,
                        isCurrent,
                        out ItemProducerClaim overheadClaimValue,
                        out bool overheadHasClaim);
                    ItemProducerClaim? overheadClaim = overheadHasClaim
                        ? overheadClaimValue
                        : (ItemProducerClaim?)null;
                    if (!TryValidatePreparedItemSet(
                            inventory,
                            toolbelt,
                            overhead,
                            supportsNestedSecondary,
                            out string itemValidationError))
                    {
                        throw new InvalidDataException(itemValidationError);
                    }
                    if (!TryValidateProfileItemClaims(
                            inventoryClaims,
                            inventory,
                            out string itemClaimError) ||
                        !TryValidateProfileItemClaims(
                            toolbeltClaims,
                            toolbelt,
                            out itemClaimError) ||
                        (overheadClaim.HasValue &&
                         !ProfileItemClaimPolicy.TryMatch(
                             overheadClaim.Value,
                             overhead,
                             out itemClaimError)))
                    {
                        throw new InvalidDataException(itemClaimError);
                    }

                    // Publish only after the complete detached candidate set passes
                    // one shared-budget semantic walk. A failed root can therefore
                    // never leave a partially prepared cache behind.
                    preparedInventoryItems = inventory;
                    preparedToolbeltItems = toolbelt;
                    preparedOverheadItem = overhead;
                    overheadItemId = string.IsNullOrEmpty(overhead?.id)
                        ? "none"
                        : overhead.id;
                    hasPreparedItemCandidates = true;
                    error = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    error = "personal item tree is invalid: " +
                            StateOwnershipPolicy.BoundDiagnosticKey(ex.Message);
                    return false;
                }
            }

            private static bool TryValidateLosslessItemCapture(
                List<Item> inventory,
                List<Item> toolbelt,
                Item overhead,
                out string error)
            {
                error = string.Empty;
                if (inventory == null || toolbelt == null ||
                    inventory.Count > MaxProfileItems ||
                    toolbelt.Count > MaxProfileItems)
                {
                    error = "live item roots are missing or exceed their bound";
                    return false;
                }

                int nodeCount = 0;
                int tokenCount = 0;
                int byteCount = 0;
                if (!ValidateCaptureRoots(inventory, PreparedItemRoot.Inventory,
                        ref nodeCount, ref tokenCount, ref byteCount, out error) ||
                    !ValidateCaptureRoots(toolbelt, PreparedItemRoot.Toolbelt,
                        ref nodeCount, ref tokenCount, ref byteCount, out error) ||
                    !ValidateCaptureRoot(overhead != null && !overhead.IsEmpty()
                            ? overhead : null,
                        PreparedItemRoot.Overhead, ref nodeCount,
                        ref tokenCount, ref byteCount, out error))
                    return false;
                return true;
            }

            private static bool ValidateCaptureRoots(List<Item> items,
                PreparedItemRoot root, ref int totalNodes,
                ref int totalTokens, ref int totalBytes, out string error)
            {
                error = string.Empty;
                for (int i = 0; i < items.Count; i++)
                {
                    if (!ValidateCaptureRoot(items[i], root,
                            ref totalNodes, ref totalTokens, ref totalBytes,
                            out error))
                        return false;
                }
                return true;
            }

            private static bool ValidateCaptureRoot(Item item,
                PreparedItemRoot root, ref int totalNodes,
                ref int totalTokens, ref int totalBytes, out string error)
            {
                error = string.Empty;
                int previousNodes = totalNodes;
                int previousTokens = totalTokens;
                int previousBytes = totalBytes;
                if (!BoundedNestedSecondaryItemJson.TryPreflightForSerialization(
                        item, ItemOwnershipContext.SteamIdCharacterState,
                        ref totalNodes, ref totalTokens, ref totalBytes,
                        out error))
                {
                    error = root + " item tree is invalid: " + error;
                    return false;
                }
                if (totalNodes > MaxProfileItemTreeNodes)
                {
                    totalNodes = previousNodes;
                    totalTokens = previousTokens;
                    totalBytes = previousBytes;
                    error = "live item tree exceeds its serialization node bound";
                    return false;
                }
                return true;
            }

            private static bool TryValidatePreparedItemSet(
                List<Item> inventory,
                List<Item> toolbelt,
                Item overhead,
                out string error) => TryValidatePreparedItemSet(
                    inventory, toolbelt, overhead, false, out error);

            private static bool TryValidatePreparedItemSet(
                List<Item> inventory,
                List<Item> toolbelt,
                Item overhead,
                bool allowNestedSecondary,
                out string error)
            {
                error = string.Empty;
                if (inventory == null || toolbelt == null || overhead == null ||
                    inventory.Count > MaxProfileItems ||
                    toolbelt.Count > MaxProfileItems)
                {
                    error = "prepared item roots are missing or exceed their bound";
                    return false;
                }

                var pending = new Stack<PreparedItemValidationEntry>(
                    inventory.Count + toolbelt.Count + 1);
                pending.Push(
                    new PreparedItemValidationEntry(
                        overhead,
                        0,
                        PreparedItemRoot.Overhead));
                PushPreparedItemRoots(
                    pending,
                    toolbelt,
                    PreparedItemRoot.Toolbelt);
                PushPreparedItemRoots(
                    pending,
                    inventory,
                    PreparedItemRoot.Inventory);

                int validatedNodeCount = 0;
                while (pending.Count > 0)
                {
                    PreparedItemValidationEntry entry = pending.Pop();
                    if (entry.Item == null ||
                        entry.Depth > MaxSerializedItemDepth)
                    {
                        error =
                            $"{entry.Root} item tree contains a null or over-depth node";
                        return false;
                    }

                    validatedNodeCount++;
                    if (validatedNodeCount > MaxProfileItemTreeNodes)
                    {
                        error = "prepared item node count exceeds its bound";
                        return false;
                    }

                    if (!TryValidatePreparedItem(
                            entry.Item,
                            entry.Root,
                            allowNestedSecondary,
                            out error))
                    {
                        return false;
                    }

                    PushPreparedItemChildren(
                        pending,
                        entry.Item.secondary_inventory,
                        entry.Depth + 1,
                        entry.Root,
                        allowNestedSecondary);
                    PushPreparedItemChildren(
                        pending,
                        entry.Item.inventory,
                        entry.Depth + 1,
                        entry.Root,
                        false);
                }

                return true;
            }

            private static void PushPreparedItemRoots(
                Stack<PreparedItemValidationEntry> pending,
                List<Item> items,
                PreparedItemRoot root)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    pending.Push(
                        new PreparedItemValidationEntry(items[i], 0, root));
                }
            }

            private static void PushPreparedItemChildren(
                Stack<PreparedItemValidationEntry> pending,
                List<Item> items,
                int depth,
                PreparedItemRoot root,
                bool allowNullSlots)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    if (allowNullSlots && items[i] == null) continue;
                    pending.Push(
                        new PreparedItemValidationEntry(items[i], depth, root));
                }
            }

            private static bool TryValidatePreparedItem(
                Item item,
                PreparedItemRoot root,
                bool allowNestedSecondary,
                out string error)
            {
                string itemName = StateOwnershipPolicy.BoundDiagnosticKey(item?.id);
                if (!IsBoundedCanonicalIdentifier(item?.id, true) ||
                    item.value < -1 || item.value > MaxPreparedItemValue ||
                    (string.IsNullOrEmpty(item.id) && item.value > 0) ||
                    ((item.id == "empty" || item.id == "_empty_") &&
                     item.value > 0))
                {
                    error = $"{root} item '{itemName}' has an invalid id or count";
                    return false;
                }

                if (item.inventory == null || item.secondary_inventory == null ||
                    item.inventory.Count > MaxProfileItems ||
                    item.secondary_inventory.Count > MaxProfileItems ||
                    (!allowNestedSecondary && item.secondary_inventory.Count != 0))
                {
                    error =
                        $"{root} item '{itemName}' has an invalid or lossy " +
                        "nested collection";
                    return false;
                }

                if (!IsBoundedCanonicalIdentifier(item.drop_zone_id, true) ||
                    !IsBoundedItemText(item.sub_name))
                {
                    error =
                        $"{root} item '{itemName}' has invalid text metadata";
                    return false;
                }

                if (item.multiquality_items == null ||
                    item.multiquality_items.Count >
                        MaxPreparedItemMultiqualityEntries)
                {
                    error =
                        $"{root} item '{itemName}' has invalid quality variants";
                    return false;
                }

                var qualityIds = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < item.multiquality_items.Count; i++)
                {
                    string qualityId = item.multiquality_items[i];
                    if (!IsBoundedCanonicalIdentifier(qualityId, false) ||
                        !qualityIds.Add(qualityId))
                    {
                        error =
                            $"{root} item '{itemName}' has an invalid quality id";
                        return false;
                    }
                }

                if (!Enum.IsDefined(
                        typeof(ItemDefinition.EquipmentType),
                        item.equipped_as) ||
                    item.worker_unique_id < -1L)
                {
                    error =
                        $"{root} item '{itemName}' has invalid equipment metadata";
                    return false;
                }

                if (!TryValidateSmartExpression(
                        item.min_value,
                        true,
                        out string expressionError) ||
                    !TryValidateSmartExpression(
                        item.max_value,
                        true,
                        out expressionError) ||
                    !TryValidateSmartExpression(
                        item.self_chance,
                        false,
                        out expressionError) ||
                    !TryValidateSmartExpression(
                        item.common_chance,
                        false,
                        out expressionError))
                {
                    error =
                        $"{root} item '{itemName}' has invalid expression state: " +
                        expressionError;
                    return false;
                }

                if (!TryValidateItemGameRes(
                        item.GetParams(),
                        out string gameResError))
                {
                    error =
                        $"{root} item '{itemName}' has invalid parameters: " +
                        gameResError;
                    return false;
                }

                error = string.Empty;
                return true;
            }

            private static bool TryValidateItemGameRes(
                GameRes parameters,
                out string error)
            {
                error = string.Empty;
                if (parameters == null ||
                    !TryReadSerializedField(
                        parameters,
                        GameResTypesField,
                        out List<string> types) ||
                    !TryReadSerializedField(
                        parameters,
                        GameResValuesField,
                        out List<float> values) ||
                    !TryReadSerializedField(
                        parameters,
                        GameResHealthField,
                        out float health) ||
                    !TryReadSerializedField(
                        parameters,
                        GameResProgressField,
                        out float progress) ||
                    !TryReadSerializedField(
                        parameters,
                        GameResMoneyField,
                        out float money) ||
                    !TryReadSerializedField(
                        parameters,
                        GameResDurabilityField,
                        out float durability))
                {
                    error = "serialized GameRes fields are unavailable";
                    return false;
                }

                if (types.Count != values.Count ||
                    types.Count > MaxProfileParameters)
                {
                    error = "GameRes key/value vectors do not have exact parity";
                    return false;
                }

                if (!IsFiniteInRange(
                        health,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude) ||
                    !IsFiniteInRange(
                        progress,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude) ||
                    !IsFiniteInRange(
                        money,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude) ||
                    !IsFiniteInRange(durability, 0f, 1f))
                {
                    error = "GameRes special scalar is non-finite or out of range";
                    return false;
                }

                var keys = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < types.Count; i++)
                {
                    string key = types[i];
                    float value = values[i];
                    if (!IsBoundedCanonicalIdentifier(key, false) ||
                        IsSpecialGameResScalarKey(key) ||
                        !keys.Add(key) ||
                        !IsFiniteInRange(
                            value,
                            -MaxPersonalScalarMagnitude,
                            MaxPersonalScalarMagnitude))
                    {
                        error = "GameRes contains an invalid key/value entry";
                        return false;
                    }

                    if (string.Equals(
                            key,
                            "inventory_size",
                            StringComparison.Ordinal) &&
                        (value < 0f || value > MaxProfileItems ||
                         value != (float)(int)value))
                    {
                        error = "GameRes inventory_size is invalid";
                        return false;
                    }
                }

                return true;
            }

            private static bool TryValidateSmartExpression(
                SmartExpression expression,
                bool allowNull,
                out string error)
            {
                error = string.Empty;
                if (expression == null)
                {
                    if (allowNull)
                        return true;
                    error = "required expression is missing";
                    return false;
                }

                if (!TryReadSerializedField(
                        expression,
                        SmartExpressionTextField,
                        out string expressionText) ||
                    !TryReadSerializedField(
                        expression,
                        SmartExpressionSimplifiedField,
                        out bool simplified) ||
                    !TryReadSerializedField(
                        expression,
                        SmartExpressionFloatField,
                        out float simplifiedValue))
                {
                    error = "serialized expression fields are unavailable";
                    return false;
                }

                if (expressionText.Length > MaxPreparedItemExpressionLength ||
                    HasControlCharacter(expressionText) ||
                    (simplified && string.IsNullOrEmpty(expressionText)) ||
                    !IsFiniteInRange(
                        simplifiedValue,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude) ||
                    !IsFiniteInRange(
                        expression.default_value,
                        -MaxPersonalScalarMagnitude,
                        MaxPersonalScalarMagnitude))
                {
                    error = "expression text or cached scalar is invalid";
                    return false;
                }

                return true;
            }

            private static bool TryReadSerializedField<T>(
                object source,
                FieldInfo field,
                out T value)
            {
                value = default(T);
                if (source == null || field == null)
                    return false;

                try
                {
                    object raw = field.GetValue(source);
                    if (!(raw is T))
                        return false;
                    value = (T)raw;
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            private static bool IsBoundedCanonicalIdentifier(
                string value,
                bool allowEmpty)
            {
                if (value == null || (!allowEmpty && value.Length == 0) ||
                    value.Length > StateOwnershipPolicy.MaxReplicatedKeyLength ||
                    !string.Equals(value, value.Trim(), StringComparison.Ordinal) ||
                    HasControlCharacter(value))
                {
                    return false;
                }

                return true;
            }

            private static bool IsBoundedItemText(string value)
            {
                return value != null &&
                       value.Length <= MaxPreparedItemTextLength &&
                       !HasControlCharacter(value);
            }

            private static bool HasControlCharacter(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return false;

                for (int i = 0; i < value.Length; i++)
                {
                    if (char.IsControl(value[i]))
                        return true;
                }
                return false;
            }

            private static bool IsSpecialGameResScalarKey(string key)
            {
                return string.Equals(key, "hp", StringComparison.Ordinal) ||
                       string.Equals(key, "progress", StringComparison.Ordinal) ||
                       string.Equals(key, "money", StringComparison.Ordinal) ||
                       string.Equals(key, "durability", StringComparison.Ordinal);
            }

            private static void ApplyLegacyDefaults(
                JoinerProfile profile,
                int version)
            {
                if (profile == null ||
                    version == CampaignCharacterRecordCodec.RetainedPreviousProfileFormatVersion ||
                    version == CampaignCharacterRecordCodec.PreviousProfileFormatVersion ||
                    version == FormatVersion)
                    return;

                if (version < 3)
                {
                    profile.money = 0f;
                    profile.hasMoney = true;
                }
                if (version < 4)
                {
                    profile.overheadItemJson = string.Empty;
                    profile.overheadItemId = "none";
                }
                if (version < 6)
                {
                    profile.energy = 100f;
                    profile.tiredness = 0f;
                    profile.tired = 0f;
                    profile.hasEnergyState = true;
                    // These formats contain no buff records. An inert timestamp
                    // avoids reading an old/absent world during menu-time decode.
                    profile.buffsCapturedAtGameTime = 0f;
                    profile.hasBuffState = true;
                }
                if (version < 7)
                {
                    profile.health = 100f;
                    profile.hasHealthState = true;
                }
                if (version < 8)
                {
                    profile.redTechnologyPoints = 0f;
                    profile.greenTechnologyPoints = 0f;
                    profile.blueTechnologyPoints = 0f;
                    profile.violetTechnologyPoints = 0f;
                    profile.hasTechnologyPointBalances = true;
                }
                if (version < 9)
                {
                    profile.refugeeGratitudePoints = 0f;
                    profile.hasRefugeeGratitude = true;
                }
                if (version < 10)
                {
                    profile.progress = 0f;
                    profile.durability = 1f;
                    profile.hasProgressDurabilityState = true;
                    profile.maximumHealth = 100;
                    profile.maximumEnergy = 100;
                    profile.maximumSanity = 100;
                    profile.hasMaximumStats = true;
                    profile.sanity = 100f;
                    profile.hasSanityState = true;
                }
                if (version < 11)
                    PersonalCharacterParameters.PopulateLegacyDefaults(
                        profile.characterParameters,
                        QuestSideEffectSync.IsPersonalGrantReceipt);
                if (version < 12)
                {
                    // The old record did not own a position. Resolve the current
                    // world's default only during the admitted installation.
                    profile.positionX = 0f;
                    profile.positionY = 0f;
                    profile.positionZ = 0f;
                    profile.hasPosition = false;
                }

                CoopMod.Logger.LogWarning(
                    $"[JoinerProfile] Migrated profile format {profile.sourceFormatVersion} to " +
                    $"safe format-{FormatVersion} defaults for fields the old " +
                    "record did not own; downloaded host values were not used. " +
                    "Legacy appearance adoption is deferred until admitted local installation.");
            }

            private static bool IsValidMaximumStat(int value)
            {
                return value > 0 && value <= MaxCharacterStat;
            }

            private static bool IsFiniteInRange(
                float value,
                float minimum,
                float maximum)
            {
                return PersonalCharacterParameters.IsFiniteInRange(
                    value,
                    minimum,
                    maximum);
            }

            private static void SerializeItems(
                List<Item> source,
                List<string> destination, Func<bool> canCapture)
            {
                if (source == null)
                    return;

                for (int i = 0; i < source.Count; i++)
                {
                    if (!canCapture()) throw new InvalidDataException("Character capture retired before item serialization.");
                    destination.Add(source[i] != null
                        ? SerializeCapturedItem(source[i], canCapture)
                        : string.Empty);
                    if (!canCapture()) throw new InvalidDataException("Character capture retired during item serialization.");
                }
            }

            private static string SerializeCapturedItem(Item item,
                Func<bool> canCapture)
            {
                if (!BoundedNestedSecondaryItemJson.TrySerialize(
                        item, ItemOwnershipContext.SteamIdCharacterState,
                        canCapture, out string json, out string error))
                    throw new InvalidDataException(error);
                return json;
            }

            private static List<Item> DeserializeItems(
                List<string> source,
                ref int itemNodeCount,
                ref int encodedItemCount,
                ref int jsonTokenCount,
                ref int encodedItemByteCount,
                bool supportsNestedSecondary,
                Func<bool> isCurrent,
                out List<ItemProducerClaim?> claims)
            {
                var result = new List<Item>(source.Count);
                claims = new List<ItemProducerClaim?>(source.Count);
                for (int i = 0; i < source.Count; i++)
                {
                    Item item = DeserializeItem(
                        source[i],
                        ref itemNodeCount,
                        ref encodedItemCount,
                        ref jsonTokenCount,
                        ref encodedItemByteCount,
                        supportsNestedSecondary,
                        isCurrent,
                        out ItemProducerClaim claim,
                        out bool hasClaim);
                    result.Add(item);
                    claims.Add(hasClaim ? claim : (ItemProducerClaim?)null);
                }
                return result;
            }

            private static Item DeserializeItem(
                string json,
                ref int itemNodeCount,
                ref int encodedItemCount,
                ref int jsonTokenCount)
            {
                int encodedItemByteCount = 0;
                return DeserializeItem(json, ref itemNodeCount,
                    ref encodedItemCount, ref jsonTokenCount,
                    ref encodedItemByteCount, false, null);
            }

            private static Item DeserializeItem(
                string json,
                ref int itemNodeCount,
                ref int encodedItemCount,
                ref int jsonTokenCount,
                ref int encodedItemByteCount,
                bool supportsNestedSecondary,
                Func<bool> isCurrent)
            {
                return DeserializeItem(
                    json,
                    ref itemNodeCount,
                    ref encodedItemCount,
                    ref jsonTokenCount,
                    ref encodedItemByteCount,
                    supportsNestedSecondary,
                    isCurrent,
                    out ItemProducerClaim _,
                    out bool _);
            }

            private static Item DeserializeItem(
                string json,
                ref int itemNodeCount,
                ref int encodedItemCount,
                ref int jsonTokenCount,
                ref int encodedItemByteCount,
                bool supportsNestedSecondary,
                Func<bool> isCurrent,
                out ItemProducerClaim claim,
                out bool hasClaim)
            {
                Item item;
                string error;
                bool decoded;
                if (supportsNestedSecondary)
                {
                    decoded = BoundedNestedSecondaryItemJson.TryDeserializeWithBudget(
                        json, true, ItemOwnershipContext.SteamIdCharacterState,
                        ref encodedItemCount, ref jsonTokenCount,
                        ref encodedItemByteCount, isCurrent,
                        out item, out claim, out error);
                }
                else
                {
                    decoded = BoundedItemJson.TryDeserializeWithBudget(json, true,
                        ItemOwnershipContext.SteamIdCharacterState,
                        ref encodedItemCount, ref jsonTokenCount,
                        out item, out claim, out error);
                }
                if (!decoded)
                    throw new InvalidDataException(error);
                hasClaim = !string.IsNullOrEmpty(json);
                var pending = new Stack<ItemTraversalEntry>();
                pending.Push(new ItemTraversalEntry(item, 0));
                while (pending.Count > 0)
                {
                    ItemTraversalEntry entry = pending.Pop();
                    if (entry.Item == null ||
                        entry.Depth > MaxProfileItemTreeDepth)
                    {
                        throw new InvalidDataException(
                            "item tree depth is invalid");
                    }
                    itemNodeCount++;
                    if (itemNodeCount > MaxProfileItemTreeNodes)
                    {
                        throw new InvalidDataException(
                            "item tree node count exceeds its bound");
                    }

                    if (entry.Item.inventory == null)
                        entry.Item.inventory = new List<Item>();
                    if (entry.Item.secondary_inventory == null)
                        entry.Item.secondary_inventory = new List<Item>();
                    if (entry.Item.inventory.Count > MaxProfileItems ||
                        entry.Item.secondary_inventory.Count > MaxProfileItems)
                    {
                        throw new InvalidDataException(
                            "nested item collection exceeds its bound");
                    }

                    for (int i = entry.Item.inventory.Count - 1; i >= 0; i--)
                    {
                        Item child = entry.Item.inventory[i];
                        if (child == null)
                        {
                            child = CreateNormalizedItemPlaceholder();
                            entry.Item.inventory[i] = child;
                        }
                        pending.Push(new ItemTraversalEntry(child, entry.Depth + 1));
                    }
                    for (int i = entry.Item.secondary_inventory.Count - 1; i >= 0; i--)
                    {
                        Item child = entry.Item.secondary_inventory[i];
                        if (child == null)
                        {
                            if (supportsNestedSecondary) continue;
                            child = CreateNormalizedItemPlaceholder();
                            entry.Item.secondary_inventory[i] = child;
                        }
                        pending.Push(new ItemTraversalEntry(child, entry.Depth + 1));
                    }
                }
                return item;
            }

            private static Item CreateNormalizedItemPlaceholder()
            {
                return new Item();
            }

            private static void WriteStrings(
                BinaryWriter writer,
                IList<string> values)
            {
                int count = values?.Count ?? 0;
                writer.Write(count);
                for (int i = 0; i < count; i++)
                    writer.Write(values[i] ?? string.Empty);
            }

            private static void WriteCharacterParameters(
                BinaryWriter writer,
                IList<PersonalCharacterParameter> values)
            {
                PersonalCharacterParameters.WriteRecord(writer, values);
            }

            /// <summary>
            /// Writes the optional campaign-head binding. A record with no
            /// verified head writes an explicit absence so a reader can never
            /// mistake a legacy record for a lineage claim.
            /// </summary>
            private static void WriteCampaignHeadTail(
                BinaryWriter writer,
                CharacterRecordLineage lineage)
            {
                if (lineage == null)
                {
                    writer.Write((byte)0);
                    return;
                }

                if (!CampaignHeadChainCodec.TryEncodeLineage(lineage, out byte[] bytes,
                        out _))
                {
                    throw new InvalidDataException(
                        "character campaign-head binding is invalid");
                }
                writer.Write((byte)1);
                writer.Write(bytes);
            }

            /// <summary>
            /// Writes the record's own identity claim. A record that names no
            /// character is unrepresentable: the tail is always present in format
            /// 17, and a write without a resolved character fails instead of
            /// producing a record that could later be installed as anyone.
            /// </summary>
            private static void WriteCharacterIdentityTail(
                BinaryWriter writer,
                ulong steamId)
            {
                if (!CharacterRecordIdentity.TryEncode(steamId, out byte[] bytes,
                        out CharacterRecordIdentityFailure failure))
                {
                    throw new InvalidDataException(
                        "character identity claim is invalid: " +
                        CharacterRecordIdentity.Describe(failure));
                }
                writer.Write(bytes);
            }

            private static ulong ReadCharacterIdentityTail(BinaryReader reader)
            {
                var bytes = new byte[CharacterRecordIdentity.EncodedIdentityBytes];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = reader.Read(bytes, read, bytes.Length - read);
                    if (chunk <= 0)
                        throw new InvalidDataException(
                            "character identity claim is truncated");
                    read += chunk;
                }

                if (!CharacterRecordIdentity.TryDecode(bytes, out ulong steamId,
                        out CharacterRecordIdentityFailure failure))
                {
                    throw new InvalidDataException(
                        "character identity claim is invalid: " +
                        CharacterRecordIdentity.Describe(failure));
                }
                return steamId;
            }

            private static CharacterRecordLineage ReadCampaignHeadTail(
                BinaryReader reader)
            {
                byte present = reader.ReadByte();
                if (present == 0) return null;
                if (present != 1)
                    throw new InvalidDataException(
                        "character campaign-head binding is invalid");

                var bytes = new byte[CampaignHeadChainCodec.EncodedLineageBytes];
                int read = 0;
                while (read < bytes.Length)
                {
                    int chunk = reader.Read(bytes, read, bytes.Length - read);
                    if (chunk <= 0)
                        throw new InvalidDataException(
                            "character campaign-head binding is truncated");
                    read += chunk;
                }

                if (!CampaignHeadChainCodec.TryDecodeLineage(bytes,
                        out CharacterRecordLineage lineage, out _))
                {
                    throw new InvalidDataException(
                        "character campaign-head binding is invalid");
                }
                return lineage;
            }

            private static List<PersonalCharacterParameter>
                ReadCharacterParameters(BinaryReader reader)
            {
                return PersonalCharacterParameters.Read(reader);
            }

            private static List<string> ReadStrings(
                BinaryReader reader,
                int maximum)
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > maximum)
                    throw new InvalidDataException($"invalid profile list count {count}");

                var result = new List<string>(count);
                for (int i = 0; i < count; i++)
                    result.Add(reader.ReadString());
                return result;
            }

        }

        /// <summary>
        /// Binds one captured profile record to an exact, independently verified
        /// campaign head. The head must come from a committed reference the
        /// caller already verified; a null head refuses and leaves the record
        /// lineage-free. This never infers a head from a save hash, slot, seed
        /// or a peer's claim.
        /// </summary>
        private static bool TryBindProfileClaim(JoinerProfile profile,
            SteamIdCharacterHandle handle, CampaignHeadReference head,
            ulong characterRevision, byte[] characterDigest, Func<bool> isCurrent)
        {
            if (profile == null || handle == null || head == null ||
                characterRevision == 0UL || characterDigest == null ||
                characterDigest.Length != 32 || isCurrent == null || !isCurrent())
                return false;
            if (handle.SteamId == 0UL || !profile.IsBoundToCharacter(handle))
                return false;
            if (!profile.TryBindToCampaignHead(handle, head, characterRevision,
                    characterDigest))
                return false;
            return isCurrent();
        }

        /// <summary>
        /// Shipped-manager implementation of the commit hook declared in
        /// Restore.cs. With a verified head it binds the record's exact source
        /// revision and digest; with none it does nothing, so ordinary capture
        /// keeps writing a claimless record instead of guessing ancestry.
        /// </summary>
        partial void BindCapturedProfileClaim(JoinerProfile profile,
            SteamIdCharacterHandle handle, Func<bool> isCurrent, ref bool refused)
        {
            if (profile == null || handle == null || isCurrent == null || !isCurrent())
            {
                refused = true;
                return;
            }
            if (!TryGetVerifiedCampaignHead(out CampaignHeadReference head,
                    out ulong characterRevision, out byte[] characterDigest))
                return;

            FrozenCampaignCharacterCapsule source = activeSourceCapsuleCustody;
            if (source == null || source.OwnerSteamId != handle.SteamId ||
                source.CharacterRevision != characterRevision ||
                !TryDescribeVerifiedSource(source, out ulong sourceRevision,
                    out byte[] sourceDigest) || sourceRevision != characterRevision ||
                !SameDigest(characterDigest, sourceDigest))
            {
                refused = true;
                return;
            }
            if (!TryBindProfileClaim(profile, handle, head, characterRevision,
                    characterDigest, isCurrent))
            {
                refused = true;
                return;
            }
            CoopMod.Logger.LogInfo(
                "[JoinerProfile] Bound the captured record to campaign head r" +
                head.Revision + " (character r" + characterRevision + ").");
        }

        private static bool SameDigest(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++)
                difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
