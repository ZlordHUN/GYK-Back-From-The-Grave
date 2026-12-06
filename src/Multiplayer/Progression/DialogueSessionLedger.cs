using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What a ledger call decided. Zero is the refused default, so a result
    /// nobody set can never read as an acceptance. A call returns true only for
    /// <see cref="Accepted"/>, <see cref="AcceptedIndependent"/>,
    /// <see cref="RetainedEarly"/> and for a repeated
    /// commit answered <see cref="DuplicateKept"/>.
    /// </summary>
    public enum DialogueLedgerResult : byte
    {
        /// <summary>
        /// No decision. Left by a take that found nothing retained: there was no
        /// request to judge. Never an acceptance.
        /// </summary>
        None = 0,

        Accepted = 1,

        /// <summary>The session began beside other live sessions it does not touch.</summary>
        AcceptedIndependent = 2,

        /// <summary>
        /// The same request was already honoured and what is held was kept as it
        /// is: a repeated begin, a repeated commit or a repeated release.
        /// </summary>
        DuplicateKept = 3,

        /// <summary>Legacy value; retained admission does not evict other owners.</summary>
        Superseded = 4,

        /// <summary>Legacy value; presentation conflicts do not reject retained sessions.</summary>
        RejectedConflict = 5,

        /// <summary>A fixed table is full. Nothing was evicted to make room.</summary>
        RejectedCapacity = 6,

        /// <summary>No session is held for the named owner admission.</summary>
        RejectedNoSession = 7,

        /// <summary>The actor is not the one the session's rule lets act.</summary>
        RejectedNotController = 8,

        /// <summary>The menu generation is not the live one, or is at or below the high-water mark.</summary>
        RejectedStaleGeneration = 9,

        /// <summary>The key names an admission of this account that is not the one on record.</summary>
        RejectedStaleIncarnation = 10,

        RejectedInvalid = 11,

        /// <summary>The menu's one choice is already claimed or committed.</summary>
        RejectedAlreadyChosen = 12,

        /// <summary>The index is outside the menu or names a different answer.</summary>
        RejectedAnswerMismatch = 13,

        /// <summary>The chooser was not listed for this menu.</summary>
        RejectedNotEligible = 14,

        /// <summary>A choice that arrived before its menu is held until the menu arrives.</summary>
        RetainedEarly = 15,

        /// <summary>Two different early choices named one menu; neither may be applied.</summary>
        RejectedEarlyConflict = 16
    }

    /// <summary>
    /// A choice that arrived before the menu it answers, handed back once the
    /// menu is there. It is only a remembered request: it has passed no
    /// eligibility or answer check and must still be reserved like any choice.
    /// </summary>
    public readonly struct DialogueEarlyChoice
    {
        public DialogueEarlyChoice(
            PeerSessionKey owner,
            PeerSessionKey chooser,
            ulong menuGeneration,
            int choiceIndex,
            string answerId)
        {
            Owner = owner;
            Chooser = chooser;
            MenuGeneration = menuGeneration;
            ChoiceIndex = choiceIndex;
            AnswerId = answerId;
        }

        public PeerSessionKey Owner { get; }
        public PeerSessionKey Chooser { get; }
        public ulong MenuGeneration { get; }
        public int ChoiceIndex { get; }
        public string AnswerId { get; }
    }

    /// <summary>
    /// One dialogue session per owner admission, with a declared control rule
    /// and an exactly-once choice.
    ///
    /// The dialogue mirror keeps a single session for the whole machine. A
    /// second player's start overwrites the first, a third player's advance
    /// drops the menu another player published, and a remote end can close a
    /// dialogue the local player owns. None of that needs a new message to fix:
    /// every dialogue frame already comes from an authenticated sender, so the
    /// state can be filed under that sender. This ledger is that filing.
    ///
    /// <list type="bullet">
    /// <item>A session is found only by its owner's exact key. A start, menu,
    /// hover or end from one peer therefore cannot reach another owner's
    /// record, and an advance reaches one only when the caller names it and the
    /// session's rule allows that actor.</item>
    /// <item>Each admitted owner retains a record independently. A local
    /// presentation selector may choose one physical UI, but selection never
    /// evicts another owner's conversation record.</item>
    /// <item>A menu has one choice. It is reserved before the caller runs any
    /// callback, committed once, and released only while uncommitted.</item>
    /// <item>Every table is fixed in size and fails closed. Peer traffic can
    /// fill one and can never grow it or push another owner's state out.</item>
    /// </list>
    ///
    /// A refused call changes nothing. Keys are copied identities, not proof of
    /// admission: the caller resolves and validates the authenticated actor
    /// first and passes the key it got. The ledger has no clock and no thread;
    /// the caller passes its own clock value where a deadline is involved, and
    /// all calls come from the thread that owns the session.
    ///
    /// Its one caller is the record-only shadow in DialogueSync
    /// (<see cref="DialogueSessionShadow"/>). It decides and records; it sends
    /// nothing and applies nothing to the game. Nothing reads its results to
    /// decide dialogue behaviour. Its records are released through
    /// <see cref="PeerSessionReleaseHub"/> on departure and at session end.
    /// </summary>
    public sealed class DialogueSessionLedger : IPeerSessionRecords
    {
        /// <summary>The defensive size shared with the other peer-keyed tables.</summary>
        public const int DefaultMaxSessions = PeerSessionRecordLimits.DefaultMaxRecords;

        /// <summary>Most answers one menu may list.</summary>
        public const int MaxAnswers = 64;

        /// <summary>Most choosers one menu may list, the owner included.</summary>
        public const int MaxEligibleChoosers = 16;

        /// <summary>Most early choices held at once, across all owners.</summary>
        public const int MaxEarlyChoices = 32;

        /// <summary>
        /// Longest answer identifier a menu or choice may carry. Identifiers
        /// arrive from peers; a bound keeps every comparison cheap.
        /// </summary>
        public const int MaxAnswerIdLength = 1024;

        /// <summary>
        /// The highest menu generation accepted. It is the ceiling the transport
        /// already applies to the generation field, repeated here because this
        /// class links nothing from the transport; a harness pins the two
        /// literals to each other.
        /// </summary>
        public const ulong MaximumMenuGeneration = 0x7FFFFFFFFFFFFFFFUL;

        /// <summary>The hover index that means no answer is pointed at.</summary>
        public const int NoHover = -1;

        private const string CallbackFaultMessage =
            "One or more dialogue session release callbacks failed.";

        /// <summary>
        /// The highest menu generation one owner admission has published. Held
        /// apart from the session because it has to outlive it: an old menu
        /// replayed after the owner's next dialogue began must still be refused.
        /// </summary>
        private sealed class MenuMark
        {
            public ulong Generation;
        }

        private sealed class EarlyChoice
        {
            public PeerSessionKey Owner;
            public PeerSessionKey Chooser;
            public ulong MenuGeneration;
            public int ChoiceIndex;
            public string AnswerId;
            public double ExpiresAt;
            public bool Conflicted;
        }

        private readonly PeerSessionRecordTable<DialogueSessionRecord> sessions;
        private readonly PeerSessionRecordTable<MenuMark> marks;
        private readonly List<EarlyChoice> earlyChoices = new List<EarlyChoice>();
        private readonly Action<PeerSessionKey, DialogueSessionRecord, PeerRecordReleaseReason>
            onRelease;
        private ulong lastSessionSerial;

        /// <param name="maxSessions">Fixed capacity, from one to
        /// <c>PeerSessionRecordLimits.MaxSupportedRecords</c>.</param>
        /// <param name="onRelease">Called once for every session that leaves
        /// the ledger, whatever the reason, after the ledger is in its final
        /// state. May be null.</param>
        public DialogueSessionLedger(
            int maxSessions,
            Action<PeerSessionKey, DialogueSessionRecord, PeerRecordReleaseReason> onRelease)
        {
            sessions = new PeerSessionRecordTable<DialogueSessionRecord>(
                maxSessions,
                OnSessionReleased);
            marks = new PeerSessionRecordTable<MenuMark>(maxSessions, null);
            this.onRelease = onRelease;
        }

        public int MaxSessions => sessions.MaxRecords;

        /// <summary>Number of live sessions, for diagnostics and tests.</summary>
        public int Count => sessions.Count;

        /// <summary>Number of early choices held, for diagnostics and tests.</summary>
        public int EarlyChoiceCount => earlyChoices.Count;

        /// <summary>The session held for exactly this owner admission, if any.</summary>
        public bool TryGet(PeerSessionKey owner, out DialogueSessionRecord record)
        {
            return sessions.TryGet(owner, out record);
        }

        /// <summary>The live sessions in ascending Steam ID, as a copy.</summary>
        public IReadOnlyList<PeerSessionRecordEntry<DialogueSessionRecord>> SnapshotOrdered()
        {
            return sessions.SnapshotOrdered();
        }

        /// <summary>
        /// Begin a dialogue session for the claim's owner.
        ///
        /// True only when the offered session is held when the call returns.
        /// The claim must be a dialogue-lane claim; other lanes are handled by
        /// their own stores. Other owners' records are retained independently,
        /// even when they target the same NPC or belong to a party-wide scene.
        /// This method does not select the one native UI that may be shown, and
        /// <paramref name="supersededOwner"/> is always the default key.
        ///
        /// The owner's own state is not a rival. The same target again is a
        /// duplicate and keeps the live session exactly as it is, deadline
        /// included. A different target replaces the owner's previous session,
        /// because a player's own dialogues follow one another, but only once
        /// the new one is admitted. A session left by an earlier admission of
        /// the same account is replaced with <c>AdmissionChanged</c>, and a
        /// claim from an admission older than the one on record is refused.
        ///
        /// Release callbacks that throw do not stop the begin: the ledger is
        /// brought to its final state first and the faults are then reported
        /// together as one <c>AggregateException</c>.
        /// </summary>
        public bool TryBegin(
            PresentationClaim claim,
            DialogueControlRule rule,
            DialogueSessionOrigin origin,
            double expiresAt,
            out DialogueLedgerResult result,
            out PeerSessionKey supersededOwner)
        {
            supersededOwner = default(PeerSessionKey);
            if (!claim.IsValid ||
                claim.Lane != PresentationLane.NpcDialogue ||
                !DialogueSessionRules.IsSupported(rule) ||
                !DialogueSessionRules.IsDefined(origin) ||
                double.IsNaN(expiresAt))
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            PeerSessionKey owner = claim.Owner;
            bool replacesOwnSession = false;
            if (sessions.TryGetBySteamId(
                    owner.SteamId,
                    out PeerSessionKey heldKey,
                    out DialogueSessionRecord held))
            {
                if (heldKey == owner)
                {
                    if (string.Equals(
                            held.Claim.TargetIdentity,
                            claim.TargetIdentity,
                            StringComparison.Ordinal))
                    {
                        result = DialogueLedgerResult.DuplicateKept;
                        return false;
                    }

                    replacesOwnSession = true;
                }
                else if (!owner.IsNewerIncarnationOf(heldKey))
                {
                    result = DialogueLedgerResult.RejectedStaleIncarnation;
                    return false;
                }
            }

            List<Exception> faults = null;

            if (replacesOwnSession)
                ReleaseCollecting(owner, PeerRecordReleaseReason.Superseded, ref faults);

            ulong highWater = 0UL;
            if (marks.TryGet(owner, out MenuMark mark))
                highWater = mark.Generation;

            lastSessionSerial++;
            var record = new DialogueSessionRecord(
                claim,
                rule,
                origin,
                lastSessionSerial,
                highWater);
            PeerRecordAddResult added = PeerRecordAddResult.None;
            try
            {
                sessions.TryAdd(owner, record, expiresAt, out added);
            }
            catch (AggregateException fault)
            {
                Collect(ref faults, fault);
            }

            // Asked of the table and not of the add's answer: a release callback
            // that ran in between may have released what was just filed.
            bool heldNow =
                sessions.TryGet(owner, out DialogueSessionRecord current) &&
                object.ReferenceEquals(current, record);
            if (!heldNow)
            {
                result = RefusalFor(added);
                ThrowIfFaulted(faults);
                return false;
            }

            result = sessions.Count == 1
                ? DialogueLedgerResult.Accepted
                : DialogueLedgerResult.AcceptedIndependent;
            ThrowIfFaulted(faults);
            return true;
        }

        /// <summary>
        /// Advance the bubble of the named session on behalf of an actor.
        ///
        /// The session is named by the caller, never inferred: an advance cannot
        /// land in whichever session happens to be current. Under
        /// <c>OwnerOnly</c> only the owner advances. Under <c>LastAdvancer</c>
        /// any actor the caller admitted may, and becomes the controller. An
        /// advance never touches the session's menu; only a newer menu, a
        /// commit or the session's release does.
        /// </summary>
        public bool TryAdvance(
            PeerSessionKey sessionOwner,
            PeerSessionKey actor,
            out DialogueLedgerResult result)
        {
            if (!sessionOwner.IsValid || !actor.IsValid)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (!TryFind(sessionOwner, out DialogueSessionRecord record, out result))
                return false;

            bool actorIsOwner = actor == record.Owner;
            if (!actorIsOwner && actor.IsSamePeer(record.Owner))
            {
                result = DialogueLedgerResult.RejectedStaleIncarnation;
                return false;
            }
            if (!DialogueSessionRules.MayAdvance(record.Rule, actorIsOwner))
            {
                result = DialogueLedgerResult.RejectedNotController;
                return false;
            }

            record.Controller = actor;
            record.AdvanceCount++;
            record.LineSequence++;
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Publish the owner's next answer menu into the owner's own session.
        ///
        /// The generation must lie between one and
        /// <see cref="MaximumMenuGeneration"/> and above everything this owner
        /// admission has published before, in this session or an earlier one, so
        /// a replayed or reordered menu cannot reopen a choice. The answers and
        /// choosers are copied. The owner is always eligible and need not be
        /// listed; the list may not name one account twice.
        ///
        /// A newer menu replaces the previous one. A claim that was reserved on
        /// the previous menu and not committed is released with it, so a choice
        /// in flight for the old menu cannot be committed against the new one.
        /// The publisher is the one showing the menu, so it is the controller
        /// from here on.
        /// </summary>
        public bool TryPublishMenu(
            PeerSessionKey owner,
            ulong generation,
            IReadOnlyList<string> answerIds,
            IReadOnlyList<PeerSessionKey> eligibleChoosers,
            out DialogueLedgerResult result)
        {
            if (!owner.IsValid ||
                !IsMenuGeneration(generation) ||
                answerIds == null ||
                answerIds.Count < 1 ||
                answerIds.Count > MaxAnswers ||
                eligibleChoosers == null)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            var answers = new string[answerIds.Count];
            for (int i = 0; i < answers.Length; i++)
            {
                if (!IsAnswerId(answerIds[i]))
                {
                    result = DialogueLedgerResult.RejectedInvalid;
                    return false;
                }

                answers[i] = answerIds[i];
            }

            var choosers = new List<PeerSessionKey>(MaxEligibleChoosers);
            choosers.Add(owner);
            for (int i = 0; i < eligibleChoosers.Count; i++)
            {
                PeerSessionKey chooser = eligibleChoosers[i];
                if (chooser == owner)
                    continue;
                if (!chooser.IsValid || ListsPeer(choosers, chooser))
                {
                    result = DialogueLedgerResult.RejectedInvalid;
                    return false;
                }
                if (choosers.Count >= MaxEligibleChoosers)
                {
                    result = DialogueLedgerResult.RejectedCapacity;
                    return false;
                }

                choosers.Add(chooser);
            }

            if (!TryFind(owner, out DialogueSessionRecord record, out result))
                return false;

            MenuMark mark = null;
            if (marks.TryGetBySteamId(
                    owner.SteamId,
                    out PeerSessionKey markKey,
                    out MenuMark heldMark))
            {
                if (markKey == owner)
                {
                    mark = heldMark;
                }
                else if (!owner.IsNewerIncarnationOf(markKey))
                {
                    result = DialogueLedgerResult.RejectedStaleIncarnation;
                    return false;
                }
            }
            else if (marks.Count >= marks.MaxRecords)
            {
                // Marks outlive sessions, so the table can be full of owners
                // with no live dialogue. It still fails closed: a mark dropped
                // to make room is a replay window reopened.
                result = DialogueLedgerResult.RejectedCapacity;
                return false;
            }

            if (generation <= record.MenuHighWater ||
                (mark != null && generation <= mark.Generation))
            {
                result = DialogueLedgerResult.RejectedStaleGeneration;
                return false;
            }

            if (mark != null)
            {
                mark.Generation = generation;
            }
            else if (!marks.TryAdd(
                         owner,
                         new MenuMark { Generation = generation },
                         PeerSessionRecordLimits.NeverExpires,
                         out PeerRecordAddResult _))
            {
                result = DialogueLedgerResult.RejectedCapacity;
                return false;
            }

            DetachMenu(record.ActiveMenu);
            record.MenuHighWater = generation;
            record.ActiveMenu = new DialogueMenuGrant(
                generation,
                answers,
                choosers.ToArray());
            record.Controller = record.Owner;
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Claim the one choice of the owner's live menu for a chooser.
        ///
        /// Call this before any callback that applies the choice. From the
        /// moment it returns true the menu is reserved, so a duplicate that
        /// arrives while the first application is still running, including one
        /// delivered by a callback re-entering the handler, is refused with
        /// <c>RejectedAlreadyChosen</c>. The caller then either commits the
        /// claim or, on a path that changed nothing, releases it.
        ///
        /// The index and the answer must name the same entry of the published
        /// list. Under <c>OwnerOnly</c> only the owner may choose; otherwise the
        /// chooser must be on the menu's list under the exact admission listed.
        /// </summary>
        public bool TryReserveChoice(
            PeerSessionKey owner,
            ulong generation,
            PeerSessionKey chooser,
            int choiceIndex,
            string answerId,
            out DialogueChoiceReservation reservation,
            out DialogueLedgerResult result)
        {
            reservation = null;
            if (!owner.IsValid ||
                !chooser.IsValid ||
                !IsMenuGeneration(generation) ||
                choiceIndex < 0 ||
                !IsAnswerId(answerId))
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (!TryFind(owner, out DialogueSessionRecord record, out result))
                return false;

            DialogueMenuGrant menu = record.ActiveMenu;
            if (menu == null || menu.Generation != generation)
            {
                result = DialogueLedgerResult.RejectedStaleGeneration;
                return false;
            }
            if (menu.State != DialogueMenuState.Open)
            {
                result = DialogueLedgerResult.RejectedAlreadyChosen;
                return false;
            }

            bool chooserIsOwner = chooser == record.Owner;
            if (!chooserIsOwner && chooser.IsSamePeer(record.Owner))
            {
                result = DialogueLedgerResult.RejectedStaleIncarnation;
                return false;
            }
            if (!DialogueSessionRules.MayChoose(record.Rule, chooserIsOwner))
            {
                result = DialogueLedgerResult.RejectedNotController;
                return false;
            }
            if (!menu.IsEligible(chooser))
            {
                result = menu.ListsAnotherAdmissionOf(chooser)
                    ? DialogueLedgerResult.RejectedStaleIncarnation
                    : DialogueLedgerResult.RejectedNotEligible;
                return false;
            }
            if (choiceIndex >= menu.AnswerCount ||
                !string.Equals(
                    menu.AnswerIdAt(choiceIndex),
                    answerId,
                    StringComparison.Ordinal))
            {
                result = DialogueLedgerResult.RejectedAnswerMismatch;
                return false;
            }

            reservation = new DialogueChoiceReservation(
                record.Owner,
                chooser,
                record.SessionSerial,
                generation,
                choiceIndex,
                answerId);
            menu.Reservation = reservation;
            menu.State = DialogueMenuState.Reserved;
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Make a reserved choice final. The menu is consumed and answers
        /// nothing further.
        ///
        /// Committing the same choice again is true with <c>DuplicateKept</c>
        /// and changes nothing, so a caller that cannot tell whether its first
        /// commit landed may repeat it. A claim for a different chooser, index
        /// or answer than the one the menu holds is refused, as is a claim that
        /// was released, whose menu was replaced or whose session is gone.
        /// </summary>
        public bool CommitChoice(
            DialogueChoiceReservation reservation,
            out DialogueLedgerResult result)
        {
            if (!TryFindMenu(
                    reservation,
                    out DialogueSessionRecord record,
                    out DialogueMenuGrant menu,
                    out result))
            {
                return false;
            }

            DialogueChoiceReservation held = menu.Reservation;
            if (menu.State == DialogueMenuState.Open || held == null)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (reservation.State == DialogueChoiceState.Released ||
                !held.IsSameChoice(reservation))
            {
                result = DialogueLedgerResult.RejectedAlreadyChosen;
                return false;
            }
            if (menu.State == DialogueMenuState.Consumed)
            {
                result = DialogueLedgerResult.DuplicateKept;
                return true;
            }

            held.State = DialogueChoiceState.Committed;
            menu.State = DialogueMenuState.Consumed;
            record.LineSequence++;
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Give a reserved choice back, for the path that refused the choice
        /// without changing anything. The menu is open again and the same or
        /// another chooser may reserve it. A committed choice cannot be given
        /// back, and releasing twice is false with <c>DuplicateKept</c>.
        /// </summary>
        public bool ReleaseChoice(
            DialogueChoiceReservation reservation,
            out DialogueLedgerResult result)
        {
            if (reservation != null &&
                reservation.State == DialogueChoiceState.Released)
            {
                result = DialogueLedgerResult.DuplicateKept;
                return false;
            }
            if (!TryFindMenu(
                    reservation,
                    out DialogueSessionRecord _,
                    out DialogueMenuGrant menu,
                    out result))
            {
                return false;
            }

            if (reservation.State == DialogueChoiceState.Committed ||
                menu.State == DialogueMenuState.Consumed)
            {
                result = DialogueLedgerResult.RejectedAlreadyChosen;
                return false;
            }
            if (menu.State != DialogueMenuState.Reserved ||
                !object.ReferenceEquals(menu.Reservation, reservation))
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            ReleaseReservation(menu);
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Remember a choice whose menu has not been published here yet. The
        /// choice and the menu travel separately and may arrive in either order.
        ///
        /// One candidate is held per owner and generation. The same choice again
        /// is kept as it is. A different choice for the same menu marks the
        /// candidate conflicted and is refused; a conflicted candidate is never
        /// handed back, because which of the two the owner's machine applied is
        /// not knowable here. Candidates past their deadline are dropped first,
        /// and a full table refuses instead of dropping a live one.
        /// </summary>
        public bool TryRetainEarlyChoice(
            PeerSessionKey owner,
            ulong generation,
            PeerSessionKey chooser,
            int choiceIndex,
            string answerId,
            double now,
            double expiresAt,
            out DialogueLedgerResult result)
        {
            if (!owner.IsValid ||
                !chooser.IsValid ||
                !IsMenuGeneration(generation) ||
                choiceIndex < 0 ||
                choiceIndex >= MaxAnswers ||
                !IsAnswerId(answerId) ||
                double.IsNaN(now) ||
                double.IsNaN(expiresAt) ||
                expiresAt <= now)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            DropExpiredEarlyChoices(now);
            if (marks.TryGet(owner, out MenuMark mark) &&
                generation <= mark.Generation)
            {
                result = DialogueLedgerResult.RejectedStaleGeneration;
                return false;
            }

            int index = IndexOfEarlyChoice(owner, generation);
            if (index >= 0)
            {
                EarlyChoice existing = earlyChoices[index];
                if (!existing.Conflicted &&
                    existing.Chooser == chooser &&
                    existing.ChoiceIndex == choiceIndex &&
                    string.Equals(existing.AnswerId, answerId, StringComparison.Ordinal))
                {
                    result = DialogueLedgerResult.RetainedEarly;
                    return true;
                }

                existing.Conflicted = true;
                result = DialogueLedgerResult.RejectedEarlyConflict;
                return false;
            }

            if (earlyChoices.Count >= MaxEarlyChoices)
            {
                result = DialogueLedgerResult.RejectedCapacity;
                return false;
            }

            earlyChoices.Add(new EarlyChoice
            {
                Owner = owner,
                Chooser = chooser,
                MenuGeneration = generation,
                ChoiceIndex = choiceIndex,
                AnswerId = answerId,
                ExpiresAt = expiresAt
            });
            result = DialogueLedgerResult.RetainedEarly;
            return true;
        }

        /// <summary>
        /// Take the early choice held for a menu, once that menu is published.
        /// The candidate leaves the table whatever the answer. False with
        /// <c>None</c> means nothing was held, which is the ordinary case;
        /// false with <c>RejectedEarlyConflict</c> means two different choices
        /// had arrived and neither may be applied.
        /// </summary>
        public bool TryTakeEarlyChoice(
            PeerSessionKey owner,
            ulong generation,
            double now,
            out DialogueEarlyChoice choice,
            out DialogueLedgerResult result)
        {
            choice = default(DialogueEarlyChoice);
            if (!owner.IsValid || !IsMenuGeneration(generation) || double.IsNaN(now))
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            DropExpiredEarlyChoices(now);
            int index = IndexOfEarlyChoice(owner, generation);
            if (index < 0)
            {
                result = DialogueLedgerResult.None;
                return false;
            }

            EarlyChoice taken = earlyChoices[index];
            earlyChoices.RemoveAt(index);
            if (taken.Conflicted)
            {
                result = DialogueLedgerResult.RejectedEarlyConflict;
                return false;
            }

            choice = new DialogueEarlyChoice(
                taken.Owner,
                taken.Chooser,
                taken.MenuGeneration,
                taken.ChoiceIndex,
                taken.AnswerId);
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Record which answer the controller points at in the owner's live
        /// menu, or <see cref="NoHover"/> for none.
        ///
        /// The hover frame carries no generation today, so zero means "unknown"
        /// and is matched against whatever menu is live. A non-zero generation
        /// must be the live menu's. A hover is presentation only: it is refused
        /// for a consumed menu and it never reserves or changes a choice.
        /// </summary>
        public bool TryHover(
            PeerSessionKey owner,
            ulong generation,
            PeerSessionKey actor,
            int choiceIndex,
            out DialogueLedgerResult result)
        {
            if (!owner.IsValid ||
                !actor.IsValid ||
                generation > MaximumMenuGeneration ||
                choiceIndex < NoHover)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (!TryFind(owner, out DialogueSessionRecord record, out result))
                return false;

            DialogueMenuGrant menu = record.ActiveMenu;
            if (menu == null || (generation != 0UL && menu.Generation != generation))
            {
                result = DialogueLedgerResult.RejectedStaleGeneration;
                return false;
            }
            if (menu.State == DialogueMenuState.Consumed)
            {
                result = DialogueLedgerResult.RejectedAlreadyChosen;
                return false;
            }
            if (actor != record.Controller)
            {
                result = actor.IsSamePeer(record.Controller)
                    ? DialogueLedgerResult.RejectedStaleIncarnation
                    : DialogueLedgerResult.RejectedNotController;
                return false;
            }
            if (choiceIndex >= menu.AnswerCount)
            {
                result = DialogueLedgerResult.RejectedAnswerMismatch;
                return false;
            }

            menu.HoverIndex = choiceIndex;
            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// End the owner's session.
        ///
        /// A peer can only end its own: pass the owner's key as the actor. Any
        /// other peer's key is refused whatever the session's rule, which is
        /// what stops a remote end from closing a dialogue someone else owns.
        /// The default key as the actor means the local machine itself is
        /// tearing the session down, and that has to say why: every named
        /// reason except <c>Completed</c>, because only the owner can state that
        /// its dialogue ran to its end. An unnamed reason throws, as it does for
        /// every release.
        /// </summary>
        public bool TryEnd(
            PeerSessionKey owner,
            PeerSessionKey actor,
            PeerRecordReleaseReason reason,
            out DialogueLedgerResult result)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (!owner.IsValid)
            {
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (!TryFind(owner, out DialogueSessionRecord record, out result))
                return false;

            if (actor.IsValid)
            {
                if (actor != record.Owner)
                {
                    result = actor.IsSamePeer(record.Owner)
                        ? DialogueLedgerResult.RejectedStaleIncarnation
                        : DialogueLedgerResult.RejectedNotController;
                    return false;
                }
            }
            else if (actor != default(PeerSessionKey) ||
                     reason == PeerRecordReleaseReason.Completed)
            {
                // A partly minted key is nobody, not the local machine, and
                // the local machine may not claim completion.
                result = DialogueLedgerResult.RejectedInvalid;
                return false;
            }

            if (!sessions.Release(record.Owner, reason))
            {
                result = DialogueLedgerResult.RejectedNoSession;
                return false;
            }

            result = DialogueLedgerResult.Accepted;
            return true;
        }

        /// <summary>
        /// Release the session of exactly this admission. The owner's menu
        /// high-water mark is kept, so a menu replayed after the session is
        /// still refused.
        /// </summary>
        public bool Release(PeerSessionKey key, PeerRecordReleaseReason reason)
        {
            return sessions.Release(key, reason);
        }

        /// <summary>
        /// The peer is gone: release its session in any admission, forget its
        /// menu mark and early choices, and take it out of other owners'
        /// sessions, where it may be the controller or hold an uncommitted
        /// claim. The count is of sessions released.
        /// </summary>
        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL)
                return 0;

            // Bookkeeping first: none of it runs a callback, so the ledger is
            // final apart from the session itself when the callback runs.
            marks.ReleasePeer(steamId, reason);
            DetachActors(key => key.SteamId == steamId);
            return sessions.ReleasePeer(steamId, reason);
        }

        /// <summary>
        /// Release every session whose owner key the caller no longer
        /// recognises, and drop the marks, early choices, controllers and
        /// uncommitted claims of keys it no longer recognises.
        ///
        /// The predicate is asked about every bookkeeping key before anything
        /// is changed, so a predicate that throws there leaves the ledger as it
        /// was. The sessions are then swept by the table under its own
        /// contract. The count is of sessions released.
        /// </summary>
        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            var asked = new List<PeerSessionKey>();
            var stale = new List<PeerSessionKey>();
            IReadOnlyList<PeerSessionRecordEntry<MenuMark>> heldMarks = marks.SnapshotOrdered();
            for (int i = 0; i < heldMarks.Count; i++)
                AskOnce(heldMarks[i].Key, isCurrent, asked, stale);
            IReadOnlyList<PeerSessionRecordEntry<DialogueSessionRecord>> held =
                sessions.SnapshotOrdered();
            for (int i = 0; i < held.Count; i++)
            {
                DialogueSessionRecord record = held[i].Record;
                AskOnce(record.Controller, isCurrent, asked, stale);
                DialogueMenuGrant menu = record.ActiveMenu;
                if (menu != null && menu.Reservation != null)
                    AskOnce(menu.Reservation.Chooser, isCurrent, asked, stale);
            }
            for (int i = 0; i < earlyChoices.Count; i++)
            {
                AskOnce(earlyChoices[i].Owner, isCurrent, asked, stale);
                AskOnce(earlyChoices[i].Chooser, isCurrent, asked, stale);
            }

            if (stale.Count > 0)
            {
                marks.ReleaseStale(key => !stale.Contains(key), reason);
                DetachActors(key => stale.Contains(key));
            }

            return sessions.ReleaseStale(isCurrent, reason);
        }

        /// <summary>
        /// Release, with <c>TimedOut</c>, every session whose deadline has been
        /// reached, and drop the early choices whose deadline has. A clock that
        /// is not a number expires nothing.
        /// </summary>
        public int ReleaseExpired(double now)
        {
            if (double.IsNaN(now))
                return 0;

            DropExpiredEarlyChoices(now);
            return sessions.ReleaseExpired(now);
        }

        /// <summary>
        /// Release every session and forget every mark and early choice: the
        /// whole dialogue state of this machine starts over.
        /// </summary>
        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));

            marks.ReleaseAll(reason);
            earlyChoices.Clear();
            return sessions.ReleaseAll(reason);
        }

        private static bool IsMenuGeneration(ulong generation)
        {
            return generation != 0UL && generation <= MaximumMenuGeneration;
        }

        private static bool IsAnswerId(string answerId)
        {
            return !string.IsNullOrEmpty(answerId) &&
                   answerId.Length <= MaxAnswerIdLength;
        }

        private static bool ListsPeer(List<PeerSessionKey> keys, PeerSessionKey candidate)
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i].IsSamePeer(candidate))
                    return true;
            }

            return false;
        }

        private static void AskOnce(
            PeerSessionKey key,
            Func<PeerSessionKey, bool> isCurrent,
            List<PeerSessionKey> asked,
            List<PeerSessionKey> stale)
        {
            if (!key.IsValid || asked.Contains(key))
                return;

            asked.Add(key);
            if (!isCurrent(key))
                stale.Add(key);
        }

        private static DialogueLedgerResult RefusalFor(PeerRecordAddResult added)
        {
            switch (added)
            {
                case PeerRecordAddResult.DuplicateSameIncarnation:
                    return DialogueLedgerResult.DuplicateKept;
                case PeerRecordAddResult.RejectedStaleIncarnation:
                    return DialogueLedgerResult.RejectedStaleIncarnation;
                case PeerRecordAddResult.RejectedCapacity:
                    return DialogueLedgerResult.RejectedCapacity;
                case PeerRecordAddResult.Added:
                case PeerRecordAddResult.ReplacedOlderIncarnation:
                case PeerRecordAddResult.ReleasedDuringReplacement:
                    // Filed, then released by a callback before the call
                    // returned: its teardown has run and nothing is held.
                    return DialogueLedgerResult.RejectedNoSession;
                default:
                    return DialogueLedgerResult.RejectedInvalid;
            }
        }

        private static void Collect(ref List<Exception> faults, Exception fault)
        {
            if (faults == null)
                faults = new List<Exception>();
            faults.Add(fault);
        }

        private static void ThrowIfFaulted(List<Exception> faults)
        {
            if (faults != null)
                throw new AggregateException(CallbackFaultMessage, faults);
        }

        private void ReleaseCollecting(
            PeerSessionKey key,
            PeerRecordReleaseReason reason,
            ref List<Exception> faults)
        {
            try
            {
                sessions.Release(key, reason);
            }
            catch (AggregateException fault)
            {
                // The table removed the record before the callback ran, so the
                // release itself is complete; only the report is deferred.
                Collect(ref faults, fault);
            }
        }

        /// <summary>
        /// The session of exactly this admission, or the reason there is none:
        /// a key older than the admission on record is a straggler, anything
        /// else simply has no session.
        /// </summary>
        private bool TryFind(
            PeerSessionKey owner,
            out DialogueSessionRecord record,
            out DialogueLedgerResult refusal)
        {
            if (sessions.TryGet(owner, out record))
            {
                refusal = DialogueLedgerResult.None;
                return true;
            }

            refusal =
                sessions.TryGetBySteamId(
                    owner.SteamId,
                    out PeerSessionKey heldKey,
                    out DialogueSessionRecord _) &&
                !owner.IsNewerIncarnationOf(heldKey)
                    ? DialogueLedgerResult.RejectedStaleIncarnation
                    : DialogueLedgerResult.RejectedNoSession;
            record = null;
            return false;
        }

        /// <summary>
        /// The live menu a claim was made on. A claim made in an earlier session
        /// of the same owner, or on a menu that has since been replaced, finds
        /// nothing.
        /// </summary>
        private bool TryFindMenu(
            DialogueChoiceReservation reservation,
            out DialogueSessionRecord record,
            out DialogueMenuGrant menu,
            out DialogueLedgerResult refusal)
        {
            menu = null;
            if (reservation == null)
            {
                record = null;
                refusal = DialogueLedgerResult.RejectedInvalid;
                return false;
            }
            if (!TryFind(reservation.Owner, out record, out refusal))
                return false;
            if (record.SessionSerial != reservation.SessionSerial)
            {
                refusal = DialogueLedgerResult.RejectedNoSession;
                return false;
            }

            menu = record.ActiveMenu;
            if (menu == null || menu.Generation != reservation.MenuGeneration)
            {
                menu = null;
                refusal = DialogueLedgerResult.RejectedStaleGeneration;
                return false;
            }

            return true;
        }

        private int IndexOfEarlyChoice(PeerSessionKey owner, ulong generation)
        {
            for (int i = 0; i < earlyChoices.Count; i++)
            {
                if (earlyChoices[i].Owner == owner &&
                    earlyChoices[i].MenuGeneration == generation)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>A candidate expiring at ten is still held just before ten and dropped at ten.</summary>
        private void DropExpiredEarlyChoices(double now)
        {
            for (int i = earlyChoices.Count - 1; i >= 0; i--)
            {
                double expiresAt = earlyChoices[i].ExpiresAt;
                if (!double.IsPositiveInfinity(expiresAt) && expiresAt <= now)
                    earlyChoices.RemoveAt(i);
            }
        }

        /// <summary>
        /// Take departed actors out of the state that names them without being
        /// theirs: a session they controlled goes back to its owner, a claim
        /// they held and did not commit is released, and early choices they sent
        /// or that were for their menus are dropped.
        /// </summary>
        private void DetachActors(Func<PeerSessionKey, bool> isGone)
        {
            IReadOnlyList<PeerSessionRecordEntry<DialogueSessionRecord>> held =
                sessions.SnapshotOrdered();
            for (int i = 0; i < held.Count; i++)
            {
                DialogueSessionRecord record = held[i].Record;
                if (record.Controller != record.Owner && isGone(record.Controller))
                    record.Controller = record.Owner;

                DialogueMenuGrant menu = record.ActiveMenu;
                if (menu != null &&
                    menu.State == DialogueMenuState.Reserved &&
                    menu.Reservation != null &&
                    menu.Reservation.Chooser != record.Owner &&
                    isGone(menu.Reservation.Chooser))
                {
                    ReleaseReservation(menu);
                }
            }

            for (int i = earlyChoices.Count - 1; i >= 0; i--)
            {
                if (isGone(earlyChoices[i].Owner) || isGone(earlyChoices[i].Chooser))
                    earlyChoices.RemoveAt(i);
            }
        }

        /// <summary>Give back an uncommitted claim. A committed one is left as it is.</summary>
        private static void ReleaseReservation(DialogueMenuGrant menu)
        {
            if (menu.State != DialogueMenuState.Reserved)
                return;

            if (menu.Reservation != null)
                menu.Reservation.State = DialogueChoiceState.Released;
            menu.Reservation = null;
            menu.State = DialogueMenuState.Open;
        }

        /// <summary>A menu that left its session: no claim in flight, and no longer usable.</summary>
        private static void DetachMenu(DialogueMenuGrant menu)
        {
            if (menu == null)
                return;

            ReleaseReservation(menu);
            menu.State = DialogueMenuState.None;
        }

        private void OnSessionReleased(
            PeerSessionKey key,
            DialogueSessionRecord record,
            PeerRecordReleaseReason reason)
        {
            // Before the owner's callback, so it sees a record that already
            // reads as released and a claim that can no longer be committed.
            record.ReleaseReason = reason;
            DetachMenu(record.ActiveMenu);
            if (onRelease != null)
                onRelease(key, record, reason);
        }
    }
}
