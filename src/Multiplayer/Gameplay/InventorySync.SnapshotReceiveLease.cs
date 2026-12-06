using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // The receive lease and its passive terminal predicate are shared by
        // SnapshotReceive, SnapshotApply and SnapshotSend. They live in their
        // own partial file so every harness that links one of those callers
        // also compiles the exact lease shape and fence, instead of linking
        // the whole receive partial or stubbing a second definition.
        private sealed class SnapshotReceiveLease
        {
            internal OnlineCoopManager Online;
            internal InventorySync Sync;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal object SubscriptionCycle;
            internal ActorOperationSessionBinding Session;
            internal SteamIdCharacterHandle LocalActorHandle;
            internal CharacterHandleContinuation LocalActorContinuation;
            internal SteamIdCharacterHandle SenderHandle;
            internal CharacterHandleContinuation SenderContinuation;
            internal CSteamID Sender;
            internal object Game;
            internal GameSave Save;
            internal object WorldRoot;
            internal WorldGameObject LocalActor;
            internal WorldGameObject RegisteredLocalActor;
            internal DropsList DropList;
            internal List<DropResGameObject> DropObjects;
            internal ulong CharacterSessionGeneration;
            internal bool LocalIsHost;
            internal ulong ReceiveOperationGeneration;
            // Typed-campaign evidence of the exact transport/session this
            // snapshot was admitted through. A session with no typed campaign
            // keeps the context-only checks; a typed session whose head cannot
            // be authenticated is retained as typed without a binding and the
            // apply is refused rather than widened.
            internal bool TypedCampaignSession;
            internal CampaignOperationBinding CampaignBinding;
        }

        // Passive terminal fence only: no Steam account, lobby membership, or
        // actor-resolution query is allowed after this comparison. It is used
        // after callback-capable admission queries and at per-child native Item
        // materialization boundaries to catch replaced world/session objects.
        private bool IsSnapshotReceiveLeasePassiveCurrent(SnapshotReceiveLease lease)
        {
            if (!InventorySnapshotV2Codec.EnsureFieldCoverage() ||
                lease == null || !isSyncEnabled || !MainGame.game_started ||
                !isActiveAndEnabled ||
                !ReferenceEquals(InventorySync.Instance, lease.Sync) ||
                !ReferenceEquals(lease.Sync, this) ||
                !ReferenceEquals(receiverSubscriptionCycle, lease.SubscriptionCycle) ||
                !ReferenceEquals(receiverSubscriptionTransport, lease.Transport) ||
                !lease.Online.IsOnlineCoopEnabled ||
                !ReferenceEquals(OnlineCoopManager.Instance, lease.Online) ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport) ||
                !ReferenceEquals(SteamLobbyManager.Instance, lease.Lobby) ||
                !ReferenceEquals(MainGame.me, lease.Game) ||
                !ReferenceEquals(MainGame.me?.save, lease.Save) ||
                !ReferenceEquals(MainGame.me?.world_root, lease.WorldRoot) ||
                !ReferenceEquals(MainGame.me?.player, lease.LocalActor) ||
                !ReferenceEquals(lease.Online.LocalPlayerComponent?.wgo,
                    lease.RegisteredLocalActor) ||
                !ReferenceEquals(DropsList.me, lease.DropList) ||
                !ReferenceEquals(lease.DropList?.drops, lease.DropObjects) ||
                !lease.Lobby.IsInLobby ||
                lease.Lobby.CurrentLobbyID.m_SteamID != lease.Session.LobbyId ||
                SteamIdCharacterResolver.SessionGeneration != lease.CharacterSessionGeneration ||
                !lease.Transport.IsStateReceiverSessionBound(lease.Session) ||
                lease.Online.IsHost != lease.LocalIsHost ||
                !SteamIdCharacterResolver.TryResume(
                    lease.LocalActorContinuation,
                    out SteamIdCharacterHandle resumedHandle,
                    out CharacterHandleFailure _) ||
                resumedHandle == null ||
                resumedHandle.SteamId != lease.Session.LocalActorSteamId ||
                !ReferenceEquals(resumedHandle, lease.LocalActorHandle) ||
                !SteamIdCharacterResolver.TryResume(
                    lease.SenderContinuation,
                    out SteamIdCharacterHandle resumedSenderHandle,
                    out CharacterHandleFailure _) ||
                resumedSenderHandle == null ||
                resumedSenderHandle.SteamId != lease.Sender.m_SteamID ||
                !ReferenceEquals(resumedSenderHandle, lease.SenderHandle))
                return false;

            // TryResume is registry-local and callback-free. End with exact
            // presentation references after it so no later actor query can
            // silently authorize a replacement under the same Steam ID.
            return ReferenceEquals(MainGame.me?.player, lease.LocalActor) &&
                   ReferenceEquals(lease.Online.LocalPlayerComponent?.wgo,
                       lease.RegisteredLocalActor);
        }
    }
}
