using System;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// An immutable, structurally decoded character capsule. This type proves
    /// framing only: it does not prove that the profile body is a valid or
    /// canonical native character profile. The native-profile adapter must make
    /// that semantic admission before returning an admitted profile.
    /// </summary>
    public sealed class CampaignCharacterRecordFrame
    {
        private readonly byte[] encoded;
        private readonly int bodyOffset;
        private readonly int bodyLength;

        internal CampaignCharacterRecordFrame(byte[] ownedBytes, ulong steamId,
            ulong characterRevision, ushort profileFormatVersion, byte encodingVersion,
            int offset, int length,
            CampaignCharacterCapsuleGrantReceipts grantReceipts = null,
            CampaignCharacterArtifactProjectionSection artifactProjections = null,
            CampaignCharacterOwnerHistory ownerHistory = null)
        {
            encoded = ownedBytes;
            SteamId = steamId;
            CharacterRevision = characterRevision;
            ProfileFormatVersion = profileFormatVersion;
            EncodingVersion = encodingVersion;
            bodyOffset = offset;
            bodyLength = length;
            GrantReceipts = grantReceipts;
            ArtifactProjections = artifactProjections;
            OwnerHistory = ownerHistory;
        }

        public ulong SteamId { get; }
        public ulong CharacterRevision { get; }
        public ushort ProfileFormatVersion { get; }
        /// <summary>The actual capsule frame schema decoded from these retained bytes.</summary>
        public byte EncodingVersion { get; }
        public CampaignCharacterCapsuleGrantReceipts GrantReceipts { get; }
        public CampaignCharacterArtifactProjectionSection ArtifactProjections { get; }
        /// <summary>Optional passive source history, present only in capsule encoding v3.</summary>
        public CampaignCharacterOwnerHistory OwnerHistory { get; }
        public int EncodedLength => encoded.Length;

        public byte[] GetProfileBody()
        {
            var body = new byte[bodyLength];
            Buffer.BlockCopy(encoded, bodyOffset, body, 0, bodyLength);
            return body;
        }

        public byte[] GetEncodedBytes() => (byte[])encoded.Clone();

        internal bool TryGetBlobReference(out CheckpointBlobReference reference,
            out CampaignCharacterRecordFailure failure)
        {
            reference = null;
            try
            {
                byte[] digest;
                using (SHA256 algorithm = SHA256.Create())
                    digest = algorithm.ComputeHash(encoded);
                if (!CheckpointBlobReference.TryCreate(
                        EncodingVersion,
                        (ulong)encoded.Length,
                        digest,
                        out reference,
                        out _))
                {
                    failure = CampaignCharacterRecordFailure.InvalidHash;
                    return false;
                }
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }
            catch (Exception)
            {
                reference = null;
                failure = CampaignCharacterRecordFailure.InvalidHash;
                return false;
            }
        }
    }

    public enum CampaignCharacterRecordFailure
    {
        None,
        InvalidOwner,
        InvalidRevision,
        InvalidProfileFormat,
        InvalidLength,
        InvalidHash,
        MalformedFrame,
        UnsupportedVersion,
        MissingSnapshot,
        MissingCharacter,
        ManifestMismatch,
        OwnerMismatch,
        RevisionMismatch,
        ContentMismatch,
        ContentReadFailed,
        IncompleteProfile,
        InvalidProfileBody,
        NonCanonicalProfileBody,
        SerializationFailed,
        Superseded,
        InvalidChecksum,
        InvalidGrantReceipts,
        InvalidArtifactProjections,
        SidecarBindingMismatch,
        InvalidOwnerHistory
    }

    /// <summary>
    /// Versioned framing for supported format-17/18/19/20 personal character profiles.
    /// V1 remains byte-exact profile-body framing. V2 adds bounded receipt and
    /// artifact-projection sidecars. V3 adds one optional owner's retained
    /// legacy history section. All sidecars remain passive data; none authorizes
    /// a platform call or live-save mutation.
    /// </summary>
    public static class CampaignCharacterRecordCodec
    {
        /// <summary>Legacy v1 encoding retained for existing callers and bytes.</summary>
        public const byte Version = 1;
        public const byte CapsuleV2Version = 2;
        public const byte CapsuleV3Version = 3;
        /// <summary>Format 17: retained, read-only; no residual tail and an empty payer-credit marker.</summary>
        public const ushort RetainedProfileFormatVersion = 17;
        /// <summary>Format 18: retained body with mixed-stat residuals and an empty payer-credit marker.</summary>
        public const ushort RetainedPreviousProfileFormatVersion = 18;
        /// <summary>Format 19: previous body; adds the payer-credit marker after the format-18 tail.</summary>
        public const ushort PreviousProfileFormatVersion = 19;
        /// <summary>Format 20: current body; item strings preserve nested secondary inventories.</summary>
        public const ushort ProfileFormatVersion = 20;
        public const int HeaderBytes = 27;
        public const int FrameChecksumBytes = 32;
        public const int MaximumFrameBytes = (int)CheckpointManifest.MaxCharacterBytes;
        public const int MaximumProfileBodyBytes = MaximumFrameBytes - HeaderBytes;

        private static readonly byte[] Magic = { 0x47, 0x4B, 0x43, 0x52 }; // GKCR

        /// <summary>
        /// Frames an opaque body for portable storage tests and callers that
        /// already own a separately validated body. Success proves framing only;
        /// it must not be used as native profile semantic admission.
        /// </summary>
        public static bool TryEncodeOpaque(ulong steamId, ulong characterRevision,
            ushort profileFormatVersion, byte[] profileBody,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (characterRevision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormatVersion))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (profileBody == null || profileBody.Length == 0 ||
                profileBody.Length > MaximumProfileBodyBytes)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            // Reject the total before cloning the body or allocating the frame.
            int length = HeaderBytes + profileBody.Length;
            if (length > MaximumFrameBytes)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            try
            {
                var encoded = new byte[length];
                int offset = 0;
                Buffer.BlockCopy(Magic, 0, encoded, offset, Magic.Length);
                offset += Magic.Length;
                encoded[offset++] = Version;
                WriteUInt64(encoded, ref offset, steamId);
                WriteUInt64(encoded, ref offset, characterRevision);
                WriteUInt16(encoded, ref offset, profileFormatVersion);
                WriteUInt32(encoded, ref offset, (uint)profileBody.Length);
                Buffer.BlockCopy(profileBody, 0, encoded, offset, profileBody.Length);
                frame = new CampaignCharacterRecordFrame(encoded, steamId,
                    characterRevision, profileFormatVersion, Version, offset,
                    profileBody.Length);
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }
            catch (Exception)
            {
                frame = null;
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
        }

        /// <summary>Decodes a capsule's bounded structure without interpreting its body.</summary>
        public static bool TryDecodeOpaque(byte[] bytes,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            failure = CampaignCharacterRecordFailure.MalformedFrame;
            if (bytes == null || bytes.Length < HeaderBytes + 1)
                return false;
            if (bytes.Length > MaximumFrameBytes)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            // Freeze only after the caller-supplied size has passed the hard bound.
            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            int versionOffset = Magic.Length;
            for (int i = 0; i < Magic.Length; i++)
                if (frozen[i] != Magic[i]) return false;
            byte encodingVersion = frozen[versionOffset];
            if (encodingVersion == Version)
                return TryDecodeVersion1(frozen, out frame, out failure);
            if (encodingVersion == CapsuleV2Version)
                return TryDecodeVersion2(frozen, out frame, out failure);
            if (encodingVersion == CapsuleV3Version)
                return TryDecodeVersion3(frozen, out frame, out failure);
            failure = CampaignCharacterRecordFailure.UnsupportedVersion;
            return false;
        }

        /// <summary>
        /// Frames a profile body and explicit passive v2 sidecars. This creates
        /// content only: the receipt and artifact rows still require validation
        /// against the exact selected campaign obligations by a typed reader.
        /// </summary>
        public static bool TryEncodeCapsuleV2(ulong steamId,
            ulong characterRevision, ushort profileFormatVersion, byte[] profileBody,
            CampaignCharacterCapsuleGrantReceipts grantReceipts,
            CampaignCharacterArtifactProjectionSection artifactProjections,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (characterRevision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormatVersion))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (profileBody == null || profileBody.Length == 0 ||
                profileBody.Length > MaximumProfileBodyBytes ||
                grantReceipts == null || artifactProjections == null)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            byte[] frozenBody;
            try { frozenBody = (byte[])profileBody.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
            byte[] bodyDigest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    bodyDigest = algorithm.ComputeHash(frozenBody);
            }
            catch (Exception)
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                return false;
            }
            if (grantReceipts.ActorSteamId != steamId ||
                grantReceipts.CapsuleCharacterRevision != characterRevision ||
                artifactProjections.OwnerSteamId != steamId ||
                artifactProjections.CharacterRevision != characterRevision ||
                !DurableOperationEncoding.BytesEqual(
                    artifactProjections.GetProfileBodyDigest(), bodyDigest))
            {
                failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryEncodeGrantReceipts(
                    grantReceipts, out byte[] receiptBytes, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryEncodeArtifactProjections(
                    artifactProjections, out byte[] artifactBytes, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }

            long totalLength = (long)HeaderBytes + frozenBody.Length + 4 + receiptBytes.Length +
                4 + artifactBytes.Length + FrameChecksumBytes;
            if (totalLength > MaximumFrameBytes || totalLength > int.MaxValue)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            try
            {
                var encoded = new byte[(int)totalLength];
                int offset = 0;
                Buffer.BlockCopy(Magic, 0, encoded, offset, Magic.Length);
                offset += Magic.Length;
                encoded[offset++] = CapsuleV2Version;
                WriteUInt64(encoded, ref offset, steamId);
                WriteUInt64(encoded, ref offset, characterRevision);
                WriteUInt16(encoded, ref offset, profileFormatVersion);
                WriteUInt32(encoded, ref offset, (uint)frozenBody.Length);
                int bodyOffset = offset;
                Buffer.BlockCopy(frozenBody, 0, encoded, offset, frozenBody.Length);
                offset += frozenBody.Length;
                WriteUInt32(encoded, ref offset, (uint)receiptBytes.Length);
                Buffer.BlockCopy(receiptBytes, 0, encoded, offset, receiptBytes.Length);
                offset += receiptBytes.Length;
                WriteUInt32(encoded, ref offset, (uint)artifactBytes.Length);
                Buffer.BlockCopy(artifactBytes, 0, encoded, offset, artifactBytes.Length);
                offset += artifactBytes.Length;
                AppendFrameChecksum(encoded, ref offset);
                if (offset != encoded.Length)
                {
                    failure = CampaignCharacterRecordFailure.InvalidLength;
                    return false;
                }
                frame = new CampaignCharacterRecordFrame(encoded, steamId,
                    characterRevision, profileFormatVersion, CapsuleV2Version,
                    bodyOffset, frozenBody.Length, grantReceipts, artifactProjections);
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }
            catch (Exception)
            {
                frame = null;
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
        }

        /// <summary>
        /// Frames a character body with the ordinary passive v2 sidecars and
        /// one retained owner-history section. Callers may use this only for
        /// the admitted original owner capture or by carrying the exact section
        /// from that owner's parent record.
        /// </summary>
        internal static bool TryEncodeCapsuleV3(ulong steamId,
            ulong characterRevision, ushort profileFormatVersion, byte[] profileBody,
            CampaignCharacterCapsuleGrantReceipts grantReceipts,
            CampaignCharacterArtifactProjectionSection artifactProjections,
            CampaignCharacterOwnerHistory ownerHistory,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (characterRevision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormatVersion))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (profileBody == null || profileBody.Length == 0 ||
                profileBody.Length > MaximumProfileBodyBytes || grantReceipts == null ||
                artifactProjections == null || ownerHistory == null)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            byte[] frozenBody;
            try { frozenBody = (byte[])profileBody.Clone(); }
            catch (Exception)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
            byte[] bodyDigest;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                    bodyDigest = algorithm.ComputeHash(frozenBody);
            }
            catch (Exception)
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileBody;
                return false;
            }
            if (grantReceipts.ActorSteamId != steamId ||
                grantReceipts.CapsuleCharacterRevision != characterRevision ||
                artifactProjections.OwnerSteamId != steamId ||
                artifactProjections.CharacterRevision != characterRevision ||
                ownerHistory.OwnerSteamId != steamId ||
                !DurableOperationEncoding.BytesEqual(
                    artifactProjections.GetProfileBodyDigest(), bodyDigest))
            {
                failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryEncodeGrantReceipts(
                    grantReceipts, out byte[] receiptBytes, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryEncodeArtifactProjections(
                    artifactProjections, out byte[] artifactBytes, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }
            byte[] ownerHistoryBytes = ownerHistory.GetEncodedBytes();
            if (ownerHistoryBytes == null || ownerHistoryBytes.Length == 0 ||
                !CampaignCharacterOwnerHistoryCodec.TryDecode(ownerHistoryBytes,
                    out CampaignCharacterOwnerHistory decodedHistory, out _) ||
                decodedHistory == null || !decodedHistory.ExactlyEquals(ownerHistory))
            {
                failure = CampaignCharacterRecordFailure.InvalidOwnerHistory;
                return false;
            }

            long totalLength = (long)HeaderBytes + frozenBody.Length + 4 + receiptBytes.Length +
                4 + artifactBytes.Length + 4 + ownerHistoryBytes.Length + FrameChecksumBytes;
            if (totalLength > MaximumFrameBytes || totalLength > int.MaxValue)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }

            try
            {
                var encoded = new byte[(int)totalLength];
                int offset = 0;
                Buffer.BlockCopy(Magic, 0, encoded, offset, Magic.Length);
                offset += Magic.Length;
                encoded[offset++] = CapsuleV3Version;
                WriteUInt64(encoded, ref offset, steamId);
                WriteUInt64(encoded, ref offset, characterRevision);
                WriteUInt16(encoded, ref offset, profileFormatVersion);
                WriteUInt32(encoded, ref offset, (uint)frozenBody.Length);
                int bodyOffset = offset;
                Buffer.BlockCopy(frozenBody, 0, encoded, offset, frozenBody.Length);
                offset += frozenBody.Length;
                WriteUInt32(encoded, ref offset, (uint)receiptBytes.Length);
                Buffer.BlockCopy(receiptBytes, 0, encoded, offset, receiptBytes.Length);
                offset += receiptBytes.Length;
                WriteUInt32(encoded, ref offset, (uint)artifactBytes.Length);
                Buffer.BlockCopy(artifactBytes, 0, encoded, offset, artifactBytes.Length);
                offset += artifactBytes.Length;
                WriteUInt32(encoded, ref offset, (uint)ownerHistoryBytes.Length);
                Buffer.BlockCopy(ownerHistoryBytes, 0, encoded, offset, ownerHistoryBytes.Length);
                offset += ownerHistoryBytes.Length;
                AppendFrameChecksum(encoded, ref offset);
                if (offset != encoded.Length)
                {
                    failure = CampaignCharacterRecordFailure.InvalidLength;
                    return false;
                }
                frame = new CampaignCharacterRecordFrame(encoded, steamId,
                    characterRevision, profileFormatVersion, CapsuleV3Version,
                    bodyOffset, frozenBody.Length, grantReceipts, artifactProjections,
                    ownerHistory);
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }
            catch (Exception)
            {
                frame = null;
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
        }

        /// <summary>
        /// Encodes a legitimate recapture from the exact authenticated parent
        /// character record. If that parent holds immutable owner history, the
        /// exact section is carried into v3; there is no argument that can add,
        /// replace or rebind history. Callers must bind <paramref name="parentCapsule"/>
        /// to the selected committed parent descriptor before calling.
        /// </summary>
        internal static bool TryEncodeCapsuleAdvancingExactParent(
            ulong authenticatedActor, byte[] parentCapsule, ulong targetRevision,
            ushort profileFormatVersion, byte[] profileBody,
            CampaignCharacterCapsuleGrantReceipts grantReceipts,
            CampaignCharacterArtifactProjectionSection artifactProjections,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            failure = CampaignCharacterRecordFailure.InvalidOwner;
            if (authenticatedActor == 0UL || parentCapsule == null) return false;
            failure = CampaignCharacterRecordFailure.MalformedFrame;
            if (!TryDecodeOpaque(parentCapsule, out CampaignCharacterRecordFrame parent,
                    out failure) || parent == null) return false;
            failure = CampaignCharacterRecordFailure.OwnerMismatch;
            if (parent.SteamId != authenticatedActor) return false;
            failure = CampaignCharacterRecordFailure.InvalidRevision;
            if (parent.CharacterRevision == ulong.MaxValue ||
                targetRevision != parent.CharacterRevision + 1UL) return false;
            if (parent.OwnerHistory == null)
                return TryEncodeCapsuleV2(authenticatedActor, targetRevision,
                    profileFormatVersion, profileBody, grantReceipts,
                    artifactProjections, out frame, out failure);
            if (parent.OwnerHistory.OwnerSteamId != authenticatedActor)
            {
                failure = CampaignCharacterRecordFailure.OwnerMismatch;
                return false;
            }
            return TryEncodeCapsuleV3(authenticatedActor, targetRevision,
                profileFormatVersion, profileBody, grantReceipts,
                artifactProjections, parent.OwnerHistory, out frame, out failure);
        }

        private static bool TryDecodeVersion1(byte[] frozen,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            int offset = Magic.Length + 1;
            ulong steamId = ReadUInt64(frozen, ref offset);
            ulong revision = ReadUInt64(frozen, ref offset);
            ushort profileFormat = ReadUInt16(frozen, ref offset);
            uint bodyLength = ReadUInt32(frozen, ref offset);
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (revision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormat))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (bodyLength == 0 || bodyLength > MaximumProfileBodyBytes ||
                (ulong)frozen.Length != (ulong)HeaderBytes + bodyLength)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
            frame = new CampaignCharacterRecordFrame(frozen, steamId, revision,
                profileFormat, Version, offset, (int)bodyLength);
            failure = CampaignCharacterRecordFailure.None;
            return true;
        }

        private static bool TryDecodeVersion2(byte[] frozen,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            failure = CampaignCharacterRecordFailure.MalformedFrame;
            int offset = Magic.Length + 1;
            ulong steamId = ReadUInt64(frozen, ref offset);
            ulong revision = ReadUInt64(frozen, ref offset);
            ushort profileFormat = ReadUInt16(frozen, ref offset);
            uint bodyLength = ReadUInt32(frozen, ref offset);
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (revision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormat))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (bodyLength == 0 || bodyLength > MaximumProfileBodyBytes ||
                (ulong)offset + bodyLength + 8UL + FrameChecksumBytes > (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
            int bodyOffset = offset;
            offset += (int)bodyLength;
            uint receiptLength = ReadUInt32(frozen, ref offset);
            if (receiptLength == 0 || receiptLength > CampaignCharacterCapsuleSidecarsCodec.MaximumGrantReceiptsBytes ||
                (ulong)offset + receiptLength + 4UL + FrameChecksumBytes > (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            int receiptOffset = offset;
            offset += (int)receiptLength;
            uint artifactLength = ReadUInt32(frozen, ref offset);
            if (artifactLength == 0 || artifactLength > CampaignCharacterCapsuleSidecarsCodec.MaximumArtifactProjectionsBytes ||
                (ulong)offset + artifactLength + FrameChecksumBytes != (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }
            int artifactOffset = offset;
            int checksumOffset = artifactOffset + (int)artifactLength;
            if (!FrameChecksumMatches(frozen, checksumOffset))
            {
                failure = CampaignCharacterRecordFailure.InvalidChecksum;
                return false;
            }

            byte[] receiptBytes = CopyRange(frozen, receiptOffset, (int)receiptLength);
            byte[] artifactBytes = CopyRange(frozen, artifactOffset, (int)artifactLength);
            if (!CampaignCharacterCapsuleSidecarsCodec.TryDecodeGrantReceipts(receiptBytes,
                    out CampaignCharacterCapsuleGrantReceipts receipts, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryDecodeArtifactProjections(artifactBytes,
                    out CampaignCharacterArtifactProjectionSection artifacts, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }
            byte[] profileBodyDigest;
            using (SHA256 algorithm = SHA256.Create())
                profileBodyDigest = algorithm.ComputeHash(frozen, bodyOffset, (int)bodyLength);
            if (receipts.ActorSteamId != steamId ||
                receipts.CapsuleCharacterRevision != revision ||
                artifacts.OwnerSteamId != steamId ||
                artifacts.CharacterRevision != revision ||
                !DurableOperationEncoding.BytesEqual(artifacts.GetProfileBodyDigest(),
                    profileBodyDigest))
            {
                failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                return false;
            }
            frame = new CampaignCharacterRecordFrame(frozen, steamId, revision,
                profileFormat, CapsuleV2Version, bodyOffset, (int)bodyLength,
                receipts, artifacts);
            failure = CampaignCharacterRecordFailure.None;
            return true;
        }

        private static bool TryDecodeVersion3(byte[] frozen,
            out CampaignCharacterRecordFrame frame,
            out CampaignCharacterRecordFailure failure)
        {
            frame = null;
            failure = CampaignCharacterRecordFailure.MalformedFrame;
            int offset = Magic.Length + 1;
            ulong steamId = ReadUInt64(frozen, ref offset);
            ulong revision = ReadUInt64(frozen, ref offset);
            ushort profileFormat = ReadUInt16(frozen, ref offset);
            uint bodyLength = ReadUInt32(frozen, ref offset);
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }
            if (revision == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidRevision;
                return false;
            }
            if (!IsSupportedProfileFormatVersion(profileFormat))
            {
                failure = CampaignCharacterRecordFailure.InvalidProfileFormat;
                return false;
            }
            if (bodyLength == 0 || bodyLength > MaximumProfileBodyBytes ||
                (ulong)offset + bodyLength + 12UL + FrameChecksumBytes > (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidLength;
                return false;
            }
            int bodyOffset = offset;
            offset += (int)bodyLength;
            uint receiptLength = ReadUInt32(frozen, ref offset);
            if (receiptLength == 0 || receiptLength > CampaignCharacterCapsuleSidecarsCodec.MaximumGrantReceiptsBytes ||
                (ulong)offset + receiptLength + 8UL + FrameChecksumBytes > (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            int receiptOffset = offset;
            offset += (int)receiptLength;
            uint artifactLength = ReadUInt32(frozen, ref offset);
            if (artifactLength == 0 || artifactLength > CampaignCharacterCapsuleSidecarsCodec.MaximumArtifactProjectionsBytes ||
                (ulong)offset + artifactLength + 4UL + FrameChecksumBytes > (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }
            int artifactOffset = offset;
            offset += (int)artifactLength;
            uint ownerHistoryLength = ReadUInt32(frozen, ref offset);
            if (ownerHistoryLength == 0 || ownerHistoryLength > CampaignCharacterOwnerHistoryCodec.MaximumEncodedBytes ||
                (ulong)offset + ownerHistoryLength + FrameChecksumBytes != (ulong)frozen.Length)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwnerHistory;
                return false;
            }
            int ownerHistoryOffset = offset;
            int checksumOffset = ownerHistoryOffset + (int)ownerHistoryLength;
            if (!FrameChecksumMatches(frozen, checksumOffset))
            {
                failure = CampaignCharacterRecordFailure.InvalidChecksum;
                return false;
            }

            if (!CampaignCharacterCapsuleSidecarsCodec.TryDecodeGrantReceipts(
                    CopyRange(frozen, receiptOffset, (int)receiptLength),
                    out CampaignCharacterCapsuleGrantReceipts receipts, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidGrantReceipts;
                return false;
            }
            if (!CampaignCharacterCapsuleSidecarsCodec.TryDecodeArtifactProjections(
                    CopyRange(frozen, artifactOffset, (int)artifactLength),
                    out CampaignCharacterArtifactProjectionSection artifacts, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidArtifactProjections;
                return false;
            }
            if (!CampaignCharacterOwnerHistoryCodec.TryDecode(
                    CopyRange(frozen, ownerHistoryOffset, (int)ownerHistoryLength),
                    out CampaignCharacterOwnerHistory ownerHistory, out _))
            {
                failure = CampaignCharacterRecordFailure.InvalidOwnerHistory;
                return false;
            }
            byte[] profileBodyDigest;
            using (SHA256 algorithm = SHA256.Create())
                profileBodyDigest = algorithm.ComputeHash(frozen, bodyOffset, (int)bodyLength);
            if (receipts.ActorSteamId != steamId ||
                receipts.CapsuleCharacterRevision != revision ||
                artifacts.OwnerSteamId != steamId || artifacts.CharacterRevision != revision ||
                ownerHistory.OwnerSteamId != steamId ||
                !DurableOperationEncoding.BytesEqual(artifacts.GetProfileBodyDigest(),
                    profileBodyDigest))
            {
                failure = CampaignCharacterRecordFailure.SidecarBindingMismatch;
                return false;
            }
            frame = new CampaignCharacterRecordFrame(frozen, steamId, revision,
                profileFormat, CapsuleV3Version, bodyOffset, (int)bodyLength,
                receipts, artifacts, ownerHistory);
            failure = CampaignCharacterRecordFailure.None;
            return true;
        }

        public static bool TryGetBlobReference(CampaignCharacterRecordFrame frame,
            out CheckpointBlobReference reference,
            out CampaignCharacterRecordFailure failure)
        {
            reference = null;
            if (frame == null)
            {
                failure = CampaignCharacterRecordFailure.MalformedFrame;
                return false;
            }
            return frame.TryGetBlobReference(out reference, out failure);
        }

        /// <summary>Formats 17 through 20: the retained history, previous body and current body.</summary>
        public static bool IsSupportedProfileFormatVersion(int profileFormatVersion)
        {
            return profileFormatVersion == RetainedProfileFormatVersion ||
                   profileFormatVersion == RetainedPreviousProfileFormatVersion ||
                   profileFormatVersion == PreviousProfileFormatVersion ||
                   profileFormatVersion == ProfileFormatVersion;
        }

        /// <summary>
        /// Returns the supported format in the body's leading version word.
        /// Bodies without a recognized version word use the current framing format.
        /// </summary>
        public static ushort FormatOfProfileBody(byte[] body)
        {
            int version = body != null && body.Length >= 4 ? BitConverter.ToInt32(body, 0) : 0;
            return (ushort)(IsSupportedProfileFormatVersion(version) ? version : ProfileFormatVersion);
        }

        /// <summary>
        /// Formats 18, 19 and 20 are installable under the format-18/19/20
        /// policy. Format 17 remains retained read-only. Format 18 and 19 bodies
        /// keep their exact checkpoint bytes; ordinary writes upgrade them to 20.
        /// </summary>
        public static bool IsCurrentOrPreviousProfileFormatVersion(int profileFormatVersion)
        {
            return profileFormatVersion == RetainedPreviousProfileFormatVersion ||
                   profileFormatVersion == PreviousProfileFormatVersion ||
                   profileFormatVersion == ProfileFormatVersion;
        }

        public static bool IsSupportedEncodingVersion(ushort encodingVersion) =>
            encodingVersion == Version || encodingVersion == CapsuleV2Version ||
            encodingVersion == CapsuleV3Version;

        public static bool IsCapsuleEncodingVersion(ushort encodingVersion) =>
            encodingVersion == CapsuleV2Version || encodingVersion == CapsuleV3Version;

        private static void AppendFrameChecksum(byte[] bytes, ref int offset)
        {
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create())
                digest = algorithm.ComputeHash(bytes, 0, offset);
            Buffer.BlockCopy(digest, 0, bytes, offset, FrameChecksumBytes);
            offset += FrameChecksumBytes;
        }

        private static bool FrameChecksumMatches(byte[] bytes, int checksumOffset)
        {
            if (checksumOffset < 0 || checksumOffset + FrameChecksumBytes != bytes.Length)
                return false;
            byte[] digest;
            using (SHA256 algorithm = SHA256.Create())
                digest = algorithm.ComputeHash(bytes, 0, checksumOffset);
            for (int i = 0; i < FrameChecksumBytes; i++)
                if (digest[i] != bytes[checksumOffset + i]) return false;
            return true;
        }

        private static byte[] CopyRange(byte[] source, int offset, int length)
        {
            var copy = new byte[length];
            Buffer.BlockCopy(source, offset, copy, 0, length);
            return copy;
        }

        private static void WriteUInt16(byte[] bytes, ref int offset, ushort value)
        {
            bytes[offset++] = (byte)value;
            bytes[offset++] = (byte)(value >> 8);
        }

        private static void WriteUInt32(byte[] bytes, ref int offset, uint value)
        {
            for (int i = 0; i < 4; i++) bytes[offset++] = (byte)(value >> (8 * i));
        }

        private static void WriteUInt64(byte[] bytes, ref int offset, ulong value)
        {
            for (int i = 0; i < 8; i++) bytes[offset++] = (byte)(value >> (8 * i));
        }

        private static ushort ReadUInt16(byte[] bytes, ref int offset)
        {
            ushort value = (ushort)(bytes[offset] | (bytes[offset + 1] << 8));
            offset += 2;
            return value;
        }

        private static uint ReadUInt32(byte[] bytes, ref int offset)
        {
            uint value = 0;
            for (int i = 0; i < 4; i++) value |= (uint)bytes[offset++] << (8 * i);
            return value;
        }

        private static ulong ReadUInt64(byte[] bytes, ref int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++) value |= (ulong)bytes[offset++] << (8 * i);
            return value;
        }
    }

    /// <summary>
    /// Creates external profile lineage only from a verified committed snapshot
    /// and its exact retained row. A capsule by itself never establishes campaign
    /// membership. This binding is point-in-time custody, not session freshness.
    /// </summary>
    public static class CampaignCharacterRecordBinding
    {
        public static bool TryBindCommittedSnapshot(
            CheckpointCommittedSnapshot snapshot, ulong steamId,
            out CharacterRecordLineage lineage,
            out CampaignCharacterRecordFailure failure)
        {
            lineage = null;
            if (snapshot == null)
            {
                failure = CampaignCharacterRecordFailure.MissingSnapshot;
                return false;
            }
            if (steamId == 0UL)
            {
                failure = CampaignCharacterRecordFailure.InvalidOwner;
                return false;
            }

            try
            {
                CampaignRevisionReference snapshotReference = snapshot.Reference;
                CheckpointManifest manifest = snapshot.Manifest;
                RetainedCharacterRecords retained = snapshot.RetainedCharacters;
                if (snapshotReference == null || manifest == null || retained == null ||
                    !snapshotReference.Equals(retained.ManifestReference) ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference manifestReference, out _) ||
                    !snapshotReference.Equals(manifestReference))
                {
                    failure = CampaignCharacterRecordFailure.ManifestMismatch;
                    return false;
                }
                if (!manifest.TryGetCharacter(steamId,
                        out CheckpointCharacterReference manifestRow) ||
                    !retained.TryGet(steamId,
                        out CheckpointCharacterReference retainedRow))
                {
                    failure = CampaignCharacterRecordFailure.MissingCharacter;
                    return false;
                }
                if (!manifestRow.Equals(retainedRow))
                {
                    failure = CampaignCharacterRecordFailure.ManifestMismatch;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.IsSupportedEncodingVersion(
                        manifestRow.State.FormatVersion) ||
                    manifestRow.State.ByteLength > CheckpointManifest.MaxCharacterBytes)
                {
                    failure = CampaignCharacterRecordFailure.ContentMismatch;
                    return false;
                }

                byte[] committedBytes;
                using (Stream stream = snapshot.OpenCharacterRead(steamId))
                {
                    if (!TryReadBounded(stream, (int)CheckpointManifest.MaxCharacterBytes,
                            out committedBytes))
                    {
                        failure = CampaignCharacterRecordFailure.ContentReadFailed;
                        return false;
                    }
                }
                if ((ulong)committedBytes.Length != manifestRow.State.ByteLength ||
                    !CampaignCharacterRecordCodec.TryDecodeOpaque(committedBytes,
                        out CampaignCharacterRecordFrame frame, out _) ||
                    frame.EncodingVersion != manifestRow.State.FormatVersion)
                {
                    failure = CampaignCharacterRecordFailure.ContentMismatch;
                    return false;
                }
                if (frame.SteamId != steamId || manifestRow.SteamId != steamId)
                {
                    failure = CampaignCharacterRecordFailure.OwnerMismatch;
                    return false;
                }
                if (frame.CharacterRevision != manifestRow.Revision)
                {
                    failure = CampaignCharacterRecordFailure.RevisionMismatch;
                    return false;
                }
                if (!CampaignCharacterRecordCodec.TryGetBlobReference(frame,
                        out CheckpointBlobReference actualState, out _) ||
                    !manifestRow.State.Equals(actualState))
                {
                    failure = CampaignCharacterRecordFailure.ContentMismatch;
                    return false;
                }

                if (!CampaignHeadReference.TryCreate(snapshotReference.CampaignId,
                        snapshotReference.Revision, snapshotReference.GetManifestHash(),
                        out CampaignHeadReference head, out _) ||
                    !CharacterRecordLineage.TryCreate(head, steamId,
                        manifestRow.Revision, manifestRow.State.GetHash(),
                        out lineage, out _))
                {
                    lineage = null;
                    failure = CampaignCharacterRecordFailure.ManifestMismatch;
                    return false;
                }
                failure = CampaignCharacterRecordFailure.None;
                return true;
            }
            catch (Exception)
            {
                lineage = null;
                failure = CampaignCharacterRecordFailure.ContentReadFailed;
                return false;
            }
        }

        private static bool TryReadBounded(Stream stream, int maximumBytes,
            out byte[] bytes)
        {
            bytes = null;
            if (stream == null || maximumBytes <= 0) return false;
            try
            {
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[8192];
                    while (true)
                    {
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read == 0) break;
                        if (output.Length > maximumBytes - (long)read) return false;
                        output.Write(buffer, 0, read);
                    }
                    if (output.Length == 0) return false;
                    bytes = output.ToArray();
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }
    }
}
