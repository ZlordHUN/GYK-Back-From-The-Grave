using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision 114 wire frame, opcode 137 (protocol 66, unreleased). The host sends one frame for each platform
    // achievement its own game unlocks, to every admitted member, and one or more frames of its unlocked ids to a
    // member when that member is admitted. A member plays each id on its own platform account. The sender is not in
    // the body: it is the authenticated transport sender, and a member accepts the frame only from the session's host.
    // Frames are built only by Encode and read only by TryDecode, which apply the same rules.
    //
    // Layout, little endian: version u8 (1), session epoch u64 (never zero), count u8 (1 to MaxIdsPerFrame), then
    // count ids, each a length u8 (1 to MaxIdBytes) and that many printable ASCII bytes with no space. Nothing
    // follows the last id.
    internal static class AchievementRelayFrame
    {
        internal const byte Version = 1;
        internal const int MaxIdBytes = 64;
        internal const int MaxIdsPerFrame = 16;
        internal const int FixedPrefixBytes = 1 + 8 + 1;
        internal const int MaxBodyBytes = FixedPrefixBytes + MaxIdsPerFrame * (1 + MaxIdBytes);

        /// <summary>Why a body was refused. Values are pinned: appended, never renumbered.</summary>
        internal enum Fault : byte
        {
            None = 0,
            WrongLength = 1,
            UnsupportedVersion = 2,
            ZeroEpoch = 3,
            BadCount = 4,
            BadId = 5,
            Truncated = 6
        }

        /// <summary>One valid frame. Immutable.</summary>
        internal sealed class Frame
        {
            internal Frame(ulong sessionEpoch, string[] ids)
            {
                SessionEpoch = sessionEpoch;
                Ids = ids;
            }

            internal ulong SessionEpoch { get; }
            internal string[] Ids { get; }
        }

        /// <summary>True when an id is one this frame may carry: 1 to MaxIdBytes printable ASCII bytes, no space.</summary>
        internal static bool IsValidId(string id)
        {
            if (id == null || id.Length < 1 || id.Length > MaxIdBytes)
                return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                if (c < 0x21 || c > 0x7E)
                    return false;
            }
            return true;
        }

        /// <summary>Builds the body, or null when any field is outside the rules above (the sender then sends nothing).</summary>
        internal static byte[] Encode(ulong sessionEpoch, IList<string> ids)
        {
            if (sessionEpoch == 0UL || ids == null || ids.Count < 1 || ids.Count > MaxIdsPerFrame)
                return null;

            int size = FixedPrefixBytes;
            for (int i = 0; i < ids.Count; i++)
            {
                if (!IsValidId(ids[i]))
                    return null;
                size += 1 + ids[i].Length;
            }

            byte[] body = new byte[size];
            body[0] = Version;
            WriteU64(body, 1, sessionEpoch);
            body[9] = (byte)ids.Count;
            int at = FixedPrefixBytes;
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i];
                body[at] = (byte)id.Length;
                at++;
                for (int j = 0; j < id.Length; j++)
                    body[at + j] = (byte)id[j];
                at += id.Length;
            }

            return body;
        }

        /// <summary>Reads one body. Any rule that fails refuses the whole frame, so no caller holds a half-checked list.</summary>
        internal static bool TryDecode(byte[] body, out Frame frame, out Fault fault)
        {
            frame = null;
            fault = Fault.None;
            if (body == null || body.Length < FixedPrefixBytes || body.Length > MaxBodyBytes)
            {
                fault = Fault.WrongLength;
                return false;
            }

            if (body[0] != Version)
            {
                fault = Fault.UnsupportedVersion;
                return false;
            }

            ulong epoch = ReadU64(body, 1);
            if (epoch == 0UL)
            {
                fault = Fault.ZeroEpoch;
                return false;
            }

            int count = body[9];
            if (count < 1 || count > MaxIdsPerFrame)
            {
                fault = Fault.BadCount;
                return false;
            }

            var ids = new string[count];
            int at = FixedPrefixBytes;
            for (int i = 0; i < count; i++)
            {
                if (at >= body.Length)
                {
                    fault = Fault.Truncated;
                    return false;
                }

                int length = body[at];
                at++;
                if (length < 1 || length > MaxIdBytes)
                {
                    fault = Fault.BadId;
                    return false;
                }

                if (at + length > body.Length)
                {
                    fault = Fault.Truncated;
                    return false;
                }

                var chars = new char[length];
                for (int j = 0; j < length; j++)
                    chars[j] = (char)body[at + j];
                string id = new string(chars);
                if (!IsValidId(id))
                {
                    fault = Fault.BadId;
                    return false;
                }

                ids[i] = id;
                at += length;
            }

            if (at != body.Length)
            {
                fault = Fault.WrongLength;
                return false;
            }

            frame = new Frame(epoch, ids);
            return true;
        }

        private static void WriteU64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadU64(byte[] buffer, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)buffer[offset + i] << (8 * i);
            return value;
        }
    }
}
