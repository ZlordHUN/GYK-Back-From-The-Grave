using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical fixed-size framing for lineage metadata and external manifest
    /// references. A lineage carries no current-manifest digest, so a future
    /// manifest can embed it without creating a self-referential hash. Parsing
    /// proves structural validity only, never persistence, custody or authority.
    /// </summary>
    public static class CampaignLineageCodec
    {
        public const byte Version = 1;
        public const int ReferenceSize = 61;
        public const int LineageHeaderSize = 30;
        public const int ParentBodySize = 56;
        public const int MaxLineageSize = LineageHeaderSize + ParentBodySize;

        public static bool TryEncodeReference(
            CampaignRevisionReference reference, out byte[] payload,
            out CampaignLineageFailure failure)
        {
            payload = null;
            if (reference == null)
            {
                failure = CampaignLineageFailure.MissingReference;
                return false;
            }
            try
            {
                if (!CampaignRevisionReference.TryCreate(reference.CampaignId,
                        reference.Revision, reference.GetManifestHash(),
                        out CampaignRevisionReference candidate, out failure))
                    return false;
                var encoded = new byte[ReferenceSize];
                encoded[0] = (byte)'G';
                encoded[1] = (byte)'K';
                encoded[2] = (byte)'C';
                encoded[3] = (byte)'R';
                encoded[4] = Version;
                int offset = 5;
                WriteReferenceBody(encoded, ref offset, candidate);
                if (offset != encoded.Length)
                {
                    failure = CampaignLineageFailure.MalformedPayload;
                    return false;
                }
                payload = encoded;
                failure = CampaignLineageFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CampaignLineageFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryDecodeReference(
            byte[] payload, out CampaignRevisionReference reference,
            out CampaignLineageFailure failure)
        {
            reference = null;
            if (!ValidateReferenceFrame(payload, out failure))
                return false;
            try
            {
                // Size and framing are bounded before this allocation. Validate
                // the frozen frame again in case the caller edited its buffer
                // during capture; every subsequent read uses only that copy.
                byte[] candidate = (byte[])payload.Clone();
                if (!ValidateReferenceFrame(candidate, out failure))
                    return false;
                int offset = 5;
                return ReadReferenceBody(candidate, ref offset, out reference, out failure);
            }
            catch (Exception)
            {
                reference = null;
                failure = CampaignLineageFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryEncode(
            CampaignLineage lineage, out byte[] payload,
            out CampaignLineageFailure failure)
        {
            payload = null;
            if (lineage == null)
            {
                failure = CampaignLineageFailure.MalformedPayload;
                return false;
            }
            try
            {
                if (!CampaignLineage.TryCreate(lineage.CampaignId, lineage.Revision,
                        lineage.Kind, lineage.Parent, out CampaignLineage candidate, out failure))
                    return false;
                int size = candidate.Kind == CampaignLineageKind.NewCampaign
                    ? LineageHeaderSize : MaxLineageSize;
                var encoded = new byte[size];
                encoded[0] = (byte)'G';
                encoded[1] = (byte)'K';
                encoded[2] = (byte)'C';
                encoded[3] = (byte)'L';
                encoded[4] = Version;
                encoded[5] = (byte)candidate.Kind;
                int offset = 6;
                WriteGuid(encoded, ref offset, candidate.CampaignId);
                WriteUInt64(encoded, ref offset, candidate.Revision);
                if (candidate.Parent != null)
                    WriteReferenceBody(encoded, ref offset, candidate.Parent);
                if (offset != encoded.Length)
                {
                    failure = CampaignLineageFailure.MalformedPayload;
                    return false;
                }
                payload = encoded;
                failure = CampaignLineageFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CampaignLineageFailure.MalformedPayload;
                return false;
            }
        }

        public static bool TryDecode(
            byte[] payload, out CampaignLineage lineage,
            out CampaignLineageFailure failure)
        {
            lineage = null;
            if (!ValidateLineageFrame(payload, out _, out failure))
                return false;
            try
            {
                byte[] candidate = (byte[])payload.Clone();
                if (!ValidateLineageFrame(candidate, out CampaignLineageKind kind, out failure))
                    return false;
                int offset = 6;
                Guid campaignId = ReadGuid(candidate, ref offset);
                ulong revision = ReadUInt64(candidate, ref offset);
                CampaignRevisionReference parent = null;
                if (kind != CampaignLineageKind.NewCampaign &&
                    !ReadReferenceBody(candidate, ref offset, out parent, out failure))
                    return false;
                return CampaignLineage.TryCreate(campaignId, revision, kind, parent,
                    out lineage, out failure);
            }
            catch (Exception)
            {
                lineage = null;
                failure = CampaignLineageFailure.MalformedPayload;
                return false;
            }
        }

        private static bool ValidateReferenceFrame(
            byte[] payload, out CampaignLineageFailure failure)
        {
            failure = CampaignLineageFailure.MalformedPayload;
            if (payload == null || payload.Length < 5 ||
                payload[0] != (byte)'G' || payload[1] != (byte)'K' ||
                payload[2] != (byte)'C' || payload[3] != (byte)'R')
                return false;
            if (payload[4] != Version)
            {
                failure = CampaignLineageFailure.UnsupportedVersion;
                return false;
            }
            if (payload.Length < ReferenceSize)
                return false;
            if (payload.Length > ReferenceSize)
            {
                failure = CampaignLineageFailure.TrailingData;
                return false;
            }
            failure = CampaignLineageFailure.None;
            return true;
        }

        private static bool ValidateLineageFrame(
            byte[] payload, out CampaignLineageKind kind,
            out CampaignLineageFailure failure)
        {
            kind = CampaignLineageKind.NewCampaign;
            failure = CampaignLineageFailure.MalformedPayload;
            if (payload == null || payload.Length < 6 ||
                payload[0] != (byte)'G' || payload[1] != (byte)'K' ||
                payload[2] != (byte)'C' || payload[3] != (byte)'L')
                return false;
            if (payload[4] != Version)
            {
                failure = CampaignLineageFailure.UnsupportedVersion;
                return false;
            }
            if (payload[5] > (byte)CampaignLineageKind.Fork)
            {
                failure = CampaignLineageFailure.InvalidKind;
                return false;
            }
            kind = (CampaignLineageKind)payload[5];
            int expectedLength = kind == CampaignLineageKind.NewCampaign
                ? LineageHeaderSize : MaxLineageSize;
            if (payload.Length < expectedLength)
                return false;
            if (payload.Length > expectedLength)
            {
                failure = CampaignLineageFailure.TrailingData;
                return false;
            }
            failure = CampaignLineageFailure.None;
            return true;
        }

        private static void WriteReferenceBody(
            byte[] payload, ref int offset, CampaignRevisionReference reference)
        {
            WriteGuid(payload, ref offset, reference.CampaignId);
            WriteUInt64(payload, ref offset, reference.Revision);
            byte[] hash = reference.GetManifestHash();
            Buffer.BlockCopy(hash, 0, payload, offset, 32);
            offset += 32;
        }

        private static bool ReadReferenceBody(
            byte[] payload, ref int offset, out CampaignRevisionReference reference,
            out CampaignLineageFailure failure)
        {
            Guid campaignId = ReadGuid(payload, ref offset);
            ulong revision = ReadUInt64(payload, ref offset);
            var hash = new byte[32];
            Buffer.BlockCopy(payload, offset, hash, 0, hash.Length);
            offset += hash.Length;
            return CampaignRevisionReference.TryCreate(campaignId, revision, hash,
                out reference, out failure);
        }

        private static void WriteGuid(byte[] payload, ref int offset, Guid value)
        {
            // Guid.ToByteArray uses little-endian order for its first three
            // fields. The wire uses RFC 4122 order instead of that CLR layout.
            byte[] bytes = value.ToByteArray();
            payload[offset++] = bytes[3];
            payload[offset++] = bytes[2];
            payload[offset++] = bytes[1];
            payload[offset++] = bytes[0];
            payload[offset++] = bytes[5];
            payload[offset++] = bytes[4];
            payload[offset++] = bytes[7];
            payload[offset++] = bytes[6];
            for (int index = 8; index < 16; index++)
                payload[offset++] = bytes[index];
        }

        private static Guid ReadGuid(byte[] payload, ref int offset)
        {
            var bytes = new byte[16];
            bytes[3] = payload[offset++];
            bytes[2] = payload[offset++];
            bytes[1] = payload[offset++];
            bytes[0] = payload[offset++];
            bytes[5] = payload[offset++];
            bytes[4] = payload[offset++];
            bytes[7] = payload[offset++];
            bytes[6] = payload[offset++];
            for (int index = 8; index < 16; index++)
                bytes[index] = payload[offset++];
            return new Guid(bytes);
        }

        private static void WriteUInt64(byte[] payload, ref int offset, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                payload[offset++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] payload, ref int offset)
        {
            ulong value = 0;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)payload[offset++] << shift;
            return value;
        }
    }
}
