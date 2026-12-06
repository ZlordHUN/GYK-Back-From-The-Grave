using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who may drive a dialogue session once it is running. The rule is declared
    /// when the session begins and never changes afterwards, so every later
    /// advance, hover and choice is judged against one stated rule instead of
    /// against whichever peer happened to act last.
    /// </summary>
    public enum DialogueControlRule : byte
    {
        /// <summary>The unset value. A session without a rule is refused.</summary>
        None = 0,

        /// <summary>
        /// Only the owner advances, hovers and chooses. The controller is the
        /// owner for the whole session.
        /// </summary>
        OwnerOnly = 1,

        /// <summary>
        /// The behaviour the mod has today in mirrored scenes: any admitted
        /// actor may advance and becomes the controller, hover follows the
        /// controller, and every eligible chooser may answer.
        /// </summary>
        LastAdvancer = 2,

        /// <summary>
        /// Declared so the vocabulary is complete, and refused: no vote is
        /// implemented, and a rule nobody enforces must not be selectable.
        /// </summary>
        PartyVote = 3
    }

    /// <summary>
    /// What made a session begin. It is recorded so a session that only exists
    /// because a peer's advance or menu arrived without a start can be told
    /// apart from one a player opened deliberately.
    /// </summary>
    public enum DialogueSessionOrigin : byte
    {
        /// <summary>The unset value. A session without an origin is refused.</summary>
        None = 0,
        NpcInteraction = 1,
        Cutscene = 2,
        ImplicitAdvance = 3,
        MenuPublication = 4
    }

    /// <summary>
    /// Where an answer menu is in its one-choice life. A menu that has left its
    /// session (replaced by a newer one, or dropped with the session) reads
    /// <see cref="None"/>, so a reference kept to it can never look usable.
    /// </summary>
    public enum DialogueMenuState : byte
    {
        None = 0,

        /// <summary>Published and waiting for a choice.</summary>
        Open = 1,

        /// <summary>One choice is being applied and nothing else may claim it.</summary>
        Reserved = 2,

        /// <summary>The choice was committed. The menu answers nothing further.</summary>
        Consumed = 3
    }

    /// <summary>The life of one claim on a menu's single choice.</summary>
    public enum DialogueChoiceState : byte
    {
        None = 0,
        Reserved = 1,
        Committed = 2,
        Released = 3
    }

    /// <summary>
    /// The exhaustive tables for the two declared vocabularies. A value added to
    /// an enum is refused until it is listed here, and a byte cast from elsewhere
    /// is never a rule or an origin.
    /// </summary>
    public static class DialogueSessionRules
    {
        public static bool IsDefined(DialogueControlRule rule)
        {
            switch (rule)
            {
                case DialogueControlRule.OwnerOnly:
                case DialogueControlRule.LastAdvancer:
                case DialogueControlRule.PartyVote:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True for the rules a session may actually be begun under. Declared
        /// and supported are different questions on purpose: <c>PartyVote</c>
        /// is a named product option with no implementation behind it.
        /// </summary>
        public static bool IsSupported(DialogueControlRule rule)
        {
            switch (rule)
            {
                case DialogueControlRule.OwnerOnly:
                case DialogueControlRule.LastAdvancer:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefined(DialogueSessionOrigin origin)
        {
            switch (origin)
            {
                case DialogueSessionOrigin.NpcInteraction:
                case DialogueSessionOrigin.Cutscene:
                case DialogueSessionOrigin.ImplicitAdvance:
                case DialogueSessionOrigin.MenuPublication:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// May this actor advance the bubble? Under <c>LastAdvancer</c> any
        /// actor the caller admitted may; that is the rule, not an oversight.
        /// </summary>
        public static bool MayAdvance(DialogueControlRule rule, bool actorIsOwner)
        {
            switch (rule)
            {
                case DialogueControlRule.OwnerOnly:
                    return actorIsOwner;
                case DialogueControlRule.LastAdvancer:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// May this actor answer the menu, before the menu's own list of
        /// eligible choosers is asked? Under <c>OwnerOnly</c> the list cannot
        /// widen the rule.
        /// </summary>
        public static bool MayChoose(DialogueControlRule rule, bool actorIsOwner)
        {
            switch (rule)
            {
                case DialogueControlRule.OwnerOnly:
                    return actorIsOwner;
                case DialogueControlRule.LastAdvancer:
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// One claim on the single choice of one menu.
    ///
    /// The claim is taken before any interface, script or buffering callback
    /// runs, because those callbacks can re-enter the network handler and a
    /// duplicate must not find the menu unclaimed while the first application is
    /// still in flight. It names everything a later commit is checked against,
    /// so a commit for another chooser, index or answer can never ride on it.
    ///
    /// Whoever chooses, the answer belongs to the owner's dialogue: a priced
    /// answer is the owner's to pay. That is stated here as <see cref="Payer"/>
    /// so no integrating code has to decide it again, and decide it differently.
    /// </summary>
    public sealed class DialogueChoiceReservation
    {
        internal DialogueChoiceReservation(
            PeerSessionKey owner,
            PeerSessionKey chooser,
            ulong sessionSerial,
            ulong menuGeneration,
            int choiceIndex,
            string answerId)
        {
            Owner = owner;
            Chooser = chooser;
            SessionSerial = sessionSerial;
            MenuGeneration = menuGeneration;
            ChoiceIndex = choiceIndex;
            AnswerId = answerId;
            State = DialogueChoiceState.Reserved;
        }

        /// <summary>The session, and therefore the menu, this claim is on.</summary>
        public PeerSessionKey Owner { get; }

        public PeerSessionKey Chooser { get; }

        /// <summary>Always the owner: a chooser never pays for another's dialogue.</summary>
        public PeerSessionKey Payer => Owner;

        /// <summary>
        /// The ledger's own number for the session the claim was made in, so a
        /// claim cannot be carried into a later session of the same owner.
        /// </summary>
        public ulong SessionSerial { get; }

        public ulong MenuGeneration { get; }
        public int ChoiceIndex { get; }
        public string AnswerId { get; }
        public DialogueChoiceState State { get; internal set; }

        /// <summary>
        /// True when both claims name the same owner, session, menu, chooser,
        /// index and answer. A commit repeated with the same values is the same
        /// commit; one that differs in any of them is a different choice.
        /// </summary>
        public bool IsSameChoice(DialogueChoiceReservation other)
        {
            return other != null &&
                   Owner == other.Owner &&
                   Chooser == other.Chooser &&
                   SessionSerial == other.SessionSerial &&
                   MenuGeneration == other.MenuGeneration &&
                   ChoiceIndex == other.ChoiceIndex &&
                   string.Equals(AnswerId, other.AnswerId, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// One published answer menu: the ordered answers the owner showed, who may
    /// answer, and whether its one choice is still open.
    ///
    /// The answers and choosers are copied when the menu is published. A list
    /// the publisher keeps and later edits therefore cannot change what a choice
    /// is checked against, and nothing a peer sends afterwards can add an answer
    /// or a chooser to a menu that is already live.
    /// </summary>
    public sealed class DialogueMenuGrant
    {
        private readonly string[] answerIds;
        private readonly PeerSessionKey[] eligibleChoosers;

        internal DialogueMenuGrant(
            ulong generation,
            string[] answerIds,
            PeerSessionKey[] eligibleChoosers)
        {
            Generation = generation;
            this.answerIds = answerIds;
            this.eligibleChoosers = eligibleChoosers;
            State = DialogueMenuState.Open;
            HoverIndex = -1;
        }

        /// <summary>The owner's menu counter value this menu was published under.</summary>
        public ulong Generation { get; }

        public int AnswerCount => answerIds.Length;
        public int EligibleChooserCount => eligibleChoosers.Length;
        public DialogueMenuState State { get; internal set; }

        /// <summary>The answer the controller points at, or -1 for none.</summary>
        public int HoverIndex { get; internal set; }

        /// <summary>The claim on this menu's choice, while one is held or committed.</summary>
        public DialogueChoiceReservation Reservation { get; internal set; }

        /// <summary>The answer at a position, or null outside the menu.</summary>
        public string AnswerIdAt(int index)
        {
            return index >= 0 && index < answerIds.Length ? answerIds[index] : null;
        }

        /// <summary>The chooser at a position, or the default key outside the list.</summary>
        public PeerSessionKey EligibleChooserAt(int index)
        {
            return index >= 0 && index < eligibleChoosers.Length
                ? eligibleChoosers[index]
                : default(PeerSessionKey);
        }

        /// <summary>
        /// True only for the exact admission that was listed. A chooser who left
        /// and came back holds a different key and is not eligible for a menu
        /// published before the return.
        /// </summary>
        public bool IsEligible(PeerSessionKey chooser)
        {
            if (!chooser.IsValid)
                return false;
            for (int i = 0; i < eligibleChoosers.Length; i++)
            {
                if (eligibleChoosers[i] == chooser)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when the same account is listed under another admission, which
        /// lets a refusal say "stale admission" instead of "never invited".
        /// </summary>
        internal bool ListsAnotherAdmissionOf(PeerSessionKey chooser)
        {
            for (int i = 0; i < eligibleChoosers.Length; i++)
            {
                if (eligibleChoosers[i] != chooser &&
                    eligibleChoosers[i].IsSamePeer(chooser))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// One owner's dialogue session as the ledger holds it.
    ///
    /// Dialogue state used to be one set of fields for the whole machine: one
    /// initiator, one last advancer, one menu. This record is that state for a
    /// single owner admission, so two owners' dialogues can exist side by side
    /// and nothing one of them does is written into the other's.
    ///
    /// Only the ledger changes a record. Everything is readable so integrating
    /// code can mirror a session, and nothing is settable from outside so a
    /// handler cannot bypass the control rule by writing a field.
    /// </summary>
    public sealed class DialogueSessionRecord
    {
        internal DialogueSessionRecord(
            PresentationClaim claim,
            DialogueControlRule rule,
            DialogueSessionOrigin origin,
            ulong sessionSerial,
            ulong menuHighWater)
        {
            Claim = claim;
            Rule = rule;
            Origin = origin;
            Controller = claim.Owner;
            SessionSerial = sessionSerial;
            MenuHighWater = menuHighWater;
        }

        /// <summary>The admission the session belongs to. Same as the claim's owner.</summary>
        public PeerSessionKey Owner => Claim.Owner;

        /// <summary>What the session occupies; the input to arbitration.</summary>
        public PresentationClaim Claim { get; }

        public DialogueControlRule Rule { get; }
        public DialogueSessionOrigin Origin { get; }

        /// <summary>
        /// Who currently drives the bubble. The owner when the session begins
        /// and whenever the owner publishes a menu; under <c>OwnerOnly</c> it is
        /// the owner throughout.
        /// </summary>
        public PeerSessionKey Controller { get; internal set; }

        /// <summary>
        /// A number this ledger gives each session it begins. It is local
        /// bookkeeping, never sent, and only tells two sessions of one owner
        /// apart on this machine.
        /// </summary>
        public ulong SessionSerial { get; }

        public ulong AdvanceCount { get; internal set; }

        /// <summary>
        /// How many lines the session has moved on: one per accepted advance and
        /// one per committed choice. Nothing carries it yet; it is the value a
        /// later frame would need to order lines inside one session.
        /// </summary>
        public ulong LineSequence { get; internal set; }

        /// <summary>
        /// The highest menu generation this owner admission has published. A
        /// menu at or below it is a replay or a straggler.
        /// </summary>
        public ulong MenuHighWater { get; internal set; }

        /// <summary>The latest published menu, or null before the first one.</summary>
        public DialogueMenuGrant ActiveMenu { get; internal set; }

        /// <summary>
        /// Why the record left the ledger, or <c>None</c> while it is held. Set
        /// before the release callback runs, so a callback and anyone keeping a
        /// reference can tell a live record from a released one.
        /// </summary>
        public PeerRecordReleaseReason ReleaseReason { get; internal set; }

        public bool IsReleased => ReleaseReason != PeerRecordReleaseReason.None;
    }
}
