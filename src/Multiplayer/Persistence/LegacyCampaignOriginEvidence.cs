using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum LegacyCampaignOriginEvidenceFailure : byte
    {
        None = 0,
        InvalidInput,
        InvalidIdentity,
        InvalidDigest,
        InvalidReference,
        InvalidRoster,
        InvalidHost,
        InvalidWorldSeed,
        Malformed,
        UnsupportedVersion,
        InvalidChecksum,
        NonCanonical
    }

    /// <summary>
    /// A bounded, host-asserted description of the legacy save a converted campaign
    /// came from: the exact source digests, the owner and roster the source named,
    /// and the two publications the conversion made. It can travel beside a
    /// checkpoint so a receiver whose entire local legacy claim/catalog is missing
    /// can still recognise a roster member as a known legacy identity whose import
    /// is outstanding, instead of treating that person as a genuine newcomer.
    /// <para>
    /// The frame proves only its own bounded contents. It is not authentication,
    /// an install permit, a selection, or permission to load anything. A missing,
    /// malformed or non-canonical frame must refuse rather than widen enrollment.
    /// </para>
    /// </summary>
    internal sealed class LegacyCampaignOriginEvidence
    {
        private readonly byte[] claimSha256;
        private readonly byte[] datSha256;
        private readonly byte[] infoSha256;
        private readonly byte[] encoded;

        internal LegacyCampaignOriginEvidence(Guid campaignId, byte[] ownedClaimSha256,
            ulong hostSteamId, byte[] ownedDatSha256, byte[] ownedInfoSha256, int worldSeed,
            Guid operationId, Guid stageId, LegacyRoster roster,
            CampaignRevisionReference first, CampaignRevisionReference second,
            byte[] ownedEncoded)
        {
            CampaignId = campaignId;
            this.claimSha256 = Copy(ownedClaimSha256);
            HostSteamId = hostSteamId;
            this.datSha256 = Copy(ownedDatSha256);
            this.infoSha256 = Copy(ownedInfoSha256);
            WorldSeed = worldSeed;
            OperationId = operationId;
            StageId = stageId;
            Roster = roster;
            First = first;
            Second = second;
            encoded = Copy(ownedEncoded);
        }

        internal Guid CampaignId { get; }
        internal ulong HostSteamId { get; }
        internal int WorldSeed { get; }
        internal Guid OperationId { get; }
        internal Guid StageId { get; }
        internal LegacyRoster Roster { get; }
        internal CampaignRevisionReference First { get; }
        internal CampaignRevisionReference Second { get; }

        internal byte[] GetClaimSha256() => Copy(claimSha256);
        internal byte[] GetDatSha256() => Copy(datSha256);
        internal byte[] GetInfoSha256() => Copy(infoSha256);
        internal byte[] GetEncodedBytes() => Copy(encoded);

        internal byte[] GetDigest() => LegacySlotEvidence.Sha256(encoded);

        internal bool ExplainsRosterMember(ulong steamId, ulong savedHostSteamId)
            => steamId != 0UL && steamId != savedHostSteamId &&
                Roster != null && Roster.Contains(steamId);

        internal bool MatchesClaim(LegacyConversionClaim claim)
        {
            if (claim == null || CampaignId != claim.CampaignId ||
                HostSteamId != claim.HostSteamId || WorldSeed != claim.WorldSeed ||
                OperationId != claim.OperationId || StageId != claim.StageId ||
                !LegacyConversionRecordBytes.SameBytes(claimSha256,
                    LegacySlotEvidence.Sha256(claim.GetEncodedBytes())) ||
                !LegacyConversionRecordBytes.SameBytes(datSha256, claim.GetDatSha256()) ||
                !LegacyConversionRecordBytes.SameBytes(infoSha256, claim.GetInfoSha256()) ||
                Roster == null || claim.Roster == null || Roster.Count != claim.Roster.Count)
                return false;
            for (int index = 0; index < Roster.Count; index++)
                if (Roster[index] != claim.Roster[index]) return false;
            return true;
        }

        internal bool ExactlyEquals(LegacyCampaignOriginEvidence other)
            => other != null && CampaignId == other.CampaignId &&
                HostSteamId == other.HostSteamId && WorldSeed == other.WorldSeed &&
                OperationId == other.OperationId && StageId == other.StageId &&
                (First == null ? other.First == null : First.Equals(other.First)) &&
                (Second == null ? other.Second == null : Second.Equals(other.Second)) &&
                Roster != null && other.Roster != null && Roster.Count == other.Roster.Count &&
                RosterContains(other.Roster) &&
                LegacyConversionRecordBytes.SameBytes(claimSha256, other.claimSha256) &&
                LegacyConversionRecordBytes.SameBytes(datSha256, other.datSha256) &&
                LegacyConversionRecordBytes.SameBytes(infoSha256, other.infoSha256) &&
                LegacyConversionRecordBytes.SameBytes(encoded, other.encoded);

        private bool RosterContains(LegacyRoster other)
        {
            for (int index = 0; index < Roster.Count; index++)
                if (Roster[index] != other[index]) return false;
            return true;
        }

        private static byte[] Copy(byte[] value) => value == null ? null : (byte[])value.Clone();
    }

    /// <summary>
    /// Canonical bytes for one <see cref="LegacyCampaignOriginEvidence"/>. Layout,
    /// version 1:
    /// <code>
    /// "GKLO" | version | campaignId (16) | claimSha256 (32) | hostSteamId (u64)
    /// datSha256 (32) | infoSha256 (32) | worldSeed (i32)
    /// operationId (16) | stageId (16) | first reference (61) | second reference (61)
    /// rosterCount (1..64) | roster (u64 each, ascending) | SHA-256 of all preceding bytes
    /// </code>
    /// Decoding checks the framing, every field, the roster canonicality and the
    /// exact re-encoding; a future version, a changed byte or an extended frame is
    /// never partly believed.
    /// </summary>
    internal static class LegacyCampaignOriginEvidenceCodec
    {
        internal const byte Version = 1;
        internal const int MaximumRosterCount = CheckpointManifest.MaxCharacters;
        private const int DigestBytes = 32;
        private const int ChecksumBytes = 32;
        private const int FixedBodyBytes = 16 + DigestBytes + 8 + DigestBytes +
            DigestBytes + 4 + 16 + 16 + CampaignLineageCodec.ReferenceSize * 2 + 1;
        internal const int MaximumEncodedBytes = 4 + 1 + FixedBodyBytes +
            MaximumRosterCount * 8 + ChecksumBytes;
        private const int MinimumEncodedBytes = 4 + 1 + FixedBodyBytes + 8 + ChecksumBytes;
        private static readonly byte[] Magic = { (byte)'G', (byte)'K', (byte)'L', (byte)'O' };

        internal static bool TryCreate(LegacyConversionClaim claim,
            CampaignRevisionReference first, CampaignRevisionReference second,
            out LegacyCampaignOriginEvidence evidence,
            out LegacyCampaignOriginEvidenceFailure failure)
        {
            evidence = null;
            if (claim == null)
            {
                failure = LegacyCampaignOriginEvidenceFailure.InvalidInput;
                return false;
            }
            return TryCreate(claim.CampaignId, LegacySlotEvidence.Sha256(claim.GetEncodedBytes()),
                claim.HostSteamId, claim.GetDatSha256(), claim.GetInfoSha256(),
                claim.WorldSeed, claim.OperationId, claim.StageId, claim.Roster,
                first, second, out evidence, out failure);
        }

        internal static bool TryCreate(Guid campaignId, byte[] claimSha256,
            ulong hostSteamId, byte[] datSha256, byte[] infoSha256, int worldSeed,
            Guid operationId, Guid stageId, LegacyRoster roster,
            CampaignRevisionReference first, CampaignRevisionReference second,
            out LegacyCampaignOriginEvidence evidence,
            out LegacyCampaignOriginEvidenceFailure failure)
        {
            evidence = null;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidIdentity;
            if (campaignId == Guid.Empty || operationId == Guid.Empty || stageId == Guid.Empty ||
                operationId == campaignId || stageId == campaignId || operationId == stageId)
                return false;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidHost;
            if (hostSteamId == 0UL) return false;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidWorldSeed;
            if (worldSeed < 0) return false;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidDigest;
            if (!IsDigest(claimSha256) || !IsDigest(datSha256) || !IsDigest(infoSha256))
                return false;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidReference;
            if (first == null || second == null || first.CampaignId != campaignId ||
                second.CampaignId != campaignId || first.Revision != 1UL ||
                second.Revision != 2UL || first.Equals(second))
                return false;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidRoster;
            if (roster == null || roster.Count < 1 || roster.Count > MaximumRosterCount ||
                !roster.Contains(hostSteamId))
                return false;
            try
            {
                if (!TryEncode(campaignId, claimSha256, hostSteamId, datSha256, infoSha256,
                        worldSeed, operationId, stageId, roster, first, second,
                        out byte[] encoded))
                {
                    failure = LegacyCampaignOriginEvidenceFailure.InvalidInput;
                    return false;
                }
                evidence = new LegacyCampaignOriginEvidence(campaignId, claimSha256,
                    hostSteamId, datSha256, infoSha256, worldSeed, operationId, stageId,
                    roster, first, second, encoded);
                failure = LegacyCampaignOriginEvidenceFailure.None;
                return true;
            }
            catch (Exception)
            {
                evidence = null;
                failure = LegacyCampaignOriginEvidenceFailure.Malformed;
                return false;
            }
        }

        internal static bool TryEncode(LegacyCampaignOriginEvidence evidence, out byte[] bytes)
        {
            bytes = null;
            if (evidence == null || evidence.First == null || evidence.Second == null ||
                evidence.Roster == null) return false;
            return TryEncode(evidence.CampaignId, evidence.GetClaimSha256(),
                evidence.HostSteamId, evidence.GetDatSha256(), evidence.GetInfoSha256(),
                evidence.WorldSeed, evidence.OperationId, evidence.StageId,
                evidence.Roster, evidence.First, evidence.Second, out bytes);
        }

        private static bool TryEncode(Guid campaignId, byte[] claimSha256,
            ulong hostSteamId, byte[] datSha256, byte[] infoSha256, int worldSeed,
            Guid operationId, Guid stageId, LegacyRoster roster,
            CampaignRevisionReference first, CampaignRevisionReference second,
            out byte[] bytes)
        {
            bytes = null;
            if (campaignId == Guid.Empty || !IsDigest(claimSha256) ||
                !IsDigest(datSha256) || !IsDigest(infoSha256) || hostSteamId == 0UL ||
                worldSeed < 0 || operationId == Guid.Empty || stageId == Guid.Empty ||
                roster == null || roster.Count < 1 || roster.Count > MaximumRosterCount ||
                !roster.Contains(hostSteamId) || first == null || second == null ||
                first.CampaignId != campaignId || second.CampaignId != campaignId ||
                first.Revision != 1UL || second.Revision != 2UL ||
                !CampaignLineageCodec.TryEncodeReference(first, out byte[] firstBytes, out _) ||
                !CampaignLineageCodec.TryEncodeReference(second, out byte[] secondBytes, out _))
                return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(Magic);
                    writer.Write(Version);
                    writer.Write(campaignId.ToByteArray());
                    writer.Write(claimSha256);
                    writer.Write(hostSteamId);
                    writer.Write(datSha256);
                    writer.Write(infoSha256);
                    writer.Write(worldSeed);
                    writer.Write(operationId.ToByteArray());
                    writer.Write(stageId.ToByteArray());
                    writer.Write(firstBytes);
                    writer.Write(secondBytes);
                    writer.Write((byte)roster.Count);
                    for (int index = 0; index < roster.Count; index++)
                        writer.Write(roster[index]);
                    writer.Flush();
                    byte[] payload = stream.ToArray();
                    byte[] checksum = LegacySlotEvidence.Sha256(payload);
                    bytes = new byte[payload.Length + ChecksumBytes];
                    Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
                    Buffer.BlockCopy(checksum, 0, bytes, payload.Length, ChecksumBytes);
                    return true;
                }
            }
            catch (Exception)
            {
                bytes = null;
                return false;
            }
        }

        internal static bool TryDecode(byte[] bytes, out LegacyCampaignOriginEvidence evidence,
            out LegacyCampaignOriginEvidenceFailure failure)
        {
            evidence = null;
            failure = LegacyCampaignOriginEvidenceFailure.InvalidInput;
            if (bytes == null || bytes.Length < MinimumEncodedBytes ||
                bytes.Length > MaximumEncodedBytes) return false;
            byte[] frozen;
            try { frozen = (byte[])bytes.Clone(); }
            catch (Exception)
            {
                failure = LegacyCampaignOriginEvidenceFailure.Malformed;
                return false;
            }
            for (int index = 0; index < Magic.Length; index++)
                if (frozen[index] != Magic[index])
                {
                    failure = LegacyCampaignOriginEvidenceFailure.Malformed;
                    return false;
                }
            if (frozen[Magic.Length] != Version)
            {
                failure = LegacyCampaignOriginEvidenceFailure.UnsupportedVersion;
                return false;
            }
            int payloadLength = frozen.Length - ChecksumBytes;
            byte[] expectedChecksum = LegacySlotEvidence.Sha256(
                Slice(frozen, 0, payloadLength));
            int difference = 0;
            for (int index = 0; index < ChecksumBytes; index++)
                difference |= expectedChecksum[index] ^ frozen[payloadLength + index];
            if (difference != 0)
            {
                failure = LegacyCampaignOriginEvidenceFailure.InvalidChecksum;
                return false;
            }
            try
            {
                using (var stream = new MemoryStream(frozen, 0, payloadLength, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (reader.ReadBytes(Magic.Length).Length != Magic.Length ||
                        reader.ReadByte() != Version) return false;
                    byte[] campaignBytes = ReadExact(reader, 16);
                    byte[] claimSha256 = ReadExact(reader, DigestBytes);
                    ulong hostSteamId = reader.ReadUInt64();
                    byte[] datSha256 = ReadExact(reader, DigestBytes);
                    byte[] infoSha256 = ReadExact(reader, DigestBytes);
                    int worldSeed = reader.ReadInt32();
                    Guid operationId = new Guid(ReadExact(reader, 16));
                    Guid stageId = new Guid(ReadExact(reader, 16));
                    if (!CampaignLineageCodec.TryDecodeReference(
                            ReadExact(reader, CampaignLineageCodec.ReferenceSize),
                            out CampaignRevisionReference first, out _) ||
                        !CampaignLineageCodec.TryDecodeReference(
                            ReadExact(reader, CampaignLineageCodec.ReferenceSize),
                            out CampaignRevisionReference second, out _)) return false;
                    int rosterCount = reader.ReadByte();
                    if (rosterCount < 1 || rosterCount > MaximumRosterCount ||
                        (long)stream.Position + (long)rosterCount * 8 != payloadLength)
                    {
                        failure = LegacyCampaignOriginEvidenceFailure.InvalidRoster;
                        return false;
                    }
                    var members = new ulong[rosterCount];
                    for (int index = 0; index < members.Length; index++)
                    {
                        members[index] = reader.ReadUInt64();
                        if (members[index] == 0UL ||
                            (index > 0 && members[index] <= members[index - 1]))
                        {
                            failure = LegacyCampaignOriginEvidenceFailure.InvalidRoster;
                            return false;
                        }
                    }
                    if (stream.Position != payloadLength) return false;
                    LegacyRoster roster = LegacyRoster.FromUnsorted(members);
                    if (!TryCreate(new Guid(campaignBytes), claimSha256, hostSteamId,
                            datSha256, infoSha256, worldSeed, operationId, stageId,
                            roster, first, second, out LegacyCampaignOriginEvidence decoded,
                            out failure)) return false;
                    if (!TryEncode(decoded, out byte[] canonical) ||
                        !LegacyConversionRecordBytes.SameBytes(frozen, canonical))
                    {
                        evidence = null;
                        failure = LegacyCampaignOriginEvidenceFailure.NonCanonical;
                        return false;
                    }
                    evidence = decoded;
                    failure = LegacyCampaignOriginEvidenceFailure.None;
                    return true;
                }
            }
            catch (Exception)
            {
                evidence = null;
                failure = LegacyCampaignOriginEvidenceFailure.Malformed;
                return false;
            }
        }

        private static byte[] ReadExact(BinaryReader reader, int count)
        {
            byte[] value = reader.ReadBytes(count);
            if (value == null || value.Length != count) throw new EndOfStreamException();
            return value;
        }

        private static byte[] Slice(byte[] source, int offset, int count)
        {
            var copy = new byte[count];
            Buffer.BlockCopy(source, offset, copy, 0, count);
            return copy;
        }

        private static bool IsDigest(byte[] value)
            => value != null && value.Length == DigestBytes;
    }
}
