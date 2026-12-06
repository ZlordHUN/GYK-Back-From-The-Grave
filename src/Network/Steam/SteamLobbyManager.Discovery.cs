using System;
using System.Collections.Generic;
using System.Globalization;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    public partial class SteamLobbyManager
    {
        private CallResult<LobbyMatchList_t> lobbySearchCallResult;
        private bool isSearching;
        private int activeSearchId;
        private LobbySearchMode activeSearchMode = LobbySearchMode.Friends;
        public bool IsSearching => isSearching;
        public event Action<LobbySearchMode, List<LobbySearchResult>> OnLobbySearchCompleted;

        public void RequestFriendLobbies() => RequestLobbies(LobbySearchMode.Friends);
        public void RequestPublicLobbies() => RequestLobbies(LobbySearchMode.Public);
        public void RequestFavoriteLobbies() => RequestLobbies(LobbySearchMode.Favorites);

        private void RequestLobbies(LobbySearchMode searchMode)
        {
            int searchId = ++activeSearchId;
            if (isSearching)
                CoopMod.Logger.LogInfo($"[LOBBY SEARCH] Superseding {activeSearchMode} search with {searchMode}");
            DisposeLobbySearchCallResult();
            isSearching = false;
            activeSearchMode = searchMode;

            if (!SteamManager.Initialized || !SteamUser.BLoggedOn())
            {
                CoopMod.Logger.LogWarning("[LOBBY SEARCH] Steam backend unavailable (Invisible does not require going Online)");
                OnLobbySearchCompleted?.Invoke(searchMode, new List<LobbySearchResult>());
                return;
            }

            isSearching = true;
            CoopMod.Logger.LogInfo($"[LOBBY SEARCH] Starting {searchMode} search using lobby metadata (independent of friend presence)");
            SteamMatchmaking.AddRequestLobbyListStringFilter("game", "Graveyard Keeper", ELobbyComparison.k_ELobbyComparisonEqual);
            if (searchMode == LobbySearchMode.Public)
                SteamMatchmaking.AddRequestLobbyListStringFilter("visibility", "Public", ELobbyComparison.k_ELobbyComparisonEqual);
            SteamMatchmaking.AddRequestLobbyListDistanceFilter(ELobbyDistanceFilter.k_ELobbyDistanceFilterWorldwide);
            SteamMatchmaking.AddRequestLobbyListFilterSlotsAvailable(1);
            SteamMatchmaking.AddRequestLobbyListResultCountFilter(SteamLobbyDiscoveryPolicy.MaximumSearchResults);

            try
            {
                SteamAPICall_t apiCall = SteamMatchmaking.RequestLobbyList();
                if (apiCall.m_SteamAPICall == 0)
                    throw new InvalidOperationException("Steam returned an invalid search request.");
                lobbySearchCallResult = CallResult<LobbyMatchList_t>.Create(
                    (result, ioFailure) => OnLobbySearchResults(searchMode, searchId, result, ioFailure));
                lobbySearchCallResult.Set(apiCall);
            }
            catch (Exception ex)
            {
                DisposeLobbySearchCallResult();
                isSearching = false;
                CoopMod.Logger.LogWarning($"[LOBBY SEARCH] Could not start search: {ex.Message}");
                OnLobbySearchCompleted?.Invoke(searchMode, new List<LobbySearchResult>());
            }
        }

        private void DisposeLobbySearchCallResult()
        {
            var retiring = lobbySearchCallResult;
            lobbySearchCallResult = null;
            retiring?.Dispose();
        }

        private void OnLobbySearchResults(
            LobbySearchMode searchMode, int searchId, LobbyMatchList_t result, bool ioFailure)
        {
            if (searchId != activeSearchId || !isSearching)
            {
                CoopMod.Logger.LogInfo($"[LOBBY SEARCH] Ignoring stale {searchMode} search result");
                return;
            }

            isSearching = false;
            DisposeLobbySearchCallResult();
            if (ioFailure)
            {
                CoopMod.Logger.LogWarning($"[LOBBY SEARCH] IO failure during {searchMode} lobby search");
                OnLobbySearchCompleted?.Invoke(searchMode, new List<LobbySearchResult>());
                return;
            }

            // Immediate friendship is relationship data, not online/persona state.
            // Favorites also needs this set so a remembered host cannot expose a
            // now-Friends-restricted listing to a nonfriend.
            var friendIDs = new HashSet<ulong>();
            if (searchMode != LobbySearchMode.Public)
            {
                int friendCount = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
                for (int i = 0; i < friendCount; i++)
                    friendIDs.Add(SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate).m_SteamID);
            }

            var results = new List<LobbySearchResult>();
            var seenLobbies = new HashSet<ulong>();
            CSteamID localSteamID = SteamUser.GetSteamID();
            int total = (int)Math.Min(result.m_nLobbiesMatching,
                (uint)SteamLobbyDiscoveryPolicy.MaximumSearchResults);
            for (int i = 0; i < total; i++)
            {
                CSteamID lobbyID = SteamMatchmaking.GetLobbyByIndex(i);
                if (!SteamLobbyJoinTarget.IsLobbyId(lobbyID) ||
                    !seenLobbies.Add(lobbyID.m_SteamID))
                    continue;

                // GetLobbyOwner is only defined for members. Search already
                // supplies lobby metadata, including the publisher used by the
                // actor-session handshake. This value is only a discovery hint:
                // JoinLobby/OnLobbyEnter still authenticate the actual owner.
                string advertisedPublisher = SteamMatchmaking.GetLobbyData(
                    lobbyID, ActorOperationSession.LobbyPublisherDataKey);
                if (!SteamLobbyDiscoveryPolicy.TryReadAdvertisedHost(advertisedPublisher,
                        out CSteamID host) || host == localSteamID)
                {
                    CoopMod.Logger.LogInfo($"[LOBBY SEARCH] Skipped {lobbyID}: invalid or local advertised host");
                    continue;
                }

                string game = SteamMatchmaking.GetLobbyData(lobbyID, "game");
                string visibility = SteamMatchmaking.GetLobbyData(lobbyID, "visibility");
                if (!string.Equals(game, "Graveyard Keeper", StringComparison.Ordinal) ||
                    !SteamLobbyDiscoveryPolicy.IsVisible(searchMode, visibility,
                        friendIDs.Contains(host.m_SteamID)))
                    continue;

                int maxPlayers = SteamMatchmaking.GetLobbyMemberLimit(lobbyID);
                int currentPlayers = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
                if (maxPlayers <= 0)
                    int.TryParse(SteamMatchmaking.GetLobbyData(lobbyID, "max_players"),
                        NumberStyles.None, CultureInfo.InvariantCulture, out maxPlayers);
                if (!SteamLobbyDiscoveryPolicy.HasOpenSlot(currentPlayers, maxPlayers))
                    continue;

                string hostName = SteamMatchmaking.GetLobbyData(lobbyID, "host_name");
                if (string.IsNullOrEmpty(hostName))
                    hostName = $"Host {host.m_SteamID % 10000}";
                string status = SteamMatchmaking.GetLobbyData(lobbyID, "status");
                results.Add(new LobbySearchResult
                {
                    LobbyID = lobbyID,
                    HostSteamID = host,
                    HostName = hostName,
                    ModVersion = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataModVersion) ?? "",
                    ProtocolRevision = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataProtocolRevision) ?? "",
                    GameBuild = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataGameBuild) ?? "",
                    AuthorityConfig = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataAuthorityConfig) ?? "",
                    Status = string.IsNullOrEmpty(status) ? LobbyStatusInLobby : status,
                    Visibility = visibility,
                    CurrentPlayers = currentPlayers,
                    MaxPlayers = maxPlayers,
                    DLCRequirements = SteamMatchmaking.GetLobbyData(lobbyID, LobbyDataDLC) ?? ""
                });
            }

            CoopMod.Logger.LogInfo($"[LOBBY SEARCH] Search complete: {results.Count} {searchMode} lobbies from {result.m_nLobbiesMatching} returned; advertised hosts are not admission authority");
            OnLobbySearchCompleted?.Invoke(searchMode, results);
        }
    }
}
