using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One item document of a start claim after the product codec has decoded it: the item's own id and value, the
    /// canonical bytes its re-serialization produces, and whether it is a plain piece (a fresh Item(id, value) with no
    /// unique state; see CraftPayerCustodyRuntime.IsPlainPiece). Only the product codec builds these from bytes.
    /// </summary>
    internal sealed class CraftPayerDocument
    {
        public CraftPayerDocument(string id, int value, byte[] canonical, bool plain)
            : this(id, value, canonical, plain, -1)
        {
        }

        internal CraftPayerDocument(string id, int value, byte[] canonical,
            bool plain, int parentIndex)
        {
            Id = id ?? string.Empty;
            Value = value;
            Canonical = canonical == null ? null : (byte[])canonical.Clone();
            Plain = plain;
            ParentIndex = parentIndex;
        }

        public string Id { get; }
        public int Value { get; }
        public byte[] Canonical { get; }
        public bool Plain { get; }
        /// <summary>The containing confirmed item node, or -1 for a top-level personal item.</summary>
        public int ParentIndex { get; }
    }

    /// <summary>
    /// Bounded, atomic collection of the exact item nodes in a confirmed personal inventory. It captures structural
    /// parent indices so payer judgement can keep a claimed container's descendants from being charged a second time.
    /// The caller supplies production preflight and canonical-document callbacks; both run only after the complete graph
    /// has passed slot, depth, node, alias and cycle checks.
    /// </summary>
    internal delegate bool CraftPayerNodePreflight<T>(T item, out int canonicalByteBound)
        where T : class;

    internal static class CraftPayerNodeCollector
    {
        internal const int MaximumNodes = 8192;
        internal const int MaximumDepth = 4;
        internal const int MaximumSlots = 1024;
        internal const int MaximumCanonicalBytes = 8 * 1024 * 1024;

        private struct PendingNode<T> where T : class
        {
            internal T Item;
            internal int ParentIndex;
            internal int Depth;
        }

        private struct CollectedNode<T> where T : class
        {
            internal T Item;
            internal int ParentIndex;
            internal int CanonicalByteBound;
        }

        private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) => RuntimeHelpers.GetHashCode(value);
        }

        internal static bool TryCollect<T>(IList<T> primaryRoots, IList<T> secondaryRoots,
            Func<T, IList<T>> primaryChildren, Func<T, IList<T>> secondaryChildren,
            CraftPayerNodePreflight<T> preflight, Func<T, int, CraftPayerDocument> write,
            IList<CraftPayerDocument> destination,
            int maximumCanonicalBytes = MaximumCanonicalBytes,
            Func<bool> isCurrent = null) where T : class
        {
            if (destination == null || primaryChildren == null || secondaryChildren == null ||
                preflight == null || write == null || maximumCanonicalBytes < 0 ||
                maximumCanonicalBytes > MaximumCanonicalBytes ||
                primaryRoots != null && primaryRoots.Count > MaximumSlots ||
                secondaryRoots != null && secondaryRoots.Count > MaximumSlots ||
                destination.Count > MaximumNodes || !Current(isCurrent)) return false;

            try
            {
                var pending = new Stack<PendingNode<T>>();
                var collected = new List<CollectedNode<T>>();
                var seen = new HashSet<T>(ReferenceComparer<T>.Instance);
                // Stack order preserves inventory-before-toolbelt traversal.
                if (!PushRoots(secondaryRoots, pending, allowNullSlots: true) ||
                    !PushRoots(primaryRoots, pending, allowNullSlots: false))
                    return false;
                while (pending.Count > 0)
                {
                    PendingNode<T> entry = pending.Pop();
                    if (entry.Item == null || entry.Depth < 0 || entry.Depth > MaximumDepth ||
                        collected.Count >= MaximumNodes - destination.Count || !seen.Add(entry.Item))
                        return false;

                    IList<T> primary = primaryChildren(entry.Item);
                    IList<T> secondary = secondaryChildren(entry.Item);
                    int primaryCount = primary == null ? 0 : primary.Count;
                    int secondaryCount = secondary == null ? 0 : secondary.Count;
                    if (primaryCount > MaximumSlots || secondaryCount > MaximumSlots ||
                        entry.Depth == MaximumDepth && primaryCount != 0)
                        return false;

                    int index = collected.Count;
                    collected.Add(new CollectedNode<T>
                    { Item = entry.Item, ParentIndex = entry.ParentIndex });

                    // Push secondary roots first so primary children retain stable preorder.
                    if (secondary != null)
                    {
                        for (int i = secondary.Count - 1; i >= 0; i--)
                        {
                            T child = secondary[i];
                            if (child == null) continue; // Ordered null secondary slots live in the parent's bytes.
                            if (entry.Depth == MaximumDepth) return false;
                            pending.Push(new PendingNode<T>
                            { Item = child, ParentIndex = index, Depth = entry.Depth + 1 });
                        }
                    }
                    if (primary != null)
                    {
                        for (int i = primary.Count - 1; i >= 0; i--)
                        {
                            T child = primary[i];
                            if (child == null || entry.Depth == MaximumDepth) return false;
                            pending.Push(new PendingNode<T>
                            { Item = child, ParentIndex = index, Depth = entry.Depth + 1 });
                        }
                    }
                }

                // Validate every node and aggregate its conservative output bound before any native writer can run. A
                // bad sibling or over-budget later node therefore cannot leave earlier Item.ToJSON caches touched.
                if (!Current(isCurrent)) return false;
                int totalBytes = 0;
                for (int i = 0; i < destination.Count; i++)
                {
                    CraftPayerDocument existing = destination[i];
                    if (existing == null || existing.Canonical == null ||
                        existing.Canonical.Length > maximumCanonicalBytes - totalBytes)
                        return false;
                    totalBytes += existing.Canonical.Length;
                }

                for (int i = 0; i < collected.Count; i++)
                {
                    CollectedNode<T> entry = collected[i];
                    if (!Current(isCurrent) ||
                        !preflight(entry.Item, out int byteBound) || byteBound <= 0 ||
                        !Current(isCurrent) ||
                        byteBound > maximumCanonicalBytes - totalBytes) return false;
                    entry.CanonicalByteBound = byteBound;
                    collected[i] = entry;
                    totalBytes += byteBound;
                }

                var staged = new List<CraftPayerDocument>(collected.Count);
                totalBytes = 0;
                for (int i = 0; i < destination.Count; i++)
                    totalBytes += destination[i].Canonical.Length;
                for (int i = 0; i < collected.Count; i++)
                {
                    CollectedNode<T> entry = collected[i];
                    int parentIndex = entry.ParentIndex < 0
                        ? -1 : destination.Count + entry.ParentIndex;
                    if (!Current(isCurrent)) return false;
                    CraftPayerDocument document = write(entry.Item, parentIndex);
                    if (document == null || document.Canonical == null ||
                        document.Canonical.Length == 0 ||
                        !Current(isCurrent) ||
                        document.Canonical.Length > entry.CanonicalByteBound ||
                        document.Canonical.Length > maximumCanonicalBytes - totalBytes ||
                        document.ParentIndex != parentIndex)
                        return false;
                    totalBytes += document.Canonical.Length;
                    staged.Add(document);
                }

                if (!Current(isCurrent)) return false;
                for (int i = 0; i < staged.Count; i++) destination.Add(staged[i]);
                return true;
            }
            catch (Exception) { return false; }
        }

        private static bool PushRoots<T>(IList<T> roots, Stack<PendingNode<T>> pending,
            bool allowNullSlots)
            where T : class
        {
            if (roots == null) return true;
            if (roots.Count > MaximumSlots) return false;
            for (int i = roots.Count - 1; i >= 0; i--)
            {
                T item = roots[i];
                if (item == null)
                {
                    if (!allowNullSlots) return false;
                    continue;
                }
                pending.Push(new PendingNode<T>
                { Item = item, ParentIndex = -1, Depth = 0 });
            }
            return true;
        }

        private static bool Current(Func<bool> isCurrent)
        {
            if (isCurrent == null) return true;
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// The member's checkpoint the host last confirmed: its revision and every item node at any depth of its primary and
    /// secondary lists, each as a canonical document.
    /// </summary>
    internal sealed class CraftPayerConfirmedCopy
    {
        public CraftPayerConfirmedCopy(uint revision, IList<CraftPayerDocument> nodes)
            : this(revision, nodes, null)
        {
        }

        internal CraftPayerConfirmedCopy(uint revision, IList<CraftPayerDocument> nodes,
            Func<bool> isStillCurrent)
            : this(revision, nodes, isStillCurrent, isStillCurrent)
        {
        }

        internal CraftPayerConfirmedCopy(uint revision, IList<CraftPayerDocument> nodes,
            Func<bool> isQuicklyCurrent, Func<bool> isStillCurrent)
        {
            Revision = revision;
            Nodes = nodes ?? new List<CraftPayerDocument>();
            this.isQuicklyCurrent = isQuicklyCurrent;
            this.isStillCurrent = isStillCurrent;
        }

        private readonly Func<bool> isQuicklyCurrent;
        private readonly Func<bool> isStillCurrent;
        public uint Revision { get; }
        public IList<CraftPayerDocument> Nodes { get; }

        internal bool IsQuicklyCurrent()
        {
            try { return isQuicklyCurrent == null || isQuicklyCurrent(); }
            catch (Exception) { return false; }
        }

        internal bool IsStillCurrent()
        {
            try { return isStillCurrent == null || isStillCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// What the recipe and the claimed amount say a start takes. <see cref="DurabilityItemId"/> is null when the recipe
    /// takes no durability. <see cref="MaterialCounts"/> holds the expected value sum per item id, excluding the
    /// durability document. It is built by <see cref="CraftSync.BuildExpectation"/> from the claimed amount.
    /// </summary>
    internal sealed class CraftPayerExpectation
    {
        public CraftPayerExpectation(string durabilityItemId, IDictionary<string, long> materialCounts)
        {
            DurabilityItemId = durabilityItemId;
            MaterialCounts = new Dictionary<string, long>(materialCounts ?? new Dictionary<string, long>(), StringComparer.Ordinal);
        }

        public string DurabilityItemId { get; }
        public IReadOnlyDictionary<string, long> MaterialCounts { get; }
    }

    /// <summary>The claim tail as it arrived: checkpoint revision, durability document index, craft amount and documents.</summary>
    internal sealed class CraftPayerClaimShape
    {
        public static readonly CraftPayerClaimShape Empty = None(1);

        public CraftPayerClaimShape(uint revision, byte durabilityIndex, ushort amount, byte[][] documents)
        {
            Revision = revision;
            DurabilityIndex = durabilityIndex;
            Amount = amount;
            if (documents == null || documents.Length == 0)
            {
                Documents = CraftEventCodec.NoDocuments;
            }
            else
            {
                Documents = new byte[documents.Length][];
                for (int i = 0; i < documents.Length; i++)
                    Documents[i] = documents[i] == null ? null : (byte[])documents[i].Clone();
            }
        }

        /// <summary>A tail with no documents: revision 0, index 255, carrying the craft amount.</summary>
        public static CraftPayerClaimShape None(ushort amount) =>
            new CraftPayerClaimShape(0U, CraftEventCodec.NoDurabilityIndex, amount, CraftEventCodec.NoDocuments);

        public uint Revision { get; }
        public byte DurabilityIndex { get; }
        public ushort Amount { get; }
        public byte[][] Documents { get; }
    }

    internal enum CraftPayerClaimVerdict : byte
    {
        NoDocuments = 0,
        Accepted = 1,
        Refused = 2
    }

    internal enum CraftPayerClaimReason : byte
    {
        None = 0,
        Accepted,
        ClaimShape,
        RecipeTakesNoMaterials,
        NoConfirmedCopy,
        RevisionMismatch,
        DocumentInvalid,
        DocumentNotCanonical,
        SourceChanged,
        DurabilityIndexMismatch,
        RecipeMultisetMismatch,
        NoDistinctNode
    }

    /// <summary>Looks up the host's confirmed copy of one member, keyed by the member's Steam ID only.</summary>
    internal delegate bool CraftPayerConfirmedLookup(ulong actorSteamId, out CraftPayerConfirmedCopy copy);

    /// <summary>Decodes one claim document while the exact confirmed-copy/event proof remains current.</summary>
    internal delegate CraftPayerDocument CraftPayerDocumentDecoder(byte[] bytes,
        Func<bool> isStillCurrent);

    /// <summary>
    /// Phase A WP-6 stage 2, sub-slice (ii): the host's read-only judgement of a start claim's item documents. A verdict
    /// never creates a payer record. Every refusal is fail-closed: the start stays granted and nothing is recorded.
    /// Three kinds of document are judged:
    /// <list type="bullet">
    /// <item>The durability document: an exact canonical match with a distinct confirmed node (it is a real item).</item>
    /// <item>A document with unique state: an exact canonical match with a distinct confirmed node.</item>
    /// <item>A plain piece (a fresh Item(id, value), see <see cref="CraftPayerDocument.Plain"/>): it needs no node of its
    /// own. The confirmed copy must hold plain stock of that id, the plain nodes not used by the other documents, whose
    /// value sum covers the value sum of all plain pieces of that id together.</item>
    /// </list>
    /// </summary>
    internal static class CraftPayerClaimAcceptance
    {
        public static CraftPayerClaimVerdict Decide(CraftPayerClaimShape claim, ulong sender,
            CraftPayerExpectation expectation, CraftPayerConfirmedLookup lookup,
            CraftPayerDocumentDecoder decode, out CraftPayerClaimReason reason)
        {
            return Decide(claim, sender, expectation, lookup, decode, out reason,
                out _);
        }

        internal static CraftPayerClaimVerdict Decide(CraftPayerClaimShape claim,
            ulong sender, CraftPayerExpectation expectation,
            CraftPayerConfirmedLookup lookup, CraftPayerDocumentDecoder decode,
            out CraftPayerClaimReason reason,
            out CraftPayerConfirmedCopy confirmedCopy)
        {
            reason = CraftPayerClaimReason.None;
            confirmedCopy = null;
            if (claim == null || claim.Documents == null || claim.Documents.Length == 0)
                return CraftPayerClaimVerdict.NoDocuments;

            // Step 1: the claim's shape, then its revision must be the one the host stored for this sender.
            if (!CraftEventCodec.IsClaimTailShape(claim.Revision, claim.DurabilityIndex, claim.Amount,
                    claim.Documents.Length, false))
                return Refuse(CraftPayerClaimReason.ClaimShape, out reason);
            if (expectation == null || decode == null)
                return Refuse(CraftPayerClaimReason.RecipeTakesNoMaterials, out reason);
            if (lookup == null || !lookup(sender, out CraftPayerConfirmedCopy copy) || copy == null)
                return Refuse(CraftPayerClaimReason.NoConfirmedCopy, out reason);
            confirmedCopy = copy;
            if (copy.Revision == 0U || copy.Revision != claim.Revision)
                return Refuse(CraftPayerClaimReason.RevisionMismatch, out reason);
            if (!copy.IsStillCurrent())
                return Refuse(CraftPayerClaimReason.SourceChanged, out reason);

            // Step 2: each document is a valid item tree whose bytes are already canonical.
            var documents = new CraftPayerDocument[claim.Documents.Length];
            for (int i = 0; i < documents.Length; i++)
            {
                if (!copy.IsStillCurrent())
                    return Refuse(CraftPayerClaimReason.SourceChanged, out reason);
                byte[] bytes = claim.Documents[i];
                CraftPayerDocument document = bytes == null || bytes.Length == 0
                    ? null : decode(bytes, copy.IsQuicklyCurrent);
                if (!copy.IsStillCurrent())
                    return Refuse(CraftPayerClaimReason.SourceChanged, out reason);
                if (document == null || document.Canonical == null || document.Value < 1 || string.IsNullOrEmpty(document.Id))
                    return Refuse(CraftPayerClaimReason.DocumentInvalid, out reason);
                if (!SameBytes(bytes, document.Canonical))
                    return Refuse(CraftPayerClaimReason.DocumentNotCanonical, out reason);
                documents[i] = document;
            }

            // Step 3: the durability index names the durability document, and only when the recipe spends one.
            int durabilityIndex = -1;
            if (expectation.DurabilityItemId != null)
            {
                if (claim.DurabilityIndex >= documents.Length ||
                    documents[claim.DurabilityIndex].Id != expectation.DurabilityItemId)
                    return Refuse(CraftPayerClaimReason.DurabilityIndexMismatch, out reason);
                durabilityIndex = claim.DurabilityIndex;
            }
            else if (claim.DurabilityIndex != CraftEventCodec.NoDurabilityIndex)
                return Refuse(CraftPayerClaimReason.DurabilityIndexMismatch, out reason);

            // Step 4: the material documents' value sums per item id equal the recipe's needs times the claimed amount.
            var actual = new Dictionary<string, long>(StringComparer.Ordinal);
            for (int i = 0; i < documents.Length; i++)
            {
                if (i == durabilityIndex) continue;
                actual.TryGetValue(documents[i].Id, out long total);
                actual[documents[i].Id] = total + documents[i].Value;
            }
            foreach (KeyValuePair<string, long> pair in expectation.MaterialCounts)
            {
                actual.TryGetValue(pair.Key, out long got);
                if (got != pair.Value) return Refuse(CraftPayerClaimReason.RecipeMultisetMismatch, out reason);
            }
            foreach (KeyValuePair<string, long> pair in actual)
            {
                expectation.MaterialCounts.TryGetValue(pair.Key, out long want);
                if (want != pair.Value) return Refuse(CraftPayerClaimReason.RecipeMultisetMismatch, out reason);
            }

            // Step 5: exact documents must name pairwise separate nodes. A parent item owns its descendant contents,
            // so selecting either one excludes the other. Validate the producer's structural indices before matching.
            IList<CraftPayerDocument> nodes = copy.Nodes;
            if (nodes == null || nodes.Count > CraftPayerNodeCollector.MaximumNodes)
                return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
            var parentIndexes = new int[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                CraftPayerDocument node = nodes[i];
                if (node == null || node.Canonical == null || node.Canonical.Length == 0 ||
                    node.ParentIndex < -1 || node.ParentIndex >= i)
                    return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
                parentIndexes[i] = node.ParentIndex;
            }

            int[] subtreeSizes = new int[nodes.Count];
            for (int i = 0; i < subtreeSizes.Length; i++) subtreeSizes[i] = 1;
            for (int i = subtreeSizes.Length - 1; i >= 0; i--)
                if (parentIndexes[i] >= 0)
                    subtreeSizes[parentIndexes[i]] += subtreeSizes[i];

            var exactCandidates = new List<ExactDocumentCandidates>();
            for (int i = 0; i < documents.Length; i++)
            {
                if (documents[i].Plain && i != durabilityIndex) continue;
                var matching = new List<int>();
                for (int j = 0; j < nodes.Count; j++)
                    if (SameBytes(nodes[j].Canonical, documents[i].Canonical)) matching.Add(j);
                if (matching.Count == 0)
                    return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
                int matchedSubtreeSize = subtreeSizes[matching[0]];
                for (int j = 1; j < matching.Count; j++)
                    if (subtreeSizes[matching[j]] != matchedSubtreeSize)
                        return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
                exactCandidates.Add(new ExactDocumentCandidates(
                    matching.ToArray(), matchedSubtreeSize));
            }

            // Resolve complete container documents before their smaller contents. Byte-identical candidates carry the
            // same complete primary/secondary subtree, so each consumes an equal descendant multiset. This lets an
            // independent duplicate remain available without exponential search or traversal-order dependence.
            for (int i = 0; i < exactCandidates.Count; i++)
                for (int j = i + 1; j < exactCandidates.Count; j++)
                    if (exactCandidates[j].SubtreeSize > exactCandidates[i].SubtreeSize)
                    {
                        ExactDocumentCandidates swap = exactCandidates[i];
                        exactCandidates[i] = exactCandidates[j];
                        exactCandidates[j] = swap;
                    }

            // Step 6: each plain piece is stocked by the plain nodes not used above, per id, in value sums.
            var plainNeeded = new Dictionary<string, long>(StringComparer.Ordinal);
            for (int i = 0; i < documents.Length; i++)
            {
                if (i == durabilityIndex || !documents[i].Plain) continue;
                plainNeeded.TryGetValue(documents[i].Id, out long total);
                plainNeeded[documents[i].Id] = total + documents[i].Value;
            }
            var assigned = new bool[nodes.Count];
            var selected = new List<int>(exactCandidates.Count);
            for (int i = 0; i < exactCandidates.Count; i++)
            {
                ExactDocumentCandidates document = exactCandidates[i];
                int match = -1;
                for (int j = 0; j < document.NodeIndexes.Length; j++)
                {
                    int candidate = document.NodeIndexes[j];
                    if (ConflictsWithSelected(candidate, selected, parentIndexes)) continue;
                    match = candidate;
                    break;
                }
                if (match < 0)
                    return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
                selected.Add(match);
                assigned[match] = true;
            }

            foreach (KeyValuePair<string, long> need in plainNeeded)
            {
                long stock = 0;
                for (int i = 0; i < nodes.Count; i++)
                {
                    CraftPayerDocument node = nodes[i];
                    if (assigned[i] || !node.Plain || node.Id != need.Key ||
                        ConflictsWithSelected(i, selected, parentIndexes)) continue;
                    stock += node.Value;
                }
                if (stock < need.Value)
                    return Refuse(CraftPayerClaimReason.NoDistinctNode, out reason);
            }

            if (!copy.IsStillCurrent())
                return Refuse(CraftPayerClaimReason.SourceChanged, out reason);

            reason = CraftPayerClaimReason.Accepted;
            return CraftPayerClaimVerdict.Accepted;
        }

        private static CraftPayerClaimVerdict Refuse(CraftPayerClaimReason cause, out CraftPayerClaimReason reason)
        {
            reason = cause;
            return CraftPayerClaimVerdict.Refused;
        }

        private sealed class ExactDocumentCandidates
        {
            internal ExactDocumentCandidates(int[] nodeIndexes, int subtreeSize)
            { NodeIndexes = nodeIndexes; SubtreeSize = subtreeSize; }
            internal int[] NodeIndexes { get; }
            internal int SubtreeSize { get; }
        }

        private static bool ConflictsWithSelected(int candidate,
            IList<int> selected, int[] parentIndexes)
        {
            for (int i = 0; i < selected.Count; i++)
            {
                int existing = selected[i];
                if (existing == candidate || IsAncestor(existing, candidate, parentIndexes) ||
                    IsAncestor(candidate, existing, parentIndexes)) return true;
            }
            return false;
        }

        private static bool IsAncestor(int ancestor, int node, int[] parentIndexes)
        {
            int parent = parentIndexes[node];
            int steps = 0;
            while (parent >= 0 && steps++ <= CraftPayerNodeCollector.MaximumDepth)
            {
                if (parent == ancestor) return true;
                parent = parentIndexes[parent];
            }
            return false;
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
