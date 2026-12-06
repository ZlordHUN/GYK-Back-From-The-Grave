using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One visible catalog selection and, when planning succeeded, the exact
    /// read-only retention plan for its store. A failed plan is recorded per
    /// selection instead of failing the whole review, so an operator can see
    /// which stores are reviewable and which evidence is unavailable.
    /// </summary>
    internal sealed class CheckpointCatalogRetentionReviewEntry
    {
        internal CheckpointCatalogRetentionReviewEntry(
            CheckpointCatalogRetentionPreviewEntry preview,
            CheckpointRetentionPlan plan,
            CheckpointRetentionFailure planFailure)
        {
            Preview = preview ?? throw new ArgumentNullException(nameof(preview));
            Plan = plan;
            PlanFailure = planFailure;
        }

        internal CheckpointCatalogRetentionPreviewEntry Preview { get; }
        internal CheckpointRetentionPlan Plan { get; }
        internal CheckpointRetentionFailure PlanFailure { get; }
        internal bool Planned => Plan != null;
        internal Guid CampaignId => Preview.CampaignId;
        internal Guid StoreId => Preview.StoreId;
        internal ulong SelectionGeneration => Preview.SelectionGeneration;
        internal CampaignRevisionReference Anchor => Preview.Anchor;
        internal CampaignRevisionReference Head => Preview.Head;
    }

    /// <summary>
    /// The read-only freshness of one reviewed selection. It never authorizes
    /// deletion; a stale or unavailable entry only tells an operator that the
    /// plan must be rebuilt before it can be shown as current.
    /// </summary>
    internal enum CheckpointCatalogRetentionReviewStatus
    {
        Unplanned,
        Current,
        Stale,
        Unavailable,
        BudgetExceeded
    }

    /// <summary>
    /// Read-only review of every visible campaign selection in one managed
    /// catalog. It composes the existing dependency inventory, preview and
    /// anchor-pinned selected-store planning path; it creates no deletion
    /// authority, repairs nothing and deletes nothing. A per-selection planning
    /// refusal is reported on that entry and never hides the other selections.
    /// </summary>
    internal sealed class CheckpointCatalogRetentionReview
    {
        internal const int MaximumDescriptionLines = 8192;

        private readonly CheckpointCatalogRetentionPreview preview;
        private readonly CheckpointCatalogRetentionReviewEntry[] entries;
        private readonly CheckpointRetentionPolicy policy;
        private readonly ICheckpointPublicationFiles files;

        private CheckpointCatalogRetentionReview(
            CheckpointCatalogRetentionPreview ownedPreview,
            CheckpointCatalogRetentionReviewEntry[] ownedEntries,
            CheckpointRetentionPolicy ownedPolicy,
            ICheckpointPublicationFiles ownedFiles)
        {
            preview = ownedPreview;
            entries = ownedEntries;
            policy = ownedPolicy;
            files = ownedFiles;
        }

        internal string CatalogRoot => preview.CatalogRoot;
        internal int Count => entries.Length;
        internal CheckpointCatalogRetentionReviewEntry GetEntry(int index) =>
            entries[index];

        /// <summary>
        /// Rechecks one reviewed selection under catalog-before-store ordering and
        /// reports whether its plan is still current. An unplanned entry is never
        /// revalidated; a plan-stale result is reported as stale and any other
        /// refusal as unavailable. Nothing is deleted.
        /// </summary>
        internal CheckpointCatalogRetentionReviewStatus Revalidate(int index)
        {
            var clock = Stopwatch.StartNew();
            return Revalidate(index, () => clock.ElapsedMilliseconds);
        }

        internal CheckpointCatalogRetentionReviewStatus Revalidate(int index,
            Func<long> elapsedMilliseconds)
        {
            if (index < 0 || index >= entries.Length)
                return CheckpointCatalogRetentionReviewStatus.Unavailable;
            CheckpointCatalogRetentionReviewEntry entry = entries[index];
            if (!entry.Planned)
                return CheckpointCatalogRetentionReviewStatus.Unplanned;
            if (CheckpointRetention.TryRevalidateSelectedStore(entry.Plan,
                    elapsedMilliseconds, out CheckpointRetentionFailure failure))
                return CheckpointCatalogRetentionReviewStatus.Current;
            if (failure == CheckpointRetentionFailure.BudgetExceeded)
                return CheckpointCatalogRetentionReviewStatus.BudgetExceeded;
            return failure == CheckpointRetentionFailure.PlanStale
                ? CheckpointCatalogRetentionReviewStatus.Stale
                : CheckpointCatalogRetentionReviewStatus.Unavailable;
        }

        /// <summary>
        /// Rechecks every reviewed selection in catalog order. The result has one
        /// status per entry and performs no deletion.
        /// </summary>
        internal CheckpointCatalogRetentionReviewStatus[] RevalidateAll()
        {
            var clock = Stopwatch.StartNew();
            return RevalidateAll(() => clock.ElapsedMilliseconds);
        }

        internal CheckpointCatalogRetentionReviewStatus[] RevalidateAll(
            Func<long> elapsedMilliseconds)
        {
            var statuses = new CheckpointCatalogRetentionReviewStatus[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                if (!CheckpointRetention.IsPlanTimeWithinBudget(policy,
                        elapsedMilliseconds))
                {
                    for (int remaining = i; remaining < entries.Length; remaining++)
                        statuses[remaining] = entries[remaining].Planned
                            ? CheckpointCatalogRetentionReviewStatus.BudgetExceeded
                            : CheckpointCatalogRetentionReviewStatus.Unplanned;
                    break;
                }
                statuses[i] = Revalidate(i, elapsedMilliseconds);
            }
            return statuses;
        }

        /// <summary>
        /// Renders one revalidation status per reviewed selection with a totals
        /// line. A null or mismatched status list is refused with an empty result
        /// rather than guessing. The output is bounded like <see cref="Describe"/>.
        /// </summary>
        internal string[] DescribeRevalidation(
            CheckpointCatalogRetentionReviewStatus[] statuses)
        {
            if (statuses == null || statuses.Length != entries.Length)
                return new string[0];
            int current = 0;
            int stale = 0;
            int unplanned = 0;
            int unavailable = 0;
            var lines = new List<string>(entries.Length + 1);
            for (int i = 0; i < entries.Length; i++)
            {
                CheckpointCatalogRetentionReviewStatus status = statuses[i];
                switch (status)
                {
                    case CheckpointCatalogRetentionReviewStatus.Current: current++; break;
                    case CheckpointCatalogRetentionReviewStatus.Stale: stale++; break;
                    case CheckpointCatalogRetentionReviewStatus.Unplanned: unplanned++; break;
                    case CheckpointCatalogRetentionReviewStatus.BudgetExceeded: unavailable++; break;
                    default: unavailable++; break;
                }
                lines.Add("revalidation campaign=" +
                    entries[i].Preview.CampaignIdText + " status=" + status +
                    " anchor=" + Text(entries[i].Anchor.Revision) + " head=" +
                    Text(entries[i].Head.Revision));
            }
            bool truncated = false;
            var output = new List<string>(lines.Count + 1);
            Append(output, "revalidation totals current=" + Text(current) +
                " stale=" + Text(stale) + " unplanned=" + Text(unplanned) +
                " unavailable=" + Text(unavailable), ref truncated);
            for (int i = 0; i < lines.Count; i++)
                Append(output, lines[i], ref truncated);
            if (truncated) output.Add("retention-review truncated=true");
            return output.ToArray();
        }

        /// <summary>
        /// Rebuilds the whole review read-only from the same catalog root, policy
        /// and file adapter. This is how an operator follows a stale or unplanned
        /// result: it repairs nothing and deletes nothing.
        /// </summary>
        internal bool TryRefresh(out CheckpointCatalogRetentionReview review,
            out CheckpointCatalogDependencyFailure failure)
            => TryBuild(CatalogRoot, policy, files, out review, out failure);

        internal static bool TryBuild(string catalogRoot, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files,
            out CheckpointCatalogRetentionReview review,
            out CheckpointCatalogDependencyFailure failure)
        {
            var clock = Stopwatch.StartNew();
            return TryBuild(catalogRoot, policy, files,
                () => clock.ElapsedMilliseconds, out review, out failure);
        }

        internal static bool TryBuild(string catalogRoot, CheckpointRetentionPolicy policy,
            ICheckpointPublicationFiles files, Func<long> elapsedMilliseconds,
            out CheckpointCatalogRetentionReview review,
            out CheckpointCatalogDependencyFailure failure)
        {
            review = null;
            failure = CheckpointCatalogDependencyFailure.InvalidPolicy;
            if (policy == null || files == null) return false;
            if (!CheckpointCatalogRetentionPreview.TryBuild(catalogRoot, policy, files,
                    elapsedMilliseconds,
                    out CheckpointCatalogRetentionPreview preview,
                    out failure)) return false;

            var values =
                new CheckpointCatalogRetentionReviewEntry[preview.Count];
            for (int i = 0; i < preview.Count; i++)
            {
                preview.TryPlanEntry(i, policy, files, elapsedMilliseconds,
                    out CheckpointRetentionPlan plan,
                    out CheckpointRetentionFailure planFailure);
                values[i] = new CheckpointCatalogRetentionReviewEntry(
                    preview.GetEntry(i), plan, planFailure);
            }
            review = new CheckpointCatalogRetentionReview(preview, values, policy, files);
            failure = CheckpointCatalogDependencyFailure.None;
            return true;
        }

        /// <summary>
        /// Renders the review into stable line-oriented text. Each planned
        /// selection embeds the bounded plan report; an unplanned selection
        /// renders its exact refusal. The total description is bounded; when the
        /// bound is reached the final line is
        /// <c>retention-review truncated=true</c>.
        /// </summary>
        internal string[] Describe()
        {
            var lines = new List<string>(32);
            bool truncated = false;
            Append(lines, "retention-review selections=" +
                Text(entries.Length), ref truncated);
            for (int i = 0; i < entries.Length; i++)
            {
                CheckpointCatalogRetentionReviewEntry entry = entries[i];
                Append(lines, "review campaign=" + entry.Preview.CampaignIdText +
                    " store=" + entry.Preview.StoreId.ToString("N") +
                    " generation=" + Text(entry.Preview.SelectionGeneration) +
                    " anchor=" + Text(entry.Anchor.Revision) + " head=" +
                    Text(entry.Head.Revision) + " status=" +
                    (entry.Planned ? "planned" : "refused"), ref truncated);
                if (!entry.Planned)
                {
                    Append(lines, "review-refusal campaign=" +
                        entry.Preview.CampaignIdText + " code=" +
                        entry.PlanFailure, ref truncated);
                    continue;
                }
                if (!CheckpointRetentionReport.TryDescribe(entry.Plan,
                        out string[] planLines)) continue;
                for (int l = 0; l < planLines.Length; l++)
                    Append(lines, planLines[l], ref truncated);
            }
            if (truncated) lines.Add("retention-review truncated=true");
            return lines.ToArray();
        }

        private static void Append(List<string> lines, string line, ref bool truncated)
        {
            if (lines.Count >= MaximumDescriptionLines - 1)
            {
                truncated = true;
                return;
            }
            lines.Add(line);
        }

        private static string Text(int value) =>
            value.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static string Text(ulong value) =>
            value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
