using System.Globalization;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Reversible, eight-character sharing codes for standard public Steam lobbies.
    /// This is an address encoding, not a password or a lobby-discovery service.
    /// </summary>
    public static class SteamLobbyCode
    {
        private const ulong StandardLobbyHeader = 0x0186000000000000UL;
        private const ulong HeaderMask = 0xffffffff00000000UL;
        private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        public static string Format(CSteamID lobbyId)
        {
            if (!SteamLobbyJoinTarget.IsLobbyId(lobbyId))
                return string.Empty;

            // IsLobby only checks one instance flag. Never discard other instance
            // bits: unusual/future lobby layouts must keep their full numeric ID.
            if ((lobbyId.m_SteamID & HeaderMask) != StandardLobbyHeader)
                return lobbyId.m_SteamID.ToString(CultureInfo.InvariantCulture);

            uint account = (uint)(lobbyId.m_SteamID & uint.MaxValue);
            var code = new char[8];
            code[0] = 'G'; // Distinguishes even all-numeric payloads from legacy IDs.
            for (int index = 7; index > 0; index--)
            {
                code[index] = Alphabet[(int)(account & 31)];
                account >>= 5;
            }
            return new string(code);
        }

        public static bool TryParse(string text, out CSteamID lobbyId)
        {
            lobbyId = CSteamID.Nil;
            if (string.IsNullOrEmpty(text) || text.Length > 64)
                return false;

            string code = text.Trim();
            if (code.Length != 8 && code.Length != 9)
                return false;
            if (code[0] != 'G' && code[0] != 'g')
                return false;

            int start = 1;
            if (code.Length == 9)
            {
                if (code[1] != '-')
                    return false;
                start = 2;
            }

            uint account = 0;
            for (int index = start; index < code.Length; index++)
            {
                char character = code[index];
                if (character >= 'a' && character <= 'z')
                    character = (char)(character - 'a' + 'A');
                // Accept the common handwriting/typing ambiguities without
                // emitting ambiguous letters in the displayed code.
                if (character == 'O') character = '0';
                if (character == 'I' || character == 'L') character = '1';
                int digit = Alphabet.IndexOf(character);
                // Seven base32 digits have 35 bits; the account has only 32.
                if (digit < 0 || (index == start && digit > 3))
                    return false;
                account = (account << 5) | (uint)digit;
            }
            if (account == 0)
                return false;

            var candidate = new CSteamID(StandardLobbyHeader | account);
            if (!SteamLobbyJoinTarget.IsLobbyId(candidate))
                return false;
            lobbyId = candidate;
            return true;
        }
    }
}
