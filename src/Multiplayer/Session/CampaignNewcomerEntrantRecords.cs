using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The newcomer keeper this installation produced for one exact world-entry
    /// attempt, kept for the received-entry check. It has no Steam or Unity
    /// dependency, so the received-entry pipeline links it without the lobby
    /// responder (<c>CampaignNewcomerEntrant</c>) that fills it. Content only: it
    /// grants no install, selection, or gameplay authority.
    /// </summary>
    internal static class CampaignNewcomerEntrantRecords
    {
        /// <summary>
        /// The exact attempt tuple a newcomer prepare named: lobby, host, epoch,
        /// world generation, load and canonical roster.
        /// </summary>
        internal sealed class AttemptIdentity
        {
            private readonly ulong[] roster;

            private AttemptIdentity(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
                ulong worldGenerationId, ulong loadId, ulong[] canonicalRoster)
            {
                LobbyId = lobbyId;
                HostSteamId = hostSteamId;
                SessionEpoch = sessionEpoch;
                WorldGenerationId = worldGenerationId;
                LoadId = loadId;
                roster = canonicalRoster;
            }

            internal ulong LobbyId { get; }
            internal ulong HostSteamId { get; }
            internal ulong SessionEpoch { get; }
            internal ulong WorldGenerationId { get; }
            internal ulong LoadId { get; }

            internal static bool TryCreate(ulong lobbyId, ulong hostSteamId,
                ulong sessionEpoch, ulong worldGenerationId, ulong loadId,
                IReadOnlyList<ulong> members, out AttemptIdentity identity)
            {
                identity = null;
                if (lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL ||
                    worldGenerationId == 0UL || loadId == 0UL || members == null ||
                    members.Count < 1)
                    return false;
                var copy = new ulong[members.Count];
                for (int i = 0; i < copy.Length; i++) copy[i] = members[i];
                Array.Sort(copy);
                for (int i = 0; i < copy.Length; i++)
                    if (copy[i] == 0UL || (i > 0 && copy[i] == copy[i - 1])) return false;
                if (Array.BinarySearch(copy, hostSteamId) < 0) return false;
                identity = new AttemptIdentity(lobbyId, hostSteamId, sessionEpoch,
                    worldGenerationId, loadId, copy);
                return true;
            }

            /// <summary>True only for a started attempt with exactly this tuple.</summary>
            internal bool Matches(WorldEntryLoadAttempt started)
            {
                if (started == null || started.LobbyId != LobbyId ||
                    started.HostSteamId != HostSteamId ||
                    started.SessionEpoch != SessionEpoch ||
                    started.WorldGenerationId != WorldGenerationId ||
                    started.LoadId != LoadId || started.Roster == null ||
                    started.Roster.Count != roster.Length)
                    return false;
                var members = new ulong[roster.Length];
                for (int i = 0; i < members.Length; i++) members[i] = started.Roster[i];
                Array.Sort(members);
                for (int i = 0; i < members.Length; i++)
                    if (members[i] != roster[i]) return false;
                return true;
            }
        }

        /// <summary>The live record of one newcomer enrollment of this player.</summary>
        internal interface IProvider
        {
            ActorOperationSessionBinding Session { get; }
            AttemptIdentity Identity { get; }
            /// <summary>Null until a body was produced.</summary>
            ProducedNewcomer Snapshot();
            void Retire();
        }

        /// <summary>What this player produced and was told, for one attempt.</summary>
        internal sealed class ProducedNewcomer
        {
            private readonly byte[] body;

            internal ProducedNewcomer(ulong localSteamId, Guid enrollmentId,
                CampaignRevisionReference baseReference, float x, float y, float z,
                byte[] producedBody, CampaignRevisionReference publishedReference)
            {
                LocalSteamId = localSteamId;
                EnrollmentId = enrollmentId;
                BaseReference = baseReference;
                X = x;
                Y = y;
                Z = z;
                body = (byte[])producedBody.Clone();
                PublishedReference = publishedReference;
            }

            internal ulong LocalSteamId { get; }
            internal Guid EnrollmentId { get; }
            internal CampaignRevisionReference BaseReference { get; }
            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }
            /// <summary>Null until the host announced the continuation.</summary>
            internal CampaignRevisionReference PublishedReference { get; }
            internal byte[] CopyBody() => (byte[])body.Clone();
        }

        private static readonly object Gate = new object();
        private static IProvider current;

        /// <summary>Installs the one current record, retiring any previous one.</summary>
        internal static void Install(IProvider provider)
        {
            if (provider == null) return;
            IProvider previous;
            lock (Gate)
            {
                previous = current;
                current = provider;
            }
            if (previous != null && !ReferenceEquals(previous, provider)) previous.Retire();
        }

        /// <summary>True when this player has a newcomer record for this exact attempt.</summary>
        internal static bool HasRecordForAttempt(WorldEntryLoadAttempt attempt)
        {
            IProvider provider;
            lock (Gate) provider = current;
            return provider != null && attempt != null &&
                provider.Identity != null && provider.Identity.Matches(attempt);
        }

        /// <summary>
        /// The newcomer keeper this player produced for exactly
        /// <paramref name="attempt"/> in its exact session, if any.
        /// </summary>
        internal static bool TryGetProducedForAttempt(WorldEntryLoadAttempt attempt,
            out ProducedNewcomer produced)
        {
            produced = null;
            IProvider provider;
            lock (Gate) provider = current;
            if (provider == null || attempt == null || provider.Identity == null ||
                !provider.Identity.Matches(attempt) || !attempt.MatchesSession(provider.Session))
                return false;
            produced = provider.Snapshot();
            return produced != null;
        }

        /// <summary>
        /// The received-entry decision for one attempt. A player with no
        /// newcomer record for exactly this attempt passes unchanged; one with a
        /// record must find exactly its produced keeper in the admitted
        /// checkpoint; see <see cref="CampaignNewcomerReceivedCheck"/>.
        /// </summary>
        internal static bool TryVerifyReceived(WorldEntryLoadAttempt attempt,
            TypedCheckpointCustody custody, out string refusal)
        {
            refusal = string.Empty;
            if (!HasRecordForAttempt(attempt)) return true;
            refusal = "the received checkpoint did not contain this player's new keeper";
            if (!TryGetProducedForAttempt(attempt, out ProducedNewcomer produced) ||
                produced == null)
                return false;
            return CampaignNewcomerReceivedCheck.TryVerify(custody, produced.LocalSteamId,
                produced.BaseReference, produced.CopyBody(), produced.X, produced.Y,
                produced.Z, produced.PublishedReference, out refusal);
        }

        /// <summary>Retires the record of <paramref name="session"/> (any, when null).</summary>
        internal static void RetireForSession(ActorOperationSessionBinding session)
        {
            IProvider provider;
            lock (Gate)
            {
                provider = current;
                if (provider == null ||
                    (session != null && !ReferenceEquals(provider.Session, session)))
                    return;
                current = null;
            }
            provider.Retire();
        }
    }
}
