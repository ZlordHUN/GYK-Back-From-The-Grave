using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Where one paid answer stands. A receipt only moves forward: filed before the
    /// native option debits (<see cref="Reserved"/>), marked once the debit has run
    /// and the hand-off to the menu callback is reached (<see cref="Debited"/>), and
    /// settled when the callback returned (<see cref="BranchRun"/>). Zero is the
    /// refused default.
    /// </summary>
    public enum DialoguePaidChoiceState : byte
    {
        None = 0,

        /// <summary>Filed before the native debit. Nothing has been taken yet.</summary>
        Reserved = 1,

        /// <summary>The native option has debited. From here nothing may veto the branch.</summary>
        Debited = 2,

        /// <summary>The menu callback ran to its end.</summary>
        BranchRun = 3
    }

    /// <summary>
    /// What a paid-choice call decided. Zero is the refused default, so a result
    /// nobody set can never read as an acceptance. A call returns true only for
    /// <see cref="Reserved"/>, <see cref="Debited"/>, <see cref="BranchRun"/> and
    /// <see cref="Released"/>.
    /// </summary>
    public enum DialoguePaidChoiceResult : byte
    {
        None = 0,

        /// <summary>The receipt was filed, or (for a settle that was told the callback failed) is kept as it was.</summary>
        Reserved = 1,

        /// <summary>The receipt is marked debited, or is kept debited after a callback that threw.</summary>
        Debited = 2,

        /// <summary>The receipt is settled: the branch ran.</summary>
        BranchRun = 3,

        /// <summary>A reservation that was never debited was given back.</summary>
        Released = 4,

        /// <summary>A key, generation, answer id or price digest that cannot name a paid choice.</summary>
        RejectedInvalid = 5,

        /// <summary>The payer is not the menu owner. Only the owner of a menu pays for its answers.</summary>
        RejectedNotOwner = 6,

        /// <summary>The same click again: the key is already held with the same price.</summary>
        RejectedDuplicate = 7,

        /// <summary>The key is already held with another price.</summary>
        RejectedConflict = 8,

        /// <summary>The menu generation already holds a receipt for another answer.</summary>
        RejectedMenuAnswered = 9,

        /// <summary>A lower menu generation than the owner's current one.</summary>
        RejectedStaleMenu = 10,

        /// <summary>The key names an earlier admission of an account that has a newer one on record.</summary>
        RejectedStaleIncarnation = 11,

        /// <summary>The fixed table is full of other owners. Nothing was evicted to make room.</summary>
        RejectedCapacity = 12,

        /// <summary>No receipt is held for the named owner, generation and answer.</summary>
        RejectedUnknown = 13,

        /// <summary>The receipt is not in the state this step moves on from.</summary>
        RejectedState = 14
    }

    /// <summary>
    /// Builds the price digest of one paid answer: the ordered kind, key and amount
    /// of every price it charges, with one group per sub-answer of a multiple
    /// answer. The caller reads the game's prices; this type only gives them a
    /// stable text, so two clicks on the same priced answer digest identically and
    /// a click that names another price does not.
    /// </summary>
    public sealed class DialoguePriceDigestBuilder
    {
        /// <summary>Most prices one digest may hold. A longer list is refused, not truncated.</summary>
        public const int MaxPrices = 32;

        private readonly StringBuilder text = new StringBuilder();
        private int priceCount;
        private bool invalid;
        private bool groupOpen;
        private bool entryInGroup;

        /// <summary>Prices added so far. Zero means the answer charges nothing.</summary>
        public int PriceCount => priceCount;

        /// <summary>False once a price could not be recorded; <see cref="Build"/> then returns null.</summary>
        public bool IsValid => !invalid;

        /// <summary>Start the next group: the first call opens the answer, each later call a sub-answer.</summary>
        public void BeginAnswer()
        {
            if (groupOpen)
                text.Append('|');
            groupOpen = true;
            entryInGroup = false;
        }

        public void AddItem(string itemId, long amount)
        {
            Add('I', itemId, amount.ToString(CultureInfo.InvariantCulture));
        }

        public void AddGameRes(string resourceKey, double amount)
        {
            if (double.IsNaN(amount) || double.IsInfinity(amount))
            {
                invalid = true;
                return;
            }

            Add('G', resourceKey, amount.ToString("R", CultureInfo.InvariantCulture));
        }

        /// <summary>The digest, empty when no price was added, or null when one could not be recorded.</summary>
        public string Build()
        {
            return invalid ? null : text.ToString();
        }

        private void Add(char kind, string key, string amount)
        {
            if (invalid)
                return;
            if (string.IsNullOrEmpty(key) || priceCount >= MaxPrices)
            {
                invalid = true;
                return;
            }

            if (!groupOpen)
                BeginAnswer();
            if (entryInGroup)
                text.Append(';');
            entryInGroup = true;

            text.Append(kind).Append(':');
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                switch (c)
                {
                    case '%':
                        text.Append("%25");
                        break;
                    case ':':
                        text.Append("%3A");
                        break;
                    case ';':
                        text.Append("%3B");
                        break;
                    case '|':
                        text.Append("%7C");
                        break;
                    default:
                        text.Append(c);
                        break;
                }
            }

            text.Append(':').Append(amount);
            priceCount++;
            if (text.Length > DialoguePaidChoiceLedger.MaxDigestLength)
                invalid = true;
        }
    }

    /// <summary>
    /// The session receipt of a paid dialogue answer, filed under the menu owner.
    ///
    /// The native answer option debits its price and grants its reward before it
    /// hands the choice to the menu callback. A guard that vetoed the callback
    /// after that point, for example because a broadcast failed, left the player
    /// paid for an answer that never ran. The receipt makes the payment and the
    /// branch one unit: it is filed before the debit, marked at the hand-off, and
    /// once it is marked no failure may stop the branch. Nothing here refunds,
    /// debits or applies anything: it records which step a click reached, so the
    /// patch can tell "nothing was taken" from "already taken".
    ///
    /// <list type="bullet">
    /// <item>A receipt is keyed by the owner's exact <see cref="PeerSessionKey"/>
    /// (Steam ID, session and admission), the menu generation and the answer id.
    /// Only the owner pays for an answer on its own menu: a payer that is not
    /// the owner key is refused, and a key of an earlier admission cannot reach
    /// the record of the account's newer admission.</item>
    /// <item>An owner holds one receipt. A menu has one choice, so a second
    /// answer of the same generation is refused, and the same answer again is a
    /// replayed click (refused) or, with another price, a conflict.</item>
    /// <item>A higher menu generation retires the owner's earlier receipt and a
    /// lower one is stale. A departed owner's receipt is released with the peer;
    /// a rejoin is a new admission and starts with nothing.</item>
    /// <item>The table is fixed in size and fails closed: it never evicts
    /// another owner's receipt to make room.</item>
    /// </list>
    ///
    /// The ledger has no clock, no thread and no engine or transport reference.
    /// It is used from the thread that owns the dialogue component, and it is a
    /// peer record store so the release hub can release it.
    /// </summary>
    public sealed class DialoguePaidChoiceLedger : IPeerSessionRecords
    {
        /// <summary>Most owners that may hold a receipt at once by default.</summary>
        public const int DefaultMaxOwners = PeerSessionRecordLimits.DefaultMaxRecords;

        /// <summary>Longest answer id a receipt may name. Menu answers are short ids.</summary>
        public const int MaxAnswerIdLength = 128;

        /// <summary>Longest price digest a receipt may hold.</summary>
        public const int MaxDigestLength = 512;

        /// <summary>The menu generation ceiling of the transport; a larger generation is not a live menu.</summary>
        public const ulong MaximumMenuGeneration = 0x7FFFFFFFFFFFFFFFUL;

        private sealed class Receipt
        {
            public PeerSessionKey Owner;
            public ulong Generation;
            public string AnswerId;
            public string Digest;
            public DialoguePaidChoiceState State;
        }

        private const string CallbackFaultMessage =
            "One or more paid dialogue receipt release callbacks failed.";

        private readonly Dictionary<ulong, Receipt> byOwner = new Dictionary<ulong, Receipt>();
        private readonly Action<PeerSessionKey, DialoguePaidChoiceState, PeerRecordReleaseReason> onRelease;
        private readonly int maxOwners;
        private int callbackFaultCount;

        /// <param name="maxOwners">Fixed capacity, from one to the supported maximum of a record table.</param>
        /// <param name="onRelease">Called once for every receipt that leaves the ledger, after the ledger was
        /// updated. May be null.</param>
        public DialoguePaidChoiceLedger(
            int maxOwners,
            Action<PeerSessionKey, DialoguePaidChoiceState, PeerRecordReleaseReason> onRelease)
        {
            if (maxOwners < 1 || maxOwners > PeerSessionRecordLimits.MaxSupportedRecords)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxOwners),
                    "A paid choice ledger needs a capacity between one and the supported maximum.");
            }

            this.maxOwners = maxOwners;
            this.onRelease = onRelease;
        }

        public int MaxOwners => maxOwners;

        /// <summary>Receipts held, for diagnostics and tests.</summary>
        public int Count => byOwner.Count;

        /// <summary>
        /// Release callbacks that threw while a single click was settled or an older receipt was replaced. The new
        /// state stands: a callback cannot undo it and cannot turn a decision into a failure.
        /// </summary>
        public int CallbackFaultCount => callbackFaultCount;

        /// <summary>
        /// File the receipt of a priced answer before the native option debits.
        /// <paramref name="owner"/> is the menu owner's key and <paramref name="payer"/> the key of the player the
        /// option would charge; they must be the same key. False, with the reason in <paramref name="result"/> and
        /// nothing changed, for a replay, a conflicting price, a second answer of the same menu, a stale menu or
        /// admission, a payer that is not the owner, or a full table.
        /// </summary>
        public bool TryReserve(
            PeerSessionKey owner,
            PeerSessionKey payer,
            ulong menuGeneration,
            string answerId,
            string priceDigest,
            out DialoguePaidChoiceResult result)
        {
            result = DialoguePaidChoiceResult.None;
            if (!owner.IsValid || !payer.IsValid ||
                menuGeneration == 0UL || menuGeneration > MaximumMenuGeneration ||
                !IsAnswerId(answerId) || !IsDigest(priceDigest))
            {
                result = DialoguePaidChoiceResult.RejectedInvalid;
                return false;
            }

            if (!payer.Equals(owner))
            {
                result = payer.IsSamePeer(owner)
                    ? DialoguePaidChoiceResult.RejectedStaleIncarnation
                    : DialoguePaidChoiceResult.RejectedNotOwner;
                return false;
            }

            Receipt replaced = null;
            PeerRecordReleaseReason replacedReason = PeerRecordReleaseReason.Superseded;
            if (byOwner.TryGetValue(owner.SteamId, out Receipt held))
            {
                if (held.Owner.IsNewerIncarnationOf(owner))
                {
                    result = DialoguePaidChoiceResult.RejectedStaleIncarnation;
                    return false;
                }

                if (owner.IsNewerIncarnationOf(held.Owner))
                {
                    replaced = held;
                    replacedReason = PeerRecordReleaseReason.AdmissionChanged;
                }
                else if (menuGeneration < held.Generation)
                {
                    result = DialoguePaidChoiceResult.RejectedStaleMenu;
                    return false;
                }
                else if (menuGeneration == held.Generation)
                {
                    if (!string.Equals(answerId, held.AnswerId, StringComparison.Ordinal))
                        result = DialoguePaidChoiceResult.RejectedMenuAnswered;
                    else if (!string.Equals(priceDigest, held.Digest, StringComparison.Ordinal))
                        result = DialoguePaidChoiceResult.RejectedConflict;
                    else
                        result = DialoguePaidChoiceResult.RejectedDuplicate;
                    return false;
                }
                else
                {
                    replaced = held;
                }
            }
            else if (byOwner.Count >= maxOwners)
            {
                result = DialoguePaidChoiceResult.RejectedCapacity;
                return false;
            }

            byOwner[owner.SteamId] = new Receipt
            {
                Owner = owner,
                Generation = menuGeneration,
                AnswerId = answerId,
                Digest = priceDigest,
                State = DialoguePaidChoiceState.Reserved
            };
            result = DialoguePaidChoiceResult.Reserved;

            // The new receipt is in place before the retired one is announced, so a callback sees the final state
            // and cannot undo the replacement.
            if (replaced != null)
                NotifyQuietly(replaced, replacedReason);

            return true;
        }

        /// <summary>
        /// Mark the debit: the native option has taken its price and the choice is at the menu callback's hand-off.
        /// Only a reserved receipt moves, and only once, so a second mark of the same click is refused.
        /// </summary>
        public bool TryMarkDebited(
            PeerSessionKey owner,
            ulong menuGeneration,
            string answerId,
            out DialoguePaidChoiceResult result)
        {
            if (!TryFind(owner, menuGeneration, answerId, out Receipt receipt, out result))
                return false;

            if (receipt.State != DialoguePaidChoiceState.Reserved)
            {
                result = DialoguePaidChoiceResult.RejectedState;
                return false;
            }

            receipt.State = DialoguePaidChoiceState.Debited;
            result = DialoguePaidChoiceResult.Debited;
            return true;
        }

        /// <summary>
        /// Settle the click when the native option returned. <paramref name="callbackThrew"/> is true when the native
        /// call ended in an exception.
        /// <list type="bullet">
        /// <item>Debited and the callback returned: the receipt becomes <c>BranchRun</c>.</item>
        /// <item>Debited and the callback threw: it stays <c>Debited</c>. Nothing is refunded, and the key stays held,
        /// so a replayed click cannot debit again.</item>
        /// <item>Reserved and nothing threw: the native option returned before it debited, so the reservation is
        /// released and the click may be tried again.</item>
        /// <item>Reserved and the call threw: whether the debit ran is unknown, so the receipt is kept and a replay
        /// stays refused.</item>
        /// </list>
        /// </summary>
        public bool TrySettle(
            PeerSessionKey owner,
            ulong menuGeneration,
            string answerId,
            bool callbackThrew,
            out DialoguePaidChoiceResult result)
        {
            if (!TryFind(owner, menuGeneration, answerId, out Receipt receipt, out result))
                return false;

            switch (receipt.State)
            {
                case DialoguePaidChoiceState.Reserved:
                    if (callbackThrew)
                    {
                        result = DialoguePaidChoiceResult.Reserved;
                        return true;
                    }

                    byOwner.Remove(receipt.Owner.SteamId);
                    result = DialoguePaidChoiceResult.Released;
                    NotifyQuietly(receipt, PeerRecordReleaseReason.Cancelled);
                    return true;

                case DialoguePaidChoiceState.Debited:
                    if (callbackThrew)
                    {
                        result = DialoguePaidChoiceResult.Debited;
                        return true;
                    }

                    receipt.State = DialoguePaidChoiceState.BranchRun;
                    result = DialoguePaidChoiceResult.BranchRun;
                    return true;

                default:
                    result = DialoguePaidChoiceResult.RejectedState;
                    return false;
            }
        }

        /// <summary>The state and price digest held for exactly this owner key, generation and answer.</summary>
        public bool TryGetState(
            PeerSessionKey owner,
            ulong menuGeneration,
            string answerId,
            out DialoguePaidChoiceState state,
            out string priceDigest)
        {
            state = DialoguePaidChoiceState.None;
            priceDigest = null;
            if (!TryFind(owner, menuGeneration, answerId, out Receipt receipt, out DialoguePaidChoiceResult _))
                return false;

            state = receipt.State;
            priceDigest = receipt.Digest;
            return true;
        }

        /// <summary>Release whatever this peer holds, in any incarnation.</summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL || !byOwner.TryGetValue(steamId, out Receipt held))
                return 0;

            byOwner.Remove(steamId);
            return NotifyAll(new List<Receipt> { held }, reason);
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            List<Receipt> victims = Ordered();
            byOwner.Clear();
            return NotifyAll(victims, reason);
        }

        /// <summary>
        /// Release every receipt whose owner key the caller no longer recognises as a current admission. The
        /// predicate runs for every receipt before anything is removed, so one that throws leaves the ledger as it was.
        /// </summary>
        public int ReleaseStale(Func<PeerSessionKey, bool> isCurrent, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));

            var victims = new List<Receipt>();
            List<Receipt> held = Ordered();
            for (int i = 0; i < held.Count; i++)
            {
                if (!isCurrent(held[i].Owner))
                    victims.Add(held[i]);
            }

            for (int i = 0; i < victims.Count; i++)
                byOwner.Remove(victims[i].Owner.SteamId);
            return NotifyAll(victims, reason);
        }

        private bool TryFind(
            PeerSessionKey owner,
            ulong menuGeneration,
            string answerId,
            out Receipt receipt,
            out DialoguePaidChoiceResult result)
        {
            receipt = null;
            result = DialoguePaidChoiceResult.None;
            if (!owner.IsValid || menuGeneration == 0UL || menuGeneration > MaximumMenuGeneration ||
                !IsAnswerId(answerId))
            {
                result = DialoguePaidChoiceResult.RejectedInvalid;
                return false;
            }

            if (!byOwner.TryGetValue(owner.SteamId, out Receipt held))
            {
                result = DialoguePaidChoiceResult.RejectedUnknown;
                return false;
            }

            if (!held.Owner.Equals(owner))
            {
                result = held.Owner.IsNewerIncarnationOf(owner)
                    ? DialoguePaidChoiceResult.RejectedStaleIncarnation
                    : DialoguePaidChoiceResult.RejectedUnknown;
                return false;
            }

            if (held.Generation != menuGeneration ||
                !string.Equals(held.AnswerId, answerId, StringComparison.Ordinal))
            {
                result = DialoguePaidChoiceResult.RejectedUnknown;
                return false;
            }

            receipt = held;
            return true;
        }

        private List<Receipt> Ordered()
        {
            var ids = new List<ulong>(byOwner.Keys);
            ids.Sort();
            var ordered = new List<Receipt>(ids.Count);
            for (int i = 0; i < ids.Count; i++)
                ordered.Add(byOwner[ids[i]]);
            return ordered;
        }

        private void Notify(Receipt receipt, PeerRecordReleaseReason reason)
        {
            onRelease?.Invoke(receipt.Owner, receipt.State, reason);
        }

        private void NotifyQuietly(Receipt receipt, PeerRecordReleaseReason reason)
        {
            try
            {
                Notify(receipt, reason);
            }
            catch (Exception)
            {
                callbackFaultCount++;
            }
        }

        private int NotifyAll(List<Receipt> released, PeerRecordReleaseReason reason)
        {
            List<Exception> faults = null;
            for (int i = 0; i < released.Count; i++)
            {
                try
                {
                    Notify(released[i], reason);
                }
                catch (Exception fault)
                {
                    if (faults == null)
                        faults = new List<Exception>();
                    faults.Add(fault);
                }
            }

            if (faults != null)
                throw new AggregateException(CallbackFaultMessage, faults);
            return released.Count;
        }

        private static bool IsAnswerId(string answerId)
        {
            return !string.IsNullOrEmpty(answerId) && answerId.Length <= MaxAnswerIdLength;
        }

        private static bool IsDigest(string priceDigest)
        {
            return !string.IsNullOrEmpty(priceDigest) && priceDigest.Length <= MaxDigestLength;
        }
    }

    /// <summary>
    /// What the price of one answer option comes to, read before the native option debits. Zero is the refused
    /// default: a price nobody classified is unreadable, so the click stops.
    /// </summary>
    public enum DialoguePaidChoicePriceClass : byte
    {
        /// <summary>The price could not be read, so the click cannot be tied to a receipt.</summary>
        Unreadable = 0,

        /// <summary>The native option takes nothing from anyone.</summary>
        Free = 1,

        /// <summary>The native option takes a price; the digest names it.</summary>
        Priced = 2
    }

    /// <summary>What the option guard does with one click. Zero stops the click.</summary>
    public enum DialoguePaidChoiceClick : byte
    {
        /// <summary>The click is stopped before the native option runs, so nothing is debited.</summary>
        Stop = 0,

        /// <summary>The answer is free: the click goes on as it always did.</summary>
        Proceed = 1,

        /// <summary>The answer is paid: the click goes on only if its receipt is filed first.</summary>
        Reserve = 2
    }

    /// <summary>
    /// The decisions of the paid-answer click that must hold whatever the game objects look like, kept free of the
    /// game so they are executed by tests instead of read as source text.
    /// </summary>
    public static class DialoguePaidChoicePolicy
    {
        /// <summary>
        /// A free answer proceeds. A paid answer is reserved, but only on the menu its own player owns. An unreadable
        /// price, an undeclared class and a paid answer on another player's menu stop the click.
        /// </summary>
        public static DialoguePaidChoiceClick DecideClick(
            DialoguePaidChoicePriceClass price,
            bool menuOwnedByAnotherPlayer)
        {
            switch (price)
            {
                case DialoguePaidChoicePriceClass.Free:
                    return DialoguePaidChoiceClick.Proceed;
                case DialoguePaidChoicePriceClass.Priced:
                    return menuOwnedByAnotherPlayer
                        ? DialoguePaidChoiceClick.Stop
                        : DialoguePaidChoiceClick.Reserve;
                default:
                    return DialoguePaidChoiceClick.Stop;
            }
        }

        /// <summary>
        /// Whether the click may go on to the native debit once the reservation was tried. A reserved click goes on
        /// only with its receipt; a stopped or undeclared decision never does.
        /// </summary>
        public static bool ClickMayProceed(DialoguePaidChoiceClick decision, bool reserved)
        {
            switch (decision)
            {
                case DialoguePaidChoiceClick.Proceed:
                    return true;
                case DialoguePaidChoiceClick.Reserve:
                    return reserved;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Whether a guard may still veto the branch. Once the native option has debited and the choice reached its
        /// hand-off, nothing may: the payment and the branch are one unit.
        /// </summary>
        public static bool BranchMayBeVetoed(bool debitHandedOff)
        {
            return !debitHandedOff;
        }
    }

    /// <summary>
    /// The receipt of one paid click while the native option runs. The option guard creates it after the reservation;
    /// the first <c>OnChosen</c> prefix and the hand-off prefix each take the hand-off once, in that order, and the
    /// option's finalizer drops it. It names the receipt by the exact key the reservation was filed under, so marking
    /// and settling never depend on what the admission looks like after the native debit's own callbacks ran.
    /// </summary>
    public sealed class DialoguePaidChoiceClaim
    {
        private bool guardTaken;
        private bool prefixTaken;

        public DialoguePaidChoiceClaim(PeerSessionKey owner, ulong generation, string answerId)
        {
            Owner = owner;
            Generation = generation;
            AnswerId = answerId;
        }

        public PeerSessionKey Owner { get; }
        public ulong Generation { get; }
        public string AnswerId { get; }

        /// <summary>True once the receipt was marked debited in the ledger.</summary>
        public bool LedgerMarked { get; set; }

        /// <summary>True once the native option handed the choice to the menu callback.</summary>
        public bool HandedOff => guardTaken || prefixTaken;

        /// <summary>
        /// The first prefix of the callback takes the hand-off. True once, for the answer this claim names; a second
        /// call, or another answer, is not this click's hand-off.
        /// </summary>
        public bool TryTakeAtGuard(string answerId)
        {
            if (guardTaken || prefixTaken || !Names(answerId))
                return false;

            guardTaken = true;
            return true;
        }

        /// <summary>
        /// The hand-off prefix takes the same hand-off: true once for this answer, whether or not the first prefix
        /// already took it.
        /// </summary>
        public bool TryTakeAtPrefix(string answerId)
        {
            if (prefixTaken || !Names(answerId))
                return false;

            prefixTaken = true;
            guardTaken = true;
            return true;
        }

        /// <summary>
        /// Takes the hand-off at the first prefix (<paramref name="atFirstPrefix"/>) or at the hand-off prefix, then
        /// tells the ledger the debit happened by calling <paramref name="markDebited"/> with the key the receipt was
        /// filed under. True once per hand-off, and then the branch must run whatever the mark says: a mark that
        /// returns false (the ledger holds nothing to mark), throws, or is missing only leaves
        /// <see cref="LedgerMarked"/> false, so the settle keeps the receipt instead of releasing it.
        /// </summary>
        public bool TakeHandoff(
            string answerId,
            bool atFirstPrefix,
            Func<PeerSessionKey, ulong, string, bool> markDebited)
        {
            if (!(atFirstPrefix ? TryTakeAtGuard(answerId) : TryTakeAtPrefix(answerId)))
                return false;

            if (!LedgerMarked)
            {
                try
                {
                    LedgerMarked = markDebited != null && markDebited(Owner, Generation, AnswerId);
                }
                catch (Exception)
                {
                    LedgerMarked = false;
                }
            }

            return true;
        }

        private bool Names(string answerId)
        {
            return !string.IsNullOrEmpty(AnswerId) &&
                   string.Equals(AnswerId, answerId, StringComparison.Ordinal);
        }
    }

    /// <summary>What one price of an answer is made of.</summary>
    public enum DialoguePriceKind : byte
    {
        /// <summary>No price: an absent or empty one.</summary>
        None = 0,
        Item = 1,
        GameRes = 2
    }

    /// <summary>One price of an answer: an item and a count, or a game resource and an amount.</summary>
    public readonly struct DialoguePrice
    {
        private DialoguePrice(DialoguePriceKind kind, string key, double amount)
        {
            Kind = kind;
            Key = key;
            Amount = amount;
        }

        public DialoguePriceKind Kind { get; }
        public string Key { get; }
        public double Amount { get; }

        public static DialoguePrice None => default(DialoguePrice);

        public static DialoguePrice Item(string itemId, int count)
        {
            return new DialoguePrice(DialoguePriceKind.Item, itemId, count);
        }

        public static DialoguePrice GameRes(string resourceKey, double amount)
        {
            return new DialoguePrice(DialoguePriceKind.GameRes, resourceKey, amount);
        }
    }

    /// <summary>One part of a multiple answer: whether it links to an answer, and the price that answer charges.</summary>
    public readonly struct DialoguePaidPart
    {
        public DialoguePaidPart(bool hasLink, DialoguePrice price)
        {
            HasLink = hasLink;
            Price = price;
        }

        public bool HasLink { get; }
        public DialoguePrice Price { get; }

        /// <summary>A part with no linked answer.</summary>
        public static DialoguePaidPart Unlinked => default(DialoguePaidPart);
    }

    /// <summary>
    /// The shape of one answer option as the native option sees it when it debits: a single answer charges its own
    /// price, a multiple answer charges the price of each part and never its own, and nothing is charged unless the
    /// answer links to an answer. The patch fills it from the game's objects; <see cref="DialoguePriceReader"/> walks it.
    /// </summary>
    public sealed class DialoguePaidAnswer
    {
        private DialoguePaidAnswer(
            bool hasLink,
            bool isMultiple,
            DialoguePrice price,
            IList<DialoguePaidPart> parts)
        {
            HasLink = hasLink;
            IsMultiple = isMultiple;
            Price = price;
            Parts = parts;
        }

        public bool HasLink { get; }
        public bool IsMultiple { get; }
        public DialoguePrice Price { get; }
        public IList<DialoguePaidPart> Parts { get; }

        public static DialoguePaidAnswer Single(bool hasLink, DialoguePrice price)
        {
            return new DialoguePaidAnswer(hasLink, false, price, null);
        }

        public static DialoguePaidAnswer Multiple(bool hasLink, IList<DialoguePaidPart> parts)
        {
            return new DialoguePaidAnswer(hasLink, true, DialoguePrice.None, parts);
        }

        /// <summary>
        /// A multiple answer copied from the game's list of parts: every source part, in order, becomes one part
        /// through <paramref name="toPart"/>. A missing list has no parts. The loop is here, not in the patch, so the
        /// tests run it: a part dropped from the copy would drop its price from the digest and let an unlinked part
        /// through.
        /// </summary>
        public static DialoguePaidAnswer MultipleFrom<TPart>(
            bool hasLink,
            IList<TPart> source,
            Func<TPart, DialoguePaidPart> toPart)
        {
            if (toPart == null)
                throw new ArgumentNullException(nameof(toPart));

            var parts = new List<DialoguePaidPart>();
            for (int i = 0; source != null && i < source.Count; i++)
                parts.Add(toPart(source[i]));
            return Multiple(hasLink, parts);
        }
    }

    /// <summary>
    /// Reads the price of an answer the way the native option debits it, so the digest names exactly what the click will
    /// take. A part with no linked answer faults the native loop after the earlier parts were charged, so it reads as
    /// unreadable and the click is stopped first.
    /// </summary>
    public static class DialoguePriceReader
    {
        public static DialoguePaidChoicePriceClass Read(DialoguePaidAnswer answer, out string digest)
        {
            digest = null;
            if (answer == null)
                return DialoguePaidChoicePriceClass.Unreadable;

            // The native option takes nothing unless the answer links to an answer.
            if (!answer.HasLink)
                return DialoguePaidChoicePriceClass.Free;

            var builder = new DialoguePriceDigestBuilder();
            if (answer.IsMultiple)
            {
                IList<DialoguePaidPart> parts = answer.Parts;
                for (int i = 0; parts != null && i < parts.Count; i++)
                {
                    if (!parts[i].HasLink)
                        return DialoguePaidChoicePriceClass.Unreadable;
                    builder.BeginAnswer();
                    Add(builder, parts[i].Price);
                }
            }
            else
            {
                builder.BeginAnswer();
                Add(builder, answer.Price);
            }

            if (builder.IsValid && builder.PriceCount == 0)
                return DialoguePaidChoicePriceClass.Free;

            digest = builder.Build();
            if (string.IsNullOrEmpty(digest))
            {
                digest = null;
                return DialoguePaidChoicePriceClass.Unreadable;
            }

            return DialoguePaidChoicePriceClass.Priced;
        }

        private static void Add(DialoguePriceDigestBuilder builder, DialoguePrice price)
        {
            switch (price.Kind)
            {
                case DialoguePriceKind.Item:
                    builder.AddItem(price.Key, (long)price.Amount);
                    break;
                case DialoguePriceKind.GameRes:
                    builder.AddGameRes(price.Key, price.Amount);
                    break;
            }
        }
    }
}
