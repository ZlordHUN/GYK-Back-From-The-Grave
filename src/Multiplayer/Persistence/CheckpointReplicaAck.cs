using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointReplicaAckState : byte
    {
        Pending = 1,
        Acknowledged = 2,
        Failed = 3
    }

    public enum CheckpointReplicaAckFailure
    {
        None,
        InvalidInput,
        InvalidRoster,
        InvalidReference,
        InvalidPackageDigest,
        InvalidTransferDigest,
        InvalidSessionId,
        InvalidPeerSet,
        InvalidEvidence,
        NotRequiredPeer,
        MismatchedReference,
        MismatchedPackage,
        MismatchedTransfer,
        MismatchedSession,
        ConflictingAck,
        ConflictingFailure,
        AlreadyAcknowledged,
        RosterMissing,
        RosterMismatch,
        HeadMismatch,
        ReceiptUnavailable,
        ReceiptMismatch,
        AmbiguousEntry,
        EntryLimitReached,
        StorageFailure
    }

    /// <summary>
    /// Why a host recorded a required peer as failed. The byte is the nonzero,
    /// bounded failure reason of the peer's durable record; it says only which
    /// kind of event ended the peer's replication attempt, never why the peer
    /// behaved so, and a later exact acknowledgement recovers the peer anyway.
    /// </summary>
    internal enum CheckpointReplicaAckFailureReason : byte
    {
        /// <summary>The peer left the session before it acknowledged.</summary>
        PeerLeft = 1,
        /// <summary>The peer refused the transfer.</summary>
        TransferRefused = 2,
        /// <summary>The peer cancelled the transfer.</summary>
        TransferCancelled = 3,
        /// <summary>The transfer stopped making progress and the host ended it.</summary>
        TransferTimedOut = 4,

        /// <summary>The frozen roster's peer timeout passed with no report.</summary>
        AckTimedOut = 5
    }

    /// <summary>
    /// One peer's exact acknowledgement evidence for a committed replica set.
    /// It binds the campaign/revision/manifest reference, both transfer identities,
    /// the accepted session, the peer, and the peer's reopened container and
    /// durable revision-index digests. The type proves content agreement only; it
    /// is not session authentication, transport receipt or install authority.
    /// </summary>
    public sealed class CheckpointReplicaAckEvidence
    {
        public const int DigestBytes = 32;

        private readonly byte[] packageDigest;
        private readonly byte[] transferDigest;
        private readonly byte[] installedContainerDigest;
        private readonly byte[] revisionIndexDigest;

        private CheckpointReplicaAckEvidence(ulong steamId,
            CampaignRevisionReference reference, byte[] ownedPackageDigest,
            byte[] ownedTransferDigest, Guid sessionId,
            byte[] ownedInstalledContainerDigest, byte[] ownedRevisionIndexDigest)
        {
            SteamId = steamId;
            Reference = reference;
            packageDigest = ownedPackageDigest;
            transferDigest = ownedTransferDigest;
            SessionId = sessionId;
            installedContainerDigest = ownedInstalledContainerDigest;
            revisionIndexDigest = ownedRevisionIndexDigest;
        }

        public ulong SteamId { get; }
        public CampaignRevisionReference Reference { get; }
        public Guid SessionId { get; }
        public byte[] GetPackageDigest() => (byte[])packageDigest.Clone();
        public byte[] GetTransferDigest() => (byte[])transferDigest.Clone();
        public byte[] GetInstalledContainerDigest() =>
            (byte[])installedContainerDigest.Clone();
        public byte[] GetRevisionIndexDigest() => (byte[])revisionIndexDigest.Clone();

        public static bool TryCreate(ulong steamId, CampaignRevisionReference reference,
            byte[] packageDigest, byte[] transferDigest, Guid sessionId,
            byte[] installedContainerDigest, byte[] revisionIndexDigest,
            out CheckpointReplicaAckEvidence evidence,
            out CheckpointReplicaAckFailure failure)
        {
            evidence = null;
            failure = CheckpointReplicaAckFailure.InvalidEvidence;
            if (steamId == 0UL || reference == null || sessionId == Guid.Empty ||
                packageDigest == null || packageDigest.Length != DigestBytes ||
                transferDigest == null || transferDigest.Length != DigestBytes ||
                installedContainerDigest == null ||
                installedContainerDigest.Length != DigestBytes ||
                revisionIndexDigest == null ||
                revisionIndexDigest.Length != DigestBytes) return false;
            evidence = new CheckpointReplicaAckEvidence(steamId, reference,
                (byte[])packageDigest.Clone(), (byte[])transferDigest.Clone(),
                sessionId, (byte[])installedContainerDigest.Clone(),
                (byte[])revisionIndexDigest.Clone());
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        internal bool Matches(CheckpointReplicaAckEvidence other)
            => other != null && SteamId == other.SteamId &&
                Reference.Equals(other.Reference) && SessionId == other.SessionId &&
                BytesEqual(packageDigest, other.packageDigest) &&
                BytesEqual(transferDigest, other.transferDigest) &&
                BytesEqual(installedContainerDigest, other.installedContainerDigest) &&
                BytesEqual(revisionIndexDigest, other.revisionIndexDigest);

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    public sealed class CheckpointReplicaAckEntry
    {
        private readonly CheckpointReplicaAckEvidence acknowledged;

        internal CheckpointReplicaAckEntry(ulong steamId,
            CheckpointReplicaAckEvidence acknowledgedEvidence, byte failureReason)
        {
            SteamId = steamId;
            acknowledged = acknowledgedEvidence;
            FailureReason = failureReason;
        }

        public ulong SteamId { get; }
        public CheckpointReplicaAckState State =>
            acknowledged != null
                ? CheckpointReplicaAckState.Acknowledged
                : FailureReason != 0
                    ? CheckpointReplicaAckState.Failed
                    : CheckpointReplicaAckState.Pending;
        public CheckpointReplicaAckEvidence AcknowledgedEvidence => acknowledged;
        public byte FailureReason { get; }
    }

    /// <summary>
    /// The frozen replica set of one committed campaign revision. Every required
    /// peer starts pending; an acknowledgement or a bounded failure observation
    /// updates only that peer. The roster is immutable and carries no publication,
    /// transport, authentication or rollback authority: the host commit already
    /// happened, and a missing ACK can never move the head backward.
    /// </summary>
    public sealed class CheckpointReplicaAckRoster
    {
        public const int MaximumReplicas = 63;

        private readonly CheckpointReplicaAckEntry[] entries;
        private readonly byte[] packageDigest;
        private readonly byte[] transferDigest;

        private CheckpointReplicaAckRoster(CampaignRevisionReference reference,
            byte[] ownedPackageDigest, byte[] ownedTransferDigest, Guid sessionId,
            CheckpointReplicaAckEntry[] ownedEntries)
        {
            Reference = reference;
            packageDigest = ownedPackageDigest;
            transferDigest = ownedTransferDigest;
            SessionId = sessionId;
            entries = ownedEntries;
        }

        public CampaignRevisionReference Reference { get; }
        public Guid SessionId { get; }
        public int Count => entries.Length;
        public byte[] GetPackageDigest() => (byte[])packageDigest.Clone();
        public byte[] GetTransferDigest() => (byte[])transferDigest.Clone();
        public CheckpointReplicaAckEntry GetEntry(int index) => entries[index];

        public bool TryGetEntry(ulong steamId, out CheckpointReplicaAckEntry entry)
        {
            int index = IndexOf(steamId);
            entry = index >= 0 ? entries[index] : null;
            return index >= 0;
        }

        public int PendingCount => CountState(CheckpointReplicaAckState.Pending);
        public int AcknowledgedCount => CountState(CheckpointReplicaAckState.Acknowledged);
        public int FailedCount => CountState(CheckpointReplicaAckState.Failed);
        public bool IsComplete => AcknowledgedCount == entries.Length;

        public static bool TryCreate(CampaignRevisionReference reference,
            byte[] packageDigest, byte[] transferDigest, Guid sessionId,
            IReadOnlyList<ulong> requiredPeers,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidReference;
            if (reference == null) return false;
            failure = CheckpointReplicaAckFailure.InvalidPackageDigest;
            if (packageDigest == null ||
                packageDigest.Length != CheckpointReplicaAckEvidence.DigestBytes)
                return false;
            failure = CheckpointReplicaAckFailure.InvalidTransferDigest;
            if (transferDigest == null ||
                transferDigest.Length != CheckpointReplicaAckEvidence.DigestBytes)
                return false;
            failure = CheckpointReplicaAckFailure.InvalidSessionId;
            if (sessionId == Guid.Empty) return false;
            failure = CheckpointReplicaAckFailure.InvalidPeerSet;
            if (requiredPeers == null) return false;

            int count;
            try { count = requiredPeers.Count; }
            catch (Exception) { return false; }
            if (count < 1 || count > MaximumReplicas) return false;
            var values = new CheckpointReplicaAckEntry[count];
            ulong previous = 0UL;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    ulong steamId = requiredPeers[i];
                    if (steamId == 0UL || steamId <= previous) return false;
                    values[i] = new CheckpointReplicaAckEntry(steamId, null, 0);
                    previous = steamId;
                }
            }
            catch (Exception) { return false; }

            roster = new CheckpointReplicaAckRoster(reference,
                (byte[])packageDigest.Clone(), (byte[])transferDigest.Clone(),
                sessionId, values);
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        /// <summary>
        /// The explicit zero-remote-peer roster: a solo-host commit has no external
        /// ACK barrier, but its durable record still says the roster was frozen for
        /// this exact reference and session. An empty roster is complete on its own;
        /// a missing or malformed roster remains unknown and never means zero.
        /// </summary>
        internal static bool TryCreateEmpty(CampaignRevisionReference reference,
            byte[] packageDigest, byte[] transferDigest, Guid sessionId,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidReference;
            if (reference == null) return false;
            failure = CheckpointReplicaAckFailure.InvalidPackageDigest;
            if (packageDigest == null ||
                packageDigest.Length != CheckpointReplicaAckEvidence.DigestBytes)
                return false;
            failure = CheckpointReplicaAckFailure.InvalidTransferDigest;
            if (transferDigest == null ||
                transferDigest.Length != CheckpointReplicaAckEvidence.DigestBytes)
                return false;
            failure = CheckpointReplicaAckFailure.InvalidSessionId;
            if (sessionId == Guid.Empty) return false;
            roster = new CheckpointReplicaAckRoster(reference,
                (byte[])packageDigest.Clone(), (byte[])transferDigest.Clone(),
                sessionId, new CheckpointReplicaAckEntry[0]);
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        internal bool TryAcknowledge(CheckpointReplicaAckEvidence evidence,
            out CheckpointReplicaAckRoster updated,
            out CheckpointReplicaAckFailure failure, out bool changed)
        {
            updated = null;
            changed = false;
            failure = CheckpointReplicaAckFailure.InvalidEvidence;
            if (evidence == null) return false;
            failure = CheckpointReplicaAckFailure.NotRequiredPeer;
            int index = IndexOf(evidence.SteamId);
            if (index < 0) return false;
            failure = CheckpointReplicaAckFailure.MismatchedReference;
            if (!Reference.Equals(evidence.Reference)) return false;
            failure = CheckpointReplicaAckFailure.MismatchedPackage;
            if (!BytesEqual(packageDigest, evidence.GetPackageDigest())) return false;
            failure = CheckpointReplicaAckFailure.MismatchedTransfer;
            if (!BytesEqual(transferDigest, evidence.GetTransferDigest())) return false;
            failure = CheckpointReplicaAckFailure.MismatchedSession;
            if (SessionId != evidence.SessionId) return false;

            CheckpointReplicaAckEntry current = entries[index];
            failure = CheckpointReplicaAckFailure.ConflictingAck;
            if (current.State == CheckpointReplicaAckState.Acknowledged)
            {
                if (!current.AcknowledgedEvidence.Matches(evidence)) return false;
                updated = this;
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }

            updated = Replace(index,
                new CheckpointReplicaAckEntry(current.SteamId, evidence, 0));
            changed = true;
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        internal bool TryFail(ulong steamId, byte reason,
            out CheckpointReplicaAckRoster updated,
            out CheckpointReplicaAckFailure failure, out bool changed)
        {
            updated = null;
            changed = false;
            failure = CheckpointReplicaAckFailure.InvalidEvidence;
            if (reason == 0) return false;
            failure = CheckpointReplicaAckFailure.NotRequiredPeer;
            int index = IndexOf(steamId);
            if (index < 0) return false;

            CheckpointReplicaAckEntry current = entries[index];
            failure = CheckpointReplicaAckFailure.AlreadyAcknowledged;
            if (current.State == CheckpointReplicaAckState.Acknowledged) return false;
            failure = CheckpointReplicaAckFailure.ConflictingFailure;
            if (current.State == CheckpointReplicaAckState.Failed)
            {
                if (current.FailureReason != reason) return false;
                updated = this;
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }

            updated = Replace(index,
                new CheckpointReplicaAckEntry(current.SteamId, null, reason));
            changed = true;
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        private CheckpointReplicaAckRoster Replace(int index,
            CheckpointReplicaAckEntry replacement)
        {
            var values = new CheckpointReplicaAckEntry[entries.Length];
            Array.Copy(entries, values, entries.Length);
            values[index] = replacement;
            return new CheckpointReplicaAckRoster(Reference,
                (byte[])packageDigest.Clone(), (byte[])transferDigest.Clone(),
                SessionId, values);
        }

        private int CountState(CheckpointReplicaAckState state)
        {
            int count = 0;
            for (int i = 0; i < entries.Length; i++)
                if (entries[i].State == state) count++;
            return count;
        }

        private int IndexOf(ulong steamId)
        {
            int low = 0;
            int high = entries.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                ulong candidate = entries[middle].SteamId;
                if (candidate == steamId) return middle;
                if (candidate < steamId) low = middle + 1;
                else high = middle - 1;
            }
            return -1;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    internal static class CheckpointReplicaAckCodec
    {
        private static readonly byte[] RosterMagic =
            { (byte)'G', (byte)'K', (byte)'R', (byte)'A' };
        private static readonly byte[] AckMagic =
            { (byte)'G', (byte)'K', (byte)'A', (byte)'K' };
        private static readonly byte[] FailedMagic =
            { (byte)'G', (byte)'K', (byte)'A', (byte)'F' };
        private const byte Version = 1;
        private const int FixedRosterBytes = 4 + 1 +
            CampaignLineageCodec.ReferenceSize + 32 + 32 + 16 + 2;
        internal const int MaximumRosterBytes = FixedRosterBytes +
            CheckpointReplicaAckRoster.MaximumReplicas * 8;
        internal const int AckBytes = 4 + 1 + CampaignLineageCodec.ReferenceSize +
            32 + 32 + 16 + 8 + 32 + 32;
        internal const int FailedBytes = 4 + 1 + 8 + 1;

        internal static bool TryEncodeRoster(CheckpointReplicaAckRoster roster,
            out byte[] bytes)
        {
            bytes = null;
            if (roster == null || roster.Reference == null || roster.Count < 0 ||
                roster.Count > CheckpointReplicaAckRoster.MaximumReplicas ||
                !CampaignLineageCodec.TryEncodeReference(roster.Reference,
                    out byte[] referenceBytes, out _)) return false;
            int length = FixedRosterBytes + roster.Count * 8;
            if (referenceBytes.Length != CampaignLineageCodec.ReferenceSize ||
                length > MaximumRosterBytes) return false;
            var encoded = new byte[length];
            try
            {
                using (var stream = new MemoryStream(encoded, true))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(RosterMagic);
                    writer.Write(Version);
                    writer.Write(referenceBytes);
                    writer.Write(roster.GetPackageDigest());
                    writer.Write(roster.GetTransferDigest());
                    writer.Write(roster.SessionId.ToByteArray());
                    writer.Write((ushort)roster.Count);
                    for (int i = 0; i < roster.Count; i++)
                        writer.Write(roster.GetEntry(i).SteamId);
                    if (stream.Position != encoded.Length) return false;
                }
            }
            catch (Exception) { return false; }
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeRoster(byte[] bytes,
            out CheckpointReplicaAckRoster roster)
        {
            roster = null;
            if (bytes == null || bytes.Length < FixedRosterBytes ||
                bytes.Length > MaximumRosterBytes) return false;
            try
            {
                using (var stream = new MemoryStream((byte[])bytes.Clone(), false))
                using (var reader = new BinaryReader(stream))
                {
                    byte[] magic = reader.ReadBytes(4);
                    if (!Matches(magic, RosterMagic) || reader.ReadByte() != Version)
                        return false;
                    byte[] referenceBytes = reader.ReadBytes(CampaignLineageCodec.ReferenceSize);
                    if (!CampaignLineageCodec.TryDecodeReference(referenceBytes,
                            out CampaignRevisionReference reference, out _)) return false;
                    byte[] packageDigest = reader.ReadBytes(32);
                    byte[] transferDigest = reader.ReadBytes(32);
                    byte[] sessionBytes = reader.ReadBytes(16);
                    if (sessionBytes.Length != 16) return false;
                    Guid sessionId = new Guid(sessionBytes);
                    int count = reader.ReadUInt16();
                    if (count > CheckpointReplicaAckRoster.MaximumReplicas ||
                        bytes.Length != FixedRosterBytes + count * 8) return false;
                    var peers = new ulong[count];
                    for (int i = 0; i < count; i++) peers[i] = reader.ReadUInt64();
                    if (stream.Position != stream.Length) return false;
                    return count == 0
                        ? CheckpointReplicaAckRoster.TryCreateEmpty(reference,
                            packageDigest, transferDigest, sessionId, out roster, out _)
                        : CheckpointReplicaAckRoster.TryCreate(reference,
                            packageDigest, transferDigest, sessionId, peers,
                            out roster, out _);
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool TryEncodeAck(CheckpointReplicaAckEvidence evidence,
            out byte[] bytes)
        {
            bytes = null;
            if (evidence == null || evidence.Reference == null ||
                !CampaignLineageCodec.TryEncodeReference(evidence.Reference,
                    out byte[] referenceBytes, out _) ||
                referenceBytes.Length != CampaignLineageCodec.ReferenceSize) return false;
            var encoded = new byte[AckBytes];
            try
            {
                using (var stream = new MemoryStream(encoded, true))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(AckMagic);
                    writer.Write(Version);
                    writer.Write(referenceBytes);
                    writer.Write(evidence.GetPackageDigest());
                    writer.Write(evidence.GetTransferDigest());
                    writer.Write(evidence.SessionId.ToByteArray());
                    writer.Write(evidence.SteamId);
                    writer.Write(evidence.GetInstalledContainerDigest());
                    writer.Write(evidence.GetRevisionIndexDigest());
                    if (stream.Position != encoded.Length) return false;
                }
            }
            catch (Exception) { return false; }
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeAck(byte[] bytes,
            out CheckpointReplicaAckEvidence evidence)
        {
            evidence = null;
            if (bytes == null || bytes.Length != AckBytes) return false;
            try
            {
                using (var stream = new MemoryStream((byte[])bytes.Clone(), false))
                using (var reader = new BinaryReader(stream))
                {
                    byte[] magic = reader.ReadBytes(4);
                    if (!Matches(magic, AckMagic) || reader.ReadByte() != Version)
                        return false;
                    if (!CampaignLineageCodec.TryDecodeReference(
                            reader.ReadBytes(CampaignLineageCodec.ReferenceSize),
                            out CampaignRevisionReference reference, out _)) return false;
                    byte[] packageDigest = reader.ReadBytes(32);
                    byte[] transferDigest = reader.ReadBytes(32);
                    byte[] sessionBytes = reader.ReadBytes(16);
                    if (sessionBytes.Length != 16) return false;
                    Guid sessionId = new Guid(sessionBytes);
                    ulong steamId = reader.ReadUInt64();
                    byte[] installedDigest = reader.ReadBytes(32);
                    byte[] indexDigest = reader.ReadBytes(32);
                    if (stream.Position != stream.Length) return false;
                    return CheckpointReplicaAckEvidence.TryCreate(steamId,
                        reference, packageDigest, transferDigest, sessionId,
                        installedDigest, indexDigest, out evidence, out _);
                }
            }
            catch (Exception) { return false; }
        }

        internal static bool TryEncodeFailed(ulong steamId, byte reason,
            out byte[] bytes)
        {
            bytes = null;
            if (steamId == 0UL || reason == 0) return false;
            var encoded = new byte[FailedBytes];
            try
            {
                using (var stream = new MemoryStream(encoded, true))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(FailedMagic);
                    writer.Write(Version);
                    writer.Write(steamId);
                    writer.Write(reason);
                    if (stream.Position != encoded.Length) return false;
                }
            }
            catch (Exception) { return false; }
            bytes = encoded;
            return true;
        }

        internal static bool TryDecodeFailed(byte[] bytes,
            out ulong steamId, out byte reason)
        {
            steamId = 0UL;
            reason = 0;
            if (bytes == null || bytes.Length != FailedBytes) return false;
            try
            {
                using (var stream = new MemoryStream((byte[])bytes.Clone(), false))
                using (var reader = new BinaryReader(stream))
                {
                    byte[] magic = reader.ReadBytes(4);
                    if (!Matches(magic, FailedMagic) || reader.ReadByte() != Version)
                        return false;
                    steamId = reader.ReadUInt64();
                    reason = reader.ReadByte();
                    return steamId != 0UL && reason != 0 &&
                        stream.Position == stream.Length;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool Matches(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    /// <summary>
    /// Durable replica-ACK roster. The roster is written once per campaign
    /// revision and every peer's acknowledgement or failure observation is a
    /// separate immutable file. A repeated exact write is idempotent; a different
    /// record for the same peer and state is refused instead of overwritten.
    ///
    /// Read resolves state as acknowledged, then failed, then pending: a later
    /// exact acknowledgement recovers a peer previously marked failed. Unknown,
    /// malformed, duplicated or mismatched files make the whole roster ambiguous.
    ///
    /// This store does not acquire the publication lease, authenticate the peer,
    /// prove the peer installed or reopened its replica, or read the transport.
    /// A successful ACK write means only that the exact evidence was durably
    /// recorded; it cannot roll back or advance the campaign head.
    /// </summary>
    internal static class CheckpointReplicaAckStore
    {
        internal const string ManagedDirectoryName = ".replica-acks";
        internal const string RosterFileName = "roster.v1";
        internal const string PeersDirectoryName = "peers";
        internal const int MaximumPeerFilesToInspect =
            CheckpointReplicaAckRoster.MaximumReplicas * 2 + 16;

        internal static bool TryCreateRoster(string root,
            CheckpointReplicaAckRoster roster, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckFailure failure)
        {
            failure = CheckpointReplicaAckFailure.InvalidRoster;
            if (roster == null || roster.Reference == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath))
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            if (files == null) return false;
            failure = CheckpointReplicaAckFailure.StorageFailure;
            try
            {
                if (!TryEncodeRosterFile(roster, out byte[] expected)) return false;
                if (!TryEnsureDirectory(files,
                        Path.Combine(rootPath, ManagedDirectoryName)) ||
                    !TryEnsureDirectory(files,
                        Path.Combine(Path.Combine(rootPath, ManagedDirectoryName),
                            roster.Reference.CampaignId.ToString("N"))) ||
                    !TryEnsureDirectory(files, CommitDirectory(rootPath, roster.Reference)) ||
                    !TryEnsureDirectory(files, PeersDirectory(rootPath, roster.Reference)))
                    return false;
                string path = RosterPath(rootPath, roster.Reference);
                if (files.DirectoryExists(path)) return false;
                string commitDirectory = CommitDirectory(rootPath, roster.Reference);
                string peerDirectory = PeersDirectory(rootPath, roster.Reference);
                bool rosterPresent = files.FileExists(path);
                if (!TryValidateCommitDirectoryInventory(files, commitDirectory,
                        peerDirectory, rosterPresent) ||
                    Directory.GetDirectories(peerDirectory).Length != 0)
                {
                    failure = CheckpointReplicaAckFailure.AmbiguousEntry;
                    return false;
                }
                if (files.FileExists(path))
                {
                    if (!TryRead(rootPath, roster.Reference, files,
                            out CheckpointReplicaAckRoster current, out failure) ||
                        !SameRoster(current, roster))
                    {
                        if (failure == CheckpointReplicaAckFailure.None)
                            failure = CheckpointReplicaAckFailure.RosterMismatch;
                        return false;
                    }
                    if (!TryReadBounded(files, path, expected.Length,
                            out byte[] existing) ||
                        !BytesEqual(expected, existing))
                    {
                        failure = CheckpointReplicaAckFailure.RosterMismatch;
                        return false;
                    }
                    if (!TryReaffirm(files, path, expected))
                    {
                        failure = CheckpointReplicaAckFailure.StorageFailure;
                        return false;
                    }
                    failure = CheckpointReplicaAckFailure.None;
                    return true;
                }
                if (files.ListFiles(peerDirectory).Length != 0)
                {
                    failure = CheckpointReplicaAckFailure.AmbiguousEntry;
                    return false;
                }
                if (!TryInstallOnce(files, path, expected))
                {
                    if (!files.FileExists(path) ||
                        !TryReadBounded(files, path, expected.Length,
                            out byte[] uncertain) || !BytesEqual(expected, uncertain))
                    {
                        failure = files.FileExists(path)
                            ? CheckpointReplicaAckFailure.RosterMismatch
                            : CheckpointReplicaAckFailure.StorageFailure;
                        return false;
                    }
                    if (!TryReaffirm(files, path, expected))
                    {
                        failure = CheckpointReplicaAckFailure.StorageFailure;
                        return false;
                    }
                }
                if (!TryReadBounded(files, path, expected.Length, out byte[] installed) ||
                    !BytesEqual(expected, installed) ||
                    !CheckpointReplicaAckCodec.TryDecodeRoster(installed,
                        out CheckpointReplicaAckRoster reopened) ||
                    !SameRoster(reopened, roster))
                {
                    failure = CheckpointReplicaAckFailure.RosterMismatch;
                    return false;
                }
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static bool TryRead(string root, CampaignRevisionReference reference,
            ICheckpointPublicationFiles files,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidReference;
            if (reference == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath))
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            if (files == null) return false;
            failure = CheckpointReplicaAckFailure.RosterMissing;
            string ackRoot = Path.Combine(rootPath, ManagedDirectoryName);
            if (!TryValidateOptionalDirectory(files, ackRoot, out bool ackRootPresent))
            {
                failure = CheckpointReplicaAckFailure.AmbiguousEntry;
                return false;
            }
            if (!ackRootPresent) return false;
            string campaignDirectory = Path.Combine(ackRoot,
                reference.CampaignId.ToString("N"));
            if (!TryValidateOptionalDirectory(files, campaignDirectory,
                    out bool campaignDirectoryPresent))
            {
                failure = CheckpointReplicaAckFailure.AmbiguousEntry;
                return false;
            }
            if (!campaignDirectoryPresent) return false;
            string commitDirectory = CommitDirectory(rootPath, reference);
            if (!TryValidateOptionalDirectory(files, commitDirectory,
                    out bool commitDirectoryPresent))
            {
                failure = CheckpointReplicaAckFailure.AmbiguousEntry;
                return false;
            }
            if (!commitDirectoryPresent) return false;
            string rosterPath = RosterPath(rootPath, reference);
            if (!files.FileExists(rosterPath) || files.DirectoryExists(rosterPath))
                return false;
            failure = CheckpointReplicaAckFailure.StorageFailure;
            if (!TryReadBounded(files, rosterPath,
                    CheckpointReplicaAckCodec.MaximumRosterBytes, out byte[] rosterBytes) ||
                !CheckpointReplicaAckCodec.TryDecodeRoster(rosterBytes,
                    out CheckpointReplicaAckRoster decoded) ||
                decoded == null || !decoded.Reference.Equals(reference))
            {
                failure = CheckpointReplicaAckFailure.RosterMismatch;
                return false;
            }

            failure = CheckpointReplicaAckFailure.AmbiguousEntry;
            string peerDirectory = PeersDirectory(rootPath, reference);
            if (!TryValidateOptionalDirectory(files, peerDirectory,
                    out bool peerDirectoryPresent) || !peerDirectoryPresent ||
                !TryValidateCommitDirectoryInventory(files, commitDirectory,
                    peerDirectory))
            {
                return false;
            }
            try
            {
                if (Directory.GetDirectories(peerDirectory).Length != 0) return false;
            }
            catch (Exception) { return false; }
            string[] names;
            try { names = files.ListFiles(peerDirectory); }
            catch (Exception)
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            if (names == null) return false;
            if (names.Length > MaximumPeerFilesToInspect)
            {
                failure = CheckpointReplicaAckFailure.EntryLimitReached;
                return false;
            }

            var acks = new Dictionary<ulong, CheckpointReplicaAckEvidence>();
            var failures = new Dictionary<ulong, byte>();
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (string.IsNullOrEmpty(name)) return false;
                bool failed;
                if (!TryParsePeerFileName(name, out ulong steamId, out failed))
                    return false;
                if (!decoded.TryGetEntry(steamId, out _)) return false;
                string path = Path.Combine(peerDirectory, name);
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                if (failed)
                {
                    if (failures.ContainsKey(steamId)) return false;
                    if (!TryReadBounded(files, path,
                            CheckpointReplicaAckCodec.FailedBytes, out byte[] bytes) ||
                        !CheckpointReplicaAckCodec.TryDecodeFailed(bytes,
                            out ulong decodedSteamId, out byte reason) ||
                        decodedSteamId != steamId) return false;
                    failures.Add(steamId, reason);
                }
                else
                {
                    if (acks.ContainsKey(steamId)) return false;
                    if (!TryReadBounded(files, path,
                            CheckpointReplicaAckCodec.AckBytes, out byte[] bytes) ||
                        !CheckpointReplicaAckCodec.TryDecodeAck(bytes,
                            out CheckpointReplicaAckEvidence evidence) ||
                        evidence.SteamId != steamId) return false;
                    acks.Add(steamId, evidence);
                }
            }

            CheckpointReplicaAckRoster current = decoded;
            foreach (KeyValuePair<ulong, CheckpointReplicaAckEvidence> pair in acks)
            {
                if (!current.TryAcknowledge(pair.Value,
                        out CheckpointReplicaAckRoster next,
                        out CheckpointReplicaAckFailure ackFailure,
                        out _) ||
                    ackFailure != CheckpointReplicaAckFailure.None)
                {
                    failure = ackFailure == CheckpointReplicaAckFailure.None
                        ? CheckpointReplicaAckFailure.AmbiguousEntry
                        : ackFailure;
                    return false;
                }
                current = next;
            }
            foreach (KeyValuePair<ulong, byte> pair in failures)
            {
                if (acks.ContainsKey(pair.Key)) continue;
                if (!current.TryFail(pair.Key, pair.Value,
                        out CheckpointReplicaAckRoster next,
                        out CheckpointReplicaAckFailure failFailure,
                        out _) ||
                    failFailure != CheckpointReplicaAckFailure.None)
                {
                    failure = failFailure == CheckpointReplicaAckFailure.None
                        ? CheckpointReplicaAckFailure.AmbiguousEntry
                        : failFailure;
                    return false;
                }
                current = next;
            }
            roster = current;
            failure = CheckpointReplicaAckFailure.None;
            return true;
        }

        internal static bool TryAcknowledge(string root,
            CheckpointReplicaAckEvidence evidence, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidEvidence;
            if (evidence == null || evidence.Reference == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath))
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            if (!TryRead(root, evidence.Reference, files,
                    out CheckpointReplicaAckRoster current, out failure))
                return false;
            if (!current.TryAcknowledge(evidence,
                    out CheckpointReplicaAckRoster updated,
                    out failure, out bool changed)) return false;
            if (!CheckpointReplicaAckCodec.TryEncodeAck(evidence,
                    out byte[] expected))
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            string path = PeerPath(rootPath, evidence.Reference, evidence.SteamId,
                false);
            if (!TryWriteImmutable(files, path, expected,
                    CheckpointReplicaAckFailure.ConflictingAck, out failure))
            {
                roster = null;
                return false;
            }
            roster = updated;
            if (!changed) return true;
            // A read after the write proves the roster and the new record agree.
            return TryRead(root, evidence.Reference, files, out roster, out failure);
        }

        internal static bool TryMarkFailed(string root, CampaignRevisionReference reference,
            ulong steamId, byte reason, ICheckpointPublicationFiles files,
            out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
            => TryMarkFailed(root, reference, steamId, reason, files, null,
                out roster, out failure);

        internal static bool TryMarkFailed(string root, CampaignRevisionReference reference,
            ulong steamId, byte reason, ICheckpointPublicationFiles files,
            Func<bool> mayPersist, out CheckpointReplicaAckRoster roster,
            out CheckpointReplicaAckFailure failure)
        {
            roster = null;
            failure = CheckpointReplicaAckFailure.InvalidReference;
            if (reference == null) return false;
            if (!CheckpointPublicationStore.TryResolveManagedRootForAuxiliary(
                    root, out string rootPath))
            {
                failure = CheckpointReplicaAckFailure.StorageFailure;
                return false;
            }
            if (!TryRead(root, reference, files, out CheckpointReplicaAckRoster current,
                    out failure)) return false;
            if (!current.TryFail(steamId, reason, out CheckpointReplicaAckRoster updated,
                    out failure, out bool changed)) return false;
            if (!CheckpointReplicaAckCodec.TryEncodeFailed(steamId, reason,
                    out byte[] expected))
            {
                failure = CheckpointReplicaAckFailure.InvalidEvidence;
                return false;
            }
            string path = PeerPath(rootPath, reference, steamId, true);
            if (!TryWriteImmutable(files, path, expected,
                    CheckpointReplicaAckFailure.ConflictingFailure, mayPersist,
                    out failure))
                return false;
            roster = updated;
            if (!changed) return true;
            return TryRead(root, reference, files, out roster, out failure);
        }

        internal static string RosterPath(string rootPath,
            CampaignRevisionReference reference)
            => Path.Combine(CommitDirectory(rootPath, reference), RosterFileName);

        internal static string PeersDirectory(string rootPath,
            CampaignRevisionReference reference)
            => Path.Combine(CommitDirectory(rootPath, reference), PeersDirectoryName);

        internal static string PeerPath(string rootPath,
            CampaignRevisionReference reference, ulong steamId, bool failed)
            => Path.Combine(PeersDirectory(rootPath, reference),
                steamId.ToString("D20", CultureInfo.InvariantCulture) +
                (failed ? ".failed.v1" : ".ack.v1"));

        private static string CommitDirectory(string rootPath,
            CampaignRevisionReference reference)
            => Path.Combine(Path.Combine(
                    Path.Combine(rootPath, ManagedDirectoryName),
                    reference.CampaignId.ToString("N")),
                reference.Revision.ToString("D20", CultureInfo.InvariantCulture) +
                "_" + reference.ManifestHashText);

        internal static bool TryParsePeerFileName(string name, out ulong steamId,
            out bool failed)
        {
            steamId = 0UL;
            failed = false;
            string kind;
            if (name.EndsWith(".ack.v1", StringComparison.Ordinal))
                kind = ".ack.v1";
            else if (name.EndsWith(".failed.v1", StringComparison.Ordinal))
            {
                kind = ".failed.v1";
                failed = true;
            }
            else return false;
            string number = name.Substring(0, name.Length - kind.Length);
            if (number.Length != 20) return false;
            for (int i = 0; i < number.Length; i++)
                if (number[i] < '0' || number[i] > '9') return false;
            return ulong.TryParse(number, NumberStyles.None,
                    CultureInfo.InvariantCulture, out steamId) && steamId != 0UL &&
                string.Equals(number, steamId.ToString("D20",
                    CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        private static bool TryValidateOptionalDirectory(ICheckpointPublicationFiles files,
            string path, out bool present)
        {
            present = false;
            if (files == null || string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!files.DirectoryExists(path)) return !files.FileExists(path);
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                    !CheckpointPublicationDurability.ValidateExistingDirectoryReadOnly(path))
                    return false;
                present = true;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryValidateCommitDirectoryInventory(
            ICheckpointPublicationFiles files, string commitDirectory,
            string peerDirectory, bool rosterExpected = true)
        {
            if (files == null || string.IsNullOrEmpty(commitDirectory) ||
                string.IsNullOrEmpty(peerDirectory)) return false;
            try
            {
                string[] names = files.ListFiles(commitDirectory);
                if (names == null) return false;
                bool rosterPresent = false;
                for (int i = 0; i < names.Length; i++)
                {
                    string name = names[i];
                    if (string.Equals(name, RosterFileName, StringComparison.Ordinal))
                    {
                        if (rosterPresent) return false;
                        rosterPresent = true;
                        continue;
                    }
                    if (CheckpointPublicationDurability.IsExpectedDirectoryMarkerEntry(
                            peerDirectory, Path.Combine(commitDirectory, name))) continue;
                    return false;
                }
                string[] directories = Directory.GetDirectories(commitDirectory);
                StringComparison comparison = Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return rosterPresent == rosterExpected && directories.Length == 1 &&
                    string.Equals(Path.GetFullPath(directories[0]),
                        Path.GetFullPath(peerDirectory), comparison);
            }
            catch (Exception) { return false; }
        }

        private static bool TryEncodeRosterFile(CheckpointReplicaAckRoster roster,
            out byte[] bytes)
            => CheckpointReplicaAckCodec.TryEncodeRoster(roster, out bytes);

        private static bool TryEnsureDirectory(ICheckpointPublicationFiles files,
            string path)
        {
            if (!files.DirectoryExists(path))
            {
                if (files.FileExists(path)) return false;
                files.CreateDirectory(path);
            }
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0 &&
                    (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
                    CheckpointPublicationDurability.ValidateExistingDirectory(path);
            }
            catch (Exception) { return false; }
        }

        private static bool TryWriteImmutable(ICheckpointPublicationFiles files,
            string path, byte[] expected, CheckpointReplicaAckFailure conflict,
            out CheckpointReplicaAckFailure failure)
            => TryWriteImmutable(files, path, expected, conflict, null, out failure);

        private static bool TryWriteImmutable(ICheckpointPublicationFiles files,
            string path, byte[] expected, CheckpointReplicaAckFailure conflict,
            Func<bool> mayPersist, out CheckpointReplicaAckFailure failure)
        {
            failure = CheckpointReplicaAckFailure.StorageFailure;
            try
            {
                if (files.DirectoryExists(path))
                {
                    failure = conflict;
                    return false;
                }
                if (files.FileExists(path))
                {
                    if (!TryReadBounded(files, path, expected.Length,
                            out byte[] existing) ||
                        !BytesEqual(expected, existing))
                    {
                        failure = conflict;
                        return false;
                    }
                    if (!TryReaffirm(files, path, expected, mayPersist)) return false;
                    failure = CheckpointReplicaAckFailure.None;
                    return true;
                }
                if (!TryInstallOnce(files, path, expected, mayPersist))
                {
                    if (!files.FileExists(path)) return false;
                    if (!TryReadBounded(files, path, expected.Length,
                            out byte[] uncertain) || !BytesEqual(expected, uncertain))
                    {
                        failure = conflict;
                        return false;
                    }
                    if (!TryReaffirm(files, path, expected, mayPersist)) return false;
                }
                failure = CheckpointReplicaAckFailure.None;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool TryReaffirm(ICheckpointPublicationFiles files,
            string canonicalPath, byte[] expected, Func<bool> mayPersist = null)
        {
            string temporary = canonicalPath + ".reaffirm-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadBounded(files, temporary, expected.Length, out byte[] staged) ||
                    !BytesEqual(expected, staged) ||
                    !TryReadBounded(files, canonicalPath, expected.Length,
                        out byte[] current) || !BytesEqual(expected, current)) return false;
                if (mayPersist != null && !mayPersist()) return false;
                files.Replace(temporary, canonicalPath);
                return TryReadBounded(files, canonicalPath, expected.Length,
                    out byte[] installed) && BytesEqual(expected, installed);
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        private static bool TryInstallOnce(ICheckpointPublicationFiles files,
            string path, byte[] expected, Func<bool> mayPersist = null)
        {
            string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (Stream stream = files.CreateNew(temporary))
                {
                    created = true;
                    stream.Write(expected, 0, expected.Length);
                    files.FlushToDisk(stream);
                }
                if (!TryReadBounded(files, temporary, expected.Length,
                        out byte[] staged) ||
                    !BytesEqual(expected, staged)) return false;
                if (mayPersist != null && !mayPersist()) return false;
                files.Move(temporary, path);
                return true;
            }
            catch (Exception) { return false; }
            finally { if (created) TryDeleteQuiet(files, temporary); }
        }

        private static bool TryReadBounded(ICheckpointPublicationFiles files,
            string path, int maximum, out byte[] bytes)
        {
            bytes = null;
            try
            {
                if (!files.FileExists(path) || files.DirectoryExists(path)) return false;
                FileAttributes attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint |
                        FileAttributes.Device)) != 0) return false;
                long physicalLength = new FileInfo(path).Length;
                if (physicalLength <= 0 || physicalLength > maximum) return false;
                using (Stream stream = files.OpenRead(path))
                {
                    if (stream == null || !stream.CanRead || stream.CanWrite) return false;
                    var buffer = new byte[maximum + 1];
                    int length = 0;
                    while (true)
                    {
                        int read = stream.Read(buffer, length, buffer.Length - length);
                        if (read <= 0) break;
                        length += read;
                        if (length == buffer.Length) break;
                    }
                    if (length > maximum) return false;
                    if (stream.ReadByte() != -1) return false;
                    var owned = new byte[length];
                    Array.Copy(buffer, owned, length);
                    bytes = owned;
                    return true;
                }
            }
            catch (Exception) { return false; }
        }

        private static bool TryDeleteQuiet(ICheckpointPublicationFiles files,
            string path)
        {
            try { files.Delete(path); return true; }
            catch (Exception) { return false; }
        }

        private static bool SameRoster(CheckpointReplicaAckRoster left,
            CheckpointReplicaAckRoster right)
        {
            if (left == null || right == null || !left.Reference.Equals(right.Reference) ||
                left.SessionId != right.SessionId || left.Count != right.Count ||
                !BytesEqual(left.GetPackageDigest(), right.GetPackageDigest()) ||
                !BytesEqual(left.GetTransferDigest(), right.GetTransferDigest()))
                return false;
            for (int i = 0; i < left.Count; i++)
                if (left.GetEntry(i).SteamId != right.GetEntry(i).SteamId) return false;
            return true;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }
}
