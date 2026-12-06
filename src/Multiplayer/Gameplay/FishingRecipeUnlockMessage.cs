using System;
using System.Globalization;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>A narrow, session-bound request for one native fish recipe and its t_ counterpart.</summary>
    internal sealed class FishingRecipeUnlockMessage
    {
        public const string Prefix = "craft-fish-v1:";
        public const int MaxPayloadBytes = 1024;
        public const int MaxIdentifierLength = 128;

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong ActorSteamId { get; }
        public string FishId { get; }
        public string CraftId { get; }

        private FishingRecipeUnlockMessage(ulong lobby, ulong host, ulong epoch, ulong actor, string fish, string craft)
        { LobbyId = lobby; HostSteamId = host; Epoch = epoch; ActorSteamId = actor; FishId = fish; CraftId = craft; }

        internal static bool EnsureRecordTypeCoverage() =>
            FishingRecipeUnlockWireProtocolVocabulary.EnsureAllCoverage();

        internal static bool IsValidRequest(ulong lobby, ulong host, ulong epoch, ulong actor,
            string fishId, string craftId) =>
            lobby != 0 && host != 0 && epoch != 0 && actor != 0 && actor != host &&
            ValidIdentifier(fishId) && ValidIdentifier(craftId);

        public static bool TryEncode(ulong lobby, ulong host, ulong epoch, ulong actor,
            string fishId, string craftId, out byte[] payload)
        {
            payload = null;
            if (!EnsureRecordTypeCoverage() || !IsValidRequest(lobby, host, epoch, actor, fishId, craftId)) return false;
            string text = Prefix + Number(lobby) + "|" + Number(host) + "|" + Number(epoch) + "|" +
                Number(actor) + "|" + fishId + "|" + craftId + "|";
            if (text.Length > MaxPayloadBytes) return false;
            payload = Encoding.ASCII.GetBytes(text);
            return true;
        }

        public static bool TryDecode(byte[] payload, out FishingRecipeUnlockMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || payload == null || payload.Length <= Prefix.Length || payload.Length > MaxPayloadBytes) return false;
            // No replacement characters, UTF-8 aliases, controls, whitespace or
            // trailing framing. Every identifier is opaque and case-preserving.
            for (int i = 0; i < payload.Length; i++)
                if (payload[i] < 33 || payload[i] > 126) return false;
            string text = Encoding.ASCII.GetString(payload);
            if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            string[] fields = text.Substring(Prefix.Length).Split('|');
            if (fields.Length != 7 || fields[6].Length != 0 || !TryNumber(fields[0], out ulong lobby) ||
                !TryNumber(fields[1], out ulong host) || !TryNumber(fields[2], out ulong epoch) ||
                !TryNumber(fields[3], out ulong actor) || actor == host ||
                !ValidIdentifier(fields[4]) || !ValidIdentifier(fields[5])) return false;
            message = new FishingRecipeUnlockMessage(lobby, host, epoch, actor, fields[4], fields[5]);
            return true;
        }

        private static string Number(ulong value) => value.ToString(CultureInfo.InvariantCulture);

        private static bool TryNumber(string text, out ulong value) =>
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value != 0 && string.Equals(text, Number(value), StringComparison.Ordinal);

        private static bool ValidIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxIdentifierLength) return false;
            foreach (char character in value)
                if (!((character >= 'a' && character <= 'z') || (character >= 'A' && character <= 'Z') ||
                    (character >= '0' && character <= '9') || character == '_' || character == '.' ||
                    character == ':' || character == '-')) return false;
            return true;
        }
    }
}
