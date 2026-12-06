using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The exact checkpoint context one frozen replica roster binds and every
    /// receiver reports against: the committed reference, the ACK session GUID the
    /// host minted when it froze the roster, the package digest and the transfer
    /// identity digest. It is the value a later offer carries; nothing here is
    /// transport, session authentication or install authority.
    /// </summary>
    internal sealed class CheckpointReplicaAckOfferContext
    {
        private readonly byte[] packageDigest;
        private readonly byte[] transferDigest;

        private CheckpointReplicaAckOfferContext(CampaignRevisionReference reference,
            Guid sessionId, byte[] ownedPackageDigest, byte[] ownedTransferDigest)
        {
            Reference = reference;
            SessionId = sessionId;
            packageDigest = ownedPackageDigest;
            transferDigest = ownedTransferDigest;
        }

        internal CampaignRevisionReference Reference { get; }
        internal Guid SessionId { get; }
        internal byte[] GetPackageDigest() => (byte[])packageDigest.Clone();
        internal byte[] GetTransferDigest() => (byte[])transferDigest.Clone();

        internal static bool TryCreate(CampaignRevisionReference reference, Guid sessionId,
            byte[] packageDigest, byte[] transferDigest,
            out CheckpointReplicaAckOfferContext context)
        {
            context = null;
            if (reference == null || sessionId == Guid.Empty ||
                packageDigest == null ||
                packageDigest.Length != CheckpointReplicaAckEvidence.DigestBytes ||
                transferDigest == null ||
                transferDigest.Length != CheckpointReplicaAckEvidence.DigestBytes)
                return false;
            context = new CheckpointReplicaAckOfferContext(reference, sessionId,
                (byte[])packageDigest.Clone(), (byte[])transferDigest.Clone());
            return true;
        }

        internal bool Matches(CheckpointReplicaAckOfferContext other)
            => other != null && Reference.Equals(other.Reference) &&
                SessionId == other.SessionId &&
                CheckpointReplicaAckIdentity.DigestsEqual(packageDigest, other.packageDigest) &&
                CheckpointReplicaAckIdentity.DigestsEqual(transferDigest, other.transferDigest);
    }

    /// <summary>
    /// How the two roster-wide digests of a replica ACK are derived, so the host
    /// at commit and the receiver at install agree without trusting each other.
    /// <list type="bullet">
    /// <item>The package digest is the SHA-256 of the committed container file: the
    /// same value the host's committed bytes hash to and the receiver's install
    /// record keeps as its container digest.</item>
    /// <item>The transfer identity digest is a domain-separated SHA-256 over the
    /// canonical reference, the container length and the package digest. It names
    /// the content being replicated, not a receiver, a transfer attempt or a
    /// session, so one roster can bind every required peer.</item>
    /// </list>
    /// Pure derivation; it reads no store and grants no authority.
    /// </summary>
    internal static class CheckpointReplicaAckIdentity
    {
        private const int BufferBytes = 64 * 1024;
        private static readonly byte[] TransferDomain = Encoding.ASCII.GetBytes(
            "BFTG/CHECKPOINT-REPLICA-ACK/TRANSFER-IDENTITY/v1\0");

        /// <summary>
        /// Hashes exactly <paramref name="expectedLength"/> bytes of a container
        /// stream. A shorter, longer or unreadable stream yields no digest.
        /// </summary>
        internal static bool TryHashContainer(Stream container, long expectedLength,
            out byte[] digest)
        {
            digest = null;
            if (container == null || !container.CanRead || expectedLength <= 0 ||
                expectedLength > CheckpointReplicaInstallRecordCodec.MaximumContainerBytes)
                return false;
            try
            {
                using (SHA256 sha = SHA256.Create())
                {
                    var buffer = new byte[BufferBytes];
                    long total = 0;
                    while (true)
                    {
                        int read = container.Read(buffer, 0, buffer.Length);
                        if (read < 0 || read > buffer.Length) return false;
                        if (read == 0) break;
                        total = checked(total + read);
                        if (total > expectedLength) return false;
                        sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                    if (total != expectedLength) return false;
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] hash = sha.Hash;
                    if (hash == null || hash.Length != CheckpointReplicaAckEvidence.DigestBytes)
                        return false;
                    digest = hash;
                    return true;
                }
            }
            catch (Exception)
            {
                digest = null;
                return false;
            }
        }

        internal static bool TryDeriveTransferDigest(CampaignRevisionReference reference,
            long containerLength, byte[] packageDigest, out byte[] transferDigest)
        {
            transferDigest = null;
            if (reference == null || containerLength <= 0 ||
                containerLength > CheckpointReplicaInstallRecordCodec.MaximumContainerBytes ||
                packageDigest == null ||
                packageDigest.Length != CheckpointReplicaAckEvidence.DigestBytes ||
                !CampaignLineageCodec.TryEncodeReference(reference,
                    out byte[] referenceBytes, out _) ||
                referenceBytes == null ||
                referenceBytes.Length != CampaignLineageCodec.ReferenceSize) return false;
            try
            {
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream))
                using (SHA256 sha = SHA256.Create())
                {
                    writer.Write(TransferDomain);
                    writer.Write(referenceBytes);
                    writer.Write(containerLength);
                    writer.Write(packageDigest);
                    writer.Flush();
                    byte[] hash = sha.ComputeHash(stream.ToArray());
                    if (hash == null || hash.Length != CheckpointReplicaAckEvidence.DigestBytes)
                        return false;
                    transferDigest = hash;
                    return true;
                }
            }
            catch (Exception)
            {
                transferDigest = null;
                return false;
            }
        }

        /// <summary>
        /// The package and transfer digests of one verified committed snapshot,
        /// recomputed from its container bytes now.
        /// </summary>
        internal static bool TryDescribeCommitted(CheckpointCommittedSnapshot snapshot,
            out byte[] packageDigest, out byte[] transferDigest)
        {
            packageDigest = null;
            transferDigest = null;
            if (snapshot == null || snapshot.Reference == null) return false;
            try
            {
                long length = snapshot.ContainerLength;
                using (Stream container = snapshot.OpenContainerRead())
                {
                    if (!TryHashContainer(container, length, out byte[] package) ||
                        !TryDeriveTransferDigest(snapshot.Reference, length, package,
                            out byte[] transfer)) return false;
                    packageDigest = package;
                    transferDigest = transfer;
                    return true;
                }
            }
            catch (Exception)
            {
                packageDigest = null;
                transferDigest = null;
                return false;
            }
        }

        internal static bool DigestsEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
