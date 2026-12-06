using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The outcome of a read-only retention review query. <see cref="NoCatalog"/>
    /// is a successful read of an absent managed catalog, not a storage failure.
    /// </summary>
    internal enum CheckpointRetentionOperatorQueryStatus
    {
        Ready,
        NoCatalog,
        InvalidInput,
        CatalogUnavailable,
        ReviewUnavailable
    }

    /// <summary>
    /// One bounded, read-only operator query over the managed checkpoint catalog
    /// for the current native save folder. It resolves the catalog root, composes
    /// the existing dependency inventory, preview and selected-store planning into
    /// <see cref="CheckpointCatalogRetentionReview"/>, and renders the existing
    /// plan report plus one revalidation pass.
    ///
    /// It never calls <see cref="CheckpointRetention.TryApply"/>, never schedules
    /// a deletion, repairs nothing and creates no retention authority. Managed
    /// catalog-store cleanup stays refused after this query.
    /// </summary>
    internal sealed class CheckpointRetentionOperatorQuery
    {
        internal const int DefaultResponseLines = 24;
        internal const int MaximumResponseLines = 120;

        private readonly CheckpointCatalogRetentionReview review;
        private readonly Func<long> elapsedMilliseconds;

        private CheckpointRetentionOperatorQuery(
            CheckpointCatalogRetentionReview ownedReview,
            Func<long> ownedElapsedMilliseconds)
        {
            review = ownedReview;
            elapsedMilliseconds = ownedElapsedMilliseconds;
        }

        /// <summary>
        /// True when the query opened a real catalog. A <see cref="NoCatalog"/>
        /// result answers false because there was nothing to review.
        /// </summary>
        internal bool HasCatalog => review != null;

        internal int SelectionCount => review == null ? 0 : review.Count;

        /// <summary>
        /// Resolves the one managed catalog under the platform native save folder.
        /// The folder itself must already exist; this call never creates storage.
        /// </summary>
        internal static bool TryRunFromNativeSaveFolder(string nativeSaveFolder,
            CheckpointRetentionPolicy policy, ICheckpointPublicationFiles files,
            out CheckpointRetentionOperatorQuery query,
            out CheckpointRetentionOperatorQueryStatus status,
            out CheckpointCatalogDependencyFailure failure)
        {
            query = null;
            status = CheckpointRetentionOperatorQueryStatus.InvalidInput;
            failure = CheckpointCatalogDependencyFailure.None;
            if (string.IsNullOrWhiteSpace(nativeSaveFolder) || policy == null ||
                files == null) return false;
            if (!CheckpointNativeMaterializationCatalogRoot.TryResolve(
                    nativeSaveFolder, out string catalogRoot))
            {
                status = CheckpointRetentionOperatorQueryStatus.CatalogUnavailable;
                return false;
            }
            return TryRunFromCatalog(catalogRoot, policy, files, out query,
                out status, out failure);
        }

        internal static bool TryRunFromCatalog(string catalogRoot,
            CheckpointRetentionPolicy policy, ICheckpointPublicationFiles files,
            out CheckpointRetentionOperatorQuery query,
            out CheckpointRetentionOperatorQueryStatus status,
            out CheckpointCatalogDependencyFailure failure)
        {
            query = null;
            status = CheckpointRetentionOperatorQueryStatus.InvalidInput;
            failure = CheckpointCatalogDependencyFailure.None;
            if (string.IsNullOrWhiteSpace(catalogRoot) || policy == null ||
                files == null) return false;
            var clock = Stopwatch.StartNew();
            Func<long> elapsed = () => clock.ElapsedMilliseconds;
            if (!files.DirectoryExists(catalogRoot))
            {
                if (files.FileExists(catalogRoot))
                {
                    status = CheckpointRetentionOperatorQueryStatus.CatalogUnavailable;
                    return false;
                }
                query = new CheckpointRetentionOperatorQuery(null, elapsed);
                status = CheckpointRetentionOperatorQueryStatus.NoCatalog;
                return true;
            }
            if (!CheckpointCatalogRetentionReview.TryBuild(catalogRoot, policy, files,
                    elapsed,
                    out CheckpointCatalogRetentionReview review,
                    out failure))
            {
                status = CheckpointRetentionOperatorQueryStatus.ReviewUnavailable;
                return false;
            }
            query = new CheckpointRetentionOperatorQuery(review, elapsed);
            status = CheckpointRetentionOperatorQueryStatus.Ready;
            return true;
        }

        /// <summary>
        /// Renders the review and a fresh revalidation pass into at most
        /// <paramref name="maximumLines"/> lines. The result always ends with the
        /// exact <c>retention-review truncated=true</c> marker when lines were
        /// dropped; the review itself already bounds its own output.
        /// </summary>
        internal string[] DescribeResponse(int maximumLines)
        {
            if (maximumLines < 2) maximumLines = 2;
            if (maximumLines > MaximumResponseLines) maximumLines = MaximumResponseLines;
            if (review == null)
                return new[] { "retention-review selections=0 catalog=absent" };

            var lines = new List<string>(16);
            lines.AddRange(review.Describe());
            lines.AddRange(review.DescribeRevalidation(
                review.RevalidateAll(elapsedMilliseconds)));
            if (lines.Count <= maximumLines) return lines.ToArray();

            var truncated = new string[maximumLines];
            for (int i = 0; i < maximumLines - 1; i++)
                truncated[i] = lines[i];
            truncated[maximumLines - 1] = "retention-review truncated=true";
            return truncated;
        }
    }
}
