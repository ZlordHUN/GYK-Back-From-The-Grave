using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Wraps caller-supplied readers for the campaign's current committed head
    /// and lobby owner. This helper does not find or build the active enrollment
    /// readers itself; the caller must supply readers from the intended live
    /// authority context. An admitted reference is never reused as the answer.
    /// <para>
    /// Construction checks that both supplied delegates answer now and that the
    /// observed head names the admitted campaign; an unreadable head, a foreign
    /// head, a zero owner or a throwing delegate refuses construction. Each later
    /// call re-reads and returns null/zero instead of throwing, so a consuming
    /// authority can refuse after revalidation. These delegates are not session
    /// authority: the caller still authenticates the actor and rechecks the head
    /// immediately before mutation.
    /// </para>
    /// </summary>
    internal sealed class LiveCampaignAuthorityReaders
    {
        private readonly Guid campaignId;
        private readonly Func<CampaignRevisionReference> readHead;
        private readonly Func<ulong> readLobbyOwner;

        private LiveCampaignAuthorityReaders(Guid campaignId,
            Func<CampaignRevisionReference> readHead,
            Func<ulong> readLobbyOwner)
        {
            this.campaignId = campaignId;
            this.readHead = readHead;
            this.readLobbyOwner = readLobbyOwner;
        }

        /// <summary>The reader the authority revalidates the campaign head with.</summary>
        internal Func<CampaignRevisionReference> CurrentCampaignHead => ReadCurrentHead;

        /// <summary>The reader the authority revalidates the lobby owner with.</summary>
        internal Func<ulong> CurrentLobbyOwnerSteamId => ReadCurrentLobbyOwner;

        internal Guid CampaignId => campaignId;

        internal static bool TryCreate(CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            Func<ulong> readLobbyOwner,
            out LiveCampaignAuthorityReaders readers,
            out string error)
        {
            readers = null;
            error = "live campaign authority needs the admitted campaign head";
            if (admittedHead == null || admittedHead.CampaignId == Guid.Empty)
                return false;
            error = "live campaign authority needs its head and lobby readers";
            if (readHead == null || readLobbyOwner == null) return false;

            // Prove both readers answer now: a reader that cannot produce the
            // current head or owner at admission is not authority.
            error = "the live campaign head is unavailable";
            CampaignRevisionReference observed;
            try { observed = readHead(); }
            catch (Exception) { return false; }
            if (observed == null || observed.CampaignId != admittedHead.CampaignId)
                return false;

            error = "the live lobby owner is unavailable";
            ulong owner;
            try { owner = readLobbyOwner(); }
            catch (Exception) { return false; }
            if (owner == 0UL) return false;

            readers = new LiveCampaignAuthorityReaders(admittedHead.CampaignId,
                readHead, readLobbyOwner);
            error = string.Empty;
            return true;
        }

        private CampaignRevisionReference ReadCurrentHead()
        {
            try
            {
                CampaignRevisionReference head = readHead();
                return head != null && head.CampaignId == campaignId ? head : null;
            }
            catch (Exception) { return null; }
        }

        private ulong ReadCurrentLobbyOwner()
        {
            try { return readLobbyOwner(); }
            catch (Exception) { return 0UL; }
        }
    }
}
