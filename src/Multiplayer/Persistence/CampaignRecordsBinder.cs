using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Authenticated identity of one host world carrying campaign records.</summary>
    internal sealed class CampaignRecordsBinding
    {
        internal CampaignRecordsBinding(Guid campaignId, ulong lobbyId, ulong localActorSteamId,
            ulong hostSteamId, ulong epoch, ulong worldGenerationId)
        {
            CampaignId = campaignId;
            LobbyId = lobbyId;
            LocalActorSteamId = localActorSteamId;
            HostSteamId = hostSteamId;
            Epoch = epoch;
            WorldGenerationId = worldGenerationId;
        }

        internal Guid CampaignId { get; }
        internal ulong LobbyId { get; }
        internal ulong LocalActorSteamId { get; }
        internal ulong HostSteamId { get; }
        internal ulong Epoch { get; }
        internal ulong WorldGenerationId { get; }

        internal bool SameWorld(CampaignRecordsBinding other) => other != null &&
            CampaignId == other.CampaignId && LobbyId == other.LobbyId &&
            LocalActorSteamId == other.LocalActorSteamId && HostSteamId == other.HostSteamId &&
            Epoch == other.Epoch && WorldGenerationId == other.WorldGenerationId;

        /// <summary>The same host world: lobby, local actor, host, epoch and world generation. The campaign is ignored.</summary>
        internal bool SameHostWorld(CampaignRecordsBinding other) => other != null &&
            LobbyId == other.LobbyId && LocalActorSteamId == other.LocalActorSteamId &&
            HostSteamId == other.HostSteamId && Epoch == other.Epoch && WorldGenerationId == other.WorldGenerationId;
    }

    /// <summary>
    /// The game-bound reads and writes the host's campaign records need. The untyped glue
    /// (<c>CampaignRecordsRuntime</c>) implements it; every decision is in <see cref="CampaignRecordsBinder"/>.
    /// </summary>
    internal interface ICampaignRecordsHostSource
    {
        /// <summary>The campaign of the host's running game, or false when this process is not the host of one.</summary>
        bool TryReadBinding(out CampaignRecordsBinding binding);

        /// <summary>The records of the campaign's admitted head (an empty set when the head has none).</summary>
        bool TryReadHead(CampaignRecordsBinding binding, out CampaignRecords head, out string failure);

        /// <summary>Bind the current authenticated host world and return its next removal revision.</summary>
        bool TryBindWorldForRecords(CampaignRecordsBinding binding, out ulong nextRemovalRevision);

        bool TryRestoreRemovals(IReadOnlyList<KeyValuePair<string, ulong>> ascendingRevision,
            bool truncated, ulong truncatedBefore);

        bool TryRestoreDeaths(IReadOnlyList<AppliedDeathRecord> keys);

        bool TryRestoreWatermark(int watermark, IReadOnlyList<int> partialDays);

        /// <summary>Legacy callback; loaded pickup receipts are expired and are not restored into the claim book.</summary>
        bool TryRestoreCollectedDrops(IReadOnlyList<string> dropIds);

        /// <summary>Legacy callback; loaded pickup reservations are expired and are not restored as live grants.</summary>
        bool TryRestoreReservedDrops(IReadOnlyList<CampaignDropReceipt> reservations);

        /// <summary>
        /// Legacy callback; loaded partial pickup receipts are expired and are not replayed onto the loaded drops.
        /// </summary>
        bool TryRestorePartialDrops(IReadOnlyList<DropPartialRow> rows);

        /// <summary>True when this binding's restore owners are initialized for a no-publication restore pass.</summary>
        bool TryPrepareRestore(CampaignRecordsBinding binding);

        /// <summary>Appends protective records to the admitted head of the running host's session.</summary>
        ICampaignProtectiveAppender ProtectiveAppender { get; }

        bool TryCopyRemovals(List<KeyValuePair<string, ulong>> into, out bool truncated, out ulong truncatedBefore);

        bool TryCopyDeaths(List<AppliedDeathRecord> into);

        bool TryCopyWatermark(out int watermark, List<int> partialDays);

        /// <summary>True once at least one member is admitted to this session.</summary>
        bool MembersAdmitted { get; }

        /// <summary>True only when an admitted member is already in the host's running world.</summary>
        bool MembersInLiveWorld { get; }

        /// <summary>Sends the host's full world-object snapshot (the existing forced capture). False when it cannot.</summary>
        bool TryForceFullWorldSnapshot();
    }

    /// <summary>A host source that can return the exact persistence cursor for its unpruned protective load cut.</summary>
    internal interface ICampaignProtectiveLoadCutSource
    {
        bool TryReadProtectiveLoadCut(CampaignRecordsBinding binding, out CampaignRecords records,
            out CampaignProtectiveAppendCursor cursor, out string failure);

        bool IsProtectiveLoadCutCurrent(CampaignRecordsBinding binding, CampaignProtectiveAppendCursor cursor);
    }

    /// <summary>
    /// Optional callback-free proof for the exact already-bound host world. A true result is useful only while the
    /// binder has no restore or publication work pending; durable receipt checks remain at their existing boundaries.
    /// </summary>
    internal interface ICampaignRecordsIdleHostSource : ICampaignRecordsHostSource
    {
        bool IsCurrentBindingWithoutStorageRead(CampaignRecordsBinding binding);
    }

    /// <summary>
    /// Binds the host's campaign records to one campaign's session. On the first binding it restores the saved
    /// removals, death verdicts and clock watermark, in that order, before it registers the live source, so a
    /// checkpoint never captures state that was not yet restored. A refused restore is logged and remains
    /// retryable; session binding itself may reset per-session state before a later restore refusal. It never
    /// stops the load. When the saved set has no floor, the host sends a full world-object
    /// snapshot once a member is admitted (the floor rule, save design 3.6 and 5.9 default a).
    /// </summary>
    internal static class CampaignRecordsBinder
    {
        private static readonly object gate = new object();
        private static readonly HashSet<string> noted = new HashSet<string>(StringComparer.Ordinal);
        private static ICampaignRecordsHostSource source;
        private static CampaignRecordsBinding boundBinding;
        private sealed class PendingRestore
        {
            internal ICampaignRecordsHostSource Source;
            internal CampaignRecordsBinding Binding;
            internal CampaignRecords Head;
            internal CampaignProtectiveAppendCursor ProtectiveCursor;
            internal ulong RemovalRevisionBase;
            internal bool Removals, Deaths, Watermark, CollectedDrops, PartialDrops, Reservations;
        }
        private static PendingRestore pendingRestore;
        private static bool fullSnapshotPending;
        // True when boundBinding is an in-memory ledger of a world with no campaign store (TryBindSessionOnly).
        private static bool sessionOnly;
        private static bool tickInProgress;

        /// <summary>Receives one line per event; the glue points it at the mod log.</summary>
        internal static Action<string> Log = message => { };

        internal static void SetSource(ICampaignRecordsHostSource host)
        {
            lock (gate)
            {
                if (!ReferenceEquals(source, host)) pendingRestore = null;
                source = host;
            }
        }

        /// <summary>Called during typed pre-game warmup and retried from CraftSync.ShouldUpdate.</summary>
        internal static void Tick()
        {
            ICampaignRecordsHostSource read;
            lock (gate)
            {
                if (tickInProgress) return;
                tickInProgress = true;
                read = source;
            }
            try
            {
                if (read == null || TrySkipIdleTick(read)) return;
                CampaignRecordsBinding binding;
                try
                {
                    if (!read.TryReadBinding(out binding) || binding == null || binding.CampaignId == Guid.Empty ||
                        binding.LobbyId == 0UL || binding.LocalActorSteamId == 0UL ||
                        binding.HostSteamId == 0UL || binding.LocalActorSteamId != binding.HostSteamId ||
                        binding.Epoch == 0UL || binding.WorldGenerationId == 0UL) return;
                }
                catch (Exception)
                {
                    NoteOnce("binding", "the host binding could not be read; the records binding is kept as it was");
                    return;
                }
                lock (gate)
                {
                    if (!ReferenceEquals(source, read)) return;
                    // A world with no campaign store keeps its in-memory ledger. Its slot may still name a campaign (a new
                    // game's H2 slot), but there is nothing to restore, and the live-world guard below would retire a
                    // ledger that members already depend on. Any other world retires it through the paths below.
                    if (sessionOnly && boundBinding != null && boundBinding.SameHostWorld(binding) &&
                        CampaignProtectiveRecords.IsBound) return;
                    if (boundBinding != null && boundBinding.SameWorld(binding))
                    {
                        TryForceSnapshot(read);
                        return;
                    }
                    if (read.MembersInLiveWorld)
                    {
                        // Drop a previous world's live-record reader before refusing the new world. Never let a same-
                        // campaign re-entry reuse stale source state, or restore over objects a remote peer already holds.
                        RetirePreviousBinding(binding);
                        if (pendingRestore != null && !pendingRestore.Binding.SameWorld(binding))
                            pendingRestore = null;
                        NoteOnce("live:" + binding.CampaignId + ":" + binding.Epoch + ":" + binding.WorldGenerationId,
                            "the campaign records were not restored: a member is already in the live world (campaign " +
                            binding.CampaignId + "); the host keeps its own state");
                        return;
                    }
                    RetirePreviousBinding(binding);
                    RestoreAndBind(read, binding);
                }
            }
            finally
            {
                lock (gate) tickInProgress = false;
            }
        }

        private static bool TrySkipIdleTick(ICampaignRecordsHostSource read)
        {
            if (!(read is ICampaignRecordsIdleHostSource idleSource)) return false;
            CampaignRecordsBinding current;
            lock (gate)
            {
                if (!ReferenceEquals(source, read) || sessionOnly || boundBinding == null ||
                    pendingRestore != null || fullSnapshotPending || !CampaignProtectiveRecords.IsBound ||
                    !CampaignRecordsTipSource.IsRegistered) return false;
                current = boundBinding;
            }

            bool isCurrent;
            try { isCurrent = idleSource.IsCurrentBindingWithoutStorageRead(current); }
            catch (Exception) { return false; }
            if (!isCurrent) return false;

            lock (gate)
                return ReferenceEquals(source, read) && tickInProgress && !sessionOnly &&
                    ReferenceEquals(boundBinding, current) && pendingRestore == null && !fullSnapshotPending &&
                    CampaignProtectiveRecords.IsBound && CampaignRecordsTipSource.IsRegistered;
        }

        internal static bool IsBoundTo(CampaignRecordsBinding binding)
        {
            lock (gate)
                return !sessionOnly && binding != null && boundBinding != null && boundBinding.SameWorld(binding);
        }

        /// <summary>
        /// Binds an in-memory protective ledger for this exact host world, for a world that has no campaign store: a
        /// typed new game whose fresh host registered no head, and a raw legacy save. Nothing is read, restored or
        /// written to disk, no tip source is registered and no snapshot is forced; the ledger exists so that the host's
        /// pickups, part moves and members' placements get the same verdicts as on a typed world, for this session only.
        /// The same world again keeps its ledger. Any other binding, typed or in-memory, is retired first, so the
        /// previous world's rows and tip source never answer for this one. A durable binding of the same world is never
        /// replaced by memory. <paramref name="hostWorld"/> names the world (its campaign is ignored);
        /// <paramref name="isWorldCurrent"/> tells the ledger's appender whether that world is still the current one.
        /// </summary>
        internal static bool TryBindSessionOnly(CampaignRecordsBinding hostWorld, Func<bool> isWorldCurrent)
        {
            if (hostWorld == null || isWorldCurrent == null || hostWorld.LobbyId == 0UL ||
                hostWorld.LocalActorSteamId == 0UL || hostWorld.HostSteamId == 0UL ||
                hostWorld.LocalActorSteamId != hostWorld.HostSteamId || hostWorld.Epoch == 0UL ||
                hostWorld.WorldGenerationId == 0UL) return false;
            lock (gate)
            {
                // A bound ledger of this very world stays: the in-memory one is already what is asked for, and a
                // durable one is never replaced by memory.
                if (boundBinding != null && boundBinding.SameHostWorld(hostWorld) && CampaignProtectiveRecords.IsBound)
                    return sessionOnly;
                RetirePreviousBinding(hostWorld);
                pendingRestore = null;
                Guid campaign = Guid.NewGuid();
                var appender = new CampaignSessionProtectiveAppender(CampaignRecords.Empty(campaign), isWorldCurrent);
                if (!CampaignProtectiveRecords.Bind(appender.Records, appender, null)) return false;
                boundBinding = new CampaignRecordsBinding(campaign, hostWorld.LobbyId, hostWorld.LocalActorSteamId,
                    hostWorld.HostSteamId, hostWorld.Epoch, hostWorld.WorldGenerationId);
                sessionOnly = true;
                fullSnapshotPending = false;
                NoteOnce("session-only:" + hostWorld.LobbyId + ":" + hostWorld.Epoch + ":" + hostWorld.WorldGenerationId,
                    "this world has no campaign store; protective records are kept for this session only");
                return true;
            }
        }

        private static void RetirePreviousBinding(CampaignRecordsBinding current)
        {
            if (boundBinding == null || boundBinding.SameWorld(current)) return;
            CampaignRecordsTipSource.Register(null);
            CampaignProtectiveRecords.Unbind();
            boundBinding = null;
            sessionOnly = false;
            fullSnapshotPending = false;
        }

        private static void RestoreAndBind(ICampaignRecordsHostSource read, CampaignRecordsBinding binding)
        {
            PendingRestore restore = pendingRestore;
            if (restore == null || !ReferenceEquals(restore.Source, read) || !restore.Binding.SameWorld(binding))
            {
                CampaignRecords head;
                CampaignProtectiveAppendCursor protectiveCursor = null;
                string failure;
                try
                {
                    bool readHead = read is ICampaignProtectiveLoadCutSource cutSource
                        ? cutSource.TryReadProtectiveLoadCut(binding, out head, out protectiveCursor, out failure)
                        : read.TryReadHead(binding, out head, out failure);
                    if (!readHead || head == null)
                    {
                        NoteOnce("head:" + failure, "the campaign head's records could not be read (" + failure +
                            "); it is tried again, and nothing is recorded meanwhile");
                        return;
                    }
                }
                catch (Exception)
                {
                    NoteOnce("head:throw", "the campaign head's records could not be read; it is tried again");
                    return;
                }
                restore = new PendingRestore
                {
                    Source = read,
                    Binding = binding,
                    Head = head,
                    ProtectiveCursor = protectiveCursor
                };
                pendingRestore = restore;
            }

            // Prepare every state owner before changing any ledger. This pass is read-only with respect to publication;
            // the runtime supplies fresh lifecycle/session context while replication remains gated.
            if (!TryRestore(() => read.TryPrepareRestore(binding)))
            {
                NoteOnce("prepare:" + binding.CampaignId + ":" + binding.Epoch + ":" + binding.WorldGenerationId,
                    "the campaign-record ledgers were not ready for a no-publication restore; it is tried again");
                return;
            }
            // WGO sequence/session binding resets the old world's counters. Read the head first, then bind the exact
            // current host world before restoring any session-scoped ledger. Repeated calls for this binding are stable.
            if (restore.RemovalRevisionBase == 0UL)
            {
                if (!read.TryBindWorldForRecords(binding, out ulong nextRemovalRevision) ||
                    nextRemovalRevision == 0UL || nextRemovalRevision > uint.MaxValue)
                {
                    NoteOnce("world:" + binding.CampaignId + ":" + binding.Epoch + ":" + binding.WorldGenerationId,
                        "the authenticated host world was not ready for campaign-record restoration; it is tried again");
                    return;
                }
                restore.RemovalRevisionBase = nextRemovalRevision;
            }

            // 1. Removals, re-stamped to this session's base, oldest first.
            List<KeyValuePair<string, ulong>> removals = new List<KeyValuePair<string, ulong>>();
            bool truncated = false;
            ulong mark = 0UL;
            if (!CampaignRecordsRestore.TryPlanRemovals(restore.Head, restore.RemovalRevisionBase,
                    out List<KeyValuePair<string, ulong>> plannedRemovals, out truncated, out mark))
            {
                NoteOnce("removals:plan", "the saved removals could not be re-stamped; restoration is retried");
                return;
            }
            removals = plannedRemovals;
            if (!restore.Removals)
            {
                if ((removals.Count > 0 || truncated) && !TryRestore(() => read.TryRestoreRemovals(removals, truncated, mark)))
                {
                    NoteOnce("removals", "the saved removals were refused by the removal ledger; restoration is retried");
                    return;
                }
                restore.Removals = true;
            }

            // 2. Death verdicts: a penalty already applied stays applied once.
            List<AppliedDeathRecord> keys = null;
            if (!CampaignRecordsRestore.TryPlanDeaths(restore.Head, out keys))
            {
                NoteOnce("deaths:plan", "the saved death verdicts could not be planned; restoration is retried");
                return;
            }
            if (!restore.Deaths)
            {
                if (keys.Count > 0 && !TryRestore(() => read.TryRestoreDeaths(keys)))
                {
                    NoteOnce("deaths", "the saved death verdicts were refused by the death ledger; restoration is retried");
                    return;
                }
                restore.Deaths = true;
            }

            // 3. The applied-day watermark and its partial days.
            int watermark = 0;
            List<int> partial = new List<int>();
            if (!CampaignRecordsRestore.TryPlanWatermark(restore.Head, out watermark, out partial))
            {
                NoteOnce("watermark:plan", "the saved clock watermark could not be planned; restoration is retried");
                return;
            }
            if (!restore.Watermark)
            {
                if ((watermark > 0 || partial.Count > 0) && !TryRestore(() => read.TryRestoreWatermark(watermark, partial)))
                {
                    NoteOnce("watermark", "the saved clock watermark was refused; restoration is retried");
                    return;
                }
                restore.Watermark = true;
            }

            // 4. A drop receipt names the prior runtime lifetime: drop identity counters reset on load, and a save may
            // have rolled back the inventory/drop effect after the receipt append. Q1/A4 chooses the safe retry behavior:
            // forget saved collected, reserved and partial pickup rows, accepting a rare duplicate after a crash. The
            // exact receipt snapshot is carried into the new binding so a later append can reuse its drop key without
            // changing the campaign revision. Never restore a Collected tombstone, Reserved offer or partial reduction
            // onto the newly loaded world.
            restore.CollectedDrops = true;
            restore.PartialDrops = true;
            restore.Reservations = true;

            // The protective writer gate is the last state change before publication. A partial restore never opens it.
            if (read is ICampaignProtectiveLoadCutSource loadCutSource &&
                !loadCutSource.IsProtectiveLoadCutCurrent(binding, restore.ProtectiveCursor))
            {
                pendingRestore = null;
                NoteOnce("protective-cut:" + binding.CampaignId + ":" + binding.Epoch + ":" + binding.WorldGenerationId,
                    "the admitted head changed during restore; the protective records are reread before binding");
                return;
            }
            if (!CampaignProtectiveRecords.Bind(restore.Head, read.ProtectiveAppender, restore.ProtectiveCursor))
            {
                NoteOnce("protective", "the protective records could not be bound; restoration is retried");
                return;
            }

            // 5. The live source, registered last, so the next checkpoint carries what this session holds.
            boundBinding = binding;
            sessionOnly = false;
            pendingRestore = null;
            fullSnapshotPending = CampaignRecordsRestore.RequiresFullWorldSnapshot(restore.Head);
            CampaignRecordsTipSource.Register(id => id == binding.CampaignId ? Gather(read, binding.CampaignId) : null);
            Emit("campaign records bound (campaign " + binding.CampaignId + ", floor " + restore.Head.Floor + ", " +
                removals.Count + " removal(s), " + (keys == null ? 0 : keys.Count) + " death verdict(s), watermark " +
                watermark + ")");
            TryForceSnapshot(read);
        }

        // The full snapshot waits for the first admitted member, because members are the ones that need it.
        private static void TryForceSnapshot(ICampaignRecordsHostSource read)
        {
            if (!fullSnapshotPending || !read.MembersAdmitted) return;
            if (read.TryForceFullWorldSnapshot())
            {
                fullSnapshotPending = false;
                Emit("full world snapshot sent to members (the saved records have no floor)");
            }
            else NoteOnce("snapshot", "the full world snapshot for a save without a records floor could not be sent");
        }

        private static CampaignRecords Gather(ICampaignRecordsHostSource read, Guid campaign)
        {
            try
            {
                var removals = new List<KeyValuePair<string, ulong>>();
                if (!read.TryCopyRemovals(removals, out bool truncated, out ulong mark)) return null;
                var deaths = new List<AppliedDeathRecord>();
                if (!read.TryCopyDeaths(deaths)) return null;
                var days = new List<int>();
                if (!read.TryCopyWatermark(out int watermark, days)) return null;
                return CampaignRecordsLiveSnapshot.TryBuild(campaign, removals, truncated, mark, deaths, watermark, days,
                    out CampaignRecords records, out _) ? records : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool TryRestore(Func<bool> restore)
        {
            try
            {
                return restore();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void NoteOnce(string key, string message)
        {
            bool first;
            lock (gate) first = noted.Add(key);
            if (first) Emit(message);
        }

        private static void Emit(string message)
        {
            Action<string> sink = Log;
            if (sink != null) sink("[CampaignRecords] " + message);
        }
    }
}
