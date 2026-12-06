using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One client's receiver-ready request in the owner-authored application
    /// session. This is not a baseline application acknowledgement or a durable
    /// checkpoint identity. Parsing alone grants no sender authority.
    /// </summary>
    public sealed class StateReceiverReady
    {
        private StateReceiverReady(ulong lobby, ulong host, ulong epoch, ulong actor, ulong request)
        {
            LobbyId = lobby;
            HostSteamId = host;
            SessionEpoch = epoch;
            ActorSteamId = actor;
            RequestId = request;
        }

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong ActorSteamId { get; }
        public ulong RequestId { get; }

        // The host and the client share this namespace, not their local actor.
        public bool MatchesSession(ActorOperationSessionBinding binding) =>
            binding != null && binding.LobbyId == LobbyId &&
            binding.HostSteamId == HostSteamId && binding.Epoch == SessionEpoch;

        public static bool TryCreate(
            ActorOperationSessionBinding binding, ulong requestId, out StateReceiverReady record)
        {
            record = null;
            return EnsureRecordTypeCoverage() && binding != null && binding.Role == ActorOperationSessionRole.Client &&
                TryCreateDecoded(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                    binding.LocalActorSteamId, requestId, out record);
        }

        internal static bool TryCreateDecoded(
            ulong lobby, ulong host, ulong epoch, ulong actor, ulong request,
            out StateReceiverReady record)
        {
            record = null;
            if (!EnsureRecordTypeCoverage() || lobby == 0UL || host == 0UL || epoch == 0UL ||
                actor == 0UL || actor == host || request == 0UL)
                return false;
            record = new StateReceiverReady(lobby, host, epoch, actor, request);
            return true;
        }

        internal static bool EnsureRecordTypeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.StateReceiverReadyPayloadId,
                typeof(StateReceiverReady));

        internal bool EnsureEnvelopeCoverage() =>
            EnsureRecordTypeCoverage() &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.StateReceiverReadyPayloadId, GetType());
    }
}
