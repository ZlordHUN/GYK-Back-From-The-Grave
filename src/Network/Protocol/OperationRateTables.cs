namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The receive funnel's two operation-rate tables: one for current lobby
    /// members and one for senders outside the lobby, chosen by the membership
    /// answer the funnel already has. A sender outside the lobby can never take
    /// room from a member. A lobby holds at most three remote members with
    /// thirteen metered opcodes each, 39 buckets in all, so the members' table
    /// cannot fill while departures are released. Senders outside the lobby
    /// reach only three metered opcodes and compete only with each other for
    /// their table.
    ///
    /// A sender is charged in the table of its membership at that moment, so a
    /// player who joins the lobby starts with full member buckets. Joining or
    /// rejoining costs a Steam leave and join and the compatibility handshake,
    /// and the lobby's visibility limits who can join; that is what bounds it.
    /// A release forgets the sender in both tables.
    ///
    /// Not synchronized, like the limiter it holds: it is owned by the receive
    /// funnel and used from the one thread that drains packets.
    /// </summary>
    public sealed class OperationRateTables
    {
        public OperationRateTables()
            : this(OperationRateLimiter.DefaultCapacity, OperationRateLimiter.DefaultCapacity)
        {
        }

        public OperationRateTables(int memberCapacity, int outsiderCapacity)
        {
            Members = new OperationRateLimiter(memberCapacity);
            Outsiders = new OperationRateLimiter(outsiderCapacity);
        }

        /// <summary>Buckets of current lobby members.</summary>
        public OperationRateLimiter Members { get; }

        /// <summary>Buckets of senders outside the lobby (pre-lobby control).</summary>
        public OperationRateLimiter Outsiders { get; }

        /// <summary>
        /// <see cref="OperationRateLimiter.TryAdmit"/> in the table of the
        /// sender's membership.
        /// </summary>
        public bool TryAdmit(
            ulong senderSteamId,
            bool senderIsMember,
            Op op,
            double now,
            out OperationRateBudget budget,
            out OperationRateDecision decision)
        {
            OperationRateLimiter table = senderIsMember ? Members : Outsiders;
            return table.TryAdmit(senderSteamId, op, now, out budget, out decision);
        }

        /// <summary>Forgets a released sender in both tables. Returns how many buckets were removed.</summary>
        public int ForgetSender(ulong senderSteamId)
        {
            return Members.ForgetSender(senderSteamId) + Outsiders.ForgetSender(senderSteamId);
        }

        /// <summary>Forgets every bucket, counter and demand record of both tables, for a session boundary.</summary>
        public void Clear()
        {
            Members.Clear();
            Outsiders.Clear();
        }

        /// <summary>True once either table has counted a drop, an observed overrun or a refusal for room.</summary>
        public bool HasEvents => Members.HasEvents || Outsiders.HasEvents;

        /// <summary>Both tables' fill and counters in one culture-invariant line.</summary>
        public string DescribeCounters()
        {
            return "members " + Members.DescribeCounters() +
                "; outside the lobby " + Outsiders.DescribeCounters();
        }

        /// <summary>True once either table has charged a metered packet.</summary>
        public bool HasDemand => Members.HasDemand || Outsiders.HasDemand;

        /// <summary>Both tables' demand per metered opcode in one culture-invariant line.</summary>
        public string DescribeDemand()
        {
            return "members " + Members.DescribeDemand() +
                "; outside the lobby " + Outsiders.DescribeDemand();
        }
    }
}
