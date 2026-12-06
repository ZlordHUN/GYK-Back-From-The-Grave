using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using InventoryWgoEntry = GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec.WgoEntry;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        // Builds the continuing campaign fence for one host-authored chest entry
        // on a typed session. The lease carries the head and enrollment that were
        // authenticated through its exact transport and session; the entry's own
        // worker claims are derived by a pure walk of its encoded trees, before
        // any native Item is constructed. The sealed native tree's claim must
        // equal that set before the sink (the result handler compares it), so a
        // registry answer describes the tree that is actually installed. A
        // claim-free entry reads no worker registry. Nothing here installs or
        // mutates anything.
        //
        // Two passive predicates leave here, and they answer different
        // questions. attemptCurrent is "is this exact admitted attempt still
        // alive": the result handler uses it as its continuation, so a false
        // answer ends the handler without settling anything. custodyCurrent is
        // attemptCurrent plus everything about the worker registry: the exact
        // registry object captured here and the retained evidence of the
        // latest resolution. Only the fence and the sealed candidate use it,
        // and both report their refusal to the handler, which withholds the
        // entry and still settles the actor's own move. Nothing about the
        // worker registry, neither a changed record nor a replaced registry
        // object, may be read as "the attempt is over".
        private bool TryCreateChestResultFence(
            OperationV3Lease lease,
            InventoryWgoEntry entry,
            out ChestResultApplyFence fence,
            out Func<bool> attemptCurrent,
            out Func<bool> custodyCurrent,
            out string refusal)
        {
            fence = null;
            attemptCurrent = null;
            custodyCurrent = null;
            refusal = "the chest result has no typed campaign binding";
            if (lease == null || entry == null || !lease.TypedCampaignSession)
                return false;
            CampaignOperationBinding binding = lease.CampaignBinding;
            if (binding == null)
            {
                refusal = "the typed campaign head could not be authenticated for this operation";
                return false;
            }

            if (!TryCollectChestEntryWorkerClaims(entry, out long[] claims))
            {
                refusal = "the chest entry's worker claims could not be derived";
                return false;
            }
            bool checkRegistry = claims.Length > 0;
            object registry = null;
            if (checkRegistry)
            {
                registry = MainGame.me?.save?.workers;
                if (registry == null)
                {
                    refusal = "the live worker registry is unavailable";
                    return false;
                }
            }

            // One holder per fence keeps the registry evidence of the latest
            // successful resolution for the custody predicate below. A claim-free
            // entry has no holder and reads no registry.
            ChestResultWorkerEvidence workerEvidence = checkRegistry
                ? new ChestResultWorkerEvidence(
                    binding.AdmittedHead.CampaignId, claims)
                : null;
            Func<bool> attempt = () => IsChestResultBindingPassiveCurrent(
                lease, binding);
            Func<bool> custody = () => IsChestResultCustodyPassiveCurrent(
                lease, binding, checkRegistry, registry, workerEvidence);
            if (!ChestResultApplyFence.TryCreate(
                    binding.AdmittedHead,
                    binding.ReadCurrentHead,
                    claims,
                    checkRegistry
                        ? (Func<long[], bool>)(requested =>
                            ResolveChestResultWorkers(
                                binding, requested, workerEvidence))
                        : null,
                    custody,
                    out fence,
                    out refusal))
                return false;
            attemptCurrent = attempt;
            custodyCurrent = custody;
            return true;
        }

        // The worker-registry evidence of one chest-result fence. Each successful
        // resolution replaces the retained evidence with that resolution's own
        // capture; a failed resolution marks the holder refused for good, so a
        // later successful read can never revive a fence that already failed.
        // The holder is per fence and holds no game object other than through the
        // evidence the resolver published.
        private sealed class ChestResultWorkerEvidence
        {
            private readonly Guid campaignId;
            private readonly long[] claims;
            private WorkerSync.CampaignWorkerRegistryEvidence evidence;
            private bool refused;

            internal ChestResultWorkerEvidence(Guid campaignId, long[] claims)
            {
                this.campaignId = campaignId;
                this.claims = claims == null ? new long[0] : (long[])claims.Clone();
            }

            internal bool Refused => refused;

            internal void Refuse()
            {
                refused = true;
                evidence = null;
            }

            internal void Retain(WorkerSync.CampaignWorkerRegistryEvidence resolved)
            {
                if (refused || resolved == null)
                {
                    Refuse();
                    return;
                }
                evidence = resolved;
            }

            // Callback-free: the retained capture only. Before the first
            // successful resolution there is nothing to compare; the custody
            // predicate's own registry-identity check still applies then.
            internal bool IsCurrent()
            {
                if (refused) return false;
                return evidence == null ||
                    evidence.IsCurrentFor(campaignId, claims);
            }
        }

        // "Is this exact admitted attempt still alive." Passive and
        // callback-free: the exact admitted attempt and the exact enrollment
        // (still registered, still bound to this transport and session). It
        // performs no head read, no registry resolution and no Steam or native
        // query, and it deliberately does not look at the worker registry at
        // all, neither its contents nor its object identity: the handler reads
        // a false answer as the end of the attempt and settles nothing, and a
        // registry change is a custody question that must be answered.
        private bool IsChestResultBindingPassiveCurrent(
            OperationV3Lease lease,
            CampaignOperationBinding binding)
        {
            return IsOperationV3LeasePassiveCurrent(lease) &&
                ReferenceEquals(lease.CampaignBinding, binding) &&
                lease.Subtype == ChestMoveResult && !lease.LocalIsHost &&
                binding.IsPassiveCurrent();
        }

        // "May this entry still be installed on the strength of its worker
        // custody." The attempt predicate above and, for a claim-bearing entry,
        // the exact worker registry object captured with the fence plus the
        // holder: once a resolution has succeeded, that resolution's retained
        // registry evidence must be current (same roots, same worker records,
        // same allocator), and a fence whose resolution ever failed stays
        // refused. Passive and callback-free like the attempt predicate. Only
        // the fence and the sealed candidate hold it; each reports a false
        // answer as a refusal before mutation, never as the end of the attempt.
        // A replaced registry object (a host worker-list update landing inside
        // the handler) is therefore withheld and settled like a changed record.
        private bool IsChestResultCustodyPassiveCurrent(
            OperationV3Lease lease,
            CampaignOperationBinding binding,
            bool checkRegistry,
            object registry,
            ChestResultWorkerEvidence workerEvidence)
        {
            return IsChestResultBindingPassiveCurrent(lease, binding) &&
                (!checkRegistry ||
                 (ReferenceEquals(MainGame.me?.save?.workers, registry) &&
                  workerEvidence != null && workerEvidence.IsCurrent()));
        }

        // Native candidate preparation of a typed chest result: the finished Item
        // tree is sealed to its content, to the chest it is about to replace and
        // to the head this lease was admitted under. The offered input strings
        // must match the ordered raw-document fingerprint captured for this
        // operation, then a second decode is compared with the sealed tree.
        // Those checks bind the offered strings and compare the two decoded
        // trees; they do not independently prove that either decode faithfully
        // materialized unchanged input. Sealing admits every node and expression
        // without evaluating anything. Only the lease's own binding can seal, so
        // a session with no authenticated head seals nothing. The candidate
        // holds the custody predicate (never the handler's attempt predicate),
        // so stale worker-registry evidence refuses at the seal, at the
        // pre-sink comparison and at the last content comparison, and each of
        // those refusals is reported to the handler.
        private static bool TryPrepareChestResultCandidate(
            OperationV3Lease lease,
            Func<bool> custodyCurrent,
            Item prepared,
            WorldGameObject chest,
            string itemJson,
            IList<string> secondaryItemJsons,
            ItemDocumentFingerprint expectedDocument,
            uint operationId,
            out ChestResultCandidate candidate,
            out string refusal)
        {
            candidate = null;
            CampaignOperationBinding binding = lease?.CampaignBinding;
            if (binding == null || !lease.TypedCampaignSession)
            {
                refusal = "the chest result has no typed campaign binding to seal the candidate to";
                return false;
            }
            ChestResultCandidate.DocumentDecoder decodeForRegisteredChest =
                (string json, bool rootSecondaryCarried,
                    Func<bool> isCurrent, out Item item, out string error) =>
                    TryDeserializeCampaignItemForTarget(
                        json, chest, rootSecondaryCarried,
                        emptyCreatesDefaultItem: false, isCurrent,
                        out item, out error);
            bool campaignChestTree = IsCampaignChestItemTreeDocument(itemJson);
            for (int i = 0; !campaignChestTree &&
                    secondaryItemJsons != null && i < secondaryItemJsons.Count; i++)
                campaignChestTree = IsCampaignChestItemTreeDocument(
                    secondaryItemJsons[i]);
            return ChestResultCandidate.TryPrepare(
                prepared,
                chest,
                binding.AdmittedHead,
                binding.ReadCurrentHead,
                custodyCurrent,
                itemJson,
                secondaryItemJsons,
                expectedDocument,
                operationId,
                campaignChestTree,
                decodeForRegisteredChest,
                out candidate,
                out refusal);
        }

        // The pre-sink comparison reads the chest and the head afresh: a chest
        // replaced in the registry, an advanced head or a changed candidate all
        // refuse. Both reads are callback-capable; the target pin that follows in
        // the apply path covers them.
        private static bool IsChestResultCandidateCurrent(
            InventoryWgoEntry entry,
            ChestResultCandidate candidate,
            Func<bool> isCurrent,
            out string refusal)
        {
            refusal = "the chest candidate was never sealed";
            if (candidate == null)
                return false;
            WorldGameObject chest = ResolveWgo(entry, isCurrent);
            return candidate.IsCurrent(chest, out refusal);
        }

        // Membership alone is not custody: the registry answer is bound to the
        // exact head the operation was admitted under, and every claimed identity
        // must come back resolved for that campaign. The retained registry
        // evidence of a successful answer goes to the fence's holder, which the
        // custody predicate rechecks after every later callback-capable read; any
        // failure, including a throw, marks the holder refused for good. A
        // holder that a re-entrant resolution refused while this one was still
        // running answers false here too, whatever this resolution found.
        private static bool ResolveChestResultWorkers(
            CampaignOperationBinding binding, long[] requested,
            ChestResultWorkerEvidence workerEvidence)
        {
            if (workerEvidence == null) return false;
            bool resolved = false;
            WorkerSync.CampaignWorkerRegistryEvidence evidence = null;
            ItemWorkerCustody custody = default(ItemWorkerCustody);
            try
            {
                CampaignRevisionReference admitted = binding.AdmittedHead;
                resolved = !workerEvidence.Refused &&
                    WorkerSync.TryResolveCampaignWorkerCustody(
                        admitted.CampaignId,
                        requested,
                        admitted,
                        binding.ReadCurrentHead,
                        out custody,
                        out evidence,
                        out string _) &&
                    custody.Resolved && custody.CampaignId == admitted.CampaignId &&
                    custody.CoversAll(requested) &&
                    evidence != null;
                if (resolved) workerEvidence.Retain(evidence);
            }
            finally
            {
                if (!resolved) workerEvidence.Refuse();
            }
            return resolved && !workerEvidence.Refused;
        }

        private static bool TryCollectChestEntryWorkerClaims(
            InventoryWgoEntry entry, out long[] claims)
        {
            claims = new long[0];
            var builder = new ItemProducerClaimBuilder();
            if (!TryAddChestEntryClaim(entry.ItemJson, builder,
                    rootSecondaryCarried: true))
                return false;
            List<string> secondary = entry.SecondaryItemJsons;
            for (int i = 0; secondary != null && i < secondary.Count; i++)
            {
                // A null native slot is carried as an empty string.
                if (string.IsNullOrEmpty(secondary[i]))
                    continue;
                if (!TryAddChestEntryClaim(secondary[i], builder,
                        rootSecondaryCarried: false))
                    return false;
            }
            if (!builder.TryBuild(out ItemProducerClaim aggregate,
                    out ItemProducerFailure _))
                return false;
            claims = aggregate.WorkerIds ?? new long[0];
            return true;
        }

        private static bool TryAddChestEntryClaim(
            string json, ItemProducerClaimBuilder builder,
            bool rootSecondaryCarried)
        {
            return TryValidateCampaignChestOrOrdinaryItemTree(
                    json, rootSecondaryCarried,
                    out ItemProducerClaim claim, out string _) &&
                builder.TryAdd(in claim, out ItemProducerFailure _);
        }

        // WP-8 (decision 28): the campaign head the client admitted when this move began, read again. Only a client
        // binds a head; a host's move is decided natively and is not checked here, so it is always admitted.
        private static bool IsChestCampaignHeadStillAdmitted(ChestMoveCapture capture)
        {
            ActorOperationSessionBinding session = capture?.LocalAuthority?.Session;
            if (capture == null || session == null)
                return false;
            if (session.Role != ActorOperationSessionRole.Client)
                return true;
            return IsChestCampaignHeadStillAdmitted(capture.AdmittedCampaignBinding, session);
        }

        // WP-8 (decision 28): the head admitted when the move began, compared at result apply with the head this result
        // captured on receipt. It reads no head: the receipt capture and the fence's own reads already cover the window
        // after receipt. A move that began with no typed campaign is admitted only while the receipt still sees none, and
        // a move bound at its begin is admitted only while the receipt reads the same head. A receipt that cannot read a
        // head is a mismatch.
        private static bool IsChestBeginHeadStillAdmittedAtResult(ChestMoveCapture pending, OperationV3Lease lease)
        {
            if (lease == null)
                return false;
            if (pending.AdmittedCampaignBinding == null)
                return !lease.TypedCampaignSession;
            CampaignRevisionReference begin = pending.AdmittedCampaignBinding.AdmittedHead;
            CampaignRevisionReference receipt = lease.CampaignBinding?.AdmittedHead;
            return begin != null && receipt != null && receipt == begin;
        }

        // Mirrors PlayerTradeManager.CaptureCampaignHead. It is the client's own view only: no wire field carries it.
        private static CampaignOperationBindingStatus CaptureChestCampaignHead(
            ActorOperationSessionBinding session, out CampaignOperationBinding head)
        {
            head = null;
            return session == null
                ? CampaignOperationBindingStatus.Refused
                : ActiveCampaignEnrollmentCoordinator.TryCaptureSessionHeadBinding(
                    SteamP2PManager.Instance, session, out head);
        }

        // Mirrors PlayerTradeManager.IsCampaignHeadStillAdmitted. Callback-capable: the head read may cross storage
        // callbacks. A move that began with no typed campaign is admitted only while none is bound.
        private static bool IsChestCampaignHeadStillAdmitted(
            CampaignOperationBinding admitted, ActorOperationSessionBinding session)
        {
            if (session == null)
                return false;
            if (admitted == null)
                return CaptureChestCampaignHead(session, out _) ==
                    CampaignOperationBindingStatus.NoTypedCampaign;
            if (admitted.AdmittedHead == null || !admitted.IsPassiveCurrent())
                return false;
            CampaignRevisionReference current = admitted.ReadCurrentHead();
            return current != null && current == admitted.AdmittedHead;
        }

        // ---- Host side: which chest instance a withdrawal removes ----

        // The ordinary (not campaign) reasons of a withdrawal that cannot name
        // its instance. They are the handler's existing texts.
        private const string ChestWithdrawalUnavailableReason =
            "item is no longer available";
        private const string ChestWithdrawalInvalidCountReason =
            "invalid item count";
        private const string ChestWithdrawalInvalidItemReason =
            "invalid item";

        // Same-id candidates one withdrawal serializes at most (top level and
        // bags together). A chest is bounded by its own inventory size; this
        // only keeps the loop bounded whatever the native list holds.
        private const int MaximumChestWithdrawalCandidates = 1024;

        // Native removal of a non-stackable item (Item.RemoveItemNoCheck,
        // stack_count == 1) takes the instance it is handed only when it is
        // that exact object, and otherwise the LAST slot with the same item
        // id. The host's decoded request item is a fresh object, so a chest
        // holding two hammers of different wear lost the last one whichever
        // the client took, while the client's optimistic delta moved the
        // other: one duplicated, one gone. The client freezes the moved
        // instance's own native document, and the chest revision token hashes
        // the whole chest document, so when the token matched the chest holds
        // an instance with exactly that state. This picks that instance, in
        // the top-level list or one bag level (the places native removal
        // searches), by the native item-state fingerprint of the request
        // document, so the handler can hand native the exact object.
        //
        // Stackable units are fungible and keep the by-id removal. The
        // candidate serialization is callback-capable: the handler pins its
        // lease and the chest again before it uses the answer.
        //
        // Typed-campaign session: a withdrawal that names no instance is
        // refused. A non-stackable item whose count is not one, an item with
        // no definition, and a document that matches no instance all fail
        // closed and are answered with an ordinary rejected verdict. Session
        // with no typed campaign: nothing is ever refused here. When no
        // exact instance is found (or the count is not one) the old by-id
        // removal stays. The flag is the request lease's TypedCampaignSession;
        // a host chest-request lease does not capture it yet, so today every
        // host request takes the untyped path and the typed one is ready for
        // the lease that will set it.
        //
        // The fingerprint is the native Item serializer's view of the chest's
        // own instance, so a candidate the serializer cannot represent never
        // matches. A typed withdrawal of such an item is refused, answered,
        // with nothing lost.
        private static bool TrySelectChestWithdrawalInstance(
            bool typedCampaignSession,
            Item decoded,
            int count,
            string requestJson,
            List<Item> chestInventory,
            Func<bool> isCurrent,
            out Item instance,
            out Item bag,
            out List<Item> sourceItems,
            out int sourceIndex,
            out string reason)
        {
            instance = null;
            bag = null;
            sourceItems = null;
            sourceIndex = -1;
            reason = string.Empty;
            ItemDefinition definition = decoded?.definition;
            bool nonStackable = definition != null && definition.stack_count == 1;
            if (IsCampaignChestItemTreeDocument(requestJson))
            {
                if (definition == null || count <= 0 || decoded.value != count)
                {
                    reason = ChestWithdrawalInvalidCountReason;
                    return false;
                }
                if (FindChestWithdrawalInstance(
                        decoded.id, requestJson, chestInventory, isCurrent,
                        out instance, out bag, out sourceItems, out sourceIndex))
                    return true;
                reason = ChestWithdrawalUnavailableReason;
                return false;
            }
            if (typedCampaignSession)
            {
                if (definition == null)
                {
                    reason = ChestWithdrawalInvalidItemReason;
                    return false;
                }
                if (!nonStackable)
                    return true;
                if (count != 1)
                {
                    reason = ChestWithdrawalInvalidCountReason;
                    return false;
                }
            }
            else if (!nonStackable || count != 1)
            {
                return true;
            }

            if (FindChestWithdrawalInstance(
                    decoded.id, requestJson, chestInventory, isCurrent,
                    out instance, out bag, out sourceItems, out sourceIndex))
                return true;
            if (!typedCampaignSession)
                return true;
            reason = ChestWithdrawalUnavailableReason;
            return false;
        }

        private static bool FindChestWithdrawalInstance(
            string itemId,
            string requestJson,
            List<Item> chestInventory,
            Func<bool> isCurrent,
            out Item instance,
            out Item bag,
            out List<Item> sourceItems,
            out int sourceIndex)
        {
            instance = null;
            bag = null;
            sourceItems = null;
            sourceIndex = -1;
            if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(requestJson) ||
                chestInventory == null)
                return false;

            int inspected = 0;
            for (int i = 0; i < chestInventory.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item candidate = chestInventory[i];
                if (candidate == null || candidate.IsEmpty() || candidate.id != itemId)
                    continue;
                if (++inspected > MaximumChestWithdrawalCandidates)
                    return false;
                if (!ChestWithdrawalCandidateMatches(
                        candidate, requestJson, isCurrent))
                    continue;
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                instance = candidate;
                sourceItems = chestInventory;
                sourceIndex = i;
                return true;
            }

            for (int i = 0; i < chestInventory.Count; i++)
            {
                if (!IsCurrentOrUnscoped(isCurrent)) return false;
                Item holder = chestInventory[i];
                if (holder == null || holder.IsEmpty() || !holder.is_bag)
                    continue;
                List<Item> inner = holder.inventory;
                if (inner == null)
                    continue;
                for (int j = 0; j < inner.Count; j++)
                {
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                    Item candidate = inner[j];
                    if (candidate == null || candidate.IsEmpty() || candidate.id != itemId)
                        continue;
                    if (++inspected > MaximumChestWithdrawalCandidates)
                        return false;
                    if (!ChestWithdrawalCandidateMatches(
                            candidate, requestJson, isCurrent))
                        continue;
                    if (!IsCurrentOrUnscoped(isCurrent)) return false;
                    instance = candidate;
                    bag = holder;
                    sourceItems = inner;
                    sourceIndex = j;
                    return true;
                }
            }
            return false;
        }

        private static bool ChestWithdrawalCandidateMatches(
            Item candidate, string requestJson, Func<bool> isCurrent)
        {
            try
            {
                if (IsCampaignChestItemTreeDocument(requestJson))
                {
                    return BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                            candidate, isCurrent, out string candidateJson,
                            out string _) &&
                        IsCurrentOrUnscoped(isCurrent) &&
                        string.Equals(candidateJson, requestJson,
                            StringComparison.Ordinal);
                }
                return ItemNativeDocumentFingerprint.TryCreate(
                        candidate,
                        ItemOwnershipContext.CampaignWorldState,
                        out ItemNativeDocumentFingerprint fingerprint,
                        out string _) &&
                    fingerprint.Matches(requestJson, null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // The instance chosen above, still in the exact container it was
        // found in, by reference. Passive: no native call and no callback.
        // Checked immediately before RemoveItem, after the callback-capable
        // reads that follow the selection. Native would otherwise fall back to
        // "the last slot with that id", which is the wrong-item removal this
        // selection exists to prevent.
        private static bool IsChestWithdrawalInstanceHeld(
            List<Item> chestInventory, Item instance, Item bag,
            List<Item> sourceItems, int sourceIndex)
        {
            if (chestInventory == null || instance == null || sourceItems == null ||
                sourceIndex < 0 || sourceIndex >= sourceItems.Count ||
                !ReferenceEquals(sourceItems[sourceIndex], instance))
                return false;
            if (bag != null)
            {
                if (!ContainsChestReference(chestInventory, bag) ||
                    bag.IsEmpty() || !bag.is_bag ||
                    !ReferenceEquals(bag.inventory, sourceItems))
                    return false;
            }
            else if (!ReferenceEquals(sourceItems, chestInventory))
            {
                return false;
            }
            return true;
        }

        // Nested item-tree requests name one complete serialized item. Remove
        // that exact item from the exact list/index selected above; native
        // RemoveItem can instead consume a later same-id stack. The caller has
        // already performed the full lease/WGO currentness check. Its passive
        // predicate has no callback-capable registry lookup, so after the
        // bounded content serialization the final checks and RemoveAt are one
        // uninterrupted mutation sequence.
        private static bool TryRemoveExactCampaignChestWithdrawal(
            List<Item> chestInventory,
            Item instance,
            Item bag,
            List<Item> sourceItems,
            int sourceIndex,
            string requestJson,
            Func<bool> isPassiveCurrent)
        {
            if (isPassiveCurrent == null || !isPassiveCurrent() ||
                !IsChestWithdrawalInstanceHeld(
                    chestInventory, instance, bag, sourceItems, sourceIndex) ||
                !BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                    instance, () => true, out string currentJson, out string _) ||
                !string.Equals(currentJson, requestJson, StringComparison.Ordinal) ||
                !BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                    instance, () => true, out string confirmedJson, out string _) ||
                !string.Equals(confirmedJson, currentJson, StringComparison.Ordinal) ||
                !isPassiveCurrent() ||
                !IsChestWithdrawalInstanceHeld(
                    chestInventory, instance, bag, sourceItems, sourceIndex))
                return false;

            sourceItems.RemoveAt(sourceIndex);
            return true;
        }

        private static bool ContainsChestReference(List<Item> items, Item target)
        {
            if (items == null || target == null)
                return false;
            for (int i = 0; i < items.Count; i++)
                if (ReferenceEquals(items[i], target))
                    return true;
            return false;
        }
    }
}
