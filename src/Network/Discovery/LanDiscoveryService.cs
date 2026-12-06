using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    public sealed class LanDiscoveryService : IDisposable
    {
        private const int DiscoveryPort = 34245;
        private const int AdvertiseIntervalMs = 1500;
        private const int ReceiveTimeoutMs = 250;
        private const int ServerStaleMs = 6500;

        private static readonly LanDiscoveryService _instance = new LanDiscoveryService();
        public static LanDiscoveryService Instance => _instance;

        private readonly object advertisedLock = new object();
        private readonly object serversLock = new object();
        private readonly object listenerStateLock = new object();
        private readonly object listenSendLock = new object();
        private readonly object advertiseStateLock = new object();
        private readonly object limiterLock = new object();

        // Bounds, parsing and throttling live in LanDiscoveryPolicy.cs so they can
        // be executed without sockets. serverTable is guarded by serversLock; the
        // two limiters by limiterLock.
        private readonly LanDiscoveryTable serverTable = new LanDiscoveryTable(
            LanDiscoveryPolicy.MaxDiscoveredServers,
            LanDiscoveryPolicy.MaxServersPerSourceAddress,
            ServerStaleMs);
        private readonly LanReplyLimiter replyLimiter = new LanReplyLimiter(
            LanDiscoveryPolicy.ReplyMinIntervalPerSourceMs,
            LanDiscoveryPolicy.ReplyGlobalBurst,
            LanDiscoveryPolicy.ReplyGlobalRefillIntervalMs,
            LanDiscoveryPolicy.MaxTrackedReplySources);
        private readonly LanReplyLimiter logLimiter = new LanReplyLimiter(
            LanDiscoveryPolicy.LogMinIntervalPerKeyMs,
            LanDiscoveryPolicy.LogGlobalBurst,
            LanDiscoveryPolicy.LogGlobalRefillIntervalMs,
            LanDiscoveryPolicy.MaxTrackedReplySources);

        // One object per started loop. A loop reads only its own run, and owns
        // the socket it uses, so a loop that outlives its join timeout can never
        // observe, or close the socket of, a later start.
        private sealed class AdvertiseRun
        {
            public readonly object Gate = new object();
            public bool StopRequested;
            public bool RefusalLogged;
            public Thread Thread;
        }

        private sealed class ListenRun
        {
            public readonly object Gate = new object();
            public volatile bool StopRequested;
            public UdpClient Client;
            public Thread Thread;
        }

        private LanServerInfo advertisedSession;
        private bool browserListenRequested;
        private bool advertiseListenRequested;
        private volatile bool advertising;
        private AdvertiseRun advertiseRun;
        private ListenRun listenRun;
        // Set once, by Dispose at shutdown, under both state locks. After it every
        // start and probe is ignored, so a late lobby or browser callback cannot
        // bind the port or start a thread again while the game exits.
        private volatile bool shutDown;

        private LanDiscoveryService()
        {
        }

        public void SetAdvertisedSession(LanServerInfo session)
        {
            lock (advertisedLock)
            {
                advertisedSession = session?.Clone();
            }
        }

        public void StartAdvertising()
        {
            bool started = false;
            bool refused;
            lock (advertiseStateLock)
            {
                refused = shutDown;
                if (!refused && advertiseRun == null)
                {
                    var run = new AdvertiseRun();
                    run.Thread = new Thread(new ParameterizedThreadStart(AdvertiseLoop))
                    {
                        IsBackground = true,
                        Name = "GYK-LAN-Advertise"
                    };
                    advertiseRun = run;
                    advertising = true;
                    run.Thread.Start(run);
                    started = true;
                }
            }

            if (refused)
            {
                LogStartAfterShutdown("advertising");
                return;
            }

            if (started)
                CoopMod.Logger.LogInfo($"[LAN] Discovery advertising started on UDP {DiscoveryPort}");

            SetAdvertiseListeningRequested(true);
        }

        public void StopAdvertising()
        {
            SetAdvertiseListeningRequested(false);

            lock (advertisedLock)
            {
                advertisedSession = null;
            }

            AdvertiseRun run;
            lock (advertiseStateLock)
            {
                run = advertiseRun;
                advertiseRun = null;
                advertising = false;
            }

            if (run == null)
                return;

            // Wake the loop instead of waiting out its interval: it leaves at
            // once, closes its own socket and the join returns promptly.
            lock (run.Gate)
            {
                run.StopRequested = true;
                Monitor.PulseAll(run.Gate);
            }

            TryJoinThread(run.Thread);
            CoopMod.Logger.LogInfo("[LAN] Discovery advertising stopped");
        }

        public void StartListening()
        {
            bool refused;
            lock (listenerStateLock)
            {
                refused = shutDown;
                if (!refused)
                {
                    browserListenRequested = true;
                    EnsureListenerStartedLocked();
                }
            }

            if (refused)
                LogStartAfterShutdown("listening");
        }

        public void StopListening()
        {
            lock (listenerStateLock)
            {
                browserListenRequested = false;
                StopListenerIfUnusedLocked();
            }

            lock (serversLock)
            {
                serverTable.Clear();
            }
        }

        public void SendDiscoveryProbe()
        {
            if (shutDown)
                return;

            byte[] payload;
            if (!LanDiscoveryPolicy.TryEncodeRequestDatagram(
                PluginInfo.PLUGIN_VERSION ?? "", CoopProtocol.Revision, out payload))
            {
                return;
            }

            int sent = SendToBroadcastAddresses(payload, "Discovery probe");
            if (sent > 0)
                CoopMod.Logger.LogDebug($"[LAN] Discovery probe sent to {sent} broadcast address(es)");
        }

        public List<LanServerInfo> GetServers()
        {
            long nowMs = MonotonicNowMs();
            List<LanDiscoveredServer> snapshot;
            lock (serversLock)
            {
                serverTable.Prune(nowMs);
                snapshot = serverTable.Snapshot();
            }

            var servers = new List<LanServerInfo>(snapshot.Count);
            foreach (LanDiscoveredServer server in snapshot)
            {
                servers.Add(ToServerInfo(server, nowMs));
            }

            return servers;
        }

        /// <summary>
        /// Shuts the service for good: every later start and probe is ignored,
        /// then both loops are stopped and what was discovered is forgotten.
        /// Safe to call more than once and from a shutdown path: each stop is a
        /// no-op when nothing runs, and one failing stop does not prevent the
        /// other. The latch lasts for the rest of the process; a tool that loads
        /// a fresh copy of the assembly (such as ScriptEngine, which this project
        /// does not ship) would get a new, open service.
        /// </summary>
        public void Dispose()
        {
            lock (advertiseStateLock)
            {
                lock (listenerStateLock)
                {
                    shutDown = true;
                }
            }
            try { StopAdvertising(); } catch (Exception) { }
            try { StopListening(); } catch (Exception) { }
        }

        private static void LogStartAfterShutdown(string what)
        {
            CoopMod.Logger.LogInfo("[LAN] Discovery is shut down; ignored a request to start " + what);
        }

        private void SetAdvertiseListeningRequested(bool requested)
        {
            lock (listenerStateLock)
            {
                advertiseListenRequested = requested;
                if (requested)
                    EnsureListenerStartedLocked();
                else
                    StopListenerIfUnusedLocked();
            }
        }

        private void EnsureListenerStartedLocked()
        {
            if (shutDown || listenRun != null)
                return;

            UdpClient client;
            try
            {
                client = CreateListener();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[LAN] Listener failed: {ex.Message}");
                return;
            }

            var run = new ListenRun { Client = client };
            run.Thread = new Thread(new ParameterizedThreadStart(ListenLoop))
            {
                IsBackground = true,
                Name = "GYK-LAN-Listen"
            };
            listenRun = run;
            run.Thread.Start(run);
            CoopMod.Logger.LogInfo($"[LAN] Discovery listener started on UDP {DiscoveryPort}");
        }

        private void StopListenerIfUnusedLocked()
        {
            if (browserListenRequested || advertiseListenRequested || listenRun == null)
                return;

            ListenRun run = listenRun;
            listenRun = null;
            // Wake a pause after receive errors as well as the blocked receive,
            // which closing the socket ends.
            lock (run.Gate)
            {
                run.StopRequested = true;
                Monitor.PulseAll(run.Gate);
            }
            try { run.Client.Close(); } catch { }
            TryJoinThread(run.Thread);
            CoopMod.Logger.LogInfo("[LAN] Discovery listener stopped");
        }

        private void AdvertiseLoop(object state)
        {
            var run = (AdvertiseRun)state;
            UdpClient client = null;
            try
            {
                client = new UdpClient();
                client.EnableBroadcast = true;

                while (!IsStopRequested(run))
                {
                    LanServerInfo snapshot;
                    lock (advertisedLock)
                    {
                        snapshot = advertisedSession?.Clone();
                    }

                    if (snapshot != null && snapshot.LobbyID != CSteamID.Nil)
                    {
                        byte[] payload;
                        if (LanDiscoveryPolicy.TryEncodeDatagram(ToAdvertisement(snapshot), out payload))
                        {
                            SendToBroadcastAddresses(client, payload, "Broadcast send");
                        }
                        else if (!run.RefusalLogged)
                        {
                            run.RefusalLogged = true;
                            CoopMod.Logger.LogWarning("[LAN] Session advertisement is outside the discovery bounds and is not broadcast");
                        }
                    }

                    if (WaitForStop(run, AdvertiseIntervalMs))
                        break;
                }
            }
            catch (Exception ex)
            {
                if (!IsStopRequested(run))
                    CoopMod.Logger.LogWarning($"[LAN] Advertise loop stopped unexpectedly: {ex.Message}");
            }
            finally
            {
                try { client?.Close(); } catch { }
            }
        }

        private static bool IsStopRequested(AdvertiseRun run)
        {
            lock (run.Gate)
            {
                return run.StopRequested;
            }
        }

        // The interval between broadcasts, ended early by a stop. An early wake
        // without a stop only sends the next broadcast sooner.
        private static bool WaitForStop(AdvertiseRun run, int timeoutMs)
        {
            lock (run.Gate)
            {
                if (!run.StopRequested)
                    Monitor.Wait(run.Gate, timeoutMs);
                return run.StopRequested;
            }
        }

        private void ListenLoop(object state)
        {
            var run = (ListenRun)state;
            int consecutiveErrors = 0;
            try
            {
                while (!run.StopRequested)
                {
                    try
                    {
                        IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                        byte[] bytes = run.Client.Receive(ref remote);
                        consecutiveErrors = 0;

                        // Decide what the datagram is before anything is
                        // remembered, answered or logged; refused input is dropped
                        // without a per-packet log line.
                        LanAdvertisement advertisement;
                        LanDatagramKind kind = LanDiscoveryPolicy.Classify(
                            bytes, bytes == null ? 0 : bytes.Length, out advertisement);
                        if (kind == LanDatagramKind.None || remote == null || remote.Address == null)
                            continue;

                        string source = remote.Address.ToString();
                        long nowMs = MonotonicNowMs();
                        if (kind == LanDatagramKind.Request)
                        {
                            RespondToDiscoveryRequest(run, remote, source, nowMs);
                            continue;
                        }

                        LanTableResult result;
                        lock (serversLock)
                        {
                            result = serverTable.Upsert(advertisement.LobbyId, source, advertisement, nowMs);
                        }

                        if (result == LanTableResult.Added)
                        {
                            if (ShouldLog(source, nowMs))
                            {
                                string hostName = string.IsNullOrEmpty(advertisement.HostName) ? source : advertisement.HostName;
                                CoopMod.Logger.LogInfo($"[LAN] Discovered LAN lobby: {hostName}'s Game at {source}");
                            }
                        }
                        // A source conflict is the ordinary outcome for a host with
                        // several IPv4 interfaces: each broadcast is heard once per
                        // address, the first one keeps the row, and warning about the
                        // rest would spend the shared log allowance for nothing.
                        else if (result != LanTableResult.Updated && result != LanTableResult.RejectedSourceConflict &&
                            ShouldLog("refused:" + result, nowMs))
                        {
                            CoopMod.Logger.LogWarning($"[LAN] Advertisement from {source} not listed: {result}");
                        }
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.TimedOut)
                        {
                            consecutiveErrors = 0;
                            continue;
                        }
                        if (!run.StopRequested &&
                            ShouldLog("receive:" + ex.SocketErrorCode, MonotonicNowMs()))
                        {
                            CoopMod.Logger.LogWarning($"[LAN] Discovery receive error: {ex.SocketErrorCode}");
                        }
                        PauseAfterReceiveError(run, ref consecutiveErrors);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (!run.StopRequested && ShouldLog("ignored", MonotonicNowMs()))
                            CoopMod.Logger.LogWarning($"[LAN] Discovery packet ignored: {ex.Message}");
                        PauseAfterReceiveError(run, ref consecutiveErrors);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!run.StopRequested)
                    CoopMod.Logger.LogWarning($"[LAN] Listener failed: {ex.Message}");
            }
            finally
            {
                try { run.Client.Close(); } catch { }
            }
        }

        /// <summary>
        /// Counts one more error in a row and pauses as the policy says, so a
        /// socket that fails on every call cannot spin the listener thread. The
        /// pause is a wait on the run's own gate, which a stop wakes.
        /// </summary>
        private static void PauseAfterReceiveError(ListenRun run, ref int consecutiveErrors)
        {
            if (consecutiveErrors < int.MaxValue)
                consecutiveErrors++;
            int pauseMs = LanDiscoveryPolicy.ReceiveErrorPauseMs(consecutiveErrors);
            if (pauseMs <= 0)
                return;
            lock (run.Gate)
            {
                if (!run.StopRequested)
                    Monitor.Wait(run.Gate, pauseMs);
            }
        }

        private void RespondToDiscoveryRequest(ListenRun run, IPEndPoint remote, string source, long nowMs)
        {
            if (!advertising || remote == null)
                return;

            LanServerInfo snapshot;
            lock (advertisedLock)
            {
                snapshot = advertisedSession?.Clone();
            }

            if (snapshot == null || snapshot.LobbyID == CSteamID.Nil)
                return;

            UdpClient client = run.Client;
            if (client == null)
                return;

            // The answer goes to whatever address the probe claimed, so it is
            // rationed before anything is built or sent.
            bool allowed;
            lock (limiterLock)
            {
                allowed = replyLimiter.ShouldReply(source, nowMs);
            }

            if (!allowed)
                return;

            byte[] payload;
            if (!LanDiscoveryPolicy.TryEncodeDatagram(ToAdvertisement(snapshot), out payload))
                return;

            var responseTarget = new IPEndPoint(remote.Address, DiscoveryPort);
            try
            {
                lock (listenSendLock)
                {
                    client.Send(payload, payload.Length, responseTarget);
                }
                CoopMod.Logger.LogDebug($"[LAN] Answered discovery probe from {remote.Address}");
            }
            catch (Exception ex)
            {
                if (advertising && ShouldLog("reply-failed", nowMs))
                    CoopMod.Logger.LogWarning($"[LAN] Discovery probe response failed to {responseTarget}: {ex.Message}");
            }
        }

        private bool ShouldLog(string key, long nowMs)
        {
            lock (limiterLock)
            {
                return logLimiter.ShouldReply(key, nowMs);
            }
        }

        // Elapsed process time, not the wall clock: a system clock change must
        // not expire every discovered server or keep a stale one alive.
        private static long MonotonicNowMs()
        {
            long ticksPerMs = System.Diagnostics.Stopwatch.Frequency / 1000L;
            if (ticksPerMs < 1L)
                ticksPerMs = 1L;
            return System.Diagnostics.Stopwatch.GetTimestamp() / ticksPerMs;
        }

        private static LanAdvertisement ToAdvertisement(LanServerInfo info)
        {
            return new LanAdvertisement
            {
                SenderVersion = PluginInfo.PLUGIN_VERSION ?? "",
                LobbyId = info.LobbyID.m_SteamID,
                HostSteamId = info.HostSteamID.m_SteamID,
                HostName = info.HostName,
                CurrentPlayers = info.CurrentPlayers,
                MaxPlayers = info.MaxPlayers,
                Status = info.Status,
                Visibility = info.Visibility,
                ModVersion = info.ModVersion,
                DlcRequirements = info.DLCRequirements,
                ProtocolRevision = info.ProtocolRevision,
                GameBuild = info.GameBuild,
                AuthorityConfig = info.AuthorityConfig
            };
        }

        private static LanServerInfo ToServerInfo(LanDiscoveredServer server, long nowMs)
        {
            LanAdvertisement advertisement = server.Advertisement;
            long ageMs = nowMs > server.LastSeenMs ? nowMs - server.LastSeenMs : 0L;
            return new LanServerInfo
            {
                LobbyID = new CSteamID(advertisement.LobbyId),
                HostSteamID = new CSteamID(advertisement.HostSteamId),
                HostName = advertisement.HostName,
                CurrentPlayers = advertisement.CurrentPlayers,
                MaxPlayers = advertisement.MaxPlayers,
                Status = advertisement.Status,
                Visibility = advertisement.Visibility,
                ModVersion = advertisement.ModVersion,
                DLCRequirements = advertisement.DlcRequirements,
                ProtocolRevision = advertisement.ProtocolRevision,
                GameBuild = advertisement.GameBuild,
                AuthorityConfig = advertisement.AuthorityConfig,
                Endpoint = server.Source ?? "",
                LastSeenUtcTicks = DateTime.UtcNow.Ticks - ageMs * TimeSpan.TicksPerMillisecond
            };
        }

        private static UdpClient CreateListener()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            socket.ReceiveTimeout = ReceiveTimeoutMs;
            return new UdpClient { Client = socket };
        }

        private static IEnumerable<IPAddress> GetBroadcastAddresses()
        {
            var addresses = new List<IPAddress> { IPAddress.Broadcast };

            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up)
                        continue;

                    IPInterfaceProperties properties = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation unicast in properties.UnicastAddresses)
                    {
                        if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null)
                            continue;

                        byte[] ipBytes = unicast.Address.GetAddressBytes();
                        byte[] maskBytes = unicast.IPv4Mask.GetAddressBytes();
                        uint ip = BitConverter.ToUInt32(ipBytes, 0);
                        uint mask = BitConverter.ToUInt32(maskBytes, 0);
                        uint broadcast = ip | ~mask;
                        var address = new IPAddress(BitConverter.GetBytes(broadcast));
                        if (!addresses.Contains(address))
                            addresses.Add(address);
                    }
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[LAN] Failed to enumerate broadcast addresses: {ex.Message}");
            }

            return addresses;
        }

        private int SendToBroadcastAddresses(byte[] payload, string operation)
        {
            using (var client = new UdpClient())
            {
                client.EnableBroadcast = true;
                return SendToBroadcastAddresses(client, payload, operation);
            }
        }

        private static int SendToBroadcastAddresses(UdpClient client, byte[] payload, string operation)
        {
            int sent = 0;
            foreach (IPAddress broadcastAddress in GetBroadcastAddresses())
            {
                try
                {
                    client.Send(payload, payload.Length, new IPEndPoint(broadcastAddress, DiscoveryPort));
                    sent++;
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning($"[LAN] {operation} failed to {broadcastAddress}: {ex.Message}");
                }
            }

            return sent;
        }

        private static void TryJoinThread(Thread thread)
        {
            if (thread == null)
                return;

            try
            {
                if (thread.IsAlive)
                    thread.Join(500);
            }
            catch { }
        }
    }

    public sealed class LanServerInfo
    {
        public CSteamID LobbyID;
        public CSteamID HostSteamID;
        public string HostName;
        public int CurrentPlayers;
        public int MaxPlayers;
        public string Status;
        public string Visibility;
        public string ModVersion;
        public string DLCRequirements;
        public string ProtocolRevision;
        public string GameBuild;
        public string AuthorityConfig;
        public string Endpoint;
        public long LastSeenUtcTicks;

        public LanServerInfo Clone()
        {
            return (LanServerInfo)MemberwiseClone();
        }
    }
}
