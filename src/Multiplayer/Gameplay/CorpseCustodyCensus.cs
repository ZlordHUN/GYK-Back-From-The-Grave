using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Gameplay
{
    /// <summary>
    /// Where one body-like observation sits. The native reader maps game state
    /// to these kinds; this file never touches game objects.
    /// </summary>
    internal enum CorpseCustodyKind
    {
        Carried,
        Stored,
        Ground,
        PendingCremation,
        BuriedInGrave,
        Zombie,
        OfflineClientProfile,
        InactiveSimplifiedObject,
        UnknownDlcCustody
    }

    /// <summary>
    /// One observation from the native reader. BodyItemPresent is true when the
    /// observed holder carries a body item. IsWorkerBody marks a worker's body,
    /// which the morgue count excludes.
    /// </summary>
    internal sealed class CorpseCustodyObservation
    {
        internal CorpseCustodyObservation(
            CorpseCustodyKind kind,
            bool bodyItemPresent,
            bool isWorkerBody)
        {
            Kind = kind;
            BodyItemPresent = bodyItemPresent;
            IsWorkerBody = isWorkerBody;
        }

        internal CorpseCustodyKind Kind { get; }
        internal bool BodyItemPresent { get; }
        internal bool IsWorkerBody { get; }
    }

    /// <summary>
    /// Native read seam. Production implements it against game state; tests use
    /// doubles. An implementation must only read.
    /// </summary>
    internal interface ICorpseCustodyReader
    {
        bool TryReadObservations(
            out IReadOnlyList<CorpseCustodyObservation> observations,
            out string error);
    }

    /// <summary>
    /// Result of one census. The count is available only through TryGetCount,
    /// and only when the census is known. An unknown census has no count, so an
    /// unsafe case can never be read back as zero.
    /// </summary>
    internal sealed class CorpseCensusResult
    {
        private readonly int count;

        private CorpseCensusResult(bool known, int count, string reason)
        {
            IsKnown = known;
            this.count = known ? count : 0;
            Reason = reason ?? string.Empty;
        }

        internal bool IsKnown { get; }
        internal string Reason { get; }

        internal bool TryGetCount(out int value)
        {
            value = IsKnown ? count : 0;
            return IsKnown;
        }

        internal static CorpseCensusResult Known(int count)
        {
            return new CorpseCensusResult(true, count, string.Empty);
        }

        internal static CorpseCensusResult Unknown(string reason)
        {
            return new CorpseCensusResult(false, 0, reason);
        }
    }

    /// <summary>
    /// Read-only classifier for corpse custody. It counts unburied, nonworker
    /// bodies. It reports unknown for any case it cannot count safely. It never
    /// writes a counter, an item, or a save.
    /// </summary>
    internal static class CorpseCustodyCensus
    {
        internal const int MaximumCount = 1000000;

        internal static CorpseCensusResult Run(ICorpseCustodyReader reader)
        {
            if (reader == null)
                return CorpseCensusResult.Unknown("No custody reader is available.");

            IReadOnlyList<CorpseCustodyObservation> observations;
            string error;
            try
            {
                if (!reader.TryReadObservations(out observations, out error))
                    return CorpseCensusResult.Unknown(
                        string.IsNullOrEmpty(error)
                            ? "The custody read failed."
                            : error);
            }
            catch (Exception)
            {
                return CorpseCensusResult.Unknown(
                    "The custody read threw; the census is unknown.");
            }

            return Classify(observations);
        }

        internal static CorpseCensusResult Classify(
            IReadOnlyList<CorpseCustodyObservation> observations)
        {
            if (observations == null)
                return CorpseCensusResult.Unknown("The custody observations are missing.");

            int count = 0;
            string firstUnknown = null;
            for (int i = 0; i < observations.Count; i++)
            {
                CorpseCustodyObservation observation = observations[i];
                string unknown = ClassifyOne(observation, ref count);
                if (unknown != null && firstUnknown == null)
                    firstUnknown = unknown;
            }

            if (firstUnknown != null)
                return CorpseCensusResult.Unknown(firstUnknown);
            if (count > MaximumCount)
                return CorpseCensusResult.Unknown(
                    "The census exceeds the registered morgue count domain.");
            return CorpseCensusResult.Known(count);
        }

        /// <summary>
        /// Adds one counted body to count. Returns a reason when the observation
        /// is unknown, or null when it was classified (counted or excluded).
        /// </summary>
        private static string ClassifyOne(CorpseCustodyObservation observation, ref int count)
        {
            if (observation == null)
                return "A custody observation is missing.";

            switch (observation.Kind)
            {
                case CorpseCustodyKind.BuriedInGrave:
                case CorpseCustodyKind.Zombie:
                    // Buried and zombie bodies are excluded from the count.
                    return null;

                case CorpseCustodyKind.OfflineClientProfile:
                    return "An offline client profile can hold bodies the host cannot read.";

                case CorpseCustodyKind.InactiveSimplifiedObject:
                    return "An inactive simplified world object can hold a body the host cannot read.";

                case CorpseCustodyKind.UnknownDlcCustody:
                    return "A body is in DLC custody this census does not recognize.";

                case CorpseCustodyKind.PendingCremation:
                    if (!observation.BodyItemPresent)
                        return "A body is pending cremation with no carried body item.";
                    break;

                case CorpseCustodyKind.Carried:
                case CorpseCustodyKind.Stored:
                case CorpseCustodyKind.Ground:
                    break;

                default:
                    return "A custody observation has an unrecognized kind.";
            }

            if (!observation.BodyItemPresent || observation.IsWorkerBody)
                return null;

            count++;
            return null;
        }
    }
}
