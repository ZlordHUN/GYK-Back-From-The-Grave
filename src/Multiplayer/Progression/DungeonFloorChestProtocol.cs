using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // The floor chest protocol (decision 101, decision 108, slice d-floor4 part b). Pure rules only: who routes a take,
    // who decides it, who answers, and who receives the contents. The InventorySync glue implements
    // IDungeonFloorChestParty with the real ledger, transport and native chests. Portable checks run the same functions
    // with modeled parties.
    //
    // Route of a take: requester -> host (take). The host serves it when it holds the floor. Otherwise it forwards it to
    // the floor's holder (forward) and records the forward (DungeonFloorChestForwards). The holder decides on its own
    // copy and answers through the host (answer). The holder's copy after an accepted move is relayed through the host
    // to the floor's occupants except the holder.
    //
    // A withdrawal the holder has committed always reaches its requester (slice D1-S2). The host relays an answer that
    // matches a recorded forward from that holder at that tenure, whoever holds the floor by then and wherever the
    // requester is, and the requester applies it for its pending take whatever the tenure is by then. When the holder
    // leaves with a forward open, the host answers for it: the item when a relay that may contain the take was ordered
    // since the forward (a rare duplicate), a refusal otherwise (the chest changed for nobody). A holder always answers
    // a forward it receives, with a refusal when its own view says it does not hold the floor, so a recorded forward is
    // released by its answer, by a departure or by the session reset.

    // The chest's copy on one machine. The game adapter implements it over a native chest.
    internal interface IDungeonFloorChestCopy
    {
        // True only while this exact native chest remains registered under the floor key.
        bool IsCurrent();
        // The token the holder compares: it covers the chest's contents. False means the native contents
        // cannot be represented safely; callers refuse before allocating a pending take or mutating the chest.
        bool TryToken(out string token);
        // Moves up to the count between the chest and the item, and reports how much actually moved. The caller
        // checks the result against the decided count.
        int TryMove(bool toChest, string itemJson, int count);
        // Puts back a partial move: the moved amount goes back the way it came. True when it was restored.
        bool Undo(bool toChest, string itemJson, int moved);
        // The chest's contents in slot order, as item JSON.
        List<string> ItemJsons();
        // Replaces the contents with the given item JSON. True when every item was installed.
        bool TryReplaceContents(IList<string> itemJsons);
    }

    // Resolution of a floor key and of a native chest to its key. Set by the game when the registrar starts. Portable
    // checks set their own.
    internal static class DungeonFloorChestCopies
    {
        internal static Func<string, IDungeonFloorChestCopy> Resolver = key => null;
        internal static Func<object, string> KeyOf = chest => null;
        // This machine's own items, for a take it sends or receives an answer to. Set by the game.
        internal static IDungeonFloorChestPersonal Personal = null;

        internal static IDungeonFloorChestCopy Find(string floorKey)
        {
            if (Resolver == null || !DungeonFloorChestKey.IsWellFormed(floorKey)) return null;
            return Resolver(floorKey);
        }

        internal static string KeyOfChest(object chest) =>
            KeyOf == null || chest == null ? null : KeyOf(chest);
    }

    internal enum DungeonFloorChestDropOutcome : byte
    {
        Refused = 0,
        Delivered = 1,
        Interrupted = 2
    }

    // A callback showed that the captured actor/session/character was replaced before the first personal-item write.
    // The same accepted result may safely be retried after that exact scope becomes current again.
    internal sealed class DungeonFloorChestPlacementRefusedException : Exception
    {
        internal DungeonFloorChestPlacementRefusedException() : base("The captured floor-chest withdrawal target is no longer current.") { }
    }

    // The requester's own items. A deposit needs the items; a withdrawal needs room for the count (checked before a take
    // is sent). When an accepted withdrawal finds less room than it had, the part that fits is placed and the rest is
    // dropped at the requester's feet through the shared ground-drop path. Refused/interrupted delivery keeps the exact
    // accepted take pending until the requester can finish it or the session ends.
    internal interface IDungeonFloorChestPersonal
    {
        // Session/character/root tuple captured by the local producer. Reservations never cross it.
        void RetireOutstanding();
        bool CanApply(DungeonFloorChestTake take);
        // Debits an exact local personal item before a same-machine holder credits the chest.
        bool Apply(DungeonFloorChestTake take);
        // Restores the exact amount only when the chest's exact native mutation was rolled back.
        bool Restore(DungeonFloorChestTake take, int count);
        // Commits an exact item reservation after the chest mutation succeeds.
        void Complete(DungeonFloorChestTake take);
        // Places an accepted withdrawal as far as the bag has room. Returns how many items were placed.
        int PlaceWithdrawn(DungeonFloorChestTake take);
        // Drops the part of an accepted withdrawal that did not fit.
        DungeonFloorChestDropOutcome DropOverflow(DungeonFloorChestTake take, int count);
    }

    internal sealed class DungeonFloorChestPersonalScope
    {
        internal DungeonFloorChestPersonalScope(
            object session, object character, object root, Func<bool> isCurrent)
        {
            Session = session;
            Character = character;
            Root = root;
            IsCurrent = isCurrent;
        }

        internal object Session { get; }
        internal object Character { get; }
        internal object Root { get; }
        internal Func<bool> IsCurrent { get; }
    }

    // A take as it travels (request, forward). Requester is the authenticated Steam id.
    internal sealed class DungeonFloorChestTake
    {
        internal ulong Requester;
        internal uint OperationId;
        internal string FloorKey = string.Empty;
        internal uint ExpectedRevision;
        // Host-issued current-holder tenure, carried only on the host-to-holder forward.
        internal ulong HolderGeneration;
        // Local only; never serialized. Binds personal-item reservations to one actor/session/root.
        internal DungeonFloorChestPersonalScope PersonalScope;
        internal string Token = string.Empty;
        internal bool ToChest;
        internal int Count;
        internal string ItemJson = string.Empty;
        // Requester-local accepted withdrawal delivery state; none of these fields are serialized.
        internal DungeonFloorChestAnswer AcceptedAnswer;
        internal bool PersonalPlacementInFlight;
        internal bool PersonalPlacementAttempted;
        internal bool PersonalPlacementQuarantined;
        internal int PersonalPlacedCount;
        internal bool OverflowInFlight;
        internal bool OverflowQuarantined;
        internal bool OverflowDelivered;
        internal int OverflowDeliveredCount;
    }

    // An answer as it travels (answer). Revision is the chest's revision after the decision.
    internal sealed class DungeonFloorChestAnswer
    {
        internal ulong Requester;
        internal uint OperationId;
        internal string FloorKey = string.Empty;
        internal bool Accepted;
        internal uint Revision;
        internal ulong HolderGeneration;
        internal string Reason = string.Empty;
    }

    // The contents of one chest after a decision (contents relay).
    internal sealed class DungeonFloorChestRelay
    {
        internal string FloorKey = string.Empty;
        internal uint Revision;
        internal ulong HolderSteamId;
        internal ulong HolderGeneration;
        // Assigned by the host after it validates the holder's tenure and source revision.
        internal ulong SnapshotSequence;
        internal List<string> ItemJsons = new List<string>();
    }

    // One machine's view of the party. Implemented by the glue and by portable models.
    internal interface IDungeonFloorChestParty
    {
        ulong Self { get; }
        ulong Host { get; }
        // The captured actor/session and target are still the active operation context.
        bool IsCurrent { get; }
        object Session { get; }
        // The ledger's holder for a floor level, or false when nobody holds it.
        bool TryHolder(int level, out ulong holder);
        ulong HolderGeneration(int level);
        DungeonFloorChestPersonalScope PersonalScope { get; }
        bool IsOccupant(ulong steamId, int level);
        IList<ulong> OccupantsOf(int level);
        // Every admitted peer. Admission alone never receives a floor's contents.
        IList<ulong> AdmittedPeers();
        bool ItemValid(string itemJson, bool toChest);
        DungeonFloorChestArbiter Arbiter { get; }
        // The host's record of the takes it forwarded to a holder. Empty on every other machine.
        DungeonFloorChestForwards Forwards { get; }
        // This machine's copy of the chest, or null.
        IDungeonFloorChestCopy CopyOf(string floorKey);
        void SendTake(ulong to, DungeonFloorChestTake take);
        void SendForward(ulong to, DungeonFloorChestTake take);
        void SendAnswer(ulong to, DungeonFloorChestAnswer answer);
        void SendRelay(ulong to, DungeonFloorChestRelay relay);
        // Requester side: whether the take can be applied to this machine's own items, checked before it is sent.
        bool CanApplyOwnTake(DungeonFloorChestTake take);
        // Requester side: applies an accepted deposit to this machine's own items.
        bool ApplyOwnTake(DungeonFloorChestTake take);
        bool RestoreOwnTake(DungeonFloorChestTake take, int count);
        void CompleteOwnTake(DungeonFloorChestTake take);
        // Requester side: places an accepted withdrawal as far as the bag has room; returns the number placed.
        int PlaceWithdrawn(DungeonFloorChestTake take);
        // Requester side: drops the part of an accepted withdrawal that did not fit.
        DungeonFloorChestDropOutcome DropOverflow(DungeonFloorChestTake take, int count);
        void NoteRevision(string floorKey, uint revision);
        ulong LastSnapshotSequence(string floorKey);
        bool NoteSnapshotSequence(string floorKey, ulong sequence);
        bool TryOrderRelay(DungeonFloorChestRelay relay, ulong holder, out DungeonFloorChestRelay ordered);
        void ReportFailure(string reason);
    }

    // The host's monotonic order for authoritative contents snapshots. The source revision is holder-local, so it is
    // paired with the host-issued holder tenure; SnapshotSequence orders the resulting snapshots across handoffs.
    internal sealed class DungeonFloorChestSnapshotOrder
    {
        private sealed class Source
        {
            internal ulong Holder;
            internal ulong HolderGeneration;
        }

        private sealed class SourceComparer : IEqualityComparer<Source>
        {
            internal static readonly SourceComparer Instance = new SourceComparer();
            public bool Equals(Source left, Source right) => left != null && right != null &&
                left.Holder == right.Holder && left.HolderGeneration == right.HolderGeneration;
            public int GetHashCode(Source value) => value == null ? 0 :
                (value.Holder.GetHashCode() * 397) ^ value.HolderGeneration.GetHashCode();
        }

        private readonly Dictionary<string, ulong> sequences = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<Source, uint>> sourceRevisions =
            new Dictionary<string, Dictionary<Source, uint>>(StringComparer.Ordinal);

        internal bool TryAssign(DungeonFloorChestRelay source, ulong holder, ulong currentHolderGeneration,
            out DungeonFloorChestRelay ordered)
        {
            ordered = null;
            if (source == null || !DungeonFloorChestKey.IsWellFormed(source.FloorKey) || holder == 0UL ||
                source.HolderSteamId != holder || source.HolderGeneration == 0UL ||
                source.HolderGeneration != currentHolderGeneration || source.SnapshotSequence != 0UL ||
                source.Revision == 0U) return false;

            if (!sequences.TryGetValue(source.FloorKey, out ulong currentSequence)) currentSequence = 0UL;
            if (currentSequence == ulong.MaxValue) return false;
            if (!sourceRevisions.TryGetValue(source.FloorKey, out Dictionary<Source, uint> bySource))
            {
                bySource = new Dictionary<Source, uint>(SourceComparer.Instance);
                sourceRevisions.Add(source.FloorKey, bySource);
            }
            var key = new Source { Holder = holder, HolderGeneration = source.HolderGeneration };
            if (bySource.TryGetValue(key, out uint lastRevision) && source.Revision <= lastRevision) return false;

            ulong next = currentSequence + 1UL;
            sequences[source.FloorKey] = next;
            bySource[key] = source.Revision;
            ordered = new DungeonFloorChestRelay
            {
                FloorKey = source.FloorKey,
                Revision = source.Revision,
                HolderSteamId = holder,
                HolderGeneration = source.HolderGeneration,
                SnapshotSequence = next,
                ItemJsons = source.ItemJsons == null
                    ? new List<string>() : new List<string>(source.ItemJsons)
            };
            return true;
        }

        internal void Clear()
        {
            sequences.Clear();
            sourceRevisions.Clear();
        }
    }

    // The requester's pending takes and the last revision it has seen per floor key.
    internal sealed class DungeonFloorChestTakes
    {
        private readonly Dictionary<uint, DungeonFloorChestTake> pending = new Dictionary<uint, DungeonFloorChestTake>();
        private readonly Dictionary<string, uint> seen = new Dictionary<string, uint>(StringComparer.Ordinal);
        private readonly Dictionary<string, ulong> seenSnapshots = new Dictionary<string, ulong>(StringComparer.Ordinal);
        private uint lastOperation;

        internal int PendingCount => pending.Count;

        internal uint KnownRevision(string floorKey) =>
            seen.TryGetValue(floorKey ?? string.Empty, out uint revision) ? revision : 0U;

        internal ulong LastSnapshotSequence(string floorKey) =>
            seenSnapshots.TryGetValue(floorKey ?? string.Empty, out ulong sequence) ? sequence : 0UL;

        // The holder's latest revision wins. A new holder counts from its own revisions, so a higher value kept from the
        // old holder would refuse every later take.
        // A requester has left: its pending takes are dropped.
        internal void DropRequester(ulong requester)
        {
            var doomed = new List<uint>();
            foreach (KeyValuePair<uint, DungeonFloorChestTake> pair in pending)
                if (pair.Value.Requester == requester) doomed.Add(pair.Key);
            for (int i = 0; i < doomed.Count; i++) pending.Remove(doomed[i]);
        }

        internal void NoteRevision(string floorKey, uint revision)
        {
            if (!DungeonFloorChestKey.IsWellFormed(floorKey)) return;
            seen[floorKey] = revision;
        }

        internal bool NoteSnapshotSequence(string floorKey, ulong sequence)
        {
            if (!DungeonFloorChestKey.IsWellFormed(floorKey) || sequence == 0UL ||
                sequence <= LastSnapshotSequence(floorKey)) return false;
            seenSnapshots[floorKey] = sequence;
            return true;
        }

        // Starts a take. Returns null when the operation id space is exhausted.
        internal DungeonFloorChestTake Begin(ulong requester, string floorKey, bool toChest, int count,
            string itemJson, string token)
        {
            if (lastOperation == uint.MaxValue) return null;
            lastOperation++;
            var take = new DungeonFloorChestTake
            {
                Requester = requester,
                OperationId = lastOperation,
                FloorKey = floorKey,
                ExpectedRevision = KnownRevision(floorKey),
                Token = token ?? string.Empty,
                ToChest = toChest,
                Count = count,
                ItemJson = itemJson ?? string.Empty
            };
            pending[take.OperationId] = take;
            return take;
        }

        // Matches an answer to its pending take and removes it. False when no take with that id and key is pending.
        internal bool TryComplete(DungeonFloorChestAnswer answer, out DungeonFloorChestTake take)
        {
            if (!TryGetPending(answer, out take)) return false;
            pending.Remove(answer.OperationId);
            return true;
        }

        internal bool TryGetPending(DungeonFloorChestAnswer answer, out DungeonFloorChestTake take)
        {
            take = null;
            if (answer == null || !pending.TryGetValue(answer.OperationId, out DungeonFloorChestTake found) ||
                !string.Equals(found.FloorKey, answer.FloorKey, StringComparison.Ordinal)) return false;
            take = found;
            return true;
        }

        internal List<DungeonFloorChestTake> PendingAcceptedWithdrawals()
        {
            var result = new List<DungeonFloorChestTake>();
            foreach (DungeonFloorChestTake take in pending.Values)
                if (take != null && !take.ToChest && take.AcceptedAnswer != null &&
                    !take.PersonalPlacementQuarantined && !take.OverflowQuarantined)
                    result.Add(take);
            return result;
        }

        internal bool Cancel(uint operationId) => pending.Remove(operationId);
    }

    // The host's record of the takes it forwarded to a floor's holder and has not yet seen answered (slice D1-S2).
    // An entry is the exact tuple (requester, operation, floor key, holder, holder tenure), so a holder's answer is
    // relayed to the requester only when the host forwarded that very take to that holder at that tenure, and only once.
    // The record is session-only and bounded: a new forward is refused with an answer when the table is full, and
    // nothing is evicted, because an evicted entry would drop a committed withdrawal. An entry is released by its
    // answer (a holder answers every forward it receives), when the requester or the holder leaves, and by the session
    // reset. Only a lost frame or a holder whose session ended can leave one waiting for a departure or the reset.
    internal sealed class DungeonFloorChestForwards
    {
        internal const int DefaultMaxForwards = 64;
        internal const int DefaultMaxPerRequester = 16;
        internal const string FullReason = "too many floor chest takes are waiting for their holder";
        internal const string HolderLeftReason = "the floor's holder left before it answered";
        // The arbiter's refusal for a machine that does not hold the floor. The portable checks pin that the arbiter still
        // says exactly this.
        internal const string NotHolderReason = "this machine is not the floor's holder";

        internal sealed class Forward
        {
            internal ulong Requester;
            internal uint OperationId;
            internal string FloorKey = string.Empty;
            internal ulong Holder;
            internal ulong HolderGeneration;
            // The revision the requester expected. The holder accepts a take only when its revision equals this, so an
            // accepted decision lands on ExpectedRevision + 1.
            internal uint ExpectedRevision;
            // A relay from this holder and tenure was ordered since the forward, at a revision that may include the
            // take's decision.
            internal bool RelayOrdered;
            internal uint RelayRevision;
        }

        private readonly Dictionary<ulong, List<Forward>> byRequester = new Dictionary<ulong, List<Forward>>();
        private readonly int maxForwards;
        private readonly int maxPerRequester;
        private int count;

        internal DungeonFloorChestForwards() : this(DefaultMaxForwards, DefaultMaxPerRequester) { }

        internal DungeonFloorChestForwards(int maxForwards, int maxPerRequester)
        {
            this.maxForwards = maxForwards;
            this.maxPerRequester = maxPerRequester;
        }

        internal int Count => count;

        internal int CountFor(ulong requester) =>
            byRequester.TryGetValue(requester, out List<Forward> list) ? list.Count : 0;

        // Records a forward. True when it is recorded now or was recorded before (the same take forwarded to the same
        // holder at the same tenure again). False for a malformed take or a full table; the caller answers a refusal
        // and nothing was forwarded.
        internal bool TryRecord(DungeonFloorChestTake take, ulong holder)
        {
            if (take == null || take.Requester == 0UL || holder == 0UL || take.HolderGeneration == 0UL ||
                !DungeonFloorChestKey.IsWellFormed(take.FloorKey)) return false;
            if (!byRequester.TryGetValue(take.Requester, out List<Forward> list))
            {
                list = new List<Forward>();
                byRequester.Add(take.Requester, list);
            }
            for (int i = 0; i < list.Count; i++)
                if (Matches(list[i], take.Requester, take.OperationId, take.FloorKey, holder, take.HolderGeneration))
                    return true;
            if (count >= maxForwards || list.Count >= maxPerRequester)
            {
                if (list.Count == 0) byRequester.Remove(take.Requester);
                return false;
            }
            list.Add(new Forward
            {
                Requester = take.Requester,
                OperationId = take.OperationId,
                FloorKey = take.FloorKey,
                Holder = holder,
                HolderGeneration = take.HolderGeneration,
                ExpectedRevision = take.ExpectedRevision
            });
            count++;
            return true;
        }

        // Spends the entry an answer matches exactly. False when the host never forwarded that take to that sender at
        // that tenure, or the entry was already spent (a replay).
        internal bool TrySpend(ulong requester, uint operationId, string floorKey, ulong holder,
            ulong holderGeneration, out Forward spent)
        {
            spent = null;
            if (!byRequester.TryGetValue(requester, out List<Forward> list)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (!Matches(list[i], requester, operationId, floorKey, holder, holderGeneration)) continue;
                spent = list[i];
                Remove(requester, list, i);
                return true;
            }
            return false;
        }

        // The host ordered a relay from this holder and tenure. Every open forward for that chest from that holder and
        // tenure whose decision the relay may contain (its revision reaches ExpectedRevision + 1) is marked, because the
        // holder's answer for it may have been lost.
        internal void NoteRelayOrdered(string floorKey, ulong holder, ulong holderGeneration, uint revision)
        {
            if (holder == 0UL || holderGeneration == 0UL || revision == 0U) return;
            foreach (List<Forward> list in byRequester.Values)
                for (int i = 0; i < list.Count; i++)
                {
                    Forward forward = list[i];
                    if (forward.Holder != holder || forward.HolderGeneration != holderGeneration ||
                        !string.Equals(forward.FloorKey, floorKey, StringComparison.Ordinal) ||
                        revision <= forward.ExpectedRevision) continue;
                    forward.RelayOrdered = true;
                    if (revision > forward.RelayRevision) forward.RelayRevision = revision;
                }
        }

        // The holder left. Removes and returns the forwards it still owed an answer for.
        internal List<Forward> ReleaseHolder(ulong holder)
        {
            var released = new List<Forward>();
            var emptied = new List<ulong>();
            foreach (KeyValuePair<ulong, List<Forward>> pair in byRequester)
            {
                List<Forward> list = pair.Value;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].Holder != holder) continue;
                    released.Insert(0, list[i]);
                    list.RemoveAt(i);
                    count--;
                }
                if (list.Count == 0) emptied.Add(pair.Key);
            }
            for (int i = 0; i < emptied.Count; i++) byRequester.Remove(emptied[i]);
            return released;
        }

        // The requester left: its open forwards are dropped without an answer.
        internal void ReleaseRequester(ulong requester)
        {
            if (!byRequester.TryGetValue(requester, out List<Forward> list)) return;
            count -= list.Count;
            byRequester.Remove(requester);
        }

        // A peer left and this machine cannot answer for it: both of its roles are dropped.
        internal void ReleasePeer(ulong peer)
        {
            ReleaseRequester(peer);
            ReleaseHolder(peer);
        }

        internal void Clear()
        {
            byRequester.Clear();
            count = 0;
        }

        private void Remove(ulong requester, List<Forward> list, int index)
        {
            list.RemoveAt(index);
            count--;
            if (list.Count == 0) byRequester.Remove(requester);
        }

        private static bool Matches(Forward forward, ulong requester, uint operationId, string floorKey, ulong holder,
            ulong holderGeneration) =>
            forward.Requester == requester && forward.OperationId == operationId && forward.Holder == holder &&
            forward.HolderGeneration == holderGeneration &&
            string.Equals(forward.FloorKey, floorKey, StringComparison.Ordinal);
    }

    internal static class DungeonFloorChestProtocol
    {
        internal const string UnsupportedChestStateReason =
            "this floor chest contains item state that cannot be synchronized";

        // A member takes from the chest: the take goes to the host.
        internal static bool Send(IDungeonFloorChestParty me, DungeonFloorChestTakes takes, string floorKey,
            bool toChest, int count, string itemJson, out DungeonFloorChestTake take)
        {
            take = null;
            int level;
            if (me == null || takes == null || !me.IsCurrent || me.Self == 0UL || me.Host == 0UL ||
                !DungeonFloorChestKey.TryParseLevel(floorKey, out level) || !me.IsOccupant(me.Self, level))
                return false;
            IDungeonFloorChestCopy copy = me.CopyOf(floorKey);
            if (copy == null || !copy.IsCurrent() || !me.ItemValid(itemJson, toChest) || count <= 0 ||
                count > DungeonFloorChestArbiter.MaxItemCount)
                return false;
            string token;
            try
            {
                if (!copy.TryToken(out token) || string.IsNullOrEmpty(token)) return false;
            }
            catch (Exception)
            {
                return false;
            }
            ulong depositHolder = 0UL;
            if (toChest && (me.Self != me.Host || !me.TryHolder(level, out depositHolder) ||
                depositHolder != me.Self))
                return false;
            var candidate = new DungeonFloorChestTake
            {
                Requester = me.Self,
                FloorKey = floorKey,
                ToChest = toChest,
                Count = count,
                ItemJson = itemJson,
                PersonalScope = me.PersonalScope
            };
            if (!me.CanApplyOwnTake(candidate))
                return false;
            take = takes.Begin(me.Self, floorKey, toChest, count, itemJson, token);
            if (take == null) return false;
            take.PersonalScope = candidate.PersonalScope;
            if (toChest)
            {
                take.HolderGeneration = me.HolderGeneration(level);
                if (take.HolderGeneration == 0UL)
                {
                    takes.Cancel(take.OperationId);
                    take = null;
                    return false;
                }
            }
            if (toChest)
            {
                // A deposit may only settle when this actor is also the current holder, so both the personal debit and
                // the native chest credit happen synchronously on the same machine under the save-cut gate.
                if (!me.IsCurrent)
                {
                    takes.Cancel(take.OperationId);
                    take = null;
                    return false;
                }
                Serve(me, take, level, out DungeonFloorChestAnswer answer, out DungeonFloorChestRelay relay);
                if (!takes.TryComplete(answer, out DungeonFloorChestTake _)) return false;
                takes.NoteRevision(floorKey, answer.Revision);
                if (relay != null && answer.Accepted)
                {
                    if (me.Self == me.Host) Fan(me, relay, level, depositHolder);
                    else me.SendRelay(me.Host, relay);
                }
                return answer.Accepted;
            }
            me.SendTake(me.Host, take);
            return true;
        }

        // Host: a take from a member. The sender is the authenticated lease sender.
        internal static void OnTakeAtHost(IDungeonFloorChestParty me, DungeonFloorChestTake take, ulong sender)
        {
            if (me == null || !me.IsCurrent || take == null || sender == 0UL || sender != take.Requester) return;
            int level;
            if (!DungeonFloorChestKey.TryParseLevel(take.FloorKey, out level))
            {
                me.SendAnswer(take.Requester, Refusal(take, DungeonFloorChestRouting.InvalidKeyReason));
                return;
            }
            if (!me.IsOccupant(take.Requester, level))
            {
                me.SendAnswer(take.Requester, Refusal(take, "requester is not on this floor"));
                return;
            }
            ulong holder;
            if (!me.TryHolder(level, out holder) || holder == 0UL || !me.IsOccupant(holder, level))
            {
                me.SendAnswer(take.Requester, Refusal(take, "no one holds this floor"));
                return;
            }
            // Deposits need the requester's exact personal item on this machine. The only supported path is the local
            // holder's same-machine atomic swap; remote personal escrow/receipt is not implemented yet.
            if (take.ToChest && (take.Requester != me.Self || me.Self != me.Host || holder != me.Self))
            {
                me.SendAnswer(take.Requester, Refusal(take,
                    DungeonFloorChestArbiter.DepositReservationUnavailableReason));
                return;
            }
            take.HolderGeneration = me.HolderGeneration(level);
            if (take.HolderGeneration == 0UL)
            {
                me.SendAnswer(take.Requester, Refusal(take, "floor holder tenure is unavailable"));
                return;
            }
            if (holder != me.Self)
            {
                // The forward is recorded first: the holder's answer is relayed only against this record, and nothing is
                // forwarded when the record is full, so no committed withdrawal can be left without one.
                if (!me.Forwards.TryRecord(take, holder))
                {
                    me.SendAnswer(take.Requester, Refusal(take, DungeonFloorChestForwards.FullReason));
                    return;
                }
                me.SendForward(holder, take);
                return;
            }
            DungeonFloorChestAnswer answer;
            DungeonFloorChestRelay relay;
            Serve(me, take, level, out answer, out relay);
            me.SendAnswer(take.Requester, answer);
            if (relay != null) Fan(me, relay, level, holder);
        }

        // Holder: a forwarded take. The sender must be the host. The take is always answered. When this machine does not
        // see itself as the floor's holder at the forwarded tenure (its occupancy mirror can lag the host's by a second
        // after a handoff), Serve refuses it as "not the floor's holder" and moves nothing, or repeats a decision it had
        // already recorded for the same operation. A silent drop would leave the host's forward recorded and the requester
        // waiting for nothing, and enough of them would lock that requester out of every floor chest.
        internal static void OnForwardAtHolder(IDungeonFloorChestParty me, DungeonFloorChestTake take, ulong sender)
        {
            if (me == null || !me.IsCurrent || take == null || sender != me.Host ||
                take.Requester == 0UL || take.HolderGeneration == 0UL)
                return;
            int level;
            if (!DungeonFloorChestKey.TryParseLevel(take.FloorKey, out level)) return;
            DungeonFloorChestAnswer answer;
            DungeonFloorChestRelay relay;
            Serve(me, take, level, out answer, out relay);
            me.SendAnswer(me.Host, answer);
            if (relay != null) me.SendRelay(me.Host, relay);
        }

        // Host: an answer from a holder. The sender must be the holder the host forwarded that take to, at the tenure it was
        // forwarded under. That is all it needs: the holder committed the move on its own copy, so the answer is returned
        // to the requester even when the floor's holder or the requester's floor changed since. The entry is spent, so a
        // replay, another requester's or operation's answer, and an answer from a machine never forwarded the take change
        // nothing.
        internal static void OnAnswerAtHost(IDungeonFloorChestParty me, DungeonFloorChestAnswer answer, ulong sender)
        {
            if (me == null || !me.IsCurrent || answer == null || answer.Requester == 0UL || sender == 0UL ||
                answer.HolderGeneration == 0UL || !DungeonFloorChestKey.TryParseLevel(answer.FloorKey, out int _) ||
                !me.Forwards.TrySpend(answer.Requester, answer.OperationId, answer.FloorKey, sender,
                    answer.HolderGeneration, out DungeonFloorChestForwards.Forward _)) return;
            me.SendAnswer(answer.Requester, answer);
        }

        // Host: a relay from a holder. The sender must be the floor's holder. The host fans it out to the occupants.
        internal static void OnRelayAtHost(IDungeonFloorChestParty me, DungeonFloorChestRelay relay, ulong sender)
        {
            if (me == null || !me.IsCurrent || relay == null) return;
            int level;
            ulong holder;
            if (!DungeonFloorChestKey.TryParseLevel(relay.FloorKey, out level) ||
                !me.TryHolder(level, out holder) || holder != sender ||
                !me.IsOccupant(holder, level) || relay.HolderSteamId != sender ||
                relay.HolderGeneration == 0UL || relay.HolderGeneration != me.HolderGeneration(level) ||
                relay.SnapshotSequence != 0UL) return;
            Fan(me, relay, level, holder);
        }

        // Occupant: a relay from the host. The sender must be the host, and this machine must be an occupant of the floor.
        internal static bool OnRelayAtOccupant(IDungeonFloorChestParty me, DungeonFloorChestRelay relay, ulong sender)
        {
            if (me == null || !me.IsCurrent || relay == null || sender != me.Host) return false;
            int level;
            ulong holder;
            if (!DungeonFloorChestKey.TryParseLevel(relay.FloorKey, out level) ||
                !me.TryHolder(level, out holder) || holder == 0UL || !me.IsOccupant(holder, level) ||
                !me.IsOccupant(me.Self, level) || relay.HolderSteamId != holder ||
                relay.HolderGeneration == 0UL || relay.HolderGeneration != me.HolderGeneration(level) ||
                relay.Revision == 0U || relay.SnapshotSequence == 0UL ||
                relay.SnapshotSequence <= me.LastSnapshotSequence(relay.FloorKey)) return false;
            IDungeonFloorChestCopy copy = me.CopyOf(relay.FloorKey);
            if (copy == null || !copy.IsCurrent() || !me.NoteSnapshotSequence(relay.FloorKey, relay.SnapshotSequence) ||
                !copy.TryReplaceContents(relay.ItemJsons) || !me.IsCurrent)
                return false;
            me.NoteRevision(relay.FloorKey, relay.Revision);
            return true;
        }

        // Requester: an answer from the host. Only the pending take with the same id and key is completed. The host relays
        // an answer only against a take it forwarded to that holder, so an accepted withdrawal is applied to this machine's
        // own items even when the holder or this machine's floor changed since the holder committed it: refusing it here
        // would lose the items the holder already took out of the chest. The chest's revision is noted for a refusal and
        // for an answer of the current tenure, never from an old tenure.
        internal static bool OnAnswerAtRequester(IDungeonFloorChestParty me, DungeonFloorChestTakes takes,
            DungeonFloorChestAnswer answer, ulong sender)
        {
            if (me == null || !me.IsCurrent || takes == null || answer == null || sender != me.Host ||
                answer.Requester != me.Self) return false;
            DungeonFloorChestTake take;
            if (!takes.TryGetPending(answer, out take)) return false;
            if (answer.Accepted ? IsCurrentTenure(me, answer) : !CarriesNoRevision(answer.Reason))
                takes.NoteRevision(answer.FloorKey, answer.Revision);
            if (!answer.Accepted)
            {
                takes.TryComplete(answer, out _);
                return false;
            }
            // Never accept a legacy/forged deposit verdict: this lane has no exact durable item reservation.
            if (take.ToChest)
            {
                takes.TryComplete(answer, out _);
                return false;
            }
            if (take.AcceptedAnswer != null &&
                (take.AcceptedAnswer.OperationId != answer.OperationId ||
                 take.AcceptedAnswer.Requester != answer.Requester ||
                 take.AcceptedAnswer.Revision != answer.Revision ||
                 take.AcceptedAnswer.HolderGeneration != answer.HolderGeneration)) return false;
            take.AcceptedAnswer = answer;
            return TryDeliverAcceptedWithdrawal(me, takes, take);
        }

        /// <summary>Retries exact accepted requester withdrawals whose local overflow was refused without a mutation.</summary>
        internal static int RetryAcceptedWithdrawals(IDungeonFloorChestParty me, DungeonFloorChestTakes takes)
        {
            if (me == null || !me.IsCurrent || takes == null) return 0;
            List<DungeonFloorChestTake> pending = takes.PendingAcceptedWithdrawals();
            int completed = 0;
            for (int i = 0; i < pending.Count; i++)
                if (TryDeliverAcceptedWithdrawal(me, takes, pending[i])) completed++;
            return completed;
        }

        private static bool TryDeliverAcceptedWithdrawal(IDungeonFloorChestParty me,
            DungeonFloorChestTakes takes, DungeonFloorChestTake take)
        {
            if (me == null || !me.IsCurrent || takes == null || take == null || take.AcceptedAnswer == null ||
                take.ToChest || take.Requester != me.Self || take.Count <= 0 ||
                take.PersonalPlacementQuarantined || take.OverflowQuarantined ||
                (take.PersonalScope != null &&
                 (!ReferenceEquals(take.PersonalScope.Session, me.Session) || !take.PersonalScope.IsCurrent())) ||
                !takes.TryGetPending(take.AcceptedAnswer, out DungeonFloorChestTake current) ||
                !ReferenceEquals(current, take)) return false;

            if (!take.PersonalPlacementAttempted)
            {
                if (take.PersonalPlacementInFlight) return false;
                take.PersonalPlacementInFlight = true;
                try
                {
                    int placed = me.PlaceWithdrawn(take);
                    take.PersonalPlacedCount = Math.Max(0, Math.Min(take.Count, placed));
                    take.PersonalPlacementAttempted = true;
                }
                catch (DungeonFloorChestPlacementRefusedException)
                {
                    // Exact scope loss was established before AddItem began, so no part entered a character.
                    // Leave placement unattempted and retry the same accepted result after the actor is current again.
                    return false;
                }
                catch (Exception)
                {
                    // The native bag insertion may have begun. Keep the exact operation quarantined; retrying the full
                    // withdrawal after an ambiguous callback could grant the part that already entered the character.
                    take.PersonalPlacementQuarantined = true;
                    return false;
                }
                finally
                {
                    take.PersonalPlacementInFlight = false;
                }
            }
            if (take.PersonalPlacementQuarantined || !me.IsCurrent) return false;

            int remaining = take.Count - take.PersonalPlacedCount - take.OverflowDeliveredCount;
            if (remaining < 0) return false;
            if (remaining > 0 && !take.OverflowDelivered)
            {
                if (take.OverflowInFlight || take.OverflowQuarantined) return false;
                take.OverflowInFlight = true;
                DungeonFloorChestDropOutcome outcome;
                try { outcome = me.DropOverflow(take, remaining); }
                catch (Exception)
                {
                    // A native drop callback may have created an object before failing. Do not repeat an ambiguous drop.
                    take.OverflowQuarantined = true;
                    return false;
                }
                finally
                {
                    take.OverflowInFlight = false;
                }
                if (outcome == DungeonFloorChestDropOutcome.Refused) return false;
                if (outcome != DungeonFloorChestDropOutcome.Delivered)
                {
                    take.OverflowQuarantined = true;
                    return false;
                }
                take.OverflowDeliveredCount = remaining;
                take.OverflowDelivered = true;
            }

            if (take.PersonalPlacedCount + take.OverflowDeliveredCount != take.Count) return false;
            return takes.TryComplete(take.AcceptedAnswer, out DungeonFloorChestTake completed) &&
                ReferenceEquals(completed, take);
        }

        // A refusal made by the host (the table was full, the holder left) or by a machine that is not the floor's holder
        // reports no revision of the chest. Noting its zero would rewind what the requester knows from the current holder,
        // and its next valid take would be refused for a stale revision.
        internal static bool CarriesNoRevision(string reason) =>
            string.Equals(reason, DungeonFloorChestForwards.FullReason, StringComparison.Ordinal) ||
            string.Equals(reason, DungeonFloorChestForwards.HolderLeftReason, StringComparison.Ordinal) ||
            string.Equals(reason, DungeonFloorChestForwards.NotHolderReason, StringComparison.Ordinal);

        // The answer names the holder tenure this machine currently sees for the floor.
        private static bool IsCurrentTenure(IDungeonFloorChestParty me, DungeonFloorChestAnswer answer)
        {
            return DungeonFloorChestKey.TryParseLevel(answer.FloorKey, out int level) &&
                me.TryHolder(level, out ulong holder) && holder != 0UL && me.IsOccupant(holder, level) &&
                answer.HolderGeneration != 0UL && answer.HolderGeneration == me.HolderGeneration(level);
        }

        // A machine's view changes when another peer leaves. The pending takes of a departed requester are dropped, and
        // this machine's arbiter state for a floor is cleared once it is no longer that floor's holder.
        internal static void OnPeerLeft(IDungeonFloorChestParty me, DungeonFloorChestTakes takes, ulong departed)
        {
            takes.DropRequester(departed);
            me.Arbiter.DropRequester(departed);
            foreach (int level in me.Arbiter.ServedLevels)
            {
                ulong holder;
                if (!me.TryHolder(level, out holder) || holder != me.Self) me.Arbiter.ClearFloor(level);
            }
            me.Forwards.ReleaseRequester(departed);
            if (me.Self == me.Host) AnswerForwardsOfDepartedHolder(me, departed);
        }

        // Host: the holder left with forwards open. The host answers for it, once. When a relay that may contain the take
        // was ordered since the forward, the take may have been committed on the holder's copy and the answer lost, so the
        // requester gets the item (at worst a duplicate, never a loss). Otherwise the chest changed for nobody and the
        // requester gets a refusal.
        private static void AnswerForwardsOfDepartedHolder(IDungeonFloorChestParty me, ulong departed)
        {
            List<DungeonFloorChestForwards.Forward> open = me.Forwards.ReleaseHolder(departed);
            for (int i = 0; i < open.Count; i++)
            {
                DungeonFloorChestForwards.Forward forward = open[i];
                me.SendAnswer(forward.Requester, new DungeonFloorChestAnswer
                {
                    Requester = forward.Requester,
                    OperationId = forward.OperationId,
                    FloorKey = forward.FloorKey,
                    Accepted = forward.RelayOrdered,
                    Revision = forward.RelayOrdered ? forward.RelayRevision : 0U,
                    HolderGeneration = forward.HolderGeneration,
                    Reason = forward.RelayOrdered ? string.Empty : DungeonFloorChestForwards.HolderLeftReason
                });
            }
        }

        // The holder decides a take on its own copy: the arbiter's policy, the native move once, and the recorded answer.
        internal static void Serve(IDungeonFloorChestParty me, DungeonFloorChestTake take, int level,
            out DungeonFloorChestAnswer answer, out DungeonFloorChestRelay relay)
        {
            IDungeonFloorChestCopy copy = me.CopyOf(take.FloorKey);
            string holderToken = string.Empty;
            bool currentCopy = copy != null && copy.IsCurrent();
            bool tokenReady = false;
            if (currentCopy)
            {
                try
                {
                    tokenReady = copy.TryToken(out holderToken) &&
                        !string.IsNullOrEmpty(holderToken);
                }
                catch (Exception)
                {
                    tokenReady = false;
                }
            }
            if (currentCopy && !tokenReady)
            {
                // A holder must answer a recorded forward even when an item in its copy has
                // native state this wire cannot carry. Refuse before the arbiter's mutation
                // callback so the host can spend its forward and the requester can retire
                // its pending take without changing either chest or character.
                answer = new DungeonFloorChestAnswer
                {
                    Requester = take.Requester,
                    OperationId = take.OperationId,
                    FloorKey = take.FloorKey ?? string.Empty,
                    Accepted = false,
                    Revision = me.Arbiter.RevisionOf(take.FloorKey),
                    HolderGeneration = take.HolderGeneration,
                    Reason = UnsupportedChestStateReason
                };
                relay = null;
                me.ReportFailure("Refused a floor chest move before mutation: " +
                    UnsupportedChestStateReason);
                return;
            }
            ulong holder;
        bool holdsHere = me.IsCurrent && me.TryHolder(level, out holder) && holder == me.Self &&
                me.IsOccupant(holder, level) && take.HolderGeneration != 0UL &&
                take.HolderGeneration == me.HolderGeneration(level);
            var facts = new DungeonFloorChestArbiter.Facts
            {
                Requester = take.Requester,
                OperationId = take.OperationId,
                FloorKey = take.FloorKey,
                ExpectedRevision = take.ExpectedRevision,
                ExpectedToken = take.Token,
                ToChest = take.ToChest,
                Count = take.Count,
                ItemValid = me.ItemValid(take.ItemJson, take.ToChest),
                RequesterIsLocalActor = take.Requester == me.Self && me.Self == me.Host,
                LocalIsHolder = holdsHere,
                SenderIsOccupant = me.IsOccupant(take.Requester, level),
                ChestRegistered = copy != null,
                HolderToken = tokenReady ? holderToken : string.Empty
            };
            DungeonFloorChestArbiter.Decision decision = me.Arbiter.Settle(facts, () =>
            {
                if (!me.IsCurrent || copy == null || !copy.IsCurrent() ||
                    !me.TryHolder(level, out ulong currentHolder) || currentHolder != me.Self ||
                    !me.IsOccupant(take.Requester, level)) return false;
                bool debited = false;
                if (take.ToChest)
                {
                    if (take.Requester != me.Self || me.Self != me.Host || !me.CanApplyOwnTake(take) ||
                        !me.ApplyOwnTake(take)) return false;
                    debited = true;
                }
                int moved;
                try
                {
                    moved = copy.TryMove(take.ToChest, take.ItemJson, take.Count);
                }
                catch (Exception ex)
                {
                    // The native callback may have changed some contents before throwing. Keep any exact personal debit
                    // reserved; a refund without a measured chest outcome could duplicate the item.
                    me.ReportFailure("A floor chest native move threw; its exact item outcome is quarantined: " + ex.GetType().Name);
                    return false;
                }
                bool stillCurrent = me.IsCurrent && copy.IsCurrent() &&
                    me.TryHolder(level, out ulong postMoveHolder) && postMoveHolder == me.Self &&
                    me.IsOccupant(take.Requester, level);
                if (moved == take.Count && stillCurrent) return true;
                // A partial move or stale operation is put back before the answer, so the chest and exact personal item
                // are as they were whenever that rollback can be verified.
                bool chestRestored;
                try
                {
                    chestRestored = moved <= 0 || copy.Undo(take.ToChest, take.ItemJson, moved);
                    string restoredToken = string.Empty;
                    chestRestored = chestRestored && copy.IsCurrent() &&
                        copy.TryToken(out restoredToken) &&
                        string.Equals(restoredToken, facts.HolderToken, StringComparison.Ordinal);
                }
                catch (Exception ex)
                {
                    chestRestored = false;
                    me.ReportFailure("A floor chest exact rollback threw; its item outcome is quarantined: " + ex.GetType().Name);
                }
                if (debited && chestRestored)
                {
                    if (me.IsCurrent && !me.RestoreOwnTake(take, take.Count))
                        me.ReportFailure("A failed same-machine floor chest deposit could not restore its exact personal item.");
                    else if (!me.IsCurrent)
                        me.ReportFailure("A same-machine floor chest deposit could not restore its exact personal item after the actor or session changed; recovery remains pending.");
                }
                else if (debited)
                {
                    // Keep the debit when the exact chest rollback cannot be verified. Refunding here could duplicate
                    // the part that remains in the shared chest; the retained item needs explicit recovery.
                    me.ReportFailure("A same-machine floor chest deposit is quarantined because its exact chest rollback could not be verified.");
                }
                return false;
            });
            bool accepted = decision.Verdict == DungeonFloorChestArbiter.Verdict.Accepted;
            answer = new DungeonFloorChestAnswer
            {
                Requester = take.Requester,
                OperationId = take.OperationId,
                FloorKey = take.FloorKey,
                Accepted = accepted,
                Revision = decision.Revision,
                HolderGeneration = take.HolderGeneration,
                Reason = decision.Reason
            };
            if (accepted && me.IsCurrent)
            {
                if (take.ToChest) me.CompleteOwnTake(take);
                me.NoteRevision(take.FloorKey, decision.Revision);
            }
            relay = accepted && !decision.Duplicate && copy != null
                ? new DungeonFloorChestRelay
                {
                    FloorKey = take.FloorKey,
                    Revision = decision.Revision,
                    HolderSteamId = me.Self,
                    HolderGeneration = take.HolderGeneration,
                    ItemJsons = copy.ItemJsons()
                }
                : null;
        }

        // The relay recipients: the floor's occupants except its holder.
        internal static List<ulong> Recipients(IEnumerable<ulong> occupants, ulong holder)
        {
            var result = new List<ulong>();
            if (occupants == null) return result;
            foreach (ulong occupant in occupants)
                if (occupant != holder && occupant != 0UL && !result.Contains(occupant)) result.Add(occupant);
            return result;
        }

        private static void Fan(IDungeonFloorChestParty me, DungeonFloorChestRelay relay, int level, ulong holder)
        {
            if (!me.IsCurrent || !me.TryOrderRelay(relay, holder, out DungeonFloorChestRelay ordered)) return;
            me.Forwards.NoteRelayOrdered(ordered.FloorKey, holder, ordered.HolderGeneration, ordered.Revision);
            List<ulong> recipients = Recipients(me.OccupantsOf(level), holder);
            for (int i = 0; i < recipients.Count; i++)
            {
                // The host applies its own copy directly; it is not sent to itself.
                if (recipients[i] == me.Self) OnRelayAtOccupant(me, ordered, me.Host);
                else me.SendRelay(recipients[i], ordered);
            }
        }

        private static DungeonFloorChestAnswer Refusal(DungeonFloorChestTake take, string reason) => new DungeonFloorChestAnswer
        {
            Requester = take.Requester,
            OperationId = take.OperationId,
            FloorKey = take.FloorKey ?? string.Empty,
            Accepted = false,
            Revision = 0U,
            Reason = reason ?? string.Empty
        };
    }
}
