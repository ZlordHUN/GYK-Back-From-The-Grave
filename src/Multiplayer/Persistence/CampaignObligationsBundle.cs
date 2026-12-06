using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Canonical passive obligations component: the existing immutable v2
    /// personal grant-event semantics plus separately typed artifact and turn-in
    /// custody, and, once the story has held or used up a shared quest item, the
    /// campaign's <see cref="StoryQuestItemRecord"/> as a third, separately typed
    /// section. The three are exclusive classes: a personal reward is a grant
    /// event, a unique-custody artifact is custody, a shared quest item is a story
    /// item. A fourth section, the host's <see cref="CraftPayerCustodyLedger"/>,
    /// holds the materials a player paid for crafts that are still running at a
    /// shared workstation; it is a different class again (campaign state the host
    /// owes back to the payer, not a reward and not a unique item). A fifth section,
    /// the host's <see cref="CampaignRecords"/> (section <c>GKRS</c>), holds the host's
    /// removal records, death verdicts and clock watermark. It is content,
    /// not an admitted checkpoint or live authority.
    /// </summary>
    public sealed class CampaignObligationsBundle
    {
        private CampaignObligationsBundle(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifactCustody, StoryQuestItemRecord storyItems,
            CraftPayerCustodyLedger craftCustody, CampaignRecords records)
        {
            CampaignId = campaignId;
            GrantEvents = grantEvents;
            ArtifactCustody = artifactCustody;
            StoryItems = storyItems;
            CraftCustody = craftCustody;
            Records = records;
        }

        public Guid CampaignId { get; }
        public GrantEventLedger GrantEvents { get; }
        public ArtifactCustodyLedger ArtifactCustody { get; }

        /// <summary>
        /// What the story holds and has used up, scoped to the campaign. Empty until the first
        /// quest item changes hands in the story; an empty record leaves the encoded component
        /// byte-identical to one written before the record existed.
        /// </summary>
        public StoryQuestItemRecord StoryItems { get; }

        /// <summary>
        /// The materials the host holds for running crafts. Empty until the host first admits custody for a craft;
        /// an empty ledger leaves the encoded component byte-identical to one written before the section existed.
        /// </summary>
        public CraftPayerCustodyLedger CraftCustody { get; }

        /// <summary>
        /// The host's removal records, death verdicts and clock watermark. Empty until the host first writes one;
        /// an empty set leaves the encoded component byte-identical to one written before the section existed.
        /// </summary>
        public CampaignRecords Records { get; }

        public static bool TryCreate(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifactCustody,
            out CampaignObligationsBundle bundle,
            out CampaignObligationsFailure failure) =>
            TryCreate(campaignId, grantEvents, artifactCustody, null, null, out bundle, out failure);

        public static bool TryCreate(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifactCustody, StoryQuestItemRecord storyItems,
            out CampaignObligationsBundle bundle,
            out CampaignObligationsFailure failure) =>
            TryCreate(campaignId, grantEvents, artifactCustody, storyItems, null, out bundle, out failure);

        public static bool TryCreate(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifactCustody, StoryQuestItemRecord storyItems,
            CraftPayerCustodyLedger craftCustody,
            out CampaignObligationsBundle bundle,
            out CampaignObligationsFailure failure) =>
            TryCreate(campaignId, grantEvents, artifactCustody, storyItems, craftCustody, null,
                out bundle, out failure);

        public static bool TryCreate(Guid campaignId, GrantEventLedger grantEvents,
            ArtifactCustodyLedger artifactCustody, StoryQuestItemRecord storyItems,
            CraftPayerCustodyLedger craftCustody, CampaignRecords records,
            out CampaignObligationsBundle bundle,
            out CampaignObligationsFailure failure)
        {
            bundle = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (campaignId == Guid.Empty || grantEvents == null || artifactCustody == null ||
                grantEvents.CampaignId != campaignId || artifactCustody.CampaignId != campaignId)
                return false;
            if (storyItems == null) storyItems = StoryQuestItemRecord.Empty(campaignId);
            if (storyItems.CampaignId != campaignId) return false;
            if (craftCustody == null) craftCustody = CraftPayerCustodyLedger.CreateEmpty(campaignId);
            if (craftCustody.CampaignId != campaignId) return false;
            if (records == null) records = CampaignRecords.Empty(campaignId);
            if (records.CampaignId != campaignId) return false;
            if (!CampaignObligationsCodec.TryMeasureBundle(campaignId, grantEvents,
                    artifactCustody, storyItems, craftCustody, records, out int encodedLength, out failure)) return false;
            if (encodedLength > CampaignObligationsCodec.MaximumEncodedBytes)
            {
                failure = CampaignObligationsFailure.TooManyBytes;
                return false;
            }
            bundle = new CampaignObligationsBundle(campaignId, grantEvents, artifactCustody, storyItems,
                craftCustody, records);
            failure = CampaignObligationsFailure.None;
            return true;
        }

        /// <summary>
        /// Makes a passive fork copy from the explicitly selected source binding.
        /// Matching that source to a committed checkpoint is a later typed-reader
        /// responsibility; this method only preserves content and retargets the
        /// enclosing campaign metadata.
        /// </summary>
        public bool TryCreateForkCopy(CampaignRevisionReference selectedSource,
            CampaignLineage forkLineage, out CampaignObligationsBundle forkCopy,
            out CampaignObligationsFailure failure)
        {
            forkCopy = null;
            failure = CampaignObligationsFailure.InvalidContainer;
            if (selectedSource == null || forkLineage == null ||
                selectedSource.CampaignId != CampaignId ||
                forkLineage.Kind != CampaignLineageKind.Fork ||
                forkLineage.Revision != 1UL || forkLineage.CampaignId == CampaignId ||
                forkLineage.Parent == null || !forkLineage.Parent.Equals(selectedSource))
            {
                failure = CampaignObligationsFailure.InvalidIdentity;
                return false;
            }

            var events = new GrantEventRecord[GrantEvents.Count];
            for (int i = 0; i < events.Length; i++) events[i] = GrantEvents.GetEvent(i);
            if (!GrantEventLedger.TryCreate(forkLineage.CampaignId, events,
                    out GrantEventLedger forkEvents, out _))
            {
                failure = CampaignObligationsFailure.InvalidContainer;
                return false;
            }
            if (!ArtifactCustody.TryRetargetContainerCampaign(forkLineage.CampaignId,
                    out ArtifactCustodyLedger forkArtifacts, out failure)) return false;
            // A fork starts from the story as it stood: the quest items it holds travel with it. Its world also
            // holds the crafts that were running, so the materials the host holds for them travel too.
            return TryCreate(forkLineage.CampaignId, forkEvents, forkArtifacts,
                StoryItems.WithCampaign(forkLineage.CampaignId),
                CraftCustody.WithCampaign(forkLineage.CampaignId),
                Records.WithCampaign(forkLineage.CampaignId), out forkCopy, out failure);
        }
    }
}
