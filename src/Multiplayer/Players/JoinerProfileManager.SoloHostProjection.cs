namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class JoinerProfileManager
    {
        /// <summary>
        /// Publishes the exact solo-host projection for one admitted native
        /// startup. The guarded claim stays with the receipt until it commits or
        /// retires so only that receipt can clear an incomplete projection.
        /// </summary>
        partial void AdmitSoloHostProjection(PlayerComponent exactComponent,
            object operationClaim, System.Func<bool> isCurrent, ref bool admitted)
        {
            Network.OnlineCoopManager online = Network.OnlineCoopManager.Instance;
            if (online == null ||
                !online.EnableSoloHostProjectionForNativeStartup(
                    exactComponent, operationClaim, isCurrent))
                return;
            admitted = true;
        }

        partial void CommitSoloHostProjection(object operationClaim,
            Network.OnlineCoopManager exactOnline)
        {
            exactOnline?.ReleaseSoloHostProjectionClaim(operationClaim);
        }

        partial void RetireSoloHostProjection(object operationClaim,
            Network.OnlineCoopManager exactOnline)
        {
            exactOnline?.ClearSoloHostProjection(operationClaim);
        }
    }
}
