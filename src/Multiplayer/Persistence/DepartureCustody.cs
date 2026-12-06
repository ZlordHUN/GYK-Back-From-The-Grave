using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // ------------------------------------------------------------------------------------------------
    // Departure custody (Phase A, DEPART slice S7): the host keeps, for every connected member, the latest
    // personal inventory checkpoint it accepted (the exact documents, by reference), and at the one release
    // of that admission freezes it into a store of what departed members left behind. Nothing converts it
    // into a record yet: later slices read the store at the host's next save.
    //
    // Rules every type here keeps:
    //  - Bounded and fail closed. Input that is unknown, malformed, replayed, stale or from another
    //    character incarnation is refused, counted and logged; a refusal changes nothing.
    //  - Never evict owed data. Over a bound the NEW data is not recorded (counted and logged). Only the
    //    list of parked custodies, which holds reports and not owed items, drops its oldest.
    //  - Item documents are opaque strings: kept by reference, never parsed, compared or logged. A log
    //    line carries numbers only.
    //  - No game, Unity or Steam type is used, so a suite can run this file directly.
    // ------------------------------------------------------------------------------------------------

    /// <summary>Every bound of the departure custody model, in one place.</summary>
    internal static class DepartureCustodyLimits
    {
        /// <summary>Character incarnations the tracker follows at once (the lobby holds four players).</summary>
        internal const int MaxLiveEntries = 16;
        /// <summary>Members whose newest incarnation the tracker remembers, so a late frame cannot revive one.</summary>
        internal const int MaxGuardedMembers = 64;
        /// <summary>Custodies the store keeps pending at once (departed members).</summary>
        internal const int MaxDepartedMembers = 16;
        internal const int MaxParkedCustodies = 16;
        /// <summary>Toolbelt documents one personal checkpoint may carry.</summary>
        internal const int MaxSecondaryDocuments = 256;
        /// <summary>UTF-8 bytes of the documents one member's custody keeps.</summary>
        internal const int MaxDocumentBytesPerMember = 4 * 1024 * 1024;
        internal const int MaxReasonLength = 120;
    }

    /// <summary>Why a custody call changed nothing. The tracker and the store both count these.</summary>
    internal enum DepartureCustodyRefusal : byte
    {
        None = 0,
        NoHost,          // the tracker has no host identity, so it cannot tell a member from the host
        InvalidMember,   // the member id is zero
        HostMember,      // the member id is the host's own: the host never departs
        InvalidActor,    // the admission is not a valid key, or names another Steam ID than the member
        StaleActor,      // the member has a newer incarnation: this frame belongs to a replaced admission
        RetiredActor,    // this incarnation was already frozen; a late frame must not revive it
        InvalidDocument,
        InvalidRevision,
        Replayed,        // the revision does not advance the one already held for this incarnation
        TooManyMembers,
        TooManyEntries,
        TooManyBytes,
        NotBound,
        StoreFull,
        Empty            // the custody holds nothing, or this incarnation is already stored
    }

    /// <summary>Counts of refusals by reason. A line is due for the first refusal of a kind and then every power of two.</summary>
    internal sealed class DepartureCustodyCounters
    {
        private readonly int[] counts = new int[(int)DepartureCustodyRefusal.Empty + 1];

        /// <summary>Counts one refusal; returns the line to log, or null when this count is not due.</summary>
        internal string Count(DepartureCustodyRefusal reason, string what, ulong member)
        {
            int index = (int)reason;
            if (index <= 0 || index >= counts.Length) return null;
            if (counts[index] < int.MaxValue) counts[index]++;
            int count = counts[index];
            return (count & (count - 1)) != 0
                ? null
                : "[DepartCustody] Refused " + what + " for " + member.ToString(CultureInfo.InvariantCulture) + ": " +
                  reason + " (" + count + " so far).";
        }

        internal int Get(DepartureCustodyRefusal reason)
        {
            int index = (int)reason;
            return index < 0 || index >= counts.Length ? 0 : counts[index];
        }
    }

    internal static class DepartureCustodyText
    {
        internal static int ByteCount(string text) => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

        /// <summary>A short single-line reason: control characters become spaces and the rest is cut to the bound.</summary>
        internal static string Sanitize(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var builder = new StringBuilder(Math.Min(text.Length, maxLength));
            for (int i = 0; i < text.Length && builder.Length < maxLength; i++)
                builder.Append(text[i] < ' ' || text[i] == '\u007f' ? ' ' : text[i]);
            return builder.ToString().Trim();
        }

        internal static void Emit(Action<string> sink, string message)
        {
            if (sink == null || message == null) return;
            try { sink(message); }
            catch (Exception) { /* a log that fails never changes what the model does */ }
        }
    }

    /// <summary>
    /// What the host held for one member's character incarnation when it left: the latest accepted personal
    /// checkpoint (primary document and toolbelt documents, the exact strings) with its revision and arrival
    /// ordinal. Immutable; the tracker builds it and the store keeps it.
    /// </summary>
    internal sealed class DepartedCustody
    {
        internal DepartedCustody(
            PeerSessionKey admission, ulong freezeSequence, uint checkpointRevision, ulong checkpointOrdinal,
            ulong lastOrdinal, string primaryJson, string[] secondaryJsons, long totalBytes)
        {
            Admission = admission;
            FreezeSequence = freezeSequence;
            CheckpointRevision = checkpointRevision;
            CheckpointOrdinal = checkpointOrdinal;
            LastOrdinal = lastOrdinal;
            PrimaryJson = primaryJson;
            SecondaryJsons = Array.AsReadOnly(secondaryJsons ?? new string[0]);
            TotalBytes = totalBytes;
        }

        /// <summary>The character incarnation (Steam ID, session and admission) the custody was tracked under.</summary>
        internal PeerSessionKey Admission { get; }
        internal ulong SteamId => Admission.SteamId;
        /// <summary>Order in which custodies were frozen, across members; the store lists by it.</summary>
        internal ulong FreezeSequence { get; }
        /// <summary>The revision the member numbered the checkpoint with.</summary>
        internal uint CheckpointRevision { get; }
        /// <summary>The checkpoint's arrival order among the incarnation's accepted frames.</summary>
        internal ulong CheckpointOrdinal { get; }
        /// <summary>The incarnation's arrival counter at the freeze; every ordinal in the custody is at or below it.</summary>
        internal ulong LastOrdinal { get; }
        /// <summary>The exact primary inventory document of the latest accepted checkpoint.</summary>
        internal string PrimaryJson { get; }
        /// <summary>The exact toolbelt documents of that checkpoint, in slot order (an empty slot is an empty string).</summary>
        internal IReadOnlyList<string> SecondaryJsons { get; }
        /// <summary>UTF-8 bytes of the documents held.</summary>
        internal long TotalBytes { get; }
        internal bool IsEmpty => string.IsNullOrEmpty(PrimaryJson);
    }

    /// <summary>
    /// The host's live tracker: for every connected character incarnation, the latest accepted personal
    /// checkpoint. One counter per incarnation numbers every accepted frame in arrival order.
    /// <para>
    /// <b>Identity.</b> An entry is filed under the incarnation's <see cref="PeerSessionKey"/> (Steam ID,
    /// lobby session, admission). A reconnect is a new admission with its own entry; the older entry stays
    /// until its own release freezes it. For every member the tracker remembers the newest incarnation it
    /// saw: a frame of an older one is refused as stale, a frame of one that was frozen as retired. The
    /// host's own ID and zero are never members.
    /// </para>
    /// <para>
    /// <b>Freeze.</b> <see cref="TryFreeze"/> names the incarnation that is leaving and freezes only that
    /// one, so a delayed leave of an older admission never touches its replacement. It is idempotent: both
    /// departure entry points call it and the first call wins. The tracker is host-only state: not
    /// persisted, no reference to the game.
    /// </para>
    /// </summary>
    internal sealed class DepartureCustodyTracker
    {
        private readonly object sync = new object();
        private readonly ulong hostSteamId;
        private readonly Action<string> log;
        private readonly Dictionary<PeerSessionKey, LiveMember> live = new Dictionary<PeerSessionKey, LiveMember>();
        private readonly Dictionary<ulong, Guard> guards = new Dictionary<ulong, Guard>();
        private readonly DepartureCustodyCounters refusals = new DepartureCustodyCounters();
        private ulong freezeCounter;

        /// <summary>A tracker built without a host identity (zero) refuses everything.</summary>
        internal DepartureCustodyTracker(ulong hostSteamId, Action<string> log = null)
        {
            this.hostSteamId = hostSteamId;
            this.log = log;
        }

        internal ulong HostSteamId => hostSteamId;

        internal int LiveCount
        {
            get { lock (sync) return live.Count; }
        }

        internal bool IsTracked(PeerSessionKey admission)
        {
            lock (sync) return live.ContainsKey(admission);
        }

        internal int RefusalCount(DepartureCustodyRefusal reason)
        {
            lock (sync) return refusals.Get(reason);
        }

        /// <summary>
        /// Notes one accepted personal inventory checkpoint of one incarnation: the exact primary document
        /// and toolbelt documents (an empty slot is an empty string), held by reference. It replaces the
        /// incarnation's previous copy; a refusal keeps the previous copy. The revision must advance the one
        /// already held, and <paramref name="member"/> must be the admission's own Steam ID.
        /// </summary>
        internal bool NoteCheckpoint(
            ulong member, PeerSessionKey admission, uint revision, string primaryJson,
            IReadOnlyList<string> secondaryJsons)
        {
            string message = null;
            DepartureCustodyRefusal refusal;
            lock (sync)
            {
                refusal = NoteLocked(member, admission, revision, primaryJson, secondaryJsons);
                if (refusal != DepartureCustodyRefusal.None) message = refusals.Count(refusal, "a checkpoint", member);
            }
            DepartureCustodyText.Emit(log, message);
            return refusal == DepartureCustodyRefusal.None;
        }

        private DepartureCustodyRefusal NoteLocked(
            ulong member, PeerSessionKey admission, uint revision, string primaryJson,
            IReadOnlyList<string> secondaryJsons)
        {
            DepartureCustodyRefusal gate = Gate(member, admission);
            if (gate != DepartureCustodyRefusal.None) return gate;
            if (revision == 0U) return DepartureCustodyRefusal.InvalidRevision;
            if (string.IsNullOrEmpty(primaryJson) || secondaryJsons == null) return DepartureCustodyRefusal.InvalidDocument;
            if (secondaryJsons.Count > DepartureCustodyLimits.MaxSecondaryDocuments)
                return DepartureCustodyRefusal.TooManyEntries;

            var secondary = new string[secondaryJsons.Count];
            long bytes = DepartureCustodyText.ByteCount(primaryJson);
            for (int i = 0; i < secondary.Length; i++)
            {
                if (secondaryJsons[i] == null) return DepartureCustodyRefusal.InvalidDocument;
                secondary[i] = secondaryJsons[i];
                bytes += DepartureCustodyText.ByteCount(secondary[i]);
            }
            if (bytes > DepartureCustodyLimits.MaxDocumentBytesPerMember) return DepartureCustodyRefusal.TooManyBytes;

            Guard guard;
            bool guarded = guards.TryGetValue(member, out guard);
            if (guarded)
            {
                if (guard.Newest.IsNewerIncarnationOf(admission)) return DepartureCustodyRefusal.StaleActor;
                if (guard.Newest == admission && guard.Retired) return DepartureCustodyRefusal.RetiredActor;
            }
            else if (guards.Count >= DepartureCustodyLimits.MaxGuardedMembers)
            {
                return DepartureCustodyRefusal.TooManyMembers;
            }

            LiveMember entry;
            if (live.TryGetValue(admission, out entry))
            {
                if (revision <= entry.Revision) return DepartureCustodyRefusal.Replayed;
            }
            else
            {
                if (live.Count >= DepartureCustodyLimits.MaxLiveEntries) return DepartureCustodyRefusal.TooManyMembers;
                entry = new LiveMember(admission);
                live.Add(admission, entry);
            }

            if (!guarded || guard.Newest != admission) guards[member] = new Guard(admission, false);
            entry.Revision = revision;
            entry.CheckpointOrdinal = entry.NextOrdinal++;
            entry.Primary = primaryJson;
            entry.Secondary = secondary;
            entry.Bytes = bytes;
            return DepartureCustodyRefusal.None;
        }

        /// <summary>
        /// Detaches one incarnation's entry and returns it as an immutable custody. The release names the
        /// incarnation that is leaving, and only that one is frozen. True only for the first call for a
        /// followed incarnation: a second call, or a call for one that was never followed, returns false
        /// without a count (both departure entry points call). The incarnation is retired, so a late frame
        /// cannot revive it.
        /// </summary>
        internal bool TryFreeze(ulong member, PeerSessionKey admission, out DepartedCustody custody)
        {
            custody = null;
            string message = null;
            lock (sync)
            {
                DepartureCustodyRefusal gate = Gate(member, admission);
                LiveMember entry;
                if (gate != DepartureCustodyRefusal.None) message = refusals.Count(gate, "a freeze", member);
                else if (live.TryGetValue(admission, out entry)) custody = Detach(entry);
                else Retire(admission);
            }
            DepartureCustodyText.Emit(log, message);
            DepartureCustodyText.Emit(log, Describe(custody));
            return custody != null;
        }

        /// <summary>
        /// Freezes every followed incarnation, in ascending Steam ID, session and admission order, and returns
        /// the custodies: a reset of the session while the game keeps running.
        /// </summary>
        internal IReadOnlyList<DepartedCustody> FreezeAll()
        {
            var frozen = new List<DepartedCustody>();
            lock (sync)
            {
                var keys = new List<PeerSessionKey>(live.Keys);
                keys.Sort((a, b) =>
                {
                    int byId = a.SteamId.CompareTo(b.SteamId);
                    if (byId != 0) return byId;
                    int bySession = a.SessionGeneration.CompareTo(b.SessionGeneration);
                    return bySession != 0 ? bySession : a.AdmissionGeneration.CompareTo(b.AdmissionGeneration);
                });
                for (int i = 0; i < keys.Count; i++) frozen.Add(Detach(live[keys[i]]));
            }
            for (int i = 0; i < frozen.Count; i++) DepartureCustodyText.Emit(log, Describe(frozen[i]));
            return frozen.AsReadOnly();
        }

        /// <summary>A diagnostic copy of what an incarnation's custody would hold now; nothing is detached.</summary>
        internal bool TryPeek(PeerSessionKey admission, out DepartedCustody custody)
        {
            custody = null;
            lock (sync)
            {
                LiveMember entry;
                if (!live.TryGetValue(admission, out entry)) return false;
                custody = entry.ToCustody(0UL);
                return true;
            }
        }

        /// <summary>
        /// Drops every followed incarnation and every guard without freezing: for a game that ended, whose
        /// custody belongs to nobody. Returns how many entries it dropped.
        /// </summary>
        internal int Clear()
        {
            int dropped;
            lock (sync)
            {
                dropped = live.Count;
                live.Clear();
                guards.Clear();
            }
            if (dropped > 0)
                DepartureCustodyText.Emit(log, "[DepartCustody] Cleared " + dropped + " live entry(ies) without freezing them.");
            return dropped;
        }

        private DepartedCustody Detach(LiveMember entry)
        {
            live.Remove(entry.Admission);
            Retire(entry.Admission);
            return entry.ToCustody(++freezeCounter);
        }

        /// <summary>Marks the incarnation frozen. One older than the newest known is already refused as stale.</summary>
        private void Retire(PeerSessionKey admission)
        {
            Guard guard;
            bool known = guards.TryGetValue(admission.SteamId, out guard);
            if (known ? guard.Newest == admission || admission.IsNewerIncarnationOf(guard.Newest)
                      : guards.Count < DepartureCustodyLimits.MaxGuardedMembers)
                guards[admission.SteamId] = new Guard(admission, true);
        }

        private DepartureCustodyRefusal Gate(ulong member, PeerSessionKey admission)
        {
            if (hostSteamId == 0UL) return DepartureCustodyRefusal.NoHost;
            if (member == 0UL) return DepartureCustodyRefusal.InvalidMember;
            if (member == hostSteamId) return DepartureCustodyRefusal.HostMember;
            if (!admission.IsValid || admission.SteamId != member) return DepartureCustodyRefusal.InvalidActor;
            return DepartureCustodyRefusal.None;
        }

        private static string Describe(DepartedCustody custody) => custody == null
            ? null
            : "[DepartCustody] Froze the custody of " + custody.Admission + ": revision=" + custody.CheckpointRevision +
              " documents=" + (1 + custody.SecondaryJsons.Count) + " bytes=" + custody.TotalBytes + ".";

        private sealed class Guard
        {
            internal readonly PeerSessionKey Newest;
            internal readonly bool Retired;

            internal Guard(PeerSessionKey newest, bool retired)
            {
                Newest = newest;
                Retired = retired;
            }
        }

        private sealed class LiveMember
        {
            internal readonly PeerSessionKey Admission;
            internal ulong NextOrdinal = 1UL;
            internal uint Revision;
            internal ulong CheckpointOrdinal;
            internal string Primary;
            internal string[] Secondary;
            internal long Bytes;

            internal LiveMember(PeerSessionKey admission)
            {
                Admission = admission;
            }

            internal DepartedCustody ToCustody(ulong freezeSequence) => new DepartedCustody(
                Admission, freezeSequence, Revision, CheckpointOrdinal, NextOrdinal - 1UL, Primary,
                Secondary == null ? null : (string[])Secondary.Clone(), Bytes);
        }
    }

    /// <summary>A custody that could not be converted, kept for reporting with the reason.</summary>
    internal sealed class ParkedCustody
    {
        internal ParkedCustody(DepartedCustody custody, string reason)
        {
            Custody = custody;
            Reason = reason;
        }

        internal DepartedCustody Custody { get; }
        internal string Reason { get; }
    }

    /// <summary>
    /// What departed members left, bound to one running game, save and campaign. A custody is never retired
    /// because its player is away: it leaves the pending set only when a later slice parks it with a reason
    /// (it cannot be converted; it is counted, logged and kept for reporting, never dropped silently). Another
    /// game, save or campaign clears everything: the custody belongs to the running game.
    /// <para>
    /// A custody is filed under its incarnation, so a member who left, came back and left again holds two
    /// pending custodies and the older one stays pending. Bounds: 16 pending and 16 parked; a seventeenth
    /// custody is refused (counted and logged) and nothing is evicted. The game and the save are held
    /// weakly, so a finished game is not kept alive.
    /// </para>
    /// </summary>
    internal sealed class DepartedCustodyStore
    {
        private readonly object sync = new object();
        private readonly Action<string> log;
        private readonly Dictionary<PeerSessionKey, DepartedCustody> pending = new Dictionary<PeerSessionKey, DepartedCustody>();
        private readonly List<ParkedCustody> parked = new List<ParkedCustody>();
        private readonly DepartureCustodyCounters refusals = new DepartureCustodyCounters();
        private WeakReference gameRef;
        private WeakReference saveRef;
        private Guid campaignId;
        private bool bound;
        private int bindingEpoch;

        internal DepartedCustodyStore(Action<string> log = null)
        {
            this.log = log;
        }

        internal bool IsBound
        {
            get { lock (sync) return bound; }
        }

        internal int PendingCount
        {
            get { lock (sync) return pending.Count; }
        }

        internal int ParkedCount
        {
            get { lock (sync) return parked.Count; }
        }

        /// <summary>Advances every time the bound identity changes (another identity, or none); a holder of live state tied to the old one drops it.</summary>
        internal int BindingEpoch
        {
            get { lock (sync) return bindingEpoch; }
        }

        internal int RefusalCount(DepartureCustodyRefusal reason)
        {
            lock (sync) return refusals.Get(reason);
        }

        /// <summary>
        /// Binds the store to one running game, save and campaign. True when it is bound to exactly this
        /// identity afterwards. The same identity changes nothing; another game, save or campaign clears
        /// the store first; a missing identity (null, or an empty campaign id) clears it and leaves it unbound.
        /// </summary>
        internal bool Bind(object game, object save, Guid campaign)
        {
            string message = null;
            bool complete = game != null && save != null && campaign != Guid.Empty;
            lock (sync)
            {
                bool same = complete && bound && ReferenceEquals(gameRef.Target, game) &&
                            ReferenceEquals(saveRef.Target, save) && campaignId == campaign;
                if (!same && (bound || complete))
                {
                    int dropped = pending.Count + parked.Count;
                    pending.Clear();
                    parked.Clear();
                    bindingEpoch++;
                    bound = complete;
                    gameRef = complete ? new WeakReference(game) : null;
                    saveRef = complete ? new WeakReference(save) : null;
                    campaignId = complete ? campaign : Guid.Empty;
                    if (dropped > 0)
                        message = "[DepartCustody] The game, save or campaign changed; discarded " + dropped + " custody(ies).";
                }
            }
            DepartureCustodyText.Emit(log, message);
            return complete;
        }

        /// <summary>
        /// Keeps a custody pending. False when the store is not bound, the custody is null, empty or already
        /// stored, or the store is full (nothing is evicted).
        /// </summary>
        internal bool TryAdd(DepartedCustody custody)
        {
            string message = null;
            DepartureCustodyRefusal refusal = DepartureCustodyRefusal.None;
            lock (sync)
            {
                if (custody == null || custody.IsEmpty || pending.ContainsKey(custody.Admission))
                    refusal = DepartureCustodyRefusal.Empty;
                else if (!custody.Admission.IsValid) refusal = DepartureCustodyRefusal.InvalidActor;
                else if (!bound) refusal = DepartureCustodyRefusal.NotBound;
                else if (pending.Count >= DepartureCustodyLimits.MaxDepartedMembers) refusal = DepartureCustodyRefusal.StoreFull;
                if (refusal == DepartureCustodyRefusal.None) pending[custody.Admission] = custody;
                else message = refusals.Count(refusal, "a custody", custody == null ? 0UL : custody.SteamId);
            }
            DepartureCustodyText.Emit(log, message);
            return refusal == DepartureCustodyRefusal.None;
        }

        /// <summary>Every pending custody, oldest freeze first.</summary>
        internal IReadOnlyList<DepartedCustody> CopyPending()
        {
            lock (sync)
            {
                var list = new List<DepartedCustody>(pending.Values);
                list.Sort((a, b) => a.FreezeSequence.CompareTo(b.FreezeSequence));
                return list.AsReadOnly();
            }
        }

        /// <summary>The pending custody of one incarnation.</summary>
        internal bool TryGet(PeerSessionKey admission, out DepartedCustody custody)
        {
            lock (sync) return pending.TryGetValue(admission, out custody);
        }

        /// <summary>The custodies that were parked, oldest first.</summary>
        internal IReadOnlyList<ParkedCustody> CopyParked()
        {
            lock (sync) return parked.ToArray();
        }

        /// <summary>
        /// Parks one pending custody with a short reason: it cannot be converted. It is counted, logged and
        /// kept for reporting. False when the incarnation has none.
        /// </summary>
        internal bool Park(PeerSessionKey admission, string reason)
        {
            string message;
            lock (sync)
            {
                DepartedCustody custody;
                if (!pending.TryGetValue(admission, out custody)) return false;
                pending.Remove(admission);
                string clean = DepartureCustodyText.Sanitize(reason, DepartureCustodyLimits.MaxReasonLength);
                if (clean.Length == 0) clean = "no reason given";
                parked.Add(new ParkedCustody(custody, clean));
                if (parked.Count > DepartureCustodyLimits.MaxParkedCustodies) parked.RemoveAt(0);
                message = "[DepartCustody] Parked the custody of " + admission + ": " + clean + ".";
            }
            DepartureCustodyText.Emit(log, message);
            return true;
        }
    }
}
