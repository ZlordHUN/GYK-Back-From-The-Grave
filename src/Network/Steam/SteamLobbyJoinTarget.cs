using System.Globalization;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Parses a shared lobby code or numeric ID, never a player ID or connect token.</summary>
    public static class SteamLobbyJoinTarget
    {
        public static bool TryParseLobbyId(string text, out CSteamID lobbyId)
        {
            if (SteamLobbyCode.TryParse(text, out lobbyId))
                return true;
            lobbyId = CSteamID.Nil;
            if (string.IsNullOrEmpty(text) || text.Length > 64)
                return false;

            string value = text.Trim();
            if (value.Length == 0 || value.Length > 20)
                return false;
            for (int i = 0; i < value.Length; i++)
                if (value[i] < '0' || value[i] > '9')
                    return false;

            if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong raw))
                return false;
            CSteamID candidate = new CSteamID(raw);
            if (!IsLobbyId(candidate))
                return false;

            lobbyId = candidate;
            return true;
        }

        public static bool IsLobbyId(CSteamID id)
        {
            return id.IsValid() && id.IsLobby() &&
                   id.GetEUniverse() == EUniverse.k_EUniversePublic &&
                   (id.m_SteamID & uint.MaxValue) != 0;
        }
    }
}
