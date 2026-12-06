using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One current owner's retained dialogue. The GUI is only a projection of
    /// this record; replacing the projection never releases another owner.
    /// Actor and world values are opaque here so the coordinator can be linked
    /// into a boundary harness while production supplies CharacterActorContext
    /// and the active world-generation namespace.
    /// </summary>
    internal sealed class RetainedDialogueRecord
    {
        internal RetainedDialogueRecord(
            PeerSessionKey owner,
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            bool hasWorld,
            bool ownerIsHost,
            string target,
            ulong lifetime)
        {
            Owner = owner;
            Actor = actor;
            WorldNamespace = worldNamespace;
            WorldGeneration = worldGeneration;
            HasWorld = hasWorld;
            OwnerIsHost = ownerIsHost;
            Target = target;
            Lifetime = lifetime;
        }

        internal PeerSessionKey Owner { get; }
        internal object Actor { get; }
        internal object WorldNamespace { get; }
        internal ulong WorldGeneration { get; }
        internal bool HasWorld { get; }
        internal bool OwnerIsHost { get; }
        internal string Target { get; }
        internal ulong Lifetime { get; }
        internal ulong MenuHighWater { get; set; }
        internal ulong MenuGeneration { get; set; }
        internal string[] AnswerIds { get; set; }
        internal object MenuPayload { get; set; }
        internal bool ChoiceReserved { get; set; }
        internal bool ChoiceConsumed { get; set; }
        internal bool DeferredChoiceAuthorized { get; set; }
        internal bool DeferredChoiceApplied { get; set; }
        internal RetainedDialogueChoiceReservation ActiveChoiceReservation { get; set; }
        internal RetainedDialogueDeferredChoiceAttempt ActiveDeferredChoiceAttempt { get; set; }
        internal ulong DeferredChoiceGeneration { get; set; }
        internal int DeferredChoiceIndex { get; set; } = -1;
        internal string DeferredChoiceAnswerId { get; set; }
        internal int PendingAdvances { get; set; }
        internal bool EndPending { get; set; }
        internal bool IsReleased { get; set; }
        internal readonly List<object> ControlledBubbles = new List<object>();
        internal readonly List<object> ConsumedBubbles = new List<object>();
        internal bool AdvanceApplying { get; set; }
    }

    internal enum RetainedDialogueOutcome : byte
    {
        Refused = 0,
        Accepted = 1,
        Duplicate = 2,
        Capacity = 3,
        StaleAdmission = 4,
        StaleMenu = 5,
        WrongOwner = 6,
        AnswerMismatch = 7,
        AlreadyChosen = 8
    }

    internal sealed class RetainedDialogueChoiceReservation
    {
        internal RetainedDialogueChoiceReservation(
            RetainedDialogueRecord record,
            PeerSessionKey owner,
            object actor,
            ulong lifetime,
            ulong menuGeneration,
            int index,
            string answerId)
        {
            Record = record;
            Owner = owner;
            Actor = actor;
            Lifetime = lifetime;
            MenuGeneration = menuGeneration;
            Index = index;
            AnswerId = answerId;
        }

        internal RetainedDialogueRecord Record { get; }
        internal PeerSessionKey Owner { get; }
        internal object Actor { get; }
        internal ulong Lifetime { get; }
        internal ulong MenuGeneration { get; }
        internal int Index { get; }
        internal string AnswerId { get; }
        internal bool IsFinished { get; set; }
    }

    internal sealed class RetainedDialogueDeferredChoiceAttempt
    {
        internal RetainedDialogueDeferredChoiceAttempt(
            RetainedDialogueRecord record,
            object actor,
            ulong lifetime,
            ulong menuGeneration,
            int index,
            string answerId)
        {
            Record = record;
            Actor = actor;
            Lifetime = lifetime;
            MenuGeneration = menuGeneration;
            Index = index;
            AnswerId = answerId;
        }

        internal RetainedDialogueRecord Record { get; }
        internal object Actor { get; }
        internal ulong Lifetime { get; }
        internal ulong MenuGeneration { get; }
        internal int Index { get; }
        internal string AnswerId { get; }
        internal bool IsFinished { get; set; }
    }

    /// <summary>Native UI and bubble operations used by the retained adapter.</summary>
    internal interface IRetainedDialoguePresentationSink
    {
        bool HasProtectedLocalPresentation(RetainedDialogueRecord record);
        bool TryEnterBubbleOwnerScope(
            RetainedDialogueRecord record,
            object bubble,
            out IDisposable scope);
        bool ShowMenu(RetainedDialogueRecord record, object menuPayload, ulong menuGeneration);
        void CloseMenu(RetainedDialogueRecord record, object menuPayload, ulong menuGeneration);
        bool HideBubble(RetainedDialogueRecord record, object bubble);
    }

    /// <summary>
    /// Production-linked bounded owner store and single-UI projection. It
    /// retains exact owner admission and world identity, keeps the selected
    /// record stable while it remains current, and consults the host/SteamID
    /// rank only when the local projection has a vacancy.
    /// </summary>
    internal sealed class RetainedDialoguePresentationAdapter
    {
        internal const int MaxRecords = 16;
        internal const int MaxPendingAdvances = 64;
        internal const int MaxControlledBubbles = 64;

        private readonly List<RetainedDialogueRecord> records =
            new List<RetainedDialogueRecord>();
        private readonly Func<object, PeerSessionKey> getOwner;
        private readonly Func<object, bool> isActorCurrent;
        private readonly Func<object, object, bool> isSameActor;
        private readonly Func<object, ulong, bool, bool> isWorldCurrent;
        private readonly IRetainedDialoguePresentationSink sink;
        private readonly Action<RetainedDialogueRecord> detachExactRuntimeState;
        private RetainedDialogueRecord selected;
        private RetainedDialogueRecord displayed;
        private object displayedMenuPayload;
        private ulong displayedMenuGeneration;
        private ulong nextLifetime;
        private bool isReconciling;
        private bool reconcileRequested;
        private bool resetting;

        internal RetainedDialoguePresentationAdapter(
            Func<object, PeerSessionKey> getOwner,
            Func<object, bool> isActorCurrent,
            Func<object, object, bool> isSameActor,
            Func<object, ulong, bool, bool> isWorldCurrent,
            IRetainedDialoguePresentationSink sink,
            Action<RetainedDialogueRecord> detachExactRuntimeState = null)
        {
            this.getOwner = getOwner ?? throw new ArgumentNullException(nameof(getOwner));
            this.isActorCurrent = isActorCurrent ?? throw new ArgumentNullException(nameof(isActorCurrent));
            this.isSameActor = isSameActor ?? throw new ArgumentNullException(nameof(isSameActor));
            this.isWorldCurrent = isWorldCurrent ?? throw new ArgumentNullException(nameof(isWorldCurrent));
            this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
            this.detachExactRuntimeState = detachExactRuntimeState;
        }

        internal int Count => records.Count;
        internal RetainedDialogueRecord Selected => selected;

        internal IReadOnlyList<RetainedDialogueRecord> Snapshot()
        {
            return records.ToArray();
        }

        internal RetainedDialogueOutcome TryBegin(
            object actor,
            object worldNamespace,
            ulong worldGeneration,
            bool hasWorld,
            bool ownerIsHost,
            string target,
            out RetainedDialogueRecord record)
        {
            record = null;
            if (resetting || actor == null || string.IsNullOrEmpty(target) ||
                target.Length > 256 ||
                !hasWorld || worldNamespace == null || worldGeneration == 0UL ||
                !isActorCurrent(actor) ||
                !isWorldCurrent(worldNamespace, worldGeneration, hasWorld))
            {
                return RetainedDialogueOutcome.Refused;
            }

            PeerSessionKey owner = getOwner(actor);
            if (!owner.IsValid || owner.SteamId == 0UL)
                return RetainedDialogueOutcome.Refused;

            RetainedDialogueRecord previous = FindBySteamId(owner.SteamId);
            if (previous != null)
            {
                if (previous.Owner == owner &&
                    isSameActor(previous.Actor, actor) &&
                    previous.HasWorld == hasWorld &&
                    ReferenceEquals(previous.WorldNamespace, worldNamespace) &&
                    previous.WorldGeneration == worldGeneration &&
                    string.Equals(previous.Target, target, StringComparison.Ordinal))
                {
                    record = previous;
                    return RetainedDialogueOutcome.Duplicate;
                }

                if (previous.Owner != owner &&
                    !owner.IsNewerIncarnationOf(previous.Owner))
                {
                    return RetainedDialogueOutcome.StaleAdmission;
                }

                Retire(previous);
                // Closing the previous native menu is a callback boundary. It
                // may re-enter with a newer admission or replacement record;
                // never let this earlier request overwrite that successor.
                if (resetting || !isActorCurrent(actor) ||
                    !isWorldCurrent(worldNamespace, worldGeneration, hasWorld) ||
                    getOwner(actor) != owner)
                {
                    return RetainedDialogueOutcome.Refused;
                }

                RetainedDialogueRecord intervening = FindBySteamId(owner.SteamId);
                if (intervening != null)
                {
                    if (intervening.Owner == owner &&
                        isSameActor(intervening.Actor, actor) &&
                        intervening.HasWorld == hasWorld &&
                        ReferenceEquals(intervening.WorldNamespace, worldNamespace) &&
                        intervening.WorldGeneration == worldGeneration &&
                        string.Equals(intervening.Target, target, StringComparison.Ordinal))
                    {
                        record = intervening;
                        return RetainedDialogueOutcome.Duplicate;
                    }
                    return intervening.Owner.IsNewerIncarnationOf(owner)
                        ? RetainedDialogueOutcome.StaleAdmission
                        : RetainedDialogueOutcome.Refused;
                }
            }
            else if (records.Count >= MaxRecords)
            {
                return RetainedDialogueOutcome.Capacity;
            }

            if (records.Count >= MaxRecords)
                return RetainedDialogueOutcome.Capacity;
            if (nextLifetime == ulong.MaxValue)
                return RetainedDialogueOutcome.Capacity;

            record = new RetainedDialogueRecord(
                owner,
                actor,
                worldNamespace,
                worldGeneration,
                hasWorld,
                ownerIsHost,
                target,
                ++nextLifetime);
            records.Add(record);
            Reconcile();
            if (!IsCurrent(record))
            {
                record = null;
                return RetainedDialogueOutcome.Refused;
            }
            return RetainedDialogueOutcome.Accepted;
        }

        internal RetainedDialogueRecord Find(PeerSessionKey owner)
        {
            for (int i = 0; i < records.Count; i++)
                if (!records[i].IsReleased && records[i].Owner == owner)
                    return records[i];
            return null;
        }

        internal RetainedDialogueRecord FindBySteamId(ulong steamId)
        {
            if (steamId == 0UL)
                return null;
            for (int i = 0; i < records.Count; i++)
                if (!records[i].IsReleased && records[i].Owner.SteamId == steamId)
                    return records[i];
            return null;
        }

        internal RetainedDialogueRecord Find(object actor)
        {
            if (actor == null || !isActorCurrent(actor))
                return null;
            PeerSessionKey owner = getOwner(actor);
            RetainedDialogueRecord record = Find(owner);
            return record != null && isSameActor(record.Actor, actor) &&
                   IsCurrent(record) ? record : null;
        }

        internal RetainedDialogueRecord FindExactActor(object actor)
        {
            if (actor == null)
                return null;
            PeerSessionKey owner = getOwner(actor);
            RetainedDialogueRecord record = Find(owner);
            return record != null && ReferenceEquals(record.Actor, actor)
                ? record
                : null;
        }

        internal RetainedDialogueOutcome TryPublishMenu(
            RetainedDialogueRecord record,
            object actor,
            ulong generation,
            IReadOnlyList<string> answerIds,
            object menuPayload)
        {
            if (resetting || !IsExactCurrentRecord(record, actor) || generation == 0UL ||
                answerIds == null || answerIds.Count == 0 ||
                answerIds.Count > 64 || menuPayload == null)
            {
                return RetainedDialogueOutcome.Refused;
            }
            if (generation <= record.MenuHighWater)
                return RetainedDialogueOutcome.StaleMenu;

            var copy = new string[answerIds.Count];
            for (int i = 0; i < answerIds.Count; i++)
            {
                string answer = answerIds[i];
                if (string.IsNullOrEmpty(answer) || answer.Length > 1024)
                    return RetainedDialogueOutcome.Refused;
                copy[i] = answer;
            }

            record.MenuHighWater = generation;
            record.MenuGeneration = generation;
            record.AnswerIds = copy;
            record.MenuPayload = menuPayload;
            record.ChoiceReserved = false;
            record.ChoiceConsumed = false;
            record.DeferredChoiceAuthorized = false;
            record.DeferredChoiceApplied = false;
            record.DeferredChoiceGeneration = 0UL;
            record.DeferredChoiceIndex = -1;
            record.DeferredChoiceAnswerId = null;
            record.ActiveChoiceReservation = null;
            record.ActiveDeferredChoiceAttempt = null;
            Reconcile();
            if (!IsCurrent(record))
                return RetainedDialogueOutcome.StaleAdmission;
            if (record.MenuGeneration != generation ||
                !ReferenceEquals(record.MenuPayload, menuPayload))
                return RetainedDialogueOutcome.StaleMenu;
            return RetainedDialogueOutcome.Accepted;
        }

        internal bool ClearMenu(
            RetainedDialogueRecord record,
            object actor,
            ulong generation,
            object exactMenuPayload)
        {
            if (resetting || !IsExactCurrentRecord(record, actor) ||
                generation == 0UL || record.MenuGeneration != generation ||
                exactMenuPayload == null ||
                !ReferenceEquals(record.MenuPayload, exactMenuPayload))
                return false;
            record.MenuPayload = null;
            record.MenuGeneration = 0UL;
            record.AnswerIds = null;
            record.ChoiceReserved = false;
            record.ChoiceConsumed = false;
            record.DeferredChoiceAuthorized = false;
            record.DeferredChoiceApplied = false;
            record.DeferredChoiceGeneration = 0UL;
            record.DeferredChoiceIndex = -1;
            record.DeferredChoiceAnswerId = null;
            record.ActiveChoiceReservation = null;
            record.ActiveDeferredChoiceAttempt = null;
            Reconcile();
            return IsCurrent(record) && record.MenuGeneration == 0UL &&
                   record.MenuPayload == null;
        }

        internal RetainedDialogueOutcome TryReserveChoice(
            RetainedDialogueRecord record,
            object actor,
            ulong generation,
            int index,
            string answerId,
            out RetainedDialogueChoiceReservation reservation)
        {
            reservation = null;
            if (resetting || !IsExactCurrentRecord(record, actor))
                return RetainedDialogueOutcome.Refused;
            if (getOwner(actor) != record.Owner)
                return RetainedDialogueOutcome.WrongOwner;
            if (record.MenuPayload == null || generation == 0UL ||
                generation != record.MenuGeneration)
                return RetainedDialogueOutcome.StaleMenu;
            if (record.ChoiceReserved || record.ChoiceConsumed)
                return RetainedDialogueOutcome.AlreadyChosen;
            if (record.AnswerIds == null || index < 0 ||
                index >= record.AnswerIds.Length ||
                !string.Equals(record.AnswerIds[index], answerId, StringComparison.Ordinal))
            {
                return RetainedDialogueOutcome.AnswerMismatch;
            }

            // Reserve before native/deferred callback entry. Reentry sees the
            // reservation even when the first callback only partly succeeds.
            record.ChoiceReserved = true;
            reservation = new RetainedDialogueChoiceReservation(
                record,
                record.Owner,
                actor,
                record.Lifetime,
                generation,
                index,
                answerId);
            record.ActiveChoiceReservation = reservation;
            return RetainedDialogueOutcome.Accepted;
        }

        internal bool CommitChoice(RetainedDialogueChoiceReservation reservation)
        {
            if (!CanFinishChoice(reservation))
                return false;
            RetainedDialogueRecord record = reservation.Record;
            record.ChoiceReserved = false;
            record.ChoiceConsumed = true;
            record.ActiveChoiceReservation = null;
            record.DeferredChoiceAuthorized = false;
            record.DeferredChoiceApplied = false;
            record.DeferredChoiceGeneration = 0UL;
            record.DeferredChoiceIndex = -1;
            record.DeferredChoiceAnswerId = null;
            record.ActiveDeferredChoiceAttempt = null;
            reservation.IsFinished = true;
            record.MenuPayload = null;
            return true;
        }

        internal bool CommitDeferredChoice(
            RetainedDialogueChoiceReservation reservation)
        {
            if (!CanFinishChoice(reservation))
                return false;
            RetainedDialogueRecord record = reservation.Record;
            record.ChoiceReserved = false;
            record.ChoiceConsumed = true;
            record.ActiveChoiceReservation = null;
            record.DeferredChoiceAuthorized = true;
            record.DeferredChoiceApplied = false;
            record.DeferredChoiceGeneration = reservation.MenuGeneration;
            record.DeferredChoiceIndex = reservation.Index;
            record.DeferredChoiceAnswerId = reservation.AnswerId;
            record.ActiveDeferredChoiceAttempt = null;
            reservation.IsFinished = true;
            record.MenuPayload = null;
            return true;
        }

        internal bool TryBeginDeferredChoice(
            RetainedDialogueRecord record,
            object actor,
            ulong generation,
            int index,
            string answerId,
            out RetainedDialogueDeferredChoiceAttempt attempt)
        {
            attempt = null;
            if (resetting || !IsExactCurrentRecord(record, actor) || selected != record ||
                !record.DeferredChoiceAuthorized ||
                record.DeferredChoiceApplied || !record.ChoiceConsumed ||
                generation == 0UL || generation != record.MenuGeneration ||
                generation != record.DeferredChoiceGeneration ||
                index != record.DeferredChoiceIndex ||
                !string.Equals(
                    answerId,
                    record.DeferredChoiceAnswerId,
                    StringComparison.Ordinal) ||
                record.AnswerIds == null || index < 0 ||
                index >= record.AnswerIds.Length ||
                !string.Equals(record.AnswerIds[index], answerId, StringComparison.Ordinal))
            {
                return false;
            }

            // Claim before native callback entry so reentry and partial callback
            // failure cannot apply the same deferred operation twice.
            record.DeferredChoiceApplied = true;
            attempt = new RetainedDialogueDeferredChoiceAttempt(
                record,
                actor,
                record.Lifetime,
                generation,
                index,
                answerId);
            record.ActiveDeferredChoiceAttempt = attempt;
            return true;
        }

        internal bool CompleteDeferredChoiceAttempt(
            RetainedDialogueDeferredChoiceAttempt attempt)
        {
            if (!CanFinishDeferredChoiceAttempt(attempt))
                return false;
            attempt.Record.ActiveDeferredChoiceAttempt = null;
            attempt.IsFinished = true;
            return true;
        }

        internal bool ReleaseDeferredChoiceAttempt(
            RetainedDialogueDeferredChoiceAttempt attempt)
        {
            if (!CanFinishDeferredChoiceAttempt(attempt))
            {
                return false;
            }

            RetainedDialogueRecord record = attempt.Record;
            record.DeferredChoiceApplied = false;
            record.ActiveDeferredChoiceAttempt = null;
            attempt.IsFinished = true;
            return true;
        }

        internal bool ReleaseChoice(RetainedDialogueChoiceReservation reservation)
        {
            if (!CanFinishChoice(reservation))
                return false;
            reservation.Record.ChoiceReserved = false;
            reservation.Record.ActiveChoiceReservation = null;
            reservation.IsFinished = true;
            return true;
        }

        internal bool QueueAdvance(RetainedDialogueRecord record, object actor)
        {
            if (resetting || !IsExactCurrentRecord(record, actor) ||
                getOwner(actor) != record.Owner ||
                record.PendingAdvances >= MaxPendingAdvances)
            {
                return false;
            }
            record.PendingAdvances++;
            return true;
        }

        /// <summary>
        /// Drops the advances still queued on an exact current record and
        /// returns how many there were. The owner sends one advance per line,
        /// before its next line, on one ordered channel: when that next line
        /// arrives, an advance still queued found no line here to close (its
        /// line closed early or was never bound) and must not close the new
        /// line the moment it shows.
        /// </summary>
        internal int DiscardPendingAdvances(RetainedDialogueRecord record)
        {
            // A protected local presentation keeps its queued advances: they
            // step the local copy, which shows its own next line.
            if (resetting || record == null || record.AdvanceApplying ||
                !records.Contains(record) || record.PendingAdvances <= 0 ||
                sink.HasProtectedLocalPresentation(record))
            {
                return 0;
            }
            int dropped = record.PendingAdvances;
            record.PendingAdvances = 0;
            return dropped;
        }

        internal bool BindBubble(RetainedDialogueRecord record, object actor, object bubble)
        {
            if (resetting || !IsExactCurrentRecord(record, actor) || bubble == null ||
                selected != record || sink.HasProtectedLocalPresentation(record))
            {
                return false;
            }
            if (ContainsReference(record.ConsumedBubbles, bubble))
                return false;
            if (ContainsReference(record.ControlledBubbles, bubble))
                return true;
            if (record.ControlledBubbles.Count + record.ConsumedBubbles.Count >=
                MaxControlledBubbles)
            {
                return false;
            }
            record.ControlledBubbles.Add(bubble);
            return true;
        }

        internal void ForgetBubble(RetainedDialogueRecord record, object bubble)
        {
            if (resetting || record == null || bubble == null || !records.Contains(record))
                return;
            RemoveReference(record.ControlledBubbles, bubble);
            RemoveReference(record.ConsumedBubbles, bubble);
        }

        internal bool TryApplySelectedAdvance()
        {
            Reconcile();
            RetainedDialogueRecord record = selected;
            if (record == null || record.PendingAdvances == 0 ||
                record.AdvanceApplying || sink.HasProtectedLocalPresentation(record) ||
                !IsCurrent(record))
            {
                return false;
            }

            for (int i = 0; i < record.ControlledBubbles.Count; i++)
            {
                object bubble = record.ControlledBubbles[i];
                if (bubble == null || ContainsReference(record.ConsumedBubbles, bubble))
                    continue;

                IDisposable ownerScope = null;
                try
                {
                    // Enter the exact owner before consuming the queued request.
                    // A call under an unrelated actor scope is deferred intact.
                    if (!sink.TryEnterBubbleOwnerScope(
                            record,
                            bubble,
                            out ownerScope) || ownerScope == null)
                    {
                        return false;
                    }

                    if (!IsCurrent(record) || selected != record ||
                        sink.HasProtectedLocalPresentation(record))
                    {
                        return false;
                    }

                    // Reserve and detach this exact bubble before native entry.
                    // ForceHide can synchronously re-enter, forget this binding,
                    // or bind a successor at the same list position; none may
                    // reuse the request or remove that successor accidentally.
                    record.PendingAdvances--;
                    RemoveReference(record.ControlledBubbles, bubble);
                    record.ConsumedBubbles.Add(bubble);
                    record.AdvanceApplying = true;
                    try
                    {
                        return sink.HideBubble(record, bubble);
                    }
                    finally
                    {
                        record.AdvanceApplying = false;
                    }
                }
                catch
                {
                    return false;
                }
                finally
                {
                    try { ownerScope?.Dispose(); }
                    catch { }
                }
            }
            return false;
        }

        internal bool Release(RetainedDialogueRecord record)
        {
            if (resetting || record == null || record.IsReleased || !records.Contains(record))
                return false;
            Retire(record);
            Reconcile();
            return true;
        }

        internal bool SelectExact(RetainedDialogueRecord record)
        {
            if (resetting || !IsCurrent(record))
                return false;
            if (selected != null && IsCurrent(selected) && selected != record)
                return false;
            selected = record;
            Reconcile();
            return true;
        }

        internal void Reconcile()
        {
            if (resetting)
                return;
            if (isReconciling)
            {
                reconcileRequested = true;
                return;
            }

            isReconciling = true;
            try
            {
                int passes = 0;
                do
                {
                    reconcileRequested = false;
                    ReconcileOnce();
                    passes++;
                }
                while (reconcileRequested && passes < MaxRecords + 4);
            }
            finally
            {
                isReconciling = false;
            }
        }

        private void ReconcileOnce()
        {
            PruneStaleRecords();
            if (selected == null || !IsCurrent(selected))
            {
                selected = BestCurrentRecord();
            }

            if (selected != null &&
                sink.HasProtectedLocalPresentation(selected))
            {
                CloseDisplayed();
                return;
            }

            if (displayed != null &&
                (displayed != selected || selected.MenuPayload == null ||
                 displayedMenuGeneration != selected.MenuGeneration ||
                 !ReferenceEquals(displayedMenuPayload, selected.MenuPayload)))
                CloseDisplayed();
            if (displayed != null || selected == null ||
                selected.MenuPayload == null || !IsCurrent(selected))
            {
                return;
            }

            RetainedDialogueRecord candidate = selected;
            object candidatePayload = candidate.MenuPayload;
            ulong candidateGeneration = candidate.MenuGeneration;
            try
            {
                if (IsCurrent(candidate) && selected == candidate &&
                    !sink.HasProtectedLocalPresentation(candidate) &&
                    sink.ShowMenu(candidate, candidatePayload, candidateGeneration) &&
                    IsCurrent(candidate) && selected == candidate &&
                    ReferenceEquals(candidate.MenuPayload, candidatePayload) &&
                    candidate.MenuGeneration == candidateGeneration &&
                    !sink.HasProtectedLocalPresentation(candidate))
                {
                    displayed = candidate;
                    displayedMenuPayload = candidatePayload;
                    displayedMenuGeneration = candidateGeneration;
                    return;
                }
                sink.CloseMenu(candidate, candidatePayload, candidateGeneration);
            }
            catch
            {
                try { sink.CloseMenu(candidate, candidatePayload, candidateGeneration); }
                catch { }
            }
        }

        internal void Reset()
        {
            if (resetting)
                return;
            resetting = true;
            try
            {
                RetainedDialogueRecord[] snapshot = records.ToArray();
                for (int i = snapshot.Length - 1; i >= 0; i--)
                    Retire(snapshot[i]);
                records.Clear();
                selected = null;
                displayed = null;
                displayedMenuPayload = null;
                displayedMenuGeneration = 0UL;
            }
            finally
            {
                resetting = false;
            }
        }

        internal bool IsCurrent(RetainedDialogueRecord record)
        {
            return record != null && !record.IsReleased &&
                   records.Contains(record) && record.Owner.IsValid &&
                   getOwner(record.Actor) == record.Owner &&
                   isActorCurrent(record.Actor) &&
                   isWorldCurrent(record.WorldNamespace, record.WorldGeneration, record.HasWorld);
        }

        private bool IsExactCurrentRecord(RetainedDialogueRecord record, object actor)
        {
            return record != null && actor != null && IsCurrent(record) &&
                   isSameActor(record.Actor, actor) &&
                   getOwner(actor) == record.Owner;
        }

        private void PruneStaleRecords()
        {
            RetainedDialogueRecord[] snapshot = records.ToArray();
            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                RetainedDialogueRecord record = snapshot[i];
                if (!records.Contains(record))
                    continue;
                if (!isActorCurrent(record.Actor) ||
                    !isWorldCurrent(record.WorldNamespace, record.WorldGeneration, record.HasWorld))
                {
                    Retire(record);
                }
            }
        }

        private RetainedDialogueRecord BestCurrentRecord()
        {
            RetainedDialogueRecord best = null;
            for (int i = 0; i < records.Count; i++)
            {
                RetainedDialogueRecord candidate = records[i];
                if (!IsCurrent(candidate))
                    continue;
                if (best == null ||
                    (candidate.OwnerIsHost && !best.OwnerIsHost) ||
                    (candidate.OwnerIsHost == best.OwnerIsHost &&
                     candidate.Owner.SteamId < best.Owner.SteamId))
                {
                    best = candidate;
                }
            }
            return best;
        }

        private bool CanFinishChoice(RetainedDialogueChoiceReservation reservation)
        {
            if (resetting || reservation == null || reservation.IsFinished ||
                !IsCurrent(reservation.Record))
            {
                return false;
            }

            RetainedDialogueRecord record = reservation.Record;
            return record.ChoiceReserved &&
                   ReferenceEquals(record.ActiveChoiceReservation, reservation) &&
                   record.Lifetime == reservation.Lifetime &&
                   record.Owner == reservation.Owner &&
                   record.MenuGeneration == reservation.MenuGeneration &&
                   isSameActor(record.Actor, reservation.Actor) &&
                   record.AnswerIds != null && reservation.Index >= 0 &&
                   reservation.Index < record.AnswerIds.Length &&
                   string.Equals(
                       record.AnswerIds[reservation.Index],
                       reservation.AnswerId,
                       StringComparison.Ordinal);
        }

        private bool CanFinishDeferredChoiceAttempt(
            RetainedDialogueDeferredChoiceAttempt attempt)
        {
            if (resetting || attempt == null || attempt.IsFinished ||
                !IsCurrent(attempt.Record) ||
                !attempt.Record.DeferredChoiceAuthorized ||
                !attempt.Record.DeferredChoiceApplied ||
                !ReferenceEquals(
                    attempt.Record.ActiveDeferredChoiceAttempt,
                    attempt) ||
                attempt.Record.Lifetime != attempt.Lifetime ||
                attempt.Record.MenuGeneration != attempt.MenuGeneration ||
                attempt.Record.DeferredChoiceGeneration != attempt.MenuGeneration ||
                attempt.Record.DeferredChoiceIndex != attempt.Index ||
                !string.Equals(
                    attempt.Record.DeferredChoiceAnswerId,
                    attempt.AnswerId,
                    StringComparison.Ordinal) ||
                !isSameActor(attempt.Record.Actor, attempt.Actor) ||
                attempt.Record.AnswerIds == null || attempt.Index < 0 ||
                attempt.Index >= attempt.Record.AnswerIds.Length)
            {
                return false;
            }

            return string.Equals(
                attempt.Record.AnswerIds[attempt.Index],
                attempt.AnswerId,
                StringComparison.Ordinal);
        }

        private static bool ContainsReference(
            List<object> values,
            object value)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (ReferenceEquals(values[i], value))
                    return true;
            }
            return false;
        }

        private static void RemoveReference(
            List<object> values,
            object value)
        {
            for (int i = values.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(values[i], value))
                    values.RemoveAt(i);
            }
        }

        private void Retire(RetainedDialogueRecord record)
        {
            if (record == null || record.IsReleased)
                return;
            bool mayCleanExactBubbles = IsCurrent(record) &&
                !sink.HasProtectedLocalPresentation(record);
            object[] bubbles = record.ControlledBubbles.ToArray();
            record.IsReleased = true;
            records.Remove(record);
            record.ChoiceReserved = false;
            record.ActiveChoiceReservation = null;
            record.DeferredChoiceAuthorized = false;
            record.ActiveDeferredChoiceAttempt = null;
            if (selected == record)
                selected = null;
            try { detachExactRuntimeState?.Invoke(record); }
            catch { }
            if (displayed == record)
                CloseDisplayed();
            if (mayCleanExactBubbles)
            {
                for (int i = 0; i < bubbles.Length; i++)
                {
                    object bubble = bubbles[i];
                    if (bubble == null || ContainsReference(record.ConsumedBubbles, bubble))
                        continue;
                    IDisposable ownerScope = null;
                    try
                    {
                        if (sink.TryEnterBubbleOwnerScope(
                                record,
                                bubble,
                                out ownerScope) && ownerScope != null)
                        {
                            if (isActorCurrent(record.Actor) &&
                                isWorldCurrent(
                                    record.WorldNamespace,
                                    record.WorldGeneration,
                                    record.HasWorld))
                            {
                                sink.HideBubble(record, bubble);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { ownerScope?.Dispose(); }
                        catch { }
                    }
                }
            }
            record.ControlledBubbles.Clear();
            record.ConsumedBubbles.Clear();
        }

        private void CloseDisplayed()
        {
            RetainedDialogueRecord previous = displayed;
            if (previous == null)
                return;
            object previousPayload = displayedMenuPayload;
            ulong previousGeneration = displayedMenuGeneration;
            displayed = null;
            displayedMenuPayload = null;
            displayedMenuGeneration = 0UL;
            try { sink.CloseMenu(previous, previousPayload, previousGeneration); }
            catch { }
        }
    }
}
