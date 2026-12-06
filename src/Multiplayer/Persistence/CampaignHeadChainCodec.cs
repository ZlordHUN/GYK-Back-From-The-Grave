using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical version-1 framing for a retained head chain and for one
    /// character record's lineage. Independent of the checkpoint manifest codec,
    /// the live multiplayer protocol and the joiner profile format: it is a
    /// storage record, not a gameplay message.
    /// <para>
    /// Readers enforce exact size, magic, version, transition and structural
    /// semantics. Truncation, extra bytes, unknown values, zero identifiers,
    /// zero revisions and zero digests fail without producing a record. Input is
    /// frozen before parsing and writers return detached bytes.
    /// </para>
    /// </summary>
    public static class CampaignHeadChainCodec
    {
        private const int Version = 1;

        private static readonly byte[] ChainMagic = { 0x47, 0x4B, 0x43, 0x48 }; // GKCH
        private static readonly byte[] LineageMagic = { 0x47, 0x4B, 0x43, 0x50 }; // GKCP

        private const int HeaderBytes = 9;   // magic + version + link count
        private const int LinkHeadBytes = 56; // GUID + revision + digest
        private const int LinkFixedBytes = 58; // transition + head + parent-present
        private const int LineageBytes = 109; // magic + version + 104 payload
        public const int MaximumChainBytes = HeaderBytes + CampaignHeadChain.MaximumLinks *
            (LinkFixedBytes + LinkHeadBytes);

        /// <summary>Exact encoded size of one character record lineage.</summary>
        public const int EncodedLineageBytes = LineageBytes;

        public static bool TryEncode(CampaignHeadChain chain, out byte[] bytes,
            out CampaignHeadFailure failure)
        {
            bytes = null;
            if (chain == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return false;
            }
            if (chain.Count == 0 || chain.Count > CampaignHeadChain.MaximumLinks)
            {
                failure = CampaignHeadFailure.ChainTooLong;
                return false;
            }

            int length = HeaderBytes;
            for (int i = 0; i < chain.Count; i++)
                length += LinkFixedBytes + (chain.GetLink(i).Parent == null ? 0 : LinkHeadBytes);

            var buffer = new byte[length];
            int offset = 0;
            Buffer.BlockCopy(ChainMagic, 0, buffer, offset, ChainMagic.Length);
            offset += ChainMagic.Length;
            buffer[offset++] = Version;
            WriteInt32(buffer, ref offset, chain.Count);
            for (int i = 0; i < chain.Count; i++)
            {
                CampaignHeadLink link = chain.GetLink(i);
                buffer[offset++] = (byte)link.Transition;
                WriteHead(buffer, ref offset, link.Head);
                if (link.Parent == null)
                {
                    buffer[offset++] = 0;
                }
                else
                {
                    buffer[offset++] = 1;
                    WriteHead(buffer, ref offset, link.Parent);
                }
            }

            bytes = buffer;
            failure = CampaignHeadFailure.None;
            return true;
        }

        public static bool TryDecode(byte[] bytes, out CampaignHeadChain chain,
            out CampaignHeadFailure failure)
        {
            chain = null;
            failure = CampaignHeadFailure.MalformedPayload;
            if (bytes == null || bytes.Length < HeaderBytes)
                return false;
            if (bytes.Length > MaximumChainBytes)
            {
                failure = CampaignHeadFailure.ChainTooLong;
                return false;
            }

            byte[] frozen = (byte[])bytes.Clone();
            int offset = 0;
            if (!Matches(frozen, ref offset, ChainMagic))
                return false;
            if (frozen[offset++] != Version)
            {
                failure = CampaignHeadFailure.UnsupportedVersion;
                return false;
            }

            int count = ReadInt32(frozen, ref offset);
            if (count <= 0 || count > CampaignHeadChain.MaximumLinks)
            {
                failure = CampaignHeadFailure.ChainTooLong;
                return false;
            }

            var links = new List<CampaignHeadLink>(count);
            for (int i = 0; i < count; i++)
            {
                failure = CampaignHeadFailure.MalformedPayload;
                if (offset >= frozen.Length)
                    return false;
                var transition = (CampaignLineageKind)frozen[offset++];
                if (!TryReadHead(frozen, ref offset, out CampaignHeadReference head))
                    return false;
                if (offset >= frozen.Length)
                    return false;
                byte parentPresent = frozen[offset++];
                CampaignHeadReference parent = null;
                if (parentPresent == 1)
                {
                    if (!TryReadHead(frozen, ref offset, out parent))
                        return false;
                }
                else if (parentPresent != 0)
                {
                    return false;
                }

                if (!CampaignHeadLink.TryCreate(head, transition, parent, out CampaignHeadLink link,
                        out failure))
                    return false;
                links.Add(link);
            }

            if (offset != frozen.Length)
            {
                failure = CampaignHeadFailure.TrailingData;
                return false;
            }

            return CampaignHeadChain.TryCreate(links, out chain, out failure);
        }

        public static bool TryEncodeLineage(CharacterRecordLineage lineage, out byte[] bytes,
            out CampaignHeadFailure failure)
        {
            bytes = null;
            if (lineage == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return false;
            }

            var buffer = new byte[LineageBytes];
            int offset = 0;
            Buffer.BlockCopy(LineageMagic, 0, buffer, offset, LineageMagic.Length);
            offset += LineageMagic.Length;
            buffer[offset++] = Version;
            WriteHead(buffer, ref offset, lineage.Head);
            WriteUInt64(buffer, ref offset, lineage.SteamId);
            WriteUInt64(buffer, ref offset, lineage.CharacterRevision);
            byte[] digest = lineage.GetCharacterDigest();
            Buffer.BlockCopy(digest, 0, buffer, offset, digest.Length);
            offset += digest.Length;

            bytes = buffer;
            failure = CampaignHeadFailure.None;
            return true;
        }

        public static bool TryDecodeLineage(byte[] bytes, out CharacterRecordLineage lineage,
            out CampaignHeadFailure failure)
        {
            lineage = null;
            failure = CampaignHeadFailure.MalformedPayload;
            if (bytes == null || bytes.Length != LineageBytes)
                return false;

            byte[] frozen = (byte[])bytes.Clone();
            int offset = 0;
            if (!Matches(frozen, ref offset, LineageMagic))
                return false;
            if (frozen[offset++] != Version)
            {
                failure = CampaignHeadFailure.UnsupportedVersion;
                return false;
            }
            if (!TryReadHead(frozen, ref offset, out CampaignHeadReference head))
                return false;

            ulong steamId = ReadUInt64(frozen, ref offset);
            ulong characterRevision = ReadUInt64(frozen, ref offset);
            var digest = new byte[CharacterRecordLineage.DigestBytes];
            Buffer.BlockCopy(frozen, offset, digest, 0, digest.Length);
            offset += digest.Length;

            return CharacterRecordLineage.TryCreate(head, steamId, characterRevision, digest,
                out lineage, out failure);
        }

        private static void WriteHead(byte[] buffer, ref int offset, CampaignHeadReference head)
        {
            byte[] guid = head.CampaignId.ToByteArray();
            // .NET writes the first three GUID groups little-endian; store the
            // RFC 4122 network order the lineage contract already uses.
            buffer[offset++] = guid[3];
            buffer[offset++] = guid[2];
            buffer[offset++] = guid[1];
            buffer[offset++] = guid[0];
            buffer[offset++] = guid[5];
            buffer[offset++] = guid[4];
            buffer[offset++] = guid[7];
            buffer[offset++] = guid[6];
            for (int i = 8; i < 16; i++) buffer[offset++] = guid[i];
            WriteUInt64(buffer, ref offset, head.Revision);
            byte[] digest = head.GetDigest();
            Buffer.BlockCopy(digest, 0, buffer, offset, digest.Length);
            offset += digest.Length;
        }

        private static bool TryReadHead(byte[] buffer, ref int offset,
            out CampaignHeadReference head)
        {
            head = null;
            if (offset + LinkHeadBytes > buffer.Length)
                return false;

            var guid = new byte[16];
            guid[3] = buffer[offset++];
            guid[2] = buffer[offset++];
            guid[1] = buffer[offset++];
            guid[0] = buffer[offset++];
            guid[5] = buffer[offset++];
            guid[4] = buffer[offset++];
            guid[7] = buffer[offset++];
            guid[6] = buffer[offset++];
            for (int i = 8; i < 16; i++) guid[i] = buffer[offset++];

            ulong revision = ReadUInt64(buffer, ref offset);
            var digest = new byte[CampaignHeadReference.DigestBytes];
            Buffer.BlockCopy(buffer, offset, digest, 0, digest.Length);
            offset += digest.Length;

            return CampaignHeadReference.TryCreate(new Guid(guid), revision, digest, out head,
                out _);
        }

        private static bool Matches(byte[] buffer, ref int offset, byte[] magic)
        {
            if (offset + magic.Length > buffer.Length)
                return false;
            for (int i = 0; i < magic.Length; i++)
                if (buffer[offset + i] != magic[i]) return false;
            offset += magic.Length;
            return true;
        }

        private static void WriteUInt64(byte[] buffer, ref int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                buffer[offset++] = (byte)(value & 0xFF);
                value >>= 8;
            }
        }

        private static ulong ReadUInt64(byte[] buffer, ref int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++) value |= (ulong)buffer[offset++] << (8 * i);
            return value;
        }

        private static void WriteInt32(byte[] buffer, ref int offset, int value)
        {
            for (int i = 0; i < 4; i++)
            {
                buffer[offset++] = (byte)(value & 0xFF);
                value >>= 8;
            }
        }

        private static int ReadInt32(byte[] buffer, ref int offset)
        {
            int value = 0;
            for (int i = 0; i < 4; i++) value |= buffer[offset++] << (8 * i);
            return value;
        }
    }
}
