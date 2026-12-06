namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The station source the host composition gives the station lease route
    /// (decision AK). It asks the live craft lane, CraftSync.TryDecideStationLeaseForRoute,
    /// which decides the request with the lane's own gates and writes a grant
    /// through the lane's own revision allocator. It keeps no state of its own.
    /// When no craft lane exists, every request is answered Unreadable, which
    /// the route answers as Indeterminate.
    /// </summary>
    internal sealed class CraftLeaseStationReader : ICraftLeaseStations
    {
        /// <summary>The reader the host composition is built with.</summary>
        internal static readonly ICraftLeaseStations Live = new CraftLeaseStationReader();

        private CraftLeaseStationReader()
        {
        }

        public CraftLeaseStationAnswer Decide(ulong requesterSteamId, CraftLeaseRequest request)
        {
            var answer = new CraftLeaseStationAnswer { Status = CraftLeaseStationStatus.Unreadable };
            CraftSync sync = CraftSync.Instance;
            if (sync == null)
                return answer;

            answer.Status = sync.TryDecideStationLeaseForRoute(requesterSteamId, request.UniqueId, request.ObjId,
                request.PosX, request.PosY, request.PosZ, request.CraftId, request.Intent,
                out CraftLeaseVerdict verdict, out uint revision);
            answer.Verdict = verdict;
            answer.Revision = revision;
            return answer;
        }
    }
}
