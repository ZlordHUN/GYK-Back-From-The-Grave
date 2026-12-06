using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Retained by the receiver for one exact application tuple, independently of
    // component/subscription resets. Full and events share each physical sender's
    // fence. Callers authenticate origins and enforce the bounded admitted roster.
    // The host-issued world generation is part of the tuple: an activation,
    // retirement or replacement of that generation retires the whole sequence
    // namespace, including the outgoing counter and every accepted-origin mark.
    internal sealed class ZoneNavSequenceState
    {
        private readonly ActorOperationSessionBinding session;
        private readonly ulong worldGenerationId;
        internal ulong WorldGenerationId => worldGenerationId;
        internal uint NextSequence { get; private set; }
        internal readonly Dictionary<ulong, uint> Received = new Dictionary<ulong, uint>();

        internal ZoneNavSequenceState(ActorOperationSessionBinding session,
            ulong worldGenerationId)
        {
            this.session = session;
            this.worldGenerationId = worldGenerationId;
        }

        internal bool MatchesSession(ActorOperationSessionBinding other) => session != null && other != null &&
            session.LobbyId == other.LobbyId && session.HostSteamId == other.HostSteamId &&
            session.Epoch == other.Epoch && session.LocalActorSteamId == other.LocalActorSteamId &&
            session.Role == other.Role;

        internal bool Matches(ActorOperationSessionBinding other, ulong otherWorldGenerationId) =>
            MatchesSession(other) && worldGenerationId == otherWorldGenerationId;

        internal bool TryReserve(uint expected)
        {
            // A rejected send consumes its reservation; never wrap or reuse it.
            if (expected != NextSequence || expected == uint.MaxValue) return false;
            NextSequence++;
            return true;
        }

        internal bool CanAccept(ulong origin, uint sequence) => origin != 0 &&
            (!Received.TryGetValue(origin, out var previous) || sequence > previous);

        internal void RecordAccepted(ulong origin, uint sequence) { Received[origin] = sequence; }

        // A released origin restarts its counter at zero, so the departed
        // incarnation's mark would drop its snapshots and events until the new
        // counter passed it. Retiring the mark admits that origin exactly like
        // one that was never seen. The local outgoing counter is kept: this
        // side never reuses a sequence number within the tuple.
        internal void Forget(ulong origin)
        {
            if (origin == 0) return;
            Received.Remove(origin);
        }
    }
}
