using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum CheckpointHistoryFailure
    {
        None,
        InvalidRange,
        InvalidPeakCount,
        InvalidPeakShape,
        InvalidHash,
        RevisionOverflow,
        MissingReference,
        WrongCampaign,
        WrongPosition,
        InvalidProof,
        MissingNode,
        NodeReadFailed,
        InvalidSuffix,
        SuffixTooLarge,
        FrontierMismatch,
        UnsupportedManifestVersion
    }

    /// <summary>A content-addressed perfect subtree in one campaign history.</summary>
    public sealed class CheckpointHistoryNode : IEquatable<CheckpointHistoryNode>
    {
        public const byte MaximumHeight = 63;
        private readonly byte[] hash;

        private CheckpointHistoryNode(byte height, byte[] ownedHash)
        {
            Height = height;
            hash = ownedHash;
        }

        public byte Height { get; }
        public byte[] GetHash() => (byte[])hash.Clone();

        public static bool TryCreate(byte height, byte[] hash,
            out CheckpointHistoryNode node, out CheckpointHistoryFailure failure)
        {
            node = null;
            if (height > MaximumHeight)
            {
                failure = CheckpointHistoryFailure.InvalidPeakShape;
                return false;
            }
            if (hash == null || hash.Length != 32)
            {
                failure = CheckpointHistoryFailure.InvalidHash;
                return false;
            }
            node = new CheckpointHistoryNode(height, (byte[])hash.Clone());
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        public bool Equals(CheckpointHistoryNode other)
        {
            if (ReferenceEquals(other, null) || Height != other.Height) return false;
            for (int i = 0; i < hash.Length; i++) if (hash[i] != other.hash[i]) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CheckpointHistoryNode);
        public override int GetHashCode()
        {
            unchecked
            {
                int value = Height;
                for (int i = 0; i < hash.Length; i++) value = value * 31 + hash[i];
                return value;
            }
        }
    }

    /// <summary>A newly available node and its canonical start offset in the segment.</summary>
    public sealed class CheckpointHistoryNodeRecord
    {
        public CheckpointHistoryNodeRecord(ulong startLeafIndex, CheckpointHistoryNode node)
        {
            if (node == null) throw new ArgumentNullException(nameof(node));
            StartLeafIndex = startLeafIndex;
            Node = node;
        }

        public ulong StartLeafIndex { get; }
        public CheckpointHistoryNode Node { get; }
    }

    /// <summary>
    /// Immutable binary Merkle frontier. Peaks are in left-to-right canonical
    /// order, which is descending height and exactly the set bits of LeafCount.
    /// </summary>
    public sealed class CheckpointHistoryFrontier : IEquatable<CheckpointHistoryFrontier>
    {
        public const int MaximumPeakCount = 64;
        private readonly CheckpointHistoryNode[] peaks;

        private CheckpointHistoryFrontier(ulong leafCount, CheckpointHistoryNode[] ownedPeaks)
        {
            LeafCount = leafCount;
            peaks = ownedPeaks;
        }

        public ulong LeafCount { get; }
        public int PeakCount => peaks.Length;
        public CheckpointHistoryNode GetPeak(int index) => peaks[index];

        /// <summary>Returns a peak's canonical segment-relative start offset.</summary>
        public ulong GetPeakStartLeafIndex(int index)
        {
            if (index < 0 || index >= peaks.Length) throw new ArgumentOutOfRangeException(nameof(index));
            ulong start = 0;
            for (int i = 0; i < index; i++) start += 1UL << peaks[i].Height;
            return start;
        }

        public static bool TryCreate(ulong leafCount, IList<CheckpointHistoryNode> peaks,
            out CheckpointHistoryFrontier frontier, out CheckpointHistoryFailure failure)
        {
            frontier = null;
            failure = CheckpointHistoryFailure.InvalidPeakCount;
            try
            {
                if (peaks == null) return false;
                int peakCount = peaks.Count;
                if (peakCount > MaximumPeakCount) return false;
                var copy = new CheckpointHistoryNode[peakCount];
                for (int i = 0; i < copy.Length; i++) copy[i] = peaks[i];
                if (peaks.Count != peakCount)
                {
                    failure = CheckpointHistoryFailure.InvalidPeakCount;
                    return false;
                }
                int expectedIndex = 0;
                for (int height = CheckpointHistoryNode.MaximumHeight; height >= 0; height--)
                {
                    if ((leafCount & (1UL << height)) == 0) continue;
                    if (expectedIndex >= peakCount)
                    {
                        failure = CheckpointHistoryFailure.InvalidPeakShape;
                        return false;
                    }
                    CheckpointHistoryNode peak = copy[expectedIndex];
                    if (peak == null || peak.Height != height)
                    {
                        failure = CheckpointHistoryFailure.InvalidPeakShape;
                        return false;
                    }
                    expectedIndex++;
                }
                if (expectedIndex != peakCount)
                {
                    failure = CheckpointHistoryFailure.InvalidPeakShape;
                    return false;
                }
                frontier = new CheckpointHistoryFrontier(leafCount, copy);
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryFailure.InvalidPeakShape;
                return false;
            }
        }

        public bool TryAppend(CampaignRevisionReference reference,
            out CheckpointHistoryFrontier appended,
            out CheckpointHistoryNodeRecord[] createdNodes,
            out CheckpointHistoryFailure failure)
        {
            appended = null;
            createdNodes = null;
            failure = CheckpointHistoryFailure.MissingReference;
            if (reference == null) return false;
            if (LeafCount == ulong.MaxValue)
            {
                failure = CheckpointHistoryFailure.RevisionOverflow;
                return false;
            }
            if (!CheckpointHistoryHash.TryHashLeaf(reference, out byte[] leafHash, out failure)) return false;
            if (!CheckpointHistoryNode.TryCreate(0, leafHash, out CheckpointHistoryNode leaf, out failure)) return false;
            return TryAppendSubtree(leaf, out appended, out createdNodes, out failure);
        }

        /// <summary>
        /// Appends an aligned complete subtree. The returned nodes include the
        /// supplied subtree and each carry merge, ready for a durable node store.
        /// </summary>
        public bool TryAppendSubtree(CheckpointHistoryNode subtree,
            out CheckpointHistoryFrontier appended,
            out CheckpointHistoryNodeRecord[] createdNodes,
            out CheckpointHistoryFailure failure)
        {
            appended = null;
            createdNodes = null;
            failure = CheckpointHistoryFailure.InvalidSuffix;
            if (subtree == null || subtree.Height > CheckpointHistoryNode.MaximumHeight) return false;
            ulong blockSize = 1UL << subtree.Height;
            if (LeafCount % blockSize != 0 || LeafCount > ulong.MaxValue - blockSize)
            {
                failure = LeafCount > ulong.MaxValue - blockSize
                    ? CheckpointHistoryFailure.RevisionOverflow
                    : CheckpointHistoryFailure.InvalidRange;
                return false;
            }

            try
            {
                var working = new List<CheckpointHistoryNode>(peaks.Length + 1);
                working.AddRange(peaks);
                var created = new List<CheckpointHistoryNodeRecord>(CheckpointHistoryNode.MaximumHeight + 1);
                CheckpointHistoryNode current = subtree;
                ulong currentStart = LeafCount;
                created.Add(new CheckpointHistoryNodeRecord(currentStart, current));
                while (working.Count != 0 && working[working.Count - 1].Height == current.Height)
                {
                    CheckpointHistoryNode left = working[working.Count - 1];
                    working.RemoveAt(working.Count - 1);
                    if (current.Height == CheckpointHistoryNode.MaximumHeight)
                    {
                        failure = CheckpointHistoryFailure.RevisionOverflow;
                        return false;
                    }
                    byte parentHeight = (byte)(current.Height + 1);
                    if (!CheckpointHistoryHash.TryHashParent(parentHeight, left.GetHash(),
                            current.GetHash(), out byte[] parentHash, out failure)) return false;
                    if (!CheckpointHistoryNode.TryCreate(parentHeight, parentHash,
                            out current, out failure)) return false;
                    currentStart -= 1UL << (parentHeight - 1);
                    created.Add(new CheckpointHistoryNodeRecord(currentStart, current));
                }
                working.Add(current);
                ulong newCount = LeafCount + blockSize;
                if (!CheckpointHistoryFrontier.TryCreate(newCount, working,
                        out appended, out failure)) return false;
                createdNodes = created.ToArray();
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                appended = null;
                createdNodes = null;
                failure = CheckpointHistoryFailure.InvalidSuffix;
                return false;
            }
        }

        public bool Equals(CheckpointHistoryFrontier other)
        {
            if (ReferenceEquals(other, null) || LeafCount != other.LeafCount ||
                peaks.Length != other.peaks.Length) return false;
            for (int i = 0; i < peaks.Length; i++) if (!peaks[i].Equals(other.peaks[i])) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CheckpointHistoryFrontier);
        public override int GetHashCode()
        {
            unchecked
            {
                int value = LeafCount.GetHashCode();
                for (int i = 0; i < peaks.Length; i++) value = value * 31 + peaks[i].GetHashCode();
                return value;
            }
        }
    }

    /// <summary>
    /// Merkle history hashing contract. A leaf is SHA-256 of ASCII
    /// "GKC-HISTORY-LEAF-V1\\0" followed by the 61-byte canonical GKCR v1
    /// reference frame. A parent is SHA-256 of ASCII
    /// "GKC-HISTORY-NODE-V1\\0", one byte containing the resulting node height,
    /// the 32-byte left hash, then the 32-byte right hash.
    /// </summary>
    public static class CheckpointHistoryHash
    {
        private static readonly byte[] LeafDomain = Encoding.ASCII.GetBytes("GKC-HISTORY-LEAF-V1\0");
        private static readonly byte[] NodeDomain = Encoding.ASCII.GetBytes("GKC-HISTORY-NODE-V1\0");

        public static bool TryHashLeaf(CampaignRevisionReference reference, out byte[] hash,
            out CheckpointHistoryFailure failure)
        {
            hash = null;
            failure = CheckpointHistoryFailure.MissingReference;
            if (reference == null) return false;
            if (!CampaignLineageCodec.TryEncodeReference(reference, out byte[] encoded, out _))
            {
                failure = CheckpointHistoryFailure.InvalidHash;
                return false;
            }
            return TryHashParts(LeafDomain, encoded, out hash, out failure);
        }

        public static bool TryHashParent(byte resultingHeight, byte[] leftHash, byte[] rightHash,
            out byte[] hash, out CheckpointHistoryFailure failure)
        {
            hash = null;
            failure = CheckpointHistoryFailure.InvalidHash;
            if (resultingHeight == 0 || resultingHeight > CheckpointHistoryNode.MaximumHeight ||
                leftHash == null || leftHash.Length != 32 || rightHash == null || rightHash.Length != 32)
                return false;
            var tail = new byte[65];
            tail[0] = resultingHeight;
            Buffer.BlockCopy(leftHash, 0, tail, 1, 32);
            Buffer.BlockCopy(rightHash, 0, tail, 33, 32);
            return TryHashParts(NodeDomain, tail, out hash, out failure);
        }

        private static bool TryHashParts(byte[] domain, byte[] body, out byte[] hash,
            out CheckpointHistoryFailure failure)
        {
            hash = null;
            failure = CheckpointHistoryFailure.InvalidHash;
            try
            {
                var payload = new byte[domain.Length + body.Length];
                Buffer.BlockCopy(domain, 0, payload, 0, domain.Length);
                Buffer.BlockCopy(body, 0, payload, domain.Length, body.Length);
                using (SHA256 algorithm = SHA256.Create()) hash = algorithm.ComputeHash(payload);
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                hash = null;
                failure = CheckpointHistoryFailure.InvalidHash;
                return false;
            }
        }
    }

    /// <summary>Read-only key lookup for durable content-addressed history nodes.</summary>
    public interface ICheckpointHistoryNodeStore
    {
        bool TryReadNode(Guid campaignId, ulong historyStartRevision,
            ulong subtreeStartLeafIndex, byte height, out byte[] hash);
    }

    /// <summary>A bounded path from one complete checkpoint reference to a frontier peak.</summary>
    public sealed class CheckpointHistoryMembershipProof
    {
        public const int MaximumSiblingCount = 64;
        private readonly byte[][] siblings;

        private CheckpointHistoryMembershipProof(CampaignRevisionReference reference, byte[][] ownedSiblings)
        {
            Reference = reference;
            siblings = ownedSiblings;
        }

        public CampaignRevisionReference Reference { get; }
        public int SiblingCount => siblings.Length;
        public byte[] GetSiblingHash(int index) => (byte[])siblings[index].Clone();

        public static bool TryCreate(CampaignRevisionReference reference,
            IList<byte[]> siblingHashes, out CheckpointHistoryMembershipProof proof,
            out CheckpointHistoryFailure failure)
        {
            proof = null;
            failure = CheckpointHistoryFailure.InvalidProof;
            try
            {
                if (reference == null || siblingHashes == null) return false;
                int siblingCount = siblingHashes.Count;
                if (siblingCount > MaximumSiblingCount) return false;
                var frozen = new byte[siblingCount][];
                for (int i = 0; i < frozen.Length; i++)
                {
                    byte[] hash = siblingHashes[i];
                    if (hash == null || hash.Length != 32)
                    {
                        failure = CheckpointHistoryFailure.InvalidHash;
                        return false;
                    }
                    frozen[i] = (byte[])hash.Clone();
                }
                if (siblingHashes.Count != siblingCount) return false;
                proof = new CheckpointHistoryMembershipProof(reference, frozen);
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
        }
    }

    /// <summary>Canonical, aligned complete-subtree suffix for bounded catch-up.</summary>
    public sealed class CheckpointHistoryConsistencyProof
    {
        public const int MaximumSuffixNodeCount = 128;
        private readonly CheckpointHistoryNode[] suffix;

        private CheckpointHistoryConsistencyProof(ulong fromRevision, ulong toRevision,
            CheckpointHistoryNode[] ownedSuffix)
        {
            FromRevision = fromRevision;
            ToRevision = toRevision;
            suffix = ownedSuffix;
        }

        public ulong FromRevision { get; }
        public ulong ToRevision { get; }
        public int SuffixNodeCount => suffix.Length;
        public CheckpointHistoryNode GetSuffixNode(int index) => suffix[index];

        public static bool TryCreate(ulong fromRevision, ulong toRevision,
            IList<CheckpointHistoryNode> suffixNodes,
            out CheckpointHistoryConsistencyProof proof, out CheckpointHistoryFailure failure)
        {
            proof = null;
            failure = CheckpointHistoryFailure.InvalidProof;
            try
            {
                if (fromRevision == 0 || toRevision <= fromRevision || suffixNodes == null) return false;
                int suffixCount = suffixNodes.Count;
                if (suffixCount > MaximumSuffixNodeCount)
                {
                    failure = CheckpointHistoryFailure.SuffixTooLarge;
                    return false;
                }
                var frozen = new CheckpointHistoryNode[suffixCount];
                for (int i = 0; i < frozen.Length; i++)
                {
                    frozen[i] = suffixNodes[i];
                    if (frozen[i] == null)
                    {
                        failure = CheckpointHistoryFailure.InvalidProof;
                        return false;
                    }
                }
                if (suffixNodes.Count != suffixCount) return false;
                proof = new CheckpointHistoryConsistencyProof(fromRevision, toRevision, frozen);
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
        }
    }

    /// <summary>
    /// Immutable ancestry capability created only after a membership proof binds
    /// the exact selected reference to the supplied current manifest frontier, or
    /// after a bounded verified legacy prefix composes with that membership.
    /// </summary>
    public sealed class VerifiedCheckpointAncestry
    {
        private VerifiedCheckpointAncestry(CampaignRevisionReference selected,
            CampaignRevisionReference current, ulong historyStartRevision,
            bool includesLegacyPrefix)
        {
            SelectedReference = selected;
            CurrentReference = current;
            HistoryStartRevision = historyStartRevision;
            IncludesLegacyPrefix = includesLegacyPrefix;
        }

        public CampaignRevisionReference SelectedReference { get; }
        public CampaignRevisionReference CurrentReference { get; }
        public ulong HistoryStartRevision { get; }
        internal bool IncludesLegacyPrefix { get; }

        public static bool TryCreate(CheckpointManifest acceptedCurrentManifest,
            CheckpointHistoryMembershipProof proof, out VerifiedCheckpointAncestry ancestry,
            out CheckpointHistoryFailure failure)
        {
            ancestry = null;
            if (!CheckpointHistory.TryVerifyMembershipEvidence(acceptedCurrentManifest, proof,
                    out CampaignRevisionReference selected, out CampaignRevisionReference current,
                    out ulong startRevision, out failure)) return false;
            ancestry = new VerifiedCheckpointAncestry(selected, current, startRevision,
                includesLegacyPrefix: false);
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        /// <summary>
        /// Creates a capability only after checking the complete supplied legacy
        /// prefix and proving its exact v2 segment start in the accepted frontier.
        /// The constructor remains private so callers cannot mint ancestry from
        /// references or a claimed prefix flag alone.
        /// </summary>
        internal static bool TryCreateLegacyBridge(
            CheckpointManifest acceptedCurrentManifest,
            IList<CheckpointManifest> prefixFromSelectedToSegmentStart,
            ICheckpointHistoryNodeStore nodeStore,
            out VerifiedCheckpointAncestry ancestry,
            out CheckpointHistoryFailure failure)
        {
            ancestry = null;
            if (!CheckpointHistory.TryValidateLegacyBridgeEvidence(
                    acceptedCurrentManifest, prefixFromSelectedToSegmentStart, nodeStore,
                    out CampaignRevisionReference selectedReference,
                    out CampaignRevisionReference currentReference,
                    out ulong historyStartRevision, out failure)) return false;
            ancestry = new VerifiedCheckpointAncestry(selectedReference,
                currentReference, historyStartRevision, includesLegacyPrefix: true);
            failure = CheckpointHistoryFailure.None;
            return true;
        }
    }

    /// <summary>Bounded construction and verification for checkpoint history proofs.</summary>
    public static class CheckpointHistory
    {
        public const int MaximumMembershipNodeReads = 64;
        public const int MaximumConsistencyNodeReads = CheckpointHistoryConsistencyProof.MaximumSuffixNodeCount;

        public static bool TryCreateMembershipProof(CheckpointManifest currentManifest,
            CampaignRevisionReference selectedReference, ICheckpointHistoryNodeStore nodeStore,
            out CheckpointHistoryMembershipProof proof, out CheckpointHistoryFailure failure)
        {
            proof = null;
            failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
            if (!TryGetHistoryContext(currentManifest, out _, out ulong startRevision,
                    out CheckpointHistoryFrontier frontier, out failure)) return false;
            if (selectedReference == null)
            {
                failure = CheckpointHistoryFailure.MissingReference;
                return false;
            }
            if (selectedReference.CampaignId != currentManifest.Lineage.CampaignId)
            {
                failure = CheckpointHistoryFailure.WrongCampaign;
                return false;
            }
            if (selectedReference.Revision < startRevision ||
                selectedReference.Revision >= currentManifest.Lineage.Revision)
            {
                failure = CheckpointHistoryFailure.WrongPosition;
                return false;
            }
            ulong targetIndex = selectedReference.Revision - startRevision;
            if (!TryFindPeak(frontier, targetIndex, out ulong peakStart,
                    out CheckpointHistoryNode targetPeak, out failure)) return false;
            if (targetPeak.Height != 0 && nodeStore == null)
            {
                failure = CheckpointHistoryFailure.MissingNode;
                return false;
            }
            var siblings = new List<byte[]>(targetPeak.Height);
            ulong localIndex = targetIndex - peakStart;
            for (byte level = 0; level < targetPeak.Height; level++)
            {
                ulong siblingLocal = ((localIndex >> level) ^ 1UL) << level;
                ulong siblingStart = peakStart + siblingLocal;
                if (!nodeStore.TryReadNode(currentManifest.Lineage.CampaignId, startRevision,
                        siblingStart, level, out byte[] siblingHash))
                {
                    failure = CheckpointHistoryFailure.NodeReadFailed;
                    return false;
                }
                if (siblingHash == null || siblingHash.Length != 32)
                {
                    failure = CheckpointHistoryFailure.InvalidHash;
                    return false;
                }
                siblings.Add((byte[])siblingHash.Clone());
            }
            if (!CheckpointHistoryMembershipProof.TryCreate(selectedReference, siblings,
                    out proof, out failure)) return false;
            if (!TryVerifyMembership(currentManifest, proof, out _, out failure))
            {
                proof = null;
                return false;
            }
            return true;
        }

        public static bool TryVerifyMembership(CheckpointManifest currentManifest,
            CheckpointHistoryMembershipProof proof, out VerifiedCheckpointAncestry ancestry,
            out CheckpointHistoryFailure failure)
        {
            return VerifiedCheckpointAncestry.TryCreate(currentManifest, proof,
                out ancestry, out failure);
        }

        /// <summary>Forwards to the checked capability minting path.</summary>
        internal static bool TryCreateLegacyBridgeAncestry(
            CheckpointManifest acceptedCurrentManifest,
            IList<CheckpointManifest> prefixFromSelectedToSegmentStart,
            ICheckpointHistoryNodeStore nodeStore,
            out VerifiedCheckpointAncestry ancestry,
            out CheckpointHistoryFailure failure)
        {
            return VerifiedCheckpointAncestry.TryCreateLegacyBridge(
                acceptedCurrentManifest, prefixFromSelectedToSegmentStart, nodeStore,
                out ancestry, out failure);
        }

        /// <summary>
        /// Checks a contiguous legacy prefix and its v2 segment-start membership.
        /// This returns only the verified references; only
        /// VerifiedCheckpointAncestry can turn them into a capability.
        /// </summary>
        internal static bool TryValidateLegacyBridgeEvidence(
            CheckpointManifest acceptedCurrentManifest,
            IList<CheckpointManifest> prefixFromSelectedToSegmentStart,
            ICheckpointHistoryNodeStore nodeStore,
            out CampaignRevisionReference selectedReference,
            out CampaignRevisionReference currentReference,
            out ulong historyStartRevision,
            out CheckpointHistoryFailure failure)
        {
            selectedReference = null;
            currentReference = null;
            historyStartRevision = 0;
            failure = CheckpointHistoryFailure.InvalidProof;
            if (acceptedCurrentManifest == null ||
                !acceptedCurrentManifest.IsPlainHistory)
                return false;
            if (!TryGetHistoryContext(acceptedCurrentManifest,
                    out CampaignRevisionReference acceptedCurrentReference,
                    out ulong currentStartRevision, out _, out failure)) return false;
            if (prefixFromSelectedToSegmentStart == null) return false;
            try
            {
                int count = prefixFromSelectedToSegmentStart.Count;
                if (count < 2 || count > CampaignHeadChain.MaximumLinks) return false;
                var prefix = new CheckpointManifest[count];
                for (int i = 0; i < count; i++) prefix[i] = prefixFromSelectedToSegmentStart[i];
                if (prefixFromSelectedToSegmentStart.Count != count) return false;

                CampaignRevisionReference previousReference = null;
                CampaignRevisionReference prefixSelectedReference = null;
                CampaignRevisionReference segmentStartReference = null;
                for (int i = 0; i < prefix.Length; i++)
                {
                    CheckpointManifest manifest = prefix[i];
                    if (manifest == null || manifest.Lineage == null ||
                        !CheckpointManifestCodec.TryGetReference(manifest,
                            out CampaignRevisionReference actualReference, out _) ||
                        actualReference.CampaignId != acceptedCurrentReference.CampaignId ||
                        manifest.Lineage.CampaignId != actualReference.CampaignId ||
                        manifest.Lineage.Revision != actualReference.Revision)
                        return false;
                    if (i == 0)
                    {
                        prefixSelectedReference = actualReference;
                    }
                    else if (actualReference.Revision == 0 ||
                        previousReference.Revision == ulong.MaxValue ||
                        actualReference.Revision != previousReference.Revision + 1 ||
                        manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                        manifest.Lineage.Parent == null ||
                        !manifest.Lineage.Parent.Equals(previousReference))
                    {
                        failure = CheckpointHistoryFailure.InvalidProof;
                        return false;
                    }

                    if (i == prefix.Length - 1)
                    {
                        if (!manifest.IsPlainHistory ||
                            manifest.HistoryStartRevision != actualReference.Revision)
                        {
                            failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
                            return false;
                        }
                        segmentStartReference = actualReference;
                    }
                    else if (manifest.HasHistory)
                    {
                        failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
                        return false;
                    }
                    previousReference = actualReference;
                }

                if (prefixSelectedReference == null || segmentStartReference == null ||
                    prefixSelectedReference.Revision >= segmentStartReference.Revision ||
                    segmentStartReference.CampaignId != acceptedCurrentReference.CampaignId ||
                    segmentStartReference.Revision != currentStartRevision ||
                    segmentStartReference.Revision > acceptedCurrentReference.Revision)
                {
                    failure = CheckpointHistoryFailure.WrongPosition;
                    return false;
                }

                if (!segmentStartReference.Equals(acceptedCurrentReference))
                {
                    if (nodeStore == null ||
                        !TryCreateMembershipProof(acceptedCurrentManifest,
                            segmentStartReference, nodeStore,
                            out CheckpointHistoryMembershipProof membership, out failure) ||
                        !TryVerifyMembership(acceptedCurrentManifest, membership,
                            out VerifiedCheckpointAncestry startAncestry, out failure) ||
                        startAncestry == null ||
                        !startAncestry.SelectedReference.Equals(segmentStartReference) ||
                        !startAncestry.CurrentReference.Equals(acceptedCurrentReference))
                        return false;
                }

                selectedReference = prefixSelectedReference;
                currentReference = acceptedCurrentReference;
                historyStartRevision = currentStartRevision;
                failure = CheckpointHistoryFailure.None;
                return true;
            }
            catch (Exception)
            {
                selectedReference = null;
                currentReference = null;
                historyStartRevision = 0;
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
        }

        internal static bool TryVerifyMembershipEvidence(CheckpointManifest currentManifest,
            CheckpointHistoryMembershipProof proof, out CampaignRevisionReference selected,
            out CampaignRevisionReference currentReference, out ulong startRevision,
            out CheckpointHistoryFailure failure)
        {
            selected = null;
            currentReference = null;
            startRevision = 0;
            if (!TryGetHistoryContext(currentManifest, out CampaignRevisionReference foundCurrentReference,
                    out ulong foundStartRevision, out CheckpointHistoryFrontier frontier, out failure)) return false;
            currentReference = foundCurrentReference;
            if (proof == null || proof.Reference == null)
            {
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
            selected = proof.Reference;
            if (selected.CampaignId != currentReference.CampaignId)
            {
                failure = CheckpointHistoryFailure.WrongCampaign;
                return false;
            }
            if (selected.Revision < foundStartRevision || selected.Revision >= currentReference.Revision)
            {
                failure = CheckpointHistoryFailure.WrongPosition;
                return false;
            }
            ulong leafIndex = selected.Revision - foundStartRevision;
            if (!TryFindPeak(frontier, leafIndex, out ulong peakStart,
                    out CheckpointHistoryNode peak, out failure)) return false;
            if (proof.SiblingCount != peak.Height)
            {
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
            if (!CheckpointHistoryHash.TryHashLeaf(selected, out byte[] value, out failure)) return false;
            ulong localIndex = leafIndex - peakStart;
            for (byte level = 0; level < peak.Height; level++)
            {
                byte[] sibling = proof.GetSiblingHash(level);
                bool siblingOnLeft = ((localIndex >> level) & 1UL) != 0;
                byte resultingHeight = (byte)(level + 1);
                byte[] parentValue;
                bool hashed;
                if (siblingOnLeft)
                    hashed = CheckpointHistoryHash.TryHashParent(resultingHeight, sibling, value,
                        out parentValue, out failure);
                else
                    hashed = CheckpointHistoryHash.TryHashParent(resultingHeight, value, sibling,
                        out parentValue, out failure);
                if (!hashed) return false;
                value = parentValue;
            }
            if (!BytesEqual(value, peak.GetHash()))
            {
                failure = CheckpointHistoryFailure.FrontierMismatch;
                return false;
            }
            startRevision = foundStartRevision;
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        public static bool TryCreateConsistencyProof(CheckpointManifest fromManifest,
            CheckpointManifest toManifest, ICheckpointHistoryNodeStore nodeStore,
            out CheckpointHistoryConsistencyProof proof, out CheckpointHistoryFailure failure)
        {
            proof = null;
            failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
            if (!TryValidateCommonSegment(fromManifest, toManifest, out ulong startRevision,
                    out failure)) return false;
            ulong currentIndex = fromManifest.Lineage.Revision - startRevision + 1;
            ulong remaining = toManifest.Lineage.Revision - fromManifest.Lineage.Revision - 1;
            if (remaining != 0 && nodeStore == null)
            {
                failure = CheckpointHistoryFailure.MissingNode;
                return false;
            }
            var suffix = new List<CheckpointHistoryNode>();
            while (remaining != 0)
            {
                if (suffix.Count >= MaximumConsistencyNodeReads)
                {
                    failure = CheckpointHistoryFailure.SuffixTooLarge;
                    return false;
                }
                byte height = LargestAlignedHeight(currentIndex, remaining);
                if (!nodeStore.TryReadNode(fromManifest.Lineage.CampaignId, startRevision,
                        currentIndex, height, out byte[] hash))
                {
                    failure = CheckpointHistoryFailure.NodeReadFailed;
                    return false;
                }
                if (!CheckpointHistoryNode.TryCreate(height, hash, out CheckpointHistoryNode node, out failure))
                    return false;
                suffix.Add(node);
                ulong block = 1UL << height;
                currentIndex += block;
                remaining -= block;
            }
            if (!CheckpointHistoryConsistencyProof.TryCreate(fromManifest.Lineage.Revision,
                    toManifest.Lineage.Revision, suffix, out proof, out failure)) return false;
            if (!TryVerifyConsistency(fromManifest, toManifest, proof, out _, out failure))
            {
                proof = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Extends the receiver's frontier with the receiver's exact current
        /// checkpoint reference, then folds a canonical aligned suffix. Returned
        /// nodes include that leaf, supplied suffix roots, and every carry merge.
        /// </summary>
        public static bool TryVerifyConsistency(CheckpointManifest fromManifest,
            CheckpointManifest toManifest, CheckpointHistoryConsistencyProof proof,
            out CheckpointHistoryNodeRecord[] newlyCreatedNodes, out CheckpointHistoryFailure failure)
        {
            newlyCreatedNodes = null;
            if (!TryValidateCommonSegment(fromManifest, toManifest, out ulong startRevision,
                    out failure)) return false;
            if (proof == null || proof.FromRevision != fromManifest.Lineage.Revision ||
                proof.ToRevision != toManifest.Lineage.Revision)
            {
                failure = CheckpointHistoryFailure.InvalidProof;
                return false;
            }
            if (!CheckpointManifestCodec.TryGetReference(fromManifest,
                    out CampaignRevisionReference actualReceiverReference, out _))
            {
                failure = CheckpointHistoryFailure.MissingReference;
                return false;
            }
            CheckpointHistoryFrontier working = fromManifest.HistoryFrontier;
            var created = new List<CheckpointHistoryNodeRecord>();
            if (!working.TryAppend(actualReceiverReference, out working,
                    out CheckpointHistoryNodeRecord[] appendNodes, out failure)) return false;
            created.AddRange(appendNodes);

            ulong currentIndex = working.LeafCount;
            ulong remaining = toManifest.Lineage.Revision - fromManifest.Lineage.Revision - 1;
            int suffixIndex = 0;
            while (remaining != 0)
            {
                if (suffixIndex >= proof.SuffixNodeCount)
                {
                    failure = CheckpointHistoryFailure.InvalidSuffix;
                    return false;
                }
                byte expectedHeight = LargestAlignedHeight(currentIndex, remaining);
                CheckpointHistoryNode supplied = proof.GetSuffixNode(suffixIndex++);
                if (supplied == null || supplied.Height != expectedHeight)
                {
                    failure = CheckpointHistoryFailure.InvalidSuffix;
                    return false;
                }
                ulong blockSize = 1UL << expectedHeight;
                if (!working.TryAppendSubtree(supplied, out working,
                        out CheckpointHistoryNodeRecord[] mergeNodes, out failure)) return false;
                created.AddRange(mergeNodes);
                currentIndex += blockSize;
                remaining -= blockSize;
            }
            if (suffixIndex != proof.SuffixNodeCount ||
                working.LeafCount != toManifest.Lineage.Revision - startRevision ||
                !working.Equals(toManifest.HistoryFrontier))
            {
                failure = CheckpointHistoryFailure.FrontierMismatch;
                return false;
            }
            newlyCreatedNodes = created.ToArray();
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        private static bool TryGetHistoryContext(CheckpointManifest manifest,
            out CampaignRevisionReference currentReference, out ulong startRevision,
            out CheckpointHistoryFrontier frontier, out CheckpointHistoryFailure failure)
        {
            currentReference = null;
            startRevision = 0;
            frontier = null;
            failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
            if (manifest == null || !manifest.HasHistory || manifest.HistoryFrontier == null) return false;
            if (!CheckpointManifestCodec.TryGetReference(manifest, out currentReference, out _))
            {
                failure = CheckpointHistoryFailure.MissingReference;
                return false;
            }
            startRevision = manifest.HistoryStartRevision;
            frontier = manifest.HistoryFrontier;
            if (startRevision == 0 || startRevision > currentReference.Revision ||
                frontier.LeafCount != currentReference.Revision - startRevision)
            {
                failure = CheckpointHistoryFailure.InvalidRange;
                return false;
            }
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        private static bool TryValidateCommonSegment(CheckpointManifest fromManifest,
            CheckpointManifest toManifest, out ulong startRevision,
            out CheckpointHistoryFailure failure)
        {
            startRevision = 0;
            failure = CheckpointHistoryFailure.UnsupportedManifestVersion;
            if (fromManifest == null || toManifest == null || !fromManifest.HasHistory || !toManifest.HasHistory ||
                fromManifest.HistoryFrontier == null || toManifest.HistoryFrontier == null) return false;
            if (fromManifest.Lineage.CampaignId != toManifest.Lineage.CampaignId)
            {
                failure = CheckpointHistoryFailure.WrongCampaign;
                return false;
            }
            if (fromManifest.HistoryStartRevision != toManifest.HistoryStartRevision ||
                toManifest.Lineage.Revision <= fromManifest.Lineage.Revision)
            {
                failure = CheckpointHistoryFailure.InvalidRange;
                return false;
            }
            startRevision = fromManifest.HistoryStartRevision;
            if (startRevision == 0 || startRevision > fromManifest.Lineage.Revision ||
                toManifest.HistoryFrontier.LeafCount != toManifest.Lineage.Revision - startRevision ||
                fromManifest.HistoryFrontier.LeafCount != fromManifest.Lineage.Revision - startRevision)
            {
                failure = CheckpointHistoryFailure.InvalidRange;
                return false;
            }
            failure = CheckpointHistoryFailure.None;
            return true;
        }

        private static bool TryFindPeak(CheckpointHistoryFrontier frontier, ulong leafIndex,
            out ulong peakStart, out CheckpointHistoryNode peak, out CheckpointHistoryFailure failure)
        {
            peakStart = 0;
            peak = null;
            failure = CheckpointHistoryFailure.WrongPosition;
            if (frontier == null || leafIndex >= frontier.LeafCount) return false;
            for (int i = 0; i < frontier.PeakCount; i++)
            {
                CheckpointHistoryNode candidate = frontier.GetPeak(i);
                ulong size = 1UL << candidate.Height;
                if (leafIndex >= peakStart && leafIndex - peakStart < size)
                {
                    peak = candidate;
                    failure = CheckpointHistoryFailure.None;
                    return true;
                }
                peakStart += size;
            }
            return false;
        }

        private static byte LargestAlignedHeight(ulong startIndex, ulong remaining)
        {
            for (int height = CheckpointHistoryNode.MaximumHeight; height >= 0; height--)
            {
                ulong size = 1UL << height;
                if (remaining >= size && startIndex % size == 0) return (byte)height;
            }
            return 0;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }
}
