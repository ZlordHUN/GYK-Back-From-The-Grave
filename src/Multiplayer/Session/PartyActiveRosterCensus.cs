using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Why the active-party census refused to compose a roster.</summary>
    public enum PartyActiveRosterRefusal : byte
    {
        /// <summary>Nothing was refused.</summary>
        None = 0,

        /// <summary>The host is zero or is not part of the host-built world roster.</summary>
        MissingHost = 1,

        /// <summary>A zero Steam ID was supplied as a participant.</summary>
        ZeroActor = 2,

        /// <summary>The receiver is the host; a host never receives its own party baseline.</summary>
        ReceiverIsHost = 3,

        /// <summary>The party has more than four distinct members, or an input is larger than its bound.</summary>
        OverBound = 4,

        /// <summary>An input collection is missing or faulted while it was read.</summary>
        InvalidInput = 5
    }

    /// <summary>
    /// The portable active-party census. It composes the authenticated active
    /// party a host serves at one head from the four inputs the host already
    /// holds: the host, the world roster the host built from the players it has
    /// let into the game, the running joins it currently accepts, and the player
    /// being served.
    ///
    /// The result is ascending, unique and at most four players, which is the
    /// roster shape a party binding and a canonical receipt require. Nothing
    /// else is consulted: no player who is merely connected and no historical
    /// record can join the party, because the caller can only pass these four
    /// inputs. When the census refuses, the caller keeps the pair it was invoked
    /// with and does not widen the party.
    ///
    /// The census reads each input once, keeps no reference to it and holds no
    /// state, so changing an input afterwards cannot change a result already
    /// returned. It reads no clock, writes no log and touches no game state.
    /// </summary>
    public static class PartyActiveRosterCensus
    {
        /// <summary>The most entries read from one input before it is refused.</summary>
        public const int MaxInputEntries = PartyCheckpointLoadPolicy.MaxRetainedMembers;

        /// <summary>
        /// Compose the active party. The host must be nonzero and part of the
        /// world roster, the receiver must be nonzero and not the host, no input
        /// may carry a zero ID, and the distinct party may not exceed four. A
        /// receiver or a joiner that is already in the world roster counts once.
        /// </summary>
        public static bool TryCompose(ulong hostSteamId, IEnumerable<ulong> worldRoster,
            IEnumerable<ulong> acceptedJoiners, ulong receiverSteamId,
            out ulong[] roster, out PartyActiveRosterRefusal refusal)
        {
            roster = null;
            refusal = PartyActiveRosterRefusal.MissingHost;
            if (hostSteamId == 0UL) return false;

            refusal = PartyActiveRosterRefusal.ZeroActor;
            if (receiverSteamId == 0UL) return false;

            refusal = PartyActiveRosterRefusal.ReceiverIsHost;
            if (receiverSteamId == hostSteamId) return false;

            refusal = PartyActiveRosterRefusal.InvalidInput;
            if (worldRoster == null || acceptedJoiners == null) return false;

            var party = new SortedSet<ulong>();
            bool sawHost = false;
            try
            {
                int read = 0;
                foreach (ulong steamId in worldRoster)
                {
                    if (++read > MaxInputEntries)
                    {
                        refusal = PartyActiveRosterRefusal.OverBound;
                        return false;
                    }
                    if (steamId == 0UL)
                    {
                        refusal = PartyActiveRosterRefusal.ZeroActor;
                        return false;
                    }
                    if (steamId == hostSteamId) sawHost = true;
                    party.Add(steamId);
                }

                read = 0;
                foreach (ulong steamId in acceptedJoiners)
                {
                    if (++read > MaxInputEntries)
                    {
                        refusal = PartyActiveRosterRefusal.OverBound;
                        return false;
                    }
                    if (steamId == 0UL)
                    {
                        refusal = PartyActiveRosterRefusal.ZeroActor;
                        return false;
                    }
                    party.Add(steamId);
                }
            }
            catch (Exception)
            {
                refusal = PartyActiveRosterRefusal.InvalidInput;
                return false;
            }

            if (!sawHost)
            {
                refusal = PartyActiveRosterRefusal.MissingHost;
                return false;
            }

            party.Add(receiverSteamId);
            if (!PartyCheckpointLoadPolicy.IsValidActiveCount(party.Count))
            {
                refusal = PartyActiveRosterRefusal.OverBound;
                return false;
            }

            var composed = new ulong[party.Count];
            party.CopyTo(composed);
            roster = composed;
            refusal = PartyActiveRosterRefusal.None;
            return true;
        }

        /// <summary>
        /// Compose the authenticated host census without inventing a recipient.
        /// This is used to record a real host-only checkpoint after the last guest
        /// leaves. The host must still appear in its own world roster.
        /// </summary>
        public static bool TryComposeHostRoster(ulong hostSteamId,
            IEnumerable<ulong> worldRoster, IEnumerable<ulong> acceptedJoiners,
            out ulong[] roster, out PartyActiveRosterRefusal refusal)
        {
            roster = null;
            refusal = PartyActiveRosterRefusal.MissingHost;
            if (hostSteamId == 0UL) return false;
            refusal = PartyActiveRosterRefusal.InvalidInput;
            if (worldRoster == null || acceptedJoiners == null) return false;

            var party = new SortedSet<ulong>();
            bool sawHost = false;
            try
            {
                int read = 0;
                foreach (ulong steamId in worldRoster)
                {
                    if (++read > MaxInputEntries)
                    {
                        refusal = PartyActiveRosterRefusal.OverBound;
                        return false;
                    }
                    if (steamId == 0UL)
                    {
                        refusal = PartyActiveRosterRefusal.ZeroActor;
                        return false;
                    }
                    if (steamId == hostSteamId) sawHost = true;
                    party.Add(steamId);
                }

                read = 0;
                foreach (ulong steamId in acceptedJoiners)
                {
                    if (++read > MaxInputEntries)
                    {
                        refusal = PartyActiveRosterRefusal.OverBound;
                        return false;
                    }
                    if (steamId == 0UL)
                    {
                        refusal = PartyActiveRosterRefusal.ZeroActor;
                        return false;
                    }
                    party.Add(steamId);
                }
            }
            catch (Exception)
            {
                refusal = PartyActiveRosterRefusal.InvalidInput;
                return false;
            }

            if (!sawHost)
            {
                refusal = PartyActiveRosterRefusal.MissingHost;
                return false;
            }
            if (!PartyCheckpointLoadPolicy.IsValidActiveCount(party.Count))
            {
                refusal = PartyActiveRosterRefusal.OverBound;
                return false;
            }
            roster = new ulong[party.Count];
            party.CopyTo(roster);
            refusal = PartyActiveRosterRefusal.None;
            return true;
        }
    }
}
