using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The accepted application session a sleep-sync frame was admitted under.
    /// <para>
    /// The snapshot's optional identity roster and the host's counted-member
    /// selection both issue callback-capable Steam lobby queries after
    /// admission. A caller pins the exact session, local actor, lobby owner and
    /// activated world generation before those reads, then compares them
    /// immediately before sleep policy, roster state or remote presentations
    /// are changed. Pinned values are plain identities; no native object is
    /// retained and no query runs inside this type.
    /// </para>
    /// </summary>
    internal readonly struct SleepSessionAuthority
    {
        private readonly ulong lobbyId;
        private readonly ulong localActorSteamId;
        private readonly ulong hostSteamId;
        private readonly ulong worldGenerationId;
        private readonly ActorOperationSessionRole role;
        private readonly ActorOperationSessionBinding session;

        private SleepSessionAuthority(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong hostSteamId,
            ulong worldGenerationId,
            ActorOperationSessionRole role,
            ActorOperationSessionBinding session)
        {
            this.lobbyId = lobbyId;
            this.localActorSteamId = localActorSteamId;
            this.hostSteamId = hostSteamId;
            this.worldGenerationId = worldGenerationId;
            this.role = role;
            this.session = session;
        }

        /// <summary>
        /// Accepts one role, raw live identities and the already-resolved
        /// bindings. A zero lobby, actor, owner, sender or generation means the
        /// corresponding live query was unavailable and the frame is refused.
        /// A client authority must come from the current lobby owner; a host
        /// authority must be the local host of its own lobby.
        /// </summary>
        internal static bool TryCapture(
            ulong lobbyId,
            ulong localActorSteamId,
            ulong lobbyOwnerSteamId,
            ulong senderSteamId,
            ActorOperationSessionRole role,
            ActorOperationSessionBinding currentSession,
            ulong activeWorldGenerationId,
            ActorOperationSessionBinding activeWorldSession,
            out SleepSessionAuthority authority)
        {
            authority = default(SleepSessionAuthority);
            if (lobbyId == 0UL || localActorSteamId == 0UL ||
                lobbyOwnerSteamId == 0UL || senderSteamId == 0UL)
            {
                return false;
            }

            bool senderMatchesRole = role == ActorOperationSessionRole.Client
                ? lobbyOwnerSteamId == senderSteamId
                : localActorSteamId == senderSteamId;
            if (!senderMatchesRole ||
                (role == ActorOperationSessionRole.Host &&
                 localActorSteamId != lobbyOwnerSteamId))
            {
                return false;
            }

            if (currentSession == null || currentSession.Role != role ||
                currentSession.LobbyId != lobbyId ||
                currentSession.LocalActorSteamId != localActorSteamId ||
                currentSession.HostSteamId != lobbyOwnerSteamId)
            {
                return false;
            }

            // The activated world must be the exact admitted application
            // session's world: a successor generation, an unactivated world or
            // another session's world cannot carry this frame's mutation.
            if (activeWorldGenerationId == 0UL ||
                !ReferenceEquals(activeWorldSession, currentSession))
            {
                return false;
            }

            authority = new SleepSessionAuthority(
                lobbyId,
                localActorSteamId,
                lobbyOwnerSteamId,
                activeWorldGenerationId,
                role,
                currentSession);
            return true;
        }

        /// <summary>
        /// Exact currentness of every pinned identity. A zero lobby or
        /// generation in <paramref name="current"/> means that live query is
        /// unavailable now, which is a refusal rather than a match.
        /// </summary>
        internal bool IsCurrent(SleepSessionObservation current)
        {
            return current.SyncEnabled && current.Online &&
                current.LocalIsHost ==
                    (role == ActorOperationSessionRole.Host) &&
                current.LobbyId != 0UL && current.LobbyId == lobbyId &&
                current.LocalActorSteamId != 0UL &&
                current.LocalActorSteamId == localActorSteamId &&
                current.HostSteamId != 0UL &&
                current.HostSteamId == hostSteamId &&
                current.WorldGenerationId != 0UL &&
                current.WorldGenerationId == worldGenerationId &&
                ReferenceEquals(current.WorldSession, current.Session) &&
                ReferenceEquals(current.Session, session) &&
                session != null && session.LobbyId == lobbyId &&
                session.LocalActorSteamId == localActorSteamId &&
                session.HostSteamId == hostSteamId && session.Role == role;
        }
    }

    /// <summary>
    /// The live values a sleep-sync path compared against its pinned
    /// <see cref="SleepSessionAuthority"/>. Zero identities stand for a query
    /// that is currently unavailable.
    /// </summary>
    internal readonly struct SleepSessionObservation
    {
        internal readonly bool SyncEnabled;
        internal readonly bool Online;
        internal readonly bool LocalIsHost;
        internal readonly ulong LobbyId;
        internal readonly ulong LocalActorSteamId;
        internal readonly ulong HostSteamId;
        internal readonly ulong WorldGenerationId;
        internal readonly ActorOperationSessionBinding Session;
        internal readonly ActorOperationSessionBinding WorldSession;

        internal SleepSessionObservation(
            bool syncEnabled,
            bool online,
            bool localIsHost,
            ulong lobbyId,
            ulong localActorSteamId,
            ulong hostSteamId,
            ulong worldGenerationId,
            ActorOperationSessionBinding session,
            ActorOperationSessionBinding worldSession)
        {
            SyncEnabled = syncEnabled;
            Online = online;
            LocalIsHost = localIsHost;
            LobbyId = lobbyId;
            LocalActorSteamId = localActorSteamId;
            HostSteamId = hostSteamId;
            WorldGenerationId = worldGenerationId;
            Session = session;
            WorldSession = worldSession;
        }
    }
}
