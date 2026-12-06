using System;
using System.Collections.Generic;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    internal enum CheckpointReplicaAckFreezeOutcome
    {
        /// <summary>Nothing was frozen; <c>failure</c> names why.</summary>
        Refused,
        /// <summary>The pending roster of every required remote peer is durable.</summary>
        Frozen,
        /// <summary>
        /// The publication needs no remote peer; its explicit zero-peer roster was
        /// written. No live entry is tracked because no receiver can report.
        /// </summary>
        FrozenNoRemotePeers,

        /// <summary>Legacy outcome: nothing was written for a solo-host publication.</summary>
        NoRemotePeers,
        /// <summary>The owning session was no longer current; nothing was written.</summary>
        SessionNotCurrent
    }

    /// <summary>
    /// One roster the host froze at a commit: the pending roster, the offer
    /// context a later transport will carry and the store it lives in.
    /// </summary>
    internal sealed class CheckpointReplicaAckFrozen
    {
        internal CheckpointReplicaAckFrozen(string storeRoot,
            CheckpointReplicaAckOfferContext offer, CheckpointReplicaAckRoster roster)
        {
            StoreRoot = storeRoot;
            Offer = offer;
            Roster = roster;
        }

        internal string StoreRoot { get; }
        internal CheckpointReplicaAckOfferContext Offer { get; }
        internal CheckpointReplicaAckRoster Roster { get; }
    }

    /// <summary>
    /// Host side of the replica ACK, step one: freeze the required remote peers of
    /// a just-committed head as a pending durable roster, with no wire change.
    /// <list type="bullet">
    /// <item>Only real remote peers are required: the session roster minus the
    /// host. No remote peer writes nothing at all, never a peer 0 and never a
    /// self-ACK.</item>
    /// <item>The committed container is reopened and verified, and the package and
    /// transfer digests are derived from those bytes, not supplied.</item>
    /// <item>A managed store takes its catalog lease first and the roster write then
    /// takes the store lease inside <c>TryFreezeAtCommit</c>: catalog before store.
    /// A standalone root has one lease.</item>
    /// <item>The roster is written only when the stored head is still exactly the
    /// committed reference. A refusal, a busy lease or a failed write changes
    /// nothing about the commit; the missing roster stays unknown.</item>
    /// </list>
    /// </summary>
    internal static class CheckpointReplicaAckFreeze
    {
#if CHECKPOINT_DURABILITY_TEST_SEAM
        internal static Action<string> StageCallbackForTest;
        private static void StageForTest(string stage) => StageCallbackForTest?.Invoke(stage);
#else
        private static void StageForTest(string stage) { }
#endif

        /// <summary>
        /// The session roster without the host, ascending and unique. The roster
        /// must name the host exactly once and every member exactly once; a zero, a
        /// repeat or a roster without its host is a malformed roster and is refused,
        /// not repaired.
        /// </summary>
        internal static bool TryRequiredRemotePeers(IReadOnlyList<ulong> sessionRoster,
            ulong hostSteamId, out ulong[] peers)
        {
            peers = null;
            if (sessionRoster == null || hostSteamId == 0UL) return false;
            var members = new List<ulong>();
            try
            {
                int count = sessionRoster.Count;
                if (count < 1 || count > CheckpointReplicaAckRoster.MaximumReplicas + 1)
                    return false;
                for (int i = 0; i < count; i++)
                {
                    ulong member = sessionRoster[i];
                    if (member == 0UL) return false;
                    members.Add(member);
                }
            }
            catch (Exception) { return false; }
            members.Sort();
            bool hostPresent = false;
            for (int i = 0; i < members.Count; i++)
            {
                if (i > 0 && members[i] == members[i - 1]) return false;
                hostPresent |= members[i] == hostSteamId;
            }
            if (!hostPresent) return false;
            members.Remove(hostSteamId);
            peers = members.ToArray();
            return true;
        }

        internal static CheckpointReplicaAckFreezeOutcome TryFreeze(string storeRoot,
            CampaignRevisionReference committed, ulong hostSteamId,
            IReadOnlyList<ulong> sessionRoster, Func<Guid> newSessionId,
            Func<bool> sessionCurrent, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckFrozen frozen,
            out CheckpointReplicaAckFailure failure)
        {
            frozen = null;
            failure = CheckpointReplicaAckFailure.InvalidInput;
            if (string.IsNullOrEmpty(storeRoot) || committed == null || hostSteamId == 0UL ||
                sessionRoster == null || sessionCurrent == null || files == null)
                return CheckpointReplicaAckFreezeOutcome.Refused;
            if (!TryRequiredRemotePeers(sessionRoster, hostSteamId, out ulong[] peers))
            {
                failure = CheckpointReplicaAckFailure.InvalidPeerSet;
                return CheckpointReplicaAckFreezeOutcome.Refused;
            }
            if (!SafeCurrent(sessionCurrent))
            {
                failure = CheckpointReplicaAckFailure.None;
                return CheckpointReplicaAckFreezeOutcome.SessionNotCurrent;
            }

            failure = CheckpointReplicaAckFailure.StorageFailure;
            try
            {
                string fullStoreRoot = Path.GetFullPath(storeRoot);
                byte[] packageDigest;
                byte[] transferDigest;
                CheckpointCommittedSnapshot snapshot = null;
                try
                {
                    failure = CheckpointReplicaAckFailure.HeadMismatch;
                    if (!CheckpointPublicationStore.TryOpenCommitted(fullStoreRoot, committed,
                            files, out snapshot, out _) || snapshot == null ||
                        snapshot.Reference == null || !snapshot.Reference.Equals(committed))
                        return CheckpointReplicaAckFreezeOutcome.Refused;
                    failure = CheckpointReplicaAckFailure.InvalidEvidence;
                    if (!CheckpointReplicaAckIdentity.TryDescribeCommitted(snapshot,
                            out packageDigest, out transferDigest))
                        return CheckpointReplicaAckFreezeOutcome.Refused;
                }
                finally
                {
                    try { snapshot?.Dispose(); }
                    catch (Exception) { }
                }

                CheckpointPublicationLease catalogLease = null;
                if (CheckpointReplicaInstallStore.TryGetManagedCatalogRootForStoreRoot(
                        fullStoreRoot, out string catalogRoot))
                {
                    failure = CheckpointReplicaAckFailure.StorageFailure;
                    if (!CheckpointPublicationLease.TryAcquireExisting(catalogRoot,
                            out catalogLease, out _))
                        return CheckpointReplicaAckFreezeOutcome.Refused;
                }
                using (catalogLease)
                {
                    StageForTest("freeze catalog lease held");
                    if (!SafeCurrent(sessionCurrent))
                    {
                        failure = CheckpointReplicaAckFailure.None;
                        return CheckpointReplicaAckFreezeOutcome.SessionNotCurrent;
                    }
                    Guid sessionId = newSessionId != null ? newSessionId() : Guid.NewGuid();
                    if (!CheckpointReplicaAckCompletion.TryFreezeAtCommit(fullStoreRoot,
                            committed.CampaignId, committed, packageDigest, transferDigest,
                            sessionId, peers, files, out CheckpointReplicaAckRoster roster,
                            out failure) || roster == null)
                    {
                        if (failure == CheckpointReplicaAckFailure.None)
                            failure = CheckpointReplicaAckFailure.StorageFailure;
                        return CheckpointReplicaAckFreezeOutcome.Refused;
                    }
                    if (!CheckpointReplicaAckOfferContext.TryCreate(committed, sessionId,
                            packageDigest, transferDigest,
                            out CheckpointReplicaAckOfferContext offer))
                    {
                        failure = CheckpointReplicaAckFailure.InvalidEvidence;
                        return CheckpointReplicaAckFreezeOutcome.Refused;
                    }
                    frozen = new CheckpointReplicaAckFrozen(fullStoreRoot, offer, roster);
                    failure = CheckpointReplicaAckFailure.None;
                    return peers.Length == 0
                        ? CheckpointReplicaAckFreezeOutcome.FrozenNoRemotePeers
                        : CheckpointReplicaAckFreezeOutcome.Frozen;
                }
            }
            catch (Exception)
            {
                frozen = null;
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return CheckpointReplicaAckFreezeOutcome.Refused;
            }
        }

        private static bool SafeCurrent(Func<bool> sessionCurrent)
        {
            try { return sessionCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
