using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum WorkerBaselineApplyResult { Rejected, Applied, Stale }

    /// <summary>
    /// Host-authored registry projection. Complete detached snapshots replace
    /// client registry state; they do not establish custody of worker items.
    /// </summary>
    public class WorkerSync : SyncBehaviour
    {
        public static WorkerSync Instance => GetInstance<WorkerSync>();
        private const float SnapshotIntervalSeconds = 10f;
        private const float RetryIntervalSeconds = 1f;
        private const BindingFlags Fields =
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private static readonly FieldInfo WorkersField = typeof(SavedWorkersList).GetField("_workers", Fields);
        private static readonly FieldInfo LastUniqueIdField = typeof(SavedWorkersList).GetField("last_unique_id", Fields);
        private static readonly FieldInfo ForceKField = typeof(Worker).GetField("_force_worker_k", Fields);
        private static readonly FieldInfo ForcedKField = typeof(Worker).GetField("_forced_worker_k", Fields);
        private static readonly FieldInfo WgoUniqueIdField = typeof(Worker).GetField("_wgo_unique_id", Fields);

        // Unlike SyncBehaviour's transport cursor, these survive generic
        // disable/enable within the same independently verified application epoch.
        private ActorOperationSessionBinding sequenceBinding;
        private ulong lastSentSequence;
        private ulong lastAppliedSequence;
        private bool registryDirty;
        private bool sendingRegistry;
        private bool applyingRegistry;
        private float nextSnapshotAt;
        private float retryNotBefore;
        private float nextWarningAt;

        protected override string LogPrefix => "[WorkerSync]";

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance == null) return;
            SteamP2PManager.Instance.OnWorkerSyncReceived -= OnWorkerSyncReceived;
            SteamP2PManager.Instance.OnWorkerSyncReceived += OnWorkerSyncReceived;
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
                SteamP2PManager.Instance.OnWorkerSyncReceived -= OnWorkerSyncReceived;
        }

        protected override void OnSyncEnabled()
        {
            registryDirty = true;
            nextSnapshotAt = 0f;
            retryNotBefore = 0f;
        }

        protected override void OnSyncDisabled()
        {
            registryDirty = false;
            // Do not erase the application binding or either accepted cursor.
        }

        // CreateNewWorker's postfix runs before some vanilla producers finish
        // ForcingWorkerK/UpdateWorkerLevel. Capture only after that call stack.
        internal void SendWorkerRegistrySync()
        {
            if (IsSyncEnabled && IsOnline && IsHost)
                registryDirty = true;
        }

        internal void SendWorkerCreated(Worker worker)
        {
            if (worker != null)
                SendWorkerRegistrySync();
        }

        internal void SendWorkerRemoved(long workerUniqueId)
        {
            if (workerUniqueId > 0)
                SendWorkerRegistrySync();
        }

        private void LateUpdate()
        {
            long __hotSection = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!IsSyncEnabled || !IsOnline || !IsHost || !MainGame.game_started ||
                    sendingRegistry || GlobalRemoteApplyActive)
                    return;
                float now = Time.realtimeSinceStartup;
                if (now < retryNotBefore || (!registryDirty && now < nextSnapshotAt))
                    return;
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return;
                // A dirty producer notification bypasses the regular refresh delay;
                // failed attempts are throttled and periodically retried as a whole.
                registryDirty = false;
                retryNotBefore = now + RetryIntervalSeconds;
                nextSnapshotAt = now;
                sendingRegistry = true;
                try
                {
                    if (!TryGetSession(ActorOperationSessionRole.Host, out ActorOperationSessionBinding binding) ||
                        !HaveRegistryFields())
                        return;
                    GameSave save = MainGame.me?.save;
                    if (!CampaignSaveFieldBoundary.EnsureCoverage(save)) return;
                    EnsureSequenceBinding(binding);
                    SavedWorkersList baseline = save?.workers;
                    if (baseline == null || lastSentSequence == ulong.MaxValue)
                        return;
                    if (!RegistryCapture.TryCreate(baseline, out var capture) || !capture.HasKnownDefinitions() ||
                        !WorkerRegistryCodec.TryEncode(
                            binding.LobbyId, binding.HostSteamId, binding.Epoch,
                            lastSentSequence + 1, capture.LastId, capture.Entries, out byte[] payload))
                    {
                        Warn("Refused an invalid or oversized worker registry; no partial snapshot was sent.");
                        return;
                    }
                    if (!IsCurrentSession(binding) || !capture.HasSameDefinitions() || !ReferenceEquals(MainGame.me?.save, save) ||
                        !ReferenceEquals(save.workers, baseline) || !SameSession(sequenceBinding, binding) ||
                        !capture.IsStillCurrent() || !IsPassiveSessionBound(binding) ||
                        !WorkerRegistryCodec.EnsureWireFieldCoverage())
                        return;
                    // Reserve before transport callbacks. Even a failed broadcast
                    // cannot reuse this sequence for different bytes.
                    lastSentSequence++;
                    if (SteamP2PManager.Instance?.BroadcastWorkerSync(payload) == true)
                    {
                        nextSnapshotAt = now + SnapshotIntervalSeconds;
                        retryNotBefore = 0f;
                    }
                }
                catch (Exception ex)
                {
                    Warn("Could not capture the complete worker registry: " + ex.Message);
                }
                finally
                {
                    sendingRegistry = false;
                }
            
            }
            finally { GraveyardKeeperCoop.Utils.FrameProfiler.EndSection("Hot.WorkerSync", __hotSection); }
        }

        /// <summary>Detached whole registry offer; the caller owns targeted delivery and exact retries.</summary>
        internal bool TryCaptureReceiverBaseline(Func<bool> isStillReady, out byte[] payload)
        {
            payload = null;
            if (isStillReady == null || !IsStateReceiverReady || !IsOnline || !IsHost ||
                !MainGame.game_started || sendingRegistry || GlobalRemoteApplyActive ||
                !WorkerRegistryCodec.EnsureWireFieldCoverage() || !HaveRegistryFields()) return false;
            var target = new ReceiverBaselineTarget();
            sendingRegistry = true;
            try
            {
                if (!target.IsStillBound(this) || !RegistryCapture.TryCreate(target.Registry, out var capture)) return false;
                if (!TryGetSession(ActorOperationSessionRole.Host, out var binding)) return false;
                EnsureSequenceBinding(binding);
                if (!target.IsStillBound(this) || lastSentSequence == ulong.MaxValue ||
                    !capture.IsStillCurrent() || !capture.HasKnownDefinitions() ||
                    !WorkerRegistryCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        lastSentSequence + 1, capture.LastId, capture.Entries, out var candidate) ||
                    !IsCurrentSession(binding) || !isStillReady() || !capture.HasSameDefinitions() || !target.IsStillBound(this) ||
                    !SameSession(sequenceBinding, binding) || !IsPassiveSessionBound(binding) ||
                    !capture.IsStillCurrent() || !WorkerRegistryCodec.EnsureWireFieldCoverage()) return false;
                // Reserve before handing the immutable bytes to any queue. A
                // recapture must use a fresh global sequence even if sending fails.
                lastSentSequence++;
                payload = candidate;
                return true;
            }
            catch (Exception ex) { Warn("Could not capture receiver worker baseline: " + ex.Message); return false; }
            finally { sendingRegistry = false; }
        }

        // Also used by the outer worker-specific transport handler, before its
        // declared payload length can allocate a byte array.
        internal bool CanReceiveFrom(CSteamID senderID)
        {
            return TryGetAuthorizedSender(senderID, out ActorOperationSessionBinding _);
        }

        private bool TryGetAuthorizedSender(
            CSteamID senderID, out ActorOperationSessionBinding binding)
        {
            binding = null;
            return IsSyncEnabled && IsOnline && !IsHost &&
                TryGetSession(ActorOperationSessionRole.Client, out binding) &&
                senderID.m_SteamID == binding.HostSteamId && IsCurrentLobbyMember(senderID);
        }

        private void OnWorkerSyncReceived(CSteamID senderID, byte[] payload)
            => ApplyRegistry(senderID, payload, null);

        internal WorkerBaselineApplyResult TryApplyReceiverBaseline(
            CSteamID sender, byte[] payload, Func<bool> isStillReady) =>
            isStillReady == null ? WorkerBaselineApplyResult.Rejected : ApplyRegistry(sender, payload, isStillReady);

        private WorkerBaselineApplyResult ApplyRegistry(CSteamID senderID, byte[] payload, Func<bool> isStillReady)
        {
            if (applyingRegistry) return WorkerBaselineApplyResult.Rejected;
            var target = isStillReady == null ? null : new ReceiverBaselineTarget();
            applyingRegistry = true;
            try
            {
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                RegistryCapture original = null;
                if (target != null && (!HaveRegistryFields() || !target.IsStillBound(this) ||
                    !RegistryCapture.TryCreate(target.Registry, out original))) return WorkerBaselineApplyResult.Rejected;
                if (!TryGetAuthorizedSender(senderID, out var binding) ||
                    (target != null && (!target.IsStillBound(this) || !original.IsStillCurrent()))) return WorkerBaselineApplyResult.Rejected;
                if (!WorkerRegistryCodec.TryDecode(
                        payload, binding.LobbyId, binding.HostSteamId, binding.Epoch,
                        out WorkerRegistrySnapshot snapshot) || !HaveRegistryFields())
                    return WorkerBaselineApplyResult.Rejected;
                GameSave save = MainGame.me?.save;
                if (!CampaignSaveFieldBoundary.EnsureCoverage(save)) return WorkerBaselineApplyResult.Rejected;
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                EnsureSequenceBinding(binding);
                SavedWorkersList baseline = save?.workers;
                if (baseline == null || (original == null && !RegistryCapture.TryCreate(baseline, out original)))
                    return WorkerBaselineApplyResult.Rejected;
                if (snapshot.Sequence <= lastAppliedSequence)
                {
                    if (target == null || !isStillReady() || !target.IsStillBound(this) ||
                        !SameSession(sequenceBinding, binding) || !IsPassiveSessionBound(binding) ||
                        !original.IsStillCurrent() || !WorkerRegistryCodec.EnsureWireFieldCoverage())
                        return WorkerBaselineApplyResult.Rejected;
                    return WorkerBaselineApplyResult.Stale;
                }
                if (!PreservesExistingWorkers(baseline, snapshot))
                {
                    Warn("Worker registry diverged from the host; retained local worker references pending reconciliation.");
                    return WorkerBaselineApplyResult.Rejected;
                }

                // Only detached plain objects are touched during preparation.
                // Never use Worker(wgo, uid), worker_wgo, or UpdateWorkerLevel:
                // those paths can load/mutate WGOs and their inventories.
                var replacement = new SavedWorkersList();
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                var workers = new List<Worker>(snapshot.Count);
                GameBalance balance = GameBalance.me;
                if (balance == null || !WorkerRegistryCodec.EnsureWireFieldCoverage())
                    return WorkerBaselineApplyResult.Rejected;
                for (int i = 0; i < snapshot.Count; i++)
                {
                    WorkerRegistryEntry entry = snapshot.GetEntry(i);
                    WorkerDefinition definition = balance.GetData<WorkerDefinition>(entry.Id);
                    if (definition == null || !ReferenceEquals(balance, GameBalance.me) ||
                        !WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                    var worker = new Worker();
                    if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                    worker.id = entry.Id;
                    worker.worker_unique_id = entry.WorkerUniqueId;
                    worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);
                    if (!WorkerRegistryCodec.EnsureWireFieldCoverage()) return WorkerBaselineApplyResult.Rejected;
                    WgoUniqueIdField.SetValue(worker, entry.WgoUniqueId);
                    workers.Add(worker);
                }
                WorkersField.SetValue(replacement, workers);
                LastUniqueIdField.SetValue(replacement, snapshot.LastUniqueId);
                if (!RegistryCapture.TryCreate(replacement, out var prepared) || !prepared.MatchesSnapshot(snapshot))
                    return WorkerBaselineApplyResult.Rejected;

                // Native definition/constructor callbacks may have replaced the
                // save, registry, account, or lobby while materializing.
                if (!TryGetAuthorizedSender(senderID, out ActorOperationSessionBinding current) ||
                    !SameSession(current, binding) || !SameSession(sequenceBinding, binding) ||
                    !ReferenceEquals(MainGame.me?.save, save) ||
                    !ReferenceEquals(save.workers, baseline) ||
                    snapshot.Sequence <= lastAppliedSequence)
                    return WorkerBaselineApplyResult.Rejected;
                if (!PreservesExistingWorkers(baseline, snapshot))
                {
                    Warn("Worker identities changed during snapshot preparation; retained the current registry.");
                    return WorkerBaselineApplyResult.Rejected;
                }
                // Definition/constructor/ForcingWorkerK callbacks and the final
                // caller proof are all finished before these passive exact checks.
                if ((target != null && !isStillReady()) || !ReferenceEquals(balance, GameBalance.me) ||
                    (target != null && !target.IsStillBound(this)) ||
                    !SameSession(sequenceBinding, binding) || !IsPassiveSessionBound(binding) ||
                    !ReferenceEquals(MainGame.me?.save, save) || !ReferenceEquals(save.workers, baseline) ||
                    !CampaignSaveFieldBoundary.EnsureCoverage(save) ||
                    !original.IsStillCurrent() || !prepared.IsStillCurrent() ||
                    snapshot.Sequence <= lastAppliedSequence || !WorkerRegistryCodec.EnsureWireFieldCoverage())
                    return WorkerBaselineApplyResult.Rejected;
                save.workers = replacement;
                lastAppliedSequence = snapshot.Sequence;
                // The join lane: only the baseline of a join queues the host's join states, once. The periodic snapshot never does.
                if (target != null)
                    ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);
                return WorkerBaselineApplyResult.Applied;
            }
            catch (Exception ex)
            {
                Warn("Rejected worker registry without publishing partial state: " + ex.Message);
                return WorkerBaselineApplyResult.Rejected;
            }
            finally
            {
                applyingRegistry = false;
            }
        }

        private sealed class ReceiverBaselineTarget
        {
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save = MainGame.me?.save;
            private readonly WorldGameObject player = MainGame.me?.player;
            private readonly Item data = MainGame.me?.player?.data;
            private readonly GameLogics logics = MainGame.me?.save?.game_logics;
            private readonly SteamP2PManager transport = SteamP2PManager.Instance;
            private readonly SteamLobbyManager lobby = SteamLobbyManager.Instance;
            public readonly SavedWorkersList Registry = MainGame.me?.save?.workers;

            public bool IsStillBound(WorkerSync sync) =>
                ReferenceEquals(Instance, sync) && sync.IsStateReceiverReady && sync.IsOnline &&
                MainGame.game_started && game != null && CampaignSaveFieldBoundary.EnsureCoverage(save) && player != null && data != null &&
                logics != null && Registry != null && transport != null && lobby != null &&
                ReferenceEquals(MainGame.me, game) && ReferenceEquals(game.save, save) &&
                ReferenceEquals(game.player, player) && ReferenceEquals(player.data, data) &&
                ReferenceEquals(save.game_logics, logics) && ReferenceEquals(save.workers, Registry) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) && ReferenceEquals(SteamLobbyManager.Instance, lobby);
        }

        // Freeze every source object and raw field before the first definition
        // lookup. Entry normalization (inactive ForcedK becomes zero) must not
        // hide a same-count mutation of the actual native registry during capture.
        internal sealed class RegistryCapture
        {
            private SavedWorkersList registry;
            private List<Worker> source;
            private Worker[] workers;
            private float[] rawForcedK;
            private GameBalance definitions;
            public long LastId { get; private set; }
            public List<WorkerRegistryEntry> Entries { get; private set; }

            public static bool TryCreate(SavedWorkersList registry, out RegistryCapture capture)
            {
                capture = null;
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage() || registry == null ||
                    !DlcWorkerRecordStateBoundary.TryValidateWorkers(registry, out _)) return false;
                var source = WorkersField.GetValue(registry) as List<Worker>;
                if (source == null || source.Count > WorkerRegistryCodec.MaxWorkers) return false;
                var candidate = new RegistryCapture
                {
                    registry = registry, source = source, workers = source.ToArray(),
                    rawForcedK = new float[source.Count], LastId = (long)LastUniqueIdField.GetValue(registry),
                    Entries = new List<WorkerRegistryEntry>(source.Count)
                };
                for (int i = 0; i < candidate.workers.Length; i++)
                {
                    Worker worker = candidate.workers[i];
                    if (worker == null) return false;
                    candidate.rawForcedK[i] = GetWorkerForcedK(worker);
                    long wgoUniqueId = GetWorkerWgoUniqueId(worker);
                    bool joinKnown = TryReadJoinState(wgoUniqueId, out bool active, out long linkedBench);
                    candidate.Entries.Add(new WorkerRegistryEntry(worker.id, worker.worker_unique_id,
                        GetWorkerForceK(worker), candidate.rawForcedK[i], wgoUniqueId, joinKnown, active, linkedBench));
                }
                if (!candidate.IsStillCurrent() || !WorkerRegistryCodec.EnsureWireFieldCoverage()) return false;
                capture = candidate;
                return true;
            }

            public bool HasKnownDefinitions()
            {
                definitions = GameBalance.me;
                if (definitions == null || !WorkerRegistryCodec.EnsureWireFieldCoverage()) return false;
                foreach (WorkerRegistryEntry entry in Entries)
                    if (string.IsNullOrEmpty(entry.Id) || definitions.GetData<WorkerDefinition>(entry.Id) == null ||
                        !WorkerRegistryCodec.EnsureWireFieldCoverage() || !HasSameDefinitions() || !IsStillCurrent()) return false;
                return HasSameDefinitions() && IsStillCurrent() && WorkerRegistryCodec.EnsureWireFieldCoverage();
            }

            public bool HasSameDefinitions() => definitions != null && ReferenceEquals(definitions, GameBalance.me);

            public bool IsStillCurrent()
            {
                if (!WorkerRegistryCodec.EnsureWireFieldCoverage() ||
                    !DlcWorkerRecordStateBoundary.TryValidateWorkers(registry, out _) ||
                    !ReferenceEquals(WorkersField.GetValue(registry), source) || source.Count != workers.Length ||
                    (long)LastUniqueIdField.GetValue(registry) != LastId) return false;
                for (int i = 0; i < workers.Length; i++)
                {
                    Worker worker = workers[i];
                    WorkerRegistryEntry entry = Entries[i];
                    if (!ReferenceEquals(source[i], worker) || !string.Equals(worker.id, entry.Id, StringComparison.Ordinal) ||
                        worker.worker_unique_id != entry.WorkerUniqueId || GetWorkerForceK(worker) != entry.ForceK ||
                        !SameFloat(GetWorkerForcedK(worker), rawForcedK[i]) || GetWorkerWgoUniqueId(worker) != entry.WgoUniqueId ||
                        !SameJoinState(entry, worker))
                        return false;
                }
                return WorkerRegistryCodec.EnsureWireFieldCoverage();
            }

            public bool MatchesSnapshot(WorkerRegistrySnapshot snapshot)
            {
                if (snapshot == null || snapshot.LastUniqueId != LastId || snapshot.Count != Entries.Count) return false;
                for (int i = 0; i < Entries.Count; i++)
                {
                    WorkerRegistryEntry actual = Entries[i], expected = snapshot.GetEntry(i);
                    if (!string.Equals(actual.Id, expected.Id, StringComparison.Ordinal) ||
                        actual.WorkerUniqueId != expected.WorkerUniqueId || actual.ForceK != expected.ForceK ||
                        !SameFloat(rawForcedK[i], expected.ForcedK) || actual.WgoUniqueId != expected.WgoUniqueId) return false;
                }
                return true;
            }

            private static bool SameFloat(float a, float b) =>
                BitConverter.ToInt32(BitConverter.GetBytes(a), 0) == BitConverter.ToInt32(BitConverter.GetBytes(b), 0);

            /// <summary>True when the entry's join state is what the worker's object reads now (slice f-zombie-z4a).</summary>
            private static bool SameJoinState(WorkerRegistryEntry entry, Worker worker)
            {
                bool known = TryReadJoinState(GetWorkerWgoUniqueId(worker), out bool active, out long linkedBench);
                return known == entry.JoinStateKnown && active == entry.Active &&
                    linkedBench == entry.LinkedWorkbenchUniqueId;
            }
        }

        /// <summary>
        /// The worker object's root active flag and its linked workbench on this copy, read by its WGO unique ID (slice
        /// f-zombie-z4a). False when the object does not resolve, so the entry carries no join state. Nothing is loaded or changed:
        /// the lookup is the world's own, and the object's flag and link are only read.
        /// </summary>
        private static bool TryReadJoinState(long wgoUniqueId, out bool active, out long linkedWorkbenchUniqueId)
        {
            active = false;
            linkedWorkbenchUniqueId = 0L;
            if (wgoUniqueId <= 0L)
                return false;
            WorldGameObject wgo = WorldMap.GetWorldGameObjectByUniqueId(wgoUniqueId, false);
            if (wgo == null || wgo.gameObject == null)
                return false;
            active = wgo.gameObject.activeSelf;
            WorldGameObject bench = wgo.linked_workbench;
            linkedWorkbenchUniqueId = bench == null ? 0L : bench.unique_id;
            return true;
        }

        /// <summary>
        /// Callback-free evidence retaining the exact worker registry roots,
        /// contents, allocator and sorted worker ids that resolved under a
        /// campaign head. Callers keep it through their final callback-capable
        /// reads and check it immediately before recording custody.
        /// </summary>
        internal sealed class CampaignWorkerRegistryEvidence
        {
            private readonly MainGame main;
            private readonly GameSave save;
            private readonly SavedWorkersList registry;
            private readonly RegistryCapture capture;
            private readonly Guid campaignId;
            private readonly long[] workerIds;

            private CampaignWorkerRegistryEvidence(MainGame main, GameSave save,
                SavedWorkersList registry, RegistryCapture capture, Guid campaignId,
                long[] workerIds)
            {
                this.main = main;
                this.save = save;
                this.registry = registry;
                this.capture = capture;
                this.campaignId = campaignId;
                this.workerIds = (long[])workerIds.Clone();
            }

            internal bool IsCurrentFor(Guid expectedCampaignId, long[] expectedWorkerIds)
            {
                if (expectedCampaignId != campaignId ||
                    !TryCopyWorkerClaims(expectedWorkerIds,
                        out long[] expected, out _) ||
                    expected.Length != workerIds.Length)
                    return false;
                for (int i = 0; i < workerIds.Length; i++)
                    if (workerIds[i] != expected[i]) return false;
                return IsWorkerRegistryCaptureCurrent(main, save, registry, capture);
            }

            internal static CampaignWorkerRegistryEvidence Create(MainGame main,
                GameSave save, SavedWorkersList registry, RegistryCapture capture,
                Guid campaignId, long[] workerIds) =>
                new CampaignWorkerRegistryEvidence(main, save, registry, capture,
                    campaignId, workerIds);
        }

        /// <summary>
        /// Resolves claimed identities against the captured worker registry
        /// object. This checks registry structure and membership, and requires the
        /// captured MainGame/save/registry roots and registry contents to remain
        /// unchanged through the check. It does not prove an active campaign or
        /// session identity, operation ownership or that an operation used a worker.
        /// </summary>
        internal static bool TryResolveWorkerRegistryMembership(long[] candidates,
            out long[] resolved, out string error)
        {
            resolved = null;
            if (!TryCopyWorkerClaims(candidates, out long[] unique, out error))
                return false;

            MainGame main = MainGame.me;
            GameSave save = main?.save;
            SavedWorkersList registry = save?.workers;
            if (!RegistryCapture.TryCreate(registry, out RegistryCapture capture))
            {
                error = "the live campaign worker registry is unavailable";
                return false;
            }

            if (!IsWorkerRegistryCaptureCurrent(main, save, registry, capture))
            {
                error = "the captured game/save/worker-registry roots changed while " +
                    "capturing membership";
                return false;
            }

            if (!TryResolveCapturedWorkerRegistryMembership(capture, unique,
                    out resolved, out error))
                return false;

            if (!IsWorkerRegistryCaptureCurrent(main, save, registry, capture))
            {
                resolved = null;
                error = "the captured game/save/worker-registry roots changed while " +
                    "resolving membership";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static bool TryCopyWorkerClaims(long[] candidates,
            out long[] unique, out string error)
        {
            unique = null;
            if (candidates == null || candidates.Length == 0 ||
                candidates.Length > WorkerRegistryCodec.MaxWorkers)
            {
                error = "worker custody needs a bounded nonempty identity set";
                return false;
            }

            // This copy is deliberately bounded by MaxWorkers and occurs before
            // any callback-capable campaign-head reader can mutate the caller's
            // array.
            unique = new long[candidates.Length];
            for (int i = 0; i < candidates.Length; i++)
            {
                if (candidates[i] <= 0L)
                {
                    unique = null;
                    error = "worker custody refused a non-positive identity";
                    return false;
                }
                unique[i] = candidates[i];
            }
            Array.Sort(unique);
            for (int i = 1; i < unique.Length; i++)
            {
                if (unique[i] == unique[i - 1])
                {
                    unique = null;
                    error = "worker custody refused a repeated identity";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        private static bool TryResolveCapturedWorkerRegistryMembership(
            RegistryCapture capture, long[] unique, out long[] resolved,
            out string error)
        {
            resolved = null;
            if (!TryGetRegisteredWorkerIds(capture, out HashSet<long> registered,
                    out error))
                return false;
            for (int i = 0; i < unique.Length; i++)
            {
                if (unique[i] > capture.LastId)
                {
                    error = "the claimed worker identity " + unique[i] +
                        " exceeds the registry allocator bound";
                    return false;
                }
                if (registered.Contains(unique[i])) continue;
                error = "the campaign worker registry does not contain the claimed " +
                    "identity " + unique[i];
                return false;
            }

            if (!capture.IsStillCurrent())
            {
                error = "the captured worker registry contents changed while " +
                    "resolving membership";
                return false;
            }

            resolved = unique;
            error = string.Empty;
            return true;
        }

        private static bool IsWorkerRegistryCaptureCurrent(MainGame main,
            GameSave save, SavedWorkersList registry, RegistryCapture capture) =>
            capture != null && capture.IsStillCurrent() &&
            ReferenceEquals(MainGame.me, main) && ReferenceEquals(main?.save, save) &&
            ReferenceEquals(save?.workers, registry);

        /// <summary>
        /// Resolve claimed worker identities and bind the result to the exact
        /// campaign head the caller acknowledged. It snapshots bounded claims
        /// and registry contents before invoking the callback-capable head
        /// reader, then verifies that the same head, registry contents and roots
        /// remain current after the final read. It publishes a resolved
        /// <see cref="ItemWorkerCustody"/> plus retained passive registry
        /// evidence for the campaign. It does not prove that the acting session
        /// is still admitted or that an operation used a worker; a product
        /// caller revalidates its own session and operation at the record boundary.
        /// The head reader must return the acknowledged reference object itself:
        /// an equal but distinct head is a replacement here, and nothing in this
        /// class normalizes one. Product callers pass
        /// <c>CampaignOperationBinding.ReadCurrentHead</c>, which returns the
        /// admitted instance for every read that equals it by value, so a store
        /// that decodes a fresh object per read still satisfies this rule.
        /// </summary>
        internal static bool TryResolveCampaignWorkerCustody(
            Guid campaignId,
            long[] candidates,
            CampaignRevisionReference acknowledgedHead,
            Func<CampaignRevisionReference> currentCampaignHead,
            out ItemWorkerCustody custody,
            out string error)
            => TryResolveCampaignWorkerCustody(campaignId, candidates,
                acknowledgedHead, currentCampaignHead, out custody,
                out CampaignWorkerRegistryEvidence _, out error);

        internal static bool TryResolveCampaignWorkerCustody(
            Guid campaignId,
            long[] candidates,
            CampaignRevisionReference acknowledgedHead,
            Func<CampaignRevisionReference> currentCampaignHead,
            out ItemWorkerCustody custody,
            out CampaignWorkerRegistryEvidence registryEvidence,
            out string error)
        {
            custody = default(ItemWorkerCustody);
            registryEvidence = null;
            if (campaignId == Guid.Empty)
            {
                error = "worker custody needs a campaign identity";
                return false;
            }
            if (acknowledgedHead == null || currentCampaignHead == null)
            {
                error = "worker custody needs the acknowledged campaign head and its reader";
                return false;
            }
            if (acknowledgedHead.CampaignId != campaignId)
            {
                error = "the acknowledged campaign head belongs to another campaign";
                return false;
            }

            if (!TryCopyWorkerClaims(candidates, out long[] unique, out error))
                return false;

            MainGame main = MainGame.me;
            GameSave save = main?.save;
            SavedWorkersList registry = save?.workers;
            if (!RegistryCapture.TryCreate(registry, out RegistryCapture capture))
            {
                error = "the live campaign worker registry is unavailable";
                return false;
            }
            if (!IsWorkerRegistryCaptureCurrent(main, save, registry, capture))
            {
                error = "the captured game/save/worker-registry roots changed while " +
                    "capturing campaign custody";
                return false;
            }

            if (!TryReadCampaignHead(currentCampaignHead,
                    out CampaignRevisionReference before, out error))
                return false;
            if (before == null || !ReferenceEquals(before, acknowledgedHead) ||
                before.CampaignId != campaignId)
            {
                error = "the campaign head changed before resolving worker custody";
                return false;
            }

            if (!IsWorkerRegistryCaptureCurrent(main, save, registry, capture))
            {
                error = "the captured game/save/worker-registry roots changed or " +
                    "contents changed during the first campaign head read";
                return false;
            }

            if (!TryResolveCapturedWorkerRegistryMembership(capture, unique,
                    out long[] resolved, out error))
            {
                return false;
            }

            if (!TryReadCampaignHead(currentCampaignHead,
                    out CampaignRevisionReference after, out error))
                return false;
            if (after == null || !ReferenceEquals(after, acknowledgedHead) ||
                after.CampaignId != campaignId)
            {
                error = "the campaign head changed while resolving worker custody";
                return false;
            }

            // The final head reader can mutate the registry contents in place
            // without replacing any root. Revalidate the retained snapshot as
            // well as the exact game/save/registry identities after that read.
            if (!IsWorkerRegistryCaptureCurrent(main, save, registry, capture))
            {
                error = "the captured game/save/worker-registry roots changed or " +
                    "contents changed while resolving worker custody";
                return false;
            }

            if (!ItemWorkerCustody.TryCreateSet(campaignId, resolved, true,
                    out custody, out ItemProducerFailure failure))
            {
                error = "the resolved worker custody is invalid: " + failure;
                return false;
            }

            registryEvidence = CampaignWorkerRegistryEvidence.Create(main, save,
                registry, capture, campaignId, resolved);

            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Resolves one live item's captured worker ids while retaining passive
        /// registry evidence for the caller's final record boundary. Authority
        /// readers run before and after the campaign-head/registry readers; a
        /// final callback-free item-claim and registry check closes their last
        /// mutation window. The current-claim reader must be passive. The head
        /// and its reader go to <c>TryResolveCampaignWorkerCustody</c> unchanged,
        /// so its exact-reference rule applies here too.
        /// </summary>
        internal static bool TryResolveLiveWorkerCustodyClaims(
            Guid campaignId, long[] admittedWorkerIds,
            CampaignRevisionReference acknowledgedHead,
            Func<CampaignRevisionReference> currentCampaignHead,
            Func<bool> authorityIsCurrent,
            Func<long[]> currentWorkerIds,
            out CampaignWorkerRegistryEvidence registryEvidence,
            out string error)
        {
            registryEvidence = null;
            error = "the live worker custody could not be resolved";
            if (admittedWorkerIds == null || admittedWorkerIds.Length == 0)
            {
                error = "the item carries no worker custody claim";
                return false;
            }
            if (currentWorkerIds == null || authorityIsCurrent == null ||
                !TryCopyWorkerClaims(admittedWorkerIds,
                    out long[] admitted, out _))
            {
                error = "the live worker custody claim is invalid or unreadable";
                return false;
            }

            if (!TryAuthorityCurrent(authorityIsCurrent))
            {
                error = "the item producer authority is stale";
                return false;
            }
            if (!SameWorkerClaims(admitted, ReadCurrentWorkerIds(currentWorkerIds)))
            {
                error = "the item worker claim changed during authority validation";
                return false;
            }

            if (!TryResolveCampaignWorkerCustody(campaignId, admitted,
                    acknowledgedHead, currentCampaignHead,
                    out ItemWorkerCustody custody,
                    out CampaignWorkerRegistryEvidence captured, out error))
                return false;
            if (!custody.Resolved || !custody.CoversAll(admitted))
            {
                error = "the worker registry did not resolve every item claim";
                return false;
            }

            if (!TryAuthorityCurrent(authorityIsCurrent))
            {
                error = "the item producer authority became stale during registry resolution";
                return false;
            }
            if (!SameWorkerClaims(admitted, ReadCurrentWorkerIds(currentWorkerIds)) ||
                !captured.IsCurrentFor(campaignId, admitted))
            {
                error = "the item worker claim or captured worker registry changed during resolution";
                return false;
            }

            registryEvidence = captured;
            error = string.Empty;
            return true;
        }

        private static bool TryAuthorityCurrent(Func<bool> authorityIsCurrent)
        {
            try { return authorityIsCurrent != null && authorityIsCurrent(); }
            catch (Exception) { return false; }
        }

        private static long[] ReadCurrentWorkerIds(Func<long[]> currentWorkerIds)
        {
            try { return currentWorkerIds?.Invoke(); }
            catch (Exception) { return null; }
        }

        private static bool SameWorkerClaims(long[] expected, long[] observed)
        {
            if (expected == null || observed == null ||
                !TryCopyWorkerClaims(observed, out long[] copy, out _) ||
                expected.Length != copy.Length)
                return false;
            for (int i = 0; i < expected.Length; i++)
                if (expected[i] != copy[i]) return false;
            return true;
        }

        private static bool TryReadCampaignHead(
            Func<CampaignRevisionReference> currentCampaignHead,
            out CampaignRevisionReference head, out string error)
        {
            try
            {
                head = currentCampaignHead();
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                head = null;
                error = "the campaign head reader failed during worker custody " +
                    "resolution (" + ex.GetType().Name + ")";
                return false;
            }
        }

        private static bool TryGetRegisteredWorkerIds(RegistryCapture capture,
            out HashSet<long> registered, out string error)
        {
            registered = null;
            error = "the campaign worker registry has invalid structural identities";
            if (capture == null || capture.LastId < 0 || capture.Entries == null ||
                capture.Entries.Count > WorkerRegistryCodec.MaxWorkers)
                return false;

            var workerIds = new HashSet<long>();
            var wgoIds = new HashSet<long>();
            var strictUtf8 = new UTF8Encoding(false, true);
            foreach (WorkerRegistryEntry entry in capture.Entries)
            {
                if (entry == null || string.IsNullOrEmpty(entry.Id) ||
                    entry.WorkerUniqueId <= 0 || entry.WorkerUniqueId > capture.LastId ||
                    entry.WgoUniqueId <= 0 || entry.Id.Length > WorkerRegistryCodec.MaxIdBytes)
                    return false;
                try
                {
                    if (strictUtf8.GetByteCount(entry.Id) > WorkerRegistryCodec.MaxIdBytes)
                        return false;
                }
                catch (Exception)
                {
                    return false;
                }
                for (int i = 0; i < entry.Id.Length; i++)
                    if (char.IsControl(entry.Id[i])) return false;
                if (!workerIds.Add(entry.WorkerUniqueId) ||
                    !wgoIds.Add(entry.WgoUniqueId))
                    return false;
            }

            registered = workerIds;
            error = string.Empty;
            return true;
        }

        private static bool PreservesExistingWorkers(
            SavedWorkersList baseline, WorkerRegistrySnapshot snapshot)
        {
            // Vanilla stock/carry/porter transformations keep this identity
            // triple and never remove registry entries. Client-authored worker
            // operations are not canonicalized yet: reject divergence instead
            // of orphaning their items or merging client claims into host truth.
            var current = WorkersField.GetValue(baseline) as List<Worker>;
            long currentLastId = (long)LastUniqueIdField.GetValue(baseline);
            if (current == null || current.Count > WorkerRegistryCodec.MaxWorkers ||
                currentLastId < 0 || snapshot.LastUniqueId < currentLastId)
                return false;
            var candidates = new Dictionary<long, WorkerRegistryEntry>(snapshot.Count);
            for (int i = 0; i < snapshot.Count; i++)
            {
                WorkerRegistryEntry entry = snapshot.GetEntry(i);
                candidates.Add(entry.WorkerUniqueId, entry);
            }
            var seen = new HashSet<long>();
            foreach (Worker worker in current)
            {
                if (worker == null || worker.worker_unique_id > currentLastId ||
                    !seen.Add(worker.worker_unique_id) ||
                    !candidates.TryGetValue(worker.worker_unique_id, out WorkerRegistryEntry entry) ||
                    !string.Equals(worker.id, entry.Id, StringComparison.Ordinal) ||
                    GetWorkerWgoUniqueId(worker) != entry.WgoUniqueId)
                    return false;
            }
            return true;
        }

        private void EnsureSequenceBinding(ActorOperationSessionBinding binding)
        {
            if (SameSession(sequenceBinding, binding)) return;
            sequenceBinding = binding;
            lastSentSequence = 0;
            lastAppliedSequence = 0;
        }

        private bool IsCurrentSession(ActorOperationSessionBinding expected)
        {
            return IsSyncEnabled && IsOnline &&
                TryGetSession(expected.Role, out ActorOperationSessionBinding current) &&
                SameSession(current, expected) &&
                IsHost == (expected.Role == ActorOperationSessionRole.Host);
        }

        private bool IsPassiveSessionBound(ActorOperationSessionBinding expected) =>
            IsSyncEnabled && IsOnline && SteamManager.Initialized && expected != null &&
            SteamLobbyManager.Instance?.IsInLobby == true &&
            SteamLobbyManager.Instance.CurrentLobbyID.m_SteamID == expected.LobbyId &&
            IsHost == (expected.Role == ActorOperationSessionRole.Host) &&
            ActorOperationSession.TryGetCurrent(expected.LobbyId, expected.LocalActorSteamId,
                expected.HostSteamId, out var current, out _) && SameSession(current, expected);

        private static bool SameSession(
            ActorOperationSessionBinding a, ActorOperationSessionBinding b)
        {
            return a != null && b != null && a.LobbyId == b.LobbyId &&
                a.HostSteamId == b.HostSteamId && a.Epoch == b.Epoch &&
                a.LocalActorSteamId == b.LocalActorSteamId && a.Role == b.Role;
        }

        private static bool TryGetSession(
            ActorOperationSessionRole role, out ActorOperationSessionBinding binding)
        {
            binding = null;
            if (!SteamManager.Initialized)
                return false;
            SteamLobbyManager lobby = SteamLobbyManager.Instance;
            CSteamID lobbyId = lobby?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby?.IsInLobby != true || lobbyId == CSteamID.Nil)
                return false;
            CSteamID actor = SteamUser.GetSteamID();
            CSteamID owner = SteamMatchmaking.GetLobbyOwner(lobbyId);
            if (!SteamManager.Initialized || !ReferenceEquals(SteamLobbyManager.Instance, lobby) ||
                !lobby.IsInLobby || lobby.CurrentLobbyID != lobbyId || SteamUser.GetSteamID() != actor)
                return false;
            return ActorOperationSession.TryGetCurrent(
                    lobbyId.m_SteamID, actor.m_SteamID, owner.m_SteamID,
                    out binding, out ActorOperationSessionFailure _) &&
                binding != null && binding.Epoch != 0 && binding.Role == role;
        }

        private static bool IsCurrentLobbyMember(CSteamID player)
        {
            CSteamID lobby = SteamLobbyManager.Instance?.CurrentLobbyID ?? CSteamID.Nil;
            if (lobby == CSteamID.Nil || player == CSteamID.Nil) return false;
            int count = SteamMatchmaking.GetNumLobbyMembers(lobby);
            for (int i = 0; i < count; i++)
                if (SteamMatchmaking.GetLobbyMemberByIndex(lobby, i) == player)
                    return true;
            return false;
        }

        private static bool HaveRegistryFields()
        {
            return WorkersField?.FieldType == typeof(List<Worker>) &&
                LastUniqueIdField?.FieldType == typeof(long) &&
                ForceKField?.FieldType == typeof(bool) &&
                ForcedKField?.FieldType == typeof(float) &&
                WgoUniqueIdField?.FieldType == typeof(long);
        }

        private void Warn(string message)
        {
            if (Time.realtimeSinceStartup < nextWarningAt) return;
            nextWarningAt = Time.realtimeSinceStartup + SnapshotIntervalSeconds;
            CoopMod.Logger.LogWarning(LogPrefix + " " + message);
        }

        internal static bool GetWorkerForceK(Worker worker) => (bool)ForceKField.GetValue(worker);
        internal static float GetWorkerForcedK(Worker worker) => (float)ForcedKField.GetValue(worker);
        internal static long GetWorkerWgoUniqueId(Worker worker) => (long)WgoUniqueIdField.GetValue(worker);
    }
}
