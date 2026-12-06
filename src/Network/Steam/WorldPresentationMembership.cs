using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Session-lifetime proof that a peer belongs in the local world
    /// presentation roster. Membership is promoted only after a successful
    /// native load, or installed from a current host-authored participation
    /// roster. It is intentionally separate from expiring load/save attempts.
    /// </summary>
    internal sealed class WorldPresentationMembership
    {
        /// <summary>
        /// Opaque, one-use staging identity for a typed native startup. It is
        /// deliberately not visible as world membership until the caller
        /// confirms that the native startup has actually reached
        /// game_started.
        /// </summary>
        internal sealed class TypedWorldEntryPromotion
        {
            private readonly WorldPresentationMembership owner;
            private readonly ActorOperationSessionBinding session;
            private readonly WorldEntryLoadAttempt attempt;
            private readonly object startupProof;

            internal TypedWorldEntryPromotion(
                WorldPresentationMembership owner,
                ActorOperationSessionBinding session,
                WorldEntryLoadAttempt attempt,
                object startupProof)
            {
                this.owner = owner;
                this.session = session;
                this.attempt = attempt;
                this.startupProof = startupProof;
            }

            internal bool IsCurrentPassive(object exactStartupProof) =>
                owner != null && owner.IsCurrentTypedWorldEntryPromotion(
                    this, session, attempt, startupProof, exactStartupProof);

            internal ActorOperationSessionBinding Session => session;
            internal WorldEntryLoadAttempt Attempt => attempt;
        }

        internal sealed class PeerParticipationToken
        {
            private readonly WorldPresentationMembership owner;
            private readonly ActorOperationSessionBinding session;
            private readonly ulong peerSteamId;
            private readonly object lifetime;

            internal PeerParticipationToken(
                WorldPresentationMembership owner,
                ActorOperationSessionBinding session,
                ulong peerSteamId,
                object lifetime)
            {
                this.owner = owner;
                this.session = session;
                this.peerSteamId = peerSteamId;
                this.lifetime = lifetime;
            }

            internal ActorOperationSessionBinding Session => session;
            internal ulong PeerSteamId => peerSteamId;

            internal bool IsCurrentPassive() => owner != null &&
                owner.IsPeerParticipationCurrent(this, session, peerSteamId,
                    lifetime);
        }

        private ActorOperationSessionBinding session;
        private bool enteredWorld;
        private bool hasHostRoster;
        private ulong rosterRevision;
        private long mutationGeneration;
        private TypedWorldEntryPromotion pendingTypedWorldEntryPromotion;
        private readonly HashSet<ulong> peers = new HashSet<ulong>();
        private readonly Dictionary<ulong, object> peerLifetimes =
            new Dictionary<ulong, object>();
        private readonly HashSet<ulong> retiredPeerLifetimes =
            new HashSet<ulong>();

        internal bool PromoteSuccessfulWorldEntry(
            ActorOperationSessionBinding currentSession,
            WorldEntryLoadAttempt attempt,
            bool gameStarted)
        {
            if (!gameStarted || currentSession == null || attempt == null ||
                !attempt.MatchesSession(currentSession) ||
                !attempt.Contains(currentSession.LocalActorSteamId))
                return false;

            BindSession(currentSession);
            mutationGeneration++;
            enteredWorld = true;
            // A full host roster can arrive before the newcomer completes its
            // own fade. It is newer authority than the pair descriptor and must
            // not be overwritten by that local subset.
            if (!hasHostRoster)
            {
                for (int i = 0; i < attempt.Roster.Count; i++)
                {
                    ulong peer = attempt.Roster[i];
                    if (peer != currentSession.LocalActorSteamId)
                        AddPeer(peer);
                }
                if (currentSession.Role == ActorOperationSessionRole.Host &&
                    rosterRevision == 0UL)
                    rosterRevision = 1UL;
            }
            return true;
        }

        /// <summary>
        /// Binds the exact initial attempt for a typed native startup without
        /// making it visible to presentation queries or roster construction.
        /// The opaque proof is issued by the GameLoadSync startup gate.
        /// </summary>
        internal bool TryStageTypedWorldEntry(
            ActorOperationSessionBinding currentSession,
            WorldEntryLoadAttempt attempt,
            object startupProof,
            out TypedWorldEntryPromotion promotion)
        {
            promotion = null;
            if (currentSession == null || attempt == null || startupProof == null ||
                !attempt.MatchesSession(currentSession) ||
                !attempt.Contains(currentSession.LocalActorSteamId) ||
                enteredWorld)
                return false;

            BindSession(currentSession);
            var candidate = new TypedWorldEntryPromotion(this, currentSession,
                attempt, startupProof);
            pendingTypedWorldEntryPromotion = candidate;
            mutationGeneration++;
            promotion = candidate;
            return true;
        }

        /// <summary>
        /// Commits only the exact staged typed startup after the actual native
        /// game-start flag is true. This intentionally delegates to the same
        /// strict promotion path used by non-typed native loads.
        /// </summary>
        internal bool TryCompleteTypedWorldEntry(
            TypedWorldEntryPromotion promotion,
            object exactStartupProof,
            bool gameStarted)
        {
            if (!gameStarted || promotion == null ||
                !promotion.IsCurrentPassive(exactStartupProof) ||
                !ReferenceEquals(session, promotion.Session))
                return false;

            if (!PromoteSuccessfulWorldEntry(session, promotion.Attempt,
                    gameStarted))
                return false;
            if (!ReferenceEquals(pendingTypedWorldEntryPromotion, promotion))
                return false;
            pendingTypedWorldEntryPromotion = null;
            mutationGeneration++;
            return true;
        }

        internal bool TryCancelTypedWorldEntry(
            TypedWorldEntryPromotion promotion, object exactStartupProof)
        {
            if (promotion == null ||
                !promotion.IsCurrentPassive(exactStartupProof))
                return false;
            pendingTypedWorldEntryPromotion = null;
            mutationGeneration++;
            return true;
        }

        internal bool HasEnteredWorld(
            ActorOperationSessionBinding currentSession,
            bool gameStarted) =>
            gameStarted && enteredWorld && ReferenceEquals(session, currentSession);

        /// <summary>
        /// Whether this exact session has at least one peer in the admitted world-presentation roster.
        /// Lobby admission and a pending running-join descriptor do not count as live-world membership.
        /// </summary>
        internal bool HasPeersEnteredWorld(
            ActorOperationSessionBinding currentSession,
            bool gameStarted) =>
            HasEnteredWorld(currentSession, gameStarted) && peers.Count > 0;

        internal bool ApplyHostRoster(
            ActorOperationSessionBinding currentSession,
            ulong revision,
            IReadOnlyList<ulong> actors)
        {
            long generation = mutationGeneration;
            if (!WorldParticipantRosterCodec.EnsureCoverage() ||
                currentSession?.Role != ActorOperationSessionRole.Client ||
                revision == 0UL || actors == null ||
                !WorldParticipantRosterCodec.TrySnapshot(() => actors.Count, i => actors[i], out ulong[] frozen))
                return false;

            bool hasHost = false;
            bool hasLocal = false;
            ulong previous = 0UL;
            for (int i = 0; i < frozen.Length; i++)
            {
                ulong actor = frozen[i];
                if (actor == 0UL || actor <= previous) return false;
                previous = actor;
                hasHost |= actor == currentSession.HostSteamId;
                hasLocal |= actor == currentSession.LocalActorSteamId;
            }
            if (!hasHost || !hasLocal || generation != mutationGeneration || !WorldParticipantRosterCodec.EnsureCoverage()) return false;

            BindSession(currentSession);
            if (revision < rosterRevision) return false;
            if (revision == rosterRevision)
                return hasHostRoster && RosterEquals(frozen);

            mutationGeneration++;
            var nextPeers = new HashSet<ulong>();
            for (int i = 0; i < frozen.Length; i++)
            {
                ulong actor = frozen[i];
                if (actor != currentSession.LocalActorSteamId)
                    nextPeers.Add(actor);
            }
            foreach (ulong existing in new List<ulong>(peers))
                if (!nextPeers.Contains(existing)) RemovePeer(existing);
            foreach (ulong incoming in nextPeers) AddPeer(incoming);
            rosterRevision = revision;
            hasHostRoster = true;
            return true;
        }

        internal bool AddAcceptedWorldPeer(
            ActorOperationSessionBinding currentSession,
            CSteamID peer,
            bool gameStarted)
        {
            if (!HasEnteredWorld(currentSession, gameStarted) ||
                peer == CSteamID.Nil || peer.m_SteamID == currentSession.LocalActorSteamId)
                return false;
            if (peers.Contains(peer.m_SteamID))
                return peerLifetimes.ContainsKey(peer.m_SteamID);
            if (!CanAdvanceRevisionForHost())
                return false;
            AddPeer(peer.m_SteamID);
            mutationGeneration++;
            AdvanceRevisionForHost();
            return true;
        }

        internal bool Contains(
            ActorOperationSessionBinding currentSession,
            CSteamID peer,
            bool gameStarted) =>
            HasEnteredWorld(currentSession, gameStarted) && peer != CSteamID.Nil &&
            peer.m_SteamID != currentSession.LocalActorSteamId &&
            peers.Contains(peer.m_SteamID);

        /// <summary>
        /// Captures the exact admitted world-membership lifetime for one peer.
        /// Compatibility and actor-registry admission alone do not mint this
        /// token; the peer must be in the completed presentation roster.
        /// </summary>
        internal bool TryCapturePeerParticipation(
            ActorOperationSessionBinding currentSession,
            CSteamID peer,
            bool gameStarted,
            out PeerParticipationToken token)
        {
            token = null;
            if (!HasEnteredWorld(currentSession, gameStarted) ||
                peer == CSteamID.Nil ||
                peer.m_SteamID == currentSession.LocalActorSteamId ||
                retiredPeerLifetimes.Contains(peer.m_SteamID) ||
                !peers.Contains(peer.m_SteamID) ||
                !peerLifetimes.TryGetValue(peer.m_SteamID,
                    out object lifetime) || lifetime == null)
                return false;

            var candidate = new PeerParticipationToken(this, currentSession,
                peer.m_SteamID, lifetime);
            if (!candidate.IsCurrentPassive()) return false;
            token = candidate;
            return true;
        }

        private bool IsPeerParticipationCurrent(
            PeerParticipationToken token,
            ActorOperationSessionBinding currentSession,
            ulong peerSteamId,
            object lifetime) => token != null &&
                ReferenceEquals(session, currentSession) && enteredWorld &&
                peerSteamId != 0UL && peers.Contains(peerSteamId) &&
                peerLifetimes.TryGetValue(peerSteamId,
                    out object currentLifetime) &&
                ReferenceEquals(lifetime, currentLifetime);

        internal bool Remove(CSteamID peer)
        {
            if (peer == CSteamID.Nil || !peers.Contains(peer.m_SteamID))
                return false;
            if (!CanAdvanceRevisionForHost())
            {
                // The roster revision cannot encode a departure, but local
                // mutation admission must still fail closed. Keep the public
                // roster unchanged and permanently retire this peer's token
                // for the exhausted session so same-ID readmission cannot
                // revive an earlier capability.
                peerLifetimes.Remove(peer.m_SteamID);
                retiredPeerLifetimes.Add(peer.m_SteamID);
                return false;
            }
            RemovePeer(peer.m_SteamID);
            mutationGeneration++;
            AdvanceRevisionForHost();
            return true;
        }

        internal bool TryBuildHostRoster(
            ActorOperationSessionBinding currentSession,
            bool gameStarted,
            out ulong revision,
            out ulong[] actors)
        {
            revision = 0UL;
            actors = null;
            if (!WorldParticipantRosterCodec.EnsureCoverage() || !HasEnteredWorld(currentSession, gameStarted) ||
                currentSession.Role != ActorOperationSessionRole.Host ||
                currentSession.LocalActorSteamId != currentSession.HostSteamId ||
                rosterRevision == 0UL)
                return false;

            var result = new List<ulong>(peers.Count + 1)
            {
                currentSession.LocalActorSteamId
            };
            foreach (ulong peer in peers)
                result.Add(peer);
            result.Sort();
            if (result.Count < 1 || result.Count > WorldEntryLoadAttempt.MaxRosterCount)
                return false;
            revision = rosterRevision;
            actors = result.ToArray();
            return true;
        }

        internal void Reset()
        {
            mutationGeneration++;
            pendingTypedWorldEntryPromotion = null;
            session = null;
            enteredWorld = false;
            hasHostRoster = false;
            rosterRevision = 0UL;
            peers.Clear();
            peerLifetimes.Clear();
            retiredPeerLifetimes.Clear();
        }

        private void BindSession(ActorOperationSessionBinding currentSession)
        {
            if (ReferenceEquals(session, currentSession))
                return;
            mutationGeneration++;
            pendingTypedWorldEntryPromotion = null;
            session = currentSession;
            enteredWorld = false;
            hasHostRoster = false;
            rosterRevision = 0UL;
            peers.Clear();
            peerLifetimes.Clear();
            retiredPeerLifetimes.Clear();
        }

        private bool IsCurrentTypedWorldEntryPromotion(
            TypedWorldEntryPromotion promotion,
            ActorOperationSessionBinding expectedSession,
            WorldEntryLoadAttempt expectedAttempt,
            object expectedStartupProof,
            object exactStartupProof) =>
            ReferenceEquals(pendingTypedWorldEntryPromotion, promotion) &&
            ReferenceEquals(session, expectedSession) &&
            expectedSession != null && expectedAttempt != null &&
            expectedStartupProof != null &&
            ReferenceEquals(expectedStartupProof, exactStartupProof) &&
            expectedAttempt.MatchesSession(expectedSession) &&
            expectedAttempt.Contains(expectedSession.LocalActorSteamId) &&
            !enteredWorld;

        private void AddPeer(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || retiredPeerLifetimes.Contains(peerSteamId) ||
                !peers.Add(peerSteamId)) return;
            peerLifetimes[peerSteamId] = new object();
        }

        private void RemovePeer(ulong peerSteamId)
        {
            if (!peers.Remove(peerSteamId)) return;
            peerLifetimes.Remove(peerSteamId);
        }

        private bool CanAdvanceRevisionForHost() =>
            session?.Role != ActorOperationSessionRole.Host ||
            rosterRevision != ulong.MaxValue;

        private void AdvanceRevisionForHost()
        {
            if (session?.Role != ActorOperationSessionRole.Host)
                return;
            rosterRevision++;
        }

        private bool RosterEquals(IReadOnlyList<ulong> actors)
        {
            if (session == null || actors == null || actors.Count != peers.Count + 1)
                return false;

            bool containsLocal = false;
            for (int i = 0; i < actors.Count; i++)
            {
                ulong actor = actors[i];
                if (actor == session.LocalActorSteamId)
                {
                    containsLocal = true;
                    continue;
                }
                if (!peers.Contains(actor))
                    return false;
            }
            return containsLocal;
        }
    }
}
