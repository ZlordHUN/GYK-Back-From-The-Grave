using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Wire frame, opcode 139 (protocol 66, unreleased). A cutscene's runner sends one when the scene turns the
    // runner's own player (the game's "Set Character Direction" node on the player), so each participant turns the
    // same way. The frame names the scene (the cutscene's script name), the session epoch, the runner and the turn:
    // either a direction, or a world point to face, which each participant faces from where it stands. Frames are
    // built only by Encode and read only by TryDecode, which apply the same rules, so no caller holds a half-checked
    // frame. The sender is not in the body: it is the authenticated transport sender.
    //
    // Layout, little endian: version u8 (1), session epoch u64 (never zero), runner u64 (never zero), kind u8
    // (1 direction, 2 point), x f32, y f32 (a direction is never zero), scene (length u8, then 1..64 printable
    // ASCII bytes with no space). Nothing follows the scene.
    internal static class SceneFacingFrame
    {
        internal const byte Version = 1;
        internal const int MaxTextBytes = 64;
        internal const int FixedPrefixBytes = 1 + 8 + 8 + 1 + 4 + 4;
        internal const int MaxBodyBytes = FixedPrefixBytes + 1 + MaxTextBytes;

        /// <summary>What the participant turns to. Values are pinned: appended, never renumbered.</summary>
        internal enum Kind : byte
        {
            None = 0,
            /// <summary>X and Y are a direction.</summary>
            Direction = 1,
            /// <summary>X and Y are a world point the participant faces from its own position.</summary>
            Point = 2
        }

        /// <summary>Why a body was refused. Values are pinned: appended, never renumbered.</summary>
        internal enum Fault : byte
        {
            None = 0,
            WrongLength = 1,
            UnsupportedVersion = 2,
            ZeroEpoch = 3,
            ZeroRunner = 4,
            BadKind = 5,
            NonFinite = 6,
            ZeroDirection = 7,
            BadText = 8,
            Truncated = 9
        }

        /// <summary>One valid frame. Immutable.</summary>
        internal sealed class Frame
        {
            internal Frame(ulong sessionEpoch, ulong runner, Kind kind, float x, float y, string scene)
            {
                SessionEpoch = sessionEpoch;
                Runner = runner;
                TurnKind = kind;
                X = x;
                Y = y;
                Scene = scene;
            }

            internal ulong SessionEpoch { get; }
            internal ulong Runner { get; }
            internal Kind TurnKind { get; }
            internal float X { get; }
            internal float Y { get; }
            internal string Scene { get; }
        }

        /// <summary>Builds the body, or null when any field is outside the rules above (the sender then sends nothing).</summary>
        internal static byte[] Encode(ulong sessionEpoch, ulong runner, Kind kind, float x, float y, string scene)
        {
            if (sessionEpoch == 0UL || runner == 0UL || !IsKnownKind(kind) || !IsFinite(x) || !IsFinite(y) ||
                (kind == Kind.Direction && x == 0f && y == 0f) || !IsText(scene))
            {
                return null;
            }

            int sceneBytes = scene.Length;
            var body = new byte[FixedPrefixBytes + 1 + sceneBytes];
            int at = 0;
            body[at++] = Version;
            WriteU64(body, ref at, sessionEpoch);
            WriteU64(body, ref at, runner);
            body[at++] = (byte)kind;
            WriteF32(body, ref at, x);
            WriteF32(body, ref at, y);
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
            var kind = (Kind)body[at++];
            float x = ReadF32(body, ref at);
            float y = ReadF32(body, ref at);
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

            if (!IsKnownKind(kind))
            {
                fault = Fault.BadKind;
                return false;
            }

            if (!IsFinite(x) || !IsFinite(y))
            {
                fault = Fault.NonFinite;
                return false;
            }

            if (kind == Kind.Direction && x == 0f && y == 0f)
            {
                fault = Fault.ZeroDirection;
                return false;
            }

            string scene;
            if (!TryReadText(body, ref at, out scene))
            {
                fault = at >= body.Length ? Fault.Truncated : Fault.BadText;
                return false;
            }

            if (at != body.Length)
            {
                fault = Fault.WrongLength;
                return false;
            }

            frame = new Frame(epoch, runner, kind, x, y, scene);
            fault = Fault.None;
            return true;
        }

        private static bool IsKnownKind(Kind kind)
        {
            return kind == Kind.Direction || kind == Kind.Point;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        // One to MaxTextBytes printable ASCII bytes with no space: a script name.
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
