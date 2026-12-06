using UnityEngine;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.UI
{
    public class NetworkDebugOverlay : MonoBehaviour
    {
        private static NetworkDebugOverlay _instance;
        public static NetworkDebugOverlay Instance => _instance;

        private Rect windowRect = new Rect(20f, 80f, 720f, 620f);
        private bool visible = false;
        private Vector2 scrollPosition;
        private NetworkTrafficCounters trafficSource;
        private NetworkTrafficSnapshot trafficSnapshot;
        private string[] trafficGroups;
        private string[] trafficRows = new string[0];
        private string trafficSummary = string.Empty;
        private int selectedTrafficGroup;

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

        private void Update()
        {
            if (ModConfig.EnableNetworkDebugOverlay != null && !ModConfig.EnableNetworkDebugOverlay.Value)
                return;

            if (Input.GetKeyDown(KeyCode.F4))
                visible = !visible;
        }

        private void OnGUI()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!visible || (ModConfig.EnableNetworkDebugOverlay != null && !ModConfig.EnableNetworkDebugOverlay.Value))
                    return;
    
                windowRect = GUILayout.Window(GetInstanceID(), windowRect, DrawWindow, "Back From The Grave Network");
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.DebugOverlayGUI", __hotSection); }
        }

        private void DrawWindow(int windowId)
        {
            scrollPosition = GUILayout.BeginScrollView(scrollPosition,
                GUILayout.Height(Mathf.Max(200f, Mathf.Min(580f, Screen.height - 180f))));
            var p2p = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            var online = OnlineCoopManager.Instance;

            GUILayout.Label($"Lobby: {(lobby?.IsInLobby == true ? lobby.CurrentLobbyID.m_SteamID.ToString() : "none")} host={lobby?.IsHost == true} members={GetMemberCount(lobby)}");
            GUILayout.Label($"Online: {online?.IsOnlineCoopEnabled == true} role={(online?.IsHost == true ? "host" : online?.IsOnlineCoopEnabled == true ? "client" : "none")}");
            GUILayout.Label(
                $"Remotes: {online?.RemotePlayerCount ?? 0} " +
                $"primary={(online?.RemotePlayerSteamID.m_SteamID ?? 0UL)}");

            if (p2p != null)
            {
                GUILayout.Space(4f);
                GUILayout.Label($"Reliable queue: {p2p.ReliableQueueLength} dropped={p2p.ReliableDroppedPackets}");
                GUILayout.Label($"Totals: tx={p2p.TotalPacketsSent}/{p2p.TotalBytesSent}B rx={p2p.TotalPacketsReceived}/{p2p.TotalBytesReceived}B");
                DrawTraffic(p2p);
                if (!string.IsNullOrEmpty(p2p.LastNetworkError))
                    GUILayout.Label($"Last error: {p2p.LastNetworkError}");
            }

            GUILayout.Space(4f);
            var visual = PlayerVisualSync.Instance;
            var liveWgo = LiveWGOTransformSync.Instance;
            GUILayout.Label($"Visual sync sprites: {visual?.SpriteLibrarySize ?? 0}");
            GUILayout.Label($"Live WGO: cache={liveWgo?.CachedObjectCount ?? 0} targets={liveWgo?.TargetObjectCount ?? 0}");
            GUILayout.Label($"Navigation rescans: pending={Patches.OnlineNavigationRescanPatches.PendingTileCount} " +
                $"inFlight={Patches.OnlineNavigationRescanPatches.HasBatchInFlight} " +
                $"completed={Patches.OnlineNavigationRescanPatches.CompletedBatches} " +
                $"nativeFallback={Patches.OnlineNavigationRescanPatches.NativeFallbackCount}");

            if (online?.LocalPlayerComponent != null)
                GUILayout.Label($"Local pos: {FormatVector(online.LocalPlayerComponent.transform.position)}");
            if (online?.RemotePlayerComponent != null)
                GUILayout.Label($"Remote pos: {FormatVector(online.RemotePlayerComponent.transform.position)}");

            GUILayout.Space(4f);
            if (SaveTransferManager.IsTransferActive)
            {
                GUILayout.Label($"Save transfer: {SaveTransferManager.ReceivedChunks}/{SaveTransferManager.ExpectedChunks} ({SaveTransferManager.LastTransferProgress:P0})");
            }
            else
            {
                GUILayout.Label($"Save transfer: idle ({SaveTransferManager.LastTransferProgress:P0})");
            }

            string[] recentErrors = NetworkDiagnostics.RecentErrors();
            if (recentErrors.Length > 0)
            {
                GUILayout.Space(4f);
                GUILayout.Label("Recent errors:");
                int first = Mathf.Max(0, recentErrors.Length - 5);
                for (int i = first; i < recentErrors.Length; i++)
                    GUILayout.Label(recentErrors[i]);
            }

            GUILayout.EndScrollView();
            GUI.DragWindow();
        }

        private void DrawTraffic(SteamP2PManager p2p)
        {
            NetworkTrafficCounters source = p2p.Traffic;
            bool refresh = !ReferenceEquals(trafficSource, source) ||
                trafficSnapshot == null || trafficSnapshot.Version != source.SnapshotVersion;
            if (refresh)
            {
                string oldGroup = ReferenceEquals(trafficSource, source) && trafficGroups != null
                    ? trafficGroups[selectedTrafficGroup] : null;
                trafficSource = source;
                trafficSnapshot = source.CaptureSnapshot();
                trafficGroups = new string[trafficSnapshot.GroupCount];
                for (int i = 0; i < trafficGroups.Length; i++)
                    trafficGroups[i] = trafficSnapshot.GetGroupName(i);
                int retained = oldGroup == null ? -1 : System.Array.IndexOf(trafficGroups, oldGroup);
                selectedTrafficGroup = retained >= 0 ? retained : 0;
            }
            int selected = GUILayout.Toolbar(selectedTrafficGroup, trafficGroups);
            if (selected != selectedTrafficGroup || refresh)
            {
                selectedTrafficGroup = selected;
                FormatTrafficRows();
            }
            GUILayout.Label(trafficSummary);
            GUILayout.Label("TX ok/fail = Steam handoffs; app = dispatches, not applied state.");
            GUILayout.Label("Repeat = RNET data reattempts (subset of TX); not Steam-internal retries.");
            GUILayout.Label("Top 12 message types by wire bytes, then application bytes:");
            foreach (string row in trafficRows)
                GUILayout.Label(row);
        }

        private void FormatTrafficRows()
        {
            double seconds = trafficSnapshot.ElapsedSeconds;
            NetworkTrafficRow totals = trafficSnapshot.GetTotals(selectedTrafficGroup);
            trafficSummary = seconds > 0
                ? $"Traffic: last {seconds:F2}s of real time. " + FormatTraffic(totals, seconds)
                : "Traffic: waiting for the first completed real-time sample.";
            var rows = trafficSnapshot.GetRows(selectedTrafficGroup);
            int count = System.Math.Min(12, rows.Count);
            trafficRows = new string[count];
            for (int i = 0; i < count; i++)
                trafficRows[i] = NetworkTrafficCounters.GetKindName(rows[i].Kind) + "\n  " +
                    FormatTraffic(rows[i], seconds);
        }

        private static string FormatTraffic(NetworkTrafficRow row, double seconds)
        {
            var sent = row.Get(NetworkTrafficMetric.WireSent);
            var refused = row.Get(NetworkTrafficMetric.WireRefused);
            var received = row.Get(NetworkTrafficMetric.WireReceived);
            var app = row.Get(NetworkTrafficMetric.ApplicationDispatched);
            var repeat = row.Get(NetworkTrafficMetric.RepeatSent);
            var repeatRefused = row.Get(NetworkTrafficMetric.RepeatRefused);
            var simulated = row.Get(NetworkTrafficMetric.SimulatedDrop);
            double divisor = seconds > 0 ? seconds : 1;
            return $"TX {sent.Count}/{refused.Count} {sent.Bytes / divisor:F0}B/s " +
                $"(refused {refused.Bytes / divisor:F0}B/s) | RX {received.Count} {received.Bytes / divisor:F0}B/s\n  " +
                $"app {app.Count} {app.Bytes / divisor:F0}B/s | repeat {repeat.Count}/{repeatRefused.Count} " +
                $"{repeat.Bytes / divisor:F0}/{repeatRefused.Bytes / divisor:F0}B/s | simulated {simulated.Count}";
        }

        private static int GetMemberCount(SteamLobbyManager lobby)
        {
            if (lobby == null || !lobby.IsInLobby)
                return 0;

            return lobby.GetLobbyMemberCount();
        }

        private static string FormatVector(Vector3 value)
        {
            return $"{value.x:F1}, {value.y:F1}, {value.z:F1}";
        }
    }
}
