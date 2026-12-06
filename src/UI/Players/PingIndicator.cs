using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.UI
{
    public class PingIndicator : MonoBehaviour
    {
        private class PeerPingState
        {
            public CSteamID SteamID;
            public int LastPingMs = -1;
            public float LastPingAt;
            public float LastRequestAt;
            public bool Pending;
            public bool Stalled;
            public bool TimedOut;
            // Sent while a world was loading (or just after): its round trip
            // measures load frames, not the connection, so it is not shown.
            public bool SentWhileLoading;
            // Measured replies and timeouts since the last summary line.
            public int SummaryCount;
            public int SummaryMin;
            public int SummaryMax;
            public long SummaryTotal;
            public int SummaryTimeouts;
        }

        // While a world loads, both games spend seconds inside single frames
        // and answer pings late. Those round trips are load time, not network
        // latency: the indicator says "loading" and ignores them, and a reply
        // to a ping sent up to this long after loading ended is ignored too.
        private const float LoadingGraceSeconds = 3f;
        private const float PingIntervalSeconds = 3f;
        private const float PeerRefreshIntervalSeconds = 1f;
        private const float PingTimeoutSeconds = 8f;
        private const float StalePingSeconds = 12f;
        private const int StalledReplyMilliseconds = 2000;
        // The label shows one sample; the log keeps a short summary per peer,
        // with whether Steam routes the connection through its relay, so a
        // slow connection can be told apart from a slow game.
        private const float SummaryIntervalSeconds = 30f;
        private const float Padding = 16f;
        private const float MinWidth = 96f;
        private const float Height = 28f;
        // While any game window or build mode is open, the game prints its key
        // hints ("[Esc] Exit" and the like) along the bottom right; the label
        // sits above that row then (live 12-04: it covered build mode's exit hint).
        private const float WindowHintRowHeight = 44f;

        private static PingIndicator _instance;
        public static PingIndicator Instance => _instance;

        private readonly Dictionary<ulong, PeerPingState> peerStates = new Dictionary<ulong, PeerPingState>();
        private readonly List<CSteamID> activePeers = new List<CSteamID>();
        private readonly List<ulong> stalePeerKeys = new List<ulong>();

        private GUIStyle labelStyle;
        private GUIStyle shadowStyle;
        private Texture2D backgroundTexture;
        private bool subscribed;
        private bool shouldDraw;
        private string displayText = "Ping: --";
        private Color displayColor = new Color(0.72f, 0.72f, 0.78f, 1f);
        private float nextPeerRefreshAt;
        private float nextPingAt;
        private bool worldLoading;
        private float loadingSettledAt;
        private float nextSummaryAt;

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }

            _instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void OnDisable()
        {
            UnsubscribeFromPingResults();
        }

        private void OnDestroy()
        {
            UnsubscribeFromPingResults();

            if (_instance == this)
                _instance = null;

            if (backgroundTexture != null)
            {
                Destroy(backgroundTexture);
                backgroundTexture = null;
            }
        }

        private void Update()
        {
            if (!SteamManager.Initialized)
            {
                ResetIndicator();
                return;
            }

            if (!IsMultiplayerActive())
            {
                ResetIndicator();
                return;
            }

            EnsureSubscribedToPingResults();

            float now = Time.realtimeSinceStartup;
            UpdateLoadingState(now);
            if (now >= nextPeerRefreshAt)
            {
                RefreshActivePeers();
                nextPeerRefreshAt = now + PeerRefreshIntervalSeconds;
            }

            SendDuePings(now);
            UpdateDisplay(now);
            LogDueSummaries(now);
        }

        private void LogDueSummaries(float now)
        {
            if (nextSummaryAt == 0f)
                nextSummaryAt = now + SummaryIntervalSeconds;
            if (now < nextSummaryAt)
                return;
            nextSummaryAt = now + SummaryIntervalSeconds;

            for (int i = 0; i < activePeers.Count; i++)
            {
                PeerPingState state;
                if (!peerStates.TryGetValue(activePeers[i].m_SteamID, out state) ||
                    (state.SummaryCount == 0 && state.SummaryTimeouts == 0))
                    continue;

                string replies = state.SummaryCount == 0
                    ? "no measured replies"
                    : $"{state.SummaryCount} replies, min {state.SummaryMin} / avg " +
                      $"{state.SummaryTotal / state.SummaryCount} / max {state.SummaryMax} ms";
                CoopMod.Logger.LogInfo(
                    $"[PING] {PeerName(state.SteamID)}: {replies}, {state.SummaryTimeouts} timed out " +
                    $"in the last {SummaryIntervalSeconds:F0} s; Steam relay: {RelayState(state.SteamID)}");
                state.SummaryCount = 0;
                state.SummaryTotal = 0;
                state.SummaryTimeouts = 0;
            }
        }

        private static string PeerName(CSteamID peer)
        {
            try { return SteamFriends.GetFriendPersonaName(peer); }
            catch (System.Exception) { return peer.m_SteamID.ToString(); }
        }

        // Steam's own view of the connection: through its relay servers, or
        // direct between the two machines.
        private static string RelayState(CSteamID peer)
        {
            try
            {
                if (!SteamNetworking.GetP2PSessionState(peer, out P2PSessionState_t session))
                    return "no session";
                return session.m_bUsingRelay != 0 ? "yes" : "no (direct)";
            }
            catch (System.Exception) { return "unknown"; }
        }

        private void UpdateLoadingState(float now)
        {
            bool loading = GameLoadSync.Instance?.IsWaitingForSync == true;
            if (loading)
            {
                // Values measured before loading say nothing about the
                // connection after it; start measuring afresh.
                if (!worldLoading)
                {
                    foreach (PeerPingState state in peerStates.Values)
                    {
                        state.LastPingMs = -1;
                        state.Stalled = false;
                        state.TimedOut = false;
                        if (state.Pending) state.SentWhileLoading = true;
                    }
                }
                loadingSettledAt = now + LoadingGraceSeconds;
            }
            worldLoading = loading;
        }

        private static bool AnyGameWindowOpen()
        {
            try { return !BaseGUI.all_guis_closed; }
            catch (System.Exception) { return false; }
        }

        private void OnGUI()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!shouldDraw)
                    return;
    
                EnsureGuiResources();
    
                GUIContent content = new GUIContent(displayText);
                Vector2 textSize = labelStyle.CalcSize(content);
                float width = Mathf.Max(MinWidth, textSize.x + 22f);
                float bottom = Screen.height - Height - Padding;
                if (AnyGameWindowOpen())
                    bottom -= WindowHintRowHeight;
                Rect rect = new Rect(Screen.width - width - Padding, bottom, width, Height);
                Rect textRect = new Rect(rect.x + 10f, rect.y, rect.width - 20f, rect.height);
    
                int oldDepth = GUI.depth;
                Color oldColor = GUI.color;
                GUI.depth = -100;
    
                GUI.color = Color.white;
                GUI.DrawTexture(rect, backgroundTexture);
    
                shadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.95f);
                GUI.Label(new Rect(textRect.x + 1f, textRect.y + 1f, textRect.width, textRect.height), content, shadowStyle);
    
                labelStyle.normal.textColor = displayColor;
                GUI.Label(textRect, content, labelStyle);
    
                GUI.color = oldColor;
                GUI.depth = oldDepth;
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.PingGUI", __hotSection); }
        }

        private bool IsMultiplayerActive()
        {
            var lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby)
                return true;

            var online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled;
        }

        private void RefreshActivePeers()
        {
            activePeers.Clear();

            CSteamID localId = SteamUser.GetSteamID();
            var lobby = SteamLobbyManager.Instance;
            if (lobby != null && lobby.IsInLobby && lobby.CurrentLobbyID != CSteamID.Nil)
            {
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobby.CurrentLobbyID);
                for (int i = 0; i < memberCount; i++)
                {
                    AddPeer(
                        SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i),
                        localId);
                }
            }
            else
            {
                var online = OnlineCoopManager.Instance;
                if (online != null && online.IsOnlineCoopEnabled)
                {
                    List<KeyValuePair<CSteamID, PlayerComponent>> remotes =
                        online.GetRemotePlayersSnapshot();
                    for (int i = 0; i < remotes.Count; i++)
                    {
                        AddPeer(remotes[i].Key, localId);
                    }
                }
            }

            RemoveStalePeers();
        }

        private void AddPeer(CSteamID peer, CSteamID localId)
        {
            if (peer == CSteamID.Nil || peer == localId)
                return;

            // A released peer that Steam still lists is no longer part of this
            // session. Kept active, it would keep its entry and keep being
            // pinged, and every ping re-creates the pending ping its release
            // cleared. Left out here, its entry is dropped by RemoveStalePeers
            // on this same refresh; a rejoin re-arms the release and the peer
            // is tracked again.
            if (SteamP2PManager.Instance?.IsPeerReleased(peer) == true)
                return;

            for (int i = 0; i < activePeers.Count; i++)
            {
                if (activePeers[i] == peer)
                    return;
            }

            activePeers.Add(peer);
            if (!peerStates.ContainsKey(peer.m_SteamID))
            {
                peerStates[peer.m_SteamID] = new PeerPingState
                {
                    SteamID = peer
                };
            }
        }

        private void RemoveStalePeers()
        {
            stalePeerKeys.Clear();

            foreach (var pair in peerStates)
            {
                bool stillActive = false;
                for (int i = 0; i < activePeers.Count; i++)
                {
                    if (activePeers[i].m_SteamID == pair.Key)
                    {
                        stillActive = true;
                        break;
                    }
                }

                if (!stillActive)
                    stalePeerKeys.Add(pair.Key);
            }

            for (int i = 0; i < stalePeerKeys.Count; i++)
                peerStates.Remove(stalePeerKeys[i]);
        }

        private void SendDuePings(float now)
        {
            if (activePeers.Count == 0 || now < nextPingAt)
                return;

            var p2p = SteamP2PManager.Instance;
            if (p2p == null)
                return;

            for (int i = 0; i < activePeers.Count; i++)
            {
                PeerPingState state;
                if (!peerStates.TryGetValue(activePeers[i].m_SteamID, out state))
                    continue;

                // The active set is refreshed on an interval, so a peer can be
                // released between two refreshes. It is not pinged meanwhile.
                if (p2p.IsPeerReleased(state.SteamID))
                    continue;

                if (state.Pending && now - state.LastRequestAt < PingTimeoutSeconds)
                    continue;

                state.Pending = true;
                state.LastRequestAt = now;
                state.SentWhileLoading = worldLoading || now < loadingSettledAt;
                p2p.SendPing(state.SteamID);
            }

            nextPingAt = now + PingIntervalSeconds;
        }

        private void UpdateDisplay(float now)
        {
            if (activePeers.Count == 0)
            {
                shouldDraw = true;
                displayText = "Ping: --";
                displayColor = GetPingColor(-1);
                return;
            }

            shouldDraw = true;

            int validCount = 0;
            int pingTotal = 0;
            int worstPing = -1;
            bool anyPending = false;
            bool anyStalled = false;

            for (int i = 0; i < activePeers.Count; i++)
            {
                PeerPingState state;
                if (!peerStates.TryGetValue(activePeers[i].m_SteamID, out state))
                    continue;

                if (state.Pending && now - state.LastRequestAt >= PingTimeoutSeconds)
                {
                    state.Pending = false;
                    // A loading game answering late has not stalled.
                    state.TimedOut = !state.SentWhileLoading;
                    if (state.TimedOut)
                        state.SummaryTimeouts++;
                }

                anyPending |= state.Pending;
                anyStalled |= state.Stalled || state.TimedOut;

                if (!state.Stalled && !state.TimedOut &&
                    state.LastPingMs >= 0 && now - state.LastPingAt <= StalePingSeconds)
                {
                    validCount++;
                    pingTotal += state.LastPingMs;
                    if (state.LastPingMs > worstPing)
                        worstPing = state.LastPingMs;
                }
            }

            if (worldLoading)
            {
                displayText = "Ping: loading";
                displayColor = new Color(0.72f, 0.72f, 0.78f, 1f);
            }
            else if (validCount > 0)
            {
                int displayPing = Mathf.RoundToInt((float)pingTotal / validCount);
                displayText = anyStalled
                    ? $"Ping: {displayPing} ms / stalled"
                    : $"Ping: {displayPing} ms";
                displayColor = GetPingColor(worstPing);
            }
            else if (anyStalled)
            {
                displayText = "Ping: stalled";
                displayColor = new Color(1f, 0.32f, 0.32f, 1f);
            }
            else
            {
                displayText = anyPending ? "Ping: measuring" : "Ping: no reply";
                displayColor = new Color(0.72f, 0.72f, 0.78f, 1f);
            }
        }

        private void OnPingResult(CSteamID steamID, int pingMs)
        {
            PeerPingState state;
            if (!peerStates.TryGetValue(steamID.m_SteamID, out state))
                return;

            if (worldLoading || state.SentWhileLoading)
            {
                // The reply proves the peer is there; its round trip is load
                // time, so it is not a measurement.
                state.Pending = false;
                state.Stalled = false;
                state.TimedOut = false;
                state.SentWhileLoading = false;
                return;
            }

            state.LastPingMs = pingMs;
            state.LastPingAt = Time.realtimeSinceStartup;
            if (state.SummaryCount == 0 || pingMs < state.SummaryMin)
                state.SummaryMin = pingMs;
            if (state.SummaryCount == 0 || pingMs > state.SummaryMax)
                state.SummaryMax = pingMs;
            state.SummaryCount++;
            state.SummaryTotal += pingMs;
            state.Pending = false;
            // A multi-second reply means the peer's main thread was blocked.
            // That is a stall, not a latency measurement.
            state.Stalled = pingMs >= StalledReplyMilliseconds;
            state.TimedOut = false;
        }

        public bool IsStalled(CSteamID steamID)
        {
            PeerPingState state;
            return steamID != CSteamID.Nil &&
                peerStates.TryGetValue(steamID.m_SteamID, out state) &&
                (state.Stalled || state.TimedOut);
        }

        public bool TryGetPing(CSteamID steamID, out int pingMs, out bool pending)
        {
            pingMs = -1;
            pending = false;

            if (steamID == CSteamID.Nil)
                return false;

            if (SteamManager.Initialized && steamID == SteamUser.GetSteamID())
            {
                pingMs = 0;
                pending = false;
                return true;
            }

            PeerPingState state;
            if (!peerStates.TryGetValue(steamID.m_SteamID, out state))
                return false;

            float now = Time.realtimeSinceStartup;
            pending = state.Pending && now - state.LastRequestAt < PingTimeoutSeconds;

            if (state.Stalled || state.TimedOut || state.LastPingMs < 0 ||
                now - state.LastPingAt > StalePingSeconds)
                return false;

            pingMs = state.LastPingMs;
            return true;
        }

        public static string FormatPingText(int pingMs)
        {
            if (pingMs < 0)
                return "--";
            return $"{pingMs}ms";
        }

        private void EnsureSubscribedToPingResults()
        {
            if (subscribed)
                return;

            var p2p = SteamP2PManager.Instance;
            if (p2p == null)
                return;

            p2p.OnPingResult -= OnPingResult;
            p2p.OnPingResult += OnPingResult;
            subscribed = true;
        }

        private void UnsubscribeFromPingResults()
        {
            if (!subscribed)
                return;

            var p2p = SteamP2PManager.Instance;
            if (p2p != null)
                p2p.OnPingResult -= OnPingResult;

            subscribed = false;
        }

        private void ResetIndicator()
        {
            shouldDraw = false;
            activePeers.Clear();
            peerStates.Clear();
            nextPeerRefreshAt = 0f;
            nextPingAt = 0f;
            worldLoading = false;
            loadingSettledAt = 0f;
        }

        private void EnsureGuiResources()
        {
            if (labelStyle == null)
            {
                labelStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontSize = 14,
                    fontStyle = FontStyle.Bold,
                    clipping = TextClipping.Clip
                };
            }

            if (shadowStyle == null)
            {
                shadowStyle = new GUIStyle(labelStyle);
            }

            if (backgroundTexture == null)
            {
                backgroundTexture = new Texture2D(1, 1, TextureFormat.ARGB32, false);
                backgroundTexture.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.48f));
                backgroundTexture.Apply();
            }
        }

        private static Color GetPingColor(int pingMs)
        {
            if (pingMs < 0)
                return new Color(0.72f, 0.72f, 0.78f, 1f);
            if (pingMs <= 50)
                return new Color(0.35f, 1f, 0.35f, 1f);
            if (pingMs <= 100)
                return new Color(1f, 0.9f, 0.35f, 1f);
            if (pingMs <= 200)
                return new Color(1f, 0.58f, 0.25f, 1f);

            return new Color(1f, 0.32f, 0.32f, 1f);
        }
    }
}
