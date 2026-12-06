using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Bounded lineage diagnostics, without caller-controlled payload text.</summary>
    public enum CampaignHeadFailure
    {
        None,
        MissingReference,
        InvalidCampaignId,
        InvalidSteamId,
        InvalidRevision,
        InvalidDigest,
        InvalidTransition,
        InvalidParent,
        ChainTooLong,
        ChainOutOfOrder,
        ChainDiscontinuous,
        DivergentCampaign,
        Rewind,
        SameRevisionConflict,
        UnprovenAncestry,
        UnsupportedVersion,
        MalformedPayload,
        TrailingData
    }

    /// <summary>
    /// The relationship between a recorded head and the current one. Only
    /// <see cref="Current"/> and <see cref="CarryForward"/> assert ancestry;
    /// every other value is a refusal, never a merge or a winner selection.
    /// </summary>
    public enum CampaignHeadDecision
    {
        Current,
        CarryForward,
        DivergentCampaign,
        Rewind,
        SameRevisionConflict,
        UnprovenAncestry
    }

    /// <summary>
    /// The exact identity of one published campaign head.
    /// <para>
    /// The digest names the content the publisher committed for that revision.
    /// Today the host publishes the native save transfer, so the digest is that
    /// transfer's revision digest; when the complete checkpoint manifest becomes
    /// the published artifact, the same field will carry its digest. A head
    /// reference is deliberately not a
    /// <see cref="CampaignRevisionReference"/>: that type asserts a complete
    /// checkpoint-manifest digest, and a native save digest must never be
    /// reinterpreted as one. No host, lobby, slot, world seed or timestamp is
    /// identity, and none of them may be substituted for a digest.
    /// </para>
    /// </summary>
    public sealed class CampaignHeadReference : IEquatable<CampaignHeadReference>
    {
        public const int DigestBytes = 32;

        private readonly byte[] digest;

        private CampaignHeadReference(Guid campaignId, ulong revision, byte[] ownedDigest)
        {
            CampaignId = campaignId;
            Revision = revision;
            digest = ownedDigest;
            CampaignIdText = campaignId.ToString("N");
            var text = new char[DigestBytes * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < ownedDigest.Length; i++)
            {
                text[2 * i] = hex[ownedDigest[i] >> 4];
                text[2 * i + 1] = hex[ownedDigest[i] & 15];
            }
            DigestText = new string(text);
        }

        public Guid CampaignId { get; }
        public ulong Revision { get; }
        public string CampaignIdText { get; }
        public string DigestText { get; }

        public byte[] GetDigest() => (byte[])digest.Clone();

        public static bool TryCreate(Guid campaignId, ulong revision, byte[] digest,
            out CampaignHeadReference reference, out CampaignHeadFailure failure)
        {
            reference = null;
            if (campaignId == Guid.Empty)
            {
                failure = CampaignHeadFailure.InvalidCampaignId;
                return false;
            }
            if (revision == 0)
            {
                failure = CampaignHeadFailure.InvalidRevision;
                return false;
            }
            if (digest == null || digest.Length != DigestBytes)
            {
                failure = CampaignHeadFailure.InvalidDigest;
                return false;
            }

            byte[] frozen = (byte[])digest.Clone();
            bool any = false;
            for (int i = 0; i < frozen.Length; i++) any |= frozen[i] != 0;
            if (!any)
            {
                failure = CampaignHeadFailure.InvalidDigest;
                return false;
            }

            reference = new CampaignHeadReference(campaignId, revision, frozen);
            failure = CampaignHeadFailure.None;
            return true;
        }

        /// <summary>
        /// Canonical storage spelling only: 32 lower-case hexadecimal GUID digits
        /// and 64 lower-case digest digits. Never trim, case-fold, or accept a
        /// path, a slot name or a world seed as a substitute.
        /// </summary>
        public static bool TryParse(string campaignId, ulong revision, string digest,
            out CampaignHeadReference reference, out CampaignHeadFailure failure)
        {
            reference = null;
            if (!IsCanonicalHex(campaignId, 32) ||
                !Guid.TryParseExact(campaignId, "N", out Guid id) || id == Guid.Empty)
            {
                failure = CampaignHeadFailure.InvalidCampaignId;
                return false;
            }
            if (!IsCanonicalHex(digest, DigestBytes * 2))
            {
                failure = CampaignHeadFailure.InvalidDigest;
                return false;
            }

            var bytes = new byte[DigestBytes];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)((HexValue(digest[2 * i]) << 4) | HexValue(digest[2 * i + 1]));
            return TryCreate(id, revision, bytes, out reference, out failure);
        }

        public bool Equals(CampaignHeadReference other)
        {
            if (ReferenceEquals(other, null) || CampaignId != other.CampaignId ||
                Revision != other.Revision)
                return false;
            for (int i = 0; i < digest.Length; i++)
                if (digest[i] != other.digest[i]) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CampaignHeadReference);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = CampaignId.GetHashCode() * 31 + Revision.GetHashCode();
                for (int i = 0; i < digest.Length; i++) hash = hash * 31 + digest[i];
                return hash;
            }
        }

        public static bool operator ==(CampaignHeadReference left, CampaignHeadReference right)
            => ReferenceEquals(left, right) || (!ReferenceEquals(left, null) && left.Equals(right));

        public static bool operator !=(CampaignHeadReference left, CampaignHeadReference right)
            => !(left == right);

        private static bool IsCanonicalHex(string text, int length)
        {
            if (text == null || text.Length != length) return false;
            for (int i = 0; i < text.Length; i++)
                if (!(text[i] >= '0' && text[i] <= '9') && !(text[i] >= 'a' && text[i] <= 'f'))
                    return false;
            return true;
        }

        private static int HexValue(char digit) => digit <= '9' ? digit - '0' : digit - 'a' + 10;
    }

    /// <summary>
    /// One declared transition between published heads. A link is a claim by the
    /// publisher, not independently verified content: the caller must supply the
    /// chain it actually observed and trust nothing it did not verify.
    /// </summary>
    public sealed class CampaignHeadLink
    {
        private CampaignHeadLink(CampaignHeadReference head, CampaignLineageKind transition,
            CampaignHeadReference parent)
        {
            Head = head;
            Transition = transition;
            Parent = parent;
        }

        public CampaignHeadReference Head { get; }
        public CampaignLineageKind Transition { get; }
        public CampaignHeadReference Parent { get; }

        public static bool TryCreate(CampaignHeadReference head, CampaignLineageKind transition,
            CampaignHeadReference parent, out CampaignHeadLink link, out CampaignHeadFailure failure)
        {
            link = null;
            if (head == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return false;
            }
            if (transition != CampaignLineageKind.NewCampaign &&
                transition != CampaignLineageKind.Continue &&
                transition != CampaignLineageKind.Fork)
            {
                failure = CampaignHeadFailure.InvalidTransition;
                return false;
            }

            if (transition == CampaignLineageKind.NewCampaign)
            {
                if (parent != null || head.Revision != 1)
                {
                    failure = CampaignHeadFailure.InvalidParent;
                    return false;
                }
            }
            else if (transition == CampaignLineageKind.Continue)
            {
                if (parent == null || parent.CampaignId != head.CampaignId ||
                    parent.Revision == ulong.MaxValue ||
                    head.Revision != parent.Revision + 1)
                {
                    failure = CampaignHeadFailure.InvalidParent;
                    return false;
                }
            }
            else
            {
                // A fork starts a new identity from an exact source head.
                if (parent == null || parent.CampaignId == head.CampaignId ||
                    head.Revision != 1)
                {
                    failure = CampaignHeadFailure.InvalidParent;
                    return false;
                }
            }

            link = new CampaignHeadLink(head, transition, parent);
            failure = CampaignHeadFailure.None;
            return true;
        }
    }

    /// <summary>
    /// A retained, contiguous run of one campaign's declared head transitions,
    /// ordered oldest first. Bounded retention is expected: the run may begin
    /// mid-history, and a gap can never be mistaken for ancestry because
    /// <see cref="CampaignHeadChainPolicy.DecideAncestry"/> walks only links that
    /// are actually present.
    /// </summary>
    public sealed class CampaignHeadChain
    {
        public const int MaximumLinks = 4096;

        private readonly CampaignHeadLink[] links;

        private CampaignHeadChain(CampaignHeadLink[] ownedLinks)
        {
            links = ownedLinks;
        }

        public int Count => links.Length;

        public CampaignHeadLink GetLink(int index) => links[index];

        /// <summary>
        /// Freezes a contiguous ascending run. Every link after the first must
        /// continue the previous head exactly; the first may be a mid-history
        /// continuation whose parent is not retained. Because a continue link
        /// must stay inside its parent's campaign, a contiguous run is always
        /// one campaign, so a spliced run is rejected by contiguity itself.
        /// </summary>
        public static bool TryCreate(IList<CampaignHeadLink> source,
            out CampaignHeadChain chain, out CampaignHeadFailure failure)
        {
            chain = null;
            if (source == null)
            {
                failure = CampaignHeadFailure.MalformedPayload;
                return false;
            }
            if (source.Count == 0)
            {
                failure = CampaignHeadFailure.MissingReference;
                return false;
            }
            if (source.Count > MaximumLinks)
            {
                failure = CampaignHeadFailure.ChainTooLong;
                return false;
            }

            var frozen = new CampaignHeadLink[source.Count];
            for (int i = 0; i < source.Count; i++)
            {
                CampaignHeadLink link = source[i];
                if (link == null || link.Head == null)
                {
                    failure = CampaignHeadFailure.MissingReference;
                    return false;
                }
                if (i > 0)
                {
                    CampaignHeadLink previous = frozen[i - 1];
                    if (link.Head.Revision <= previous.Head.Revision)
                    {
                        failure = CampaignHeadFailure.ChainOutOfOrder;
                        return false;
                    }
                    if (link.Transition != CampaignLineageKind.Continue ||
                        link.Head.Revision != previous.Head.Revision + 1 ||
                        link.Parent == null ||
                        !link.Parent.Equals(previous.Head))
                    {
                        failure = CampaignHeadFailure.ChainDiscontinuous;
                        return false;
                    }
                }
                frozen[i] = link;
            }

            for (int i = 1; i < frozen.Length; i++)
            {
                if (frozen[i] == null)
                {
                    failure = CampaignHeadFailure.MissingReference;
                    return false;
                }
            }

            chain = new CampaignHeadChain(frozen);
            failure = CampaignHeadFailure.None;
            return true;
        }

        /// <summary>
        /// The retained head with the highest revision, or null for an empty
        /// chain. This is the chain's own tip, not a claim about a live head.
        /// </summary>
        public CampaignHeadReference Tip => links.Length == 0 ? null : links[links.Length - 1].Head;

        public bool Contains(CampaignHeadReference reference)
        {
            if (reference == null) return false;
            for (int i = 0; i < links.Length; i++)
                if (links[i].Head.Equals(reference)) return true;
            return false;
        }
    }

    /// <summary>
    /// Pure ancestry decisions over a retained head chain. A higher revision is
    /// never accepted as ancestry on its own, a same-revision different-digest
    /// pair is a conflict, and a chain gap fails closed instead of being bridged
    /// by an assumption about hosts, slots, seeds or file hashes.
    /// </summary>
    public static class CampaignHeadChainPolicy
    {
        public static CampaignHeadDecision DecideAncestry(CampaignHeadChain chain,
            CampaignHeadReference recorded, CampaignHeadReference current,
            out CampaignHeadFailure failure)
        {
            failure = CampaignHeadFailure.None;
            if (recorded == null || current == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CampaignHeadDecision.UnprovenAncestry;
            }
            if (recorded.CampaignId != current.CampaignId)
            {
                failure = CampaignHeadFailure.DivergentCampaign;
                return CampaignHeadDecision.DivergentCampaign;
            }
            if (recorded.Revision > current.Revision)
            {
                failure = CampaignHeadFailure.Rewind;
                return CampaignHeadDecision.Rewind;
            }
            if (recorded.Equals(current))
                return CampaignHeadDecision.Current;
            if (recorded.Revision == current.Revision)
            {
                failure = CampaignHeadFailure.SameRevisionConflict;
                return CampaignHeadDecision.SameRevisionConflict;
            }

            if (chain == null || !chain.Contains(current))
            {
                failure = CampaignHeadFailure.UnprovenAncestry;
                return CampaignHeadDecision.UnprovenAncestry;
            }

            // Walk the retained run backwards from the current head. Every step
            // must be a retained Continue link; the only accepted stop is the
            // recorded head itself.
            int index = IndexOf(chain, current);
            while (index >= 0)
            {
                CampaignHeadLink link = chain.GetLink(index);
                CampaignHeadReference parent = link.Parent;
                if (parent == null)
                {
                    failure = CampaignHeadFailure.UnprovenAncestry;
                    return CampaignHeadDecision.UnprovenAncestry;
                }
                if (parent.Equals(recorded))
                    return CampaignHeadDecision.CarryForward;
                if (parent.Revision < recorded.Revision ||
                    parent.CampaignId != recorded.CampaignId)
                {
                    failure = CampaignHeadFailure.UnprovenAncestry;
                    return CampaignHeadDecision.UnprovenAncestry;
                }
                index = IndexOf(chain, parent);
            }

            failure = CampaignHeadFailure.UnprovenAncestry;
            return CampaignHeadDecision.UnprovenAncestry;
        }

        private static int IndexOf(CampaignHeadChain chain, CampaignHeadReference reference)
        {
            for (int i = 0; i < chain.Count; i++)
                if (chain.GetLink(i).Head.Equals(reference)) return i;
            return -1;
        }
    }
}
