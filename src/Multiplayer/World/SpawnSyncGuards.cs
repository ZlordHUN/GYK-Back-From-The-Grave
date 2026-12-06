using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The length no SpawnSync identifier exceeds. An object id, a custom tag and
    /// a GD point tag are short names the game writes; the building preview
    /// already refuses anything above this, and the other frames now hold the
    /// same line, so no frame carries a name a peer made as long as its payload.
    /// </summary>
    internal static class SpawnSyncBounds
    {
        internal const int MaxIdentifierLength = 256;

        /// <summary>True when the name is longer than any the game writes. A missing name is within the bound.</summary>
        internal static bool IsOversize(string identifier) =>
            identifier != null && identifier.Length > MaxIdentifierLength;
    }

    /// <summary>
    /// Bounded pre-commit DoPlace admissions. A reset replaces the lifetime token;
    /// a finalizer from the prior session therefore cannot decrement a successor's
    /// reservations, even when the same SpawnSync receiver is reused.
    /// </summary>
    internal sealed class SpawnSyncPlacementAdmission
    {
        private object lifetime = new object();
        private int reservations;

        internal object Lifetime => lifetime;
        internal int Reservations => reservations;

        internal void Reset()
        {
            reservations = 0;
            lifetime = new object();
        }

        internal bool TryReserve(int pending, int limit, out object reservationLifetime)
        {
            reservationLifetime = lifetime;
            if (pending < 0 || limit <= 0 || pending >= limit || reservations >= limit - pending)
                return false;
            reservations++;
            return true;
        }

        internal bool Release(object reservationLifetime)
        {
            if (!ReferenceEquals(reservationLifetime, lifetime) || reservations <= 0)
                return false;
            reservations--;
            return true;
        }
    }

    internal enum SpawnSyncPlacementLookup : byte
    {
        New = 0,
        Known = 1,
        Stale = 2
    }

    internal enum SpawnSyncPlacementState : byte
    {
        Reserved = 0,
        Accepted = 1,
        Refused = 2
    }

    /// <summary>
    /// The host's bounded memory for a member's monotonically descending temporary
    /// building IDs. Placements are stop-and-wait on the member, so a lower ID can
    /// only be published after the preceding ID received a canonical answer. The
    /// high-water mark therefore proves that an older ID outside the recent ring is
    /// stale; it must never be allocated again. Recent accepted rows also pin the
    /// exact canonical WGO instance so a removed or reused numeric ID cannot satisfy
    /// an old retry. At most <see cref="MaxPerSender"/> WGO references are retained
    /// per sender, and release/session boundaries forget that sender's incarnation.
    /// </summary>
    internal sealed class SpawnSyncPlacementBook
    {
        internal const int MaxPerSender = 64;

        internal sealed class Record
        {
            internal long CanonicalId;
            internal object CanonicalTarget;
            internal SpawnSyncPlacementState State;
        }

        private readonly Dictionary<ulong, Entries> senders = new Dictionary<ulong, Entries>();
        private int evictions;

        private sealed class Entries
        {
            internal readonly Dictionary<long, Record> Recent = new Dictionary<long, Record>();
            internal readonly Queue<long> Order = new Queue<long>();
            internal bool HasHighWater;
            internal long HighWaterTemporaryId;
        }

        internal int Count
        {
            get
            {
                int total = 0;
                foreach (Entries entries in senders.Values) total += entries.Recent.Count;
                return total;
            }
        }

        internal int CountFor(ulong sender) =>
            senders.TryGetValue(sender, out Entries entries) ? entries.Recent.Count : 0;

        internal int Evictions => evictions;

        internal SpawnSyncPlacementLookup Lookup(
            ulong sender, long temporaryId, out Record record)
        {
            record = null;
            if (!senders.TryGetValue(sender, out Entries entries))
                return SpawnSyncPlacementLookup.New;
            if (entries.Recent.TryGetValue(temporaryId, out record))
                return SpawnSyncPlacementLookup.Known;
            if (entries.HasHighWater && temporaryId >= entries.HighWaterTemporaryId)
                return SpawnSyncPlacementLookup.Stale;
            return SpawnSyncPlacementLookup.New;
        }

        internal bool Remember(
            ulong sender, long temporaryId, long canonicalId,
            SpawnSyncPlacementState state, object canonicalTarget, out bool evicted)
        {
            evicted = false;
            if (canonicalId <= 0L ||
                Lookup(sender, temporaryId, out _) != SpawnSyncPlacementLookup.New)
                return false;
            if (!senders.TryGetValue(sender, out Entries entries))
            {
                entries = new Entries();
                senders[sender] = entries;
            }
            if (entries.HasHighWater && temporaryId >= entries.HighWaterTemporaryId)
                return false;
            if (!entries.HasHighWater || temporaryId < entries.HighWaterTemporaryId)
            {
                entries.HighWaterTemporaryId = temporaryId;
                entries.HasHighWater = true;
            }
            if (entries.Recent.Count >= MaxPerSender)
            {
                entries.Recent.Remove(entries.Order.Dequeue());
                evictions++;
                evicted = true;
            }
            entries.Recent[temporaryId] = new Record
            {
                CanonicalId = canonicalId,
                CanonicalTarget = canonicalTarget,
                State = state
            };
            entries.Order.Enqueue(temporaryId);
            return true;
        }

        internal bool MarkAccepted(ulong sender, long temporaryId, object canonicalTarget)
        {
            if (!senders.TryGetValue(sender, out Entries entries) ||
                !entries.Recent.TryGetValue(temporaryId, out Record record) ||
                record.State != SpawnSyncPlacementState.Reserved || canonicalTarget == null)
                return false;
            record.CanonicalTarget = canonicalTarget;
            record.State = SpawnSyncPlacementState.Accepted;
            return true;
        }

        internal bool MarkRefused(ulong sender, long temporaryId)
        {
            if (!senders.TryGetValue(sender, out Entries entries) ||
                !entries.Recent.TryGetValue(temporaryId, out Record record) ||
                record.State != SpawnSyncPlacementState.Reserved)
                return false;
            record.CanonicalTarget = null;
            record.State = SpawnSyncPlacementState.Refused;
            return true;
        }

        internal bool TryGet(ulong sender, long temporaryId, out long canonicalId)
        {
            canonicalId = 0L;
            return Lookup(sender, temporaryId, out Record record) == SpawnSyncPlacementLookup.Known &&
                record.State == SpawnSyncPlacementState.Accepted &&
                (canonicalId = record.CanonicalId) > 0L;
        }

        internal bool IsExactAcceptedTarget(
            ulong sender, long temporaryId, long canonicalId, object canonicalTarget)
        {
            return canonicalTarget != null &&
                Lookup(sender, temporaryId, out Record record) == SpawnSyncPlacementLookup.Known &&
                record.State == SpawnSyncPlacementState.Accepted &&
                record.CanonicalId == canonicalId &&
                ReferenceEquals(record.CanonicalTarget, canonicalTarget);
        }

        internal bool Forget(ulong sender) => senders.Remove(sender);

        internal void Clear()
        {
            senders.Clear();
            evictions = 0;
        }
    }

    /// <summary>
    /// The sender and session facts a receive handler admitted a frame under, checked again
    /// after any native call that can reenter the game. The facts are supplied by SpawnSync;
    /// this decides only the refusal and its reason.
    /// </summary>
    internal static class SpawnSyncSenderSession
    {
        /// <summary>Null while every admitted fact still holds; otherwise the first reason it no longer does.</summary>
        internal static string RefusalReason(bool lobbyCurrent, bool roleCurrent, bool senderCurrent, bool sessionCurrent)
        {
            if (!lobbyCurrent) return "the lobby changed";
            if (!roleCurrent) return "the local role changed";
            if (!senderCurrent) return "the sender changed";
            if (!sessionCurrent) return "the sync session changed";
            return null;
        }
    }

    /// <summary>
    /// Commit of a WGO restored from a payload. The native restore and the finalizer can call
    /// back into the game, so the admitted sender and session are checked after the restore,
    /// again after the finalizer, and only then is the object registered. A refusal destroys the
    /// object that was just restored and reports the reason once; it never registers.
    /// </summary>
    internal static class SpawnSyncRestoreCommit
    {
        internal static bool RestoreThenRegister(
            Action restore,
            Action finalize,
            Func<string> revalidate,
            Action register,
            Action destroy,
            Action<string> refuse)
        {
            restore();
            string reason = revalidate();
            if (reason == null)
            {
                finalize();
                reason = revalidate();
            }
            if (reason == null)
            {
                register();
                return true;
            }

            destroy();
            refuse(reason);
            return false;
        }
    }

    /// <summary>
    /// A creation this game asked the host to publish: the exact local object while it held its
    /// temporary ID, the object ID and the position the host was given for it, and the sync
    /// sequence operation its request went out under. It is what a copy of the same creation has
    /// to match. It is never sent.
    /// </summary>
    internal sealed class SpawnSyncCreation
    {
        internal object Wgo;
        internal long TemporaryUniqueId;
        internal string ObjId;
        internal float X;
        internal float Y;
        internal float Z;
        internal object SequenceOperation;

        internal static SpawnSyncCreation Taken(
            object wgo,
            long temporaryUniqueId,
            string objId,
            float x,
            float y,
            float z,
            object sequenceOperation)
        {
            return new SpawnSyncCreation
            {
                Wgo = wgo,
                TemporaryUniqueId = temporaryUniqueId,
                ObjId = objId,
                X = x,
                Y = y,
                Z = z,
                SequenceOperation = sequenceOperation
            };
        }
    }

    /// <summary>
    /// The world one adoption reads and changes, as delegates. SpawnSync binds the game's map,
    /// registry and remap primitive; a test binds a small world with scripted hooks. Nothing
    /// here names a game type. The delegates are properties: this file is also linked by a suite
    /// that binds none of them, and a field no linked file assigns would not compile there.
    /// </summary>
    internal sealed class SpawnSyncIdSwapWorld
    {
        /// <summary>The exact object an ID is registered under right now, or null (WorldMap.GetWorldGameObjectByUniqueId).</summary>
        internal Func<long, object> Registered { get; set; }

        /// <summary>The ID an object carries (WorldGameObject.unique_id).</summary>
        internal Func<object, long> IdOf { get; set; }

        /// <summary>True once an object no longer exists.</summary>
        internal Func<object, bool> IsGone { get; set; }

        /// <summary>An object's object ID (WorldGameObject.obj_id).</summary>
        internal Func<object, string> ObjIdOf { get; set; }

        /// <summary>An object's position.</summary>
        internal Position PositionOf { get; set; }

        /// <summary>
        /// The registration pin of the exact object registered under an ID, or null when it is
        /// not that registration (WGORegistry.TryCaptureCurrentRegistrationIncarnation).
        /// </summary>
        internal Func<object, long, object> TryPin { get; set; }

        /// <summary>
        /// True while an object is still the registration a pin was taken from
        /// (WGORegistry.IsCurrentRegistrationIncarnation).
        /// </summary>
        internal Func<object, long, object, bool> PinHolds { get; set; }

        /// <summary>An ID nothing is registered under, or 0 (AllocateTemporaryPlacementId).</summary>
        internal Func<long> AllocateSpareId { get; set; }

        /// <summary>
        /// Moves an object to another ID (SpawnSync.TryRemapWgoUniqueId): it refuses while
        /// another object holds that ID, and on a failure the object is back under the ID it had.
        /// </summary>
        internal Func<object, long, bool> Remap { get; set; }

        /// <summary>Destroys an object for good (SpawnSync.RemoveWgoInstanceWithoutSync).</summary>
        internal Action<object> Destroy { get; set; }

        /// <summary>
        /// Writes one line about an answer that was refused or left a copy aside. The first argument names the kind, the
        /// entry point and the refusal, so a caller whose answer comes back again and again can count the kinds apart.
        /// </summary>
        internal Action<string, string> Warn { get; set; }

        internal delegate void Position(object target, out float x, out float y, out float z);
    }

    /// <summary>
    /// A late answer names the canonical ID the host gave a creation of this game. When the local object is
    /// still there it takes that ID (<see cref="TrySwap"/>); when it is gone, the host's state for it is
    /// restored under that ID (<see cref="TryRestoreOver"/>). In both the object registered under the ID
    /// right now decides: none, so the ID is free; a copy of this same creation, which gives way; or any
    /// other object, which is left alone and refuses before anything changes. A copy is proven by the
    /// creation's object ID, its recorded position on every axis and a registration pin that is checked
    /// again before each change, so a late answer for one creation cannot remove an unrelated object that
    /// has since taken the ID. A refusal changes nothing: the local object stays under its temporary ID,
    /// and a copy that was set aside goes back. The answer's own admission is read before anything and
    /// again before anything moves.
    /// (The identifiers say "swap" where the prose says "adopt": the story repair inventory
    /// reads the name fragment "Adopt" as a repair surface, and only it may name itself.)
    /// </summary>
    internal static class SpawnSyncIdSwap
    {
        /// <summary>
        /// How far a copy may sit from the creation's recorded position on each axis. It is the
        /// building intent's own bound (BuildingIntentRules.PositionTolerance): a copy arrives
        /// with the host's position for the point this game named, which a text round trip moves
        /// far less than this. The bound tells off an object that stands elsewhere; it is no identity.
        /// Type and position together do not tell a copy from an unrelated object of the same type on
        /// the same spot, which is set aside as a copy is.
        /// </summary>
        internal const float PositionTolerance = 0.05f;

        // The entry points, as a refusal's kind begins with it.
        private const string SwapEntry = "swap";
        private const string RestoreEntry = "restore";

        internal enum Refusal : byte
        {
            None = 0,
            /// <summary>The answer's own admission no longer holds; at the entry nothing was read or changed.</summary>
            NotAdmitted = 1,
            /// <summary>The answer names no creation, temporary ID and canonical ID this rule can act on.</summary>
            Malformed = 2,
            /// <summary>The local object is not the exact object its temporary ID is registered under.</summary>
            LocalNotRegistered = 3,
            /// <summary>Another object holds the canonical ID: another kind, or the same kind elsewhere.</summary>
            HolderIsAnotherObject = 4,
            /// <summary>The object under the canonical ID looks like a copy, but its exact registration cannot be pinned.</summary>
            HolderNotProvable = 5,
            /// <summary>A proven copy could not be set aside, so nothing else was attempted.</summary>
            HolderNotMoved = 6,
            /// <summary>Another object was registered under the canonical ID while the adoption ran.</summary>
            HolderArrived = 7,
            /// <summary>The local object's move to the canonical ID failed; it is back under its temporary ID.</summary>
            RemapFailed = 8,
            /// <summary>The move reported a success the registry does not show; the local object was put back.</summary>
            AdoptionNotRegistered = 9,
            /// <summary>The host's state was not restored under the canonical ID: the restore's own checks refused it, or it failed.</summary>
            StateNotApplied = 10
        }

        internal sealed class Outcome
        {
            internal bool Adopted;
            internal Refusal Refusal;

            /// <summary>True while the local object is, or is again, the object registered under its temporary ID.</summary>
            internal bool LocalIntact = true;

            /// <summary>
            /// A proven copy that was set aside and could not be put back, because another object
            /// took the canonical ID meanwhile. It stays alive, registered under <see cref="CopyAsideId"/>.
            /// </summary>
            internal object CopySetAside;
            internal long CopyAsideId;

            // The copy while it is set aside, the words of the admission that refused, and
            // whether the rule got past its entry checks into the world.
            internal object Copy;
            internal object CopyPin;
            internal string HolderObjId;
            internal string Reason;
            internal bool Entered;

            /// <summary>The entry point that made this outcome: the first word of a refusal's kind.</summary>
            internal string Entry;
        }

        internal static Outcome TrySwap(
            SpawnSyncIdSwapWorld world,
            SpawnSyncCreation creation,
            long canonicalId,
            Func<string> admitted)
        {
            var outcome = new Outcome { Entry = SwapEntry };
            object local = creation?.Wgo;
            long temporaryId = creation?.TemporaryUniqueId ?? 0L;
            if (world == null || local == null || temporaryId <= 0L || canonicalId <= 0L ||
                temporaryId == canonicalId)
                return Refused(outcome, world, creation, temporaryId, canonicalId, Refusal.Malformed, local);

            string reason = admitted();
            if (reason != null)
            {
                outcome.Reason = reason;
                return Refused(outcome, world, creation, temporaryId, canonicalId, Refusal.NotAdmitted, local);
            }
            // The local object must be the exact object its temporary ID is registered under.
            if (world.IsGone(local) || world.IdOf(local) != temporaryId ||
                !ReferenceEquals(world.Registered(temporaryId), local))
                return Refused(outcome, world, creation, temporaryId, canonicalId, Refusal.LocalNotRegistered, local);
            outcome.Entered = true;

            try
            {
                Refusal stopped = SetCopyAside(world, creation, canonicalId, admitted, outcome);
                if (stopped == Refusal.None)
                    stopped = MoveLocal(world, creation, canonicalId, admitted, outcome);
                if (stopped != Refusal.None)
                    return Refused(outcome, world, creation, temporaryId, canonicalId, stopped, local);
            }
            catch
            {
                // A delegate that threw must not leave a copy set aside.
                PutCopyBack(world, canonicalId, outcome);
                throw;
            }

            if (outcome.Copy != null)
            {
                // The local object holds the canonical ID. Only now is the copy destroyed, and
                // only while it is still the exact registration that was set aside.
                object copy = outcome.Copy;
                long asideId = outcome.CopyAsideId;
                object copyPin = outcome.CopyPin;
                outcome.Copy = null;
                outcome.CopyPin = null;
                if (world.PinHolds(copy, asideId, copyPin) && !world.IsGone(copy))
                    world.Destroy(copy);
                else
                {
                    outcome.CopySetAside = copy;
                    outcome.CopyAsideId = asideId;
                    world.Warn(
                        SwapEntry + ".CopyNotDiscarded",
                        $"A copy of this creation was not discarded: temp_uid={temporaryId}, " +
                        $"canonical_uid={canonicalId}, copy_uid={asideId}; its registration changed " +
                        $"while it was set aside");
                }
            }
            outcome.Adopted = true;
            return outcome;
        }

        /// <summary>
        /// A creation whose local object is gone takes the host's state instead: it is restored under the
        /// canonical ID, over the object registered there, or into a new object while the ID is free.
        /// Only a proven copy of this creation may be restored over, by the proof <see cref="TrySwap"/>
        /// uses. Any other object is left exactly as it is, before anything changes, and refuses the same
        /// way. This rule moves nothing itself. It asks the restore only once its own last two checks
        /// have passed, and nothing that can call back into the game runs between them and the restore's
        /// first write; from there the restore keeps its own checks.
        /// </summary>
        internal static Outcome TryRestoreOver(
            SpawnSyncIdSwapWorld world,
            SpawnSyncCreation creation,
            long canonicalId,
            Func<string> admitted,
            Func<object, bool> restore)
        {
            var outcome = new Outcome { Entry = RestoreEntry };
            if (world == null || creation == null || creation.TemporaryUniqueId <= 0L || canonicalId <= 0L ||
                creation.TemporaryUniqueId == canonicalId)
                return Refused(outcome, world, creation, creation?.TemporaryUniqueId ?? 0L, canonicalId, Refusal.Malformed, null);

            string reason = admitted();
            if (reason != null)
            {
                outcome.Reason = reason;
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, Refusal.NotAdmitted, null);
            }

            object judged = world.Registered(canonicalId);
            Refusal proof = ProvenCopy(world, judged, creation, canonicalId, outcome, out object pin);
            if (proof != Refusal.None)
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, proof, null);
            reason = admitted();
            if (reason != null)
            {
                outcome.Reason = reason;
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, Refusal.NotAdmitted, null);
            }
            // Right before the restore: the same object is under the ID, and a copy is still the
            // registration that was proven. The restore's own checks take over from here.
            if (!ReferenceEquals(world.Registered(canonicalId), judged))
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, Refusal.HolderArrived, null);
            if (judged != null && !world.PinHolds(judged, canonicalId, pin))
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, Refusal.HolderNotProvable, null);
            if (!restore(judged))
                return Refused(outcome, world, creation, creation.TemporaryUniqueId, canonicalId, Refusal.StateNotApplied, null);
            outcome.Adopted = true;
            return outcome;
        }

        // The proof that an object is a copy of this creation, as far as this game can make it: its
        // registration under the canonical ID is pinned, it has the creation's object ID, it stands at
        // the creation's recorded position on every axis, and the pin still holds after those readings.
        // The pin is taken first for that reason, so what is read belongs to the registration that
        // then gives way. No object at all is proven, with a null pin. It is read through the delegates
        // only, so a stronger proof can be added behind them.
        private static Refusal ProvenCopy(
            SpawnSyncIdSwapWorld world,
            object holder,
            SpawnSyncCreation creation,
            long canonicalId,
            Outcome outcome,
            out object pin)
        {
            pin = null;
            if (holder == null)
                return Refusal.None;
            pin = world.IsGone(holder) ? null : world.TryPin(holder, canonicalId);
            if (pin == null)
                return Refusal.HolderNotProvable;
            if (!IsCopy(world, holder, creation))
            {
                outcome.HolderObjId = world.ObjIdOf(holder);
                return Refusal.HolderIsAnotherObject;
            }
            return world.PinHolds(holder, canonicalId, pin) ? Refusal.None : Refusal.HolderNotProvable;
        }

        // The object registered under the canonical ID decides: none, so the ID is free; a copy
        // of this same creation, set aside under an ID of its own; or any other object, which
        // refuses the adoption before anything changes.
        private static Refusal SetCopyAside(
            SpawnSyncIdSwapWorld world,
            SpawnSyncCreation creation,
            long canonicalId,
            Func<string> admitted,
            Outcome outcome)
        {
            object holder = world.Registered(canonicalId);
            if (holder == null || ReferenceEquals(holder, creation.Wgo))
                return Refusal.None;
            Refusal proof = ProvenCopy(world, holder, creation, canonicalId, outcome, out object pin);
            if (proof != Refusal.None)
                return proof;
            string reason = admitted();
            if (reason != null)
            {
                outcome.Reason = reason;
                return Refusal.NotAdmitted;
            }
            long asideId = world.AllocateSpareId();
            if (asideId <= 0L || asideId == creation.TemporaryUniqueId || asideId == canonicalId)
                return Refusal.HolderNotMoved;
            if (!world.PinHolds(holder, canonicalId, pin))
                return Refusal.HolderNotProvable;
            // Not destroyed yet: the copy moves aside under an ID of its own, so it can go back
            // when the adoption does not succeed.
            if (!world.Remap(holder, asideId))
                return Refusal.HolderNotMoved;
            outcome.Copy = holder;
            outcome.CopyAsideId = asideId;
            outcome.CopyPin = world.TryPin(holder, asideId);
            return outcome.CopyPin == null ? Refusal.HolderNotProvable : Refusal.None;
        }

        // The least a copy of the creation is: the creation's object ID, at its recorded position
        // on every axis. A tag is not part of it, since the game assigns one after the spawn.
        private static bool IsCopy(SpawnSyncIdSwapWorld world, object holder, SpawnSyncCreation creation)
        {
            if (!string.Equals(world.ObjIdOf(holder), creation.ObjId, StringComparison.Ordinal))
                return false;
            float x, y, z;
            world.PositionOf(holder, out x, out y, out z);
            return Math.Abs(x - creation.X) <= PositionTolerance &&
                   Math.Abs(y - creation.Y) <= PositionTolerance &&
                   Math.Abs(z - creation.Z) <= PositionTolerance;
        }

        // The canonical ID must still be free and the answer still admitted right before the
        // local object moves to it. A holder that arrived meanwhile is left alone.
        private static Refusal MoveLocal(
            SpawnSyncIdSwapWorld world,
            SpawnSyncCreation creation,
            long canonicalId,
            Func<string> admitted,
            Outcome outcome)
        {
            string reason = admitted();
            if (reason != null)
            {
                outcome.Reason = reason;
                return Refusal.NotAdmitted;
            }
            if (!ReferenceEquals(world.Registered(canonicalId), null))
                return Refusal.HolderArrived;
            object local = creation.Wgo;
            long temporaryId = creation.TemporaryUniqueId;
            if (world.IsGone(local) || world.IdOf(local) != temporaryId ||
                !ReferenceEquals(world.Registered(temporaryId), local))
                return Refusal.LocalNotRegistered;
            if (!world.Remap(local, canonicalId))
            {
                // The move refused on a holder that arrived meanwhile, or failed and put the
                // local object back under its temporary ID. The local object itself left under
                // the canonical ID is a failed move too, not an arrival.
                object taker = world.Registered(canonicalId);
                return taker == null || ReferenceEquals(taker, local)
                    ? Refusal.RemapFailed
                    : Refusal.HolderArrived;
            }
            if (world.IsGone(local) || world.IdOf(local) != canonicalId ||
                !ReferenceEquals(world.Registered(canonicalId), local))
            {
                // A success the registry does not show: back under the temporary ID, as far as
                // that ID is free.
                world.Remap(local, temporaryId);
                return Refusal.AdoptionNotRegistered;
            }
            return Refusal.None;
        }

        // A copy that was set aside goes back under the canonical ID while that ID is free and
        // the copy is still what was set aside. Another object holding the ID keeps the copy
        // alive where it is, and the outcome says so.
        private static void PutCopyBack(SpawnSyncIdSwapWorld world, long canonicalId, Outcome outcome)
        {
            object copy = outcome.Copy;
            if (copy == null)
                return;
            outcome.Copy = null;
            outcome.CopyPin = null;
            long asideId = outcome.CopyAsideId;
            bool back = ReferenceEquals(world.Registered(canonicalId), null) &&
                        ReferenceEquals(world.Registered(asideId), copy) &&
                        world.Remap(copy, canonicalId) &&
                        ReferenceEquals(world.Registered(canonicalId), copy);
            if (!back)
            {
                outcome.CopySetAside = copy;
                outcome.CopyAsideId = asideId;
            }
        }

        private static Outcome Refused(
            Outcome outcome,
            SpawnSyncIdSwapWorld world,
            SpawnSyncCreation creation,
            long temporaryId,
            long canonicalId,
            Refusal refusal,
            object local)
        {
            outcome.Adopted = false;
            outcome.Refusal = refusal;
            if (world == null)
                return outcome;
            PutCopyBack(world, canonicalId, outcome);
            // A refusal at the entry read nothing of the world, so it has nothing to verify either,
            // and a creation whose local object is gone has none to verify.
            if (outcome.Entered && local != null)
                outcome.LocalIntact = !world.IsGone(local) && world.IdOf(local) == temporaryId &&
                                      ReferenceEquals(world.Registered(temporaryId), local);
            string line =
                $"Refused canonical ID: temp_uid={temporaryId}, canonical_uid={canonicalId}" +
                (creation != null ? $", obj_id={creation.ObjId}" : string.Empty) +
                $": {Describe(outcome)}";
            if (outcome.CopySetAside != null)
                line += $"; a copy of this creation stays alive under copy_uid={outcome.CopyAsideId}";
            if (!outcome.LocalIntact)
                line += "; the local object is not registered under its temporary ID";
            world.Warn(outcome.Entry + "." + outcome.Refusal, line);
            return outcome;
        }

        private static string Describe(Outcome outcome)
        {
            switch (outcome.Refusal)
            {
                case Refusal.NotAdmitted:
                    return $"the answer is no longer current ({outcome.Reason})";
                case Refusal.Malformed:
                    return "the answer names no creation of this game";
                case Refusal.LocalNotRegistered:
                    return "the local object is not the one registered under its temporary ID";
                case Refusal.HolderIsAnotherObject:
                    return $"another object (obj_id={outcome.HolderObjId}) is registered under the canonical ID";
                case Refusal.HolderNotProvable:
                    return "the object under the canonical ID could not be proven a copy of this creation";
                case Refusal.HolderNotMoved:
                    return "a copy of this creation under the canonical ID could not be set aside";
                case Refusal.HolderArrived:
                    return "another object was registered under the canonical ID while the adoption ran";
                case Refusal.RemapFailed:
                    return "the local object could not be registered under the canonical ID";
                case Refusal.StateNotApplied:
                    return "the host's state was not restored under the canonical ID";
                default:
                    return "the local object was not registered under the canonical ID after its move";
            }
        }
    }

    /// <summary>
    /// The builder's own placement answer. The host created the building, so the builder's paid
    /// cost and its zone holds settle once the answer is still admitted, whatever happens to the
    /// state then: an adoption that is refused leaves them settled. The admission is read in a
    /// fixed order, and a fact that no longer holds settles nothing and changes nothing. Whether
    /// the host's state can be installed on this machine is not one of its facts: that is read
    /// after the settle, and decides only whether the state is applied.
    /// </summary>
    internal static class SpawnSyncPlacementAnswer
    {
        /// <summary>
        /// Null while every fact of the admission holds; otherwise the first one that does not.
        /// Each fact is read only after the ones before it held. Whether the state is installable
        /// here is deliberately not a fact: a cost left unpaid would refuse the builder's save ask
        /// for the rest of the session, and its holds would linger until they expire, for a building
        /// the host has built.
        /// </summary>
        internal static string Admission(
            Func<bool> operationCurrent,
            Func<bool> requestCurrent,
            Func<bool> requestSessionCurrent,
            Func<bool> localObjectCurrent,
            Func<string> senderAndSession)
        {
            if (!operationCurrent()) return "the sync session changed";
            if (!requestCurrent()) return "the placement request is no longer the one in flight";
            if (!requestSessionCurrent()) return "the placement request's sync session changed";
            if (!localObjectCurrent()) return "the local placement is no longer the object registered under its request ID";
            return senderAndSession();
        }

        /// <summary>
        /// The builder's own answer in order. The admission gates the settle: when one of its facts
        /// fails, this is false, the admission's first reason is returned, and nothing settled. Once
        /// they hold, the cost and the holds settle, whatever follows. Only then is
        /// <paramref name="installAdmitted"/> read, and it decides only whether the host's state may be
        /// applied here: <paramref name="installable"/> is false when it may not, while the settle has
        /// happened all the same, because the host created the building.
        /// </summary>
        internal static bool SettleAfterAdmission(
            Func<string> admission, Action settle, Func<bool> installAdmitted, out string refusal, out bool installable)
        {
            refusal = admission();
            if (refusal != null)
            {
                installable = false;
                return false;
            }
            settle();
            installable = installAdmitted();
            return true;
        }
    }

    /// <summary>
    /// A guest's scene spawns whose write went out and whose answer has not been delivered, by
    /// temporary ID, oldest first. An answer is delivered once per write, so a record lives from just
    /// before its write to that answer, to the release of a write that was not taken, to the end of
    /// its object or of its session, and never past <see cref="Capacity"/>: the oldest record then
    /// gives way to a new one, and the caller is told which, so it can say so within a bound. A write
    /// the sender fails without an answer leaves a record that only its object or its session ends.
    /// The order is a number kept with each record, so a record that is taken, forgotten or ended
    /// leaves nothing behind: the book holds one table and nothing else, whatever number of spawns
    /// goes by.
    /// </summary>
    internal sealed class SpawnSyncSceneSpawnBook
    {
        internal const int Capacity = 64;

        private sealed class Entry
        {
            internal SpawnSyncCreation Creation;

            // When the record came in. The lowest number is the oldest record, the one a full book drops.
            internal long Sequence;
        }

        private readonly Dictionary<long, Entry> records = new Dictionary<long, Entry>();
        private long nextSequence;

        internal int Count => records.Count;

        /// <summary>
        /// Records a creation by its temporary ID. A record for the same ID is replaced where it stands
        /// in the order. When the book is full and the ID is new, the oldest record is dropped and
        /// returned. False, with nothing recorded, for a creation that names no ID.
        /// </summary>
        internal bool Record(SpawnSyncCreation creation, out SpawnSyncCreation dropped)
        {
            dropped = null;
            if (creation == null || creation.TemporaryUniqueId <= 0L)
                return false;
            if (records.TryGetValue(creation.TemporaryUniqueId, out Entry known))
            {
                known.Creation = creation;
                return true;
            }
            if (records.Count >= Capacity)
                dropped = TakeOldest();
            records[creation.TemporaryUniqueId] = new Entry { Creation = creation, Sequence = nextSequence++ };
            return true;
        }

        // The oldest record leaves the book and is returned. A full book holds Capacity records, so
        // this reads no more than that many, however many records came and went before.
        private SpawnSyncCreation TakeOldest()
        {
            Entry oldest = null;
            foreach (Entry entry in records.Values)
                if (oldest == null || entry.Sequence < oldest.Sequence)
                    oldest = entry;
            SpawnSyncCreation creation = oldest.Creation;
            records.Remove(creation.TemporaryUniqueId);
            return creation;
        }

        /// <summary>Removes and returns the record of a temporary ID. An answer is delivered once, so it is taken, not read.</summary>
        internal bool Take(long temporaryUniqueId, out SpawnSyncCreation creation)
        {
            if (!records.TryGetValue(temporaryUniqueId, out Entry entry))
            {
                creation = null;
                return false;
            }
            creation = entry.Creation;
            records.Remove(temporaryUniqueId);
            return true;
        }

        /// <summary>Removes the record of a temporary ID. True when there was one.</summary>
        internal bool Forget(long temporaryUniqueId) => records.Remove(temporaryUniqueId);

        /// <summary>Removes every record the caller says is over, and says how many.</summary>
        internal int ForgetWhere(Func<SpawnSyncCreation, bool> ended)
        {
            List<long> gone = null;
            foreach (KeyValuePair<long, Entry> entry in records)
                if (ended(entry.Value.Creation))
                    (gone ?? (gone = new List<long>())).Add(entry.Key);
            if (gone == null)
                return 0;
            foreach (long temporaryUniqueId in gone)
                records.Remove(temporaryUniqueId);
            return gone.Count;
        }

        /// <summary>Forgets every record: the session is over.</summary>
        internal void Clear()
        {
            records.Clear();
            nextSequence = 0L;
        }
    }
}
