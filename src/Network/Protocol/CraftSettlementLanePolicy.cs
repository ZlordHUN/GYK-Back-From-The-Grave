using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What a receiver must have established about the sender of a craft settlement frame, beyond the
    /// session and the direction. The rules the craft adapter applies; the transport applies the direction
    /// and the frame budget.
    /// </summary>
    internal enum CraftSettlementAdmission : byte
    {
        /// <summary>Refused: nobody sends or reads this subtype.</summary>
        Refused = 0,

        /// <summary>
        /// The sender is the exact lobby owner and the session's host, and the frame names the receiving
        /// member (the payer an order addresses, the canceller a verdict addresses).
        /// </summary>
        HostToAddressedMember = 1,

        /// <summary>
        /// The sender is a current, compatibility-validated member other than the host, speaking for
        /// itself. Whether it may cancel the craft is the host's answer, not this lane's.
        /// </summary>
        AdmittedMemberForItself = 2,

        /// <summary>
        /// The sender is the member the host's open order named, answering exactly that order.
        /// </summary>
        OrderedPayerForItself = 3
    }

    /// <summary>
    /// One reviewed row of the craft settlement lane: the subtype's direction, admission and frame budget.
    /// The funnel's own row for the craft opcode says only that it is bidirectional, session-bound and
    /// unmetered (its other frames are snapshots and lease events); each settlement subtype refines the
    /// first three here and inherits the opcode's world scope.
    /// </summary>
    internal sealed class CraftSettlementKindRow
    {
        internal CraftSettlementKindRow(byte subtype, string name, OpDirection direction,
            CraftSettlementAdmission admission, int maximumFramesPerWindow, long windowMilliseconds)
        {
            Subtype = subtype;
            Name = name;
            Direction = direction;
            Admission = admission;
            MaximumFramesPerWindow = maximumFramesPerWindow;
            WindowMilliseconds = windowMilliseconds;
        }

        internal byte Subtype { get; }
        internal string Name { get; }

        /// <summary>Who may send the subtype to whom, in the funnel's own vocabulary.</summary>
        internal OpDirection Direction { get; }

        internal CraftSettlementAdmission Admission { get; }

        /// <summary>Frames one authenticated sender may send of this subtype in one window.</summary>
        internal int MaximumFramesPerWindow { get; }

        internal long WindowMilliseconds { get; }

        internal bool IsMetered => MaximumFramesPerWindow > 0 && WindowMilliseconds > 0L;
    }

    /// <summary>
    /// The per-subtype policy table of the craft settlement lane (subtypes 6 to 9 of the craft opcode, protocol
    /// revision 61). The opcode-level tables do not change: the funnel cannot see the subtype, which sits in
    /// the body, and the craft opcode also carries snapshots, so these rows are the lane's own and the
    /// receive path charges <see cref="CraftSettlementFrameBudget"/> from them before it decodes a frame.
    /// </summary>
    internal static class CraftSettlementLanePolicy
    {
        internal const byte FirstSubtype = 6;
        internal const byte LastSubtype = 11;

        // One window for every row. A canceller asks about a station at most once every two seconds, so six
        // requests in thirty seconds is a player pressing cancel with patience; the payer answers each order
        // once (a retried order is answered from the replay memory) and the host sends one verdict per request.
        internal const long WindowMilliseconds = 30000L;
        internal const int RequestFramesPerWindow = 6;
        internal const int OrderFramesPerWindow = 32;
        internal const int ResultFramesPerWindow = 16;
        internal const int VerdictFramesPerWindow = 16;
        // WP-6 stage 2 (iv): a restore order is sent once per refused order of a member's record; a retire notice once per
        // retired record in a published checkpoint cut.
        internal const int RestoreFramesPerWindow = 8;
        internal const int RetireFramesPerWindow = 16;

        private static readonly CraftSettlementKindRow[] Rows =
        {
            new CraftSettlementKindRow(6, "SettleRequest", OpDirection.ClientToHost,
                CraftSettlementAdmission.AdmittedMemberForItself, RequestFramesPerWindow, WindowMilliseconds),
            new CraftSettlementKindRow(7, "SettleOrder", OpDirection.HostToClient,
                CraftSettlementAdmission.HostToAddressedMember, OrderFramesPerWindow, WindowMilliseconds),
            new CraftSettlementKindRow(8, "SettleResult", OpDirection.ClientToHost,
                CraftSettlementAdmission.OrderedPayerForItself, ResultFramesPerWindow, WindowMilliseconds),
            new CraftSettlementKindRow(9, "SettleVerdict", OpDirection.HostToClient,
                CraftSettlementAdmission.HostToAddressedMember, VerdictFramesPerWindow, WindowMilliseconds),
            new CraftSettlementKindRow(10, "SettleRestore", OpDirection.HostToClient,
                CraftSettlementAdmission.HostToAddressedMember, RestoreFramesPerWindow, WindowMilliseconds),
            new CraftSettlementKindRow(11, "SettleRetire", OpDirection.HostToClient,
                CraftSettlementAdmission.HostToAddressedMember, RetireFramesPerWindow, WindowMilliseconds)
        };

        internal static bool IsSettlementSubtype(byte subtype) =>
            subtype >= FirstSubtype && subtype <= LastSubtype;

        internal static bool TryGetRow(byte subtype, out CraftSettlementKindRow row)
        {
            row = null;
            if (!IsSettlementSubtype(subtype)) return false;
            row = Rows[subtype - FirstSubtype];
            return row != null && row.Subtype == subtype;
        }

        /// <summary>
        /// Whether a sender of the given role may send the subtype: the funnel's own role matrix applied to the
        /// row's direction. False for any subtype outside the lane.
        /// </summary>
        internal static bool IsSentBy(byte subtype, bool senderIsHost) =>
            TryGetRow(subtype, out CraftSettlementKindRow row) &&
            (row.Direction == OpDirection.HostToClient ? senderIsHost : !senderIsHost);

        /// <summary>Whether the local role reads the subtype: the host reads what members author, a member what the host authors.</summary>
        internal static bool IsReadBy(byte subtype, bool localIsHost) =>
            TryGetRow(subtype, out CraftSettlementKindRow row) &&
            (row.Direction == OpDirection.ClientToHost ? localIsHost : !localIsHost);
    }
}
