using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Production binding of the host side of the replica ACK, first half: when a
    /// publication that other players must install has just committed, freeze the
    /// pending durable roster of its remote members. The publishers that can have
    /// remote members today are the H2 entrant publication and the newcomer
    /// enrollment (host start and running join); each calls
    /// <see cref="FreezeCommitted"/> once, after the commit is durable and announced,
    /// and before any transfer of the revision can be offered.
    /// <para>
    /// The freeze is bookkeeping about an already final commit: it can be refused,
    /// find a busy lease or fail to write, and none of that changes the head, the
    /// announcement or the start. A missing roster is unknown, never zero. A
    /// publication whose roster holds no remote member freezes nothing at all.
    /// </para>
    /// <para>
    /// The live entry is bound to the host's actor-operation session, not to the
    /// publisher that froze it: it stays valid while that exact session is current
    /// (a late peer may still report after the start, the load or the publisher's own
    /// attempt ended) and leaves memory with it.
    /// </para>
    /// <para>
    /// The second half serves the opcode-124 transport (protocol revision 61):
    /// it describes the frozen context an offer may carry to one required peer,
    /// charges a report frame against that peer's window, turns an authenticated
    /// report into evidence from the frozen digests and never from the frame,
    /// records a required peer as failed, and retires a session's entries. The
    /// transport authenticates the sender; this type decides nothing about the
    /// network and moves no head.
    /// </para>
    /// </summary>
    internal static class HostReplicaAckProduction
    {
        // One bounded owner for the process. Each entry carries its own session
        // check, so a finished session's entries leave memory without a teardown hook.
        private static readonly CheckpointReplicaAckOwner SharedOwner =
            new CheckpointReplicaAckOwner();

        /// <summary>
        /// The one owner the transport hands authenticated reports to.
        /// </summary>
        internal static CheckpointReplicaAckOwner Owner => SharedOwner;

        /// <summary>True while at least one frozen roster is live for a current session.</summary>
        internal static bool HasLiveEntries
        {
            get
            {
                try { return SharedOwner.Count > 0; }
                catch (Exception) { return false; }
            }
        }

        /// <summary>
        /// How long a frozen roster may wait for a required peer that neither
        /// reports nor leaves. It is a fail-safe, not the normal completion path;
        /// a later exact report still recovers the peer.
        /// </summary>
        internal const double PeerAckTimeoutSeconds = 600.0;

        /// <summary>
        /// Records every still-pending peer of a roster older than the timeout as
        /// failed. The owner captures the exact entry incarnations and the bounded
        /// store write path revalidates them. Called from the host's transfer pump;
        /// it writes only when a roster actually expires.
        /// </summary>
        internal static int TryExpirePending(ICheckpointPublicationFiles files)
        {
            try
            {
                int marked = SharedOwner.TryExpirePending(PeerAckTimeoutSeconds,
                    (byte)CheckpointReplicaAckFailureReason.AckTimedOut, files);
                if (marked > 0)
                    Log(false, "[ReplicaAck] timed out " + marked +
                        " pending required peer record(s) after " +
                        PeerAckTimeoutSeconds.ToString("0") + " s.");
                return marked;
            }
            catch (Exception) { return 0; }
        }

        /// <summary>
        /// Adopts the durable roster of a checkpoint this host froze in an earlier
        /// process. The offer that follows then carries the original ACK session,
        /// package and transfer digests, so a resumed receiver's report reaches its
        /// durable peer record instead of being refused as untracked. The current
        /// host session supplies only the live lifetime fence.
        /// </summary>
        internal static bool TryAdoptDurableRoster(string storeRoot,
            CampaignRevisionReference reference, ActorOperationSessionBinding session,
            Func<bool> sessionCurrent, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckFailure failure)
        {
            failure = CheckpointReplicaAckFailure.InvalidInput;
            try
            {
                if (session == null || session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL ||
                    session.LocalActorSteamId != session.HostSteamId ||
                    string.IsNullOrEmpty(storeRoot) || reference == null ||
                    sessionCurrent == null || files == null) return false;
                if (!sessionCurrent()) return false;
                if (!SharedOwner.TryAdoptDurableRoster(storeRoot, reference,
                        sessionCurrent, session, files, out failure,
                        out bool adopted)) return false;
                if (adopted)
                    Log(false, "[ReplicaAck] adopted the durable roster of revision " +
                        reference.Revision + " after a restart.");
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
        }

        internal static void FreezeCommitted(string storeRoot,
            CampaignRevisionReference committed, ActorOperationSessionBinding session,
            IReadOnlyList<ulong> sessionRoster, string publisher)
        {
            try
            {
                string revision = committed == null ? "?" : committed.Revision.ToString();
                if (session == null || session.Role != ActorOperationSessionRole.Host ||
                    session.LocalActorSteamId == 0UL ||
                    session.LocalActorSteamId != session.HostSteamId)
                {
                    Log(true, "[ReplicaAck] " + publisher + " left revision " + revision +
                        " without a replica roster (the session is not this host's); " +
                        "the commit is unchanged.");
                    return;
                }
                CheckpointReplicaAckFreezeOutcome outcome = SharedOwner.TryFreezeAndTrack(
                    storeRoot, committed, session.HostSteamId, sessionRoster, session,
                    () => IsCurrent(session),
                    CheckpointPublicationStore.DefaultFilesForAuxiliaryStores, null,
                    out CheckpointReplicaAckFailure failure);
                if (outcome == CheckpointReplicaAckFreezeOutcome.NoRemotePeers) return;
                if (outcome == CheckpointReplicaAckFreezeOutcome.FrozenNoRemotePeers)
                {
                    Log(false, "[ReplicaAck] " + publisher +
                        " recorded the zero-peer roster of revision " + revision + ".");
                    return;
                }
                if (outcome == CheckpointReplicaAckFreezeOutcome.Frozen)
                    Log(false, "[ReplicaAck] " + publisher + " froze the replica roster of revision " +
                        revision + ".");
                else
                    Log(true, "[ReplicaAck] " + publisher + " left revision " + revision +
                        " without a replica roster (" + outcome + ", " + failure +
                        "); the commit is unchanged.");
            }
            catch (Exception ex)
            {
                Log(true, "[ReplicaAck] " + publisher + " could not freeze a replica roster: " +
                    ex.GetType().Name + "; the commit is unchanged.");
            }
        }

        /// <summary>
        /// The ACK context an offer of <paramref name="reference"/> may carry to one
        /// receiver: only when the revision is tracked under a current session, the
        /// receiver is named by its frozen roster, and the frozen package digest is
        /// the very content digest this offer serves and the frozen transfer digest
        /// derives from the offered length. Anything else offers no context and the
        /// roster stays pending.
        /// </summary>
        internal static bool TryDescribeOffer(CampaignRevisionReference reference,
            ulong receiverSteamId, ulong totalBytes, byte[] contentDigest,
            out CheckpointReplicaAckOfferContext context)
        {
            context = null;
            try
            {
                if (reference == null || receiverSteamId == 0UL || totalBytes == 0UL ||
                    totalBytes > (ulong)long.MaxValue ||
                    !SharedOwner.TryGetOfferForPeer(reference, receiverSteamId,
                        out CheckpointReplicaAckOfferContext frozen) || frozen == null ||
                    !CheckpointReplicaAckIdentity.DigestsEqual(frozen.GetPackageDigest(),
                        contentDigest) ||
                    !CheckpointReplicaAckIdentity.TryDeriveTransferDigest(reference,
                        (long)totalBytes, frozen.GetPackageDigest(),
                        out byte[] derived) ||
                    !CheckpointReplicaAckIdentity.DigestsEqual(derived,
                        frozen.GetTransferDigest())) return false;
                context = frozen;
                return true;
            }
            catch (Exception)
            {
                context = null;
                return false;
            }
        }

        /// <summary>
        /// Charges one report frame of a required peer against its window for the
        /// checkpoint it names, before the transport spends any heavier work on it.
        /// </summary>
        internal static bool TryChargeReport(ulong senderSteamId,
            CampaignRevisionReference reference, float nowSeconds, int maximumFrames,
            float windowSeconds)
        {
            try
            {
                return SharedOwner.TryChargeReport(senderSteamId, reference, nowSeconds,
                    maximumFrames, windowSeconds);
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Builds the evidence of a report from the frozen context: the package and
        /// transfer digests are the frozen ones and the report supplies only the ACK
        /// session GUID and the two digests the receiver re-hashed. The peer is the
        /// authenticated transport peer, never a value from the frame. The report must
        /// have arrived under the very session binding the roster was frozen under.
        /// </summary>
        internal static bool TryBuildReportEvidence(ulong authenticatedPeerSteamId,
            ActorOperationSessionBinding currentSession, CampaignRevisionReference reference,
            Guid ackSessionId, byte[] installedContainerDigest, byte[] revisionIndexDigest,
            out CheckpointReplicaAckEvidence evidence)
        {
            evidence = null;
            try
            {
                if (authenticatedPeerSteamId == 0UL || currentSession == null ||
                    reference == null ||
                    !SharedOwner.TryGetSessionKey(reference, out object frozenSession) ||
                    !ReferenceEquals(frozenSession, currentSession) ||
                    !SharedOwner.TryGetOfferForPeer(reference, authenticatedPeerSteamId,
                        out CheckpointReplicaAckOfferContext frozen) || frozen == null)
                    return false;
                return CheckpointReplicaAckEvidence.TryCreate(authenticatedPeerSteamId,
                    reference, frozen.GetPackageDigest(), frozen.GetTransferDigest(),
                    ackSessionId, installedContainerDigest, revisionIndexDigest,
                    out evidence, out _);
            }
            catch (Exception)
            {
                evidence = null;
                return false;
            }
        }

        /// <summary>
        /// Records an authenticated report against its frozen roster: the peer is
        /// the transport's authenticated peer and must be the one the evidence names.
        /// When the report completes the roster, the live entry has nothing left to
        /// receive and is retired; the durable records stay.
        /// </summary>
        internal static bool TryAcceptReport(ulong authenticatedPeerSteamId,
            CheckpointReplicaAckEvidence evidence, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckOwnerFailure failure,
            out CheckpointReplicaAckFailure storeFailure)
        {
            failure = CheckpointReplicaAckOwnerFailure.InvalidInput;
            storeFailure = CheckpointReplicaAckFailure.None;
            try
            {
                if (evidence == null || files == null) return false;
                if (!SharedOwner.TryAccept(authenticatedPeerSteamId, evidence, files,
                        out failure, out storeFailure)) return false;
                if (SharedOwner.TryGetProgress(evidence.Reference, out int pending,
                        out _, out int failed) && pending == 0 && failed == 0)
                    SharedOwner.Retire(evidence.Reference);
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointReplicaAckOwnerFailure.StorageFailure;
                storeFailure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
        }

        /// <summary>
        /// Records a required peer as failed for the live revisions that still wait
        /// for it (every one when <paramref name="referenceOrNull"/> is null). A peer
        /// that acknowledged keeps its acknowledgement and a later exact report
        /// recovers a failed one. Returns how many revisions recorded the failure.
        /// </summary>
        internal static int MarkPeerFailed(ulong peerSteamId,
            CampaignRevisionReference referenceOrNull,
            CheckpointReplicaAckFailureReason reason, ICheckpointPublicationFiles files)
        {
            try
            {
                return SharedOwner.TryMarkFailed(peerSteamId, referenceOrNull, (byte)reason,
                    files);
            }
            catch (Exception) { return 0; }
        }

        /// <summary>
        /// Captures the bounded pending-entry targets for a failure while the exact
        /// originating host session is current. The returned operation is safe to
        /// enqueue because it cannot resolve a later entry by revision alone.
        /// </summary>
        internal static bool TryCapturePeerFailure(ulong peerSteamId,
            CampaignRevisionReference referenceOrNull,
            CheckpointReplicaAckFailureReason reason,
            ActorOperationSessionBinding session,
            out CheckpointReplicaAckOwner.FailureOperation operation)
        {
            operation = null;
            try
            {
                if (peerSteamId == 0UL || session == null ||
                    session.Role != ActorOperationSessionRole.Host ||
                    !IsCurrent(session)) return false;
                return SharedOwner.TryCaptureFailureOperation(peerSteamId,
                    referenceOrNull, (byte)reason, session, out operation) &&
                    operation != null && operation.IsOwnedBy(SharedOwner);
            }
            catch (Exception)
            {
                operation = null;
                return false;
            }
        }

        /// <summary>Applies a worker-owned operation only through its minting owner.</summary>
        internal static int ApplyPeerFailure(
            CheckpointReplicaAckOwner.FailureOperation operation,
            ICheckpointPublicationFiles files)
        {
            try
            {
                if (operation == null || files == null ||
                    !operation.IsOwnedBy(SharedOwner)) return 0;
                return SharedOwner.TryMarkFailed(operation, files);
            }
            catch (Exception) { return 0; }
        }

        /// <summary>
        /// A host session ended or was replaced: every entry frozen under it leaves
        /// memory, so no report of the old session can be accepted. Nothing durable
        /// changes.
        /// </summary>
        internal static int RetireSession(ActorOperationSessionBinding session)
        {
            try { return session == null ? 0 : SharedOwner.RetireSession(session); }
            catch (Exception) { return 0; }
        }

        // The exact host session binding is still the one current for its lobby.
        private static bool IsCurrent(ActorOperationSessionBinding session)
        {
            try
            {
                return ActorOperationSession.TryGetCurrent(session.LobbyId,
                           session.LocalActorSteamId, session.HostSteamId,
                           out ActorOperationSessionBinding current, out _) &&
                       ReferenceEquals(current, session);
            }
            catch (Exception) { return false; }
        }

        private static void Log(bool warning, string message)
        {
            try
            {
                if (warning) CoopMod.Logger.LogWarning(message);
                else CoopMod.Logger.LogInfo(message);
            }
            catch (Exception) { }
        }
    }
}
