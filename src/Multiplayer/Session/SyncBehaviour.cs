using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Base class for all network sync components. Provides:
    /// - Singleton lifecycle (Awake, DontDestroyOnLoad)
    /// - SteamP2PManager event subscribe/unsubscribe
    /// - Sequence deduplication (lastReceivedSequenceByOrigin)
    /// - Online-coop guard helpers
    /// - Enable/disable lifecycle
    /// </summary>
    public abstract class SyncBehaviour : MonoBehaviour
    {
        private static readonly Dictionary<Type, SyncBehaviour> _instances = new Dictionary<Type, SyncBehaviour>();
        private static readonly Dictionary<Type, SyncSequenceCustody> retainedSyncSequences =
            new Dictionary<Type, SyncSequenceCustody>();
        private static readonly object syncSequenceGate = new object();

        public static T GetInstance<T>() where T : SyncBehaviour
        {
            return _instances.TryGetValue(typeof(T), out var inst) ? (T)inst : null;
        }

        /// <summary>
        /// A native-only peer has no nonce to distinguish its next membership.
        /// Retire its cursors on actual release, not while processing a packet
        /// whose transport identity simply has not been learned yet.
        /// </summary>
        public static void ForgetPeerSequences(ulong peerSteamId)
        {
            var visited = new HashSet<OriginSequenceCursors>();
            lock (syncSequenceGate)
                foreach (SyncSequenceCustody custody in retainedSyncSequences.Values)
                    if (custody != null && visited.Add(custody.Received))
                        custody.Received.Forget(peerSteamId);
            foreach (SyncBehaviour instance in _instances.Values)
                if (instance != null && visited.Add(instance._receivedSequences))
                    instance._receivedSequences.Forget(peerSteamId);
            NotifyPeerSequencesForgotten(peerSteamId);
        }

        /// <summary>
        /// Raised once per released peer, after the shared cursors and every live
        /// component hook. It is for per-origin fences whose owner is not a
        /// <see cref="SyncBehaviour"/> and that no other release step reaches, so
        /// the one release entry point covers them without naming them here.
        /// </summary>
        internal static event Action<ulong> PeerSequencesForgotten;

        /// <summary>
        /// Called on the live component of each type when a peer is released,
        /// after its shared cursor has been forgotten. A component that keeps its
        /// own per-origin fence or per-peer table outside the shared cursor
        /// retires the peer's entry here; otherwise a rejoiner whose counter
        /// restarted is dropped until it passes the departed incarnation's mark.
        /// This runs only for an explicit release, never because a packet's
        /// transport identity is still unknown, and an override must not restore
        /// the cursor that was just forgotten.
        /// </summary>
        protected virtual void OnPeerSequencesForgotten(ulong peerSteamId) { }

        // The release that calls this is recorded exactly once per membership and
        // is never retried, so one owner's failure must not leave the remaining
        // owners, or the release steps that follow, holding the departed peer.
        private static void NotifyPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL) return;
            var live = new List<SyncBehaviour>(_instances.Values);
            for (int i = 0; i < live.Count; i++)
            {
                SyncBehaviour instance = live[i];
                if (instance == null) continue;
                try { instance.OnPeerSequencesForgotten(peerSteamId); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[SyncBehaviour] Peer release hook failed in " +
                        instance.GetType().Name + ": " + ex.Message);
                }
            }

            Action<ulong> forgotten = PeerSequencesForgotten;
            if (forgotten == null) return;
            Delegate[] owners = forgotten.GetInvocationList();
            for (int i = 0; i < owners.Length; i++)
            {
                try { ((Action<ulong>)owners[i])(peerSteamId); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[SyncBehaviour] Peer release owner failed: " + ex.Message);
                }
            }
        }

        private sealed class SyncSequenceCustody
        {
            internal readonly object SessionNamespace;
            internal readonly ulong WorldGenerationId;
            internal readonly OriginSequenceCursors Received = new OriginSequenceCursors();
            internal uint Next;
            internal bool Exhausted;

            internal SyncSequenceCustody(object sessionNamespace, ulong generationId, uint next)
            { SessionNamespace = sessionNamespace; WorldGenerationId = generationId; Next = next; }

            internal bool Matches(object sessionNamespace, ulong generationId) =>
                ReferenceEquals(SessionNamespace, sessionNamespace) &&
                WorldGenerationId == generationId;

            internal bool TryReserve(out uint sequence)
            {
                sequence = 0U;
                if (Exhausted) return false;
                sequence = Next;
                if (Next == uint.MaxValue) Exhausted = true;
                else Next++;
                return true;
            }
        }

        private sealed class SyncSequenceOperation
        {
            internal SyncBehaviour Owner;
            internal object Lifecycle;
            internal SyncSequenceCustody Custody;
            internal object SessionNamespace;
            internal ulong WorldGenerationId;
        }

        // A typed-custody adapter owns its sequence numbers and never holds a
        // SyncSequenceOperation, but its periodic full snapshot is still pinned
        // to the enable lifecycle and exact native world it was captured under.
        // This carries that identity alone. It is deliberately another type, so
        // no legacy bind/reserve path can accept it or move the shared cursor.
        private sealed class SpecializedSnapshotLease
        {
            internal SyncBehaviour Owner;
            internal object Lifecycle;
            internal object SessionNamespace;
            internal ulong WorldGenerationId;
        }

        private sealed class SequenceAcceptanceCandidate
        {
            internal SyncBehaviour Owner;
            internal object Lifecycle;
            internal SyncSequenceCustody Custody;
            internal OriginSequenceCursors Received;
            internal object SessionNamespace;
            internal ulong WorldGenerationId;
            internal ulong Sender;
            internal uint Sequence;
            internal ulong Incarnation;
            internal bool SessionBoundary;
        }

        private OriginSequenceCursors _receivedSequences = new OriginSequenceCursors();
        private SyncSequenceCustody syncSequenceCustody;
        private object syncSequenceLifecycle;
        protected object activeSyncSequenceOperation;
        private SequenceAcceptanceCandidate pendingSequenceAcceptance;
        private bool localSequenceExhausted;

        protected bool IsSyncEnabled { get; private set; }
        internal bool IsSyncEnabledForRouting => IsSyncEnabled;
        private object receiverSubscriptionCycle;
        private SteamP2PManager receiverSubscriptionTransport;
        protected object StateReceiverSubscriptionCycle => receiverSubscriptionCycle;

        /// <summary>Subscription readiness only; does not certify an applied baseline.</summary>
        public bool IsStateReceiverReady => IsSyncEnabled && isActiveAndEnabled &&
            receiverSubscriptionTransport != null &&
            ReferenceEquals(receiverSubscriptionTransport, SteamP2PManager.Instance);
        protected float SuppressSendUntil { get; set; }
        protected uint NextSequence;

        // Feature protocols with their own typed sender/receiver state retain
        // that owner and do not bind the legacy shared sequence store.
        protected virtual bool UsesSpecializedSequenceCustody => false;

        protected virtual float EchoSuppressSeconds => 0.5f;

        /// <summary>
        /// Log prefix used for all log messages (e.g. "[DungeonSync]").
        /// </summary>
        protected abstract string LogPrefix { get; }

        private void Awake()
        {
            var type = GetType();
            if (_instances.TryGetValue(type, out var existing) && existing != null && existing != this)
            {
                Destroy(gameObject);
                return;
            }
            _instances[type] = this;
            DontDestroyOnLoad(gameObject);
            CoopMod.Logger.LogInfo($"{LogPrefix} Initialized");
            OnAwake();
        }

        /// <summary>Called after base Awake completes. Override for additional init.</summary>
        protected virtual void OnAwake() { }

        private void OnEnable()
        {
            object cycle = new object();
            receiverSubscriptionCycle = cycle;
            receiverSubscriptionTransport = null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            SubscribeEvents();
            if (ReferenceEquals(receiverSubscriptionCycle, cycle) && isActiveAndEnabled &&
                transport != null && ReferenceEquals(SteamP2PManager.Instance, transport))
                receiverSubscriptionTransport = transport;
        }

        private void OnDisable()
        {
            receiverSubscriptionCycle = null;
            receiverSubscriptionTransport = null;
            try { UnsubscribeEvents(); }
            finally
            {
                // An unsubscribe that reenters enable may remove that newer
                // delegate after it was added. Do not certify an ambiguous bind.
                receiverSubscriptionCycle = null;
                receiverSubscriptionTransport = null;
            }
        }

        /// <summary>Subscribe to SteamP2PManager events. Called in OnEnable.</summary>
        protected abstract void SubscribeEvents();

        /// <summary>Unsubscribe from SteamP2PManager events. Called in OnDisable.</summary>
        protected abstract void UnsubscribeEvents();

        /// <summary>Called by EnableSync — resets sync state and clears sequences.</summary>
        protected virtual void OnSyncEnabled() { }

        /// <summary>Called by DisableSync — clears sequences.</summary>
        protected virtual void OnSyncDisabled() { }

        public void EnableSync()
        {
            IsSyncEnabled = true;
            SuppressSendUntil = 0f;
            syncSequenceLifecycle = new object();
            if (!UsesSpecializedSequenceCustody)
                BindCurrentWorldSequenceCustody();
            OnSyncEnabled();
            CoopMod.Logger.LogInfo($"{LogPrefix} Sync enabled");
        }

        public void DisableSync()
        {
            IsSyncEnabled = false;
            syncSequenceLifecycle = null;
            if (syncSequenceCustody != null)
            {
                syncSequenceCustody.Next = NextSequence;
                localSequenceExhausted = syncSequenceCustody.Exhausted;
            }
            OnSyncDisabled();
            CoopMod.Logger.LogInfo($"{LogPrefix} Sync disabled");
        }

        // ─── Online guard helpers ───────────────────────────────────────

        protected bool IsOnline => OnlineCoopManager.Instance != null
            && OnlineCoopManager.Instance.IsOnlineCoopEnabled;

        protected bool IsHost => OnlineCoopManager.Instance != null
            && OnlineCoopManager.Instance.IsOnlineCoopEnabled
            && OnlineCoopManager.Instance.IsHost;

        // ─── Sequence deduplication ─────────────────────────────────────

        /// <summary>
        /// Reads a uint sequence and CSteamID from the reader, checks for
        /// stale/duplicate messages, and records the sequence. Returns true
        /// if the message should be processed. The cursor belongs to the sender's
        /// current session incarnation, so a rejoining peer starts a fresh one.
        /// </summary>
        protected bool CheckSequence(BinaryReader reader, CSteamID senderID)
        {
            uint seq = reader.ReadUInt32();
            BindCurrentWorldSequenceCustody();
            ulong incarnation = ResolveSessionIncarnation(senderID.m_SteamID, out bool sessionBoundary);
            return _receivedSequences.TryAccept(
                senderID.m_SteamID,
                incarnation,
                sessionBoundary,
                seq);
        }

        /// <summary>
        /// Reads sequence from reader (no senderID variant — uses a provided origin).
        /// The origin is the peer whose state the payload belongs to, which is not
        /// necessarily the sender when a host relays it.
        /// </summary>
        protected bool CheckSequence(BinaryReader reader, ulong originId)
        {
            uint seq = reader.ReadUInt32();
            BindCurrentWorldSequenceCustody();
            ulong incarnation = ResolveSessionIncarnation(originId, out bool sessionBoundary);
            return _receivedSequences.TryAccept(
                originId,
                incarnation,
                sessionBoundary,
                seq);
        }

        protected void ClearSequences() => _receivedSequences.Clear();

        /// <summary>Capture a lifecycle and exact native-world lease before callback-capable work.</summary>
        protected object CaptureSyncSequenceOperation()
        {
            if (!IsSyncEnabled || UsesSpecializedSequenceCustody) return null;
            if (activeSyncSequenceOperation != null)
                return IsSyncSequenceOperationCurrent(activeSyncSequenceOperation)
                    ? activeSyncSequenceOperation : null;
            BindCurrentWorldSequenceCustody();
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sessionNamespace = null;
            ulong generationId = 0UL;
            transport?.TryGetActiveWorldGenerationNamespace(out sessionNamespace, out generationId);
            return new SyncSequenceOperation
            {
                Owner = this,
                Lifecycle = syncSequenceLifecycle,
                Custody = syncSequenceCustody,
                SessionNamespace = sessionNamespace,
                WorldGenerationId = generationId
            };
        }

        protected void RunWithSyncSequenceOperation(Action action)
        {
            if (action == null) return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null || !IsSyncSequenceOperationCurrent(operation)) return;
            object previous = activeSyncSequenceOperation;
            activeSyncSequenceOperation = operation;
            try
            {
                if (IsSyncSequenceOperationCurrent(operation)) action();
            }
            finally { activeSyncSequenceOperation = previous; }
        }

        protected bool IsSyncSequenceOperationCurrent(object operation)
        {
            SyncSequenceOperation captured = operation as SyncSequenceOperation;
            if (captured == null || !ReferenceEquals(captured.Owner, this) ||
                !IsSyncEnabled || !ReferenceEquals(syncSequenceLifecycle, captured.Lifecycle) ||
                UsesSpecializedSequenceCustody ||
                !ReferenceEquals(syncSequenceCustody, captured.Custody)) return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            object currentNamespace = null;
            ulong currentGeneration = 0UL;
            bool active = transport != null && transport.TryGetActiveWorldGenerationNamespace(
                out currentNamespace, out currentGeneration);
            return captured.SessionNamespace == null
                ? !active && captured.Custody == null
                : active && ReferenceEquals(currentNamespace, captured.SessionNamespace) &&
                    currentGeneration == captured.WorldGenerationId &&
                    captured.Custody != null &&
                    captured.Custody.Matches(currentNamespace, currentGeneration);
        }

        protected bool TryReserveNextSequence(out uint sequence) =>
            TryReserveNextSequence(activeSyncSequenceOperation ?? CaptureSyncSequenceOperation(), out sequence);

        protected bool IsActiveSyncSequenceOperationCurrent =>
            activeSyncSequenceOperation == null ||
            IsSyncSequenceOperationCurrent(activeSyncSequenceOperation);

        protected bool TryReserveNextSequence(object operation, out uint sequence)
        {
            sequence = 0U;
            if (!IsSyncSequenceOperationCurrent(operation)) return false;
            var captured = (SyncSequenceOperation)operation;
            if (captured.Custody != null)
            {
                if (!captured.Custody.TryReserve(out sequence)) return false;
                NextSequence = captured.Custody.Next;
                localSequenceExhausted = captured.Custody.Exhausted;
                return IsSyncSequenceOperationCurrent(operation);
            }

            if (localSequenceExhausted) return false;
            sequence = NextSequence;
            if (NextSequence == uint.MaxValue) localSequenceExhausted = true;
            else NextSequence++;
            return IsSyncSequenceOperationCurrent(operation);
        }

        /// <summary>
        /// Capture the lease a periodic full snapshot is captured and published
        /// under. Legacy adapters get their sequence operation unchanged. A
        /// typed-custody adapter gets the same lifecycle and native-world pin
        /// without the shared sequence store it must never bind: refusing it
        /// here outright would silence its periodic snapshot altogether.
        /// </summary>
        protected object CapturePeriodicSnapshotLease()
        {
            if (!UsesSpecializedSequenceCustody) return CaptureSyncSequenceOperation();
            if (!IsSyncEnabled || syncSequenceLifecycle == null) return null;
            if (activeSyncSequenceOperation != null)
                return IsPeriodicSnapshotLeaseCurrent(activeSyncSequenceOperation)
                    ? activeSyncSequenceOperation : null;
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sessionNamespace = null;
            ulong generationId = 0UL;
            bool active = transport != null && transport.TryGetActiveWorldGenerationNamespace(
                out sessionNamespace, out generationId);
            return new SpecializedSnapshotLease
            {
                Owner = this,
                Lifecycle = syncSequenceLifecycle,
                SessionNamespace = active ? sessionNamespace : null,
                WorldGenerationId = active ? generationId : 0UL
            };
        }

        /// <summary>
        /// True only while the lease's enable lifecycle and exact native world
        /// are still the live ones. A lease taken with no activated world stays
        /// current only until one activates, as for the legacy operation.
        /// </summary>
        protected bool IsPeriodicSnapshotLeaseCurrent(object lease)
        {
            if (!UsesSpecializedSequenceCustody) return IsSyncSequenceOperationCurrent(lease);
            SpecializedSnapshotLease captured = lease as SpecializedSnapshotLease;
            if (captured == null || !ReferenceEquals(captured.Owner, this) ||
                !IsSyncEnabled || captured.Lifecycle == null ||
                !ReferenceEquals(syncSequenceLifecycle, captured.Lifecycle)) return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            object currentNamespace = null;
            ulong currentGeneration = 0UL;
            bool active = transport != null && transport.TryGetActiveWorldGenerationNamespace(
                out currentNamespace, out currentGeneration);
            return captured.SessionNamespace == null
                ? !active
                : active && ReferenceEquals(currentNamespace, captured.SessionNamespace) &&
                    currentGeneration == captured.WorldGenerationId;
        }

        // A typed-custody capture checks this immediately before reserving its
        // own sequence, so a world retired during capture consumes none. No
        // lease is active outside the periodic sender, exactly as for
        // IsActiveSyncSequenceOperationCurrent.
        protected bool IsActivePeriodicSnapshotLeaseCurrent =>
            activeSyncSequenceOperation == null ||
            IsPeriodicSnapshotLeaseCurrent(activeSyncSequenceOperation);

        /// <summary>
        /// The active host-issued world generation, or zero when no world is
        /// activated. A specialized adapter that may publish before activation
        /// still pins this value, so an activation, retirement or replacement
        /// retires its retained sequence custody.
        /// </summary>
        internal static ulong CapturedWorldGenerationId(SteamP2PManager transport)
        {
            return transport != null && transport.TryGetActiveWorldGenerationNamespace(
                out _, out ulong generationId) ? generationId : 0UL;
        }

        internal static bool TryCaptureWorldGenerationId(SteamP2PManager transport,
            out ulong worldGenerationId)
        {
            worldGenerationId = 0UL;
            return transport != null && transport.TryGetActiveWorldGenerationNamespace(
                out _, out worldGenerationId);
        }

        internal static bool IsCapturedWorldGenerationCurrent(SteamP2PManager transport,
            ulong worldGenerationId) =>
            TryCaptureWorldGenerationId(transport, out ulong currentGeneration)
                ? currentGeneration == worldGenerationId
                : worldGenerationId == 0UL;

        private void BindCurrentWorldSequenceCustody()
        {
            if (UsesSpecializedSequenceCustody) return;
            SteamP2PManager transport = SteamP2PManager.Instance;
            if (transport == null || !transport.TryGetActiveWorldGenerationNamespace(
                out object sessionNamespace, out ulong generationId)) return;

            SyncSequenceCustody selected;
            lock (syncSequenceGate)
            {
                Type type = GetType();
                if (!retainedSyncSequences.TryGetValue(type, out selected) || selected == null ||
                    !selected.Matches(sessionNamespace, generationId))
                {
                    uint startingSequence = syncSequenceCustody == null &&
                        !ReferenceEquals(syncSequenceLifecycle, null) ? NextSequence : 0U;
                    selected = new SyncSequenceCustody(sessionNamespace, generationId, startingSequence);
                    retainedSyncSequences[type] = selected;
                }
            }

            syncSequenceCustody = selected;
            _receivedSequences = selected.Received;
            NextSequence = selected.Next;
            localSequenceExhausted = selected.Exhausted;
        }

        // Full-snapshot adapters can validate and prepare the complete candidate
        // before consuming the legacy shared event/snapshot cursor. The opaque
        // candidate pins the exact generation and cursor that were checked; a
        // callback cannot rebind a prepared old snapshot to a successor world.
        protected object CaptureSequenceAcceptance(uint sequence, CSteamID sender)
        {
            BindCurrentWorldSequenceCustody();
            SteamP2PManager transport = SteamP2PManager.Instance;
            object sessionNamespace = null;
            ulong generationId = 0UL;
            bool hasActiveWorld = transport != null &&
                transport.TryGetActiveWorldGenerationNamespace(
                    out sessionNamespace, out generationId);
            if (!hasActiveWorld && syncSequenceCustody != null)
                return null;

            ulong incarnation = ResolveSessionIncarnation(sender.m_SteamID,
                out bool sessionBoundary);
            OriginSequenceCursors received = _receivedSequences;
            if (received == null || !received.CanAccept(sender.m_SteamID,
                    incarnation, sessionBoundary, sequence))
                return null;

            return new SequenceAcceptanceCandidate
            {
                Owner = this,
                Lifecycle = syncSequenceLifecycle,
                Custody = syncSequenceCustody,
                Received = received,
                SessionNamespace = hasActiveWorld ? sessionNamespace : null,
                WorldGenerationId = hasActiveWorld ? generationId : 0UL,
                Sender = sender.m_SteamID,
                Sequence = sequence,
                Incarnation = incarnation,
                SessionBoundary = sessionBoundary
            };
        }

        protected bool CommitSequenceAcceptance(object candidate)
        {
            SequenceAcceptanceCandidate captured = candidate as SequenceAcceptanceCandidate;
            if (captured == null || !ReferenceEquals(captured.Owner, this) ||
                !ReferenceEquals(captured.Lifecycle, syncSequenceLifecycle) ||
                !ReferenceEquals(captured.Received, _receivedSequences) ||
                !ReferenceEquals(captured.Custody, syncSequenceCustody))
                return false;

            SteamP2PManager transport = SteamP2PManager.Instance;
            object currentNamespace = null;
            ulong currentGeneration = 0UL;
            bool active = transport != null &&
                transport.TryGetActiveWorldGenerationNamespace(
                    out currentNamespace, out currentGeneration);
            bool exactScope = captured.SessionNamespace == null
                ? !active && captured.Custody == null
                : active && ReferenceEquals(currentNamespace,
                    captured.SessionNamespace) &&
                    currentGeneration == captured.WorldGenerationId &&
                    captured.Custody != null && captured.Custody.Matches(
                        currentNamespace, currentGeneration);
            if (!exactScope) return false;

            ulong currentIncarnation = ResolveSessionIncarnation(captured.Sender,
                out bool currentBoundary);
            if (currentIncarnation != captured.Incarnation ||
                currentBoundary != captured.SessionBoundary ||
                !ReferenceEquals(captured.Received, _receivedSequences) ||
                !ReferenceEquals(captured.Custody, syncSequenceCustody))
                return false;

            // Commit atomically rechecks the high-water mark and consumes it.
            // A valid prepared frame may have been overtaken by reentrant work,
            // and a capability is intentionally one-shot.
            return captured.Received.TryAccept(captured.Sender,
                captured.Incarnation, captured.SessionBoundary,
                captured.Sequence);
        }

        // Compatibility pair for existing full-snapshot adapters. New adapters
        // should keep the returned opaque candidate through preparation and call
        // CommitSequenceAcceptance only after their whole candidate is current.
        protected bool CanAcceptSequence(uint sequence, CSteamID sender)
        {
            pendingSequenceAcceptance = CaptureSequenceAcceptance(sequence, sender)
                as SequenceAcceptanceCandidate;
            return pendingSequenceAcceptance != null;
        }

        protected void RecordAcceptedSequence(uint sequence, CSteamID sender)
        {
            if (UsesSpecializedSequenceCustody)
            {
                // Craft/Quest/ZoneNav maintain their own typed cursor and use
                // this base cursor only as a compatibility mirror.
                ulong incarnation = ResolveSessionIncarnation(sender.m_SteamID,
                    out bool sessionBoundary);
                _receivedSequences.Record(sender.m_SteamID, incarnation,
                    sessionBoundary, sequence);
                return;
            }

            SequenceAcceptanceCandidate captured = pendingSequenceAcceptance;
            pendingSequenceAcceptance = null;
            if (captured != null && captured.Sequence == sequence &&
                captured.Sender == sender.m_SteamID)
                CommitSequenceAcceptance(captured);
        }

        /// <summary>
        /// The origin's current transport-session incarnation, plus whether the
        /// transport reports the origin as gone from this session. A changed known
        /// nonce can reset a cursor; unproven or absent state cannot. Explicit peer
        /// release retires cursors even for native-only peers, whose frames do not
        /// carry a nonce and therefore have no on-wire incarnation guarantee.
        /// </summary>
        private static ulong ResolveSessionIncarnation(ulong originSteamId, out bool sessionBoundary)
        {
            SteamP2PManager manager = SteamP2PManager.Instance;
            if (manager == null)
            {
                sessionBoundary = false;
                return OriginSequenceCursors.UnknownIncarnation;
            }

            return manager.GetRemoteSessionIncarnation(originSteamId, out sessionBoundary);
        }

        protected bool TryReadPayload(byte[] payload, byte expectedVersion, Action<BinaryReader> readPayload, string errorContext = "message")
        {
            if (!IsSyncEnabled) return false;
            if (payload == null || payload.Length == 0) return false;
            if (!IsOnline) return false;
            if (readPayload == null) return false;

            try
            {
                using (var stream = new MemoryStream(payload))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    byte version = reader.ReadByte();
                    if (version != expectedVersion)
                    {
                        CoopMod.Logger.LogWarning($"{LogPrefix} Unknown payload version {version}, expected {expectedVersion}");
                        return false;
                    }

                    readPayload(reader);
                    return true;
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Error processing {errorContext}: {ex.Message}");
                return false;
            }
        }

        protected bool TryReadPayloadWithSubtype(byte[] payload, byte expectedVersion, Action<BinaryReader, byte> readPayload, string errorContext = "message")
        {
            if (readPayload == null) return false;

            return TryReadPayload(payload, expectedVersion, reader =>
            {
                byte subType = reader.ReadByte();
                readPayload(reader, subType);
            }, errorContext);
        }

        // ─── Host echo suppress on receive ──────────────────────────────

        protected void ApplyEchoSuppress()
        {
            if (OnlineCoopManager.Instance?.IsHost == true)
                SuppressSendUntil = Time.realtimeSinceStartup + EchoSuppressSeconds;
        }

        protected bool IsSuppressed => Time.realtimeSinceStartup < SuppressSendUntil;

        protected bool IsApplyingRemoteChange;

        public static bool GlobalRemoteApplyActive { get; private set; }

        private static float _globalRemoteApplyCooldownUntil;

        public static bool GlobalRemoteApplyCooldown => Time.realtimeSinceStartup < _globalRemoteApplyCooldownUntil;

        protected void ApplyRemote(Action action)
        {
            bool wasApplyingRemote = IsApplyingRemoteChange;
            IsApplyingRemoteChange = true;
            var wasGlobal = GlobalRemoteApplyActive;
            GlobalRemoteApplyActive = true;
            try { action(); }
            finally
            {
                IsApplyingRemoteChange = wasApplyingRemote;
                GlobalRemoteApplyActive = wasGlobal;
                _globalRemoteApplyCooldownUntil = Time.realtimeSinceStartup + 3f;
            }
        }
        }

        /// <summary>
        /// Base for sync components that periodically snapshot and broadcast state.
    /// Adds: interval throttling, fingerprint-based change detection, force-next-send.
    /// </summary>
    public abstract class PeriodicSyncBehaviour : SyncBehaviour
    {
        protected abstract float SyncIntervalSeconds { get; }
        protected string LastSentFingerprint = string.Empty;
        protected bool ForceNextSend;
        private float _lastSendTime;

        protected sealed override void OnSyncEnabled()
        {
            _lastSendTime = -SyncIntervalSeconds;
            LastSentFingerprint = string.Empty;
            ForceNextSend = true;
            OnPeriodicSyncEnabled();
        }

        protected virtual void OnPeriodicSyncEnabled() { }

        private void Update()
        {
            long __profStart = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
            try
            {
                if (!IsSyncEnabled) return;
                if (!IsOnline) return;
                if (!ShouldUpdate()) return;
                if (GlobalRemoteApplyActive) return;

                // Some sync components own bounded local work which must be
                // retried even when their next snapshot is not due yet.
                OnPeriodicUpdateTick();

                float now = Time.realtimeSinceStartup;
                if (now - _lastSendTime < SyncIntervalSeconds && !ForceNextSend) return;
                if (IsSuppressed) return;

                SendScheduledSnapshot(force: ForceNextSend);
            }
            finally
            {
                if (__profStart != 0L)
                {
                    long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - __profStart;
                    GraveyardKeeperCoop.Utils.FrameProfiler.Record("Periodic.Update", elapsed);
                    // Every periodic sync shares the total above; the slow-frame
                    // line also names which one took the time.
                    GraveyardKeeperCoop.Utils.FrameProfiler.RecordFrameOnly(
                        periodicFrameName ?? (periodicFrameName = "Periodic." + GetType().Name),
                        elapsed);
                }
            }
        }

        private string periodicFrameName;

        /// <summary>Override to add extra Update guard conditions (e.g. game_started).</summary>
        protected virtual bool ShouldUpdate() => true;

        /// <summary>Runs once per eligible online update, before snapshot interval throttling.</summary>
        protected virtual void OnPeriodicUpdateTick() { }

        // Most senders treat a dirty hint as a forced broadcast. Multi-payload
        // senders may instead compare content while retaining explicit resyncs.
        protected virtual void SendScheduledSnapshot(bool force) => SendLocalSnapshot(force);

        // Custom transactional senders own fingerprint/dirty/sequence commit,
        // but still share the periodic scheduler's attempt timestamp.
        protected void RecordPeriodicSnapshotAttempt() => _lastSendTime = Time.realtimeSinceStartup;

        public virtual void SendLocalSnapshot(bool force)
        {
            if (!IsOnline) return;
            if (!ShouldSend()) return;
            if (!CanSendPeriodicSnapshot) return;
            object sequenceOperation = CapturePeriodicSnapshotLease();
            if (sequenceOperation == null) return;
            object previousOperation = activeSyncSequenceOperation;
            activeSyncSequenceOperation = sequenceOperation;

            byte[] payload;
            string fingerprint;

            try
            {
                payload = CaptureSnapshot(out fingerprint);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Failed to capture snapshot: {ex.Message}");
                return;
            }
            finally
            {
                // Keep the lease active through candidate construction only;
                // publication below uses the captured identity directly.
                activeSyncSequenceOperation = previousOperation;
            }

            if (!IsPeriodicSnapshotLeaseCurrent(sequenceOperation)) return;

            if (payload == null || payload.Length == 0)
            {
                _lastSendTime = Time.realtimeSinceStartup;
                ForceNextSend = false;
                return;
            }
            if (!force && fingerprint == LastSentFingerprint)
            {
                _lastSendTime = Time.realtimeSinceStartup;
                ForceNextSend = false;
                return;
            }

            LastSentFingerprint = fingerprint;
            _lastSendTime = Time.realtimeSinceStartup;
            ForceNextSend = false;

            BroadcastPayload(payload, () => IsPeriodicSnapshotLeaseCurrent(sequenceOperation));
        }

        /// <summary>
        /// Periodic snapshots are host-canonical by default. State systems whose
        /// mutations can originate on clients may opt into client-to-host sends.
        /// </summary>
        protected virtual bool CanSendPeriodicSnapshot => IsHost;

        /// <summary>Override to add extra send guard conditions (e.g. game_started, save != null).</summary>
        protected virtual bool ShouldSend() => true;

        /// <summary>Capture current state into a payload bytes and fingerprint string.</summary>
        protected abstract byte[] CaptureSnapshot(out string fingerprint);

        /// <summary>Send the payload over the network.</summary>
        protected abstract void BroadcastPayload(byte[] payload);

        protected virtual void BroadcastPayload(byte[] payload, Func<bool> isStillCurrent)
        {
            if (isStillCurrent != null && isStillCurrent()) BroadcastPayload(payload);
        }

        /// <summary>Mark that state has changed and the next update should force-send.</summary>
        protected internal void MarkDirty()
        {
            if (!IsSyncEnabled || !IsOnline) return;
            ForceNextSend = true;
        }
    }
}
