using System;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Shared session and native-identity helpers used by the schedule/story
    /// walk receivers and by canonical Flow placement. Kept in its own partial
    /// so the production receive glue can run in the native-boundary harness.
    /// </summary>
    public partial class SpawnSync
    {
        private const byte PayloadVersion = 6;
        private const byte SubCanonicalFlowPlacement = 3;

        internal static bool IsApplyingCanonicalFlowPlacement { get; private set; }

        private void ResetNpcWalkState()
        {
            ResetScheduleWalks();
            ResetStoryWalks();
        }

        private static byte[] SerializeFlowPlacement(
            byte subType,
            uint sequence,
            WorldGameObject wgo,
            string gdPointTag,
            bool active,
            bool routeCompleted)
        {
            using (var stream = new MemoryStream(128))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writer.Write(wgo.unique_id);
                writer.Write(wgo.obj_id ?? "");
                writer.Write(wgo.custom_tag ?? "");
                writer.Write(gdPointTag ?? "");
                writer.Write(active);
                writer.Write(routeCompleted);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static WorldGameObject ResolveFlowPlacementWgo(
            long uniqueId,
            string objId,
            string customTag,
            out NativeWgoIdResolver.Binding binding)
        {
            return SpawnSyncNativeTargetPolicy.TryResolveFlowPlacementTarget(
                    uniqueId, objId, customTag,
                    out WorldGameObject target, out binding)
                ? target
                : null;
        }

        private static bool EnsureCurrentFlowTarget(
            ref NativeWgoIdResolver.Binding binding,
            WorldGameObject target)
        {
            if (!NativeWgoIdResolver.TryRefreshBinding(binding,
                    out NativeWgoIdResolver.Binding current) ||
                !ReferenceEquals(current.Target, target)) return false;
            binding = current;
            return true;
        }

        private static bool IsCurrentFlowOperation(
            ref NativeWgoIdResolver.Binding binding,
            WorldGameObject target,
            Func<bool> operationCurrent)
        {
            return EnsureCurrentFlowTarget(ref binding, target) &&
                   (operationCurrent == null || operationCurrent());
        }

        private Func<string> CaptureSenderSessionGuard(
            CSteamID senderID,
            bool senderIsHost,
            object operation)
        {
            CSteamID lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            bool admittedAsHost = OnlineCoopManager.Instance?.IsHost == true;
            return () => SpawnSyncSenderSession.RefusalReason(
                lobbyID != CSteamID.Nil &&
                    SteamLobbyManager.Instance?.CurrentLobbyID == lobbyID,
                (OnlineCoopManager.Instance?.IsHost == true) == admittedAsHost,
                senderIsHost
                    ? IsExpectedHost(senderID)
                    : IsCurrentLobbyMember(lobbyID, senderID),
                IsSyncSequenceOperationCurrent(operation));
        }

        private static bool IsCurrentLobbyMember(CSteamID lobbyID, CSteamID member)
        {
            if (lobbyID == CSteamID.Nil || member == CSteamID.Nil) return false;
            int count = SteamLobbyManager.Instance?.GetLobbyMemberCount() ?? 0;
            for (int i = 0; i < count; i++)
            {
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobbyID, i) == member) return true;
            }
            return false;
        }

        private static bool IsExpectedHost(CSteamID senderID)
        {
            CSteamID lobbyID = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            return lobbyID != CSteamID.Nil &&
                   SteamMatchmaking.GetLobbyOwner(lobbyID) == senderID;
        }
    }
}
