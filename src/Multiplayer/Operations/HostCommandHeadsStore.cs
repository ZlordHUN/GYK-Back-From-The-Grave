using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Why a received heads notice was refused. Every value is decided before
    /// the store changes anything.
    /// </summary>
    public enum HostCommandHeadsStoreFailure : byte
    {
        None = 0,

        /// <summary>The store was released: lobby exit, epoch change or host departure.</summary>
        Released,

        /// <summary>The transport sender is not the host this store was begun for.</summary>
        SenderIsNotHost,

        /// <summary>The message is not one canonical heads notice.</summary>
        Malformed,

        /// <summary>The notice does not list this client's own actor.</summary>
        NotListed,

        /// <summary>The notice names an epoch older than the one stored or the session's.</summary>
        StaleEpoch,

        /// <summary>
        /// The notice is for the stored epoch but states a head lower than one
        /// already stored. Heads never go down inside an epoch.
        /// </summary>
        StaleHeads
    }

    /// <summary>
    /// The client's copy of the heads the host stated for its own actor
    /// (opcode 131, heads notice kind). It is begun when the client's lobby
    /// session is installed, for that session's host and local actor, and it is
    /// released at lobby exit, at an epoch change and when the host leaves.
    ///
    /// A notice is accepted only when every check holds, in this order: the
    /// store is open; the transport sender is the host; the message is one
    /// canonical heads notice; the notice lists this actor; the notice is not
    /// from an epoch older than the one stored or the session's. A notice for
    /// a newer epoch replaces the stored heads. A notice for the same epoch
    /// replaces them only if no head goes down. Any refusal changes nothing.
    ///
    /// The store holds heads only. It does not stamp a request, and it does
    /// not answer. The client sender reads its heads to stamp a request, and
    /// adopts the heads a host result states through
    /// <see cref="TryAdoptStatedHeads"/>; a result is never accepted here.
    /// Host-owned state is not synchronized: call it from the one thread that
    /// handles received messages.
    /// </summary>
    public sealed class HostCommandHeadsStore : IPeerSessionRecords
    {
        private static HostCommandHeadsStore current
        {
            get { return HostCommandSingletons.Active.HeadsStore; }
            set { HostCommandSingletons.Active.HeadsStore = value; }
        }

        private readonly ulong hostSteamId;
        private readonly ulong localActorSteamId;
        private ulong sessionEpoch;
        private bool headsStored;
        private ulong campaignRevision;
        private ulong characterRevision;
        private bool released;

        private HostCommandHeadsStore(ulong hostSteamId, ulong localActorSteamId, ulong sessionEpoch)
        {
            this.hostSteamId = hostSteamId;
            this.localActorSteamId = localActorSteamId;
            this.sessionEpoch = sessionEpoch;
        }

        /// <summary>The store of the current client session, or null.</summary>
        public static HostCommandHeadsStore Current => current;

        public ulong HostSteamId => hostSteamId;

        public ulong LocalActorSteamId => localActorSteamId;

        /// <summary>The epoch the store currently holds. Never zero.</summary>
        public ulong SessionEpoch => sessionEpoch;

        public bool IsReleased => released;

        /// <summary>
        /// Create a store for one client session. The session epoch is the
        /// lowest epoch the store will accept, so a notice older than the
        /// session is refused from the start. All three identities must be
        /// nonzero.
        /// </summary>
        public static bool TryCreate(
            ulong hostSteamId,
            ulong localActorSteamId,
            ulong sessionEpoch,
            out HostCommandHeadsStore store)
        {
            store = null;
            if (hostSteamId == 0UL || localActorSteamId == 0UL || sessionEpoch == 0UL)
                return false;

            store = new HostCommandHeadsStore(hostSteamId, localActorSteamId, sessionEpoch);
            return true;
        }

        /// <summary>
        /// Replace any current store with one for this session and register it
        /// with the shared release hub. A failure leaves no store current, so
        /// every heads notice is refused, and the lobby flow goes on.
        /// </summary>
        public static bool Begin(ulong hostSteamId, ulong localActorSteamId, ulong sessionEpoch, Action<string> log)
        {
            End();
            try
            {
                if (!TryCreate(hostSteamId, localActorSteamId, sessionEpoch, out HostCommandHeadsStore store))
                {
                    log?.Invoke("[HostCommandHeads] store refused: the session binding is incomplete");
                    return false;
                }

                if (!PeerSessionReleaseHub.Shared.Register(store))
                {
                    log?.Invoke("[HostCommandHeads] store refused: release hub full");
                    return false;
                }

                current = store;
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("[HostCommandHeads] store failed: " + ex.GetType().Name);
                return false;
            }
        }

        /// <summary>
        /// Drop the current store, take it out of the release hub and close it.
        /// </summary>
        public static void End()
        {
            HostCommandHeadsStore ended = current;
            current = null;
            if (ended != null)
            {
                PeerSessionReleaseHub.Shared.Unregister(ended);
                ended.Release();
            }
        }

        /// <summary>
        /// The heads stored for this client's actor. False, with zeros, until a
        /// notice has been accepted, and after the store is released.
        /// </summary>
        public bool TryGetHeads(out ulong epoch, out ulong campaign, out ulong character)
        {
            epoch = 0UL;
            campaign = 0UL;
            character = 0UL;
            if (released || !headsStored)
                return false;

            epoch = sessionEpoch;
            campaign = campaignRevision;
            character = characterRevision;
            return true;
        }

        /// <summary>
        /// Accept one received opcode 131 message from the transport sender
        /// <paramref name="senderSteamId"/>. Nothing is stored unless every check
        /// passes; see the class summary for the order.
        /// </summary>
        public bool TryAccept(
            ulong senderSteamId,
            byte[] message,
            int length,
            out HostCommandHeadsStoreFailure failure)
        {
            if (released)
            {
                failure = HostCommandHeadsStoreFailure.Released;
                return false;
            }
            if (senderSteamId == 0UL || senderSteamId != hostSteamId)
            {
                failure = HostCommandHeadsStoreFailure.SenderIsNotHost;
                return false;
            }
            if (!HostCommandMessageCodec.TryDecodeHeadsNotice(message, length,
                    out ActorOperationHeadsNotice notice, out HostCommandHeadsNoticeMessageFailure _,
                    out ActorOperationHeadsNoticeFailure _))
            {
                failure = HostCommandHeadsStoreFailure.Malformed;
                return false;
            }
            if (!notice.TryGetHeads(localActorSteamId, out ulong campaign, out ulong character))
            {
                failure = HostCommandHeadsStoreFailure.NotListed;
                return false;
            }
            if (notice.SessionEpoch < sessionEpoch)
            {
                failure = HostCommandHeadsStoreFailure.StaleEpoch;
                return false;
            }
            if (notice.SessionEpoch == sessionEpoch && headsStored &&
                (campaign < campaignRevision || character < characterRevision))
            {
                failure = HostCommandHeadsStoreFailure.StaleHeads;
                return false;
            }

            sessionEpoch = notice.SessionEpoch;
            campaignRevision = campaign;
            characterRevision = character;
            headsStored = true;
            failure = HostCommandHeadsStoreFailure.None;
            return true;
        }

        /// <summary>
        /// Adopt the heads a host result stated for this actor in this epoch.
        /// The caller has already checked that the result came from the host,
        /// for this actor and epoch. Both heads must be nonzero, because a
        /// result that cannot state them states neither. Nothing changes when
        /// the store is released, the epoch differs, or either head would go
        /// down inside the stored epoch.
        /// </summary>
        public bool TryAdoptStatedHeads(ulong epoch, ulong campaign, ulong character)
        {
            if (released || epoch != sessionEpoch || campaign == 0UL || character == 0UL)
                return false;
            if (headsStored && (campaign < campaignRevision || character < characterRevision))
                return false;

            campaignRevision = campaign;
            characterRevision = character;
            headsStored = true;
            return true;
        }

        /// <summary>Close the store and forget its heads. It refuses everything afterwards.</summary>
        public void Release()
        {
            released = true;
            headsStored = false;
            campaignRevision = 0UL;
            characterRevision = 0UL;
        }

        /// <summary>
        /// The host leaving releases the store. No other peer is keyed here.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            if (steamId == 0UL || steamId != hostSteamId || released)
                return 0;

            Release();
            return 1;
        }

        /// <summary>Lobby exit and an epoch change both release the store.</summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            if (released)
                return 0;

            Release();
            return 1;
        }

        /// <summary>
        /// The store keeps no admission generation, so it cannot judge a key a
        /// caller brings. It is released by the host's departure and by
        /// ReleaseAll, and this sweep releases nothing.
        /// </summary>
        public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
        {
            return 0;
        }
    }
}
