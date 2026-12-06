using System;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The host's live inputs for worker.zombie:v1 (notes FI, FL, FM): the station reads and the on-behalf start, and the
    /// host clock. The composition reads <see cref="Current"/> when it registers the route. A composition without installed
    /// seams refuses every creation.
    /// </summary>
    internal sealed class ZombieWorkerHostSeams
    {
        public static readonly ZombieWorkerHostSeams Unavailable = new ZombieWorkerHostSeams(null, null, null);

        private static ZombieWorkerHostSeams installed = Unavailable;

        public ZombieWorkerHostSeams(IZombieWorkerStations stations, Func<float> clockSeconds)
            : this(stations, clockSeconds, null)
        {
        }

        /// <param name="announceNotice">Sends one encoded host notice to the members (notes FI, FL, FQ). Null sends nothing.</param>
        public ZombieWorkerHostSeams(IZombieWorkerStations stations, Func<float> clockSeconds, Action<byte[]> announceNotice)
        {
            Stations = stations;
            ClockSeconds = clockSeconds;
            AnnounceNotice = announceNotice;
        }

        public IZombieWorkerStations Stations { get; }

        public Func<float> ClockSeconds { get; }

        /// <summary>The host's notice sink for applied links and takes. Null when the composition has none.</summary>
        public Action<byte[]> AnnounceNotice { get; }

        public static ZombieWorkerHostSeams Current => installed;

        public static void Install(ZombieWorkerHostSeams seams)
        {
            installed = seams ?? Unavailable;
        }
    }
}
