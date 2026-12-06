using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The newcomer enrollment's native slot steps, kept in their own part so
    /// suites that link only the publisher need not link the materialization
    /// store.
    /// </summary>
    internal static partial class CampaignNewcomerEnrollmentPublication
    {
        // A lobby host start knows its roster and selected campaign before the
        // click. The lobby warms this one-shot, main-thread entry after a join or
        // a selection change; the next detection for exactly the same receipt,
        // roster, host and files reuses those facts instead of re-reading the
        // store. Any other caller, any mismatch and every second use fall through
        // to the ordinary read, which re-verifies the selected head.
        private sealed class WarmHostStartFacts
        {
            internal CheckpointNativeMaterializationReadReceipt Receipt;
            internal ulong[] Roster;
            internal ulong HostSteamId;
            internal ICheckpointPublicationFiles Files;
            internal NewcomerBaseFacts Facts;
        }

        [ThreadStatic] private static WarmHostStartFacts warmHostStartFacts;

        internal static void WarmHostStartFactsForNextDetection(
            CheckpointNativeMaterializationReadReceipt receipt,
            IReadOnlyList<ulong> roster, ulong hostSteamId,
            ICheckpointPublicationFiles files, NewcomerBaseFacts facts)
        {
            warmHostStartFacts = null;
            if (receipt == null || roster == null || hostSteamId == 0UL ||
                files == null || facts == null)
                return;
            var ordered = new ulong[roster.Count];
            for (int i = 0; i < ordered.Length; i++) ordered[i] = roster[i];
            warmHostStartFacts = new WarmHostStartFacts
            {
                Receipt = receipt,
                Roster = ordered,
                HostSteamId = hostSteamId,
                Files = files,
                Facts = facts
            };
        }

        internal static void ClearWarmHostStartFacts() => warmHostStartFacts = null;

        internal static bool HasWarmHostStartFacts(
            CheckpointNativeMaterializationReadReceipt receipt,
            IReadOnlyList<ulong> roster, ulong hostSteamId,
            ICheckpointPublicationFiles files)
        {
            WarmHostStartFacts warm = warmHostStartFacts;
            return warm != null && ReferenceEquals(warm.Receipt, receipt) &&
                warm.HostSteamId == hostSteamId && ReferenceEquals(warm.Files, files) &&
                SameWarmRoster(warm.Roster, roster);
        }

        private static bool TryTakeWarmHostStartFacts(
            CheckpointNativeMaterializationReadReceipt receipt,
            IReadOnlyList<ulong> roster, ulong hostSteamId,
            ICheckpointPublicationFiles files,
            out NewcomerBaseFacts facts, out string refusal)
        {
            facts = null;
            refusal = string.Empty;
            WarmHostStartFacts warm = warmHostStartFacts;
            if (warm == null || !ReferenceEquals(warm.Receipt, receipt) ||
                warm.HostSteamId != hostSteamId || !ReferenceEquals(warm.Files, files) ||
                !SameWarmRoster(warm.Roster, roster)) return false;
            warmHostStartFacts = null;
            facts = warm.Facts;
            return facts != null;
        }

        private static bool SameWarmRoster(ulong[] left, IReadOnlyList<ulong> right)
        {
            if (left == null || right == null || left.Length != right.Count) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
        /// <summary>
        /// Reads the newcomer facts for the campaign behind one materialized
        /// native slot, from a receipt the caller has just found current. Its
        /// campaign, store, generation and head must still be the selected head.
        /// <paramref name="startPointSource"/> is asked for the start point only
        /// when the roster has a newcomer.
        /// </summary>
        internal static bool TryDetectNewcomers(
            CheckpointNativeMaterializationReadReceipt baseSlot,
            IReadOnlyList<ulong> sessionRoster, ulong sessionHostSteamId,
            NewcomerStartPointSource startPointSource,
            ICheckpointPublicationFiles files, out NewcomerBaseFacts facts,
            out string refusal)
        {
            return TryDetectNewcomers(baseSlot, sessionRoster, sessionHostSteamId,
                startPointSource, files, out facts, out refusal, out _);
        }

        internal static bool TryDetectNewcomers(
            CheckpointNativeMaterializationReadReceipt baseSlot,
            IReadOnlyList<ulong> sessionRoster, ulong sessionHostSteamId,
            NewcomerStartPointSource startPointSource,
            ICheckpointPublicationFiles files, out NewcomerBaseFacts facts,
            out string refusal, out bool knownLegacyAwaitingImport)
        {
            facts = null;
            knownLegacyAwaitingImport = false;
            refusal = "the selected campaign slot could not be checked for newcomers";
            // A lobby host start warms exactly this decision while it waits for
            // players, keyed by the receipt, roster, host and file adapter. The
            // next detection for the same four values reuses it instead of
            // re-reading the store; every other caller, and every mismatch,
            // falls through to the storage read below, which verifies the
            // selected head again. One shot: a consumed or failed warm entry
            // never serves a second caller.
            if (TryTakeWarmHostStartFacts(baseSlot, sessionRoster, sessionHostSteamId,
                    files, out facts, out refusal))
                return true;
            CheckpointNativeMaterializationRecord record = baseSlot?.Record;
            try
            {
                if (record == null || string.IsNullOrEmpty(baseSlot.CatalogRoot))
                    return Refuse("the selected campaign slot has no index record", out refusal);
            }
            catch (Exception) { return false; }
#if CONNECTED_LOBBY_NEWCOMER_CHILD_TEST
            // The isolated connected-lobby client child links the ordinary
            // newcomer reader without the legacy conversion sources; it keeps
            // the pre-transport behavior and never claims portable evidence.
            return TryReadNewcomerBaseFacts(baseSlot.CatalogRoot, record.CampaignId,
                record.StoreId, record.SelectionGeneration, record.SourceReference,
                sessionRoster, sessionHostSteamId, startPointSource, files, out facts,
                out refusal, out knownLegacyAwaitingImport);
#else
            // The receiving machine reads its own transported portable origin
            // frame as well as the exact local claim, if any. With neither
            // record present the result is the ordinary newcomer answer.
            return TryReadNewcomerBaseFactsWithPortedLegacyOrigin(baseSlot.CatalogRoot,
                record.CampaignId, record.StoreId, record.SelectionGeneration,
                record.SourceReference, sessionRoster, sessionHostSteamId,
                startPointSource, files, out facts, out refusal,
                out knownLegacyAwaitingImport);
#endif
        }

        /// <summary>
        /// Recovers one slot left behind when a start published the campaign's
        /// next continuation and then ended before refreshing the selected
        /// slot (for example, the lobby closed before the notice could be
        /// delivered). It acts only when all of these hold:
        /// <list type="bullet">
        /// <item>the campaign is still selected at exactly the receipt's store
        /// and generation;</item>
        /// <item>the campaign head is the receipt's exact next revision, and the
        /// head manifest records the receipt's revision as its parent;</item>
        /// <item>the live caller fence stays current through every step.</item>
        /// </list>
        /// It then re-materializes that head into the same slot and reopens the
        /// receipt through the plain files. A wider gap is refused rather than
        /// guessed. Storage only: it announces nothing, admits no entrant, and
        /// grants no selection, install, or gameplay authority.
        /// </summary>
        internal static bool TryRecoverPublishedContinuation(
            CheckpointNativeMaterializationReadReceipt staleSlot,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out CheckpointNativeMaterializationReadReceipt recovered, out string refusal)
        {
            recovered = null;
            refusal = "the selected campaign slot has no recoverable published continuation";
            CheckpointNativeMaterializationRecord record = staleSlot?.Record;
            string catalogRoot = staleSlot?.CatalogRoot;
            string nativeSaveFolder = staleSlot?.FolderPath;
            try
            {
                if (record == null || string.IsNullOrEmpty(catalogRoot) ||
                    string.IsNullOrEmpty(nativeSaveFolder) ||
                    record.CampaignId == Guid.Empty || record.StoreId == Guid.Empty ||
                    record.SelectionGeneration == 0UL ||
                    record.SourceReference == null ||
                    record.SourceReference.CampaignId != record.CampaignId ||
                    string.IsNullOrEmpty(record.Basename) ||
                    underlyingFiles == null || liveOwnerFence == null)
                    return false;
                if (!ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                        record.CampaignId, underlyingFiles,
                        out ActiveCampaignSelectionRecord selection, out _) ||
                    selection == null || selection.StoreId != record.StoreId ||
                    selection.Generation != record.SelectionGeneration ||
                    selection.CampaignId != record.CampaignId)
                    return Refuse("the campaign is no longer selected at exactly this slot",
                        out refusal);
                if (!TryResolveStore(catalogRoot, selection, record.SourceReference,
                        out string storeRoot) ||
                    !CheckpointPublicationStore.TryReadHead(storeRoot, record.CampaignId,
                        out CampaignRevisionReference head, out _) ||
                    head == null || head.CampaignId != record.CampaignId ||
                    head.Revision != record.SourceReference.Revision + 1UL)
                    return Refuse("the campaign head is not the slot's published next revision",
                        out refusal);
                CheckpointCommittedSnapshot headSnapshot = null;
                try
                {
                    if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, head,
                            underlyingFiles, out headSnapshot, out _) ||
                        headSnapshot == null || headSnapshot.Manifest == null ||
                        headSnapshot.Manifest.Lineage == null ||
                        headSnapshot.Manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                        headSnapshot.Manifest.Lineage.Parent == null ||
                        !headSnapshot.Manifest.Lineage.Parent.Equals(
                            record.SourceReference))
                        return Refuse(
                            "the campaign head is not the slot's exact continuation",
                            out refusal);
                }
                finally
                {
                    try { headSnapshot?.Dispose(); }
                    catch (Exception) { }
                }

                var fence = new CampaignNewcomerEnrollmentFence(catalogRoot, storeRoot,
                    selection, record.SourceReference, Guid.Empty, Guid.Empty,
                    liveOwnerFence, underlyingFiles);
                var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                    fence.IsLiveCurrent);
                CheckpointNativeMaterializationReadReceipt fencedReceipt = null;
                try
                {
                    using (CheckpointPublicationLease.EnterNativeBootstrapFence(
                        fence.IsLiveCurrent))
                    {
                        if (!fence.IsLiveCurrent() || !fence.IsSelectionCurrent())
                            return Refuse(
                                "the host session ended before the published save could be recovered",
                                out refusal);
                        CheckpointNativeMaterializationFailure failure =
                            CheckpointNativeMaterializationFailure.None;
                        if (!CheckpointPublicationStore.TryReadHead(storeRoot,
                                record.CampaignId,
                                out CampaignRevisionReference reread, out _) ||
                            reread == null || !reread.Equals(head) ||
                            !CheckpointNativeMaterializationStore.TryMaterialize(
                                catalogRoot, nativeSaveFolder, record.CampaignId,
                                selection.Generation, selection.StoreId, head,
                                CheckpointNativeMaterializationKind.Continue, fencedFiles, out fencedReceipt,
                                out failure) ||
                            fencedReceipt == null || !fence.IsLiveCurrent())
                            return Refuse(
                                "the published continuation could not be materialized: " +
                                failure, out refusal);
                    }

                    if (fencedReceipt == null)
                        return Refuse(
                            "the published continuation produced no selected slot",
                            out refusal);
                    if (!CheckpointNativeMaterializationStore.TryReopenReceipt(catalogRoot,
                            fencedReceipt.FolderPath, record.Basename, underlyingFiles,
                            out CheckpointNativeMaterializationReadReceipt reopened,
                            out CheckpointNativeMaterializationFailure reopenFailure) ||
                        reopened == null ||
                        !string.Equals(reopened.Basename, record.Basename,
                            StringComparison.Ordinal) ||
                        reopened.CampaignId != record.CampaignId ||
                        reopened.StoreId != record.StoreId ||
                        reopened.SelectionGeneration != record.SelectionGeneration ||
                        reopened.SourceReference == null ||
                        !reopened.SourceReference.Equals(head) ||
                        !liveOwnerFence())
                        return Refuse(
                            "the recovered slot could not be reopened: " + reopenFailure,
                            out refusal);
                    recovered = reopened;
                    refusal = string.Empty;
                    return true;
                }
                catch (Exception ex)
                {
                    recovered = null;
                    refusal = "the published slot recovery failed safely: " +
                        ex.GetType().Name;
                    return false;
                }
            }
            catch (Exception ex)
            {
                recovered = null;
                refusal = "the published slot recovery failed safely: " +
                    ex.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// Clears one leftover Continue materialization intent of this slot's
        /// campaign whose obligation is already met, so it stops refusing every
        /// later intent seal (a newcomer's or the host's own save) of that
        /// campaign until the game restarts. The caller has just verified that
        /// <paramref name="currentSlot"/> is the session slot's current receipt
        /// at the campaign head. Every one of these must hold, or the intent is
        /// left byte-identical for startup recovery:
        /// <list type="bullet">
        /// <item>the campaign has exactly one intent, a Continue, whose target
        /// is the slot's exact source reference;</item>
        /// <item>its catalog, store and native folder are the slot's own;</item>
        /// <item>no publication journal remains for the campaign;</item>
        /// <item><paramref name="writersFree"/> reports that no host checkpoint
        /// or stopped-save cut holds the writers, because the host checkpoint
        /// completes its own intent inside its round;</item>
        /// <item>the exact receipt reopens current at the intent's target, the
        /// head still being that target;</item>
        /// <item><paramref name="liveOwnerFence"/> still holds right before the
        /// delete.</item>
        /// </list>
        /// A campaign with no intent returns true and clears nothing. A refusal
        /// returns false with <paramref name="cleared"/> false and the reason.
        /// It never materializes, selects, binds or touches the slot, and widens
        /// no discovery.
        /// </summary>
        internal static bool TryClearSatisfiedContinueIntent(
            CheckpointNativeMaterializationReadReceipt currentSlot,
            ICheckpointPublicationFiles files, Func<bool> liveOwnerFence,
            Func<bool> writersFree, out bool cleared, out string refusal)
        {
            cleared = false;
            refusal = "the leftover native-slot intent could not be checked";
            try
            {
                CheckpointNativeMaterializationRecord record = currentSlot?.Record;
                string catalogRoot = currentSlot?.CatalogRoot;
                string nativeFolder = currentSlot?.FolderPath;
                if (record == null || string.IsNullOrEmpty(catalogRoot) ||
                    string.IsNullOrEmpty(nativeFolder) ||
                    record.CampaignId == Guid.Empty || record.StoreId == Guid.Empty ||
                    record.SelectionGeneration == 0UL || record.SourceReference == null ||
                    record.SourceReference.CampaignId != record.CampaignId ||
                    files == null || liveOwnerFence == null || writersFree == null ||
                    !liveOwnerFence())
                    return false;

                string storeRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot,
                    record.StoreId);
                if (string.IsNullOrEmpty(storeRoot)) return false;
                if (!CheckpointNativeMaterializationIntentStore.TryList(storeRoot, files,
                        out CheckpointNativeMaterializationIntent[] listed) || listed == null)
                    return Refuse("the native-slot intents could not be listed",
                        out refusal);

                // The store holds the intents of every campaign it serves; only
                // this slot's campaign is this call's business.
                CheckpointNativeMaterializationIntent owed = null;
                int owedCount = 0;
                foreach (CheckpointNativeMaterializationIntent candidate in listed)
                {
                    if (candidate == null || candidate.TargetHead == null)
                        return Refuse("a native-slot intent could not be read", out refusal);
                    if (candidate.TargetHead.CampaignId != record.CampaignId) continue;
                    owed = candidate;
                    owedCount++;
                }
                if (owedCount == 0)
                {
                    refusal = string.Empty;
                    return true;
                }
                if (owedCount != 1)
                    return Refuse("the campaign has more than one native-slot intent",
                        out refusal);
                if (owed.Kind != CheckpointMaterializationIntentKind.Continue)
                    return Refuse("the native-slot intent is not a continuation", out refusal);
                if (!owed.TargetHead.Equals(record.SourceReference))
                    return Refuse("the native-slot intent does not name the slot's revision",
                        out refusal);
                if (owed.StoreId != record.StoreId ||
                    !SameFullPath(owed.CatalogRoot, catalogRoot) ||
                    !SameFullPath(owed.StoreRoot, storeRoot) ||
                    !SameFullPath(owed.NativeFolder, nativeFolder))
                    return Refuse("the native-slot intent belongs to another catalog, " +
                        "store or folder", out refusal);
                string journal = CheckpointPublicationStore.JournalPath(storeRoot,
                    record.CampaignId);
                if (files.FileExists(journal) || files.DirectoryExists(journal))
                    return Refuse("a publication of the campaign is still unresolved",
                        out refusal);
                if (!writersFree())
                    return Refuse("a host checkpoint or save cut holds the writers",
                        out refusal);
                if (!CheckpointNativeMaterializationIntentStore.TryOpenExactReceipt(owed,
                        files, out _))
                    return Refuse("the intent's exact receipt is not current", out refusal);
                if (!liveOwnerFence())
                    return Refuse("the host session ended before the intent was cleared",
                        out refusal);
                if (!CheckpointNativeMaterializationIntentStore.TryDeleteExact(storeRoot,
                        owed, files))
                    return Refuse("the satisfied native-slot intent could not be cleared",
                        out refusal);
                cleared = true;
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                cleared = false;
                refusal = "the leftover native-slot intent check failed safely: " +
                    ex.GetType().Name;
                return false;
            }
        }

        private static bool SameFullPath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;
            StringComparison comparison = System.IO.Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(
                System.IO.Path.GetFullPath(left).TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar),
                System.IO.Path.GetFullPath(right).TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar), comparison);
        }

        /// <summary>
        /// Re-materializes the campaign's managed native slot, the exact slot
        /// the host selected, from the newcomer continuation just committed for
        /// these facts. It then reopens the receipt through the plain files, so
        /// the receipt outlives the caller's fence. The continuation is already
        /// durable, so the caller's fence should be a post-commit storage fence,
        /// not the pre-commit owner of the enrollment.
        /// <para>
        /// Refusals:
        /// <list type="bullet">
        /// <item>the selection is no longer exactly the facts' selection;</item>
        /// <item>the slot was not materialized from the facts' base head;</item>
        /// <item>the continuation is not exactly the base's next revision, or is
        /// no longer the campaign head;</item>
        /// <item>the reopened slot names anything else.</item>
        /// </list>
        /// </para>
        /// Storage only: it installs no native slot, starts nothing, and grants
        /// no gameplay authority.
        /// </summary>
        internal static bool TryMaterializeContinuation(NewcomerBaseFacts facts,
            CheckpointNativeMaterializationReadReceipt baseSlot,
            CampaignRevisionReference continuation, string nativeSaveFolder,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out CheckpointNativeMaterializationReadReceipt materialized,
            out string refusal)
        {
            materialized = null;
            refusal = "the newcomer continuation could not be materialized";
            ActiveCampaignSelectionRecord selection = facts?.Selection;
            CheckpointNativeMaterializationRecord record = baseSlot?.Record;
            string catalogRoot = facts?.CatalogRoot;
            if (selection == null || record == null || string.IsNullOrEmpty(catalogRoot) ||
                continuation == null || facts.BaseHead == null ||
                string.IsNullOrEmpty(nativeSaveFolder) ||
                underlyingFiles == null || liveOwnerFence == null ||
                !string.Equals(baseSlot.CatalogRoot, catalogRoot, StringComparison.Ordinal) ||
                continuation.CampaignId != selection.CampaignId ||
                continuation.Revision != facts.BaseHead.Revision + 1UL ||
                record.CampaignId != selection.CampaignId ||
                record.StoreId != selection.StoreId ||
                record.SelectionGeneration != selection.Generation ||
                record.SourceReference == null ||
                !record.SourceReference.Equals(facts.BaseHead) ||
                string.IsNullOrEmpty(record.Basename) ||
                !TryResolveStore(catalogRoot, selection, continuation,
                    out string storeRoot))
                return false;

            var fence = new CampaignNewcomerEnrollmentFence(catalogRoot, storeRoot, selection,
                facts.BaseHead, Guid.Empty, Guid.Empty, liveOwnerFence,
                underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles,
                fence.IsLiveCurrent);
            try
            {
                CheckpointNativeMaterializationReadReceipt fencedReceipt;
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsLiveCurrent))
                {
                    if (!fence.IsLiveCurrent())
                        return Refuse("the host session ended before the selected save was refreshed",
                            out refusal);
                    if (!fence.IsSelectionCurrent() ||
                        !CheckpointPublicationStore.TryReadHead(storeRoot,
                            selection.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || !head.Equals(continuation))
                        return Refuse("the newcomer continuation is no longer the exact campaign head",
                            out refusal);
                    if (!CheckpointNativeMaterializationStore.TryMaterialize(catalogRoot,
                            nativeSaveFolder, selection.CampaignId, selection.Generation,
                            selection.StoreId, continuation,
                            CheckpointNativeMaterializationKind.Continue,
                            fencedFiles, out fencedReceipt,
                            out CheckpointNativeMaterializationFailure failure) ||
                        fencedReceipt == null || !fence.IsLiveCurrent())
                        return Refuse("the newcomer continuation could not be materialized: " +
                            failure, out refusal);
                }

                // The fenced receipt keeps the operation fence; reopen through the
                // plain files so the slot's receipt does not depend on this owner.
                if (!CheckpointNativeMaterializationStore.TryReopenReceipt(catalogRoot,
                        fencedReceipt.FolderPath, record.Basename, underlyingFiles,
                        out CheckpointNativeMaterializationReadReceipt reopened,
                        out CheckpointNativeMaterializationFailure reopenFailure) ||
                    reopened == null ||
                    !string.Equals(reopened.Basename, record.Basename, StringComparison.Ordinal) ||
                    reopened.CampaignId != selection.CampaignId ||
                    reopened.StoreId != selection.StoreId ||
                    reopened.SelectionGeneration != selection.Generation ||
                    reopened.SourceReference == null ||
                    !reopened.SourceReference.Equals(continuation) ||
                    !liveOwnerFence())
                    return Refuse("the materialized newcomer slot could not be reopened: " +
                        reopenFailure, out refusal);
                materialized = reopened;
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                materialized = null;
                refusal = "the newcomer materialization failed safely: " + ex.GetType().Name;
                return false;
            }
        }
    }
}
