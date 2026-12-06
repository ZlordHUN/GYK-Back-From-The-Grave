using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// What a local character record proves about the campaign revision it was
    /// captured against, and which campaign revision of that character it holds.
    /// <para>
    /// The head reference says which published revision the record was taken from.
    /// The character revision and digest are that same character's own revision
    /// inside the campaign, mirroring the checkpoint manifest's
    /// <see cref="CheckpointCharacterReference"/>. Because a manifest copies an
    /// absent character's reference verbatim, an unchanged character digest is
    /// exactly the proof that the character did not act between two revisions.
    /// </para>
    /// </summary>
    public sealed class CharacterRecordLineage : IEquatable<CharacterRecordLineage>
    {
        public const int DigestBytes = 32;

        private readonly byte[] characterDigest;

        private CharacterRecordLineage(CampaignHeadReference head, ulong steamId,
            ulong characterRevision, byte[] ownedDigest)
        {
            Head = head;
            SteamId = steamId;
            CharacterRevision = characterRevision;
            characterDigest = ownedDigest;
        }

        public CampaignHeadReference Head { get; }
        public ulong SteamId { get; }
        public ulong CharacterRevision { get; }

        public byte[] GetCharacterDigest() => (byte[])characterDigest.Clone();

        public static bool TryCreate(CampaignHeadReference head, ulong steamId,
            ulong characterRevision, byte[] characterDigest,
            out CharacterRecordLineage lineage, out CampaignHeadFailure failure)
        {
            lineage = null;
            if (head == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return false;
            }
            if (steamId == 0UL)
            {
                failure = CampaignHeadFailure.InvalidSteamId;
                return false;
            }
            if (characterRevision == 0UL)
            {
                failure = CampaignHeadFailure.InvalidRevision;
                return false;
            }
            if (characterDigest == null || characterDigest.Length != DigestBytes)
            {
                failure = CampaignHeadFailure.InvalidDigest;
                return false;
            }

            byte[] frozen = (byte[])characterDigest.Clone();
            bool any = false;
            for (int i = 0; i < frozen.Length; i++) any |= frozen[i] != 0;
            if (!any)
            {
                failure = CampaignHeadFailure.InvalidDigest;
                return false;
            }

            lineage = new CharacterRecordLineage(head, steamId, characterRevision, frozen);
            failure = CampaignHeadFailure.None;
            return true;
        }

        public bool Equals(CharacterRecordLineage other)
        {
            if (ReferenceEquals(other, null) || !Head.Equals(other.Head) ||
                SteamId != other.SteamId || CharacterRevision != other.CharacterRevision)
                return false;
            for (int i = 0; i < characterDigest.Length; i++)
                if (characterDigest[i] != other.characterDigest[i]) return false;
            return true;
        }

        public override bool Equals(object other) => Equals(other as CharacterRecordLineage);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Head.GetHashCode() * 31 + SteamId.GetHashCode();
                hash = hash * 31 + CharacterRevision.GetHashCode();
                for (int i = 0; i < characterDigest.Length; i++)
                    hash = hash * 31 + characterDigest[i];
                return hash;
            }
        }
    }

    /// <summary>
    /// The carry-forward verdict for one verified local character record.
    /// <see cref="Current"/> and <see cref="CarryForward"/> are the only values
    /// that permit installing the local record; everything else is a refusal.
    /// </summary>
    public enum CharacterRecordDecision
    {
        Current,
        CarryForward,
        SupersededByHostRecord,
        UnknownCharacter,
        ProfileNotLineageAware,
        DivergentCampaign,
        Rewind,
        SameRevisionConflict,
        UnprovenAncestry
    }

    /// <summary>
    /// Pure carry-forward decisions for an offline character record. A legacy
    /// record that predates the lineage binding is refused as
    /// <see cref="CharacterRecordDecision.ProfileNotLineageAware"/> rather than
    /// having ancestry inferred from a host, slot, world seed or file hash.
    /// </summary>
    public static class CharacterRecordCarryForward
    {
        /// <summary>
        /// Decides return eligibility from a sealed checkpoint-history membership
        /// proof. The proof must bind the exact recorded campaign head to the
        /// independently accepted current head; revision ordinals alone never
        /// authorize carry-forward.
        /// </summary>
        public static CharacterRecordDecision Decide(CharacterRecordLineage recorded,
            CampaignHeadReference currentHead, VerifiedCheckpointAncestry ancestry,
            CheckpointCharacterReference hostRecord, out CampaignHeadFailure failure)
        {
            failure = CampaignHeadFailure.None;
            if (recorded == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.ProfileNotLineageAware;
            }
            if (currentHead == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            if (recorded.Head.CampaignId != currentHead.CampaignId)
            {
                failure = CampaignHeadFailure.DivergentCampaign;
                return CharacterRecordDecision.DivergentCampaign;
            }
            if (recorded.Head.Revision > currentHead.Revision)
            {
                failure = CampaignHeadFailure.Rewind;
                return CharacterRecordDecision.Rewind;
            }
            if (recorded.Head.Revision == currentHead.Revision &&
                !recorded.Head.Equals(currentHead))
            {
                failure = CampaignHeadFailure.SameRevisionConflict;
                return CharacterRecordDecision.SameRevisionConflict;
            }

            // Exact current-head custody needs no historical membership proof.
            // This is also the v1-compatible path: the retained record is bound
            // directly to the independently accepted current manifest.
            if (recorded.Head.Equals(currentHead))
            {
                if (hostRecord == null || hostRecord.SteamId != recorded.SteamId)
                {
                    failure = CampaignHeadFailure.MissingReference;
                    return CharacterRecordDecision.UnknownCharacter;
                }
                if (hostRecord.Revision != recorded.CharacterRevision ||
                    !DigestEquals(hostRecord.State, recorded))
                {
                    failure = CampaignHeadFailure.None;
                    return CharacterRecordDecision.SupersededByHostRecord;
                }
                return CharacterRecordDecision.Current;
            }

            if (ancestry == null ||
                !SameExactReference(recorded.Head, ancestry.SelectedReference) ||
                !SameExactReference(currentHead, ancestry.CurrentReference))
            {
                failure = CampaignHeadFailure.UnprovenAncestry;
                return CharacterRecordDecision.UnprovenAncestry;
            }

            if (hostRecord == null || hostRecord.SteamId != recorded.SteamId)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnknownCharacter;
            }
            if (hostRecord.Revision != recorded.CharacterRevision ||
                !DigestEquals(hostRecord.State, recorded))
            {
                failure = CampaignHeadFailure.None;
                return CharacterRecordDecision.SupersededByHostRecord;
            }
            return recorded.Head.Equals(currentHead)
                ? CharacterRecordDecision.Current
                : CharacterRecordDecision.CarryForward;
        }

        public static CharacterRecordDecision Decide(CharacterRecordLineage recorded,
            CampaignHeadReference currentHead, CampaignHeadChain chain,
            CheckpointCharacterReference hostRecord, out CampaignHeadFailure failure)
        {
            failure = CampaignHeadFailure.None;
            if (recorded == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.ProfileNotLineageAware;
            }

            CampaignHeadDecision ancestry = CampaignHeadChainPolicy.DecideAncestry(
                chain, recorded.Head, currentHead, out failure);
            switch (ancestry)
            {
                case CampaignHeadDecision.DivergentCampaign:
                    return CharacterRecordDecision.DivergentCampaign;
                case CampaignHeadDecision.Rewind:
                    return CharacterRecordDecision.Rewind;
                case CampaignHeadDecision.SameRevisionConflict:
                    return CharacterRecordDecision.SameRevisionConflict;
                case CampaignHeadDecision.UnprovenAncestry:
                    return CharacterRecordDecision.UnprovenAncestry;
            }

            if (hostRecord == null || hostRecord.SteamId != recorded.SteamId)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnknownCharacter;
            }

            if (hostRecord.Revision != recorded.CharacterRevision ||
                !DigestEquals(hostRecord.State, recorded))
            {
                failure = CampaignHeadFailure.None;
                return CharacterRecordDecision.SupersededByHostRecord;
            }

            return ancestry == CampaignHeadDecision.Current
                ? CharacterRecordDecision.Current
                : CharacterRecordDecision.CarryForward;
        }

        /// <summary>
        /// True when the verdict authorizes installing the local record. Kept as
        /// one predicate so no caller can widen the accepted set by accident.
        /// </summary>
        public static bool AllowsLocalInstall(CharacterRecordDecision decision)
        {
            return decision == CharacterRecordDecision.Current ||
                   decision == CharacterRecordDecision.CarryForward;
        }

        private static bool DigestEquals(CheckpointBlobReference state,
            CharacterRecordLineage recorded)
        {
            if (state == null) return false;
            byte[] host = state.GetHash();
            byte[] local = recorded.GetCharacterDigest();
            if (host.Length != local.Length) return false;
            for (int i = 0; i < host.Length; i++)
                if (host[i] != local[i]) return false;
            return true;
        }

        internal static bool SameExactReference(CampaignHeadReference head,
            CampaignRevisionReference checkpoint)
            => head != null && checkpoint != null &&
                head.CampaignId == checkpoint.CampaignId &&
                head.Revision == checkpoint.Revision &&
                string.Equals(head.DigestText, checkpoint.ManifestHashText,
                    StringComparison.Ordinal);

        internal static bool SameExactReference(CampaignRevisionReference left,
            CampaignRevisionReference right)
            => left != null && right != null && left.Equals(right);
    }

    /// <summary>
    /// Picks the recorded head a local character's retained records agree on.
    /// The records are the joiner's own files, so this establishes which
    /// revision the character was last captured at; it never establishes
    /// ancestry, which only a retained head chain can do. Records for different
    /// campaigns, or two records that claim the same revision with different
    /// digests, are refused instead of being resolved by list order.
    /// </summary>
    public static class CharacterRecordRecovery
    {
        public static bool TrySelectRecordedLineage(
            IList<CharacterRecordLineage> candidates, out CharacterRecordLineage recorded,
            out CampaignHeadFailure failure)
        {
            recorded = null;
            failure = CampaignHeadFailure.MissingReference;
            if (candidates == null || candidates.Count == 0)
                return false;

            CharacterRecordLineage best = null;
            var revisions = new Dictionary<ulong, CharacterRecordLineage>();
            for (int i = 0; i < candidates.Count; i++)
            {
                CharacterRecordLineage candidate = candidates[i];
                if (candidate == null) continue;
                if (best == null)
                {
                    best = candidate;
                }

                if (candidate.SteamId != best.SteamId)
                {
                    failure = CampaignHeadFailure.InvalidSteamId;
                    return false;
                }

                if (candidate.Head.CampaignId != best.Head.CampaignId)
                {
                    failure = CampaignHeadFailure.DivergentCampaign;
                    recorded = null;
                    return false;
                }
                if (revisions.TryGetValue(candidate.Head.Revision, out var previous))
                {
                    if (!candidate.Equals(previous))
                    {
                        failure = CampaignHeadFailure.SameRevisionConflict;
                        recorded = null;
                        return false;
                    }
                    continue;
                }
                revisions.Add(candidate.Head.Revision, candidate);
                if (candidate.Head.Revision > best.Head.Revision) best = candidate;
            }

            if (best == null)
                return false;
            recorded = best;
            failure = CampaignHeadFailure.None;
            return true;
        }
    }
}
