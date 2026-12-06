using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum PlayerIdentificationMessageKind : byte
    {
        /// <summary>Client to host: this character's stored palette claim.</summary>
        Claim = 0,

        /// <summary>Host to client: please report your stored claim.</summary>
        ClaimRequest = 1,

        /// <summary>Host to every admitted peer: the complete active assignment.</summary>
        Assignment = 2
    }

    /// <summary>
    /// Canonical bodies for the identification lane. Bodies never include the
    /// opcode; the transport already carries it. Every decoder requires the exact
    /// frame length and canonical ordering so a sender cannot smuggle partial or
    /// conflicting assignments. Protocol revision 34 introduced this lane;
    /// revision 35 additionally binds the installed game build.
    /// </summary>
    internal static class PlayerIdentificationColorCodec
    {
        public const int ClaimBodyBytes = 3;
        public const int ClaimRequestBodyBytes = 1;
        public const int MaxAssignmentEntries = PlayerIdentificationPalette.Capacity;
        public const int MaxAssignmentBodyBytes =
            2 + MaxAssignmentEntries * 9;

        public static byte[] EncodeClaim(bool hasColor, int colorIndex)
        {
            if (hasColor && !PlayerIdentificationPalette.IsValidIndex(colorIndex))
                throw new ArgumentOutOfRangeException(nameof(colorIndex));
            if (!hasColor && colorIndex != 0)
                throw new ArgumentOutOfRangeException(nameof(colorIndex));

            return new[]
            {
                (byte)PlayerIdentificationMessageKind.Claim,
                hasColor ? (byte)1 : (byte)0,
                (byte)(hasColor ? colorIndex : 0)
            };
        }

        public static bool TryDecodeClaim(
            byte[] body,
            out bool hasColor,
            out int colorIndex)
        {
            hasColor = false;
            colorIndex = -1;
            if (body == null || body.Length != ClaimBodyBytes ||
                body[0] != (byte)PlayerIdentificationMessageKind.Claim)
            {
                return false;
            }
            if (body[1] > 1)
                return false;
            hasColor = body[1] == 1;
            if (!hasColor)
                return body[2] == 0;

            if (!PlayerIdentificationPalette.IsValidIndex(body[2]))
                return false;
            colorIndex = body[2];
            return true;
        }

        public static byte[] EncodeClaimRequest()
        {
            return new[] { (byte)PlayerIdentificationMessageKind.ClaimRequest };
        }

        public static bool TryDecodeClaimRequest(byte[] body)
        {
            return body != null && body.Length == ClaimRequestBodyBytes &&
                body[0] == (byte)PlayerIdentificationMessageKind.ClaimRequest;
        }

        public static byte[] EncodeAssignment(
            IReadOnlyList<PlayerIdentificationCampaignEntry> entries)
        {
            if (entries == null || entries.Count < 1 ||
                entries.Count > MaxAssignmentEntries)
            {
                throw new ArgumentException("assignment size is invalid", nameof(entries));
            }

            var sorted = new List<PlayerIdentificationCampaignEntry>(entries);
            sorted.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
            var body = new byte[2 + sorted.Count * 9];
            body[0] = (byte)PlayerIdentificationMessageKind.Assignment;
            body[1] = (byte)sorted.Count;
            int position = 2;
            var seenIds = new HashSet<ulong>();
            var seenColors = new HashSet<int>();
            for (int i = 0; i < sorted.Count; i++)
            {
                PlayerIdentificationCampaignEntry entry = sorted[i];
                if (entry.SteamId == 0UL ||
                    !PlayerIdentificationPalette.IsValidIndex(entry.ColorIndex))
                {
                    throw new ArgumentException("assignment entry is invalid", nameof(entries));
                }
                if (!seenIds.Add(entry.SteamId) || !seenColors.Add(entry.ColorIndex))
                {
                    throw new ArgumentException(
                        "assignment entries must be unique", nameof(entries));
                }
                WriteUInt64(body, ref position, entry.SteamId);
                body[position++] = (byte)entry.ColorIndex;
            }
            return body;
        }

        public static bool TryDecodeAssignment(
            byte[] body,
            out PlayerIdentificationCampaignEntry[] entries,
            out string error)
        {
            entries = null;
            error = string.Empty;
            if (body == null || body.Length < 2 ||
                body.Length > MaxAssignmentBodyBytes ||
                body[0] != (byte)PlayerIdentificationMessageKind.Assignment)
            {
                error = "assignment frame is malformed";
                return false;
            }

            int count = body[1];
            if (count == 0 || count > MaxAssignmentEntries)
            {
                error = "assignment entry count is invalid";
                return false;
            }
            if (body.Length != 2 + count * 9)
            {
                error = "assignment frame length is not canonical";
                return false;
            }

            var decoded = new PlayerIdentificationCampaignEntry[count];
            var seenIds = new HashSet<ulong>();
            var seenColors = new HashSet<int>();
            int position = 2;
            ulong previousId = 0UL;
            for (int i = 0; i < count; i++)
            {
                ulong steamId = ReadUInt64(body, ref position);
                int colorIndex = body[position++];
                if (steamId == 0UL || steamId <= previousId)
                {
                    error = "assignment Steam IDs are not canonical";
                    return false;
                }
                if (!PlayerIdentificationPalette.IsValidIndex(colorIndex))
                {
                    error = "assignment color index is invalid";
                    return false;
                }
                if (!seenIds.Add(steamId))
                {
                    error = "assignment contains a duplicate Steam ID";
                    return false;
                }
                if (!seenColors.Add(colorIndex))
                {
                    error = "assignment reuses one color for two characters";
                    return false;
                }
                decoded[i] = new PlayerIdentificationCampaignEntry(
                    steamId,
                    colorIndex,
                    (uint)(i + 1));
                previousId = steamId;
            }

            entries = decoded;
            return true;
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            uint low = (uint)value;
            uint high = (uint)(value >> 32);
            buffer[position++] = (byte)low;
            buffer[position++] = (byte)(low >> 8);
            buffer[position++] = (byte)(low >> 16);
            buffer[position++] = (byte)(low >> 24);
            buffer[position++] = (byte)high;
            buffer[position++] = (byte)(high >> 8);
            buffer[position++] = (byte)(high >> 16);
            buffer[position++] = (byte)(high >> 24);
        }

        private static ulong ReadUInt64(byte[] buffer, ref int position)
        {
            ulong low = (uint)(buffer[position] |
                (buffer[position + 1] << 8) |
                (buffer[position + 2] << 16) |
                (buffer[position + 3] << 24));
            ulong high = (uint)(buffer[position + 4] |
                (buffer[position + 5] << 8) |
                (buffer[position + 6] << 16) |
                (buffer[position + 7] << 24));
            position += 8;
            return low | (high << 32);
        }
    }
}
