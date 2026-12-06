using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Deterministic, bounded, read-only rendering of one explicit retention plan.
    /// It performs no storage read, acquires no lease, repairs nothing and deletes
    /// nothing: every value is copied from the already-validated plan so an
    /// operator can inspect why a revision is retained before any cleanup route
    /// exists. The text form is diagnostic evidence, never cleanup authority.
    /// </summary>
    internal static class CheckpointRetentionReport
    {
        internal const int MaximumLines = 4096;
        internal const int MaximumDetailCharacters = 256;

        /// <summary>
        /// Renders a plan into stable, line-oriented text. The output is bounded;
        /// when the bound is reached the final line is
        /// <c>retention truncated=true</c> and the remaining evidence is omitted.
        /// A null plan is refused. Rendering cannot fail for a validated plan.
        /// </summary>
        internal static bool TryDescribe(CheckpointRetentionPlan plan, out string[] lines)
        {
            lines = null;
            if (plan == null) return false;
            var output = new List<string>(64);
            bool truncated = false;

            Append(output, "retention root=" + Sanitize(plan.RootPath), ref truncated);
            Append(output, "retention totals inspected=" +
                Text(plan.InspectedContainerCount) + " retained=" +
                Text(plan.RetainedContainerCount) + " deletable=" +
                Text(plan.DeletableContainerCount) + " unproven=" +
                Text(plan.UnprovenContainerCount) + " unreferenced=" +
                Text(plan.UnreferencedCampaignContainerCount) + " scheduled=" +
                Text(plan.ScheduledDeletionCount) + " deferred=" +
                Text(plan.DeferredDeletionCount) + " unverified=" +
                Text(plan.UnverifiedContainerCount) + " bytes=" +
                Text(plan.ScheduledByteLength) + " anchor=" +
                (plan.FloorAnchor == null ? "none" : "present") +
                " age=" + Text(plan.Policy.MaximumRetainedAgeMilliseconds) +
                " now=" + (plan.NowUtcAtPlan == default(DateTime) ? "off" :
                    plan.NowUtcAtPlan.ToString("o", CultureInfo.InvariantCulture)),
                ref truncated);

            for (int c = 0; c < plan.CampaignCount; c++)
            {
                CheckpointRetentionCampaign campaign = plan.GetCampaign(c);
                Append(output, "campaign " + campaign.CampaignIdText + " head=" +
                    Text(campaign.Head.Revision) + ":" + campaign.Head.ManifestHashText +
                    " floor=" + Text(campaign.RetainedFloor) + " retained=" +
                    Text(campaign.RetainedContainerCount) + " deletable=" +
                    Text(campaign.DeletableContainerCount) + " scheduled=" +
                    Text(campaign.ScheduledDeletionCount) + " unproven=" +
                    Text(campaign.UnprovenContainerCount), ref truncated);
                for (int i = 0; i < campaign.FloorCauseCount; i++)
                {
                    CheckpointRetentionFloorCause cause = campaign.GetFloorCause(i);
                    string line = "cause campaign=" + campaign.CampaignIdText +
                        " source=" + cause.Source + " revision=" + Text(cause.Revision);
                    if (cause.Detail.Length != 0)
                        line += " detail=" + Sanitize(cause.Detail);
                    Append(output, line, ref truncated);
                }
            }

            var pins = new List<CheckpointRetentionDependency>(plan.ManagedDependencyCount);
            for (int i = 0; i < plan.ManagedDependencyCount; i++)
                pins.Add(plan.GetManagedDependency(i));
            pins.Sort(CompareDependency);
            for (int i = 0; i < pins.Count; i++)
            {
                CheckpointRetentionDependency pin = pins[i];
                Append(output, "pin kind=" + pin.Kind + " campaign=" + pin.CampaignIdText +
                    " revision=" + Text(pin.Revision) + " hash=" +
                    pin.ManifestHashText, ref truncated);
            }

            CheckpointRetentionPlan.Candidate[] scheduled = plan.ScheduledDeletions;
            for (int i = 0; i < scheduled.Length; i++)
            {
                CheckpointRetentionPlan.Candidate candidate = scheduled[i];
                Append(output, "delete campaign=" + candidate.Reference.CampaignIdText +
                    " revision=" + Text(candidate.Reference.Revision) + " hash=" +
                    candidate.Reference.ManifestHashText + " bytes=" +
                    Text(candidate.ByteLength) + " name=" +
                    Sanitize(Path.GetFileName(candidate.Path)), ref truncated);
            }

            if (truncated) output.Add("retention truncated=true");
            lines = output.ToArray();
            return true;
        }

        private static void Append(List<string> output, string line, ref bool truncated)
        {
            if (output.Count >= MaximumLines - 1)
            {
                truncated = true;
                return;
            }
            output.Add(line);
        }

        private static string Text(long value) =>
            value.ToString(CultureInfo.InvariantCulture);

        private static string Text(ulong value) =>
            value.ToString(CultureInfo.InvariantCulture);

        private static string Text(int value) =>
            value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Keeps one line per record: control characters become spaces and the
        /// detail is bounded so a path or field name cannot inflate the report.
        /// </summary>
        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            int limit = value.Length < MaximumDetailCharacters
                ? value.Length
                : MaximumDetailCharacters;
            var builder = new StringBuilder(limit);
            for (int i = 0; i < limit; i++)
            {
                char character = value[i];
                builder.Append(char.IsControl(character) ? ' ' : character);
            }
            return builder.ToString();
        }

        private static int CompareDependency(CheckpointRetentionDependency left,
            CheckpointRetentionDependency right)
        {
            int comparison = ((int)left.Kind).CompareTo((int)right.Kind);
            if (comparison != 0) return comparison;
            comparison = string.CompareOrdinal(left.CampaignIdText, right.CampaignIdText);
            if (comparison != 0) return comparison;
            comparison = left.Revision.CompareTo(right.Revision);
            if (comparison != 0) return comparison;
            return string.CompareOrdinal(left.ManifestHashText, right.ManifestHashText);
        }
    }
}
