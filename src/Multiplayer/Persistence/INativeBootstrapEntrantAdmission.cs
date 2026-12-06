using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The enrollment coordinator's view of one strictly admitted entrant: its
    /// owner Steam ID and exact binding only. The binding is the enrollment's
    /// admission owner token, its identity (the bootstrap or the newcomer
    /// enrollment), and its base (H1 or the campaign head). The owner that
    /// supplied the admission adapter keeps the concrete content receipt it
    /// publishes.
    /// </summary>
    internal interface INativeBootstrapEntrantAdmission
    {
        ulong OwnerSteamId { get; }
        bool IsBoundTo(object owner, Guid enrollmentId,
            CampaignRevisionReference baseReference);
    }
}
