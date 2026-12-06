namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which combat-channel sub-types a receiver takes, and from whom, decided
    /// from the sub-type byte before the rest of the frame is read. The rows
    /// follow the producers: the field updates, drops and effects are written
    /// by any peer and stay peer-authoritative for now; the mob target, the
    /// drop-claim result and the object-death decision are written only by
    /// the host; the story spawner, the drop-claim request and cancel and the
    /// object-death request are written only to the host (the object-death
    /// pair from protocol revision 62). Nothing sends the death event
    /// (sub-type 1), and any other value has no handler, so both are refused,
    /// and a sub-type added later is refused until it is given a row here.
    /// The floor hit pair (21 to 24, d-floor2b5) is an occupant's claim to the
    /// holder through the host, and the holder's verdict back to the sender.
    /// The enemy hit pair (25 and 26, d-floor2b6) is a holder's claim on an
    /// enemy's hit on an occupant, and the host's relay of it to that occupant.
    /// </summary>
    internal static class CombatReceivePolicy
    {
        internal enum Route : byte
        {
            Refused = 0,
            AnyPeer = 1,
            HostToClient = 2,
            MemberToHost = 3,
        }

        internal static Route RouteOf(byte subType)
        {
            switch (subType)
            {
                case 0: // HP change
                case 2: // drop create
                case 3: // drop collect
                case 4: // durability change
                case 5: // progress change
                case 6: // hit reaction
                case 7: // death animation
                case 8: // drop position
                    return Route.AnyPeer;
                case 9: // mob target
                case 12: // drop-claim result
                case 15: // object-death decision
                case 18: // shared-mob canonical HP and verdict (host to peers)
                case 20: // drop outcome answer (host to member, d-drop3)
                    return Route.HostToClient;
                case 10: // story spawner
                case 11: // drop-claim request
                case 13: // drop-claim cancel
                case 14: // object-death request
                case 16: // drop-claim decline (WP-14)
                case 17: // shared-mob hit intent (member to host)
                case 19: // drop outcome request (member to host, d-drop3)
                case 21: // floor hit intent (occupant to host, d-floor2b5)
                case 23: // floor hit verdict (holder to host, d-floor2b5)
                case 25: // floor enemy hit claim (holder to host, d-floor2b6)
                case 29: // floor drop replay request (occupant to host, d-floor3)
                    return Route.MemberToHost;
                case 22: // floor hit relay (host to holder, d-floor2b5)
                case 24: // floor hit answer (host to occupant, d-floor2b5)
                case 26: // floor enemy hit relay (host to victim, d-floor2b6)
                    return Route.HostToClient;
                case 27: // floor drop create (holder to host, host to occupants; the handler checks the sender, DX)
                    return Route.AnyPeer;
                case 28: // partial drop collect (the winner broadcasts; the host consumes its grant, a replica checks its count, d-wgo7b)
                    return Route.AnyPeer;
                case 30: // shared work delta (member to host, part a of d-hp1)
                    return Route.MemberToHost;
                case 31: // shared work HP and contributors (host to peers, part a of d-hp1)
                    return Route.HostToClient;
                case 32: // removal work delta (member to host, decision 107)
                    return Route.MemberToHost;
                case 33: // removal state and progress (host to peers, decision 107)
                    return Route.HostToClient;
                default: // 1, the death event nothing sends, and every unknown value
                    return Route.Refused;
            }
        }

        /// <summary>
        /// Whether a receiver takes a frame of <paramref name="route"/>.
        /// <paramref name="senderIsHost"/> is whether the sender is the lobby
        /// owner; only the host-to-client and member-to-host rows depend on it.
        /// </summary>
        internal static bool Admits(Route route, bool localIsHost, bool senderIsHost)
        {
            switch (route)
            {
                case Route.AnyPeer:
                    return true;
                case Route.HostToClient:
                    return !localIsHost && senderIsHost;
                case Route.MemberToHost:
                    return localIsHost && !senderIsHost;
                default:
                    return false;
            }
        }
    }
}
