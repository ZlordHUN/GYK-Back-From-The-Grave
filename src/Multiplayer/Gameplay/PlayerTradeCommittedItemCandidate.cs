using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A committed trade item prepared from the exact frozen offer JSON and bound
    /// to a content digest of the tree the trade manager will install.
    /// Preparation requires the exact offer JSON to match the ordered
    /// raw-document fingerprint captured by PlayerTradeCommitReceipt, then
    /// compares two bounded decodes and refuses unequal outputs. The fingerprint
    /// proves input identity only; it does not prove faithful decoding, so two
    /// identical deterministic substitutions of one document can pass. The
    /// manager rechecks the prepared tree against the sealed digest before each
    /// native insertion or overflow drop. This is content/document evidence,
    /// not sender, session, recipient or campaign-head authority:
    /// PlayerTradeCommitReceipt and RequireCommitCharacter continue to pin those.
    /// </summary>
    internal sealed class PlayerTradeCommittedItemCandidate
    {
        private readonly Item item;
        private readonly byte[] digest;
        private readonly ulong recipient;

        private PlayerTradeCommittedItemCandidate(Item item, byte[] digest, ulong recipient)
        {
            this.item = item;
            this.digest = digest;
            this.recipient = recipient;
        }

        internal Item Item => item;

        /// <summary>The exact destination character this candidate was prepared for.</summary>
        internal ulong Recipient => recipient;

        /// <summary>
        /// Requires the frozen offer string to match the raw-document fingerprint
        /// captured by the receipt, then materializes it twice and compares the
        /// bounded decoded outputs. The first tree is prepared for the trade; the
        /// second is used only for comparison. This proves the input is the
        /// receipt's document, but does not independently prove faithful decoding.
        /// </summary>
        internal static bool TryPrepare(string itemJson,
            ItemDocumentFingerprint expectedDocument, ulong recipient,
            out PlayerTradeCommittedItemCandidate candidate,
            out ItemCandidateBindingFailure failure)
        {
            candidate = null;
            failure = ItemCandidateBindingFailure.UnspecifiedCandidate;
            if (string.IsNullOrEmpty(itemJson) || expectedDocument == null ||
                recipient == 0UL)
                return false;
            if (!expectedDocument.Matches(itemJson, null))
            {
                failure = ItemCandidateBindingFailure.DocumentFingerprintMismatch;
                return false;
            }

            try
            {
                if (!TryDecode(itemJson, out Item prepared, out failure) ||
                    !TryDecode(itemJson, out Item document, out failure))
                    return false;
                var sourceEquippedAs = prepared.equipped_as;
                prepared.equipped_as = default;
                document.equipped_as = default;
                if (!ItemContentDigest.TryCompute(prepared, out byte[] preparedDigest,
                        out failure))
                    return false;
                if (!ItemContentDigest.TryCompute(document, out byte[] documentDigest,
                        out ItemCandidateBindingFailure documentFailure))
                {
                    failure = documentFailure;
                    return false;
                }
                if (!SameBytes(preparedDigest, documentDigest))
                {
                    candidate = null;
                    failure = ItemCandidateBindingFailure.DocumentMismatch;
                    return false;
                }

                // The two decoded outputs can agree while both are a wrong
                // deterministic materialization of the exact input. Serialize the
                // admitted tree through the native serializer, restoring the
                // source equipment field only for this proof, and require the
                // native item state to equal the captured source document.
                bool nativeSerialized;
                try
                {
                    prepared.equipped_as = sourceEquippedAs;
                    nativeSerialized = ItemNativeDocumentFingerprint.TryCreate(
                        prepared, ItemOwnershipContext.SteamIdCharacterState,
                        out ItemNativeDocumentFingerprint nativeFingerprint, out _) &&
                        nativeFingerprint.Matches(itemJson, null);
                }
                finally
                {
                    prepared.equipped_as = default;
                }
                if (!nativeSerialized)
                {
                    candidate = null;
                    failure = ItemCandidateBindingFailure.NativeDecodeMismatch;
                    return false;
                }

                candidate = new PlayerTradeCommittedItemCandidate(
                    prepared, preparedDigest, recipient);
                failure = ItemCandidateBindingFailure.None;
                return true;
            }
            catch (Exception)
            {
                candidate = null;
                failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
                return false;
            }
        }

        /// <summary>
        /// Recomputes the prepared tree's admitted content immediately before a
        /// native sink. A callback that changed a value, atom, child slot or
        /// expression after preparation refuses here; it cannot undo a mutation
        /// that already returned.
        /// </summary>
        /// <summary>
        /// The destination-character pin is checked at the sink in addition to the
        /// receipt's session/revision identity. A candidate list prepared for one
        /// recipient cannot be delivered to another.
        /// </summary>
        internal bool MatchesRecipient(ulong currentRecipient)
            => currentRecipient != 0UL && currentRecipient == recipient;

        internal bool IsContentCurrent(out ItemCandidateBindingFailure failure)
        {
            failure = ItemCandidateBindingFailure.CandidateChanged;
            if (item == null) return false;
            if (!ItemContentDigest.TryCompute(item, out byte[] current,
                    out ItemCandidateBindingFailure digestFailure))
            {
                failure = digestFailure;
                return false;
            }
            if (!SameBytes(current, digest))
            {
                failure = ItemCandidateBindingFailure.CandidateChanged;
                return false;
            }
            failure = ItemCandidateBindingFailure.None;
            return true;
        }

        private static bool TryDecode(string itemJson, out Item item,
            out ItemCandidateBindingFailure failure)
        {
            item = null;
            failure = ItemCandidateBindingFailure.UnspecifiedCandidate;
            try
            {
                if (!BoundedItemJson.TryDeserialize(itemJson,
                        emptyCreatesDefaultItem: false,
                        ItemOwnershipContext.SteamIdCharacterState,
                        out item, out _) || item == null)
                    return false;
                failure = ItemCandidateBindingFailure.None;
                return true;
            }
            catch (Exception)
            {
                item = null;
                failure = ItemCandidateBindingFailure.UnsupportedNativeShape;
                return false;
            }
        }

        private static bool SameBytes(byte[] left, byte[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }
    }
}
