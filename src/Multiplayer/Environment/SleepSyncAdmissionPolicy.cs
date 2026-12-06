using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who may send each sleep-sync message, and the exact bytes it carries, as
    /// a pure table. The handler reads the message type first and then this
    /// rule, before any state is changed: a host takes a member's state and
    /// wake-completion frames only from a current remote player, a client takes
    /// wake frames from its accepted session host and snapshots only from the
    /// expected host, and a frame whose length or version does not match its
    /// layout is refused rather than read into a default.
    /// <para>
    /// Protocol 66 layout. The state, snapshot and wake-completion frames carry a
    /// one-byte payload version (2) and the same session-bound, sequenced clock
    /// body that the WakeAll frame carries (<see cref="TimeSyncCodec"/>: lobby,
    /// host, session epoch, sequence, day and time). The receiver checks that
    /// body against its accepted session and admits each sender only in
    /// sequence (<see cref="SleepSyncSequenceState"/>). The fixed-size frames are
    /// exact: a frame with bytes left over is refused. A snapshot may end in an
    /// optional roster tail. WakeAll keeps its layout and is checked against the
    /// accepted client-session host binding before its cycle or clock body is read.
    /// </para>
    /// </summary>
    internal static class SleepSyncAdmissionPolicy
    {
        /// <summary>Payload versions of the frames that changed in revision 66; the old layouts had none.</summary>
        internal const byte StateVersion = 2;
        internal const byte SnapshotVersion = 2;
        internal const byte WakeCompleteVersion = 2;

        internal const int WakeAllBytes = 4;
        internal const int SleepClockBytes = TimeSyncCodec.BodyBytes;

        // Each count is after the message type byte: version, sequenced clock body, then the fixed fields.
        internal const int StateBytes = 1 + SleepClockBytes + 2;
        internal const int WakeCompleteBytes = 1 + SleepClockBytes + 4;
        internal const int SnapshotBytes = 1 + SleepClockBytes + 13;

        /// <summary>One fixed length: the type byte is already consumed. WakeAll keeps its layout.</summary>
        internal const int WakeAllFrameBytes = WakeAllBytes + TimeSyncCodec.BodyBytes;

        internal static bool AdmitsState(
            bool localIsHost, bool senderIsRemotePlayer, int remaining) =>
            localIsHost && senderIsRemotePlayer && remaining == StateBytes;

        internal static bool AdmitsWakeComplete(
            bool localIsHost, bool senderIsRemotePlayer, int remaining) =>
            localIsHost && senderIsRemotePlayer && remaining == WakeCompleteBytes;

        /// <summary>
        /// The wake notice is from the accepted session host, and its length is
        /// the cycle plus the session-bearing clock body, no more and no less.
        /// </summary>
        internal static bool AdmitsWakeAll(
            bool localIsHost, bool senderIsAcceptedSessionHost, int remaining) =>
            !localIsHost && senderIsAcceptedSessionHost && remaining == WakeAllFrameBytes;

        internal static bool AdmitsSnapshot(
            bool localIsHost, bool senderIsExpectedHost, int remaining) =>
            !localIsHost && senderIsExpectedHost && remaining >= SnapshotBytes;

        /// <summary>
        /// True when a member's state frame changes what the host holds for it:
        /// the member was not recorded as asleep and now is, was asleep and now
        /// wakes, or stays asleep with a different ready flag. A repeated frame
        /// changes nothing and makes the host send nothing (S13i).
        /// </summary>
        internal static bool StateFrameChangesHostState(
            bool recordedAsleep, bool recordedReadyToWake,
            bool sleeping, bool readyToWake) =>
            sleeping != recordedAsleep ||
            (sleeping && readyToWake != recordedReadyToWake);

        /// <summary>
        /// A snapshot is applied only when its cycle is not older than the one
        /// this peer holds (serial-number order, so the counter may wrap). Equal
        /// is accepted: the host repeats a cycle's snapshot as the counts change.
        /// A new session or a load starts the cycle again from zero, because the
        /// coordinator is reset whenever sync is enabled or disabled
        /// (<c>ResetSleepCoordinator</c>).
        /// </summary>
        internal static bool AcceptsSnapshotCycle(uint heldCycle, uint snapshotCycle) =>
            unchecked((int)(snapshotCycle - heldCycle)) >= 0;

        /// <summary>
        /// True when a sequenced clock body names the exact application session
        /// the receiver holds: the lobby, the host and the session epoch. Zero
        /// identities never match, so a missing binding is a refusal.
        /// </summary>
        internal static bool BodyBelongsToSession(
            TimeSyncMessage body, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch) =>
            body != null && lobbyId != 0UL && hostSteamId != 0UL && sessionEpoch != 0UL &&
            body.LobbyId == lobbyId && body.HostSteamId == hostSteamId && body.SessionEpoch == sessionEpoch;
    }

    /// <summary>
    /// Caller-owned sequence space of the sleep frames within one application
    /// session. A sender reserves one number per frame it authors. A receiver
    /// keeps one floor per sender and admits a frame only when its number is
    /// above that floor, so an older, repeated or reordered frame changes
    /// nothing. Gaps are allowed: a frame that skips numbers is the latest state.
    /// Exhaustion stops new sends rather than wrapping.
    /// </summary>
    internal sealed class SleepSyncSequenceState
    {
        private readonly Dictionary<ulong, uint> acceptedFloors = new Dictionary<ulong, uint>();
        private uint nextSend = 1;
        private bool sendExhausted;

        internal uint NextSend => nextSend;

        internal bool TryReserveSend(out uint sequence)
        {
            sequence = 0;
            if (sendExhausted) return false;
            sequence = nextSend;
            if (nextSend == uint.MaxValue) sendExhausted = true;
            else nextSend++;
            return true;
        }

        internal bool TryAcceptFrom(ulong senderSteamId, uint sequence)
        {
            if (senderSteamId == 0UL || sequence == 0) return false;
            if (acceptedFloors.TryGetValue(senderSteamId, out uint floor) && sequence <= floor) return false;
            acceptedFloors[senderSteamId] = sequence;
            return true;
        }

        /// <summary>
        /// Releases one sender's floor when its connection has left. A member that
        /// rejoins after a restart counts from 1 again, so its old floor must not
        /// refuse it. A member that rejoins without restarting keeps its counter.
        /// </summary>
        internal void Forget(ulong senderSteamId)
        {
            if (senderSteamId != 0UL)
                acceptedFloors.Remove(senderSteamId);
        }

        internal uint FloorOf(ulong senderSteamId) =>
            acceptedFloors.TryGetValue(senderSteamId, out uint floor) ? floor : 0u;
    }
}
