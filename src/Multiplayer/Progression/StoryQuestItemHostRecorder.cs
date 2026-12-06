using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum StoryQuestItemEvidenceKind : byte
    {
        NativeHostProducer = 1,
        SettledRemoteAcquisition = 2
    }

    /// <summary>What the host decided about one story-item report or one observation of its own game.</summary>
    internal enum StoryQuestItemVerdict : byte
    {
        None = 0,

        /// <summary>The record changed: the story now holds the item, or has used it up.</summary>
        Recorded = 1,

        /// <summary>The record already said so; nothing changed. A member that sees this stops retrying.</summary>
        AlreadyRecorded = 2,

        /// <summary>The frame is not a report, or its sender is not a current admitted member speaking for itself.</summary>
        NotAdmitted = 10,

        /// <summary>The frame names another lobby, host or session epoch than the host's.</summary>
        WrongSession = 11,

        /// <summary>The frame names another campaign than the one the host runs.</summary>
        WrongCampaign = 12,

        /// <summary>A report no later than the sender's last processed one: a copy, a late retry or a replay.</summary>
        StaleSequence = 13,

        /// <summary>The item is not one of the reviewed record items.</summary>
        NotRecordItem = 14,

        /// <summary>The sender's report has no host-owned producer or settlement evidence.</summary>
        UnverifiedProducer = 15,

        /// <summary>Consumed for an item the story does not hold.</summary>
        Implausible = 16,

        /// <summary>The record is full or its revision is exhausted.</summary>
        RecordFull = 17
    }

    /// <summary>
    /// A native or settlement observation captured by the host while its exact actor, session, world,
    /// campaign and host binding were current. Member wire reports cannot construct or carry this proof.
    /// </summary>
    internal sealed class StoryQuestItemHostEvidence
    {
        internal StoryQuestItemHostEvidence(object origin, ulong actorSteamId, ulong lobbyId,
            ulong hostSteamId, ulong sessionEpoch, ulong worldGenerationId, Guid campaignId,
            string itemId, StoryQuestItemTransition transition, StoryQuestItemEvidenceKind kind,
            bool sourceVerified, Item owner = null, Item target = null)
        {
            Origin = origin;
            ActorSteamId = actorSteamId;
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            CampaignId = campaignId;
            ItemId = itemId;
            Transition = transition;
            Kind = kind;
            SourceVerified = sourceVerified;
            Owner = owner;
            Target = target;
        }

        internal object Origin { get; }
        internal ulong ActorSteamId { get; }
        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal ulong WorldGenerationId { get; }
        internal Guid CampaignId { get; }
        internal string ItemId { get; }
        internal StoryQuestItemTransition Transition { get; }
        internal StoryQuestItemEvidenceKind Kind { get; }
        internal bool SourceVerified { get; }
        internal Item Owner { get; }
        internal Item Target { get; }

        internal bool IsValid => Origin != null && ActorSteamId != 0UL && LobbyId != 0UL &&
            HostSteamId != 0UL && SessionEpoch != 0UL && WorldGenerationId != 0UL &&
            StoryQuestItemRecord.IsValidItemId(ItemId) && SourceVerified &&
            (Transition == StoryQuestItemTransition.Acquired || Transition == StoryQuestItemTransition.Consumed) &&
            ((Kind == StoryQuestItemEvidenceKind.NativeHostProducer && ActorSteamId == HostSteamId && Owner != null) ||
             (Kind == StoryQuestItemEvidenceKind.SettledRemoteAcquisition && ActorSteamId != HostSteamId &&
              Transition == StoryQuestItemTransition.Acquired));

        internal bool MatchesSession(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch, Guid campaignId) =>
            LobbyId == lobbyId && HostSteamId == hostSteamId && SessionEpoch == sessionEpoch &&
            CampaignId == campaignId;
    }

    /// <summary>
    /// The host's judge of the story-item record: the one place where a report or an observation of the
    /// host's own game becomes a change of campaign state. It knows the session it runs (lobby, host,
    /// epoch), the campaign, the live <see cref="StoryQuestItemRecord"/> and, for each sender, the last
    /// report sequence it processed, which doubles as the acknowledgement the host returns. It knows
    /// nothing of the transport: the caller resolves whether the sender is a current admitted member and
    /// hands that in as a fact, so every refusal here is reachable from a test with a forged frame.
    /// <para>
    /// Member reports carry no proof of the native producer or settlement that changed inventory, so
    /// they are acknowledged but never mutate shared campaign state. Host-owned observations use the
    /// evidence-bearing path. A report that passes the identity and sequence steps advances its cursor
    /// whether it is accepted or refused, so a retry of a refused report is ignored rather than judged again.
    /// </para>
    /// </summary>
    internal sealed class StoryQuestItemHostRecorder
    {
        internal const int MaximumSenders = 16;

        private readonly ulong lobbyId;
        private readonly ulong hostSteamId;
        private readonly ulong sessionEpoch;
        private readonly Dictionary<ulong, ulong> lastSequence = new Dictionary<ulong, ulong>();
        private StoryQuestItemRecord current;

        internal StoryQuestItemHostRecorder(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            StoryQuestItemRecord seed)
        {
            this.lobbyId = lobbyId;
            this.hostSteamId = hostSteamId;
            this.sessionEpoch = sessionEpoch;
            current = seed ?? StoryQuestItemRecord.Empty(Guid.Empty);
        }

        /// <summary>The record as it stands; an immutable value.</summary>
        internal StoryQuestItemRecord Current => current;

        internal Guid CampaignId => current.CampaignId;
        internal ulong HostSteamId => hostSteamId;

        /// <summary>
        /// The sequence of the sender's last report this host processed (accepted or refused), which the
        /// host returns in its record frames so the sender can stop retrying.
        /// </summary>
        internal ulong AcknowledgedSequence(ulong senderSteamId) =>
            lastSequence.TryGetValue(senderSteamId, out ulong sequence) ? sequence : 0UL;

        internal StoryQuestItemVerdict Judge(ulong senderSteamId, bool senderAdmitted, StoryQuestItemMessage report)
        {
            if (report == null || report.Kind != StoryQuestItemMessageKind.Report || !report.IsValid ||
                !senderAdmitted || senderSteamId == 0UL || senderSteamId == hostSteamId ||
                report.ActorSteamId != senderSteamId)
                return StoryQuestItemVerdict.NotAdmitted;
            if (!report.MatchesSession(lobbyId, hostSteamId, sessionEpoch)) return StoryQuestItemVerdict.WrongSession;

            lastSequence.TryGetValue(senderSteamId, out ulong last);
            if (report.Sequence <= last) return StoryQuestItemVerdict.StaleSequence;
            if (last == 0UL && lastSequence.Count >= MaximumSenders) return StoryQuestItemVerdict.NotAdmitted;
            lastSequence[senderSteamId] = report.Sequence;

            if (report.CampaignId != current.CampaignId) return StoryQuestItemVerdict.WrongCampaign;
            if (!StoryQuestItemPolicy.IsRecordItem(report.ItemId)) return StoryQuestItemVerdict.NotRecordItem;

            return StoryQuestItemVerdict.UnverifiedProducer;
        }

        /// <summary>Applies a host-owned observation after its exact binding is revalidated by the runtime.</summary>
        internal StoryQuestItemVerdict RecordHostObservation(StoryQuestItemHostEvidence evidence)
        {
            if (evidence == null || !evidence.IsValid ||
                !evidence.MatchesSession(lobbyId, hostSteamId, sessionEpoch, current.CampaignId))
                return StoryQuestItemVerdict.NotAdmitted;
            return Apply(evidence.ItemId, evidence.Transition);
        }

        private StoryQuestItemVerdict Apply(string itemId, StoryQuestItemTransition transition)
        {
            if (!StoryQuestItemPolicy.IsRecordItem(itemId)) return StoryQuestItemVerdict.NotRecordItem;
            switch (current.TryApply(itemId, transition, out StoryQuestItemRecord next))
            {
                case StoryQuestItemMove.Recorded:
                    current = next;
                    return StoryQuestItemVerdict.Recorded;
                case StoryQuestItemMove.AlreadyRecorded:
                    return StoryQuestItemVerdict.AlreadyRecorded;
                case StoryQuestItemMove.Implausible:
                    return StoryQuestItemVerdict.Implausible;
                case StoryQuestItemMove.RecordFull:
                    return StoryQuestItemVerdict.RecordFull;
                default:
                    return StoryQuestItemVerdict.NotRecordItem;
            }
        }
    }
}
