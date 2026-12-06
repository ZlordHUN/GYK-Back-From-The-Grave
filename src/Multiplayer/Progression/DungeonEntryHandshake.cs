using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Pure rules for a guest's dungeon entry: the floor reference the host
    // compares, the game's floor-progress rule, the host's decision, and the
    // guest and host handshake state. No game, Unity or Steam types live here.
    // The host decides; a guest's state only moves on the host's answer to its
    // own request.

    /// <summary>One saved object as a floor row holds it, in native row order.</summary>
    internal readonly struct DungeonEntryObjectFact
    {
        internal DungeonEntryObjectFact(string name, float x, float y, byte type, bool alive)
        {
            Name = name; X = x; Y = y; Type = type; Alive = alive;
        }

        internal string Name { get; }
        internal float X { get; }
        internal float Y { get; }
        internal byte Type { get; }
        internal bool Alive { get; }
    }

    /// <summary>
    /// The canonical identity of one saved floor: its level, its seed, its
    /// random-call position and a digest of every saved object in order. A guest
    /// names this reference in its request; the host refuses any mismatch before
    /// it prepares an entry.
    /// </summary>
    internal sealed class DungeonFloorReference : IEquatable<DungeonFloorReference>
    {
        internal const int MinLevel = 1;
        // DungeonWindowGUI.MAX_DUNGEON_LEVELS.
        internal const int MaxLevel = 15;
        internal const int DigestBytes = 32;
        // DungeonSnapshotCodec.MaxObjectsPerFloor.
        internal const int MaxObjectsPerFloor = 4096;

        private readonly byte[] digest;

        private DungeonFloorReference(int level, int seed, int randomCalls, int objectCount, byte[] digest)
        {
            Level = level; Seed = seed; RandomCalls = randomCalls; ObjectCount = objectCount;
            this.digest = digest;
        }

        internal int Level { get; }
        internal int Seed { get; }
        internal int RandomCalls { get; }
        internal int ObjectCount { get; }

        internal byte[] Digest => (byte[])digest.Clone();

        internal static bool IsLevelValid(int level) => level >= MinLevel && level <= MaxLevel;

        internal static bool TryCreate(int level, int seed, int randomCalls,
            IList<DungeonEntryObjectFact> objects, out DungeonFloorReference reference)
        {
            reference = null;
            if (objects == null || !IsLevelValid(level) || seed < -1 || randomCalls < 0 ||
                objects.Count > MaxObjectsPerFloor) return false;
            byte[] digest;
            if (!TryDigest(objects, out digest)) return false;
            reference = new DungeonFloorReference(level, seed, randomCalls, objects.Count, digest);
            return true;
        }

        /// <summary>Rebuilds a reference from its wire fields. The digest must be 32 bytes.</summary>
        internal static bool TryFromWire(int level, int seed, int randomCalls, int objectCount,
            byte[] digest, out DungeonFloorReference reference)
        {
            reference = null;
            if (!IsLevelValid(level) || seed < -1 || randomCalls < 0 ||
                objectCount < 0 || objectCount > MaxObjectsPerFloor ||
                digest == null || digest.Length != DigestBytes || IsAllZero(digest)) return false;
            var copy = new byte[DigestBytes];
            Buffer.BlockCopy(digest, 0, copy, 0, DigestBytes);
            reference = new DungeonFloorReference(level, seed, randomCalls, objectCount, copy);
            return true;
        }

        public bool Equals(DungeonFloorReference other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (Level != other.Level || Seed != other.Seed || RandomCalls != other.RandomCalls ||
                ObjectCount != other.ObjectCount) return false;
            for (int i = 0; i < DigestBytes; i++)
                if (digest[i] != other.digest[i]) return false;
            return true;
        }

        public override bool Equals(object obj) => Equals(obj as DungeonFloorReference);

        public override int GetHashCode() => Level * 31 + Seed * 17 + RandomCalls * 7 + ObjectCount + digest[0];

        // Canonical bytes: object count, then per object the name (length-prefixed
        // UTF-8), the float bits of X and Y, the type byte and the alive byte.
        private static bool TryDigest(IList<DungeonEntryObjectFact> objects, out byte[] digest)
        {
            digest = null;
            using (var stream = new System.IO.MemoryStream())
            {
                WriteInt(stream, objects.Count);
                for (int i = 0; i < objects.Count; i++)
                {
                    DungeonEntryObjectFact item = objects[i];
                    if (item.Name == null || float.IsNaN(item.X) || float.IsInfinity(item.X) ||
                        float.IsNaN(item.Y) || float.IsInfinity(item.Y)) return false;
                    byte[] name = Encoding.UTF8.GetBytes(item.Name);
                    WriteInt(stream, name.Length);
                    stream.Write(name, 0, name.Length);
                    byte[] x = BitConverter.GetBytes(item.X);
                    byte[] y = BitConverter.GetBytes(item.Y);
                    stream.Write(x, 0, x.Length);
                    stream.Write(y, 0, y.Length);
                    stream.WriteByte(item.Type);
                    stream.WriteByte(item.Alive ? (byte)1 : (byte)0);
                }
                using (SHA256 sha = SHA256.Create())
                    digest = sha.ComputeHash(stream.ToArray());
            }
            return true;
        }

        private static void WriteInt(System.IO.Stream stream, int value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        private static bool IsAllZero(byte[] bytes)
        {
            foreach (byte value in bytes)
                if (value != 0) return false;
            return true;
        }
    }

    /// <summary>
    /// The game's own floor-progress rule, as the picker applies it. Level 1 is
    /// always active. A level already completed is active. Otherwise a level is
    /// active when the level before it is completed and, for an unlock-gated
    /// level, the campaign flag dungeon_unlocked_&lt;level&gt; is set.
    /// </summary>
    /// <remarks>
    /// Source: Graveyard Keeper Decompiled/Assembly-CSharp/DungeonLevelGUIItem.cs,
    /// SetDungeonLevel (the state is Inactive unless one of those holds);
    /// DungeonWindowGUI.NEED_TO_BE_UNLOCKED = {11}. The flag is shared_campaign in
    /// Multiplayer/Ownership/StateOwnershipPolicy.cs, so the host reads its own copy.
    /// </remarks>
    internal static class DungeonEntryProgress
    {
        // DungeonWindowGUI.NEED_TO_BE_UNLOCKED.
        internal const int UnlockGatedLevel = 11;

        internal static bool IsEnterable(int level, Func<int, bool> isCompleted, bool unlockFlagSet)
        {
            if (!DungeonFloorReference.IsLevelValid(level) || isCompleted == null) return false;
            if (level == 1 || isCompleted(level)) return true;
            if (!isCompleted(level - 1)) return false;
            return level != UnlockGatedLevel || unlockFlagSet;
        }
    }

    /// <summary>Why the host refused an entry. None means approved.</summary>
    internal enum DungeonEntryRefusal : byte
    {
        None = 0,
        NotAdmitted = 1,
        WrongSession = 2,
        WrongActor = 3,
        FloorOutOfRange = 4,
        ReferenceUnavailable = 5,
        ReferenceMismatch = 6,
        ProgressNotMet = 7,
        // The host holds its approval table full (MaxApprovals). Not a floor rule.
        HostBusy = 8,
        AlreadyPending = 9
    }

    /// <summary>Why a guest left a floor, as the host records it. Wire values.</summary>
    internal enum DungeonEntryLeaveReason : byte
    {
        Exit = 1,
        Death = 2,
        Abandoned = 3
    }

    /// <summary>
    /// The seam between the picker and the entry runtime. The picker calls these
    /// without knowing Steam or the wire. With no handler installed (tests, or a
    /// session that never started), a guest request is refused and nothing is sent.
    /// </summary>
    internal interface IDungeonEntryHandler
    {
        /// <summary>A local guest asked for a floor. Returns true only when a request went out.</summary>
        bool RequestEntry(int level);

        /// <summary>A local character stands on a floor now (placement finished).</summary>
        void NoteEntered(int level, ulong steamId);

        /// <summary>A local character left a floor, or died on it.</summary>
        void NoteLeft(int level, ulong steamId, DungeonEntryLeaveReason reason);

        /// <summary>The local player saved a floor (after a leave, or a native save). Sends the holder's row.</summary>
        void NoteSaved(int level);

        /// <summary>A save of a floor is about to run. A guest on that floor records its leave first.</summary>
        void NoteSaving(int level);

        /// <summary>The dungeon sync was enabled for a session: subscribe to the wire.</summary>
        void SessionStarted();

        /// <summary>The dungeon sync was disabled or the session ended: unsubscribe and forget attempts.</summary>
        void SessionStopped();

        /// <summary>Once per frame while the dungeon sync is enabled.</summary>
        void Tick();
    }

    /// <summary>
    /// Static entry points that the picker, the transitions and the dungeon sync
    /// call. The runtime installs its handler once, when the transport is created.
    /// Without a handler every call does nothing, and a guest request is refused.
    /// </summary>
    internal static class DungeonEntryRelay
    {
        private static IDungeonEntryHandler handler;

        internal static void Install(IDungeonEntryHandler installed)
        {
            handler = installed;
        }

        internal static bool TryRequest(int level)
        {
            IDungeonEntryHandler current = handler;
            return current != null && current.RequestEntry(level);
        }

        internal static void NoteEntered(int level, ulong steamId)
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.NoteEntered(level, steamId);
        }

        internal static void NoteLeft(int level, ulong steamId, DungeonEntryLeaveReason reason)
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.NoteLeft(level, steamId, reason);
        }

        internal static void NoteSaved(int level)
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.NoteSaved(level);
        }

        internal static void NoteSaving(int level)
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.NoteSaving(level);
        }

        internal static void SessionStarted()
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.SessionStarted();
        }

        internal static void SessionStopped()
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.SessionStopped();
        }

        internal static void Tick()
        {
            IDungeonEntryHandler current = handler;
            if (current != null) current.Tick();
        }
    }

    /// <summary>The host's decision for one request. Pure: the caller supplies every fact.</summary>
    internal static class DungeonEntryHostRule
    {
        /// <param name="admitted">The requester is admitted under this session.</param>
        /// <param name="sessionMatches">The frame's lobby and epoch are the host's current ones.</param>
        /// <param name="actorMatches">The authenticated sender is the actor the request names.</param>
        /// <param name="pending">The actor already holds an unanswered or unentered approval.</param>
        internal static DungeonEntryRefusal Decide(bool admitted, bool sessionMatches, bool actorMatches,
            bool pending, int level, DungeonFloorReference claimed, DungeonFloorReference canonical,
            Func<int, bool> isCompleted, bool unlockFlagSet)
        {
            if (!admitted) return DungeonEntryRefusal.NotAdmitted;
            if (!sessionMatches) return DungeonEntryRefusal.WrongSession;
            if (!actorMatches) return DungeonEntryRefusal.WrongActor;
            if (!DungeonFloorReference.IsLevelValid(level) || claimed == null ||
                claimed.Level != level) return DungeonEntryRefusal.FloorOutOfRange;
            if (pending) return DungeonEntryRefusal.AlreadyPending;
            if (canonical == null || canonical.Level != level) return DungeonEntryRefusal.ReferenceUnavailable;
            if (!claimed.Equals(canonical)) return DungeonEntryRefusal.ReferenceMismatch;
            if (!DungeonEntryProgress.IsEnterable(level, isCompleted, unlockFlagSet))
                return DungeonEntryRefusal.ProgressNotMet;
            return DungeonEntryRefusal.None;
        }
    }

    /// <summary>Why the host refused a guest's floor row. None means accepted.</summary>
    internal enum DungeonFloorRowRefusal : byte
    {
        None = 0,
        NotAdmitted = 1,
        WrongSession = 2,
        WrongActor = 3,
        InvalidRow = 4,
        NotHolder = 5,
        HostOnFloor = 6,
        IdentityMismatch = 7
    }

    /// <summary>
    /// The host's record of the holder who just left a floor, per peer, until its row
    /// arrives or the peer departs. Pure: no game, Unity or Steam types.
    /// </summary>
    internal sealed class DungeonFloorRowRecords
    {
        private sealed class Leave
        {
            internal int Level;
            internal uint Attempt;
        }

        // One leave window per peer: the floor and attempt of its last leave as holder.
        private readonly Dictionary<ulong, Leave> leaves = new Dictionary<ulong, Leave>();

        // The holder's leave reached the host before its row update. The update may follow once.
        internal void NoteHolderLeft(int level, ulong steamId, uint attempt)
        {
            leaves[steamId] = new Leave { Level = level, Attempt = attempt };
        }

        internal bool LeftAsHolder(int level, ulong steamId, uint attempt)
        {
            Leave record;
            return leaves.TryGetValue(steamId, out record) && record.Level == level && record.Attempt == attempt;
        }

        // Drops a peer's leave window: once its row has been used, or when the peer departs. Returns true when one existed.
        internal bool ForgetLeave(ulong steamId) => leaves.Remove(steamId);

        internal void Clear() => leaves.Clear();
    }

    /// <summary>
    /// The host's rule for a guest's floor row. An adoption needs an empty host row, so the first
    /// writer wins. An update needs a non-empty host row whose seed and random-call position equal
    /// the row's. Both need the holder (or the holder who just left) and the host off the floor.
    /// The caller supplies every fact.
    /// </summary>
    internal static class DungeonFloorRowHostRule
    {
        /// <param name="sender">The authenticated sender.</param>
        /// <param name="holder">The floor's holder from the ledger, or 0 when nobody is on the floor.</param>
        /// <param name="leftAsHolder">The sender left this floor as its holder in the same attempt, so its leave came first.</param>
        /// <param name="hostOnFloor">The host is on this floor.</param>
        /// <param name="hostRowEmpty">The host holds no drawn row for this floor (native default: seed -1).</param>
        /// <param name="hostSeed">The host row's seed (-1 when empty).</param>
        /// <param name="hostRandomCalls">The host row's random-call position.</param>
        /// <param name="row">The row's reference: level, seed, random calls and object digest.</param>
        internal static DungeonFloorRowRefusal Decide(bool admitted, bool sessionMatches, bool actorMatches,
            ulong sender, ulong holder, bool leftAsHolder, bool hostOnFloor, bool hostRowEmpty,
            int hostSeed, int hostRandomCalls, DungeonFloorReference row)
        {
            if (!admitted) return DungeonFloorRowRefusal.NotAdmitted;
            if (!sessionMatches) return DungeonFloorRowRefusal.WrongSession;
            if (!actorMatches) return DungeonFloorRowRefusal.WrongActor;
            if (row == null) return DungeonFloorRowRefusal.InvalidRow;
            if (!(sender != 0 && (sender == holder || leftAsHolder))) return DungeonFloorRowRefusal.NotHolder;
            if (hostOnFloor) return DungeonFloorRowRefusal.HostOnFloor;
            if (hostRowEmpty) return DungeonFloorRowRefusal.None;
            return row.Seed == hostSeed && row.RandomCalls == hostRandomCalls
                ? DungeonFloorRowRefusal.None : DungeonFloorRowRefusal.IdentityMismatch;
        }
    }

    internal enum DungeonEntryPhase : byte
    {
        Idle = 0,
        Requested = 1,
        Approved = 2,
        Preparing = 3,
        Entered = 4,
        Refused = 5,
        TimedOut = 6
    }

    /// <summary>
    /// The guest's side of one entry attempt. Only the host's answer to this
    /// guest's own current request (same attempt, same level, from the host)
    /// moves it. A late, repeated or foreign answer changes nothing.
    /// </summary>
    internal sealed class DungeonEntryGuestState
    {
        internal const double RequestTimeoutSeconds = 10.0;
        internal const double PreparationTimeoutSeconds = 15.0;

        private double deadline;

        internal DungeonEntryPhase Phase { get; private set; }
        internal uint Attempt { get; private set; }
        internal int Level { get; private set; }
        internal DungeonEntryRefusal Refusal { get; private set; }

        // Begins a request. Only an idle, refused or timed-out guest may ask.
        internal bool Begin(uint attempt, int level, double now)
        {
            if (attempt == 0 || !DungeonFloorReference.IsLevelValid(level)) return false;
            if (Phase != DungeonEntryPhase.Idle && Phase != DungeonEntryPhase.Refused &&
                Phase != DungeonEntryPhase.TimedOut) return false;
            Phase = DungeonEntryPhase.Requested;
            Attempt = attempt; Level = level; Refusal = DungeonEntryRefusal.None;
            deadline = now + RequestTimeoutSeconds;
            return true;
        }

        // The host's answer. Returns true only when it moved this guest.
        internal bool OnDecision(bool fromHost, uint attempt, int level, DungeonEntryRefusal refusal, double now)
        {
            if (!fromHost || Phase != DungeonEntryPhase.Requested || attempt != Attempt || level != Level)
                return false;
            if (refusal == DungeonEntryRefusal.None)
            {
                Phase = DungeonEntryPhase.Approved;
                deadline = now + PreparationTimeoutSeconds;
                return true;
            }
            Phase = DungeonEntryPhase.Refused;
            Refusal = refusal;
            return true;
        }

        internal bool Prepare(double now)
        {
            if (Phase != DungeonEntryPhase.Approved) return false;
            Phase = DungeonEntryPhase.Preparing;
            deadline = now + PreparationTimeoutSeconds;
            return true;
        }

        internal bool Enter()
        {
            if (Phase != DungeonEntryPhase.Preparing) return false;
            Phase = DungeonEntryPhase.Entered;
            return true;
        }

        // The guest left, or gave up. Returns true when the host must hear about it.
        internal bool Leave()
        {
            bool informHost = Phase == DungeonEntryPhase.Approved || Phase == DungeonEntryPhase.Preparing ||
                Phase == DungeonEntryPhase.Entered;
            Phase = DungeonEntryPhase.Idle;
            Refusal = DungeonEntryRefusal.None;
            deadline = 0;
            return informHost;
        }

        // Moves an unfinished attempt to TimedOut. Returns true when it did, so the
        // caller can tell the host it has given up on an approval.
        internal bool Tick(double now)
        {
            if (Phase != DungeonEntryPhase.Requested && Phase != DungeonEntryPhase.Approved &&
                Phase != DungeonEntryPhase.Preparing) return false;
            if (now < deadline) return false;
            bool informHost = Phase != DungeonEntryPhase.Requested;
            Phase = DungeonEntryPhase.TimedOut;
            deadline = 0;
            return informHost;
        }
    }

    /// <summary>
    /// The host's record of approved entries. An approval counts as occupancy at
    /// once; it must be confirmed as entered within the window, or it is expired
    /// and the caller releases the occupancy.
    /// </summary>
    internal sealed class DungeonEntryApprovalTable
    {
        internal const double EnteredTimeoutSeconds = 30.0;
        internal const int MaxApprovals = 4;

        private sealed class Record
        {
            internal uint Attempt;
            internal int Level;
            internal double Deadline;
            internal bool Entered;
        }

        private readonly Dictionary<ulong, Record> records = new Dictionary<ulong, Record>();

        internal int Count => records.Count;

        internal bool Has(ulong steamId) => records.ContainsKey(steamId);

        internal bool TryGetLevel(ulong steamId, out int level)
        {
            Record record;
            level = 0;
            if (!records.TryGetValue(steamId, out record)) return false;
            level = record.Level;
            return true;
        }

        internal bool Approve(ulong steamId, uint attempt, int level, double now)
        {
            if (steamId == 0 || attempt == 0 || !DungeonFloorReference.IsLevelValid(level) ||
                records.ContainsKey(steamId) || records.Count >= MaxApprovals) return false;
            records.Add(steamId, new Record
            {
                Attempt = attempt, Level = level, Deadline = now + EnteredTimeoutSeconds, Entered = false
            });
            return true;
        }

        // Confirms the entry the host approved. A foreign or stale confirmation changes nothing.
        internal bool Confirm(ulong steamId, uint attempt, int level)
        {
            Record record;
            if (!records.TryGetValue(steamId, out record) || record.Entered ||
                record.Attempt != attempt || record.Level != level) return false;
            record.Entered = true;
            return true;
        }

        internal bool IsEntered(ulong steamId)
        {
            Record record;
            return records.TryGetValue(steamId, out record) && record.Entered;
        }

        internal bool Remove(ulong steamId) => records.Remove(steamId);

        internal bool IsCurrent(ulong steamId, uint attempt, int level)
        {
            Record record;
            return records.TryGetValue(steamId, out record) && record.Attempt == attempt && record.Level == level;
        }

        // Expires approvals that were never confirmed. Returns each expired actor and its floor.
        internal List<KeyValuePair<ulong, int>> Expire(double now)
        {
            var expired = new List<KeyValuePair<ulong, int>>();
            foreach (var pair in records)
                if (!pair.Value.Entered && now >= pair.Value.Deadline)
                    expired.Add(new KeyValuePair<ulong, int>(pair.Key, pair.Value.Level));
            foreach (KeyValuePair<ulong, int> item in expired) records.Remove(item.Key);
            return expired;
        }

        internal void Clear() => records.Clear();
    }
}
