using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>What the interval store showed when it was looked at.</summary>
    internal enum ActorOperationIntervalEvidence : byte
    {
        /// <summary>It was read and shows no interval, no anchor, no storage and no birth in progress.</summary>
        Absent = 1,

        /// <summary>It shows an interval, an anchor, its storage, a birth in progress or a lifecycle past Reserved.</summary>
        Present,

        /// <summary>It could not be read. This is not evidence that an interval exists.</summary>
        Unreadable
    }

    /// <summary>
    /// Enrolls the never-enrolled members of one session roster into an existing
    /// campaign. From one exact committed head that is still the campaign head,
    /// it publishes the next continuation:
    /// <list type="bullet">
    /// <item>every active existing character is re-framed one revision up with
    /// unchanged content;</item>
    /// <item>every absent character is carried verbatim;</item>
    /// <item>every admitted newcomer begins at revision 1, at the keeper's-house
    /// start point the host read from the game, with grant receipts seeded from
    /// the campaign ledger, so only grants made after it joined are owed to
    /// it.</item>
    /// </list>
    /// The saved host need not be in the session roster: when it is not, its
    /// record and position row are carried verbatim as an absent character.
    /// Native components carry over unchanged; the obligations ledger is
    /// replaced by the base head's exact append tip. It reserves, stages, binds,
    /// publishes, resolves an uncertain exact transaction, and reopens the
    /// committed result. This is storage custody
    /// only: the result is not an own-install receipt, runtime entry permit,
    /// native slot write, or gameplay release.
    /// <para>
    /// The operation is bound to the campaign's exact local selection, which
    /// must stay current at every phase boundary, and holds the campaign's
    /// actor-operation interval writer throughout: a campaign with an
    /// initialized interval, or one whose birth has started, is refused,
    /// because an empty closed interval would strand its operations.
    /// </para>
    /// <para>
    /// Caller preconditions, which this storage type cannot check:
    /// <list type="bullet">
    /// <item>it is the session's authoritative host for this campaign (the
    /// selection's anchor kind is not checked here);</item>
    /// <item>no H2 release, entrant serve, or other publication is in flight
    /// for this campaign;</item>
    /// <item>it supplies the authenticated session roster, a base admitted by
    /// the typed reader, the start point its facts carry, and newcomer
    /// admissions whose position was derived from each decoded body;</item>
    /// <item>it rechecks its own owner after a successful recovery.</item>
    /// </list>
    /// </para>
    /// </summary>
    internal static partial class CampaignNewcomerEnrollmentPublication
    {
#if CHECKPOINT_DURABILITY_TEST_SEAM
        internal static Action<string> StageCallbackForTest;
        private static void StageForTest(string stage) => StageCallbackForTest?.Invoke(stage);
#else
        private static void StageForTest(string stage) { }
#endif

        /// <summary>
        /// Durably reserves the enrollment Continue operation against the exact
        /// current head before any content is assembled. The reservation is
        /// never deleted on a later refusal.
        /// </summary>
        internal static bool TryReserve(string catalogRoot,
            ActiveCampaignSelectionRecord selection, CampaignRevisionReference baseHead,
            Guid operationId, Guid stageId, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence, out CheckpointPublicationReservation reservation)
        {
            reservation = null;
            if (!TryResolveStore(catalogRoot, selection, baseHead, out string storeRoot) ||
                !DistinctOperationIdentity(operationId, stageId) ||
                underlyingFiles == null || liveOwnerFence == null)
                return false;

            var fence = new CampaignNewcomerEnrollmentFence(catalogRoot, storeRoot,
                selection, baseHead, operationId, stageId, liveOwnerFence, underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles, fence.IsCurrent);
            try
            {
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsCurrent))
                {
                    if (!fence.IsLiveCurrent() || !fence.IsSelectionCurrent() ||
                        HasInitializedInterval(catalogRoot, storeRoot, baseHead.CampaignId,
                            selection.InitializationLifecycleId, underlyingFiles) ||
                        !CheckpointPublicationStore.TryReadHead(storeRoot,
                            baseHead.CampaignId, out CampaignRevisionReference head, out _) ||
                        head == null || !head.Equals(baseHead) || !fence.IsLiveCurrent())
                        return false;
                    if (!CheckpointPublicationStore.TryReserveBeforeCapture(storeRoot,
                            baseHead.CampaignId, operationId, stageId,
                            CampaignLineageKind.Continue, baseHead, null, fencedFiles,
                            out CheckpointPublicationReservation reserved,
                            out CheckpointPublicationFailure failure) ||
                        reserved == null || reserved.CampaignId != baseHead.CampaignId ||
                        reserved.OperationId != operationId || reserved.StageId != stageId ||
                        reserved.LineageKind != CampaignLineageKind.Continue ||
                        reserved.SelectedParent == null ||
                        !reserved.SelectedParent.Equals(baseHead) || !fence.IsLiveCurrent() ||
                        !fence.IsSelectionCurrent())
                    {
                        GC.KeepAlive(failure);
                        return false;
                    }
                    reservation = reserved;
                    return true;
                }
            }
            catch (Exception)
            {
                reservation = null;
                return false;
            }
        }

        /// <summary>
        /// Publishes the enrollment continuation and reports its durable outcome
        /// separately from the returned receipt. <paramref name="committedReference"/>
        /// is set whenever the continuation is durably the campaign head
        /// (published or exactly recovered), even if it could not be reopened
        /// afterwards. <paramref name="outcomeUncertain"/> is set whenever the
        /// durable state cannot prove either outcome: a journal remains, the
        /// head moved elsewhere while this candidate's committed container
        /// exists, or the head moved after a throw before any candidate was
        /// staged (conservative, as for H2). Neither is set when no journal
        /// remains and either the base is still the head, or the head moved
        /// elsewhere before this staged candidate reached its committed
        /// container.
        /// </summary>
        internal static bool TryPublish(string catalogRoot,
            ActiveCampaignSelectionRecord selection, CampaignRevisionReference baseHead,
            CheckpointPublicationReservation reservation, IReadOnlyList<ulong> sessionRoster,
            IReadOnlyList<CampaignNewcomerAdmission> newcomers, NewcomerStartPoint startPoint,
            Guid enrollmentId, object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence, out CampaignNewcomerEnrollmentReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal) =>
            TryPublishWithIntent(catalogRoot, selection, baseHead, reservation, sessionRoster,
                newcomers, startPoint, enrollmentId, exactOwner, underlyingFiles,
                liveOwnerFence, null, out receipt, out committedReference,
                out outcomeUncertain, out refusal);

        internal static bool TryPublishWithIntent(string catalogRoot,
            ActiveCampaignSelectionRecord selection, CampaignRevisionReference baseHead,
            CheckpointPublicationReservation reservation, IReadOnlyList<ulong> sessionRoster,
            IReadOnlyList<CampaignNewcomerAdmission> newcomers, NewcomerStartPoint startPoint,
            Guid enrollmentId, object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence,
            CheckpointNativeMaterializationIntentOwner intentOwner,
            out CampaignNewcomerEnrollmentReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal)
        {
            receipt = null;
            committedReference = null;
            outcomeUncertain = false;
            refusal = "the newcomer enrollment continuation was refused";
            if (!TryResolveStore(catalogRoot, selection, baseHead, out string storeRoot) ||
                reservation == null || sessionRoster == null || newcomers == null ||
                startPoint == null || enrollmentId == Guid.Empty || exactOwner == null ||
                underlyingFiles == null || liveOwnerFence == null ||
                reservation.CampaignId != baseHead.CampaignId ||
                reservation.LineageKind != CampaignLineageKind.Continue ||
                reservation.SelectedParent == null ||
                !reservation.SelectedParent.Equals(baseHead) ||
                !DistinctOperationIdentity(reservation.OperationId, reservation.StageId))
                return false;

            var fence = new CampaignNewcomerEnrollmentFence(catalogRoot, storeRoot, selection,
                baseHead, reservation.OperationId, reservation.StageId, liveOwnerFence,
                underlyingFiles);
            var fencedFiles = new NativeBootstrapH1FencedFiles(underlyingFiles, fence.IsCurrent);
            CheckpointCommittedSnapshot baseSnapshot = null;
            ActorOperationIntervalStore.WriterSession intervalWriter = null;
            bool commitStarted = false;
            CampaignRevisionReference candidateReference = null;
            // Abandoning a sealed-but-uncommitted intent acquires the store
            // lease, which the active bootstrap fence refuses once its owner is
            // gone. Record it here and clear it in the finally, after the fence
            // scope has exited.
            CampaignRevisionReference abandonCandidate = null;
            try
            {
                StageForTest("newcomer publish entered");
                using (CheckpointPublicationLease.EnterNativeBootstrapFence(fence.IsCurrent))
                {
                    if (!fence.IsLiveCurrent() || !fence.IsSelectionCurrent())
                        return Refuse("the exact enrollment owner or campaign selection was not current at the publication boundary", out refusal);

                    // No interval may be born while the continuation is assembled.
                    if (!ActorOperationIntervalStore.TryAcquireWriter(catalogRoot,
                            baseHead.CampaignId, selection.StoreId, underlyingFiles,
                            out intervalWriter, out ActorOperationIntervalFailure writerFailure) ||
                        intervalWriter == null)
                        return Refuse("the campaign's actor-operation interval writer was unavailable: " +
                            writerFailure, out refusal);
                    if (HasInitializedInterval(catalogRoot, storeRoot, baseHead.CampaignId,
                            selection.InitializationLifecycleId, underlyingFiles))
                        return Refuse("an actor-operation interval is initialized or being born for this campaign; an empty enrollment interval would strand its operations", out refusal);

                    StageForTest("newcomer reopen base head");
                    if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, baseHead,
                            fencedFiles, out baseSnapshot,
                            out CheckpointPublicationFailure openFailure) ||
                        baseSnapshot == null || !baseSnapshot.Reference.Equals(baseHead) ||
                        !fence.IsLiveCurrent())
                    {
                        GC.KeepAlive(openFailure);
                        return Refuse("the exact base head could not be reopened as the current campaign head", out refusal);
                    }

                    // The continuation installs the base head's personal-grant append
                    // tip, not the base head's own obligations: an event durably
                    // recorded under the exact base head must not be stranded when the
                    // newcomer advances the head.
                    CampaignGrantTip grantTip;
                    if (!TryReadGrantTip(storeRoot, baseHead, fencedFiles, out grantTip,
                            out refusal))
                        return Refuse(refusal, out refusal);

                    if (!TryReadBaseInputs(baseHead, baseSnapshot, out BaseInputs inputs,
                            out refusal) ||
                        !TryApplyGrantTip(inputs, grantTip, baseHead, out refusal) ||
                        !fence.IsLiveCurrent() || !fence.IsSelectionCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the base head inputs changed before assembly" : refusal,
                            out refusal);

                    if (!TryFreezeRoster(inputs, startPoint, sessionRoster, newcomers,
                            enrollmentId, exactOwner, baseHead, out ulong[] roster,
                            out CampaignNewcomerAdmission[] frozenNewcomers,
                            out refusal) || !fence.IsLiveCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the session roster no longer matched the admitted newcomers" : refusal,
                            out refusal);

                    if (!TryCreateComponents(inputs, baseHead, roster, frozenNewcomers,
                            out CheckpointManifest manifest,
                            out Dictionary<CheckpointComponentKind, byte[]> components,
                            out Dictionary<ulong, byte[]> capsules,
                            out CheckpointCharacterReference[] preparedActive,
                            out refusal) ||
                        !fence.IsLiveCurrent() || !fence.IsSelectionCurrent())
                        return Refuse(string.IsNullOrEmpty(refusal)
                            ? "the enrollment continuation could not be assembled" : refusal,
                            out refusal);

                    commitStarted = true;
                    if (!TryCommitCandidate(storeRoot, baseHead, reservation, fence,
                            fencedFiles, underlyingFiles, inputs.Manifest,
                            inputs.Obligations, grantTip, manifest, components, capsules,
                            preparedActive, roster, intentOwner, ref candidateReference,
                            out CampaignRevisionReference committed, out refusal))
                    {
                        ClassifyRefusedCommit(storeRoot, baseHead, candidateReference,
                            underlyingFiles, out committedReference, out outcomeUncertain);
                        if (intentOwner != null && candidateReference != null &&
                            committedReference == null && !outcomeUncertain)
                            abandonCandidate = candidateReference;
                        return false;
                    }
                    // The continuation is durable from here, whatever the reopen
                    // below decides.
                    committedReference = committed;

                    // The committed head now carries every event the base head's
                    // append chain recorded. Retire those records; a failure leaves
                    // them provable and retryable and never rolls back the head.
                    TryRetireCoveredGrantAppends(storeRoot, baseHead, committed,
                        out int retiredAppends, out CampaignGrantAppendFailure retirementFailure);

                    StageForTest("newcomer reopen committed revision");
                    if (!fence.CanReadCommitted(committed) ||
                        !TryOpenExactContinuation(storeRoot, selection.StoreId, baseHead,
                            committed, roster, frozenNewcomers, fencedFiles,
                            fence.CanReadCommitted, out receipt, out refusal))
                    {
                        receipt?.Dispose();
                        receipt = null;
                        if (string.IsNullOrEmpty(refusal))
                            refusal = "the exact committed enrollment continuation could not be reopened";
                        return false;
                    }
                    receipt.SetGrantRetirement(retiredAppends, retirementFailure);
                }
                refusal = string.Empty;
                StageForTest("newcomer publish complete");
                return true;
            }
            catch (Exception ex)
            {
                receipt?.Dispose();
                receipt = null;
                refusal = "newcomer enrollment storage failed: " + ex.GetType().Name;
                // A throw after the durable commit keeps its committed reference;
                // one during the commit is classified from the durable state.
                if (committedReference == null && commitStarted)
                {
                    ClassifyRefusedCommit(storeRoot, baseHead, candidateReference,
                        underlyingFiles, out committedReference, out outcomeUncertain);
                    // The same proof that refuses a clean publication also proves
                    // this seal is owed no materialization; clear it before the
                    // per-campaign guard strands every later publication.
                    if (intentOwner != null && candidateReference != null &&
                        committedReference == null && !outcomeUncertain)
                        abandonCandidate = candidateReference;
                }
                return false;
            }
            finally
            {
                try { baseSnapshot?.Dispose(); }
                catch (Exception) { }
                try { intervalWriter?.Dispose(); }
                catch (Exception) { }
                // The fence scope above has exited, so the intent-store lease is
                // no longer gated by the revoked bootstrap owner. This is
                // bookkeeping only; a refusal leaves the same durable state.
                if (abandonCandidate != null && intentOwner != null)
                {
                    try
                    {
                        intentOwner.TryAbandonUncommitted(abandonCandidate,
                            reservation.OperationId);
                    }
                    catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// Where every newcomer of one enrollment starts: the game's own named
        /// keeper's-house point, read once on the host for one set of facts.
        /// Immutable and always finite, with a negative zero stored as zero as
        /// positions are. Content only: it grants no enrollment or publication
        /// authority.
        /// </summary>
        internal sealed class NewcomerStartPoint
        {
            private NewcomerStartPoint(float x, float y, float z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            internal float X { get; }
            internal float Y { get; }
            internal float Z { get; }

            internal static bool TryCreate(float x, float y, float z, out NewcomerStartPoint point)
            {
                point = null;
                if (!IsUsable(x) || !IsUsable(y) || !IsUsable(z)) return false;
                point = new NewcomerStartPoint(x == 0f ? 0f : x, y == 0f ? 0f : y,
                    z == 0f ? 0f : z);
                return true;
            }

            // The bounds the positions component itself enforces.
            private static bool IsUsable(float value) =>
                !float.IsNaN(value) && !float.IsInfinity(value) &&
                Math.Abs(value) <= CheckpointCharacterPositionsCodec.MaximumPositionMagnitude;
        }

        /// <summary>
        /// Reads the start point for one enrollment on the caller's thread. It
        /// is asked only when a roster member has no keeper, so a roster whose
        /// members all have keepers never reads the game for it.
        /// </summary>
        internal delegate bool NewcomerStartPointSource(out NewcomerStartPoint point,
            out string refusal);

        /// <summary>
        /// The one typed value a host start uses for a newcomer enrollment. It is
        /// minted only from the committed base snapshot, and every later step
        /// takes its base, start point and roster from here rather than from
        /// loose caller values:
        /// <list type="bullet">
        /// <item>the exact selection, store and head;</item>
        /// <item>the saved host, which owns the native save and may be absent
        /// from the session, and the start point every newcomer takes, read
        /// once from the game and frozen here;</item>
        /// <item>the canonical session roster, and its never-enrolled members.</item>
        /// </list>
        /// With no newcomers the saved-host and start-point fields are zero and
        /// unused. Content only: it grants no enrollment or publication
        /// authority.
        /// </summary>
        internal sealed class NewcomerBaseFacts
        {
            private readonly ulong[] roster;
            private readonly ulong[] newcomers;

            internal NewcomerBaseFacts(string catalogRoot, ActiveCampaignSelectionRecord selection,
                CampaignRevisionReference baseHead, ulong savedHostSteamId,
                NewcomerStartPoint startPoint, ulong[] canonicalRoster,
                ulong[] canonicalNewcomers)
            {
                CatalogRoot = catalogRoot;
                Selection = selection;
                BaseHead = baseHead;
                SavedHostSteamId = savedHostSteamId;
                StartPoint = startPoint;
                roster = (ulong[])canonicalRoster.Clone();
                newcomers = (ulong[])canonicalNewcomers.Clone();
            }

            internal string CatalogRoot { get; }
            internal ActiveCampaignSelectionRecord Selection { get; }
            internal CampaignRevisionReference BaseHead { get; }
            internal ulong SavedHostSteamId { get; }
            internal NewcomerStartPoint StartPoint { get; }
            internal float X => StartPoint == null ? 0f : StartPoint.X;
            internal float Y => StartPoint == null ? 0f : StartPoint.Y;
            internal float Z => StartPoint == null ? 0f : StartPoint.Z;
            internal int NewcomerCount => newcomers.Length;

            /// <summary>True only for one of the never-enrolled members.</summary>
            internal bool IsNewcomer(ulong steamId) =>
                steamId != 0UL && Array.BinarySearch(newcomers, steamId) >= 0;

            internal ulong[] CopyRoster() => (ulong[])roster.Clone();
            internal ulong[] CopyNewcomers() => (ulong[])newcomers.Clone();
        }

        /// <summary>
        /// Reads the newcomer facts for one campaign from its committed head.
        /// The campaign must still be selected at exactly
        /// <paramref name="storeId"/> and <paramref name="selectionGeneration"/>,
        /// and <paramref name="expectedHead"/> must still be its head. A roster
        /// whose members all have keepers yields facts with no newcomers from the
        /// manifest alone, whoever saved the campaign, without asking
        /// <paramref name="startPointSource"/> anything. Only when there are
        /// newcomers:
        /// <list type="bullet">
        /// <item>the head must be a playable history revision with a unique
        /// saved-host row;</item>
        /// <item>the session host must already have a keeper: a host never
        /// enrolls itself;</item>
        /// <item>the source supplies the start point, once. The saved host may
        /// be absent from the roster: it no longer decides where anyone
        /// starts.</item>
        /// </list>
        /// </summary>
        internal static bool TryReadNewcomerBaseFacts(string catalogRoot, Guid campaignId,
            Guid storeId, ulong selectionGeneration, CampaignRevisionReference expectedHead,
            IReadOnlyList<ulong> sessionRoster, ulong sessionHostSteamId,
            NewcomerStartPointSource startPointSource, ICheckpointPublicationFiles files,
            out NewcomerBaseFacts facts, out string refusal)
        {
            return TryReadNewcomerBaseFacts(catalogRoot, campaignId, storeId,
                selectionGeneration, expectedHead, sessionRoster, sessionHostSteamId,
                startPointSource, files, out facts, out refusal, out _);
        }

        internal static bool TryReadNewcomerBaseFacts(string catalogRoot, Guid campaignId,
            Guid storeId, ulong selectionGeneration, CampaignRevisionReference expectedHead,
            IReadOnlyList<ulong> sessionRoster, ulong sessionHostSteamId,
            NewcomerStartPointSource startPointSource, ICheckpointPublicationFiles files,
            out NewcomerBaseFacts facts, out string refusal,
            out bool knownLegacyAwaitingImport)
        {
            facts = null;
            knownLegacyAwaitingImport = false;
            refusal = "the selected campaign could not be checked for newcomers";
            if (string.IsNullOrEmpty(catalogRoot) || campaignId == Guid.Empty ||
                storeId == Guid.Empty || selectionGeneration == 0UL || files == null ||
                startPointSource == null ||
                expectedHead == null || expectedHead.CampaignId != campaignId ||
                sessionHostSteamId == 0UL || sessionRoster == null ||
                !TryCanonicalRoster(sessionRoster, out ulong[] roster) ||
                Array.BinarySearch(roster, sessionHostSteamId) < 0)
                return false;
            CheckpointCommittedSnapshot snapshot = null;
            try
            {
                if (!ActiveCampaignSelectionStore.TryReadSelection(catalogRoot, campaignId,
                        files, out ActiveCampaignSelectionRecord selection, out _) ||
                    selection == null || selection.StoreId != storeId ||
                    selection.Generation != selectionGeneration ||
                    !TryResolveStore(catalogRoot, selection, expectedHead,
                        out string storeRoot) ||
                    !CheckpointPublicationStore.TryReadHead(storeRoot, campaignId,
                        out CampaignRevisionReference head, out _) ||
                    head == null || !head.Equals(expectedHead))
                    return Refuse("the campaign is no longer selected at exactly this head",
                        out refusal);
                if (!CheckpointPublicationStore.TryOpenCommitted(storeRoot, head, files,
                        out snapshot, out _) || snapshot == null)
                    return Refuse("the campaign head could not be read", out refusal);
                if (!TryGetNeverEnrolled(snapshot.Manifest, roster, out ulong[] newcomers))
                    return Refuse("the session roster could not be compared with the campaign",
                        out refusal);
                if (newcomers.Length == 0)
                {
                    facts = new NewcomerBaseFacts(catalogRoot, selection, head, 0UL, null,
                        roster, newcomers);
                    refusal = string.Empty;
                    return true;
                }
                if (!TryCheckKnownLegacyAwaitingImport(catalogRoot, selection, head,
                        snapshot, newcomers, files, out knownLegacyAwaitingImport,
                        out string legacyRefusal))
                    return Refuse(legacyRefusal, out refusal);
                if (knownLegacyAwaitingImport)
                {
                    refusal = "a known legacy roster member has no imported personal keeper; fresh enrollment is refused";
                    return false;
                }
                if (!TryReadBaseInputs(head, snapshot, out BaseInputs inputs, out refusal))
                    return Refuse(string.IsNullOrEmpty(refusal)
                        ? "the campaign head could not be read" : refusal, out refusal);
                if (!inputs.Manifest.TryGetCharacter(sessionHostSteamId, out _))
                    return Refuse("the session host has no keeper in this campaign",
                        out refusal);
                if (!TryReadStartPoint(startPointSource, out NewcomerStartPoint startPoint,
                        out refusal))
                    return false;
                facts = new NewcomerBaseFacts(catalogRoot, selection, head,
                    inputs.SavedHost.SteamId, startPoint, roster, newcomers);
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                facts = null;
                refusal = "newcomer detection failed safely: " + ex.GetType().Name;
                return false;
            }
            finally
            {
                try { snapshot?.Dispose(); }
                catch (Exception) { }
            }
        }

        private sealed class LegacyCampaignAncestryEntry
        {
            internal CampaignRevisionReference Reference;
            internal CheckpointManifest Manifest;
        }

        private static bool TryCheckKnownLegacyAwaitingImport(string catalogRoot,
            ActiveCampaignSelectionRecord selection,
            CampaignRevisionReference selectedHead,
            CheckpointCommittedSnapshot selectedSnapshot, ulong[] newcomers,
            ICheckpointPublicationFiles files, out bool knownLegacyAwaitingImport,
            out string refusal)
        {
            knownLegacyAwaitingImport = false;
            refusal = "the legacy conversion catalog could not be checked safely";
            if (string.IsNullOrEmpty(catalogRoot) || selection == null ||
                selection.StoreId == Guid.Empty || selectedHead == null ||
                selectedSnapshot == null || newcomers == null || files == null ||
                !selectedHead.Equals(selectedSnapshot.Reference) ||
                selection.CampaignId != selectedHead.CampaignId ||
                !TryResolveStore(catalogRoot, selection, selectedHead,
                    out string selectedStoreRoot))
            {
                refusal = "the selected campaign store could not be resolved for its legacy claim";
                return false;
            }

            var store = new LegacyConversionStore(catalogRoot, files);
            if (!store.TryReadAllClaims(out List<LegacyConversionClaim> claims,
                    out LegacyConversionStoreFailure claimFailure) || claims == null)
            {
                refusal = "the legacy conversion claim catalog could not be read (" +
                    claimFailure + ")";
                return false;
            }

            var candidates = new List<LegacyConversionClaim>();
            foreach (LegacyConversionClaim claim in claims)
            {
                if (claim == null || claim.Roster == null) continue;
                bool namesAbsentMember = false;
                foreach (ulong newcomer in newcomers)
                    if (newcomer != claim.HostSteamId && claim.Roster.Contains(newcomer))
                    {
                        namesAbsentMember = true;
                        break;
                    }
                if (namesAbsentMember) candidates.Add(claim);
            }
            if (candidates.Count == 0)
            {
                refusal = string.Empty;
                return true;
            }

            // A matching roster claim is already enough to make a fresh keeper
            // unsafe until its relationship to the selected campaign is proven.
            // Preserve this signal on every fail-closed ancestry or record error
            // so running-join callers return Refused rather than NotNewcomer.
            knownLegacyAwaitingImport = true;

            var ancestryByStore = new Dictionary<Guid, List<LegacyCampaignAncestryEntry>>();
            LegacyConversionClaim match = null;
            foreach (LegacyConversionClaim candidate in candidates)
            {
                if (candidate.StoreId == Guid.Empty)
                {
                    refusal = "a legacy claim names an invalid source store";
                    return false;
                }
                if (!ancestryByStore.TryGetValue(candidate.StoreId,
                        out List<LegacyCampaignAncestryEntry> ancestry))
                {
                    string claimStoreRoot = CheckpointReplicaInstallStore.StoreRootPath(
                        catalogRoot, candidate.StoreId);
                    if (!TryReadSelectedCampaignAncestry(selectedStoreRoot,
                            claimStoreRoot, selectedHead, files, out ancestry))
                    {
                        refusal = "the selected campaign's fork or continuation ancestry could not be verified";
                        return false;
                    }
                    ancestryByStore.Add(candidate.StoreId, ancestry);
                }

                bool claimCampaignInAncestry = false;
                for (int i = 0; i < ancestry.Count; i++)
                    if (ancestry[i].Reference.CampaignId == candidate.CampaignId)
                    {
                        claimCampaignInAncestry = true;
                        break;
                    }
                if (!claimCampaignInAncestry) continue;

                byte[] key = candidate.GetKey();
                LegacyConversionStoreFailure scanFailure = LegacyConversionStoreFailure.Missing;
                if (key == null || key.Length != LegacyConversionClaimKey.DigestBytes ||
                    !store.TryScan(candidate.Basename, key, out LegacyConversionScan scan,
                        out scanFailure) || scan == null || scan.Claim == null ||
                    scan.ClaimUnreadable || scan.DoneUnreadable ||
                    !LegacyConversionRecordBytes.SameBytes(candidate.GetEncodedBytes(),
                        scan.Claim.GetEncodedBytes()))
                {
                    refusal = "the related legacy claim or completion record could not be checked (" +
                        scanFailure + ")";
                    return false;
                }

                LegacyCampaignAncestryEntry genesis = null;
                LegacyCampaignAncestryEntry completedHead = null;
                for (int i = 0; i < ancestry.Count; i++)
                {
                    LegacyCampaignAncestryEntry entry = ancestry[i];
                    if (entry.Reference.CampaignId != candidate.CampaignId) continue;
                    if (entry.Reference.Revision == 1UL) genesis = entry;
                    if (scan.Done != null && entry.Reference.Equals(scan.Done.Head))
                        completedHead = entry;
                }
                if (genesis == null ||
                    !LegacyConversionGenesis.TryVerifyFirst(genesis.Manifest, candidate,
                        out _))
                {
                    refusal = "the related campaign origin does not match its legacy roster claim";
                    return false;
                }

                if (scan.Done != null)
                {
                    byte[] claimDigest = LegacySlotEvidence.Sha256(
                        candidate.GetEncodedBytes());
                    if (!LegacyConversionRecordBytes.SameBytes(
                            scan.Done.GetClaimSha256(), claimDigest) ||
                        scan.Done.Head == null ||
                        scan.Done.Head.CampaignId != candidate.CampaignId ||
                        scan.Done.Head.Revision != 2UL || completedHead == null ||
                        !CheckpointManifestCodec.TryGetReference(genesis.Manifest,
                            out CampaignRevisionReference genesisReference, out _) ||
                        !LegacyConversionGenesis.TryVerifySecond(completedHead.Manifest,
                            candidate, genesisReference, out _))
                    {
                        refusal = "the legacy completion head is not bound to its exact campaign ancestry";
                        return false;
                    }
                }

                if (match != null)
                {
                    refusal = "more than one legacy claim names an absent member in this campaign ancestry";
                    return false;
                }
                match = candidate;
            }

            knownLegacyAwaitingImport = match != null;
            refusal = knownLegacyAwaitingImport
                ? "a known legacy roster member has no imported personal keeper; fresh enrollment is refused"
                : string.Empty;
            return true;
        }

        private static bool TryReadSelectedCampaignAncestry(string selectedStoreRoot,
            string claimStoreRoot, CampaignRevisionReference selectedHead,
            ICheckpointPublicationFiles files,
            out List<LegacyCampaignAncestryEntry> ancestry)
        {
            ancestry = null;
            if (string.IsNullOrEmpty(selectedStoreRoot) ||
                string.IsNullOrEmpty(claimStoreRoot) || selectedHead == null ||
                files == null)
                return false;

            var collected = new List<LegacyCampaignAncestryEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            CampaignRevisionReference reference = selectedHead;
            string alternateStoreRoot = string.Equals(selectedStoreRoot, claimStoreRoot,
                    StringComparison.Ordinal) ? null : claimStoreRoot;
            bool requireCurrentHead = true;
            for (int i = 0; i < CampaignHeadChain.MaximumLinks; i++)
            {
                string key = reference.CampaignIdText + ":" + reference.Revision + ":" +
                    reference.ManifestHashText;
                if (!seen.Add(key)) return false;
                if (!TryReadExactCommittedManifest(selectedStoreRoot, alternateStoreRoot,
                        reference, requireCurrentHead, files,
                        out CheckpointManifest manifest))
                    return false;
                requireCurrentHead = false;
                if (manifest == null || manifest.Lineage == null ||
                    manifest.Lineage.CampaignId != reference.CampaignId ||
                    manifest.Lineage.Revision != reference.Revision ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference manifestReference, out _) ||
                    !manifestReference.Equals(reference))
                    return false;
                collected.Add(new LegacyCampaignAncestryEntry
                { Reference = reference, Manifest = manifest });

                CampaignLineage lineage = manifest.Lineage;
                if (lineage.Kind == CampaignLineageKind.NewCampaign)
                {
                    if (lineage.Revision != 1UL || lineage.Parent != null)
                        return false;
                    ancestry = collected;
                    return true;
                }

                CampaignRevisionReference parent = lineage.Parent;
                if (parent == null || parent.Revision == ulong.MaxValue)
                    return false;
                if (lineage.Kind == CampaignLineageKind.Continue)
                {
                    if (parent.CampaignId != reference.CampaignId ||
                        reference.Revision <= 1UL ||
                        parent.Revision + 1UL != reference.Revision)
                        return false;
                }
                else if (lineage.Kind == CampaignLineageKind.Fork)
                {
                    if (reference.Revision != 1UL ||
                        parent.CampaignId == reference.CampaignId)
                        return false;
                }
                else return false;
                reference = parent;
            }
            return false;
        }

        private static bool TryReadExactCommittedManifest(string preferredStoreRoot,
            string alternateStoreRoot, CampaignRevisionReference reference,
            bool requireCurrentHead, ICheckpointPublicationFiles files,
            out CheckpointManifest manifest)
        {
            manifest = null;
            if (TryReadExactCommittedManifestFromStore(preferredStoreRoot, reference,
                    requireCurrentHead, files, out manifest)) return true;
            if (requireCurrentHead || string.IsNullOrEmpty(alternateStoreRoot) ||
                string.Equals(preferredStoreRoot, alternateStoreRoot,
                    StringComparison.Ordinal))
                return false;
            return TryReadExactCommittedManifestFromStore(alternateStoreRoot, reference,
                requireCurrentHead: false, files, out manifest);
        }

        private static bool TryReadExactCommittedManifestFromStore(string storeRoot,
            CampaignRevisionReference reference, bool requireCurrentHead,
            ICheckpointPublicationFiles files, out CheckpointManifest manifest)
        {
            manifest = null;
            if (string.IsNullOrEmpty(storeRoot) || reference == null || files == null ||
                !CheckpointPublicationLease.TryAcquire(storeRoot,
                    out CheckpointPublicationLease lease, out _) || lease == null)
                return false;
            CheckpointCommittedSnapshot snapshot = null;
            CheckpointStagedCandidate verified = null;
            try
            {
                if (requireCurrentHead)
                {
                    if (!CheckpointPublicationStore.TryOpenCommittedUnderLease(storeRoot,
                            reference, files, out snapshot, out _) || snapshot == null ||
                        !snapshot.Reference.Equals(reference))
                        return false;
                    manifest = snapshot.Manifest;
                    return manifest != null;
                }

                if (!CheckpointPublicationStore.TryOpenVerifiedCommittedContainer(
                        storeRoot, reference, files, out verified) || verified == null ||
                    verified.Reference == null || !verified.Reference.Equals(reference))
                    return false;
                manifest = verified.Manifest;
                return manifest != null;
            }
            catch (Exception)
            {
                manifest = null;
                return false;
            }
            finally
            {
                try { verified?.Dispose(); } catch (Exception) { }
                try { snapshot?.Dispose(); } catch (Exception) { }
                try { lease.Dispose(); } catch (Exception) { }
            }
        }

        // The source runs once per facts. A refusal or a throw is a clean
        // refusal that names why no newcomer can be placed.
        private static bool TryReadStartPoint(NewcomerStartPointSource source,
            out NewcomerStartPoint point, out string refusal)
        {
            point = null;
            refusal = "the keeper's house start point could not be read";
            try
            {
                if (!source(out NewcomerStartPoint read, out string reason) || read == null)
                {
                    if (!string.IsNullOrEmpty(reason)) refusal = reason;
                    return false;
                }
                point = read;
                refusal = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                refusal = "the keeper's house start point failed safely: " + ex.GetType().Name;
                return false;
            }
        }

        /// <summary>Reserves the enrollment continuation for exactly these facts.</summary>
        internal static bool TryReserveForFacts(NewcomerBaseFacts facts, Guid operationId, Guid stageId,
            ICheckpointPublicationFiles underlyingFiles, Func<bool> liveOwnerFence,
            out CheckpointPublicationReservation reservation)
        {
            reservation = null;
            return facts != null && TryReserve(facts.CatalogRoot, facts.Selection,
                facts.BaseHead, operationId, stageId, underlyingFiles, liveOwnerFence,
                out reservation);
        }

        /// <summary>
        /// Publishes the enrollment continuation for exactly these facts and
        /// their canonical session roster; see <see cref="TryPublish"/>.
        /// </summary>
        internal static bool TryPublishForFacts(NewcomerBaseFacts facts,
            CheckpointPublicationReservation reservation,
            IReadOnlyList<CampaignNewcomerAdmission> newcomers, Guid enrollmentId,
            object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence, out CampaignNewcomerEnrollmentReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal) =>
            TryPublishForFactsWithIntent(facts, reservation, newcomers, enrollmentId, exactOwner,
                underlyingFiles, liveOwnerFence, null, out receipt, out committedReference,
                out outcomeUncertain, out refusal);

        /// <summary>
        /// The same publication, with the exact newcomer callers' native-slot
        /// recovery owner. The owner seals the continuation's target revision
        /// after staging and before binding; a failure there refuses before any
        /// durable commit or slot write.
        /// </summary>
        internal static bool TryPublishForFactsWithIntent(NewcomerBaseFacts facts,
            CheckpointPublicationReservation reservation,
            IReadOnlyList<CampaignNewcomerAdmission> newcomers, Guid enrollmentId,
            object exactOwner, ICheckpointPublicationFiles underlyingFiles,
            Func<bool> liveOwnerFence,
            CheckpointNativeMaterializationIntentOwner intentOwner,
            out CampaignNewcomerEnrollmentReceipt receipt,
            out CampaignRevisionReference committedReference, out bool outcomeUncertain,
            out string refusal)
        {
            receipt = null;
            committedReference = null;
            outcomeUncertain = false;
            refusal = "the newcomer facts were missing";
            if (facts == null) return false;
            return TryPublishWithIntent(facts.CatalogRoot, facts.Selection, facts.BaseHead,
                reservation, facts.CopyRoster(), newcomers, facts.StartPoint, enrollmentId,
                exactOwner, underlyingFiles, liveOwnerFence, intentOwner, out receipt,
                out committedReference, out outcomeUncertain, out refusal);
        }

        /// <summary>
        /// Builds the Continue owner the newcomer callers seal at publication:
        /// the facts' exact selection, catalog, store and native folder. It is
        /// storage bookkeeping only and grants no selection or gameplay authority.
        /// </summary>
        internal static bool TryCreateMaterializationIntentOwner(NewcomerBaseFacts facts,
            string nativeSaveFolder, out CheckpointNativeMaterializationIntentOwner owner)
        {
            owner = null;
            if (facts == null || facts.Selection == null ||
                string.IsNullOrEmpty(facts.CatalogRoot) ||
                string.IsNullOrEmpty(nativeSaveFolder) ||
                facts.Selection.CampaignId == Guid.Empty ||
                facts.Selection.StoreId == Guid.Empty ||
                facts.Selection.Generation == 0UL)
                return false;
            try
            {
                return CheckpointNativeMaterializationIntentOwner.TryCreateContinue(
                    facts.CatalogRoot,
                    CheckpointReplicaInstallStore.StoreRootPath(facts.CatalogRoot,
                        facts.Selection.StoreId),
                    nativeSaveFolder, facts.Selection.StoreId, facts.Selection,
                    out owner) && owner != null;
            }
            catch (Exception)
            {
                owner = null;
                return false;
            }
        }

        /// <summary>
        /// The never-enrolled members of a session roster for one committed
        /// manifest, in ascending Steam-ID order. Content only: it grants no
        /// enrollment or publication authority.
        /// </summary>
        internal static bool TryGetNeverEnrolled(CheckpointManifest manifest,
            IReadOnlyList<ulong> sessionRoster, out ulong[] neverEnrolled)
        {
            neverEnrolled = null;
            if (manifest == null || sessionRoster == null ||
                !TryCanonicalRoster(sessionRoster, out ulong[] roster))
                return false;
            var missing = new List<ulong>();
            for (int i = 0; i < roster.Length; i++)
                if (!manifest.TryGetCharacter(roster[i], out _)) missing.Add(roster[i]);
            neverEnrolled = missing.ToArray();
            return true;
        }

        /// <summary>
        /// Classifies a refused or failed commit from durable state alone. With
        /// no journal: committed when the head is exactly the staged candidate;
        /// not committed when the base is still the head or the candidate never
        /// reached a committed container (a concurrent publisher moved the head
        /// first). Anything else, including any remaining journal, is uncertain.
        /// </summary>
        private static void ClassifyRefusedCommit(string storeRoot,
            CampaignRevisionReference baseHead, CampaignRevisionReference candidate,
            ICheckpointPublicationFiles files, out CampaignRevisionReference committed,
            out bool uncertain)
        {
            committed = null;
            uncertain = false;
            try
            {
                string journal = CheckpointPublicationStore.JournalPath(storeRoot,
                    baseHead.CampaignId);
                bool journalAbsent = !files.FileExists(journal) && !files.DirectoryExists(journal);
                if (journalAbsent && candidate != null &&
                    CheckpointPublicationStore.TryReadHead(storeRoot, baseHead.CampaignId,
                        out CampaignRevisionReference head, out _) &&
                    head != null && head.Equals(candidate))
                {
                    committed = candidate;
                    return;
                }
                uncertain = !IsRefusedBeforeJournal(storeRoot, baseHead, candidate, files);
            }
            catch (Exception)
            {
                uncertain = true;
            }
        }

        private static bool TryCommitCandidate(string storeRoot,
            CampaignRevisionReference baseHead, CheckpointPublicationReservation reservation,
            CampaignNewcomerEnrollmentFence fence, NativeBootstrapH1FencedFiles fencedFiles,
            ICheckpointPublicationFiles underlyingFiles, CheckpointManifest parent,
            byte[] expectedObligations, CampaignGrantTip expectedTip, CheckpointManifest manifest,
            Dictionary<CheckpointComponentKind, byte[]> components,
            Dictionary<ulong, byte[]> capsules,
            CheckpointCharacterReference[] preparedActive, ulong[] roster,
            CheckpointNativeMaterializationIntentOwner intentOwner,
            ref CampaignRevisionReference candidateReference,
            out CampaignRevisionReference committed, out string refusal)
        {
            committed = null;
            refusal = "the exact enrollment candidate could not be committed";
            CheckpointStagedCandidate candidate = null;
            try
            {
                StageForTest("newcomer stage candidate");
                if (!CheckpointStagingStore.TryStage(storeRoot, reservation.StageId, manifest,
                        component => OpenComponent(components, capsules, component),
                        (ICheckpointStagingFiles)fencedFiles,
                        out candidate, out CheckpointStagingFailure stageFailure) ||
                    candidate == null)
                {
                    refusal = "the exact enrollment candidate could not be staged: " + stageFailure;
                    return false;
                }
                candidateReference = candidate.Reference;

                // Seal the exact target revision before binding: a crash after
                // this point leaves startup recovery the one candidate it may
                // materialize, without widening playable-slot discovery.
                if (intentOwner != null &&
                    !intentOwner.TryPrepare(baseHead, candidateReference,
                        reservation.OperationId, out refusal))
                {
                    refusal = "the newcomer continuation's native-slot recovery intent " +
                        "could not be sealed: " + refusal;
                    return false;
                }

                StageForTest("newcomer bind candidate");
                CheckpointPublicationFailure bindFailure =
                    CheckpointPublicationFailure.StorageFailure;
                if (!fence.IsLiveCurrent() || !fence.IsSelectionCurrent() ||
                    !CheckpointPublicationStore.TryBindCandidate(storeRoot, reservation,
                        candidate, fencedFiles, out bindFailure))
                {
                    refusal = "the exact enrollment candidate could not be bound: " + bindFailure;
                    return false;
                }

                CheckpointPublicationFailure publishFailure =
                    CheckpointPublicationFailure.StorageFailure;
                StageForTest("newcomer publish candidate");
                // The exact grant append tip is asked again under the publication
                // lease, immediately before the durable intent: an append that
                // landed after composition refuses this candidate with no journal.
                CheckpointPreJournalValidation grantTipValidation =
                    (string heldRoot, ICheckpointPublicationFiles heldFiles,
                        out CheckpointPublicationFailure validationFailure) =>
                        TryValidateGrantTipUnderLease(heldRoot, heldFiles, baseHead,
                            candidate.Reference, expectedTip, expectedObligations,
                            out validationFailure);
                bool published = fence.IsLiveCurrent() && fence.IsSelectionCurrent() &&
                    CheckpointPublicationStore.TryPublishWithPreJournalValidation(
                        storeRoot, candidate, parent, baseHead, roster, preparedActive,
                        reservation.OperationId, fencedFiles, grantTipValidation,
                        out committed, out publishFailure);
                if (published && committed != null && committed.Equals(candidate.Reference) &&
                    fence.IsLiveCurrent())
                {
                    refusal = string.Empty;
                    return true;
                }

                // A refusal that wrote no journal and no committed container
                // cannot have committed; report it as a clean refusal.
                if (IsRefusedBeforeJournal(storeRoot, baseHead, candidate.Reference,
                        underlyingFiles))
                {
                    committed = null;
                    refusal = "the enrollment continuation was refused before its journal was written: " +
                        publishFailure;
                    return false;
                }

                StageForTest("newcomer recover candidate");
                fence.EnableExactRecovery(candidate.Reference);
                CheckpointRecoveryOutcome recovery = CheckpointRecoveryOutcome.Ambiguous;
                CampaignRevisionReference recoveredHead = null;
                CheckpointPublicationFailure recoveryFailure =
                    CheckpointPublicationFailure.StorageFailure;
                if (!fence.IsSelectionCurrent() || !fence.IsRecoveryCurrent() ||
                    !CheckpointPublicationStore.TryRecover(storeRoot, baseHead.CampaignId,
                        fencedFiles, out recovery, out recoveredHead, out recoveryFailure) ||
                    recoveredHead == null || !recoveredHead.Equals(candidate.Reference))
                {
                    committed = null;
                    refusal = "exact recovery did not settle on the enrollment candidate";
                    GC.KeepAlive(publishFailure);
                    GC.KeepAlive(recoveryFailure);
                    GC.KeepAlive(recovery);
                    return false;
                }
                committed = recoveredHead;
                refusal = string.Empty;
                return true;
            }
            finally
            {
                try { candidate?.Dispose(); }
                catch (Exception)
                {
                    // Stream disposal re-runs the operation fence. A revoked
                    // owner may reject that check; the first decision stands.
                }
            }
        }

        private static bool IsRefusedBeforeJournal(string storeRoot,
            CampaignRevisionReference baseHead, CampaignRevisionReference candidate,
            ICheckpointPublicationFiles files)
        {
            try
            {
                string journal = CheckpointPublicationStore.JournalPath(storeRoot,
                    baseHead.CampaignId);
                if (files.FileExists(journal) || files.DirectoryExists(journal) ||
                    !CheckpointPublicationStore.TryReadHead(storeRoot, baseHead.CampaignId,
                        out CampaignRevisionReference head, out _) || head == null)
                    return false;
                if (head.Equals(baseHead)) return true;
                // The head moved to something else: this candidate cannot have
                // committed if it never reached its committed container.
                if (candidate == null || head.Equals(candidate)) return false;
                string container = CheckpointPublicationStore.CommittedPath(storeRoot, candidate);
                return !files.FileExists(container) && !files.DirectoryExists(container);
            }
            catch (Exception) { return false; }
        }

        private static bool TryOpenExactContinuation(string storeRoot, Guid storeId,
            CampaignRevisionReference baseHead, CampaignRevisionReference committed,
            ulong[] roster, CampaignNewcomerAdmission[] newcomers,
            NativeBootstrapH1FencedFiles fencedFiles,
            Func<CampaignRevisionReference, bool> canRead,
            out CampaignNewcomerEnrollmentReceipt receipt, out string refusal)
        {
            receipt = null;
            refusal = "the exact committed enrollment continuation could not be reopened";
            CheckpointCommittedSnapshot reopened = null;
            try
            {
                if (committed == null || committed.CampaignId != baseHead.CampaignId ||
                    committed.Revision != baseHead.Revision + 1UL || !canRead(committed) ||
                    !CheckpointPublicationStore.TryOpenCommitted(storeRoot, committed,
                        fencedFiles, out reopened,
                        out CheckpointPublicationFailure openFailure) || reopened == null)
                    return false;
                CheckpointManifest manifest = reopened.Manifest;
                bool exactRoster = manifest != null &&
                    manifest.ActivePlayerCount == roster.Length;
                for (int i = 0; exactRoster && i < roster.Length; i++)
                    exactRoster = manifest.GetActivePlayer(i) == roster[i];
                bool newcomersEnrolled = exactRoster;
                for (int i = 0; newcomersEnrolled && i < newcomers.Length; i++)
                    newcomersEnrolled = manifest.TryGetCharacter(newcomers[i].OwnerSteamId,
                            out CheckpointCharacterReference character) &&
                        character.Revision == 1UL;
                if (!reopened.Reference.Equals(committed) || manifest == null ||
                    manifest.BootstrapPurpose != null || manifest.Lineage == null ||
                    manifest.Lineage.Kind != CampaignLineageKind.Continue ||
                    manifest.Lineage.Parent == null ||
                    !manifest.Lineage.Parent.Equals(baseHead) || !newcomersEnrolled ||
                    !canRead(committed))
                {
                    refusal = "the reopened head was not this enrollment's exact continuation";
                    return false;
                }
                receipt = new CampaignNewcomerEnrollmentReceipt(storeId, baseHead, committed,
                    reopened);
                reopened = null;
                refusal = string.Empty;
                return true;
            }
            finally
            {
                try { reopened?.Dispose(); }
                catch (Exception) { }
            }
        }

        private static bool TryResolveStore(string catalogRoot,
            ActiveCampaignSelectionRecord selection, CampaignRevisionReference baseHead,
            out string storeRoot)
        {
            storeRoot = null;
            if (string.IsNullOrEmpty(catalogRoot) || selection == null ||
                !IsContinuableHead(baseHead) || selection.CampaignId != baseHead.CampaignId ||
                selection.StoreId == Guid.Empty || selection.Generation == 0UL)
                return false;
            try
            {
                storeRoot = CheckpointReplicaInstallStore.StoreRootPath(catalogRoot,
                    selection.StoreId);
                return !string.IsNullOrEmpty(storeRoot);
            }
            catch (Exception)
            {
                storeRoot = null;
                return false;
            }
        }

        /// <summary>
        /// Interval evidence that forbids an empty enrollment interval:
        /// <list type="bullet">
        /// <item>the catalog's active interval anchor or the campaign's interval
        /// storage (the evidence the selection store refuses to mint a lifecycle
        /// over);</item>
        /// <item>the selected lifecycle's birth intent, written before anything
        /// else in a birth;</item>
        /// <item>a lifecycle that is not still Reserved, or cannot be read.</item>
        /// </list>
        /// A birth interrupted before its storage or anchor exists is therefore
        /// still refused. Enrollment seeds alone are not intervals. An unreadable
        /// store counts as evidence here, because an enrollment may not go on
        /// without proof; <see cref="ClassifyInterval"/> keeps the two apart.
        /// </summary>
        internal static bool HasInitializedInterval(string catalogRoot, string storeRoot,
            Guid campaignId, Guid lifecycleId, ICheckpointPublicationFiles files)
            => ClassifyInterval(catalogRoot, storeRoot, campaignId, lifecycleId, files) !=
               ActorOperationIntervalEvidence.Absent;

        /// <summary>
        /// The same look as <see cref="HasInitializedInterval"/> in three answers: the store shows an
        /// interval (or an anchor, its storage, a birth in progress, a lifecycle that is no longer
        /// Reserved), it shows none, or it could not be read. A caller that must tell "there is an
        /// interval" from "I could not look" (a checkpoint that reports why it refused) asks this.
        /// </summary>
        internal static ActorOperationIntervalEvidence ClassifyInterval(string catalogRoot,
            string storeRoot, Guid campaignId, Guid lifecycleId, ICheckpointPublicationFiles files)
        {
            try
            {
                string anchor = ActorOperationIntervalLifecycleStore.CatalogAnchorPath(
                    catalogRoot, campaignId);
                string storage = ActorOperationIntervalLifecycleStore.CampaignStoragePath(
                    storeRoot, campaignId);
                if (files.FileExists(anchor) || files.DirectoryExists(anchor) ||
                    files.FileExists(storage) || files.DirectoryExists(storage))
                    return ActorOperationIntervalEvidence.Present;
                if (lifecycleId != Guid.Empty)
                {
                    string intent = ActorOperationIntervalLifecycleStore.InitializationIntentPath(
                        storeRoot, campaignId, lifecycleId);
                    if (files.FileExists(intent) || files.DirectoryExists(intent))
                        return ActorOperationIntervalEvidence.Present;
                }
                if (!ActorOperationIntervalLifecycleStore.TryReadLifecycle(files, catalogRoot,
                        campaignId, out ActorOperationIntervalLifecycleRecord lifecycle,
                        out _, out bool present))
                    return ActorOperationIntervalEvidence.Unreadable;
                return present && (lifecycle == null ||
                    lifecycle.State != ActorOperationIntervalLifecycleState.Reserved)
                    ? ActorOperationIntervalEvidence.Present
                    : ActorOperationIntervalEvidence.Absent;
            }
            catch (Exception) { return ActorOperationIntervalEvidence.Unreadable; }
        }

        private static bool DistinctOperationIdentity(Guid operationId, Guid stageId) =>
            operationId != Guid.Empty && stageId != Guid.Empty && operationId != stageId;

        private static bool IsContinuableHead(CampaignRevisionReference head) =>
            head != null && head.CampaignId != Guid.Empty && head.Revision != 0UL &&
            head.Revision != ulong.MaxValue;

        private sealed class BaseInputs
        {
            internal CheckpointManifest Manifest;
            internal byte[] NativeData;
            internal byte[] NativeInfo;
            internal byte[] Obligations;
            internal GrantEventLedger GrantEvents;
            internal CheckpointCharacterPositions Positions;
            internal CheckpointCharacterPosition SavedHost;
            internal Dictionary<ulong, byte[]> Capsules;
        }

        private static bool TryReadBaseInputs(CampaignRevisionReference baseHead,
            CheckpointCommittedSnapshot snapshot, out BaseInputs inputs, out string refusal)
        {
            inputs = null;
            refusal = "the base head was not a playable committed campaign revision";
            CheckpointManifest manifest = snapshot?.Manifest;
            if (manifest == null || manifest.Lineage == null ||
                manifest.Lineage.CampaignId != baseHead.CampaignId ||
                manifest.Lineage.Revision != baseHead.Revision ||
                manifest.IsFreshEnrollmentBase || !manifest.HasHistory ||
                manifest.HistoryFrontier == null || manifest.CharacterCount < 1 ||
                manifest.ActivePlayerCount < 1)
                return false;

            byte[] nativeData = ReadRole(snapshot, CheckpointComponentKind.NativeData);
            byte[] nativeInfo = ReadRole(snapshot, CheckpointComponentKind.NativeInfo);
            byte[] positionsBytes = ReadRole(snapshot, CheckpointComponentKind.NativePositions);
            byte[] obligations = ReadRole(snapshot, CheckpointComponentKind.GrantLedger);
            if (nativeData == null || nativeInfo == null || positionsBytes == null ||
                obligations == null)
            {
                refusal = "the exact base head components could not be read";
                return false;
            }

            if (!CampaignObligationsCodec.TryDecode(obligations,
                    out CampaignObligationsBundle bundle, out _) || bundle == null ||
                bundle.CampaignId != baseHead.CampaignId || bundle.GrantEvents == null)
            {
                refusal = "the base head obligations could not be decoded for this campaign";
                return false;
            }

            if (!CheckpointCharacterPositionsCodec.TryDecode(positionsBytes,
                    out CheckpointCharacterPositions positions, out _) || positions == null ||
                positions.PlayerCount != manifest.CharacterCount)
            {
                refusal = "the base head positions did not cover its characters";
                return false;
            }
            CheckpointCharacterPosition savedHost = null;
            for (int i = 0; i < positions.PlayerCount; i++)
            {
                CheckpointCharacterPosition row = positions.GetPlayer(i);
                if (row == null || !row.IsHost) continue;
                if (savedHost != null) return false;
                savedHost = row;
            }
            if (savedHost == null)
            {
                refusal = "the base head has no unique saved-host position";
                return false;
            }

            var capsules = new Dictionary<ulong, byte[]>();
            for (int i = 0; i < manifest.CharacterCount; i++)
            {
                CheckpointCharacterReference character = manifest.GetCharacter(i);
                byte[] capsule = ReadCharacter(snapshot, character);
                if (capsule == null)
                {
                    refusal = "an exact base head capsule could not be read";
                    return false;
                }
                capsules.Add(character.SteamId, capsule);
            }

            inputs = new BaseInputs
            {
                Manifest = manifest,
                NativeData = nativeData,
                NativeInfo = nativeInfo,
                Obligations = obligations,
                GrantEvents = bundle.GrantEvents,
                Positions = positions,
                SavedHost = savedHost,
                Capsules = capsules
            };
            refusal = string.Empty;
            return true;
        }

        private static bool TryFreezeRoster(BaseInputs inputs, NewcomerStartPoint startPoint,
            IReadOnlyList<ulong> sessionRoster,
            IReadOnlyList<CampaignNewcomerAdmission> newcomers, Guid enrollmentId,
            object exactOwner, CampaignRevisionReference baseHead,
            out ulong[] roster, out CampaignNewcomerAdmission[] frozen, out string refusal)
        {
            roster = null;
            frozen = null;
            refusal = "the session roster was not a canonical set of one to four players";
            if (!TryCanonicalRoster(sessionRoster, out ulong[] canonical)) return false;
            // The saved host (the unique persisted host row) need not be in the
            // roster: if it is not, it stays an absent character with its record
            // and row carried verbatim, which the typed reader accepts for a
            // continuation.

            var expected = new List<ulong>();
            for (int i = 0; i < canonical.Length; i++)
                if (!inputs.Manifest.TryGetCharacter(canonical[i], out _))
                    expected.Add(canonical[i]);
            refusal = "the admitted newcomers did not exactly cover the never-enrolled roster members";
            if (expected.Count == 0 || newcomers.Count != expected.Count) return false;

            var byOwner = new SortedDictionary<ulong, CampaignNewcomerAdmission>();
            for (int i = 0; i < newcomers.Count; i++)
            {
                CampaignNewcomerAdmission newcomer = newcomers[i];
                if (newcomer == null || newcomer.OwnerSteamId == 0UL ||
                    !expected.Contains(newcomer.OwnerSteamId) ||
                    byOwner.ContainsKey(newcomer.OwnerSteamId) ||
                    !newcomer.IsBoundTo(exactOwner, enrollmentId, baseHead))
                    return false;
                // Every newcomer starts at the one start point its facts froze,
                // independently of the position the admission carries.
                if (!SameBits(newcomer.X, startPoint.X) ||
                    !SameBits(newcomer.Y, startPoint.Y) ||
                    !SameBits(newcomer.Z, startPoint.Z))
                {
                    refusal = "an admitted newcomer is not at the exact start point of its facts";
                    return false;
                }
                byOwner.Add(newcomer.OwnerSteamId, newcomer);
            }
            if (byOwner.Count != expected.Count) return false;
            frozen = new CampaignNewcomerAdmission[byOwner.Count];
            byOwner.Values.CopyTo(frozen, 0);
            roster = canonical;
            refusal = string.Empty;
            return true;
        }

        private static bool TryCreateComponents(BaseInputs inputs,
            CampaignRevisionReference baseHead, ulong[] roster,
            CampaignNewcomerAdmission[] newcomers, out CheckpointManifest manifest,
            out Dictionary<CheckpointComponentKind, byte[]> components,
            out Dictionary<ulong, byte[]> capsules,
            out CheckpointCharacterReference[] preparedActive, out string refusal)
        {
            manifest = null;
            components = null;
            capsules = null;
            preparedActive = null;
            refusal = "the exact enrollment continuation components were not admitted";
            try
            {
                if (!CampaignLineage.TryContinue(baseHead, out CampaignLineage lineage, out _) ||
                    lineage.Kind != CampaignLineageKind.Continue ||
                    lineage.Revision != baseHead.Revision + 1UL)
                    return false;

                capsules = new Dictionary<ulong, byte[]>();
                var characterList = new List<CheckpointCharacterReference>();
                var prepared = new List<CheckpointCharacterReference>();
                var participants = new List<MutationReceiptParticipantRevision>();
                var positionRows = new List<CheckpointCharacterPosition>();
                CheckpointManifest parent = inputs.Manifest;

                for (int i = 0; i < parent.CharacterCount; i++)
                {
                    CheckpointCharacterReference existing = parent.GetCharacter(i);
                    byte[] capsule = inputs.Capsules[existing.SteamId];
                    if (Array.BinarySearch(roster, existing.SteamId) < 0)
                    {
                        // Absent: the exact record is carried verbatim.
                        capsules.Add(existing.SteamId, capsule);
                        characterList.Add(existing);
                        continue;
                    }
                    if (!TryReframeActive(existing, capsule, out byte[] reframed,
                            out CheckpointCharacterReference advanced, out refusal))
                        return false;
                    capsules.Add(existing.SteamId, reframed);
                    characterList.Add(advanced);
                }

                for (int i = 0; i < newcomers.Length; i++)
                {
                    if (!TryFrameNewcomer(newcomers[i], inputs.GrantEvents,
                            out byte[] capsule, out CheckpointCharacterReference character,
                            out refusal))
                        return false;
                    capsules.Add(newcomers[i].OwnerSteamId, capsule);
                    characterList.Add(character);
                    positionRows.Add(new CheckpointCharacterPosition(
                        newcomers[i].OwnerSteamId, false, newcomers[i].X, newcomers[i].Y,
                        newcomers[i].Z));
                }

                // Existing rows, including the saved-host row, are unchanged.
                for (int i = 0; i < inputs.Positions.PlayerCount; i++)
                    positionRows.Add(inputs.Positions.GetPlayer(i));

                // Receipt participants, records, and rows are canonical only in
                // ascending Steam-ID order.
                positionRows.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
                characterList.Sort((left, right) => left.SteamId.CompareTo(right.SteamId));
                for (int i = 0; i < roster.Length; i++)
                {
                    ulong actor = roster[i];
                    CheckpointCharacterReference child = Find(characterList, actor);
                    if (child == null) return false;
                    prepared.Add(child);
                    MutationReceiptParticipantRevision participant;
                    bool participantCreated = parent.TryGetCharacter(actor,
                            out CheckpointCharacterReference before)
                        ? MutationReceiptParticipantRevision.TryCreate(actor,
                            before.Revision, child.Revision, out participant)
                        : MutationReceiptParticipantRevision.TryCreateEnrollment(actor,
                            out participant);
                    if (!participantCreated || participant == null) return false;
                    participants.Add(participant);
                }

                string savedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                if (!CheckpointCharacterPositionsCodec.TryEncode(inputs.Positions.Slot,
                        savedAtUtc, positionRows, out CheckpointCharacterPositions positions,
                        out _) || positions == null ||
                    !MutationReceipts.TryCreateClosedInterval(baseHead, lineage,
                        participants, ActorOperationJournal.CreateEmpty(),
                        ActorOperationTerminalReceiptSet.CreateEmpty(),
                        out MutationReceipts receipts, out _) ||
                    !MutationReceiptsCodec.TryEncode(receipts, out byte[] mutationBytes, out _))
                    return false;

                byte[] positionBytes = positions.GetEncodedBytes();
                if (!CheckpointBlobReference.TryCreate(CheckpointCharacterPositionsCodec.Version,
                        (ulong)positionBytes.Length, Hash(positionBytes),
                        out CheckpointBlobReference positionReference, out _) ||
                    !CheckpointBlobReference.TryCreate(MutationReceiptsCodec.Version,
                        (ulong)mutationBytes.Length, Hash(mutationBytes),
                        out CheckpointBlobReference mutationReference, out _) ||
                    // The continuation installs the append tip's exact obligations
                    // component, exactly as the complete composer does.
                    !CompleteCheckpointBlob.TryCreate(CampaignObligationsCodec.Version,
                        inputs.Obligations, out CompleteCheckpointBlob obligationsBlob, out _))
                    return false;

                CheckpointCharacterReference[] characters = characterList.ToArray();
                if (!TryCreateWithAppendedHistory(parent, baseHead, lineage,
                        positionReference, obligationsBlob.Reference, mutationReference,
                        characters, roster, out manifest) || manifest == null ||
                    !CheckpointManifestSelection.TryValidate(manifest, parent, baseHead,
                        baseHead, roster, prepared, out _) ||
                    !CheckpointManifestSelection.TryValidateHistoryTransition(manifest,
                        parent, baseHead, out _) ||
                    // The typed reader's own position and interval rules, checked
                    // before anything durable is written.
                    !TypedCheckpointReader.ValidatePositionDescriptors(manifest, positions) ||
                    !TypedCheckpointReader.ValidateMutationReceipts(manifest, parent, receipts) ||
                    !AreReceiptsBound(capsules, inputs.GrantEvents))
                {
                    manifest = null;
                    return false;
                }

                components = new Dictionary<CheckpointComponentKind, byte[]>
                {
                    [CheckpointComponentKind.NativeData] = (byte[])inputs.NativeData.Clone(),
                    [CheckpointComponentKind.NativeInfo] = (byte[])inputs.NativeInfo.Clone(),
                    [CheckpointComponentKind.NativePositions] = positionBytes,
                    [CheckpointComponentKind.GrantLedger] = (byte[])inputs.Obligations.Clone(),
                    [CheckpointComponentKind.MutationReceipts] = mutationBytes
                };
                Dictionary<CheckpointComponentKind, byte[]> ownedComponents = components;
                Dictionary<ulong, byte[]> ownedCapsules = capsules;
                if (!CheckpointContentVerifier.TryVerify(manifest,
                        component => OpenComponent(ownedComponents, ownedCapsules, component),
                        out _, out _))
                {
                    manifest = null;
                    return false;
                }
                preparedActive = prepared.ToArray();
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                manifest = null;
                components = null;
                capsules = null;
                preparedActive = null;
                return false;
            }
        }

        private static bool TryCreateWithAppendedHistory(CheckpointManifest parent,
            CampaignRevisionReference baseHead, CampaignLineage lineage,
            CheckpointBlobReference positionReference,
            CheckpointBlobReference obligationsReference,
            CheckpointBlobReference mutationReference,
            CheckpointCharacterReference[] characters, ulong[] roster,
            out CheckpointManifest manifest)
        {
            manifest = null;
            if (parent.HistoryFrontier == null || obligationsReference == null ||
                !parent.HistoryFrontier.TryAppend(baseHead,
                    out CheckpointHistoryFrontier history, out _, out _))
                return false;
            var peaks = new CheckpointHistoryNode[history.PeakCount];
            for (int i = 0; i < peaks.Length; i++) peaks[i] = history.GetPeak(i);
            // The native bytes are the parent's, so the parent's digest set still describes them.
            // A parent with no set keeps the retained layout (an open decision; see the report).
            if (parent.HasRootMemberDigests)
                return CheckpointManifest.TryCreateWithRootDigests(lineage, parent.NativeData,
                    parent.NativeInfo, positionReference, obligationsReference,
                    mutationReference, characters, roster, parent.HistoryStartRevision, peaks,
                    null, parent.RootMemberDigests, out manifest, out _);
            return CheckpointManifest.TryCreateWithHistory(lineage, parent.NativeData,
                parent.NativeInfo, positionReference, obligationsReference,
                mutationReference, characters, roster, parent.HistoryStartRevision, peaks,
                out manifest, out _);
        }

        /// <summary>
        /// An active existing character advances exactly one revision without
        /// new content: its body and grant receipts are unchanged, and any
        /// owner history is carried byte-for-byte from the exact parent. A
        /// capsule that carries artifact projections is refused rather than
        /// guessed across revisions.
        /// </summary>
        internal static bool TryReframeActive(CheckpointCharacterReference existing,
            byte[] capsule, out byte[] reframed, out CheckpointCharacterReference advanced,
            out string refusal)
        {
            reframed = null;
            advanced = null;
            refusal = "an active existing character could not be re-framed one revision up";
            if (existing.Revision == ulong.MaxValue ||
                !CampaignCharacterRecordCodec.TryDecodeOpaque(capsule,
                    out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                !CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion) ||
                frame.SteamId != existing.SteamId ||
                frame.CharacterRevision != existing.Revision ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(frame.ProfileFormatVersion) ||
                frame.GrantReceipts == null || frame.ArtifactProjections == null)
                return false;
            if (frame.ArtifactProjections.Count != 0)
            {
                refusal = "an active existing character carries artifact projections, which are not re-framed";
                return false;
            }
            ulong revision = existing.Revision + 1UL;
            byte[] body = frame.GetProfileBody();
            var rows = new CampaignCharacterCapsuleGrantReceipt[frame.GrantReceipts.Count];
            for (int i = 0; i < rows.Length; i++) rows[i] = frame.GrantReceipts.GetReceipt(i);
            if (body == null || body.Length == 0 ||
                !CampaignCharacterCapsuleGrantReceipts.TryCreatePassive(existing.SteamId,
                    revision, rows, out CampaignCharacterCapsuleGrantReceipts receipts, out _) ||
                !CampaignCharacterArtifactProjectionSection.CreateEmpty(existing.SteamId,
                    revision, Hash(body),
                    out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                !CampaignCharacterRecordCodec.TryEncodeCapsuleAdvancingExactParent(
                    existing.SteamId, capsule, revision,
                    CampaignCharacterRecordCodec.FormatOfProfileBody(body), body, receipts,
                    artifacts, out CampaignCharacterRecordFrame advancedFrame, out _) ||
                advancedFrame == null ||
                !advancedFrame.TryGetBlobReference(out CheckpointBlobReference blob, out _) ||
                !CheckpointCharacterReference.TryCreate(existing.SteamId, revision, blob,
                    out advanced, out _))
                return false;
            reframed = advancedFrame.GetEncodedBytes();
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Reads the exact base head's personal-grant append tip: the head's own
        /// ledger plus every durable append recorded under that head. A chain that
        /// cannot be replayed, or a tip that names another head or campaign, is
        /// refused before any content is assembled.
        /// </summary>
        private static bool TryReadGrantTip(string storeRoot,
            CampaignRevisionReference baseHead, NativeBootstrapH1FencedFiles files,
            out CampaignGrantTip tip, out string refusal)
        {
            tip = null;
            refusal = "the base head's personal grant append tip could not be read";
            if (string.IsNullOrEmpty(storeRoot) || baseHead == null || files == null)
                return false;
            CampaignGrantAppendFailure failure;
            try
            {
                if (!CampaignGrantAppendStore.TryReadTip(storeRoot, baseHead, files,
                        out tip, out failure) || tip == null)
                {
                    refusal = "the base head's personal grant append tip could not be read: " +
                        failure;
                    return false;
                }
            }
            catch (Exception)
            {
                tip = null;
                return false;
            }
            if (tip.ParentHead == null || !tip.ParentHead.Equals(baseHead) ||
                tip.Ledger == null || tip.Obligations == null ||
                tip.Ledger.CampaignId != baseHead.CampaignId ||
                tip.Obligations.CampaignId != baseHead.CampaignId ||
                tip.EncodedObligations == null || tip.EncodedObligations.Length == 0)
            {
                tip = null;
                refusal = "the base head's personal grant append tip does not belong to this campaign";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Replaces the base head's own obligations and ledger with the append
        /// tip's successor: the campaign ledger plus every personal grant durably
        /// appended under the exact base head. A content-only read keeps the head's
        /// own values; only a publication installs the successor.
        /// </summary>
        private static bool TryApplyGrantTip(BaseInputs inputs, CampaignGrantTip grantTip,
            CampaignRevisionReference baseHead, out string refusal)
        {
            refusal = "the base head's personal grant append tip does not belong to this campaign";
            if (inputs == null || grantTip == null || baseHead == null ||
                grantTip.ParentHead == null || !grantTip.ParentHead.Equals(baseHead) ||
                grantTip.Ledger == null || grantTip.Obligations == null ||
                grantTip.Ledger.CampaignId != baseHead.CampaignId ||
                grantTip.Obligations.CampaignId != baseHead.CampaignId ||
                grantTip.EncodedObligations == null ||
                grantTip.EncodedObligations.Length == 0)
                return false;
            inputs.Obligations = (byte[])grantTip.EncodedObligations.Clone();
            inputs.GrantEvents = grantTip.Ledger;
            refusal = string.Empty;
            return true;
        }

        // The append tip re-read under the publication lease must still be the
        // exact obligations component this candidate installs.
        private static bool TryValidateGrantTipUnderLease(string rootPath,
            ICheckpointPublicationFiles files, CampaignRevisionReference baseHead,
            CampaignRevisionReference candidateHead, CampaignGrantTip expectedTip,
            byte[] expectedObligations, out CheckpointPublicationFailure failure)
        {
            failure = CheckpointPublicationFailure.ContentMismatch;
            if (string.IsNullOrEmpty(rootPath) || files == null || baseHead == null ||
                candidateHead == null || expectedTip == null || expectedTip.ParentHead == null ||
                !expectedTip.ParentHead.Equals(baseHead) || expectedObligations == null ||
                expectedObligations.Length == 0)
                return false;
            CampaignGrantAppendFailure tipFailure;
            CampaignGrantTip tip;
            try
            {
                if (!CampaignGrantAppendStore.TryReadTipUnderLease(rootPath, baseHead, files,
                        expectedTip.ExpiredDropReceipts, expectedTip.ProtectiveCursor,
                        out tip, out tipFailure) || tip == null ||
                    tip.ParentHead == null || !tip.ParentHead.Equals(baseHead) ||
                    tip.EncodedObligations == null ||
                    !BytesEqual(tip.EncodedObligations, expectedObligations))
                {
                    failure = tipFailure == CampaignGrantAppendFailure.HeadChanged
                        ? CheckpointPublicationFailure.HeadMismatch
                        : tipFailure == CampaignGrantAppendFailure.JournalInFlight
                            ? CheckpointPublicationFailure.JournalInFlight
                            : tipFailure == CampaignGrantAppendFailure.StorageFailure
                                ? CheckpointPublicationFailure.StorageFailure
                                : CheckpointPublicationFailure.ContentMismatch;
                    return false;
                }
            }
            catch (Exception)
            {
                failure = CheckpointPublicationFailure.StorageFailure;
                return false;
            }
            if (!CampaignGrantAppendStore.TryPrepareDropRetirementWitnessUnderLease(rootPath,
                    files, baseHead, candidateHead, tip.Obligations.Records,
                    expectedTip.ExpiredDropReceipts, expectedTip.ProtectiveCursor,
                    out CampaignGrantAppendFailure witnessFailure))
            {
                failure = witnessFailure == CampaignGrantAppendFailure.HeadChanged
                    ? CheckpointPublicationFailure.HeadMismatch
                    : witnessFailure == CampaignGrantAppendFailure.StorageFailure
                        ? CheckpointPublicationFailure.StorageFailure
                        : CheckpointPublicationFailure.ContentMismatch;
                return false;
            }
            failure = CheckpointPublicationFailure.None;
            return true;
        }

        /// <summary>
        /// Removes the base head's covered append records once the committed
        /// continuation carries their events. A failure leaves a contiguous
        /// provable prefix and never rolls back the durable head; the committed
        /// ledger still carries the events.
        /// </summary>
        private static void TryRetireCoveredGrantAppends(string storeRoot,
            CampaignRevisionReference baseHead, CampaignRevisionReference committed,
            out int retired, out CampaignGrantAppendFailure failure)
        {
            retired = 0;
            failure = CampaignGrantAppendFailure.InvalidIdentity;
            if (string.IsNullOrEmpty(storeRoot) || baseHead == null || committed == null ||
                committed.CampaignId != baseHead.CampaignId ||
                committed.Revision != baseHead.Revision + 1UL)
                return;
            try
            {
                if (!CampaignGrantAppendStore.TryRetirePublished(storeRoot, baseHead, committed,
                        out retired, out failure))
                    retired = 0;
            }
            catch (Exception)
            {
                retired = 0;
                failure = CampaignGrantAppendFailure.StorageFailure;
            }
        }

        /// <summary>
        /// A newcomer's admitted fresh body framed at revision 1 with one
        /// receipt per grant event already in the campaign ledger: nothing
        /// granted before it joined is owed to it.
        /// </summary>
        private static bool TryFrameNewcomer(CampaignNewcomerAdmission newcomer,
            GrantEventLedger grantEvents, out byte[] capsule,
            out CheckpointCharacterReference character, out string refusal)
        {
            capsule = null;
            character = null;
            refusal = "a newcomer's admitted capsule could not be framed at revision one";
            ulong owner = newcomer.OwnerSteamId;
            if (!CampaignCharacterRecordCodec.TryDecodeOpaque(newcomer.CopyCapsule(),
                    out CampaignCharacterRecordFrame admitted, out _) || admitted == null ||
                admitted.EncodingVersion != CampaignCharacterRecordCodec.CapsuleV2Version ||
                !CampaignCharacterRecordCodec.IsCurrentOrPreviousProfileFormatVersion(admitted.ProfileFormatVersion) ||
                admitted.SteamId != owner || admitted.CharacterRevision != 1UL)
                return false;
            byte[] body = admitted.GetProfileBody();
            if (body == null || body.Length == 0 ||
                !BytesEqual(Hash(body), newcomer.CopyProfileBodyDigest()) ||
                !TrySeedReceipts(owner, grantEvents,
                    out CampaignCharacterCapsuleGrantReceipts receipts) ||
                !CampaignCharacterArtifactProjectionSection.CreateEmpty(owner, 1UL,
                    Hash(body), out CampaignCharacterArtifactProjectionSection artifacts, out _) ||
                !CampaignCharacterRecordCodec.TryEncodeCapsuleV2(owner, 1UL,
                    CampaignCharacterRecordCodec.FormatOfProfileBody(body), body, receipts,
                    artifacts, out CampaignCharacterRecordFrame frame, out _) ||
                frame == null ||
                !frame.TryGetBlobReference(out CheckpointBlobReference blob, out _) ||
                !CheckpointCharacterReference.TryCreate(owner, 1UL, blob,
                    out character, out _))
                return false;
            capsule = frame.GetEncodedBytes();
            refusal = string.Empty;
            return true;
        }

        // Every capsule's receipt rows name exact events of the carried ledger.
        private static bool AreReceiptsBound(Dictionary<ulong, byte[]> capsules,
            GrantEventLedger grantEvents)
        {
            foreach (KeyValuePair<ulong, byte[]> capsule in capsules)
            {
                if (!CampaignCharacterRecordCodec.TryDecodeOpaque(capsule.Value,
                        out CampaignCharacterRecordFrame frame, out _) || frame == null ||
                    frame.GrantReceipts == null ||
                    !frame.GrantReceipts.TryValidateAgainstLedger(grantEvents, out _, out _))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// One revision-1 delivery receipt for every event in the ledger, in
        /// canonical receipt order. Content only: the typed reader still binds
        /// every row to the exact selected ledger.
        /// </summary>
        internal static bool TrySeedReceipts(ulong owner, GrantEventLedger grantEvents,
            out CampaignCharacterCapsuleGrantReceipts receipts)
        {
            receipts = null;
            if (owner == 0UL || grantEvents == null ||
                grantEvents.Count > CampaignCharacterCapsuleGrantReceipts.MaximumReceipts)
                return false;
            var rows = new List<CampaignCharacterCapsuleGrantReceipt>(grantEvents.Count);
            for (int i = 0; i < grantEvents.Count; i++)
            {
                GrantEventRecord grant = grantEvents.GetEvent(i);
                if (grant == null ||
                    !CampaignCharacterCapsuleGrantReceipt.TryCreate(owner,
                        grant.OriginCampaignId, grant.EventId, grant.GetEventDigest(), 1UL,
                        out CampaignCharacterCapsuleGrantReceipt row, out _))
                    return false;
                rows.Add(row);
            }
            rows.Sort(CampaignCharacterCapsuleGrantReceipts.CompareReceipt);
            return CampaignCharacterCapsuleGrantReceipts.TryCreatePassive(owner, 1UL, rows,
                out receipts, out _);
        }

        private static bool TryCanonicalRoster(IReadOnlyList<ulong> source, out ulong[] roster)
        {
            roster = null;
            try
            {
                int count = source.Count;
                if (count < 1 || count > CheckpointManifest.MaxActivePlayers) return false;
                var copy = new ulong[count];
                for (int i = 0; i < count; i++) copy[i] = source[i];
                Array.Sort(copy);
                for (int i = 0; i < copy.Length; i++)
                    if (copy[i] == 0UL || (i > 0 && copy[i] == copy[i - 1])) return false;
                roster = copy;
                return true;
            }
            catch (Exception) { return false; }
        }

        private static CheckpointCharacterReference Find(
            List<CheckpointCharacterReference> characters, ulong steamId)
        {
            for (int i = 0; i < characters.Count; i++)
                if (characters[i].SteamId == steamId) return characters[i];
            return null;
        }

        private static Stream OpenComponent(
            IDictionary<CheckpointComponentKind, byte[]> components,
            IDictionary<ulong, byte[]> capsules,
            CheckpointComponentReference component)
        {
            if (components == null || capsules == null || component == null) return null;
            byte[] payload;
            if (component.Kind == CheckpointComponentKind.CharacterState)
            {
                if (!capsules.TryGetValue(component.SteamId, out payload)) return null;
            }
            else if (!components.TryGetValue(component.Kind, out payload))
                return null;
            return payload == null ? null : new MemoryStream((byte[])payload.Clone(), false);
        }

        private static byte[] ReadRole(CheckpointCommittedSnapshot snapshot,
            CheckpointComponentKind kind)
        {
            CheckpointManifest manifest = snapshot.Manifest;
            for (int i = 0; i < manifest.ComponentCount; i++)
            {
                CheckpointComponentReference component = manifest.GetComponent(i);
                if (component.Kind != kind) continue;
                using (Stream source = snapshot.OpenComponentRead(component))
                    return ReadBounded(source, component.Blob.ByteLength);
            }
            return null;
        }

        private static byte[] ReadCharacter(CheckpointCommittedSnapshot snapshot,
            CheckpointCharacterReference character)
        {
            if (character == null) return null;
            using (Stream source = snapshot.OpenCharacterRead(character.SteamId))
                return ReadBounded(source, character.State.ByteLength);
        }

        private static byte[] ReadBounded(Stream source, ulong declaredLength)
        {
            if (source == null || declaredLength == 0UL ||
                declaredLength > CheckpointManifest.MaxNativeDataBytes)
                return null;
            var bytes = new byte[(int)declaredLength];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = source.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0) return null;
                offset += read;
            }
            return source.ReadByte() < 0 ? bytes : null;
        }

        private static byte[] Hash(byte[] value)
        {
            using (SHA256 algorithm = SHA256.Create()) return algorithm.ComputeHash(value);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static bool SameBits(float left, float right) =>
            BitConverter.ToInt32(BitConverter.GetBytes(left), 0) ==
            BitConverter.ToInt32(BitConverter.GetBytes(right), 0);

        private static bool Refuse(string reason, out string refusal)
        {
            refusal = reason;
            return false;
        }
    }

    internal sealed class CampaignNewcomerEnrollmentReceipt : IDisposable
    {
        private CheckpointCommittedSnapshot snapshot;

        internal CampaignNewcomerEnrollmentReceipt(Guid storeId,
            CampaignRevisionReference baseHead, CampaignRevisionReference reference,
            CheckpointCommittedSnapshot ownedSnapshot)
        {
            StoreId = storeId;
            BaseHead = baseHead ?? throw new ArgumentNullException(nameof(baseHead));
            Reference = reference ?? throw new ArgumentNullException(nameof(reference));
            snapshot = ownedSnapshot ?? throw new ArgumentNullException(nameof(ownedSnapshot));
        }

        internal Guid StoreId { get; }
        internal CampaignRevisionReference BaseHead { get; }
        internal CampaignRevisionReference Reference { get; }
        internal CheckpointCommittedSnapshot Snapshot => snapshot;

        /// <summary>
        /// The base head's covered personal-grant append records this commit
        /// retired. A retirement failure is reported here and leaves every record
        /// provable and retryable; it never revives or rolls back the head.
        /// </summary>
        internal int RetiredGrantAppends { get; private set; }
        internal CampaignGrantAppendFailure GrantRetirementFailure { get; private set; }

        internal void SetGrantRetirement(int retired, CampaignGrantAppendFailure failure)
        {
            RetiredGrantAppends = retired < 0 ? 0 : retired;
            GrantRetirementFailure = failure;
        }

        public void Dispose()
        {
            CheckpointCommittedSnapshot owned = snapshot;
            snapshot = null;
            try { owned?.Dispose(); }
            catch (Exception)
            {
                // Retirement is unconditional cleanup; the immutable reference
                // remains durable evidence and never revives a retired owner.
            }
        }
    }

    /// <summary>
    /// Live currency for one enrollment operation: the caller's owner fence on
    /// every guarded storage step, plus the campaign's exact local selection at
    /// every phase boundary (reading it takes the catalog lease, so it never
    /// runs inside a guarded step). After an uncertain publication only the
    /// exact transaction (journal or committed head) of this operation may
    /// continue recovery.
    /// </summary>
    internal sealed class CampaignNewcomerEnrollmentFence
    {
        private readonly string catalogRoot;
        private readonly string storeRoot;
        private readonly ActiveCampaignSelectionRecord selection;
        private readonly CampaignRevisionReference baseHead;
        private readonly Guid operationId;
        private readonly Guid stageId;
        private readonly Func<bool> liveFence;
        private readonly ICheckpointPublicationFiles files;
        private CampaignRevisionReference recoveryReference;
        private bool recoveryEnabled;

        internal CampaignNewcomerEnrollmentFence(string ownedCatalogRoot,
            string ownedStoreRoot, ActiveCampaignSelectionRecord exactSelection,
            CampaignRevisionReference exactBaseHead, Guid exactOperationId,
            Guid exactStageId, Func<bool> ownedLiveFence,
            ICheckpointPublicationFiles ownedFiles)
        {
            catalogRoot = ownedCatalogRoot;
            storeRoot = ownedStoreRoot;
            selection = exactSelection;
            baseHead = exactBaseHead;
            operationId = exactOperationId;
            stageId = exactStageId;
            liveFence = ownedLiveFence;
            files = ownedFiles;
        }

        internal bool IsCurrent() => recoveryEnabled ? IsRecoveryCurrent() : IsLiveCurrent();

        /// <summary>
        /// The campaign is still locally selected at exactly the captured
        /// store and generation, with no selection transaction in flight.
        /// </summary>
        internal bool IsSelectionCurrent()
        {
            try
            {
                return selection != null && files != null &&
                    ActiveCampaignSelectionStore.TryReadSelection(catalogRoot,
                        selection.CampaignId, files,
                        out ActiveCampaignSelectionRecord current, out _) &&
                    current != null && current.CampaignId == selection.CampaignId &&
                    current.StoreId == selection.StoreId &&
                    current.Generation == selection.Generation;
            }
            catch (Exception) { return false; }
        }

        internal bool IsLiveCurrent()
        {
            try
            {
                return liveFence != null && !string.IsNullOrEmpty(storeRoot) &&
                    baseHead != null && files != null && liveFence();
            }
            catch (Exception) { return false; }
        }

        internal void EnableExactRecovery(CampaignRevisionReference reference)
        {
            recoveryReference = reference;
            recoveryEnabled = reference != null && baseHead != null &&
                operationId != Guid.Empty && stageId != Guid.Empty &&
                reference.CampaignId == baseHead.CampaignId &&
                reference.Revision == baseHead.Revision + 1UL;
        }

        internal bool IsRecoveryCurrent()
        {
            if (!recoveryEnabled || files == null || recoveryReference == null) return false;
            try
            {
                return IsExactRecoveryTransactionPresent();
            }
            catch (Exception) { return false; }
        }

        private bool IsExactRecoveryTransactionPresent()
        {
            string journalPath = CheckpointPublicationStore.JournalPath(storeRoot,
                baseHead.CampaignId);
            if (files.DirectoryExists(journalPath)) return false;
            if (files.FileExists(journalPath))
            {
                byte[] bytes;
                using (Stream stream = files.OpenRead(journalPath))
                {
                    if (stream == null || !stream.CanRead || !stream.CanSeek ||
                        stream.Length < 5 ||
                        stream.Length > CheckpointPublicationJournal.MaxEncodedSize)
                        return false;
                    bytes = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0) throw new EndOfStreamException();
                        offset += read;
                    }
                }
                return CheckpointPublicationJournal.TryDecode(bytes,
                        out CheckpointPublicationJournal journal, out _) &&
                    journal.OperationId == operationId &&
                    journal.StageId == stageId &&
                    journal.ExpectedParent != null &&
                    journal.ExpectedParent.Equals(baseHead) &&
                    !journal.IsFork && journal.ObservedSourceHead == null &&
                    journal.Candidate.Equals(recoveryReference);
            }

            return CheckpointPublicationStore.TryReadHead(storeRoot, baseHead.CampaignId,
                       out CampaignRevisionReference head, out _) &&
                head != null && head.Equals(recoveryReference);
        }

        // In recovery mode this deliberately ignores the live owner fence, so a
        // receipt for the exact committed candidate is still minted; the
        // caller must recheck its own owner before acting on it.
        internal bool CanReadCommitted(CampaignRevisionReference reference)
        {
            if (reference == null || recoveryEnabled && !reference.Equals(recoveryReference))
                return false;
            return recoveryEnabled ? IsRecoveryCurrent() : IsLiveCurrent();
        }
    }
}
