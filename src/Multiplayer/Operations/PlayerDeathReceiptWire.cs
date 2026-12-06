using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// One ordinary death, as the victim states it before it applies the native
    /// penalty: the victim's Steam ID, the death number (the live death counter
    /// plus one), a fresh nonce, the penalty taken from the red, green and blue
    /// technology points, and the health restored after the fade. The nonce keeps
    /// two deaths with the same number apart, such as one that never finished.
    /// </summary>
    internal sealed class PlayerDeathReceipt
    {
        public PlayerDeathReceipt(
            ulong victimSteamId,
            uint deathNumber,
            ulong nonce,
            int penaltyRed,
            int penaltyGreen,
            int penaltyBlue,
            int restoredHp)
        {
            VictimSteamId = victimSteamId;
            DeathNumber = deathNumber;
            Nonce = nonce;
            PenaltyRed = penaltyRed;
            PenaltyGreen = penaltyGreen;
            PenaltyBlue = penaltyBlue;
            RestoredHp = restoredHp;
        }

        public ulong VictimSteamId { get; }
        public uint DeathNumber { get; }
        public ulong Nonce { get; }
        public int PenaltyRed { get; }
        public int PenaltyGreen { get; }
        public int PenaltyBlue { get; }
        public int RestoredHp { get; }
    }

    /// <summary>
    /// Wire form of death.penalty-receipt:v1 (owner decision 82 and the default
    /// under D10). The victim sends it on the host-command request opcode and
    /// the host answers with one committed result. The payload is 36 bytes,
    /// little endian: victim Steam ID (8), death number (4), nonce (8), red,
    /// green and blue penalty (4 each) and restored health (4). The answer is one
    /// code byte: applied, duplicate or refused.
    /// </summary>
    internal static class PlayerDeathReceiptWire
    {
        public const string Token = "death.penalty-receipt:v1";

        public const int PayloadBytes = 36;
        public const int ResultBytes = 1;

        /// <summary>The host recorded this death now.</summary>
        public const byte AppliedCode = 1;

        /// <summary>The host had already recorded this death (same victim, number and nonce).</summary>
        public const byte DuplicateCode = 2;

        /// <summary>Deterministic refusal: the record was not made. Nothing changed.</summary>
        public const byte RefusedCode = 3;

        private const string ProducerDomain = "gkcoop.host-command.player-death-receipt.v1\0";

        /// <summary>Checks the receipt's fields. Every value is in its own range; zero is never a value of an ID or a nonce.</summary>
        public static bool IsWellFormed(PlayerDeathReceipt receipt)
        {
            return receipt != null &&
                receipt.VictimSteamId != 0UL &&
                receipt.DeathNumber >= 1U && receipt.DeathNumber <= int.MaxValue &&
                receipt.Nonce != 0UL &&
                receipt.PenaltyRed >= 0 && receipt.PenaltyGreen >= 0 && receipt.PenaltyBlue >= 0 &&
                receipt.RestoredHp >= 0;
        }

        public static bool TryEncodePayload(PlayerDeathReceipt receipt, out byte[] payload)
        {
            payload = null;
            if (!IsWellFormed(receipt))
                return false;

            payload = new byte[PayloadBytes];
            int at = 0;
            WriteU64(payload, ref at, receipt.VictimSteamId);
            WriteU32(payload, ref at, receipt.DeathNumber);
            WriteU64(payload, ref at, receipt.Nonce);
            WriteU32(payload, ref at, (uint)receipt.PenaltyRed);
            WriteU32(payload, ref at, (uint)receipt.PenaltyGreen);
            WriteU32(payload, ref at, (uint)receipt.PenaltyBlue);
            WriteU32(payload, ref at, (uint)receipt.RestoredHp);
            return true;
        }

        public static bool TryDecodePayload(byte[] payload, out PlayerDeathReceipt receipt)
        {
            receipt = null;
            if (payload == null || payload.Length != PayloadBytes)
                return false;

            int at = 0;
            ulong victim = ReadU64(payload, ref at);
            uint deathNumber = ReadU32(payload, ref at);
            ulong nonce = ReadU64(payload, ref at);
            uint red = ReadU32(payload, ref at);
            uint green = ReadU32(payload, ref at);
            uint blue = ReadU32(payload, ref at);
            uint hp = ReadU32(payload, ref at);
            if (red > int.MaxValue || green > int.MaxValue || blue > int.MaxValue || hp > int.MaxValue)
                return false;

            var candidate = new PlayerDeathReceipt(victim, deathNumber, nonce,
                (int)red, (int)green, (int)blue, (int)hp);
            if (!TryEncodePayload(candidate, out byte[] again) || !SameBytes(again, payload))
                return false;

            receipt = candidate;
            return true;
        }

        public static bool TryDeriveTriggerIdentity(byte[] canonicalPayload, out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecodePayload(canonicalPayload, out PlayerDeathReceipt _))
                return false;

            byte[] domain = Encoding.ASCII.GetBytes(ProducerDomain);
            byte[] token = Encoding.ASCII.GetBytes(Token);
            var tuple = new byte[domain.Length + token.Length + 1 + canonicalPayload.Length];
            int position = 0;
            Buffer.BlockCopy(domain, 0, tuple, position, domain.Length);
            position += domain.Length;
            Buffer.BlockCopy(token, 0, tuple, position, token.Length);
            position += token.Length;
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, canonicalPayload.Length);
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);
            return ActorOperationTriggerIdentity.TryCreate(Token, digest, out expected, out ActorOperationFailure _);
        }

        public static byte[] EncodeAnswer(byte code)
        {
            return new[] { code };
        }

        public static bool TryReadAnswer(byte[] canonicalResult, out byte code)
        {
            code = 0;
            if (canonicalResult == null || canonicalResult.Length != ResultBytes)
                return false;
            if (canonicalResult[0] != AppliedCode && canonicalResult[0] != DuplicateCode && canonicalResult[0] != RefusedCode)
                return false;

            code = canonicalResult[0];
            return true;
        }

        /// <summary>
        /// A fresh nonce, never zero. It is drawn once per death and kept by the
        /// victim's outbox, so a resend carries the same nonce.
        /// </summary>
        public static bool TryCreateNonce(out ulong nonce)
        {
            nonce = 0UL;
            var bytes = new byte[8];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            {
                for (int attempt = 0; attempt < 8 && nonce == 0UL; attempt++)
                {
                    random.GetBytes(bytes);
                    nonce = BitConverter.ToUInt64(bytes, 0);
                }
            }

            return nonce != 0UL;
        }

        /// <summary>
        /// The one line the other players see. It names the player and says the
        /// player died, and it carries no penalty numbers.
        /// </summary>
        public static string DeathNoticeLine(string playerName)
        {
            string name = string.IsNullOrWhiteSpace(playerName) ? "A player" : playerName.Trim();
            return name + " has died.";
        }

        private static void WriteU64(byte[] target, ref int at, ulong value)
        {
            for (int i = 0; i < 8; i++)
                target[at + i] = (byte)(value >> (8 * i));
            at += 8;
        }

        private static void WriteU32(byte[] target, ref int at, uint value)
        {
            for (int i = 0; i < 4; i++)
                target[at + i] = (byte)(value >> (8 * i));
            at += 4;
        }

        private static ulong ReadU64(byte[] source, ref int at)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)source[at + i] << (8 * i);
            at += 8;
            return value;
        }

        private static uint ReadU32(byte[] source, ref int at)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++)
                value |= (uint)source[at + i] << (8 * i);
            at += 4;
            return value;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (left[i] != right[i])
                    return false;
            }

            return true;
        }
    }
}
