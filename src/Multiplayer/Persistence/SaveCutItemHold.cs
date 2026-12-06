using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Why a lane would not prepare a member for the host's ask (Phase A P2A-S2). It says what the player is in
    /// the middle of, so the cancelled save can name it. It is a host-side value and never crosses the wire
    /// as such: the round turns the trade and station kinds into their own round causes and keeps the others as
    /// the existing "could not be asked" cause. The numbers are not stored anywhere.
    /// </summary>
    internal enum SaveAskBlock : byte
    {
        /// <summary>No block: the member may be asked.</summary>
        None = 0,

        /// <summary>The member is a party of a trade that has begun.</summary>
        TradeOpen,

        /// <summary>A trade just ended, but its commit or its cancellation is still on the way.</summary>
        TradeInTransit,

        /// <summary>
        /// Items of a trade the member owns are still held in memory: a refund or delivery parked after its
        /// bounded retry, a late delivery still retrying, or an escrow quarantined. It can last until the session ends.
        /// </summary>
        TradeItemsHeld,

        /// <summary>The member works at a station through a live lease.</summary>
        StationInUse,

        /// <summary>A craft settlement of the member is out (the member may be elsewhere), or a station lease has only just been let go.</summary>
        CraftSettling,

        /// <summary>A chest move of the member waits for a verdict, or was just refused.</summary>
        ChestMoveWaiting,

        /// <summary>A personal item use of the member is not reconciled yet.</summary>
        PersonalUseWaiting,

        /// <summary>A pickup granted to the member is not collected yet.</summary>
        PickupWaiting,

        /// <summary>Anything else: a lane that gave no kind, a lane that threw, no player to prepare.</summary>
        Other
    }

    /// <summary>
    /// Prepares one member for the host's ask of a multiplayer save (see
    /// <see cref="SaveCutItemHold.RegisterAskPreparer"/>). True means the member may be asked now.
    /// False, with a short plain reason that carries no payload and the kind of block, means the member
    /// cannot be asked and the save is cancelled naming the real reason (a trade or a station) or, for the
    /// other kinds, with the existing "could not be asked" outcome. A preparer that throws is read as a
    /// refusal of kind <see cref="SaveAskBlock.Other"/>. (No value tuple: the game's runtime has none, so the
    /// answers are out parameters, as everywhere else in this mod.)
    /// </summary>
    internal delegate bool SaveCutAskPreparer(ulong memberSteamId, out string refusal, out SaveAskBlock block);

    /// <summary>
    /// The item hold of a multiplayer save (Phase A SAVECUT). While this session's host record round is
    /// active, from the moment the round claims the host until its last exit step has run, the host
    /// decides nothing about anyone's items: a lane that has to decide (a chest deposit, a personal-use
    /// approval, a pickup grant, a trade commit, a craft lease or settlement) queues the admitted frame
    /// in a <see cref="SaveCutHeldQueue{T}"/> and replays it once the window has closed. A frame that only
    /// reports what a player already did (a withdrawal, a drop, a craft's state) is never held: holding
    /// a report would lose the item the member's captured body has already lost.
    /// <para>
    /// The window is the round's own activity and nothing else. It is not the checkpoint hold of the
    /// writer gate: that one also covers a native slot a committed head still owes and the retention
    /// maintenance, which can last until the next save or a restart, and holding every member's item
    /// moves for that long would freeze the game's items. It is not the stopped-save cut's own activity
    /// either, which is never true while a frame is dispatched. This class stores the provider that
    /// answers, a set of ask preparers and a log sink, and no peer identity.
    /// </para>
    /// <para>
    /// The craft settlement request, the craft lease request, the chest deposit, the starter-claim chest request and
    /// the personal-use approval request and the pickup grant request hold so far (Phase A SAVECUT): with no provider bound, or none that answers
    /// true, every lane runs exactly as before and no byte on the wire or in a save changes. The trade commit lane holds its readiness and cancellation requests in PlayerTradeManager.Hold.cs,
    /// so every item-decision lane reads the hold.
    /// The pickup grant lane holds its requests in CombatSync.DropClaims.cs. A chest deposit is native-first on its member, so the chest ask
    /// preparer refuses that member while one waits (see InventorySync.ChestHold.cs). A personal use is host-first, so
    /// its preparer refuses only for an unreconciled reservation, within a heuristic window (see
    /// InventorySync.PersonalHold.cs).
    /// </para>
    /// </summary>
    internal static class SaveCutItemHold
    {
        private static readonly object Sync = new object();
        private static readonly List<SaveCutAskRegistration> Preparers = new List<SaveCutAskRegistration>();
        private static Func<bool> provider;
        private static Func<bool> providerFaultReported;
        private static Action<string> log;

        // ------------------------------------------------------------------------
        // The window

        /// <summary>
        /// True while the bound provider says the host's record round is active. No provider reads as not
        /// holding. A provider that throws reads as not holding too, and is logged once. Failing open
        /// falls back to today's behaviour for that read: every lane decides at once, including the
        /// losses this hold exists to prevent (a pickup granted inside the round, the host's own trade
        /// offer, a craft settlement, a deposit refused after the ask). Failing closed would instead
        /// refuse every item decision for as long as the provider keeps failing, which is worse. So a
        /// provider must only read fields and its own locks and must not throw: the production one
        /// reads the round's activity and a session scope, and a lane slice must not add a scope that
        /// can fail. It is read outside the lock, so the provider may take its own locks.
        /// </summary>
        internal static bool IsHolding
        {
            get
            {
                Func<bool> bound;
                lock (Sync) bound = provider;
                if (bound == null) return false;
                try { return bound(); }
                catch (Exception ex)
                {
                    ReportProviderFault(bound, ex);
                    return false;
                }
            }
        }

        /// <summary>
        /// Registers the one process-wide provider, replacing any other. A null provider is ignored: use
        /// <see cref="Clear"/>.
        /// </summary>
        internal static void Bind(Func<bool> isHolding)
        {
            if (isHolding == null) return;
            lock (Sync)
            {
                provider = isHolding;
                providerFaultReported = null;
            }
        }

        /// <summary>
        /// Clears the provider, only if <paramref name="owner"/> is the registered one, so a replaced
        /// session's late teardown never removes the next session's provider.
        /// </summary>
        internal static void Clear(Func<bool> owner)
        {
            if (owner == null) return;
            lock (Sync)
            {
                if (!ReferenceEquals(provider, owner)) return;
                provider = null;
                providerFaultReported = null;
            }
        }

        /// <summary>Registers (or, with null, clears) where a provider's fault is logged once.</summary>
        internal static void SetLog(Action<string> sink)
        {
            lock (Sync) log = sink;
        }

        private static void ReportProviderFault(Func<bool> faulty, Exception ex)
        {
            Action<string> sink;
            lock (Sync)
            {
                // Once per provider: a provider that fails on every read must not write a line a frame.
                if (!ReferenceEquals(provider, faulty) || ReferenceEquals(providerFaultReported, faulty))
                    return;
                providerFaultReported = faulty;
                sink = log;
            }
            if (sink == null) return;
            try
            {
                sink("[SaveCut] The item hold could not be read (" + ex.GetType().Name +
                     "); item moves are not held until it can.");
            }
            catch (Exception) { /* a log that fails never changes whether the hold is on */ }
        }

        /// <summary>
        /// Logs that a queued frame's handler failed at replay (the queue, which holds no sink of its own,
        /// calls this). Names the kind of fault only, never its text, which may carry a player's data.
        /// <paramref name="handedBack"/> says whether the frame was handed back to the lane's ordinary
        /// refusal or whether even that failed.
        /// </summary>
        internal static void NoteHeldFrameFault(Exception fault, bool handedBack)
        {
            Action<string> sink;
            lock (Sync) sink = log;
            if (sink == null) return;
            string kind = fault == null ? "an unknown fault" : fault.GetType().Name;
            try
            {
                sink(handedBack
                    ? "[SaveCut] A held frame could not be applied (" + kind +
                      "); it was handed back to its ordinary refusal."
                    : "[SaveCut] A held frame could not be applied (" + kind +
                      ") and handing it back failed too.");
            }
            catch (Exception) { /* a log that fails never changes what happens to the frame */ }
        }

        // ------------------------------------------------------------------------
        // The ask preparers

        /// <summary>
        /// Registers what one lane does for a member before the host asks that member for its body. A
        /// preparer only reads and refuses (the trade lane refuses a member whose commit is unacknowledged
        /// inside its window and sends nothing). Registering the same lane name again replaces that lane's preparer, keeps its
        /// place in the order and gives the new registration a token of its own: the replaced one no
        /// longer owns anything. Null when the name or the preparer is empty. Keep the token to
        /// unregister with.
        /// </summary>
        internal static SaveCutAskRegistration RegisterAskPreparer(string lane, SaveCutAskPreparer preparer)
        {
            if (string.IsNullOrWhiteSpace(lane) || preparer == null) return null;
            var registration = new SaveCutAskRegistration(lane, preparer);
            lock (Sync)
            {
                for (int i = 0; i < Preparers.Count; i++)
                {
                    if (!string.Equals(Preparers[i].Lane, lane, StringComparison.Ordinal)) continue;
                    Preparers[i] = registration;
                    return registration;
                }
                Preparers.Add(registration);
                return registration;
            }
        }

        /// <summary>
        /// Removes a lane's preparer. With <paramref name="owner"/>, only if that exact registration (by
        /// token, never by comparing delegates, which two sessions can share by value) is still the lane's,
        /// so a replaced session's late teardown leaves the next session's registration alone. True when
        /// one was removed.
        /// </summary>
        internal static bool UnregisterAskPreparer(string lane, SaveCutAskRegistration owner = null)
        {
            if (string.IsNullOrWhiteSpace(lane)) return false;
            lock (Sync)
            {
                for (int i = 0; i < Preparers.Count; i++)
                {
                    if (!string.Equals(Preparers[i].Lane, lane, StringComparison.Ordinal)) continue;
                    if (owner != null && !ReferenceEquals(Preparers[i], owner)) return false;
                    Preparers.RemoveAt(i);
                    return true;
                }
                return false;
            }
        }

        /// <summary>How many lanes have registered a preparer.</summary>
        internal static int AskPreparerCount
        {
            get { lock (Sync) return Preparers.Count; }
        }

        /// <summary>
        /// Runs every registered preparer for one member, in registration order, and stops at the first
        /// that refuses or throws. With none registered it answers true and does nothing. The preparers
        /// run outside the lock, on a copy of the list, so one may register or remove another. A refusal
        /// always carries a kind: the refusing lane's own, or <see cref="SaveAskBlock.Other"/> when the lane
        /// gave none, gave one that does not exist, or threw.
        /// </summary>
        internal static bool TryPrepareAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            SaveCutAskRegistration[] snapshot;
            lock (Sync)
            {
                if (Preparers.Count == 0) return true;
                snapshot = Preparers.ToArray();
            }
            if (memberSteamId == 0UL)
            {
                refusal = "no player to prepare for the ask";
                block = SaveAskBlock.Other;
                return false;
            }
            for (int i = 0; i < snapshot.Length; i++)
            {
                bool prepared;
                string why = null;
                SaveAskBlock laneBlock = SaveAskBlock.None;
                try { prepared = snapshot[i].Preparer(memberSteamId, out why, out laneBlock); }
                catch (Exception)
                {
                    prepared = false;
                    why = "the " + snapshot[i].Lane + " lane threw while it was prepared for the ask";
                    laneBlock = SaveAskBlock.Other;
                }
                if (prepared) continue;
                refusal = string.IsNullOrEmpty(why)
                    ? "the " + snapshot[i].Lane + " lane could not be prepared for the ask"
                    : why;
                block = laneBlock == SaveAskBlock.None || !Enum.IsDefined(typeof(SaveAskBlock), laneBlock)
                    ? SaveAskBlock.Other
                    : laneBlock;
                return false;
            }
            return true;
        }

        /// <summary>As <see cref="TryPrepareAsk(ulong, out string, out SaveAskBlock)"/>, for a caller that only needs the reason.</summary>
        internal static bool TryPrepareAsk(ulong memberSteamId, out string refusal)
            => TryPrepareAsk(memberSteamId, out refusal, out SaveAskBlock _);

        /// <summary>
        /// The round's ask preparation: asks the registry above, which is empty until the lane slices
        /// register. Stateless, so one instance serves every session.
        /// </summary>
        internal static IHostCheckpointAskPreparation AskPreparation { get; } =
            new RegistryAskPreparation();

        private sealed class RegistryAskPreparation : IHostCheckpointAskPreparation
        {
            public bool TryPrepare(Guid roundId, ulong memberSteamId, out string refusal, out SaveAskBlock block)
                => TryPrepareAsk(memberSteamId, out refusal, out block);
        }
    }

    /// <summary>
    /// One lane's registration in the ask-preparer registry. The object itself is the token: only the
    /// holder of this exact object can unregister it, and registering the lane again makes a new one.
    /// </summary>
    internal sealed class SaveCutAskRegistration
    {
        internal SaveCutAskRegistration(string lane, SaveCutAskPreparer preparer)
        {
            Lane = lane;
            Preparer = preparer;
        }

        internal string Lane { get; }
        internal SaveCutAskPreparer Preparer { get; }
    }

    /// <summary>Why a frame could not be queued while the item hold is on.</summary>
    internal enum SaveCutHeldRefusal : byte
    {
        None = 0,

        /// <summary>No sender, no session token, or no item.</summary>
        Invalid,

        /// <summary>That sender already has as many frames queued as one sender may.</summary>
        SenderFull,

        /// <summary>The queue is as long as it may be.</summary>
        TotalFull
    }

    /// <summary>
    /// One queued frame: the authenticated sender it was admitted from, the token of the session it was
    /// admitted in, the item the lane replays and the number it arrived under (ascending, never reused
    /// within one queue).
    /// </summary>
    internal sealed class SaveCutHeldEntry<T>
    {
        internal SaveCutHeldEntry(ulong sender, object sessionToken, T item, long arrival)
        {
            Sender = sender;
            SessionToken = sessionToken;
            Item = item;
            Arrival = arrival;
        }

        internal ulong Sender { get; }
        internal object SessionToken { get; }
        internal T Item { get; }
        internal long Arrival { get; }
    }

    /// <summary>
    /// The bounded first-in first-out queue a lane keeps its held frames in while the item hold is on.
    /// A lane queues an admitted frame when <see cref="SaveCutItemHold.IsHolding"/> is true or
    /// <see cref="HasPending"/> is true (a frame never overtakes one that is already waiting, so the order
    /// never depends on Unity's update order), and replays the queue, through the handler that would have
    /// run at once, when the hold is off.
    /// <para>
    /// <b>Bounds.</b> At most <see cref="PerSenderCap"/> frames per sender and <see cref="TotalCap"/> in
    /// all. A frame that does not fit is refused by <see cref="TryEnqueue"/> and is NOT taken: the queue
    /// holds exactly what it held, in the same order, and the frame stays with the caller, which answers
    /// it by its lane's ordinary refusal (the item goes back to the player). A full queue never displaces
    /// a frame that is waiting, and never drops one.
    /// </para>
    /// <para>
    /// <b>Session.</b> Each entry carries the token of the session it arrived in. The replay re-checks it:
    /// an entry whose token is not the current one is stale, is handed to the lane's stale handler and is
    /// never applied to another session. The queue is single-purpose and independent of the game: the
    /// lane owns the token, the handlers and the decision to replay.
    /// </para>
    /// </summary>
    internal sealed class SaveCutHeldQueue<T>
    {
        internal const int DefaultPerSenderCap = 32;
        internal const int DefaultTotalCap = 128;

        private readonly object sync = new object();
        private readonly List<SaveCutHeldEntry<T>> entries = new List<SaveCutHeldEntry<T>>();
        private readonly int perSenderCap;
        private readonly int totalCap;
        private long nextArrival = 1L;
        private int faulted;

        internal SaveCutHeldQueue(int perSender = DefaultPerSenderCap, int total = DefaultTotalCap)
        {
            if (perSender < 1) throw new ArgumentOutOfRangeException(nameof(perSender));
            if (total < perSender) throw new ArgumentOutOfRangeException(nameof(total));
            perSenderCap = perSender;
            totalCap = total;
        }

        internal int PerSenderCap => perSenderCap;
        internal int TotalCap => totalCap;

        /// <summary>True while at least one frame is waiting.</summary>
        internal bool HasPending
        {
            get { lock (sync) return entries.Count != 0; }
        }

        internal int Count
        {
            get { lock (sync) return entries.Count; }
        }

        /// <summary>How many frames this sender has waiting.</summary>
        internal int CountFor(ulong sender)
        {
            lock (sync) return CountForLocked(sender);
        }

        /// <summary>
        /// How many frames of one sender match <paramref name="match"/>. The predicate runs under the queue's
        /// lock, so it must only read the entry it is given.
        /// </summary>
        internal int CountMatching(ulong sender, Func<T, bool> match)
        {
            if (match == null) return 0;
            lock (sync)
            {
                int count = 0;
                for (int i = 0; i < entries.Count; i++)
                    if (entries[i].Sender == sender && match(entries[i].Item)) count++;
                return count;
            }
        }

        /// <summary>
        /// Queues one admitted frame at the back. False, with the reason, when it does not fit; nothing
        /// is then queued and the caller keeps the frame. A sender over its cap is reported before a
        /// full queue.
        /// </summary>
        internal bool TryEnqueue(ulong sender, object sessionToken, T item,
            out SaveCutHeldRefusal refusal)
        {
            refusal = SaveCutHeldRefusal.None;
            if (sender == 0UL || sessionToken == null || (!typeof(T).IsValueType && item == null))
            {
                refusal = SaveCutHeldRefusal.Invalid;
                return false;
            }
            lock (sync)
            {
                if (CountForLocked(sender) >= perSenderCap)
                {
                    refusal = SaveCutHeldRefusal.SenderFull;
                    return false;
                }
                if (entries.Count >= totalCap)
                {
                    refusal = SaveCutHeldRefusal.TotalFull;
                    return false;
                }
                entries.Add(new SaveCutHeldEntry<T>(sender, sessionToken, item, nextArrival++));
                return true;
            }
        }

        /// <summary>Takes the oldest frame off the front. False when none is waiting.</summary>
        internal bool TryDequeue(out SaveCutHeldEntry<T> entry)
        {
            lock (sync)
            {
                if (entries.Count == 0)
                {
                    entry = null;
                    return false;
                }
                entry = entries[0];
                entries.RemoveAt(0);
                return true;
            }
        }

        /// <summary>
        /// True when the entry was admitted in another session than <paramref name="currentToken"/>, or
        /// either is missing. Such an entry must be reported, never applied.
        /// </summary>
        internal static bool IsStale(SaveCutHeldEntry<T> entry, object currentToken)
            => entry == null || currentToken == null || entry.SessionToken == null ||
               !Equals(entry.SessionToken, currentToken);

        /// <summary>
        /// Replays what is waiting now, oldest first: an entry of the current session goes to
        /// <paramref name="apply"/>, a stale one to <paramref name="stale"/>. Only the entries that were
        /// waiting when the call began are handled; a frame queued meanwhile (an apply that queues
        /// another) lands behind them and waits for the next replay, so one replay always ends. The
        /// replay stops early, with the rest still queued in order, when <paramref name="stopWhen"/>
        /// answers true (the window closed and opened again).
        /// <para>
        /// <b>A frame is never lost to a fault.</b> Each entry is taken off the queue before its handler
        /// runs. If <paramref name="apply"/> or <paramref name="stale"/> throws, that entry is handed back
        /// once to <paramref name="handBack"/> with the fault, the fault's kind is logged, and the replay
        /// goes on with the rest. The lane passes its ordinary refusal as the hand-back (the overflow
        /// refusal: the deposit is rejected so its item returns to the player, the trade is cancelled
        /// with both escrows back, the lease is denied), because a retry could apply twice and keeping
        /// the entry would stall every later frame of the lane behind it. A hand-back that throws too is
        /// logged and the replay still goes on. Returns how many entries were handed to a handler.
        /// </para>
        /// </summary>
        internal int Drain(Action<SaveCutHeldEntry<T>> apply, object currentToken,
            Action<SaveCutHeldEntry<T>> stale, Action<SaveCutHeldEntry<T>, Exception> handBack,
            Func<bool> stopWhen = null)
        {
            if (apply == null) throw new ArgumentNullException(nameof(apply));
            if (stale == null) throw new ArgumentNullException(nameof(stale));
            if (handBack == null) throw new ArgumentNullException(nameof(handBack));
            int budget;
            lock (sync) budget = entries.Count;
            int handed = 0;
            while (handed < budget)
            {
                if (stopWhen != null && stopWhen()) break;
                if (!TryDequeue(out SaveCutHeldEntry<T> entry)) break;
                handed++;
                try
                {
                    if (IsStale(entry, currentToken)) stale(entry);
                    else apply(entry);
                }
                catch (Exception fault)
                {
                    HandBackAfterFault(entry, fault, handBack);
                }
            }
            return handed;
        }

        /// <summary>How many entries a handler failed on and were handed back, over this queue's life.</summary>
        internal int FaultedEntries
        {
            get { lock (sync) return faulted; }
        }

        private void HandBackAfterFault(SaveCutHeldEntry<T> entry, Exception fault,
            Action<SaveCutHeldEntry<T>, Exception> handBack)
        {
            lock (sync) faulted++;
            bool handedBack = true;
            try { handBack(entry, fault); }
            catch (Exception) { handedBack = false; }
            SaveCutItemHold.NoteHeldFrameFault(fault, handedBack);
        }

        /// <summary>
        /// Takes out the frames of one sender that match, oldest first among those kept, and returns how many were
        /// taken out. The others keep their order. The predicate runs under the queue's lock, so it must only read the
        /// item it is given.
        /// </summary>
        internal int RemoveMatching(ulong sender, Func<T, bool> match)
        {
            if (match == null) return 0;
            lock (sync)
            {
                int removed = 0;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (entries[i].Sender != sender || !match(entries[i].Item)) continue;
                    entries.RemoveAt(i);
                    removed++;
                }
                return removed;
            }
        }

        /// <summary>
        /// Takes every frame of one sender out (the sender left), oldest first, and returns them, so the
        /// lane refuses or settles each one itself. The others keep their order.
        /// </summary>
        internal SaveCutHeldEntry<T>[] ForgetSender(ulong sender)
        {
            lock (sync)
            {
                var removed = new List<SaveCutHeldEntry<T>>();
                for (int i = 0; i < entries.Count;)
                {
                    if (entries[i].Sender != sender)
                    {
                        i++;
                        continue;
                    }
                    removed.Add(entries[i]);
                    entries.RemoveAt(i);
                }
                return removed.ToArray();
            }
        }

        /// <summary>
        /// Takes every frame out (the session ended) and returns them, oldest first, so the lane hands
        /// each one back to its owner's ordinary path instead of losing it.
        /// </summary>
        internal SaveCutHeldEntry<T>[] Clear()
        {
            lock (sync)
            {
                SaveCutHeldEntry<T>[] removed = entries.ToArray();
                entries.Clear();
                return removed;
            }
        }

        private int CountForLocked(ulong sender)
        {
            int count = 0;
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Sender == sender) count++;
            return count;
        }
    }
}
