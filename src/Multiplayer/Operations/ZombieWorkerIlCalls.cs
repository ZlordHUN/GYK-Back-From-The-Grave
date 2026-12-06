using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Reads the call and callvirt tokens out of a method body's IL bytes (notes FI, FQ; decision 111). The member's hold
    /// finds the four native expression bodies by the WorldMap calls they make, and this reader lists those calls. It skips
    /// every other instruction by its operand size, so an operand byte that happens to equal 0x28 is never read as a call.
    /// A body with an unknown or truncated instruction gives no list: the caller then treats the body as unreadable.
    /// </summary>
    internal static class ZombieWorkerIlCalls
    {
        private const byte CallOpcode = 0x28;
        private const byte CallvirtOpcode = 0x6F;
        private const byte SwitchOpcode = 0x45;
        private const byte PrefixFE = 0xFE;

        /// <summary>The metadata tokens of every call and callvirt in the body, in order. Null when the bytes are malformed.</summary>
        public static List<int> CallTokens(byte[] il)
        {
            if (il == null)
                return null;

            var tokens = new List<int>();
            int at = 0;
            while (at < il.Length)
            {
                byte op = il[at];
                if (op == PrefixFE)
                {
                    if (at + 1 >= il.Length)
                        return null;
                    int size2 = TwoByteOperandSize(il[at + 1]);
                    if (size2 < 0 || at + 2 + size2 > il.Length)
                        return null;
                    at += 2 + size2;
                    continue;
                }

                if (op == CallOpcode || op == CallvirtOpcode)
                {
                    if (at + 5 > il.Length)
                        return null;
                    tokens.Add(BitConverter.ToInt32(il, at + 1));
                    at += 5;
                    continue;
                }

                if (op == SwitchOpcode)
                {
                    if (at + 5 > il.Length)
                        return null;
                    uint count = BitConverter.ToUInt32(il, at + 1);
                    long next = at + 5 + 4L * count;
                    if (next > il.Length)
                        return null;
                    at = (int)next;
                    continue;
                }

                int size = SingleByteOperandSize(op);
                if (size < 0 || at + 1 + size > il.Length)
                    return null;
                at += 1 + size;
            }

            return tokens;
        }

        /// <summary>The operand bytes of a one-byte opcode (ECMA-335 III, opcode table). -1 for an opcode this reader does not know.</summary>
        private static int SingleByteOperandSize(byte op)
        {
            if (op == 0x0E || op == 0x0F || op == 0x10 || op == 0x11 || op == 0x12 || op == 0x13 || op == 0x1F ||
                (op >= 0x2B && op <= 0x37) || op == 0xDE)
                return 1;
            if (op == 0x20 || op == 0x22 || (op >= 0x27 && op <= 0x29) || (op >= 0x38 && op <= 0x44) ||
                (op >= 0x70 && op <= 0x75) || op == 0x79 || (op >= 0x7B && op <= 0x81) || op == 0x8C || op == 0x8D ||
                op == 0x8F || op == 0xA3 || op == 0xA4 || op == 0xA5 || op == 0xC2 || op == 0xC6 || op == 0xD0 ||
                op == 0xDD)
                return 4;
            if (op == 0x21 || op == 0x23)
                return 8;
            return 0;
        }

        /// <summary>The operand bytes of a two-byte (0xFE-prefixed) opcode. -1 for an unknown one.</summary>
        private static int TwoByteOperandSize(byte op)
        {
            switch (op)
            {
                case 0x09:
                case 0x0A:
                case 0x0B:
                case 0x0C:
                case 0x0D:
                case 0x0E:
                    return 2;
                case 0x06:
                case 0x07:
                case 0x15:
                case 0x16:
                case 0x1C:
                    return 4;
                case 0x12:
                    return 1;
                default:
                    return 0;
            }
        }
    }
}
