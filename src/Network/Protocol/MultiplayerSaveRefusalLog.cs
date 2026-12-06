using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The bounded log of the multiplayer save lane's refusals (Phase A slice NP3). The dispatch's
    /// default branch writes every unknown opcode unthrottled; a refusal on this lane, which a stranger
    /// can cause at will, is written at most once per sender and interval, and the table of senders it
    /// remembers cannot grow without bound (<see cref="ReceiveFaultThrottle"/>). Time is the caller's,
    /// in milliseconds of a monotonic clock; the line is written by the caller's sink.
    /// </summary>
    internal sealed class MultiplayerSaveRefusalLog
    {
        private readonly ReceiveFaultThrottle throttle = new ReceiveFaultThrottle(
            ReceiveFaultThrottle.DefaultMaxEntries, ReceiveFaultThrottle.DefaultIntervalSeconds);
        private readonly Action<string> write;
        private readonly Func<long> nowMilliseconds;
        private int written;
        private int suppressed;

        internal MultiplayerSaveRefusalLog(Action<string> sink, Func<long> clock)
        {
            if (sink == null) throw new ArgumentNullException(nameof(sink));
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            write = sink;
            nowMilliseconds = clock;
        }

        /// <summary>Lines written since the log was made.</summary>
        internal int Written => written;

        /// <summary>Refusals that were not written because their sender had just been logged.</summary>
        internal int Suppressed => suppressed;

        /// <summary>
        /// Notes one refusal from one sender. The first for a sender is written; repeats inside the
        /// interval only count. A sink that throws costs nothing.
        /// </summary>
        internal void Note(ulong senderSteamId, string what)
        {
            float seconds = nowMilliseconds() / 1000f;
            if (!throttle.ShouldLog(MultiplayerSaveMessageCodec.Opcode, senderSteamId, seconds))
            {
                suppressed++;
                return;
            }
            written++;
            try { write("[MultiplayerSave] " + what); }
            catch (Exception) { }
        }

        internal void Clear() => throttle.Clear();
    }
}
