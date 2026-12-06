using System;
using System.Collections.Generic;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using InventorySnapshot = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.Snapshot;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Worker custody of a snapshot-v2 container entry on a typed-campaign
        // session: OBSERVE ONLY, on every receiver and in every mode.
        //
        // An item that names a worker (a zombie) is custody-proven when that
        // worker resolves in the live campaign worker registry under the head
        // this receive was admitted under. The entry's worker claim is derived
        // by a pure walk of its encoded documents, the decoded native tree must
        // name exactly the same workers, and a claim-bearing entry is then
        // resolved through WorkerSync.TryResolveCampaignWorkerCustody under the
        // admitted head of the lease's own campaign binding; the resolver gets
        // that head back without any store read, so no receiver does a head
        // read for an entry. A claim-free entry reads no registry, and a
        // session with no typed campaign does none of this.
        //
        // A failed proof NEVER changes what is applied. The entry is installed
        // as it arrived, its baseline is published, and the failure is counted
        // and logged once the snapshot has completed. This holds for the host
        // applying a client-origin entry, for a client applying an ordinary
        // host snapshot and for a client applying an exact targeted baseline.
        // Withholding is not available on a client because this lane sends
        // whole containers with no base revision: a client that kept its older
        // copy of the container (and its older baseline) would send that whole
        // copy on its next edit, and the host would install it over its own
        // container and delete the worker item. Keeping a withhold safe needs
        // send suppression for the container, a local lock with feedback and a
        // way to ask the host for the entry again; none of that is Phase A.
        // The cost of observing is that a client may show a worker item whose
        // worker its copy of the worker list does not list yet. That is a view
        // of the host's item, not a second item, and the next host worker list
        // heals it.
        //
        // The judgement runs while the snapshot is prepared; the counting and
        // the log wait until the snapshot has completed, so a snapshot that is
        // refused as a whole (a stale head, a replaced session) counts and
        // logs nothing.

        /// <summary>Custody lines written per sync session.</summary>
        internal const int MaxSnapshotWorkerCustodyDiagnostics = 16;

        private const string SnapshotCustodyClaimsNotDerived =
            "its worker claims could not be derived from the received documents";
        private const string SnapshotCustodyNativeClaimUnreadable =
            "the decoded tree's worker claim could not be read";
        private const string SnapshotCustodyClaimMismatch =
            "the decoded tree names different workers than the received documents";
        private const string SnapshotCustodyNoBinding =
            "the typed campaign head could not be authenticated for this snapshot";
        private const string SnapshotCustodyNoRegistry =
            "the live worker registry is unavailable";
        private const string SnapshotCustodyUnresolved =
            "a claimed worker does not resolve in the live worker registry under the admitted campaign head";
        private const string SnapshotCustodyUnsafe =
            "its worker custody could not be evaluated safely";

        private int snapshotWorkerCustodyObservedCount;
        private int snapshotWorkerCustodyDiagnosticsWritten;
        private object snapshotWorkerCustodyDiagnosticsScope;

        /// <summary>Entries installed although their worker custody did not hold.</summary>
        internal int SnapshotWorkerCustodyObservedCount => snapshotWorkerCustodyObservedCount;

        // One unproven entry of the snapshot being prepared: the entry, the
        // fixed reason and whether it arrived in an exact targeted baseline.
        private sealed class SnapshotWorkerCustodyObservation
        {
            internal SnapshotWorkerCustodyObservation(
                InventoryWgoEntry entry, string reason, bool exactBaseline)
            {
                Entry = entry;
                Reason = reason;
                ExactBaseline = exactBaseline;
            }

            internal InventoryWgoEntry Entry { get; }
            internal string Reason { get; }
            internal bool ExactBaseline { get; }
        }

        // Runs once per prepared entry, after the entry's native tree is
        // complete. It never refuses, skips or alters the entry: an unproven
        // entry is only remembered for the snapshot's observation list. The
        // resolver still reads the live worker registry, which can run game
        // code, so the caller's operation checks and the sink's own target and
        // content fences follow it.
        private static void ObserveSnapshotEntryWorkerCustody(
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            Item prepared,
            bool exactBaseline,
            List<SnapshotWorkerCustodyObservation> observations)
        {
            if (lease == null || !lease.TypedCampaignSession || observations == null)
                return;
            string refusal = EvaluateSnapshotEntryWorkerCustody(lease, entry, prepared);
            if (refusal != null)
                observations.Add(
                    new SnapshotWorkerCustodyObservation(entry, refusal, exactBaseline));
        }

        // Null when the entry's custody holds; otherwise the fixed reason it
        // does not. Nothing here installs or mutates anything.
        private static string EvaluateSnapshotEntryWorkerCustody(
            SnapshotReceiveLease lease,
            InventoryWgoEntry entry,
            Item prepared)
        {
            try
            {
                if (!TryCollectSnapshotEntryWorkerClaims(entry, out long[] claims))
                    return SnapshotCustodyClaimsNotDerived;

                // The registry answer must describe the tree that is actually
                // installed, so the decoded tree has to name exactly the
                // workers its documents name. This also catches a decoded tree
                // that names a worker its documents do not. The read is
                // callback-free and evaluates no expression.
                if (!NativeItemStateBoundary.TryClaim(prepared,
                        out ItemProducerClaim native, out string _) ||
                    !ItemProducerCustodyPolicy.TryValidateClaim(in native,
                        out ItemProducerFailure _))
                    return SnapshotCustodyNativeClaimUnreadable;
                if (!SameSnapshotWorkerIds(claims, native.WorkerIds))
                    return SnapshotCustodyClaimMismatch;

                // The ordinary entry names no worker: no registry, no head.
                if (claims.Length == 0)
                    return null;

                CampaignOperationBinding binding = lease.CampaignBinding;
                if (binding == null)
                    return SnapshotCustodyNoBinding;
                if (MainGame.me?.save?.workers == null)
                    return SnapshotCustodyNoRegistry;
                return ResolveSnapshotEntryWorkers(binding, claims)
                    ? null
                    : SnapshotCustodyUnresolved;
            }
            catch (Exception)
            {
                return SnapshotCustodyUnsafe;
            }
        }

        // The same pure walk as the chest result fence: every encoded tree of
        // the entry, before and independently of any native Item. An empty
        // document is the lane's default (empty) item and claims nothing.
        private static bool TryCollectSnapshotEntryWorkerClaims(
            InventoryWgoEntry entry, out long[] claims)
        {
            claims = new long[0];
            if (entry == null)
                return false;
            var builder = new ItemProducerClaimBuilder();
            if (!TryAddSnapshotEntryClaim(entry.ItemJson, builder,
                    rootSecondaryCarried: true))
                return false;
            List<string> secondary = entry.SecondaryItemJsons;
            for (int i = 0; secondary != null && i < secondary.Count; i++)
            {
                if (!TryAddSnapshotEntryClaim(secondary[i], builder,
                        rootSecondaryCarried: false))
                    return false;
            }
            if (!builder.TryBuild(out ItemProducerClaim aggregate,
                    out ItemProducerFailure _))
                return false;
            claims = aggregate.WorkerIds ?? new long[0];
            return true;
        }

        private static bool TryAddSnapshotEntryClaim(
            string json, ItemProducerClaimBuilder builder,
            bool rootSecondaryCarried)
        {
            if (string.IsNullOrEmpty(json))
                return true;
            return TryValidateCampaignChestOrOrdinaryItemTree(
                    json, rootSecondaryCarried,
                    out ItemProducerClaim claim, out string _) &&
                builder.TryAdd(in claim, out ItemProducerFailure _);
        }

        // Both sides are ascending and distinct: the builder publishes the
        // document side that way and the native claim was validated above.
        private static bool SameSnapshotWorkerIds(long[] documentIds, long[] nativeIds)
        {
            long[] native = nativeIds ?? new long[0];
            if (documentIds == null || documentIds.Length != native.Length)
                return false;
            for (int i = 0; i < native.Length; i++)
                if (documentIds[i] != native[i]) return false;
            return true;
        }

        // Membership alone is not custody: the registry answer is bound to the
        // exact head this receive was admitted under, taken from the lease's
        // own binding, and every claimed identity must come back resolved for
        // that campaign. The resolver's registry evidence is not kept: nothing
        // is installed or refused on it. The head reader hands back the
        // admitted head without reading the store: custody only observes here,
        // the snapshot is published only while the head is still the admitted
        // one (the operation checks and the publication's own reads), so a
        // store read per claim-bearing entry would buy nothing and would stall
        // the host's main thread. Callback-capable: the resolver still reads
        // the live worker registry.
        private static bool ResolveSnapshotEntryWorkers(
            CampaignOperationBinding binding, long[] claims)
        {
            try
            {
                CampaignRevisionReference admitted = binding.AdmittedHead;
                ItemWorkerCustody custody = default(ItemWorkerCustody);
                return WorkerSync.TryResolveCampaignWorkerCustody(
                        admitted.CampaignId,
                        (long[])claims.Clone(),
                        admitted,
                        () => admitted,
                        out custody,
                        out WorkerSync.CampaignWorkerRegistryEvidence evidence,
                        out string _) &&
                    custody.Resolved && custody.CampaignId == admitted.CampaignId &&
                    custody.CoversAll(claims) &&
                    evidence != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Called once, after the snapshot has completed: every observed entry
        // was installed, so it is counted and logged now. A snapshot that was
        // refused never reaches this.
        private void RecordSnapshotWorkerCustodyObservations(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            List<SnapshotWorkerCustodyObservation> observations)
        {
            for (int i = 0; observations != null && i < observations.Count; i++)
                RecordSnapshotWorkerCustodyObservation(snapshot, lease, observations[i]);
        }

        // Counts every observation and writes at most
        // MaxSnapshotWorkerCustodyDiagnostics lines per sync session, then one
        // line saying the budget is spent. The reason is one of the fixed
        // texts above; nothing a peer sent is logged except the bounded,
        // escaped selector of the container.
        private void RecordSnapshotWorkerCustodyObservation(
            InventorySnapshot snapshot,
            SnapshotReceiveLease lease,
            SnapshotWorkerCustodyObservation observation)
        {
            if (observation == null)
                return;
            if (snapshotWorkerCustodyObservedCount < int.MaxValue)
                snapshotWorkerCustodyObservedCount++;

            object scope = lease?.Session;
            if (!ReferenceEquals(snapshotWorkerCustodyDiagnosticsScope, scope))
            {
                snapshotWorkerCustodyDiagnosticsScope = scope;
                snapshotWorkerCustodyDiagnosticsWritten = 0;
            }
            if (snapshotWorkerCustodyDiagnosticsWritten < 0 ||
                snapshotWorkerCustodyDiagnosticsWritten > MaxSnapshotWorkerCustodyDiagnostics)
                return;
            if (snapshotWorkerCustodyDiagnosticsWritten == MaxSnapshotWorkerCustodyDiagnostics)
            {
                snapshotWorkerCustodyDiagnosticsWritten++;
                CoopMod.Logger.LogWarning(
                    "[InventorySync] Worker-custody diagnostics budget spent for this " +
                    "session; further entries are counted, not logged");
                return;
            }
            snapshotWorkerCustodyDiagnosticsWritten++;

            InventoryWgoEntry entry = observation.Entry;
            string target =
                "uid=" + (entry?.UniqueId ?? 0L).ToString(CultureInfo.InvariantCulture) +
                ";obj=" + ClipRejectedTargetText(entry?.ObjId, 48) +
                ";tag=" + ClipRejectedTargetText(entry?.CustomTag, 48);
            string source =
                " (snapshot " +
                (snapshot?.Sequence ?? 0U).ToString(CultureInfo.InvariantCulture) +
                " from " +
                (snapshot?.OriginSteamId ?? 0UL).ToString(CultureInfo.InvariantCulture) +
                "): ";
            string outcome;
            if (observation.ExactBaseline)
                outcome = "counted, not refused (a targeted baseline is never failed on worker custody)";
            else if (lease != null && lease.LocalIsHost)
                outcome = "counted, not refused (client-origin container edits are observe-and-log)";
            else
                outcome = "installed as the host sent it, counted, not withheld (a client " +
                    "never holds a host entry back: its older copy of the container would " +
                    "overwrite the host's on its next edit)";
            CoopMod.Logger.LogWarning(
                "[InventorySync] Observed unverified worker custody on inventory entry " +
                target + source + observation.Reason + "; " + outcome);
        }
    }
}
