using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// How one "Save as new campaign" ended, in the only terms the host's save entry needs: whether
    /// a new campaign exists, and what the host is to be told. The original campaign is never
    /// part of any answer: no answer changes it.
    /// </summary>
    internal enum NewCampaignForkKind : byte
    {
        /// <summary>The route did not try (it is off, or there is no route).</summary>
        NotAttempted = 0,

        /// <summary>The new campaign is published, selected and has its own save slot.</summary>
        Created = 1,

        /// <summary>
        /// Nothing was committed by this call (the request was refused, was busy, or stopped
        /// before the new campaign's head moved). Nothing of the new campaign exists.
        /// </summary>
        NotCreated = 2,

        /// <summary>
        /// The new campaign's head committed but its save slot is not finished. It is finished
        /// by asking again; no second campaign is made by that.
        /// </summary>
        CreatedSlotOwed = 3,

        /// <summary>
        /// The publish may have committed: its journal is on disk. Only a restart of the game
        /// recovers it.
        /// </summary>
        CommitUncertain = 4
    }

    /// <summary>One "Save as new campaign" answer: its kind, the new campaign's short name and one bounded plain line.</summary>
    internal sealed class NewCampaignForkAnswer
    {
        internal const int MaximumMessageCharacters = 200;

        private NewCampaignForkAnswer(NewCampaignForkKind kind, string campaignName,
            string slotName, string message)
        {
            Kind = kind;
            CampaignName = campaignName ?? string.Empty;
            SlotName = slotName ?? string.Empty;
            Message = Bound(message);
        }

        internal NewCampaignForkKind Kind { get; }

        /// <summary>The new campaign's short name; empty when no campaign was named.</summary>
        internal string CampaignName { get; }

        /// <summary>The new campaign's own save slot; empty until it is written.</summary>
        internal string SlotName { get; }

        /// <summary>
        /// Why the new campaign was not made, or what is owed after its head committed. Plain
        /// words, never payload content; empty for <see cref="NewCampaignForkKind.Created"/>
        /// and <see cref="NewCampaignForkKind.NotAttempted"/>.
        /// </summary>
        internal string Message { get; }

        internal static NewCampaignForkAnswer NotAttempted { get; } =
            new NewCampaignForkAnswer(NewCampaignForkKind.NotAttempted, null, null, null);

        internal static NewCampaignForkAnswer Created(string campaignName, string slotName)
            => new NewCampaignForkAnswer(NewCampaignForkKind.Created, campaignName, slotName, null);

        internal static NewCampaignForkAnswer NotCreated(string reason)
            => new NewCampaignForkAnswer(NewCampaignForkKind.NotCreated, null, null, reason);

        internal static NewCampaignForkAnswer CreatedSlotOwed(string campaignName, string reason)
            => new NewCampaignForkAnswer(NewCampaignForkKind.CreatedSlotOwed, campaignName, null,
                reason);

        internal static NewCampaignForkAnswer CommitUncertain(string reason)
            => new NewCampaignForkAnswer(NewCampaignForkKind.CommitUncertain, null, null, reason);

        private static string Bound(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            char[] clean = new char[Math.Min(text.Length, MaximumMessageCharacters)];
            for (int i = 0; i < clean.Length; i++)
                clean[i] = char.IsControl(text[i]) ? ' ' : text[i];
            return new string(clean);
        }
    }
}
