using System;
using System.Collections.Generic;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Keeps the vanilla saving ledger visible for the full duration of a
    /// mod-initiated manual save and mirrors that state to every lobby peer.
    /// </summary>
    public static class ManualSaveIndicatorSync
    {
        private const float SaveActivityTimeoutSeconds = 180f;

        private static readonly Dictionary<ulong, float> RemoteSaveStartedAt =
            new Dictionary<ulong, float>();
        private static readonly List<ulong> ExpiredPeers = new List<ulong>();

        private static int localSaveDepth;
        private static float localSaveStartedAt;
        private static bool ownsIndicator;
        private static GUIElements ownsIndicatorGui;
        private static object localSaveEpoch = new object();

        internal sealed class LocalSaveLease
        {
            internal readonly object Epoch;
            internal readonly GUIElements GuiOwner;
            internal readonly ulong LobbyId;
            internal readonly bool WasInLobby;
            internal readonly ulong CharacterSessionGeneration;
            internal int Ended;

            internal LocalSaveLease(object epoch, GUIElements guiOwner,
                ulong lobbyId, bool wasInLobby, ulong characterSessionGeneration)
            {
                Epoch = epoch;
                GuiOwner = guiOwner;
                LobbyId = lobbyId;
                WasInLobby = wasInLobby;
                CharacterSessionGeneration = characterSessionGeneration;
            }
        }

        public static void BeginLocal()
        {
            localSaveDepth++;
            localSaveStartedAt = Time.realtimeSinceStartup;

            if (localSaveDepth == 1)
            {
                CoopMod.Logger.LogInfo("[ManualSaveIndicator] Local manual save started");
                Broadcast(true);
            }

            RefreshIndicator();
        }

        public static void EndLocal()
        {
            EndLocalCore(true);
        }

        private static void EndLocalCore(bool updateCurrentContext)
        {
            if (localSaveDepth <= 0)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSaveIndicator] Ignored unmatched local save completion");
                return;
            }

            localSaveDepth--;
            if (localSaveDepth == 0)
            {
                CoopMod.Logger.LogInfo("[ManualSaveIndicator] Local manual save completed");
                if (updateCurrentContext)
                    Broadcast(false);
                else
                {
                    // Relinquish ownership bookkeeping without refreshing the
                    // replacement UI. A later reset/remote transition must not
                    // mistake this abandoned indicator for its own activity.
                    ownsIndicator = false;
                    ownsIndicatorGui = null;
                }
            }

            if (updateCurrentContext)
                RefreshIndicator();
        }

        /// <summary>
        /// Begin a tracked manual save whose delayed callback may arrive after a
        /// lobby reset or indicator timeout. Its lease can only end the local
        /// indicator generation in which it began.
        /// </summary>
        internal static LocalSaveLease BeginTrackedLocal()
        {
            object epoch = localSaveEpoch;
            int priorDepth = localSaveDepth;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            bool wasInLobby = lobby?.IsInLobby == true;
            ulong lobbyId = wasInLobby ? lobby.CurrentLobbyID.m_SteamID : 0UL;
            var lease = new LocalSaveLease(epoch, GUIElements.me, lobbyId,
                wasInLobby, SteamIdCharacterResolver.SessionGeneration);
            try
            {
                BeginLocal();
                return lease;
            }
            catch
            {
                if (ReferenceEquals(epoch, localSaveEpoch) && localSaveDepth > priorDepth)
                {
                    localSaveDepth = priorDepth;
                    if (priorDepth == 0)
                    {
                        try { Broadcast(false); }
                        catch { }
                    }
                    try { RefreshIndicator(); }
                    catch { }
                }
                Interlocked.Exchange(ref lease.Ended, 1);
                throw;
            }
        }

        internal static bool EndTrackedLocal(LocalSaveLease lease)
        {
            return EndTrackedLocal(lease, true);
        }

        /// <summary>
        /// End an operation without allowing a stale gameplay/UI lifetime to
        /// broadcast or refresh the successor context's saving indicator.
        /// </summary>
        internal static bool EndTrackedLocal(LocalSaveLease lease,
            bool allowCurrentUiEffects)
        {
            if (lease == null || Interlocked.Exchange(ref lease.Ended, 1) != 0)
                return false;

            if (!ReferenceEquals(lease.Epoch, localSaveEpoch))
                return false;

            bool sameContext = false;
            try
            {
                SteamLobbyManager lobby = SteamLobbyManager.Instance;
                bool currentInLobby = lobby?.IsInLobby == true;
                ulong currentLobbyId = currentInLobby ? lobby.CurrentLobbyID.m_SteamID : 0UL;
                sameContext = currentInLobby == lease.WasInLobby &&
                    currentLobbyId == lease.LobbyId &&
                    SteamIdCharacterResolver.SessionGeneration == lease.CharacterSessionGeneration &&
                    ReferenceEquals(GUIElements.me, lease.GuiOwner);
            }
            catch
            {
                // The accounting lease is still consumed below, but a failed
                // UI/session lookup must never touch the current context.
            }
            EndLocalCore(allowCurrentUiEffects && sameContext);
            return true;
        }

        public static void HandleRemote(CSteamID sender, ref MsgReader reader)
        {
            object epoch = localSaveEpoch;
            var manager = SteamP2PManager.Instance;
            var lobby = SteamLobbyManager.Instance;
            var gui = GUIElements.me;
            if (!ManualSaveActivityCodec.TryRead(ref reader, out bool active) ||
                manager == null || lobby == null || !SteamManager.Initialized ||
                !manager.TryGetStateReceiverSession(out ActorOperationSessionBinding session) ||
                sender == CSteamID.Nil || sender.m_SteamID == session.LocalActorSteamId ||
                !manager.IsCurrentLobbyMember(sender) || !lobby.IsPeerCompatibilityValidated(sender)) return;
            float now = Time.realtimeSinceStartup;
            Func<bool> current = () => ReferenceEquals(GUIElements.me, gui) &&
                IsActivityContextCurrent(epoch, manager, lobby, session) &&
                !manager.IsPeerReleased(sender) && lobby.HasCachedPeerCompatibility(sender.m_SteamID) &&
                (session.Role != ActorOperationSessionRole.Host || lobby.HasCompletedHostPeerAdmission(sender));
            if (!current()) return;
            if (active)
            {
                RemoteSaveStartedAt[sender.m_SteamID] = now;
                CoopMod.Logger.LogInfo(
                    $"[ManualSaveIndicator] Peer {sender} started a manual save");
            }
            else
            {
                RemoteSaveStartedAt.Remove(sender.m_SteamID);
                CoopMod.Logger.LogInfo(
                    $"[ManualSaveIndicator] Peer {sender} completed a manual save");
            }

            if (gui != null && current()) RefreshIndicator(gui, current);
        }

        private static bool IsActivityContextCurrent(object epoch, SteamP2PManager manager,
            SteamLobbyManager lobby, ActorOperationSessionBinding session) =>
            ManualSaveActivityCodec.EnsureCoverage() && SteamManager.Initialized &&
            ReferenceEquals(epoch, localSaveEpoch) && ReferenceEquals(SteamP2PManager.Instance, manager) &&
            ReferenceEquals(SteamLobbyManager.Instance, lobby) && lobby.IsInLobby &&
            session != null && lobby.CurrentLobbyID.m_SteamID == session.LobbyId &&
            manager.IsStateReceiverSessionBound(session) &&
            ActorOperationSession.TryGetCurrent(session.LobbyId, session.LocalActorSteamId, session.HostSteamId,
                out var current, out _) && ReferenceEquals(current, session);

        public static void Update()
        {
            ManualSaveNativeWriteCoordinator.Tick();

            float now = Time.realtimeSinceStartup;
            bool stateChanged = false;

            if (localSaveDepth > 0 &&
                now - localSaveStartedAt >= SaveActivityTimeoutSeconds)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSaveIndicator] Local save activity timed out; clearing indicator");
                localSaveDepth = 0;
                localSaveEpoch = new object();
                Broadcast(false);
                stateChanged = true;
            }

            ExpiredPeers.Clear();
            foreach (KeyValuePair<ulong, float> entry in RemoteSaveStartedAt)
            {
                if (now - entry.Value >= SaveActivityTimeoutSeconds)
                    ExpiredPeers.Add(entry.Key);
            }

            for (int i = 0; i < ExpiredPeers.Count; i++)
            {
                ulong peer = ExpiredPeers[i];
                RemoteSaveStartedAt.Remove(peer);
                CoopMod.Logger.LogWarning(
                    $"[ManualSaveIndicator] Peer {peer} save activity timed out");
                stateChanged = true;
            }

            if (stateChanged || IsAnySaveActive())
                RefreshIndicator();
        }

        public static void OnPeerLeftLobby(CSteamID peer)
        {
            if (peer != CSteamID.Nil && RemoteSaveStartedAt.Remove(peer.m_SteamID))
                RefreshIndicator();
        }

        public static void Reset()
        {
            bool hadActivity = localSaveDepth > 0 || RemoteSaveStartedAt.Count > 0;
            localSaveDepth = 0;
            localSaveEpoch = new object();
            localSaveStartedAt = 0f;
            RemoteSaveStartedAt.Clear();
            ExpiredPeers.Clear();

            if (hadActivity || ownsIndicator)
                RefreshIndicator();
        }

        private static bool IsAnySaveActive()
        {
            return localSaveDepth > 0 || RemoteSaveStartedAt.Count > 0;
        }

        private static void RefreshIndicator(GUIElements expectedGui = null, Func<bool> current = null)
        {
            bool shouldShow = IsAnySaveActive();
            GUIElements gui = expectedGui ?? GUIElements.me;
            DiskIndicatorGUI indicator = gui?.disk_indicator;

            if (indicator == null || current != null && !current())
                return;

            if (shouldShow)
            {
                ownsIndicator = true;
                ownsIndicatorGui = gui;
                if (!indicator.gameObject.activeSelf)
                    gui.ShowSavingStatus(true);
            }
            else if (ownsIndicator)
            {
                // PlatformSpecific also hides the indicator immediately before its
                // callback. Calling this again is harmless and restores a remote
                // save if another peer is still active.
                if (ReferenceEquals(ownsIndicatorGui, gui))
                    gui.ShowSavingStatus(false);
                if (current != null && !current()) return;
                ownsIndicator = false;
                ownsIndicatorGui = null;
            }
        }

        private static void Broadcast(bool active)
        {
            if (!SteamManager.Initialized ||
                SteamLobbyManager.Instance?.IsInLobby != true)
            {
                return;
            }

            try
            {
                object epoch = localSaveEpoch;
                var manager = SteamP2PManager.Instance;
                var lobby = SteamLobbyManager.Instance;
                var reliable = manager?.Reliable;
                byte[] frame = ManualSaveActivityCodec.Write(active);
                if (frame == null || reliable == null ||
                    !manager.TryGetStateReceiverSession(out ActorOperationSessionBinding session)) return;
                var peers = new List<CSteamID>();
                int count = lobby.GetLobbyMemberCount();
                if (count < 1 || count > 4) return;
                for (int i = 0; i < count; i++)
                {
                    var peer = SteamMatchmaking.GetLobbyMemberByIndex(lobby.CurrentLobbyID, i);
                    if (peer.m_SteamID == session.LocalActorSteamId) continue;
                    if (peer == CSteamID.Nil || peers.Contains(peer) || !manager.IsCurrentLobbyMember(peer) ||
                        !lobby.IsPeerCompatibilityValidated(peer)) return;
                    peers.Add(peer);
                }
                if (!IsActivityContextCurrent(epoch, manager, lobby, session)) return;
                reliable.TryQueueGuardedBatch(peers, frame, 0, () =>
                {
                    if (!IsActivityContextCurrent(epoch, manager, lobby, session) ||
                        !ReferenceEquals(manager.Reliable, reliable) || active != (localSaveDepth > 0)) return false;
                    foreach (var peer in peers)
                        if (manager.IsPeerReleased(peer) || !lobby.HasCachedPeerCompatibility(peer.m_SteamID) ||
                            session.Role == ActorOperationSessionRole.Host && !lobby.HasCompletedHostPeerAdmission(peer)) return false;
                    return true;
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[ManualSaveIndicator] Failed to broadcast save activity: {ex.Message}");
            }
        }
    }
}
