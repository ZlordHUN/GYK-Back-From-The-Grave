using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The identity of one accepted remote-owned choice: the fields that a
    /// <c>DialogueBranchChoice</c> is keyed by (menu owner, menu generation and
    /// answer id), plus the menu index and the chooser. It is kept as plain
    /// values because this file is also built without that type. It grants
    /// nothing, starts nothing and is never read to decide anything.
    ///
    /// A paid answer also carries the digest of the price it charged, read from
    /// the session receipt that was filed before the debit. The digest is empty
    /// for an answer that charges nothing. Like the rest of the identity it is
    /// record only.
    /// </summary>
    public sealed class DialogueBranchIdentity
    {
        public DialogueBranchIdentity(
            ulong menuOwnerSteamId,
            ulong menuGeneration,
            int choiceIndex,
            string answerId,
            ulong chooserSteamId,
            string priceDigest = null)
        {
            MenuOwnerSteamId = menuOwnerSteamId;
            MenuGeneration = menuGeneration;
            ChoiceIndex = choiceIndex;
            AnswerId = answerId;
            ChooserSteamId = chooserSteamId;
            PriceDigest = priceDigest ?? string.Empty;
        }

        public ulong MenuOwnerSteamId { get; }
        public ulong MenuGeneration { get; }
        public int ChoiceIndex { get; }
        public string AnswerId { get; }
        public ulong ChooserSteamId { get; }

        /// <summary>The ordered price digest of a paid answer; empty when the answer charged nothing.</summary>
        public string PriceDigest { get; }

        /// <summary>True when the receipt filed before the debit named a price.</summary>
        public bool IsPaid => PriceDigest.Length != 0;

        /// <summary>True when every field names a real owner, menu, answer and chooser.</summary>
        public bool IsValid =>
            MenuOwnerSteamId != 0UL && MenuGeneration != 0UL &&
            ChooserSteamId != 0UL && !string.IsNullOrEmpty(AnswerId);
    }

    /// <summary>
    /// Record-only shadow of the dialogue owner state that DialogueSync keeps in
    /// its compatibility slots. It files each dialogue start, advance, answer and
    /// end under the peer that made it, in a <see cref="DialogueSessionLedger"/>,
    /// and it reports where its view of the current owner disagrees with the
    /// slots.
    ///
    /// Nothing reads a result here to decide anything in play. The shadow sends
    /// nothing, applies nothing to the game and leaves the slots as they are. A
    /// divergence is a log line, written at most once per peer per shadow
    /// session, and the map that remembers those lines is bounded. Those lines
    /// are the evidence for moving the slots onto the ledger later.
    ///
    /// The shadow's current owner is the owner of the live session with the
    /// highest session serial, which is the session begun most recently. Its
    /// controller is that record's controller: the last actor to advance it under
    /// the <c>LastAdvancer</c> rule that the mod uses for mirrored dialogue.
    ///
    /// Callers pass keys they resolved from authenticated actors. The shadow
    /// has no clock and no thread and is used from the thread that owns the
    /// dialogue component.
    /// </summary>
    public sealed class DialogueSessionShadow
    {
        /// <summary>Most peers that may hold a divergence line in the log map at once.</summary>
        public const int MaxLoggedDivergencePeers = 32;

        /// <summary>Most owners that may hold a branch identity in the shadow at once.</summary>
        public const int MaxBranchOwners = 32;

        private readonly DialogueSessionLedger ledger;
        private readonly Dictionary<ulong, ulong> loggedSessionByPeer =
            new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, DialogueBranchIdentity> branchByOwner =
            new Dictionary<ulong, DialogueBranchIdentity>();
        private int suppressedDivergences;

        public DialogueSessionShadow(DialogueSessionLedger ledger)
        {
            if (ledger == null)
                throw new ArgumentNullException(nameof(ledger));
            this.ledger = ledger;
        }

        /// <summary>The ledger that holds the shadow's records. Register it with the release hub.</summary>
        public DialogueSessionLedger Ledger => ledger;

        /// <summary>Divergences that were not logged because the bounded map was full.</summary>
        public int SuppressedDivergenceCount => suppressedDivergences;

        /// <summary>
        /// File a dialogue start for the owner. The shadow never arbitrates, so
        /// the host flag and the host order of the claim are left unset.
        /// </summary>
        public DialogueLedgerResult RecordStart(
            PeerSessionKey owner,
            string targetIdentity,
            DialogueSessionOrigin origin)
        {
            var claim = new PresentationClaim(
                owner,
                PresentationLane.NpcDialogue,
                string.Empty,
                targetIdentity,
                false,
                false,
                0UL);
            ledger.TryBegin(
                claim,
                DialogueControlRule.LastAdvancer,
                origin,
                double.PositiveInfinity,
                out DialogueLedgerResult result,
                out PeerSessionKey supersededOwner);
            return result;
        }

        /// <summary>File one advance of the owner's session by the actor.</summary>
        public DialogueLedgerResult RecordAdvance(PeerSessionKey owner, PeerSessionKey actor)
        {
            ledger.TryAdvance(owner, actor, out DialogueLedgerResult result);
            return result;
        }

        /// <summary>File a published menu of the owner's session.</summary>
        public DialogueLedgerResult RecordMenu(
            PeerSessionKey owner,
            ulong generation,
            IReadOnlyList<string> answerIds,
            IReadOnlyList<PeerSessionKey> eligibleChoosers)
        {
            ledger.TryPublishMenu(
                owner,
                generation,
                answerIds,
                eligibleChoosers,
                out DialogueLedgerResult result);
            return result;
        }

        /// <summary>
        /// File an accepted answer: reserve the menu's one choice and commit it.
        /// A reservation that cannot be committed is released again.
        /// </summary>
        public DialogueLedgerResult RecordAnswer(
            PeerSessionKey owner,
            PeerSessionKey chooser,
            ulong generation,
            int choiceIndex,
            string answerId)
        {
            bool reserved = ledger.TryReserveChoice(
                owner,
                generation,
                chooser,
                choiceIndex,
                answerId,
                out DialogueChoiceReservation reservation,
                out DialogueLedgerResult reserveResult);
            if (!reserved || reservation == null)
                return reserveResult;

            if (ledger.CommitChoice(reservation, out DialogueLedgerResult commitResult))
                return commitResult;

            ledger.ReleaseChoice(reservation, out DialogueLedgerResult _);
            return commitResult;
        }

        /// <summary>
        /// File the accepted branch identity under its menu owner, next to the
        /// answer that <see cref="RecordAnswer"/> filed. The owner's last accepted
        /// choice replaces its earlier one. False, and nothing is kept, when the
        /// identity is not valid or the bounded map is full for a new owner.
        /// </summary>
        public bool RecordBranchChoice(DialogueBranchIdentity identity)
        {
            if (identity == null || !identity.IsValid)
                return false;

            if (!branchByOwner.ContainsKey(identity.MenuOwnerSteamId) &&
                branchByOwner.Count >= MaxBranchOwners)
            {
                return false;
            }

            branchByOwner[identity.MenuOwnerSteamId] = identity;
            return true;
        }

        /// <summary>The last accepted branch identity filed for this owner, if any.</summary>
        public bool TryGetBranchChoice(ulong ownerSteamId, out DialogueBranchIdentity identity)
        {
            identity = null;
            return ownerSteamId != 0UL && branchByOwner.TryGetValue(ownerSteamId, out identity);
        }

        /// <summary>File the end of the owner's session, named by the actor that ended it.</summary>
        public DialogueLedgerResult RecordEnd(PeerSessionKey owner, PeerSessionKey actor)
        {
            ledger.TryEnd(
                owner,
                actor,
                PeerRecordReleaseReason.Completed,
                out DialogueLedgerResult result);
            return result;
        }

        /// <summary>The key of the live shadow session held for this Steam ID, if any.</summary>
        public bool TryFindSessionKey(ulong steamId, out PeerSessionKey key)
        {
            key = default(PeerSessionKey);
            if (steamId == 0UL)
                return false;

            IReadOnlyList<PeerSessionRecordEntry<DialogueSessionRecord>> entries =
                ledger.SnapshotOrdered();
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Key.SteamId == steamId)
                {
                    key = entries[i].Key;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Compare the shadow's current owner and controller with the compatibility
        /// owner and advancer that DialogueSync holds. Zero means the slot is
        /// unset. True, with one line in <paramref name="message"/>, only for a
        /// disagreement that has not been logged yet for this peer and session.
        /// </summary>
        public bool TryDescribeDivergence(
            ulong compatOwnerSteamId,
            ulong compatAdvancerSteamId,
            out string message)
        {
            message = null;

            ulong shadowOwner = 0UL;
            ulong shadowController = 0UL;
            ulong shadowSerial = 0UL;
            IReadOnlyList<PeerSessionRecordEntry<DialogueSessionRecord>> entries =
                ledger.SnapshotOrdered();
            for (int i = 0; i < entries.Count; i++)
            {
                DialogueSessionRecord record = entries[i].Record;
                if (record.SessionSerial <= shadowSerial)
                    continue;

                shadowSerial = record.SessionSerial;
                shadowOwner = entries[i].Key.SteamId;
                shadowController = record.Controller.SteamId;
            }

            if (shadowOwner == compatOwnerSteamId &&
                shadowController == compatAdvancerSteamId)
            {
                return false;
            }

            ulong peer = shadowOwner != 0UL ? shadowOwner : compatOwnerSteamId;
            if (loggedSessionByPeer.TryGetValue(peer, out ulong loggedSerial))
            {
                if (loggedSerial == shadowSerial)
                    return false;
            }
            else if (loggedSessionByPeer.Count >= MaxLoggedDivergencePeers)
            {
                suppressedDivergences++;
                return false;
            }

            loggedSessionByPeer[peer] = shadowSerial;
            message = "dialogue shadow divergence peer=" + peer +
                " session=" + shadowSerial +
                " compat owner=" + compatOwnerSteamId +
                " compat advancer=" + compatAdvancerSteamId +
                " shadow owner=" + shadowOwner +
                " shadow controller=" + shadowController +
                " (record only; no behaviour change)";
            return true;
        }

        /// <summary>
        /// Forget the divergence lines already written and the branch identities
        /// already filed. Called at a session boundary.
        /// </summary>
        public void ForgetDivergenceLog()
        {
            loggedSessionByPeer.Clear();
            suppressedDivergences = 0;
            branchByOwner.Clear();
        }
    }
}
