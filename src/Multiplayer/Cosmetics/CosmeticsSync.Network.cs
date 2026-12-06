using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CosmeticsSync
    {
        private sealed class RemoteAppearance
        {
            internal CharacterCosmeticsState State;
            internal CosmeticsPeerAdmission Admission;
            internal OnlineCoopManager Online;
            internal object Epoch;
        }
        private PlayerCosmetics _remoteCosmetics;
        private PlayerCosmeticsDriver _remoteDriver;
        private object remoteCosmeticsEpoch = new object();
        private readonly Dictionary<ulong, RemoteAppearance> remoteCosmeticsByPeer = new Dictionary<ulong, RemoteAppearance>();
        private readonly Dictionary<ulong, PlayerCosmeticsDriver> remoteDriversByPeer = new Dictionary<ulong, PlayerCosmeticsDriver>();

        public PlayerCosmetics RemoteCosmetics
        {
            get
            {
                var peer = OnlineCoopManager.Instance?.RemotePlayerSteamID ?? CSteamID.Nil;
                return remoteCosmeticsByPeer.TryGetValue(peer.m_SteamID, out var receipt) &&
                    IsRemoteAppearanceCurrent(receipt) ? ToPlayerCosmetics(receipt.State) : null;
            }
        }

        private static PlayerCosmetics ToPlayerCosmetics(CharacterCosmeticsState state) => new PlayerCosmetics
        {
            PantsColor = state.PantsColor, ShirtColor = state.ShirtColor, HairColor = state.HairColor,
            SkinTone = state.SkinTone, EyeColor = state.EyeColor, PantsTone = state.PantsTone,
            ShirtTone = state.ShirtTone, HairTone = state.HairTone, SkinShade = state.SkinShade, EyeTone = state.EyeTone
        };

        private void ClearRemoteAppearanceReceipts()
        {
            remoteCosmeticsEpoch = new object();
            remoteCosmeticsByPeer.Clear();
            _remoteCosmetics = null;
        }

        private bool IsRemoteAppearanceCurrent(RemoteAppearance receipt) =>
            receipt != null && ReferenceEquals(Instance, this) && ReferenceEquals(remoteCosmeticsEpoch, receipt.Epoch) &&
            ReferenceEquals(OnlineCoopManager.Instance, receipt.Online) && CharacterCosmeticsState.EnsureCoverage() &&
            receipt.Admission.Manager.IsCosmeticsPeerAdmissionCurrent(receipt.Admission);

        private bool HasCurrentRemoteCosmetics(CSteamID peer) =>
            remoteCosmeticsByPeer.TryGetValue(peer.m_SteamID, out var receipt) && IsRemoteAppearanceCurrent(receipt);

        private void RefreshPrimaryRemoteCosmetics(CSteamID peer)
        {
            _remoteCosmetics = remoteCosmeticsByPeer.TryGetValue(peer.m_SteamID, out var receipt) &&
                IsRemoteAppearanceCurrent(receipt) ? ToPlayerCosmetics(receipt.State) : null;
        }

        public void SetRemotePlayerDriver(PlayerCosmeticsDriver driver)
        {
            var peer = OnlineCoopManager.Instance?.RemotePlayerSteamID ?? CSteamID.Nil;
            if (peer != CSteamID.Nil) SetRemotePlayerDriver(peer, driver);
            else if (driver == null) _remoteDriver = null;
        }

        public void SetRemotePlayerDriver(CSteamID peer, PlayerCosmeticsDriver driver)
        {
            if (peer == CSteamID.Nil) { SetRemotePlayerDriver(driver); return; }
            if (driver == null)
            {
                remoteDriversByPeer.Remove(peer.m_SteamID);
                if (OnlineCoopManager.Instance?.RemotePlayerSteamID == peer) _remoteDriver = null;
                return;
            }
            object epoch = remoteCosmeticsEpoch;
            var online = OnlineCoopManager.Instance;
            var manager = SteamP2PManager.Instance;
            remoteDriversByPeer.TryGetValue(peer.m_SteamID, out var previous);
            if (manager == null || !manager.TryCaptureCosmeticsPeer(peer, out var admission) ||
                !ReferenceEquals(epoch, remoteCosmeticsEpoch) || !ReferenceEquals(online, OnlineCoopManager.Instance) ||
                !ReferenceEquals(Instance, this) || !manager.IsCosmeticsPeerAdmissionCurrent(admission) ||
                (remoteDriversByPeer.TryGetValue(peer.m_SteamID, out var current) ? !ReferenceEquals(previous, current) : previous != null)) return;
            remoteDriversByPeer[peer.m_SteamID] = driver;
            if (online?.RemotePlayerSteamID == peer) _remoteDriver = driver;
            if (remoteCosmeticsByPeer.TryGetValue(peer.m_SteamID, out var receipt)) ApplyRemoteAppearance(peer, receipt, driver);
        }

        public void RemoveRemotePlayerDriver(CSteamID peer)
        {
            if (peer == CSteamID.Nil) return;
            remoteDriversByPeer.Remove(peer.m_SteamID);
            remoteCosmeticsByPeer.Remove(peer.m_SteamID);
            if (OnlineCoopManager.Instance?.RemotePlayerSteamID == peer)
            { _remoteDriver = null; _remoteCosmetics = null; }
        }

        /// <summary>
        /// Release a driver owned by one exact avatar record. A delayed release
        /// from an old admission must not remove its successor's driver or the
        /// successor's peer-scoped appearance receipt.
        /// </summary>
        public void RemoveRemotePlayerDriver(CSteamID peer, PlayerCosmeticsDriver expectedDriver)
        {
            if (peer == CSteamID.Nil || expectedDriver == null ||
                !remoteDriversByPeer.TryGetValue(
                    peer.m_SteamID,
                    out PlayerCosmeticsDriver current) ||
                !ReferenceEquals(current, expectedDriver))
            {
                return;
            }

            remoteDriversByPeer.Remove(peer.m_SteamID);
            if (OnlineCoopManager.Instance?.RemotePlayerSteamID == peer &&
                ReferenceEquals(_remoteDriver, expectedDriver))
            {
                _remoteDriver = null;
            }

            // A departing actor can be revoked before its avatar callback. In
            // that case the old peer receipt is no longer authorized either;
            // preserve a current successor receipt, but discard this stale one.
            if (remoteCosmeticsByPeer.TryGetValue(
                    peer.m_SteamID,
                    out RemoteAppearance receipt) &&
                !IsRemoteAppearanceCurrent(receipt))
            {
                remoteCosmeticsByPeer.Remove(peer.m_SteamID);
                if (OnlineCoopManager.Instance?.RemotePlayerSteamID == peer)
                    _remoteCosmetics = null;
            }
        }

        private void ApplyRemoteAppearance(CSteamID peer, RemoteAppearance receipt, PlayerCosmeticsDriver driver)
        {
            if (driver == null || !IsRemoteAppearanceCurrent(receipt) ||
                !remoteCosmeticsByPeer.TryGetValue(peer.m_SteamID, out var current) || !ReferenceEquals(current, receipt) ||
                !remoteDriversByPeer.TryGetValue(peer.m_SteamID, out var currentDriver) || !ReferenceEquals(currentDriver, driver)) return;
            driver.SetCosmetics(ToPlayerCosmetics(receipt.State));
        }

        private void OnCosmeticsReceived(CSteamID senderID, byte[] cosmeticsData)
        {
            try
            {
                object epoch = remoteCosmeticsEpoch;
                var online = OnlineCoopManager.Instance;
                var manager = SteamP2PManager.Instance;
                remoteCosmeticsByPeer.TryGetValue(senderID.m_SteamID, out var previous);
                remoteDriversByPeer.TryGetValue(senderID.m_SteamID, out var expectedDriver);
                if (!CharacterCosmeticsState.TryDecode(cosmeticsData, out var state) || manager == null ||
                    !manager.TryCaptureCosmeticsPeer(senderID, out var admission)) return;
                var receipt = new RemoteAppearance { State = state, Admission = admission, Online = online, Epoch = epoch };
                string senderName = SteamFriends.GetFriendPersonaName(senderID);
                CoopMod.Logger.LogInfo($"{LogPrefix} Received cosmetics from {senderName}");
                if (!IsRemoteAppearanceCurrent(receipt) ||
                    (remoteDriversByPeer.TryGetValue(senderID.m_SteamID, out var currentDriver) ? !ReferenceEquals(currentDriver, expectedDriver) : expectedDriver != null) ||
                    (remoteCosmeticsByPeer.TryGetValue(senderID.m_SteamID, out var current) ? !ReferenceEquals(current, previous) : previous != null)) return;
                remoteCosmeticsByPeer[senderID.m_SteamID] = receipt;
                if (online?.RemotePlayerSteamID == senderID) _remoteCosmetics = ToPlayerCosmetics(state);
                if (remoteDriversByPeer.TryGetValue(senderID.m_SteamID, out var driver)) ApplyRemoteAppearance(senderID, receipt, driver);
                if (!IsRemoteAppearanceCurrent(receipt) || !remoteCosmeticsByPeer.TryGetValue(senderID.m_SteamID, out current) ||
                    !ReferenceEquals(current, receipt)) return;
                if (loadingSynchronizationActive && IsLoadingSynchronizationReady(loadingExpectedPeers.Count, out _) &&
                    IsRemoteAppearanceCurrent(receipt) && remoteCosmeticsByPeer.TryGetValue(senderID.m_SteamID, out current) && ReferenceEquals(current, receipt))
                    loadingSynchronizationActive = false;
            }
            catch (Exception ex) { CoopMod.Logger.LogError($"{LogPrefix} Error processing cosmetics: {ex.Message}"); }
        }
    }
}
