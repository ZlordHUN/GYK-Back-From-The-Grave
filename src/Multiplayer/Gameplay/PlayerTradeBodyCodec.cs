using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Admits body grammar before native JSON decoding or phase dispatch.
    // This supplies no item provenance, consent, escrow or settlement authority.
    internal static class PlayerTradeBodyCodec
    {
        internal static bool EnsureFieldCoverage(byte phase) =>
            phase == 6 ? PlayerTradeReadinessCodec.EnsureWireFieldCoverage() :
            PlayerTradeBodyVocabulary.HasPhase(phase) &&
                StateFieldManifest.Validate(PlayerTradeBodyVocabulary.Payload(phase)).Length == 0;

        internal static bool TryValidate(byte phase, bool fromHost, byte[] bytes, int offset, int count)
        {
            if (!EnsureFieldCoverage(phase) || bytes == null || offset < 0 || count < 0 ||
                offset > bytes.Length - count || count > PlayerTradeWireCodec.MaxFrameBytes - PlayerTradeWireCodec.HeaderBytes - 1)
                return false;
            try
            {
                using (var stream = new MemoryStream(bytes, offset, count, false))
                using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true)))
                {
                    switch (phase)
                    {
                        case 0: if (fromHost) return false; ReadRequest(reader); break;
                        case 2: if (fromHost) return false; ReadAccept(reader); break;
                        case 3: if (fromHost) return false; ReadDecline(reader); break;
                        case 1: if (!fromHost) return false; ReadInvite(reader); break;
                        case 4: if (!fromHost) return false; ReadBegin(reader); break;
                        case 5: ReadOffer(reader); break;
                        case 7: ReadCancel(reader); break;
                        case 8: if (!fromHost) return false; ReadCommit(reader); break;
                        case 9: if (fromHost) return false; ReadCommitAck(reader); break;
                        case 10: if (fromHost) return false; ReadCancelSettled(reader); break;
                        case 6:
                            byte[] ready = reader.ReadBytes(count);
                            if (fromHost ? !PlayerTradeReadinessCodec.TryDecodeState(ready, out _) :
                                !PlayerTradeReadinessCodec.TryDecodeRequest(ready, out _, out _, out _, out _, out _)) return false;
                            break;
                        default: return false;
                    }
                    return stream.Position == stream.Length && EnsureFieldCoverage(phase);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException || ex is OverflowException)
            { return false; }
        }

        private static ulong ReadId(BinaryReader reader)
        {
            ulong value = reader.ReadUInt64();
            if (value == 0) throw new InvalidDataException("Trade identity is absent.");
            return value;
        }
        private static void ReadRequest(BinaryReader reader)
        {
            ulong Invitee = ReadId(reader);
            ulong SessionId = ReadId(reader);
            byte ProtocolVersion = reader.ReadByte();
        }
        private static void ReadAccept(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            byte ProtocolVersion = reader.ReadByte();
        }
        private static void ReadDecline(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
        }
        private static byte ReadBoolean(BinaryReader reader)
        {
            byte value = reader.ReadByte();
            if (value > 1) throw new InvalidDataException("Trade boolean is not canonical.");
            return value;
        }
        private static int ReadNonnegative(BinaryReader reader)
        {
            int value = reader.ReadInt32();
            if (value < 0) throw new InvalidDataException("Negative trade value.");
            return value;
        }
        private static int ReadMoney(BinaryReader reader)
        {
            int value = ReadNonnegative(reader);
            if (value > 999999999) throw new InvalidDataException("Trade money exceeds its bound.");
            return value;
        }
        private static string ReadText(BinaryReader reader, int maxCharacters)
        {
            // BinaryWriter's canonical seven-bit UTF-8 byte length. Validate
            // before allocation; BinaryReader.ReadString alone has no field bound.
            int length = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte part = reader.ReadByte();
                if (shift == 28 && part > 7) throw new InvalidDataException("Trade string length overflow.");
                length |= (part & 127) << shift;
                if ((part & 128) == 0)
                {
                    if (shift > 0 && part == 0) throw new InvalidDataException("Noncanonical trade string length.");
                    break;
                }
            }
            if (length > maxCharacters * 3 || length > reader.BaseStream.Length - reader.BaseStream.Position)
                throw new InvalidDataException("Trade string exceeds its bound.");
            string text = new UTF8Encoding(false, true).GetString(reader.ReadBytes(length));
            if (text.Length > maxCharacters) throw new InvalidDataException("Trade text exceeds its character bound.");
            return text;
        }
        private static void ReadItems(BinaryReader reader, byte count)
        {
            if (count > 6) throw new InvalidDataException("Too many trade slots.");
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                string item = ReadText(reader, 128 * 1024);
                total += item.Length;
                if (item.Length == 0 || total > 384 * 1024) throw new InvalidDataException("Trade items exceed their bound.");
            }
        }
        private static void ReadOffer(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            int Revision = ReadNonnegative(reader);
            string Inventory = ReadText(reader, 256 * 1024);
            if (Inventory.Length == 0) throw new InvalidDataException("Trade inventory is absent.");
            byte OfferCount = reader.ReadByte();
            ReadItems(reader, OfferCount);
            int Money = ReadMoney(reader);
        }
        private static void ReadInvite(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            ulong Inviter = ReadId(reader);
        }
        private static void ReadBegin(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            ulong Partner = ReadId(reader);
            byte EnableMoneyTrading = ReadBoolean(reader);
            byte ProtocolVersion = reader.ReadByte();
        }
        private static void ReadCancel(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            string Reason = ReadText(reader, 256);
        }
        private static void ReadCommit(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
            int ExpectedRevision = ReadNonnegative(reader);
            byte OfferCount = reader.ReadByte();
            ReadItems(reader, OfferCount);
            int Money = ReadMoney(reader);
        }
        private static void ReadCommitAck(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
        }
        // Phase A WP-14: the member's settled-cancel report. It names the trade session only.
        private static void ReadCancelSettled(BinaryReader reader)
        {
            ulong SessionId = ReadId(reader);
        }
    }
}
