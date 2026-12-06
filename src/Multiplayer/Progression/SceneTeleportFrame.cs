using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision 87-88 wire frame, opcode 136 (protocol 66, unreleased). A cutscene's runner sends one when a story
    // cutscene teleports the runner's own player. The frame names the scene (the cutscene's script name), the session
    // epoch, the runner, the spot the runner left (origin, world units) and the teleport's destination (grid position).
    // Frames are built only by Encode and read only by TryDecode, which apply the same rules, so no caller holds a
    // half-checked frame. The sender is not in the body: it is the authenticated transport sender.
    //
    // Layout, little endian: version u8 (1), session epoch u64 (never zero), runner u64 (never zero), origin x f32,
    // origin y f32, destination x f32, destination y f32, origin zone (length u8, then 1..64 printable ASCII bytes
    // with no space), scene (length u8, then 1..64 printable ASCII bytes with no space). Nothing follows the scene.
    internal static class SceneTeleportFrame
    {
        internal const byte Version = 1;
        internal const int MaxTextBytes = 64;
        internal const int FixedPrefixBytes = 1 + 8 + 8 + 4 + 4 + 4 + 4;
        internal const int MaxBodyBytes = FixedPrefixBytes + 1 + MaxTextBytes + 1 + MaxTextBytes;

        /// <summary>Why a body was refused. Values are pinned: appended, never renumbered.</summary>
        internal enum Fault : byte
        {
            None = 0,
            WrongLength = 1,
            UnsupportedVersion = 2,
            ZeroEpoch = 3,
            ZeroRunner = 4,
            BadText = 5,
            NonFinite = 6,
            Truncated = 7
        }

        /// <summary>One valid frame. Immutable.</summary>
        internal sealed class Frame
        {
            internal Frame(ulong sessionEpoch, ulong runner, float originX, float originY, string originZone,
                string scene, float destinationX, float destinationY)
            {
                SessionEpoch = sessionEpoch;
                Runner = runner;
                OriginX = originX;
                OriginY = originY;
                OriginZone = originZone;
                Scene = scene;
                DestinationX = destinationX;
                DestinationY = destinationY;
            }

            internal ulong SessionEpoch { get; }
            internal ulong Runner { get; }
            internal float OriginX { get; }
            internal float OriginY { get; }
            internal string OriginZone { get; }
            internal string Scene { get; }
            internal float DestinationX { get; }
            internal float DestinationY { get; }
        }

        /// <summary>Builds the body, or null when any field is outside the rules above (the sender then sends nothing).</summary>
        internal static byte[] Encode(ulong sessionEpoch, ulong runner, float originX, float originY, string originZone,
            string scene, float destinationX, float destinationY)
        {
            if (sessionEpoch == 0UL || runner == 0UL || !IsFinite(originX) || !IsFinite(originY) ||
                !IsFinite(destinationX) || !IsFinite(destinationY) || !IsText(originZone) || !IsText(scene))
            {
                return null;
            }

            int zoneBytes = originZone.Length;
            int sceneBytes = scene.Length;
            var body = new byte[FixedPrefixBytes + 1 + zoneBytes + 1 + sceneBytes];
            int at = 0;
            body[at++] = Version;
            WriteU64(body, ref at, sessionEpoch);
            WriteU64(body, ref at, runner);
            WriteF32(body, ref at, originX);
            WriteF32(body, ref at, originY);
            WriteF32(body, ref at, destinationX);
            WriteF32(body, ref at, destinationY);
            body[at++] = (byte)zoneBytes;
            for (int i = 0; i < zoneBytes; i++) body[at++] = (byte)originZone[i];
            body[at++] = (byte)sceneBytes;
            for (int i = 0; i < sceneBytes; i++) body[at++] = (byte)scene[i];
            return body;
        }

        /// <summary>Reads one body. Any rule that fails refuses the whole frame before a field is used.</summary>
        internal static bool TryDecode(byte[] body, out Frame frame, out Fault fault)
        {
            frame = null;
            if (body == null || body.Length < FixedPrefixBytes + 2 || body.Length > MaxBodyBytes)
            {
                fault = Fault.WrongLength;
                return false;
            }

            if (body[0] != Version)
            {
                fault = Fault.UnsupportedVersion;
                return false;
            }

            int at = 1;
            ulong epoch = ReadU64(body, ref at);
            ulong runner = ReadU64(body, ref at);
            float originX = ReadF32(body, ref at);
            float originY = ReadF32(body, ref at);
            float destinationX = ReadF32(body, ref at);
            float destinationY = ReadF32(body, ref at);
            if (epoch == 0UL)
            {
                fault = Fault.ZeroEpoch;
                return false;
            }

            if (runner == 0UL)
            {
                fault = Fault.ZeroRunner;
                return false;
            }

            if (!IsFinite(originX) || !IsFinite(originY) || !IsFinite(destinationX) || !IsFinite(destinationY))
            {
                fault = Fault.NonFinite;
                return false;
            }

            string zone;
            string scene;
            if (!TryReadText(body, ref at, out zone) || !TryReadText(body, ref at, out scene))
            {
                fault = at >= body.Length ? Fault.Truncated : Fault.BadText;
                return false;
            }

            if (at != body.Length)
            {
                fault = Fault.WrongLength;
                return false;
            }

            frame = new Frame(epoch, runner, originX, originY, zone, scene, destinationX, destinationY);
            fault = Fault.None;
            return true;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        // One to MaxTextBytes printable ASCII bytes with no space: a zone tag or a script name.
        private static bool IsText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.Length > MaxTextBytes) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '!' || c > '~') return false;
            }

            return true;
        }

        private static bool TryReadText(byte[] body, ref int at, out string text)
        {
            text = null;
            if (at >= body.Length) return false;
            int length = body[at++];
            if (length < 1 || length > MaxTextBytes || at + length > body.Length) return false;
            var chars = new char[length];
            for (int i = 0; i < length; i++)
            {
                byte b = body[at + i];
                if (b < (byte)'!' || b > (byte)'~') return false;
                chars[i] = (char)b;
            }

            at += length;
            text = new string(chars);
            return true;
        }

        private static void WriteU64(byte[] body, ref int at, ulong value)
        {
            for (int i = 0; i < 8; i++) body[at++] = (byte)(value >> (8 * i));
        }

        private static ulong ReadU64(byte[] body, ref int at)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++) value |= (ulong)body[at++] << (8 * i);
            return value;
        }

        private static void WriteF32(byte[] body, ref int at, float value)
        {
            byte[] raw = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian) Array.Reverse(raw);
            Array.Copy(raw, 0, body, at, 4);
            at += 4;
        }

        private static float ReadF32(byte[] body, ref int at)
        {
            var raw = new byte[4];
            Array.Copy(body, at, raw, 0, 4);
            at += 4;
            if (!BitConverter.IsLittleEndian) Array.Reverse(raw);
            return BitConverter.ToSingle(raw, 0);
        }
    }
}
