using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The native candidate a client prepared from a host-authored chest result
    /// on a typed-campaign session, bound to what it was prepared for: its exact
    /// admitted content, the chest object whose contents it replaces, and the
    /// campaign head the operation was admitted under
    /// (<c>ItemCandidateBinding</c>).
    /// <para>
    /// Preparing the candidate seals it, and sealing is native candidate
    /// admission: every node's runtime subtype and parameter bag are audited,
    /// every <c>SmartExpression</c> passes <c>ItemExpressionAdmission</c> (shape,
    /// finite values, cache against text), and the tree stays inside the audited
    /// bounds. Nothing is evaluated. A candidate that cannot be sealed is never
    /// installed. The digest covers the decoded tree, not the JSON spelling, so
    /// child items that arrived as raw-quoted native <c>_serialized_data</c> and
    /// as canonical escaped arrays are one candidate when they decode alike.
    /// </para>
    /// <para>
    /// The comparison answers one question: is the object about to be installed
    /// still the content that was sealed, for the same chest, under the same
    /// head? <see cref="IsCurrent"/> asks it with a fresh chest resolution and a
    /// fresh head read, inside the pre-sink window; <see cref="IsContentCurrent"/>
    /// repeats the content half as the last check, after the final
    /// callback-capable reader. It is a comparison, not authority and not a
    /// receipt: it does not prove the sender, the operation or any worker
    /// custody (the continuing fence does), it does not show a change that was
    /// reverted between two comparisons, and it cannot undo a mutation.
    /// </para>
    /// </summary>
    internal sealed class ChestResultCandidate
    {
        // A production result supplies the decoder bound to the exact current
        // registered chest. This lets the comparison pass understand the
        // dedicated chest tree envelope while retaining the old strict decoder
        // for source-linked callers that exercise ordinary Item JSON only.
        internal delegate bool DocumentDecoder(
            string json,
            bool rootSecondaryCarried,
            Func<bool> isCurrent,
            out Item item,
            out string error);

        private readonly Item candidate;
        private readonly object destination;
        private readonly CampaignRevisionReference admittedHead;
        private readonly ItemInstallTarget target;
        private readonly ItemCandidateBinding binding;
        private readonly ItemProducerClaim nativeClaim;
        private readonly uint operationId;
        private readonly Func<CampaignRevisionReference> readHead;
        private readonly Func<bool> bindingCurrent;

        private ChestResultCandidate(
            Item candidate,
            object destination,
            CampaignRevisionReference admittedHead,
            in ItemInstallTarget target,
            ItemCandidateBinding binding,
            ItemProducerClaim nativeClaim,
            uint operationId,
            Func<CampaignRevisionReference> readHead,
            Func<bool> bindingCurrent)
        {
            this.candidate = candidate;
            this.destination = destination;
            this.admittedHead = admittedHead;
            this.target = target;
            this.binding = binding;
            this.nativeClaim = nativeClaim;
            this.operationId = operationId;
            this.readHead = readHead;
            this.bindingCurrent = bindingCurrent;
        }

        /// <summary>
        /// Seals the finished candidate and compares it with a separate bounded
        /// decode of the unchanged received wire strings. `itemJson` and
        /// `secondaryItemJsons` are not re-serialized; decoding uses the same
        /// ownership context and secondary-slot rules as `ApplyChestWgoEntry`.
        /// The offered documents must first match the ordered raw-document
        /// fingerprint `expectedDocument` captured for this operation. The
        /// second decoded output is compared with the sealed tree. This binds the
        /// offered input strings and checks agreement between the two decoded
        /// trees; it does not independently prove that either decode faithfully
        /// materialized unchanged input. Unequal outputs, different input,
        /// unreadable input or a binding loss refuses before the pre-sink window.
        /// It is not sender or operation authority; the continuing fence supplies
        /// that.
        /// </summary>
        internal static bool TryPrepare(
            Item candidate,
            object destination,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            Func<bool> bindingCurrent,
            string itemJson,
            IList<string> secondaryItemJsons,
            ItemDocumentFingerprint expectedDocument,
            uint operationId,
            out ChestResultCandidate prepared,
            out string refusal)
        {
            return TryPrepare(
                candidate, destination, admittedHead, readHead,
                bindingCurrent, itemJson, secondaryItemJsons,
                expectedDocument, operationId, campaignChestTree: false,
                decoder: null,
                out prepared, out refusal);
        }

        internal static bool TryPrepare(
            Item candidate,
            object destination,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            Func<bool> bindingCurrent,
            string itemJson,
            IList<string> secondaryItemJsons,
            ItemDocumentFingerprint expectedDocument,
            uint operationId,
            bool campaignChestTree,
            DocumentDecoder decoder,
            out ChestResultCandidate prepared,
            out string refusal)
        {
            if (operationId == 0U)
            {
                prepared = null;
                refusal = "the chest candidate needs the operation identity";
                return false;
            }
            if (!TryPrepareDecodedCore(candidate, destination, admittedHead, readHead,
                    bindingCurrent, operationId, out prepared, out refusal))
                return false;

            if (!DocumentMatches(prepared, itemJson, secondaryItemJsons,
                    expectedDocument, bindingCurrent, campaignChestTree,
                    decoder, out refusal))
            {
                prepared = null;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Seals an already-decoded candidate. This overload performs native
        /// admission and content/destination/head binding but does not compare
        /// against a separate decode of the received document; production lanes
        /// must use the document overload above.
        /// </summary>
        internal static bool TryPrepareDecoded(
            Item candidate,
            object destination,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            Func<bool> bindingCurrent,
            out ChestResultCandidate prepared,
            out string refusal)
            => TryPrepareDecodedCore(candidate, destination, admittedHead, readHead,
                bindingCurrent, 0U, out prepared, out refusal);

        private static bool TryPrepareDecodedCore(
            Item candidate,
            object destination,
            CampaignRevisionReference admittedHead,
            Func<CampaignRevisionReference> readHead,
            Func<bool> bindingCurrent,
            uint operationId,
            out ChestResultCandidate prepared,
            out string refusal)
        {
            prepared = null;
            refusal = "the chest candidate needs its content, destination, admitted head and readers";
            if (candidate == null || destination == null || admittedHead == null ||
                admittedHead.CampaignId == Guid.Empty || readHead == null ||
                bindingCurrent == null)
                return false;

            // A shared chest belongs to the campaign, not to one character.
            refusal = "the chest candidate's install target could not be built";
            if (!ItemInstallTarget.TryCreate(
                    ItemOwnershipContext.CampaignWorldState,
                    admittedHead.CampaignId,
                    0UL,
                    out ItemInstallTarget target,
                    out ItemProducerFailure _))
                return false;

            ItemCandidateBinding binding;
            ItemCandidateBindingFailure failure;
            try
            {
                if (!ItemCandidateBinding.TrySeal(
                        candidate, in target, destination, admittedHead,
                        out binding, out failure))
                {
                    refusal = "the chest candidate could not be sealed: " +
                        ItemCandidateBinding.Describe(failure);
                    return false;
                }
            }
            catch (Exception)
            {
                refusal = "the chest candidate could not be sealed: unexpected failure";
                return false;
            }

            if (!IsBindingCurrent(bindingCurrent))
            {
                refusal = "the admitted campaign binding changed while the chest candidate was sealed";
                return false;
            }

            // Read the producer claim from the sealed tree itself, not from the
            // received documents. The continuing fence holds the claim derived
            // from the encoded entry; the two must describe the same worker set
            // before anything is installed. Reading the claim runs no native
            // serialization callback and evaluates no expression.
            ItemProducerClaim nativeClaim;
            try
            {
                if (!NativeItemStateBoundary.TryClaim(candidate, out nativeClaim,
                        out string claimError))
                {
                    refusal = "the chest candidate's native producer claim could not be read" +
                        (string.IsNullOrEmpty(claimError) ? string.Empty : ": " +
                            BoundedDetail(claimError));
                    return false;
                }
                if (!ItemProducerCustodyPolicy.TryValidateClaim(in nativeClaim,
                        out ItemProducerFailure claimFailure))
                {
                    refusal = "the chest candidate's native producer claim is not admissible: " +
                        ItemProducerCustodyPolicy.Describe(claimFailure);
                    return false;
                }
            }
            catch (Exception)
            {
                refusal = "the chest candidate's native producer claim could not be read: unexpected failure";
                return false;
            }
            if (!IsBindingCurrent(bindingCurrent))
            {
                refusal = "the admitted campaign binding changed while the native producer claim was read";
                return false;
            }
            prepared = new ChestResultCandidate(
                candidate, destination, admittedHead, in target, binding, nativeClaim,
                operationId, readHead, bindingCurrent);
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// The producer claim read from the sealed native tree immediately after
        /// sealing. It is descriptive, caller-owned data, never a receipt: the
        /// continuing fence compares its worker identities with the claim derived
        /// from the received entry. The separate decoded-output comparison does
        /// not independently prove original-document equivalence. Treat the
        /// returned value's array as read-only.
        /// </summary>
        internal ItemProducerClaim NativeProducerClaim => nativeClaim;

        /// <summary>
        /// The exact operation identity this candidate was prepared for. The
        /// handler checks it in the final pre-sink callback, so a candidate
        /// prepared for another result cannot be installed into this sink.
        /// </summary>
        internal bool MatchesOperation(uint currentOperationId)
            => currentOperationId != 0U && currentOperationId == operationId;

        /// <summary>
        /// Requires the offered documents to match the ordered raw-document
        /// fingerprint captured before native preparation, then decodes them a
        /// second time and requires its content digest to equal the sealed tree's.
        /// The raw fingerprint proves that the offered strings match the captured
        /// operation input; the digest compares the sealed tree with a second
        /// decode. Neither check independently proves that the decoder faithfully
        /// materialized unchanged input. Secondary slots follow
        /// `ApplyChestWgoEntry`: an empty string is a null native slot, everything
        /// else is decoded with `emptyCreatesDefaultItem:false`, and the list is
        /// always attached.
        /// </summary>
        private static bool DocumentMatches(ChestResultCandidate prepared,
            string itemJson, IList<string> secondaryItemJsons,
            ItemDocumentFingerprint expectedDocument,
            Func<bool> bindingCurrent, bool campaignChestTree,
            DocumentDecoder decoder,
            out string refusal)
        {
            refusal = "the received chest document is absent";
            if (prepared == null || string.IsNullOrEmpty(itemJson) ||
                expectedDocument == null || bindingCurrent == null)
                return false;

            try
            {
                // Snapshot the exact received slots before any callback-capable
                // decode, so a callback cannot change the documents being proven.
                IList<string> secondaryDocuments = secondaryItemJsons == null
                    ? null : new List<string>(secondaryItemJsons);
                if (!expectedDocument.Matches(itemJson, secondaryDocuments))
                {
                    refusal = "the received chest document is not the original " +
                        "operation input: " + ItemCandidateBinding.Describe(
                            ItemCandidateBindingFailure.DocumentFingerprintMismatch);
                    return false;
                }
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed before the received chest document was decoded";
                    return false;
                }
                Item document;
                string error;
                bool decoded = decoder == null
                    ? BoundedItemJson.TryDeserializeGuarded(itemJson,
                        emptyCreatesDefaultItem: false,
                        ItemOwnershipContext.CampaignWorldState,
                        bindingCurrent, out document, out error)
                    : decoder(itemJson, true, bindingCurrent,
                        out document, out error);
                if (!decoded || document == null)
                {
                    refusal = "the received chest document could not be decoded" +
                        (string.IsNullOrEmpty(error) ? string.Empty : ": " +
                            BoundedDetail(error));
                    return false;
                }

                var secondary = new List<Item>();
                if (secondaryDocuments != null)
                {
                    for (int i = 0; i < secondaryDocuments.Count; i++)
                    {
                        string secondaryJson = secondaryDocuments[i];
                        if (string.IsNullOrEmpty(secondaryJson))
                        {
                            secondary.Add(null);
                            continue;
                        }
                        Item child;
                        string secondaryError;
                        bool childDecoded = decoder == null
                            ? BoundedItemJson.TryDeserializeGuarded(secondaryJson,
                                emptyCreatesDefaultItem: false,
                                ItemOwnershipContext.CampaignWorldState,
                                bindingCurrent, out child, out secondaryError)
                            : decoder(secondaryJson, false, bindingCurrent,
                                out child, out secondaryError);
                        if (!childDecoded || child == null)
                        {
                            refusal = "a received chest secondary document could not be decoded" +
                                (string.IsNullOrEmpty(secondaryError) ? string.Empty : ": " +
                                    BoundedDetail(secondaryError));
                            return false;
                        }
                        secondary.Add(child);
                    }
                }
                document.secondary_inventory = secondary;

                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed while the received chest document was decoded";
                    return false;
                }
                if (!prepared.binding.MatchesContent(document,
                        out ItemCandidateBindingFailure documentFailure))
                {
                    refusal = documentFailure == ItemCandidateBindingFailure.DocumentMismatch
                        ? "the chest candidate does not match the received document: " +
                            ItemCandidateBinding.Describe(documentFailure)
                        : "the received chest document could not be compared: " +
                            ItemCandidateBinding.Describe(documentFailure);
                    return false;
                }
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed while the received chest document was compared";
                    return false;
                }

                // The decoded-output comparison above can still pass when the
                // same unchanged document is deterministically mapped to a wrong
                // native tree. Compare the admitted tree back to the accepted
                // source representation. Ordinary entries retain the historical
                // semantic native-JSON comparison. The dedicated chest marker
                // has its own bounded writer and stays on its exact byte grammar.
                if (campaignChestTree)
                {
                    if (!TryMatchCampaignChestSerialization(
                            prepared.candidate, itemJson, secondaryDocuments,
                            bindingCurrent, out string campaignError))
                    {
                        refusal = "the admitted chest candidate does not match its " +
                            "accepted source tree" +
                            (string.IsNullOrEmpty(campaignError) ? string.Empty :
                                ": " + BoundedDetail(campaignError));
                        return false;
                    }
                    if (!IsBindingCurrent(bindingCurrent))
                    {
                        refusal = "the admitted campaign binding changed while the chest tree was compared";
                        return false;
                    }
                    refusal = string.Empty;
                    return true;
                }

                if (!ItemNativeDocumentFingerprint.TryCreate(prepared.candidate,
                        ItemOwnershipContext.CampaignWorldState,
                        out ItemNativeDocumentFingerprint nativeDocument,
                        out string nativeError))
                {
                    refusal = "the admitted chest candidate could not be serialized " +
                        "for source comparison" +
                        (string.IsNullOrEmpty(nativeError) ? string.Empty : ": " +
                            BoundedDetail(nativeError));
                    return false;
                }
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed while the chest native document was serialized";
                    return false;
                }
                if (!nativeDocument.Matches(itemJson, secondaryDocuments))
                {
                    refusal = "the admitted chest candidate does not match its " +
                        "accepted source item state: " + ItemCandidateBinding.Describe(
                            ItemCandidateBindingFailure.NativeDecodeMismatch);
                    return false;
                }
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed while the chest native document was compared";
                    return false;
                }
                refusal = string.Empty;
                return true;
            }
            catch (Exception)
            {
                refusal = "the received chest document could not be decoded or compared";
                return false;
            }
        }

        private static bool TryMatchCampaignChestSerialization(
            Item item, string itemJson, IList<string> secondaryItemJsons,
            Func<bool> isCurrent, out string error)
        {
            error = "the campaign chest tree could not be serialized";
            if (item == null || isCurrent == null || !IsBindingCurrent(isCurrent) ||
                !BoundedNestedSecondaryItemJson.TrySerializeCampaignChestRoot(
                    item, isCurrent, out string serializedRoot, out error) ||
                !string.Equals(serializedRoot, itemJson, StringComparison.Ordinal) ||
                !IsBindingCurrent(isCurrent))
                return false;

            List<Item> itemSecondary = item.secondary_inventory;
            int expectedCount = secondaryItemJsons == null ? 0 : secondaryItemJsons.Count;
            int actualCount = itemSecondary == null ? 0 : itemSecondary.Count;
            if (actualCount != expectedCount)
            {
                error = "the campaign chest root secondary slot count changed";
                return false;
            }
            for (int i = 0; i < actualCount; i++)
            {
                if (!IsBindingCurrent(isCurrent))
                {
                    error = "the campaign chest binding changed during serialization";
                    return false;
                }
                if (!BoundedNestedSecondaryItemJson.TrySerializeCampaignChestItem(
                        itemSecondary[i], isCurrent, out string childJson,
                        out error) ||
                    !string.Equals(childJson, secondaryItemJsons[i],
                        StringComparison.Ordinal) ||
                    !IsBindingCurrent(isCurrent))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "a campaign chest secondary document changed";
                    return false;
                }
            }
            error = string.Empty;
            return IsBindingCurrent(isCurrent);
        }

        private const int MaximumRefusalDetailCharacters = 512;

        private static string BoundedDetail(string detail)
        {
            if (string.IsNullOrEmpty(detail)) return string.Empty;
            return detail.Length <= MaximumRefusalDetailCharacters
                ? detail : detail.Substring(0, MaximumRefusalDetailCharacters);
        }

        /// <summary>
        /// The pre-sink comparison. <paramref name="currentDestination"/> is the
        /// chest as the caller resolves it now, and the head is read now: a
        /// replaced chest, an advanced head or changed content all refuse. Any
        /// throw is a refusal.
        /// </summary>
        internal bool IsCurrent(object currentDestination, out string refusal)
        {
            refusal = "the chest candidate could not be compared";
            try
            {
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding is no longer current";
                    return false;
                }

                CampaignRevisionReference head;
                try { head = readHead(); }
                catch (Exception) { head = null; }
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding changed while the head was read";
                    return false;
                }

                return Compare(currentDestination, head, out refusal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// The last comparison, run after the final callback-capable reader: the
        /// candidate must still hold the sealed content. The destination and the
        /// head are the sealed ones, so only the content can differ here; the
        /// caller's final target pin covers the chest itself.
        /// </summary>
        internal bool IsContentCurrent(out string refusal)
        {
            refusal = "the chest candidate could not be compared";
            try
            {
                if (!IsBindingCurrent(bindingCurrent))
                {
                    refusal = "the admitted campaign binding is no longer current";
                    return false;
                }
                return Compare(destination, admittedHead, out refusal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool Compare(
            object currentDestination,
            CampaignRevisionReference currentHead,
            out string refusal)
        {
            if (!binding.Matches(
                    candidate, in target, currentDestination, currentHead,
                    out ItemCandidateBindingFailure failure))
            {
                refusal = "the chest candidate no longer matches what was sealed: " +
                    ItemCandidateBinding.Describe(failure);
                return false;
            }
            if (!IsBindingCurrent(bindingCurrent))
            {
                refusal = "the admitted campaign binding changed during the comparison";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        private static bool IsBindingCurrent(Func<bool> bindingCurrent)
        {
            try { return bindingCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
