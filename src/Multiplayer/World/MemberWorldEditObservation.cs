using System;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A member's destroy or replacement of a world object is applied on the
    /// host and passed on as before: by the product decision of 2026-10-28 it
    /// is observed first, not refused. This decides what the host notes. It
    /// takes the reach facts the host-executed interaction takes (the member's
    /// avatar and the target as the host sees them; the zone first, then the
    /// interaction range) and gives one fixed-format line for an edit outside
    /// them. It is pure, so the portable suites run it.
    /// </summary>
    internal static class MemberWorldEditObservation
    {
        /// <summary>Lines the host writes per sync session, destroys and replacements together.</summary>
        internal const int MaxObservationsPerSession = 32;

        /// <summary>The longest kind or zone name a line carries.</summary>
        internal const int MaxNameLength = 64;

        internal const string Destroy = "destroy";
        internal const string Replacement = "replacement";

        /// <summary>The one line written when a session's budget runs out.</summary>
        internal const string BudgetSpent =
            "Observation budget spent: no more member edits are noted this sync session";

        /// <summary>
        /// The line for an edit outside the member's reach, or null when the
        /// edit is within it. The kind and zone are the host's own names for
        /// the target; the distance is in world units, or "unknown" when the
        /// host could not place both.
        /// </summary>
        internal static string Describe(
            string edit,
            ulong senderSteamId,
            InteractionAdmissionFacts facts,
            string targetKind,
            string targetZone)
        {
            InteractionAdmissionDecision reach =
                InteractionAdmissionPolicy.EvaluateReach(facts);
            if (reach == InteractionAdmissionDecision.Admit)
                return null;

            return "Observed a member's " + Name(edit) + " outside its reach (" +
                InteractionAdmissionPolicy.GetDiagnosticCode(reach) + "): sender " +
                senderSteamId.ToString(CultureInfo.InvariantCulture) +
                ", target " + Name(targetKind) + " in zone " + Name(targetZone) +
                ", distance " + Distance(facts) + "; applied, not enforced";
        }

        /// <summary>
        /// The planar distance between the member's avatar and the target, or
        /// "unknown" when the host could not place both or a coordinate is not
        /// finite.
        /// </summary>
        internal static string Distance(InteractionAdmissionFacts facts)
        {
            if (!facts.Located ||
                !IsFinite(facts.ActorX) || !IsFinite(facts.ActorY) ||
                !IsFinite(facts.TargetX) || !IsFinite(facts.TargetY))
            {
                return "unknown";
            }

            // Widened first, so two far-apart finite positions stay finite.
            double deltaX = (double)facts.ActorX - facts.TargetX;
            double deltaY = (double)facts.ActorY - facts.TargetY;
            return Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY))
                .ToString("F1", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Counts one more line against a session's budget, or returns false,
        /// counting nothing, once the budget is spent.
        /// </summary>
        internal static bool TryTake(ref int written)
        {
            if (IsSpent(written))
                return false;
            written++;
            return true;
        }

        /// <summary>
        /// Whether a session's budget is spent, so the host need not even look
        /// at further edits; a corrupt counter counts as spent.
        /// </summary>
        internal static bool IsSpent(int written)
        {
            return written < 0 || written >= MaxObservationsPerSession;
        }

        // A name as one bounded run of printable ASCII, so a line stays one
        // line whatever the name holds.
        private static string Name(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "none";

            int length = Math.Min(value.Length, MaxNameLength);
            var builder = new StringBuilder(length + 3);
            for (int i = 0; i < length; i++)
            {
                char c = value[i];
                builder.Append(c >= '!' && c <= '~' ? c : '?');
            }
            if (value.Length > MaxNameLength)
                builder.Append("...");
            return builder.ToString();
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
