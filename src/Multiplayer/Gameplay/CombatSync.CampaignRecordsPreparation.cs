using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class CombatSync
    {
        // Attach the real session-owned claim book before campaign receipts are restored. This establishes lifetime
        // custody only; it does not enable CombatSync or publish any drop state. Kept in its own production partial so
        // unrelated inventory harnesses do not need host-session boundaries merely to compile the drop adapter.
        internal bool TryPrepareCampaignRecordsRestore()
        {
            if (!ReferenceEquals(CombatSync.Instance, this) || !IsHost) return false;
            SteamP2PManager transport = SteamP2PManager.ExistingInstance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (session?.Role != ActorOperationSessionRole.Host || session.LocalActorSteamId == 0UL ||
                session.LocalActorSteamId != session.HostSteamId ||
                !transport.IsCurrentWorldEntryAdmissionSession(session) ||
                MainGame.game_started && transport.HasPeersEnteredCurrentWorld(session)) return false;
            return TryAcquireDropIdentityLifetime(allowDisabled: true);
        }
    }
}
