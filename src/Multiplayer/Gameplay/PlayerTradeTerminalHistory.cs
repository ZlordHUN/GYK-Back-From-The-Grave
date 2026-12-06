using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Immutable request identity and one view of its host decision. A pending
    /// view stays pending when the history publishes a new terminal replacement.
    /// </summary>
    internal sealed class PlayerTradeTerminalRecord
    {
        public ulong SessionId { get; }
        public ulong Inviter { get; }
        public ulong Invitee { get; }
        public byte ProtocolVersion { get; }
        public bool IsTerminal => CommitSnapshot != null || CancellationReason != null;
        public bool IsCommitted => CommitSnapshot != null;
        public PlayerTradeCommitSnapshot CommitSnapshot { get; }
        public string CancellationReason { get; }

        internal PlayerTradeTerminalRecord(
            ulong sessionId, ulong inviter, ulong invitee, byte protocolVersion,
            PlayerTradeCommitSnapshot commitSnapshot, string cancellationReason)
        {
            SessionId = sessionId;
            Inviter = inviter;
            Invitee = invitee;
            ProtocolVersion = protocolVersion;
            CommitSnapshot = commitSnapshot;
            CancellationReason = cancellationReason;
        }

        public bool MatchesRequest(ulong inviter, ulong invitee, byte protocolVersion)
        {
            return Inviter == inviter && Invitee == invitee &&
                ProtocolVersion == protocolVersion;
        }

        public bool Includes(ulong actor)
        {
            return actor != 0 && (Inviter == actor || Invitee == actor);
        }
    }

    /// <summary>
    /// Bounded, non-evicting host history for one application session epoch.
    /// Admission reserves the worst-case terminal payload before any invitation.
    /// ACK/timeout scheduling is deliberately separate: neither forgets decisions
    /// or reopens an admission lane that has refused an unrecorded request.
    /// No persistence, actor authentication, or native settlement is implied.
    /// </summary>
    internal sealed class PlayerTradeTerminalHistory
    {
        public const int DefaultMaximumEntries = 4096;
        public const int DefaultMaximumPayloadCharacters = 32 * 1024 * 1024;
        public const int MaxCancellationReasonLength = 256;
        public const int ReservationPayloadCharacters = 2 * 384 * 1024;

        private readonly object sync = new object();
        private readonly Dictionary<ulong, PlayerTradeTerminalRecord> entries =
            new Dictionary<ulong, PlayerTradeTerminalRecord>();
        private readonly int maximumEntries;
        private readonly int maximumPayloadCharacters;
        private bool admissionClosed;
        private int retainedCharacters;
        private int reservedCharacters;

        public ulong Epoch { get; }
        public int Count { get { lock (sync) return entries.Count; } }
        public bool AdmissionClosed { get { lock (sync) return admissionClosed; } }
        public int RetainedCharacters { get { lock (sync) return retainedCharacters; } }
        public int ReservedCharacters { get { lock (sync) return reservedCharacters; } }

        public PlayerTradeTerminalHistory(
            ulong epoch,
            int maximumEntries = DefaultMaximumEntries,
            int maximumPayloadCharacters = DefaultMaximumPayloadCharacters)
        {
            if (epoch == 0)
                throw new ArgumentOutOfRangeException(nameof(epoch));
            if (maximumEntries <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            if (maximumPayloadCharacters <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumPayloadCharacters));
            Epoch = epoch;
            this.maximumEntries = maximumEntries;
            this.maximumPayloadCharacters = maximumPayloadCharacters;
        }

        public bool TryReserve(
            ulong session, ulong inviter, ulong invitee, byte protocolVersion,
            out PlayerTradeTerminalRecord record)
        {
            record = null;
            if (session == 0 || inviter == 0 || invitee == 0 || inviter == invitee)
                return false;

            lock (sync)
            {
                // A duplicate or conflict never consumes another slot or closes
                // admission. The caller must look up and match the exact record.
                if (entries.ContainsKey(session) || admissionClosed)
                    return false;

                long needed = (long)retainedCharacters + reservedCharacters +
                    ReservationPayloadCharacters;
                if (entries.Count >= maximumEntries || needed > maximumPayloadCharacters)
                {
                    // This request has no tombstone. Never later admit it after
                    // another reservation releases unused payload allowance.
                    admissionClosed = true;
                    return false;
                }

                var reserved = new PlayerTradeTerminalRecord(
                    session, inviter, invitee, protocolVersion, null, null);
                entries.Add(session, reserved);
                reservedCharacters += ReservationPayloadCharacters;
                record = reserved;
                return true;
            }
        }

        public bool TryGet(ulong session, out PlayerTradeTerminalRecord record)
        {
            lock (sync)
                return entries.TryGetValue(session, out record);
        }

        public bool TryCommit(
            ulong session, PlayerTradeCommitSnapshot snapshot,
            out PlayerTradeTerminalRecord record)
        {
            record = null;
            if (snapshot == null || snapshot.SessionId != session)
                return false;

            lock (sync)
            {
                if (!entries.TryGetValue(session, out PlayerTradeTerminalRecord pending) ||
                    pending.IsTerminal ||
                    !snapshot.TryGetDelivery(pending.Inviter, out int _,
                        out List<string> toInviter, out int _) ||
                    !snapshot.TryGetDelivery(pending.Invitee, out int _,
                        out List<string> toInvitee, out int _))
                    return false;

                // The existing snapshot proves recipient membership and freezes
                // each recipient's exact payload; role construction remains the
                // coordinator's responsibility.
                int actualCharacters = CountCharacters(toInviter) + CountCharacters(toInvitee);
                if (actualCharacters > ReservationPayloadCharacters)
                    return false;

                var terminal = new PlayerTradeTerminalRecord(
                    pending.SessionId, pending.Inviter, pending.Invitee,
                    pending.ProtocolVersion, snapshot, null);
                PublishTerminal(session, terminal, actualCharacters);
                record = terminal;
                return true;
            }
        }

        public bool TryCancel(
            ulong session, string reason, out PlayerTradeTerminalRecord record)
        {
            record = null;
            reason = reason ?? string.Empty;
            if (reason.Length > MaxCancellationReasonLength)
                return false;

            lock (sync)
            {
                if (!entries.TryGetValue(session, out PlayerTradeTerminalRecord pending) ||
                    pending.IsTerminal)
                    return false;

                var terminal = new PlayerTradeTerminalRecord(
                    pending.SessionId, pending.Inviter, pending.Invitee,
                    pending.ProtocolVersion, null, reason);
                PublishTerminal(session, terminal, reason.Length);
                record = terminal;
                return true;
            }
        }

        private void PublishTerminal(
            ulong session, PlayerTradeTerminalRecord terminal, int actualCharacters)
        {
            // The complete immutable decision exists before it becomes visible.
            // Its reserved maximum guarantees terminalization needs no new budget.
            entries[session] = terminal;
            reservedCharacters -= ReservationPayloadCharacters;
            retainedCharacters += actualCharacters;
        }

        private static int CountCharacters(IList<string> payload)
        {
            int total = 0;
            for (int i = 0; i < payload.Count; i++)
                total += payload[i].Length;
            return total;
        }
    }
}
