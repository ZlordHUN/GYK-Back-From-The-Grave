using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The drop-serial mark of a running join. The host reads it from its live
    /// drop identity ledger for the account it is admitting; the joiner holds
    /// it for the exact admitted session, and the drop lifetime that session
    /// acquires continues the account's serial from it. Source harnesses of
    /// the join route link neither the ledger nor this partial.
    /// </summary>
    public partial class SteamP2PManager
    {
        partial void ReadDropSerialHighWater(ActorOperationSessionBinding session,
            ulong joinerSteamId, ref uint highWaterSerial)
        {
            CombatSync ledger = CombatSync.Instance;
            highWaterSerial = ledger != null &&
                ledger.TryGetDropSerialHighWater(joinerSteamId, out uint known) ? known : 0U;
        }

        partial void AdmitDropSerialHighWater(ActorOperationSessionBinding session,
            ulong actorSteamId, uint highWaterSerial)
        {
            // The ledger key is this exact session object, so a later session
            // never reads the mark; a mark that names another account than
            // this session's own is refused at the ledger.
            if (session != null)
                DropSerialAdmission.TryRemember(session, session.LocalActorSteamId,
                    actorSteamId, highWaterSerial);
        }
    }
}
