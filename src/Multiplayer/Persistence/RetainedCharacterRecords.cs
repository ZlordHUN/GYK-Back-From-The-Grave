using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The host's retained character records for one campaign: one exact
    /// reference per enrolled Steam-ID character, as of one committed head.
    ///
    /// A complete checkpoint must retain every character the campaign has ever
    /// enrolled. An active member presents the record it prepared for the new
    /// revision; an absent member's reference is carried verbatim. That set is
    /// what makes a returning character provable rather than guessed: the host
    /// holds the exact revision and content digest of the state the character left
    /// behind, so a record captured while it was away can be judged against it.
    ///
    /// This is custody and judgement, not publication. The retained set is derived
    /// from an already complete manifest through the same selection contract the
    /// writer uses, so a candidate that could not be committed cannot advance it,
    /// and it only ever advances from the head it belongs to. Nothing here creates
    /// a record: a character the host has never enrolled has no retained entry and
    /// its return is refused rather than fabricated.
    ///
    /// Grant obligations are deliberately **not** part of this type. They live in
    /// the campaign ledger and its separately recorded per-character receipts, so a
    /// lost, stale or absent character record can neither fabricate nor erase a
    /// pending grant; the retained set answers only what the host holds and whether
    /// the returning character may install its own record.
    /// </summary>
    public sealed class RetainedCharacterRecords
    {
        private readonly CampaignRevisionReference manifestReference;
        private readonly CheckpointCharacterReference[] characters;

        private RetainedCharacterRecords(CampaignRevisionReference manifestReference,
            CheckpointCharacterReference[] characters)
        {
            this.manifestReference = manifestReference;
            this.characters = characters;
        }

        /// <summary>
        /// The committed manifest this retained set was taken from. It is the
        /// continuity anchor: the set only advances from this exact revision.
        /// </summary>
        public CampaignRevisionReference ManifestReference => manifestReference;

        public int Count => characters.Length;

        /// <summary>The enrolled Steam IDs, ascending and detached.</summary>
        public ulong[] GetSteamIds()
        {
            var ids = new ulong[characters.Length];
            for (int i = 0; i < characters.Length; i++) ids[i] = characters[i].SteamId;
            return ids;
        }

        /// <summary>The retained references in canonical order, detached.</summary>
        public CheckpointCharacterReference[] GetReferences()
        {
            var references = new CheckpointCharacterReference[characters.Length];
            Array.Copy(characters, references, characters.Length);
            return references;
        }

        /// <summary>
        /// The host's last committed record for one enrolled character. False means
        /// this campaign has no retained record for that Steam ID.
        /// </summary>
        public bool TryGet(ulong steamId, out CheckpointCharacterReference reference)
        {
            reference = null;
            if (steamId == 0UL)
                return false;
            // The frozen set is ascending by Steam ID, so the lookup cannot depend
            // on how the caller ordered its input.
            int low = 0;
            int high = characters.Length - 1;
            while (low <= high)
            {
                int middle = low + ((high - low) >> 1);
                ulong candidate = characters[middle].SteamId;
                if (candidate == steamId)
                {
                    reference = characters[middle];
                    return true;
                }
                if (candidate < steamId) low = middle + 1;
                else high = middle - 1;
            }
            return false;
        }

        public bool Contains(ulong steamId)
        {
            return TryGet(steamId, out _);
        }

        /// <summary>
        /// Freezes one retained set: canonical ordering, bounded count, one nonzero
        /// Steam ID per character and no duplicates. The reference is validated by
        /// the checkpoint manifest's own character rules, so a shape the manifest
        /// would refuse cannot be retained either.
        /// </summary>
        public static bool TryCreate(CampaignRevisionReference manifestReference,
            IList<CheckpointCharacterReference> references,
            out RetainedCharacterRecords retained,
            out CheckpointManifestFailure failure)
        {
            retained = null;
            if (manifestReference == null)
            {
                failure = CheckpointManifestFailure.MissingManifest;
                return false;
            }
            if (!CheckpointManifest.TryFreezeCharacters(references, out var frozen,
                    out failure))
            {
                return false;
            }
            retained = new RetainedCharacterRecords(manifestReference, frozen);
            failure = CheckpointManifestFailure.None;
            return true;
        }

        /// <summary>
        /// Adopts the retained set of one complete manifest. This is the entry
        /// point for a freshly loaded campaign and for a host that took over from
        /// another process: the set is a function of the committed bytes, never of
        /// which machine committed them.
        /// </summary>
        public static bool TryFromManifest(CheckpointManifest manifest,
            out RetainedCharacterRecords retained,
            out CheckpointManifestFailure failure)
        {
            retained = null;
            if (manifest == null)
            {
                failure = CheckpointManifestFailure.MissingManifest;
                return false;
            }
            if (!CheckpointManifestCodec.TryGetReference(manifest, out var reference,
                    out failure))
            {
                return false;
            }

            var references = new CheckpointCharacterReference[manifest.CharacterCount];
            for (int i = 0; i < references.Length; i++)
                references[i] = manifest.GetCharacter(i);
            return TryCreate(reference, references, out retained, out failure);
        }

        /// <summary>
        /// The retained set for the next complete checkpoint. The candidate is
        /// validated against the exact parent, the frozen active roster and the
        /// prepared active records by the same selection contract the writer uses,
        /// and the parent must be the head this set belongs to: a retained set
        /// never advances from a revision it did not observe.
        /// </summary>
        public bool TryAdvance(CheckpointManifest candidate, CheckpointManifest parent,
            CampaignRevisionReference expectedParent, CampaignRevisionReference currentParent,
            IList<ulong> frozenActiveRoster,
            IList<CheckpointCharacterReference> preparedActiveRecords,
            out RetainedCharacterRecords next,
            out CheckpointManifestFailure failure)
        {
            next = null;
            if (parent == null ||
                !CheckpointManifestCodec.TryGetReference(parent, out var parentReference,
                    out failure))
            {
                failure = CheckpointManifestFailure.ParentMismatch;
                return false;
            }
            if (!parentReference.Equals(manifestReference))
            {
                failure = CheckpointManifestFailure.ParentMismatch;
                return false;
            }
            if (!CheckpointManifestSelection.TryValidate(candidate, parent, expectedParent,
                    currentParent, frozenActiveRoster, preparedActiveRecords, out failure))
            {
                return false;
            }
            return TryFromManifest(candidate, out next, out failure);
        }

        /// <summary>
        /// The host's answer for a character that left and has come back. The
        /// retained reference is the host's side of the proof: a record captured
        /// while the character was away is <see cref="CharacterRecordDecision.Current"/>
        /// or <see cref="CharacterRecordDecision.CarryForward"/> only when its own
        /// revision and content digest still match what the host holds, whatever
        /// head the campaign has advanced to meanwhile. A character this campaign
        /// has never enrolled is refused as
        /// <see cref="CharacterRecordDecision.UnknownCharacter"/>: there is no
        /// record to compare against, and none is invented.
        /// </summary>
        public CharacterRecordDecision DecideReturn(ulong steamId,
            CharacterRecordLineage recordedRecord, CampaignHeadReference currentHead,
            CampaignHeadChain chain, out CampaignHeadFailure failure)
        {
            failure = CampaignHeadFailure.None;
            if (!TryGet(steamId, out var retainedReference))
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnknownCharacter;
            }
            if (currentHead == null)
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            // This custody was derived from one exact complete manifest, not an
            // arbitrary native-save digest. Never present its old character rows
            // as evidence about a caller-supplied newer/different campaign head.
            if (currentHead.CampaignId != manifestReference.CampaignId ||
                currentHead.Revision != manifestReference.Revision ||
                !string.Equals(currentHead.DigestText, manifestReference.ManifestHashText,
                    StringComparison.Ordinal))
            {
                failure = CampaignHeadFailure.UnprovenAncestry;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            return CharacterRecordCarryForward.Decide(recordedRecord, currentHead, chain,
                retainedReference, out failure);
        }

        /// <summary>
        /// Decides a return against sealed Merkle ancestry from the persisted
        /// checkpoint history store. Both the proof's current end and the supplied
        /// current head must be the exact manifest that owns these retained rows.
        /// </summary>
        public CharacterRecordDecision DecideReturn(ulong steamId,
            CharacterRecordLineage recordedRecord, CampaignHeadReference currentHead,
            VerifiedCheckpointAncestry ancestry, out CampaignHeadFailure failure)
        {
            failure = CampaignHeadFailure.None;
            if (!TryGet(steamId, out CheckpointCharacterReference retainedReference))
            {
                failure = CampaignHeadFailure.MissingReference;
                return CharacterRecordDecision.UnknownCharacter;
            }
            if (currentHead == null ||
                !CharacterRecordCarryForward.SameExactReference(currentHead, manifestReference))
            {
                failure = CampaignHeadFailure.UnprovenAncestry;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            if (ancestry == null)
                return CharacterRecordCarryForward.Decide(recordedRecord, currentHead,
                    (VerifiedCheckpointAncestry)null, retainedReference, out failure);
            if (!CharacterRecordCarryForward.SameExactReference(currentHead,
                    ancestry.CurrentReference))
            {
                failure = CampaignHeadFailure.UnprovenAncestry;
                return CharacterRecordDecision.UnprovenAncestry;
            }
            return CharacterRecordCarryForward.Decide(recordedRecord, currentHead,
                ancestry, retainedReference, out failure);
        }
    }
}
