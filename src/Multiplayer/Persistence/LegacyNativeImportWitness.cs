using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyNativeImportWitnessFailure : byte
    {
        None = 0,
        InvalidInput,
        InvalidFormat,
        InvalidDigest,
        InvalidOwner,
        InvalidSeed,
        InvalidRoots,
        InvalidFieldOwnership,
        ResidualFieldsPresent,
        LifetimeUnavailable,
        Malformed,
        NonCanonical,
        InvalidChecksum,
        UnsupportedVersion
    }

    /// <summary>
    /// A bounded description of the decoded roots of one native-import load.
    /// The roots are content digests in load order, never live object references.
    /// </summary>
    internal sealed class LegacyNativeImportRoots
    {
        private readonly byte[][] roots;

        private LegacyNativeImportRoots(ushort formatVersion, byte[][] ownedRoots,
            byte[] ownedDigest)
        {
            FormatVersion = formatVersion;
            roots = ownedRoots;
            digest = ownedDigest;
        }

        internal ushort FormatVersion { get; }
        internal int Count => roots.Length;
        internal byte[] GetRootDigest(int index)
            => index < 0 || index >= roots.Length ? null : (byte[])roots[index].Clone();
        private readonly byte[] digest;
        internal byte[] GetDigest() => (byte[])digest.Clone();

        internal static bool TryCreate(ushort formatVersion,
            IReadOnlyList<byte[]> values, out LegacyNativeImportRoots roots,
            out LegacyNativeImportWitnessFailure failure)
        {
            roots = null;
            failure = LegacyNativeImportWitnessFailure.InvalidFormat;
            if (formatVersion < 1 || formatVersion > 4) return false;
            failure = LegacyNativeImportWitnessFailure.InvalidRoots;
            if (values == null || values.Count < 1 || values.Count > 64) return false;
            var copy = new byte[values.Count][];
            for (int index = 0; index < copy.Length; index++)
            {
                byte[] value = values[index];
                if (value == null || value.Length != 32) return false;
                copy[index] = (byte[])value.Clone();
                for (int prior = 0; prior < index; prior++)
                {
                    bool duplicate = true;
                    for (int b = 0; b < 32; b++)
                        if (copy[prior][b] != copy[index][b]) { duplicate = false; break; }
                    if (duplicate) return false;
                }
            }
            byte[] digest = ComputeRootsDigest(formatVersion, copy);
            roots = new LegacyNativeImportRoots(formatVersion, copy, digest);
            failure = LegacyNativeImportWitnessFailure.None;
            return true;
        }

        internal bool ExactlyEquals(LegacyNativeImportRoots other)
        {
            if (other == null || FormatVersion != other.FormatVersion ||
                roots.Length != other.roots.Length) return false;
            for (int index = 0; index < roots.Length; index++)
            {
                bool equal = true;
                for (int b = 0; b < 32; b++)
                    if (roots[index][b] != other.roots[index][b]) { equal = false; break; }
                if (!equal) return false;
            }
            return true;
        }

        private static byte[] ComputeRootsDigest(ushort format, byte[][] values)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            using (SHA256 sha = SHA256.Create())
            {
                writer.Write((byte)'G'); writer.Write((byte)'K');
                writer.Write((byte)'R'); writer.Write((byte)'T');
                writer.Write(format);
                writer.Write((byte)values.Length);
                for (int index = 0; index < values.Length; index++)
                    writer.Write(values[index]);
                writer.Flush();
                return sha.ComputeHash(stream.ToArray());
            }
        }
    }

    /// <summary>
    /// The field-ownership summary of one decoded legacy load: how many campaign
    /// fields and importing-character personal fields were identified, how many
    /// mixed residuals remain, and a digest of the exact ownership map. A
    /// conversion witness is valid only with zero residual fields and at least
    /// one owned campaign and personal field.
    /// </summary>
    internal sealed class LegacyNativeImportFieldOwnership
    {
        private readonly byte[] digest;

        private LegacyNativeImportFieldOwnership(int campaignFields,
            int personalFields, int residualFields, byte[] ownedDigest)
        {
            CampaignFields = campaignFields;
            PersonalFields = personalFields;
            ResidualFields = residualFields;
            digest = ownedDigest;
        }

        internal int CampaignFields { get; }
        internal int PersonalFields { get; }
        internal int ResidualFields { get; }
        internal byte[] GetDigest() => (byte[])digest.Clone();

        internal static bool TryCreate(int campaignFields, int personalFields,
            int residualFields, byte[] ownershipDigest,
            out LegacyNativeImportFieldOwnership ownership,
            out LegacyNativeImportWitnessFailure failure)
        {
            ownership = null;
            failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
            if (campaignFields < 0 || campaignFields > 4096 ||
                personalFields < 0 || personalFields > 4096 ||
                residualFields < 0 || residualFields > 4096 ||
                ownershipDigest == null || ownershipDigest.Length != 32) return false;
            ownership = new LegacyNativeImportFieldOwnership(campaignFields,
                personalFields, residualFields, (byte[])ownershipDigest.Clone());
            failure = LegacyNativeImportWitnessFailure.None;
            return true;
        }

        internal bool ExactlyEquals(LegacyNativeImportFieldOwnership other)
            => other != null && CampaignFields == other.CampaignFields &&
                PersonalFields == other.PersonalFields &&
                ResidualFields == other.ResidualFields &&
                BytesEqual(digest, other.digest);

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }
    }

    /// <summary>
    /// One proof that a native-import load decoded exactly the claimed legacy
    /// .dat bytes for the local owner and seed, that the decoded roots and field
    /// ownership are the code-owned maps, and that the same load is still the one
    /// in play. The encoded frame is bounded and canonical, but a decoded frame
    /// alone is not a lifetime proof: its live currentness delegate is absent and
    /// every admission refuses until the exact live load supplies it again.
    /// The frame is stored in one place only, inside the capture record of the
    /// load it witnessed (<see cref="LegacyConversionCaptureCodec"/>, version 2).
    /// There it is durable evidence of what that capture's load decoded: it is
    /// compared with the claim when the kept capture is taken up again, and it
    /// never stands in for a load lifetime.
    /// </summary>
    internal sealed class LegacyNativeImportWitness
    {
        private readonly byte[] datSha256;
        private readonly byte[] rootsDigest;
        private readonly byte[] ownershipDigest;
        private readonly byte[] encoded;
        private readonly Func<bool> isCurrent;
        private readonly byte[] claimSha256;
        private readonly byte schemaVersion;
        private int currentnessInvalidated;

        private LegacyNativeImportWitness(byte[] ownedDatSha256, ulong datLength,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, Func<bool> ownedIsCurrent, byte[] ownedEncoded,
            byte ownedSchemaVersion, byte[] ownedClaimSha256)
        {
            datSha256 = ownedDatSha256;
            DatLength = datLength;
            LocalOwner = localOwner;
            WorldSeed = worldSeed;
            FormatVersion = formatVersion;
            Roots = roots;
            FieldOwnership = ownership;
            LoadGeneration = loadGeneration;
            isCurrent = ownedIsCurrent;
            encoded = ownedEncoded;
            schemaVersion = ownedSchemaVersion;
            claimSha256 = ownedClaimSha256 == null ? null : (byte[])ownedClaimSha256.Clone();
            rootsDigest = roots.GetDigest();
            ownershipDigest = ownership.GetDigest();
        }

        internal byte[] GetDatSha256() => (byte[])datSha256.Clone();
        internal ulong DatLength { get; }
        internal ulong LocalOwner { get; }
        internal int WorldSeed { get; }
        internal ushort FormatVersion { get; }
        /// <summary>GKNW schema; version 1 is archival and version 2 is mapper-backed.</summary>
        internal byte SchemaVersion => schemaVersion;
        internal LegacyNativeImportRoots Roots { get; }
        internal LegacyNativeImportFieldOwnership FieldOwnership { get; }
        internal ulong LoadGeneration { get; }
        internal byte[] GetEncodedBytes() => (byte[])encoded.Clone();
        internal byte[] GetRootsDigest() => (byte[])rootsDigest.Clone();
        internal byte[] GetOwnershipDigest() => (byte[])ownershipDigest.Clone();

        internal bool IsRequiredCurrentEvidence =>
            SchemaVersion == LegacyNativeImportWitnessCodec.Version && FormatVersion == 1 &&
            FieldOwnership != null && FieldOwnership.ResidualFields == 0 &&
            FieldOwnership.CampaignFields > 0 && FieldOwnership.PersonalFields > 0;

        internal bool IsCurrent()
        {
            if (isCurrent == null || Interlocked.CompareExchange(ref currentnessInvalidated, 0, 0) != 0)
                return false;
            bool current;
            try { current = isCurrent(); }
            catch (Exception) { current = false; }
            if (!current) Interlocked.Exchange(ref currentnessInvalidated, 1);
            return current;
        }

        internal bool MatchesClaim(LegacyConversionClaim claim)
            => claim != null && claim.CampaignId != Guid.Empty &&
                claim.HostSteamId == LocalOwner && claim.WorldSeed == WorldSeed &&
                BytesEqual(claim.GetDatSha256(), datSha256) &&
                MatchesClaimDigest(Hash(claim.GetEncodedBytes()));

        internal bool MatchesClaimDigest(byte[] digest)
            => claimSha256 != null && BytesEqual(claimSha256, digest);

        internal bool TryBindClaimDigest(byte[] digest, out LegacyNativeImportWitness bound)
        {
            bound = null;
            if (digest == null || digest.Length != LegacyNativeImportWitnessCodec.DigestBytes ||
                (claimSha256 != null && !BytesEqual(claimSha256, digest)))
                return false;
            bound = new LegacyNativeImportWitness(datSha256, DatLength, LocalOwner,
                WorldSeed, FormatVersion, Roots, FieldOwnership, LoadGeneration,
                isCurrent, encoded, SchemaVersion, digest);
            return true;
        }

        /// <summary>
        /// True only when this witness names the claimed source in full: the
        /// claim's .dat digest, owner and seed, and the exact byte length of the
        /// verified copy of that .dat. A frame alone can state any length beside
        /// a digest, so the length is compared with bytes the caller holds. This
        /// says nothing about the load lifetime; see <see cref="IsCurrent"/>.
        /// </summary>
        internal bool MatchesSource(LegacyConversionClaim claim, ulong datLength)
            => datLength != 0UL && DatLength == datLength && MatchesClaim(claim);

        internal static bool TryCreate(LegacyConversionClaim claim, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, Func<bool> isCurrent,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure,
            out string refusal)
        {
            witness = null;
            refusal = string.Empty;
            failure = LegacyNativeImportWitnessFailure.InvalidInput;
            if (claim == null || exactDatBytes == null || exactDatBytes.Length < 1 ||
                localOwner == 0UL || worldSeed < 0 || roots == null || ownership == null ||
                loadGeneration == 0UL ||
                isCurrent == null)
            {
                refusal = "the native-import witness inputs are incomplete";
                return false;
            }
            if (formatVersion != 1 || roots.FormatVersion != formatVersion)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFormat;
                refusal = "the verified native serializer header version is unsupported";
                return false;
            }
            byte[] digest = Hash(exactDatBytes);
            if (!BytesEqual(digest, claim.GetDatSha256()))
            {
                failure = LegacyNativeImportWitnessFailure.InvalidDigest;
                refusal = "the decoded .dat bytes are not the claimed legacy source";
                return false;
            }
            if (localOwner != claim.HostSteamId)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidOwner;
                refusal = "the native-import witness is not for the claimed local owner";
                return false;
            }
            if (worldSeed != claim.WorldSeed)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidSeed;
                refusal = "the native-import witness is not for the claimed world seed";
                return false;
            }
            if (ownership.ResidualFields != 0 || ownership.CampaignFields < 1 ||
                ownership.PersonalFields < 1)
            {
                failure = LegacyNativeImportWitnessFailure.ResidualFieldsPresent;
                refusal = "the native-import witness does not prove zero mixed-stat residuals";
                return false;
            }
            byte[] selectedClaimDigest = Hash(claim.GetEncodedBytes());
            if (!TryEncode(digest, (ulong)exactDatBytes.Length, localOwner, worldSeed,
                    formatVersion, roots, ownership, loadGeneration, selectedClaimDigest,
                    out byte[] encoded))
            {
                failure = LegacyNativeImportWitnessFailure.Malformed;
                refusal = "the native-import witness could not be encoded";
                return false;
            }
            if (!TryDecode(encoded, out LegacyNativeImportWitness decoded,
                    out failure) || decoded == null ||
                !decoded.TryBindClaimDigest(selectedClaimDigest,
                    out LegacyNativeImportWitness claimBoundDecoded) ||
                !claimBoundDecoded.MatchesClaim(claim) ||
                decoded.LocalOwner != localOwner || decoded.WorldSeed != worldSeed ||
                decoded.FormatVersion != formatVersion ||
                decoded.SchemaVersion != LegacyNativeImportWitnessCodec.Version ||
                !decoded.Roots.ExactlyEquals(roots) ||
                !decoded.FieldOwnership.ExactlyEquals(ownership) ||
                decoded.LoadGeneration != loadGeneration)
            {
                failure = LegacyNativeImportWitnessFailure.NonCanonical;
                refusal = "the native-import witness did not round-trip canonically";
                return false;
            }
            witness = new LegacyNativeImportWitness(digest, (ulong)exactDatBytes.Length,
                localOwner, worldSeed, formatVersion, roots, ownership, loadGeneration,
                isCurrent, encoded, LegacyNativeImportWitnessCodec.Version,
                selectedClaimDigest);
            failure = LegacyNativeImportWitnessFailure.None;
            return true;
        }

        internal bool TryVerify(LegacyConversionClaim claim, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, out LegacyNativeImportWitnessFailure failure,
            out string refusal)
        {
            failure = LegacyNativeImportWitnessFailure.InvalidInput;
            refusal = "the native-import witness could not be verified";
            if (claim == null || exactDatBytes == null || exactDatBytes.Length < 1 ||
                roots == null || ownership == null || loadGeneration == 0UL)
                return false;
            if (localOwner != LocalOwner)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidOwner;
                refusal = "the native-import witness is not for the supplied local owner";
                return false;
            }
            if (worldSeed != WorldSeed)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidSeed;
                refusal = "the native-import witness is not for the supplied world seed";
                return false;
            }
            if (formatVersion != FormatVersion || roots.FormatVersion != FormatVersion ||
                loadGeneration != LoadGeneration)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFormat;
                refusal = "the native-import witness does not match the supplied native frame";
                return false;
            }
            if (SchemaVersion != LegacyNativeImportWitnessCodec.Version || FormatVersion != 1)
            {
                failure = LegacyNativeImportWitnessFailure.UnsupportedVersion;
                refusal = "the native-import witness schema is archival or unsupported for live evidence";
                return false;
            }
            if (FieldOwnership == null || FieldOwnership.ResidualFields != 0 ||
                FieldOwnership.CampaignFields < 1 || FieldOwnership.PersonalFields < 1)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "the native-import witness does not prove zero mixed-stat residuals";
                return false;
            }
            if (!BytesEqual(Hash(exactDatBytes), datSha256) ||
                (ulong)exactDatBytes.Length != DatLength)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidDigest;
                refusal = "the decoded .dat bytes are not the witnessed source";
                return false;
            }
            if (!MatchesClaim(claim))
            {
                failure = LegacyNativeImportWitnessFailure.InvalidOwner;
                refusal = "the native-import witness is not for the claimed source";
                return false;
            }
            if (!roots.ExactlyEquals(Roots) ||
                !BytesEqual(roots.GetDigest(), rootsDigest))
            {
                failure = LegacyNativeImportWitnessFailure.InvalidRoots;
                refusal = "the decoded roots are not the witnessed roots";
                return false;
            }
            if (!ownership.ExactlyEquals(FieldOwnership) ||
                !BytesEqual(ownership.GetDigest(), ownershipDigest) ||
                FieldOwnership.ResidualFields != 0 ||
                FieldOwnership.CampaignFields < 1 || FieldOwnership.PersonalFields < 1)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidFieldOwnership;
                refusal = "the field ownership does not prove zero mixed-stat residuals";
                return false;
            }
            if (!IsCurrent())
            {
                failure = LegacyNativeImportWitnessFailure.LifetimeUnavailable;
                refusal = "the native-import load lifetime is no longer current";
                return false;
            }
            failure = LegacyNativeImportWitnessFailure.None;
            refusal = string.Empty;
            return true;
        }

        internal static bool TryDecode(byte[] bytes,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure)
            => LegacyNativeImportWitnessCodec.TryDecode(bytes, out witness, out failure);

        private static bool TryEncode(byte[] datSha256, ulong datLength,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, byte[] claimSha256, out byte[] bytes)
            => LegacyNativeImportWitnessCodec.TryEncode(datSha256, datLength,
                localOwner, worldSeed, formatVersion, roots, ownership,
                loadGeneration, claimSha256, out bytes);

        internal static byte[] Hash(byte[] bytes)
        {
            if (bytes == null) return null;
            using (SHA256 sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        internal static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (left[index] != right[index]) return false;
            return true;
        }

        internal static LegacyNativeImportWitness CreateDecoded(
            byte schemaVersion, byte[] claimSha256, byte[] datSha256, ulong datLength, ulong localOwner, int worldSeed,
            ushort formatVersion, LegacyNativeImportRoots roots,
            LegacyNativeImportFieldOwnership ownership, ulong loadGeneration,
            byte[] encoded)
            => new LegacyNativeImportWitness(datSha256, datLength, localOwner, worldSeed,
                formatVersion, roots, ownership, loadGeneration, null, encoded,
                schemaVersion, claimSha256);
    }

    internal static class LegacyNativeImportWitnessCodec
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'K',
            (byte)'N', (byte)'W' };
        internal const byte LegacyVersion = 1;
        internal const byte Version = 2;
        internal const int DigestBytes = 32;
        internal const int MaximumEncodedBytes = 4 + 1 + DigestBytes + 8 + 8 + 4 + 2 +
            DigestBytes + 1 + 64 * DigestBytes + 2 + 2 + 2 + DigestBytes + 8 + DigestBytes;

        internal static bool TryEncode(byte[] datSha256, ulong datLength,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, out byte[] bytes)
        {
            bytes = null;
            if (formatVersion != 2 && formatVersion != 3 && formatVersion != 4 ||
                datSha256 == null || datSha256.Length != DigestBytes ||
                datLength == 0UL || localOwner == 0UL || worldSeed < 0 ||
                roots == null ||
                roots.FormatVersion != formatVersion || ownership == null ||
                loadGeneration == 0UL) return false;
            byte schemaVersion = LegacyVersion;
            return TryEncodeWithSchema(schemaVersion, null, datSha256, datLength,
                localOwner, worldSeed, formatVersion, roots, ownership, loadGeneration,
                out bytes);
        }

        internal static bool TryEncode(byte[] datSha256, ulong datLength,
            ulong localOwner, int worldSeed, ushort formatVersion,
            LegacyNativeImportRoots roots, LegacyNativeImportFieldOwnership ownership,
            ulong loadGeneration, byte[] claimSha256, out byte[] bytes)
        {
            bytes = null;
            if (formatVersion != 1 || claimSha256 == null || claimSha256.Length != DigestBytes ||
                datSha256 == null || datSha256.Length != DigestBytes || datLength == 0UL ||
                localOwner == 0UL || worldSeed < 0 || roots == null ||
                roots.FormatVersion != formatVersion || ownership == null || loadGeneration == 0UL)
                return false;
            return TryEncodeWithSchema(Version, claimSha256, datSha256, datLength,
                localOwner, worldSeed, formatVersion, roots, ownership, loadGeneration,
                out bytes);
        }

        private static bool TryEncodeWithSchema(byte schemaVersion, byte[] claimSha256,
            byte[] datSha256, ulong datLength, ulong localOwner, int worldSeed,
            ushort formatVersion, LegacyNativeImportRoots roots,
            LegacyNativeImportFieldOwnership ownership, ulong loadGeneration,
            out byte[] bytes)
        {
            bytes = null;
            if ((schemaVersion != LegacyVersion && schemaVersion != Version) ||
                (schemaVersion == LegacyVersion && (formatVersion < 2 || formatVersion > 4)) ||
                (schemaVersion == Version && (formatVersion != 1 || claimSha256 == null || claimSha256.Length != DigestBytes)) ||
                datSha256 == null || datSha256.Length != DigestBytes || datLength == 0UL ||
                localOwner == 0UL || worldSeed < 0 || roots == null ||
                roots.FormatVersion != formatVersion || ownership == null || loadGeneration == 0UL)
                return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Magic);
                    writer.Write(schemaVersion);
                    if (schemaVersion == Version) writer.Write(claimSha256);
                    writer.Write(datSha256);
                    writer.Write(datLength);
                    writer.Write(localOwner);
                    writer.Write(worldSeed);
                    writer.Write(formatVersion);
                    writer.Write((byte)roots.Count);
                    for (int index = 0; index < roots.Count; index++)
                        writer.Write(roots.GetRootDigest(index));
                    writer.Write((ushort)ownership.CampaignFields);
                    writer.Write((ushort)ownership.PersonalFields);
                    writer.Write((ushort)ownership.ResidualFields);
                    writer.Write(ownership.GetDigest());
                    writer.Write(loadGeneration);
                    writer.Flush();
                    byte[] payload = stream.ToArray();
                    byte[] checksum = LegacyNativeImportWitness.Hash(payload);
                    bytes = new byte[payload.Length + DigestBytes];
                    Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
                    Buffer.BlockCopy(checksum, 0, bytes, payload.Length, DigestBytes);
                    return true;
                }
            }
            catch (Exception) { bytes = null; return false; }
        }

        internal static bool TryDecode(byte[] bytes,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure)
        {
            witness = null;
            failure = LegacyNativeImportWitnessFailure.InvalidInput;
            const int minimumEncodedBytes = 4 + 1 + DigestBytes + 8 + 8 + 4 + 2 +
                1 + DigestBytes + 2 + 2 + 2 + DigestBytes + 8 + DigestBytes;
            if (bytes == null || bytes.Length < minimumEncodedBytes ||
                bytes.Length > MaximumEncodedBytes) return false;
            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception) { failure = LegacyNativeImportWitnessFailure.Malformed; return false; }
            for (int index = 0; index < Magic.Length; index++)
                if (frozen[index] != Magic[index])
                {
                    failure = LegacyNativeImportWitnessFailure.Malformed;
                    return false;
                }
            byte schemaVersion = frozen[4];
            if (schemaVersion != LegacyVersion && schemaVersion != Version)
            {
                failure = LegacyNativeImportWitnessFailure.UnsupportedVersion;
                return false;
            }
            int payloadLength = frozen.Length - DigestBytes;
            byte[] expected = LegacyNativeImportWitness.Hash(
                Slice(frozen, 0, payloadLength));
            int difference = 0;
            for (int index = 0; index < DigestBytes; index++)
                difference |= expected[index] ^ frozen[payloadLength + index];
            if (difference != 0)
            {
                failure = LegacyNativeImportWitnessFailure.InvalidChecksum;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(frozen, 0, payloadLength, false))
                using (var reader = new BinaryReader(stream))
                {
                    byte[] magic = reader.ReadBytes(4);
                    byte version = reader.ReadByte();
                    if (magic.Length != 4 || version != schemaVersion) return false;
                    byte[] claimDigest = schemaVersion == Version
                        ? reader.ReadBytes(DigestBytes) : null;
                    byte[] dat = reader.ReadBytes(DigestBytes);
                    ulong datLength = reader.ReadUInt64();
                    ulong owner = reader.ReadUInt64();
                    int seed = reader.ReadInt32();
                    ushort format = reader.ReadUInt16();
                    int rootCount = reader.ReadByte();
                    if (rootCount < 1 || rootCount > 64) return false;
                    var rootValues = new List<byte[]>(rootCount);
                    for (int index = 0; index < rootCount; index++)
                    {
                        byte[] root = reader.ReadBytes(DigestBytes);
                        if (root.Length != DigestBytes) return false;
                        rootValues.Add(root);
                    }
                    ushort campaignFields = reader.ReadUInt16();
                    ushort personalFields = reader.ReadUInt16();
                    ushort residualFields = reader.ReadUInt16();
                    byte[] ownershipDigest = reader.ReadBytes(DigestBytes);
                    ulong generation = reader.ReadUInt64();
                    if ((schemaVersion == Version && (claimDigest == null || claimDigest.Length != DigestBytes)) ||
                        dat.Length != DigestBytes || datLength == 0UL || owner == 0UL ||
                        seed < 0 || format < 1 || format > 4 ||
                        (schemaVersion == LegacyVersion && format < 2) ||
                        (schemaVersion == Version && format != 1) ||
                        campaignFields > 4096 || personalFields > 4096 ||
                        residualFields > 4096 || ownershipDigest.Length != DigestBytes ||
                        generation == 0UL || stream.Position != payloadLength) return false;
                    if (!LegacyNativeImportRoots.TryCreate(format, rootValues,
                            out var roots, out failure)) return false;
                    if (!LegacyNativeImportFieldOwnership.TryCreate(campaignFields,
                            personalFields, residualFields, ownershipDigest, out var ownership,
                            out failure)) return false;
                    var decoded = LegacyNativeImportWitness.CreateDecoded(schemaVersion, claimDigest, dat, datLength,
                        owner, seed, format, roots, ownership, generation, frozen);
                    if (!TryEncodeWithSchema(schemaVersion, claimDigest, dat, datLength, owner, seed,
                            format, roots, ownership, generation, out byte[] canonical) ||
                        !LegacyNativeImportWitness.BytesEqual(frozen, canonical))
                    {
                        failure = LegacyNativeImportWitnessFailure.NonCanonical;
                        return false;
                    }
                    witness = decoded;
                    failure = LegacyNativeImportWitnessFailure.None;
                    return true;
                }
            }
            catch (Exception) { failure = LegacyNativeImportWitnessFailure.Malformed; return false; }
        }

        private static byte[] Slice(byte[] source, int offset, int count)
        {
            var copy = new byte[count];
            Buffer.BlockCopy(source, offset, copy, 0, count);
            return copy;
        }
    }

    /// <summary>
    /// The game-bound producer of one native-import witness. It is asked only for
    /// the exact load whose decoded bytes and lifetime the caller already holds;
    /// it never loads, writes or guesses. A successful detached witness remains
    /// insufficient to admit a conversion; production admission stays closed
    /// until legacy age and personal-capsule custody are independently proven.
    /// </summary>
    internal interface ILegacyNativeImportWitnessSource
    {
        bool TryCapture(LegacyConversionClaim claim, byte[] loadedDatSha256, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, Func<bool> isCurrent,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure);
    }

    internal sealed class UnsupportedLegacyNativeImportWitnessSource :
        ILegacyNativeImportWitnessSource
    {
        internal const string Refusal =
            "no supported legacy native-import format proves exact source bytes, ownership, roots, field residuals and load lifetime";

        public bool TryCapture(LegacyConversionClaim claim, byte[] loadedDatSha256, byte[] exactDatBytes,
            ulong localOwner, int worldSeed, Func<bool> isCurrent,
            out LegacyNativeImportWitness witness,
            out LegacyNativeImportWitnessFailure failure)
        {
            witness = null;
            failure = LegacyNativeImportWitnessFailure.InvalidFormat;
            return false;
        }
    }
}
