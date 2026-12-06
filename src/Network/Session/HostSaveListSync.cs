using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Serializable representation of a single save slot as sent over the wire.
    /// Intentionally avoids dependency on the game's SaveSlotData type so it can be
    /// constructed on the host (from SaveSlotData) and rebuilt on the client as
    /// display-only data (no thumbnails, no linked save reference).
    /// </summary>
    public struct HostSaveEntryWire
    {
        public string Filename;  // filename_no_extension; "" means synthetic "New Game" slot
        public string RealTime;  // e.g. "12:34, 03 Mar 2025"
        public string Stats;     // e.g. "(wskull)1.2  (cross)3.4"
        public float GameTime;   // hours played
        public float Version;    // save format version
    }

    /// <summary>
    /// Mirrors the host's lobby-screen save slot list to clients so that they can
    /// see (read-only) exactly what the host sees, including which slot is currently
    /// selected. Clients do NOT see their own local saves in the lobby; they see the
    /// host's list. The host sees their own real saves as usual.
    ///
    /// Flow:
    ///   - Client joins lobby -> sends HostSaveListRequest to host.
    ///   - Host receives request -> reads local saves via PlatformSpecific and replies
    ///     with HostSaveList (entries + currently-selected filename).
    ///   - When host picks a slot in their lobby UI, host broadcasts HostSaveSelected
    ///     so everyone updates their highlight.
    /// </summary>
    public static class HostSaveListSync
    {
        private static bool _initialized;
        private const float RequestRetrySeconds = 2f;
        private static LobbyReadScope _clientScope;
        private static bool _awaitingList;
        private static bool _lastRequestQueued;
        private static bool _hostListReceived;
        private static float _nextRequestAt;

        // Native save enumeration is asynchronous. Never resolve a new lobby or
        // actor in its callback and accidentally publish the previous session's list.
        private sealed class LobbyReadScope
        {
            public SteamLobbyManager Lobby;
            public SteamP2PManager Transport;
            public ActorOperationSessionBinding Binding;

            public bool IsCurrent()
            {
                return TryCapture(out LobbyReadScope current) &&
                    ReferenceEquals(Lobby, current.Lobby) &&
                    ReferenceEquals(Transport, current.Transport) &&
                    ReferenceEquals(Binding, current.Binding);
            }

            public bool HasSameLifetime()
            {
                return ReferenceEquals(Lobby, SteamLobbyManager.Instance) &&
                    ReferenceEquals(Transport, SteamP2PManager.Instance) && Lobby.IsInLobby &&
                    Lobby.CurrentLobbyID.m_SteamID == Binding.LobbyId &&
                    ActorOperationSession.TryGetLocalBinding(Binding.LobbyId,
                        Binding.LocalActorSteamId, out var current) && ReferenceEquals(Binding, current);
            }
        }

        private static bool TryCapture(out LobbyReadScope scope)
        {
            if (!TryCaptureLifetime(out scope)) return false;
            // Fresh owner validation remains mandatory for every send/apply.
            return scope.Lobby.GetLobbyOwner().m_SteamID == scope.Binding.HostSteamId && scope.HasSameLifetime();
        }

        private static bool TryCaptureLifetime(out LobbyReadScope scope)
        {
            scope = null;
            var lobby = SteamLobbyManager.Instance;
            var transport = SteamP2PManager.Instance;
            if (lobby == null || transport == null || !lobby.IsInLobby) return false;
            CSteamID lobbyId = lobby.CurrentLobbyID;
            CSteamID local = SteamUser.GetSteamID();
            if (!ActorOperationSession.TryGetLocalBinding(lobbyId.m_SteamID,
                    local.m_SteamID, out var binding) ||
                (binding.Role == ActorOperationSessionRole.Host) != lobby.IsHost ||
                !ReferenceEquals(lobby, SteamLobbyManager.Instance) ||
                !ReferenceEquals(transport, SteamP2PManager.Instance) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID != lobbyId)
                return false;
            scope = new LobbyReadScope { Lobby = lobby, Transport = transport, Binding = binding };
            return true;
        }

        /// <summary>
        /// Last-known list of the host's save slots (empty on the host itself and
        /// before any HostSaveList message has arrived on clients).
        /// </summary>
        public static List<HostSaveEntryWire> HostSlots { get; private set; } = new List<HostSaveEntryWire>();

        /// <summary>
        /// filename_no_extension of the slot the host currently has highlighted, or
        /// "" for New Game. Null means the host has not selected anything.
        /// </summary>
        public static string HostSelectedFilename { get; private set; }

        /// <summary>
        /// Fired on the client whenever HostSlots or HostSelectedFilename changes,
        /// so UI panels can refresh themselves.
        /// </summary>
        public static event Action OnUpdated;

        public static void Init()
        {
            if (_initialized) return;
            _initialized = true;

            // Client subscribes: receive list + selection updates from host.
            SteamP2PManager.Instance.OnHostSaveListReceived += OnHostSaveListReceived;
            SteamP2PManager.Instance.OnHostSaveSelectedReceived += OnHostSaveSelectedReceived;

            // Host subscribes: respond to list requests from joining clients.
            SteamP2PManager.Instance.OnHostSaveListRequested += OnHostSaveListRequestedByClient;

            // Client: when we finish joining a lobby, proactively ask the host for the list.
            if (SteamLobbyManager.Instance != null)
            {
                SteamLobbyManager.Instance.OnLobbyJoined += OnLocalLobbyJoined;
            }

            CoopMod.Logger.LogInfo("[HostSaveListSync] Initialized");
        }

        private static void OnLocalLobbyJoined(CSteamID lobbyID)
        {
            if (SteamLobbyManager.Instance == null) return;

            if (SteamLobbyManager.Instance.IsHost)
            {
                // Host does not mirror anyone - they show their own real saves.
                // We still fire OnUpdated so any panel waiting for data clears its "Waiting..." state.
                ResetMirrorState();
                CoopMod.Logger.LogInfo("[HostSaveListSync] Local user is host - not requesting save list");
                SafeFireUpdated();
                return;
            }

            BeginClientJoin(lobbyID);
            SafeFireUpdated();
        }

        /// <summary>
        /// Starts prefetching the host's save list while the local client is
        /// still joining, before the lobby UI is published. The same call is
        /// idempotent for one live join, so the later OnLobbyJoined event does
        /// not discard a list that already arrived.
        /// </summary>
        internal static void BeginClientJoin(CSteamID lobbyID)
        {
            var lobby = SteamLobbyManager.Instance;
            if (lobby == null || lobby.IsHost) return;
            if (_clientScope != null &&
                _clientScope.Binding.LobbyId == lobbyID.m_SteamID &&
                _clientScope.HasSameLifetime())
                return;

            ResetMirrorState();

            if (TryCaptureLifetime(out var scope) &&
                scope.Binding.LobbyId == lobbyID.m_SteamID &&
                scope.Binding.Role != ActorOperationSessionRole.Host)
            {
                _clientScope = scope;
                _awaitingList = true;
                _lastRequestQueued = false;
                _nextRequestAt = UnityEngine.Time.realtimeSinceStartup;
                CoopMod.Logger.LogInfo(
                    "[HostSaveListSync] Requesting the host's save list during the join");
                Tick();
            }
            else
            {
                CoopMod.Logger.LogInfo(
                    "[HostSaveListSync] Host save list request waits for the live lobby binding");
            }
        }

        /// <summary>
        /// True once this exact joined lobby's host list has been received and
        /// is still owned by the binding captured for that join.
        /// </summary>
        internal static bool IsHostListReadyFor(CSteamID lobbyID)
        {
            return _hostListReceived && _clientScope != null &&
                _clientScope.Binding.LobbyId == lobbyID.m_SteamID &&
                _clientScope.IsCurrent();
        }

        private static void ResetMirrorState()
        {
            HostSlots = new List<HostSaveEntryWire>();
            HostSelectedFilename = null;
            _hostLocallySelected = null;
            _clientScope = null;
            _awaitingList = false;
            _hostListReceived = false;
        }

        /// <summary>Retry only while this joined client's initial list is missing.</summary>
        public static void Tick()
        {
            if (!_awaitingList || UnityEngine.Time.realtimeSinceStartup < _nextRequestAt) return;
            _nextRequestAt = UnityEngine.Time.realtimeSinceStartup + RequestRetrySeconds;
            var scope = _clientScope;
            if (scope == null || !scope.HasSameLifetime())
            {
                _awaitingList = false;
                return;
            }
            if (!scope.IsCurrent()) return; // Transient Steam owner read: wait, never send on cached authority.
            // A request the queue accepted waits there until the reliable transport
            // has chosen its route to the host; retrying before that only queues
            // duplicates, each of which the host answers with a full save scan. A
            // refused request is retried on the normal interval.
            if (_lastRequestQueued &&
                !IsRouteToHostReady(scope.Transport, scope.Binding.HostSteamId))
            {
                _nextRequestAt = UnityEngine.Time.realtimeSinceStartup + 0.25f;
                return;
            }
            // Queue acceptance is not a received list. Even an accepted request
            // may precede host compatibility admission, so wait for the response.
            try { _lastRequestQueued = scope.Transport.SendHostSaveListRequest(); }
            catch (Exception ex)
            {
                _lastRequestQueued = false;
                CoopMod.Logger.LogWarning($"[HostSaveListSync] SendHostSaveListRequest failed: {ex.Message}");
            }
        }

        /// <summary>
        /// True once the reliable transport has committed its route (channel or
        /// native) to the host; before that, nothing reliable reaches it. Without a
        /// reliable transport to ask, the route cannot be judged and counts as
        /// ready, which keeps the earlier timing.
        /// </summary>
        internal static bool IsRouteToHostReady(SteamP2PManager transport, ulong hostSteamId)
        {
            ReliableTransport reliable = transport?.Reliable;
            if (reliable == null)
                return true;
            return hostSteamId != 0UL &&
                (reliable.HasCommittedChannel(hostSteamId) ||
                 reliable.HasCommittedNativeRoute(hostSteamId));
        }

        private static bool IsCurrentHostReply(CSteamID sender)
        {
            return _clientScope != null && _clientScope.Binding.HostSteamId == sender.m_SteamID &&
                _clientScope.IsCurrent();
        }

        private static void OnHostSaveListReceived(CSteamID senderID, List<HostSaveEntryWire> entries, string selectedFilename)
        {
            if (!IsCurrentHostReply(senderID)) return;
            _awaitingList = false;
            _hostListReceived = true;
            HostSlots = entries ?? new List<HostSaveEntryWire>();
            HostSelectedFilename = selectedFilename;
            CoopMod.Logger.LogInfo(
                $"[HostSaveListSync] Updated: {HostSlots.Count} entries, " +
                $"selected='{HostSelectedFilename ?? "<none>"}'");
            SafeFireUpdated();
        }

        private static void OnHostSaveSelectedReceived(CSteamID senderID, string selectedFilename)
        {
            if (!IsCurrentHostReply(senderID)) return;
            HostSelectedFilename = selectedFilename ?? "";
            CoopMod.Logger.LogInfo($"[HostSaveListSync] Host selection changed: '{HostSelectedFilename}'");
            SafeFireUpdated();
        }

        private static void OnHostSaveListRequestedByClient(CSteamID requester)
        {
            if (!TryCapture(out var scope) || scope.Binding.Role != ActorOperationSessionRole.Host ||
                !scope.Transport.IsCurrentLobbyMember(requester) ||
                !scope.Lobby.IsPeerCompatibilityValidated(requester))
            {
                CoopMod.Logger.LogWarning("[HostSaveListSync] Got HostSaveListRequest but we are not host - ignoring");
                return;
            }

            BuildHostSaveList((entries, currentSelected) =>
            {
                if (scope.IsCurrent() && scope.Transport.IsCurrentLobbyMember(requester) &&
                    scope.Lobby.IsPeerCompatibilityValidated(requester) && scope.IsCurrent())
                    scope.Transport.SendHostSaveList(requester, entries, currentSelected);
            });
        }

        /// <summary>
        /// Re-send the host's current co-op save list after a local slot changes.
        /// </summary>
        public static void HostBroadcastCurrentList()
        {
            if (!TryCapture(out var scope) || scope.Binding.Role != ActorOperationSessionRole.Host)
                return;
            // Building the list can read every save; with nobody to send it to,
            // it is not built.
            if (!HasSaveListRecipient(scope))
                return;

            BuildHostSaveList((entries, currentSelected) =>
            {
                if (!scope.IsCurrent()) return;
                CSteamID lobbyID = new CSteamID(scope.Binding.LobbyId);
                CSteamID localID = new CSteamID(scope.Binding.LocalActorSteamId);
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);

                for (int i = 0; i < memberCount; i++)
                {
                    CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                    if (!scope.IsCurrent()) return;
                    if (memberID != CSteamID.Nil && memberID != localID &&
                        scope.Transport.IsCurrentLobbyMember(memberID) &&
                        scope.Lobby.IsPeerCompatibilityValidated(memberID) && scope.IsCurrent())
                        scope.Transport.SendHostSaveList(memberID, entries, currentSelected);
                }
            });
        }

        /// <summary>
        /// Pushes the host's current save list to one member as soon as its
        /// lobby admission completes. A joining client should receive the list
        /// with the join handshake instead of waiting for its own request/retry
        /// cycle; its request remains only a fallback.
        /// </summary>
        internal static void HostSendCurrentListTo(CSteamID member)
        {
            if (member == CSteamID.Nil || !TryCapture(out var scope) ||
                scope.Binding.Role != ActorOperationSessionRole.Host ||
                !scope.Transport.IsCurrentLobbyMember(member) ||
                !scope.Lobby.IsPeerCompatibilityValidated(member))
                return;
            BuildHostSaveList((entries, currentSelected) =>
            {
                if (scope.IsCurrent() && scope.Transport.IsCurrentLobbyMember(member) &&
                    scope.Lobby.IsPeerCompatibilityValidated(member) && scope.IsCurrent())
                    scope.Transport.SendHostSaveList(member, entries, currentSelected);
            });
        }

        private static bool HasSaveListRecipient(LobbyReadScope scope)
        {
            CSteamID lobbyID = new CSteamID(scope.Binding.LobbyId);
            CSteamID localID = new CSteamID(scope.Binding.LocalActorSteamId);
            int memberCount = SteamMatchmaking.GetNumLobbyMembers(lobbyID);
            for (int i = 0; i < memberCount; i++)
            {
                CSteamID memberID = SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i);
                if (memberID != CSteamID.Nil && memberID != localID &&
                    scope.Transport.IsCurrentLobbyMember(memberID) &&
                    scope.Lobby.IsPeerCompatibilityValidated(memberID))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The host lobby's save rows, read from the save folder moments ago and
        /// still matching it, or null. Reading the folder again verifies every
        /// co-op save, which takes about a second each, so the list sent to the
        /// lobby is built from these rows when they are current.
        /// </summary>
        internal static Func<IList<SaveSlotData>> LoadedHostSlots { get; set; }

        private static void BuildHostSaveList(Action<List<HostSaveEntryWire>, string> onReady)
        {
            IList<SaveSlotData> loaded = null;
            try { loaded = LoadedHostSlots?.Invoke(); }
            catch (Exception) { loaded = null; }
            if (loaded != null)
            {
                BuildHostSaveEntries(loaded, onReady);
                return;
            }
            PlatformSpecific.ReadSaveSlots(slots => BuildHostSaveEntries(slots, onReady));
        }

        private static void BuildHostSaveEntries(IEnumerable<SaveSlotData> slots,
            Action<List<HostSaveEntryWire>, string> onReady)
        {
            {
                try
                {
                    var entries = new List<HostSaveEntryWire>
                    {
                        CreateNewGameEntry()
                    };

                    if (slots != null)
                    {
                        foreach (var s in slots)
                        {
                            if (s == null) continue;
                            if (!Patches.MainMenuPatches.IsMultiplayerSave(s)) continue;
                            bool damaged = GraveyardKeeperCoop.Multiplayer.Persistence
                                    .CheckpointNativeMaterializationStore
                                    .MustUseMaterializationIndex(s.filename_no_extension) &&
                                Patches.CheckpointNativeMaterializationPatches.IsDamagedSlot(s);
                            // Match SaveSelectorPanel's receipt-based rule without
                            // doing receipt lookups for healthy positive-time or
                            // already-damaged rows. Current indexed materializations
                            // can be valid checkpoints at zero or near-zero time.
                            bool currentMaterialized = false;
                            if (!damaged && !(s.game_time > 0.01f) &&
                                GraveyardKeeperCoop.Multiplayer.Persistence
                                    .CheckpointNativeMaterializationStore
                                    .MustUseMaterializationIndex(s.filename_no_extension))
                                currentMaterialized =
                                    Patches.CheckpointNativeMaterializationPatches
                                        .IsCurrentMaterializedSlot(s);
                            if (!damaged && !currentMaterialized &&
                                !(s.game_time > 0.01f)) continue;
                            entries.Add(new HostSaveEntryWire
                            {
                                Filename = s.filename_no_extension ?? "",
                                RealTime = damaged
                                    ? Patches.CheckpointNativeMaterializationPatches
                                        .DamagedSlotDisplayText
                                    : s.real_time ?? "",
                                Stats = damaged
                                    ? Patches.CheckpointNativeMaterializationPatches
                                        .DamagedSlotDetailsText
                                    : s.stats ?? "",
                                // The client's save-list reader refuses a frame with
                                // a non-finite value, so one damaged save must not
                                // blank the whole list: it is sent with zero.
                                GameTime = FiniteOrZero(s.game_time),
                                Version = FiniteOrZero(s.version),
                            });
                        }
                    }

                    string currentSelected = GetHostCurrentlySelectedFilename();
                    onReady?.Invoke(entries, currentSelected);
                }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogError($"[HostSaveListSync] Failed to build HostSaveList: {ex}");
                }
            }
        }

        private static float FiniteOrZero(float value) =>
            float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;

        private static HostSaveEntryWire CreateNewGameEntry()
        {
            return new HostSaveEntryWire
            {
                Filename = "",
                RealTime = "",
                Stats = "",
                GameTime = 0f,
                Version = 0f,
            };
        }

        /// <summary>
        /// Called on the host to broadcast that they just picked a different slot
        /// in their own lobby save selector.
        /// </summary>
        public static void HostBroadcastSelected(string filenameNoExtension)
        {
            if (SteamLobbyManager.Instance == null || !SteamLobbyManager.Instance.IsHost) return;
            try
            {
                SteamP2PManager.Instance.BroadcastHostSaveSelected(filenameNoExtension ?? "");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"[HostSaveListSync] BroadcastHostSaveSelected failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Best-effort lookup of whatever filename the host has currently highlighted
        /// in their lobby UI. LobbyGUI updates this via HostBroadcastSelected -> we
        /// remember it here too so late-joining clients see the right selection.
        /// </summary>
        private static string _hostLocallySelected;
        public static void HostRememberLocalSelection(string filenameNoExtension)
        {
            // This method is called only after an actual click. Empty therefore
            // unambiguously means the host explicitly selected New Game.
            _hostLocallySelected = filenameNoExtension ?? "";
        }
        private static string GetHostCurrentlySelectedFilename() => _hostLocallySelected;

        private static void SafeFireUpdated()
        {
            try { OnUpdated?.Invoke(); }
            catch (Exception ex) { CoopMod.Logger.LogWarning($"[HostSaveListSync] OnUpdated handler threw: {ex.Message}"); }
        }
    }
}
