using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The scope one baseline and the deltas that follow it belong to: the
    /// session epoch, the world generation and the receiver's baseline request.
    ///
    /// A revision number only means something inside one such scope. A sender
    /// restarts its counters when the session or the world changes, and a
    /// receiver that asks for a new baseline is promised a new capture, so a
    /// delta numbered 40 in one scope says nothing about revision 40 in another.
    /// Filing a baseline and its deltas under all three numbers is what lets a
    /// receiver discard a late frame from the scope it has already left instead
    /// of comparing its revision against a counter it never belonged to.
    ///
    /// Only a zero session epoch is invalid, because zero is what an unset epoch
    /// looks like and the default value must identify nothing. The other two
    /// parts may be zero: a stream that is not bound to a world generation or to
    /// a receiver request has no such number to give. They are still compared
    /// exactly, so "no request" never matches "request 7".
    ///
    /// An epoch is a copied identity. It has no order: nothing here can tell a
    /// newer epoch from an older one, so the caller decides which epoch is
    /// current, after validating the sender and the session, and only then
    /// presents it. Equality between two epochs is not proof that either is
    /// still current.
    /// </summary>
    public readonly struct ReplicationEpoch : IEquatable<ReplicationEpoch>
    {
        public ReplicationEpoch(ulong sessionEpoch, ulong worldGenerationId, ulong baselineRequestId)
        {
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            BaselineRequestId = baselineRequestId;
        }

        /// <summary>The host-issued session epoch. Zero makes the whole value invalid.</summary>
        public ulong SessionEpoch { get; }

        /// <summary>The world generation the stream is scoped to, or zero when it has none.</summary>
        public ulong WorldGenerationId { get; }

        /// <summary>The receiver's baseline request, or zero when the stream is not bound to one.</summary>
        public ulong BaselineRequestId { get; }

        /// <summary>
        /// False for the default value and for any value without a session
        /// epoch. Every consumer refuses an invalid epoch before comparing it,
        /// so two unset epochs being equal can never admit anything.
        /// </summary>
        public bool IsValid => SessionEpoch != 0UL;

        public bool Equals(ReplicationEpoch other)
        {
            return SessionEpoch == other.SessionEpoch &&
                WorldGenerationId == other.WorldGenerationId &&
                BaselineRequestId == other.BaselineRequestId;
        }

        public override bool Equals(object obj)
        {
            return obj is ReplicationEpoch other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = SessionEpoch.GetHashCode();
                hash = (hash * 397) ^ WorldGenerationId.GetHashCode();
                hash = (hash * 397) ^ BaselineRequestId.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(ReplicationEpoch left, ReplicationEpoch right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(ReplicationEpoch left, ReplicationEpoch right)
        {
            return !left.Equals(right);
        }

        /// <summary>One diagnostic token naming all three parts.</summary>
        public override string ToString()
        {
            return "session " + SessionEpoch.ToString(CultureInfo.InvariantCulture) +
                " world " + WorldGenerationId.ToString(CultureInfo.InvariantCulture) +
                " request " + BaselineRequestId.ToString(CultureInfo.InvariantCulture);
        }
    }
}
